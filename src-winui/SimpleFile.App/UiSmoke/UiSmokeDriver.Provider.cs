#if DEBUG
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.PluginHost.Contributions;
using SimpleFile.PluginSdk;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeConnectionPaneAsync(string root, List<object> results, Func<string, Task> checkpoint)
    {
        var server = SmokeRemoteServerInfo();
        var protocol = Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_CONNECTION")!;
        var workspace = _session.Workspace!;
        var local = Directory.CreateDirectory(Path.Combine(root, "Projects")).FullName;
        var source = Path.Combine(local, "Café - Product photos.txt");
        var localReceive = Directory.CreateDirectory(Path.Combine(local, "Downloads")).FullName;
        var remoteFile = Path.Combine(server.Root, Path.GetFileName(source));
        var random = new Random(87);
        byte[] payload = new byte[512 * 1024];
        random.NextBytes(payload);
        await File.WriteAllBytesAsync(source, payload);
        await File.WriteAllTextAsync(Path.Combine(local, "Notes.txt"), "Sample");
        Directory.CreateDirectory(Path.Combine(local, "Originals"));
        Directory.CreateDirectory(Path.Combine(server.Root, "Studio"));
        var catalog = Directory.CreateDirectory(Path.Combine(server.Root, "Catalog")).FullName;
        const int batchCount = 48;
        var samples = Enumerable.Range(0, batchCount).ToDictionary(i => $"Proof {i:D2}.txt", i => $"Photo {i} – sample ✓");
        foreach (var (name, text) in samples) await File.WriteAllTextAsync(Path.Combine(catalog, name), text);
        await File.WriteAllTextAsync(Path.Combine(server.Root, "Read me.txt"), "hello");
        workspace.Settings.PreviewVisible = false;
        workspace.Settings.SidebarVisible = false;
        _layout.ApplySidebarLayout();
        _preview.ApplyPreviewVisibility();
        await workspace.NavigatePaneAsync(PaneId.Primary, local);
        _session.SyncFromWorkspace();
        _selection.SelectRow(PaneId.Primary, source, replaceSelection: true);
        await checkpoint("connection-choose");
        var command = _commands.RunAppCommandAsync("plugin:com.sumafile.remote:browse-connection");
        var picker = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Open FTP/SFTP in a pane");
        var password = SmokeFindById<PasswordBox>(picker, "Remote.PanePassword")!;
        password.Password = server.Password;
        if (protocol == "ftp") SmokeDescendants<CheckBox>(picker).First().IsChecked = true;
        await checkpoint("connection-connect");
        SmokeInvoke(SmokeDescendants<Button>(picker).First(b => b.Name == "PrimaryButton"));
        await command.WaitAsync(TimeSpan.FromSeconds(20));
        await SmokeWaitAsync(() => _navigation.ActiveProvider is { Working: false }, "connected pane");
        var pane = _navigation.ActiveProvider!;
        SmokeAssert(pane.Session.Protocol.Equals(protocol, StringComparison.OrdinalIgnoreCase), "Unexpected protocol");
        SmokeAssert(pane.Session.Insecure == (protocol == "ftp"), "Wrong transport indicator");
        var files = pane.FileList;
        ProviderFileRow Row(string name) => files.Items.OfType<ProviderFileRow>().Single(r => r.Entry.Name == name);
        files.SelectedItem = Row("Studio");
        pane.Shortcut("file.open");
        await SmokeWaitAsync(() => !pane.Working && pane.CurrentPath == "/Studio", "subfolder open");
        pane.Shortcut("nav.back");
        await SmokeWaitAsync(() => !pane.Working && pane.CurrentPath == "/", "parent folder");
        await checkpoint("connection-upload");
        _selection.SelectRow(PaneId.Primary, source, replaceSelection: true);
        await Task.Delay(100);
        SmokeAssert(_navigation.ProviderLocalSelection.SequenceEqual([source]), "The local selection changed when browsing the server.");
        var upload = _commands.RunAppCommandAsync("copy-to-pane");
        var confirmUpload = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Upload files");
        SmokeInvoke(SmokeDescendants<Button>(confirmUpload).First(b => b.Name == "PrimaryButton"));
        await upload.WaitAsync(TimeSpan.FromSeconds(30));
        SmokeAssert(File.Exists(remoteFile) && File.ReadAllBytes(remoteFile).SequenceEqual(payload), "Upload mismatch.");
        files.SelectedItem = Row(Path.GetFileName(source));
        await Task.Delay(260);
        await SmokeCaptureAsync(_layout.RootGrid, Path.Combine(root, "connection-pane.png"));
        await checkpoint("connection-download");
        var download = pane.DownloadAsync(localReceive, [Row(Path.GetFileName(source)).Entry.Path]);
        var confirmDownload = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Download files");
        SmokeInvoke(SmokeDescendants<Button>(confirmDownload).First(b => b.Name == "PrimaryButton"));
        await download.WaitAsync(TimeSpan.FromSeconds(30));
        var received = Path.Combine(localReceive, Path.GetFileName(source));
        SmokeAssert(File.Exists(received) && File.ReadAllBytes(received).SequenceEqual(payload), "Download mismatch.");
        await checkpoint("connection-conflict");
        await File.WriteAllTextAsync(received, "changed here");
        var duplicate = pane.DownloadAsync(localReceive, [Row(Path.GetFileName(source)).Entry.Path]);
        var conflict = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Download files");
        var policy = SmokeDescendants<ComboBox>(conflict).First(b => AutomationProperties.GetName(b) == "When a file exists");
        policy.SelectedIndex = (int)PluginFileConflict.Replace;
        SmokeAssert(!conflict.IsPrimaryButtonEnabled, "Replacement missing approval.");
        policy.SelectedIndex = (int)PluginFileConflict.KeepBoth;
        SmokeInvoke(SmokeDescendants<Button>(conflict).First(b => b.Name == "PrimaryButton"));
        await duplicate.WaitAsync(TimeSpan.FromSeconds(30));
        SmokeAssert(File.ReadAllText(received) == "changed here" && Directory.GetFiles(localReceive).Length == 2
            && Directory.GetFiles(localReceive).Any(file => File.ReadAllBytes(file).SequenceEqual(payload)), "Keep both changed the original.");
        await checkpoint("connection-selection");
        files.SelectedItem = Row("Catalog");
        pane.Shortcut("file.open");
        await SmokeWaitAsync(() => !pane.Working && pane.CurrentPath == "/Catalog", "catalog listing");
        var picks = files.Items.OfType<ProviderFileRow>().Where(row => samples.ContainsKey(row.Entry.Name))
            .Select(row => row.Entry.Path).ToArray();
        SmokeAssert(picks.Length == batchCount, "The catalog has missing entries.");
        var commandLog = Path.Combine(root, "ftp-commands.txt");
        var baseline = protocol == "ftp" ? File.ReadAllLines(commandLog).Length : 0;
        var batchRoot = Directory.CreateDirectory(Path.Combine(localReceive, "Proofs")).FullName;
        var selected = pane.DownloadAsync(batchRoot, picks);
        var selection = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Download files");
        await Task.Delay(300);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        SmokeInvoke(SmokeDescendants<Button>(selection).First(b => b.Name == "PrimaryButton"));
        await selected.WaitAsync(TimeSpan.FromSeconds(75));
        watch.Stop();
        SmokeAssert(Directory.GetFiles(batchRoot).Length == batchCount, "Incomplete selection download.");
        foreach (var (name, text) in samples)
            SmokeAssert(await File.ReadAllTextAsync(Path.Combine(batchRoot, name)) == text, $"Incorrect content of {name}.");
        string[] commands = protocol == "ftp" ? File.ReadAllLines(commandLog).Skip(baseline).ToArray() : [];
        var lookups = commands.Count(c => c == "MLST");
        var listings = commands.Count(c => c == "MLSD");
        var reads = commands.Count(c => c == "RETR");
        if (protocol == "ftp")
            SmokeAssert(lookups == batchCount && listings == 1 && reads == batchCount,
                $"Expected a shared listing and a check for each read, saw {lookups} MLST, {listings} MLSD, {reads} RETR.");
        results.Add(new { scenario = "selected-download", protocol, files = batchCount, ms = watch.Elapsed.TotalMilliseconds,
            lookups, listings, reads, passed = true });
        pane.Shortcut("nav.back");
        await SmokeWaitAsync(() => !pane.Working && pane.CurrentPath == "/", "return from catalog");
        await checkpoint("connection-operations");
        var newFolder = $"Review {Guid.NewGuid():N}";
        var renamed = newFolder + " done";
        async Task ChangeName(string commandId, string title, string text)
        {
            pane.Shortcut(commandId);
            var edit = await SmokeOpenDialogAsync(_window.Content.XamlRoot, title);
            ((TextBox)edit.Content).Text = text;
            await Task.Delay(320);
            SmokeInvoke(SmokeDescendants<Button>(edit).First(b => b.Name == "PrimaryButton"));
            await SmokeWaitAsync(() => !pane.Working, title);
            SmokeAssert(Directory.Exists(Path.Combine(server.Root, text)), title + " did not change the server.");
        }
        await ChangeName("file.newFolder", "New folder on server", newFolder);
        files.SelectedItem = Row(newFolder);
        await ChangeName("file.rename", "Rename on server", renamed);
        files.SelectedItem = Row(renamed);
        pane.Shortcut("file.delete.trash");
        var remove = await SmokeOpenDialogAsync(_window.Content.XamlRoot, $"Delete from {pane.Session.Name}?");
        await Task.Delay(290);
        remove.Hide();
        await SmokeWaitAsync(() => !pane.Working, "cancel remote delete");
        SmokeAssert(Directory.Exists(Path.Combine(server.Root, renamed)), "Cancelled delete removed the folder.");
        files.SelectedItem = Row(renamed);
        pane.Shortcut("file.delete.permanent");
        remove = await SmokeOpenDialogAsync(_window.Content.XamlRoot, $"Delete from {pane.Session.Name}?");
        SmokeInvoke(SmokeDescendants<Button>(remove).First(b => b.Name == "PrimaryButton"));
        await SmokeWaitAsync(() => !pane.Working, "delete server folder");
        SmokeAssert(!Directory.Exists(Path.Combine(server.Root, renamed)), "Server folder was not removed.");
        SmokeAssertDialogsShowTheirControls();
        await _navigation.CloseProviderPaneAsync(pane);
        SmokeAssert(_navigation.ActiveProvider is null && workspace.Active.Path == local, "Local pane did not survive disconnect.");
        results.Add(new { scenario = "connected-main-pane", protocol, bytes = payload.Length, passed = true });
    }
}
#endif
