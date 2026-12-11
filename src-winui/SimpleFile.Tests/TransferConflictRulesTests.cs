using SimpleFile.Core;
using Xunit;
using static SimpleFile.Tests.UiAuditSprint3Tests;

namespace SimpleFile.Tests;

/// <summary>
/// The conflict prompt can be answered with a rule: replace when the copied file is newer, or when the two files
/// differ. The file service decides file by file; the app treats either as an answer that may replace.
/// </summary>
public class TransferConflictRulesTests
{
    [Theory]
    [InlineData("replace", true)]
    [InlineData("Replace", true)]
    [InlineData("replace-older", true)]
    [InlineData("replace-different", true)]
    [InlineData("REPLACE-DIFFERENT", true)]
    [InlineData("skip", false)]
    [InlineData("keep-both", false)]
    [InlineData("rename", false)]
    [InlineData("error", false)]
    [InlineData("create-only", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AnAnswerThatMayReplaceIsKnown(string? action, bool mayReplace)
    {
        Assert.Equal(mayReplace, TransferConflictActions.MayReplace(action));
    }

    [Fact]
    public void TheNamesAreTheServices()
    {
        Assert.Equal("replace", TransferConflictActions.Replace);
        Assert.Equal("skip", TransferConflictActions.Skip);
        Assert.Equal("keep-both", TransferConflictActions.KeepBoth);
        Assert.Equal("replace-older", TransferConflictActions.ReplaceOlder);
        Assert.Equal("replace-different", TransferConflictActions.ReplaceDifferent);

        // The service reads them under these names, and anything it does not know as "error".
        var service = File.ReadAllText(Path.Combine(FindRepoRoot(), "..", "crates", "simplefile-service", "src", "progress", "parallel.rs"));
        Assert.Contains("\"replace-older\" | \"replace_older\" => Self::ReplaceOlder", service);
        Assert.Contains("\"replace-different\" | \"replace_different\" => Self::ReplaceDifferent", service);
    }

    /// <summary>
    /// The choices, their hint and "Do this for all remaining conflicts" are always in view. A dialog is 756 units
    /// tall at most, or as tall as its window, and cuts off what does not fit, from its end. As one stack the
    /// prompt lost its check box first: with two versions of a picture, whose thumbnails leave the paths less
    /// width and more lines, with long paths, and in a short window. Now the choices have a row that keeps its
    /// height, and the comparison above them takes the height that is left and scrolls.
    /// </summary>
    [Fact]
    public void TheConflictPromptKeepsItsChoicesInViewAndScrollsTheComparison()
    {
        var xaml = Read("ConflictDialog.xaml").ReplaceLineEndings("\n");

        // Two rows: what is left, and what the choices need.
        var rows = Slice(xaml, "<Grid.RowDefinitions>", "</Grid.RowDefinitions>");
        Assert.Matches(@"^<Grid\.RowDefinitions>\s*<RowDefinition Height=""\*"" />\s*<RowDefinition Height=""Auto"" />\s*$", rows);

        // The comparison scrolls: what is copied, where to, which names are taken, and the cards.
        var scroller = xaml.IndexOf("x:Name=\"ComparisonScroller\"", StringComparison.Ordinal);
        var scrollerEnd = xaml.IndexOf("</ScrollViewer>", scroller, StringComparison.Ordinal);
        Assert.True(0 <= scroller && scroller < scrollerEnd);
        var comparison = xaml[scroller..scrollerEnd];
        Assert.Contains("VerticalScrollBarVisibility=\"Auto\"", comparison);
        foreach (var name in new[] { "OperationSummary", "DestinationSummary", "ConflictMessage", "ComparisonCards" })
        {
            Assert.Contains($"x:Name=\"{name}\"", comparison);
        }

        // Nothing in the dialog has a height of its own to keep: the comparison has what the choices leave.
        Assert.DoesNotContain("MaxHeight", xaml);
        Assert.DoesNotContain("MinHeight", xaml);
        Assert.Equal(1, xaml.Split("<ScrollViewer").Length - 1);

        // The choices are below it, in the row that keeps its height, and in the order they are read.
        var panel = xaml.IndexOf("x:Name=\"ChoicePanel\"", StringComparison.Ordinal);
        Assert.True(panel > scrollerEnd, "the choices are not inside what scrolls");
        var pinned = xaml[panel..];
        Assert.Matches("^x:Name=\"ChoicePanel\"\\s+Grid\\.Row=\"1\"", pinned);
        var choices = pinned.IndexOf("x:Name=\"ChoiceButtons\"", StringComparison.Ordinal);
        var hint = pinned.IndexOf("x:Name=\"ChoiceHint\"", StringComparison.Ordinal);
        var forAll = pinned.IndexOf("x:Name=\"ApplyToAll\"", StringComparison.Ordinal);
        Assert.True(0 < choices && choices < hint && hint < forAll);
    }

    /// <summary>
    /// The dialog is WinUI code that cannot run in a test, so this reads it: the two rules are the fourth and
    /// fifth choice, after the three that were there (whose places the UI smoke goes by), they are greyed with
    /// Replace when nothing may be replaced, and the window sends them to the service under their names.
    /// </summary>
    [Fact]
    public void TheConflictPromptOffersTheTwoRules()
    {
        var xaml = Read("ConflictDialog.xaml").ReplaceLineEndings("\n");
        var choices = Slice(xaml, "x:Name=\"ChoiceButtons\"", "</RadioButtons>");
        var replace = choices.IndexOf("x:Name=\"ReplaceChoice\"", StringComparison.Ordinal);
        var skip = choices.IndexOf("Text=\"Skip this file\"", StringComparison.Ordinal);
        var keepBoth = choices.IndexOf("x:Name=\"KeepBothOption\"", StringComparison.Ordinal);
        var newer = choices.IndexOf("x:Name=\"ReplaceIfNewerChoice\"", StringComparison.Ordinal);
        var different = choices.IndexOf("x:Name=\"ReplaceIfDifferentChoice\"", StringComparison.Ordinal);
        Assert.True(0 <= replace && replace < skip && skip < keepBoth && keepBoth < newer && newer < different);
        Assert.Contains("Text=\"Replace if the copied file is newer\"", choices);
        Assert.Contains("Text=\"Replace if the files are different\"", choices);
        Assert.Contains("SelectedIndex=\"1\"", choices);

        var dialog = Read("ConflictDialog.xaml.cs").ReplaceLineEndings("\n");
        Assert.Contains("private const int ReplaceIfNewerIndex = 3;", dialog);
        Assert.Contains("private const int ReplaceIfDifferentIndex = 4;", dialog);
        Assert.Contains("ReplaceIfNewerIndex => ConflictResolution.ReplaceIfNewer,", dialog);
        Assert.Contains("ReplaceIfDifferentIndex => ConflictResolution.ReplaceIfDifferent,", dialog);
        Assert.Contains("ReplaceIfNewerChoice.IsEnabled = ReplaceChoice.IsEnabled;", dialog);
        Assert.Contains("ReplaceIfDifferentChoice.IsEnabled = ReplaceChoice.IsEnabled;", dialog);

        var window = Read("MainWindow.Transfer.cs").ReplaceLineEndings("\n");
        Assert.Contains("ConflictResolution.ReplaceIfNewer => TransferConflictActions.ReplaceOlder,", window);
        Assert.Contains("ConflictResolution.ReplaceIfDifferent => TransferConflictActions.ReplaceDifferent,", window);
        // Whatever may replace is what Undo cannot take back, and what only one of two items aimed at one
        // destination may do: no place in the window asks for "replace" alone any more.
        Assert.DoesNotContain("\"replace\", StringComparison.OrdinalIgnoreCase)", window);
        Assert.DoesNotContain("!= \"replace\"", window);
        Assert.DoesNotContain("== \"replace\"", window);
        Assert.True(CountOf(window, "TransferConflictActions.MayReplace(") >= 7);
    }

    private static int CountOf(string text, string part) => text.Split(part).Length - 1;
}
