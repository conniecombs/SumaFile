namespace SimpleFile.Core;

/// <summary>What the app says about links: the kind's name, the Link column, the icon badge, where a link leads.</summary>
public static class LinkPresentation
{
    /// <summary>The name of a link kind as Properties shows it, or "" for anything that is not a link.</summary>
    public static string KindLabel(string? linkKind) => linkKind switch
    {
        "symbolic-file" => "Symbolic link to a file",
        "symbolic-folder" => "Symbolic link to a folder",
        "junction" => "Junction",
        "mount-point" => "Drive mounted here",
        _ => "",
    };
}
