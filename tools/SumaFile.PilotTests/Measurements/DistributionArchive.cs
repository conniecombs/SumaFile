using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core;
using static SimpleFile.Tests.DeltaBlocks;
using static SimpleFile.Tests.ReleaseDeltaMeasurements;

namespace SimpleFile.Tests;

// Test-only aggregate of the same per-file entries used by the pilot.
// The format is deliberately rejected by activation. Never import a key.
internal sealed class DistributionArchive : IDisposable
{
    internal const string Format = "sumafile/distribution-rehearsal/v1";
    internal const int MaxIndex = 8 << 20;
    private readonly string _run;
    private readonly List<Body> _bodies = [];

    internal DistributionArchive(string run, Inventories inputs)
    {
        _run = run;
        var files = inputs.Candidate.Files;
        if (files.Length is 0 or > 4096 || files.Any(f => f.Bytes is < 0 or > PilotInventory.MaxFile) ||
            files.Sum(f => f.Bytes) > 1L << 30)
            throw new InvalidDataException("Distribution exceeds the offline rehearsal budget.");
        var required = 7 * (2 * files.Sum(f => f.Bytes) + files.Length * 65536L) + (256L << 20);
        if (new DriveInfo(Path.GetPathRoot(run)!).AvailableFreeSpace < required)
            throw new IOException("Insufficient free space for seven separate reconstruction trees.");
        try
        {
            Add("full", null);
            foreach (var comparison in inputs.Direct)
            {
                Add("whole", comparison.Baseline.Sha256);
                Add("delta", comparison.Baseline.Sha256);
            }
        }
        catch { Dispose(); throw; }

        void Add(string kind, string? prior) =>
            _bodies.Add(new(Path.Combine(run, $"body-{_bodies.Count}.bin"), kind, prior));
    }

    internal static Block Raw(Input input) => new(new(input.Entry.Path, "raw", input.Bytes.Length,
        input.Entry.Sha256), input.Bytes);

    internal void AddFull(Block block) => _bodies[0].Append(block);

    internal void AddChanged(int baseline, Block whole, Block selected)
    {
        _bodies[1 + 2 * baseline].Append(whole);
        _bodies[2 + 2 * baseline].Append(selected);
    }

    internal byte[] Seal(string inventoryDigest)
    {
        // The index binds the complete target and each predecessor via
        // the exact first scan, plus every entry and ordered body digest.
        var index = new PilotBundleManifest(Format, inventoryDigest, _bodies.Select(b => b.Finish()).ToArray());
        var manifest = JsonSerializer.SerializeToUtf8Bytes(index);
        if (manifest.Length > MaxIndex) throw new InvalidDataException("Oversized rehearsal index.");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pin = key.ExportSubjectPublicKeyInfo();
        Write("replay.json", manifest);
        Write("replay.spki", pin);
        Write("replay.sig", key.SignData(manifest, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        return pin;

        void Write(string name, byte[] content)
        {
            using var file = FileRevision.CreateReport(Path.Combine(_run, name));
            file.Write(content);
            file.Flush(flushToDisk: true);
        }
    }

    public void Dispose()
    {
        foreach (var body in _bodies) body.Dispose();
    }

    private sealed class Body(string path, string kind, string? prior) : IDisposable
    {
        private readonly FileStream _file = FileRevision.CreateReport(path);
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly List<PilotChunk> _chunks = [];

        internal void Append(Block block)
        {
            _file.Write(block.Bytes);
            _hash.AppendData(block.Bytes);
            _chunks.Add(block.Chunk);
        }

        internal PilotBundle Finish()
        {
            _file.Flush(flushToDisk: true);
            var length = _file.Position;
            _file.Dispose();
            return new(kind, prior, length, Convert.ToHexStringLower(_hash.GetHashAndReset()), [.. _chunks]);
        }

        public void Dispose()
        {
            _file.Dispose();
            _hash.Dispose();
        }
    }
}
