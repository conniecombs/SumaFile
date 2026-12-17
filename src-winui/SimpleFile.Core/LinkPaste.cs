using SimpleFile.Ipc;
using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.Core;

/// <summary>A link Paste as would make: its request, whether its name is taken, and why it cannot be made, if it cannot.</summary>
public sealed record PlannedLink(LinkRequest Request, bool NameTaken, string? Refusal);

/// <summary>Paste as: which kinds of link fit what was copied, and what each link is called.</summary>
public static class LinkPaste
{
    /// <summary>
    /// Why the Paste as item for <paramref name="kind"/> (<c>hard</c>, <c>symbolic</c>, <c>junction</c>) fits none of the
    /// copied items, or null when it fits at least one. <paramref name="sourceIsFolder"/> is null when it is not known which
    /// items are folders (they were copied in another program); nothing is ruled out for that then.
    /// </summary>
    public static string? MenuReason(
        string kind,
        ClipboardOperation operation,
        IReadOnlyList<string> sources,
        IReadOnlyList<bool>? sourceIsFolder,
        string destination,
        Func<string, DriveInfo?> driveFor)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(driveFor);
        if (operation == ClipboardOperation.Cut)
        {
            return "Paste as needs copied items, not cut ones";
        }

        if (sources.Count == 0)
        {
            return null;
        }

        bool Known(int index) => sourceIsFolder is not null && index < sourceIsFolder.Count;
        var files = sources.Where((_, index) => !Known(index) || !sourceIsFolder![index]).ToList();
        var folders = sources.Where((_, index) => !Known(index) || sourceIsFolder![index]).ToList();
        switch (kind)
        {
            case "hard":
            {
                if (files.Count == 0)
                {
                    return "Hard links are for files";
                }

                var here = DriveKey(destination);
                if (here is null || !files.Any(file => string.Equals(DriveKey(file), here, StringComparison.OrdinalIgnoreCase)))
                {
                    return "Hard links are for files on the same drive";
                }

                var fileSystem = driveFor(destination)?.FileSystem;
                return string.IsNullOrEmpty(fileSystem) || string.Equals(fileSystem, "NTFS", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : "Hard links need an NTFS drive";
            }

            case "junction":
                if (folders.Count == 0)
                {
                    return "Junctions are for folders";
                }

                return IsShare(destination) ? "A junction cannot be made on a network share." : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// One link per copied item, named after its target in <paramref name="destination"/>. A name already there, or
    /// given to an earlier item of the same paste, is taken; an item the kind cannot apply to says why.
    /// </summary>
    public static IReadOnlyList<PlannedLink> Plan(
        string kind,
        IReadOnlyList<string> sources,
        IReadOnlyList<bool>? sourceIsFolder,
        string destination,
        Func<string, bool> existsNoFollow)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(existsNoFollow);
        var planned = new List<PlannedLink>(sources.Count);
        var given = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < sources.Count; index++)
        {
            var source = sources[index];
            var linkPath = $@"{destination.TrimEnd('\\', '/')}\{PathRules.Basename(source)}";
            bool? isFolder = sourceIsFolder is not null && index < sourceIsFolder.Count ? sourceIsFolder[index] : null;
            var refusal = (kind, isFolder) switch
            {
                ("hard", true) => "Hard links are for files.",
                ("junction", false) => "Junctions are for folders.",
                _ when PathRules.PathsEqual(source, destination) || PathRules.PathContains(source, destination) =>
                    "A link inside the folder it points to would make a loop.",
                _ => null,
            };
            var taken = existsNoFollow(linkPath) || !given.Add(linkPath);
            planned.Add(new PlannedLink(new LinkRequest(kind, source, linkPath), taken, refusal));
        }

        return planned;
    }

    /// <summary>The drive a path is on: <c>C:</c>, or <c>\\server\share</c>; null when it cannot be told.</summary>
    internal static string? DriveKey(string path)
    {
        var plain = LinkPresentation.PlainTarget(path);
        if (plain.Length >= 2 && char.IsAsciiLetter(plain[0]) && plain[1] == ':')
        {
            return plain[..2].ToUpperInvariant();
        }

        if (plain.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = plain[2..].Split(['\\', '/'], 3);
            return parts.Length >= 2 ? $@"\\{parts[0]}\{parts[1]}" : null;
        }

        return null;
    }

    internal static bool IsShare(string path) =>
        LinkPresentation.PlainTarget(path).StartsWith(@"\\", StringComparison.Ordinal);
}
