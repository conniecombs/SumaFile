using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

/// <summary>Measure with the current font and text scale. The full path stays on the actual command or editor.</summary>
internal static class PathCaptionView
{
    internal static string Fit(string text, double width, double fontSize)
    {
        if (width <= 0 || !Path.IsPathFullyQualified(text)) return text;
        return PathCaption.Fit(text, width - 2, Measure(fontSize));
    }

    internal static Func<string, double> Measure(double fontSize)
    {
        var sample = new TextBlock { FontSize = fontSize, TextWrapping = TextWrapping.NoWrap };
        var available = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
        return candidate =>
        {
            sample.Text = candidate;
            sample.Measure(available);
            return sample.DesiredSize.Width;
        };
    }

    internal static void Attach(TextBlock label, string text, double maxEm)
    {
        label.Text = text;
        if (!Path.IsPathFullyQualified(text)) return;
        label.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width != e.PreviousSize.Width)
                label.Text = Fit(text, Math.Min(e.NewSize.Width, label.FontSize * maxEm), label.FontSize);
        };
    }
}
