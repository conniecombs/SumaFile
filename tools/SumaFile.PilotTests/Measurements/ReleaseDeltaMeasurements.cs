using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;
using static SimpleFile.Tests.DeltaBlocks;

namespace SimpleFile.Tests;

// Opt-in measurements. Only the optional reconstruction uses an ephemeral
// fixture signer. No executable from the four distributions is launched.
public sealed class ReleaseDeltaMeasurements
{
    internal sealed record Entry(string Path, long Bytes, string Sha256);
    internal sealed record Tree(string Sha256, Entry[] Files);
    internal sealed record Comparison(Tree Baseline, long WholeFile);
    internal sealed record Inventories(int Format, Tree Candidate, Comparison[] Direct);
    private sealed record FileCost(string Path, long Bytes, long WholeCost, long? PatchCost,
        string Choice, double? DecodeMs = null, PilotWorkerUsage? Worker = null, int DecoderRuns = 0)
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
        var segmented = Required("SUMAFILE_DELTA_SEGMENTED") switch
        {
            "0" => false, "1" => true, _ => throw new InvalidDataException("Unexpected measurement mode."),
        };
        using var archive = Required("SUMAFILE_DELTA_RECONSTRUCT") switch
        {
            "0" => null,
            "1" => new DistributionArchive(run, report),
            _ => throw new InvalidDataException("Unexpected reconstruction mode."),
        };
        var result = Compare(build, roots, report.Direct, report.Candidate, segmented, archive);
        if (archive is not null)
        {
            var digest = PilotInventory.Fingerprint(source);
            var key = archive.Seal(digest);
            DistributionReplay.Restore(run, build, roots, report, digest, key);
        }
        using var output = new FileStream(Path.Combine(run, "measurements.pending"), FileMode.CreateNew);
        JsonSerializer.Serialize(output, result, Json);
    }

    private static object Compare(PilotGeneration build, string[] roots, Comparison[] direct, Tree candidate,
        bool segmented, DistributionArchive? archive)
    {
        var max = segmented ? PilotPatchSegments.MaxFile : PilotDeltaWorker.MaxBytes;
        var old = direct.Select(row => row.Baseline.Files.ToDictionary(f => f.Path, StringComparer.Ordinal)).ToArray();
        var rows = direct.Select(_ => new List<FileCost>()).ToArray();
        var full = new List<FileCost>();
        foreach (var entry in candidate.Files)
        {
            var current = entry.Bytes > 0 && entry.Bytes <= max ? Read(roots[3], entry) : null;
            var whole = current is null ? null : CheckedWhole(current);
            var cost = new FileCost(entry.Path, entry.Bytes, whole?.Cost ?? entry.Bytes, null, whole is null ? "raw" : "whole");
            full.Add(cost);
            if (archive is not null)
            {
                whole ??= DistributionArchive.Raw(Read(roots[3], entry));
                archive.AddFull(whole);
            }
            for (var i = 0; i < old.Length; i++)
            {
                old[i].TryGetValue(entry.Path, out var prior);
                if (entry == prior) continue;
                Block? selected = null;
                rows[i].Add(prior is not null && (Eligible(prior.Bytes, entry.Bytes) ||
                    segmented && PilotPatchSegments.Eligible(prior.Bytes, entry.Bytes))
                    ? Measure(build, Read(roots[i], prior), current!, whole!, cost, out selected) : cost);
                archive?.AddChanged(i, whole!, selected ?? whole!);
            }
        }
        return new
        {
            format = segmented ? 2 : 1, releaseQualified = false, generation = build.Digest,
            unit = "file body plus pilot entry bytes, raw bytes outside limits",
            candidate.Sha256, fullCost = full.Sum(f => f.WholeCost), full, reconstructed = archive is not null,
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

    private static FileCost Measure(PilotGeneration build, Input prior, Input current, Block whole, FileCost cost,
        out Block selected)
    {
        // A failed worker must not masquerade as a patch rejected on price.
        var patch = Encode(build, prior, current);
        var watch = Stopwatch.StartNew();
        var runs = new List<PilotWorkerUsage>();
        VerifyPatch(build, prior, current, patch, runs.Add);
        watch.Stop();
        Assert.NotEmpty(runs);
        Assert.All(runs, run => Assert.True(run.PeakWorkingSetBytes > 0));
        var prefer = PreferPatch(whole, patch);
        selected = prefer ? patch : whole;
        return cost with
        {
            PatchCost = patch.Cost, Choice = prefer ? "delta" : "whole",
            DecodeMs = watch.Elapsed.TotalMilliseconds, DecoderRuns = runs.Count,
            Worker = new(runs.Sum(run => run.CpuMs), runs.Max(run => run.PeakWorkingSetBytes))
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

    internal static Input Read(string root, Entry item)
    {
        if (item.Path.Split('/').Any(part => !AdvancedRename.IsValidFileName(part)))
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
