using System.Buffers.Binary;

namespace SimpleFile.Ipc;

public static class FrameCodec
{
    public static byte[] Encode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length > Protocol.MaxFrameBytes)
        {
            throw new InvalidOperationException($"IPC frame exceeds {Protocol.MaxFrameBytes} bytes.");
        }

        var frame = new byte[4 + payload.Length];
        BitConverter.TryWriteBytes(frame.AsSpan(0, 4), (uint)payload.Length);
        payload.CopyTo(frame.AsSpan(4));
        return frame;
    }

    public const uint MaxTransferRequestBytes = 4 * Protocol.MaxFrameBytes;
    private const int TransferPartBytes = 8 * 1024 * 1024;

    /// <summary>Consecutive SFT1 frames containing a single UTF-8 copy or move request.</summary>
    public static IEnumerable<byte[]> EncodeTransferRequest(byte[] payload)
    {
        if (payload.Length == 0 || payload.Length > MaxTransferRequestBytes)
            throw new ArgumentOutOfRangeException(nameof(payload));
        for (var offset = 0; offset < payload.Length; offset += TransferPartBytes)
        {
            var count = Math.Min(TransferPartBytes, payload.Length - offset);
            var frame = new byte[16 + count];
            BinaryPrimitives.WriteInt32LittleEndian(frame, 12 + count);
            "SFT1"u8.CopyTo(frame.AsSpan(4));
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(8), payload.Length);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(12), offset);
            payload.AsSpan(offset, count).CopyTo(frame.AsSpan(16));
            yield return frame;
        }
    }

    public static uint DecodeLength(ReadOnlySpan<byte> header)
    {
        if (header.Length < 4)
        {
            throw new InvalidOperationException("IPC frame header is truncated.");
        }

        var length = BitConverter.ToUInt32(header);
        if (length > Protocol.MaxFrameBytes)
        {
            throw new InvalidOperationException($"IPC frame length {length} exceeds {Protocol.MaxFrameBytes}.");
        }

        return length;
    }
}
