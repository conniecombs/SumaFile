using System.Diagnostics;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private sealed class DesktopSmokeAttribute : FactAttribute
    {
        public DesktopSmokeAttribute(bool delta = false)
        {
            if (Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_DESKTOP_SMOKE") != "1")
                Skip = "Use test-engine-pilot.ps1 -DesktopSmoke for offscreen WinUI tests.";
            if (delta && Environment.GetEnvironmentVariable("SUMAFILE_DELTA_PILOT") != "1")
                Skip = "Use test-engine-pilot.ps1 -DesktopSmoke -Delta for signed preparation.";
        }
    }

    private static ProcessStartInfo WindowStart(string root, string mode)
    {
        var desktop = Path.Combine(root, "desktop");
        return new(Path.Combine(desktop, "SumaFile.exe"))
        {
            WorkingDirectory = desktop, UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden, ArgumentList = { mode },
        };
    }

    private static ProcessStartInfo ExplorerStart(string root, ProfileFixture fixture)
    {
        var start = WindowStart(root, "--engine-explorer");
        start.ArgumentList.Add("--no-plugins");
        start.ArgumentList.Add(Path.GetFileName(fixture.Root)["smoke-".Length..]);
        return start;
    }

    [DesktopSmoke]
    public async Task WriterModeRejectsConflictingWindowsBeforeStartup()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        using var job = JobObject.CreateKillOnCloseOnly();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var ordinary in new[] { false, true })
        {
            using var other = ordinary ? WriterModeGate.EnterEngine() : WriterModeGate.EnterOrdinary();
            var start = WindowStart(root, ordinary ? "--classic-menu-smoke" : "--engine-explorer");
            if (!ordinary) start.ArgumentList.Add("--no-plugins");
            var before = Directory.GetFileSystemEntries(root).Order().ToArray();
            using var window = Process.Start(start)!;
            job.Assign(window);
            await window.WaitForExitAsync(deadline.Token);
            Assert.Equal(3, window.ExitCode);
            Assert.Equal(before, Directory.GetFileSystemEntries(root).Order().ToArray());
        }
    }

    [DesktopSmoke]
    public async Task ClassicWindowShowsNativeMenusAtBothWidths()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var existing = Directory.GetFiles(root, "menu-*.json");
        using var job = JobObject.CreateKillOnCloseOnly();
        var measure = Environment.GetEnvironmentVariable("SUMAFILE_MENU_LOAD") == "1";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(measure ? 360 : 45));
        var start = WindowStart(root, "--classic-menu-smoke");
        if (measure) start.Environment["SIMPLEFILE_SERVICE_PATH"] = Path.Combine(root, "desktop", "simplefile-service.exe");
        using var window = Process.Start(start)!;
        job.Assign(window);
        await window.WaitForExitAsync(deadline.Token);
        Assert.Equal(0, window.ExitCode);
        var report = Assert.Single(Directory.GetFiles(root, "menu-*.json").Except(existing));
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(report, deadline.Token));
        Assert.True(json.RootElement.GetProperty("passed").GetBoolean(), json.RootElement.GetProperty("failure").GetString());
        Assert.Equal(16, json.RootElement.GetProperty("openMilliseconds").GetArrayLength());
        var layouts = json.RootElement.GetProperty("layouts").EnumerateArray().ToArray();
        Assert.Equal(16, layouts.Length);
        Assert.All(layouts, layout => Assert.True(layout.GetProperty("Gap").GetDouble() >= -1));
        Assert.All(layouts.Where(layout => layout.GetProperty("Width").GetInt32() == 520),
            layout => Assert.True(layout.GetProperty("Compact").GetBoolean()));
        Assert.False(layouts[^1].GetProperty("Compact").GetBoolean());
        Assert.True(layouts[^1].GetProperty("Caption").GetBoolean());
        Assert.Equal(layouts[0].GetProperty("Compact").GetBoolean(), layouts[4].GetProperty("Compact").GetBoolean());
        if (measure) Assert.Equal(4, json.RootElement.GetProperty("load").GetArrayLength());
        var plugins = json.RootElement.GetProperty("manifests");
        if (measure && Environment.GetEnvironmentVariable("SUMAFILE_MENU_MANIFESTS") == "1")
        {
            Assert.Equal(3, plugins.GetProperty("Manifests").GetArrayLength());
            Assert.Equal(28, plugins.GetProperty("MenuVisits").GetInt32());
            Assert.Equal(28, plugins.GetProperty("PaletteVisits").GetInt32());
        }
        else Assert.Equal(JsonValueKind.Null, plugins.ValueKind);
    }

    [DesktopSmoke]
    public Task ExplorerWindowSubmitsThroughTheRunningEngineExactlyOnce() => ExerciseWindowCopyAsync("one");

    [DesktopSmoke]
    public Task ExplorerWindowCopiesMultipleFilesThroughItsPrivateClipboard() => ExerciseWindowCopyAsync("paste");

    [DesktopSmoke]
    public Task ExplorerWindowCopiesMultipleFilesToTheOtherPane() => ExerciseWindowCopyAsync("pane");

    [DesktopSmoke]
    public Task ExplorerWindowCopiesFolderContentsIntoMatchingSubfolders() => ExerciseWindowCopyAsync("folder");

    [DesktopSmoke]
    public Task ExplorerWindowCreatesOneMatchingFolderOnlyAfterConfirmation() => ExerciseWindowCopyAsync("create-folder");

    [DesktopSmoke]
    public Task ExplorerWindowReviewsOnlyExistingFilesAndRejectsStaleConsent() => ExerciseWindowCopyAsync("skip");

    [DesktopSmoke]
    public Task ExplorerWindowReviewsExistingFilesInsideFolderCopies() => ExerciseWindowCopyAsync("folder-skip");

    [DesktopSmoke]
    public Task ExplorerWindowSkipsAnExistingFileWithoutOfferingUndo() => ExerciseWindowCopyAsync("skip-all");

    [DesktopSmoke]
    public Task ExplorerWindowKeepsBothFilesOnlyAfterCurrentConsent() => ExerciseWindowCopyAsync("keep-both");

    [DesktopSmoke]
    public Task ExplorerWindowReplacesOnlyAfterCurrentSecondConfirmation() => ExerciseWindowCopyAsync("replace");

    [DesktopSmoke]
    public Task ExplorerWindowKeepsBothFilesAlongsideAnIndependentCopy() => ExerciseWindowCopyAsync("keep-both-many");

    [DesktopSmoke]
    public Task ExplorerWindowRequiresCurrentConsentForOneEngineMove() => ExerciseWindowCopyAsync("move");

    [DesktopSmoke]
    public Task ExplorerWindowMovesOnlyTheReviewedFilesToTheOtherPane() => ExerciseWindowCopyAsync("move-many");

    [DesktopSmoke]
    public Task ExplorerWindowMovesReviewedFolderContentsAndKeepsTheSourceFolders() => ExerciseWindowCopyAsync("move-folder");

    [DesktopSmoke]
    public Task ExplorerWindowShowsPartialResultsWhenAQueuedMoveIsCancelled() => ExerciseWindowCopyAsync("move-partial");

    private static async Task ExerciseWindowCopyAsync(string selection)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = deadline.Token;
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = await FrozenAdapterAsync(ct, root);
        const string name = "explorer-smoke.bin";
        var createFolder = selection == "create-folder";
        var moveFolder = selection == "move-folder";
        var folder = moveFolder || selection is "folder" or "folder-skip";
        var skip = selection is "skip" or "folder-skip" or "skip-all";
        var keepBoth = selection is "keep-both" or "keep-both-many";
        var replace = selection == "replace";
        var targetFolder = f.Output(folder ? @"target\source" : "target");
        Directory.CreateDirectory(f.Input("source"));
        Directory.CreateDirectory(targetFolder);
        var source = f.Input(Path.Combine("source", name));
        var target = Path.Combine(targetFolder, name);
        var alternate = Path.Combine(targetFolder, "explorer-smoke (2).bin");
        File.WriteAllBytes(source, System.Security.Cryptography.RandomNumberGenerator.GetBytes(1024 * 1024));
        var original = Hash(source);
        var move = moveFolder || selection is "move" or "move-many" or "move-partial";
        var cancelSecond = selection == "move-partial";
        var expected = createFolder || selection is "one" or "skip-all" or "move" or "keep-both" or "replace" ? 1 : 2;
        var submitted = cancelSecond ? 1 : expected;
        var sourceRevision = FileRevision.Read(source);
        var relative = folder ? @"child\résumé.txt" : "résumé.txt";
        var second = Path.Combine(f.Input("source"), relative);
        var secondOutput = Path.Combine(targetFolder, relative);
        var child = Path.GetDirectoryName(secondOutput)!;
        if (folder)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(second)!);
            Directory.CreateDirectory(child);
            File.WriteAllText(Path.Combine(child, "unrelated.txt"), "keep this too");
        }
        if (expected > 1) File.WriteAllText(second, "second source");
        if (folder) File.SetAttributes(second, File.GetAttributes(second) | FileAttributes.Hidden);
        var inputFolder = f.Input("source");
        var inputChild = Path.GetDirectoryName(second)!;
        var inputBefore = FileRevision.Read(inputFolder);
        var inputChildBefore = FileRevision.Read(inputChild);
        var secondRevision = expected > 1 ? FileRevision.Read(second) : null;
        if (skip || keepBoth || replace) File.WriteAllText(target, "previous contents");
        var existing = skip || keepBoth || replace ? FileRevision.Read(target) : null;
        var before = FileRevision.Read(child);
        File.WriteAllText(f.Output("sentinel.txt"), "keep");
        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        await using var session = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        var client = session.Client;
        var frozen = await client.GetLocalCopyAdmissionAsync(ct);
        var open = await client.SetLocalCopyAdmissionAsync(session.Epoch, Guid.NewGuid().ToString("N"),
            frozen.Version, false, ct);
        // This independent client stands in for the control window. Explorer
        // runs in a separate real WinUI process with its own general service.
        using var recovery = Process.GetCurrentProcess();
        PilotUiLifetime.RecordLaunch(f.Profile, recovery);
        var start = ExplorerStart(root, f);
        start.Environment["SUMAFILE_EXPLORER_SELECTION_TEST"] = selection;
        using var window = Process.Start(start)!;
        try
        {
            job.Assign(window);
            await window.WaitForExitAsync(ct);
            Assert.Equal(0, window.ExitCode);
        }
        finally { await ReapCopyFixtureAsync(window); }

        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(f.Root, "explorer-result.json"), ct));
        var failure = report.RootElement.GetProperty("failure").GetString();
        Assert.True(failure is null, failure);
        Assert.Equal(18, report.RootElement.GetProperty("denials").GetInt32());
        var id = report.RootElement.GetProperty("operationId").GetString();
        Assert.True(Guid.TryParseExact(id, "N", out _));
        var ids = report.RootElement.GetProperty("operationIds").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Equal(submitted, ids.Distinct().Count());
        Assert.Contains(id, ids);
        var page = await client.GetLocalCopyPageAsync(session.Epoch, 0, 0, 64, ct);
        Assert.All(page.Entries, entry => Assert.Contains(entry.OperationId, ids));
        var receipts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in ids)
        {
            var skipped = skip && id == operation;
            Assert.Equal(["accepted", skipped ? "failed" : "completed", "acknowledged"],
                page.Entries.Where(entry => entry.OperationId == operation).Select(entry => entry.State));
            var snapshot = await LocalCopyPilot.ReadSnapshotAsync(client, f.Profile, Guid.ParseExact(operation!, "N"), ct);
            Assert.True(snapshot.Acknowledged);
            var receipt = Assert.IsType<SimpleFile.Ipc.LocalCopyReceipt>(snapshot.Receipt);
            Assert.True(receipts.Add(receipt.ReceiptId));
            if (createFolder)
            {
                var created = Path.Combine(targetFolder, "source");
                Assert.Equal("folderCreated", receipt.Reason);
                Assert.False(receipt.UndoEligible);
                Assert.Equal(inputFolder, receipt.Source);
                Assert.Equal(inputBefore, receipt.SourceRevision);
                Assert.Equal(created, receipt.Destination);
                Assert.Equal(FileRevision.Read(created), receipt.Revision);
                Assert.Empty(Directory.EnumerateFileSystemEntries(created));
                Assert.Equal(sourceRevision, FileRevision.Read(source));
                Assert.Equal(source, Assert.Single(Directory.EnumerateFileSystemEntries(inputFolder)));
                continue;
            }
            Assert.Equal(operation == id ? source : second, receipt.Source);
            Assert.Equal(!skipped, receipt.UndoEligible);
            Assert.Equal(operation != id ? secondOutput : keepBoth ? alternate : target, receipt.Destination);
            if (replace)
            {
                var retained = Path.Combine(f.Profile, $"replace-{id}.kept");
                Assert.True(LocalCopyPilot.SameMovedFile(existing!, FileRevision.Read(retained)));
                Assert.Equal("previous contents", File.ReadAllText(retained));
                Assert.Equal(sourceRevision, receipt.SourceRevision);
                Assert.Equal(FileRevision.Read(target), receipt.Revision);
            }
            if (keepBoth && operation == id)
            {
                Assert.Equal("published", receipt.Reason);
                Assert.Equal(sourceRevision, receipt.SourceRevision);
                Assert.Equal(FileRevision.Read(alternate), receipt.Revision);
                Assert.Equal(original, Hash(alternate));
                var sibling = submitted > 1 ? FileRevision.Read(secondOutput) : null;
                await ApplyHistory(client, session.Epoch, receipt, HistoryCommand(), 0, "undo", ct);
                Assert.False(File.Exists(alternate));
                Assert.Equal(existing, FileRevision.Read(target));
                if (sibling is not null) Assert.Equal(sibling, FileRevision.Read(secondOutput));
                await ApplyHistory(client, session.Epoch, receipt, HistoryCommand(), 1, "redo", ct);
                Assert.Equal(original, Hash(alternate));
                if (sibling is not null) Assert.Equal(sibling, FileRevision.Read(secondOutput));
            }
            if (move)
            {
                Assert.Equal("moved", receipt.Reason);
                Assert.Equal(operation == id ? sourceRevision : secondRevision, receipt.SourceRevision);
                Assert.Equal(FileRevision.Read(receipt.Destination), receipt.Revision);
            }
            if (skipped)
            {
                Assert.Equal("failed", receipt.Status);
                Assert.Equal("destinationExists", receipt.Reason);
                Assert.Null(receipt.Revision);
            }
        }
        var shell = Assert.Single(Directory.GetDirectories(f.Root, "explorer-*"));
        Assert.Empty(Directory.EnumerateFiles(shell, "*.queue", SearchOption.AllDirectories));
        Assert.Equal(submitted, Directory.GetFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue").Length);
        if (move) Assert.False(File.Exists(source));
        else Assert.Equal(original, Hash(source));
        if (skip || keepBoth)
        {
            Assert.False(string.IsNullOrEmpty(existing));
            Assert.Equal(existing, FileRevision.Read(target));
            Assert.Equal("previous contents", File.ReadAllText(target));
        }
        else if (!createFolder) Assert.Equal(original, Hash(target));
        Assert.False(File.Exists(f.Output(name)));
        Assert.Equal("keep", File.ReadAllText(f.Output("sentinel.txt")));
        Assert.Equal(f.Output("target"), Assert.Single(Directory.EnumerateDirectories(f.Output(""))));
        Assert.Equal(submitted + (keepBoth ? 1 : 0), Directory.GetFileSystemEntries(targetFolder).Length);
        if (folder)
        {
            Assert.Equal(targetFolder, Assert.Single(Directory.GetFileSystemEntries(f.Output("target"))));
            Assert.True(FileRevision.SameFolder(child, before));
            Assert.Equal("keep this too", File.ReadAllText(Path.Combine(child, "unrelated.txt")));
            Assert.Equal(new[] { secondOutput, Path.Combine(child, "unrelated.txt") }.Order(StringComparer.Ordinal),
                Directory.GetFileSystemEntries(child).Order(StringComparer.Ordinal));
        }
        if (moveFolder)
        {
            Assert.True(FileRevision.SameFolder(inputFolder, inputBefore));
            Assert.True(FileRevision.SameFolder(inputChild, inputChildBefore));
            Assert.Equal(inputChild, Assert.Single(Directory.GetFileSystemEntries(inputFolder)));
            Assert.Empty(Directory.GetFileSystemEntries(inputChild));
            Assert.True(File.GetAttributes(secondOutput).HasFlag(FileAttributes.Hidden));
        }
        if (expected > 1)
        {
            if (move && !cancelSecond) Assert.False(File.Exists(second));
            else Assert.Equal("second source", File.ReadAllText(second));
            if (cancelSecond) Assert.False(File.Exists(secondOutput));
            else Assert.Equal("second source", File.ReadAllText(secondOutput));
        }
        f.CheckHistory(submitted, submitted - (skip || createFolder ? 1 : 0));
        var closed = await client.SetLocalCopyAdmissionAsync(session.Epoch, Guid.NewGuid().ToString("N"),
            open.Version, true, ct);
        Assert.True(closed.Frozen && closed.Drained);
        await client.ShutdownAsync(ct);
        await supervisor.WaitForExitAsync(ct);
        Assert.Equal(0, supervisor.ExitCode);
    }

    [DesktopSmoke]
    public async Task ExplorerProcessLossReattachesToOneLiveCopyWithoutSubmittingOrAcknowledging()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = deadline.Token;
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = await FrozenAdapterAsync(ct, root);
        const string name = "observer.bin";
        File.WriteAllBytes(f.Input(name), System.Security.Cryptography.RandomNumberGenerator.GetBytes(1024 * 1024));
        var hash = Hash(f.Input(name));
        var id = f.Reserve(name);
        var op = id.ToString("N");
        var marker = Path.Combine(f.Profile, "acceptance.ready");
        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job, op);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        await using var owner = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        await using var control = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        var client = control.Client;
        var initial = await client.GetLocalCopyAdmissionAsync(ct);
        await client.SetLocalCopyAdmissionAsync(control.Epoch, Guid.NewGuid().ToString("N"), initial.Version, false, ct);
        using var recovery = Process.GetCurrentProcess();
        PilotUiLifetime.RecordLaunch(f.Profile, recovery);

        // Leave projection and ACK until both observers have exited. The short
        // test barrier is only needed to park the runner, not to launch WinUI.
        var pending = f.Submit(owner.Client, id, name, ct);
        while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
        Assert.False(pending.IsCompleted);
        await client.SetLocalCopyPauseAsync(control.Epoch, op, Guid.NewGuid().ToString("N"), 0, true, ct);
        File.Delete(marker);
        while (!(await client.GetLocalCopyPauseAsync(control.Epoch, op, ct)).Paused) await Task.Delay(10, ct);

        await ObserveAsync(kill: true);
        await ObserveAsync(kill: false);
        Assert.Equal("published", (await pending).Reason);
        var beforeAck = await client.GetLocalCopyPageAsync(control.Epoch, 0, 0, 64, ct);
        Assert.Equal(["accepted", "completed"], beforeAck.Entries.Select(entry => entry.State));
        Assert.All(beforeAck.Entries, entry => Assert.Equal(op, entry.OperationId));
        Assert.Equal("published", (await LocalCopyPilot.GetReceiptAsync(owner.Client, f.Profile, id, ct)).Reason);
        var page = await client.GetLocalCopyPageAsync(control.Epoch, 0, 0, 64, ct);
        Assert.Equal(["accepted", "completed", "acknowledged"], page.Entries.Select(entry => entry.State));
        Assert.All(page.Entries, entry => Assert.Equal(op, entry.OperationId));
        Assert.Single(Directory.EnumerateFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
        var shells = Directory.GetDirectories(f.Root, "explorer-*");
        Assert.Equal(2, shells.Length);
        foreach (var shell in shells) Assert.Empty(Directory.EnumerateFiles(shell, "*.queue", SearchOption.AllDirectories));
        Assert.Equal(hash, Hash(f.Input(name)));
        Assert.Equal(hash, Hash(f.Output(name)));
        f.CheckHistory(1, 1);
        var current = await client.GetLocalCopyAdmissionAsync(ct);
        var closed = await client.SetLocalCopyAdmissionAsync(control.Epoch, Guid.NewGuid().ToString("N"), current.Version, true, ct);
        Assert.True(closed.Frozen && closed.Drained);
        await client.ShutdownAsync(ct);
        await supervisor.WaitForExitAsync(ct);
        Assert.Equal(0, supervisor.ExitCode);

        async Task ObserveAsync(bool kill)
        {
            var nonce = Guid.NewGuid().ToString("N");
            var path = Path.Combine(f.Root, $"explorer-result-{nonce}.json");
            using var ready = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\SumaFile.ExplorerReady." + nonce);
            var start = ExplorerStart(root, f);
            start.Environment["SUMAFILE_EXPLORER_OBSERVER"] = nonce;
            start.Environment["SUMAFILE_EXPLORER_OPERATION"] = op;
            using var ui = Process.Start(start)!;
            try
            {
                job.Assign(ui);
                while (!ready.WaitOne(0))
                {
                    if (ui.HasExited)
                        throw new IOException(File.Exists(path) ? await File.ReadAllTextAsync(path, ct) :
                            $"Explorer exited with code {ui.ExitCode} before restoring the row.");
                    await Task.Delay(25, ct);
                }
                Assert.False(pending.IsCompleted);
                Assert.False(File.Exists(f.Output(name)));
                var live = await client.GetLocalCopyPageAsync(control.Epoch, 0, 0, 64, ct);
                var accepted = Assert.Single(live.Entries);
                Assert.Equal(op, accepted.OperationId);
                Assert.Equal("accepted", accepted.State);
                if (kill) ui.Kill(entireProcessTree: false);
                else await client.SetLocalCopyPauseAsync(control.Epoch, op, Guid.NewGuid().ToString("N"), 1, false, ct);
                await ui.WaitForExitAsync(ct);
                if (kill)
                {
                    Assert.NotEqual(0, ui.ExitCode);
                    Assert.False(File.Exists(path));
                    return;
                }
                Assert.Equal(0, ui.ExitCode);
                using var report = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct));
                var failure = report.RootElement.GetProperty("failure").GetString();
                Assert.True(failure is null, failure);
                Assert.Equal(op, report.RootElement.GetProperty("operationId").GetString());
            }
            finally { await ReapCopyFixtureAsync(ui); }
        }
    }

    [DesktopSmoke]
    public async Task ActualWindowLossWhileParkedRestoresOneCompletedCopy()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = deadline.Token;
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = await FrozenAdapterAsync(ct, root);
        const string name = "recovery.bin";
        File.WriteAllBytes(f.Input(name), System.Security.Cryptography.RandomNumberGenerator.GetBytes(1024 * 1024));
        var id = f.Reserve(name);
        var op = id.ToString("N");
        var marker = Path.Combine(f.Profile, "acceptance.ready");
        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job, op);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        await using var session = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        var client = session.Client;
        var admission = await client.GetLocalCopyAdmissionAsync(ct);
        await client.SetLocalCopyAdmissionAsync(session.Epoch, Guid.NewGuid().ToString("N"), admission.Version, false, ct);
        var pending = f.Submit(client, id, name, ct);
        while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
        Assert.False(pending.IsCompleted);
        await using var control = await PilotRuntime.ConnectAsync(root, f.Profile, ct);
        await control.Client.SetLocalCopyPauseAsync(session.Epoch, op, Guid.NewGuid().ToString("N"), 0, true, ct);
        File.Delete(marker);
        while (!(await control.Client.GetLocalCopyPauseAsync(session.Epoch, op, ct)).Paused) await Task.Delay(10, ct);

        // The event fires only after the selected copy and its controls have rendered.
        var lost = await ProbeAsync("parked");
        Assert.True(lost.CanRestart && lost.CrashCount == 1);
        Assert.False(File.Exists(f.Output(name)));
        await control.Client.SetLocalCopyPauseAsync(session.Epoch, op, Guid.NewGuid().ToString("N"), 1, false, ct);
        Assert.Equal("published", (await pending).Reason);
        await Task.Delay(lost.RetryAfter, ct);
        var restored = await ProbeAsync("completed");
        Assert.False(restored.CanRestart);
        Assert.Equal(0, restored.LastExitCode);
        Assert.Equal(Hash(f.Input(name)), Hash(f.Output(name)));
        f.CheckHistory(1, 1);
        var page = await client.GetLocalCopyPageAsync(session.Epoch, 0, 0, 64, ct);
        Assert.Equal(["accepted", "completed", "acknowledged"], page.Entries.Select(entry => entry.State));
        Assert.All(page.Entries, entry => Assert.Equal(op, entry.OperationId));
        Assert.Single(page.Entries, entry => entry.Receipt is not null);
        var current = await client.GetLocalCopyAdmissionAsync(ct);
        var frozen = await client.SetLocalCopyAdmissionAsync(session.Epoch, Guid.NewGuid().ToString("N"),
            current.Version, true, ct);
        Assert.True(frozen.Frozen && frozen.Drained);
        await client.ShutdownAsync(ct);
        await supervisor.WaitForExitAsync(ct);

        async Task<PilotUiStatus> ProbeAsync(string phase)
        {
            var nonce = Guid.NewGuid().ToString("N");
            using var pulse = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\SumaFile.PilotReady." + nonce);
            var start = WindowStart(root, "--copy-pilot");
            start.Environment["SUMAFILE_PILOT_READY"] = nonce;
            start.Environment["SUMAFILE_PILOT_SMOKE"] = phase;
            start.Environment["SUMAFILE_PILOT_SMOKE_ID"] = op;
            start.Environment["SUMAFILE_PILOT_SAFE"] = "0";
            start.Environment["SIMPLEFILE_APP_DATA_DIR"] = f.Profile;
            start.Environment["SIMPLEFILE_METADATA_DB"] = Path.Combine(f.Profile, "metadata.db");
            using var ui = Process.Start(start)!;
            job.Assign(ui);
            PilotUiLifetime.RecordLaunch(f.Profile, ui);
            while (!pulse.WaitOne(0))
            {
                Assert.False(ui.HasExited, $"Window exited before rendering {phase}.");
                await Task.Delay(50, ct);
            }
            if (phase == "parked") ui.Kill(entireProcessTree: false);
            await ui.WaitForExitAsync(ct);
            return PilotUiLifetime.RecordExit(f.Profile, ui);
        }
    }
}
