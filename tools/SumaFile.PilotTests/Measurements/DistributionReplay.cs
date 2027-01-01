using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core;
using static SimpleFile.Tests.ReleaseDeltaMeasurements;

namespace SimpleFile.Tests;

// Read the signed representation without consulting the candidate directory.
// Each baseline starts from its own independently scanned files.
internal static class DistributionReplay
{
    private sealed record Result(string Kind, string? Base, long BodyBytes, int Entries, int Reused,
        int DecoderRuns, double RestoreMs, double WorkerCpuMs, long WorkerPeakBytes);

    internal static void Restore(string run, PilotGeneration build, string[] roots, Inventories report,
        string digest, byte[] pin)
    {
        using var directory = PilotInventory.PinFolder(run);
        var index = PilotInventory.Verify<PilotBundleManifest>(ReadIndex("replay.json", DistributionArchive.MaxIndex),
            ReadIndex("replay.sig", 64), pin);
        if (index.Format != DistributionArchive.Format || index.Target != digest || index.Plans.Length != 7)
            throw Invalid();
        var results = new List<Result>();
        for (var i = 0; i < index.Plans.Length; i++)
        {
            var prior = i == 0 ? null : report.Direct[(i - 1) / 2].Baseline;
            var plan = index.Plans[i];
            if (plan.Kind != (i == 0 ? "full" : i % 2 == 1 ? "whole" : "delta") ||
                plan.Base != prior?.Sha256) throw Invalid();
            results.Add(RestoreTree(run, build, i, plan, prior, i == 0 ? null : roots[(i - 1) / 2], report.Candidate));
        }
        using var output = FileRevision.CreateReport(Path.Combine(run, "reconstruction.json"));
        JsonSerializer.Serialize(output, results, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        byte[] ReadIndex(string name, int max)
        {
            using var file = FileRevision.OpenOrdinaryFile(Path.Combine(run, name));
            if (file.Length <= 0 || file.Length > max || !FileRevision.IsPlainInventoryFile(file.SafeFileHandle))
                throw Invalid();
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            return bytes;
        }
    }

    private static Result RestoreTree(string run, PilotGeneration build, int number, PilotBundle plan,
        Tree? baseline, string? source, Tree target)
    {
        var watch = Stopwatch.StartNew();
        using var body = FileRevision.OpenOrdinaryFile(Path.Combine(run, $"body-{number}.bin"));
        if (!FileRevision.IsPlainInventoryFile(body.SafeFileHandle) || body.Length != plan.Length ||
            plan.Length != plan.Entries.Sum(part => (long)part.Length) ||
            Convert.ToHexStringLower(SHA256.HashData(body)) != plan.Sha256) throw Invalid();
        body.Position = 0;
        var previous = baseline?.Files.ToDictionary(file => file.Path, StringComparer.Ordinal) ?? [];
        var workers = new List<PilotWorkerUsage>();
        byte[] Decode(byte[] basis, byte[] patch, int length, CancellationToken ct) =>
            PilotDeltaWorker.Decode(build, basis, patch, length, ct, workers.Add);

        using var tree = new ReconstructionTree(run, number);
        var index = 0;
        foreach (var file in target.Files)
        {
            previous.TryGetValue(file.Path, out var prior);
            if (prior == file)
            {
                tree.Write(file, Read(source!, file).Bytes);
                continue;
            }
            if (index >= plan.Entries.Length) throw Invalid();
            var part = plan.Entries[index++];
            if (part.Path != file.Path || part.Length < 0 ||
                part.Length > Math.Max(PilotDeltaWorker.MaxBytes, file.Bytes) + 65536) throw Invalid();
            var bytes = new byte[part.Length];
            body.ReadExactly(bytes);
            if (part.Codec == "raw")
            {
                if (part.BaseLength != 0 || part.BaseSha256 is not null || part.Sha256 != file.Sha256) throw Invalid();
                tree.Write(file, bytes);
                continue;
            }
            var patch = part.Codec != "br-v1";
            if (patch && (plan.Kind != "delta" || prior is null || prior.Sha256 != part.BaseSha256 ||
                prior.Bytes != part.BaseLength)) throw Invalid();
            using var input = patch ? new MemoryStream(Read(source!, prior!).Bytes, writable: false) : null;
            var entry = new PilotInventoryEntry("file", file.Path, file.Bytes, file.Sha256);
            tree.Write(file, PilotInventory.DecodeEntry(entry, part, bytes, input, Decode, default));
        }
        if (index != plan.Entries.Length || body.Position != body.Length ||
            workers.Any(w => w.PeakWorkingSetBytes is null or <= 0)) throw Invalid();
        return new(plan.Kind, plan.Base, body.Length, index, target.Files.Length - index, workers.Count,
            watch.Elapsed.TotalMilliseconds, workers.Sum(w => w.CpuMs), workers.Max(w => w.PeakWorkingSetBytes) ?? 0);
    }

    private static InvalidDataException Invalid() => new("The signed distribution rehearsal is inconsistent.");
}
