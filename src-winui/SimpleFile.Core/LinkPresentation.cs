using System.Text;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>Where Go to link target goes: the folder to open and what to select there, or why it goes nowhere.</summary>
public sealed record GoToTargetPlan(string? FolderToOpen, string? PathToSelect, string? Problem);

/// <summary>What the app says about links: the kind's name, the Link column, the icon badge, where a link leads.</summary>
public static class LinkPresentation
{
    /// <summary>The badge over a link's icon (Segoe Fluent "Link").</summary>
    public const string LinkGlyph = "\uE71B";

    /// <summary>The badge over a link whose target is missing (Segoe Fluent "Warning").</summary>
    public const string BrokenLinkGlyph = "\uE7BA";

    /// <summary>The name of a link kind as Properties shows it, or "" for anything that is not a link.</summary>
    public static string KindLabel(string? linkKind) => linkKind switch
    {
        "symbolic-file" => "Symbolic link to a file",
        "symbolic-folder" => "Symbolic link to a folder",
        "junction" => "Junction",
        "mount-point" => "Drive mounted here",
        _ => "",
    };

    /// <summary>Whether the entry is a link of any kind. The Recycle Bin's entries carry their original location as a target
    /// without being links, so this goes by <see cref="FileEntry.IsSymlink"/> and the kind, never by the target.</summary>
    public static bool IsLink(FileEntry entry) => entry.IsSymlink || entry.LinkKind is not null;

    /// <summary>
    /// The Link column: "Symbolic link to …", "Junction to …", "Broken link to …" or "Drive mounted here". An entry that is
    /// not a link keeps what the column showed before (the Recycle Bin's original location).
    /// </summary>
    public static string ColumnText(FileEntry entry)
    {
        var target = PlainTarget(entry.SymlinkTarget ?? "");
        if (!IsLink(entry))
        {
            return entry.SymlinkTarget ?? "";
        }

        if (entry.LinkKind == "mount-point")
        {
            return "Drive mounted here";
        }

        if (entry.LinkState == "broken")
        {
            return $"Broken link to {target}";
        }

        return entry.LinkKind switch
        {
            "symbolic-file" or "symbolic-folder" => $"Symbolic link to {target}",
            "junction" => $"Junction to {target}",
            _ => target,
        };
    }

    /// <summary>The glyph shown over a link's icon, another one when its target is missing; null for anything else.</summary>
    public static string? BadgeGlyph(FileEntry entry)
    {
        if (!IsLink(entry))
        {
            return null;
        }

        return entry.LinkState == "broken" ? BrokenLinkGlyph : LinkGlyph;
    }

    /// <summary>
    /// Where a link leads: a folder link opens its target folder; a file link opens the target's folder with the target
    /// selected. A broken link, a drive mounted into a folder and anything that is not a link go nowhere and say why.
    /// </summary>
    public static GoToTargetPlan GoToTarget(string linkPath, string? linkKind, string? linkState, string? targetAsWritten)
    {
        if (linkKind is null || string.IsNullOrEmpty(targetAsWritten))
        {
            return new GoToTargetPlan(null, null, "This is not a link SumaFile can follow.");
        }

        if (linkKind == "mount-point")
        {
            return new GoToTargetPlan(null, null, "This is a drive mounted here: open it to see the drive.");
        }

        var target = ResolveTarget(linkPath, targetAsWritten);
        if (linkState == "broken")
        {
            return new GoToTargetPlan(null, null, $"The link's target is missing: {target}");
        }

        if (linkKind == "symbolic-file")
        {
            var cut = target.LastIndexOf('\\');
            return new GoToTargetPlan(cut > 0 ? target[..cut] : target, target, null);
        }

        return new GoToTargetPlan(target, null, null);
    }

    /// <summary>
    /// A target as a person writes it: <c>\\?\C:\x</c> and <c>\??\C:\x</c> become <c>C:\x</c>, <c>\\?\UNC\srv\s</c>
    /// becomes <c>\\srv\s</c>. A volume name keeps its prefix, which is the only way to write it.
    /// </summary>
    public static string PlainTarget(string target)
    {
        string rest;
        if (target.StartsWith(@"\\?\", StringComparison.Ordinal) || target.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            rest = target[4..];
        }
        else
        {
            return target;
        }

        if (rest.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + rest[4..];
        }

        if (rest.Length >= 2 && char.IsAsciiLetter(rest[0]) && rest[1] == ':')
        {
            return rest;
        }

        return @"\\?\" + rest;
    }

    /// <summary>
    /// Where a link leads: a relative target is read from the link's own folder, as Windows reads it, stepping up for
    /// <c>..</c> on the text alone. Mirrors the file service's <c>links::resolve_target</c>.
    /// </summary>
    public static string ResolveTarget(string linkPath, string targetAsWritten)
    {
        var target = PlainTarget(targetAsWritten);
        if (IsAbsolute(target))
        {
            return target;
        }

        var link = PlainTarget(linkPath);
        var cut = link.LastIndexOfAny(['\\', '/']);
        var parent = cut >= 0 ? link[..cut] : "";
        return Normalize($@"{parent}\{target}");
    }

    private static bool IsAbsolute(string text) =>
        text.StartsWith('\\') || text.StartsWith('/') || (text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':');

    private static string Normalize(string text)
    {
        string root;
        string rest;
        if (text.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = text[2..].Split(['\\', '/'], 3);
            root = $@"\\{parts[0]}\{(parts.Length > 1 ? parts[1] : "")}";
            rest = parts.Length > 2 ? parts[2] : "";
        }
        else if (text.Length >= 2 && text[1] == ':')
        {
            root = text[..2];
            rest = text[2..];
        }
        else
        {
            root = "";
            rest = text;
        }

        var kept = new List<string>();
        foreach (var part in rest.Split(['\\', '/']))
        {
            switch (part)
            {
                case "" or ".":
                    break;
                case "..":
                    if (kept.Count > 0)
                    {
                        kept.RemoveAt(kept.Count - 1);
                    }

                    break;
                default:
                    kept.Add(part);
                    break;
            }
        }

        var builder = new StringBuilder(root);
        foreach (var part in kept)
        {
            builder.Append('\\').Append(part);
        }

        return builder.ToString();
    }
}
