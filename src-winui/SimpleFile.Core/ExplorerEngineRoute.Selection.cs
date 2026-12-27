using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SimpleFile.Core;

internal sealed record EngineConflictReview(IReadOnlyList<string> Existing, int NewFiles,
    IReadOnlyList<string> Alternatives, string? ReplaceSource = null)
{
    internal bool KeepBoth { get; set; }
    internal bool CanReplace => ReplaceSource is not null && Existing.Count == 1 && NewFiles == 0;
    internal bool Replace { get; set; }
}
internal sealed record EngineMoveItem(string Source, string Destination, bool Verified = false);

internal sealed partial class ExplorerEngineRoute
{
    // These are window-local requests until each one is accepted by the
    // engine. Do not turn a large selection into an unbounded client queue.
    internal const int SelectionLimit = 32;
    private int _preparing;

    private sealed record Selection(string Source, string Folder, string Revision, string From, string To,
        string? ExistingRevision, bool CanKeepBoth, bool ExactPair, string? Alternate = null, bool Replace = false)
    {
        internal string Original => Path.Combine(Folder, Path.GetFileName(Source));
        internal string Target => Alternate ?? Original;
        // The authenticated identities bind the volume and directory on
        // each side. A different letter also requires explicit staged move
        // consent even when the reported volume numbers coincide.
        // A missing parent is only a preview. The scan rejects mount
        // points. Verify the actual destination identity after creation.
        internal bool AcrossVolumes => Source[0] != Folder[0] || To.Length > 0 &&
            !From.AsSpan(0, From.IndexOf('.')).SequenceEqual(To.AsSpan(0, To.IndexOf('.')));
    }

    internal Task<TransferOperationViewModel[]> EnqueueAsync(TransferManagerViewModel manager,
        string[] sources, string destination, bool move, bool fresh, TransferTarget? chosen,
        Func<EngineConflictReview, Task<bool>>? review = null, Func<bool>? stillCurrent = null)
    {
        if (!fresh || move || chosen is not null && chosen.Path != destination)
            throw new InvalidOperationException($"Choose up to {SelectionLimit} files to copy from input to output.");
        return PrepareSelectionAsync(manager, sources, destination, chosen, new(review, null, stillCurrent));
    }

    // Move has its own explicit consent. Neither a generic move flag nor a
    // copy conflict decision is authority to remove an input name.
    internal Task<TransferOperationViewModel[]> EnqueueMoveAsync(TransferManagerViewModel manager,
        string[] sources, string destination, Func<IReadOnlyList<EngineMoveItem>, Task<bool>> confirm,
        Func<bool>? stillCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(confirm);
        return PrepareSelectionAsync(manager, sources, destination, null, new(null, confirm, stillCurrent));
    }

    private Task<TransferOperationViewModel[]> PrepareSelectionAsync(TransferManagerViewModel manager,
        string[] sources, string destination, TransferTarget? chosen, SelectionReview decisions)
    {
        if (sources.Length is < 1 or > SelectionLimit)
            throw new InvalidOperationException($"Choose between 1 and {SelectionLimit} files from input.");
        // Take a snapshot before yielding. Resolve no drive and touch no path
        // until every name has passed the same lexical checks.
        var paths = sources.ToArray();
        var parent = Path.GetDirectoryName(paths[0]);
        if (parent is null || paths.Any(path => !LocalCopyScope.Accepts(Input, Output, path, destination) ||
                Path.GetDirectoryName(path) != parent) ||
            paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length)
            throw new InvalidOperationException("Choose distinct files from one input folder and an existing output folder.");

        return PrepareAsync(manager, chosen, parent, destination, paths.Length, decisions, (_, ct) =>
        {
            var files = new List<Selection>(paths.Length);
            foreach (var path in paths)
            {
                ct.ThrowIfCancellationRequested();
                files.Add(InspectFile(path, destination, move: decisions.Move is not null));
            }
            return new(files, []);
        }, allowReplace: paths.Length == 1 && decisions.Move is null);
    }

