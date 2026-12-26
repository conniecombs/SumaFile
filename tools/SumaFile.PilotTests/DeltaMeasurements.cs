using System.Diagnostics;
using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [DeltaTheory]
    [InlineData("compiled-probes-and-edited-data")]
    [InlineData("recompiled-apphost")]
    public async Task ManagedTransactionDeltaMeasuresOneSignedPair(string corpus)
    {
        using var setup = new ManagedSetup();
        var timer = Stopwatch.StartNew();
        var rebuilt = corpus == "recompiled-apphost";
        setup.PreparePackages(from: rebuilt ? 2 : 4, unchanged: rebuilt);
        var creationMs = timer.Elapsed.TotalMilliseconds;
        var manifest = setup.Plans;
        var target = JsonSerializer.Deserialize<PilotInventoryManifest>(setup.Candidate.Manifest)!;
        var samples = new List<object>();
        var profile = await FrozenAdapterAsync(setup.Ct);
        await setup.LaunchAsync(profile);
        await using var session = await PilotRuntime.ConnectAsync(setup.Build.Root, profile.Profile, setup.Ct);
        var before = await session.Client.GetLocalCopyAdmissionAsync(setup.Ct);
        await session.Client.SetLocalCopyAdmissionAsync(session.Epoch, Guid.NewGuid().ToString("N"),
            before.Version, false, setup.Ct);

        using var host = Process.GetCurrentProcess();
        foreach (var copying in new[] { false, true })
        foreach (var mode in new[] { "full", "whole", "delta" })
        {
            // Offer only the representations under comparison. Keep the same
            // signed target, installed base, component set and payload bytes.
            var offered = manifest.Plans.Where(p => p.Kind == "full" || mode == "delta" || mode == p.Kind);
            setup.Resign(manifest with { Plans = offered.ToArray() });
            Task<LocalCopyReceipt>? transfer = null;
            string name = mode + ".bin";
            var copyTime = new Stopwatch();
            const int copyBytes = 16 * 1024 * 1024;
            if (copying)
            {
                var block = new byte[1024 * 1024];
                new Random(1504).NextBytes(block);
                using (var stream = File.Create(profile.Input(name)))
                    for (var i = 0; i < copyBytes / block.Length; ++i) stream.Write(block);
                var id = profile.Reserve(name);
                copyTime.Start();
                transfer = profile.Submit(session.Client, id, name, setup.Ct);
            }
            var startCpu = host.TotalProcessorTime;
            timer.Restart();
            using (var staged = setup.Apply(() => transfer is { IsCompleted: false }))
            {
                timer.Stop();
                host.Refresh();
                var delivery = staged.Delivery!;
                Assert.Equal(mode, delivery.Kind);
                Assert.Equal(1, delivery.Attempts);
                Assert.Equal(mode == "delta" ? 1 : 0, staged.DecoderRuns.Count);
                var cpu = host.TotalProcessorTime - startCpu;
                var peak = host.PeakWorkingSet64;
                if (transfer is not null)
                {
                    var receipt = await transfer;
                    copyTime.Stop();
                    Assert.Equal("published", receipt.Reason);
                    Assert.Equal(Hash(profile.Input(name)), Hash(profile.Output(name)));
                }
                setup.AssertTarget(staged);
                samples.Add(new
                {
                    copying, delivery, staged.ReusedBytes, staged.PayloadBytes,
                    stagedBytes = target.Files.Sum(x => x.Length),
                    stageMs = timer.Elapsed.TotalMilliseconds,
                    testHostCpuMs = cpu.TotalMilliseconds, testHostLifetimePeakRssBytes = peak,
                    workers = staged.DecoderRuns,
                    concurrentCopyBytes = copying ? copyBytes : 0, copyAndStageMs = copyTime.Elapsed.TotalMilliseconds,
                });
            }
            // Retain each unselected sample for inspection. Never move the
            // selected predecessor or open a real installation here.
            var output = Path.Combine(setup.Root, "generations", setup.Candidate.Digest);
            Directory.Move(output, Path.Combine(setup.Root, "sample-" + samples.Count));
        }

        var report = new
        {
            version = 1, corpus, scope = "Test-key fixture, warm local files, no network or production release",
            basis = setup.Baseline.Digest, target = setup.Candidate.Digest, creationMs, manifest.Plans, samples,
        };
        var reportName = rebuilt ? "delta-apphost.json" : "delta-measurements.json";
        FileRevision.PublishPilotRecord(Path.Combine(setup.Build.Root, reportName),
            JsonSerializer.SerializeToUtf8Bytes(report, new JsonSerializerOptions { WriteIndented = true }));
        if (rebuilt && Environment.GetEnvironmentVariable("SUMAFILE_PILOT_SOAK") == "1")
            await MeasureCombinedLoadAsync(setup, manifest, profile, session.Client);
    }

    private sealed record LoadSample(int Round, string Mode, double AdmissionMs, double CopyMs,
        double StageMs, long RequestedBytes, int PacedChunks, double HostCpuMs, long WorkingSet,
        int Handles, PilotWorkerUsage? Worker);

    private static async Task MeasureCombinedLoadAsync(ManagedSetup setup, PilotBundleManifest manifest,
        ProfileFixture profile, NamedPipeJsonClient submitter)
    {
        setup.Deadline.CancelAfter(TimeSpan.FromMinutes(4));
        const int rounds = 20, bytes = 8 * 1024 * 1024;
        string[] modes = ["copy", "full", "whole", "delta"];
        var data = new byte[bytes];
        new Random(4203).NextBytes(data);
        var samples = new List<LoadSample>();
        using var host = Process.GetCurrentProcess();
        await using var observer = await PilotRuntime.ConnectAsync(setup.Build.Root, profile.Profile, setup.Ct);

        async Task<double> ObserveAsync()
        {
            var start = Stopwatch.GetTimestamp();
            await observer.Client.GetLocalCopyAdmissionAsync(setup.Ct).ConfigureAwait(false);
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        // Rotate the order so the copy-only control isn't always first. Keep
        // every new destination independent of the preceding operation.
        for (var round = 0; round < rounds; round++)
        for (var slot = 0; slot < modes.Length; slot++)
        {
            var mode = modes[(round + slot) % modes.Length];
            var name = $"combined-{round}-{mode}.bin";
            File.WriteAllBytes(profile.Input(name), data);
            var id = profile.Reserve(name);
            var plans = manifest.Plans.Where(p => p.Kind == "full" || mode == "delta" || mode == p.Kind);
            setup.Resign(manifest with { Plans = plans.ToArray() });
            var cpu = host.TotalProcessorTime;
            var start = Stopwatch.GetTimestamp();
            var transfer = profile.Submit(submitter, id, name, setup.Ct);
            async Task<double> CompletionAsync()
            {
                var receipt = await transfer.ConfigureAwait(false);
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Assert.Equal("published", receipt.Reason);
                return elapsed;
            }
            var completion = CompletionAsync();
            Task<double>? probe = null;
            double stageMs = 0;
            PilotDelivery? delivery = null;
            PilotWorkerUsage? worker = null;
            if (mode != "copy")
            {
                var timer = Stopwatch.StartNew();
                using var staged = setup.Apply(() =>
                {
                    probe ??= ObserveAsync();
                    return !transfer.IsCompleted;
                });
                stageMs = timer.Elapsed.TotalMilliseconds;
                delivery = staged.Delivery!;
                Assert.Equal(mode, delivery.Kind);
                Assert.Equal(1, delivery.Attempts);
                worker = staged.DecoderRuns.SingleOrDefault();
                Assert.Equal(mode == "delta", worker is not null);
                setup.AssertTarget(staged);
            }
            probe ??= ObserveAsync();
            var latency = await probe;
            var copyMs = await completion;
            host.Refresh();
            samples.Add(new(round, mode, latency, copyMs, stageMs, delivery?.RequestedBytes ?? 0,
                delivery?.PacedChunks ?? 0, (host.TotalProcessorTime - cpu).TotalMilliseconds,
                host.WorkingSet64, host.HandleCount, worker));
            Assert.Equal(Hash(profile.Input(name)), Hash(profile.Output(name)));
            if (delivery is not null)
            {
                var target = Path.Combine(setup.Root, "generations", setup.Candidate.Digest);
                Directory.Move(target, Path.Combine(setup.Root, $"measured-{round}-{mode}"));
            }
        }

        static double P95(IEnumerable<double> values) => values.Order().ElementAt(18);
        var summary = samples.GroupBy(s => s.Mode).Select(group => new
        {
            mode = group.Key, count = group.Count(),
            admissionP95Ms = P95(group.Select(s => s.AdmissionMs)),
            copyP95Ms = P95(group.Select(s => s.CopyMs)),
            stageP95Ms = P95(group.Select(s => s.StageMs)),
            overlap = group.Count(s => s.PacedChunks > 0),
            maxWorkingSet = group.Max(s => s.WorkingSet), maxHandles = group.Max(s => s.Handles),
        });
        FileRevision.PublishPilotRecord(Path.Combine(setup.Build.Root, "combined-load.json"),
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                scope = "Warm NTFS pilot, second-client admission latency, host resources, no network",
                rounds, copyBytes = bytes, target = setup.Candidate.Digest, summary, samples,
            }));
    }
}
