using System.Buffers;
using System.Security.Cryptography;

namespace SimpleFile.Core;

/// <summary>Bounded-memory digest of the unnamed data stream. Existing callers use SHA-256.</summary>
internal static class FileDigest
{
    public static string Read(FileStream stream, CancellationToken token, Action<long>? progress = null, HashAlgorithmName? algorithm = null)
    {
        token.ThrowIfCancellationRequested();
        var size = stream.Length;
        using var hash = IncrementalHash.CreateHash(algorithm ?? HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Clamp(size, 4096, 512 * 1024));
        try
        {
            long total = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = stream.Read(buffer, 0, Math.Min(buffer.Length, 512 * 1024));
                if (read == 0) break;
                hash.AppendData(buffer, 0, read);
                total += read;
                progress?.Invoke(total);
            }
            token.ThrowIfCancellationRequested();
            if (size != total || stream.Length != size) throw new IOException("The file changed during verification.");
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
