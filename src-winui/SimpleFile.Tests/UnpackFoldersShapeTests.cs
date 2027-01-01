using Xunit;
using static SimpleFile.Tests.UiAuditSprint3Tests;

namespace SimpleFile.Tests;

/// <summary>
/// The window's part of "Unpack folder here" is WinUI code that cannot run in a test, so these read it: the menu
/// entry unpacks every selected folder in the pane's order, the question about names that collide is asked in a
/// dialog built from the shared texts, and what stayed behind is said in the message bar.
/// </summary>
public class UnpackFoldersShapeTests
{
    private static string Method(string source, string signature) =>
        Slice(source.ReplaceLineEndings("\n"), signature, "\n    }\n");

    [Fact]
    public void TheMenuEntryUnpacksTheSelectedFolders()
    {
        var commands = Read("MainWindow.Commands.cs").ReplaceLineEndings("\n");
        var route = Slice(commands, "case \"ctx-unpack\":", "break;");

        Assert.Contains("await UnpackSelectedFoldersAsync();", route);
    }

    [Fact]
    public void TheMenuIsToldWhetherTheSelectionIsInsideAnArchive()
    {
        var request = Method(Read("MainWindow.Commands.cs"), "private ContextMenuRequest BuildContextMenuRequest(");
        var archive = Slice(request, "SelectionInsideArchive =", ",\n");

        // The classic menu inspects the active location. The context menu only probes the disk for several folders.
        Assert.Contains("SelectionInsideArchive = classicMenu", archive);
        Assert.Contains("ArchivePaths.IsArchiveMenuPath(current.Active.Path, current.Active.PathIsNetwork)", archive);
        Assert.Contains(
            ": selected.Count > 1 && selected.All(row => row.IsDir) && ArchivePaths.IsInsideArchivePath(selected[0].Path)",
            archive);
    }

    /// <summary>Search results can hold folders of different places: the menu is told, and does not offer it.</summary>
    [Fact]
    public void TheMenuIsToldWhetherTheSelectionLiesInSeveralFolders()
    {
        var commands = Read("MainWindow.Commands.cs");

        Assert.Contains("SelectionInSeveralFolders = ", commands);
    }

    [Fact]
    public void EverySelectedFolderIsUnpackedInThePanesOrder()
    {
        var unpack = Method(Read("MainWindow.Transfer.cs"), "private async Task UnpackSelectedFoldersAsync()");

        // Nothing is unpacked when a file is among the selected items.
        Assert.Contains("rows.Any(row => !row.IsDir)", unpack);
        // "Keep both, numbered" gives the plain name to the folder that comes first in the pane, not to the one
        // that was clicked first. The pane's rows are walked once: an IndexOf for each selected row is a walk
        // of a large folder for each of them.
        Assert.Contains("ReferenceEqualityComparer.Instance", unpack);
        Assert.DoesNotContain("IndexOf(", unpack);
        Assert.Contains("await workspace.UnpackFoldersAsync(", unpack);
        Assert.Contains("AskAboutUnpackCollisionsAsync", unpack);
    }

    [Fact]
    public void WhatStayedBehindIsSaidInTheMessageBar()
    {
        var unpack = Method(Read("MainWindow.Transfer.cs"), "private async Task UnpackSelectedFoldersAsync()");

        Assert.Contains("UnpackText.Result(outcome)", unpack);
        Assert.Contains("ShowMessage(\"Unpack\"", unpack);
        // A warning when an item could not be moved; otherwise the user chose what stayed.
        Assert.Contains("outcome.NotMoved > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Informational", unpack);
    }

    [Fact]
    public void TheQuestionIsADialogWithTheThreeAnswers()
    {
        Assert.Contains("FolderTransferDialogs.AskAboutUnpackCollisionsAsync(Content.XamlRoot, folders, collisions)",
            Read("MainWindow.Transfer.cs"));
        var dialogs = Read("FolderTransferDialogs.cs");
        var ask = Method(dialogs, "internal static async Task<UnpackCollisionAnswer?> AskAboutUnpackCollisionsAsync(")
            + Method(dialogs, "private static (ContentDialog Dialog, RadioButtons Answers) BuildUnpackQuestion(")
            + Method(dialogs, "private static UnpackCollisionAnswer? UnpackAnswerOf(RadioButtons answers)");
        // The UI smoke asks through the same method, and so shows the same dialog.
        Assert.Contains("AskAboutUnpackCollisionsAsync(", Read("UiSmoke/UiSmokeDriver.UnpackFolders.cs"));
        Assert.Contains("var (dialog, answers) = BuildUnpackQuestion(root, folders, collisions);", ask);
        Assert.Contains("XamlRoot = root", ask);

        Assert.Contains("Title = UnpackText.Title(folders)", ask);
        Assert.Contains("UnpackText.Question(collisions)", ask);
        Assert.Contains("new RadioButtons", ask);
        Assert.Contains("Enum.GetValues<UnpackCollisionAnswer>()", ask);
        // Each answer is a radio button of its own, with a name a screen reader reads, and the group is named by
        // the question: content made of panels gives a radio button no name.
        Assert.Contains("new RadioButton", ask);
        Assert.Contains("AutomationProperties.SetName(option, UnpackText.OptionSpoken(answer, collisions))", ask);
        Assert.Contains("AutomationProperties.SetName(options, UnpackText.Question(collisions))", ask);
        Assert.Contains("UnpackText.OptionLabel(answer)", ask);
        Assert.Contains("UnpackText.OptionExample(answer, collisions)", ask);
        // The first answer, the folder's name in front, is the one that is selected.
        Assert.Contains("SelectedIndex = 0", ask);
        Assert.Contains("PrimaryButtonText = \"Unpack\"", ask);
        Assert.Contains("CloseButtonText = \"Cancel\"", ask);
        Assert.Contains("await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary", ask);
        Assert.Contains("return UnpackAnswerOf(answers);", ask);
    }
}
