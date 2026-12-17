use crate::models::{FilePreview, ThumbnailResult};

use crate::utils::resolve_readable_path;
use std::fs;
use std::path::Path;

pub fn read_file_preview(path: String, max_size: Option<u64>) -> Result<FilePreview, String> {
    let path_buf = resolve_readable_path(&path)?;
    if path_buf.is_dir() {
        return Err("Cannot preview a directory".to_string());
    }

    let metadata = fs::metadata(&path_buf).map_err(|e| format!("Failed to get metadata: {e}"))?;
    let size = metadata.len();
    // Cap at 10 MB to prevent memory exhaustion from a malicious/buggy frontend
    const MAX_ALLOWED: u64 = 10 * 1024 * 1024;
    let max_preview_size = max_size.unwrap_or(1024 * 1024).min(MAX_ALLOWED);
    let extension = crate::utils::effective_extension(&path_buf);

    // An online-only file in a cloud folder is not downloaded to be looked
    // at: the answer says what kind of file it is, and why it has no content.
    if !crate::archive::is_archive_virtual_path(&path)
        && crate::file_attributes::leave_unread(&path_buf)
    {
        let (file_type, mime_type) = classify_known_extension(&extension)
            .unwrap_or(("unknown", "application/octet-stream".to_string()));
        return Ok(FilePreview {
            file_type: file_type.to_string(),
            content: None,
            mime_type,
            size,
            encoding: Some(crate::file_attributes::ONLINE_ONLY.to_string()),
        });
    }

    let (file_type, mime_type) = if let Some(known) = classify_known_extension(&extension) {
        known
    } else if size <= max_preview_size {
        // Only read the first 8KB to detect binary content instead of the entire file.
        let detect_size = std::cmp::min(size, 8192) as usize;
        if let Ok(mut file) = fs::File::open(&path_buf) {
            use std::io::Read;
            let mut buffer = vec![0u8; detect_size];
            if let Ok(bytes_read) = file.read(&mut buffer) {
                buffer.truncate(bytes_read);
                if looks_like_text(&buffer) {
                    ("text", "text/plain".to_string())
                } else {
                    ("binary", "application/octet-stream".to_string())
                }
            } else {
                ("unsupported", "application/octet-stream".to_string())
            }
        } else {
            ("unsupported", "application/octet-stream".to_string())
        }
    } else {
        ("unsupported", "application/octet-stream".to_string())
    };

    let (content, encoding) = match file_type {
        "text" => {
            use std::io::Read;
            let truncated = size > max_preview_size;
            let file =
                fs::File::open(&path_buf).map_err(|e| format!("Failed to open file: {e}"))?;
            let mut buffer = Vec::with_capacity(size.min(max_preview_size) as usize);
            file.take(max_preview_size)
                .read_to_end(&mut buffer)
                .map_err(|e| format!("Failed to read file: {e}"))?;
            let (mut text, encoding) = decode_text_bytes(&buffer);
            if truncated {
                text.push_str("\n\n[File truncated...]");
            }
            (Some(text), Some(encoding.to_string()))
        }
        "image" => {
            // Let the frontend load the image directly by file path.
            // This avoids transferring up to 13 MB of Base64 through the IPC pipe.
            (None, Some("path".to_string()))
        }
        // A package of other files: its text, its first sheet, its names or
        // its cover, when it can be read as what its name says. Otherwise
        // nothing, and the preview shows the file-type icon as before.
        "document" | "spreadsheet" | "presentation" | "archive" | "ebook" => {
            match crate::preview_extract::extract(&path_buf, &extension) {
                Some(extracted) => {
                    let (content, encoding) = extracted.into_content_and_encoding();
                    (Some(content), Some(encoding.to_string()))
                }
                None => (None, None),
            }
        }
        _ => (None, None),
    };

    Ok(FilePreview {
        file_type: file_type.to_string(),
        content,
        mime_type,
        size,
        encoding,
    })
}

