using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// The UI smoke looks at every dialog that is open while it runs and holds it to two rules: each control lies
/// within the part of the dialog that shows it, and each button has room for its text. A dialog cuts off what
/// does not fit without a sign of it, so a check box below the last line that fits is simply not there.
/// </summary>
public class DialogVisibilityTests
{
    private static readonly DialogVisibility.Box View = new(24, 60, 400, 500);

    [Fact]
    public void AControlWithinWhatTheDialogShowsIsNotCutOff()
    {
        Assert.Null(DialogVisibility.CutOff("the check box", new(24, 520, 300, 32), View));
        Assert.Null(DialogVisibility.CutOff("the check box", new(24, 60, 400, 500), View));
    }

    [Fact]
    public void AControlThatReachesBelowWhatTheDialogShowsIsCutOffByThatMuch()
    {
        // The view ends at 560; the control at 574.
        var finding = DialogVisibility.CutOff("the check box", new(24, 542, 300, 32), View);
        Assert.Equal("the check box reaches 14 units below what the dialog shows", finding);
    }

    [Fact]
    public void AControlWhollyBelowWhatTheDialogShowsIsNotShownAtAll()
    {
        var finding = DialogVisibility.CutOff("the check box", new(24, 600, 300, 32), View);
        Assert.Equal("the check box is not shown: it begins 40 units below what the dialog shows", finding);
    }

    [Fact]
    public void EachSideIsNamed()
    {
        Assert.Equal("the box reaches 10 units above what the dialog shows", DialogVisibility.CutOff("the box", new(24, 50, 100, 32), View));
        Assert.Equal("the box reaches 6 units to the left of what the dialog shows", DialogVisibility.CutOff("the box", new(18, 100, 100, 32), View));
        Assert.Equal("the box reaches 30 units to the right of what the dialog shows", DialogVisibility.CutOff("the box", new(354, 100, 100, 32), View));
        Assert.Equal("the box is not shown: it begins 76 units to the right of what the dialog shows", DialogVisibility.CutOff("the box", new(500, 100, 100, 32), View));
        Assert.Equal("the box is not shown: it ends 8 units above what the dialog shows", DialogVisibility.CutOff("the box", new(24, 20, 100, 32), View));
    }

    [Fact]
    public void AUnitOverIsRoundingAndMoreIsNot()
    {
        Assert.Null(DialogVisibility.CutOff("the box", new(24, 529, 100, 32), View));
        Assert.NotNull(DialogVisibility.CutOff("the box", new(24, 529.6, 100, 32), View));
    }

    [Fact]
    public void WhatCanBeScrolledToIsNotCutOffThatWay()
    {
        var below = new DialogVisibility.Box(24, 900, 100, 32);
        Assert.Null(DialogVisibility.CutOff("the box", below, View, down: false));
        Assert.NotNull(DialogVisibility.CutOff("the box", below, View, across: false));
        var beside = new DialogVisibility.Box(900, 100, 100, 32);
        Assert.Null(DialogVisibility.CutOff("the box", beside, View, across: false));
        Assert.NotNull(DialogVisibility.CutOff("the box", beside, View, down: false));
    }

    [Fact]
    public void AControlOrAViewWithoutASizeSaysNothing()
    {
        Assert.Null(DialogVisibility.CutOff("the box", new(24, 900, 0, 32), View));
        Assert.Null(DialogVisibility.CutOff("the box", new(24, 900, 100, 0), View));
        Assert.Null(DialogVisibility.CutOff("the box", new(24, 900, 100, 32), new(0, 0, 0, 0)));
        Assert.Null(DialogVisibility.CutOff("the box", new(double.NaN, 900, 100, 32), View));
    }

    [Fact]
    public void AButtonNeedsRoomForItsText()
    {
        Assert.Null(DialogVisibility.TextCutOff("Copy missing files", 118.2, 139));
        Assert.Null(DialogVisibility.TextCutOff("Close", 139.4, 139));
        Assert.Equal(
            "the button \"Copy missing and different files\" has 139 units for a text of 215",
            DialogVisibility.TextCutOff("Copy missing and different files", 214.7, 139.3));
        Assert.Null(DialogVisibility.TextCutOff("Close", double.NaN, 139));
        Assert.Null(DialogVisibility.TextCutOff("Close", 40, 0));
    }

    // Normal timer ticks are 250 ms apart. Use a deterministic clock even on a busy desktop.
    private static DialogVisibility.Looks SpacedLooks()
    {
        long now = 0;
        return new(() => now += 250);
    }

