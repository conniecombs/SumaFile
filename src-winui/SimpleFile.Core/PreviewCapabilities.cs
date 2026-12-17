using SimpleFile.Ipc;

namespace SimpleFile.Core;

public enum PreviewCapabilityKind
{
    IconOnly,
    RawText,
    RenderableHtml,
    ImageInline,
    PdfInline,
    MediaInline,
    MetadataRich,
}

public static class PreviewCapabilities
{
    /// <summary>What the preview pane says under the icon of a file the service did not read.</summary>
    public const string OnlineOnlyMessage =
        "Online only. SumaFile does not download a file to preview it. Open the file, or allow it under Settings, Storage & Cache.";

    /// <summary>The service left the file alone because reading it would download it from a cloud folder.</summary>
    public static bool IsOnlineOnly(FilePreview preview) =>
        string.Equals(preview.Encoding, CloudAvailability.OnlineOnlyMarker, StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> HtmlRenderableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "md",
        "markdown",
        "mdx",
        "html",
        "htm",
        "json",
        "jsonc",
        "map",
        "jsonl",
        "ndjson",
        "csv",
        "tsv",
        "xml",
        "xaml",
        "yaml",
        "yml",
        "toml",
        "adoc",
        "asciidoc",
        "rst",
    };

    private static readonly HashSet<string> MetadataRichTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image",
        "pdf",
        "audio",
        "video",
        "office",
        "data",
        "archive",
        "font",
        "ebook",
        "email",
        "calendar",
        "contact",
        "certificate",
    };

    public static PreviewCapabilityKind Classify(string? path, FilePreview? preview)
    {
        if (preview is null)
        {
            return PreviewCapabilityKind.IconOnly;
        }

        if (CanRenderAsHtml(path, preview))
        {
            return PreviewCapabilityKind.RenderableHtml;
        }

        if (IsImage(preview) || IsExtractedImage(preview))
        {
            return PreviewCapabilityKind.ImageInline;
        }

        if (IsExtractedText(preview))
        {
            return PreviewCapabilityKind.RawText;
        }

        if (PreviewPathSupport.IsPdfPreviewType(preview.FileType))
        {
            return PreviewCapabilityKind.PdfInline;
        }

        if (PreviewPathSupport.IsMediaPreviewType(preview.FileType))
        {
            return PreviewCapabilityKind.MediaInline;
        }

        if (string.Equals(preview.FileType, "text", StringComparison.OrdinalIgnoreCase))
        {
            return PreviewCapabilityKind.RawText;
        }

        return MetadataRichTypes.Contains(preview.FileType)
            ? PreviewCapabilityKind.MetadataRich
            : PreviewCapabilityKind.IconOnly;
    }

    /// <summary>
    /// What the file service took out of a file that is a package of other files, named in the preview's
    /// <c>encoding</c>: the text of a Word, PowerPoint or OpenDocument file or the names in an archive
    /// (<see cref="ExtractedText"/>), the first sheet of a workbook as CSV (<see cref="ExtractedCsv"/>), or
    /// an EPUB's cover as a base64 picture (<see cref="ExtractedImage"/>). The preview's file type stays the
    /// file's own ("document", "archive", ...), so everything that goes by the type is as before.
    /// </summary>
    public const string ExtractedText = "extracted-text";
    public const string ExtractedCsv = "extracted-csv";
    public const string ExtractedImage = "extracted-image";

    public static bool IsExtractedText(FilePreview? preview) => IsExtracted(preview, ExtractedText);

    public static bool IsExtractedCsv(FilePreview? preview) => IsExtracted(preview, ExtractedCsv);

    public static bool IsExtractedImage(FilePreview? preview) => IsExtracted(preview, ExtractedImage);

    private static bool IsExtracted(FilePreview? preview, string encoding) =>
        preview?.Content is not null && string.Equals(preview.Encoding, encoding, StringComparison.Ordinal);

    public static bool CanRenderAsHtml(string? path, FilePreview? preview)
    {
        if (preview?.Content is null)
        {
            return false;
        }

        // A workbook's first sheet is drawn as the table a .csv file gets.
        if (IsExtractedCsv(preview))
        {
            return true;
        }

        // Any other content of a package is not its file's own text: a .html entry's name inside a
        // listing, or a document's words, are never rendered as markup.
        if (IsExtractedText(preview) || IsExtractedImage(preview))
        {
            return false;
        }

        var extension = ExtensionFor(path);
        return HtmlRenderableExtensions.Contains(extension)
            || string.Equals(preview.MimeType, "text/html", StringComparison.OrdinalIgnoreCase)
            || string.Equals(preview.MimeType, "text/markdown", StringComparison.OrdinalIgnoreCase)
            || string.Equals(preview.MimeType, "text/csv", StringComparison.OrdinalIgnoreCase)
            || string.Equals(preview.MimeType, "text/tab-separated-values", StringComparison.OrdinalIgnoreCase)
            || string.Equals(preview.MimeType, "application/json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(preview.MimeType, "application/xml", StringComparison.OrdinalIgnoreCase)
            || string.Equals(preview.MimeType, "application/yaml", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsImage(FilePreview? preview) =>
        string.Equals(preview?.FileType, "image", StringComparison.OrdinalIgnoreCase);

    public static bool IsVideo(FilePreview? preview) =>
        string.Equals(preview?.FileType, "video", StringComparison.OrdinalIgnoreCase);

    public static bool ShouldRenderHtml(UiSettings settings, string? path, FilePreview? preview) =>
        settings.PreviewRenderHtml && CanRenderAsHtml(path, preview);

    public static bool ShouldPreviewVideo(UiSettings settings, FilePreview? preview) =>
        settings.PreviewVideoPlaybackEnabled && IsVideo(preview);

    public static string ExtensionFor(string? path)
    {
        var extension = Path.GetExtension(path ?? "");
        return extension.Trim().TrimStart('.').ToLowerInvariant();
    }
}
