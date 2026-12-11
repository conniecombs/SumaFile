using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class TransferPolicyTests
{
    /// <summary>
    /// What the dialog shows when nothing is saved is what the service uses when nothing is
    /// saved. The dialog used to show 192 MiB and 4 streams against the service's 256 MiB and
    /// no streams, so the first change to any setting also saved those two.
    /// </summary>
    [Theory]
    [InlineData("checksum", null, true)]
    [InlineData("ignore_times", null, false)]
    [InlineData("size_only", true, true)]
    [InlineData("checksum", false, false)]
    public void VerificationSurvivesRoundTripIndependently(string comparison, bool? verification, bool expected)
    {
        var policy = new TransferPolicy { CheckMode = comparison, VerifyContents = verification };
        var restored = TransferPolicy.Parse(System.Text.Json.JsonSerializer.Serialize(policy));
        Assert.Equal(comparison, restored.CheckMode);
        Assert.Equal(expected, restored.VerifiesContents);
    }

    [Fact]
    public void TheDefaultsAreTheServicesDefaults()
    {
        var policy = new TransferPolicy();
        Assert.Equal(256, policy.MemoryBudgetMb);
        Assert.Equal(0, policy.MultiThreadStreams);

        var source = File.ReadAllText(Path.Combine(RepoRoot(), "crates", "sumafile-transfer", "src", "policy.rs"))
            .Replace("_", "", StringComparison.Ordinal);
        foreach (var (field, value) in new (string, long)[]
        {
            ("maxconcurrency", policy.MaxConcurrency),
            ("manualconcurrency", policy.ManualConcurrency),
            ("checkers", policy.Checkers),
            ("checkerssource", policy.CheckersSource),
            ("checkersdestination", policy.CheckersDestination),
            ("maxbacklog", policy.MaxBacklog),
            ("buffersizekib", policy.BufferSizeKib),
            ("memorybudgetmb", policy.MemoryBudgetMb),
            ("multithreadcutoffmib", policy.MultiThreadCutoffMib),
            ("multithreadstreams", policy.MultiThreadStreams),
            ("bandwidthmib", policy.BandwidthMib),
            ("lowlevelretries", policy.LowLevelRetries),
            ("highlevelretries", policy.HighLevelRetries),
            ("retrysleepms", policy.RetrySleepMs),
        })
        {
            Assert.Contains($"{field}: {value},", source);
        }

        // Replaced files go to the Recycle Bin unless the user said otherwise, on both sides.
        Assert.True(policy.RecycleReplaced);
        Assert.Contains("recyclereplaced: true,", source);
        // Large files go past the Windows cache only when the user said so, on both sides.
        Assert.False(policy.DirectIo);
        Assert.Contains("directio: false,", source);
        // A file server copies between its own folders unless the user said otherwise, on both sides.
        Assert.True(policy.ServerSideCopy);
        Assert.Contains("serversidecopy: true,", source);
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Cargo.toml")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate the repository root.");
    }

    [Fact]
    public void InvalidOrOldSettingsHaveBoundedDefaults()
    {
        Assert.Equal(new TransferPolicy(), TransferPolicy.Parse("broken"));
        Assert.Equal(new TransferPolicy(), TransferPolicy.Parse("{}"));
        var policy = TransferPolicy.Parse("""
        {
            "mode":"unknown",
            "maxConcurrency":100,
            "manualConcurrency":0,
            "checkers":999,
            "checkersSource":999,
            "checkersDestination":-1,
            "maxBacklog":10,
            "orderBy":"invalid_order",
            "bufferSizeKib":8,
            "memoryBudgetMb":1,
            "multiThreadCutoffMib":0,
            "multiThreadStreams":99,
            "checkMode":"bad_mode",
            "inplace":true,
            "preallocate":false,
            "flushOnClose":false,
            "recycleReplaced":false,
            "directIo":true,
            "serverSideCopy":false,
            "bandwidthMib":-1,
            "lowLevelRetries":0,
            "highLevelRetries":999,
            "retrySleepMs":1
        }
        """);
        Assert.Equal("automatic", policy.Mode);
        Assert.Equal(32, policy.MaxConcurrency);
        Assert.Equal(1, policy.ManualConcurrency);
        Assert.Equal(64, policy.Checkers);
        Assert.Equal(64, policy.CheckersSource);
        Assert.Equal(0, policy.CheckersDestination);
        Assert.Equal(128, policy.MaxBacklog);
        Assert.Equal("default", policy.OrderBy);
        Assert.Equal(64, policy.BufferSizeKib);
        Assert.Equal(16, policy.MemoryBudgetMb);
        Assert.Equal(1, policy.MultiThreadCutoffMib);
        Assert.Equal(16, policy.MultiThreadStreams);
        Assert.Equal("size_and_mod_time", policy.CheckMode);
        Assert.True(policy.Inplace);
        Assert.False(policy.Preallocate);
        Assert.False(policy.FlushOnClose);
        Assert.False(policy.RecycleReplaced);
        Assert.True(policy.DirectIo);
        Assert.False(policy.ServerSideCopy);
        Assert.Equal(0, policy.BandwidthMib);
        Assert.Equal(1, policy.LowLevelRetries);
        Assert.Equal(20, policy.HighLevelRetries);
        Assert.Equal(10, policy.RetrySleepMs);
    }

    [Fact]
    public async Task DefaultsAndTaskOverridesPersistIndependentlyAndCanBeCleared()
    {
        var ipc = new ConfigurableIpc();
        var backend = new FileOperationService(ipc);
        var policy = new TransferPolicy
        {
            Mode = "manual",
            ManualConcurrency = 7,
            Checkers = 16,
            CheckersSource = 2,
            CheckersDestination = 12,
            MaxBacklog = 4096,
            OrderBy = "size_asc",
            BufferSizeKib = 8192,
            MultiThreadCutoffMib = 32,
            MultiThreadStreams = 6,
            CheckMode = "checksum",
            Inplace = true,
            Preallocate = false,
            FlushOnClose = false,
            DirectIo = true,
            ServerSideCopy = false,
            BandwidthMib = 12,
            LowLevelRetries = 15,
            HighLevelRetries = 5,
            RetrySleepMs = 250,
        };
        await TransferPolicyStore.SaveAsync(backend, policy);
        await TransferPolicyStore.SetOverrideAsync(backend, "job-a", policy with { ManualConcurrency = 2 });
        await TransferPolicyStore.SetOverrideAsync(backend, "job-b", policy with { ManualConcurrency = 3 });
        // Write directly is a task's own choice: a default neither shows nor keeps it.
        Assert.Equal(policy with { Inplace = false }, await TransferPolicyStore.LoadAsync(backend));
        Assert.Contains("\"inplace\":true", ipc.Settings["transfer.overrides.v1"]);
        // Under the names the file service reads them by.
        Assert.Contains("\"checkersSource\":2", ipc.Settings[TransferPolicyStore.DefaultKey]);
        Assert.Contains("\"checkersDestination\":12", ipc.Settings[TransferPolicyStore.DefaultKey]);
        Assert.Contains("job-a", ipc.Settings["transfer.overrides.v1"]);
        Assert.Contains("job-b", ipc.Settings["transfer.overrides.v1"]);
        await TransferPolicyStore.SetOverrideAsync(backend, "job-a", null);
        Assert.DoesNotContain("job-a", ipc.Settings["transfer.overrides.v1"]);
        Assert.Contains("job-b", ipc.Settings["transfer.overrides.v1"]);
        await TransferPolicyStore.ClearLearningAsync(backend);
        Assert.Equal("{}", ipc.Settings["transfer.learning.v1"]);
    }

    /// <summary>
    /// "Write directly to the destination" is chosen for one copy task, in its own options. The file service
    /// ignores it in the defaults, so the defaults neither show nor keep it: a default saved by an earlier version
    /// is dropped, and Settings and the defaults dialog agree.
    /// </summary>
    [Fact]
    public async Task AWriteDirectlyDefaultIsNeitherReadNorKept()
    {
        var ipc = new ConfigurableIpc();
        var backend = new FileOperationService(ipc);
        ipc.Settings[TransferPolicyStore.DefaultKey] = "{\"inplace\":true,\"mode\":\"manual\"}";
        var loaded = await TransferPolicyStore.LoadAsync(backend);
        Assert.False(loaded.Inplace);
        Assert.Equal("manual", loaded.Mode);
        await TransferPolicyStore.SaveAsync(backend, new TransferPolicy { Inplace = true });
        Assert.Contains("\"inplace\":false", ipc.Settings[TransferPolicyStore.DefaultKey]);
        await TransferPolicyStore.SetOverrideAsync(backend, "job", new TransferPolicy { Inplace = true });
        Assert.Contains("\"inplace\":true", ipc.Settings["transfer.overrides.v1"]);
    }

    /// <summary>
    /// A task's own settings apply for as long as it runs. They used to be pruned, with the
    /// overrides of tasks that ended without their clean-up, a day after they were saved.
    /// </summary>
    [Fact]
    public async Task ARunningTasksOverrideSurvivesOtherSavesWhateverItsAge()
    {
        var ipc = new ConfigurableIpc();
        var backend = new FileOperationService(ipc);
        var policy = new TransferPolicy { Mode = "manual", ManualConcurrency = 2 };
        var twoDaysAgo = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 2 * 86400;
        ipc.Settings["transfer.overrides.v1"] = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["running"] = new { policy, updated = twoDaysAgo },
            ["abandoned"] = new { policy, updated = twoDaysAgo },
        });

        TransferPolicyStore.MarkRunning("running");
        try
        {
            await TransferPolicyStore.SetOverrideAsync(backend, "job-b", policy);
            Assert.Contains("\"running\"", ipc.Settings["transfer.overrides.v1"]);
            Assert.DoesNotContain("\"abandoned\"", ipc.Settings["transfer.overrides.v1"]);
            Assert.Contains("\"job-b\"", ipc.Settings["transfer.overrides.v1"]);
        }
        finally
        {
            TransferPolicyStore.MarkFinished("running");
        }

        await TransferPolicyStore.SetOverrideAsync(backend, "job-c", policy);
        Assert.DoesNotContain("\"running\"", ipc.Settings["transfer.overrides.v1"]);
    }

    [Fact]
    public void RetryStatusClearsWithoutChangingCustomLimits()
    {
        var operation = new TransferOperationViewModel(false, [@"C:\source"], @"D:\destination", (_, _) => Task.FromResult(TransferOperationStatus.Completed));
        operation.SetOperationId("storage-job");
        operation.ApplyTuning(new TuningUpdate { OperationId = "storage-job", Mode = "manual", Concurrency = 16,
            Explanation = "Retrying failed I/O | Read source timed out", ActiveFiles = [new() { Path = "image.jpg", Total = 10 }] });
        Assert.Contains("Retrying failed I/O", operation.TuningText);
        Assert.Single(operation.ActiveFiles);
        operation.ApplyTuning(new TuningUpdate { OperationId = "storage-job", Mode = "manual", Concurrency = 16,
            Explanation = "Custom limits (memory and provider limits still apply)", ActiveFiles = [new() { Path = "image.jpg", Current = 8, Total = 10 }] });
        Assert.Contains("up to 16 files", operation.TuningText);
        Assert.DoesNotContain("safety limit", operation.TuningText);
        Assert.DoesNotContain("Retrying failed I/O", operation.TuningText);
        operation.Complete(TransferOperationStatus.Completed);
        Assert.Empty(operation.TuningText);
        Assert.Empty(operation.ActiveFiles);
    }

    /// <summary>
    /// While a pass reads folders, the tuning line says how many at once at each side. Once the folders
    /// have been read it no longer does.
    /// </summary>
    [Fact]
    public void TheTuningLineSaysHowManyFoldersAreReadAtEachSide()
    {
        var operation = new TransferOperationViewModel(false, [@"C:\source"], @"D:\destination", (_, _) => Task.FromResult(TransferOperationStatus.Completed));
        operation.SetOperationId("scan-job");
        // As the file service sends it.
        var reading = JsonSerializer.Deserialize<TuningUpdate>(
            """{"operation_id":"scan-job","mode":"automatic","concurrency":16,"explanation":"Measuring files per second","active_files":[],"scan_source":4,"scan_destination":12}""")!;
        operation.ApplyTuning(reading);
        Assert.Equal(
            "Automatic · up to 16 files · Measuring files per second · Reading folders: 4 at the source, 12 at the destination",
            operation.TuningText);

        operation.ApplyTuning(new TuningUpdate { OperationId = "scan-job", Concurrency = 16, Explanation = "Measuring files per second" });
        Assert.Equal("Automatic · up to 16 files · Measuring files per second", operation.TuningText);
    }

    [Fact]
    public void ActiveFilesDisappearOnCompletionAndLateOrUnrelatedEventsAreIgnored()
    {
        var operation = new TransferOperationViewModel(false, [@"C:\source"], @"D:\destination", (_, _) => Task.FromResult(TransferOperationStatus.Completed));
        operation.SetOperationId("job-a");
        operation.ApplyTuning(new TuningUpdate { OperationId = "job-b", ActiveFiles = [new() { Path = "wrong" }] });
        Assert.Empty(operation.ActiveFiles);
        operation.ApplyTuning(new TuningUpdate { OperationId = "job-a", Concurrency = 2,
            ActiveFiles = [new() { Path = "first", Total = 10 }, new() { Path = "second", Total = 20 }] });
        Assert.Equal(2, operation.ActiveFiles.Count);
        var retainedRow = operation.ActiveFiles[1];
        operation.ApplyTuning(new TuningUpdate { OperationId = "job-a", Concurrency = 2,
            ActiveFiles = [new() { Path = "second", Current = 10, Total = 20 }] });
        Assert.Same(retainedRow, Assert.Single(operation.ActiveFiles));
        operation.Complete(TransferOperationStatus.Completed);
        operation.ApplyTuning(new TuningUpdate { OperationId = "job-a", ActiveFiles = [new() { Path = "late" }] });
        Assert.Empty(operation.ActiveFiles);
        Assert.Empty(operation.TuningText);
    }
}
