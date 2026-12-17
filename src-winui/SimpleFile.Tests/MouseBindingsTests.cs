using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public class MouseBindingsTests
{
    [Fact]
    public void StandardAndCorruptBindingsPreserveBrowserNavigation()
    {
        foreach (var value in new[] { null, "", "{}", "null", "broken", """{"Middle":600}""", """{"Side1":"Delete"}""" })
        {
            var bindings = MouseBindings.FromJson(value);
            Assert.Equal(MouseBindings.Default, bindings);
            Assert.Equal(PaneGesture.Back, bindings.Side(-1));
            Assert.Equal(PaneGesture.Forward, bindings.Side(1));
            Assert.Equal(PaneGesture.None, bindings.Side(0));
            Assert.Equal(FolderGesture.NewTab, bindings.Middle);
            Assert.Equal(PaneGesture.None, bindings.EmptyDoubleClick);
        }
    }

    [Fact]
    public async Task AssignmentsRoundTripAndResetWithNavigationOnly()
    {
        var actions = new MouseBindings(PaneGesture.Up, PaneGesture.ReopenTab, FolderGesture.OtherPane, PaneGesture.NewTab);
        var ops = new FileOperationService(new ConfigurableIpc());
        var settings = new UiSettings { Mouse = actions };
        await WorkspaceSettingsStore.SaveAsync(ops, settings, new ColumnLayout(), new ColumnLayout(), false, [], [], default);
        var loaded = (await WorkspaceSettingsStore.LoadAsync(ops, default)).Settings;
        Assert.Equal(actions, loaded.Mouse);
        Assert.True(UiSettings.ResetPage(loaded, "Appearance"));
        Assert.Equal(actions, loaded.Mouse);
        Assert.True(UiSettings.ResetPage(loaded, "Navigation"));
        Assert.Equal(MouseBindings.Default, loaded.Mouse);
    }

    [Fact]
    public void EachGestureHasADistinctLabel()
    {
        var buttons = Enum.GetValues<PaneGesture>();
        Assert.Equal(buttons.Length, buttons.Select(MouseBindings.Label).Distinct().Count());
        var middle = Enum.GetValues<FolderGesture>();
        Assert.Equal(middle.Length, middle.Select(MouseBindings.Label).Distinct().Count());
    }
}
