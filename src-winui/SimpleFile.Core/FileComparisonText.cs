using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>The words of a file comparison's result.</summary>
public static class FileComparisonText
{
    /// <summary>
    /// What a comparison of two text files says above its rows. Lines are compared without their endings, so
    /// files can differ with every line the same: that is said, not shown as no change at all.
    /// </summary>
    public static string TextSummary(FileComparison comparison)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        if (comparison.Identical) return "Files are identical.";
        return comparison is { Added: 0, Removed: 0, Changed: 0 }
            ? "The lines are the same. The files differ only in line endings, a final newline or encoding."
            : $"{comparison.Added} added, {comparison.Removed} removed, {comparison.Changed} changed";
    }
}
