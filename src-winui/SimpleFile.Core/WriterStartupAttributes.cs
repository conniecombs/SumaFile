using System.ComponentModel;
using System.Runtime.InteropServices;

namespace SimpleFile.Core;

// CreateProcessW reads the attribute buffers during the call. Keep the
// arrays alive until after DeleteProcThreadAttributeList, including on error.
internal sealed class WriterStartupAttributes : IDisposable
{
    private const nuint HandleList = 0x20002, JobList = 0x2000d;
    private readonly List<IntPtr> _values = [];
    internal IntPtr Pointer { get; private set; }

    internal WriterStartupAttributes(IntPtr[] handles, JobObject? job)
    {
        var count = job is null ? 1 : 2;
        nuint size = 0;
        InitializeProcThreadAttributeList(IntPtr.Zero, count, 0, ref size);
        if (size == 0) throw new Win32Exception();
        var list = Marshal.AllocHGlobal(checked((nint)size));
        if (!InitializeProcThreadAttributeList(list, count, 0, ref size))
        {
            var error = new Win32Exception();
            Marshal.FreeHGlobal(list);
            throw error;
        }
        Pointer = list;
        try
        {
            Add(HandleList, handles);
            if (job is not null) Add(JobList, [job.HandleForLaunch]);
        }
        catch { Dispose(); throw; }
    }

    private void Add(nuint key, IntPtr[] handles)
    {
        var size = checked(handles.Length * IntPtr.Size);
        var data = Marshal.AllocHGlobal(size);
        _values.Add(data);
        Marshal.Copy(handles, 0, data, handles.Length);
        if (!UpdateProcThreadAttribute(Pointer, 0, key, data, (nuint)size, IntPtr.Zero, IntPtr.Zero))
            throw new Win32Exception();
    }

    public void Dispose()
    {
        if (Pointer == IntPtr.Zero) return;
        DeleteProcThreadAttributeList(Pointer);
        Pointer = IntPtr.Zero;
        foreach (var value in _values) Marshal.FreeHGlobal(value);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute, IntPtr value,
        nuint size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);
}
