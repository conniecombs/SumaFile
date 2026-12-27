using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    // Keep complete rotations so each mode occupies every slot equally often.
    internal static int LoadRounds(string? value)
    {
        if (value is null) return 20;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var rounds) ||
            rounds is < 20 or > 120 || rounds % 4 != 0)
            throw new InvalidDataException("Expected 20 to 120 load rounds in multiples of four.");
        return rounds;
    }

    [Theory]
    [InlineData(null, 20)]
    [InlineData("24", 24)]
    [InlineData("120", 120)]
    [InlineData("16", 0)]
    [InlineData("21", 0)]
    [InlineData("124", 0)]
    [InlineData("invalid", 0)]
    public void ManagedTransactionLoadRoundsRequireCompleteRotations(string? value, int expected)
    {
        if (expected == 0) Assert.Throws<InvalidDataException>(() => LoadRounds(value));
        else Assert.Equal(expected, LoadRounds(value));
    }

    private sealed record LoadSample(int Round, string Mode, double AdmissionMs, double CopyMs,
        double StageMs, long RequestedBytes, int PacedChunks, double HostCpuMs, long WorkingSet,
        int Handles, PilotWorkerUsage? Worker);

    private static async Task MeasureCombinedLoadAsync(ManagedSetup setup, PilotBundleManifest manifest,
        ProfileFixture profile, NamedPipeJsonClient submitter)
    {
        const int bytes = 8 * 1024 * 1024;
        var rounds = LoadRounds(Environment.GetEnvironmentVariable("SUMAFILE_PILOT_LOAD_ROUNDS"));
        setup.Deadline.CancelAfter(TimeSpan.FromMinutes(4 + rounds / 20));
        string[] modes = ["copy", "full", "whole", "delta"];
        // Each run retains the source, independent copy and staged generations.
        // Keep headroom for the catalogs, reports and other pilot fixtures.
        var storage = new System.IO.DriveInfo(Path.GetPathRoot(setup.Root)!);
        if (storage.AvailableFreeSpace < rounds * 72L * 1024 * 1024 + 512L * 1024 * 1024)
            throw new IOException("Insufficient workspace for combined load samples.");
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

        int rank = (rounds * 95 + 99) / 100;
        double P95(IEnumerable<double> values) => values.Order().ElementAt(rank - 1);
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
