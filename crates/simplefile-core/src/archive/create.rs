use std::path::{Path, PathBuf};

use super::engine::EngineContext;

pub fn create_archive(
    paths: Vec<String>,
    archive_path: String,
    format: String,
) -> Result<(), String> {
    create_archive_with(paths, archive_path, format, &EngineContext::untracked())
}

/// Create `archive_path` from `paths`. Built-in formats only honour a
/// cancel that is already set; an engine gets the context itself.
pub fn create_archive_with(
    paths: Vec<String>,
    archive_path: String,
    format: String,
    ctx: &EngineContext<'_>,
) -> Result<(), String> {
    ctx.check_cancelled()?;
    validate_archive_create_request(&paths, &archive_path)?;

    let normalized_format = format.trim().trim_start_matches('.').to_ascii_lowercase();
    match normalized_format.as_str() {
        "zip" => create_built_in_via_temp(&archive_path, ".zip", |temp| {
            create_zip_archive(&paths, temp)
        }),
        "tar" => create_built_in_via_temp(&archive_path, ".tar", |temp| {
            create_tar_archive(&paths, temp, None)
        }),
        "tar.gz" | "tgz" => create_built_in_via_temp(&archive_path, ".tar.gz", |temp| {
            create_tar_archive(&paths, temp, Some("gz"))
        }),
        "rar" => Err(
            "RAR creation is not supported by SumaFile. Use ZIP, TAR or TAR.GZ, or an archive format a plugin adds."
                .to_string(),
        ),
        _ => create_engine_archive(&paths, &archive_path, &normalized_format, ctx)
            .unwrap_or_else(|| {
                Err(
                    match super::placeholders::unavailable_note_for_label(&normalized_format) {
                        Some(note) => note.to_string(),
                        None => format!("Unsupported format: {format}"),
                    },
                )
            }),
    }
}

/// Hand creation to a registered engine when one serves the archive's
/// extension and that extension is the requested format. `None` means no
/// engine applies.
fn create_engine_archive(
    paths: &[String],
    archive_path: &str,
    normalized_format: &str,
    ctx: &EngineContext<'_>,
) -> Option<Result<(), String>> {
    let archive = Path::new(archive_path);
    let (engine, format) = super::engine::engine_for_path(archive)?;
    if super::engine::format_label(&format) != normalized_format {
        return None;
    }
    if !format.can_create {
        return Some(Err(format!(
            "{} cannot create {} archives",
            engine.name(),
            format.extension
        )));
    }
    let sources: Vec<PathBuf> = paths.iter().map(PathBuf::from).collect();
    Some(create_engine_archive_via_temp(
        engine.as_ref(),
        &format.extension,
        archive,
        &sources,
        ctx,
    ))
}

/// The engine writes a temp file beside the target, which is renamed into
/// place only once the engine succeeds, so a failed or cancelled create
/// never leaves a partial archive under the requested name. The rename
/// never replaces a file that appeared meanwhile.
fn create_engine_archive_via_temp(
    engine: &dyn super::engine::ArchiveEngine,
    extension: &str,
    archive: &Path,
    sources: &[PathBuf],
    ctx: &EngineContext<'_>,
) -> Result<(), String> {
    let temp = super::path::unique_engine_temp_path(archive, extension)?;
    let result = engine.create(&temp, sources, ctx).and_then(|()| {
        if !temp.is_file() {
            return Err(format!(
                "{} did not create {}",
                engine.name(),
                archive.display()
            ));
        }
        crate::path_conflict::rename_exclusive(&temp, archive).map_err(|e| {
            if e.kind() == std::io::ErrorKind::AlreadyExists {
                format!("Archive already exists: {}", archive.to_string_lossy())
            } else {
                format!("Failed to move the new archive into place: {e}")
            }
        })
    });
    if result.is_err() {
        let _ = std::fs::remove_file(&temp);
    }
    result
}

/// A built-in format is written to a temporary file beside the target, as an
/// engine's archive is, and takes its name only when it is whole. A create
/// that fails, because an input cannot be read or the drive is full, leaves
/// nothing under the archive's name: what it had written used to stay there,
/// looked like an archive, and stood in the way of trying again. The rename
/// never replaces a file that appeared meanwhile.
fn create_built_in_via_temp(
    archive_path: &str,
    extension: &str,
    write: impl FnOnce(&str) -> Result<(), String>,
) -> Result<(), String> {
    let archive = Path::new(archive_path);
    let temp = super::path::unique_engine_temp_path(archive, extension)?;
    let result = write(&temp.to_string_lossy()).and_then(|()| {
        crate::path_conflict::rename_exclusive(&temp, archive).map_err(|e| {
            if e.kind() == std::io::ErrorKind::AlreadyExists {
                format!("Archive already exists: {}", archive.to_string_lossy())
            } else {
                format!("Failed to move the new archive into place: {e}")
            }
        })
    });
    if result.is_err() {
        let _ = std::fs::remove_file(&temp);
    }
    result
}

