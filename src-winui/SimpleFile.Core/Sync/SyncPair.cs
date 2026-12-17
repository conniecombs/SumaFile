using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFile.Core;

[JsonConverter(typeof(JsonStringEnumConverter<SyncMode>))]
public enum SyncMode { MirrorToRight, MirrorToLeft, TwoWay }

public sealed record SyncPair
{
    public const string SettingKey = "sync.pairs.v1";
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Left { get; init; } = "";
    public string Right { get; init; } = "";
    public SyncMode Mode { get; init; } = SyncMode.TwoWay;
    public string Exclude { get; init; } = "";
    public bool IncludeHidden { get; init; }
    public bool SizeOnly { get; init; }
    public bool CompareContents { get; init; }
    public bool VerifyCopies { get; init; }
    public bool KeepLinks { get; init; }
    public bool Permanent { get; init; }
    public int RetentionDays { get; init; } = 30;
    public int DeleteWarningPercent { get; init; } = 20;
    public DateTimeOffset? LastRun { get; init; }

    // A comparison can be limited to the selected siblings of a pair of pane roots.
    // This restriction is never saved or reused as an unrestricted pair.
    [JsonIgnore] public IReadOnlyList<string>? Selection { get; init; }

    // Preserve the exact 2.x signature for metadata pairs. A hash comparison
    // never infers a deletion from a baseline that only checked timestamps.
    internal string Signature => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new { Left, Right, Mode, Exclude, IncludeHidden, SizeOnly, KeepLinks, Selection })
            + (CompareContents ? "|sha256" : ""))));

    public SyncPair Normalize()
    {
        if (Id == Guid.Empty || !Enum.IsDefined(Mode)) throw new InvalidDataException("Invalid sync pair.");
        if (CompareContents && SizeOnly) throw new InvalidDataException("Choose one comparison method.");
        if (string.IsNullOrWhiteSpace(Name)) throw new InvalidDataException("Name this folder pair.");
        if (RetentionDays is < 1 or > 36500 || DeleteWarningPercent is < 0 or > 100)
            throw new InvalidDataException("Check the retention period and deletion threshold.");
        var left = SyncPaths.Root(Left);
        var right = SyncPaths.Root(Right);
        if (SyncPaths.Under(left, right) || SyncPaths.Under(right, left))
            throw new InvalidDataException("Select two separate folders. Neither can contain the other.");
        if (Selection is { Count: 0 } || Selection?.Any(n => !SyncPaths.ValidPart(n)) == true)
            throw new InvalidDataException("Select items from a single folder before mirroring.");
        return this with { Name = Name.Trim(), Left = left, Right = right, Exclude = Exclude?.Trim() ?? "" };
    }

    public static async Task<IReadOnlyList<SyncPair>> ReadAsync(ISettingsBackend settings, CancellationToken token = default)
    {
        var json = await settings.GetSettingAsync(SettingKey, token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) return [];
        return Parse(json);
    }

    internal static IReadOnlyList<SyncPair> Parse(string json)
    {
        var pairs = JsonSerializer.Deserialize<List<SyncPair>>(json)
            ?? throw new InvalidDataException("Saved folder pairs must be a list.");
        if (pairs.Any(p => p is null || p.Id == Guid.Empty) || pairs.Select(p => p.Id).Distinct().Count() != pairs.Count)
            throw new InvalidDataException("Saved sync pairs have invalid or duplicate identifiers.");
        return pairs;
    }

    // Re-read while holding the cross-window lease. A completed run must not
    // recreate a removed pair or undo edits made in another SumaFile window.
    internal static async Task MarkRanAsync(ISettingsBackend settings, SyncPair pair, CancellationToken token)
    {
        using var lease = await SettingsWriteLease.AcquireAsync(SettingKey, token).ConfigureAwait(false);
        var pairs = (await ReadAsync(settings, token).ConfigureAwait(false)).ToList();
        var index = pairs.FindIndex(item => item.Id == pair.Id);
        if (index < 0 || pairs[index].Signature != pair.Signature) return;
        pairs[index] = pairs[index] with { LastRun = DateTimeOffset.UtcNow };
        await settings.SetSettingAsync(SettingKey, JsonSerializer.Serialize(pairs), token).ConfigureAwait(false);
    }

    public static async Task SaveAsync(ISettingsBackend settings, SyncPair pair, bool remove = false, CancellationToken token = default)
    {
        if (pair.Selection is not null) throw new InvalidDataException("A selection mirror cannot be saved as a whole-folder pair.");
        using var lease = await SettingsWriteLease.AcquireAsync(SettingKey, token).ConfigureAwait(false);
        var pairs = (await ReadAsync(settings, token).ConfigureAwait(false)).ToList();
        var index = pairs.FindIndex(i => i.Id == pair.Id);
        if (remove) pairs.RemoveAll(p => p.Id == pair.Id);
        else if (index < 0) pairs.Add(pair.Normalize());
        else
        {
            var normalized = pair.Normalize();
            pairs[index] = pairs[index].Signature == normalized.Signature ? normalized : normalized with { LastRun = null };
        }
        await settings.SetSettingAsync(SettingKey, JsonSerializer.Serialize(pairs), token).ConfigureAwait(false);
    }
}

public enum SyncEntryKind { Missing, File, Directory, FileLink, DirectoryLink }
public enum SyncAction
{
    Matched, CopyRight, CopyLeft, DeleteRight, DeleteLeft, Conflict, SameSize, KeepBoth, Skip, Blocked
}

