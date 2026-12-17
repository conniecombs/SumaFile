namespace SimpleFile.Core;

/// <summary>
/// Builds version-stamped cache keys and byte estimates for session-only UI thumbnail and icon caches.
/// </summary>
public static class ThumbnailCacheKey
{
    private const char Separator = '\u001f';

    public static string NormalizePath(string? path) =>
        string.IsNullOrWhiteSpace(path) ? "" : PathRules.NormalizeSeparators(path.Trim());

    // Called while realizing rows. Never open a file to build a lookup key.
    // File-specific icons use the listing stamp and watcher invalidation.
    public static string BuildVersionToken(ulong size, string? modified) =>
        $"{size}:{modified?.Trim()}";

    public static string Create(
        string path,
        ulong size,
        string? modified,
        int displayPixelSize,
        string? videoFrameToken = null)
    {
        var normalizedPath = NormalizePath(path);
        var versionToken = BuildVersionToken(size, modified);
        var normalizedSize = Math.Max(1, displayPixelSize);
        var framePart = videoFrameToken?.Trim() ?? "";
        return $"{normalizedPath}{Separator}{versionToken}{Separator}{normalizedSize}{Separator}{framePart}";
    }

    public static string CreateIconKey(
        string path,
        bool isDirectory,
        bool fileSpecific,
        int displayPixelSize,
        ulong knownSize = 0,
        string? knownModified = null)
    {
        var normalizedSize = Math.Max(1, displayPixelSize);
        if (isDirectory)
        {
            return $"dir{Separator}0:{Separator}{normalizedSize}{Separator}icon";
        }

        if (fileSpecific)
        {
            var normalizedPath = NormalizePath(path);
            var version = BuildVersionToken(knownSize, knownModified);
            return $"{normalizedPath}{Separator}{version}{Separator}{normalizedSize}{Separator}icon";
        }

        var extension = Path.GetExtension(path);
        var normalizedExt = string.IsNullOrWhiteSpace(extension)
            ? "file"
            : extension.Trim().ToLowerInvariant();
        return $"ext:{normalizedExt}{Separator}0:{Separator}{normalizedSize}{Separator}icon";
    }

    public static string CreatePathIconKey(string path, bool treatAsDirectory, int displayPixelSize)
    {
        var normalizedPath = NormalizePath(path);
        var normalizedSize = Math.Max(1, displayPixelSize);
        var kind = treatAsDirectory ? "dir" : "file";
        return $"{normalizedPath}{Separator}0:{Separator}{normalizedSize}{Separator}path-icon:{kind}";
    }

    public static string ExtractPath(string? cacheKey)
    {
        if (string.IsNullOrEmpty(cacheKey))
        {
            return "";
        }

        var index = cacheKey.IndexOf(Separator);
        return index >= 0 ? cacheKey[..index] : cacheKey;
    }

    /// <summary>
    /// An overflow already names the watched folder. A rename names only one end, so discard that
    /// folder's cached entries until both ends are available. A normal edit leaves siblings warm.
    /// </summary>
    internal static string InvalidationRoot(string path, string kind) =>
        kind == "rename" && PathRules.GetParentPath(path) is { Length: > 0 } parent ? parent : path;

    /// <summary>Normalize each watcher path once for an entire cache sweep.</summary>
    internal static Func<string, bool> InvalidationPredicate(string? targetPath)
    {
        var target = NormalizePath(targetPath);
        return key => MatchesNormalizedTarget(key, target);
    }

    public static bool MatchesPathOrSubtree(string? cacheKey, string? targetPath) =>
        MatchesNormalizedTarget(cacheKey, NormalizePath(targetPath));

    private static bool MatchesNormalizedTarget(string? cacheKey, string target)
    {
        if (target.Length == 0 || string.IsNullOrEmpty(cacheKey)) return false;
        var key = cacheKey.AsSpan();
        var separator = key.IndexOf(Separator);
        if (separator >= 0) key = key[..separator];
        // Generated keys always have Windows separators. Public callers
        // can also pass an ordinary path.
        if (key.Contains('/')) key = NormalizePath(key.ToString()).AsSpan();
        return key.StartsWith(target, StringComparison.OrdinalIgnoreCase)
            && (key.Length == target.Length || target[^1] == '\\' || key[target.Length] == '\\');
    }

    public static long EstimateDecodedBytes(int displayPixelSize, string? cacheKey = null, int encodedBytes = 0)
    {
        var clamped = Math.Max(1, displayPixelSize);
        var decodedRgbaBytes = (long)clamped * clamped * 4L;
        var payloadBytes = Math.Max(decodedRgbaBytes, Math.Max(0, encodedBytes));
        var keyBytes = (cacheKey?.Length ?? 0) * 2L;
        return payloadBytes + keyBytes;
    }
}
