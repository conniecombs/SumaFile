using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalCopyServiceTheory]
    [InlineData("copy", false, false)]
    [InlineData("copy", false, true)]
    [InlineData("copy", true, false)]
    [InlineData("copy", true, true)]
    [InlineData("keepBoth", false, false)]
    [InlineData("keepBoth", false, true)]
    [InlineData("keepBoth", true, false)]
    [InlineData("keepBoth", true, true)]
    [InlineData("replace", false, false)]
    [InlineData("replace", false, true)]
    [InlineData("replace", true, false)]
    [InlineData("replace", true, true)]
    public async Task CopyHistoryRejectsDataLossWithIntactMetadata(string mode, bool redo, bool damageSource)
    {
        var f = new ProfileFixture();
        const string name = "page.txt";
        var source = f.Input(name);
        var target = f.Output(name);
        var alternate = f.Output("page (2).txt");
        File.WriteAllText(source, "incoming");
        if (mode != "copy") File.WriteAllText(target, "original");
        var id = mode switch
        {
            "copy" => f.Reserve(name),
            "keepBoth" => LocalCopyPilot.ReserveKeepBoth(f.Profile, source, alternate,
                FileRevision.Read(source), FileRevision.Read(target)),
            "replace" => LocalCopyPilot.ReserveReplace(f.Profile, source, target,
                FileRevision.Read(source), FileRevision.Read(target)),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        LocalCopyReceipt receipt = null!;
        Assert.Equal(1, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            receipt = mode == "replace"
                ? await LocalCopyPilot.SubmitReplaceAsync(client, f.Profile, id, epoch, ct)
                : await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            Assert.True(receipt.UndoEligible);
            Assert.Equal(mode == "keepBoth" ? alternate : target, receipt.Destination);
            if (redo) await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct);
        }, ct, shared: true));

        var parked = Path.Combine(f.Profile, $"undo-{id:N}.kept");
        var retained = Path.Combine(f.Profile, $"replace-{id:N}.kept");
        var copy = redo ? parked : receipt.Destination;
        Assert.Equal("incoming", File.ReadAllText(copy));
        DamageVerifiedPayload(damageSource ? source : copy);
        await AssertDamagedHistoryRefusedAsync(f.Profile, receipt, redo, source, target, alternate, parked, retained);
        Assert.Equal("incoming", File.ReadAllText(damageSource ? copy : source));
        if (mode != "copy")
            Assert.Equal("original", File.ReadAllText(mode == "replace" && !redo ? retained : target));
        Directory.Delete(f.Root, recursive: true);
    }

    // A refused command must leave both the ledger and every participating
    // name untouched. Replay the same command ID through a fresh service.
    private static async Task AssertDamagedHistoryRefusedAsync(string profile, LocalCopyReceipt receipt,
        bool redo, params string[] paths)
    {
        var op = receipt.OperationId;
        var id = Guid.ParseExact(op, "N");
        var command = HistoryCommand();
        (string, string, string)[] Snapshot() => paths.Where(File.Exists)
            .Select(path => (path, FileRevision.Read(path), Hash(path))).ToArray();
        var before = Snapshot();
        for (var start = 0; start < 2; start++)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = deadline.Token;
            Exception? refused = null;
            Assert.Equal(0, await WithServiceAsync(profile, id, null, async client =>
            {
                var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
                var history = await client.GetLocalCopyHistoryAsync(epoch, op, ct);
                Assert.Equal(redo ? 1 : 0, history.Version);
                refused = await Record.ExceptionAsync(() => ApplyHistory(client, epoch, receipt, command,
                    history.Version, redo ? "redo" : "undo", ct));
                if (refused is not null)
                    Assert.Equal(history, await client.GetLocalCopyHistoryAsync(epoch, op, ct));
            }, ct, shared: true));
            Assert.NotEqual(IpcErrorKind.Transport, Assert.IsType<IpcException>(refused).Kind);
            Assert.Equal(before, Snapshot());
        }
    }
}
