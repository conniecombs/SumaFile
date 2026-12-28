using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class BackgroundCloseTests
{
    private static readonly Guid Id = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");
    private static readonly PilotFolder Folder = new("", [], false, false);

    private static PilotCopy Copy(long version = 0, bool requested = false, bool paused = false) =>
        new(Id, "engine", "report.csv", "", null, new LocalCopyPause
        {
            OperationId = Id.ToString("N"), Epoch = "engine", Active = true,
            Version = version, Requested = requested, Paused = paused,
        }, Active: true, CanControl: true, UndoEligible: false);

    private static PilotDesktopState Shown(params PilotCopy[] rows) =>
        new(Folder, Folder, rows, SafeMode: false, FromBackup: false, Frozen: false, Submitting: false,
            LostReply: false, EngineId: 1, Epoch: "engine");

    [Fact]
    public void AnUnknownJobOrAChangedLeaseNeverOffersAControl()
    {
        var view = Shown(Copy());
        Assert.False(BackgroundClosePlan.Capture(view, [], false).HasWork);
        var pending = BackgroundClosePlan.Capture(view, [], true);
        Assert.True(pending.HasWork);
        Assert.Null(pending.Transfer);
        Assert.Null(BackgroundClosePlan.Capture(view, [Guid.NewGuid()], false).Transfer);
        Assert.Null(BackgroundClosePlan.Capture(view, [Id, Guid.NewGuid()], false).Transfer);
        Assert.Null(BackgroundClosePlan.Capture(view with { Epoch = "other" }, [Id], false).Transfer);
        Assert.Null(BackgroundClosePlan.Capture(view with { SafeMode = true }, [Id], false).Transfer);
        Assert.Null(BackgroundClosePlan.Capture(Shown(Copy() with { CanControl = false }), [Id], false).Transfer);
        Assert.False(BackgroundClosePlan.Capture(Shown(Copy(64)), [Id], false).CanPause);
    }

    [Fact]
    public void OnlyTheNextConfirmedPauseOnTheOriginalWorkerAllowsClosing()
    {
        var plan = BackgroundClosePlan.Capture(Shown(Copy()) with { Frozen = true }, [Id], false);
        var held = Copy(1, true, true);
        Assert.True(plan.CanPause);
        Assert.True(plan.ConfirmedPause(Shown(held)));
        Assert.False(plan.ConfirmedPause(Shown(Copy(1, true))));
        Assert.False(plan.ConfirmedPause(Shown(Copy(3, true, true))));
        Assert.False(plan.ConfirmedPause(Shown(held with { Id = Guid.NewGuid() })));
        Assert.False(plan.ConfirmedPause(Shown(held with { Epoch = "other" })));
        Assert.False(plan.ConfirmedPause(Shown(held, Copy() with { Id = Guid.NewGuid() })));
        Assert.False(plan.ConfirmedPause(Shown()));
        Assert.False(plan.ConfirmedPause(null));
    }
}
