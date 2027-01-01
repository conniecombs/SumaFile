using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalEngineTheory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task AcceptedCopySurvivesLossOfSubmitterOrBrowsingService(bool killSubmitter, bool killBrowser) =>
        CheckAcceptedCopySurvivalAsync(killSubmitter, killBrowser, adopt: false);

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task EnginePilotAdoptsAcceptedCopyAfterSupervisorLoss(bool killBrowser) =>
        CheckAcceptedCopySurvivalAsync(killSubmitter: true, killBrowser, adopt: true);

    private static async Task CheckAcceptedCopySurvivalAsync(bool killSubmitter, bool killBrowser, bool adopt)
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = new ProfileFixture();
        const string name = "survive.bin";
        var engineAlone = killBrowser && killSubmitter && adopt;
        using (var input = File.Create(f.Input(name)))
        {
            var block = new byte[1024 * 1024];
            var random = new Random(4031);
            for (var i = 0; i < (engineAlone ? 32 : 1); i++)
            {
                random.NextBytes(block);
                input.Write(block);
            }
        }
        var hash = Hash(f.Input(name));
        var id = f.Reserve(name);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var publications = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var open = await client.GetLocalCopyAdmissionAsync(ct);
            var handoff = await client.SetLocalCopyAdmissionAsync(open.Epoch, Guid.NewGuid().ToString("N"),
                open.Version, true, ct);
            Assert.True(handoff.Frozen && handoff.Drained);
        }, ct, shared: true);
        Assert.Equal(0, publications);

        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job, id.ToString("N"));
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        int engineId;
        string epoch;
        await using (var initial = await PilotRuntime.ConnectAsync(root, f.Profile, ct))
        {
            engineId = initial.EngineId;
            epoch = initial.Epoch;
            var frozen = await initial.Client.GetLocalCopyAdmissionAsync(ct);
            Assert.True(frozen.Frozen && frozen.Drained);
            var open = await initial.Client.SetLocalCopyAdmissionAsync(epoch, Guid.NewGuid().ToString("N"),
                frozen.Version, false, ct);
            Assert.False(open.Frozen);
        }

        var inputPath = Path.Combine(f.Root, "input");
        var outputPath = Path.Combine(f.Root, "output");
        await using var original = new SurvivalBrowser(root, f, job, ct);
        var browser = await original.ConnectAndBrowseAsync(inputPath, outputPath, name, ct);
        using var child = StartSubmitter(root, f, id, epoch, job);
        var childError = child.StandardError.ReadToEndAsync(ct);
        await child.StandardInput.WriteLineAsync("submit");
        child.StandardInput.Close();
        var marker = Path.Combine(f.Profile, "acceptance.ready");
        while (!File.Exists(marker))
        {
            if (child.HasExited) Assert.Fail($"Submitter exited before acceptance ({child.ExitCode}): {await childError}");
            await Task.Delay(10, ct);
        }

        // Use the handles we launched. Wait for real process exit before releasing the worker.
        if (killSubmitter)
        {
            child.Kill(entireProcessTree: false);
            await child.WaitForExitAsync(ct);
        }
        if (killBrowser) await original.StopAsync(crash: true, ct);
        if (adopt)
        {
            supervisor.Kill(entireProcessTree: false);
            await supervisor.WaitForExitAsync(ct);
        }
        Assert.Equal(killSubmitter, child.HasExited);
        // Even after all three clients disappear, the live engine itself
        // must exclude a new uncoordinated ordinary host.
        if (engineAlone) Assert.Throws<IOException>(() => WriterModeGate.EnterOrdinary());

        // In the three-process loss case, hold back even the new supervisor
        // until the original engine has staged, published and committed 32 MiB.
        Assert.False(File.Exists(f.Output(name)));
        if (engineAlone)
        {
            await ReleaseAndCheckTerminalAsync(f, id, name, marker, killSubmitter, ct);
            Assert.Equal(hash, Hash(f.Output(name)));
        }

        // A workspace remembers the panes and what to observe. Only the engine
        // can tell us whether the original request was accepted or completed.
        var checkpoint = PilotWorkspaceCheckpoint.Load(f.Profile);
        Assert.False(checkpoint.FromBackup);
        var layout = Assert.IsType<WorkspaceLayout>(checkpoint.Layout);
        Assert.True(layout.DualPaneEnabled);
        Assert.Equal(inputPath, layout.Primary.Path);
        Assert.Equal(outputPath, layout.Secondary.Path);
        var restoredId = Assert.Single(checkpoint.OperationIds);
        Assert.Equal(id, restoredId);

        // Exercise both reopening before publication and reopening after it.
        await using var reopened = killBrowser ? new SurvivalBrowser(root, f, job, ct) : null;
        if (reopened is not null)
        {
            Assert.NotEqual(original.Id, reopened.Id);
            browser = await reopened.ConnectAndBrowseAsync(layout.Primary.Path, layout.Secondary.Path, name, ct,
                published: engineAlone);
        }
        using var replacement = adopt ? await PilotRuntime.StartAsync(root, f.Profile, ct, job) : null;
        if (replacement is not null)
            await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, replacement, ct);
        var current = replacement ?? supervisor;
        if (!engineAlone && (killBrowser || adopt))
        {
            // Observe without submitting or recovering anything. Detach before publication.
            await using var observer = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
            Assert.Equal(engineId, observer.EngineId);
            Assert.Equal(epoch, observer.Epoch);
            var pending = await LocalCopyPilot.ReadSnapshotAsync(observer.Client, f.Profile, restoredId, ct);
            Assert.Equal("accepted", pending.State);
            var page = await observer.Client.GetLocalCopyPageAsync(epoch, 0, 0, 64, ct);
            var accepted = Assert.Single(page.Entries);
            Assert.Equal(id.ToString("N"), accepted.OperationId);
            Assert.Equal("accepted", accepted.State);
        }

        if (!engineAlone)
            await ReleaseAndCheckTerminalAsync(f, id, name, marker, killSubmitter, ct);
        await child.WaitForExitAsync(ct);
        Assert.True(killSubmitter || child.ExitCode == 0, await childError);
        var output = await browser.ListDirectoryAsync(layout.Secondary.Path, cancellationToken: ct);
        Assert.Equal(name, Assert.Single(output.Entries).Name);
        await (reopened ?? original).StopAsync(crash: false, ct);
        Assert.Equal(hash, Hash(f.Input(name)));
        Assert.Equal(hash, Hash(f.Output(name)));
        Assert.False(current.HasExited);

        await CheckReattachmentAndShutdownAsync(root, f, restoredId, epoch, engineId, killSubmitter, ct);
        await current.WaitForExitAsync(ct);
        Assert.Equal(0, current.ExitCode);
        Directory.Delete(f.Root, recursive: true);
    }

    private static async Task CheckReattachmentAndShutdownAsync(string root, ProfileFixture f, Guid id,
        string epoch, int engineId, bool killSubmitter, CancellationToken ct)
    {
        await using var restored = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        Assert.Equal(engineId, restored.EngineId);
        Assert.Equal(epoch, restored.Epoch);
        var client = restored.Client;
        var before = await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, id, ct);
        Assert.Equal("completed", before.State);
        Assert.Equal(!killSubmitter, before.Acknowledged);
        var receipt = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, id, ct);
        Assert.Equal(before.Receipt, receipt);
        Assert.Equal(receipt, await LocalCopyPilot.GetReceiptAsync(client, f.Profile, id, ct));
        var page = await client.GetLocalCopyPageAsync(epoch, 0, 0, 64, ct);
        Assert.Equal(["accepted", "completed", "acknowledged"], page.Entries.Select(e => e.State));
        Assert.Equal(receipt, page.Entries[1].Receipt);
        f.CheckHistory(1, 1);
        var undo = new UndoStack();
        var candidate = LocalCopyPilot.UndoCandidate(f.Profile, id, receipt, ct);
        Assert.NotNull(candidate);
        undo.PushCopy([candidate], new FileOperationService(client));
        Assert.Single(undo.History);

        var open = await client.GetLocalCopyAdmissionAsync(ct);
        var frozen = await client.SetLocalCopyAdmissionAsync(epoch, Guid.NewGuid().ToString("N"),
            open.Version, true, ct);
        Assert.True(frozen.Frozen && frozen.Drained);
        await client.ShutdownAsync(ct);
    }

    private static Process StartSubmitter(string root, ProfileFixture f, Guid id, string epoch, JobObject job)
    {
        var start = new ProcessStartInfo(Path.Combine(root, "SumaFile.PilotClient.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
            RedirectStandardInput = true, RedirectStandardError = true,
            ArgumentList = { f.Profile, id.ToString("N"), epoch },
        };
        start.Environment["TEMP"] = f.Root;
        start.Environment["TMP"] = f.Root;
        return StartSurvivalChild(start, job);
    }

    private static async Task ReleaseAndCheckTerminalAsync(ProfileFixture f, Guid id, string name, string marker,
        bool killSubmitter, CancellationToken ct)
    {
        var ticket = new TransferQueueStore(f.Profile).TicketPrefix(id) + ".queue";
        using (var db = new LocalDatabase(ticket, ct, readOnly: true))
        {
            Assert.Equal(1, db.Scalar("SELECT sequence FROM copy_attempt"));
            Assert.Equal(0, db.Scalar("SELECT count(*) FROM copy_stage"));
            Assert.False(File.Exists(f.Output(name)));
            File.Delete(marker);
            // A receipt RPC can recover an abandoned ticket. Prove a durable terminal
            // result independently, before allowing any observer to reconnect.
            while (db.Scalar("SELECT sequence FROM copy_attempt") == 1) await Task.Delay(10, ct);
            Assert.Equal(1, db.Scalar("SELECT count(*) FROM copy_attempt WHERE sequence=2 AND status='completed'"));
            using var stage = db.Prepare("SELECT file_id FROM copy_stage");
            Assert.True(stage.Read());
            var stamp = FileRevision.Read(f.Output(name)).Split('.');
            Assert.Equal($"{stamp[0]}.{stamp[1]}", stage.Text(0));
            Assert.False(stage.Read());
            if (killSubmitter) Assert.Equal(0, db.Scalar("SELECT acknowledged FROM copy_attempt"));
        }
    }

    private sealed class SurvivalBrowser : IAsyncDisposable
    {
        private readonly string _pipe = $"SumaFile.BrowseTest.{Guid.NewGuid():N}";
        private readonly Process _service;
        private readonly Task<string> _errors;
        private readonly Task<string> _output;
        private NamedPipeJsonClient? _client;
        public int Id => _service.Id;

        public SurvivalBrowser(string root, ProfileFixture f, JobObject job, CancellationToken ct)
        {
            var session = Guid.NewGuid();
            var profile = Directory.CreateDirectory(Path.Combine(f.Root, $"explorer-{session:N}")).FullName;
            var start = StartInfo(profile, session, null, _pipe);
            start.FileName = Path.Combine(root, "simplefile-service.exe");
            start.WorkingDirectory = root;
            start.ArgumentList.Add("--explorer-browser");
            start.Environment["SUMAFILE_ENGINE_EXPLORER_SESSION"] = session.ToString("N");
            var database = Path.Combine(profile, "metadata.db");
            using (var db = File.Open(database, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite))
                start.Environment["SUMAFILE_ENGINE_EXPLORER_BINDING"] =
                    LocalCopyScope.Identity(database) + ":" + FileRevision.ReadIdentity(db);
            start.Environment.Remove("SUMAFILE_COPY_PILOT_ID");
            start.Environment.Remove("SUMAFILE_COPY_TEST_TRACE");
            _service = StartSurvivalChild(start, job);
            _errors = _service.StandardError.ReadToEndAsync(ct);
            _output = _service.StandardOutput.ReadToEndAsync(ct);
        }

        public async Task<NamedPipeJsonClient> ConnectAndBrowseAsync(string inputPath, string outputPath,
            string name, CancellationToken ct, bool published = false)
        {
            var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await _service.StandardInput.WriteLineAsync(secret);
            _service.StandardInput.Close();
            _client = await NamedPipeJsonClient.ConnectAsync(_pipe, TimeSpan.FromSeconds(10),
                PipeOptions.CurrentUserOnly, stream => BackendSession.RequireServer(
                    BackendSession.ServerProcessId(stream), Id), ct);
            await using var browser = new BackendSession { EngineExplorer = true };
            browser.RequireCompatibleService(await _client.HandshakeAsync(secret, ct));
            var input = await _client.ListDirectoryAsync(inputPath, cancellationToken: ct);
            Assert.Equal(name, Assert.Single(input.Entries).Name);
            var output = await _client.ListDirectoryAsync(outputPath, cancellationToken: ct);
            if (published) Assert.Equal(name, Assert.Single(output.Entries).Name);
            else Assert.Empty(output.Entries);
            return _client;
        }

        public async Task StopAsync(bool crash, CancellationToken ct)
        {
            if (crash) _service.Kill(entireProcessTree: false);
            else await _client!.ShutdownAsync(ct);
            await _service.WaitForExitAsync(ct);
            Assert.True(crash || _service.ExitCode == 0, await _errors);
            await _output;
        }

        public async ValueTask DisposeAsync()
        {
            if (_client is not null) await _client.DisposeAsync();
            _service.Dispose();
        }
    }

    private static Process StartSurvivalChild(ProcessStartInfo start, JobObject job)
    {
        var process = Process.Start(start) ?? throw new IOException("Failed to start a survival test process.");
        try
        {
            job.Assign(process);
            return process;
        }
        catch
        {
            // Both processes require the harness's first line before they can begin.
            process.StandardInput.Close();
            process.Dispose();
            throw;
        }
    }
}
