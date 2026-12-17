using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class PasteDocumentDialog : ContentDialog
{
    private readonly ClipboardDocument _source;
    private readonly string _folder;
    private bool _ready;
    private bool _saving;
    internal SavedDocument? Saved { get; private set; }
    private DocumentEncoding Format => (DocumentEncoding)FormatChoice.SelectedIndex;
    private DocumentBreaks Breaks => (DocumentBreaks)Endings.SelectedIndex;

    internal PasteDocumentDialog(XamlRoot root, ClipboardDocument source, string folder, ImageSource? preview)
    {
        _source = source;
        _folder = folder;
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 112, 312, 428);
        Body.MaxHeight = Math.Max(250, root.Size.Height - 208);
        Destination.Text = folder;
        Heading.Text = source.Kind;
        FormatChoice.SelectedIndex = Endings.SelectedIndex = 0;
        FileName.Text = $"{source.Kind} {DateTime.Now:yyyy-MM-dd HHmmss}{source.Extension}";
        if (preview is not null)
        {
            Picture.Source = preview;
            Picture.Visibility = Visibility.Visible;
            Options.Visibility = Snippet.Visibility = Visibility.Collapsed;
        }
        else Sample.Text = source.Preview;
        Opened += (_, _) =>
        {
            FileName.Focus(FocusState.Programmatic);
            FileName.Select(0, FileName.Text.Length - source.Extension.Length);
        };
        _ready = true;
        Update();
    }

    private void Changed(object sender, RoutedEventArgs e) => Update();

    private void Update()
    {
        if (!_ready || _saving) return;
        var size = _source.Size(Format, Breaks);
        Size.Text = $"{_source.Summary}   ·   {EntryPresentation.FormatFileSize((ulong)size)}";
        ToolTipService.SetToolTip(Size, $"{size:N0} bytes");
        try
        {
            var name = _source.FileName(FileName.Text);
            Hint.Text = name == FileName.Text ? "Existing files will be left in place." : $"Will save as {name}";
            Problem.Visibility = Visibility.Collapsed;
            IsPrimaryButtonEnabled = true;
        }
        catch (InvalidDataException error) { ShowProblem(error.Message); }
    }

    private void ShowProblem(string message)
    {
        IsPrimaryButtonEnabled = false;
        Hint.Text = "";
        Problem.Text = message;
        Problem.Visibility = Visibility.Visible;
    }

    private async void Save(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (_saving || !IsPrimaryButtonEnabled) return;
        var deferral = args.GetDeferral();
        try
        {
            var name = FileName.Text;
            var format = Format;
            var endings = Breaks;
            _saving = true;
            FileName.IsEnabled = Options.IsHitTestVisible = IsPrimaryButtonEnabled = false;
            FormatChoice.IsEnabled = Endings.IsEnabled = false;
            PrimaryButtonText = "Saving…";
            Saved = await Task.Run(() => _source.Save(_folder, name, format, endings));
            args.Cancel = false;
        }
        catch (Exception error)
        {
            ShowProblem(error.Message);
            IsPrimaryButtonEnabled = true;
        }
        finally
        {
            PrimaryButtonText = "Save";
            FileName.IsEnabled = Options.IsHitTestVisible = FormatChoice.IsEnabled = Endings.IsEnabled = true;
            _saving = false;
            deferral.Complete();
        }
    }
}
