using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace SimpleFile.App;

internal static class VisualDescendants
{
    internal static T? Find<T>(DependencyObject root) where T : class
    {
        if (root is T match)
        {
            return match;
        }

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var found = Find<T>(VisualTreeHelper.GetChild(root, index));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }
}
