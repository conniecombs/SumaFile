using System.Diagnostics;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class SyncShutdownTests
{
    private const int Interrupted = 75;

    // The test SDK normally emits an empty Main. Running this assembly directly
    // with the parent's nonce selects the worker, never the test host itself.
    private static async Task<int> Main(string[] args)
    {
        if (args is ["--writer-process", var stage, var role])
            return BackgroundEngineTests.WriterProcess(stage, role);
        if (args is ["--background-conflict", var stageToken, var invitation])
            return await BackgroundEngineTests.ConflictWorkerAsync(stageToken, invitation);
        if (args is ["--background-handoff", var token, var job, var cut])
            return BackgroundEngineTests.HandoffWorker(token, job, cut);
        if (args is not ["--sync-shutdown", var nonce, var target] ||
            !Guid.TryParseExact(nonce, "N", out var id) || !Enum.TryParse<SyncCheckpoint>(target, out var step))
            return 2;
        var root = Path.GetFullPath(Environment.CurrentDirectory);
        if (!PathRules.PathsEqual(Path.GetDirectoryName(root)!, Path.TrimEndingDirectorySeparator(Path.GetTempPath()))
            || !Path.GetFileName(root).StartsWith("sumafile-stop-", StringComparison.Ordinal)
            || File.ReadAllText(Path.Combine(root, "marker")) != nonce)
            return 3;
        var pair = Pair(root, id);
        using var plan = await SyncPlan.PreviewAsync(pair, profile: root);
        var row = (await plan.PageAsync()).Single();
        await plan.DecideAsync(row.Id, step is SyncCheckpoint.ConflictFirstStaged
            or SyncCheckpoint.ConflictBothStaged or SyncCheckpoint.ConflictCopyPublished or SyncCheckpoint.ConflictRenamed
            ? SyncAction.KeepBoth : SyncAction.CopyRight);
        await plan.ExecuteAsync(new ShutdownTransport(step), new(true, true), new(),
            journal: new OperationJournal(Path.Combine(root, "journal.jsonl")));
        return 4;
    }

    private static SyncPair Pair(string root, Guid id) => new()
    {
        Name = "Test pair", Id = id,
        Left = Path.Combine(root, "left"), Right = Path.Combine(root, "right"),
    };

    private sealed class ShutdownTransport(SyncCheckpoint? stopAt) : ISyncTransport
    {
        public void Checkpoint(SyncCheckpoint step)
        {
            if (step == stopAt) Environment.Exit(Interrupted);
        }

        public Task<IReadOnlyList<TransferResult>> CopyAsync(TransferItemRequest[] files, string root, SyncControl control,
            IProgress<ProgressUpdate>? progress, CancellationToken token)
        {
            var results = new List<TransferResult>();
            foreach (var item in files)
            {
                File.Copy(item.Source, item.Destination, overwrite: false);
                results.Add(new()
                {
                    Source = item.Source, Destination = item.Destination, Revision = FileRevision.Read(item.Destination),
                });
            }
            return Task.FromResult<IReadOnlyList<TransferResult>>(results);
        }

        public Task<string?> RecycleAsync(string path) => throw new NotSupportedException();
    }

    public static IEnumerable<object[]> Steps =>
        Enum.GetValues<SyncCheckpoint>().Select(step => new object[] { step.ToString(), false })
            .Concat([[nameof(SyncCheckpoint.Retired), true], [nameof(SyncCheckpoint.Staged), true]]);

    [Theory]
    [MemberData(nameof(Steps))]
    public async Task NextRunAfterAnAbruptProcessExitPreservesBothVersions(string point, bool editSource)
    {
        var root = Directory.CreateTempSubdirectory("sumafile-stop-").FullName;
        try
        {
            var pair = Pair(root, Guid.NewGuid());
            var nonce = pair.Id.ToString("N");
            var left = Path.Combine(Directory.CreateDirectory(pair.Left).FullName, "item.txt");
            var right = Path.Combine(Directory.CreateDirectory(pair.Right).FullName, "item.txt");
            File.WriteAllText(left, "incoming");
            File.WriteAllText(right, "outgoing version");
            File.WriteAllText(Path.Combine(root, "marker"), nonce);
            var info = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { typeof(SyncShutdownTests).Assembly.Location, "--sync-shutdown", nonce, point },
                RedirectStandardError = true,
            };
            using var child = Process.Start(info)!;
            var error = child.StandardError.ReadToEndAsync();
            try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
            finally
            {
                if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); }
            }
            Assert.True(child.ExitCode == Interrupted, $"{point} exited with {child.ExitCode}. {await error}");
            var history = Assert.Single(OperationHistory.Load(new OperationJournal(Path.Combine(root, "journal.jsonl")), []));
            Assert.Equal("started", history.Record.Status);
            Assert.Equal(pair.Id, history.VersionsPair!.Id);
            var saved = await SyncPlan.VersionsAsync(pair, profile: root, run: history.Detail!.Sync!.Run);
            if (point is "MovedToVersions" or "Retired" or "Published" or "Recorded")
            {
                var version = Assert.Single(saved);
                Assert.Equal(point == "MovedToVersions", version.Unconfirmed);
                Assert.Equal("outgoing version", File.ReadAllText(Path.Combine(pair.Right, SyncPaths.Versions, version.Stored)));
            }
            Assert.Equal("incoming", File.ReadAllText(left));
            Assert.Contains(Directory.GetFiles(pair.Right, "*", SearchOption.AllDirectories),
                path => File.ReadAllText(path) == "outgoing version");
            if (editSource) File.WriteAllText(left, "independent new edit");
            var stages = Directory.GetFiles(pair.Right, ".sumafile-sync-*.tmp");
            var leftStages = Directory.GetFiles(pair.Left, ".sumafile-sync-*.tmp");
            if (point is "ConflictFirstStaged" or "ConflictBothStaged")
            {
                Assert.Single(leftStages);
                Assert.Empty(Directory.GetFiles(pair.Left, "*conflict*"));
                Assert.Empty(Directory.GetFiles(pair.Right, "*conflict*"));
            }
            using var next = await SyncPlan.PreviewAsync(pair, profile: root);
            Assert.Equal(stages, Directory.GetFiles(pair.Right, ".sumafile-sync-*.tmp"));
            Assert.Equal(leftStages, Directory.GetFiles(pair.Left, ".sumafile-sync-*.tmp"));
            Assert.Equal(0, next.Summary.Deletes);
            if (point == "Recorded") Assert.Equal(0, next.Summary.Changes);
            if (point == "Published") Assert.Equal(1, next.Summary.Conflicts);
            foreach (var conflict in await next.PageAsync(SyncGroup.Conflicts))
                await next.DecideAsync(conflict.Id, SyncAction.Skip);
            var result = await next.ExecuteAsync(new ShutdownTransport(null), new(true, true), new());
            Assert.Equal(0, result.Failed);
            var after = Directory.GetFiles(pair.Right, ".sumafile-sync-*.tmp");
            if (editSource) Assert.Equal("incoming", File.ReadAllText(Assert.Single(after)));
            else Assert.Empty(after);
            Assert.Empty(Directory.GetFiles(pair.Left, ".sumafile-sync-*.tmp"));
            Assert.Equal(editSource ? "independent new edit" : "incoming", File.ReadAllText(left));
            Assert.Contains(Directory.GetFiles(pair.Right, "*", SearchOption.AllDirectories),
                path => File.ReadAllText(path) == "outgoing version");
        }
        finally { Directory.Delete(root, true); }
    }
}