pub fn generate_thumbnail(path: String, size: Option<u32>) -> Result<Vec<u8>, String> {
    generate_thumbnail_at(path, size, None)
}

/// A JPEG thumbnail of `path`. For a video, `position_percent` says which
/// frame: how far into the video, 1 to 99, and 25 when absent. A picture
/// ignores it.
pub fn generate_thumbnail_at(
    path: String,
    size: Option<u32>,
    position_percent: Option<u8>,
) -> Result<Vec<u8>, String> {
    let extension = Path::new(&path)
        .extension()
        .map(|e| e.to_string_lossy().to_lowercase())
        .unwrap_or_default();
    let is_video = sumafile_imaging::formats::is_video_extension(&extension);
    // Before the path is resolved: resolving a path inside an archive unpacks
    // the entry, and a whole video is not unpacked for one thumbnail.
    if is_video && crate::archive::is_archive_virtual_path(&path) {
        return Err(crate::media::unsupported(&extension));
    }

    let path_buf = resolve_readable_path(&path)?;
    // No thumbnail is worth downloading a file for: the row keeps its icon.
    if !crate::archive::is_archive_virtual_path(&path)
        && crate::file_attributes::leave_unread(&path_buf)
    {
        return Err(crate::file_attributes::ONLINE_ONLY.to_string());
    }
    let built_in = matches!(
        extension.as_str(),
        "jpg" | "jpeg" | "png" | "gif" | "webp" | "bmp"
    );
    // The other formats are decoded by the media process, and video frames
    // by the video process, through a provider the file service registers.
    let provider = if built_in {
        None
    } else if is_video {
        crate::media::media_provider()
    } else {
        crate::media::provider_for(&extension)
    };
    if !built_in && provider.is_none() {
        return Err(crate::media::unsupported(&extension));
    }
    // Part of a video thumbnail's cache key. A picture has no position.
    let position = is_video.then(|| crate::media::video_position(position_percent));

    let thumb_size = size.unwrap_or(128);

    // Check the disk-backed thumbnail cache first (if enabled).
    let metadata = std::fs::metadata(&path_buf).ok();
    let (file_size, file_modified) = metadata
        .as_ref()
        .map(|m| {
            (
                m.len(),
                m.modified().unwrap_or(std::time::SystemTime::UNIX_EPOCH),
            )
        })
        .unwrap_or((0, std::time::SystemTime::UNIX_EPOCH));

    let cache_enabled = crate::thumbnail_cache::is_enabled();

    if cache_enabled {
        if let Some(cached) =
            crate::thumbnail_cache::get_at(&path, file_modified, file_size, thumb_size, position)
        {
            return Ok(cached);
        }
    }

    let jpeg_bytes = match (provider, position) {
        (Some(provider), Some(position)) => {
            crate::media::video_thumbnail(provider.as_ref(), &path_buf, thumb_size, position)?
        }
        (Some(provider), None) => provider.thumbnail(&path_buf, thumb_size)?,
        (None, _) => sumafile_imaging::thumbnail::render(&path_buf, &extension, thumb_size)?,
    };

    if cache_enabled {
        // Store in cache (fire-and-forget; errors are silently ignored).
        crate::thumbnail_cache::put_at(
            &path,
            file_modified,
            file_size,
            thumb_size,
            position,
            &jpeg_bytes,
        );

        // Eviction walks the whole cache, so it is throttled to one pass a
        // minute instead of one thread per thumbnail.
        crate::thumbnail_cache::schedule_eviction();
    }

    Ok(jpeg_bytes)
}

