using System.Security.Cryptography;
using System.Text;

namespace SimpleFile.Core;

// The service compares this inventory before starting Setup. Only the
// digest crosses the pipe. No source or destination is opened or exported.
internal sealed class UpdateTransferInventory(string data)
{
    private readonly SortedDictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private long _remaining = TransferStorage.MaxIdentities * 256L * 1024;

    internal FileStream Pin(string path)
    {
        var file = FileRevision.OpenOrdinaryFile(path);
        try
        {
            if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle) || file.Length > 128L * 1024 * 1024
                || (_remaining -= file.Length) < 0)
                throw new InvalidDataException(UpdateTransferCheckpoint.Unavailable);
            var relative = Path.GetRelativePath(data, path).Replace('\\', '/');
            if (!_files.TryAdd(relative, SHA256.HashData(file)))
                throw new InvalidDataException(UpdateTransferCheckpoint.Unavailable);
            file.Position = 0;
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    // Canonical ASCII relative names, a NUL delimiter and 32 raw bytes.
    // Include the stopped owner's records as well as its databases.
    internal void IncludeOwner(string profile)
    {
        foreach (var name in new[] { "local-copy.owner", PilotEndpoint.RecordName, BackgroundRelease.Release })
        {
            var path = Path.Combine(profile, name);
            if (!LocalCopyScope.Vacant(path)) Pin(path).Dispose();
        }
    }

    internal string Digest()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("SumaFile update transfers v1\0"u8);
        foreach (var (name, digest) in _files)
        {
            hash.AppendData(Encoding.ASCII.GetBytes(name + "\0"));
            hash.AppendData(digest);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
