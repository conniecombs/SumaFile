using System.Security.Cryptography;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

// The menu probe has no path argument. It works only in a new directory
// on the runner's local test drive. Never sweep a directory by pattern.
internal sealed class MenuCorpus
{
    internal const int CopyBytes = 16 << 20;
    private readonly List<string> _stamps = [];
    private readonly string _source;
    private readonly string _sourceRevision;
    private readonly string _digest;
    internal string Folder { get; }
    private string Destination { get; }

    private MenuCorpus(string root)
    {
        Folder = Path.Combine(root, "entries");
        Destination = Path.Combine(root, "copies");
        _source = Path.Combine(root, "menu.bin");
        var bytes = new byte[CopyBytes];
        new Random(503).NextBytes(bytes);
        _digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        _sourceRevision = Create(_source, bytes);
    }

    internal static async Task<T> RunAsync<T>(Func<MenuCorpus, Task<T>> run)
    {
        var temp = Path.GetFullPath(Path.GetTempPath());
        var drive = new System.IO.DriveInfo(Path.GetPathRoot(temp)!);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS" ||
            drive.AvailableFreeSpace < 1L << 30) throw new IOException("Use a fixed NTFS test drive with 1 GiB free.");
        using var parent = FileRevision.HoldCopyFolder(Path.TrimEndingDirectorySeparator(temp));
        var root = Directory.CreateTempSubdirectory("sf-menu-").FullName;
        T result;
        using (FileRevision.HoldCopyFolder(root))
        {
            var corpus = new MenuCorpus(root);
            using (FileRevision.HoldCopyFolder(Directory.CreateDirectory(corpus.Folder).FullName))
            using (FileRevision.HoldCopyFolder(Directory.CreateDirectory(corpus.Destination).FullName))
            {
                result = await run(corpus);
                await Task.Run(corpus.RetireFiles);
            }
            Directory.Delete(corpus.Folder);
            Directory.Delete(corpus.Destination);
        }
        Directory.Delete(root);
        return result;
    }

    private string Entry(int n) => Path.Combine(Folder, $"menu-{n:D6}.txt");

    internal void Populate(int count)
    {
        while (_stamps.Count < count) _stamps.Add(Create(Entry(_stamps.Count), []));
    }

    internal async Task CopyAsync(ISimpleFileIpc client, IProgress<ProgressUpdate> progress)
    {
        var target = Path.Combine(Destination, Path.GetFileName(_source));
        var result = await new FileOperationService(client)
            .CopyAsync([_source], Destination, "error", progress).ConfigureAwait(false);
        if (result is not [{ Revision: { Length: > 0 } stamp, Changes: null, StreamsOmitted: false } item] ||
            item.Source != _source || item.Destination != target)
            throw new IOException("Expected one completed, revision-bound file copy.");
        Retire(target, stamp, _digest);
    }

    private static string Create(string path, ReadOnlySpan<byte> content)
    {
        string identity;
        using (var file = FileRevision.CreateReport(path))
        {
            identity = FileRevision.ReadIdentity(file);
            if (!content.IsEmpty) file.Write(content);
        }
        var stamp = FileRevision.Read(path);
        if (identity.Length == 0 || !stamp.StartsWith(identity, StringComparison.Ordinal))
            throw new IOException("The generated fixture changed.");
        return stamp;
    }

    private void RetireFiles()
    {
        Retire(_source, _sourceRevision, _digest);
        for (var i = 0; i < _stamps.Count; ++i) Retire(Entry(i), _stamps[i], null);
    }

    private static void Retire(string path, string stamp, string? digest)
    {
        using var held = FileRevision.HoldForRename(path, shareDelete: false)
            ?? throw new IOException("Cannot lock the test file.");
        FileRevision.RequireHeldName(held, path, stamp);
        if (!FileRevision.IsPlainInventoryFile(held)) throw new IOException("Unexpected test file layout.");
        if (digest is not null)
        {
            using var file = FileRevision.OpenOrdinaryFile(path, allowRename: true);
            if (PilotInventory.Fingerprint(file) != digest) throw new IOException("Test copy hash mismatch.");
        }
        FileRevision.DeleteConfirmed(path, stamp, held: held);
    }
}
