namespace SimpleFile.Core;

/// <summary>The settings of the Diagnostics page.</summary>
public static class DiagnosticSettings
{
    /// <summary>How much the file service writes to its log. The file service reads this key itself.</summary>
    public const string LogLevelKey = "diagnostics.logLevel";

    public const string DefaultLogLevel = "warn";

    public static readonly IReadOnlyList<(string Id, string Label)> LogLevelOptions =
    [
        ("warn", "Problems only"),
        ("info", "Problems and what was done"),
        ("debug", "Everything, one line or more per file"),
    ];

    public static string NormalizeLogLevel(string? level)
    {
        var normalized = (level ?? "").Trim().ToLowerInvariant();
        return LogLevelOptions.Any(option => string.Equals(option.Id, normalized, StringComparison.Ordinal))
            ? normalized
            : DefaultLogLevel;
    }
}