/// What a selected input is, without following a link it may be: `Ok(true)`
/// for a folder, `Ok(false)` for a file. An input that is gone, or is
/// something an archive does not take, is an error that names it: left out
/// without a word, the archive was reported as made and held less than was
/// selected.
fn selected_input_is_dir(path: &Path, path_str: &str) -> Result<bool, String> {
    let meta = std::fs::metadata(path).map_err(|error| {
        if error.kind() == std::io::ErrorKind::NotFound {
            format!("{path_str} is no longer there; the archive was not made")
        } else {
            format!("{path_str} cannot be read ({error}); the archive was not made")
        }
    })?;
    if meta.is_dir() {
        Ok(true)
    } else if meta.is_file() {
        Ok(false)
    } else {
        Err(format!(
            "{path_str} is neither a file nor a folder; the archive was not made"
        ))
    }
}

fn validate_archive_create_request(paths: &[String], archive_path: &str) -> Result<(), String> {
    let archive_path = Path::new(archive_path);
    if archive_path.exists() {
        return Err(format!(
            "Archive already exists: {}",
            archive_path.to_string_lossy()
        ));
    }

    let archive_abs = absolute_path_for_new_file(archive_path)?;
    for source in paths {
        let source_path = Path::new(source);
        let Ok(source_abs) = std::fs::canonicalize(source_path) else {
            continue;
        };

        if archive_abs == source_abs || source_abs.is_dir() && archive_abs.starts_with(&source_abs)
        {
            return Err(format!(
                "Archive output cannot be inside a selected source: {}",
                archive_abs.to_string_lossy()
            ));
        }
    }

    Ok(())
}

fn absolute_path_for_new_file(path: &Path) -> Result<PathBuf, String> {
    let parent = path
        .parent()
        .filter(|parent| !parent.as_os_str().is_empty())
        .unwrap_or_else(|| Path::new("."));
    let file_name = path
        .file_name()
        .ok_or_else(|| "Archive output must include a file name.".to_string())?;
    let parent = std::fs::canonicalize(parent)
        .map_err(|e| format!("Cannot resolve archive output directory: {e}"))?;
    Ok(parent.join(file_name))
}

pub(super) fn create_zip_archive(paths: &[String], archive_path: &str) -> Result<(), String> {
    let file = create_new_archive_file(archive_path)?;
    let mut zip = zip::ZipWriter::new(file);
    let options = zip::write::SimpleFileOptions::default()
        .compression_method(zip::CompressionMethod::Deflated);
    for path_str in paths {
        let path = Path::new(path_str);
        let name = path
            .file_name()
            .ok_or_else(|| format!("Cannot get file name for: {path_str}"))?
            .to_string_lossy();
        if selected_input_is_dir(path, path_str)? {
            zip.add_directory(name.as_ref(), options)
                .map_err(|e| e.to_string())?;
            add_dir_to_zip(&mut zip, path, name.as_ref(), options)?;
        } else {
            zip.start_file(name.as_ref(), with_source_mtime(options, path))
                .map_err(|e| e.to_string())?;
            // Stream file contents rather than reading into a Vec to avoid
            // memory exhaustion when archiving large files.
            let mut src = std::fs::File::open(path).map_err(|e| e.to_string())?;
            std::io::copy(&mut src, &mut zip).map_err(|e| e.to_string())?;
        }
    }
    zip.finish().map_err(|e| e.to_string())?;
    Ok(())
}

/// Carry the source file's modification time into the zip entry. Without it
/// every entry (and every rebuilt archive) is stamped "now".
pub(super) fn with_source_mtime(
    options: zip::write::SimpleFileOptions,
    path: &Path,
) -> zip::write::SimpleFileOptions {
    use chrono::{Datelike, Timelike};
    let Some(modified) = std::fs::metadata(path).and_then(|m| m.modified()).ok() else {
        return options;
    };
    let local: chrono::DateTime<chrono::Local> = modified.into();
    let Ok(year) = u16::try_from(local.year()) else {
        return options;
    };
    match zip::DateTime::from_date_and_time(
        year,
        local.month() as u8,
        local.day() as u8,
        local.hour() as u8,
        local.minute() as u8,
        local.second() as u8,
    ) {
        Ok(stamp) => options.last_modified_time(stamp),
        Err(_) => options,
    }
}

pub(super) fn add_dir_to_zip<W: std::io::Write + std::io::Seek>(
    zip: &mut zip::ZipWriter<W>,
    dir: &Path,
    prefix: &str,
    options: zip::write::SimpleFileOptions,
) -> Result<(), String> {
    for entry in std::fs::read_dir(dir).map_err(|e| e.to_string())? {
        let entry = entry.map_err(|e| e.to_string())?;
        let path = entry.path();
        let name = format!("{}/{}", prefix, entry.file_name().to_string_lossy());
        // Use symlink_metadata so we never follow circular symlinks into
        // infinite recursion during directory traversal.
        // An entry that cannot be told apart is an error, not one entry less.
        let ft = entry
            .file_type()
            .map_err(|e| format!("{}: {e}", path.display()))?;
        if ft.is_file() {
            zip.start_file(&name, with_source_mtime(options, &path))
                .map_err(|e| e.to_string())?;
            // Stream rather than buffering the whole file to prevent OOM.
            let mut src = std::fs::File::open(&path).map_err(|e| e.to_string())?;
            std::io::copy(&mut src, zip).map_err(|e| e.to_string())?;
        } else if ft.is_dir() {
            zip.add_directory(&name, options)
                .map_err(|e| e.to_string())?;
            add_dir_to_zip(zip, &path, &name, options)?;
        }
        // Symlinks are intentionally skipped to avoid loops.
    }
    Ok(())
}

