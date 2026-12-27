using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SimpleFile.Core;

// CreateProcess performs the handoff before the first instruction. No
// "started but not registered" state, PID lookup or suspended orphan.
// Disposing an independent workflow process releases only our wait handle.
internal sealed class WriterChild : WaitHandle
{
    private static readonly object LaunchLock = new();
    internal int Id { get; }
    internal bool HasExited => WaitOne(0);
    internal int ExitCode => HasExited && GetExitCodeProcess(SafeWaitHandle, out var code)
        ? code : throw new InvalidOperationException("Cannot read the writer's exit code.");

    private WriterChild(ChildInfo child)
    {
        SafeWaitHandle = new(child.Process, ownsHandle: true);
        Id = child.ProcessId;
        CloseHandle(child.Thread);
    }

    internal async Task WaitForExitAsync(CancellationToken token)
    {
        if (HasExited) return;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = ThreadPool.RegisterWaitForSingleObject(this, (_, _) => done.TrySetResult(),
            null, Timeout.Infinite, executeOnlyOnce: true);
        try { await done.Task.WaitAsync(token).ConfigureAwait(false); }
        finally { wait.Unregister(null); }
    }

    internal static WriterChild Start(ProcessStartInfo start, JobObject? job = null,
        SafeHandle? input = null, SafeHandle? error = null)
    {
        using var mode = WriterModeGate.EnterOrdinary();
        using var installation = WriterModeGate.EnterInstallation();
        var line = WriterCommandLine.Build(start);
        var environment = WriterCommandLine.EnvironmentBlock(start);
        if ((job is not null) != (input is not null) || (job is not null) != (error is not null))
            throw new ArgumentException("Only a contained backend can redirect writer streams.");

        // Never mark the long-lived originals inheritable. Only the handles
        // in this call's allowlist can reach this writer. Both gate handles
        // were opened with SYNCHRONIZE only.
        lock (LaunchLock)
        {
            using var account = Copy(mode);
            using var folder = Copy(installation);
            using var read = input is null ? null : Copy(input);
            using var write = error is null ? null : Copy(error);
            using var sink = job is null ? null : CreateFileW("NUL", 0x40000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (sink?.IsInvalid == true) throw new Win32Exception();
            using var output = sink is null ? null : Copy(sink);
            using var attrs = new WriterStartupAttributes(job is null ? [account.Raw, folder.Raw] :
                [account.Raw, folder.Raw, read!.Raw, write!.Raw, output!.Raw], job);
            var info = new Startup
            {
                Size = Marshal.SizeOf<Startup>(), Attributes = attrs.Pointer,
                Flags = job is null ? 0 : 0x100, // STARTF_USESTDHANDLES
                Input = read?.Raw ?? 0, Output = output?.Raw ?? 0, Error = write?.Raw ?? 0,
            };
            const int extended = 0x80000, unicode = 0x400, noWindow = 0x08000000;
            if (!CreateProcessW(start.FileName, line, 0, 0, true,
                extended | unicode | (start.CreateNoWindow ? noWindow : 0), environment,
                string.IsNullOrEmpty(start.WorkingDirectory) ? null : start.WorkingDirectory, ref info, out var result))
                throw new Win32Exception();
            return new WriterChild(result);
        }
    }

    private sealed class Inherited(IntPtr handle) : IDisposable
    {
        internal IntPtr Raw => handle;
        public void Dispose() => CloseHandle(handle);
    }

    private static Inherited Copy(SafeHandle handle)
    {
        var current = GetCurrentProcess();
        if (!DuplicateHandle(current, handle, current, out var copy, 0, true, 2)) throw new Win32Exception();
        return new(copy);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Startup
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedSize;
        public IntPtr ReservedData, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ChildInfo
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder command, IntPtr processAttrs,
        IntPtr threadAttrs, bool inherit, int flags, [In] char[] environment, string? directory,
        ref Startup startup, out ChildInfo result);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr attributes,
        uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(IntPtr source, SafeHandle value, IntPtr target, out IntPtr copy,
        uint access, bool inherit, uint options);
    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(SafeWaitHandle process, out int code);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
