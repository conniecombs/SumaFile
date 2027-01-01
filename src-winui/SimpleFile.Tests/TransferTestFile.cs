using System.Security.Cryptography;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

// The load and desktop tests share large generated samples. Only retire a
// sample after its last assertion. Never clean a directory or a failed job.
internal sealed class TransferTestFile
{
    public string Source { get; }
    public long Bytes { get; }
    public string Revision { get; }
    public string Sha256 { get; }

    private TransferTestFile(string source, long bytes, string revision, string sha256)
        => (Source, Bytes, Revision, Sha256) = (source, bytes, revision, sha256);

    public static TransferTestFile Generate(string directory, string name, int bytes)
    {
        var source = Path.Combine(directory, name);
        var random = new Random(4031);
        var block = new byte[Math.Min(bytes, 1024 * 1024)];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        string identity;
        using (var file = File.Open(source, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            for (var remaining = bytes; remaining > 0;)
            {
                random.NextBytes(block);
                var count = Math.Min(block.Length, remaining);
                file.Write(block, 0, count);
                hash.AppendData(block, 0, count);
                remaining -= count;
            }
            file.Flush(true);
            identity = FileRevision.ReadIdentity(file);
        }
        var revision = FileRevision.Read(source);
        Assert.NotEmpty(identity);
        Assert.StartsWith(identity, revision, StringComparison.Ordinal);
        return new(source, bytes, revision, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private string Verify(string path)
    {
        using var file = FileRevision.OpenOrdinaryFile(path);
        Assert.True(FileRevision.IsPlainInventoryFile(file.SafeFileHandle));
        Assert.Equal(Bytes, file.Length);
        Assert.Equal(Sha256, Convert.ToHexString(SHA256.HashData(file)));
        var revision = FileRevision.ViewerVersion(file);
        Assert.NotEmpty(revision);
        return revision;
    }

    public void RetireCopy(string target, string publishedRevision)
    {
        Assert.Equal(Revision, Verify(Source));
        Assert.NotEqual(Revision, publishedRevision);
        Assert.Equal(publishedRevision, Verify(target));
        FileRevision.DeleteConfirmed(target, publishedRevision);
    }

    public void RetireSource()
    {
        Assert.Equal(Revision, Verify(Source));
        FileRevision.DeleteConfirmed(Source, Revision);
    }
}