pub(super) fn create_tar_archive(
    paths: &[String],
    archive_path: &str,
    compression: Option<&str>,
) -> Result<(), String> {
    let file = create_new_archive_file(archive_path)?;
    write_tar(file, paths, compression)
}

pub(super) fn write_tar<F: std::io::Write>(
    file: F,
    paths: &[String],
    compression: Option<&str>,
) -> Result<(), String> {
    fn add_paths_to_tar<W: std::io::Write>(
        archive: &mut tar::Builder<W>,
        paths: &[String],
    ) -> Result<(), String> {
        for path_str in paths {
            let path = Path::new(path_str);
            let name = path
                .file_name()
                .ok_or_else(|| format!("Cannot get file name for: {path_str}"))?
                .to_string_lossy();
            if selected_input_is_dir(path, path_str)? {
                archive
                    .append_dir(name.as_ref(), path)
                    .map_err(|e| e.to_string())?;
                add_dir_to_tar(archive, path, Path::new(name.as_ref()))?;
            } else {
                archive
                    .append_path_with_name(path, name.as_ref())
                    .map_err(|e| e.to_string())?;
            }
        }
        Ok(())
    }

    match compression {
        Some("gz") => {
            let encoder = flate2::write::GzEncoder::new(file, flate2::Compression::default());
            let mut archive = tar::Builder::new(encoder);
            add_paths_to_tar(&mut archive, paths)?;
            // The last block and the gzip trailer are written here. Left to
            // the encoder's drop, a failure to write them was never seen.
            archive
                .into_inner()
                .map_err(|e| e.to_string())?
                .finish()
                .map_err(|e| e.to_string())?;
        }
        None => {
            let mut archive = tar::Builder::new(file);
            add_paths_to_tar(&mut archive, paths)?;
            archive.finish().map_err(|e| e.to_string())?;
        }
        _ => return Err("Unsupported compression".to_string()),
    }
    Ok(())
}

/// Adds what `dir` holds under `prefix`, as `add_dir_to_zip` does: links are
/// left out. Followed, a link to a folder above walked the tree again and
/// again, and a link to a folder elsewhere put that folder in the archive.
fn add_dir_to_tar<W: std::io::Write>(
    archive: &mut tar::Builder<W>,
    dir: &Path,
    prefix: &Path,
) -> Result<(), String> {
    let mut entries: Vec<std::fs::DirEntry> = std::fs::read_dir(dir)
        .map_err(|e| e.to_string())?
        .collect::<Result<_, _>>()
        .map_err(|e| e.to_string())?;
    entries.sort_by_key(std::fs::DirEntry::file_name);
    for entry in entries {
        let file_type = entry.file_type().map_err(|e| e.to_string())?;
        let path = entry.path();
        let name = prefix.join(entry.file_name());
        if file_type.is_symlink() {
            continue;
        }
        if file_type.is_dir() {
            archive
                .append_dir(&name, &path)
                .map_err(|e| e.to_string())?;
            add_dir_to_tar(archive, &path, &name)?;
        } else if file_type.is_file() {
            archive
                .append_path_with_name(&path, &name)
                .map_err(|e| e.to_string())?;
        }
    }
    Ok(())
}

fn create_new_archive_file(archive_path: &str) -> Result<std::fs::File, String> {
    std::fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(archive_path)
        .map_err(|e| {
            if e.kind() == std::io::ErrorKind::AlreadyExists {
                format!("Archive already exists: {archive_path}")
            } else {
                e.to_string()
            }
        })
}

/// The first entry under `dir` that an archive does not take: a link (or, on
/// Windows, a junction), which the walk above leaves out so that it never
/// follows one in a circle, or anything that is neither a file nor a folder.
/// Links are not followed here either. `None` when everything under `dir`
/// goes into the archive.
pub(super) fn first_entry_not_archived(dir: &Path) -> Result<Option<PathBuf>, String> {
    let mut folders = vec![dir.to_path_buf()];
    while let Some(folder) = folders.pop() {
        for entry in std::fs::read_dir(&folder).map_err(|e| format!("{}: {e}", folder.display()))? {
            let entry = entry.map_err(|e| format!("{}: {e}", folder.display()))?;
            let kind = entry
                .file_type()
                .map_err(|e| format!("{}: {e}", entry.path().display()))?;
            if kind.is_symlink() {
                return Ok(Some(entry.path()));
            } else if kind.is_dir() {
                folders.push(entry.path());
            } else if !kind.is_file() {
                return Ok(Some(entry.path()));
            }
        }
    }
    Ok(None)
}
