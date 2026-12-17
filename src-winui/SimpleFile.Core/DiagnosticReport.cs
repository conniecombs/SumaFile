using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SimpleFile.Core;

/// <summary>One plugin as the report names it.</summary>
public sealed record DiagnosticPlugin(string Id, string Version, string State);

/// <summary>One log, by its file name, with what it holds.</summary>
public sealed record DiagnosticLog(string Name, string Text);

/// <summary>Everything a diagnostic report is written from. The app gathers it; nothing here reads a file.</summary>
public sealed record DiagnosticReportInput
{
    public DateTimeOffset When { get; init; }
    public string AppVersion { get; init; } = "";
    public string OperatingSystem { get; init; } = "";
    public string Runtime { get; init; } = "";
    public string Culture { get; init; } = "";
    public bool StartedWithoutPlugins { get; init; }

    /// <summary>The user's profile folder and name, which are taken out of everything the report quotes.</summary>
    public string UserProfile { get; init; } = "";
    public string UserName { get; init; } = "";

    public IReadOnlyList<DiagnosticPlugin> Plugins { get; init; } = [];

    /// <summary>Stored settings by key. Only the keys SumaFile exports are written; see <see cref="DiagnosticReport"/>.</summary>
    public IReadOnlyDictionary<string, string?> Settings { get; init; } = new Dictionary<string, string?>();

    public IReadOnlyList<DiagnosticLog> Logs { get; init; } = [];
}

/// <summary>
/// The text a user saves from Settings, Diagnostics and sends along with a problem: which SumaFile ran on what,
/// how it is set, which plugins it has, and the end of its logs.
/// <para>
/// It is meant to be sent to someone else, so it leaves out what says where the user keeps things: a setting that
/// holds a folder or a list of folders is only said to be set, a plugin's settings are not written at all, and the
/// user's profile folder and name are taken out of the log lines.
/// </para>
/// </summary>
public static class DiagnosticReport
{
    /// <summary>How many lines of each log are taken, from its end.</summary>
    public const int LogLines = 200;

    /// <summary>The longest log line that is written whole.</summary>
    public const int LogLineLength = 500;

    /// <summary>Settings whose values name folders or programs of the user's: said to be set, never shown.</summary>
    private static readonly HashSet<string> NotShown = new(StringComparer.Ordinal)
    {
        "customPath",
        "thumbnailCachePath",
        "places.bookmarks",
        FolderViewSettingsDocument.SettingsKey,
        OpenWithPreferences.SettingsKey,
        DuplicateCheckerOptions.SettingKey,
        SyncPair.SettingKey,
        Workflow.SettingKey,
        RenamePreset.SettingKey,
        SelectionPresets.SettingKey,
        FolderFilterPresets.SettingKey,
        DisplayRules.SettingsKey,
        MouseBindings.SettingsKey,
        KeyboardShortcutMap.SettingsKey,
        CommandSurfaceLayout.SettingsKey,
        HomePreferences.Setting,
    };

    public static string Build(DiagnosticReportInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var text = new StringBuilder();
        text.AppendLine("SumaFile diagnostic report");
        text.AppendLine(CultureInfo.InvariantCulture, $"Written: {input.When.ToUniversalTime():yyyy-MM-dd HH:mm} UTC");
        text.AppendLine(CultureInfo.InvariantCulture, $"SumaFile {Or(input.AppVersion, "(version unknown)")}");
        text.AppendLine(CultureInfo.InvariantCulture, $"Windows: {Or(input.OperatingSystem, "(unknown)")}");
        text.AppendLine(CultureInfo.InvariantCulture, $"Runtime: {Or(input.Runtime, "(unknown)")}");
        text.AppendLine(CultureInfo.InvariantCulture, $"Language and region: {Or(input.Culture, "(unknown)")}");
        text.AppendLine();

        if (input.StartedWithoutPlugins)
        {
            text.AppendLine("Plugins: SumaFile was started without plugins");
        }
        else if (input.Plugins.Count == 0)
        {
            text.AppendLine("Plugins: none");
        }
        else
        {
            text.AppendLine("Plugins:");
            foreach (var plugin in input.Plugins.OrderBy(plugin => plugin.Id, StringComparer.Ordinal))
            {
                var pluginLine = $"{plugin.Id} {plugin.Version}: {plugin.State}";
                text.AppendLine("  " + OneLine(Redact(pluginLine, input), LogLineLength));
            }
        }

        text.AppendLine();
        var settings = SettingsArchive.Keys
            .Where(key => input.Settings.TryGetValue(key, out var value) && value is not null)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();
        if (settings.Count == 0)
        {
            text.AppendLine("Settings: none are set");
        }
        else
        {
            text.AppendLine("Settings:");
            foreach (var key in settings)
            {
                var value = input.Settings[key] ?? "";
                if (key == TransferPolicyStore.DefaultKey) value = WithoutMountPaths(value);
                var shown = NotShown.Contains(key)
                    ? value.Length == 0 ? "(not set)" : "(set, not shown)"
                    : OneLine(Redact(value, input), 2000);
                text.AppendLine(CultureInfo.InvariantCulture, $"  {key} = {shown}");
            }
        }

        foreach (var log in input.Logs)
        {
            text.AppendLine();
            var lines = (log.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length == 0)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"{log.Name}: empty");
                continue;
            }

