namespace SimpleFile.Core;

/// <summary>Turns a transfer failure kind or raw error into one plain sentence plus the raw details.</summary>
public static class TransferFailureText
{
    private const string EncryptionMove = "The original was kept. Choose a destination that supports encryption.";
    private const string EncryptionCopy = "Choose a destination that supports encryption.";
    private const string BinBusy = "Replacement stopped because the existing file is open in another program. Close it, then retry.";
    /// <summary>The setting that sends a replaced file to the Recycle Bin, as the Options dialog shows it.</summary>
    public const string RecycleReplacedSetting = "Send files that are replaced to the Recycle Bin";

    private const string BinRefused =
        "Replacement stopped. The Recycle Bin refused the old file, so SumaFile kept it. Choose Keep both or use another name. "
        + "Replacing without recycling can permanently delete the old file. Back it up before turning off \""
        + RecycleReplacedSetting + "\" in Settings > Transfers or an active task's Options.";
    private const string BinDeleted =
        "Replacement stopped: the old file was deleted, and the Recycle Bin of its drive keeps no files, so it is not there. Retry to copy the new file.";
    private const string Unrecorded = "Replacement stopped because the old file could not be kept recoverable.";
    private const string MetadataMove = "The original was kept because its Windows file metadata could not be preserved.";
    private const string MetadataCopy = "Its Windows file metadata could not be preserved.";
    private const string SourceKept = "The original was kept. Check the destination before retrying.";

    /// <summary>
    /// One plain sentence for a failure, and its raw details. <paramref name="move"/> says whether the transfer was
    /// a move: a copy keeps its source whatever happens, so only a move's summary says that the original was kept.
    /// </summary>
    public static (string Summary, string Details) Describe(string? kind, string? rawError, string? path, bool move = false)
    {
        var details = rawError ?? "";
        var name = string.IsNullOrWhiteSpace(path) ? "this file" : FileNameOf(path);
        var haystack = $"{kind} {rawError}".ToLowerInvariant();

        string summary;
        // A full drive first: it can stop any step, the metadata and the Recycle Bin ones too. The codes are those
        // the engine takes for a full drive (Failure::storage_full).
        if (ContainsAny(haystack, "disk full", "disk_full", "no space", "not enough space", "(os error 39)", "(os error 112)", "(os error 1295)"))
        {
            summary = "The destination drive is full.";
        }
        else if (ContainsAny(haystack, "not enough free space"))
        {
            summary = $"There isn't enough free space at the destination for {name}.";
        }
        else if (ContainsAny(haystack, "would store an encrypted file as plaintext", "choose an encrypted destination", "is unencrypted"))
        {
            summary = move ? EncryptionMove : EncryptionCopy;
        }
        else if (ContainsAny(haystack, "encrypt the new copy, which another program had open"))
        {
            summary = $"The copy of {name} couldn't be encrypted while another program had it open. Close that program, then retry.";
        }
        else if (haystack.Contains("existing file to the recycle bin", StringComparison.Ordinal)
            && ContainsAny(haystack, "(os error 32)", "(os error 33)", "being used by another process", "another process has locked"))
        {
            summary = BinBusy;
        }
        else if (haystack.Contains("existing file to the recycle bin", StringComparison.Ordinal)
            && ContainsAny(haystack, "was deleted and is not in the recycle bin"))
        {
            summary = BinDeleted;
        }
        else if (ContainsAny(haystack, "existing file to the recycle bin"))
        {
            summary = BinRefused;
        }
        else if (ContainsAny(haystack, "record the recoverable replacement"))
        {
            summary = Unrecorded;
        }
        else if (ContainsAny(haystack, "alternate data streams", "folder stream", "extended attributes", "folder metadata could not be matched"))
        {
            summary = move ? MetadataMove : MetadataCopy;
        }
        else if (move && ContainsAny(haystack, "source retained", "source was kept", "failed to delete source", "source changed before move completion"))
        {
            summary = SourceKept;
        }
        else if (ContainsAny(haystack, "directory into itself"))
        {
            summary = $"A folder can't be {(move ? "moved" : "copied")} into itself.";
        }
        else if (ContainsAny(haystack, "access denied", "access_denied", "access is denied", "denied", "permission"))
        {
            summary = $"Can't write to {name}. Access was denied.";
        }
        else if (ContainsAny(haystack, "connection", "timed out", "timeout", "no such host", "host not found", "host unreachable"))
        {
            summary = "Lost the connection to the server.";
        }
        else if (ContainsAny(haystack, "not found", "not_found", "notfound", "no such file", "does not exist"))
        {
            summary = $"{name} no longer exists.";
        }
        else if (ContainsAny(haystack, "cancel"))
        {
            summary = "The transfer was cancelled.";
        }
        else
        {
            summary = $"Couldn't finish {name}.";
        }

        return (summary, details);
    }

    /// <summary>Whether a summary's way forward is in the raw details, so a retry row shows them under it.</summary>
    public static bool ShowsDetailsInRow(string summary) => summary is
        EncryptionMove or EncryptionCopy or BinBusy or BinRefused or BinDeleted or Unrecorded or MetadataMove or MetadataCopy or SourceKept;

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (haystack.Contains(needle, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string FileNameOf(string path)
    {
        var trimmed = path.Trim().TrimEnd('\\', '/');
        var index = trimmed.LastIndexOfAny(['\\', '/']);
        var name = index >= 0 ? trimmed[(index + 1)..] : trimmed;
        return name.Length == 0 ? path.Trim() : name;
    }
}
