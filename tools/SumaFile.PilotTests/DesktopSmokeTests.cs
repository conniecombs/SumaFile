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
        File.WriteAllBytes(f.Input(name), System.Security.Cryptography.RandomNumberGenerator.GetBytes(1024 * 1024));
        var original = Hash(f.Input(name));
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
        var start = WindowStart(root, "--engine-explorer");
        start.ArgumentList.Add("--no-plugins");
        start.ArgumentList.Add(Path.GetFileName(f.Root)["smoke-".Length..]);
        using var window = Process.Start(start)!;
        try
        {
            job.Assign(window);
            await window.WaitForExitAsync(ct);
            Assert.Equal(0, window.ExitCode);
        }
        finally { await ReapCopyFixtureAsync(window); }

        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(f.Root, "explorer-result.json"), ct));
        Assert.Null(report.RootElement.GetProperty("failure").GetString());
        var id = report.RootElement.GetProperty("operationId").GetString();
        Assert.True(Guid.TryParseExact(id, "N", out _));
        var page = await client.GetLocalCopyPageAsync(session.Epoch, 0, 0, 64, ct);
        Assert.Equal(["accepted", "completed", "acknowledged"], page.Entries.Select(entry => entry.State));
        Assert.All(page.Entries, entry => Assert.Equal(id, entry.OperationId));
        var shell = Assert.Single(Directory.GetDirectories(f.Root, "explorer-*"));
        Assert.Empty(Directory.EnumerateFiles(shell, "*.queue", SearchOption.AllDirectories));
        Assert.Single(Directory.EnumerateFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
        Assert.Equal(original, Hash(f.Input(name)));
        Assert.Equal(original, Hash(f.Output(name)));
        Assert.Equal("keep", File.ReadAllText(f.Output("sentinel.txt")));
        Assert.Empty(Directory.EnumerateDirectories(Path.GetDirectoryName(f.Output(name))!));
        f.CheckHistory(1, 1);
        var closed = await client.SetLocalCopyAdmissionAsync(session.Epoch, Guid.NewGuid().ToString("N"),
            open.Version, true, ct);
        Assert.True(closed.Frozen && closed.Drained);
        await client.ShutdownAsync(ct);
        await supervisor.WaitForExitAsync(ct);
        Assert.Equal(0, supervisor.ExitCode);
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
