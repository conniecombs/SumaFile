use std::ffi::OsStr;
use std::fs;
use std::path::{Path, PathBuf};

use super::create::{create_tar_archive, create_zip_archive};
use super::extract::{
    extract_archive_entry_to_directory, extract_archive_for_rebuild, ExtractLimits,
};
use super::mutate_engine::{self, EngineArchive, NewEntry};
use super::path::{
    build_virtual_archive_path, create_dir_all, path_is_within_prefix, replace_archive,
    same_archive_path, split_archive_path, unique_temp_archive_path, unique_work_dir,
    ArchiveFormat, ArchiveKind, ArchivePath,
};

pub fn should_handle_transfer(source: &str, destination: &str) -> Result<bool, String> {
    let source_is_archive_entry =
        split_archive_path(source)?.is_some_and(|parsed| !parsed.inner_path.as_os_str().is_empty());
    let destination_is_archive = split_archive_path(destination)?.is_some();
    Ok(source_is_archive_entry || destination_is_archive)
}

pub fn copy_entry_resolved(
    source: String,
    destination: String,
    conflict_action: String,
) -> Result<String, String> {
    let source_archive =
        split_archive_path(&source)?.filter(|parsed| !parsed.inner_path.as_os_str().is_empty());
    let destination_archive = split_archive_path(&destination)?;

    match (source_archive, destination_archive) {
        (Some(source_parsed), Some(destination_parsed))
            if same_archive_path(
                &source_parsed.archive_path,
                &destination_parsed.archive_path,
            ) =>
        {
            if EngineArchive::of(&destination_parsed).is_some() {
                return mutate_engine::copy_into(
                    &source,
                    Some(&source_parsed),
                    &destination_parsed,
                    &conflict_action,
                );
            }
            if is_built_in_zip(&source_parsed.kind) {
                if let Some(copied) = super::zip_inplace::try_transfer_within(
                    &source_parsed.archive_path,
                    &source_parsed.inner_path,
                    &destination_parsed.inner_path,
                    &conflict_action,
                    false,
                    &source,
                )? {
                    return Ok(in_place_result(
                        &source_parsed.archive_path,
                        copied,
                        &source,
                    ));
                }
            }
            let result =
                mutate_archive(&source_parsed.archive_path, &source_parsed.kind, |root| {
                    let source_path = root.join(&source_parsed.inner_path);
                    let dest_dir = root.join(&destination_parsed.inner_path);
                    copy_with_conflict(&source_path, &dest_dir, &conflict_action)
                })?;
            Ok(result.unwrap_or_else(|| format!("SKIPPED:{source}")))
        }
        (source_parsed, Some(destination_parsed)) => {
            ensure_archive_can_modify(&destination_parsed.kind)?;
            if source_parsed.is_none() {
                refuse_archive_inside_source(Path::new(&source), &destination_parsed.archive_path)?;
                crate::file_ops::recovery::check_tree(Path::new(&source), || Ok(()))?;
            }
            if EngineArchive::of(&destination_parsed).is_some() {
                return mutate_engine::copy_into(
                    &source,
                    source_parsed.as_ref(),
                    &destination_parsed,
                    &conflict_action,
                );
            }
            let materialized = materialize_transfer_source(&source, source_parsed.as_ref())?;
            let mut materialized = materialized;
            if is_built_in_zip(&destination_parsed.kind) {
                let added = super::zip_inplace::try_add(
                    &destination_parsed.archive_path,
                    &destination_parsed.inner_path,
                    &materialized.path,
                    &conflict_action,
                );
                match added {
                    Ok(None) => {}
                    Ok(Some(added)) => {
                        materialized.cleanup();
                        return Ok(in_place_result(
                            &destination_parsed.archive_path,
                            added,
                            &source,
                        ));
                    }
                    Err(error) => {
                        materialized.cleanup();
                        return Err(error);
                    }
                }
            }
            let result = mutate_archive(
                &destination_parsed.archive_path,
                &destination_parsed.kind,
                |root| {
                    let dest_dir = root.join(&destination_parsed.inner_path);
                    copy_with_conflict(&materialized.path, &dest_dir, &conflict_action)
                },
            );
            materialized.cleanup();
            let result = result?;
            Ok(result.unwrap_or_else(|| format!("SKIPPED:{source}")))
        }
        (Some(source_parsed), None) => {
            copy_archive_entry_to_local(&source_parsed, &destination, &conflict_action)
        }
        (None, None) => Err("No archive path was involved in the copy operation".to_string()),
    }
}

