using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFile.Core;

internal sealed record PilotUiStatus(bool SafeMode, bool CanRestart, int CrashCount,
    int? LastExitCode, string? CrashSignature, int? Pid, long? Created, bool Running,
    TimeSpan RetryAfter, bool ManualOnly, bool LoggedOut);

// The isolated supervisor owns the process handle and the decision to launch.
// This record contains no launch arguments, paths, credentials or exception text.
internal static class PilotUiLifetime
{
    internal const string FileName = "pilot-ui-lifetime.bin";
    private const int MaxBytes = 4096;
    private const int Limit = PilotEndpoint.CrashLimit;
    private enum Phase { Running, Closed, Logout, Crash }
    private sealed record Entry(int Version, int Pid, long Created, Phase Phase, int? Code,
        bool SafeMode, bool ManualOnly, long[] Failures);

    private static readonly JsonSerializerOptions Format = new()
    {
        MaxDepth = 4, RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    // Health must be regularly observed by one live monitor. A replacement
    // supervisor starts its own interval even if it adopts the same process.
    private sealed class Readiness(TimeProvider clock)
    {
        private readonly long _start = clock.GetTimestamp();
        private readonly PilotReadiness _health = new();
        internal bool Observe(bool ready) => _health.Observe(clock.GetElapsedTime(_start), ready);
    }

    private static readonly ConditionalWeakTable<Process, Readiness> Health = new();

    internal static PilotUiStatus Status(string profile, TimeProvider? clock = null) => Access(profile, clock);

    internal static PilotUiStatus RecordLaunch(string profile, Process process, TimeProvider? clock = null) =>
        Access(profile, clock, (previous, now) =>
        {
            // Keep the handle even if a fatal startup error precedes registration.
            _ = process.SafeHandle;
            var created = process.StartTime.ToFileTimeUtc();
            if (previous is not null && previous.Pid == process.Id && previous.Created == created)
                return previous.Phase == Phase.Running ? previous : throw Invalid();
            var missedExit = previous?.Phase == Phase.Running;
            if (missedExit && IsLive(previous!)) throw new IOException("A pilot UI already owns this profile.");
            Health.Remove(process);
            return new(1, process.Id, created, Phase.Running, null,
                missedExit || previous?.SafeMode == true, missedExit || previous?.ManualOnly == true,
                Recent(previous, now));
        });

    internal static PilotUiStatus RecordExit(string profile, Process process, bool logout = false,
        TimeProvider? clock = null) => Access(profile, clock, (previous, now) =>
    {
        var entry = RequireIdentity(previous, process);
        if (!process.HasExited) throw new InvalidOperationException("The pilot UI is still running.");
        var code = process.ExitCode;
        var phase = logout ? Phase.Logout : code == 0 ? Phase.Closed : Phase.Crash;
        if (entry.Phase != Phase.Running)
            return entry.Phase == phase && entry.Code == code ? entry : throw Invalid();

        var recent = Recent(entry, now);
        if (phase == Phase.Crash)
            recent = recent.Append(now).TakeLast(Limit).ToArray();
        return entry with
        {
            Phase = phase, Code = code, Failures = recent,
            SafeMode = entry.SafeMode || recent.Length >= 2,
            ManualOnly = entry.ManualOnly || recent.Length >= Limit,
        };
    });

    // The user can close the control window while Explorer or the engine
    // remains active. A deliberate close immediately disarms UI relaunch.
    internal static void Disarm(string profile, Process process) => Access(profile, null, (previous, _) =>
    {
        var entry = RequireIdentity(previous, process);
        return entry.Phase == Phase.Running ? entry with { Phase = Phase.Closed, Code = 0 } : entry;
    });

    internal static PilotUiStatus Observe(string profile, Process process, bool ready, TimeProvider? clock = null) =>
        Access(profile, clock, (previous, _) =>
        {
            var entry = RequireIdentity(previous, process);
            if (entry.Phase != Phase.Running) throw Invalid();
            if (process.HasExited || entry is { Failures.Length: 0, SafeMode: false }) return entry;
            var monitor = Health.GetValue(process, p => new Readiness(clock ?? TimeProvider.System));
            if (!monitor.Observe(ready) || process.HasExited) return entry;
            return entry with { SafeMode = false, ManualOnly = false, Failures = [] };
        });

    private static Entry RequireIdentity(Entry? entry, Process process)
    {
        _ = process.SafeHandle;
        if (entry is null || entry.Pid != process.Id || entry.Created != process.StartTime.ToFileTimeUtc())
            throw new InvalidDataException("The pilot UI process identity changed.");
        return entry;
    }

    private static bool IsLive(Entry entry)
    {
        Process process;
        try { process = Process.GetProcessById(entry.Pid); }
        catch (ArgumentException) { return false; }
        using (process)
        {
            // An access failure is ambiguous. Let it block any new launch.
            _ = process.SafeHandle;
            return !process.HasExited && process.StartTime.ToFileTimeUtc() == entry.Created;
        }
    }

    private static long[] Recent(Entry? entry, long now) =>
        entry?.Failures.Where(t => t > now - PilotEndpoint.CrashWindowSeconds).ToArray() ?? [];

    private static PilotUiStatus Describe(Entry? entry, long now, bool checkLive)
    {
        var running = entry?.Phase == Phase.Running;
        // A lost launcher cannot infer a crash from an absent PID. Require
        // explicit recovery, and keep the original identity for a late exit.
        var unknown = running && checkLive && !IsLive(entry!);
        var manual = unknown || entry?.ManualOnly == true;
        var failures = Recent(entry, now);
        var crash = entry?.Phase == Phase.Crash;
        var restart = crash && !manual && failures.Length > 0;
        var delay = restart ? 1 << (failures.Length - 1) : 0;
        var remaining = restart ? delay - Math.Clamp(now - failures[^1], 0, delay) : 0;
        return new(unknown || entry?.SafeMode == true, restart, failures.Length, entry?.Code,
            crash ? $"ui-exit-{entry!.Code:x8}" : null, entry?.Pid, entry?.Created, running && !unknown,
            TimeSpan.FromSeconds(remaining), manual, entry?.Phase == Phase.Logout);
    }

    private static PilotUiStatus Access(string profile, TimeProvider? clock,
        Func<Entry?, long, Entry>? update = null)
    {
        LocalCopyPilot.RequireProfile(profile);
        using var pin = FileRevision.HoldFolder(profile, FileRevision.Read(profile));
        var identity = PilotEndpoint.Identity(profile);
        var key = Encoding.UTF8.GetBytes("SumaFile.ui-lifetime.v1\0" + identity);
        var path = Path.Combine(profile, FileName);
        using var writer = new Mutex(false, @"Local\SumaFile.PilotUiLifetime." + identity);
        try
        {
            if (!writer.WaitOne(TimeSpan.FromSeconds(2))) throw new IOException("Pilot UI state is busy.");
        }
        catch (AbandonedMutexException) { }
        try
        {
            var now = (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();
            var previous = Read(path, key);
            var entry = update?.Invoke(previous, now) ?? previous;
            if (entry is not null && !ReferenceEquals(entry, previous))
            {
                var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(entry, Format), key,
                    DataProtectionScope.CurrentUser);
                if (bytes.Length > MaxBytes) throw Invalid();
                FileRevision.PublishPilotRecord(path, bytes);
            }
            return Describe(entry, now, checkLive: update is null);
        }
        finally { writer.ReleaseMutex(); }
    }

    private static Entry? Read(string path, byte[] key)
    {
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        using var file = FileRevision.OpenForViewing(path);
        if (file.Length is <= 0 or > MaxBytes) throw Invalid();
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        Entry? entry;
        try
        {
            var json = ProtectedData.Unprotect(bytes, key, DataProtectionScope.CurrentUser);
            entry = JsonSerializer.Deserialize<Entry>(json, Format);
        }
        catch (Exception e) when (e is CryptographicException or JsonException) { throw Invalid(); }
        if (entry is not { Version: 1, Pid: > 0, Created: > 0, Failures.Length: <= Limit }
            || entry.Failures.Any(t => t <= 0)
            || (entry.ManualOnly || entry.Failures.Length >= 2) && !entry.SafeMode
            || entry.Failures.Length == Limit && !entry.ManualOnly
            || ((entry.Phase, entry.Code) switch
            {
                (Phase.Running, null) or (Phase.Closed, 0) or (Phase.Logout, not null) => false,
                (Phase.Crash, not null and not 0) => entry.Failures.Length == 0,
                _ => true,
            })) throw Invalid();
        return entry;
    }

    private static InvalidDataException Invalid() => new("Invalid pilot UI lifetime record.");
}
