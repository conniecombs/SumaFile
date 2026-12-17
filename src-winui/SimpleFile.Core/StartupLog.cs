using System.Text;

namespace SimpleFile.Core;

/// <summary>Local troubleshooting logs have a single backup. Logging must not prevent launch or shutdown.</summary>
internal static class StartupLog
{
    internal const long MaxBytes = 1_048_576;
    private const int MaxEntry = 64 * 1024;
    private static readonly object Gate = new();

    internal static void Record(string stage, Exception? error, string? directory = null)
    {
        try
        {
            var line = error is null
                ? $"[{DateTime.Now:O}] {stage}"
                : $"[{DateTime.Now:O}] {stage}{Environment.NewLine}{error}";
            Append(directory ?? SumaFilePaths.DataDirectory, "startup.log", line);
        }
        catch (Exception) { } // Even rendering an exception supplied by a plugin can fail.
    }

    internal static void Append(string directory, string name, string message)
    {
        try
        {
            if (name is not ("startup.log" or "startup-timing.log")) return;
            var line = (message.Length > MaxEntry ? message[..MaxEntry] + "… [truncated]" : message) + Environment.NewLine;
            var bytes = Encoding.UTF8.GetBytes(line);
            lock (Gate)
            {
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, name);
                var info = new FileInfo(path);
                if (info.Exists)
                {
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return;
                    if (info.Length > MaxBytes - bytes.Length)
                    {
                        // A failed rotation should preserve both logs. Do not
                        // delete the previous one before attempting the rename.
                        File.Move(path, path + ".1", overwrite: true);
                    }
                }
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                stream.Write(bytes);
            }
        }
        catch (Exception) { } // A full, locked, or unavailable profile is best effort.
    }

    internal static string Tail(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // Take a bounded snapshot even if a service keeps appending while
            // the user is preparing a report. Drop a partial first line.
            var length = stream.Length;
            var data = new byte[(int)Math.Min(256 * 1024, length)];
            var offset = length - data.Length;
            stream.Position = offset;
            stream.ReadExactly(data);
            var start = offset == 0 ? 0 : Array.IndexOf(data, (byte)'\n') + 1;
            return offset != 0 && start == 0 ? "" : Encoding.UTF8.GetString(data.AsSpan(start)).TrimStart('\ufeff');
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return ""; }
    }
}