            text.AppendLine(lines.Length > LogLines
                ? string.Create(CultureInfo.InvariantCulture, $"{log.Name}, last {LogLines} lines of {lines.Length}:")
                : string.Create(CultureInfo.InvariantCulture, $"{log.Name}:"));
            foreach (var line in lines.Skip(Math.Max(0, lines.Length - LogLines)))
            {
                text.AppendLine("  " + OneLine(Redact(line, input), LogLineLength));
            }
        }

        return text.ToString();
    }

    // Preserve useful transfer options without sending private server or folder names.
    private static string WithoutMountPaths(string value)
    {
        try
        {
            if (JsonNode.Parse(value, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) is JsonObject policy)
            {
                policy.Remove("mountedCloudFolders");
                return policy.ToJsonString();
            }
        }
        catch (Exception error) when (error is JsonException or ArgumentException) { }
        return "(set, not shown)";
    }

    private static readonly Regex SensitiveField = new(
        """\b(?:authorization|proxy-authorization|password|passwd|pwd|token|access[_-]?token|refresh[_-]?token|api[_-]?key|secret|cookie|set-cookie|signature|sig)["']?\s*[:=]""",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Login = new(
        @"\b((?:s?ftp|ftps|https?)://)[^\s/?#]+@",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string Or(string? value, string otherwise) => string.IsNullOrWhiteSpace(value) ? otherwise : value.Trim();

    private static string OneLine(string value, int length)
    {
        var line = value.Replace('\r', ' ').Replace('\n', ' ');
        return line.Length <= length ? line : line[..(length - 1)] + "…";
    }

    /// <summary>
    /// <paramref name="text"/> with the user's profile folder written as <c>%USERPROFILE%</c> and the user's name
    /// taken out wherever it stands as a whole word or as a folder under a <c>Users</c> folder.
    /// </summary>
    private static string Redact(string text, DiagnosticReportInput input)
    {
        // Be conservative with headers and query parameters. A value may
        // contain whitespace, quotes or more than one assignment.
        if (SensitiveField.IsMatch(text)) return "[sensitive line omitted]";
        text = Login.Replace(text, "$1<account>@");
        var profile = input.UserProfile?.Trim().TrimEnd('\\', '/') ?? "";
        if (profile.Length > 3)
        {
            text = text.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        }

        var name = input.UserName?.Trim() ?? "";
        if (name.Length == 0)
        {
            return text;
        }

        var escaped = Regex.Escape(name);
        // A folder of that name under any Users folder, on any drive.
        text = Regex.Replace(
            text,
            $@"([\\/]Users[\\/]){escaped}(?=$|[\\/\s\]""'])",
            "$1<user>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
        // The name by itself, as a whole word. A name of one or two letters is left: it is in too many words.
        return name.Length < 3
            ? text
            : Regex.Replace(
                text,
                $@"(?<![\p{{L}}\p{{N}}_]){escaped}(?![\p{{L}}\p{{N}}_])",
                "<user>",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(1));
    }
}
