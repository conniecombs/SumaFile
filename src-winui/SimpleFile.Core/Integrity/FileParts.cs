using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace SimpleFile.Core;

internal sealed record FilePartsResult(string Sha256, string? Output, string? Revision = null);
internal sealed record FilePartsProgress(string Step, int Part, double Percent);

/// <summary>Copy and hash a bounded block at a time. Read every staged
/// output back before publishing it, including when joining a plain set.</summary>
internal sealed class FileParts(FilePartsPlan plan, IProgress<FilePartsProgress>? progress, CancellationToken token)
{
    private const int Block = 1024 * 1024;
    private readonly Stopwatch _watch = new();
    private double _processed, _total;

    internal FilePartsResult Run(FilePartsDestination? target, bool acceptPlainSet = false, string? expected = null)
    {
        token.ThrowIfCancellationRequested();
        if (plan.Splitting && target is null) throw new InvalidDataException("Choose a folder for the parts.");
        if (expected is not null && !FilePartsPlan.IsDigest(expected))
            throw new InvalidDataException("Enter all 64 digits of the expected SHA-256.");
        if (!plan.Splitting && !plan.VerifiedSet && target is not null && !acceptPlainSet && expected is null)
            throw new InvalidDataException("Confirm the number of parts or enter the original file's SHA-256.");
        if (target?.Available is { } available && available < plan.Length)
            throw new IOException("The destination has less free space than the file size.");
        using var held = target is null ? null : FileRevision.HoldFolder(target.Folder, target.Revision);
        target?.Check();
        _processed = 0;
        _total = Math.Max(1, (double)plan.Length * (target is null ? 1 : 2));
        _watch.Reset();
        var buffer = ArrayPool<byte>.Shared.Rent(Block);
        try
        {
            if (target is null) return new(ReadSet(null, buffer, expected), null);
            using var stage = new PartsStage(target.Folder);
            if (plan.Source is not null)
            {
                var hash = Split(stage, plan.Source, buffer);
                stage.Publish(target, token);
                return new(hash, target.Output);
            }
            string digest = "";
            stage.Add("combined.tmp", file =>
            {
                digest = ReadSet(file, buffer, expected);
                VerifyOutput(file, digest, buffer, plan.Count);
            });
            return new(digest, target.Output, stage.PublishJoined(target, token));
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private string Split(PartsStage stage, PartInput entry, byte[] buffer)
    {
        using var input = entry.Open();
        using var full = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var hashes = new string[plan.Count];
        for (int i = 0; i < plan.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            stage.Add(plan.PartName(i), file =>
            {
                hashes[i] = StreamBytes(input, file, full, plan.SizeAt(i), buffer, i + 1, "Splitting");
                VerifyOutput(file, hashes[i], buffer, i + 1);
            });
        }
        var digest = Convert.ToHexStringLower(full.GetHashAndReset());
        var manifest = new PartManifest(PartManifest.Schema, plan.Name, plan.Length, plan.PartSize, digest, hashes);
        stage.Add(plan.Name + PartManifest.Extension, file =>
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(manifest, PartManifest.Json);
            file.Write(data);
            file.Flush(true);
            file.Position = 0;
            file.ReadExactly(buffer.AsSpan(0, data.Length));
            if (!buffer.AsSpan(0, data.Length).SequenceEqual(data)) throw new IOException("The saved manifest could not be verified.");
        });
        FileRevision.Require(entry.Path, entry.Revision);
        return digest;
    }

    private string ReadSet(FileStream? output, byte[] buffer, string? expected)
    {
        if (plan.Manifest is { } manifest) FileRevision.Require(manifest.Path, manifest.Revision);
        using var full = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int i = 0; i < plan.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var part = plan.Inputs[i];
            using var input = part.Open();
            var digest = StreamBytes(input, output, full, part.Length, buffer, i + 1, output is null ? "Checking" : "Joining");
            if (part.Digest is not null && !part.Digest.Equals(digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"SHA-256 mismatch in {Path.GetFileName(part.Path)}.");
        }
        var combined = Convert.ToHexStringLower(full.GetHashAndReset());
        if (plan.Digest is not null && !plan.Digest.Equals(combined, StringComparison.OrdinalIgnoreCase)
            || expected is not null && !expected.Equals(combined, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The combined SHA-256 differs from the expected file.");
        token.ThrowIfCancellationRequested();
        return combined;
    }

    private void VerifyOutput(FileStream file, string digest, byte[] buffer, int number)
    {
        token.ThrowIfCancellationRequested();
        file.Flush(flushToDisk: true);
        file.Position = 0;
        var saved = StreamBytes(file, null, null, file.Length, buffer, number, "Checking saved bytes");
        if (saved != digest) throw new IOException("The saved data did not match the source.");
    }

    private string StreamBytes(FileStream input, FileStream? output, IncrementalHash? full,
        long remaining, byte[] buffer, int number, string step)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            var span = buffer.AsSpan(0, (int)Math.Min(remaining, Block));
            input.ReadExactly(span);
            hash.AppendData(span);
            full?.AppendData(span);
            output?.Write(span);
            remaining -= span.Length;
            _processed += span.Length;
            if (!_watch.IsRunning || _watch.ElapsedMilliseconds >= 80)
            {
                progress?.Report(new(step, number, Math.Min(100, 100 * _processed / _total)));
                _watch.Restart();
            }
        }
        token.ThrowIfCancellationRequested();
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
