using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SimpleFile.Core;

// One registration per Explorer window. The shared kernel handle protects
// the whole lifetime, even before the per-window identity has been written.
// Neither a PID check nor a directory listing can authorize maintenance.
internal sealed class PilotExplorerParticipant : IDisposable
{
    internal const string Gate = "pilot-explorer.lock";
    internal const string Pattern = "pilot-explorer-*.lease";
    internal sealed record Identity(string Client, int Pid, long Created, int Session,
        string ProfileId, string Runtime, string Epoch, int Engine, long EngineCreated);

    private readonly object _sync = new();
    private readonly IDisposable? _registration;
    private readonly IDisposable _folder;
    private readonly FileStream _gate;
    private readonly FileStream _lease;
    private readonly PilotGeneration _build;
    private bool _closed;
    private int _work;

    private PilotExplorerParticipant(IDisposable? registration, IDisposable folder, FileStream gate,
        FileStream lease, PilotGeneration build) =>
        (_registration, _folder, _gate, _lease, _build) = (registration, folder, gate, lease, build);

    // Success transfers the caller's generation pins to this registration.
    internal static PilotExplorerParticipant Join(string profile, PilotGeneration build, PilotEndpoint owner)
    {
        var registration = PilotInstallation.Enter(profile, build.Digest);
        IDisposable? folder = null;
        FileStream? gate = null;
        FileStream? lease = null;
        try
        {
            folder = FileRevision.HoldCopyFolder(profile);
            gate = FileRevision.OpenExplorerGate(profile, shared: true, create: registration is null);
            var current = PilotEndpoint.Read(profile, build.Digest);
            if (current is not { Retired: false, Epoch.Length: > 0 } ||
                current.Epoch != owner.Epoch || current.ProfileId != owner.ProfileId ||
                current.Pid != owner.Pid || current.Created != owner.Created)
                throw new IOException("Explorer cannot join a changed engine.");
            using var engine = current.OpenEngine(build.Root) ?? throw new IOException("The copy engine exited.");
            using var self = Process.GetCurrentProcess();
            var identity = new Identity(Guid.NewGuid().ToString("N"), self.Id, self.StartTime.ToFileTimeUtc(),
                self.SessionId, current.ProfileId, build.Digest, current.Epoch, current.Pid, current.Created);
            var path = Path.Combine(profile, $"pilot-explorer-{identity.Client}.lease");
            lease = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1, FileOptions.DeleteOnClose);
            lease.Write(JsonSerializer.SerializeToUtf8Bytes(identity));
            lease.Flush(flushToDisk: true);
            // Invalidate consent even when a window joins and exits between
            // the initial owner census and the installation's exclusive fence.
            RandomAccess.Write(gate.SafeFileHandle, RandomNumberGenerator.GetBytes(16), 0);
            gate.Flush(flushToDisk: true);
            return new(registration, folder, gate, lease, build);
        }
        catch
        {
            lease?.Dispose();
            gate?.Dispose();
            folder?.Dispose();
            registration?.Dispose();
            throw;
        }
    }

    internal static FileStream Fence(string profile, bool create = false)
    {
        var gate = FileRevision.OpenExplorerGate(profile, shared: false, create);
        try
        {
            if (Directory.EnumerateFileSystemEntries(profile, Pattern).Any())
                throw new IOException("An Explorer participant still requires review.");
            return gate;
        }
        catch { gate.Dispose(); throw; }
    }

    // The profile, generation and engine epoch are already bound by PilotEvidence.
    internal static string Proof(FileStream gate)
    {
        var stamp = FileRevision.ViewerVersion(gate);
        if (stamp.Length == 0) throw new IOException("Unknown Explorer fence identity.");
        gate.Position = 0;
        var nonce = new byte[gate.Length];
        gate.ReadExactly(nonce);
        byte[] evidence = [.. Encoding.ASCII.GetBytes(stamp), 0, .. nonce];
        return Convert.ToHexStringLower(SHA256.HashData(evidence));
    }

    // A Closed event can race the worker completing receipt projection.
    // Keep the profile and generation pinned until the last worker returns.
    internal IDisposable Hold()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            _work++;
            return new Work(this);
        }
    }

    private sealed class Work(PilotExplorerParticipant owner) : IDisposable
    {
        private PilotExplorerParticipant? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(work: true);
    }

    public void Dispose() => Release(work: false);

    private void Release(bool work)
    {
        lock (_sync)
        {
            if (work) _work--;
            else if (_closed) return;
            else _closed = true;
            if (!_closed || _work != 0) return;
        }
        _build.Dispose();
        _lease.Dispose();
        _gate.Dispose();
        _folder.Dispose();
        _registration?.Dispose();
    }
}

internal static partial class FileRevision
{
    internal static FileStream OpenExplorerGate(string profile, bool shared, bool create)
    {
        var path = NativePath.Win32Path(Path.Combine(profile, PilotExplorerParticipant.Gate))
            ?? throw new InvalidDataException("Invalid Explorer gate path.");
        const uint read = 0x80000000, readWrite = 0xc0000000, openExisting = 3, openAlways = 4,
            openReparsePoint = 0x00200000;
        var handle = CreateFileW(path, shared || create ? readWrite : read, shared ? (uint)FileShare.ReadWrite : 0,
            IntPtr.Zero, create ? openAlways : openExisting, openReparsePoint, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !IsPlainInventoryFile(handle) || RandomAccess.GetLength(handle) is not (0 or 16))
                throw new IOException("An Explorer window is active or the participant gate is unavailable.");
            return new FileStream(handle, shared || create ? FileAccess.ReadWrite : FileAccess.Read, 1, isAsync: false);
        }
        catch { handle.Dispose(); throw; }
    }
}
