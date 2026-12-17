using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SimpleFile.Core;

/// <summary>One value of a settings file that was not taken, and why.</summary>
public sealed record SettingsSkipped(string Key, string Reason);

/// <summary>What reading a settings file gave.</summary>
public sealed class SettingsArchiveRead
{
    /// <summary>Why the whole file was refused, or null when it was read.</summary>
    public string? Error { get; init; }

    /// <summary>The values that can be applied, by key.</summary>
    public IReadOnlyDictionary<string, string> Accepted { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The values of known keys that were not taken.</summary>
    public IReadOnlyList<SettingsSkipped> Skipped { get; init; } = [];

    /// <summary>How many keys the file held that are not settings SumaFile exports.</summary>
    public int Unknown { get; init; }
}

/// <summary>What an import did.</summary>
public sealed record SettingsImportResult(string? Error, int Applied, IReadOnlyList<SettingsSkipped> Skipped, int Unknown)
{
    /// <summary>One or two sentences for the user.</summary>
    public string Summary()
    {
        if (Error is not null)
        {
            return Error;
        }

        var text = Applied == 1 ? "1 setting was imported." : $"{Applied} settings were imported.";
        if (Skipped.Count > 0)
        {
            text += Skipped.Count == 1
                ? $" 1 was skipped because its value could not be used: {Skipped[0].Key}."
                : $" {Skipped.Count} were skipped because their values could not be used: "
                    + string.Join(", ", Skipped.Take(5).Select(skipped => skipped.Key))
                    + (Skipped.Count > 5 ? ", and others." : ".");
        }

        if (Unknown > 0)
        {
            text += Unknown == 1
                ? " 1 entry is not a SumaFile setting and was ignored."
                : $" {Unknown} entries are not SumaFile settings and were ignored.";
        }

        return text;
    }
}

/// <summary>
/// All of SumaFile's own settings as one file: writing it, reading it back, and applying it.
/// <para>
/// Only the keys listed here are ever written or taken. A plugin's settings are not among them: a plugin keeps its
/// own, and they can hold account details. Neither is what belongs to one session (the last folder, the recent
/// folders, the open tabs) or what the transfer engine measured on this PC.
/// </para>
/// <para>
/// A file is whatever the user picked, so every value is checked for its kind before it is taken, and a value that
/// fails is skipped and named. The readers of the settings store fall back to a default for a value they cannot
/// use, so a value that passes here and is still odd does no more than a hand-edited store could.
/// </para>
/// </summary>
public static partial class SettingsArchive
{
    public const string Format = "sumafile-settings";

    /// <summary>The version this build writes, and the highest it reads.</summary>
    public const int Version = 1;

    /// <summary>The longest file that is read, in characters.</summary>
    public const int MaxLength = 4 * 1024 * 1024;

    /// <summary>The longest single value that is taken, in characters.</summary>
    public const int MaxValueLength = 1024 * 1024;

    /// <summary>Where the settings from before the last import are kept, as a settings file.</summary>
    public const string BackupKey = "settings.backup.beforeImport";

    /// <summary>
    /// Set to "1" while an import writes its settings, and to nothing when it has ended or has put back what it
    /// wrote. Still "1" at the next import, the settings are a mix an import left: the copy under
    /// <see cref="BackupKey"/> is then the last whole state, and is kept.
    /// </summary>
    public const string UnfinishedKey = "settings.import.unfinished";

    private const int MaxTextLength = 32_768;

    private sealed record Definition(string Key, Func<string, string?> Problem);

    private static Definition Bool(string key) =>
        new(key, value => value is "true" or "false" ? null : "is neither true nor false");

    private static Definition Number(string key, double minimum, double maximum) =>
        new(key, value =>
            // As the store reads it, and without the spaces that reading would let pass.
            value.Length > 0
            && !char.IsWhiteSpace(value[0])
            && !char.IsWhiteSpace(value[^1])
            && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number)
            && number >= minimum
            && number <= maximum
                ? null
                : $"is not a number from {minimum.ToString(CultureInfo.InvariantCulture)} to {maximum.ToString(CultureInfo.InvariantCulture)}");

