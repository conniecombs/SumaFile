using System.Diagnostics;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private sealed class DesktopSmokeAttribute : FactAttribute
    {
        public DesktopSmokeAttribute()
        {
            if (Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_DESKTOP_SMOKE") != "1")
                Skip = "Use test-engine-pilot.ps1 -DesktopSmoke for offscreen WinUI tests.";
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
    public async Task ClassicWindowShowsNativeMenusAtBothWidths()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var existing = Directory.GetFiles(root, "menu-*.json");
        using var job = JobObject.CreateKillOnCloseOnly();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var window = Process.Start(WindowStart(root, "--classic-menu-smoke"))!;
        job.Assign(window);
        await window.WaitForExitAsync(deadline.Token);
        Assert.Equal(0, window.ExitCode);
        var report = Assert.Single(Directory.GetFiles(root, "menu-*.json").Except(existing));
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(report, deadline.Token));
        Assert.True(json.RootElement.GetProperty("passed").GetBoolean(), json.RootElement.GetProperty("failure").GetString());
        Assert.Equal(16, json.RootElement.GetProperty("openMilliseconds").GetArrayLength());
    }

    [DesktopSmoke]
    public async Task ExplorerWindowSubmitsThroughTheRunningEngineExactlyOnce()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = deadline.Token;
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = await FrozenAdapterAsync(ct, root);
        const string name = "explorer-smoke.bin";
        Directory.CreateDirectory(f.Input("source"));
        Directory.CreateDirectory(f.Output("target"));
        var source = f.Input(Path.Combine("source", name));
        var target = f.Output(Path.Combine("target", name));
        File.WriteAllBytes(source, System.Security.Cryptography.RandomNumberGenerator.GetBytes(1024 * 1024));
        var original = Hash(source);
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
        using var window = Process.Start(ExplorerStart(root, f))!;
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
        var page = await client.GetLocalCopyPageAsync(session.Epoch, 0, 0, 64, ct);
        Assert.Equal(["accepted", "completed", "acknowledged"], page.Entries.Select(entry => entry.State));
        Assert.All(page.Entries, entry => Assert.Equal(id, entry.OperationId));
        var shell = Assert.Single(Directory.GetDirectories(f.Root, "explorer-*"));
        Assert.Empty(Directory.EnumerateFiles(shell, "*.queue", SearchOption.AllDirectories));
        Assert.Single(Directory.EnumerateFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
        Assert.Equal(original, Hash(source));
        Assert.Equal(original, Hash(target));
        Assert.False(File.Exists(f.Output(name)));
        Assert.Equal("keep", File.ReadAllText(f.Output("sentinel.txt")));
        Assert.Equal(f.Output("target"), Assert.Single(Directory.EnumerateDirectories(f.Output(""))));
        Assert.Equal(target, Assert.Single(Directory.EnumerateFileSystemEntries(f.Output("target"))));
        f.CheckHistory(1, 1);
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
