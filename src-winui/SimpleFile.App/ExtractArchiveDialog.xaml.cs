using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class ExtractArchiveDialog : ContentDialog
{
    private ArchiveInfo? _archiveData;
    private string _customDirectory = "";
    private string _destination = "";
    private bool _canExtract;
    private string _baseDirectory = "";

    public ArchiveInfo? ArchiveData
    {
        get => _archiveData;
        set
        {
            _archiveData = value;
            UpdateUi();
        }
    }

    public string Destination
    {
        get => _destination;
        set
        {
            _destination = value;
            DestinationText.Text = string.IsNullOrEmpty(_destination) ? "Choose a destination to continue" : _destination;
            ToolTipService.SetToolTip(DestinationText, _destination);
            IsPrimaryButtonEnabled = _canExtract && !string.IsNullOrWhiteSpace(_destination);
        }
    }

    public string SelectedExtractMode { get; private set; } = "here";

    public Func<string?, Task<string?>>? BrowseFolderAsync { get; set; }

    public void SetBaseDirectory(string dir)
    {
        _baseDirectory = dir;
        UpdateDestinationPreview();
    }

    public ExtractArchiveDialog()
    {
        InitializeComponent();
        IsPrimaryButtonEnabled = false;
        Loaded += (_, _) => Body.Width = Math.Clamp(XamlRoot.Size.Width - 135, 290, 430);
    }

    private void UpdateUi()
    {
        if (_archiveData == null) return;

        ArchiveNameText.Text = System.IO.Path.GetFileName(_archiveData.Path);

        var review = new ArchiveReview(_archiveData);
        ContentsText.Text = review.Contents;
        _canExtract = review.CanExtract;
        WarningBar.IsOpen = review.NeedsReview;
        WarningBar.Severity = review.CanExtract ? InfoBarSeverity.Informational : InfoBarSeverity.Warning;
        WarningBar.Message = review.Notice;

        RadioSubfolder.Content = $"Extract to {ArchivePaths.ExtractFolderName(_archiveData.Path)}/";
        UpdateDestinationPreview();
    }

    private void OnRadioChecked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag != null)
        {
            SelectedExtractMode = rb.Tag.ToString()!;
            if (BrowseButton != null)
                BrowseButton.IsEnabled = SelectedExtractMode == "custom";

            UpdateDestinationPreview();
        }
    }

    private void UpdateDestinationPreview()
    {
        if (string.IsNullOrEmpty(_baseDirectory) && SelectedExtractMode != "custom") return;

        if (SelectedExtractMode == "here")
        {
            Destination = _baseDirectory;
        }
        else if (SelectedExtractMode == "subfolder" && _archiveData != null)
        {
            Destination = System.IO.Path.Combine(_baseDirectory, ArchivePaths.ExtractFolderName(_archiveData.Path));
        }
        else if (SelectedExtractMode == "custom") Destination = _customDirectory;
    }

    private async void OnBrowseClicked(object sender, RoutedEventArgs e)
    {
        if (BrowseFolderAsync is null)
        {
            return;
        }

        BrowseButton.IsEnabled = false;
        try
        {
            var picked = await BrowseFolderAsync(string.IsNullOrWhiteSpace(Destination) ? _baseDirectory : Destination);
            if (!string.IsNullOrWhiteSpace(picked))
            {
                _customDirectory = picked;
                UpdateDestinationPreview();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            WarningBar.Severity = InfoBarSeverity.Error;
            WarningBar.Message = exception.Message;
            WarningBar.IsOpen = true;
        }
        finally
        {
            BrowseButton.IsEnabled = SelectedExtractMode == "custom";
        }
    }

}
