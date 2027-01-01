using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class SyncPlanTests
{
    private const string Ticket = "1234567890abcdef1234567890ABCDEF";

    [Theory]
    [InlineData(@"background-v1\profile", true)]
    [InlineData(@"BACKGROUND-V1\profile", false)]
    [InlineData(@"sync\another-pair", true)]
    [InlineData(@"sync\another-pair", false)]
    public async Task MirrorCannotAdoptPrivateTransferOrSyncStorage(string relative, bool left)
    {
        var folder = Path.Combine(_root, relative);
        var retained = Path.Combine(folder, "undo-" + Ticket + ".kept");
        Write(retained, "saved original");
        Write(Left("document.txt"));
        var pair = _pair with
        {
            Left = left ? folder : _pair.Left,
            Right = left ? _pair.Right : folder,
            Mode = SyncMode.MirrorToRight,
            IncludeHidden = true,
        };

        await Assert.ThrowsAsync<InvalidDataException>(async () => await Run(pair));
        await Assert.ThrowsAsync<InvalidDataException>(() => SyncPlan.RestoreAsync(pair, 1, _root));
        Assert.Equal("saved original", File.ReadAllText(retained));
        Assert.Equal(0, _copies.Copies);
        Assert.False(Directory.Exists(Path.Combine(_root, "sync", pair.Id.ToString("N"))));
    }

    [Fact]
    public async Task SimilarNamesInUserFoldersAreStillEligibleForSync()
    {
        var ordinary = Path.Combine(_root, "background-v1-archive");
        var file = Path.Combine("sync", "undo-" + Ticket + ".kept");
        Write(Path.Combine(ordinary, file), "personal");
        await Run(_pair with { Left = ordinary, Mode = SyncMode.MirrorToRight });
        Assert.Equal("personal", File.ReadAllText(Right(file)));
    }

    [Theory]
    [InlineData(".ready")]
    [InlineData(".ORIGINAL")]
    [InlineData(".undo")]
    public async Task MirrorLeavesTransferRecoveryFilesOnTheirOriginalSides(string suffix)
    {
        var reserved = $".SumaFile-{Ticket}{suffix}";
        var ordinary = $".sumafile-{Ticket}g{suffix}";
        Write(Left(reserved), "waiting");
        Write(Left(ordinary), "ordinary");
        Write(Right(Path.Combine("parked", reserved)), "retained");
        Write(Right(reserved), "previous");
        Write(Right("obsolete.txt"));

        await Run(_pair with { Mode = SyncMode.MirrorToRight, IncludeHidden = true });

        Assert.Equal("previous", File.ReadAllText(Right(reserved)));
        Assert.Equal("retained", File.ReadAllText(Right(Path.Combine("parked", reserved))));
        Assert.Equal("ordinary", File.ReadAllText(Right(ordinary)));
        Assert.False(File.Exists(Right("obsolete.txt")));
        Assert.Equal(1, _copies.Copies);
    }

    [Fact]
    public void SavedPathsCannotTargetRecoveryFilesButHistoricalTicketsRemainReadable()
    {
        var reserved = $".sumafile-{Ticket}.undo";
        Assert.True(LocalCopyScope.ValidPart(reserved));
        Assert.Throws<InvalidDataException>(() => SyncPaths.Root(Left(reserved)));
        Assert.Throws<InvalidDataException>(() => SyncPaths.Resolve(_pair.Left, reserved));
        Assert.Throws<InvalidDataException>(() =>
            SyncPaths.Resolve(_pair.Left, Path.Combine(reserved, "child"), versions: true));
        foreach (var name in new[] { "photo.ready", $".sumafile-{Ticket[1..]}.undo",
            $".sumafile-{Ticket[1..]}g.original", $".sumafile-{Ticket}.undo.jpg" })
            Assert.False(SyncPaths.Leftover(name));
    }
}
