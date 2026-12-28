using System.Diagnostics;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    internal static int HandoffWorker(string token, string operation, string cut)
    {
        if (!Guid.TryParseExact(token, "N", out _) || !Guid.TryParseExact(operation, "N", out var id) ||
            cut is not ("before-archive" or "archived" or "prepared" or "published" or "withdrawn" or "returned")) return 2;
        var returning = cut is "withdrawn" or "returned";
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT");
        if (root is null || Path.GetFileName(root) != token ||
            BackgroundTransfers.Install != Path.Combine(root, "app") ||
            (SumaFilePaths.DataDirectory != Path.Combine(root, returning ? "legacy-return" : "legacy") &&
                SumaFilePaths.DataDirectory != Path.Combine(root, "legacy-moves")) ||
            File.ReadAllText(Path.Combine(root, "handoff.token")) != $"{operation}:{cut}") return 3;
        WriterModeGate.ProtectBackground();
        var item = BackgroundQueue.Available(default).Single(candidate => candidate.Job.Id == id);
        void Stop(string step) { if (step == cut) Environment.Exit(86); }
        if (returning) BackgroundQueue.ReturnUnaccepted(item, default, Stop);
        else BackgroundQueue.TransferOwnership(BackgroundQueue.Prepare(item, default), default, Stop);
        return 4;
    }

    private static async Task InterruptHandoffAsync(string stage, Guid id, string cut, JobObject containment,
        CancellationToken ct)
    {
        File.WriteAllText(Path.Combine(stage, "handoff.token"), $"{id:N}:{cut}");
        using var worker = Process.Start(new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = BackgroundTransfers.Install, UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { typeof(BackgroundEngineTests).Assembly.Location, "--background-handoff",
                Path.GetFileName(stage), id.ToString("N"), cut },
        })!;
        containment.Assign(worker);
        await worker.WaitForExitAsync(ct);
        Assert.Equal(86, worker.ExitCode);
    }

    [StagedFact]
    public async Task ReturningUnacceptedTransfersSurvivesBothRenamesWithOfflineFolders()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "legacy-return");
        var input = Directory.CreateDirectory(Path.Combine(root, "return-source")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "return-target")).FullName;
        var store = new TransferQueueStore();
        using (WriterModeGate.EnterOrdinary())
        {
            foreach (var move in new[] { false, true })
            foreach (var cut in new[] { "withdrawn", "returned", "archived" })
            {
                var file = Path.Combine(input, cut + (move ? ".move" : ".copy"));
                File.WriteAllText(file, cut);
                using var ticket = store.Reserve([file], output, move, null,
                    cut == "returned" ? null : FileRevision.CheckTransferFolder(output));
            }
        }
        using var mode = WriterModeGate.EnterBackground();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var containment = JobObject.CreateKillOnCloseOnly();
        var ct = deadline.Token;
        await using var session = await BackgroundRuntime.OpenAsync(ct, containment);
        var profile = BackgroundTransfers.Profile;
        var jobs = BackgroundQueue.Available(ct);
        Assert.Equal(6, jobs.Length);
        foreach (var job in jobs)
        {
            var review = BackgroundQueue.Prepare(job, ct);
            if (Path.GetFileNameWithoutExtension(job.Job.FirstSource) == "archived")
                Assert.Throws<OperationCanceledException>(() => BackgroundQueue.TransferOwnership(review, ct,
                    at => { if (at == "archived") throw new OperationCanceledException(); }));
            else BackgroundQueue.TransferOwnership(review, ct);
        }
        Directory.Move(input, input + "-away");
        Directory.Move(output, output + "-away");
        var engine = new TransferQueueStore(profile);
        await using var monitor = new PilotDesktopController(BackgroundTransfers.Install, profile, false);
        var shown = await monitor.RefreshAsync(true, ct);
        foreach (var item in BackgroundQueue.Available(ct))
        {
            Assert.True(item.Archived);
            var id = item.Job.Id;
            var cut = Path.GetFileNameWithoutExtension(item.Job.FirstSource);
            var ordinary = store.TicketPrefix(id) + ".queue";
            var proposal = engine.TicketPrefix(id) + ".queue";
            using (new TransferTicket(id, engine.TicketPrefix(id), requireNewLease: true))
                Assert.Throws<IOException>(() => BackgroundQueue.ReturnUnaccepted(item, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                monitor.ReturnSavedTransferAsync(item, "stale", ct));
            if (cut != "archived")
            {
                await InterruptHandoffAsync(root, id, cut, containment, ct);
                Assert.Equal(cut == "returned", File.Exists(ordinary));
            }
            Assert.False(File.Exists(proposal));
            if (cut != "returned") await monitor.ReturnSavedTransferAsync(item, shown.Epoch!, ct);
            Assert.Equal(item.Hash, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(ordinary))));
            Assert.Throws<IOException>(() => BackgroundQueue.ReturnUnaccepted(item, ct));
        }
        Assert.Equal(0, (await session.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).HighWater);
        Assert.True(await BackgroundRuntime.StopAsync(ct));
        var restored = store.Available();
        Assert.Equal(6, restored.Count);
        Assert.Equal(3, restored.Count(job => job.Move));
        Assert.Empty(Directory.EnumerateFileSystemEntries(output + "-away"));
        Assert.Equal(6, Directory.EnumerateFiles(input + "-away").Count());
    }

    [StagedFact]
    public async Task InterruptedHandoffPreservesOriginalIdsAndCannotRunBothQueues()
    {
        var stage = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        Assert.True(Guid.TryParseExact(Path.GetFileName(stage), "N", out _));
        Assert.Equal(Path.Combine(stage, "app"), BackgroundTransfers.Install, ignoreCase: true);
        var previous = Environment.GetEnvironmentVariable("SIMPLEFILE_APP_DATA_DIR");
        var state = Path.Combine(stage, "legacy");
        Environment.SetEnvironmentVariable("SIMPLEFILE_APP_DATA_DIR", state);
        try
        {
            var input = Directory.CreateDirectory(Path.Combine(stage, "legacy-in")).FullName;
            var output = Directory.CreateDirectory(Path.Combine(stage, "legacy-out")).FullName;
            var store = new TransferQueueStore();
            var requests = new Dictionary<string, Guid>();
            var ignored = Path.Combine(input, "leave.txt");
            File.WriteAllText(ignored, "outside handoff");
            using (WriterModeGate.EnterOrdinary())
            {
                foreach (var cut in new[] { "before-archive", "archived", "prepared", "published" })
                {
                    var file = Path.Combine(input, cut + ".bin");
                    File.WriteAllText(file, "saved · " + cut);
                    using var ticket = store.Reserve([file], output, false, null,
                        requests.Count % 2 == 1 ? FileRevision.CheckTransferFolder(output) : null);
                    requests.Add(cut, ticket.Header.Id);
                }
                using var move = store.Reserve([ignored, Path.Combine(input, "published.bin")], output, true);
                using var started = store.Reserve([ignored], output, false);
                started.Mark(SavedTransferState.Running);
            }
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(100));
            var ct = limit.Token;
            using var mode = WriterModeGate.EnterBackground();
            using var containment = JobObject.CreateKillOnCloseOnly();
            var profile = BackgroundTransfers.Profile;
            await using var session = await BackgroundRuntime.OpenAsync(ct, containment);
            var queue = new TransferQueueStore(profile);
            Assert.Equal(4, BackgroundQueue.Available(ct).Length);
            foreach (var (cut, id) in requests)
            {
                var ordinary = store.TicketPrefix(id) + ".queue";
                var archive = Path.Combine(profile, $"legacy-{id:N}.saved");
                var proposal = queue.TicketPrefix(id) + ".queue";
                var target = Path.Combine(output, cut + ".bin");
                var hash = Fingerprint(ordinary);
                var candidate = Assert.Single(BackgroundQueue.Available(ct), j => j.Job.Id == id);
                var before = BackgroundQueue.Prepare(candidate, ct);
                using (store.Claim(id))
                {
                    Assert.DoesNotContain(BackgroundQueue.Available(ct), j => j.Job.Id == id);
                    Assert.Throws<IOException>(() => BackgroundQueue.TransferOwnership(before, ct));
                }
                File.WriteAllText(target, "foreign");
                Assert.Throws<IOException>(() => BackgroundQueue.TransferOwnership(before, ct));
                Assert.Equal("foreign", File.ReadAllText(target));
                FileRevision.DeleteConfirmed(target, FileRevision.Read(target));
                await InterruptHandoffAsync(stage, id, cut, containment, ct);
                Assert.Equal(cut == "before-archive", File.Exists(ordinary));
                Assert.Equal(cut != "before-archive", File.Exists(archive));
                Assert.Equal(hash, Fingerprint(File.Exists(archive) ? archive : ordinary));
                Assert.Equal(cut == "published", File.Exists(proposal));
                Assert.False(File.Exists(target));

                var pending = Assert.Single(BackgroundQueue.Available(ct), j => j.Job.Id == id);
                await using var monitor = new PilotDesktopController(BackgroundTransfers.Install, profile, false);
                var shown = await monitor.RefreshAsync(true, ct);
                var approval = BackgroundQueue.Prepare(pending, ct);
                Assert.Equal(id, await monitor.ImportAsync(approval, shown.Epoch!, ct));
                while ((await monitor.RefreshAsync(true, ct)).Submitting) await Task.Delay(20, ct);
                var result = await LocalCopyPilot.ReadSnapshotAsync(session.Client, profile, id, ct);
                Assert.Equal("completed", result.State);
                Assert.True(result.Acknowledged);
                Assert.Equal(1, result.ReceiptCount);
                Assert.Equal("saved · " + cut, File.ReadAllText(target));
                Assert.False(File.Exists(ordinary));
                Assert.Equal(hash, Fingerprint(archive));
                Assert.DoesNotContain(BackgroundQueue.Available(ct), j => j.Job.Id == id);
                Assert.ThrowsAny<IOException>(() => BackgroundQueue.TransferOwnership(approval, ct));
                if (pending.Archived)
                    Assert.Throws<IOException>(() => BackgroundQueue.ReturnUnaccepted(pending, ct));
            }
            Assert.True(await BackgroundRuntime.StopAsync(ct));
            await using var reopened = await BackgroundRuntime.OpenAsync(ct, containment);
            Assert.Empty(BackgroundQueue.Available(ct));
            Assert.Equal(12, (await reopened.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).HighWater);
            Assert.True(await BackgroundRuntime.StopAsync(ct));
            Assert.Equal(2, store.Available().Count);
            Assert.Equal("outside handoff", File.ReadAllText(ignored));
        }
        finally { Environment.SetEnvironmentVariable("SIMPLEFILE_APP_DATA_DIR", previous); }
    }
}
