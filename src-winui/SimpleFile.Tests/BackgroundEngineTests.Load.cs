using System.Diagnostics;
using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    [StagedFact]
    public async Task AStalledProductionReaderDoesNotBlockIndependentPublication()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        var measure = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_LOAD") == "1";
        var input = Directory.CreateDirectory(Path.Combine(root, "load-source", "nested")).FullName;
        var files = new[]
        {
            TransferTestFile.Generate(input, "small.bin", 4096),
            TransferTestFile.Generate(input, "large.bin", (measure ? 64 : 4) * 1024 * 1024),
        };
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(measure ? 8 : 1));
        using var containment = JobObject.CreateKillOnCloseOnly();
        var ct = limit.Token;
        var rows = new List<TransferLoadSample>();
        for (var round = 1; round <= (measure ? 7 : 1); round++)
        {
            using var state = new TestProfile(root, $"load-profile-{round}");
            var output = Directory.CreateDirectory(Path.Combine(root, $"load-target-{round}", "nested")).FullName;
            var seed = TransferTestFile.Generate(input, $"seed-{round}.bin", 8192);
            // Alternate the order within each pair. No participant can
            // start until the other route has released the writer gate.
            if (measure && round % 2 == 1) await OrdinaryAsync();
            await BackgroundAsync();
            if (measure && round % 2 == 0) await OrdinaryAsync();
            seed.RetireSource();

            async Task OrdinaryAsync()
            {
                using var mode = WriterModeGate.EnterOrdinary();
                var service = Path.Combine(BackgroundTransfers.Install, ServiceLocator.ExecutableName);
                Assert.Equal(service, ServiceLocator.FindServiceExecutable(), ignoreCase: true);
                await using var backend = new BackendSession { PreloadShellLocations = false };
                await backend.StartAsync(ct);
                using var process = Process.GetProcessById(backend.ServiceProcessId!.Value);
                Assert.Equal(service, process.MainModule!.FileName, ignoreCase: true);
                var client = Assert.IsAssignableFrom<ISimpleFileIpc>(backend.Client);
                var settings = new FileOperationService(client);
                var defaults = new TransferPolicy();
                // Keep the ordinary default as well as the policy in
                // progress::engine_copy_policy. Change only this round's
                // disposable service profile, before warming the route.
                var verified = defaults with
                {
                    VerifyContents = true, FlushOnClose = true, ServerSideCopy = false,
                    LowLevelRetries = 1, HighLevelRetries = 1,
                };
                foreach (var policy in round % 2 == 1 ? new[] { defaults, verified } : new[] { verified, defaults })
                {
                    await TransferPolicyStore.SaveAsync(settings, policy, ct);
                    var actual = await TransferPolicyStore.LoadAsync(settings, ct);
                    Assert.Equal(policy, actual);
                    await TransferLoadSample.MeasureAsync(round, output, seed, process, client, null, null, ct, actual);
                    foreach (var file in files)
                        rows.Add(await TransferLoadSample.MeasureAsync(round, output, file, process, client, null, null, ct, actual));
                }
            }

            async Task BackgroundAsync()
            {
                using var mode = WriterModeGate.EnterBackground();
                var profile = BackgroundTransfers.Profile;
                await using var session = await BackgroundRuntime.OpenAsync(ct, containment);
                using var build = new PilotGeneration(BackgroundTransfers.Install, background: true);
                var endpoint = Assert.IsType<PilotEndpoint>(PilotEndpoint.Read(profile, build.Digest));
                using var engine = Assert.IsType<Process>(endpoint.OpenEngine(build.Root));
                Assert.Equal(session.EngineId, engine.Id);
                Assert.Equal(session.Epoch, endpoint.Epoch);
                var initial = await TransferLoadSample.MeasureAsync(round, output, seed, engine, null, session, null, ct);
                var id = Guid.ParseExact(initial.Operation, "N");
                async Task CopyAsync(StalledCopyReader? reader)
                {
                    foreach (var file in files)
                        rows.Add(await TransferLoadSample.MeasureAsync(round, output, file, engine, null, session, reader, ct));
                }
                if (round % 2 == 1) await CopyAsync(null);
                await WhileReaderStalledAsync(endpoint, engine, id, CopyAsync, ct);
                if (round % 2 == 0) await CopyAsync(null);
                var page = await session.Client.GetLocalCopyPageAsync(session.Epoch, 0, 0, 64, ct);
                Assert.Equal(15, page.HighWater); // Five distinct jobs, each accepted, completed and acknowledged.
                Assert.Equal(5, page.Entries.Select(change => change.OperationId).Distinct().Count());
                Assert.True(await BackgroundRuntime.StopAsync(ct));
            }
        }
        foreach (var file in files) file.RetireSource();
        if (!measure) return;
        var app = BackgroundTransfers.Install;
        using var evidence = File.Open(Path.Combine(root, "results", "transfer-load.json"), FileMode.CreateNew);
        JsonSerializer.Serialize(evidence, new
        {
            format = 2, service = Fingerprint(Path.Combine(app, ServiceLocator.ExecutableName)),
            engine = Fingerprint(Path.Combine(app, PilotGeneration.Engine)), rows,
        });
        Checked("transfer load");
    }

    private static async Task WhileReaderStalledAsync(PilotEndpoint endpoint, Process engine, Guid id,
        Func<StalledCopyReader, Task> publish, CancellationToken ct)
    {
        const int requests = 512;
        await using var reader = new StalledCopyReader("SumaFile.Engine." + endpoint.Pipe, ct);
        await reader.ConnectAsync(engine, endpoint.Token);
        await reader.SendAsync(2, Protocol.GetLocalCopyAdmissionMethod);
        var reply = await reader.ReceiveAsync();
        Assert.Equal(2, reply.GetProperty("id").GetInt32());
        Assert.Equal(endpoint.Epoch, reply.GetProperty("result").Deserialize<LocalCopyAdmission>()!.Epoch);
        var sender = reader.SendSnapshotsAsync(id.ToString("N"), requests);
        var threshold = await reader.WaitForBacklogAsync(sender);
        await publish(reader);
        Assert.True(reader.UnreadBytes() >= threshold);

        // Drain the observer only after the independent receipts are durable.
        var pending = Enumerable.Range(3, requests).ToHashSet();
        while (pending.Count > 0)
        {
            var response = await reader.ReceiveAsync();
            Assert.True(pending.Remove(response.GetProperty("id").GetInt32()));
            var snapshot = response.GetProperty("result").Deserialize<LocalCopySnapshot>()!;
            LocalCopyPilot.ValidateSnapshot(id, snapshot, null);
            Assert.Equal(endpoint.Epoch, snapshot.Epoch);
            Assert.True(snapshot.Acknowledged);
        }
        await sender;
    }
}
