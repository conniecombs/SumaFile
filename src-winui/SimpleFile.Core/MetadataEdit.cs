using System.Globalization;

namespace SimpleFile.Core;

internal enum DateAction { Keep, Set, Shift, Now, Other }

internal readonly record struct DateRule(DateAction Action, long Value = 0)
{
    public static DateRule Parse(DateAction action, string text, TimeZoneInfo? zone = null)
    {
        text = text.Trim();
        if (action == DateAction.Set)
        {
            if (!DateTime.TryParseExact(text, ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                throw new FormatException("Enter a local date as yyyy-MM-dd HH:mm:ss.");
            zone ??= TimeZoneInfo.Local;
            if (zone.IsInvalidTime(date) || zone.IsAmbiguousTime(date))
                throw new FormatException("That local time is skipped or repeated during a clock change. Choose a different time.");
            return new(action, TimeZoneInfo.ConvertTimeToUtc(date, zone).Ticks);
        }
        if (action == DateAction.Shift)
        {
            var sign = text.StartsWith('-') ? -1 : 1;
            if (text.StartsWith('+') || text.StartsWith('-')) text = text[1..];
            if (text.StartsWith('-') || !text.Contains(':') ||
                !TimeSpan.TryParseExact(text, [@"h\:mm", @"hh\:mm", @"h\:mm\:ss", @"hh\:mm\:ss", @"d\.hh\:mm\:ss",
                    @"dd\.hh\:mm\:ss", @"ddd\.hh\:mm\:ss", @"dddd\.hh\:mm\:ss", @"ddddd\.hh\:mm\:ss"],
                    CultureInfo.InvariantCulture, out var shift))
                throw new FormatException("Enter a shift such as +02:00, -00:15:30 or +1.00:00:00.");
            return new(action, sign * shift.Ticks);
        }
        return new(action);
    }

    public DateTime Apply(DateTime current, DateTime other, DateTime now)
    {
        try
        {
            var stamp = Action switch
            {
                DateAction.Keep => current,
                DateAction.Set => new DateTime(Value, DateTimeKind.Utc),
                DateAction.Shift => current.AddTicks(Value),
                DateAction.Now => now,
                DateAction.Other => other,
                _ => throw new ArgumentOutOfRangeException(nameof(Action)),
            };
            if (stamp == current || stamp.ToFileTimeUtc() > 0) return stamp;
        }
        catch (ArgumentOutOfRangeException) { }
        throw new FormatException("The resulting date is outside the Windows file time range.");
    }
}

internal sealed record MetadataValues(DateTime CreatedUtc, DateTime ModifiedUtc, FileAttributes Flags)
{
    public const FileAttributes Editable = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.Archive;

    public string Attributes => Flags == 0 ? "None" : Flags.ToString().Replace("ReadOnly", "Read-only");
}

internal sealed record MetadataEdit(DateRule Created = default, DateRule Modified = default,
    bool? ReadOnly = null, bool? Hidden = null, bool? Archive = null)
{
    public MetadataValues Project(MetadataValues input, DateTime now)
    {
        var flags = input.Flags;
        Update(FileAttributes.ReadOnly, ReadOnly);
        Update(FileAttributes.Hidden, Hidden);
        Update(FileAttributes.Archive, Archive);
        return new(Created.Apply(input.CreatedUtc, input.ModifiedUtc, now),
            Modified.Apply(input.ModifiedUtc, input.CreatedUtc, now), flags);

        void Update(FileAttributes bit, bool? enabled)
        {
            if (enabled is true) flags |= bit;
            if (enabled is false) flags &= ~bit;
        }
    }
}

internal sealed record MetadataSource(string Path, MetadataValues Before, string Revision, bool Folder)
{
    public static MetadataSource[] ReadSelection(IEnumerable<string> paths, CancellationToken token,
        IProgress<string>? progress = null)
    {
        var parents = new HashSet<string>(StringComparer.Ordinal);
        var revisions = new HashSet<string>(StringComparer.Ordinal);
        var sources = new List<MetadataSource>();
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (!System.IO.Path.IsPathFullyQualified(path) || ArchivePaths.IsInsideArchivePath(path)
                || PathRules.IsRecycleBinPath(path) || System.IO.Path.GetDirectoryName(path) is not { } parent
                || path.AsSpan(System.IO.Path.GetPathRoot(path)!.Length).Contains(':'))
                throw new IOException($"Select ordinary files or folders. {path}");
            if (parents.Add(parent)) SyncPaths.VerifyRoot(parent);
            var item = FileRevision.ReadMetadata(path);
            if (!revisions.Add(item.Revision))
                throw new IOException($"The same item was selected more than once. {path}");
            sources.Add(item);
            if (sources.Count % 256 == 0) progress?.Report($"Read {sources.Count:N0} items");
        }
        return sources.ToArray();
    }

    public MetadataChange Project(MetadataEdit edit, DateTime now) => new(this, edit.Project(Before, now));
}

internal sealed record MetadataChange(MetadataSource Source, MetadataValues After)
{
    public bool Changes => Source.Before != After;
}