pub fn generate_thumbnails(paths: Vec<String>, size: Option<u32>) -> Vec<ThumbnailResult> {
    const MAX_PARALLEL: usize = 4;
    let chunks: Vec<Vec<String>> = paths
        .chunks(MAX_PARALLEL.max(1))
        .map(|chunk| chunk.to_vec())
        .collect();
    let mut results = Vec::with_capacity(paths.len());
    for chunk in chunks {
        let batch: Vec<ThumbnailResult> = std::thread::scope(|scope| {
            let handles: Vec<_> = chunk
                .into_iter()
                .map(|path| {
                    scope.spawn(move || match generate_thumbnail(path.clone(), size) {
                        Ok(data) => ThumbnailResult {
                            path,
                            data: Some(data),
                            error: None,
                        },
                        Err(e) => ThumbnailResult {
                            path,
                            data: None,
                            error: Some(e),
                        },
                    })
                })
                .collect();
            handles.into_iter().map(|h| h.join().unwrap()).collect()
        });
        results.extend(batch);
    }
    results
}

/// Text detection for files without a known extension. A UTF-16 BOM counts as
/// text even though the encoding is full of NUL bytes.
fn looks_like_text(buffer: &[u8]) -> bool {
    if buffer.starts_with(&[0xFF, 0xFE]) || buffer.starts_with(&[0xFE, 0xFF]) {
        return true;
    }
    buffer
        .iter()
        .all(|&b| b != 0 && (b >= 32 || b == 9 || b == 10 || b == 13))
}

/// Decode a text preview: honour UTF-8 and UTF-16 byte-order marks, and fall
/// back to lossy UTF-8 instead of refusing the whole preview for one stray
/// Latin-1 byte.
fn decode_text_bytes(bytes: &[u8]) -> (String, &'static str) {
    if let Some(rest) = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]) {
        return (String::from_utf8_lossy(rest).into_owned(), "utf-8");
    }
    if let Some(rest) = bytes.strip_prefix(&[0xFF, 0xFE]) {
        let units: Vec<u16> = rest
            .as_chunks::<2>()
            .0
            .iter()
            .map(|pair| u16::from_le_bytes(*pair))
            .collect();
        return (String::from_utf16_lossy(&units), "utf-16le");
    }
    if let Some(rest) = bytes.strip_prefix(&[0xFE, 0xFF]) {
        let units: Vec<u16> = rest
            .as_chunks::<2>()
            .0
            .iter()
            .map(|pair| u16::from_be_bytes(*pair))
            .collect();
        return (String::from_utf16_lossy(&units), "utf-16be");
    }
    (String::from_utf8_lossy(bytes).into_owned(), "utf-8")
}

