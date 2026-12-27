using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SimpleFile.Core;

// A user can detach a workflow program, cancel a wait or close the window.
// A backend can also outlive the window while its job is shutting down.
// Each directly launched process keeps its own reference to the mode gate.
internal static class WriterChild
{
    internal static void Start(Process process)
    {
        if (process.StartInfo.UseShellExecute)
            throw new InvalidOperationException("A writer must be launched directly.");

        using var gate = WriterModeGate.EnterOrdinary();
        using var installation = WriterModeGate.EnterInstallation();
        if (!process.Start())
            throw new IOException($"Could not launch {process.StartInfo.FileName}.");

        // Use the handle from this launch, never reopen a PID. The copy is
        // valid only in the child and Windows closes it on process exit.
        // Do not enable ambient inheritance or pass gate modification rights.
        const uint synchronize = 0x00100000;
        if (DuplicateHandle(GetCurrentProcess(), gate, process.SafeHandle, out _, synchronize, false, 0)
            && DuplicateHandle(GetCurrentProcess(), installation, process.SafeHandle, out _, synchronize, false, 0))
            return;

        var error = Marshal.GetLastWin32Error();
        // A short-lived program can finish before handle duplication.
        if (!process.HasExited)
            throw new IOException($"Started {process.StartInfo.FileName} but could not register it as a writer " +
                $"(Windows error {error}). Close the program before switching transfer modes.");
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr source, SafeWaitHandle gate, SafeProcessHandle child,
        out IntPtr copy, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
}
