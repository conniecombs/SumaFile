using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.Core;

/// <summary>What the dialog knows of a target: not looked at (on a share), not there, a file or a folder.</summary>
public enum TargetKind
{
    Unknown,
    Missing,
    File,
    Folder,
}

/// <summary>What the Create link dialog holds: the kind, the target as typed, the name, the folder, relative or not.</summary>
public sealed record LinkDialogState(string Kind, string Target, string Name, string Folder, bool Relative);

/// <summary>Whether Create is on, why not, the kind's rules, and what is sent to the file service.</summary>
public sealed record LinkDialogCheck(bool CanCreate, string? WhyNot, string Rules, string TargetToSend, string LinkPath);

/// <summary>The Create link dialog's rules: one place for what the dialog shows and what it sends.</summary>
public static class LinkDialogRules
{
    private static readonly string[] ReservedNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    /// <summary>The rules of a kind of link, in a sentence or two.</summary>
    public static string RulesFor(string kind) => kind switch
    {
        "hard" => "A hard link is another name of the same file. The file must be on the same NTFS drive as the folder; folders cannot be hard-linked.",
        "junction" => "A junction points to a folder on a local drive by its full path. It needs no special right.",
        _ => "A symbolic link points to a file or a folder by its path, on any drive or share. Making one needs Developer Mode on this PC.",
    };

    /// <summary>
    /// Whether the dialog can create the link, and if not why, checked in the order a person fills the dialog. The kind
    /// of the target is looked up through <paramref name="kindOf"/>, which leaves a target on a share unlooked at: the
    /// file service then decides, and says why it refuses.
    /// </summary>
    public static LinkDialogCheck Check(LinkDialogState state, Func<string, TargetKind> kindOf, Func<string, DriveInfo?> driveFor)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(kindOf);
        ArgumentNullException.ThrowIfNull(driveFor);
        var target = state.Target.Trim();
        var name = state.Name.Trim();
        var folder = state.Folder.Trim().TrimEnd('\\', '/');
        var linkPath = $@"{folder}\{name}";
        var resolved = target.Length == 0 ? "" : LinkPresentation.ResolveTarget(linkPath, target);
        var send = state.Kind == "symbolic" && state.Relative && target.Length > 0 ? RelativeTarget(folder, resolved) : target;
        var why = WhyNot(state.Kind, target, resolved, name, folder, kindOf, driveFor);
        return new LinkDialogCheck(why is null, why, RulesFor(state.Kind), send, linkPath);
    }

    private static string? WhyNot(
        string kind,
        string target,
        string resolved,
        string name,
        string folder,
        Func<string, TargetKind> kindOf,
        Func<string, DriveInfo?> driveFor)
    {
        if (target.Length == 0)
        {
            return "Choose a target.";
        }

        if (NameProblem(name) is { } nameProblem)
        {
            return nameProblem;
        }

        if (folder.Length == 0)
        {
            return "Choose a folder.";
        }

        if (kind == "junction" && !IsFullPath(target))
        {
            return "A junction needs the full path of its folder.";
        }

        var targetKind = kindOf(resolved);
        if (targetKind == TargetKind.Missing)
        {
            return "The target does not exist.";
        }

        switch (kind)
        {
            case "hard":
                if (targetKind == TargetKind.Folder)
                {
                    return "Hard links are for files.";
                }

                if (!string.Equals(LinkPaste.DriveKey(resolved), LinkPaste.DriveKey(folder), StringComparison.OrdinalIgnoreCase))
                {
                    return "Hard links need both names on the same drive.";
                }

                var fileSystem = driveFor(folder)?.FileSystem;
                return string.IsNullOrEmpty(fileSystem) || string.Equals(fileSystem, "NTFS", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : "Hard links need an NTFS drive.";
            case "junction":
                if (targetKind == TargetKind.File)
                {
                    return "Junctions are for folders.";
                }

                if (LinkPaste.IsShare(folder))
                {
                    return "A junction cannot be made on a network share.";
                }

                return LinkPaste.IsShare(resolved) ? "Junctions point to folders on a local drive." : null;
            default:
                return null;
        }
    }

    private static string? NameProblem(string name)
    {
        if (name.Length == 0)
        {
            return "Give the link a name.";
        }

        if (name.IndexOfAny(['<', '>', ':', '"', '/', '\\', '|', '?', '*']) >= 0 || name.Any(char.IsControl))
        {
            return "A name cannot hold < > : \" / \\ | ? *";
        }

        if (name.EndsWith('.') || name.EndsWith(' '))
        {
            return "A name cannot end with a dot or a space.";
        }

        var stem = name.Split('.')[0];
        return ReservedNames.Contains(stem, StringComparer.OrdinalIgnoreCase) ? $"{stem} is a name Windows keeps for itself." : null;
    }

    private static bool IsFullPath(string path)
    {
        var plain = LinkPresentation.PlainTarget(path);
        return plain.StartsWith(@"\\", StringComparison.Ordinal)
            || (plain.Length >= 3 && char.IsAsciiLetter(plain[0]) && plain[1] == ':' && plain[2] is '\\' or '/');
    }

    /// <summary>Whether a symbolic link from <paramref name="folder"/> to <paramref name="target"/> is relative by default: when both are on one drive.</summary>
    public static bool RelativeByDefault(string folder, string target) =>
        IsFullPath(target)
        && LinkPaste.DriveKey(folder) is { } here
        && string.Equals(here, LinkPaste.DriveKey(target), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The path of <paramref name="target"/> as seen from <paramref name="linkFolder"/>, stepping up with <c>..</c>; the target
    /// itself when the two are not on one drive.
    /// </summary>
    public static string RelativeTarget(string linkFolder, string target)
    {
        var folder = LinkPresentation.PlainTarget(linkFolder).TrimEnd('\\', '/');
        var plain = LinkPresentation.PlainTarget(target);
        if (!RelativeByDefault(folder, plain))
        {
            return target;
        }

        var from = folder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var to = plain.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var common = 0;
        while (common < from.Length && common < to.Length && string.Equals(from[common], to[common], StringComparison.OrdinalIgnoreCase))
        {
            common++;
        }

        var steps = Enumerable.Repeat("..", from.Length - common).Concat(to.Skip(common));
        return string.Join('\\', steps);
    }
}