pub fn move_entry_resolved(
    source: String,
    destination: String,
    conflict_action: String,
) -> Result<String, String> {
    let source_archive =
        split_archive_path(&source)?.filter(|parsed| !parsed.inner_path.as_os_str().is_empty());
    let destination_archive = split_archive_path(&destination)?;

    if let Some(source_parsed) = &source_archive {
        ensure_archive_can_modify(&source_parsed.kind)?;
    }
    if let Some(destination_parsed) = &destination_archive {
        ensure_archive_can_modify(&destination_parsed.kind)?;
    }

    match (source_archive, destination_archive) {
        (Some(source_parsed), Some(destination_parsed))
            if same_archive_path(
                &source_parsed.archive_path,
                &destination_parsed.archive_path,
            ) =>
        {
            if EngineArchive::of(&destination_parsed).is_some() {
                return mutate_engine::move_within(
                    &source,
                    &source_parsed,
                    &destination_parsed,
                    &conflict_action,
                );
            }
            if is_built_in_zip(&source_parsed.kind) {
                if let Some(moved) = super::zip_inplace::try_transfer_within(
                    &source_parsed.archive_path,
                    &source_parsed.inner_path,
                    &destination_parsed.inner_path,
                    &conflict_action,
                    true,
                    &source,
                )? {
                    return Ok(in_place_result(&source_parsed.archive_path, moved, &source));
                }
            }
            let result =
                mutate_archive(&source_parsed.archive_path, &source_parsed.kind, |root| {
                    let source_path = root.join(&source_parsed.inner_path);
                    let dest_dir = root.join(&destination_parsed.inner_path);
                    move_with_conflict(&source_path, &dest_dir, &conflict_action)
                })?;
            Ok(result.unwrap_or_else(|| format!("SKIPPED:{source}")))
        }
        (Some(source_parsed), Some(_destination_parsed)) => {
            let result = copy_entry_resolved(source.clone(), destination, conflict_action)?;
            if is_skip_result(&result) {
                return Ok(result);
            }
            delete_archive_entry_parsed(&source_parsed)?;
            Ok(result)
        }
        (None, Some(destination_parsed)) => {
            let source_path = crate::utils::validate_path_no_follow(&source)?;
            if same_archive_path(&source_path, &destination_parsed.archive_path) {
                return Err("Cannot move an archive into itself".to_string());
            }
            // An archive does not take links. A copy leaves them where they
            // are; a move deletes the folder afterwards, and the links with
            // it. So a folder that holds one is not moved, and nothing of it
            // is written first.
            if fs::symlink_metadata(&source_path).is_ok_and(|meta| meta.is_dir()) {
                if let Some(left_out) = super::create::first_entry_not_archived(&source_path)? {
                    return Err(format!(
                        "{} cannot be moved into an archive: it holds a link, which an archive does not take ({}). Copy the folder instead, or take the link out first.",
                        source_path.display(),
                        left_out.display()
                    ));
                }
            }
            let result = copy_entry_resolved(source.clone(), destination, conflict_action)?;
            if is_skip_result(&result) {
                return Ok(result);
            }
            remove_local_path(&source_path)
                .map_err(|e| format!("Copied into archive but failed to delete source: {e}"))?;
            Ok(result)
        }
        (Some(source_parsed), None) => {
            let result =
                copy_archive_entry_to_local(&source_parsed, &destination, &conflict_action)?;
            if is_skip_result(&result) {
                return Ok(result);
            }
            delete_archive_entry_parsed(&source_parsed)?;
            Ok(result)
        }
        (None, None) => Err("No archive path was involved in the move operation".to_string()),
    }
}

fn is_skip_result(result: &str) -> bool {
    result.starts_with("SKIPPED:")
}

pub fn delete_archive_entry(path: &str) -> Result<(), String> {
    let parsed = split_archive_path(path)?
        .filter(|parsed| !parsed.inner_path.as_os_str().is_empty())
        .ok_or_else(|| format!("Path is not an archive entry: {path}"))?;
    delete_archive_entry_parsed(&parsed)
}

/// Delete archive entries, grouped by archive. An engine archive gets one
/// `engine.delete` with every inner path of its group, and a path missing
/// from the fresh listing fails its group before the engine is called.
/// A malformed path, a regular file or an archive container rejects the whole
/// request before the first rewrite. An empty result means every entry was removed.
pub fn delete_archive_entries(paths: &[String]) -> Vec<String> {
    let mut errors = Vec::new();
    let mut groups: Vec<(ArchivePath, Vec<(String, PathBuf)>)> = Vec::new();
    for path in paths {
        let parsed = match split_archive_path(path) {
            Ok(Some(parsed)) if !parsed.inner_path.as_os_str().is_empty() => parsed,
            Ok(_) => {
                errors.push(format!("Path is not an archive entry: {path}"));
                continue;
            }
            Err(error) => {
                errors.push(error);
                continue;
            }
        };
        let entry = (path.clone(), parsed.inner_path.clone());
        match groups
            .iter_mut()
            .find(|(first, _)| same_archive_path(&first.archive_path, &parsed.archive_path))
        {
            Some((_, entries)) => entries.push(entry),
            None => groups.push((parsed, vec![entry])),
        }
    }

    if !errors.is_empty() {
        return errors;
    }

    for (parsed, entries) in groups {
        if let Err(error) = ensure_archive_can_modify(&parsed.kind) {
            errors.push(error);
            continue;
        }
        if EngineArchive::of(&parsed).is_some() {
            if let Err(error) = mutate_engine::delete_entries(&parsed, &entries) {
                errors.push(error);
            }
            continue;
        }
        if let Err(error) = delete_builtin_archive_entries_batch(&parsed, &entries, &mut errors) {
            errors.push(error);
        }
    }
    errors
}

