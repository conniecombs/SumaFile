using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.PluginSdk;

namespace SumaFile.IntelligentAutoTagger;

internal static class ModelManager
{
    private static TextBlock Text(string message) => new()
    {
        Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
    };

    // Close the ContentDialog before asking the host to open a picker or confirmation.
    // The host serializes these requests on its UI thread.
    internal static async Task ShowAsync(IPluginHost host, SiglipEngine engine, CancellationToken ct)
    {
        string active = (await host.Settings.GetAsync("model", ct) ?? "").Trim();
        var packs = ModelPacks.Available;
        int index = 0;
        string existing = active, parent = "";
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var body = new StackPanel { Spacing = 12, MaxWidth = 448, Padding = new Thickness(0, 0, 12, 0) };
            body.Children.Add(Text(active.Length == 0 ? "No model configured." : "Current folder\n" + active));
            var action = new ComboBox { Header = "Action", HorizontalAlignment = HorizontalAlignment.Stretch };
            action.Items.Add("Use a local SigLIP 2 pack");
            foreach (var pack in packs)
                action.Items.Add($"Download {pack.Name}  ·  {pack.TotalBytes / 1_000_000d:F1} MB");
            action.Items.Add("Unload from memory");
            action.SelectedIndex = index;
            AutomationProperties.SetName(action, "Model action");
            body.Children.Add(action);
            var folder = new TextBox { PlaceholderText = "Enter a local path or choose Browse" };
            var detail = Text("");
            body.Children.Add(folder);
            body.Children.Add(detail);
            var dialog = new ContentDialog
            {
                Title = "Manage image models", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
                Content = new ScrollViewer
                {
                    Content = body, MaxHeight = 390, HorizontalScrollMode = ScrollMode.Disabled,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
                }
            };

            bool Unload() => index == packs.Count + 1;
            void Remember()
            {
                if (index == 0) existing = folder.Text.Trim();
                else if (!Unload()) parent = folder.Text.Trim();
            }
            void Enable() => dialog.IsPrimaryButtonEnabled = Unload() || !string.IsNullOrWhiteSpace(folder.Text);
            void Update()
            {
                bool offline = index == 0;
                folder.Visibility = Unload() ? Visibility.Collapsed : Visibility.Visible;
                folder.Header = offline ? "Model folder" : "Save inside";
                AutomationProperties.SetName(folder, (string)folder.Header);
                folder.Text = offline ? existing : parent;
                dialog.SecondaryButtonText = Unload() ? "" : "Browse…";
                dialog.PrimaryButtonText = Unload() ? "Unload" : offline ? "Verify and use" : "Download…";
                detail.Text = Unload()
                    ? "Release the cached Windows ML session now. Your files and settings stay in place. The session also closes after five idle minutes."
                    : offline
                        ? "Select a folder with model_quantized.onnx and tokenizer.json. Both files are verified offline before switching."
                        : $"Saves to {packs[index - 1].FolderName} under this folder. Downloads only the model and tokenizer from Hugging Face. Photos stay on this PC.";
                Enable();
            }
            Update();
            action.SelectionChanged += (_, _) =>
            {
                if (action.SelectedIndex < 0) return;
                Remember();
                index = action.SelectedIndex;
                Update();
            };
            folder.TextChanged += (_, _) => Enable();

            var result = await host.Dialogs.ShowDialogAsync(dialog, ct);
            if (result == PluginDialogResult.None) return;
            Remember();
            if (result == PluginDialogResult.Secondary)
            {
                if (await host.Dialogs.PickFolderAsync(ct) is { } selected)
                {
                    if (index == 0) existing = selected;
                    else parent = selected;
                }
                continue;
            }
            if (Unload())
            {
                await Task.Run(() => engine.UnloadAsync(ct), ct);
                host.Dialogs.Notify("The cached image model has been released.", false);
                return;
            }

            var chosen = index == 0 ? null : packs[index - 1];
            if (chosen != null)
            {
                var message = $"Download {chosen.Name} and its tokenizer ({chosen.TotalBytes / 1_000_000d:F1} MB, Apache 2.0) " +
                    $"from huggingface.co to {Path.Combine(parent, chosen.FolderName)} and use this pack?\n\n" +
                    "An existing pack will be verified and reused. Nothing is overwritten. Cancel the download in Transfers.";
                if (!await host.Dialogs.ConfirmAsync("Download image model?", message, "Download and use", ct)) continue;
            }
            if (await ActivateAsync(host, engine, chosen, chosen == null ? existing : parent, ct)) return;
        }
    }

    private static async Task<bool> ActivateAsync(IPluginHost host, SiglipEngine engine, ModelPack? download,
        string path, CancellationToken ct)
    {
        using var job = host.Progress.Begin(download == null ? "Verify image model" : "Download image model");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, job.CancellationToken);
        var token = lifetime.Token;
        try
        {
            var (folder, model) = await Task.Run(async () =>
            {
                if (download == null)
                {
                    var pack = ModelPacks.Identify(path);
                    job.Report(0, pack.TotalBytes, "Checking both SHA-256 hashes");
                    await ModelPacks.VerifyAsync(path, pack, token);
                    return (path, pack);
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromMinutes(30));
                using var http = new HttpClient(new HttpClientHandler { UseCookies = false });
                var installed = await ModelPacks.InstallAsync(http, download, path, job.Report, timeout.Token);
                return (installed, download);
            }, token);
            token.ThrowIfCancellationRequested();
            await Task.Run(() => engine.UnloadAsync(token), token);
            await host.Settings.SetAsync("model", folder, token);
            job.Complete();
            host.Dialogs.Notify($"{model.Name} verified and selected.", false);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            job.Complete();
            ct.ThrowIfCancellationRequested();
            return true;
        }
        catch (Exception ex)
        {
            string message = ex switch
            {
                InvalidDataException => ex.Message,
                FileNotFoundException or DirectoryNotFoundException => "Select a local folder containing both model files.",
                UnauthorizedAccessException => "Access denied. Choose a readable model folder or writable download destination.",
                OperationCanceledException or HttpRequestException => "The download did not complete. Retry or use a local model pack.",
                _ => "Could not activate the model. Check the folder and try again."
            };
            job.Fail(message);
            await host.Dialogs.ShowMessageAsync("Model unavailable", message, ct);
            return false;
        }
    }
}
