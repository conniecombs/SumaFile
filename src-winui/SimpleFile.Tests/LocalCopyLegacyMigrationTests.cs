using System.Diagnostics;
using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalEngineTheory]
    [InlineData(false, "legacy-fenced")]
    [InlineData(true, "legacy-archived")]
    [InlineData(false, "legacy-proposed")]
    [InlineData(true, "legacy-bound")]
    public async Task LegacyQueuedCopyKeepsItsIdAndOriginalBytesThroughBothHandoffs(bool chosen, string cut)
    {
        var f = new ProfileFixture(shared: false);
        const string name = "legacy.bin";
        var input = f.Input(name);
        var output = f.Output(name);
        var folder = Path.GetDirectoryName(output)!;
        File.WriteAllText(input, "copy only after explicit submission");
        var store = new TransferQueueStore(f.Profile);
        Guid id;
        using (var old = store.Reserve([input], folder, false, null,
            chosen ? FileRevision.CheckTransferFolder(folder) : null))
            id = old.Header.Id;
        var path = store.TicketPrefix(id) + ".queue";
        var archive = Path.Combine(f.Profile, $"legacy-{id:N}.saved");
        var hash = Hash(path);
        var sourceHash = Hash(input);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;

        async Task Prepare(string? point)
        {
            var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
            var start = new ProcessStartInfo(Path.Combine(root, "SumaFile.PilotClient.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
                RedirectStandardOutput = true, WorkingDirectory = root,
                ArgumentList = { "--migrate-queued", f.Profile, id.ToString("N"), name },
            };
            start.Environment["SUMAFILE_COPY_PILOT_CUT_ID"] = id.ToString("N");
            start.Environment["SUMAFILE_COPY_PILOT_CUT"] = point;
            using var process = Process.Start(start)!;
            try
            {
                await process.WaitForExitAsync(ct);
                var error = await process.StandardError.ReadToEndAsync(ct);
                Assert.True(process.ExitCode == (point is null ? 0 : 86), $"Migration exited with {process.ExitCode}. {error}");
            }
            finally { await ReapCopyFixtureAsync(process); }
        }
        await Prepare(cut);
        Assert.Empty(store.Available());
        Assert.Throws<InvalidDataException>(() => store.Claim(id));
        Assert.Throws<InvalidDataException>(() => store.Reserve([input], folder, false));
        Assert.Equal(hash, Hash(File.Exists(archive) ? archive : path));
        Assert.False(File.Exists(output));
        await Prepare(null);
        var proposalHash = Hash(path);
        await Prepare(null);
        Assert.Equal(proposalHash, Hash(path));
        Assert.Equal(id.ToString("N"), File.ReadAllText(Path.Combine(f.Profile, "local-copy.owner")));
        Assert.Equal(hash, Hash(archive));
        Assert.Equal((input, output, false), LocalCopyPilot.ReadProposal(f.Profile, id, ct));
        await MigrationLaunchAsync(f.Profile, id, 0, ct);
        Assert.False(File.Exists(output));
        Assert.Equal(proposalHash, Hash(path));
        Assert.Equal(1, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var proposal = await client.GetLocalCopySnapshotAsync(id.ToString("N"), ct);
            Assert.Equal("proposed", proposal.State);
            Assert.Equal(0, proposal.HighWater);
            var receipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            Assert.Equal(id.ToString("N"), receipt.OperationId);
            Assert.Equal("completed", receipt.Status);
            Assert.Equal(receipt, await f.Submit(client, id, name, ct));
        }, ct, shared: true));
        Assert.Equal(hash, Hash(archive));
        Assert.Equal(sourceHash, Hash(input));
        Assert.Equal(sourceHash, Hash(output));
        f.CheckHistory(1, 1);
        Directory.Delete(f.Root, recursive: true);
    }

    [Theory]
    [InlineData("claimed")]
    [InlineData("running")]
    [InlineData("held")]
    [InlineData("interrupted")]
    [InlineData("review")]
    [InlineData("sync-v3")]
    [InlineData("move")]
    [InlineData("policy")]
    [InlineData("multiple-items")]
    [InlineData("different-folder-id")]
    [InlineData("renamed-target")]
    [InlineData("other-job")]
    [InlineData("occupied")]
    [InlineData("sidecar")]
    [InlineData("damaged")]
    [InlineData("foreign-profile")]
    public void LegacyQueuedMigrationRefusesUnsafeRecordsWithoutWritingThem(string scenario)
    {
        var f = new ProfileFixture(shared: false);
        const string name = "unsafe.bin";
        var input = f.Input(name);
        var output = f.Output(name);
        var folder = Path.GetDirectoryName(output)!;
        File.WriteAllText(input, "intact");
        var store = new TransferQueueStore(f.Profile);
        var sync = scenario == "sync-v3";
        TransferItemRequest[]? exact = sync || scenario == "renamed-target"
            ? [new() { Source = input, Destination = sync ? output : f.Output("renamed.bin") }] : null;
        Guid id;
        using (var old = store.Reserve(scenario == "multiple-items" ? [input, f.Input("other.bin")] : [input],
            folder, scenario == "move", exact, scenario == "different-folder-id" ? new(folder, folder, "obsolete") : null,
            scenario == "policy" ? new TransferPolicy { VerifyContents = true } : null, sync))
        {
            id = old.Header.Id;
            if (scenario == "running") old.Mark(SavedTransferState.Running);
            if (scenario == "held") old.Mark(SavedTransferState.Held);
            if (scenario == "interrupted") old.Mark(SavedTransferState.Interrupted);
            if (scenario == "review") old.Mark(SavedTransferState.Review);
        }
        var path = store.TicketPrefix(id) + ".queue";
        if (scenario == "other-job") store.Reserve([input], folder, false).Dispose();
        if (scenario == "occupied") File.WriteAllText(output, "sentinel");
        if (scenario == "sidecar") File.WriteAllText(path + "-journal", "unknown journal");
        if (scenario == "foreign-profile") File.WriteAllText(Path.Combine(f.Profile, "settings.json"), "{}");
        if (scenario == "damaged")
        {
            using var db = new LocalDatabase(path);
            db.Execute("UPDATE items SET checksum=0");
        }
        var originals = Directory.GetFiles(f.Root, "*", SearchOption.AllDirectories).ToDictionary(p => p, Hash);
        using (var lease = scenario == "claimed" ? store.Claim(id) : null)
        {
            var error = Record.Exception(() => LocalCopyMigration.Upgrade(f.Profile, id, name));
            Assert.True(error is IOException or InvalidDataException, error?.ToString() ?? "Unexpected migration.");
        }
        Assert.Equal(originals.Keys.Order(), Directory.GetFiles(f.Root, "*", SearchOption.AllDirectories).Order());
        foreach (var (entry, digest) in originals) Assert.Equal(digest, Hash(entry));
        Directory.Delete(f.Root, recursive: true);
    }

    [Theory]
    [InlineData("input")]
    [InlineData("owner")]
    [InlineData("occupied")]
    [InlineData("missing-proposal")]
    [InlineData("foreign-table")]
    public void LegacyQueuedRestartRequiresIntactEvidence(string scenario)
    {
        var f = new ProfileFixture(shared: false);
        const string name = "cut.bin";
        var input = f.Input(name);
        File.WriteAllText(input, "original");
        var store = new TransferQueueStore(f.Profile);
        Guid id;
        using (var old = store.Reserve([input], Path.GetDirectoryName(f.Output(name))!, false))
            id = old.Header.Id;
        var path = store.TicketPrefix(id) + ".queue";
        var archive = Path.Combine(f.Profile, $"legacy-{id:N}.saved");
        var before = Hash(path);
        var cut = scenario switch
        {
            "missing-proposal" => "legacy-bound",
            "foreign-table" => "legacy-proposed",
            _ => "legacy-archived",
        };
        Assert.Throws<OperationCanceledException>(() => LocalCopyMigration.Upgrade(f.Profile, id, name, point =>
        {
            if (point == cut) throw new OperationCanceledException();
        }));
        if (scenario == "input") File.WriteAllText(input, "changed after crash");
        if (scenario == "owner") File.WriteAllText(Path.Combine(f.Profile, "local-copy.owner"), "shared-v1");
        if (scenario == "occupied") File.WriteAllText(f.Output(name), "other owner");
        if (scenario == "missing-proposal") File.Delete(path);
        if (scenario == "foreign-table")
        {
            using var db = new LocalDatabase(path);
            db.Execute("CREATE TABLE copy_attempt(id TEXT)");
        }
        var owner = Path.Combine(f.Profile, "local-copy.owner");
        var marker = Hash(owner);
        var proposal = File.Exists(path) ? Hash(path) : null;
        Assert.Throws<InvalidDataException>(() => LocalCopyMigration.Upgrade(f.Profile, id, name));
        Assert.Equal(before, Hash(archive));
        Assert.Equal(marker, Hash(owner));
        Assert.Equal(proposal, File.Exists(path) ? Hash(path) : null);
        Assert.Empty(store.Available());
        Directory.Delete(f.Root, recursive: true);
    }
}
