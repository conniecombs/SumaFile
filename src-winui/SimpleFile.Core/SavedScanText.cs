using System.Globalization;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// The question before a copy whose folders were found finished earlier. The file service keeps, for each selected
/// folder, which folders below it a copy finished or a comparison found the same; the check before a transfer
/// says what is kept, for each answer a copy can begin under (<see cref="TransferPreflight.SavedScans"/>). Going
/// by it saves reading those folders again, and misses what changed in them since, so the user is asked each
/// time, and reading everything is the default.
/// </summary>
public static class SavedScanText
{
    public const string Title = "Part of this is already finished";
    public const string ReadEverything = "Read everything";
    public const string SkipFinished = "Skip finished folders";
    public const string Cancel = "Cancel";

    /// <summary>
    /// What a copy that begins under <paramref name="action"/> could go by; null when nothing was saved that
    /// holds under that answer. What Skip called finished may hold files a rule would replace, so the question
    /// is asked once the answer is known, and only for what the copy will then really skip.
    /// </summary>
    public static SavedScans? For(TransferPreflight? result, string? action) =>
        result?.SavedScans?.FirstOrDefault(saved =>
            saved is { Selected: > 0, Folders: > 0 }
            && string.Equals(saved.Answer, action, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// How much was finished and when, and what not looking costs. <paramref name="selected"/> is how many
    /// items are selected now; <paramref name="zone"/> is the time zone the day is told in (the PC's own).
    /// It does not say by what: a copy finished the folders, or a comparison found them the same.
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
            (0, _) when saved.Folders == 1 => $"1 folder of this selection was found finished on {day}.",
            (0, _) => $"{saved.Folders:N0} folders of this selection were found finished on {day}.",
            (1, 1) => $"The selected folder was found finished on {day}.",
            _ => $"{saved.Whole:N0} of the {selected:N0} selected folders were found finished on {day}.",
        };
        return finished
            + " Folders that were finished are not looked at: files added to them at the source since, or removed"
            + " at the destination, are not noticed.";
    }
}