fn delete_builtin_archive_entries_batch(
    parsed: &ArchivePath,
    entries: &[(String, PathBuf)],
    errors: &mut Vec<String>,
) -> Result<(), String> {
    if is_built_in_zip(&parsed.kind) {
        let inner: Vec<PathBuf> = entries.iter().map(|(_, inner)| inner.clone()).collect();
        if let Some(found) = super::zip_inplace::try_delete(&parsed.archive_path, &inner)? {
            for ((display, _), found) in entries.iter().zip(found) {
                if !found {
                    errors.push(format!("Archive entry not found: {display}"));
                }
            }
            return Ok(());
        }
    }
    mutate_archive(&parsed.archive_path, &parsed.kind, |root| {
        let mut present: Vec<PathBuf> = Vec::with_capacity(entries.len());
        for (display, inner_path) in entries {
            let target = root.join(inner_path);
            if fs::symlink_metadata(&target).is_err() {
                errors.push(format!("Archive entry not found: {display}"));
            } else if !present.iter().any(|existing| existing == inner_path) {
                present.push(inner_path.clone());
            }
        }

        // Remove only top-most selected roots so selecting both `folder` and
        // `folder/file.txt` deletes cleanly in one unpack/repack pass.
        let top_most: Vec<PathBuf> = present
            .iter()
            .filter(|candidate| {
                !present
                    .iter()
                    .any(|other| other != *candidate && path_is_within_prefix(candidate, other))
            })
            .cloned()
            .collect();

        for inner_path in top_most {
            remove_local_path(&root.join(&inner_path))?;
        }
        Ok(None)
    })?;
    Ok(())
}

pub fn create_archive_directory(path: String, name: String) -> Result<String, String> {
    crate::utils::validate_name(&name)?;
    let parsed = split_archive_path(&path)?
        .ok_or_else(|| format!("Path is not inside an archive: {path}"))?;
    ensure_archive_can_modify(&parsed.kind)?;
    if EngineArchive::of(&parsed).is_some() {
        return mutate_engine::create_entry(&parsed, &name, NewEntry::Directory);
    }
    if is_built_in_zip(&parsed.kind) {
        if let Some(created) = super::zip_inplace::try_create(
            &parsed.archive_path,
            &parsed.inner_path,
            &name,
            NewEntry::Directory,
        )? {
            return Ok(build_virtual_archive_path(&parsed.archive_path, &created));
        }
    }
    let result = mutate_archive(&parsed.archive_path, &parsed.kind, |root| {
        let dir_path = root.join(&parsed.inner_path).join(&name);
        if dir_path.exists() {
            return Err(format!("Directory already exists: {name}"));
        }
        fs::create_dir(&dir_path).map_err(|e| format!("Failed to create directory: {e}"))?;
        Ok(Some(dir_path))
    })?;
    result.ok_or_else(|| "Archive directory was not created".to_string())
}

pub fn create_archive_file(path: String, name: String) -> Result<String, String> {
    crate::utils::validate_name(&name)?;
    let parsed = split_archive_path(&path)?
        .ok_or_else(|| format!("Path is not inside an archive: {path}"))?;
    ensure_archive_can_modify(&parsed.kind)?;
    if EngineArchive::of(&parsed).is_some() {
        return mutate_engine::create_entry(&parsed, &name, NewEntry::File);
    }
    if is_built_in_zip(&parsed.kind) {
        if let Some(created) = super::zip_inplace::try_create(
            &parsed.archive_path,
            &parsed.inner_path,
            &name,
            NewEntry::File,
        )? {
            return Ok(build_virtual_archive_path(&parsed.archive_path, &created));
        }
    }
    let result = mutate_archive(&parsed.archive_path, &parsed.kind, |root| {
        let file_path = root.join(&parsed.inner_path).join(&name);
        if let Some(parent) = file_path.parent() {
            create_dir_all(parent)?;
        }
        fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&file_path)
            .map_err(|e| {
                if e.kind() == std::io::ErrorKind::AlreadyExists {
                    format!("File already exists: {name}")
                } else {
                    format!("Failed to create file: {e}")
                }
            })?;
        Ok(Some(file_path))
    })?;
    result.ok_or_else(|| "Archive file was not created".to_string())
}

pub fn rename_archive_entry(path: String, new_name: String) -> Result<String, String> {
    crate::utils::validate_name(&new_name)?;
    let parsed = split_archive_path(&path)?
        .filter(|parsed| !parsed.inner_path.as_os_str().is_empty())
        .ok_or_else(|| format!("Path is not an archive entry: {path}"))?;
    ensure_archive_can_modify(&parsed.kind)?;
    if EngineArchive::of(&parsed).is_some() {
        return mutate_engine::rename_entry(&parsed, &path, &new_name);
    }
    if is_built_in_zip(&parsed.kind) {
        if let Some(renamed) = super::zip_inplace::try_rename(
            &parsed.archive_path,
            &parsed.inner_path,
            &new_name,
            &path,
        )? {
            return Ok(build_virtual_archive_path(&parsed.archive_path, &renamed));
        }
    }
    let result = mutate_archive(&parsed.archive_path, &parsed.kind, |root| {
        let source_path = root.join(&parsed.inner_path);
        if !source_path.exists() {
            return Err(format!("Archive entry not found: {path}"));
        }
        let parent = source_path
            .parent()
            .ok_or_else(|| "Cannot get parent directory".to_string())?;
        let new_path = parent.join(&new_name);
        if new_path.exists() && !same_archive_path(&source_path, &new_path) {
            return Err(format!(
                "A file or directory with that name already exists: {new_name}"
            ));
        }
        // Also when only the case changes: the two spellings are one path
        // to `same_archive_path`, and the rename was left out.
        if source_path.file_name() != new_path.file_name() {
            fs::rename(&source_path, &new_path).map_err(|e| format!("Failed to rename: {e}"))?;
        }
        Ok(Some(new_path))
    })?;
    result.ok_or_else(|| "Archive entry was not renamed".to_string())
}

