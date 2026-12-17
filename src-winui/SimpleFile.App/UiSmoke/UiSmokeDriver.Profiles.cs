#if DEBUG
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeImportProfileAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var folder = workspace.Primary.Path;
        var active = workspace.ActiveProfileId;
        var profile = WorkspaceProfileTemplates.Find(WorkspaceProfileTemplates.TransferId, folder)!;
        profile.Name = "Editorial layout";
        var file = Path.Combine(root, "Editorial layout.json");
        await File.WriteAllTextAsync(file, ProfileTransfer.Export(profile, true));
        var import = _tools.ProfilePresenter.ReviewWorkspaceImportAsync(file);
        var review = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Import workspace profile");
        var keepLocations = SmokeDescendants<CheckBox>(review).Single();
        SmokeAssert(keepLocations.IsChecked == false && SmokeDescendants<TextBox>(review).Any(t => t.Text.Contains(folder)),
            "The import did not offer a review of tab locations.");
        await Task.Delay(180);
        await SmokeCaptureAsync(review, Path.Combine(root, "import-profile.png"));
        SmokeInvoke(SmokeDescendants<Button>(review).First(b => b.Name == "PrimaryButton"));
        var saved = await import ?? throw new InvalidOperationException("Profile import was cancelled.");
        try
        {
            SmokeAssert(workspace.Primary.Path == folder && workspace.ActiveProfileId == active
                && profile.Id != saved.Id && ProfileTransfer.Locations(saved).Count == 0
                && saved.Layout.DualPaneEnabled && !saved.IsBuiltIn, "Profile import opened a folder or lost its layout.");
            var showing = _commands.RunAppCommandAsync("profile-manage");
            var manager = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Workspace profiles");
            await SmokeWaitAsync(() => SmokeDescendants<Button>(manager).Any(button => button.Content as string == "Import")
                && SmokeDescendants<TextBlock>(manager).Any(t => t.Text.Contains("Editorial layout")), "profile manager with new profile");
            await Task.Delay(180);
            await SmokeCaptureAsync(manager, Path.Combine(root, "profiles.png"));
            SmokeCloseDialog(manager);
            await showing;
            results.Add(new { scenario = "profile-import", openedLocations = 0, exportedPaths = 1, layoutOnly = true });
        }
        finally { await workspace.DeleteWorkspaceProfileAsync(saved.Id); }
    }
}
#endif
