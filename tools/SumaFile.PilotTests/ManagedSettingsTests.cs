using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private static PilotSettingsSession StageSettings(ManagedSetup setup)
    {
        var offer = Path.Combine(Directory.GetParent(setup.Root)!.FullName, PilotSettingsSession.OfferFile);
        File.WriteAllBytes(offer, JsonSerializer.SerializeToUtf8Bytes(setup.Candidate));
        return new(setup.Build.Root, setup.Root);
    }

    [Fact]
    public async Task ManagedTransactionSettingsBindsApprovalAndRejectsStaleOrDamagedRequests()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var window = StageSettings(setup);
        var original = setup.Install.Read();
        Assert.True(window.Read().CanReview);
        var declined = window.Review();
        var approved = window.Review();
        Assert.True(approved.IsCurrent(window.Read(), DateTimeOffset.UtcNow));
        Assert.False(approved.IsCurrent(window.Read(), DateTimeOffset.FromUnixTimeSeconds(approved.Consent.Deadline)));
        Assert.NotEqual(declined.Consent.Transaction, approved.Consent.Transaction);
        Assert.Equal(original.Revision, setup.Install.Read().Revision);
        var offer = Path.Combine(Directory.GetParent(setup.Root)!.FullName, PilotSettingsSession.OfferFile);
        File.WriteAllBytes(offer, new byte[32769]);
        Assert.Throws<InvalidDataException>(window.Review);
        Assert.Throws<InvalidOperationException>(() => window.ReviewRecovery(Guid.NewGuid().ToString("N")));
        declined.Target.Signature[0] ^= 1;
        await Assert.ThrowsAsync<IOException>(() => window.ExecuteAsync(declined, setup.Job));
        Assert.Equal(original.Revision, setup.Install.Read().Revision);
        // A change on disk cannot swap in bytes other than those reviewed.
        var result = await window.ExecuteAsync(approved, setup.Job);
        Assert.Equal(PilotPhase.Stable, result.Phase);
        Assert.Equal(approved.Target.Sequence, result.Selected);
        Assert.Equal(approved.Consent.Transaction, result.Transaction);
        Assert.False(declined.IsCurrent(result, DateTimeOffset.UtcNow));
        await Assert.ThrowsAsync<InvalidOperationException>(() => window.ExecuteAsync(approved, setup.Job));
        Assert.Equal(result.Transaction, new PilotSettingsSession(setup.Build.Root, setup.Root).Read().Transaction);
    }

    [Theory]
    [InlineData("Draining", "Deferred")]
    [InlineData("Trial", "RolledBack")]
    [InlineData("Committed", "RolledBack")]
    public async Task ManagedTransactionSettingsRecoversOnlyTheObservedWorker(string cut, string expected)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var window = StageSettings(setup);
        var consent = window.Review().Consent;
        await InterruptAsync(setup, consent, cut);
        var reopened = new PilotSettingsSession(setup.Build.Root, setup.Root);
        var status = reopened.Read();
        Assert.True(status.CanRecover);
        Assert.False(status.CanReview);
        Assert.Equal(cut, status.Phase.ToString());
        Assert.Equal(consent.Transaction, status.Transaction);
        Assert.Throws<InvalidOperationException>(() => reopened.ReviewRecovery(Guid.NewGuid().ToString("N")));
        var recovery = reopened.ReviewRecovery(consent.Transaction);
        var stale = consent with { Transaction = Guid.NewGuid().ToString("N") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => setup.Install.RecoverAsync(setup.Build, stale));
        Assert.Equal(status.Phase, window.Read().Phase);
        var result = await reopened.ExecuteAsync(recovery, setup.Job);
        Assert.Equal(expected, result.Phase.ToString());
        Assert.Equal(setup.Baseline.Sequence, result.Selected);
        Assert.False(result.CanRecover);
        Assert.Equal(consent.Transaction, result.Transaction);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.ExecuteAsync(recovery, setup.Job));
    }

    [Fact]
    public async Task ManagedTransactionSettingsReattachesToOnlyTheCapturedPause()
    {
        using var setup = new ManagedSetup();
        await PauseManagedCopyAsync(setup);
        var window = StageSettings(setup);
        var review = window.Review();
        var updating = window.ExecuteAsync(review, setup.Job);
        var reopened = new PilotSettingsSession(setup.Build.Root, setup.Root);
        while (!updating.IsCompleted && reopened.Read().Phase != PilotPhase.Draining)
            await Task.Delay(20, setup.Ct);
        var current = reopened.Read();
        Assert.Equal(PilotPhase.Draining, current.Phase);
        var transaction = review.Consent.Transaction;
        Assert.False(current.CanRecover);
        Assert.Throws<InvalidOperationException>(() => reopened.ReviewRecovery(transaction));
        Assert.Equal(transaction, current.Transaction);
        var transfer = Assert.Single(current.Transfers);
        Assert.Equal(setup.Held, transfer.Operation);
        var status = await reopened.ControlAsync(transaction, transfer, PilotDrainAction.Status, 0, setup.Ct);
        Assert.True(status.Observed.Paused);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.ControlAsync(
            Guid.NewGuid().ToString("N"), transfer, PilotDrainAction.Cancel, status.Observed.Version, setup.Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.ControlAsync(
            transaction, transfer with { Operation = Guid.NewGuid() }, PilotDrainAction.Cancel, status.Observed.Version, setup.Ct));
        await reopened.ControlAsync(transaction, transfer, PilotDrainAction.Resume, status.Observed.Version, setup.Ct);
        var final = await updating;
        Assert.Equal(PilotPhase.Stable, final.Phase);
        Assert.Empty(final.Transfers);
        var profile = setup.Profiles.Single();
        Assert.Equal(Hash(profile.Input("active.txt")), Hash(profile.Output("active.txt")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => window.ControlAsync(
            transaction, transfer, PilotDrainAction.Cancel, status.Observed.Version, setup.Ct));
    }
}
