using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace SimpleFile.Core;

// The authenticated selection only carries the last two transitions. Missing
// history leaves a generation in place, even if it has a valid signature.
internal sealed record PilotRetained(PilotRelease Release, string Directory, Dictionary<string, string> Files);
internal sealed record PilotRetention(long Revision, string Active, PilotRetained Previous, PilotRetained? Obsolete);

internal sealed partial class PilotInstallation
{
    private static PilotRetention? CaptureRetention(PilotSelection state, PilotInventory previous)
    {
        if (state.Predecessor is not { } release || release.Digest != previous.Digest ||
            state.Phase != PilotPhase.Committed || !Healthy(state)) return null;
        try
        {
            var folder = FileRevision.Read(previous.Root);
            var files = Directory.EnumerateFileSystemEntries(previous.Root).Take(6)
                .ToDictionary(path => Path.GetFileName(path)!, FileRevision.Read, StringComparer.Ordinal);
            if (folder.Length == 0 || files.Values.Any(string.IsNullOrEmpty)) return null;
            // Activation revalidates both inventories after this best-effort
            // capture, outside the handler for unavailable retention evidence.
            var obsolete = state.Retention is { } prior && prior.Revision == state.Revision - 1 &&
                prior.Active == release.Digest ? prior.Previous : null;
            return new(state.Revision, state.Selected.Digest, new(release, folder, files), obsolete);
        }
        catch (Exception e) when (ExpectedFailure(e)) { return null; }
    }

    private static bool Healthy(PilotSelection state) =>
        state.Evidence.Length == state.Members.Length && state.Evidence.All(e => e.Exited &&
            e.TrialProof is { Length: 64 } && e.StartupProof is { Length: 64 } &&
            e.StartupProof != e.TrialProof && e.RollbackProof is null);

    // Run just after a healthy switch, before relaunch. The caller can only
    // confirm the digest already nominated by two consecutive healthy switches.
    internal bool RetireGeneration(PilotGeneration build, string digest, Action<int>? afterRemoval = null)
    {
        using var writer = FileRevision.AcquirePilotTransitionLock(_root, "selection.lock");
        using var gate = FileRevision.AcquirePilotTransitionLock(_root, Gate);
        var journalStamp = FileRevision.Read(Path.Combine(_root, Journal));
        var state = Read();
        if (state.Runtime != build.Digest || state.Phase != PilotPhase.Stable || !Healthy(state) ||
            state.Candidate is not null || state.Predecessor is not { } previous ||
            state.Retention is not { Obsolete: { } obsolete } history ||
            history.Revision != state.Revision || history.Active != state.Selected.Digest ||
            history.Previous.Release.Digest != previous.Digest || obsolete.Release.Digest != digest ||
            digest == previous.Digest || digest == state.Selected.Digest ||
            obsolete.Release.Sequence >= previous.Sequence || previous.Sequence >= state.Selected.Sequence)
            return false;

        using var portable = PilotPortable.Validate(_root, state);
        using var active = state.Selected.Verify(_root, state.Publisher, state.Selected.Sequence - 1);
        using var fallback = previous.Verify(_root, state.Publisher, previous.Sequence - 1);
        active.RequireReaders(state.Version);
        fallback.RequireReaders(state.Version);
        FileRevision.Require(fallback.Root, history.Previous.Directory);
        foreach (var path in Directory.EnumerateFileSystemEntries(fallback.Root).Take(6))
        {
            if (!history.Previous.Files.TryGetValue(Path.GetFileName(path), out var stamp))
                throw new InvalidDataException("Unexpected fallback generation contents.");
            FileRevision.Require(path, stamp);
        }
        RequireExits(state);
        CheckProfiles(state, CancellationToken.None);
        string root;
        using (var candidate = obsolete.Release.Verify(_root, state.Publisher, obsolete.Release.Sequence - 1))
            root = candidate.Root;
        var signed = PilotInventory.Verify<PilotInventoryManifest>(obsolete.Release.Manifest,
            obsolete.Release.Signature, state.Publisher);
        var entries = signed.Files.Where(f => obsolete.Release.IncludeData || f.Component == "app").ToArray();
        using var directory = FileRevision.HoldForRename(root, directory: true, shareDelete: false);
        FileRevision.RequireHeldName(directory, root, obsolete.Directory);
        SyncPaths.RequireDirectory(root);
        RequireNoDirectoryStreams(root);
        var held = new List<(FileStream File, string Path, string Stamp)>();
        try
        {
            // Acquire all handles before any mutation. A reader sharing delete
            // is still a reader, so request exclusive access to each payload.
            foreach (var entry in entries)
            {
                var path = Path.Combine(root, entry.Path);
                if (!obsolete.Files.TryGetValue(entry.Path, out var stamp)) throw new InvalidDataException();
                var file = FileRevision.OpenPilotRetirementFile(path);
                held.Add((file, path, stamp));
                FileRevision.RequireHeldName(file.SafeFileHandle, path, stamp);
                if (file.Length != entry.Length ||
                    Convert.ToHexStringLower(SHA256.HashData(file)) != entry.Sha256)
                    throw new InvalidDataException("Obsolete payload changed.");
            }
            if (Directory.EnumerateFileSystemEntries(root).Take(6).Count() != held.Count)
                throw new InvalidDataException("Unexpected generation contents.");
            active.Revalidate();
            fallback.Revalidate();
            FileRevision.RequireHeldName(directory, root, obsolete.Directory);
            // Consume the permission first. A crash can strand files but a
            // later run cannot collect additions or a recreated generation.
            var consumed = state with { Retention = history with { Obsolete = null } };
            RequireMaintenanceRecord(state, journalStamp);
            Save(consumed);
            using var confirmed = ConfirmMaintenanceRecord(consumed);
            int removed = 0;
            afterRemoval?.Invoke(removed);
            foreach (var (file, path, stamp) in held)
            {
                FileRevision.DeleteConfirmed(path, stamp, held: file.SafeFileHandle);
                file.Dispose();
                removed++;
                afterRemoval?.Invoke(removed);
            }
            RequireNoDirectoryStreams(root);
            FileRevision.DeleteConfirmed(root, FileRevision.RequireHeldName(directory, root), directory: true, held: directory);
            return true;
        }
        finally { foreach (var item in held) item.File.Dispose(); }
    }

    private static void RequireNoDirectoryStreams(string path)
    {
        const int endOfFile = 38;
        var handle = FindFirstStreamW(NativePath.VerbatimForm(path), 0, new byte[600], 0);
        if (handle == -1 && Marshal.GetLastWin32Error() == endOfFile) return;
        if (handle != -1) FindClose(handle);
        throw new IOException("Cannot establish an empty directory stream list.");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint FindFirstStreamW(string name, int level, [Out] byte[] data, int flags);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool FindClose(nint handle);
}

internal static partial class FileRevision
{
    internal static FileStream OpenPilotRetirementFile(string path)
    {
        const uint readDelete = 0x80010000, openExisting = 3, openReparsePoint = 0x00200000;
        var handle = CreateFileW(NativePath.VerbatimForm(path), readDelete, 0, IntPtr.Zero, openExisting,
            openReparsePoint, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !IsPlainInventoryFile(handle))
                throw new IOException("The old trial generation changed or is still in use.");
            return new FileStream(handle, FileAccess.Read, bufferSize: 1, isAsync: false);
        }
        catch { handle.Dispose(); throw; }
    }
}
