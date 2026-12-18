using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

internal static class TransferHoldDialog
{
    // Optional, read-only comparison for jobs from older versions. No service marker,
    // queue transition or transfer is involved, even when every file matches.
    internal static async Task ShowComparisonAsync(XamlRoot root, TransferQueueStore store, SavedTransfer saved)
    {
        IEnumerable<TransferItemRequest> Items(CancellationToken token)
        {
            using var ticket = store.Claim(saved.Id, saved);
            foreach (var item in ticket.ReviewItems(token)) yield return item;
        }

        var body = new StackPanel { Spacing = 12 };
        TextBlock Line(string text)
        {
            var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            body.Children.Add(block);
            return block;
        }
        Line(saved.Destination);
        Line("The optional SHA-256 check reads one pair at a time at the saved paths. It skips links and offline files. "
            + "Check renamed files, metadata and additional streams separately. No files will be changed.");
        var compare = new Button { Content = "Compare file contents" };
        body.Children.Add(compare);
        var status = Line("");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var details = Line("");
        var dialog = new ContentDialog
        {
            Title = "Compare saved files",
            Content = new ScrollViewer { Content = body, MaxHeight = Math.Clamp(root.Size.Height - 240, 180, 510) },
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = root,
        };
        var closed = false;
        CancellationTokenSource? running = null;
        dialog.Closed += (_, _) => { closed = true; running?.Cancel(); };
        compare.Click += async (_, _) =>
        {
            if (running is not null)
            {
                running.Cancel();
                compare.IsEnabled = false;
                status.Text = "Stopping after the current read…";
                return;
            }

            using var cancellation = new CancellationTokenSource();
            running = cancellation;
            compare.Content = "Stop checking";
            details.Text = "";
            status.Text = "Checking file contents…";
            var token = cancellation.Token;
            var check = new TransferHoldCheck(token, new Progress<string>(update =>
            {
                if (!closed && !token.IsCancellationRequested && running == cancellation)
                    status.Text = update;
            }));
            try
            {
                await Task.Run(() => check.Compare(Items(token)), token);
                if (closed) return;
                status.Text = check.Summary;
                if (check.Examples.Count > 0)
                    details.Text = "Examples to review\n" + string.Join("\n", check.Examples);
            }
            catch (OperationCanceledException)
            {
                if (!closed) status.Text = "Stopped. Partial results only. " + check.Counts;
            }
            catch (Exception error)
            {
                if (!closed) status.Text = $"Check incomplete. {error.Message}";
            }
            finally
            {
                running = null;
                if (!closed)
                {
                    compare.IsEnabled = true;
                    compare.Content = "Compare again";
                }
            }
        };
        await DialogHost.ShowAsync(dialog);
    }
}
