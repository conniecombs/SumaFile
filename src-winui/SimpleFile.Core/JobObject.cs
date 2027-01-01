using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SimpleFile.Core;

/// <summary>
/// Windows job object that kills the backend service when the host exits, while allowing
/// ShellExecute/Open With children (Notepad, viewers, players) out of the job so they survive SumaFile exit.
/// </summary>
public sealed class JobObject : IDisposable
{
    private const uint JOB_OBJECT_LIMIT_JOB_MEMORY = 0x00000200;
    internal const uint JOB_OBJECT_LIMIT_BREAKAWAY_OK = 0x00000800;
    internal const uint JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK = 0x00001000;
    internal const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    internal const uint DefaultLimitFlags =
        JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK;

    private IntPtr _handle;
    private bool _disposed;

    // Used only by the launch thread before publishing the new process.
    internal IntPtr HandleForLaunch => !_disposed ? _handle : throw new ObjectDisposedException(nameof(JobObject));

    private JobObject(IntPtr handle)
    {
        _handle = handle;
    }

    public static JobObject Create()
    {
        var job = TryCreate();
        if (job is null)
        {
            var error = Marshal.GetLastWin32Error();
            throw new InvalidOperationException(
                $"Failed to create a Windows job object for SumaFile's file service (Win32 error {error}). " +
                "Refusing to start an orphanable service process that would rely on PID polling.");
        }

        return job;
    }

    /// <summary>
    /// A job whose every descendant dies with it: kill-on-close without breakaway, so a plugin backend's own
    /// child processes (archivers, git, ssh) cannot silently leave the job and outlive SumaFile.
    /// </summary>
    public static JobObject CreateKillOnCloseOnly()
    {
        var job = TryCreate(JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE);
        if (job is null)
        {
            var error = Marshal.GetLastWin32Error();
            throw new InvalidOperationException(
                $"Failed to create a Windows job object for a SumaFile plugin backend (Win32 error {error}).");
        }

        return job;
    }

    public static JobObject? TryCreate() => TryCreate(DefaultLimitFlags);

    // Cap committed memory across the whole worker tree. No breakaway.
    internal static JobObject CreateBoundedWorker(nuint bytes)
    {
        ArgumentOutOfRangeException.ThrowIfZero(bytes);
        return TryCreate(JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_JOB_MEMORY, bytes)
            ?? throw new IOException("Cannot establish the worker memory limit.");
    }

    private static JobObject? TryCreate(uint limitFlags, nuint jobMemoryLimit = 0)
    {
        var handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = limitFlags,
            },
            JobMemoryLimit = jobMemoryLimit,
        };

        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, buffer, (uint)size))
            {
                CloseHandle(handle);
                return null;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return new JobObject(handle);
    }

    internal uint? TryGetLimitFlags()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryInformationJobObject(
                    _handle,
                    JobObjectExtendedLimitInformation,
                    buffer,
                    (uint)size,
                    out _))
            {
                return null;
            }

            var info = Marshal.PtrToStructure<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(buffer);
            return info.BasicLimitInformation.LimitFlags;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// Ties <paramref name="process"/> to the job, so that it ends with it. A process that has already ended
    /// cannot be tied to a job (Windows refuses, with "access denied") and needs none: nothing is left to orphan.
    /// </summary>
    public void Assign(Process process)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (TryAssign(process))
        {
            return;
        }

        var error = Marshal.GetLastWin32Error();
        if (HasEnded(process))
        {
            return;
        }

        throw new InvalidOperationException(
            $"Failed to assign SumaFile's file service (PID {process.Id}) to the job object (Win32 error {error}). " +
            "Refusing to leave an orphanable service process that would rely on PID polling.");
    }

    private static bool HasEnded(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Not known to have ended: the refusal stands.
            return false;
        }
    }

    public bool TryAssign(Process process)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            return AssignProcessToJobObject(_handle, process.Handle);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_handle != IntPtr.Zero)
        {
            CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }

    private const int JobObjectExtendedLimitInformation = 9;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int infoClass,
        IntPtr lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(
        IntPtr hJob,
        int infoClass,
        IntPtr lpJobObjectInfo,
        uint cbJobObjectInfoLength,
        out uint lpReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

#pragma warning disable CS0649 // Fields are populated for native interop.
    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
#pragma warning restore CS0649
}
