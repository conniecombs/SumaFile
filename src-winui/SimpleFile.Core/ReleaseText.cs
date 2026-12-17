namespace SimpleFile.Core;

/// <summary>UI labels only. Keep the exact version for IPC, settings archives and update checks.</summary>
internal static class ReleaseText
{
    public static string DisplayVersion(string version)
    {
        // Nightlies and release candidates carry their own suffix and are distinct from a public beta.
        var number = version.StartsWith('v') ? version[1..] : version;
        return number.StartsWith("0.", StringComparison.Ordinal) && !number.Contains('-')
            ? $"{number} Public Beta"
            : number;
    }
}
