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
    private static SafeWaitHandle? _process;

    // The last window can close before background work ends. Keep the
    // process handle rooted until Windows closes it on normal exit or crash.
    internal static void ProtectProcess(bool engine)
    {
        var lease = Enter(engine);
        if (Interlocked.CompareExchange(ref _process, lease, null) is null) return;
        lease.Dispose();
        throw new InvalidOperationException("SumaFile writer mode was already selected.");
    }

    internal static SafeWaitHandle EnterOrdinary() => Enter(engine: false);
    internal static SafeWaitHandle EnterEngine() => Enter(engine: true);

    private static SafeWaitHandle Enter(bool engine)
    {
        using var user = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        var sid = user.User?.Value ?? throw new IOException("Cannot identify the SumaFile account.");
        var name = @"Global\SumaFile.WriterMode.v1." + sid;
        // Windows atomically creates or joins an object of the same type.
        // The opposite type cannot open that name. No waiting, signalling,
        // thread ownership, process enumeration or stale lock cleanup.
        var lease = engine
            ? CreateSemaphoreExW(IntPtr.Zero, 0, 1, name, 0, Synchronize)
            : CreateEventExW(IntPtr.Zero, name, 0, Synchronize);
        if (!lease.IsInvalid) return lease;
        var error = new Win32Exception(Marshal.GetLastPInvokeError());
        lease.Dispose();
        var advice = engine ? "Close ordinary SumaFile windows and their running tasks."
            : "Close the SumaFile engine session and its running tasks.";
        throw new IOException($"Cannot join SumaFile writer mode. {advice} {error.Message}", error);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle CreateEventExW(IntPtr attributes, string name, uint flags, uint access);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle CreateSemaphoreExW(IntPtr attributes, int initial, int maximum, string name,
        uint flags, uint access);
}
