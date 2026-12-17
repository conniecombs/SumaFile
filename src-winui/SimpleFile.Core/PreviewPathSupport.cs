namespace SimpleFile.Core;

public static class PreviewPathSupport
{
    public static async Task<bool> CanUsePathBackedPreviewAsync(string? path, string? fileType,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return IsPathBackedPreviewType(fileType) && !string.IsNullOrWhiteSpace(path)
            && await FileStampOnDisk.ReadAsync(path, cancellationToken).ConfigureAwait(false) is not null;
    }

    public static bool IsPathBackedPreviewType(string? fileType)
    {
        return IsImagePreviewType(fileType) || IsPdfPreviewType(fileType) || IsMediaPreviewType(fileType);
    }

    public static bool IsImagePreviewType(string? fileType)
    {
        return string.Equals(fileType, "image", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPdfPreviewType(string? fileType)
    {
        return string.Equals(fileType, "pdf", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsMediaPreviewType(string? fileType)
    {
        return string.Equals(fileType, "audio", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileType, "video", StringComparison.OrdinalIgnoreCase);
    }
}
