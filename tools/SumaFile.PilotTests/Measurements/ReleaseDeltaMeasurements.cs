using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;
using static SimpleFile.Tests.DeltaBlocks;

namespace SimpleFile.Tests;

// Opt-in file measurements only. No installation, signing, bundle creation or
// launch of any executable from the four distribution trees.
public sealed class ReleaseDeltaMeasurements
{
    private sealed record Entry(string Path, long Bytes, string Sha256);
    private sealed record Tree(string Sha256, Entry[] Files);
    private sealed record Comparison(Tree Baseline, long WholeFile);
    private sealed record Inventories(int Format, Tree Candidate, Comparison[] Direct);
    private sealed record FileCost(string Path, long Bytes, long WholeCost, long? PatchCost,
        string Choice, double? DecodeMs = null, PilotWorkerUsage? Worker = null)
    {
        public long SelectedCost => Choice == "delta" ? PatchCost!.Value : WholeCost;
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public void CompareThreeDistributionTrees()
    {
        var run = Required("SUMAFILE_DELTA_RUN");
        PilotInventory.CheckDirectory(run);
        var roots = JsonSerializer.Deserialize<string[]>(Required("SUMAFILE_DELTA_TREES"))!;
        Assert.Equal(4, roots.Length);
        foreach (var root in roots) PilotInventory.CheckDirectory(root);
        using var build = new PilotGeneration(Required("SUMAFILE_ENGINE_TEST_ROOT"));
        Assert.True(build.HasDelta);
        using var source = FileRevision.OpenOrdinaryFile(Path.Combine(run, "inventories.json"));
        Assert.Equal(Required("SUMAFILE_DELTA_INPUT_HASH"), PilotInventory.Fingerprint(source));
        source.Position = 0;
        var report = JsonSerializer.Deserialize<Inventories>(source, Json)!;
        Assert.Equal(2, report.Format);
        Assert.Equal(3, report.Direct.Length);
        var result = Compare(build, roots, report.Direct, report.Candidate);
        using var output = new FileStream(Path.Combine(run, "measurements.pending"), FileMode.CreateNew);
        JsonSerializer.Serialize(output, result, Json);
    }

    private static object Compare(PilotGeneration build, string[] roots, Comparison[] direct, Tree candidate)
    {
        var old = direct.Select(row => row.Baseline.Files.ToDictionary(f => f.Path, StringComparer.Ordinal)).ToArray();
        var rows = direct.Select(_ => new List<FileCost>()).ToArray();
        var full = new List<FileCost>();
        foreach (var entry in candidate.Files)
        {
            // A large file would use ordinary delivery, never a larger worker.
            var current = entry.Bytes is > 0 and <= PilotDeltaWorker.MaxBytes ? Read(roots[3], entry) : null;
            var whole = current is null ? null : CheckedWhole(current);
            var cost = new FileCost(entry.Path, entry.Bytes, whole?.Cost ?? entry.Bytes, null, whole is null ? "raw" : "whole");
            full.Add(cost);
            for (var i = 0; i < old.Length; i++)
            {
                old[i].TryGetValue(entry.Path, out var prior);
                if (entry == prior) continue;
                rows[i].Add(prior is not null && Eligible(prior.Bytes, entry.Bytes)
                    ? Measure(build, Read(roots[i], prior), current!, whole!, cost) : cost);
            }
        }
        return new
        {
            format = 1, releaseQualified = false, generation = build.Digest,
            unit = "file body plus pilot entry bytes, raw bytes outside limits",
            candidate.Sha256, fullCost = full.Sum(f => f.WholeCost), full,
            direct = rows.Select((files, i) =>
            {
                Assert.Equal(direct[i].WholeFile, files.Sum(f => f.Bytes));
                if (!files.Any(f => f.PatchCost.HasValue))
                    throw new InvalidDataException($"Baseline {i + 1} had no eligible delta pairs.");
                return new
                {
                    baseline = direct[i].Baseline.Sha256, direct[i].WholeFile,
                    rawBytes = files.Where(f => f.Choice == "raw").Sum(f => f.Bytes),
                    wholeCost = files.Sum(f => f.WholeCost), selectedCost = files.Sum(f => f.SelectedCost),
                    attempted = files.Count(f => f.PatchCost.HasValue), chosen = files.Count(f => f.Choice == "delta"), files
                };
            }).ToArray()
        };
    }

    private static FileCost Measure(PilotGeneration build, Input prior, Input current, Block whole, FileCost cost)
    {
        // A failed worker must not masquerade as a patch rejected on price.
        var patch = Encode(build, prior, current);
        var watch = Stopwatch.StartNew();
        PilotWorkerUsage? usage = null;
        VerifyPatch(build, prior, current, patch, measured => usage = measured);
        watch.Stop();
        Assert.NotNull(usage);
        return cost with
        {
            PatchCost = patch.Cost, Choice = PreferPatch(whole, patch) ? "delta" : "whole",
            DecodeMs = watch.Elapsed.TotalMilliseconds, Worker = usage
        };
    }

    private static Block CheckedWhole(Input current)
    {
        var block = Compress(current);
        using var decoder = new BrotliDecoder();
        var bytes = new byte[current.Bytes.Length];
        if (decoder.Decompress(block.Bytes, bytes, out var consumed, out var written) != OperationStatus.Done ||
            consumed != block.Bytes.Length || written != bytes.Length || !bytes.AsSpan().SequenceEqual(current.Bytes))
            throw new InvalidDataException("Whole file round trip failed.");
        return block;
    }

    private static Input Read(string root, Entry item)
    {
        if (item.Path.Split('/').Any(part => part is "" or "." or ".." || part.IndexOfAny(['\\', ':']) >= 0))
            throw new InvalidDataException("Invalid relative inventory path.");
        var entry = new PilotInventoryEntry("file", item.Path.Replace('/', '\\'), item.Bytes, item.Sha256);
        PilotInventory.CheckDirectory(Path.GetDirectoryName(Path.Combine(root, entry.Path))!);
        using var file = PilotInventory.OpenChecked(root, entry);
        var bytes = new byte[checked((int)item.Bytes)];
        file.ReadExactly(bytes);
        return new(entry with { Path = item.Path }, bytes);
    }

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException("Missing " + name);
}