pub fn materialize_archive_entry_to_temp(path: &str) -> Result<MaterializedSource, String> {
    materialize_archive_entry_to_temp_with_limits(path, ExtractLimits::materialize_defaults())
}

pub(super) fn materialize_archive_entry_to_temp_with_limits(
    path: &str,
    limits: ExtractLimits,
) -> Result<MaterializedSource, String> {
    let parsed = split_archive_path(path)?
        .filter(|parsed| !parsed.inner_path.as_os_str().is_empty())
        .ok_or_else(|| format!("Path is not an archive entry: {path}"))?;
    let mut work_root = WorkRootGuard::create("open")?;
    extract_archive_entry_to_directory(
        &parsed.archive_path,
        work_root.path(),
        &parsed.inner_path,
        limits,
    )?;
    let materialized = work_root.path().join(&parsed.inner_path);
    if !materialized.exists() {
        return Err(format!("Archive entry not found: {path}"));
    }
    Ok(MaterializedSource {
        path: materialized,
        cleanup_root: Some(work_root.take()),
    })
}

/// Deletes `unique_work_dir` on drop unless `take()` transfers ownership.
pub(super) struct WorkRootGuard {
    root: Option<PathBuf>,
}

impl WorkRootGuard {
    pub(super) fn create(label: &str) -> Result<Self, String> {
        Ok(Self {
            root: Some(unique_work_dir(label)?),
        })
    }

    pub(super) fn path(&self) -> &Path {
        self.root.as_ref().expect("work root still owned")
    }

    fn take(&mut self) -> PathBuf {
        self.root.take().expect("work root still owned")
    }
}

impl Drop for WorkRootGuard {
    fn drop(&mut self) {
        if let Some(root) = self.root.take() {
            clear_readonly_recursive(&root);
            let _ = fs::remove_dir_all(root);
        }
    }
}

fn delete_archive_entry_parsed(parsed: &ArchivePath) -> Result<(), String> {
    ensure_archive_can_modify(&parsed.kind)?;
    if EngineArchive::of(parsed).is_some() {
        let path = build_virtual_archive_path(&parsed.archive_path, &parsed.inner_path);
        return mutate_engine::delete_entries(parsed, &[(path, parsed.inner_path.clone())]);
    }
    if is_built_in_zip(&parsed.kind) {
        let target = [parsed.inner_path.clone()];
        if let Some(found) = super::zip_inplace::try_delete(&parsed.archive_path, &target)? {
            return if found[0] {
                Ok(())
            } else {
                Err(format!(
                    "Archive entry not found: {}",
                    build_virtual_archive_path(&parsed.archive_path, &parsed.inner_path)
                ))
            };
        }
    }
    mutate_archive(&parsed.archive_path, &parsed.kind, |root| {
        let path = root.join(&parsed.inner_path);
        remove_local_path(&path)?;
        Ok(None)
    })?;
    Ok(())
}

/// A ZIP the built-in code handles: its entries can be copied as stored, so a
/// change need not unpack the archive (see `zip_inplace`).
fn is_built_in_zip(kind: &ArchiveKind) -> bool {
    matches!(kind, ArchiveKind::BuiltIn(ArchiveFormat::Zip))
}

/// What a copy or a move reports: the new virtual path, or that the user's
/// conflict action skipped `source`.
fn in_place_result(archive_path: &Path, placed: Option<PathBuf>, source: &str) -> String {
    match placed {
        Some(inner) => build_virtual_archive_path(archive_path, &inner),
        None => format!("SKIPPED:{source}"),
    }
}

/// Temp materialization of an archive entry (or a passthrough local path).
///
/// When `cleanup_root` is set, the work directory is deleted on `cleanup()` / Drop.
#[derive(Debug)]
pub struct MaterializedSource {
    path: PathBuf,
    cleanup_root: Option<PathBuf>,
}

impl MaterializedSource {
    pub fn local(path: PathBuf) -> Self {
        Self {
            path,
            cleanup_root: None,
        }
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    pub fn cleanup_root(&self) -> Option<&Path> {
        self.cleanup_root.as_deref()
    }

    pub fn cleanup(&mut self) {
        if let Some(root) = self.cleanup_root.take() {
            clear_readonly_recursive(&root);
            let _ = fs::remove_dir_all(root);
        }
    }

    /// Hand off for Open With: keep the file on disk and return the optional work root
    /// that the caller must delete after the launched process exits.
    pub fn into_open_with_handoff(mut self) -> (PathBuf, Option<PathBuf>) {
        let cleanup_root = self.cleanup_root.take();
        let path = std::mem::take(&mut self.path);
        (path, cleanup_root)
    }
}

impl Drop for MaterializedSource {
    fn drop(&mut self) {
        self.cleanup();
    }
}

impl AsRef<Path> for MaterializedSource {
    fn as_ref(&self) -> &Path {
        &self.path
    }
}

impl std::ops::Deref for MaterializedSource {
    type Target = Path;

