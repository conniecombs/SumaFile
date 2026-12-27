using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public class UxRecommendationsSettingsGitRemoteTests
{
    private static string Read(string fileName) => UiAuditSprint3Tests.Read(fileName);

    private static string Slice(string text, string start, string end) => UiAuditSprint3Tests.Slice(text, start, end);

    [Fact]
    public void Settings_EachControlHasALabelAndNavigationTagsAreUnique()
    {
        var document = XDocument.Load(Path.Combine(UiAuditSprint3Tests.AppRoot(), "SettingsWindow.xaml"),
            LoadOptions.SetLineInfo);
        var controls = document.Descendants().Where(item => item.Name.LocalName is
            "Button" or "HyperlinkButton" or "ComboBox" or "ComboBoxItem" or "CheckBox" or "ToggleSwitch"
            or "TextBox" or "ListView" or "Slider" or "NavigationViewItem");
        string[] labels = ["AutomationProperties.Name", "AutomationProperties.LabeledBy", "Header", "Content"];
        Assert.NotEmpty(controls);
        Assert.All(controls, item =>
            Assert.True(labels.Any(label => !string.IsNullOrWhiteSpace((string?)item.Attribute(label))),
                $"{item.Name.LocalName} at line {((System.Xml.IXmlLineInfo)item).LineNumber} needs a label."));

        var tags = document.Descendants().Where(item => item.Name.LocalName == "NavigationViewItem")
            .Select(item => (string?)item.Attribute("Tag")).ToArray();
        Assert.NotEmpty(tags);
        Assert.All(tags, tag => Assert.False(string.IsNullOrWhiteSpace(tag)));
        Assert.Distinct(tags);
    }

    [Theory]
    [InlineData("SingleClickOpenSwitch", "BehaviorPanel")]
    [InlineData("NaturalSortSwitch", "BehaviorPanel")]
    [InlineData("SizeFormatComboBox", "AppearancePanel")]
    [InlineData("DateFormatComboBox", "AppearancePanel")]
    public void Settings_FileListOptionsBelongToTheirPage(string control, string page)
    {
        var document = XDocument.Load(Path.Combine(UiAuditSprint3Tests.AppRoot(), "SettingsWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var item = Assert.Single(document.Descendants(), element => (string?)element.Attribute(x + "Name") == control);
        Assert.Contains(item.Ancestors(), parent => (string?)parent.Attribute(x + "Name") == page);
    }

    [Fact]
    public void Settings_OffersLightThemeAndMapsItBackByIndex()
    {
        var xaml = Read("SettingsWindow.xaml");
        var state = Read("SettingsWindow.SettingsState.cs");

        Assert.Contains("<ComboBoxItem Content=\"Light\" Tag=\"Light\" />", xaml);
        Assert.True(
            xaml.IndexOf("Tag=\"Dark\"", StringComparison.Ordinal) < xaml.IndexOf("Tag=\"Light\"", StringComparison.Ordinal),
            "Light follows Dark in the theme list.");
        var select = Slice(state, "private void SelectTheme(", "private async void OnBrowseCustomPath(");
        Assert.Contains("\"dark\" => 1", select);
        Assert.Contains("\"light\" => 2", select);
        Assert.Contains("_ => 0", select);
        Assert.Contains("ThemeComboBox.SelectedItem)?.Tag", state);

        // The saved "light" must reach the window: a dark-mode Windows user who picks Light gets Light.
        var apply = Slice(Read("MainWindow.Commands.cs"), "private void ApplyTheme(string? theme)", "_appliedTheme = next;");
        Assert.Contains("\"light\" => ElementTheme.Light", apply);
        Assert.Contains("\"dark\" => ElementTheme.Dark", apply);
    }

    [Fact]
    public void Settings_OpensTransferOptionsAndLeavesGitToThePlugin()
    {
        var xaml = Read("SettingsWindow.xaml");
        var tools = Read("SettingsWindow.Tools.cs");
        var behavior = Slice(xaml, "x:Name=\"BehaviorPanel\"", "x:Name=\"StoragePanel\"");

        // Git's on/off switch is the Git plugin's "enabled" setting (Settings > Plugins > Git) since phase 4.
        Assert.DoesNotContain("DeveloperSettingsGroup", xaml);
        Assert.DoesNotContain("EnableGitSwitch", xaml);

        // The transfer defaults have a page of their own, with the form of the Transfer defaults dialog on it.
        Assert.DoesNotContain("TransfersSettingsGroup", behavior);
        Assert.DoesNotContain("Open transfer options", xaml);
        var transfers = Slice(xaml, "x:Name=\"TransfersPanel\"", "x:Name=\"BackupPanel\"");
        Assert.Contains("<NavigationViewItem Content=\"Transfers\" Tag=\"Transfers\" />", xaml);
        Assert.Contains("x:Name=\"TransferOptionsHost\"", transfers);
        Assert.Contains("new TransferOptionsForm(policy, _fileOps, forOneTask: false)", Read("SettingsWindow.Pages.cs"));
        Assert.DoesNotContain("ShowDefaultsAsync", tools);
        Assert.Contains("Last checked: ", tools);
        Assert.Contains("$\"Version {version}\"", tools);
    }

    [Fact]
    public void PreviewHeader_UsesSegmentedSourceRenderedAndPosterPlayControls()
    {
        var pane = Read("PreviewPaneView.xaml");
        var code = Read("PreviewPaneView.xaml.cs");
        var document = XDocument.Load(Path.Combine(UiAuditSprint3Tests.AppRoot(), "PreviewPaneView.xaml"));
        var selectors = document.Descendants().Where(element => element.Name.LocalName == "SelectorBar").ToList();

        Assert.Equal(2, selectors.Count);
        Assert.Contains("<SelectorBarItem x:Name=\"PreviewSourceModeItem\" Text=\"Source\" />", pane);
        Assert.Contains("<SelectorBarItem x:Name=\"PreviewRenderedModeItem\" Text=\"Rendered\" />", pane);
        Assert.Contains("<SelectorBarItem x:Name=\"PreviewVideoPosterItem\" Text=\"Poster\" />", pane);
        Assert.Contains("<SelectorBarItem x:Name=\"PreviewVideoPlayItem\" Text=\"Play\" />", pane);
        Assert.Contains("x:Name=\"PreviewOptionStateHost\" Visibility=\"Collapsed\"", pane);
        Assert.Contains("PreviewRenderHtmlCheckBox.IsChecked = rendered;", code);
        Assert.Contains("PreviewVideoPlaybackCheckBox.IsChecked = play;", code);
        Assert.Contains("\"Unpin preview\" : \"Pin preview open\"", code);
    }

    // The manager window, its consent and host-key dialogs, the insecure-profile rule and the host-key prefixes moved to
    // the remote plugin with core FTP/SFTP (RemotePluginSourceShapeTests, RemoteProfileRowTests). The plain wording of the
    // backend's plain-FTP refusal is pinned here, where the old core text was.
    [Fact]
    [Trait("Category", "PluginSource")]
    public void RemoteBackendMessages_UsePlainWordingForPlainFtpConsent()
    {
        var backend = Path.Combine(PluginTestInputs.SourceRoot, "plugins", "remote", "backend", "src");
        var profiles = File.ReadAllText(Path.Combine(backend, "profiles.rs"));
        var ftp = File.ReadAllText(Path.Combine(backend, "ftp.rs"));

        Assert.Contains("\"Confirm the unencrypted connection to use plain FTP\"", profiles);
        Assert.Contains("\"Confirm the unencrypted connection to use plain FTP\"", ftp);
        Assert.DoesNotContain("insecure_plain_ftp acknowledgement", profiles + ftp);
    }

    [Fact]
    public void OpenWith_UsesPlainLabelsAndPrevalidatesTypedPaths()
    {
        var openWith = Read("MainWindow.OpenWith.cs");
        var chooser = Read("OpenWithChooser.cs");

        Assert.Contains("\"Open with can't launch .exe, .bat or script files directly. Use Open instead.\"", openWith);
        Assert.Contains("new OpenWithChooser(", openWith);
        Assert.Contains("\"No matching apps were found.\"", chooser);
        Assert.Contains("\"registered\" => \"Installed\"", chooser);
        Assert.Contains("\"suggested\" => \"Suggested\"", chooser);
        Assert.Contains("_ => \"Other\"", chooser);
        Assert.Contains("OpenWithPolicy.IsLaunchableApplication(", chooser);
        Assert.Contains("SumaFile only launches apps installed under Program Files, your user apps folder or Windows.", chooser);
        foreach (var stale in new[] { "payload", "found yet", "Registered app", "Suggested app", "Custom app", "\"Open With\"" })
        {
            Assert.DoesNotContain(stale, openWith);
            Assert.DoesNotContain(stale, chooser);
        }
    }
}
