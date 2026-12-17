#if DEBUG
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private static async Task SmokeRetryKeepBothAsync(FileOperationService service, SyncPair pair, List<object> results)
    {
        const string name = "Field notes α.txt";
        var left = Path.Combine(pair.Left, name);
        var right = Path.Combine(pair.Right, name);
        await File.WriteAllTextAsync(left, "local");
        await File.WriteAllTextAsync(right, "other");
        File.SetLastWriteTimeUtc(right, File.GetLastWriteTimeUtc(left));
        var check = pair with { Id = Guid.NewGuid(), Selection = [name], CompareContents = true };

        async Task<SyncReport> KeepAsync()
        {
            using var preview = await SyncPlan.PreviewAsync(check, oneOff: true);
            var row = (await preview.PageAsync(SyncGroup.Conflicts)).Single();
            await preview.DecideAsync(row.Id, SyncAction.KeepBoth);
            return await preview.RunAsync(service, new());
        }

        string[] Names(string root) => Directory.GetFiles(root, "Field notes α (conflict *");
        string[] Stages() => new[] { pair.Left, pair.Right }
            .SelectMany(root => Directory.GetFiles(root, ".sumafile-sync-*.tmp")).ToArray();

        // The reader allows both copies but denies renaming the original.
        // A partial attempt must not become a new input on the next preview.
        using (File.OpenRead(right))
        {
            var blocked = await KeepAsync();
            SmokeAssert(blocked is { Failed: 1, Completed: 0 } && Names(pair.Left).Length == 0
                && Names(pair.Right).Length == 0 && Stages().Length == 0
                && File.ReadAllText(left) == "local" && File.ReadAllText(right) == "other",
                "A locked conflict left a partial copy or changed an original.");
        }
        var retry = await KeepAsync();
        SmokeAssert(retry is { Failed: 0, Completed: 1, Bytes: 10 }
            && File.ReadAllText(left) == "local" && File.ReadAllText(right) == "local"
            && Path.GetFileName(Names(pair.Left).Single()) == Path.GetFileName(Names(pair.Right).Single())
            && File.ReadAllText(Names(pair.Left).Single()) == "other"
            && File.ReadAllText(Names(pair.Right).Single()) == "other" && Stages().Length == 0,
            $"Keep both failed after releasing a reader. {retry.Summary} {string.Join(" ", retry.Problems.Select(p => p.Error))}");
        results.Add(new { scenario = "sync-keep-both-retry", retry.Completed, retry.Failed, retry.Bytes });
    }
}
#endif
