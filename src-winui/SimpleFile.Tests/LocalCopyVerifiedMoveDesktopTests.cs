using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task LocalVerifiedMoveDesktopRequiresCurrentReviewAndKeepsBothVersions(bool stale) =>
        WithFolderRouteAsync(async (f, _, _, peer, ct) =>
        {
            // Exercise the full byte-copy route on the fixture drive. Never
            // inherit a user's drive selection or probe any other volume.
            const string variable = "SUMAFILE_PILOT_MOVE_DRIVE";
            var prior = Environment.GetEnvironmentVariable(variable);
            var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
            var source = f.Input("sample.txt");
            var target = f.Output("sample.txt");
            File.WriteAllText(source, "approved contents");
            var revision = FileRevision.Read(source);
            try
            {
                Environment.SetEnvironmentVariable(variable, null);
                await using var desktop = new PilotDesktopController(root, f.Profile, false);
                var state = await desktop.RefreshAsync(true, ct);
                var file = Assert.Single(state.Input.Files);
                Assert.Null(state.ReviewVerifiedMove(file));
                Environment.SetEnvironmentVariable(variable, source[..1]);
                state = await desktop.RefreshAsync(true, ct);
                var review = Assert.IsType<PilotVerifiedMove>(state.ReviewVerifiedMove(Assert.Single(state.Input.Files)));
                Assert.Equal(source, review.Source);
                Assert.Equal(target, review.Destination);
                Assert.Equal(peer.Epoch, review.Epoch);
                if (stale)
                {
                    File.WriteAllText(source, "different contents");
                    var failure = await Record.ExceptionAsync(() => desktop.StartVerifiedMoveAsync(review, ct));
                    Assert.True(failure is IOException or InvalidDataException or InvalidOperationException);
                    Assert.False(File.Exists(target));
                    Assert.Equal("different contents", File.ReadAllText(source));
                    Assert.Equal(0, (await peer.Client.GetLocalCopyPageAsync(peer.Epoch, 0, 0, 8, ct)).HighWater);
                    return;
                }

                await desktop.StartVerifiedMoveAsync(review, ct);
                do
                {
                    await Task.Delay(30, ct);
                    state = await desktop.RefreshAsync(true, ct);
                } while (state.Submitting);
                var moved = Assert.Single(state.Copies);
                Assert.True(moved.Move && moved.VerifiedMove && moved.UndoEligible);
                Assert.False(File.Exists(source));
                Assert.Equal("approved contents", File.ReadAllText(target));
                var published = FileRevision.Read(target);
                Assert.False(LocalCopyPilot.SameMovedFile(revision, published));
                await desktop.ChangeHistoryAsync(moved, ct);
                Assert.False(File.Exists(target));
                Assert.True(LocalCopyPilot.SameMovedFile(revision, FileRevision.Read(source)));
                var undone = Assert.Single((await desktop.RefreshAsync(true, ct)).Copies);
                Assert.True(undone.RedoEligible);
                await desktop.ChangeHistoryAsync(undone, ct);
                Assert.False(File.Exists(source));
                Assert.True(LocalCopyPilot.SameMovedFile(published, FileRevision.Read(target)));
                f.CheckHistory(1, 1);
            }
            finally { Environment.SetEnvironmentVariable(variable, prior); }
        });
}
