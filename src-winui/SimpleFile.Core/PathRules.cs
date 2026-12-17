using SimpleFile.Ipc;
using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.Core;

/// <summary>
/// Path helpers ported from frontend/src/lib/coreFileManager.ts.
/// </summary>
public static class PathRules
{
    public const string RecycleBinPath = "recycle-bin:";

    public static StringComparer PathComparer { get; } = StringComparer.OrdinalIgnoreCase;

    public static bool IsRecycleBinPath(string? path)
    {
        return string.Equals((path ?? "").Trim(), RecycleBinPath, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsWindowsRoot(string path)
    {
        var trimmed = path.Trim();
        return trimmed.Length is 2 or 3
            && char.IsAsciiLetter(trimmed[0])
            && trimmed[1] == ':'
            && (trimmed.Length == 2 || trimmed[2] is '\\' or '/');
    }

    public static bool IsUncRoot(string path)
    {
        return TrySplitUncRoot(path, out _, out var remainder) && remainder.Length == 0;
    }

    internal static bool TrySplitUncRoot(string path, out string uncRoot, out string remainder)
    {
        uncRoot = "";
        remainder = "";
        var trimmed = (path ?? "").Trim();
        if (!(trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
            || trimmed.StartsWith(@"\\?\", StringComparison.Ordinal)
            || trimmed.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return false;
        }

        var parts = trimmed[2..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            uncRoot = @"\\";
            return true;
        }

        if (parts.Length == 1)
        {
            uncRoot = $@"\\{parts[0]}";
            return true;
        }

        uncRoot = $@"\\{parts[0]}\{parts[1]}";
        if (parts.Length > 2)
        {
            remainder = string.Join('\\', parts[2..]);
        }

        return true;
    }

    public static bool IsRootPath(string path)
    {
        var trimmed = path.Trim();
        return trimmed == "/" || IsWindowsRoot(trimmed) || IsUncRoot(trimmed) || IsRecycleBinPath(trimmed);
    }

    public static char PathSeparator(string path)
    {
        return path.Contains('/') && !path.Contains('\\') ? '/' : '\\';
    }

    public static string TrimTrailingSeparators(string path)
    {
        var trimmed = path.Trim();
        if (IsRecycleBinPath(trimmed))
        {
            return RecycleBinPath;
        }

        if (IsWindowsRoot(trimmed))
        {
            return $"{trimmed[..2]}\\";
        }

        if (IsUncRoot(trimmed))
        {
            TrySplitUncRoot(trimmed, out var uncRoot, out _);
            return uncRoot;
        }

        if (trimmed == "/")
        {
            return "/";
        }

        return trimmed.TrimEnd('\\', '/');
    }

    public static string JoinPath(string parent, string name)
    {
        var cleanParent = TrimTrailingSeparators(parent);
        if (cleanParent == "/")
        {
            return $"/{name}";
        }

        // A drive root keeps its separator (`C:\`), so the name follows it directly: `C:\` + `\Users` would
        // give `C:\\Users`, a path Windows reads and writes but refuses to rename into (error 87).
        if (cleanParent.EndsWith('\\') || cleanParent.EndsWith('/'))
        {
            return $"{cleanParent}{name}";
        }

        return $"{cleanParent}{PathSeparator(cleanParent)}{name}";
    }

    public static string? GetParentPath(string path)
    {
        var cleanPath = TrimTrailingSeparators(path);
        if (string.IsNullOrEmpty(cleanPath) || IsRootPath(cleanPath))
        {
            return null;
        }

        var lastSeparator = Math.Max(cleanPath.LastIndexOf('\\'), cleanPath.LastIndexOf('/'));
        if (lastSeparator < 0)
        {
            return null;
        }

        if (lastSeparator == 2 && cleanPath[1] == ':')
        {
            return $"{cleanPath[..2]}\\";
        }

        if (lastSeparator == 0)
        {
            return "/";
        }

        return cleanPath[..lastSeparator];
    }

    public static string Basename(string path)
    {
        if (IsRecycleBinPath(path))
        {
            return "Recycle Bin";
        }

        var cleanPath = TrimTrailingSeparators(path);
        if (IsWindowsRoot(cleanPath))
        {
            return cleanPath[..2];
        }

        if (cleanPath == "/")
        {
            return "/";
        }

        var parts = cleanPath.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? cleanPath : parts[^1];
    }

    /// <summary>
    /// The path with <c>\</c> as its only separator and no trailing separator, except that a
    /// drive root keeps its one (<c>C:</c> and <c>C:/</c> both become <c>C:\</c>) and a path made
    /// only of separators becomes <c>\</c>. Case is kept. Row decoration keys and thumbnail cache
    /// keys are both written in this form; to compare two paths use <see cref="PathsEqual"/>.
    /// </summary>
    public static string NormalizeSeparators(string? path)
    {
        var separated = (path ?? "").Replace('/', '\\');
        if (IsWindowsRoot(separated))
        {
            var root = separated.Trim();
            return $"{root[..2]}\\";
        }

        var trimmed = separated.TrimEnd('\\');
        return trimmed.Length == 0 && separated.Length > 0 ? "\\" : trimmed;
    }

    public static string NormalizeComparablePath(string path)
    {
        return path.Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
    }

    /// <summary>Selection follows the exact spelling from the listing, allowing either Windows separator.</summary>
    internal static bool SameListedPath(string left, string right) =>
        left == right || NormalizeSeparators(left) == NormalizeSeparators(right);

    public static bool PathsEqual(string left, string right)
    {
        return NormalizeComparablePath(left) == NormalizeComparablePath(right);
    }

    /// <summary>
    /// True when every one of <paramref name="sources"/> already lies directly in <paramref name="folder"/>: a
    /// copy or a move into that folder would land each item on itself.
    /// </summary>
    public static bool AllLieDirectlyIn(IReadOnlyCollection<string> sources, string folder)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return sources.Count > 0
            && !string.IsNullOrWhiteSpace(folder)
            && sources.All(source => GetParentPath(source) is { } parent && PathsEqual(parent, folder));
    }

    public static bool PathContains(string parent, string child)
    {
        var parentPath = NormalizeComparablePath(parent);
        var childPath = NormalizeComparablePath(child);
        if (string.IsNullOrEmpty(parentPath) || string.IsNullOrEmpty(childPath))
        {
            return false;
        }

        if (parentPath == childPath)
        {
            return true;
        }

        var prefix = parentPath.EndsWith('/') ? parentPath : parentPath + "/";
        return childPath.StartsWith(prefix, StringComparison.Ordinal);
    }

    public static DriveInfo? CreateFallbackDriveForPath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var match = System.Text.RegularExpressions.Regex.Match(path, @"^[a-zA-Z]:[\\/]");
        var rootPath = match.Success ? match.Value : "/";
        var isWindows = match.Success;
        return new DriveInfo
        {
            DriveType = isWindows ? "Fixed" : "Mount",
            DriveStatus = "available",
            FreeSpace = 0,
            Name = isWindows ? $"Local Disk ({rootPath[..2]})" : rootPath,
            Path = rootPath,
            RemotePath = null,
            StatusDetail = null,
            TotalSpace = 0,
        };
    }

    public static bool IsNetworkFsPath(string path, IReadOnlyList<DriveInfo> drives)
    {
        var trimmed = (path ?? "").Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        if (trimmed.Length < 2 || trimmed[1] != ':' || !char.IsAsciiLetter(trimmed[0]))
        {
            return false;
        }

        var root = $"{char.ToUpperInvariant(trimmed[0])}:\\";
        var drive = drives.FirstOrDefault(candidate =>
        {
            var candidateRoot = (candidate.Path ?? "").Replace('/', '\\').ToUpperInvariant();
            return candidateRoot == root || candidateRoot == root[..2];
        });

        return IsNetworkOrRemoteLikeDrive(drive);
    }

    public static bool IsNetworkOrRemoteLikeDrive(DriveInfo? drive)
    {
        if (drive is null)
        {
            return false;
        }

        if (string.Equals(drive.DriveType, "network", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(drive.RemotePath))
        {
            return true;
        }

        return ContainsRemoteLikeToken(drive.FileSystem)
            || ContainsRemoteLikeToken(drive.Name)
            || ContainsRemoteLikeToken(drive.StatusDetail);
    }

    private static bool ContainsRemoteLikeToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Contains("network", StringComparison.OrdinalIgnoreCase)
            || value.Contains("remote", StringComparison.OrdinalIgnoreCase)
            || value.Contains("webdav", StringComparison.OrdinalIgnoreCase)
            || value.Contains("air live drive", StringComparison.OrdinalIgnoreCase)
            || value.Contains("airlivedrive", StringComparison.OrdinalIgnoreCase)
            || value.Contains("virtual", StringComparison.OrdinalIgnoreCase)
            || value.Contains("sshfs", StringComparison.OrdinalIgnoreCase)
            || value.Contains("sftp", StringComparison.OrdinalIgnoreCase)
            || value.Contains("fuse", StringComparison.OrdinalIgnoreCase);
    }
}
