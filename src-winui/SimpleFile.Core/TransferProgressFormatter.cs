using System;
using System.Globalization;
using System.IO;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

public sealed record TransferProgressContext(
    bool Move,
    int ItemCount,
    string Source,
    string Destination);

public sealed record TransferProgressDisplay(
    string Title,
    string Summary,
    string Percent,
    double ProgressPercent,
    bool IsIndeterminate,
    string FileSummary,
    string FileRate,
    double FileProgressPercent,
    bool FileProgressIsIndeterminate,
    string CurrentItemName,
    string CurrentItemPath,
    string From,
    string To,
    string Speed,
    string Eta);

public static class TransferProgressFormatter
{
    /// <summary>
    /// What a row says in place of its speed, and a file's line in Details in place of its bytes, while written
    /// bytes wait for Windows to flush them to the drive.
    /// </summary>
    public const string SavingText = "Saving to disk";

    public static string CompletionReceipt(bool move, int itemCount, string? destination) =>
        CompletionReceipt(move, itemCount, destination, skipped: 0);

    /// <summary>
    /// "Copied 6 of 10 items to X (4 skipped)" when conflicts were skipped, so a partial
    /// transfer is not reported as a full success.
    /// </summary>
    public static string CompletionReceipt(bool move, int itemCount, string? destination, int skipped)
    {
        var verb = move ? "Moved" : "Copied";
        var total = itemCount + Math.Max(0, skipped);
        var noun = total == 1 ? "item" : "items";
        var receipt = skipped > 0
            ? $"{verb} {itemCount} of {total} {noun}"
            : $"{verb} {itemCount} {noun}";
        if (!string.IsNullOrWhiteSpace(destination))
        {
            receipt = $"{receipt} to {destination}";
        }

        return skipped > 0 ? $"{receipt} ({skipped} skipped)" : receipt;
    }

    public static string SkippedReceipt(bool move, int itemCount, string? destination)
    {
        var verb = move ? "Move" : "Copy";
        var noun = itemCount == 1 ? "item" : "items";
        var receipt = $"{verb} skipped for {itemCount} {noun}";
        return string.IsNullOrWhiteSpace(destination)
            ? receipt
            : $"{receipt} to {destination}";
    }

    /// <param name="bytesPerSecond">The speed: bytes written per second.</param>
    /// <param name="progressBytesPerSecond">
    /// How fast the bytes done grow, skipped and renamed files included; the time remaining is taken from it. The
    /// speed when not given.
    /// </param>
    /// <param name="saving">
    /// The task does nothing but flush the files it is copying: a running row says so in place of the speed. The
    /// time remaining is still taken from the pace given.
    /// </param>
    public static TransferProgressDisplay Format(
        TransferProgressContext context,
        ProgressUpdate update,
        double? bytesPerSecond,
        double? averageFilesPerSecond,
        double? progressBytesPerSecond = null,
        bool saving = false)
    {
        var current = Math.Min(update.Current, update.Total > 0 ? update.Total : update.Current);
        var progressPercent = Percent(current, update.Total);
        var isFinalizing = IsFinalizing(update);
        var isIndeterminate = update.Total == 0 && update.Status is "running" or "finalizing";
        var currentFiles = Math.Min(update.CurrentFiles, update.TotalFiles > 0 ? update.TotalFiles : update.CurrentFiles);
        var fileProgressPercent = Percent(currentFiles, update.TotalFiles);
        var fileProgressIsIndeterminate = update.TotalFiles == 0 && update.Status is "running" or "finalizing";
        var currentItemName = CurrentItemName(update.CurrentItem, update.Status);
        var summary = Summary(update, current);
        var speed = Speed(update, bytesPerSecond, saving);
        var eta = Eta(update, current, progressBytesPerSecond ?? bytesPerSecond);

        return new TransferProgressDisplay(
            Title(context, update),
            summary,
            isFinalizing ? "Finishing" : update.Total > 0 ? $"{progressPercent:0}%" : "",
            progressPercent,
            isIndeterminate,
            FileSummary(update, currentFiles),
            FileRate(update, averageFilesPerSecond),
            fileProgressPercent,
            fileProgressIsIndeterminate,
            currentItemName,
            update.CurrentItem,
            LabelValue("From", context.Source),
            LabelValue("To", context.Destination),
            speed,
            eta);
    }

    public static double Percent(ulong current, ulong total)
    {
        if (total == 0)
        {
            return 0;
        }

        return Math.Clamp((double)current / total * 100, 0, 100);
    }

    public static string FormatBytes(ulong bytes)
        => EntryPresentation.FormatCompactFileSize(bytes);

    private static string Title(TransferProgressContext context, ProgressUpdate update)
    {
        var noun = context.ItemCount == 1 ? "item" : "items";
        return update.Status switch
        {
            "finalizing" => context.Move ? "Finishing move" : "Finishing copy",
            "completed" => context.Move ? "Move complete" : "Copy complete",
            "cancelled" => context.Move ? "Move cancelled" : "Copy cancelled",
            "error" => context.Move ? "Move failed" : "Copy failed",
            _ => $"{(context.Move ? "Moving" : "Copying")} {Math.Max(context.ItemCount, 1)} {noun}",
        };
    }