    [Fact]
    public void TimerAndDialogOpenSeeingTheSameAnimationFrameCountAsOneLook()
    {
        long now = 0;
        var looks = new DialogVisibility.Looks(() => now);
        var dialog = new object();
        var opening = DialogVisibility.CutOff("LocationScroll", new(0, -44, 500, 202), new(0, 0, 564, 410))!;
        looks.Look(dialog, "Search everywhere", [opening], controls: 10);
        looks.Look(dialog, "Search everywhere", [opening], controls: 10);
        Assert.Empty(looks.Findings);
        Assert.Equal(0, looks.DialogsLookedAtTwice);
        Assert.Equal(0, looks.Controls);

        now = 16;
        looks.Look(dialog, "Search everywhere", []);
        now = 150;
        looks.Look(dialog, "Search everywhere", [opening], controls: 12);
        Assert.Empty(looks.Findings);
        Assert.Equal(1, looks.DialogsLookedAtTwice);
        Assert.Equal(12, looks.Controls);
    }

    [Fact]
    public void FrequentLooksStillReportPersistentClippingAndTrackEachControlSeparately()
    {
        long now = 0;
        var looks = new DialogVisibility.Looks(() => now);
        var dialog = new object();
        looks.Look(dialog, "Search", ["list"]);
        for (now = 10; now < 100; now += 10)
            looks.Look(dialog, "Search", ["list", "field"]);
        Assert.Empty(looks.Findings);

        looks.Look(dialog, "Search", ["list", "field"]);
        Assert.Equal(["Search: list"], looks.Findings);
        now = 150;
        looks.Look(dialog, "Search", ["list", "field"]);
        Assert.Equal(["Search: list", "Search: field"], looks.Findings);
    }

    [Fact]
    public void AFindingCountsOnceItIsSeenInTwoLooksInARow()
    {
        var looks = SpacedLooks();
        var dialog = new object();
        looks.Look(dialog, "Copy conflict", ["the check box reaches 14 units below what the dialog shows"]);
        Assert.Empty(looks.Findings);

        looks.Look(dialog, "Copy conflict", ["the check box reaches 14 units below what the dialog shows"]);
        Assert.Equal(["Copy conflict: the check box reaches 14 units below what the dialog shows"], looks.Findings);

        // Seen a third and a fourth time, it is still one finding.
        looks.Look(dialog, "Copy conflict", ["the check box reaches 14 units below what the dialog shows"]);
        looks.Look(dialog, "Copy conflict", ["the check box reaches 14 units below what the dialog shows"]);
        Assert.Single(looks.Findings);
    }

    [Fact]
    public void WhatAnAnimationPassesThroughIsNotAFinding()
    {
        // A dialog opens with its card a little larger than it stays, and a section slides open: each look sees
        // another place, and none of them twice.
        var looks = SpacedLooks();
        var dialog = new object();
        looks.Look(dialog, "Options", ["the box reaches 30 units below what the dialog shows"]);
        looks.Look(dialog, "Options", ["the box reaches 12 units below what the dialog shows"]);
        looks.Look(dialog, "Options", []);
        looks.Look(dialog, "Options", ["the box reaches 12 units below what the dialog shows"]);
        Assert.Empty(looks.Findings);
    }

    [Fact]
    public void TwoDialogsAreToldApartAlsoUnderOneTitle()
    {
        var looks = SpacedLooks();
        var (first, second) = (new object(), new object());
        looks.Look(first, "Options", ["a"]);
        looks.Look(second, "Options", ["a"]);
        Assert.Empty(looks.Findings);

        looks.Look(second, "Options", ["a"]);
        looks.Look(first, "Options", ["b"]);
        looks.Look(first, "Options", ["b"]);
        Assert.Equal(["Options: a", "Options: b"], looks.Findings);
    }

    [Fact]
    public void TheSameFindingInTwoDialogsOfOneTitleIsToldOnce()
    {
        var looks = SpacedLooks();
        foreach (var dialog in new[] { new object(), new object() })
        {
            looks.Look(dialog, "Options", ["a"]);
            looks.Look(dialog, "Options", ["a"]);
        }

        Assert.Equal(["Options: a"], looks.Findings);
    }

    [Fact]
    public void TheLooksSayWhatWasLookedAt()
    {
        var looks = SpacedLooks();
        var (conflict, options, brief) = (new object(), new object(), new object());
        looks.Look(conflict, "Copy conflict", [], controls: 9);
        looks.Look(conflict, "Copy conflict", [], controls: 11);
        looks.Look(options, "Options", [], controls: 30);
        looks.Look(options, "Options", [], controls: 30);
        looks.Look(options, "Options", [], controls: 30);
        looks.Look(brief, "Gone at once", [], controls: 2);

        Assert.Equal(3, looks.Dialogs);
        // A dialog seen once was not held to anything: a finding takes two looks.
        Assert.Equal(2, looks.DialogsLookedAtTwice);
        Assert.Equal(["Copy conflict", "Options"], looks.TitlesLookedAtTwice);
        // The most controls any one look found in each dialog that was looked at twice.
        Assert.Equal(41, looks.Controls);
    }

    [Fact]
    public void ADialogWithoutATitleIsNamedByWhatItIs()
    {
        var looks = SpacedLooks();
        var dialog = new object();
        looks.Look(dialog, "", ["a"]);
        looks.Look(dialog, "  ", ["a"]);
        Assert.Equal(["A dialog without a title: a"], looks.Findings);
    }
}
