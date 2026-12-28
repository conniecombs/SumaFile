using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

// Point SUMAFILE_COPY_TEST_SERVICE at a service built with --features local-copy-pilot.
// A normal service refuses the pilot RPCs.
public sealed class LocalCopyServiceTheoryAttribute : TheoryAttribute
{
    internal static string? Service => Environment.GetEnvironmentVariable("SUMAFILE_COPY_TEST_SERVICE");

    public LocalCopyServiceTheoryAttribute()
    {
        if (string.IsNullOrEmpty(Service))
            Skip = "Set SUMAFILE_COPY_TEST_SERVICE to the local-copy-pilot service build.";
    }
}

// These real processes use the same per-user Windows gate as ordinary
// workflow and plugin tests, including when they use different profiles.
[CollectionDefinition("Writer mode", DisableParallelization = true)]
public sealed class WriterModeCollection;

[Collection("Writer mode")]
public sealed partial class LocalCopyPilotTests
{
    [LocalCopyServiceTheory]
    [InlineData(null, "completed", 1)]
    [InlineData("before-acceptance", "completed", 1)]
    [InlineData("after-acceptance", "needsReview", 0)]
    [InlineData("before-promotion", "needsReview", 0)]
    [InlineData("after-promotion", "needsReview", 1)]
    [InlineData("after-receipt", "completed", 1)]
    [InlineData("after-ack", "completed", 1)]
    [InlineData("before-ack", "completed", 1)]
    [InlineData("projection-failure", "completed", 1)]
    [InlineData("collision", "failed", 0)]
    [InlineData("hold-before-promotion", "needsReview", 0)]
    public async Task OnePublicationAndOneReceiptAcrossRestarts(string? scenario, string expected, int publications)
    {
        var root = Directory.CreateTempSubdirectory("sumafile-copy-").FullName;
        var profile = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        var input = Directory.CreateDirectory(Path.Combine(root, "input")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "output")).FullName;
        var source = Path.Combine(input, "sample.bin");
        var destination = Path.Combine(output, "sample.bin");
        var sentinel = Path.Combine(root, "sentinel.txt");
        File.WriteAllBytes(source, Enumerable.Range(0, 32769).Select(i => (byte)(i % 251)).ToArray());
        File.WriteAllText(sentinel, "unrelated file");
        var inputHash = Hash(source);
        var sentinelHash = Hash(sentinel);
        var id = LocalCopyPilot.Reserve(profile, source, destination);
        Assert.Throws<IOException>(() => LocalCopyPilot.Reserve(profile, source, destination));
        var queue = new TransferQueueStore(profile);
        Assert.Throws<InvalidDataException>(() => queue.Claim(id));
        Assert.Empty(queue.Available());

