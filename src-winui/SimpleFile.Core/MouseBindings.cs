using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFile.Core;

[JsonConverter(typeof(JsonStringEnumConverter<PaneGesture>))]
public enum PaneGesture { None, Back, Forward, Up, Refresh, NewTab, OtherPane, ReopenTab, Preview, Palette }

[JsonConverter(typeof(JsonStringEnumConverter<FolderGesture>))]
public enum FolderGesture { NewTab, OtherPane, Here, None }

/// <summary>Non-destructive pane commands. Middle-click on the tab strip still closes the tab.</summary>
public sealed record MouseBindings(PaneGesture Side1 = PaneGesture.Back, PaneGesture Side2 = PaneGesture.Forward,
    FolderGesture Middle = FolderGesture.NewTab, PaneGesture EmptyDoubleClick = PaneGesture.None)
{
    internal const string SettingsKey = "navigation.mouse";
    public static readonly MouseBindings Default = new();

    public PaneGesture Side(int button) => button switch { -1 => Side1, 1 => Side2, _ => PaneGesture.None };

    public static string Label(PaneGesture gesture) => gesture switch
    {
        PaneGesture.Back => "Back",
        PaneGesture.Forward => "Forward",
        PaneGesture.Up => "Parent folder",
        PaneGesture.Refresh => "Refresh",
        PaneGesture.NewTab => "Duplicate in new tab",
        PaneGesture.OtherPane => "Show in other pane",
        PaneGesture.ReopenTab => "Reopen closed tab",
        PaneGesture.Preview => "Toggle preview",
        PaneGesture.Palette => "Command palette",
        _ => "No action",
    };

    public static string Label(FolderGesture gesture) => gesture switch
    {
        FolderGesture.NewTab => "Open in new tab",
        FolderGesture.OtherPane => "Open in other pane",
        FolderGesture.Here => "Open in this pane",
        _ => "No action",
    };

    public string ToJson() => JsonSerializer.Serialize(this);
    public static MouseBindings FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 1024) return Default;
        try
        {
            if (JsonSerializer.Deserialize<MouseBindings>(json) is { } value && Enum.IsDefined(value.Side1)
                && Enum.IsDefined(value.Side2) && Enum.IsDefined(value.Middle) && Enum.IsDefined(value.EmptyDoubleClick))
                return value;
        }
        catch (JsonException) { }
        return Default;
    }
}
