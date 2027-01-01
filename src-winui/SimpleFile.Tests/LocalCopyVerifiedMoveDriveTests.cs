using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    // Lexical tests only. Never look up a drive or alter process settings.
    private const string DriveProfile = @"Q:\Fixture\profile";
    private const string DriveSource = @"Q:\Fixture\input\inbox\sample.txt";

    // Same receipt vectors as the service's verified_move::matches_publication.
    [Theory]
    [InlineData("b.b.1.2.3.5", true)]  // File numbers can repeat on another volume.
    [InlineData("a.c.1.2.3.5", true)]
    [InlineData("a.b.1.2.3.5", false)]
    [InlineData("b.b.2.2.3.5", false)]
    [InlineData("b.b.1.3.3.5", false)]
    [InlineData("b.b.1.2.4.5", false)]
    [InlineData("b.b.1.2.3.0", false)]
    public void LocalVerifiedMoveReceiptChecksVolumeAndPreservedMetadata(string published, bool valid) =>
        Assert.Equal(valid, LocalCopyPilot.VerifiedPublication("a.b.1.2.3.4", published));

    private static string SnapshotOutput(string destination, string? maintenance, string? live = null) =>
        LocalCopyScope.VerifiedMoveSnapshotOutput(DriveProfile, DriveSource, destination, live, maintenance);

    [Fact]
    public void LocalVerifiedMoveSnapshotCanReadTwoAuthorizedDrivesWithoutExpandingLiveAdmission()
    {
        const string first = @"P:\Fixture\output\archive\sample.txt";
        const string second = @"X:\Fixture\output\sample.txt";
        Assert.Equal(@"P:\Fixture\output", SnapshotOutput(first, "X,P"));
        Assert.Equal(@"X:\Fixture\output", SnapshotOutput(second, "X,P"));
        Assert.Equal(@"Q:\Fixture\output", SnapshotOutput(@"Q:\Fixture\output\sample.txt", "X,P"));
        Assert.Equal(@"P:\Fixture\output", SnapshotOutput(first, null, "P"));
        Assert.Throws<InvalidDataException>(() => SnapshotOutput(second, null, "P"));
        Assert.Throws<InvalidDataException>(() => SnapshotOutput(second, "P", "X"));
        Assert.Throws<InvalidDataException>(() => SnapshotOutput(second, null));
        Assert.Throws<InvalidDataException>(() =>
            LocalCopyScope.VerifiedMoveOutput(DriveProfile, DriveSource, second, "X,P"));
        Assert.Throws<InvalidDataException>(() =>
            LocalCopyScope.VerifiedMoveOutput(DriveProfile, DriveSource, second, "P"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("P,")]
    [InlineData(",P")]
    [InlineData("P,,X")]
    [InlineData("P,X,P")]
    [InlineData("P,x")]
    [InlineData("P, X")]
    [InlineData("P,X:")]
    [InlineData("P,1")]
    [InlineData("P,Æ")]
    [InlineData("P;X")]
    [InlineData("P,X\n")]
    public void LocalVerifiedMoveSnapshotRejectsTheWholeInvalidListEvenWithLiveConsent(string list) =>
        Assert.Throws<InvalidDataException>(() => SnapshotOutput(@"P:\Fixture\output\sample.txt", list, "P"));

    [Theory]
    [InlineData(@"P:\Other\output\sample.txt")]
    [InlineData(@"P:\Fixture\output\..\sample.txt")]
    [InlineData(@"P:\Fixture\output\renamed.txt")]
    [InlineData(@"p:\Fixture\output\sample.txt")]
    [InlineData(@"\\server\share\Fixture\output\sample.txt")]
    [InlineData(@"Y:\Fixture\output\sample.txt")]
    public void LocalVerifiedMoveSnapshotStillRequiresTheExactAuthorizedDestination(string destination) =>
        Assert.Throws<InvalidDataException>(() => SnapshotOutput(destination, "P,X"));
}