    fn deref(&self) -> &Path {
        &self.path
    }
}

fn materialize_transfer_source(
    source: &str,
    parsed: Option<&ArchivePath>,
) -> Result<MaterializedSource, String> {
    if parsed.is_some() {
        // Same selective extract + size/entry caps + WorkRootGuard cleanup as open/preview.
        materialize_archive_entry_to_temp(source)
    } else {
        Ok(MaterializedSource::local(
            crate::utils::validate_path_no_follow(source)?,
        ))
    }
}

fn copy_archive_entry_to_local(
    parsed: &ArchivePath,
    destination: &str,
    conflict_action: &str,
) -> Result<String, String> {
    copy_archive_entry_to_local_with_limits(
        parsed,
        destination,
        conflict_action,
        ExtractLimits::materialize_defaults(),
    )
}

pub(super) fn copy_archive_entry_to_local_with_limits(
    parsed: &ArchivePath,
    destination: &str,
    conflict_action: &str,
    limits: ExtractLimits,
) -> Result<String, String> {
    let dest_dir = crate::utils::validate_existing_path_no_resolve(destination)?;
    if !dest_dir.is_dir() {
        return Err(format!("Destination is not a directory: {destination}"));
    }

    // Selective extract + caps; WorkRootGuard always deletes the temp root (success/fail).
    let work_root = WorkRootGuard::create("extract-entry")?;
    extract_archive_entry_to_directory(
        &parsed.archive_path,
        work_root.path(),
        &parsed.inner_path,
        limits,
    )?;
    let source_path = work_root.path().join(&parsed.inner_path);
    if !source_path.exists() {
        return Err(format!(
            "Archive entry not found: {}",
            build_virtual_archive_path(&parsed.archive_path, &parsed.inner_path)
        ));
    }
    // A selective export promises the exact member name. Refuse an
    // ambiguous file or subtree before moving aside anything on disk.
    crate::file_ops::recovery::check_tree(&source_path, || Ok(()))?;
    let final_dest = copy_with_conflict(&source_path, &dest_dir, conflict_action)?;
    match final_dest {
        Some(path) => Ok(path.to_string_lossy().to_string()),
        None => Ok(format!(
            "SKIPPED:{}",
            build_virtual_archive_path(&parsed.archive_path, &parsed.inner_path)
        )),
    }
}

pub(super) fn mutate_archive<F>(
    archive_path: &Path,
    kind: &ArchiveKind,
    mut mutate: F,
) -> Result<Option<String>, String>
where
    F: FnMut(&Path) -> Result<Option<PathBuf>, String>,
{
    ensure_archive_can_modify(kind)?;
    ensure_archive_mutation_can_preserve_entries(archive_path, kind)?;
    // The archive is about to be written anew: its members are not kept
    // past this, also on a drive whose times would not show the change.
    super::list::TAR_MEMBERS.forget(archive_path);
    let work_root = unique_work_dir("mutate")?;
    let new_archive = unique_temp_archive_path(archive_path)?;
    let result = (|| {
        extract_archive_for_rebuild(archive_path, &work_root)?;
        let final_path = mutate(&work_root)?;
        rebuild_archive_from_directory(archive_path, kind, &work_root, &new_archive)?;
        replace_archive(archive_path, &new_archive)?;
        Ok(final_path.map(|path| {
            let relative = path.strip_prefix(&work_root).unwrap_or(&path);
            build_virtual_archive_path(archive_path, relative)
        }))
    })();

    super::list::TAR_MEMBERS.forget(archive_path);
    let _ = fs::remove_dir_all(&work_root);
    let _ = fs::remove_file(&new_archive);

    result
}

fn ensure_archive_mutation_can_preserve_entries(
    archive_path: &Path,
    kind: &ArchiveKind,
) -> Result<(), String> {
    match kind {
        ArchiveKind::BuiltIn(ArchiveFormat::Tar) => {
            ensure_tar_mutation_can_preserve_entries(archive_path, None)
        }
        ArchiveKind::BuiltIn(ArchiveFormat::TarGz) => {
            ensure_tar_mutation_can_preserve_entries(archive_path, Some("gz"))
        }
        _ => Ok(()),
    }
}

fn ensure_tar_mutation_can_preserve_entries(
    archive_path: &Path,
    compression: Option<&str>,
) -> Result<(), String> {
    use std::io::Read;

    fn check_entries<R: Read>(archive: &mut tar::Archive<R>) -> Result<(), String> {
        for entry in archive.entries().map_err(|e| e.to_string())? {
            let entry = entry.map_err(|e| e.to_string())?;
            let entry_type = entry.header().entry_type();
            if !entry_type.is_file() && !entry_type.is_dir() {
                let path = entry
                    .path()
                    .map(|path| path.to_string_lossy().to_string())
                    .unwrap_or_else(|_| "<unknown>".to_string());
                return Err(format!(
                    "TAR archive contains a link or special entry that cannot be modified losslessly yet: {path}"
                ));
            }
        }

        Ok(())
    }

    let file = fs::File::open(archive_path).map_err(|e| e.to_string())?;
    match compression {
        Some("gz") => {
            let decoder = flate2::read::GzDecoder::new(file);
            let mut archive = tar::Archive::new(decoder);
            check_entries(&mut archive)
        }
        None => {
            let mut archive = tar::Archive::new(file);
            check_entries(&mut archive)
        }
        _ => Err("Unsupported compression".to_string()),
    }
}

fn ensure_archive_can_modify(kind: &ArchiveKind) -> Result<(), String> {
    match kind {
        ArchiveKind::BuiltIn(ArchiveFormat::Rar) => Err(
            "RAR archives can be listed and extracted, but SumaFile does not rewrite RAR archives."
                .to_string(),
        ),
        ArchiveKind::BuiltIn(_) => Ok(()),
        ArchiveKind::Engine { engine, format } => {
            mutate_engine::ensure_engine_can_modify(engine.name(), format)
        }
    }
}

/// Where a copy or move into a folder puts its item, and what was moved
/// aside for it.
struct Placement {
    dest: PathBuf,
    /// With Replace: what was at `dest`, under a name beside it, until the
    /// new item is whole. A replacement that fails puts it back.
    aside: Option<PathBuf>,
    /// Whether `dest` was free before, so that a failed copy's leavings at
    /// that name are this call's to remove.
    created: bool,
}

impl Placement {
    /// Ends the placement: with `Ok`, what was moved aside is deleted; with
    /// an error, what the failed copy left is removed and what was moved
    /// aside gets its name back.
    fn settle(self, result: Result<(), String>) -> Result<PathBuf, String> {
        match result {
            Ok(()) => {
                if let Some(aside) = &self.aside {
                    if let Err(error) = remove_local_path(aside) {
                        log::warn!(
                            "{} was replaced, but what it replaced is still at {}: {error}",
                            self.dest.display(),
                            aside.display()
                        );
                    }
                }
                Ok(self.dest)
            }
            Err(error) => {
                if (self.created || self.aside.is_some())
                    && fs::symlink_metadata(&self.dest).is_ok()
                {
                    let _ = remove_local_path(&self.dest);
                }
                if let Some(aside) = &self.aside {
                    if let Err(back) = fs::rename(aside, &self.dest) {
                        return Err(format!(
                            "{error}. What was at {} is kept as {}: {back}",
                            self.dest.display(),
                            aside.display()
                        ));
                    }
                }
                Err(error)
            }
        }
    }
}

fn copy_with_conflict(
    source_path: &Path,
    dest_dir: &Path,
    conflict_action: &str,
) -> Result<Option<PathBuf>, String> {
    let Some(placement) = resolve_transfer_destination(source_path, dest_dir, conflict_action)?
    else {
        return Ok(None);
    };
    let copied = copy_path_to_destination(source_path, &placement.dest);
    placement.settle(copied).map(Some)
}

fn move_with_conflict(
    source_path: &Path,
    dest_dir: &Path,
    conflict_action: &str,
) -> Result<Option<PathBuf>, String> {
    let Some(placement) = resolve_transfer_destination(source_path, dest_dir, conflict_action)?
    else {
        return Ok(None);
    };
    if same_archive_path(source_path, &placement.dest) {
        return Ok(Some(placement.dest));
    }
    let placed = (|| {
        if let Some(parent) = placement.dest.parent() {
            create_dir_all(parent)?;
        }
        if fs::rename(source_path, &placement.dest).is_ok() {
            return Ok(());
        }
        copy_path_to_destination(source_path, &placement.dest)
    })();
    let moved_by_copy = placed.is_ok() && fs::symlink_metadata(source_path).is_ok();
    let dest = placement.settle(placed)?;
    if moved_by_copy {
        // After the copy is whole and what it replaced is gone: a source that
        // cannot be removed leaves two copies, never none.
        remove_local_path(source_path)?;
    }
    Ok(Some(dest))
}

fn resolve_transfer_destination(
    source_path: &Path,
    dest_dir: &Path,
    conflict_action: &str,
) -> Result<Option<Placement>, String> {
    if dest_dir.exists() && !dest_dir.is_dir() {
        return Err(format!(
            "Destination is not a directory: {}",
            dest_dir.display()
        ));
    }
    create_dir_all(dest_dir)?;

    let file_name = source_path
        .file_name()
        .ok_or_else(|| "Cannot get file name".to_string())?;
    let final_dest = dest_dir.join(file_name);
    let free = |dest: PathBuf| Placement {
        dest,
        aside: None,
        created: true,
    };
    if fs::symlink_metadata(&final_dest).is_err() {
        return Ok(Some(free(final_dest)));
    }

    match conflict_action.to_ascii_lowercase().as_str() {
        "skip" => Ok(None),
        "replace" => {
            if same_archive_path(source_path, &final_dest) {
                return Ok(Some(Placement {
                    dest: final_dest,
                    aside: None,
                    created: false,
                }));
            }
            // Moved aside, not deleted: it is deleted once the new item is
            // whole under its name, and comes back when it does not get there.
            crate::file_ops::recovery::check_tree(&final_dest, || Ok(()))?;
            let aside = aside_path(&final_dest)?;
            fs::rename(&final_dest, &aside).map_err(|error| {
                format!(
                    "Failed to move aside what is replaced [{}]: {error}",
                    final_dest.display()
                )
            })?;
            Ok(Some(Placement {
                dest: final_dest,
                aside: Some(aside),
                created: false,
            }))
        }
        "rename" | "keep-both" | "keep_both" => {
            Ok(Some(free(unique_destination_path(dest_dir, file_name)?)))
        }
        _ => Err(format!(
            "CONFLICT: destination already exists: {}",
            final_dest.to_string_lossy()
        )),
    }
}

/// A free name beside `path` for what a replacement moves aside.
fn aside_path(path: &Path) -> Result<PathBuf, String> {
    let name = path
        .file_name()
        .ok_or_else(|| "Cannot get file name".to_string())?
        .to_string_lossy();
    let parent = path
        .parent()
        .ok_or_else(|| "Cannot get destination directory".to_string())?;
    // Short, so that a name near the limit of a file name still fits.
    let stem: String = name.chars().take(60).collect();
    for index in 0..10_000u32 {
        let candidate = parent.join(format!(".{stem}.replaced-{}-{index}", std::process::id()));
        if fs::symlink_metadata(&candidate).is_err() {
            return Ok(candidate);
        }
    }
    Err(format!(
        "No free name beside {} for what is replaced",
        path.display()
    ))
}

pub(super) fn copy_path_to_destination(
    source_path: &Path,
    final_dest: &Path,
) -> Result<(), String> {
    if same_archive_path(source_path, final_dest) {
        return Ok(());
    }

    let meta =
        fs::symlink_metadata(source_path).map_err(|e| format!("Failed to stat source: {e}"))?;
    if meta.file_type().is_symlink() {
        return Err("Copying symlinks into or out of archives is not supported".to_string());
    }
    if meta.is_dir() {
        copy_dir_for_archive(source_path, final_dest)
    } else {
        if let Some(parent) = final_dest.parent() {
            create_dir_all(parent)?;
        }
        fs::copy(source_path, final_dest)
            .map(|_| ())
            .map_err(|e| format!("Failed to copy file: {e}"))
    }
}

fn copy_dir_for_archive(src: &Path, dst: &Path) -> Result<(), String> {
    let src_canonical = src.canonicalize().ok();
    let mut stack = vec![(src.to_path_buf(), dst.to_path_buf())];

    while let Some((src_path, dst_path)) = stack.pop() {
        if let (Some(src_root), Some(dst_parent)) = (
            src_canonical.as_ref(),
            dst_path.parent().and_then(|p| p.canonicalize().ok()),
        ) {
            if dst_parent.starts_with(src_root) {
                return Err(
                    "Cannot copy a directory into itself or one of its subdirectories".to_string(),
                );
            }
        }

        let meta =
            fs::symlink_metadata(&src_path).map_err(|e| format!("Failed to stat source: {e}"))?;
        if meta.file_type().is_symlink() {
            continue;
        }
        if meta.is_dir() {
            create_dir_all(&dst_path)?;
            for entry in
                fs::read_dir(&src_path).map_err(|e| format!("Failed to read directory: {e}"))?
            {
                let entry = entry.map_err(|e| format!("Failed to read directory entry: {e}"))?;
                stack.push((entry.path(), dst_path.join(entry.file_name())));
            }
        } else {
            if let Some(parent) = dst_path.parent() {
                create_dir_all(parent)?;
            }
            fs::copy(&src_path, &dst_path).map_err(|e| format!("Failed to copy file: {e}"))?;
        }
    }

    Ok(())
}

fn clear_readonly_recursive(path: &Path) {
    let Ok(meta) = fs::symlink_metadata(path) else {
        return;
    };
    if meta.file_type().is_symlink() {
        return;
    }
    let mut perms = meta.permissions();
    if perms.readonly() {
        #[allow(clippy::permissions_set_readonly_false)]
        perms.set_readonly(false);
        let _ = fs::set_permissions(path, perms);
    }
    if meta.is_dir() {
        if let Ok(entries) = fs::read_dir(path) {
            for entry in entries.flatten() {
                clear_readonly_recursive(&entry.path());
            }
        }
    }
}

/// Refuses a folder that holds the archive it is to be put into. The archive
/// is written as a new file beside itself, inside that folder: it was copied
/// into itself until the drive was full, and a move then deleted the folder
/// with the archive in it.
fn refuse_archive_inside_source(source: &Path, archive: &Path) -> Result<(), String> {
    let (Ok(source), Ok(archive)) = (source.canonicalize(), archive.canonicalize()) else {
        return Ok(());
    };
    if source.is_dir() && archive.starts_with(&source) {
        return Err(format!(
            "Cannot put a folder into an archive that is inside it: {}",
            archive.display()
        ));
    }
    Ok(())
}

pub(super) fn remove_local_path(path: &Path) -> Result<(), String> {
    let meta = fs::symlink_metadata(path).map_err(|e| format!("Failed to stat path: {e}"))?;
    if meta.file_type().is_symlink() {
        if crate::utils::link_is_dir(&meta.file_type()) {
            fs::remove_dir(path).map_err(|e| format!("Failed to delete symlink: {}", e))?;
        } else {
            fs::remove_file(path).map_err(|e| format!("Failed to delete symlink: {}", e))?;
        }
    } else if meta.is_dir() {
        clear_readonly_recursive(path);
        fs::remove_dir_all(path).map_err(|e| format!("Failed to delete directory: {e}"))?;
    } else {
        clear_readonly_recursive(path);
        fs::remove_file(path).map_err(|e| format!("Failed to delete file: {e}"))?;
    }
    Ok(())
}

/// The first free `name (n).ext` in `dest_dir`: the transfer engine's rule.
fn unique_destination_path(dest_dir: &Path, file_name: &OsStr) -> Result<PathBuf, String> {
    sumafile_transfer::paths::unique_destination_path(
        dest_dir,
        file_name,
        &std::collections::HashSet::new(),
    )
}

fn rebuild_archive_from_directory(
    original_archive_path: &Path,
    kind: &ArchiveKind,
    work_root: &Path,
    new_archive_path: &Path,
) -> Result<(), String> {
    let child_paths = archive_root_children(work_root)?;
    let archive_path = new_archive_path.to_string_lossy().to_string();
    let format = match kind {
        ArchiveKind::BuiltIn(format) => *format,
        // Engine archives change in place through their engine and never
        // reach a rebuild.
        ArchiveKind::Engine { engine, format } => {
            return Err(format!(
                "{} cannot rebuild {} archives",
                engine.name(),
                format.extension
            ));
        }
    };
    match format {
        ArchiveFormat::Zip => create_zip_archive(&child_paths, &archive_path),
        ArchiveFormat::Tar => create_tar_archive(&child_paths, &archive_path, None),
        ArchiveFormat::TarGz => create_tar_archive(&child_paths, &archive_path, Some("gz")),
        ArchiveFormat::Rar => Err(
            "RAR archives can be listed and extracted, but SumaFile does not rewrite RAR archives."
                .to_string(),
        ),
    }
    .map_err(|e| {
        format!(
            "Failed to rebuild {} archive {}: {}",
            kind.label(),
            original_archive_path.display(),
            e
        )
    })
}

fn archive_root_children(root: &Path) -> Result<Vec<String>, String> {
    let mut paths = Vec::new();
    for entry in fs::read_dir(root).map_err(|e| format!("Failed to read archive workspace: {e}"))? {
        let entry = entry.map_err(|e| format!("Failed to read archive workspace entry: {e}"))?;
        paths.push(entry.path().to_string_lossy().to_string());
    }
    paths.sort_by_cached_key(|path| path.to_lowercase());
    Ok(paths)
}

#[cfg(test)]
mod replace_tests {
    use super::{copy_with_conflict, move_with_conflict};
    use std::fs;
    use std::path::PathBuf;

