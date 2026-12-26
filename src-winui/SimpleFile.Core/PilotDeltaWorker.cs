using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SimpleFile.Core;

// An uncertain worker lifetime must block publication, including fallback.
internal sealed class PilotDeltaExitUnknown(Exception? cause = null)
    : Exception("Cannot confirm delta worker exit.", cause);

internal sealed record PilotWorkerUsage(double CpuMs, long? PeakWorkingSetBytes);

// Fixture-only codec. The caller owns both file inventories and verifies the
// reconstructed hash. The disposable worker receives bytes and lengths only.
internal static class PilotDeltaWorker
{
    internal const string Executable = "sumafile-pilot-delta.exe";
    internal const int MaxBytes = 8 * 1024 * 1024;

    internal static byte[] Encode(PilotGeneration build, byte[] basis, byte[] target, CancellationToken ct = default) =>
        Run(build, basis, target, target.Length, true, ct);

    internal static byte[] Decode(PilotGeneration build, byte[] basis, byte[] patch, int targetLength,
        CancellationToken ct = default, Action<PilotWorkerUsage>? measure = null) =>
        Run(build, basis, patch, targetLength, false, ct, measure);

    internal static byte[] DecodeNext(PilotGeneration build, byte[] basis, byte[] patch, int targetLength,
        CancellationToken ct, Action<PilotWorkerUsage>? measure = null) =>
        Run(build, basis, patch, targetLength, false, ct, measure, next: true);

    internal static void ProbeNext(PilotGeneration build, CancellationToken ct)
    {
        // The separately pinned worker must read frames produced by the old one.
        var basis = new byte[131073];
        new Random(821).NextBytes(basis);
        var target = (byte[])basis.Clone();
        target[126] ^= 73;
        var patch = Encode(build, basis, target, ct);
        if (!DecodeNext(build, basis, patch, target.Length, ct).AsSpan().SequenceEqual(target))
            throw new InvalidDataException("Delta worker compatibility probe failed.");
    }

    private static byte[] Run(PilotGeneration build, byte[] basis, byte[] payload, int targetLength,
        bool encode, CancellationToken ct, Action<PilotWorkerUsage>? measure = null, bool next = false)
    {
        ct.ThrowIfCancellationRequested();
        if (!build.HasDelta || basis.Length is <= 0 or > MaxBytes || payload.Length is <= 0 or > MaxBytes ||
            targetLength is <= 0 or > MaxBytes)
            throw new InvalidDataException("Missing delta worker or unsupported size.");

        if (next && build.NextWorkerDigest is null)
            throw new InvalidDataException("The next worker is not pinned.");
        var directory = next ? Path.Combine(build.Root, "worker-next") : build.Root;
        var start = new ProcessStartInfo(Path.Combine(directory, Executable))
        {
            ArgumentList = { encode ? "encode" : "decode" },
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        start.Environment.Clear();
        start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment["TEMP"] = start.Environment["TMP"] = Path.GetTempPath();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var job = JobObject.CreateBoundedWorker(128 * 1024 * 1024);
            using var child = Process.Start(start) ?? throw new IOException("Cannot launch the delta worker.");
            var assigned = false;
            try
            {
                if (!job.TryAssign(child)) throw new IOException("Cannot contain the delta worker.");
                assigned = true;
                child.PriorityClass = ProcessPriorityClass.BelowNormal;
                var image = new char[start.FileName.Length + 1];
                var length = (uint)image.Length;
                if (!QueryFullProcessImageNameW(child.SafeHandle, 0, image, ref length) ||
                    !start.FileName.Equals(new string(image, 0, (int)length), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Cannot verify the delta worker image.");

                // Closing the private job interrupts blocked anonymous pipe I/O.
                using var stop = deadline.Token.Register(job.Dispose);
                var result = Exchange(child, basis, payload, targetLength, encode, deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                if (measure is not null)
                {
                    var size = (uint)Marshal.SizeOf<MemoryCounters>();
                    var ok = K32GetProcessMemoryInfo(child.SafeHandle, out var counters, size);
                    measure(new(child.TotalProcessorTime.TotalMilliseconds,
                        ok && counters.PeakWorkingSet > 0 ? (long)counters.PeakWorkingSet : null));
                }
                return result;
            }
            finally
            {
                job.Dispose();
                try
                {
                    if (!assigned && !child.HasExited) child.Kill();
                    if (!child.WaitForExit(1000)) throw new PilotDeltaExitUnknown();
                }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException)
                { throw new PilotDeltaExitUnknown(error); }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidDataException
            or Win32Exception or InvalidOperationException)
        {
            ct.ThrowIfCancellationRequested();
            if (deadline.IsCancellationRequested) throw new TimeoutException("Delta worker timed out.", e);
            if (e is Win32Exception or InvalidOperationException) throw new IOException("Delta worker unavailable.", e);
            throw;
        }
    }

    private static byte[] Exchange(Process child, byte[] basis, byte[] payload, int targetLength, bool encode,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Span<byte> header = stackalloc byte[16];
        "SFD1"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], basis.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], payload.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], targetLength);
        using var output = child.StandardOutput.BaseStream;
        using var error = child.StandardError.BaseStream;
        using (var writer = child.StandardInput)
        {
            writer.BaseStream.Write(header);
            writer.BaseStream.Write(basis);
            writer.BaseStream.Write(payload);
        }

        // The helper consumes the complete request before producing a frame.
        // Read before waiting for exit so large results cannot fill the pipe.
        var result = new byte[encode ? MaxBytes : targetLength];
        var count = output.ReadAtLeast(result, result.Length, throwOnEndOfStream: false);
        if (count == 0 || (!encode && count != targetLength) || output.ReadByte() != -1 ||
            !child.WaitForExit(10_000) || child.ExitCode != 0 || error.ReadByte() != -1)
            throw new InvalidDataException("Delta worker refused the input or returned an invalid result.");
        return count == result.Length ? result : result[..count];
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags,
        [Out] char[] path, ref uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryCounters
    {
        internal uint Size, PageFaults;
        internal nuint PeakWorkingSet, WorkingSet, PeakPaged, Paged, PeakNonPaged, NonPaged, Pagefile, PeakPagefile;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool K32GetProcessMemoryInfo(SafeProcessHandle process, out MemoryCounters counters, uint size);
}
