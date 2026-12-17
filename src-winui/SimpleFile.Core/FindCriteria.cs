using System.Globalization;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>Visible criteria for a live folder search, including smart folder round trips.</summary>
internal sealed record FindCriteria
{
    public string Name { get; init; } = "*";
    public string Mode { get; init; } = "wildcard";
    public string Kind { get; init; } = "all";
    public string Text { get; init; } = "";
    public bool Regex { get; init; }
    public bool WholeWords { get; init; }
    public bool LineSearch { get; init; }
    public bool CaseSensitive { get; init; }
    public bool Hidden { get; init; }
    public string Exclude { get; init; } = "";
    public string Minimum { get; init; } = "";
    public string Maximum { get; init; } = "";
    public string From { get; init; } = "";
    public string Through { get; init; } = "";
    public double Depth { get; init; } = 1024;
    public double Limit { get; init; } = 10_000;

    internal static FindCriteria Restore(SearchOptions value) => new()
    {
        Name = value.Query,
        Mode = value.Rules?.Mode ?? "wildcard",
        Kind = value.Rules?.Kind ?? "all",
        Text = value.Rules?.Text ?? "",
        Regex = value.Rules?.TextRegex ?? false,
        WholeWords = value.Rules?.WholeWords ?? false,
        LineSearch = value.Rules?.LineSearch ?? false,
        Exclude = value.Rules?.Exclude ?? "",
        CaseSensitive = value.CaseSensitive,
        Hidden = value.IncludeHidden,
        Minimum = value.MinSize?.ToString(CultureInfo.InvariantCulture) ?? "",
        Maximum = value.MaxSize?.ToString(CultureInfo.InvariantCulture) ?? "",
        From = LocalDate(value.DateAfter),
        Through = LocalDate(value.DateBefore),
        Depth = value.MaxDepth ?? 1024,
        Limit = value.MaxResults ?? 10000,
    };

    internal SearchOptions Build(string root)
    {
        if (!double.IsInteger(Depth) || Depth is < 0 or > 1024)
            throw new FormatException("Enter a whole number of levels from 0 to 1,024.");
        if (!double.IsInteger(Limit) || Limit is < 1 or > 50000)
            throw new FormatException("Enter a whole result limit from 1 to 50,000.");
        var minimum = Bytes(Minimum);
        var maximum = Bytes(Maximum);
        if (minimum > maximum) throw new FormatException("Minimum size exceeds maximum size.");
        if (Kind == "folders" && (Text.Length > 0 || minimum != null || maximum != null))
            throw new FormatException("Choose files to search by contents or size.");
        var after = LocalMidnight(From);
        var end = LocalMidnight(Through);
        if (after > end) throw new FormatException("The end date precedes the start date.");
        if (end == DateTime.MaxValue.Date) throw new FormatException("Choose an end date before 9999-12-31.");
        var any = string.IsNullOrWhiteSpace(Name);
        return new SearchOptions
        {
            SearchPath = root, Query = any ? "*" : Name.Trim(), IncludeHidden = Hidden, CaseSensitive = CaseSensitive,
            ContentSearch = Text.Length > 0, MaxDepth = (int)Depth, MaxResults = (int)Limit,
            MinSize = minimum, MaxSize = maximum, DateAfter = Stamp(after),
            DateBefore = Stamp(end?.AddDays(1).AddTicks(-1)),
            Rules = new SearchRules
            {
                Kind = Kind, Mode = any ? "wildcard" : Mode, Text = Text, Exclude = Exclude.Trim(),
                TextRegex = Text.Length > 0 && Regex, WholeWords = Text.Length > 0 && WholeWords,
                LineSearch = Text.Length > 0 && LineSearch,
            },
        };
    }

    private static DateTime? LocalMidnight(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!DateTime.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            || date.Year < 1601) throw new FormatException("Enter a date in YYYY-MM-DD format from 1601 onward.");
        return DateTime.SpecifyKind(date, DateTimeKind.Local);
    }

    private static string? Stamp(DateTime? local) => local?.ToString("O", CultureInfo.InvariantCulture);

    private static string LocalDate(string? text) => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeLocal, out var stamp)
        ? stamp.LocalDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : text ?? "";

    internal static ulong? Bytes(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var value = input.Trim();
        var length = value.Length;
        while (length > 0 && char.IsAsciiLetter(value[length - 1])) length--;
        long factor = value[length..].ToUpperInvariant() switch
        {
            "" or "B" => 1,
            "KB" => 1_000, "MB" => 1_000_000, "GB" => 1_000_000_000, "TB" => 1_000_000_000_000,
            "KIB" => 1L << 10, "MIB" => 1L << 20, "GIB" => 1L << 30, "TIB" => 1L << 40,
            _ => 0,
        };
        if (factor == 0 || !decimal.TryParse(value[..length].Trim(), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var number) || number > (decimal)ulong.MaxValue / factor ||
            number * factor != decimal.Truncate(number * factor))
            throw new FormatException("Enter a size in whole bytes or use a unit such as 500 KB or 2.5 MiB.");
        return (ulong)(number * factor);
    }
}
