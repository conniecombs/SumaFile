using System.Text.Json.Serialization;

namespace SimpleFile.Core;

/// <summary>Presentation belongs to a tab, independent of its current filesystem path or pin.</summary>
public sealed record TabOptions(
    [property: JsonPropertyName("label")] string Label = "",
    [property: JsonPropertyName("color")] string Color = "",
    [property: JsonPropertyName("locked")] bool Locked = false)
{
    public static readonly TabOptions Default = new();
    public const int MaximumName = 64;

    internal static bool ValidName(string? name) => name is { Length: <= MaximumName }
        && !name.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029' or >= '\u202a' and <= '\u202e'
            or >= '\u2066' and <= '\u2069');

    internal TabOptions Clean() => new(ValidName(Label) ? Label.Trim() : "",
        AccentColors.Palette.Any(item => item.Hex == Color) ? Color : "", Locked);

    internal string ColorName => AccentColors.Palette.FirstOrDefault(item => item.Hex == Color).Name ?? "";
}

internal sealed record TabChoice(PaneId Pane, string Id, string Caption, string Path, string Color,
    string Description, bool Current)
{
    internal static TabChoice Create(FileTab tab, PaneId pane, bool dual, bool current)
    {
        var details = new List<string> { dual ? pane == PaneId.Primary ? "Left" : "Right" : "Tab" };
        if (current) details.Add("Current");
        if (tab.Pinned) details.Add("Pinned");
        if (tab.Options.Locked) details.Add("Locked");
        if (tab.Options.ColorName.Length > 0) details.Add(tab.Options.ColorName);
        return new(pane, tab.Id, tab.Caption, tab.Path, tab.Options.Color, string.Join(" · ", details), current);
    }

    internal static IEnumerable<TabChoice> Filter(IEnumerable<TabChoice> tabs, string text)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return tabs.Where(tab => words.All(word => tab.Caption.Contains(word, StringComparison.OrdinalIgnoreCase)
            || tab.Path.Contains(word, StringComparison.OrdinalIgnoreCase)
            || tab.Description.Contains(word, StringComparison.OrdinalIgnoreCase)));
    }
}

// Rendering runs on the dispatcher while navigation commits on worker
// threads. Copy the tab headers and active ID as one unit. Never hold the
// workspace gate across XAML work or copy every tab's history on each paint.
internal readonly record struct TabHeader(string Id, string Path, string Caption, bool Pinned, TabOptions Options);
internal sealed record TabStripSnapshot(List<TabHeader> Tabs, string? ActiveTabId, bool DualPane);

public sealed partial class ExplorerWorkspace
{
    internal TabStripSnapshot TabStrip(PaneId pane)
    {
        lock (Gate)
        {
            var state = Pane(pane);
            var headers = state.Tabs.ConvertAll(static tab =>
                new TabHeader(tab.Id, tab.Path, tab.Caption, tab.Pinned, tab.Options));
            return new(headers, state.ActiveTabId, DualPaneEnabled);
        }
    }

    internal FileTab? CopyTab(PaneId pane, string id)
    {
        lock (Gate) return Pane(pane).Tabs.Find(tab => tab.Id == id)?.Clone();
    }

    internal string? TabPath(PaneId pane, string id)
    {
        lock (Gate) return Pane(pane).Tabs.Find(tab => tab.Id == id)?.Path;
    }

    internal bool CustomizeTab(PaneId pane, string tabId, string expectedPath, TabOptions options)
    {
        lock (Gate)
        {
            if (pane == PaneId.Secondary && !DualPaneEnabled) return false;
            var state = Pane(pane);
            var tab = state.Tabs.Find(item => item.Id == tabId);
            if (tab is null || tab.Path != expectedPath || state.ActiveTabId == tabId && state.IsNavigating) return false;
            tab.Options = options.Clean();
        }
        NotifyChanged();
        return true;
    }

    internal TabChoice[] OpenTabs()
    {
        lock (Gate)
        {
            IEnumerable<TabChoice> Choices(ExplorerPane state) => state.Tabs.Select(tab =>
                TabChoice.Create(tab, state.Id, DualPaneEnabled, state.Id == ActivePane && tab.Id == state.ActiveTabId));
            return DualPaneEnabled ? [.. Choices(Primary), .. Choices(Secondary)] : [.. Choices(Primary)];
        }
    }
}
