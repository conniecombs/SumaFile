using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SimpleFile.Core;

public sealed record TransferPolicy : IJsonOnDeserializing
{
    /// <summary>
    /// The version a record written now carries. A stored record of a lower version, or one that names no
    /// version, is read with <see cref="FlushOnClose"/> off (<see cref="FromStored"/>); the file service reads
    /// it the same way.
    /// </summary>
    public const int CurrentVersion = 3;

    // A policy built in code is of this version. One read from text starts at 0 and takes the version the text
    // names: the records written before the version was stored name none, and are older than every version.
    private int _policyVersion = CurrentVersion;

    void IJsonOnDeserializing.OnDeserializing() => _policyVersion = 0;

    [JsonPropertyName("policyVersion")]
    public int PolicyVersion { get => _policyVersion; init => _policyVersion = value; }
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
    /// <summary>
    /// A copy writes each file to the drive before the file gets its name. Off unless the user turns it on: a
    /// move and a copy whose contents are verified write each file to the drive whatever this says.
    /// </summary>
    [JsonPropertyName("flushOnClose")]
    public bool FlushOnClose { get; init; }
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
    /// <summary>One absolute drive or UNC folder per line. Empty leaves all routes unchanged.</summary>
    [JsonPropertyName("mountedCloudFolders")]
    public string MountedCloudFolders { get; init; } = "";
    [JsonPropertyName("bandwidthMib")]
    public int BandwidthMib { get; init; }
    [JsonPropertyName("lowLevelRetries")]
    public int LowLevelRetries { get; init; } = 10;
    [JsonPropertyName("highLevelRetries")]
    public int HighLevelRetries { get; init; } = 3;
    [JsonPropertyName("retrySleepMs")]
    public int RetrySleepMs { get; init; } = 1000;

    internal const int MaxMountedCloudFolders = 32;

    // A mount may be offline. Validate only the spelling, using the same path rules as the
    // destination picker. Keep invalid input intact for correction, never silently drop a root.
    internal static string NormalizeMountedCloudFolders(string? text, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(text)) return "";
        var folders = new List<string>();
        using var lines = new StringReader(text);
        int number = 0;
        while (lines.ReadLine() is { } line)
        {
            number++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            string folder;
            try { folder = TransferDestinations.Folder(line); }
            catch (InvalidDataException)
            {
                error = $"Check line {number} in Mounted cloud folders. Enter a full path on a drive or network share.";
                return text;
            }
            if (folders.Contains(folder, PathRules.PathComparer)) continue;
            if (folders.Count >= MaxMountedCloudFolders)
            {
                error = $"Enter at most {MaxMountedCloudFolders} mounted cloud folders.";
                return text;
            }
            folders.Add(folder);
        }
        return string.Join('\n', folders);
    }

    internal TransferPolicy ForStorage()
    {
        var policy = Normalize(out var error);
        if (error is not null) throw new InvalidDataException(error);
        return policy;
    }

    public TransferPolicy Normalize() => Normalize(out _);

    private TransferPolicy Normalize(out string? error) => this with
    {
        PolicyVersion = CurrentVersion,
        MountedCloudFolders = NormalizeMountedCloudFolders(MountedCloudFolders, out error),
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

    /// <summary>
    /// A stored policy, as text, as it applies now: read by <see cref="FromStored"/> and normalised. Text that is
    /// not a policy gives the defaults.
    /// </summary>
    public static TransferPolicy Parse(string? json)
    {
        try { return FromStored(JsonSerializer.Deserialize<TransferPolicy>(json ?? "{}")).Normalize(); }
        catch (JsonException) { return new(); }
    }

    /// <summary>
    /// A policy that was read from stored text, as it applies now. Before version 3 every save wrote the whole
    /// record, so the flush a record of a lower version holds is only the default of its time, which was on: it
    /// is read as off, and the record is then one of this version. A record that names no version is the oldest
    /// kind, written before the version was stored, and is read the same way. A record of this version keeps the
    /// flush it stored. The rule is for stored text only: <see cref="Normalize"/> leaves the flush of a policy
    /// built in code as it was given.
    /// </summary>
    public static TransferPolicy FromStored(TransferPolicy? stored) =>
        stored is null ? new()
        : stored.PolicyVersion < CurrentVersion ? stored with { PolicyVersion = CurrentVersion, FlushOnClose = false }
        : stored;
}

/// <summary>
/// What the transfer options and the Transfers window say in sentences that depend on a number or a name.
/// </summary>
public static class TransferOptionsText
{
    /// <summary>
    /// The line of the Transfer defaults dialog about the unfinished tasks that have options of their own, which
    /// the defaults do not reach: queued, paused and running ones alike. Empty when there is none.
    /// </summary>
    public static string TasksWithOwnOptions(int count) => count switch
    {
        <= 0 => "",
        1 => "1 transfer that is not finished has options of its own and does not follow these defaults.",
        _ => $"{count} transfers that are not finished have options of their own and do not follow these defaults.",
    };

    /// <summary>
    /// What the Transfers window says when the transfer options were asked for while a dialog is open, or waits
    /// to open, in another window: SumaFile shows one dialog at a time, so the options would wait unseen behind
    /// it. That dialog can be a question or one that shows work in progress, and the options do not open on
    /// their own when it closes, so the sentence says to choose the button again.
    /// <paramref name="title"/> is that dialog's title, quoted when it has one;
    /// <paramref name="forOneTask"/> is true for a task's Options and false for Transfer defaults.
    /// </summary>
    public static string WaitsBehindAnotherDialog(string? title, bool forOneTask)
    {
        var open = string.IsNullOrWhiteSpace(title)
            ? "A dialog is open in another SumaFile window."
            : $"A dialog is open in another SumaFile window: \"{title.Trim()}\".";
        return open + " SumaFile shows one dialog at a time: answer it, or wait until it closes, then choose "
            + (forOneTask ? "Options" : "Transfer defaults") + " again.";
    }