    fn scratch(label: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "sumafile-archive-replace-{label}-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        fs::create_dir_all(dir.join("from")).unwrap();
        fs::create_dir_all(dir.join("to")).unwrap();
        dir
    }

    fn names(dir: &std::path::Path) -> Vec<String> {
        let mut names: Vec<String> = fs::read_dir(dir)
            .unwrap()
            .map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned())
            .collect();
        names.sort();
        names
    }

    /// F09 of the audit of 2026-12-09. Replace deleted the file at the
    /// destination first and copied the new one onto its name afterwards:
    /// a copy that failed left neither.
    #[test]
    fn a_replacement_that_fails_leaves_the_file_that_was_there() {
        let root = scratch("fails");
        fs::write(root.join("to").join("report.txt"), b"the old report").unwrap();
        // A source that cannot be copied: it is not there.
        let gone = root.join("from").join("report.txt");

        for attempt in [copy_with_conflict, move_with_conflict] {
            let error = attempt(&gone, &root.join("to"), "replace").unwrap_err();
            assert!(!error.is_empty());
            assert_eq!(
                fs::read(root.join("to").join("report.txt")).unwrap(),
                b"the old report"
            );
            assert_eq!(
                names(&root.join("to")),
                ["report.txt"],
                "nothing is left beside it"
            );
        }
        fs::remove_dir_all(&root).unwrap();
    }

