using System.Diagnostics;
using System.Security.Cryptography;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

// The service interval ends at the IPC response. Keep the separate cost
// of preparing a durable job and recording its result visible. Independent
// hashes, process inspection and disposal are outside those intervals.
internal sealed record TransferLoadSample(int Round, string Route, string Operation, long Bytes, string Sha256,
    bool VerifyContents, bool FlushOnClose,
    double PrepareMs, double PublishMs, double FinishMs, double WorkerCpuMs,
    long WorkingSetBytes, int HandlesBefore, int HandlesAfter, uint UnreadBytes)
{
    internal sealed record Input(string Path, long Bytes, string Revision, string Sha256);

    internal static Input Generate(string directory, string name, int bytes)
    {
        var source = Path.Combine(directory, name);
        var random = new Random(4031);
        var block = new byte[Math.Min(bytes, 1024 * 1024)];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var file = File.Open(source, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            for (var offset = 0; offset < bytes; offset += block.Length)
            {
                random.NextBytes(block);
                var count = Math.Min(block.Length, bytes - offset);
                file.Write(block, 0, count);
                hash.AppendData(block, 0, count);
            }
            file.Flush(true);
        }
        return new(source, bytes, FileRevision.Read(source), Convert.ToHexString(hash.GetHashAndReset()));
    }

    private static string Verify(string path, Input expected)
    {
        using var file = FileRevision.OpenOrdinaryFile(path);
        Assert.True(FileRevision.IsPlainInventoryFile(file.SafeFileHandle));
        Assert.Equal(expected.Bytes, file.Length);
        Assert.Equal(expected.Sha256, Convert.ToHexString(SHA256.HashData(file)));
        return FileRevision.ViewerVersion(file);
    }

    internal static async Task<TransferLoadSample> MeasureAsync(int round, string output, Input input, Process worker,
        ISimpleFileIpc? ordinary, PilotSession? session, StalledCopyReader? stalled, CancellationToken ct,
        TransferPolicy? ordinaryPolicy = null)
    {
        Assert.Equal(session is null, ordinaryPolicy is not null);
        var route = session is null
            ? ordinaryPolicy!.VerifiesContents ? "verified" : "ordinary"
            : stalled is null ? "background" : "stalled";
        var source = input.Path;
        var target = Path.Combine(output, Path.GetFileName(source));
        Assert.True(LocalCopyScope.Vacant(target));
        FileRevision.Require(source, input.Revision);
        worker.Refresh();
        var startHandles = worker.HandleCount;
        var startCpu = worker.TotalProcessorTime;
        var profile = BackgroundTransfers.Profile;
        var timer = Stopwatch.StartNew();
        using var job = session is null ? new TransferQueueStore().Reserve([source], output, false) : null;
        job?.Mark(SavedTransferState.Running, ordinaryPolicy);
        var id = job?.Header.Id ?? LocalCopyPilot.ReserveShared(profile, source, target);
        var key = id.ToString("N");
        var prepared = timer.Elapsed;
        TimeSpan published;
        if (session is not null)
        {
            var receipt = await session.Client.SubmitLocalCopyAsync(key, source, target, ct);
            published = timer.Elapsed;
            Assert.Equal("completed", receipt.Status);
            Assert.Equal("published", receipt.Reason);
            Assert.Equal(receipt, await LocalCopyPilot.GetReceiptAsync(session.Client, profile, id, ct));
        }
        else
        {
            var results = await ordinary!.CopyWithProgressAsync([source], output, key, "error", ct);
            published = timer.Elapsed;
            var result = Assert.Single(results);
            Assert.Equal(target, result.Destination);
            Assert.Equal(source, result.Source);
            job!.Forget();
        }
        timer.Stop();
        worker.Refresh();
        var cpu = (worker.TotalProcessorTime - startCpu).TotalMilliseconds;
        var sample = new TransferLoadSample(round, route, key, input.Bytes, input.Sha256,
            ordinaryPolicy?.VerifiesContents ?? true, ordinaryPolicy?.FlushOnClose ?? true, prepared.TotalMilliseconds,
            (published - prepared).TotalMilliseconds, (timer.Elapsed - published).TotalMilliseconds,
            cpu, worker.WorkingSet64, startHandles, worker.HandleCount, stalled?.UnreadBytes() ?? 0);
        if (session is not null)
        {
            var snapshot = await LocalCopyPilot.ReadSnapshotAsync(session.Client, profile, id, ct);
            Assert.Equal(session.Epoch, snapshot.Epoch);
            Assert.Equal(1, snapshot.ReceiptCount);
            Assert.True(snapshot.Acknowledged);
        }
        Assert.Equal(input.Revision, Verify(source, input));
        var revision = Verify(target, input);
        Assert.NotEqual(input.Revision, revision);
        // Retire only the generated output with the exact bytes and revision
        // just inspected. No scan or recursive deletion of the working tree.
        FileRevision.DeleteConfirmed(target, revision);
        return sample;
    }
}
