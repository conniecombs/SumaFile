using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal static class FolderTransferDialogs
{
    internal static async Task<string?> AskForPackNameAsync(XamlRoot root)
    {
        var input = new TextBox { PlaceholderText = "Folder name" };
        var dialog = new ContentDialog
        {
            Title = "Pack into Folder",
            Content = input,
            PrimaryButtonText = "Pack",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = root,
        };
        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(input.Text))
        {
            return null;
        }

        return input.Text.Trim();
    }

    /// <summary>
    /// Asks what to do with the items whose names are taken: the folder's name in front, a number, or leaving
    /// them where they are. Null when the dialog is closed any other way than with Unpack.
    /// </summary>
    internal static async Task<UnpackCollisionAnswer?> AskAboutUnpackCollisionsAsync(
        XamlRoot root, int folders, UnpackCollisions collisions)
    {
        var (dialog, answers) = BuildUnpackQuestion(root, folders, collisions);
        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return null;
        }

        return UnpackAnswerOf(answers);
    }

    /// <summary>The question, with the three answers and the first of them selected. The UI smoke shows it too.</summary>
    private static (ContentDialog Dialog, RadioButtons Answers) BuildUnpackQuestion(
        XamlRoot root, int folders, UnpackCollisions collisions)
    {
        var options = new RadioButtons();
        // The group is read with the question, and each answer with its words and its example: a radio button
        // whose content is a panel has no name of its own for a screen reader.
        AutomationProperties.SetName(options, UnpackText.Question(collisions));
        foreach (var answer in Enum.GetValues<UnpackCollisionAnswer>())
        {
            // The example goes below the words, so a long name is cut at the dialog's edge, not pushed past it.
            var label = new StackPanel { Orientation = Orientation.Vertical, Spacing = 2 };
            label.Children.Add(new TextBlock { Text = UnpackText.OptionLabel(answer) });
            var example = UnpackText.OptionExample(answer, collisions);
            if (example.Length > 0)
            {
                label.Children.Add(new TextBlock
                {
                    Text = example,
                    Opacity = 0.7,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }

            var option = new RadioButton { Content = label };
            AutomationProperties.SetName(option, UnpackText.OptionSpoken(answer, collisions));
            ToolTipService.SetToolTip(option, UnpackText.OptionSpoken(answer, collisions));
            options.Items.Add(option);
        }

        // The first answer, the folder's name in front, is the one the question exists for.
        options.SelectedIndex = 0;
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock { Text = UnpackText.Question(collisions), TextWrapping = TextWrapping.Wrap });
        content.Children.Add(options);
        var dialog = new ContentDialog
        {
            Title = UnpackText.Title(folders),
            Content = content,
            PrimaryButtonText = "Unpack",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = root,
        };
        return (dialog, options);
    }

    /// <summary>The answer that is selected, in the order the answers are shown.</summary>
    private static UnpackCollisionAnswer? UnpackAnswerOf(RadioButtons answers)
    {
        var all = Enum.GetValues<UnpackCollisionAnswer>();
        var chosen = answers.SelectedIndex;
        return chosen >= 0 && chosen < all.Length ? all[chosen] : null;
    }
}
