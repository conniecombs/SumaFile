using System.Diagnostics;
using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalCopyServiceTheory]
    [InlineData("catalog-before-create", false, true)]
    [InlineData("catalog-created", true, true)]
    [InlineData("catalog-before-publish", true, true)]
    [InlineData("catalog-published", true, false)]
    public async Task CatalogInitializationRestartsWithoutLosingTheProposal(string cut, bool index, bool initializing)
    {
        var f = new ProfileFixture();
        const string name = "pending.txt";
        var id = f.Reserve(name);
        var ticket = Path.Combine(f.Profile, "transfer-queue", $"{id:N}.queue");
        var proposal = Hash(ticket);
        var source = Hash(f.Input(name));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = deadline.Token;
        var start = StartInfo(f.Profile, id, cut, $"SumaFile.StartupTest.{id:N}");
        start.Environment["SUMAFILE_COPY_PILOT_ID"] = "shared-v1";
        using (var job = JobObject.CreateKillOnCloseOnly())
        using (var process = Process.Start(start)!)
        {
            job.Assign(process);
            process.StandardInput.Close();
            await process.WaitForExitAsync(ct);
            Assert.Equal(86, process.ExitCode);
            Assert.Contains($"Stopped at pilot startup boundary: {cut}", await process.StandardError.ReadToEndAsync(ct));
        }
        Assert.Equal(index, File.Exists(Path.Combine(f.Profile, "transfer-queue", "copy-index.db")));
        Assert.Equal(initializing, File.Exists(Path.Combine(f.Profile, "local-copy.new")));
        Assert.Equal(proposal, Hash(ticket));
        Assert.Equal(source, Hash(f.Input(name)));
        Assert.False(File.Exists(f.Output(name)));

        LocalCopyReceipt? first = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var published = await WithServiceAsync(f.Profile, id, null, async client =>
            {
                var receipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
                Assert.Equal("completed", receipt.Status);
                first ??= receipt;
                Assert.Equal(first, receipt);
                Assert.Equal(3, (await client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).HighWater);
            }, ct, shared: true);
            Assert.Equal(attempt == 0 ? 1 : 0, published);
            Assert.False(File.Exists(Path.Combine(f.Profile, "local-copy.new")));
            Assert.Equal(source, Hash(f.Input(name)));
            Assert.Equal(source, Hash(f.Output(name)));
            f.CheckHistory(1, 1);
        }
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalEngineTheory]
    [InlineData("handoff-before-extend")]
    [InlineData("handoff-before-bind")]
    [InlineData("handoff-bound")]
    public async Task EngineHandoffRecoversAFrozenQueueAfterTheFirstOwnerExits(string cut)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var f = new ProfileFixture();
        var id = f.Reserve("accepted.bin");
        LocalCopyReceipt? receipt = null;
        LocalCopyAdmission? before = null;
        Assert.Equal(1, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            receipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            var state = await client.GetLocalCopyAdmissionAsync(ct);
            before = await client.SetLocalCopyAdmissionAsync(state.Epoch, HistoryCommand(), state.Version, true, ct);
            Assert.True(before.Frozen && before.Drained);
        }, ct, shared: true));
        var saved = Assert.IsType<LocalCopyReceipt>(receipt);
        var original = FileRevision.Read(saved.Destination);
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        using var build = new PilotGeneration(root);
        var start = new ProcessStartInfo(Path.Combine(root, PilotGeneration.Launcher))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
            RedirectStandardInput = true, RedirectStandardError = true,
        };
        start.Environment["SUMAFILE_COPY_PILOT_CUT"] = cut;
        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = Process.Start(start)!;
        job.Assign(supervisor);
        var errors = supervisor.StandardError.ReadToEndAsync(ct);
        var launch = new PilotLaunch(f.Profile, build.Digest, PilotEndpoint.Identity(f.Profile), null);
        await supervisor.StandardInput.WriteLineAsync(JsonSerializer.Serialize(launch));
        supervisor.StandardInput.Close();
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        var record = Assert.IsType<PilotEndpoint>(PilotEndpoint.Read(f.Profile, build.Digest));
        Assert.Single(record.Failures);
        await using (var session = await PilotRuntime.ConnectAsync(root, f.Profile, ct))
        {
            var state = await session.Client.GetLocalCopyAdmissionAsync(ct);
            Assert.True(state.Frozen && state.Drained);
            Assert.Equal(Assert.IsType<LocalCopyAdmission>(before).Version, state.Version);
            var snapshot = await LocalCopyPilot.ReadSnapshotAsync(session.Client, f.Profile, id, ct);
            Assert.Equal(saved, snapshot.Receipt);
            Assert.True(snapshot.Acknowledged);
            Assert.Equal(3, snapshot.HighWater);
            await session.Client.ShutdownAsync(ct);
        }
        await supervisor.WaitForExitAsync(ct);
        Assert.Equal(0, supervisor.ExitCode);
        Assert.Contains($"Stopped at pilot startup boundary: {cut}", await errors);
        Assert.Equal("engine-v1:" + build.Digest, File.ReadAllText(Path.Combine(f.Profile, "local-copy.owner")));
        Assert.Equal(original, FileRevision.Read(saved.Destination));
        Assert.Equal(Hash(saved.Source), Hash(saved.Destination));
        f.CheckHistory(1, 1);
        Directory.Delete(f.Root, recursive: true);
    }
}
