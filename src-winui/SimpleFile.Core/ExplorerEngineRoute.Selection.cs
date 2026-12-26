using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SimpleFile.Core;

internal sealed record EngineConflictReview(IReadOnlyList<string> Existing, int NewFiles);

internal sealed partial class ExplorerEngineRoute
{
    // These are window-local requests until each one is accepted by the
    // engine. Do not turn a large selection into an unbounded client queue.
    internal const int SelectionLimit = 32;
    private int _preparing;

    private sealed record Selection(string Source, string Folder, string Revision, string From, string To,
        string? ExistingRevision)
    {
        internal string Target => Path.Combine(Folder, Path.GetFileName(Source));
    }

    internal Task<TransferOperationViewModel[]> EnqueueAsync(TransferManagerViewModel manager,
        string[] sources, string destination, bool move, bool fresh, TransferTarget? chosen,
        Func<EngineConflictReview, Task<bool>>? review = null)
    {
        if (!fresh || move || chosen is not null && chosen.Path != destination ||
            sources.Length is < 1 or > SelectionLimit)
            throw new InvalidOperationException($"Choose up to {SelectionLimit} files to copy from input to output.");

        // Take a snapshot before yielding. Resolve no drive and touch no path
        // until every name has passed the same lexical checks.
        var paths = sources.ToArray();
        var parent = Path.GetDirectoryName(paths[0]);
        if (parent is null || paths.Any(path => !LocalCopyScope.Accepts(Input, Output, path, destination) ||
                Path.GetDirectoryName(path) != parent) ||
            paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
            throw new InvalidOperationException("Choose distinct files from one input folder and an existing output folder.");

        return PrepareAsync(manager, chosen, parent, destination, paths.Length, review, (_, ct) =>
        {
            var files = new List<Selection>(paths.Length);
            foreach (var path in paths)
            {
                ct.ThrowIfCancellationRequested();
                files.Add(InspectFile(path, destination));
            }
            return files;
        });
    }

    private async Task<TransferOperationViewModel[]> PrepareAsync(TransferManagerViewModel manager,
        TransferTarget? chosen, string sourceFolder, string destinationParent, int minimumFiles,
        Func<EngineConflictReview, Task<bool>>? review,
        Func<LocalCopyScope, CancellationToken, List<Selection>> inspect)
    {
        void RequireSpace(int count)
        {
            if (manager.Operations.Count(row => !row.IsTerminal) + count > SelectionLimit)
                throw new InvalidOperationException($"Wait for earlier copies to finish or select fewer files. Up to {SelectionLimit} can be queued at once.");
        }

        if (Interlocked.Exchange(ref _preparing, 1) != 0)
            throw new InvalidOperationException("Wait for the previous selection to finish checking.");
        try
        {
            using var participant = _participant.Hold();
            var ct = _detached.Token;
            RequireSpace(minimumFiles);
            Task<List<Selection>> ScanAsync() => Task.Run(async () =>
            {
                RequireOwner();
                using var parents = LocalCopyScope.Hold(_profile, sourceFolder, destinationParent);
                if (chosen is not null) await chosen.RequireCurrentAsync(ct);
                return inspect(parents, ct);
            }, ct);
            var checkedFiles = await ScanAsync();
            ct.ThrowIfCancellationRequested();
            RequireSpace(checkedFiles.Count);
            var existing = checkedFiles.Where(file => file.ExistingRevision is not null)
                .Select(file => file.Target).ToArray();
            if (existing.Length != 0)
            {
                if (review is null)
                    throw new IOException("An output name is occupied. No files were replaced.");
                // No selection handles, job, pipe request or engine slot is
                // held while the user decides. Never infer an answer for a
                // newly occupied name or silently copy one that disappeared.
                if (!await review(new(Array.AsReadOnly(existing), checkedFiles.Count - existing.Length)))
                    return [];
                ct.ThrowIfCancellationRequested();
                if (!checkedFiles.SequenceEqual(await ScanAsync()))
                    throw new IOException("The selection changed during review. Check both folders and try again.");
                ct.ThrowIfCancellationRequested();
                RequireSpace(checkedFiles.Count);
            }

            // The preflight is all-or-none. From here the queue owns separate
            // rows. Each rechecks its own revision, parents and admission at
            // start, and can fail or be cancelled independently.
            return checkedFiles.Select(file => manager.EnqueueEngineCopy(file.Source, file.Folder,
                (row, token) => RunAsync(row, file, chosen, token))).ToArray();
        }
        finally { Volatile.Write(ref _preparing, 0); }
    }

    private static Selection InspectFile(string path, string folder)
    {
        using var input = FileRevision.OpenOrdinaryFile(path);
        return Inspect(input, path, folder);
    }

    private static Selection Inspect(FileStream input, string source, string folder)
    {
        var revision = InspectRevision(input, source);
        var destination = Path.Combine(folder, Path.GetFileName(source));
        var occupied = true;
        try { _ = File.GetAttributes(destination); }
        catch (FileNotFoundException) { occupied = false; }
        string? existing = null;
        if (occupied)
        {
            using var output = FileRevision.OpenOrdinaryFile(destination);
            existing = InspectRevision(output, destination);
            if (FileRevision.ReadIdentity(input) == FileRevision.ReadIdentity(output))
                throw new IOException("The input and output identify the same file.");
        }
        return new(source, folder, revision, LocalCopyScope.Identity(source), LocalCopyScope.Identity(destination), existing);
    }

    private static string InspectRevision(FileStream file, string path)
    {
        var revision = FileRevision.ViewerVersion(file);
        if (revision.Length == 0 || revision.EndsWith(".0", StringComparison.Ordinal) ||
            !NativePath.VerbatimForm(path).Equals(SyncPaths.ResolvedPath(file.SafeFileHandle), StringComparison.OrdinalIgnoreCase))
            throw new IOException($"Cannot verify {path}.");
        RequireSingleStream(file.SafeFileHandle, path);
        return revision;
    }

    private static void RequireSingleStream(SafeFileHandle handle, string source)
    {
        // FILE_STREAM_INFO. One unnamed stream fits easily. Refuse multiple
        // entries, a named first entry, or incomplete enumeration. The engine
        // makes the authoritative check again through its own handle.
        const uint fileStreamInfo = 7;
        var info = new byte[64];
        if (!ReadStreams(handle, fileStreamInfo, info, (uint)info.Length) ||
            BitConverter.ToUInt32(info, 0) != 0 || BitConverter.ToUInt32(info, 4) != 14 ||
            System.Text.Encoding.Unicode.GetString(info, 24, 14) != "::$DATA")
            throw new IOException($"Cannot copy files with additional or unverifiable data streams. Check {source}.");
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool ReadStreams(SafeFileHandle file, uint kind, [Out] byte[] info, uint size);
}
