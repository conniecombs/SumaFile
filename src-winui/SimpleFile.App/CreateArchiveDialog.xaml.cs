using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class CreateArchiveDialog : ContentDialog
{
    private string[] _selectedPaths = Array.Empty<string>();
    private string[] _selectedNames = Array.Empty<string>();
    private bool _isInitialized = false;

    public string ArchiveName
    {
        get => ArchivePaths.OutputFileName(NameInput.Text, ArchiveFormat) ?? "";
        set { NameInput.Text = value; CheckName(); }
    }

    public string ArchiveFormat
    {
        get
        {
            if (FormatCombo.SelectedItem is ComboBoxItem item && item.Tag != null)
                return item.Tag.ToString()!;
            return "zip";
        }
        set
        {
            var item = FormatCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag?.ToString() == value);
            if (item != null)
                FormatCombo.SelectedItem = item;
        }
    }

    public string[] SelectedPaths
    {
        get => _selectedPaths;
        set => _selectedPaths = value;
    }

    public string[] SelectedNames
    {
        get => _selectedNames;
        set
        {
            _selectedNames = value;
            FilesList.ItemsSource = _selectedNames;
            Selection.Text = _selectedNames.Length == 1 ? "1 selected item" : $"{_selectedNames.Length:N0} selected items";

            if (!_isInitialized && _selectedNames.Length > 0)
            {
                string baseName = _selectedNames.Length == 1 ? _selectedNames[0] : "Archive";
                NameInput.Text = ArchivePaths.WithArchiveExtension(ArchivePaths.ExtractFolderName(baseName), ArchiveFormat);
                _isInitialized = true;
            }
        }
    }

    private string _directory = "";
    public string TargetDirectory
    {
        get => _directory;
        set { _directory = value; CheckName(); }
    }

    public string? CompressionPreset => (Compression.SelectedItem as ComboBoxItem)?.Tag as string;

    public CreateArchiveDialog()
    {
        InitializeComponent();
        SetArchiveFormats(DefaultCreateFormats());
        PrimaryButtonClick += (_, args) =>
        {
            CheckName();
            args.Cancel = !IsPrimaryButtonEnabled;
        };
        Loaded += (_, _) =>
        {
            Body.Width = Math.Clamp(XamlRoot.Size.Width - 135, 292, 525);
            CheckName();
            NameInput.Focus(FocusState.Programmatic);
            NameInput.Select(0, Math.Max(0, NameInput.Text.Length - ArchivePaths.ExtensionForFormat(ArchiveFormat).Length));
        };
    }

    public void SetArchiveFormats(System.Collections.Generic.IEnumerable<ArchiveFormatCapability> capabilities)
    {
        var selectedFormat = ArchiveFormat;
        FormatCombo.Items.Clear();

        foreach (var capability in capabilities.Where(format => format.CanCreate))
        {
            var tag = NormalizeArchiveFormat(capability.Format);
            FormatCombo.Items.Add(new ComboBoxItem
            {
                Content = ArchiveFormatLabel(tag, capability.Extension),
                Tag = tag,
            });
        }

        if (FormatCombo.Items.Count == 0)
        {
            foreach (var capability in DefaultCreateFormats())
            {
                FormatCombo.Items.Add(new ComboBoxItem
                {
                    Content = ArchiveFormatLabel(capability.Format, capability.Extension),
                    Tag = capability.Format,
                });
            }
        }

        FormatCombo.SelectedIndex = 0;
        ArchiveFormat = selectedFormat;
        SetCompressionOptions();
    }

    private void OnFormatChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Compression is null) return;
        SetCompressionOptions();
        if (!_isInitialized) return;
        if (AdvancedRename.IsValidFileName(NameInput.Text))
            NameInput.Text = ArchivePaths.WithArchiveExtension(NameInput.Text, ArchiveFormat);
        CheckName();
    }

    private void SetCompressionOptions()
    {
        var previous = CompressionPreset;
        Compression.Items.Clear();
        Compression.IsEnabled = ArchiveFormat is "zip" or "tar.gz" or "tgz";
        LinkNote.Visibility = ArchiveFormat is "zip" or "tar" or "tar.gz" or "tgz" ? Visibility.Visible : Visibility.Collapsed;
        if (Compression.IsEnabled)
        {
            Compression.Items.Add(new ComboBoxItem { Content = "Balanced", Tag = "balanced" });
            Compression.Items.Add(new ComboBoxItem { Content = "Fast", Tag = "fast" });
            Compression.Items.Add(new ComboBoxItem { Content = "Smaller size", Tag = "small" });
            if (ArchiveFormat == "zip") Compression.Items.Add(new ComboBoxItem { Content = "Store without compression", Tag = "store" });
        }
        else
        {
            Compression.Items.Add(new ComboBoxItem { Content = ArchiveFormat == "tar" ? "No compression" : "Plugin default" });
        }
        Compression.SelectedItem = Compression.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag as string == previous) ?? Compression.Items[0];
    }

    private void OnNameChanged(TextBox sender, TextBoxTextChangingEventArgs e) => CheckName();

    private void CheckName()
    {
        if (Output is null || Problem is null || FormatCombo is null) return;
        var name = ArchiveName;
        var valid = name.Length != 0;
        IsPrimaryButtonEnabled = valid && _selectedNames.Length != 0 && TargetDirectory.Length != 0;
        Output.Text = valid ? System.IO.Path.Combine(TargetDirectory, name) : "";
        ToolTipService.SetToolTip(Output, Output.Text);
        Problem.IsOpen = !valid && NameInput.Text.Length > 0;
        Problem.Message = "Use a valid Windows file name without a folder path.";
    }

    private static ArchiveFormatCapability[] DefaultCreateFormats() =>
    [
        // The built-in formats only: 7z needs its plugin, so it is offered only when the service reports it.
        new() { Format = "zip", Extension = ".zip", CanCreate = true },
        new() { Format = "tar", Extension = ".tar", CanCreate = true },
        new() { Format = "tar.gz", Extension = ".tar.gz", CanCreate = true },
    ];

    private static string NormalizeArchiveFormat(string value) =>
        value.Trim().TrimStart('.').ToLowerInvariant();

    private static string ArchiveFormatLabel(string format, string extension) =>
        format switch
        {
            "zip" => "ZIP (.zip)",
            "7z" => "7-Zip (.7z)",
            "tar" => "TAR (.tar)",
            "tar.gz" or "tgz" => "TAR.GZ (.tar.gz)",
            _ => string.IsNullOrWhiteSpace(extension)
                ? format.ToUpperInvariant()
                : $"{format.ToUpperInvariant()} ({extension})",
        };
}
