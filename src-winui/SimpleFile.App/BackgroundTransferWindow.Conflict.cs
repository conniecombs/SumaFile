using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class BackgroundTransferWindow
{
    private bool _hasReminder, _reviewing;

    private void InterruptedClick(object sender, RoutedEventArgs args) =>
        Run("Interrupted copy", ReviewInterruptedAsync);

    private async Task ReviewInterruptedAsync()
    {
        if (_reviewing || _explorer is not null || _state is not { Frozen: false, SafeMode: false } state) return;
        var ct = _lifetime.Token;
        bool Current() => !_closed && _explorer is null && _state is { Frozen: false, SafeMode: false } live &&
            live.Epoch == state.Epoch;
        _reviewing = true;
        SetControls(!_busy);
        try
        {
            BackgroundConflict pending;
            try { pending = await Task.Run(BackgroundConflict.Read, ct); }
            catch (InvalidDataException)
            {
                await PreserveDamagedReminderAsync(ct);
                return;
            }
            if (!Current()) return;
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot, Title = "Review an interrupted copy?",
                Content = EngineConflictDialog.ReviewContent(
                    "This selection was waiting for your decision. No files were queued. Recheck both locations " +
                    "before deciding. Dismiss removes only the reminder.",
                    pending.Sources.Select(source => $"From\n{source}").Append($"To\n{pending.Destination}")),
                PrimaryButtonText = "Recheck", IsPrimaryButtonEnabled = state.CapacityBlock is null,
                SecondaryButtonText = "Dismiss", CloseButtonText = "Later",
                DefaultButton = ContentDialogButton.Close,
            };
            var response = await DialogHost.ShowAsync(dialog);
            if (!Current()) return;
            if (response == ContentDialogResult.Secondary)
            {
                await Task.Run(pending.Retire, ct);
                if (!_closed) Notice.Text = _warning = "Reminder dismissed. No files were copied.";
                return;
            }
            if (response != ContentDialogResult.Primary) return;

            using var route = await Task.Run(() => new ExplorerEngineRoute(BackgroundTransfers.Install,
                BackgroundTransfers.Profile, pending.Input, pending.Destination), ct);
            if (!Current()) return;
            var manager = new TransferManagerViewModel();
            using var registration = ct.Register(manager.Reset);
            using var detach = ct.Register(route.Detach);
            var replace = false;
            var rows = await route.ReviewInterruptedAsync(manager, pending, async choice =>
            {
                var accepted = await EngineConflictDialog.ReviewAsync(Content.XamlRoot, choice, Current);
                replace = accepted && choice.Replace;
                return accepted;
            }, Current,
                pending.Tree ? new(plan => EngineFolderDialog.ConfirmTreeAsync(Content.XamlRoot, plan)) : null);
            if (_closed || rows.Length == 0) return;
            Notice.Text = _warning = "Keep this window open until each copy starts.";
            var results = await Task.WhenAll(rows.Select(row => row.CompletionTask));
            if (_closed) return;
            Notice.Text = _warning = EngineTransferResult.Summarize(results, rows[0].Sources[0], false, replace).Message;
        }
        finally
        {
            _reviewing = false;
            if (!_closed) SetControls(!_busy && _state is not null);
        }
    }

    private async Task PreserveDamagedReminderAsync(CancellationToken ct)
    {
        var revision = await Task.Run(BackgroundConflict.DamagedRevision, ct);
        if (_closed) return;
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot, Title = "Cannot verify this copy reminder",
            Content = "Set the damaged reminder aside to allow new copy reviews. The original reminder stays in the profile. Check both folders before selecting any files again.",
            PrimaryButtonText = "Set aside", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
        };
        if (await DialogHost.ShowAsync(dialog) == ContentDialogResult.Primary && !_closed)
            await Task.Run(() => BackgroundConflict.PreserveDamaged(revision), ct);
    }
}