    /// A folder that is replaced by a folder which cannot be copied whole
    /// (a link in it is refused) comes back with everything it held.
    #[cfg(unix)]
    #[test]
    fn a_folder_whose_replacement_fails_half_way_comes_back_whole() {
        let root = scratch("folder");
        let old = root.join("to").join("Album");
        fs::create_dir_all(old.join("inner")).unwrap();
        fs::write(old.join("inner").join("keep.txt"), b"keep").unwrap();
        let new = root.join("from").join("Album");
        fs::create_dir_all(&new).unwrap();
        fs::write(new.join("a.txt"), b"new").unwrap();
        std::os::unix::fs::symlink(new.join("a.txt"), new.join("z-link")).unwrap();

        let error = copy_with_conflict(&new, &root.join("to"), "replace");

        if error.is_err() {
            assert_eq!(
                fs::read(old.join("inner").join("keep.txt")).unwrap(),
                b"keep"
            );
            assert!(
                !old.join("a.txt").exists(),
                "nothing of the failed copy stays"
            );
            assert_eq!(names(&root.join("to")), ["Album"]);
        } else {
            // A copy that takes links is a replacement that worked.
            assert!(old.join("a.txt").exists());
        }
        fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn a_replacement_that_works_leaves_the_new_file_and_nothing_else() {
        let root = scratch("works");
        fs::write(root.join("to").join("report.txt"), b"the old report").unwrap();
        fs::write(root.join("from").join("report.txt"), b"new").unwrap();

        let placed = copy_with_conflict(
            &root.join("from").join("report.txt"),
            &root.join("to"),
            "replace",
        )
        .unwrap()
        .unwrap();
        assert_eq!(placed, root.join("to").join("report.txt"));
        assert_eq!(fs::read(&placed).unwrap(), b"new");
        assert_eq!(names(&root.join("to")), ["report.txt"]);

        fs::write(root.join("from").join("report.txt"), b"newer").unwrap();
        move_with_conflict(
            &root.join("from").join("report.txt"),
            &root.join("to"),
            "replace",
        )
        .unwrap()
        .unwrap();
        assert_eq!(fs::read(&placed).unwrap(), b"newer");
        assert_eq!(names(&root.join("to")), ["report.txt"]);
        assert!(!root.join("from").join("report.txt").exists());
        fs::remove_dir_all(&root).unwrap();
    }

    /// A new name that could not be filled is not left half-written.
    #[test]
    fn a_copy_to_a_free_name_that_fails_leaves_no_file() {
        let root = scratch("free");
        let gone = root.join("from").join("missing.txt");
        assert!(copy_with_conflict(&gone, &root.join("to"), "error").is_err());
        assert!(names(&root.join("to")).is_empty());
        fs::remove_dir_all(&root).unwrap();
    }
}
