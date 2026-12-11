using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFile.Core;

public sealed record TransferPolicy
{
    [JsonPropertyName("policyVersion")]
    public int PolicyVersion { get; init; } = 2;
    [JsonPropertyName("mode")]
    public string Mode { get; init; } = "automatic";
    [JsonPropertyName("maxConcurrency")]
    public int MaxConcurrency { get; init; } = 16;
    [JsonPropertyName("manualConcurrency")]
    public int ManualConcurrency { get; init; } = 4;
    [JsonPropertyName("checkers")]
    public int Checkers { get; init; } = 8;
    /// <summary>
    /// In Custom, the folders read at once at the source when not 0; 0 is "as Folder scanners".
    /// </summary>
    [JsonPropertyName("checkersSource")]
    public int CheckersSource { get; init; }
    /// <summary>
    /// In Custom, the folders read at once at the destination when not 0; 0 is "as Folder scanners".
    /// </summary>
    [JsonPropertyName("checkersDestination")]
    public int CheckersDestination { get; init; }
    [JsonPropertyName("maxBacklog")]
    public int MaxBacklog { get; init; } = 10_000;
    [JsonPropertyName("orderBy")]
    public string OrderBy { get; init; } = "default";
    [JsonPropertyName("bufferSizeKib")]
    public int BufferSizeKib { get; init; } = 4096;
    // The defaults are the service's (`Policy::default()` in `sumafile-transfer`): the dialog
    // shows them when nothing is saved, and the first change saves them with it.
    [JsonPropertyName("memoryBudgetMb")]
    public int MemoryBudgetMb { get; init; } = 256;
    [JsonPropertyName("multiThreadCutoffMib")]
    public int MultiThreadCutoffMib { get; init; } = 64;
    [JsonPropertyName("multiThreadStreams")]
    public int MultiThreadStreams { get; init; }
    [JsonPropertyName("checkMode")]
    public string CheckMode { get; init; } = "size_and_mod_time";
    [JsonPropertyName("verifyContents")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? VerifyContents { get; init; }
    [JsonIgnore]
    public bool VerifiesContents => VerifyContents ?? (CheckMode == "checksum");
    [JsonPropertyName("inplace")]
    public bool Inplace { get; init; }
    [JsonPropertyName("preallocate")]
    public bool Preallocate { get; init; } = true;
    [JsonPropertyName("flushOnClose")]
    public bool FlushOnClose { get; init; } = true;
    /// <summary>
    /// A file that a Replace replaces goes to the Recycle Bin instead of being deleted, where its drive has
    /// one.
    /// </summary>
    [JsonPropertyName("recycleReplaced")]
    public bool RecycleReplaced { get; init; } = true;
    /// <summary>
    /// A file of 64 MiB or more that is copied whole is read and written past the Windows cache. Off unless
    /// the user turns it on: whether it helps depends on the drives.
    /// </summary>
    [JsonPropertyName("directIo")]
    public bool DirectIo { get; init; }
    /// <summary>
    /// Between two folders of one file server, the server is asked to copy a file's bytes itself, so that they
    /// do not pass through this PC. On unless the user turns it off.
    /// </summary>
    [JsonPropertyName("serverSideCopy")]
    public bool ServerSideCopy { get; init; } = true;
    [JsonPropertyName("bandwidthMib")]
    public int BandwidthMib { get; init; }
    [JsonPropertyName("lowLevelRetries")]
    public int LowLevelRetries { get; init; } = 10;
    [JsonPropertyName("highLevelRetries")]
    public int HighLevelRetries { get; init; } = 3;
    [JsonPropertyName("retrySleepMs")]
    public int RetrySleepMs { get; init; } = 1000;

    public TransferPolicy Normalize() => this with
    {
        PolicyVersion = 2,
        Mode = Mode is "automatic" or "conservative" or "maximum" or "manual" ? Mode : "automatic",
        MaxConcurrency = Math.Clamp(MaxConcurrency, 1, 32),
        ManualConcurrency = Math.Clamp(ManualConcurrency, 1, 32),
        Checkers = Math.Clamp(Checkers, 1, 64),
        CheckersSource = Math.Clamp(CheckersSource, 0, 64),
        CheckersDestination = Math.Clamp(CheckersDestination, 0, 64),
        MaxBacklog = Math.Clamp(MaxBacklog, 128, 100_000),
        OrderBy = OrderBy is "default" or "size_asc" or "size_desc" or "name" ? OrderBy : "default",
        BufferSizeKib = Math.Clamp(BufferSizeKib, 64, 65_536),
        MemoryBudgetMb = Math.Clamp(MemoryBudgetMb, 16, 512),
        MultiThreadCutoffMib = Math.Clamp(MultiThreadCutoffMib, 1, 16_384),
        MultiThreadStreams = Math.Clamp(MultiThreadStreams, 0, 16),
        CheckMode = CheckMode is "size_and_mod_time" or "size_only" or "checksum" or "ignore_times" ? CheckMode : "size_and_mod_time",
        BandwidthMib = Math.Clamp(BandwidthMib, 0, 1_048_576),
        LowLevelRetries = Math.Clamp(LowLevelRetries, 1, 50),
        HighLevelRetries = Math.Clamp(HighLevelRetries, 1, 20),
        RetrySleepMs = Math.Clamp(RetrySleepMs, 10, 60_000),
    };

    public static TransferPolicy Parse(string? json)
    {
        try { return (JsonSerializer.Deserialize<TransferPolicy>(json ?? "{}") ?? new()).Normalize(); }
        catch (JsonException) { return new(); }
    }
}

public static class TransferPolicyStore
{
    public const string DefaultKey = "transfer.policy";
    private const string OverridesKey = "transfer.overrides.v1";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private sealed record Override(
        [property: JsonPropertyName("policy")] TransferPolicy Policy,
        [property: JsonPropertyName("updated")] long Updated);
    private static readonly HashSet<string> Running = new(StringComparer.Ordinal);

