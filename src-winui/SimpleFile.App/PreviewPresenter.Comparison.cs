using Microsoft.UI.Xaml.Controls;
using SimpleFile.Ipc;

namespace SimpleFile.App;

internal sealed partial class PreviewPresenter
{
    private async Task ShowComparisonAsync(FileComparison comparison)
    {
        var root = _xamlRoot();
        var view = new FileComparisonView(comparison)
        {
            Width = Math.Clamp(root.Size.Width - 136, 320, 1220),
            Height = Math.Clamp(root.Size.Height - 182, 240, 780),
        };
        var dialog = new ContentDialog
        {
            Title = "Compare files",
            Content = view,
            CloseButtonText = "Close",
            XamlRoot = root,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 1320d;
        await DialogHost.ShowAsync(dialog);
    }
}
