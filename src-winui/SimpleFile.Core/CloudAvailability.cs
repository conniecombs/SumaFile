using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// Where a file's data is, read from the cloud letters of its attributes (the Attributes column):
/// M or O for a file that is fetched when it is read, P for one always kept on this device.
/// </summary>
public static class CloudAvailability
{
    public const string ColumnId = "availability";
    public const string OnlineOnlyText = "Online only";
    public const string AlwaysKeptText = "Always kept";
    public const string LocalText = "Local";

    /// <summary>The encoding of a preview, and the state of a column fact, that was not read
    /// because reading the file would download it.</summary>
    public const string OnlineOnlyMarker = "online-only";

    /// <summary>Whether reading the entry downloads it first.</summary>
    public static bool IsOnlineOnly(FileEntry entry) => IsOnlineOnly(entry.Attributes);

    public static bool IsOnlineOnly(string? attributes) =>
        attributes is not null && (attributes.Contains('M') || attributes.Contains('O'));

    /// <summary>
    /// The Availability column: Online only, Always kept, or Local for a file whose data is here.
    /// A folder says something only when the cloud folder marked it.
    /// </summary>
    public static string ColumnText(FileEntry entry)
    {
        var attributes = entry.Attributes ?? "";
        if (IsOnlineOnly(attributes))
        {
            return OnlineOnlyText;
        }

        if (attributes.Contains('P'))
        {
            return AlwaysKeptText;
        }

        return entry.IsDir ? "" : LocalText;
    }

    /// <summary>Sorts Online only first, then Local, then Always kept; unmarked folders last.</summary>
    public static int SortRank(FileEntry entry) => ColumnText(entry) switch
    {
        OnlineOnlyText => 0,
        LocalText => 1,
        AlwaysKeptText => 2,
        _ => 3,
    };

    /// <summary>
    /// What Checksum says before it reads a file that would be downloaded, or null for a file whose
    /// data is here. The checksum is computed when the button is pressed again.
    /// </summary>
    public static string? ChecksumWarning(string? attributes, ulong size) =>
        IsOnlineOnly(attributes)
            ? $"This file is online only. A checksum reads all of it, which downloads {EntryPresentation.FormatFileSize(size)}. Press the button again to go on."
            : null;
}
