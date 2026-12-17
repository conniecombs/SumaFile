using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.PluginSdk;
using SumaFile.Remote.Model;
using SumaFile.Remote.Views;

namespace SumaFile.Remote;

public sealed partial class RemotePlugin
{
    public const string BrowseCommandId = "plugin:com.sumafile.remote:browse-connection";
    private bool _openingPane;

    internal async Task BrowseAsync(string? id, CancellationToken ct)
    {
        if (_openingPane || _host is not { Panels: IPluginFilePanes panes } host || _backend is not { } backend) return;
        _openingPane = true;
        try
        {
            var profiles = (await backend.ListProfilesAsync(ct)).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
            if (profiles.Count == 0) { OpenManager(null); return; }

            var box = new ComboBox
            {
                Header = "Connection", HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = profiles.Select(p => $"{p.Name}  ·  {p.Protocol.ToUpperInvariant()}").ToArray(),
                SelectedIndex = Math.Max(0, profiles.FindIndex(p => p.Id == id)),
            };
            var detail = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            var secret = new PasswordBox { Header = "Password or passphrase for this session", PlaceholderText = "Use saved credentials" };
            AutomationProperties.SetAutomationId(box, "Remote.PaneProfile");
            AutomationProperties.SetAutomationId(secret, "Remote.PanePassword");
            var warning = new CheckBox { Content = new TextBlock
            {
                Text = "Connect using plain FTP. The server will receive my password and files without encryption.",
                TextWrapping = TextWrapping.Wrap,
            }};
            var dialog = new ContentDialog
            {
                Title = "Open FTP/SFTP in a pane",
                PrimaryButtonText = "Connect",
                SecondaryButtonText = "Manage profiles",
                CloseButtonText = "Cancel",
                Content = new StackPanel
                {
                    Spacing = 10, MinWidth = 300, MaxWidth = 440,
                    Children = { box, detail, secret, warning },
                },
            };
            void Update()
            {
                if (box.SelectedIndex < 0) { dialog.IsPrimaryButtonEnabled = false; return; }
                var current = profiles[box.SelectedIndex];
                detail.Text = RemoteProfileRow.From(current).Description;
                secret.Visibility = current.AuthKind == "anonymous" ? Visibility.Collapsed : Visibility.Visible;
                var insecure = RemoteManagerViewModel.IsInsecureProfile(current);
                warning.Visibility = insecure ? Visibility.Visible : Visibility.Collapsed;
                dialog.IsPrimaryButtonEnabled = !insecure || warning.IsChecked == true;
            }
            box.SelectionChanged += (_, _) => { secret.Password = ""; warning.IsChecked = false; Update(); };
            warning.Checked += (_, _) => Update();
            warning.Unchecked += (_, _) => Update();
            Update();
            var answer = await host.Dialogs.ShowDialogAsync(dialog, ct);
            if (box.SelectedIndex < 0) return;
            var profile = profiles[box.SelectedIndex];
            var password = secret.Password;
            secret.Password = "";
            if (answer == PluginDialogResult.Secondary) { OpenManager(profile.Id); return; }
            if (answer != PluginDialogResult.Primary ||
                (RemoteManagerViewModel.IsInsecureProfile(profile) && warning.IsChecked != true)) return;

            using var operation = host.Progress.Begin($"Connect to {profile.Name}");
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, operation.CancellationToken);
            try
            {
                var session = await RemoteFileSession.ConnectAsync(backend, profile, password.Length == 0 ? null : password,
                    outcome => RemoteHostKeyDialog.AskAsync(host, null, profile, outcome), linked.Token);
                if (session is null) return;
                try { await panes.OpenFilePaneAsync(session, linked.Token); }
                catch { await session.DisposeAsync(); throw; }
                operation.Complete();
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                operation.Fail(exception.Message);
                throw;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { host.Dialogs.Notify($"Cannot open the connection. {exception.Message}", true); }
        finally { _openingPane = false; }
    }
}
