using System.Diagnostics;
using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;
using Xunit.Abstractions;

namespace SimpleFile.Tests;

// The external process test requires an isolated copy of the actual desktop,
// supervisor and production Rust binaries. Never resolve an installed copy.
public sealed partial class BackgroundEngineTests(ITestOutputHelper testOutput)
{
    // The outer test also runs with optional branches disabled. Only these
    // per-result observations establish which branches actually completed.
    private void Checked(string scenario) => testOutput.WriteLine($"SumaFile checked {scenario}");

    private sealed class TestProfile : IDisposable
    {
        private const string Home = "SIMPLEFILE_APP_DATA_DIR", Database = "SIMPLEFILE_METADATA_DB";
        private readonly string? _home = Environment.GetEnvironmentVariable(Home);
        private readonly string? _database = Environment.GetEnvironmentVariable(Database);

        public TestProfile(string root, string name)
        {
            Assert.True(Guid.TryParseExact(Path.GetFileName(root), "N", out _));
            Assert.Equal(Path.Combine(root, "app"), BackgroundTransfers.Install, ignoreCase: true);
            // Compare the actual staged Core resource with the ordered list
            // the packager used, independent of the source tree location.
            Assert.Equal(Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_RUNTIME"),
                string.Join(';', BackgroundTransfers.RuntimeFiles));
            var state = Path.Combine(root, name);
            Assert.False(Directory.Exists(state));
            Environment.SetEnvironmentVariable(Home, state);
            Environment.SetEnvironmentVariable(Database, Path.Combine(state, "metadata.db"));
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(Home, _home);
            Environment.SetEnvironmentVariable(Database, _database);
        }
    }

