use std::path::{Path, PathBuf};

use super::engine::EngineContext;
use super::pack::PackPlan;

pub fn create_archive(
    paths: Vec<String>,
    archive_path: String,
    format: String,
) -> Result<(), String> {
    create_archive_with(paths, archive_path, format, &EngineContext::untracked())
}

/// Collect, stream and finish an archive with a shared cancellation context.
pub fn create_archive_with(
    paths: Vec<String>,
    archive_path: String,
    format: String,
    ctx: &EngineContext<'_>,
) -> Result<(), String> {
    create_archive_with_options(paths, archive_path, format, None, ctx)
}

/// The default keeps the encoder's normal compression level. Reject an
/// unsupported request rather than reporting a preset that was not used.
pub fn create_archive_with_options(
    paths: Vec<String>,
    archive_path: String,
    format: String,
    compression: Option<&str>,
    ctx: &EngineContext<'_>,
) -> Result<(), String> {
    ctx.check_cancelled()?;
    validate_archive_create_request(&paths, &archive_path)?;

    let normalized_format = format.trim().trim_start_matches('.').to_ascii_lowercase();
    let level = match (normalized_format.as_str(), compression) {
        (_, None | Some("balanced")) => None,
        ("zip" | "tgz" | "tar.gz", Some("fast")) => Some(1),
        ("zip" | "tgz" | "tar.gz", Some("small")) => Some(9),
        ("zip", Some("store")) => Some(0),
        (_, Some(preset)) => {
            return Err(format!(
                "Unsupported compression preset for {format}: {preset}"
            ))
        }
    };
    match normalized_format.as_str() {
        "zip" | "tar" | "tar.gz" | "tgz" => {
            let plan = PackPlan::collect(&paths, ctx)?;
            plan.check_local_inputs(ctx)?;
            let extension = match normalized_format.as_str() {
                "zip" => ".zip",
                "tar" => ".tar",
                _ => ".tar.gz",
            };
            create_built_in_via_temp(&archive_path, extension, ctx, |file| {
                if extension == ".zip" { plan.zip(file, level, ctx) }
                else { plan.tar(file, extension == ".tar.gz", level, ctx) }
            })
        }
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
    for source in sources {
        crate::file_ops::recovery::check_tree(source, || ctx.check_cancelled())?;
    }
    let temp = super::path::unique_engine_temp_path(archive, extension)?;
    let result = engine.create(&temp, sources, ctx).and_then(|()| {
        ctx.check_cancelled()?;
        if !std::fs::symlink_metadata(&temp)
            .is_ok_and(|m| m.is_file() && !m.file_type().is_symlink())
        {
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
    ctx: &EngineContext<'_>,
    write: impl FnOnce(&mut std::fs::File) -> Result<(), String>,
) -> Result<(), String> {
    let archive = Path::new(archive_path);
    let temp = super::path::unique_engine_temp_path(archive, extension)?;
    // Own the file before arming cleanup. A racing creator keeps its file.
    let mut file = create_new_archive_file(&temp.to_string_lossy())?;
    let written = write(&mut file).and_then(|()| file.sync_all().map_err(|e| e.to_string()));
    drop(file);
    let result = ctx.check_cancelled().and(written).and_then(|()| {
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

fn validate_archive_create_request(paths: &[String], archive_path: &str) -> Result<(), String> {
    let archive_path = Path::new(archive_path);
    crate::file_ops::recovery::require_ordinary(archive_path)?;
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
    let ctx = EngineContext::untracked();
    let inputs = PackPlan::collect(paths, &ctx)?;
    inputs.zip(&mut create_new_archive_file(archive_path)?, None, &ctx)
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
    PackPlan::add_directory(zip, dir, prefix, options)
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
    let ctx = EngineContext::untracked();
    let gzip = match compression {
        Some("gz") => true,
        None => false,
        _ => return Err("Unsupported compression".to_string()),
    };
    PackPlan::collect(paths, &ctx)?.tar(file, gzip, None, &ctx)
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