    private static string Summary(ProgressUpdate update, ulong current)
    {
        if (update.Status == "error" && !string.IsNullOrWhiteSpace(update.Error))
        {
            return update.Error;
        }

        if (update.Total > 0)
        {
            return $"{FormatBytes(current)} of {FormatBytes(update.Total)}";
        }

        if (update.Status == "finalizing")
        {
            return current > 0 ? $"{FormatBytes(current)} transferred" : "Finishing transfer";
        }

        if (update.Status == "running")
        {
            return current > 0 ? $"{FormatBytes(current)} transferred" : "Calculating size";
        }

        return $"{FormatBytes(current)} transferred";
    }

    private static string FileSummary(ProgressUpdate update, ulong currentFiles)
    {
        if (update.Status == "finalizing")
        {
            if (update.TotalFiles > 0)
            {
                return $"{Count(currentFiles)} of {Count(update.TotalFiles)} files";
            }

            return currentFiles > 0 ? $"{Count(currentFiles)} files transferred" : "Finishing current file";
        }

        if (update.TotalFiles > 0)
        {
            return $"{Count(currentFiles)} of {Count(update.TotalFiles)} files";
        }

        if (update.Status == "running")
        {
            if (currentFiles > 0)
            {
                return $"{Count(currentFiles)} files transferred";
            }

            return HasActiveTransferItem(update.CurrentItem) ? "Transferring files" : "Counting files";
        }

        return $"{Count(currentFiles)} files";
    }

    private static string CurrentItemName(string currentItem, string status)
    {
        if (status == "waiting")
        {
            // The task waits for a drive that dropped out, and names it in place of a file: "E:\", "\\nas\media\".
            var drive = currentItem.Trim();
            if (!drive.EndsWith(":\\", StringComparison.Ordinal))
            {
                drive = drive.TrimEnd('\\', '/');
            }

            return drive.Length == 0 ? "Waiting for a drive to come back" : $"Waiting for {drive} to come back";
        }

        if (string.IsNullOrWhiteSpace(currentItem))
        {
            return status switch
            {
                "finalizing" => "Finishing transfer",
                "paused" => "Paused",
                "completed" => "Transfer complete",
                "cancelled" => "Transfer cancelled",
                "error" => "Transfer failed",
                _ => "Preparing transfer",
            };
        }

        var trimmed = currentItem.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? currentItem : name;
    }

    private static string Speed(ProgressUpdate update, double? bytesPerSecond, bool saving)
    {
        if (update.Status == "finalizing")
        {
            return "Finishing";
        }

        if (update.Status != "running")
        {
            return update.Status switch
            {
                "completed" => "Complete",
                "cancelled" => "Cancelled",
                "error" => "Stopped",
                _ => "",
            };
        }

        if (saving)
        {
            return SavingText;
        }

        // Rounded: a speed worked out a hair under 1 MB/s read "1024 KB/s".
        return bytesPerSecond is > 0
            ? $"{FormatBytes((ulong)Math.Round(bytesPerSecond.Value))}/s"
            : "Calculating speed";
    }

    private static string FileRate(ProgressUpdate update, double? averageFilesPerSecond)
    {
        if (update.Status == "finalizing")
        {
            return update.CurrentFiles > 0 ? "Finishing files" : "Finishing file";
        }

        if (averageFilesPerSecond is > 0 && update.Status is "running" or "completed")
        {
            return $"{FormatRate(averageFilesPerSecond.Value)} files/s avg";
        }

        if (update.Status != "running")
        {
            return update.Status switch
            {
                "completed" => "Files complete",
                "cancelled" => "Files stopped",
                "error" => "Files stopped",
                _ => "",
            };
        }

        return "Calculating file rate";
    }

    private static string Eta(ProgressUpdate update, ulong current, double? bytesPerSecond)
    {
        if (update.Status == "finalizing")
        {
            return "Almost done";
        }

        if (update.Status != "running")
        {
            return update.Status switch
            {
                "completed" => "Done",
                "cancelled" => "Stopped",
                "error" => "Stopped",
                _ => "",
            };
        }

        if (update.Total == 0 || bytesPerSecond is not > 0 || current >= update.Total)
        {
            return "Estimating time";
        }

        var seconds = (update.Total - current) / bytesPerSecond.Value;
        return $"{FormatDuration(TimeSpan.FromSeconds(seconds))} remaining";
    }

    private static string FormatDuration(TimeSpan duration)
    {
        if (duration.TotalHours >= 1)
        {
            return $"{(int)duration.TotalHours}h {duration.Minutes}m";
        }

        if (duration.TotalMinutes >= 1)
        {
            return $"{(int)duration.TotalMinutes}m {duration.Seconds}s";
        }

        return $"{Math.Max(1, (int)Math.Ceiling(duration.TotalSeconds))}s";
    }

    private static string FormatRate(double value) =>
        value < 10 ? value.ToString("0.0", CultureInfo.InvariantCulture) : value.ToString("0", CultureInfo.InvariantCulture);

    private static string Count(ulong value) =>
        value.ToString("N0", CultureInfo.InvariantCulture);

    private static bool IsFinalizing(ProgressUpdate update) =>
        string.Equals(update.Status, "finalizing", StringComparison.Ordinal);

    private static bool HasActiveTransferItem(string currentItem) =>
        !string.IsNullOrWhiteSpace(currentItem)
        && !string.Equals(currentItem, "Preparing transfer", StringComparison.Ordinal)
        && !string.Equals(currentItem, "Preparing transfer...", StringComparison.Ordinal);

    private static string LabelValue(string label, string value) =>
        string.IsNullOrWhiteSpace(value) ? $"{label}: -" : $"{label}: {value}";
}