    /// <summary>
    /// The file service did not answer a read or a save of the settings in the <paramref name="seconds"/> the
    /// Transfers window gives it. A save that was asked for is still made if the service answers later.
    /// </summary>
    public static string NoAnswer(int seconds, bool saving) => saving
        ? $"SumaFile's file service did not answer within {seconds} seconds. The change is saved if it answers later."
        : $"SumaFile's file service did not answer within {seconds} seconds.";

    /// <summary>The settings could not be read, so the options did not open.</summary>
    public static string NotRead(string reason) =>
        $"The transfer settings could not be read, so the options were not opened: {reason}";

    /// <summary>The options could not be put on screen.</summary>
    public static string NotShown(string reason) =>
        $"The transfer options could not be shown: {reason}";

    /// <summary>The options were shown and applied, and the change could not be stored.</summary>
    public static string NotSaved(string reason) =>
        $"The transfer settings could not be saved: {reason}";
}

public static class TransferPolicyStore
{
    public const string DefaultKey = "transfer.policy";
    private const string OverridesKey = "transfer.overrides.v1";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    // One read-and-write of the defaults at a time: two editors that save at once each see what the other stored.
    private static readonly SemaphoreSlim DefaultsGate = new(1, 1);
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

    /// <summary>
    /// Stores <paramref name="policy"/> as the defaults, every field of it, whatever is stored now, and returns
    /// the defaults as they are then stored. An editor that shows the defaults saves through
    /// <see cref="SaveChangesAsync"/> instead, which writes only what was changed in it. An editor that was put
    /// back to the built-in defaults as a whole saves here: every field it shows is then the user's word, also
    /// one that another window saved since the editor was filled.
    /// </summary>
    public static async Task<TransferPolicy> SaveAsync(ISettingsBackend backend, TransferPolicy policy, CancellationToken ct = default)
    {
        await DefaultsGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var next = AsDefaults(policy);
            await backend.SetSettingAsync(DefaultKey, JsonSerializer.Serialize(next), ct).ConfigureAwait(false);
            return next;
        }
        finally { DefaultsGate.Release(); }
    }

    /// <summary>
    /// Saves what an editor of the defaults changed, and nothing else. <paramref name="seed"/> is the policy the
    /// editor was filled from and <paramref name="edited"/> the policy it describes now. The stored defaults are
    /// read again, the fields in which <paramref name="edited"/> differs from <paramref name="seed"/> are put over
    /// them, and the result is written when it differs from what is stored. A field the editor left alone keeps
    /// what is stored now, so a change saved meanwhile from another window stays; a field the editor changed is
    /// written over whatever is stored. One save runs at a time. Returns the defaults as they are stored now,
    /// which is what the editor goes on from.
    /// </summary>
    public static async Task<TransferPolicy> SaveChangesAsync(ISettingsBackend backend, TransferPolicy seed,
        TransferPolicy edited, CancellationToken ct = default)
    {
        await DefaultsGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var stored = await LoadAsync(backend, ct).ConfigureAwait(false);
            var next = AsDefaults(Overlay(stored, seed, edited));
            if (next != stored)
            {
                await backend.SetSettingAsync(DefaultKey, JsonSerializer.Serialize(next), ct).ConfigureAwait(false);
            }

            return next;
        }
        finally { DefaultsGate.Release(); }
    }

    /// <summary>A policy as the defaults hold it: never "write directly", and within the limits.</summary>
    private static TransferPolicy AsDefaults(TransferPolicy policy) => (policy with { Inplace = false }).ForStorage();

    /// <summary>
    /// <paramref name="stored"/> with every field in which <paramref name="edited"/> differs from
    /// <paramref name="seed"/> taken from <paramref name="edited"/>. The fields are those the record is stored
    /// with, compared and copied by their stored names, so a field added to the record is covered without being
    /// named here.
    /// </summary>
    private static TransferPolicy Overlay(TransferPolicy stored, TransferPolicy seed, TransferPolicy edited)
    {
        var from = JsonSerializer.SerializeToNode(seed)!.AsObject();
        var to = JsonSerializer.SerializeToNode(edited)!.AsObject();
        var result = JsonSerializer.SerializeToNode(stored)!.AsObject();
        // A field that is not written when it has no value (verifyContents) is in one of the two only.
        foreach (var name in from.Select(field => field.Key).Union(to.Select(field => field.Key)).ToArray())
        {
            var value = to[name];
            if (JsonNode.DeepEquals(from[name], value))
            {
                continue;
            }

            result.Remove(name);
            if (to.ContainsKey(name))
            {
                result[name] = value?.DeepClone();
            }
        }

        return result.Deserialize<TransferPolicy>() ?? stored;
    }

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
            // The options of the other tasks are stored text too, and are written back as they are read.
            values = values.Where(pair => pair.Value is not null
                    && (running.Contains(pair.Key) || (pair.Value.Updated <= now && now - pair.Value.Updated < 86400)))
                .OrderByDescending(pair => running.Contains(pair.Key)).ThenByDescending(pair => pair.Value.Updated)
                .Take(31).ToDictionary(pair => pair.Key, pair => pair.Value.Policy is null
                    ? pair.Value
                    : pair.Value with { Policy = TransferPolicy.FromStored(pair.Value.Policy) });
            if (policy is null) values.Remove(operationId);
            else values[operationId] = new Override(policy.ForStorage(), now);
            await backend.SetSettingAsync(OverridesKey, JsonSerializer.Serialize(values), ct).ConfigureAwait(false);
        }
        finally { Gate.Release(); }
    }
}