public readonly record struct SyncStamp(SyncEntryKind Kind, long Size, long Modified, long Created, string? Target = null)
{
    // Only populated for classification and history writes. It is separate
    // from the filesystem observations used to revalidate a review row.
    internal string? Sha256 { get; init; }
    public bool Present => Kind != SyncEntryKind.Missing;
    public bool Directory => Kind == SyncEntryKind.Directory;
    public bool Link => Kind is SyncEntryKind.FileLink or SyncEntryKind.DirectoryLink;

    internal bool Equivalent(SyncStamp other, bool sizeOnly)
    {
        if (Kind != other.Kind) return false;
        if (Link) return Target == other.Target;
        if (Kind == SyncEntryKind.File && (Sha256 is not null || other.Sha256 is not null))
            return Size == other.Size && Sha256 == other.Sha256;
        return !Present || Directory || (Size == other.Size &&
            (sizeOnly || Math.Abs(Modified - other.Modified) <= TimeSpan.TicksPerSecond * 2));
    }

    public string Describe() => Kind switch
    {
        SyncEntryKind.Missing => "Missing",
        SyncEntryKind.Directory => "Folder",
        SyncEntryKind.File => $"{EntryPresentation.FormatFileSize((ulong)Size)} · {new DateTime(Modified, DateTimeKind.Utc).ToLocalTime():g}",
        _ => $"Link to {Target}",
    };
}

public sealed record SyncRow(long Id, string Path, SyncStamp Left, SyncStamp Right, SyncAction Original,
    SyncAction Action, string? Note)
{
    public long ParentDecision { get; init; }
    // Review-only stamps. These are never compared between drives or
    // used as the pair's baseline for deciding what to copy next time.
    internal long LeftChange { get; init; }
    internal long RightChange { get; init; }
    public string? LeftHash { get; init; }
    public string? RightHash { get; init; }
    public bool Held { get; init; }
    public bool CanReview => Action != SyncAction.Blocked && ParentDecision == 0 && !Held;
    public bool Replace => Action switch
    {
        SyncAction.CopyLeft => Left.Present,
        SyncAction.CopyRight => Right.Present,
        _ => false,
    };
    public string Label => ActionText(Action, Replace);
    internal static string ActionText(SyncAction action, bool replace) => action switch
    {
        SyncAction.CopyRight => replace ? "Replace right" : "Copy →",
        SyncAction.CopyLeft => replace ? "Replace left" : "← Copy",
        SyncAction.DeleteRight => "Delete right",
        SyncAction.DeleteLeft => "Delete left",
        SyncAction.SameSize => "Assumed match",
        SyncAction.KeepBoth => "Keep both",
        SyncAction.Blocked => "Protected",
        SyncAction.Skip => "Skipped",
        _ => action.ToString(),
    };
    public string Details => Note ?? $"Left   {Left.Describe()}     ·     Right   {Right.Describe()}"
        + (LeftHash is not null && RightHash is not null && LeftHash != RightHash ? "  ·  Different contents" : "");
}

internal static class SyncRules
{
    // A previous replacement crossed its first filesystem boundary but did not
    // record both final observations. Never propagate the gap as a deletion.
    internal static SyncAction Interrupted(SyncPair pair, SyncStamp left, SyncStamp right)
    {
        if (!left.Present && !right.Present || left.Directory && right.Directory) return SyncAction.Matched;
        if (pair.Mode == SyncMode.MirrorToRight) return left.Present ? SyncAction.CopyRight : SyncAction.Blocked;
        if (pair.Mode == SyncMode.MirrorToLeft) return right.Present ? SyncAction.CopyLeft : SyncAction.Blocked;
        if (!left.Present) return SyncAction.CopyLeft;
        if (!right.Present) return SyncAction.CopyRight;
        return SyncAction.Conflict;
    }

    internal static SyncAction Decide(SyncPair pair, SyncStamp left, SyncStamp right,
        SyncStamp beforeLeft = default, SyncStamp beforeRight = default)
    {
        if (!left.Present && !right.Present) return SyncAction.Matched;
        if (pair.CompareContents && (left.Kind == SyncEntryKind.File && left.Sha256 is null
            || right.Kind == SyncEntryKind.File && right.Sha256 is null)) return SyncAction.Blocked;
        if (pair.CompareContents && left.Kind == SyncEntryKind.File && left.Equivalent(right, false))
            return SyncAction.Matched;
        var known = beforeLeft.Present && beforeRight.Present;
        var leftChanged = !left.Equivalent(beforeLeft, pair.SizeOnly);
        var rightChanged = !right.Equivalent(beforeRight, pair.SizeOnly);
        if (!known && left.Present && right.Present)
        {
            if (left.Equivalent(right, pair.SizeOnly)) return SyncAction.Matched;
            if (!pair.CompareContents && left.Kind == SyncEntryKind.File && right.Kind == SyncEntryKind.File && left.Size == right.Size)
                return SyncAction.SameSize;
        }
        if (pair.Mode != SyncMode.TwoWay)
        {
            if (known && !leftChanged && !rightChanged) return SyncAction.Matched;
            return pair.Mode == SyncMode.MirrorToRight
                ? left.Present ? SyncAction.CopyRight : SyncAction.DeleteRight
                : right.Present ? SyncAction.CopyLeft : SyncAction.DeleteLeft;
        }

        if (!left.Present) return known && !rightChanged ? SyncAction.DeleteRight : SyncAction.CopyLeft;
        if (!right.Present) return known && !leftChanged ? SyncAction.DeleteLeft : SyncAction.CopyRight;
        if (!known) return SyncAction.Conflict;
        if (!leftChanged && !rightChanged) return SyncAction.Matched;
        if (leftChanged && !rightChanged) return SyncAction.CopyRight;
        if (!leftChanged) return SyncAction.CopyLeft;
        return left.Equivalent(right, pair.SizeOnly) && beforeLeft.Kind == left.Kind && beforeRight.Kind == right.Kind
            ? SyncAction.Matched : SyncAction.Conflict;
    }
}
