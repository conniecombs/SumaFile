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

    [Theory]
    [InlineData("""{"checkMode":"checksum"}""", false)]
    [InlineData("""{"directIo":false}""", false)]
    [InlineData("""{"directIo":true}""", true)]
    public async Task CacheBypassRoundTripsIndependentlyOfDirectWrite(string json, bool expected)
    {
        var ipc = new ConfigurableIpc();
        var backend = new FileOperationService(ipc);
        ipc.Settings[TransferPolicyStore.DefaultKey] = json;
        var policy = await TransferPolicyStore.LoadAsync(backend);
        Assert.Equal(expected, policy.DirectIo);
        Assert.False(policy.Inplace);

        await TransferPolicyStore.SaveAsync(backend, policy);
        using var saved = JsonDocument.Parse(ipc.Settings[TransferPolicyStore.DefaultKey]);
        Assert.Equal(expected, saved.RootElement.GetProperty("directIo").GetBoolean());
        Assert.False(saved.RootElement.GetProperty("inplace").GetBoolean());
        Assert.Equal(policy, await TransferPolicyStore.LoadAsync(backend));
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
        // A file server copies between its own folders unless the user said otherwise, on both sides.
        Assert.True(policy.ServerSideCopy);
        Assert.Contains("serversidecopy: true,", source);
        // A copy flushes each file before it finishes it only when the user said so, on both sides.
        Assert.False(policy.FlushOnClose);
        Assert.Contains("flushonclose: false,", source);
        // Both sides write records of the same version, below which a stored flush is read as off.
        Assert.Contains($"const POLICYVERSION: u32 = {TransferPolicy.CurrentVersion};", source);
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
    public async Task MountedCloudFoldersRoundTripThroughDefaultsAndOverridesWithoutChangingOtherSettings()
    {
        var ipc = new ConfigurableIpc();
        var backend = new FileOperationService(ipc);
        Assert.Empty(TransferPolicy.Parse("{}").MountedCloudFolders);
        var policy = new TransferPolicy
        {
            MountedCloudFolders = "  x:/Cloud Photos/  \r\n\r\\\\server\\share\\archive\\\rx:\\cloud photos\nZ:\\",
            Mode = "manual", ManualConcurrency = 7, ServerSideCopy = true, VerifyContents = false,
        };
        const string expected = "X:\\Cloud Photos\n\\\\server\\share\\archive\nZ:\\";
        var saved = await TransferPolicyStore.SaveAsync(backend, policy);
        Assert.Equal(policy with { MountedCloudFolders = expected }, saved);
        Assert.Equal(saved, await TransferPolicyStore.LoadAsync(backend));
        using var defaults = JsonDocument.Parse(ipc.Settings[TransferPolicyStore.DefaultKey]);
        Assert.Equal(expected, defaults.RootElement.GetProperty("mountedCloudFolders").GetString());

        await TransferPolicyStore.SetOverrideAsync(backend, "job", saved with { MountedCloudFolders = @"\\server\share" });
        using var overrides = JsonDocument.Parse(ipc.Settings["transfer.overrides.v1"]);
        Assert.Equal(@"\\server\share", overrides.RootElement.GetProperty("job").GetProperty("policy")
            .GetProperty("mountedCloudFolders").GetString());
        Assert.Equal(saved, await TransferPolicyStore.LoadAsync(backend));
        Assert.Empty((await TransferPolicyStore.SaveChangesAsync(backend, saved,
            saved with { MountedCloudFolders = " \r\n" })).MountedCloudFolders);
    }

    [Theory]
    [InlineData(@"relative\cloud")]
    [InlineData(@"D:folder")]
    [InlineData(@"\\server")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"D:\Cloud\..\Other")]
    [InlineData(@"D:\Cloud\*")]
    public async Task InvalidCloudFolderNeverDropsAPreviousList(string invalid)
    {
        var ipc = new ConfigurableIpc();
        var backend = new FileOperationService(ipc);
        var saved = await TransferPolicyStore.SaveAsync(backend, new TransferPolicy { MountedCloudFolders = @"X:\Cloud" });
        var edited = saved with { MountedCloudFolders = saved.MountedCloudFolders + "\r\n\r" + invalid };
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => TransferPolicyStore.SaveChangesAsync(backend, saved, edited));
        Assert.Contains("line 3", error.Message);
        Assert.Equal(saved, await TransferPolicyStore.LoadAsync(backend));
        await Assert.ThrowsAsync<InvalidDataException>(() => TransferPolicyStore.SetOverrideAsync(backend, "job", edited));
    }

    [Fact]
    public void MountedCloudFoldersRejectOverflowInsteadOfTruncatingTheList()
    {
        var roots = string.Join('\n', Enumerable.Range(0, 32).Select(n => $@"X:\folder{n}"));
        var full = new TransferPolicy { MountedCloudFolders = roots };
        Assert.Equal(roots, full.ForStorage().MountedCloudFolders);
        var extra = full with { MountedCloudFolders = roots + "\nX:\\extra" };
        Assert.Throws<InvalidDataException>(() => extra.ForStorage());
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
    /// "Flush to disk before finishing each file" is off unless the user turns it on, and a record written now
    /// carries version 3. A policy built in code keeps the flush it was given when it is normalised.
    /// </summary>
    [Fact]
    public void FlushIsOffByDefaultAndARecordWrittenNowIsOfVersion3()
    {
        var policy = new TransferPolicy();
        Assert.False(policy.FlushOnClose);
        Assert.Equal(3, TransferPolicy.CurrentVersion);
        Assert.Equal(3, policy.PolicyVersion);
        Assert.Equal(3, new TransferPolicy { PolicyVersion = 1 }.Normalize().PolicyVersion);
        Assert.Equal(3, new TransferPolicy { PolicyVersion = 9 }.Normalize().PolicyVersion);

        var built = new TransferPolicy { PolicyVersion = 2, FlushOnClose = true }.Normalize();
        Assert.True(built.FlushOnClose);
        Assert.Equal(3, built.PolicyVersion);

        var text = JsonSerializer.Serialize(new TransferPolicy { FlushOnClose = true }.Normalize());
        Assert.Contains("\"policyVersion\":3", text);
        Assert.Contains("\"flushOnClose\":true", text);
        Assert.Contains("\"flushOnClose\":false", JsonSerializer.Serialize(new TransferPolicy().Normalize()));
    }

    /// <summary>
    /// Before version 3 every save wrote the whole record, so the flush such a record stores is only the default
    /// of its time, which was on: it is read as off, whatever it stored. A record of version 3 keeps what it
    /// stored. A record that names no version is the oldest kind: the version was first stored with version 2,
    /// and every record saved before that holds the flush on and no version. It is read as off too.
    /// </summary>
    [Theory]
    [InlineData("""{"policyVersion":2,"flushOnClose":true}""", false)]
    [InlineData("""{"policyVersion":2,"flushOnClose":false}""", false)]
    [InlineData("""{"policyVersion":2}""", false)]
    [InlineData("""{"policyVersion":1,"flushOnClose":true}""", false)]
    [InlineData("""{"policyVersion":0,"flushOnClose":true}""", false)]
    [InlineData("""{"policyVersion":3,"flushOnClose":true}""", true)]
    [InlineData("""{"policyVersion":3,"flushOnClose":false}""", false)]
    [InlineData("""{"policyVersion":3}""", false)]
    [InlineData("""{"policyVersion":4,"flushOnClose":true}""", true)]
    [InlineData("""{"flushOnClose":true}""", false)]
    [InlineData("""{"mode":"manual","preallocate":true,"flushOnClose":true,"bandwidthMib":0}""", false)]
    [InlineData("""{"flushOnClose":false}""", false)]
    [InlineData("""{"flushOnClose":true,"policyVersion":3}""", true)]
    [InlineData("{}", false)]
    public void AStoredRecordBelowVersion3IsReadWithFlushOff(string stored, bool flush)
    {
        var policy = TransferPolicy.Parse(stored);
        Assert.Equal(flush, policy.FlushOnClose);
        Assert.Equal(3, policy.PolicyVersion);
    }

    /// <summary>
    /// Only text that is read can be without a version. A policy built in code is of this version, also when it
    /// was copied from one that was read, and it is written with its version, so it is read back as it was.
    /// </summary>
    [Fact]
    public void OnlyARecordThatIsReadCanBeWithoutAVersion()
    {
        Assert.Equal(0, JsonSerializer.Deserialize<TransferPolicy>("""{"flushOnClose":true}""")!.PolicyVersion);
        Assert.Equal(2, JsonSerializer.Deserialize<TransferPolicy>("""{"flushOnClose":true,"policyVersion":2}""")!.PolicyVersion);
        Assert.Equal(3, new TransferPolicy { FlushOnClose = true }.PolicyVersion);

        var read = TransferPolicy.Parse("""{"bandwidthMib":4}""");
        var built = read with { FlushOnClose = true };
        Assert.Equal(3, built.PolicyVersion);
        var again = TransferPolicy.Parse(JsonSerializer.Serialize(built));
        Assert.Equal(built, again);
        Assert.True(again.FlushOnClose);
    }

    /// <summary>
    /// The rule holds wherever stored defaults are read, and only the flush is read differently: the other fields
    /// of an older record are kept. The first save from an editor then writes a record of version 3, with the
    /// flush off unless the user turned it on in that editor.
    /// </summary>
    [Fact]
    public async Task StoredDefaultsBelowVersion3LoadWithFlushOffAndAreSavedAsVersion3()
    {
        var ipc = new ConfigurableIpc();
        var backend = new FileOperationService(ipc);
        ipc.Settings[TransferPolicyStore.DefaultKey] =
            """{"policyVersion":2,"mode":"manual","manualConcurrency":7,"preallocate":false,"flushOnClose":true,"bandwidthMib":12}""";

        var loaded = await TransferPolicyStore.LoadAsync(backend);
        Assert.False(loaded.FlushOnClose);
        Assert.Equal("manual", loaded.Mode);
        Assert.Equal(7, loaded.ManualConcurrency);
        Assert.False(loaded.Preallocate);
        Assert.Equal(12, loaded.BandwidthMib);

        // Another setting is changed: the flush stays off.
        var stored = await TransferPolicyStore.SaveChangesAsync(backend, loaded, loaded with { BandwidthMib = 20 });
        Assert.False(stored.FlushOnClose);
        Assert.Contains("\"policyVersion\":3", ipc.Settings[TransferPolicyStore.DefaultKey]);
        Assert.Contains("\"flushOnClose\":false", ipc.Settings[TransferPolicyStore.DefaultKey]);
        Assert.Contains("\"bandwidthMib\":20", ipc.Settings[TransferPolicyStore.DefaultKey]);

        // Turned on, it is stored on and read on.
        stored = await TransferPolicyStore.SaveChangesAsync(backend, stored, stored with { FlushOnClose = true });
        Assert.True(stored.FlushOnClose);
        Assert.Contains("\"flushOnClose\":true", ipc.Settings[TransferPolicyStore.DefaultKey]);
        Assert.True((await TransferPolicyStore.LoadAsync(backend)).FlushOnClose);

        // And off again.
        stored = await TransferPolicyStore.SaveChangesAsync(backend, stored, stored with { FlushOnClose = false });
        Assert.False(stored.FlushOnClose);
        Assert.False((await TransferPolicyStore.LoadAsync(backend)).FlushOnClose);
    }

    /// <summary>
    /// A task's own options are stored text too. Saving the options of one task writes the others back as they
    /// are read: one stored before version 3 with the flush off and as version 3, one of version 3 as it was.
    /// </summary>
    [Fact]
    public async Task StoredTaskOptionsBelowVersion3AreReadWithFlushOff()
    {
        var ipc = new ConfigurableIpc();
        var backend = new FileOperationService(ipc);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        ipc.Settings["transfer.overrides.v1"] =
            "{\"old\":{\"policy\":{\"policyVersion\":2,\"flushOnClose\":true,\"bandwidthMib\":5},\"updated\":" + now + "},"
            + "\"oldest\":{\"policy\":{\"flushOnClose\":true,\"bandwidthMib\":4},\"updated\":" + now + "},"
            + "\"new\":{\"policy\":{\"policyVersion\":3,\"flushOnClose\":true,\"bandwidthMib\":6},\"updated\":" + now + "}}";

        await TransferPolicyStore.SetOverrideAsync(backend, "mine", new TransferPolicy { FlushOnClose = true });

        using var document = JsonDocument.Parse(ipc.Settings["transfer.overrides.v1"]);
        var old = document.RootElement.GetProperty("old").GetProperty("policy");
        Assert.Equal(3, old.GetProperty("policyVersion").GetInt32());
        Assert.False(old.GetProperty("flushOnClose").GetBoolean());
        Assert.Equal(5, old.GetProperty("bandwidthMib").GetInt32());
        // One that names no version was stored before the version was.
        var oldest = document.RootElement.GetProperty("oldest").GetProperty("policy");
        Assert.Equal(3, oldest.GetProperty("policyVersion").GetInt32());
        Assert.False(oldest.GetProperty("flushOnClose").GetBoolean());
        Assert.Equal(4, oldest.GetProperty("bandwidthMib").GetInt32());
        var current = document.RootElement.GetProperty("new").GetProperty("policy");
        Assert.Equal(3, current.GetProperty("policyVersion").GetInt32());
        Assert.True(current.GetProperty("flushOnClose").GetBoolean());
        var mine = document.RootElement.GetProperty("mine").GetProperty("policy");
        Assert.Equal(3, mine.GetProperty("policyVersion").GetInt32());
        Assert.True(mine.GetProperty("flushOnClose").GetBoolean());
    }

    /// <summary>
    /// Two editors of the defaults were open at once (the Transfer defaults dialog and Settings > Transfers, or
    /// two dialogs). Each saved the whole record it had been filled from, so the second undid what the first had
    /// saved. Each now saves the fields it changed over what is stored at that moment.
    /// </summary>
    [Fact]
    public async Task TwoEditorsWithDifferentSeedsDoNotRevertEachOther()
    {
        var ipc = new ConfigurableIpc();
        var backend = new FileOperationService(ipc);
        await TransferPolicyStore.SaveAsync(backend, new TransferPolicy { BandwidthMib = 5, LowLevelRetries = 4 });
        var seedOfFirst = await TransferPolicyStore.LoadAsync(backend);
        var seedOfSecond = await TransferPolicyStore.LoadAsync(backend);

        var afterFirst = await TransferPolicyStore.SaveChangesAsync(
            backend, seedOfFirst, seedOfFirst with { Mode = "manual", ManualConcurrency = 7 });
        Assert.Equal("manual", afterFirst.Mode);

        // The second editor still shows what it was filled from, and changes another field.
        var afterSecond = await TransferPolicyStore.SaveChangesAsync(
            backend, seedOfSecond, seedOfSecond with { FlushOnClose = true });

        var expected = seedOfFirst with { Mode = "manual", ManualConcurrency = 7, FlushOnClose = true };
        Assert.Equal(expected, afterSecond);
        Assert.Equal(expected, await TransferPolicyStore.LoadAsync(backend));
        Assert.Equal(5, afterSecond.BandwidthMib);
        Assert.Equal(4, afterSecond.LowLevelRetries);
    }

    /// <summary>
    /// Settings > Transfers was filled while the defaults were the built-in ones, another window then saved a
    /// field, and the page was reset and saved. Saved as the changes against what the page loaded, the reset
    /// writes nothing and the other window's field stays, although the page shows the built-in value. A page
    /// that was reset is therefore saved whole, and the answer is what is stored then.
    /// </summary>
    [Fact]
    public async Task APageThatWasResetIsSavedWholeOverWhatAnotherWindowSaved()
    {
        var ipc = new ConfigurableIpc();
        var backend = new FileOperationService(ipc);
        var loaded = await TransferPolicyStore.LoadAsync(backend);
        Assert.Equal(new TransferPolicy(), loaded);
        await TransferPolicyStore.SaveChangesAsync(backend, loaded, loaded with { Mode = "manual", FlushOnClose = true });
        var reset = new TransferPolicy().Normalize();

        // The overlay sees no change between what the page loaded and the reset form.
        var kept = await TransferPolicyStore.SaveChangesAsync(backend, loaded, reset);
        Assert.Equal("manual", kept.Mode);
        Assert.True(kept.FlushOnClose);

        // The whole record puts every field back, and one changed in the reset form is written with them.
        var stored = await TransferPolicyStore.SaveAsync(backend, reset with { BandwidthMib = 7, Inplace = true });
        Assert.Equal(reset with { BandwidthMib = 7 }, stored);
        Assert.Equal(stored, await TransferPolicyStore.LoadAsync(backend));
        Assert.Contains("\"mode\":\"automatic\"", ipc.Settings[TransferPolicyStore.DefaultKey]);
        Assert.Contains("\"flushOnClose\":false", ipc.Settings[TransferPolicyStore.DefaultKey]);
        Assert.Contains("\"policyVersion\":3", ipc.Settings[TransferPolicyStore.DefaultKey]);
    }

    /// <summary>
    /// The defaults that the releases before the version was stored saved: the whole record, the flush on, no
    /// version. They load with the flush off and everything else as it was; turned on in an editor afterwards,
    /// the flush is stored on in a record of this version and stays on.
    /// </summary>
    [Fact]
    public async Task StoredDefaultsWithoutAVersionLoadWithFlushOff()
    {
        var ipc = new ConfigurableIpc();
        var backend = new FileOperationService(ipc);
        ipc.Settings[TransferPolicyStore.DefaultKey] =
            """{"mode":"manual","manualConcurrency":7,"preallocate":false,"flushOnClose":true,"recycleReplaced":true,"bandwidthMib":12}""";

        var loaded = await TransferPolicyStore.LoadAsync(backend);
        Assert.False(loaded.FlushOnClose);
        Assert.Equal(3, loaded.PolicyVersion);
        Assert.Equal(("manual", 7, false, 12), (loaded.Mode, loaded.ManualConcurrency, loaded.Preallocate, loaded.BandwidthMib));

        var stored = await TransferPolicyStore.SaveChangesAsync(backend, loaded, loaded with { FlushOnClose = true });
        Assert.True(stored.FlushOnClose);
        Assert.Contains("\"policyVersion\":3", ipc.Settings[TransferPolicyStore.DefaultKey]);
        Assert.Contains("\"flushOnClose\":true", ipc.Settings[TransferPolicyStore.DefaultKey]);
        Assert.True((await TransferPolicyStore.LoadAsync(backend)).FlushOnClose);
        Assert.Equal(7, stored.ManualConcurrency);
    }

    /// <summary>
    /// An editor in which nothing was changed writes nothing, whatever was stored since it was filled, and the
    /// answer is what is stored now. An older record is left as it is stored: it is read the same either way.
    /// </summary>
    [Fact]
    public async Task AnUnchangedEditorWritesNothing()
    {
        var ipc = new ConfigurableIpc();
        var backend = new FileOperationService(ipc);
        var writes = 0;
        ipc.SetDbSettingHandler = (key, value, _) =>
        {
            writes++;
            ipc.Settings[key] = value;
            return Task.CompletedTask;
        };
        const string older = """{"policyVersion":2,"mode":"maximum","flushOnClose":true}""";
        ipc.Settings[TransferPolicyStore.DefaultKey] = older;
        var seed = await TransferPolicyStore.LoadAsync(backend);

        Assert.Equal(seed, await TransferPolicyStore.SaveChangesAsync(backend, seed, seed));
        Assert.Equal(0, writes);
        Assert.Equal(older, ipc.Settings[TransferPolicyStore.DefaultKey]);

        // Another window saved meanwhile: the unchanged editor leaves that alone too.
        await TransferPolicyStore.SaveAsync(backend, seed with { BandwidthMib = 9 });
        Assert.Equal(1, writes);
        var stored = await TransferPolicyStore.SaveChangesAsync(backend, seed, seed);
        Assert.Equal(1, writes);
        Assert.Equal(9, stored.BandwidthMib);

        // A change that is already what is stored is no write either.
        Assert.Equal(stored, await TransferPolicyStore.SaveChangesAsync(backend, seed, seed with { BandwidthMib = 9 }));
        Assert.Equal(1, writes);
    }

    /// <summary>
    /// A field the editor changed is the user's latest word on it: it is written over a newer stored value of
    /// the same field, and the fields beside it keep their newer stored values.
    /// </summary>
    [Fact]
    public async Task AChangedFieldIsWrittenOverANewerStoredValueOfTheSameField()
    {
        var ipc = new ConfigurableIpc();
        var backend = new FileOperationService(ipc);
        await TransferPolicyStore.SaveAsync(backend, new TransferPolicy { BandwidthMib = 5 });
        var seed = await TransferPolicyStore.LoadAsync(backend);
        await TransferPolicyStore.SaveAsync(backend, seed with { BandwidthMib = 50, LowLevelRetries = 20 });

        var stored = await TransferPolicyStore.SaveChangesAsync(backend, seed, seed with { BandwidthMib = 8 });

        Assert.Equal(8, stored.BandwidthMib);
        Assert.Equal(20, stored.LowLevelRetries);
        Assert.Equal(stored, await TransferPolicyStore.LoadAsync(backend));
    }

    /// <summary>
    /// What an editor saves is a record of this version within the limits, and never "write directly": that is
    /// one task's choice, which the defaults neither show nor keep. Verification, which is stored only when it
    /// was chosen, is overlaid like any other field, in both directions.
    /// </summary>
    [Fact]
    public async Task ASaveOfChangesKeepsTheVersionTheLimitsAndTheWriteDirectlyRule()
    {
        var ipc = new ConfigurableIpc();
        var backend = new FileOperationService(ipc);
        ipc.Settings[TransferPolicyStore.DefaultKey] = """{"policyVersion":2,"inplace":true,"mode":"manual"}""";
        var seed = await TransferPolicyStore.LoadAsync(backend);

        var stored = await TransferPolicyStore.SaveChangesAsync(
            backend, seed, seed with { Inplace = true, MaxConcurrency = 500, VerifyContents = true });

        Assert.False(stored.Inplace);
        Assert.Equal(32, stored.MaxConcurrency);
        Assert.True(stored.VerifiesContents);
        Assert.Equal("manual", stored.Mode);
        Assert.Contains("\"policyVersion\":3", ipc.Settings[TransferPolicyStore.DefaultKey]);
        Assert.Contains("\"inplace\":false", ipc.Settings[TransferPolicyStore.DefaultKey]);
        Assert.Contains("\"verifyContents\":true", ipc.Settings[TransferPolicyStore.DefaultKey]);

        // An editor filled before that save, which changed nothing about verification, leaves it on.
        Assert.True((await TransferPolicyStore.SaveChangesAsync(backend, seed, seed with { BandwidthMib = 3 })).VerifiesContents);

        // And one that was filled with it on and no longer says so takes it away.
        var cleared = await TransferPolicyStore.SaveChangesAsync(backend, stored, stored with { VerifyContents = null });
        Assert.Null(cleared.VerifyContents);
        Assert.DoesNotContain("verifyContents", ipc.Settings[TransferPolicyStore.DefaultKey]);
        Assert.Equal(3, cleared.BandwidthMib);
    }

    /// <summary>
    /// The fields are overlaid by the names they are stored under, not from a list: every field of the record
    /// that is stored, changed alone in an editor, is saved, and a field another window saved meanwhile is kept.
    /// A field added to the record is covered by this test as soon as it exists.
    /// </summary>
    [Fact]
    public async Task EveryStoredFieldIsSavedWhenItAloneWasChanged()
    {
        var changed = 0;
        foreach (var property in typeof(TransferPolicy).GetProperties())
        {
            // The version and "write directly" are set by the store, and VerifiesContents is worked out.
            if (!property.CanWrite
                || property.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), false)
                    .Cast<System.Text.Json.Serialization.JsonIgnoreAttribute>()
                    .Any(ignore => ignore.Condition == System.Text.Json.Serialization.JsonIgnoreCondition.Always)
                || property.Name is nameof(TransferPolicy.PolicyVersion) or nameof(TransferPolicy.Inplace))
            {
                continue;
            }

            var ipc = new ConfigurableIpc();
            var backend = new FileOperationService(ipc);
            await TransferPolicyStore.SaveAsync(backend, new TransferPolicy());
            var seed = await TransferPolicyStore.LoadAsync(backend);
            object? other = property.GetValue(seed) switch
            {
                int number => number + 1,
                bool flag => !flag,
                null when property.PropertyType == typeof(bool?) => true,
                string when property.Name == nameof(TransferPolicy.Mode) => "manual",
                string when property.Name == nameof(TransferPolicy.OrderBy) => "name",
                string when property.Name == nameof(TransferPolicy.CheckMode) => "size_only",
                string when property.Name == nameof(TransferPolicy.MountedCloudFolders) => @"X:\Cloud",
                _ => throw new InvalidOperationException($"Give this test a second value for {property.Name}."),
            };
            var edited = seed with { };
            property.SetValue(edited, other);
            Assert.Equal(edited, edited.Normalize());

            // Another window saves a different field meanwhile.
            var besides = property.Name == nameof(TransferPolicy.RetrySleepMs)
                ? seed with { HighLevelRetries = 7 }
                : seed with { RetrySleepMs = 2500 };
            await TransferPolicyStore.SaveAsync(backend, besides);

            var stored = await TransferPolicyStore.SaveChangesAsync(backend, seed, edited);

            Assert.Equal(other, property.GetValue(stored));
            property.SetValue(besides, other);
            Assert.Equal(besides, stored);
            Assert.Equal(stored, await TransferPolicyStore.LoadAsync(backend));
            changed++;
        }

        Assert.True(changed >= 22, $"Only {changed} fields of the policy were tried.");
    }

    /// <summary>
    /// The tasks counted are the ones that are not finished, queued and paused ones too, so the line does not
    /// call them running.
    /// </summary>
    [Fact]
    public void TheDefaultsSayHowManyUnfinishedTransfersHaveOptionsOfTheirOwn()
    {
        Assert.Equal("", TransferOptionsText.TasksWithOwnOptions(0));
        Assert.Equal("", TransferOptionsText.TasksWithOwnOptions(-1));
        Assert.Equal(
            "1 transfer that is not finished has options of its own and does not follow these defaults.",
            TransferOptionsText.TasksWithOwnOptions(1));
        Assert.Equal(
            "3 transfers that are not finished have options of their own and do not follow these defaults.",
            TransferOptionsText.TasksWithOwnOptions(3));
    }

    /// <summary>
    /// The Transfers window says which dialog keeps the options from opening, by its title when it has one, and
    /// which button to choose again. The dialog may be one that shows work in progress, so it is not called a
    /// question, and nothing in the sentence says that the options open by themselves afterwards.
    /// </summary>
    [Fact]
    public void TheTransfersWindowSaysWhichDialogKeepsTheOptionsFromOpening()
    {
        Assert.Equal(
            "A dialog is open in another SumaFile window: \"Replace or skip files\". SumaFile shows one dialog at a time: answer it, or wait until it closes, then choose Transfer defaults again.",
            TransferOptionsText.WaitsBehindAnotherDialog(" Replace or skip files ", forOneTask: false));
        Assert.Equal(
            "A dialog is open in another SumaFile window. SumaFile shows one dialog at a time: answer it, or wait until it closes, then choose Transfer defaults again.",
            TransferOptionsText.WaitsBehindAnotherDialog(null, forOneTask: false));
        Assert.Equal(
            "A dialog is open in another SumaFile window. SumaFile shows one dialog at a time: answer it, or wait until it closes, then choose Options again.",
            TransferOptionsText.WaitsBehindAnotherDialog("  ", forOneTask: true));
        Assert.Equal(
            "A dialog is open in another SumaFile window: \"Delete\". SumaFile shows one dialog at a time: answer it, or wait until it closes, then choose Options again.",
            TransferOptionsText.WaitsBehindAnotherDialog("Delete", forOneTask: true));
        foreach (var forOneTask in new[] { false, true })
        {
            var said = TransferOptionsText.WaitsBehindAnotherDialog("Copying", forOneTask);
            Assert.DoesNotContain("question", said);
            Assert.DoesNotContain("opens once", said);
            Assert.DoesNotContain("open once", said);
        }

        // A read that failed is not called a save that failed.
        Assert.Equal("The transfer settings could not be read, so the options were not opened: pipe closed", TransferOptionsText.NotRead("pipe closed"));
        Assert.Equal("The transfer options could not be shown: no window", TransferOptionsText.NotShown("no window"));
        Assert.Equal("The transfer settings could not be saved: disk full", TransferOptionsText.NotSaved("disk full"));
        // A file service that does not answer is a failure of its own; a save that was asked for is not lost.
        Assert.Equal("SumaFile's file service did not answer within 15 seconds.", TransferOptionsText.NoAnswer(15, saving: false));
        Assert.Equal(
            "SumaFile's file service did not answer within 15 seconds. The change is saved if it answers later.",
            TransferOptionsText.NoAnswer(15, saving: true));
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