        var collision = scenario == "collision";
        var lateCollision = scenario == "hold-before-promotion";
        if (collision) File.WriteAllText(destination, "another owner's file");
        var targetHash = collision ? Hash(destination) : inputHash;
        var cut = scenario is "collision" or "before-ack" or "projection-failure" ? null : scenario;
        var published = 0;
        LocalCopyReceipt? saved = null;
        LocalCopySnapshot? previous = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        if (scenario is null)
        {
            await AssertLaunchRefusedAsync(profile, "Mismatched local copy profile", token);
            await AssertLaunchRefusedAsync(profile, "reserved for an isolated local copy", token, legacy: true);
        }
        for (int run = 0; run < 3; run++)
        {
            var stop = run == 0 ? cut : null;
            published += await WithServiceAsync(profile, id, stop, async client =>
            {
                var initial = await LocalCopyPilot.ReadSnapshotAsync(client, profile, id, token);
                if (previous is not null)
                {
                    Assert.NotEqual(previous.Epoch, initial.Epoch);
                    Assert.Throws<InvalidDataException>(() => LocalCopyPilot.ValidateSnapshot(id, initial, previous));
                }
                previous = initial;
                var highWater = run switch
                {
                    0 => 0,
                    1 when scenario == "before-acceptance" => 0,
                    1 when scenario is "after-acceptance" or "before-promotion" or "after-promotion" => 1,
                    1 when scenario is "after-receipt" or "before-ack" or "projection-failure" => 2,
                    _ => 3,
                };
                Assert.Equal(highWater, initial.HighWater);
                if (highWater == 1) Assert.Equal("accepted", initial.State);
                if (run == 0)
                {
                    // Lookup is read-only until there is an accepted attempt.
                    await Assert.ThrowsAsync<IpcException>(() => client.GetLocalCopyReceiptAsync(id.ToString("N"), token));
                    await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalCopyAsync(
                        id.ToString("N"), source, sentinel, token));
                    await Assert.ThrowsAsync<IpcException>(() => client.CopyWithProgressAsync(
                        [source], output, "legacy", "replace", token));
                    if (scenario is null)
                    {
                        await AssertLaunchRefusedAsync(profile, "Cannot claim local copy profile", token);
                        File.WriteAllText(source + ":extra", "out of scope");
                        await Assert.ThrowsAsync<IpcException>(() => LocalCopyPilot.SubmitAsync(client, profile, id, token));
                        Assert.False(File.Exists(destination));
                        File.Delete(source + ":extra");
                    }
                    using (TransferTicket.AcquireLease(queue.TicketPrefix(id)))
                    {
                        Assert.Equal(initial, await LocalCopyPilot.ReadSnapshotAsync(client, profile, id, token, initial));
                        await Assert.ThrowsAsync<IpcException>(() => LocalCopyPilot.SubmitAsync(client, profile, id, token));
                    }
                    if (lateCollision)
                    {
                        var pending = LocalCopyPilot.SubmitAsync(client, profile, id, token);
                        var marker = Path.Combine(profile, "promotion.ready");
                        while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, token);
                        Assert.False(pending.IsCompleted);
                        var live = await LocalCopyPilot.ReadSnapshotAsync(client, profile, id, token, initial);
                        Assert.Equal(1, live.HighWater);
                        Assert.Null(live.Receipt);
                        await Assert.ThrowsAsync<IpcException>(() => client.GetLocalCopyReceiptAsync(id.ToString("N"), token));
                        await AssertLaunchRefusedAsync(profile, "Cannot claim local copy profile", token);
                        using (var file = File.Open(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            file.Write("other owner won the race"u8);
                        targetHash = Hash(destination);
                        File.Delete(marker);
                        saved = await pending;
                    }
                    else if (stop is not null)
                    {
                        var error = await Assert.ThrowsAsync<IpcException>(() =>
                            LocalCopyPilot.SubmitAsync(client, profile, id, token));
                        Assert.Equal(IpcErrorKind.Transport, error.Kind);
                        return;
                    }
                    if (scenario == "projection-failure")
                    {
                        var blocker = Directory.CreateDirectory(Path.Combine(profile, "copy-history.db"));
                        await Assert.ThrowsAsync<LocalDatabaseException>(() => LocalCopyPilot.SubmitAsync(client, profile, id, token));
                        saved = await client.GetLocalCopyReceiptAsync(id.ToString("N"), token);
                        blocker.Delete();
                        return;
                    }
                    if (scenario == "before-ack")
                    {
                        saved = await client.SubmitLocalCopyAsync(id.ToString("N"), source, destination, token);
                        await Assert.ThrowsAsync<IpcException>(() => client.AcknowledgeLocalCopyAsync(
                            saved.OperationId, saved.ReceiptId, saved.IntentDigest, 1, token));
                        Assert.Throws<InvalidDataException>(() => LocalCopyPilot.Project(profile, id,
                            saved with { SourceRevision = "changed" }, token));
                        Assert.Throws<InvalidDataException>(() => LocalCopyPilot.Project(profile, id,
                            saved with { UndoEligible = false }, token));
                        Assert.False(File.Exists(Path.Combine(profile, "copy-history.db")));
                        // Two windows receive the same complete page and both disappear before ACK.
                        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
                            Task.Run(() => LocalCopyPilot.Project(profile, id, saved, token), token)));
                        return;
                    }
                    saved ??= await LocalCopyPilot.SubmitAsync(client, profile, id, token);
                }
                if (run == 1 && scenario == "before-acceptance")
                {
                    await Assert.ThrowsAsync<IpcException>(() => client.GetLocalCopyReceiptAsync(id.ToString("N"), token));
                    Assert.False(File.Exists(destination));
                    saved = await LocalCopyPilot.SubmitAsync(client, profile, id, token);
                }
                var receipt = await LocalCopyPilot.GetReceiptAsync(client, profile, id, token);
                Assert.Equal(expected, receipt.Status);
                Assert.Equal(2, receipt.Sequence);
                Assert.Equal(FileRevision.Read(source), receipt.SourceRevision);
                Assert.Equal(expected == "completed", receipt.UndoEligible);
                if (receipt.UndoEligible) Assert.Equal(FileRevision.Read(destination), receipt.Revision);
                Assert.Equal(expected == "completed", !string.IsNullOrEmpty(receipt.Revision));
                saved ??= receipt;
                Assert.Equal(saved, receipt);
                Assert.Equal(saved, await LocalCopyPilot.SubmitAsync(client, profile, id, token));
                var settled = await LocalCopyPilot.ReadSnapshotAsync(client, profile, id, token, initial);
                Assert.Equal(3, settled.HighWater);
                Assert.Equal(saved, settled.Receipt);
                var undo = new UndoStack();
                if (LocalCopyPilot.UndoCandidate(profile, id, receipt, token) is { } candidate)
                    undo.PushCopy([candidate], new FileOperationService(client));
                Assert.Equal(expected == "completed" ? 1 : 0, undo.History.Count);
                Assert.Throws<InvalidDataException>(() => LocalCopyPilot.ValidateSnapshot(id, settled with { Receipt = null }, null));
                Assert.Throws<InvalidDataException>(() => LocalCopyPilot.ValidateSnapshot(id, settled with { ReceiptCount = 2 }, null));
                if (initial.HighWater < 3)
                    Assert.Throws<InvalidDataException>(() => LocalCopyPilot.ValidateSnapshot(id, initial, settled));
                await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalCopyAsync(
                    id.ToString("N"), source, sentinel, token));
            }, token);
            var expectedSoFar = run == 0 && scenario == "before-acceptance" ? 0 : publications;
            Assert.Equal(expectedSoFar, published);
            Assert.Equal(inputHash, Hash(source));
            Assert.Equal(sentinelHash, Hash(sentinel));
            if (collision || lateCollision || expectedSoFar == 1) Assert.Equal(targetHash, Hash(destination));
            else Assert.False(File.Exists(destination));
            using var ticket = new LocalDatabase(queue.TicketPrefix(id) + ".queue", readOnly: true);
            if (run == 0 && scenario == "before-acceptance")
                Assert.Equal(0, ticket.Scalar("SELECT accepted FROM proposal"));
            else
            {
                Assert.Equal(run == 0 && scenario is not (null or "after-ack" or "collision" or "hold-before-promotion") ? 0 : 1,
                    ticket.Scalar("SELECT acknowledged FROM copy_attempt"));
                if (published == 1 || scenario == "before-promotion")
                {
                    using var stage = ticket.Prepare("SELECT path,file_id FROM copy_stage JOIN copy_attempt USING(intent_digest)");
                    Assert.True(stage.Read());
                    var path = scenario == "before-promotion" ? stage.Text(0) : destination;
                    Assert.StartsWith(stage.Text(1) + ".", FileRevision.Read(path));
                    Assert.Equal(inputHash, Hash(path));
                    Assert.False(stage.Read());
                }
            }
        }

        using (var db = new LocalDatabase(Path.Combine(profile, "copy-history.db"), readOnly: true))
        {
            Assert.Equal(1, db.Scalar("SELECT count(*) FROM copy_history"));
            Assert.Equal(expected == "completed" ? 1 : 0, db.Scalar(
                "SELECT count(*) FROM copy_history WHERE status='completed' AND undo_eligible=1 AND revision IS NOT NULL"));
        }
        // An old receipt must never make an unrelated replacement undoable.
        if (expected == "completed")
        {
            File.Move(destination, destination + ".original");
            File.WriteAllText(destination, "replacement");
            var replacementHash = Hash(destination);
            var count = await WithServiceAsync(profile, id, null, async client =>
            {
                var replay = await LocalCopyPilot.SubmitAsync(client, profile, id, token);
                Assert.Equal(saved, replay);
                Assert.NotEqual(FileRevision.Read(destination), replay.Revision);
                Assert.Null(LocalCopyPilot.UndoCandidate(profile, id, replay, token));
            }, token);
            Assert.Equal(0, count);
            Assert.Equal(replacementHash, Hash(destination));
        }
        // Retain a failed run's isolated queue, journal and files for diagnosis.
        Directory.Delete(root, recursive: true);
    }

    private static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static ProcessStartInfo StartInfo(string profile, Guid id, string? cut, string pipe)
    {
        var start = new ProcessStartInfo(LocalCopyServiceTheoryAttribute.Service!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "--pipe-name", pipe, "--parent-pid", Environment.ProcessId.ToString() },
        };
        start.Environment["SUMAFILE_COPY_PILOT_ID"] = id.ToString("N");
        start.Environment["SUMAFILE_COPY_PILOT_CUT"] = cut;
        start.Environment["SUMAFILE_COPY_TEST_TRACE"] = "1";
        start.Environment.Remove("SUMAFILE_COPY_TEST_COMPACT");
        start.Environment.Remove("SUMAFILE_COPY_PILOT_CUT_ID");
        start.Environment.Remove("SUMAFILE_COPY_MIGRATE_FROM");
        start.Environment["SIMPLEFILE_APP_DATA_DIR"] = profile;
        start.Environment["SIMPLEFILE_METADATA_DB"] = Path.Combine(profile, "metadata.db");
        start.Environment["TEMP"] = profile;
        start.Environment["TMP"] = profile;
        return start;
    }

    private static async Task AssertLaunchRefusedAsync(string profile, string expected, CancellationToken token,
        bool legacy = false)
    {
        using var job = JobObject.CreateKillOnCloseOnly();
        var id = Guid.NewGuid();
        var start = StartInfo(profile, id, null, $"SumaFile.CopyTest.{id:N}");
        if (legacy) start.Environment.Remove("SUMAFILE_COPY_PILOT_ID");
        using var other = Process.Start(start)!;
        try
        {
            job.Assign(other);
            other.StandardInput.Close();
            await other.WaitForExitAsync(token);
            Assert.Equal(1, other.ExitCode);
            Assert.Contains(expected, await other.StandardError.ReadToEndAsync(token));
        }
        finally
        {
            await ReapCopyFixtureAsync(other);
        }
    }

    private static async Task ReapCopyFixtureAsync(Process process)
    {
        // A failed test may have exhausted its deadline. Reap only this launch
        // before disposing its redirected streams or deleting the profile.
        if (process.HasExited) return;
        try
        {
            process.Kill();
        }
        catch (Exception error) when (
            error is InvalidOperationException or System.ComponentModel.Win32Exception && process.HasExited)
        {
            return; // Normal exit raced cleanup.
        }
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await process.WaitForExitAsync(cleanup.Token);
    }

    private static async Task<int> WithServiceAsync(string profile, Guid id, string? cut,
        Func<NamedPipeJsonClient, Task> exercise, CancellationToken token, bool shared = false, bool compact = false,
        int? expectedAcks = null)
    {
        var pipe = $"SumaFile.CopyTest.{Guid.NewGuid():N}";
        var start = StartInfo(profile, id, cut, pipe);
        if (shared)
        {
            start.Environment["SUMAFILE_COPY_PILOT_ID"] = "shared-v1";
            start.Environment["SUMAFILE_COPY_PILOT_CUT_ID"] = id.ToString("N");
            if (compact) start.Environment["SUMAFILE_COPY_TEST_COMPACT"] = "1";
        }
        var crash = cut is not (null or "hold-before-promotion" or "hold-after-acceptance"
            or "hold-before-move-rename" or "hold-after-replace-park" or "hold-before-source-retirement"
            or "hold-after-history-intent" or "hold-after-history-park" or "hold-before-history-outcome"
            or "hold-before-folder-create" or "hold-before-receipt");
        using var job = JobObject.CreateKillOnCloseOnly();
        using var process = Process.Start(start)!;
        try
        {
            job.Assign(process);
            var stdout = process.StandardOutput.ReadToEndAsync(token);
            var stderr = process.StandardError.ReadToEndAsync(token);
            var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await process.StandardInput.WriteLineAsync(secret);
            process.StandardInput.Close();
            Exception? scenarioFailure = null;
            try
            {
                await using var client = await NamedPipeJsonClient.ConnectAsync(pipe, TimeSpan.FromSeconds(10),
                    PipeOptions.CurrentUserOnly, stream => BackendSession.RequireServer(
                        BackendSession.ServerProcessId(stream), process.Id), token);
                var handshake = await client.HandshakeAsync(secret, token);
                Assert.Equal(Protocol.PilotDomainMethodCount, handshake.MethodCount);
                if (crash) await exercise(client);
                else
                {
                    // On a failed assertion let the worker drop its directory pins
                    // normally. Killing it here can hide the assertion behind a
                    // sharing violation when the fixture deletes its profile.
                    scenarioFailure = await Record.ExceptionAsync(() => exercise(client));
                    await client.ShutdownAsync(token);
                }
            }
            catch (Exception error) when (process.HasExited)
            {
                throw new InvalidOperationException($"Copy fixture exited with {process.ExitCode}: {await stderr}", error);
            }
            await process.WaitForExitAsync(token);
            if (scenarioFailure is not null) ExceptionDispatchInfo.Capture(scenarioFailure).Throw();
            Assert.True(process.ExitCode == (crash ? 86 : 0), await stderr);
            var events = (await stdout).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (crash) Assert.Contains($"{id:N} {cut}", events);
            if (expectedAcks is { } expected)
                Assert.Equal(expected, events.Count(line => line.EndsWith(" after-ack", StringComparison.Ordinal)));
            return events.Count(line => shared ? line.EndsWith(" after-promotion", StringComparison.Ordinal)
                : line == $"{id:N} after-promotion");
        }
        finally
        {
            await ReapCopyFixtureAsync(process);
        }
    }
}
