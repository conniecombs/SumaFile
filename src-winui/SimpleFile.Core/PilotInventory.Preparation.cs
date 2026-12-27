using Microsoft.Win32.SafeHandles;

namespace SimpleFile.Core;

internal sealed partial class PilotInventory
{
    // Pin from the root down before opening any descendants. Full feed
    // repair needs the same protection when no predecessor can be opened.
    private sealed class GenerationPins : IDisposable
    {
        private readonly Stack<IDisposable> _held = [];

        internal GenerationPins(string install, string identity, bool create)
        {
            try
            {
                foreach (var ancestor in Ancestors(install)) _held.Push(PinFolder(ancestor));
                if (InstallIdentity(install) != identity) throw Invalid();
                var generations = Path.Combine(install, "generations");
                if (create) Directory.CreateDirectory(generations);
                _held.Push(PinFolder(generations));
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            while (_held.TryPop(out var pin)) pin.Dispose();
        }
    }

    // Record equality includes path, component, length and SHA-256. Only
    // files actually installed and still pinned can supply unchanged bytes.
    private static Dictionary<PilotInventoryEntry, FileStream> ReusableFiles(
        PilotInventory? prior, PilotInventoryEntry[] selected) =>
        prior?._files.Where(f => selected.Contains(f.Entry)).ToDictionary(f => f.Entry, f => f.File) ?? [];

    private static void CopyWholeFile(Stream input, Stream output, long length, byte[] buffer,
        CancellationToken ct, BundleRequest? request = null)
    {
        input.Position = 0;
        for (long remaining = length; remaining > 0;)
        {
            ct.ThrowIfCancellationRequested();
            request?.Pace();
            var count = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (count == 0) throw Invalid();
            output.Write(buffer, 0, count);
            remaining -= count;
        }
        if (input.ReadByte() != -1) throw Invalid();
    }

    // All delivery modes write to a private sibling and publish only a complete
    // generation. A crash can leave an unselected sibling, never a selection.
    private sealed class PendingGeneration : IDisposable
    {
        private readonly string _path;
        private readonly SafeFileHandle _directory;
        private readonly PilotInventoryEntry[] _selected;
        private readonly List<(string Path, string Identity)> _owned = [];
        private bool _published;

        internal PendingGeneration(string generations, PilotInventoryEntry[] selected)
        {
            RequireSpace(new DriveInfo(Path.GetPathRoot(generations)!).AvailableFreeSpace, selected.Sum(f => f.Length));
            _selected = selected;
            _path = Path.Combine(generations, ".preparing-" + Guid.NewGuid().ToString("N"));
            if (!CreateDirectoryW(NativePath.VerbatimForm(_path), IntPtr.Zero))
                throw new IOException("Cannot create a fresh trial directory.");
            _directory = FileRevision.HoldForRename(_path, directory: true, shareDelete: false) ?? throw Invalid();
            try { SyncPaths.RequireDirectory(_path); }
            catch { _directory.Dispose(); throw; }
        }

        internal FileStream Create(PilotInventoryEntry entry)
        {
            var path = Path.Combine(_path, entry.Path);
            var output = FileRevision.CreateReport(path);
            var identity = FileRevision.ReadIdentity(output);
            if (identity.Length == 0)
            {
                FileRevision.DiscardReport(output.SafeFileHandle, path);
                output.Dispose();
                throw Invalid();
            }
            _owned.Add((path, identity));
            return output;
        }

        internal void Publish(string destination, CancellationToken ct, Action? beforeRename = null)
        {
            CheckNames(_path, _selected);
            foreach (var entry in _selected)
            {
                ct.ThrowIfCancellationRequested();
                using var file = OpenChecked(_path, entry);
            }
            beforeRename?.Invoke();
            ct.ThrowIfCancellationRequested();
            FileRevision.RequireHeldName(_directory, _path);
            FileRevision.RenameHeld(_directory, _path, destination);
            _published = true;
        }

        public void Dispose()
        {
            using var directory = _directory;
            if (_published) return;
            // Leave an unrecognized entry alone, even after cancellation.
            try
            {
                foreach (var item in _owned)
                {
                    var stamp = FileRevision.Read(item.Path);
                    if (stamp.StartsWith(item.Identity, StringComparison.Ordinal))
                        FileRevision.DeleteConfirmed(item.Path, stamp);
                }
                FileRevision.DeleteConfirmed(_path, FileRevision.Read(_path), directory: true, held: directory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
