using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

internal static class TransferHoldDialog
{
    internal static async Task<bool> ConfirmAsync(XamlRoot root, string destination,
        Func<CancellationToken, IEnumerable<TransferItemRequest>>? items)
    {
        var body = new StackPanel { Spacing = 12 };
        TextBlock Line(string text)
        {
            var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            body.Children.Add(block);
            return block;
        }
        Line("A file may already be at its destination. Check the originals and copies. Keep partial files and recovery records.");
        Line(destination);
        Line("Only the original destination folder can release the hold. Use the same drive letter or share path.");
        Line(items is null ? "No saved list of files is available. Check both folders manually."
            : "The optional SHA-256 check reads one pair at a time at the requested paths. It skips links and offline files. "
                + "Check any renamed files, metadata and additional streams separately.");
        var compare = new Button { Content = "Compare file contents" };
        if (items is not null) body.Children.Add(compare);
        var status = Line("");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var details = Line("");
        Line("Releasing the hold allows new writes here. It does not start this transfer or delete any files.");
        var dialog = new ContentDialog
        {
            Title = "Have you checked both folders?",
            Content = new ScrollViewer { Content = body, MaxHeight = Math.Clamp(root.Size.Height - 240, 180, 510) },
            PrimaryButtonText = "I checked both folders",
            CloseButtonText = "Keep on hold",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = root,
        };
        var closed = false;
        CancellationTokenSource? running = null;
        dialog.Closed += (_, _) => { closed = true; running?.Cancel(); };
        compare.Click += async (_, _) =>
        {
            if (items is null) return;
            if (running is not null)
            {
                running.Cancel();
                compare.IsEnabled = false;
                status.Text = "Stopping after the current read…";
                return;
            }

            using var cancellation = new CancellationTokenSource();
            running = cancellation;
            dialog.IsPrimaryButtonEnabled = false;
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
                await Task.Run(() => check.Compare(items(token)), token);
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
                    dialog.IsPrimaryButtonEnabled = true;
                    compare.IsEnabled = true;
                    compare.Content = "Compare again";
                }
            }
        };
        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary) return false;
        // Validate every saved queue checksum before releasing the hold,
        // without opening the selected files or retaining the whole job.
        if (items is not null) await Task.Run(() => items(CancellationToken.None).LongCount());
        return true;
    }
}