    /// <summary>
    /// A whole number, written as its digits and nothing else. The settings that hold one are read as one, by the
    /// app and by the file service: "50.0", "5e1" or " 50" is a number, and is read as the default by one reader
    /// or the other.
    /// </summary>
    private static Definition Integer(string key, ulong minimum, ulong maximum) =>
        new(key, value =>
            value.Length is > 0 and <= 20
            && value.All(char.IsAsciiDigit)
            && ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && number >= minimum
            && number <= maximum
                ? null
                : $"is not a whole number from {minimum.ToString(CultureInfo.InvariantCulture)} to {maximum.ToString(CultureInfo.InvariantCulture)}");

    private static Definition OneOf(string key, Func<string?, string> normalize) =>
        new(key, value => string.Equals(normalize(value), value, StringComparison.Ordinal) ? null : "is not one of the choices");

    private static Definition Text(string key) =>
        new(key, value => value.Length > MaxTextLength
            ? "is too long"
            : value.Any(char.IsControl) ? "holds a character that cannot be shown" : null);

    private static Definition Json(string key, JsonValueKind kind) =>
        new(key, value =>
        {
            try
            {
                using var document = JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = 32 });
                return document.RootElement.ValueKind == kind ? null : "does not have the shape this setting has";
            }
            catch (JsonException)
            {
                return "is not readable";
            }
        });

    private static readonly Definition[] Definitions =
    [
        // Appearance.
        OneOf("theme", UiSettings.NormalizeTheme),
        OneOf("defaultView", UiSettings.NormalizeDefaultView),
        Integer("defaultIconSize", UiSettings.IconSizeMin, UiSettings.IconSizeMax),
        OneOf("columnPreset", UiSettings.NormalizeColumnPreset),
        OneOf("columnPreset.secondary", UiSettings.NormalizeColumnPreset),
        Json("visibleColumns", JsonValueKind.Object),
        Json("lazyColumnModes", JsonValueKind.Object),
        Json(DisplayRules.SettingsKey, JsonValueKind.Object),
        Json("columnWidths", JsonValueKind.Object),
        OneOf(UiSettings.SizeFormatKey, UiSettings.NormalizeSizeFormat),
        OneOf(UiSettings.DateFormatKey, UiSettings.NormalizeDateFormat),

        // Navigation.
        OneOf("startLocation", UiSettings.NormalizeStartLocation),
        Text("customPath"),
        Bool("openInNewTab"),
        Json(MouseBindings.SettingsKey, JsonValueKind.Object),
        Bool("sidebar.showQuickAccess"),
        Bool("sidebar.showFolders"),
        Bool("sidebar.showBookmarks"),
        Bool("sidebar.showRecent"),
        Bool("sidebar.showSmartFolders"),
        Bool("sidebar.showTags"),
        Bool("sidebar.visible"),
        Json("places.bookmarks", JsonValueKind.Array),

        // Behavior.
        Bool("showHidden"),
        Bool("confirmDelete"),
        Bool("keepFoldersOnTop"),
        Bool("showFolderSizes"),
        Bool("preview.renderHtml"),
        Bool("preview.videoPlayback"),
        Bool("preview.autoCollapse"),
        Bool(UiSettings.SingleClickOpenKey),
        Bool(UiSettings.NaturalSortKey),
        Json(FolderViewSettingsDocument.SettingsKey, JsonValueKind.Object),

        // Storage and cache.
        new(SessionCachePolicy.Setting, value => SessionCachePolicy.Normalize(value) == value
            ? null : "is not a session cache budget"),
        Integer("thumbnailCacheMaxMb", 0, uint.MaxValue),
        Text("thumbnailCachePath"),
        Bool("videoThumbnailsUseGpu"),
        Bool("readOnlineOnlyFiles"),

        // Shortcuts and the toolbar.
        Checked(KeyboardShortcutMap.SettingsKey, "contains an invalid keyboard shortcut",
            value => _ = KeyboardShortcutExportDocument.FromJson(value)),
        Json(CommandSurfaceLayout.SettingsKey, JsonValueKind.Object),
        Json(HomePreferences.Setting, JsonValueKind.Object),
        Checked(FolderFilterPresets.SettingKey, "contains an invalid folder filter",
            value => _ = FolderFilterPresets.Parse(value)),
        Checked(Workflow.SettingKey, "contains an invalid workflow", CheckWorkflows),
        new(SelectionPresets.SettingKey, value =>
        {
            try { _ = SelectionPresets.Parse(value); return null; }
            catch (InvalidDataException) { return "contains an invalid selection rule"; }
        }),
        new(RenamePreset.SettingKey, value =>
        {
            try { _ = RenamePreset.Parse(value); return null; }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            { return "contains an invalid rename preset"; }
        }),

        // Transfers.
        Checked(TransferPolicyStore.DefaultKey, "contains an invalid transfer policy", value =>
        {
            var policy = JsonSerializer.Deserialize<TransferPolicy>(value) ?? throw new InvalidDataException();
            // Imported JSON is stored verbatim. The editor removes pasted quotes before saving.
            if (policy.MountedCloudFolders is null || policy.MountedCloudFolders.Contains('"'))
                throw new InvalidDataException();
            _ = policy.ForStorage();
        }),
        Checked(SyncPair.SettingKey, "contains an invalid folder pair", CheckPairs),

        // Tools.
        Json(DuplicateCheckerOptions.SettingKey, JsonValueKind.Object),
        Json(OpenWithPreferences.SettingsKey, JsonValueKind.Object),

        // How the window is laid out.
        Bool("progressQueue.visible"),
        Bool("previewVisible"),
        Bool("preview.pinned"),
        Number("preview.width", 0, 100_000),
        Number("sidebar.width", 0, 100_000),
        Number("dualPane.primaryPercent", 0, 100),
        Number("dualPane.primaryWidth", 0, 100_000),
        Bool("sidebar.quickAccessCollapsed"),
        Bool("sidebar.myPcCollapsed"),
        Bool("sidebar.tagsCollapsed"),
        Json("sidebar.pluginSectionsCollapsed", JsonValueKind.Array),
        Number("pluginPanel.bottomHeight", 0, UiSettings.PluginPanelMaxStoredSize),
        Number("pluginPanel.rightWidth", 0, UiSettings.PluginPanelMaxStoredSize),

        // Diagnostics.
        OneOf(DiagnosticSettings.LogLevelKey, DiagnosticSettings.NormalizeLogLevel),
    ];

    private static readonly Dictionary<string, Definition> ByKey =
        Definitions.ToDictionary(definition => definition.Key, StringComparer.Ordinal);

    /// <summary>Every key that is exported and can be imported.</summary>
    public static IReadOnlyList<string> Keys { get; } = Definitions.Select(definition => definition.Key).ToList();

    /// <summary>
    /// Keys the app stores that are left out on purpose: what belongs to one session, and what was measured here.
    /// Everything under <c>plugin.</c> is left out as well, whatever its name.
    /// </summary>
    public static IReadOnlyList<string> LeftOut { get; } =
    [
        "lastPath",
        "places.recents",
        DestinationLists.SettingKey, // Destination paths and file IDs belong to this machine.
        CollectionStore.SettingKey, // File lists are personal data. Share only the chosen collection via its own export.
        "workspace-layout",
        "transfer.learning.v1",
        "transfer.overrides.v1",
    ];

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        // The values are JSON and paths themselves: escaped once more than needed, the file is unreadable.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// The file for <paramref name="values"/>. A key that is not exported, and a key without a value, is left out.
    /// </summary>
    public static string Write(IReadOnlyDictionary<string, string?> values, string appVersion, DateTimeOffset when)
        => WriteValues(values, appVersion, when, null);

    private static string WriteValues(IReadOnlyDictionary<string, string?> values, string appVersion,
        DateTimeOffset when, string[]? undoKeys, IReadOnlyDictionary<string, string>? appliedHashes = null)
    {
        ArgumentNullException.ThrowIfNull(values);
        var settings = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in Keys)
        {
            if (values.TryGetValue(key, out var value) && value is not null)
            {
                settings[key] = value;
            }
        }

        var document = new Dictionary<string, object>
        {
            ["format"] = Format,
            ["version"] = Version,
            ["app"] = appVersion ?? "",
            ["exported"] = when.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["settings"] = settings,
        };
        if (undoKeys is not null) document["undoKeys"] = undoKeys;
        if (appliedHashes is not null) document["appliedHashes"] = appliedHashes;
        return JsonSerializer.Serialize(document, WriteOptions);
    }

    /// <summary>Reads a settings file. Never throws: a file that cannot be used is refused with a reason.</summary>
    public static SettingsArchiveRead Read(string? json)
    {
        try { return ReadDocument(json); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException)
        {
            // JsonDocument may not decode a malformed Unicode escape until the property is actually read.
            return Refused("The file contains damaged text. Save it as valid JSON and try again.");
        }
    }

    private static SettingsArchiveRead ReadDocument(string? json)
    {
        if (json is { Length: > MaxLength })
        {
            return Refused("The file is too large to be a SumaFile settings file.");
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return Refused("The file is empty.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (JsonException)
        {
            return Refused("The file is not a SumaFile settings file, or it is damaged.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("format", out var format)
                || format.ValueKind != JsonValueKind.String
                || !string.Equals(format.GetString(), Format, StringComparison.Ordinal))
            {
                return Refused("The file is not a SumaFile settings file.");
            }

            if (!root.TryGetProperty("version", out var versionElement)
                || versionElement.ValueKind != JsonValueKind.Number
                || !versionElement.TryGetInt32(out var version)
                || version < 1)
            {
                return Refused("The settings file does not say which version it is.");
            }

            if (version > Version)
            {
                return Refused("The settings file was made by a newer SumaFile. Update SumaFile, then import it again.");
            }

            if (!root.TryGetProperty("settings", out var settings) || settings.ValueKind != JsonValueKind.Object)
            {
                return Refused("The settings file holds no settings.");
            }

            var accepted = new Dictionary<string, string>(StringComparer.Ordinal);
            var skipped = new List<SettingsSkipped>();
            var unknown = 0;
            foreach (var property in settings.EnumerateObject())
            {
                if (!ByKey.TryGetValue(property.Name, out var definition))
                {
                    unknown++;
                    continue;
                }

                // The last of two entries with one key is the one that counts, as a JSON reader has it.
                accepted.Remove(definition.Key);
                skipped.RemoveAll(entry => string.Equals(entry.Key, definition.Key, StringComparison.Ordinal));
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    skipped.Add(new SettingsSkipped(definition.Key, "is not text"));
                    continue;
                }

                var value = property.Value.GetString() ?? "";
                var problem = value.Length > MaxValueLength ? "is too long" : definition.Problem(value);
                if (problem is not null)
                {
                    skipped.Add(new SettingsSkipped(definition.Key, problem));
                    continue;
                }

                accepted[definition.Key] = value;
            }

            return new SettingsArchiveRead { Accepted = accepted, Skipped = skipped, Unknown = unknown };
        }
    }

    private static SettingsArchiveRead Refused(string why) => new() { Error = why };

    /// <summary>The settings file for what <paramref name="backend"/> holds now.</summary>
    public static async Task<string> ExportAsync(
        ISettingsBackend backend,
        string appVersion,
        DateTimeOffset when,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        var values = await backend.GetSettingsAsync(Keys, ct).ConfigureAwait(false);
        return Write(values, appVersion, when);
    }

    /// <summary>
    /// Applies a settings file. The settings as they are go to <see cref="BackupKey"/> first, so that
    /// <see cref="UndoImportAsync"/> can put them back; a file that is refused, or that holds nothing usable,
    /// changes nothing. The caller reloads its settings afterwards.
    /// </summary>
    public static async Task<SettingsImportResult> ImportAsync(
        ISettingsBackend backend,
        string? json,
        string appVersion,
        DateTimeOffset when,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        var read = Read(json);
        if (read.Error is not null)
        {
            return new SettingsImportResult(read.Error, 0, [], 0);
        }

        if (read.Accepted.Count == 0)
        {
            return new SettingsImportResult(null, 0, read.Skipped, read.Unknown);
        }

        if (backend is IAtomicSettingsBackend atomic)
        {
            var heldSnapshot = await atomic.GetSettingsAsync(RecoveryKeys, ct).ConfigureAwait(false);
            return await ImportBatchAsync(atomic, heldSnapshot, read, appVersion, when, ct).ConfigureAwait(false);
        }

        // Compatibility for backends without transactions. The native service always uses the batch above.
        // What the store holds now, by key, to put back should a write fail part-way.
        var held = await backend.GetSettingsAsync(Keys, ct).ConfigureAwait(false);
        // An earlier import that neither ended nor could put back what it wrote left a mix. The copy from before
        // it is the last whole state: it is kept, and the mix is not written over it as if it were "before".
        var mixed = await backend.GetSettingAsync(UnfinishedKey, ct).ConfigureAwait(false) == "1"
            && Read(await backend.GetSettingAsync(BackupKey, ct).ConfigureAwait(false)).Error is null;
        if (!mixed)
        {
            await backend.SetSettingAsync(BackupKey, Write(held, appVersion, when), ct).ConfigureAwait(false);
        }

        await backend.SetSettingAsync(UnfinishedKey, "1", ct).ConfigureAwait(false);
        var written = new List<string>();
        try
        {
            foreach (var (key, value) in read.Accepted.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                written.Add(key);
                await backend.SetSettingAsync(key, value, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // Put back what was written, the one that failed included: it may have been written all the same.
            // Not with the caller's token: a cancelled import is put back as well. When this fails too, the mark
            // stays, and with it the copy from before.
            try
            {
                foreach (var key in written)
                {
                    var was = held.TryGetValue(key, out var value) ? value ?? "" : "";
                    await backend.SetSettingAsync(key, was, CancellationToken.None).ConfigureAwait(false);
                }

                await backend.SetSettingAsync(UnfinishedKey, "", CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The import's own failure is the one to report.
            }

            throw;
        }

        await backend.SetSettingAsync(UnfinishedKey, "", ct).ConfigureAwait(false);
        return new SettingsImportResult(null, read.Accepted.Count, read.Skipped, read.Unknown);
    }

    /// <summary>True when there are settings from before an import to go back to.</summary>
    public static async Task<bool> CanUndoImportAsync(ISettingsBackend backend, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        return ReadUndo(await backend.GetSettingAsync(BackupKey, ct).ConfigureAwait(false)) is not null;
    }

    /// <summary>
    /// Puts the settings back as they were before the last import, and forgets that copy. A setting that had no
    /// value then is set to nothing, which each reader takes as its default. False, with nothing changed, when
    /// there is no usable copy.
    /// </summary>
    public static async Task<bool> UndoImportAsync(ISettingsBackend backend, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (backend is IAtomicSettingsBackend atomic) return await UndoBatchAsync(atomic, ct).ConfigureAwait(false);

        if (ReadUndo(await backend.GetSettingAsync(BackupKey, ct).ConfigureAwait(false)) is not { } undo)
            return false;
        var (before, undoKeys) = undo;
        var now = await backend.GetSettingsAsync(undoKeys, ct).ConfigureAwait(false);
        foreach (var key in undoKeys)
        {
            var was = before.Accepted.TryGetValue(key, out var value) ? value : "";
            var current = now.TryGetValue(key, out var held) ? held ?? "" : "";
            if (!string.Equals(was, current, StringComparison.Ordinal))
            {
                await backend.SetSettingAsync(key, was, ct).ConfigureAwait(false);
            }
        }

        await backend.SetSettingAsync(BackupKey, "", ct).ConfigureAwait(false);
        return true;
    }
}
