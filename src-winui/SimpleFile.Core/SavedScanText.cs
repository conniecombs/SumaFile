using System.Globalization;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// The question before a copy whose folders an earlier copy finished. The file service keeps, for each selected
/// folder of a copy, which folders below it were finished; the check before a transfer says what is kept
/// (<see cref="TransferPreflight.SavedScan"/>). Going by it saves reading those folders again, and misses what
/// changed in them since, so the user is asked each time, and reading everything is the default.
/// </summary>
public static class SavedScanText
{
    public const string Title = "An earlier copy finished part of this";
    public const string ReadEverything = "Read everything";
    public const string SkipFinished = "Skip finished folders";
    public const string Cancel = "Cancel";

    /// <summary>Whether an earlier copy saved something this one could go by.</summary>
    public static bool Asks(TransferPreflight? result) => result?.SavedScan is { Selected: > 0, Folders: > 0 };

    /// <summary>
    /// How much was finished and when, and what not looking costs. <paramref name="selected"/> is how many
    /// items are selected now; <paramref name="zone"/> is the time zone the day is told in (the PC's own).
    /// </summary>
    public static string Question(SavedScans saved, int selected, TimeZoneInfo? zone = null)
    {
        // The day the oldest of the marks was made: every folder was looked at on that day or later.
        var written = TimeZoneInfo.ConvertTime(
            DateTimeOffset.FromUnixTimeSeconds((long)Math.Min(saved.Since, (ulong)long.MaxValue / 1000)),
            zone ?? TimeZoneInfo.Local);
        var day = written.ToString("d MMMM", CultureInfo.InvariantCulture);
        var finished = (saved.Whole, selected) switch
        {
            (0, _) => $"An earlier copy finished {saved.Folders:N0} {(saved.Folders == 1 ? "folder" : "folders")} of this selection on {day}.",
            (1, 1) => $"The selected folder was finished on {day}.",
            _ => $"{saved.Whole:N0} of the {selected:N0} selected folders were finished on {day}.",
        };
        return finished
            + " Folders that were finished are not looked at: files added to them at the source since, or removed"
            + " at the destination, are not noticed.";
    }
}