    private async Task<TransferOperationViewModel[]> PrepareAsync(TransferManagerViewModel manager,
        TransferTarget? chosen, string sourceFolder, string destinationParent, int minimumFiles,
        SelectionReview decisions, Func<LocalCopyScope, CancellationToken, SelectionBatch> inspect,
        bool allowReplace = false)
    {
        var (review, confirmMove, stillCurrent, folders, interrupted) = decisions;

        void RequireSpace(int count)
        {
            if (manager.Operations.Count(row => !row.IsTerminal) + count > SelectionLimit)
                throw new InvalidOperationException($"Wait for earlier transfers to finish or select fewer files. Up to {SelectionLimit} can be queued at once.");
        }

        if (Interlocked.Exchange(ref _preparing, 1) != 0)
            throw new InvalidOperationException("Wait for the previous selection to finish checking.");
        try
        {
            using var participant = _participant.Hold();
            var ct = _detached.Token;
            RequireSpace(minimumFiles);
            Task<(SelectionBatch Batch, string[] Names, string? ReplaceSource)> ScanAsync() => Task.Run(async () =>
            {
                RequireOwner();
                using var parents = LocalCopyScope.Hold(_profile, sourceFolder, destinationParent);
                if (chosen is not null) await chosen.RequireCurrentAsync(ct);
                var batch = inspect(parents, ct);
                var files = batch.Files;
                if (confirmMove is not null && files.Any(f => f.AcrossVolumes) &&
                    (!BackgroundTransfers.IsProfile(_profile) || !PilotInstallation.SupportsVerifiedMove(_profile)))
                    throw new InvalidOperationException("This installation cannot move files between volumes.");
                // The number of conflicts alone is insufficient. A folder
                // containing one occupied file is still a folder command.
                var replaceSource = allowReplace && review is not null &&
                    files is [{ ExactPair: true } file] && PilotInstallation.SupportsReplacement(_profile)
                    ? file.Source : null;
                return (batch, review is null ? Array.Empty<string>() : SuggestAlternatives(files, ct), replaceSource);
            }, ct);
            var (batch, alternatives, replaceSource) = await ScanAsync();
            var checkedFiles = batch.Files;
            ct.ThrowIfCancellationRequested();
            RequireSpace(checkedFiles.Count);
            var existing = checkedFiles.Where(file => file.ExistingRevision is not null)
                .Select(file => file.Target).ToArray();
            if (interrupted is not null)
            {
                if (existing.Length == 0) throw ChangedSelection();
                await Task.Run(() => interrupted.RequireCurrent(ReviewDigest(batch, alternatives, replaceSource)), ct);
            }
            if (existing.Length != 0 && confirmMove is not null)
                throw new IOException($"Nothing moved. Choose another output folder. {existing[0]} already exists.");
            if (existing.Length != 0 && review is null)
                throw new IOException("An output name is occupied. No files were replaced.");
            if (folders is not null && (confirmMove is null || batch.Branches.Any(branch => branch.Missing)))
            {
                if (stillCurrent?.Invoke() != true) throw ChangedSelection();
                if (!await folders.Confirm(batch.Review())) return [];
                ct.ThrowIfCancellationRequested();
                if (!stillCurrent()) throw ChangedSelection();
            }
            if (existing.Length != 0 || confirmMove is not null || folders is not null)
            {
                // No selection handles, job, pipe request or engine slot is
                // held while the user decides. Never infer an answer for a
                // newly occupied name or silently copy one that disappeared.
                var choice = new EngineConflictReview(Array.AsReadOnly(existing), checkedFiles.Count - existing.Length,
                    Array.AsReadOnly(alternatives), replaceSource);
                var accepted = await ConfirmSelectionAsync(decisions, batch, choice, destinationParent, ct);
                if (!accepted) return [];
                ct.ThrowIfCancellationRequested();
                var keepBoth = choice.KeepBoth;
                var replace = choice.Replace;
                if (replace && (!choice.CanReplace || keepBoth))
                    throw new InvalidOperationException("Replace requires a single reviewed input file and no other choice.");
                if (stillCurrent?.Invoke() == false) throw ChangedSelection();
                var verified = await ScanAsync();
                if (!batch.SameSelection(verified.Batch) || stillCurrent?.Invoke() == false ||
                    replace && verified.ReplaceSource != replaceSource ||
                    keepBoth && (alternatives.Length != existing.Length || !alternatives.SequenceEqual(verified.Names)))
                    throw ChangedSelection();
                RequireSpace(checkedFiles.Count);
                if (folders is not null && batch.Branches.Any(branch => branch.Missing))
                {
                    checkedFiles = await Task.Run(() => CreateBranchesAsync(batch, chosen, inspect, folders, confirmMove is not null, ct), ct);
                }
                if (replace)
                    checkedFiles[0] = checkedFiles[0] with { Replace = true };
                else if (keepBoth)
                {
                    var index = 0;
                    for (var i = 0; i < checkedFiles.Count; i++)
                        if (checkedFiles[i].ExistingRevision is not null)
                            checkedFiles[i] = checkedFiles[i] with { Alternate = alternatives[index++] };
                }
                ct.ThrowIfCancellationRequested();
                RequireSpace(checkedFiles.Count);
            }

            // Each row rechecks its own revision, parents and admission at
            // start, and can fail or be cancelled independently.
            if (checkedFiles.Any(file => file.To.Length == 0)) throw ChangedSelection();
            return checkedFiles.Select(file => manager.EnqueueEngineCopy(file.Source, file.Folder,
                (row, token) => RunAsync(row, file, chosen, token), move: confirmMove is not null,
                alternate: file.Alternate)).ToArray();
        }
        finally { Volatile.Write(ref _preparing, 0); }
    }