    private sealed class StagedFactAttribute : FactAttribute
    {
        public StagedFactAttribute(bool installationGate = false, bool desktop = false)
        {
            if (Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT") is null)
                Skip = "Run scripts/test-background-transfers.ps1 in a fresh local staging directory.";
            else if (installationGate && Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_GATE_PROBE") != "1")
                Skip = "Use -InstallationGate for the Windows installation probe.";
            else if (desktop && Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_DESKTOP_SMOKE") != "1")
                Skip = "Use -DesktopSmoke to exercise the submitting desktop.";
        }
    }

    [StagedFact]
    public void WriterPopulationsCannotOverlap()
    {
        using var mode = WriterModeGate.EnterBackground();
        using var peer = WriterModeGate.EnterBackground();
        Assert.Throws<IOException>(WriterModeGate.EnterOrdinary);
        Assert.Throws<IOException>(WriterModeGate.EnterEngine);
    }

    [Fact]
    public void ProductSelectionsBindBothParentsWithoutProbingVolumes()
    {
        const string profile = @"D:\app\background-v1\profile";
        const string source = @"E:\documents\report.pdf";
        Assert.True(LocalCopyScope.Nested(profile, source, @"F:\out\report.pdf"));
        Assert.True(LocalCopyScope.Nested(profile, source, @"F:\out\report (2).pdf", alternate: true));
        foreach (var path in new[] { @"\\server\share\report.pdf", @"\\?\F:\out\report.pdf", @"F:\..\report.pdf",
            @"F:\x\\report.pdf", @"E:\DOCUMENTS\report.pdf", @"D:\App\background-v1\report.pdf",
            @"F:\out\CON\report.pdf", @"F:\out\report.pdf:stream", @"F:\out\other.pdf",
            @"F:\out\.sumafile-0123456789abcdef0123456789abcdef.undo\report.pdf" })
            Assert.Throws<InvalidDataException>(() => LocalCopyScope.Nested(profile, source, path));
    }

    [StagedFact]
    public async Task ProductionEngineAdoptsReconcilesAndDrainsWithoutResubmitting()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        Assert.True(Guid.TryParseExact(Path.GetFileName(root), "N", out _));
        Assert.Equal(Path.Combine(root, "app"), BackgroundTransfers.Install, ignoreCase: true);
        Assert.Equal(Path.Combine(root, "state"), SumaFilePaths.DataDirectory);
        Assert.False(Directory.Exists(SumaFilePaths.DataDirectory));
        using var mode = WriterModeGate.EnterBackground();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var ct = deadline.Token;
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var build = new PilotGeneration(BackgroundTransfers.Install, background: true);
        var profile = BackgroundTransfers.Profile;
        var source = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "original files")).FullName, "resume Δ.txt");
        var target = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "archive")).FullName, Path.GetFileName(source));
        File.WriteAllText(source, "original transfer");

        await using var first = await BackgroundRuntime.OpenAsync(ct, containment);
        var original = Assert.IsType<PilotEndpoint>(PilotEndpoint.Read(profile, build.Digest));
        var operation = LocalCopyPilot.ReserveShared(profile, source, target);
        var id = operation.ToString("N");
        // Leave an accepted, published receipt without a client projection.
        var saved = await first.Client.SubmitLocalCopyAsync(id, source, target, ct);
        Assert.Equal("completed", saved.Status);
        Assert.Empty(Directory.EnumerateFiles(profile, "metadata.db*"));
        Assert.False((await first.Client.GetLocalCopySnapshotAsync(id, ct)).Acknowledged);

        using var supervisor = Process.GetProcessById(original.Supervisor);
        Assert.Equal(original.SupervisorCreated, supervisor.StartTime.ToFileTimeUtc());
        Assert.Equal(Path.Combine(build.Root, BackgroundTransfers.Supervisor), supervisor.MainModule!.FileName, ignoreCase: true);
        supervisor.Kill();
        await supervisor.WaitForExitAsync(ct);
        await using var adopted = await BackgroundRuntime.OpenAsync(ct, containment);
        Assert.Equal(first.EngineId, adopted.EngineId);
        Assert.Equal(first.Epoch, adopted.Epoch);
        Assert.NotEqual(original.Supervisor, PilotEndpoint.Read(profile, build.Digest)!.Supervisor);
        Assert.Equal(saved, await LocalCopyPilot.GetReceiptAsync(adopted.Client, profile, operation, ct));
        Assert.True((await first.Client.GetLocalCopySnapshotAsync(id, ct)).Acknowledged);

        using var engine = original.OpenEngine(build.Root)!;
        engine.Kill();
        await engine.WaitForExitAsync(ct);
        await using var recovered = await PilotRuntime.ConnectAsync(build.Root, profile, ct);
        Assert.NotEqual(original.Epoch, recovered.Epoch);
        Assert.Equal(saved, await LocalCopyPilot.SubmitAsync(recovered.Client, profile, operation, ct));
        Assert.Equal(3, await LocalCopyReplay.CatchUpAsync(recovered.Client, profile, 1, ct));
        Assert.Equal("original transfer", File.ReadAllText(target));
        await TestExplorerAsync(build.Root, profile, Path.GetDirectoryName(source)!, Path.GetDirectoryName(target)!,
            recovered, ct);
        Assert.Empty(Directory.EnumerateFiles(profile, "metadata.db*"));
        if (Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_SECOND_DRIVE") is { Length: 1 } second)
        {
            await QualifyVolumesAsync(build.Root, profile, root, second[0], recovered, ct);
            Checked("two volumes");
        }
        if (Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_DESKTOP_SMOKE") == "1")
        {
            await TestDesktopAsync(build, profile, Path.GetDirectoryName(source)!, Path.GetDirectoryName(target)!,
                recovered, containment, ct);
            Checked("desktop recovery");
        }
        Assert.True(await BackgroundRuntime.StopAsync(ct));
        await using var reopened = await BackgroundRuntime.OpenAsync(ct, containment);
        Assert.False((await reopened.Client.GetLocalCopyAdmissionAsync(ct)).Frozen);
        Assert.Equal(saved, await LocalCopyPilot.GetReceiptAsync(reopened.Client, profile, operation, ct));
        await TestInterruptionAsync(build, profile, Path.GetDirectoryName(source)!, Path.GetDirectoryName(target)!,
            reopened, containment, ct);
    }

    private static async Task TestInterruptionAsync(PilotGeneration build, string profile, string input, string output,
        PilotSession session, JobObject containment, CancellationToken ct)
    {
        var source = Path.Combine(input, "interrupted.bin");
        var target = Path.Combine(output, Path.GetFileName(source));
        WriteSample(source);
        var revision = FileRevision.Read(source);
        await using var peer = await PilotRuntime.ConnectAsync(build.Root, profile, ct);
        var operation = LocalCopyPilot.ReserveShared(profile, source, target);
        var id = operation.ToString("N");
        var send = session.Client.SubmitLocalCopyAsync(id, source, target, ct);
        var epoch = session.Epoch;
        await ParkAsync(peer, id, send, ct);
        Assert.Equal("accepted", (await peer.Client.GetLocalCopySnapshotAsync(id, ct)).State);
        Assert.False(await BackgroundRuntime.StopAsync(ct));
        var owner = PilotEndpoint.Read(profile, build.Digest)!;
        Assert.Equal(epoch, owner.Epoch);
        using var engine = owner.OpenEngine(build.Root)!;
        engine.Kill();
        await engine.WaitForExitAsync(ct);
        Assert.NotNull(await Record.ExceptionAsync(() => send.WaitAsync(ct)));
        await using var recovered = await PilotRuntime.ConnectAsync(build.Root, profile, ct);
        var client = recovered.Client;
        var receipt = await LocalCopyPilot.GetReceiptAsync(client, profile, operation, ct);
        Assert.Equal("needsReview", receipt.Status);
        Assert.False(receipt.UndoEligible);
        Assert.Equal([id], await client.GetLocalCopyReviewsAsync(recovered.Epoch, ct));
        Assert.False(await BackgroundRuntime.StopAsync(ct));
        var command = Guid.NewGuid().ToString("N");
        Task<bool> Preserve(string generation, string key, string digest, long version = 0) =>
            client.PreserveLocalCopyReviewAsync(generation, id, key, receipt.ReceiptId, digest, version, ct);
        await Assert.ThrowsAsync<IpcException>(() => Preserve(epoch, command, receipt.IntentDigest));
        await Assert.ThrowsAsync<IpcException>(() => Preserve(recovered.Epoch, command, "changed"));
        await Assert.ThrowsAsync<IpcException>(() => Preserve(recovered.Epoch, command, receipt.IntentDigest, 1));
        Assert.True(await Preserve(recovered.Epoch, command, receipt.IntentDigest));
        Assert.True(await Preserve(recovered.Epoch, command, receipt.IntentDigest));
        await Assert.ThrowsAsync<IpcException>(() => Preserve(recovered.Epoch, Guid.NewGuid().ToString("N"), receipt.IntentDigest));
        Assert.Empty(await client.GetLocalCopyReviewsAsync(recovered.Epoch, ct));
        Assert.True(await BackgroundRuntime.StopAsync(ct));
        await using var again = await BackgroundRuntime.OpenAsync(ct, containment);
        Assert.Empty(await again.Client.GetLocalCopyReviewsAsync(again.Epoch, ct));
        Assert.Equal(receipt, await LocalCopyPilot.SubmitAsync(again.Client, profile, operation, ct));
        Assert.Equal(revision, FileRevision.Read(source));
        Assert.False(File.Exists(target));
        Assert.True(await BackgroundRuntime.StopAsync(ct));
        CheckReviewLedger(profile, receipt, command);
    }

    // Exercise the read-only update reader against the real engine's
    // interruption. A pause may land before or after staging starts.
    private static void CheckReviewLedger(string profile, LocalCopyReceipt receipt, string command)
    {
        var queue = Path.Combine(profile, "transfer-queue");
        using var catalog = new LocalDatabase(Path.Combine(queue, "copy-index.db"), readOnly: true);
        var version = checked((int)catalog.Scalar("PRAGMA user_version"));
        Assert.InRange(version, 5, 8);
        var id = receipt.OperationId;
        var receipts = new Dictionary<string, LocalCopyReceipt> { [id] = receipt };
        Assert.Throws<InvalidDataException>(() =>
            PilotPreservedCopy.Read(catalog, version, PilotSelection.FolderCreation, receipts));
        var review = Assert.Single(PilotPreservedCopy.Read(catalog, version, PilotSelection.Latest, receipts));
        Assert.Equal(id, review.Key);
        Assert.Equal(command, review.Value.Command);
        Assert.Equal(receipt.Destination, review.Value.Destination);
        using var ticket = new LocalDatabase(Path.Combine(queue, id + ".queue"), readOnly: true);
        var layout = ticket.Scalar("PRAGMA user_version");
        Assert.Throws<InvalidDataException>(() =>
            review.Value.CheckTicket(ticket, layout, profile + ".other", id, receipt));
        var publication = review.Value.CheckTicket(ticket, layout, profile, id, receipt);
        if (ticket.Scalar("SELECT count(*) FROM copy_stage") == 0)
        {
            Assert.Null(publication);
            return;
        }

        // This worker was killed before publishing. A recorded stage alone
        // must never qualify as an interrupted publication in an update.
        Assert.NotNull(publication);
        long remaining = long.MaxValue;
        var error = Record.Exception(() =>
            publication.Seal(profile, Guid.ParseExact(id, "N"), ref remaining, CancellationToken.None));
        Assert.True(error is InvalidDataException or IOException, error?.ToString());
    }

    private static async Task TestExplorerAsync(string root, string profile, string input, string output,
        PilotSession session, CancellationToken ct)
    {
        using var route = new ExplorerEngineRoute(root, profile, input, output);
        Assert.False(await BackgroundRuntime.StopAsync(ct));
        await using var browser = new BackendSession { EngineExplorer = true, BackgroundBrowser = route.Browser };
        await browser.StartAsync(ct);
        Assert.NotNull(browser.Handshake?.ExplorerBrowserMethods);
        using var service = Process.GetProcessById(browser.ServiceProcessId!.Value);
        Assert.Equal(route.Browser!.Service, service.MainModule!.FileName, ignoreCase: true);
        service.Kill();
        await service.WaitForExitAsync(ct);
        var source = Path.Combine(input, "Explorer copy.txt");
        File.WriteAllText(source, "Explorer");
        var rows = await route.EnqueueAsync(new TransferManagerViewModel(), [source], output, false, true, null);
        var row = Assert.Single(rows);
        Assert.True(await row.CompletionTask.WaitAsync(ct) == TransferOperationStatus.Completed, row.ErrorMessage);
        var target = Path.Combine(output, Path.GetFileName(source));
        Assert.Equal("Explorer", File.ReadAllText(target));
        await using var control = new PilotDesktopController(root, profile, safeMode: false);
        var state = await control.RefreshAsync(true, ct);
        Assert.Equal(session.EngineId, state.EngineId);
        var copy = Assert.Single(state.Copies, c => c.Name.Contains(source, StringComparison.Ordinal));
        Assert.True(copy.UndoEligible);
        await control.ChangeHistoryAsync(copy, ct);
        Assert.False(File.Exists(target));
        var undo = Assert.Single((await control.RefreshAsync(true, ct)).Copies, c => c.Id == copy.Id);
        Assert.True(undo.RedoEligible);
        await control.ChangeHistoryAsync(undo, ct);
        Assert.Equal("Explorer", File.ReadAllText(target));
    }
}