fn classify_known_extension(extension: &str) -> Option<(&'static str, String)> {
    let extension = extension.to_ascii_lowercase();
    let mime = |value: &'static str| value.to_string();
    match extension.as_str() {
        "txt" => Some(("text", mime("text/plain"))),
        "md" | "markdown" | "mdx" => Some(("text", mime("text/markdown"))),
        "json" | "jsonc" | "map" => Some(("text", mime("application/json"))),
        "jsonl" | "ndjson" => Some(("text", mime("application/x-ndjson"))),
        "xml" | "xaml" => Some(("text", mime("application/xml"))),
        "yaml" | "yml" => Some(("text", mime("application/yaml"))),
        "toml" | "ini" | "cfg" | "conf" | "config" | "properties" | "env" | "editorconfig"
        | "gitignore" | "gitattributes" | "npmrc" | "log" | "srt" | "vtt" | "ass" | "ssa"
        | "lrc" | "nfo" | "cue" | "m3u" | "m3u8" | "pls" | "diff" | "patch" | "reg" | "lock"
        | "adoc" | "asciidoc" | "rst" | "tex" => Some(("text", mime("text/plain"))),
        "csv" => Some(("text", mime("text/csv"))),
        "tsv" => Some(("text", mime("text/tab-separated-values"))),
        "html" | "htm" => Some(("text", mime("text/html"))),
        "css" => Some(("text", mime("text/css"))),
        "scss" | "sass" | "less" => Some(("text", format!("text/x-{extension}"))),
        "rs" | "js" | "mjs" | "cjs" | "ts" | "jsx" | "tsx" | "py" | "rb" | "go" | "java" | "c"
        | "cc" | "cpp" | "cxx" | "h" | "hh" | "hpp" | "hxx" | "cs" | "php" | "swift" | "kt"
        | "kts" | "scala" | "sh" | "bash" | "zsh" | "fish" | "ps1" | "bat" | "cmd" | "sql"
        | "r" | "lua" | "pl" | "pm" | "perl" | "ex" | "exs" | "erl" | "hrl" | "fs" | "fsx"
        | "fsi" | "vb" | "clj" | "cljs" | "groovy" | "gradle" | "dart" | "vue" | "svelte"
        | "astro" => Some(("text", format!("text/x-{extension}"))),
        "png" => Some(("image", mime("image/png"))),
        "jpg" | "jpeg" | "jpe" | "jfif" => Some(("image", mime("image/jpeg"))),
        "gif" => Some(("image", mime("image/gif"))),
        "webp" => Some(("image", mime("image/webp"))),
        "bmp" | "dib" => Some(("image", mime("image/bmp"))),
        "svg" => Some(("image", mime("image/svg+xml"))),
        "ico" | "cur" => Some(("image", mime("image/x-icon"))),
        "tif" | "tiff" => Some(("image", mime("image/tiff"))),
        "heic" | "heif" => Some(("image", mime("image/heif"))),
        "avif" | "avifs" => Some(("image", mime("image/avif"))),
        "jxl" => Some(("image", mime("image/jxl"))),
        "jp2" | "j2k" | "jpf" => Some(("image", mime("image/jp2"))),
        "tga" => Some(("image", mime("image/x-tga"))),
        "dds" => Some(("image", mime("image/vnd-ms.dds"))),
        "exr" => Some(("image", mime("image/aces"))),
        "hdr" => Some(("image", mime("image/vnd.radiance"))),
        "qoi" => Some(("image", mime("image/qoi"))),
        "pnm" | "pbm" | "pgm" | "ppm" | "pam" => Some(("image", mime("image/x-portable-anymap"))),
        "dng" | "arw" | "cr2" | "cr3" | "nef" | "orf" | "rw2" | "raf" | "srw" | "pef" | "x3f"
        | "nrw" | "srf" | "sr2" | "erf" | "3fr" | "mos" | "dcr" | "kdc" => {
            Some(("image", mime("image/x-camera-raw")))
        }
        "psd" | "psb" => Some(("image", mime("image/vnd.adobe.photoshop"))),
        "kra" => Some(("image", mime("application/x-krita"))),
        "ora" => Some(("image", mime("image/openraster"))),
        "pdf" => Some(("pdf", mime("application/pdf"))),
        "mp3" => Some(("audio", mime("audio/mpeg"))),
        "wav" => Some(("audio", mime("audio/wav"))),
        "flac" => Some(("audio", mime("audio/flac"))),
        "aac" => Some(("audio", mime("audio/aac"))),
        "m4a" => Some(("audio", mime("audio/mp4"))),
        "ogg" | "oga" => Some(("audio", mime("audio/ogg"))),
        "opus" => Some(("audio", mime("audio/opus"))),
        "wma" => Some(("audio", mime("audio/x-ms-wma"))),
        "aiff" | "aif" => Some(("audio", mime("audio/aiff"))),
        "mid" | "midi" => Some(("audio", mime("audio/midi"))),
        "wv" => Some(("audio", mime("audio/x-wavpack"))),
        "ape" => Some(("audio", mime("audio/ape"))),
        "alac" => Some(("audio", mime("audio/alac"))),
        "amr" => Some(("audio", mime("audio/amr"))),
        "caf" => Some(("audio", mime("audio/x-caf"))),
        "mka" => Some(("audio", mime("audio/x-matroska"))),
        "ra" => Some(("audio", mime("audio/vnd.rn-realaudio"))),
        "mp4" | "m4v" | "f4v" => Some(("video", mime("video/mp4"))),
        "mov" | "qt" => Some(("video", mime("video/quicktime"))),
        "webm" => Some(("video", mime("video/webm"))),
        "mkv" | "mk3d" => Some(("video", mime("video/x-matroska"))),
        "avi" | "divx" => Some(("video", mime("video/x-msvideo"))),
        "wmv" | "asf" => Some(("video", mime("video/x-ms-wmv"))),
        "mpg" | "mpeg" | "mpe" | "m2v" | "vob" => Some(("video", mime("video/mpeg"))),
        "m2ts" | "mts" => Some(("video", mime("video/mp2t"))),
        "flv" => Some(("video", mime("video/x-flv"))),
        "3gp" | "3g2" => Some(("video", mime("video/3gpp"))),
        "ogv" => Some(("video", mime("video/ogg"))),
        "mxf" => Some(("video", mime("application/mxf"))),
        "rm" | "rmvb" => Some(("video", mime("application/vnd.rn-realmedia"))),
        "h264" => Some(("video", mime("video/h264"))),
        "h265" | "hevc" => Some(("video", mime("video/h265"))),
        "y4m" => Some(("video", mime("video/x-yuv4mpeg"))),
        "doc" => Some(("document", mime("application/msword"))),
        "docx" => Some((
            "document",
            mime("application/vnd.openxmlformats-officedocument.wordprocessingml.document"),
        )),
        "rtf" => Some(("document", mime("application/rtf"))),
        "odt" => Some(("document", mime("application/vnd.oasis.opendocument.text"))),
        "pages" | "wpd" => Some(("document", mime("application/octet-stream"))),
        "xls" => Some(("spreadsheet", mime("application/vnd.ms-excel"))),
        "xlsx" | "xlsm" => Some((
            "spreadsheet",
            mime("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
        )),
        "ods" => Some((
            "spreadsheet",
            mime("application/vnd.oasis.opendocument.spreadsheet"),
        )),
        "numbers" => Some(("spreadsheet", mime("application/octet-stream"))),
        "ppt" => Some(("presentation", mime("application/vnd.ms-powerpoint"))),
        "pptx" | "pptm" => Some((
            "presentation",
            mime("application/vnd.openxmlformats-officedocument.presentationml.presentation"),
        )),
        "odp" => Some((
            "presentation",
            mime("application/vnd.oasis.opendocument.presentation"),
        )),
        "zip" | "zipx" => Some(("archive", mime("application/zip"))),
        "7z" => Some(("archive", mime("application/x-7z-compressed"))),
        "rar" => Some(("archive", mime("application/vnd.rar"))),
        "tar" => Some(("archive", mime("application/x-tar"))),
        "gz" | "tgz" => Some(("archive", mime("application/gzip"))),
        "bz2" | "tbz" | "tbz2" => Some(("archive", mime("application/x-bzip2"))),
        "xz" | "txz" => Some(("archive", mime("application/x-xz"))),
        "zst" | "tzst" => Some(("archive", mime("application/zstd"))),
        "cab" => Some(("archive", mime("application/vnd.ms-cab-compressed"))),
        "jar" => Some(("archive", mime("application/java-archive"))),
        "apk" | "ipa" | "crx" | "xpi" => Some(("package", mime("application/octet-stream"))),
        "exe" | "com" | "dll" | "sys" | "drv" | "ocx" | "scr" | "msi" | "msp" | "appx" | "msix"
        | "deb" | "rpm" => Some(("executable", mime("application/octet-stream"))),
        "ttf" => Some(("font", mime("font/ttf"))),
        "otf" => Some(("font", mime("font/otf"))),
        "woff" => Some(("font", mime("font/woff"))),
        "woff2" => Some(("font", mime("font/woff2"))),
        "eot" | "fon" => Some(("font", mime("application/octet-stream"))),
        "db" | "sqlite" | "sqlite3" | "mdb" | "accdb" | "dbf" | "parquet" | "orc" => {
            Some(("database", mime("application/octet-stream")))
        }
        "iso" | "img" | "dmg" | "vhd" | "vhdx" | "vmdk" | "qcow" | "qcow2" => {
            Some(("disk-image", mime("application/octet-stream")))
        }
        "epub" => Some(("ebook", mime("application/epub+zip"))),
        "mobi" | "azw" | "azw3" | "fb2" => Some(("ebook", mime("application/octet-stream"))),
        "eml" => Some(("email", mime("message/rfc822"))),
        "msg" | "pst" | "ost" => Some(("email", mime("application/octet-stream"))),
        "ics" => Some(("calendar", mime("text/calendar"))),
        "vcf" => Some(("contact", mime("text/vcard"))),
        "cer" | "crt" | "der" | "pem" | "pfx" | "p12" | "csr" | "key" => {
            Some(("certificate", mime("application/octet-stream")))
        }
        "ai" | "eps" | "indd" | "xd" | "fig" | "sketch" | "afdesign" => {
            Some(("design", mime("application/octet-stream")))
        }
        "obj" | "fbx" | "stl" | "blend" | "dae" | "gltf" | "glb" | "3ds" | "ply" => {
            Some(("model", mime("application/octet-stream")))
        }
        "dwg" | "dxf" => Some(("cad", mime("application/octet-stream"))),
        "torrent" => Some(("torrent", mime("application/x-bittorrent"))),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::{classify_known_extension, read_file_preview};
    use std::{fs, path::PathBuf};

    /// Formats the media process decodes are pictures to the preview pane,
    /// which then asks for them through `render_image_preview`.
    #[test]
    fn the_preview_table_calls_media_process_formats_images() {
        for extension in sumafile_imaging::formats::MEDIA_PROCESS_EXTENSIONS {
            let kind = classify_known_extension(extension).map(|(kind, _)| kind);
            assert_eq!(kind, Some("image"), ".{extension}");
        }
    }

    #[test]
    fn classify_known_extension_keeps_inline_preview_types() {
        for (extension, expected_kind) in [
            ("txt", "text"),
            ("mdx", "text"),
            ("json", "text"),
            ("jsonl", "text"),
            ("rs", "text"),
            ("png", "image"),
            ("avif", "image"),
            ("cr2", "image"),
            ("svg", "image"),
            ("webp", "image"),
            ("pdf", "pdf"),
            ("mp3", "audio"),
            ("wv", "audio"),
            ("mp4", "video"),
            ("m2ts", "video"),
            ("ogv", "video"),
        ] {
            let (kind, _) = classify_known_extension(extension).expect("extension is known");
            assert_eq!(kind, expected_kind, "{extension}");
        }
    }

    #[test]
    fn classify_known_extension_covers_icon_preview_types() {
        for (extension, expected_kind) in [
            ("docx", "document"),
            ("xlsx", "spreadsheet"),
            ("pptx", "presentation"),
            ("zip", "archive"),
            ("apk", "package"),
            ("exe", "executable"),
            ("ttf", "font"),
            ("sqlite", "database"),
            ("iso", "disk-image"),
            ("epub", "ebook"),
            ("eml", "email"),
            ("cer", "certificate"),
            ("sketch", "design"),
            ("stl", "model"),
            ("dwg", "cad"),
            ("torrent", "torrent"),
        ] {
            let (kind, _) = classify_known_extension(extension).expect("extension is known");
            assert_eq!(kind, expected_kind, "{extension}");
        }
    }

    #[test]
    fn read_file_preview_reports_known_icon_preview_category() {
        let path = temp_preview_file("sample.docx", b"not a real office package");
        let preview =
            read_file_preview(path.to_string_lossy().to_string(), Some(128)).expect("preview");
        fs::remove_file(path).ok();

        assert_eq!(preview.file_type, "document");
        assert_eq!(
            preview.mime_type,
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document"
        );
        assert_eq!(preview.content, None);
    }

    #[test]
    fn read_file_preview_does_not_inline_pdf_content() {
        let path = temp_preview_file("sample.pdf", b"%PDF-1.7\nnot a full pdf");
        let preview = read_file_preview(path.to_string_lossy().to_string(), Some(2_000_000))
            .expect("preview");
        fs::remove_file(path).ok();

        assert_eq!(preview.file_type, "pdf");
        assert_eq!(preview.mime_type, "application/pdf");
        assert_eq!(preview.content, None);
        assert_eq!(preview.encoding, None);
    }

    #[test]
    fn read_file_preview_reports_media_without_inline_content() {
        for (name, expected_kind, expected_mime) in [
            ("sample.mp3", "audio", "audio/mpeg"),
            ("sample.mp4", "video", "video/mp4"),
        ] {
            let path = temp_preview_file(name, b"not real media bytes");
            let preview = read_file_preview(path.to_string_lossy().to_string(), Some(2_000_000))
                .expect("preview");
            fs::remove_file(path).ok();

            assert_eq!(preview.file_type, expected_kind);
            assert_eq!(preview.mime_type, expected_mime);
            assert_eq!(preview.content, None);
            assert_eq!(preview.encoding, None);
        }
    }

    /// `.txt` files saved by Notepad in UTF-16 (BOM) are text, not an error.
    #[test]
    fn read_file_preview_decodes_utf16_text_with_bom() {
        let mut bytes = vec![0xFF, 0xFE];
        for unit in "héllo wörld".encode_utf16() {
            bytes.extend_from_slice(&unit.to_le_bytes());
        }
        let path = temp_preview_file("notes-utf16.txt", &bytes);
        let preview =
            read_file_preview(path.to_string_lossy().to_string(), Some(4096)).expect("preview");
        fs::remove_file(path).ok();
        assert_eq!(preview.content.as_deref(), Some("héllo wörld"));
        assert_eq!(preview.encoding.as_deref(), Some("utf-16le"));
    }

    /// A Latin-1 byte must not turn the whole preview into an error.
    #[test]
    fn read_file_preview_is_lossy_for_invalid_utf8() {
        let path = temp_preview_file("latin1.ini", &[b'c', b'a', b'f', 0xE9, b'=', b'1', 10]);
        let preview =
            read_file_preview(path.to_string_lossy().to_string(), Some(4096)).expect("preview");
        fs::remove_file(path).ok();
        let content = preview.content.expect("text content");
        assert!(content.starts_with("caf"), "{content}");
        assert!(content.contains("=1"), "{content}");
    }

    #[test]
    fn read_file_preview_gives_the_text_of_a_word_document_and_keeps_its_kind() {
        use std::io::Write;
        let path = std::env::temp_dir().join(format!(
            "simplefile-preview-{}-extracted.docx",
            std::process::id()
        ));
        {
            let mut zip = zip::ZipWriter::new(fs::File::create(&path).expect("create"));
            zip.start_file(
                "word/document.xml",
                zip::write::SimpleFileOptions::default(),
            )
            .expect("start");
            zip.write_all(b"<w:document><w:p><w:t>Hello</w:t></w:p></w:document>")
                .expect("write");
            zip.finish().expect("finish");
        }
        let preview =
            read_file_preview(path.to_string_lossy().to_string(), Some(128)).expect("preview");
        fs::remove_file(path).ok();

        // The kind stays "document": Open with, the icon and the facts go by it.
        assert_eq!(preview.file_type, "document");
        assert_eq!(preview.content.as_deref(), Some("Hello"));
        assert_eq!(
            preview.encoding.as_deref(),
            Some(crate::preview_extract::ENCODING_TEXT)
        );
    }

    fn temp_preview_file(name: &str, content: &[u8]) -> PathBuf {
        let path =
            std::env::temp_dir().join(format!("simplefile-preview-{}-{name}", std::process::id()));
        fs::write(&path, content).expect("write temp preview file");
        path
    }
}