    /// <summary>
    /// Marks a task's operation as running: its override is then kept, whatever its age, when
    /// another override is saved. Overrides are otherwise pruned a day after they were saved,
    /// which is for the tasks that ended without their clean-up; a task's own settings used to
    /// lapse with them while the task was still queued or running.
    /// </summary>
    public static void MarkRunning(string operationId)
    {
        lock (Running) Running.Add(operationId);
    }

    public static void MarkFinished(string operationId)
    {
        lock (Running) Running.Remove(operationId);
    }

    /// <summary>
    /// The defaults for transfers. "Write directly to the destination" is chosen for one copy task, in that task's own
    /// options (<see cref="SetOverrideAsync"/> keeps it). A saved default never applies, because the file service's
    /// load_policy ignores it, so the defaults neither show nor keep it.
    /// </summary>
    public static async Task<TransferPolicy> LoadAsync(ISettingsBackend backend, CancellationToken ct = default) =>
        TransferPolicy.Parse(await backend.GetSettingAsync(DefaultKey, ct).ConfigureAwait(false)) with { Inplace = false };

    public static Task SaveAsync(ISettingsBackend backend, TransferPolicy policy, CancellationToken ct = default) =>
        backend.SetSettingAsync(DefaultKey, JsonSerializer.Serialize((policy with { Inplace = false }).Normalize()), ct);

    public static Task ClearLearningAsync(ISettingsBackend backend, CancellationToken ct = default) =>
        backend.SetSettingAsync("transfer.learning.v1", "{}", ct);

    public static async Task SetOverrideAsync(ISettingsBackend backend, string operationId,
        TransferPolicy? policy, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Dictionary<string, Override> values;
            try { values = JsonSerializer.Deserialize<Dictionary<string, Override>>(
                await backend.GetSettingAsync(OverridesKey, ct).ConfigureAwait(false) ?? "{}") ?? []; }
            catch (JsonException) { values = []; }
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            HashSet<string> running;
            lock (Running) running = [.. Running];
            values = values.Where(pair => pair.Value is not null
                    && (running.Contains(pair.Key) || (pair.Value.Updated <= now && now - pair.Value.Updated < 86400)))
                .OrderByDescending(pair => running.Contains(pair.Key)).ThenByDescending(pair => pair.Value.Updated)
                .Take(31).ToDictionary(pair => pair.Key, pair => pair.Value);
            if (policy is null) values.Remove(operationId);
            else values[operationId] = new Override(policy.Normalize(), now);
            await backend.SetSettingAsync(OverridesKey, JsonSerializer.Serialize(values), ct).ConfigureAwait(false);
        }
        finally { Gate.Release(); }
    }
}
