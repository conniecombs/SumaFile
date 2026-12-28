namespace SimpleFile.Core;

// Shared by new transfer selections, automatic scans and folder watchers.
// Historical tickets predate the sibling convention and still need to open.
internal static class TransferArtifacts
{
    internal const string SyncVersions = ".sumafile-versions";

    internal static bool IsStagingName(string name) => name.Equals(SyncVersions, StringComparison.OrdinalIgnoreCase)
        || name.StartsWith('.') && (name.EndsWith(".sumafile-partial", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".sumafile-partial.state", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".sumafile-replace-backup", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(".sumafile-recycle-check-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(".sumafile-sync-", StringComparison.OrdinalIgnoreCase));

    // Match sumafile_transfer::paths::is_recovery_name, including NTFS case aliases.
    internal static bool IsRecoveryName(ReadOnlySpan<char> name)
    {
        const string prefix = ".sumafile-";
        const int idLength = 32;
        if (name.Length <= prefix.Length + idLength || !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var suffix = name[(prefix.Length + idLength)..];
        if (!suffix.Equals(".undo", StringComparison.OrdinalIgnoreCase) &&
            !suffix.Equals(".original", StringComparison.OrdinalIgnoreCase) &&
            !suffix.Equals(".ready", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var c in name.Slice(prefix.Length, idLength))
            if (!char.IsAsciiHexDigit(c)) return false;
        return true;
    }
}
