using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace SimpleFile.Core;

// Must match simplefile-service/src/writer_mode.rs. Ordinary windows can
// address arbitrary paths, including aliases outside their own profile.
// Use the account SID across sessions, independent of path or environment.
internal static class WriterModeGate
{
    private const uint Synchronize = 0x00100000;
    private enum Mode { Ordinary, Fixture, Background }
    private sealed record ProcessLease(SafeWaitHandle Mode, SafeWaitHandle Installation);
    private static ProcessLease? _process;

    // The last window can close before background work ends. Keep the
    // process handle rooted until Windows closes it on normal exit or crash.
    internal static void ProtectProcess(bool engine) => Protect(engine ? EnterEngine() : EnterOrdinary());
    internal static void ProtectBackground() => Protect(EnterBackground());

    private static void Protect(SafeWaitHandle lease)
    {
        try
        {
            var installation = EnterInstallation();
            if (Interlocked.CompareExchange(ref _process, new(lease, installation), null) is null) return;
            installation.Dispose();
            throw new InvalidOperationException("SumaFile writer mode was already selected.");
        }
        catch { lease.Dispose(); throw; }
    }

    internal static SafeWaitHandle EnterInstallation() => EnterInstallation(AppContext.BaseDirectory);

    internal static SafeWaitHandle EnterInstallation(string directory)
    {
        directory = Path.GetFullPath(directory);
        var key = FileRevision.InstallationKey(directory);
        var lease = CreateEventExW(IntPtr.Zero, key, 0, Synchronize);
        if (lease.IsInvalid)
        {
            var error = new Win32Exception(Marshal.GetLastPInvokeError());
            lease.Dispose();
            throw new IOException("Cannot open this installation. Wait for SumaFile maintenance to finish.", error);
        }
        try { RequireCompletedSetup(directory); return lease; }
        catch { lease.Dispose(); throw; }
    }

    // Setup's mutex disappears on a crash. Check the durable marker only
    // after joining the shared event, without following a final link.
    private static void RequireCompletedSetup(string directory)
    {
        const string repair = "Cannot confirm this installation. Run the signed SumaFile Setup again to repair it.";
        try { _ = File.GetAttributes(Path.Combine(directory, "SumaFile.Setup.pending")); }
        catch (FileNotFoundException) { return; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException(repair, e);
        }
        throw new IOException(repair);
    }

    internal static SafeWaitHandle EnterOrdinary()
    {
        var lease = Enter(Mode.Ordinary);
        try { BackgroundRelease.RequireOrdinary(); return lease; }
        catch { lease.Dispose(); throw; }
    }
    internal static SafeWaitHandle EnterEngine() => Enter(Mode.Fixture);
    internal static SafeWaitHandle EnterBackground() => Enter(Mode.Background);

    private static SafeWaitHandle Enter(Mode mode)
    {
        using var user = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        var sid = user.User?.Value ?? throw new IOException("Cannot identify the SumaFile account.");
        var name = @"Global\SumaFile.WriterMode.v1." + sid;
        // Windows atomically creates or joins an object of the same type.
        // The opposite type cannot open that name. No waiting, signalling,
        // thread ownership, process enumeration or stale lock cleanup.
        var lease = mode switch
        {
            Mode.Ordinary => CreateEventExW(IntPtr.Zero, name, 0, Synchronize),
            Mode.Fixture => CreateSemaphoreExW(IntPtr.Zero, 0, 1, name, 0, Synchronize),
            _ => CreateMutexExW(IntPtr.Zero, name, 0, Synchronize),
        };
        if (!lease.IsInvalid) return lease;
        var error = new Win32Exception(Marshal.GetLastPInvokeError());
        lease.Dispose();
        var advice = mode != Mode.Ordinary ? "Close other SumaFile modes and their running tasks."
            : "Stop background transfers from SumaFile --background-transfers and close the session.";
        throw new IOException($"Cannot join SumaFile writer mode. {advice} {error.Message}", error);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle CreateEventExW(IntPtr attributes, string name, uint flags, uint access);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle CreateMutexExW(IntPtr attributes, string name, uint flags, uint access);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle CreateSemaphoreExW(IntPtr attributes, int initial, int maximum, string name,
        uint flags, uint access);
}