    // Reserve the original target names for the whole selection first.
    // If even one conflict lacks a safe alternative, still offer Skip.
    private static string[] SuggestAlternatives(List<Selection> files, CancellationToken ct)
    {
        var used = files.Select(file => file.Original).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        foreach (var file in files)
        {
            if (file.ExistingRevision is null) continue;
            var name = Path.GetFileName(file.Source);
            if (!file.CanKeepBoth || name.TrimEnd() != name) return [];
            var dot = name.LastIndexOf('.');
            var stem = dot > 0 ? name[..dot] : name;
            var extension = dot > 0 ? name[dot..] : "";
            string? available = null;
            for (var n = 2; n <= 100; n++)
            {
                ct.ThrowIfCancellationRequested();
                var leaf = FormattableString.Invariant($"{stem} ({n}){extension}");
                if (leaf.Length > 255 || !SyncPaths.ValidPart(leaf) || SyncPaths.Leftover(leaf)) break;
                var candidate = Path.Combine(file.Folder, leaf);
                if (!used.Add(candidate)) continue;
                try { _ = File.GetAttributes(candidate); }
                catch (FileNotFoundException) { available = candidate; break; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
            }
            if (available is null) return [];
            names.Add(available);
        }
        return [.. names];
    }

    private static Selection InspectFile(string path, string folder, bool move = false)
    {
        using var input = FileRevision.OpenOrdinaryFile(path);
        return Inspect(input, path, folder, move);
    }

    private static Selection Inspect(FileStream input, string source, string folder, bool move = false)
    {
        var revision = InspectRevision(input, source, move);
        var destination = Path.Combine(folder, Path.GetFileName(source));
        var occupied = true;
        try { _ = File.GetAttributes(destination); }
        catch (FileNotFoundException) { occupied = false; }
        string? existing = null;
        var canKeepBoth = false;
        var exactPair = false;
        if (occupied)
        {
            using var output = FileRevision.OpenOrdinaryFile(destination);
            existing = InspectRevision(output, destination);
            if (FileRevision.ReadIdentity(input) == FileRevision.ReadIdentity(output))
                throw new IOException("The input and output identify the same file.");
            // Skip needs no write authority. Only offer Keep both when
            // every reviewed pair passes the engine's stricter checks.
            canKeepBoth = FileRevision.IsPlainInventoryFile(input.SafeFileHandle) &&
                FileRevision.IsPlainInventoryFile(output.SafeFileHandle);
            exactPair = canKeepBoth && LocalCopyScope.ExactPair(input, output, source);
        }
        return new(source, folder, revision, LocalCopyScope.Identity(source), LocalCopyScope.Identity(destination),
            existing, canKeepBoth, exactPair);
    }

    private static string InspectRevision(FileStream file, string path, bool move = false)
    {
        if (move && !FileRevision.IsPlainInventoryFile(file.SafeFileHandle))
            throw new IOException($"Move requires ordinary files without hard links or extra data streams. Check {path}.");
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
