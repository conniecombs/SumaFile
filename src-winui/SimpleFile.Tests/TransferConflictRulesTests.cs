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
