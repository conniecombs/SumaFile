using System.Diagnostics;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    internal static async Task<int> ConflictWorkerAsync(string token, string invitation)
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT");
        if (!Guid.TryParseExact(token, "N", out _) || !Guid.TryParseExact(invitation, "N", out _) ||
            root is null || Path.GetFileName(root) != token || BackgroundTransfers.Install != Path.Combine(root, "app") ||
            SumaFilePaths.DataDirectory != Path.Combine(root, "pending-review") ||
            File.ReadAllText(Path.Combine(root, "review.token")) != invitation) return 2;
        WriterModeGate.ProtectBackground();
        var input = Path.Combine(root, "review-input");
        var output = Path.Combine(root, "review-output");
        using var route = new ExplorerEngineRoute(BackgroundTransfers.Install, BackgroundTransfers.Profile, input, output);
        await route.EnqueueAsync(new(), [Path.Combine(input, "present.txt"), Path.Combine(input, "additional.txt")],
            output, false, true, null, async choice =>
            {
                if (choice.Alternatives.Count != 1 || choice.NewFiles != 1 || choice.CanReplace) return false;
                File.WriteAllText(Path.Combine(root, $"ready-{invitation}"), invitation);
                await Task.Delay(TimeSpan.FromSeconds(45));
                return false;
            });
        return 3;
    }

    private static async Task<BackgroundConflict> InterruptReviewAsync(string root, JobObject containment,
        CancellationToken ct, Func<Task>? duringReview = null)
    {
        var nonce = Guid.NewGuid().ToString("N");
        File.WriteAllText(Path.Combine(root, "review.token"), nonce);
        using var worker = Process.Start(new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = BackgroundTransfers.Install, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true,
            // The staged desktop's MVVM library uses WinRT projections.
            // Resolve its dependencies even when the driver is dotnet.
            ArgumentList = { "exec", "--additional-deps", Path.Combine(BackgroundTransfers.Install, "SumaFile.deps.json"),
                typeof(BackgroundEngineTests).Assembly.Location, "--background-conflict",
                Path.GetFileName(root), nonce },
        })!;
        containment.Assign(worker);
        var errors = worker.StandardError.ReadToEndAsync(ct);
        while (!File.Exists(Path.Combine(root, $"ready-{nonce}")))
        {
            if (worker.HasExited) Assert.Fail($"The conflict worker exited before review ({worker.ExitCode}). {await errors}");
            await Task.Delay(20, ct);
        }
        var pending = BackgroundConflict.Read();
        if (duringReview is not null) await duringReview();
        worker.Kill();
        await worker.WaitForExitAsync(ct);
        Assert.Empty(await errors);
        Assert.True(BackgroundConflict.Pending);
        return pending;
    }

    [StagedFact]
    public async Task InterruptedConflictRequiresFreshConsentAndLeavesIndependentCopiesRunning()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "pending-review");
        var input = Directory.CreateDirectory(Path.Combine(root, "review-input")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "review-output")).FullName;
        var target = Path.Combine(output, "present.txt");
        var extra = Path.Combine(output, "additional.txt");
        var alternative = Path.Combine(output, "present (2).txt");
        var independent = Path.Combine(input, "copy.txt");
        var copied = Path.Combine(output, "copy.txt");
        File.WriteAllText(Path.Combine(input, "present.txt"), "new contents");
        File.WriteAllText(Path.Combine(input, "additional.txt"), "another file");
        File.WriteAllText(target, "occupied");
        File.WriteAllText(independent, "independent");
        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        var profile = BackgroundTransfers.Profile;
        await using var session = await BackgroundRuntime.OpenAsync(ct, containment);
        var prior = await InterruptReviewAsync(root, containment, ct, async () =>
        {
            Assert.Equal(0, (await session.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).HighWater);
            var id = LocalCopyPilot.ReserveShared(profile, independent, copied);
            var receipt = await session.Client.SubmitLocalCopyAsync(id.ToString("N"), independent, copied, ct);
            Assert.Equal("completed", receipt.Status);
            Assert.Equal(receipt, await LocalCopyPilot.GetReceiptAsync(session.Client, profile, id, ct));
            Assert.Equal("independent", File.ReadAllText(copied));
        });
        Assert.False(File.Exists(extra) || File.Exists(alternative));
        Assert.Equal("occupied", File.ReadAllText(target));
        File.AppendAllText(target, " and changed");
        using (var route = new ExplorerEngineRoute(BackgroundTransfers.Install, profile, input, output))
        {
            await Assert.ThrowsAsync<IOException>(() => route.ReviewInterruptedAsync(new(), prior,
                _ => throw new InvalidOperationException("A different file reached review."), () => true));
            Assert.True(BackgroundConflict.Pending);
            prior.Retire();
        }
        CheckDamagedReminder(profile);
        var pending = await InterruptReviewAsync(root, containment, ct);
        Assert.Throws<IOException>(prior.Retire);
        var before = await session.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct);
        Assert.False(before.HasMore);
        Assert.Single(before.Entries.Select(change => change.OperationId).Distinct());
        Assert.False(File.Exists(extra) || File.Exists(alternative));
        if (Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_DESKTOP_SMOKE") == "1")
        {
            using var window = await LaunchWindowAsync(BackgroundTransfers.Install, input, output, WindowProbe.Conflict,
                containment, ct);
            Assert.True(window.CloseMainWindow());
            await window.WaitForExitAsync(ct);
            Assert.Equal(0, window.ExitCode);
            Checked("desktop conflict");
        }
        else
        {
            using var route = new ExplorerEngineRoute(BackgroundTransfers.Install, profile, input, output);
            var rows = await route.ReviewInterruptedAsync(new(), pending, review =>
            {
                Assert.Equal(alternative, Assert.Single(review.Alternatives));
                review.KeepBoth = true;
                return Task.FromResult(true);
            }, () => true);
            Assert.Equal(2, rows.Length);
            foreach (var row in rows)
                Assert.Equal(TransferOperationStatus.Completed, await row.CompletionTask.WaitAsync(ct));
        }
        Assert.False(BackgroundConflict.Pending);
        Assert.Equal("occupied and changed", File.ReadAllText(target));
        Assert.Equal("new contents", File.ReadAllText(alternative));
        Assert.Equal("another file", File.ReadAllText(extra));
        Assert.Equal("independent", File.ReadAllText(copied));
        var after = await session.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct);
        Assert.False(after.HasMore);
        var operations = after.Entries.GroupBy(change => change.OperationId).ToArray();
        Assert.Equal(3, operations.Length);
        Assert.All(operations, group => Assert.Equal("completed",
            Assert.Single(group, change => change.Receipt is not null).Receipt!.Status));
        Assert.True(await BackgroundRuntime.StopAsync(ct));
    }

    private static void CheckDamagedReminder(string profile)
    {
        var path = Path.Combine(profile, "pending-copy-review.bin");
        File.WriteAllBytes(path, [1, 2, 3]);
        Assert.Throws<InvalidDataException>(BackgroundConflict.Read);
        var obsolete = BackgroundConflict.DamagedRevision();
        File.WriteAllBytes(path, [4, 5, 6, 7]);
        Assert.Throws<InvalidDataException>(() => BackgroundConflict.PreserveDamaged(obsolete));
        Assert.True(BackgroundConflict.Pending);
        BackgroundConflict.PreserveDamaged(BackgroundConflict.DamagedRevision());
        Assert.False(BackgroundConflict.Pending);
        var saved = Assert.Single(Directory.EnumerateFiles(profile, "pending-copy-review.bin.*.saved"));
        Assert.Equal(new byte[] { 4, 5, 6, 7 }, File.ReadAllBytes(saved));
    }
}
