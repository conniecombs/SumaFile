use crate::models::{ArchiveEntry, ArchiveInfo, ArchiveNameChange, DirectoryListing, FileEntry};
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

use super::engine::{ArchiveEngine, EngineFormat};
use super::path::{
    archive_entry_relative_path_from_name, archive_kind_for_path, build_virtual_archive_path,
    normal_components, plan_extract_paths, split_archive_path, tar_root_marker, ArchiveFormat,
    ArchiveKind, EntryNames,
};

pub fn list_archive(path: String) -> Result<ArchiveInfo, String> {
    match archive_kind_for_path(Path::new(&path)) {
        Some(kind) => list_archive_of_kind(&path, &kind),
        None => Err(unsupported_archive_error(Path::new(&path))),
    }
}

/// The error for an archive nothing serves: the plugin note for a format
/// only an absent plugin serves, otherwise "Unsupported archive format".
pub(super) fn unsupported_archive_error(archive: &Path) -> String {
    match super::placeholders::unavailable_note_for_path(archive) {
        Some(note) => note.to_string(),
        None => format!(
            "Unsupported archive format: {}",
            archive.extension().and_then(|e| e.to_str()).unwrap_or("")
        ),
    }
}

fn list_archive_of_kind(path: &str, kind: &ArchiveKind) -> Result<ArchiveInfo, String> {
    match kind {
        ArchiveKind::BuiltIn(ArchiveFormat::Zip) => list_zip_archive(path),
        ArchiveKind::BuiltIn(ArchiveFormat::Tar) => list_tar_archive(path, None),
        ArchiveKind::BuiltIn(ArchiveFormat::TarGz) => list_tar_archive(path, Some("gz")),
        ArchiveKind::BuiltIn(ArchiveFormat::Rar) => list_rar_archive(path),
        ArchiveKind::Engine { engine, format } => {
            list_engine_archive(path, engine.as_ref(), format)
        }
    }
}

/// A stored name can be unsuitable for browsing on Windows yet have an
/// unambiguous safe name at extraction time. Keep the order of all entries
/// until the same planner used by the extractor has resolved collisions.
#[derive(Default)]
struct Members {
    info: ArchiveInfo,
    hidden: Vec<usize>,
}

impl Members {
    fn add(&mut self, kind: ArchiveFormat, path: String, dir: bool, size: u64, packed: u64) {
        if built_in_entry_relative_path(kind, &path).is_err() {
            self.hidden.push(self.info.entries.len());
        }
        if !dir {
            self.info.total_size = self.info.total_size.saturating_add(size);
            self.info.compressed_size = self.info.compressed_size.saturating_add(packed);
        }
        self.info.entries.push(ArchiveEntry {
            name: archive_entry_name(&path),
            path,
            is_dir: dir,
            size,
            compressed_size: packed,
        });
    }

    fn finish(mut self, path: &str, label: &str) -> ArchiveInfo {
        let info = &mut self.info;
        info.path = path.to_string();
        info.format = label.to_string();
        if label != "zip" {
            info.compressed_size = std::fs::metadata(path).map_or(0, |m| m.len());
        }
        if !self.hidden.is_empty() {
            if info.blocked_reason.is_none() {
                let entries: Vec<_> = info
                    .entries
                    .iter()
                    .map(|e| (e.path.clone(), e.is_dir))
                    .collect();
                match plan_extract_paths(&entries, label, EntryNames::WindowsSafe) {
                    Ok(paths) => {
                        for &i in &self.hidden {
                            let stored = &info.entries[i];
                            info.renamed_entries.push(ArchiveNameChange {
                                path: stored.path.clone(),
                                output: paths[i].to_string_lossy().replace('\\', "/"),
                                is_dir: stored.is_dir,
                                size: stored.size,
                            });
                        }
                    }
                    Err(reason) => info.blocked_reason = Some(reason),
                }
            }
            let mut blocked = self.hidden.into_iter().peekable();
            let mut i = 0;
            info.entries.retain(|entry| {
                let hide = blocked.next_if_eq(&i).is_some();
                i += 1;
                if hide {
                    info.unsafe_entries.push(entry.path.clone());
                }
                !hide
            });
        }
        self.info
    }

    fn encrypted(&mut self, name: &str) {
        self.info.blocked_reason.get_or_insert_with(|| {
            format!("Archive entry is password protected and cannot be extracted: {name}")
        });
    }

    fn tar(
        &mut self,
        format: ArchiveFormat,
        entry: tar::Entry<'_, impl std::io::Read>,
    ) -> Result<(), String> {
        let path = entry
            .path()
            .map_err(|e| e.to_string())?
            .to_string_lossy()
            .into_owned();
        let kind = entry.header().entry_type();
        if !kind.is_file() && !kind.is_dir() {
            self.info.skipped_entries.push(path);
        } else if !tar_root_marker(&path, kind.is_dir()) {
            self.add(format, path, kind.is_dir(), entry.size(), entry.size());
        }
        Ok(())
    }
}

fn list_zip_archive(path: &str) -> Result<ArchiveInfo, String> {
    let file = std::fs::File::open(path).map_err(|e| e.to_string())?;
    let mut archive = zip::ZipArchive::new(file).map_err(|e| e.to_string())?;
    let mut members = Members::default();
    for i in 0..archive.len() {
        // Raw access can still read the central directory of a ZIP with
        // encrypted entries. Explain the refusal before extraction begins.
        let file = archive.by_index_raw(i).map_err(|e| e.to_string())?;
        let name = match file.name() {
            Ok(name) => name.into_owned(),
            Err(e) => {
                members
                    .info
                    .unsafe_entries
                    .push(String::from_utf8_lossy(file.name_raw()).into_owned());
                members
                    .info
                    .blocked_reason
                    .get_or_insert_with(|| format!("Invalid ZIP entry name: {e}"));
                continue;
            }
        };
        if file.encrypted() {
            members.encrypted(&name);
        }
        members.add(
            ArchiveFormat::Zip,
            name,
            file.is_dir(),
            file.size(),
            file.compressed_size(),
        );
    }
    Ok(members.finish(path, "zip"))
}

/// Read plain tar headers by seeking over file contents. Listing a multi-GB
/// uncompressed tar must not require reading the whole archive.
fn collect_tar_entries_seekable<R: std::io::Read + std::io::Seek>(
    reader: R,
    format: ArchiveFormat,
) -> Result<Members, String> {
    let mut archive = tar::Archive::new(reader);
    let mut members = Members::default();
    for entry in archive.entries_with_seek().map_err(|e| e.to_string())? {
        members.tar(format, entry.map_err(|e| e.to_string())?)?;
    }
    Ok(members)
}

fn list_tar_archive(path: &str, compression: Option<&str>) -> Result<ArchiveInfo, String> {
    let file = std::fs::File::open(path).map_err(|e| e.to_string())?;
    match compression {
        Some("gz") => {
            let decoder = flate2::read::GzDecoder::new(file);
            let mut archive = tar::Archive::new(decoder);
            let mut members = Members::default();
            for entry in archive.entries().map_err(|e| e.to_string())? {
                members.tar(ArchiveFormat::TarGz, entry.map_err(|e| e.to_string())?)?;
            }
            Ok(members.finish(path, "tar.gz"))
        }
        None => Ok(collect_tar_entries_seekable(file, ArchiveFormat::Tar)?.finish(path, "tar")),
        _ => Err("Unsupported compression".to_string()),
    }
}

fn list_rar_archive(path: &str) -> Result<ArchiveInfo, String> {
    let archive = unrar::Archive::new(path)
        .open_for_listing()
        .map_err(|e| format!("Failed to open RAR archive: {e}"))?;
    let mut members = Members::default();
    for entry_result in archive {
        let entry = entry_result.map_err(|e| format!("Failed to read RAR entry: {e}"))?;
        let name = entry.filename.to_string_lossy().into_owned();
        if entry.is_encrypted() {
            members.encrypted(&name);
        }
        members.add(
            ArchiveFormat::Rar,
            name,
            entry.is_directory(),
            entry.unpacked_size,
            entry.unpacked_size,
        );
    }
    Ok(members.finish(path, "rar"))
}

fn list_engine_archive(
    path: &str,
    engine: &dyn ArchiveEngine,
    format: &EngineFormat,
) -> Result<ArchiveInfo, String> {
    if !format.can_list {
        return Err(format!(
            "{} cannot list {} archives",
            engine.name(),
            format.extension
        ));
    }
    let mut entries = Vec::new();
    let mut unsafe_entries = Vec::new();
    let mut total_size = 0u64;

    for entry in engine.list_entries(Path::new(path))? {
        if archive_entry_relative_path_from_name(&entry.path, engine.name()).is_err() {
            unsafe_entries.push(entry.path);
            continue;
        }

        total_size = total_size.saturating_add(entry.size);
        entries.push(ArchiveEntry {
            name: archive_entry_name(&entry.path),
            path: entry.path,
            is_dir: entry.is_dir,
            size: entry.size,
            compressed_size: entry.compressed_size,
        });
    }

    let compressed_size = std::fs::metadata(path).map_or(0, |m| m.len());
    Ok(ArchiveInfo {
        path: path.to_string(),
        format: super::engine::format_label(format),
        entries,
        blocked_reason: if !format.can_extract {
            Some(format!(
                "{} cannot extract {} archives",
                engine.name(),
                format.extension
            ))
        } else {
            unsafe_entries
                .first()
                .map(|name| format!("Unsafe archive path: {name}"))
        },
        unsafe_entries,
        total_size,
        compressed_size,
        ..ArchiveInfo::default()
    })
}

/// The pane listing of an archive file or a folder inside one; `None` for
/// any other path. An archive file whose format only an absent plugin
/// serves fails with the plugin note, as does any path inside it.
pub fn list_archive_directory(path: &str) -> Result<Option<DirectoryListing>, String> {
    let Some(parsed) = split_archive_path(path)? else {
        if let Some(note) = super::placeholders::unavailable_archive_note(path) {
            return Err(note.to_string());
        }
        return Ok(None);
    };

    let archive_path_string = parsed.archive_path.to_string_lossy().to_string();
    // A tar has no index: its members are found by reading all of it, and a
    // .tar.gz by inflating all of it. Each folder opened inside one read the
    // whole archive again, so the members of the tars browsed last are kept.
    let archive_info = if matches!(
        parsed.kind,
        ArchiveKind::BuiltIn(ArchiveFormat::Tar | ArchiveFormat::TarGz)
    ) {
        TAR_MEMBERS.get_or_list(&archive_path_string, || {
            list_archive_of_kind(&archive_path_string, &parsed.kind)
        })?
    } else {
        std::sync::Arc::new(list_archive_of_kind(&archive_path_string, &parsed.kind)?)
    };
    let current_parts = normal_components(&parsed.inner_path);
    // By the name without its case first, so that the rows come in the order
    // they always did, and then by the name as it is written: `A.txt` and
    // `a.txt` are two members of an archive made where they are two files.
    // Folded into one key they were one row, with the first one's name and
    // the last one's size.
    let mut entries: BTreeMap<(String, String), FileEntry> = BTreeMap::new();

    for entry in &archive_info.entries {
        let Ok(relative_path) = listing_entry_relative_path(&parsed.kind, &entry.path) else {
            continue;
        };
        let entry_parts = normal_components(&relative_path);
        if entry_parts.len() <= current_parts.len()
            || !entry_parts
                .iter()
                .zip(current_parts.iter())
                .all(|(entry, current)| entry == current)
        {
            continue;
        }

        let child_name = entry_parts[current_parts.len()].clone();
        let written = child_name.to_string_lossy().into_owned();
        let key = (written.to_lowercase(), written);
        let mut child_relative = PathBuf::new();
        for part in current_parts.iter().chain(std::iter::once(&child_name)) {
            child_relative.push(part);
        }

        let is_dir = entry.is_dir || entry_parts.len() > current_parts.len() + 1;
        entries
            .entry(key)
            .and_modify(|existing| {
                existing.is_dir |= is_dir;
                if !is_dir {
                    existing.size = entry.size;
                }
            })
            .or_insert_with(|| {
                file_entry_for_archive_child(
                    &parsed.archive_path,
                    &child_relative,
                    is_dir,
                    entry.size,
                )
            });
    }

    let parent = if parsed.inner_path.as_os_str().is_empty() {
        parsed
            .archive_path
            .parent()
            .map(|p| p.to_string_lossy().to_string())
    } else {
        parsed
            .inner_path
            .parent()
            .map(|inner_parent| build_virtual_archive_path(&parsed.archive_path, inner_parent))
            .or_else(|| Some(parsed.archive_path.to_string_lossy().to_string()))
    };

    let mut entries: Vec<FileEntry> = entries.into_values().collect();
    entries.sort_by_cached_key(|e| crate::native_accel::dirs_first_name_key(e.is_dir, &e.name));

    Ok(Some(DirectoryListing {
        path: build_virtual_archive_path(&parsed.archive_path, &parsed.inner_path),
        parent,
        entries,
        is_network: false,
    }))
}

fn file_entry_for_archive_child(
    archive_path: &Path,
    child_relative: &Path,
    is_dir: bool,
    size: u64,
) -> FileEntry {
    let name = child_relative
        .file_name()
        .map(|name| name.to_string_lossy().to_string())
        .unwrap_or_default();
    let extension = if is_dir {
        String::new()
    } else {
        Path::new(&name)
            .extension()
            .map(|ext| ext.to_string_lossy().to_string())
            .unwrap_or_default()
    };
    let is_hidden = crate::utils::name_looks_hidden(&name);

    FileEntry {
        name,
        path: build_virtual_archive_path(archive_path, child_relative),
        is_dir,
        is_symlink: false,
        is_hidden,
        is_system: false,
        size: if is_dir { 0 } else { size },
        modified: "-".to_string(),
        extension,
        permissions: None,
        symlink_target: None,
        git_status: None,
        created: String::new(),
        accessed: String::new(),
        attributes: String::new(),
        link_kind: None,
        link_state: None,
    }
}

fn listing_entry_relative_path(kind: &ArchiveKind, entry_path: &str) -> Result<PathBuf, String> {
    archive_entry_relative_path_from_name(entry_path, &kind.entry_type())
}

fn built_in_entry_relative_path(
    format: ArchiveFormat,
    entry_path: &str,
) -> Result<PathBuf, String> {
    listing_entry_relative_path(&ArchiveKind::BuiltIn(format), entry_path)
}

fn archive_entry_name(entry_path: &str) -> String {
    entry_path
        .trim_end_matches(['/', '\\'])
        .rsplit(['/', '\\'])
        .next()
        .unwrap_or(entry_path)
        .to_string()
}

#[cfg(test)]
mod seek_tests {
    use super::collect_tar_entries_seekable;
    use std::io::{Read, Seek, SeekFrom, Write};

    /// Counts bytes actually read so the test can prove that listing skips
    /// over entry contents instead of streaming the whole archive.
    struct CountingReader<R> {
        inner: R,
        read: u64,
    }

    impl<R: Read> Read for CountingReader<R> {
        fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
            let n = self.inner.read(buf)?;
            self.read += n as u64;
            Ok(n)
        }
    }

    impl<R: Seek> Seek for CountingReader<R> {
        fn seek(&mut self, pos: SeekFrom) -> std::io::Result<u64> {
            self.inner.seek(pos)
        }
    }

    #[test]
    fn listing_a_tar_seeks_past_entry_contents() {
        let payload = vec![b'x'; 8 * 1024 * 1024];
        let mut archive = Vec::new();
        {
            let mut builder = tar::Builder::new(&mut archive);
            let mut header = tar::Header::new_gnu();
            header.set_size(payload.len() as u64);
            header.set_mode(0o644);
            header.set_cksum();
            builder
                .append_data(&mut header, "big.bin", payload.as_slice())
                .unwrap();
            builder.finish().unwrap();
        }
        let path = std::env::temp_dir().join(format!(
            "sumafile-list-seek-{}-{}.tar",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::File::create(&path)
            .unwrap()
            .write_all(&archive)
            .unwrap();

        let mut reader = CountingReader {
            inner: std::fs::File::open(&path).unwrap(),
            read: 0,
        };
        let listing = collect_tar_entries_seekable(&mut reader, super::ArchiveFormat::Tar)
            .unwrap()
            .finish(&path.to_string_lossy(), "tar");
        let _ = std::fs::remove_file(&path);

        assert_eq!(listing.entries.len(), 1);
        assert!(listing.unsafe_entries.is_empty());
        assert_eq!(listing.total_size, payload.len() as u64);
        assert!(
            reader.read < 1024 * 1024,
            "listing read {} bytes of an 8 MiB archive",
            reader.read
        );
    }
}

/// The members of the tar archives browsed last.
pub(super) static TAR_MEMBERS: MemberCache = MemberCache::new(2);

/// The member lists of a few archives, each for the archive file as it was
/// when it was read: its size and its time of writing. An archive that was
/// written since is read again, and one this program rewrote is forgotten
/// by name as well, for a drive whose times are too coarse to show it.
pub(super) struct MemberCache {
    kept: std::sync::Mutex<Vec<(MembersOf, std::sync::Arc<ArchiveInfo>)>>,
    capacity: usize,
}

#[derive(Clone, PartialEq, Eq)]
struct MembersOf {
    path: String,
    len: u64,
    modified: Option<std::time::SystemTime>,
}

impl MembersOf {
    fn of(path: &str) -> Option<Self> {
        let metadata = std::fs::metadata(path).ok()?;
        Some(Self {
            path: path.to_string(),
            len: metadata.len(),
            modified: metadata.modified().ok(),
        })
    }
}

impl MemberCache {
    /// A list longer than this is not kept: it is the archive's whole
    /// directory in memory for as long as it is one of the last browsed.
    const LONGEST_KEPT: usize = 500_000;

    pub(super) const fn new(capacity: usize) -> Self {
        Self {
            kept: std::sync::Mutex::new(Vec::new()),
            capacity,
        }
    }

    fn kept(&self) -> std::sync::MutexGuard<'_, Vec<(MembersOf, std::sync::Arc<ArchiveInfo>)>> {
        self.kept
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
    }

    /// The members of the archive at `path`: those kept for the file as it
    /// is now, or else what `list` reads, which is then kept.
    pub(super) fn get_or_list(
        &self,
        path: &str,
        list: impl FnOnce() -> Result<ArchiveInfo, String>,
    ) -> Result<std::sync::Arc<ArchiveInfo>, String> {
        // The stamp is taken before the read: an archive written while it
        // is read is kept under the older stamp, and so is read again.
        let Some(stamp) = MembersOf::of(path) else {
            return list().map(std::sync::Arc::new);
        };
        {
            let mut kept = self.kept();
            if let Some(at) = kept.iter().position(|(of, _)| *of == stamp) {
                let found = kept.remove(at);
                let members = found.1.clone();
                kept.push(found);
                return Ok(members);
            }
        }
        let members = std::sync::Arc::new(list()?);
        if members
            .entries
            .len()
            .saturating_add(members.unsafe_entries.len())
            .saturating_add(members.skipped_entries.len())
            <= Self::LONGEST_KEPT
        {
            let mut kept = self.kept();
            kept.retain(|(of, _)| of.path != stamp.path);
            kept.push((stamp, members.clone()));
            while kept.len() > self.capacity {
                kept.remove(0);
            }
        }
        Ok(members)
    }

    /// Forgets the archive at `path`: this program is about to write it.
    pub(super) fn forget(&self, path: &Path) {
        let path = path.to_string_lossy();
        self.kept().retain(|(of, _)| of.path != path);
    }
}

#[cfg(test)]
mod member_cache_tests {
    use super::MemberCache;
    use crate::models::ArchiveInfo;
    use std::sync::atomic::{AtomicUsize, Ordering};

    fn info(path: &str) -> ArchiveInfo {
        ArchiveInfo {
            path: path.to_string(),
            format: "tar".to_string(),
            entries: Vec::new(),
            unsafe_entries: Vec::new(),
            total_size: 0,
            compressed_size: 0,
            ..ArchiveInfo::default()
        }
    }

    fn scratch(name: &str) -> std::path::PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "sumafile-member-cache-{name}-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        dir
    }

    /// Every folder opened inside a tar read the whole archive. It is read
    /// once for as long as the file is as it was, and again once it was
    /// written, or forgotten by the program that is about to write it.
    #[test]
    fn an_archive_is_read_once_until_it_is_written_or_forgotten() {
        let dir = scratch("once");
        let archive = dir.join("a.tar");
        std::fs::write(&archive, b"first").unwrap();
        let path = archive.to_string_lossy().to_string();
        let cache = MemberCache::new(2);
        let reads = AtomicUsize::new(0);
        let list = || {
            reads.fetch_add(1, Ordering::SeqCst);
            Ok(info(&path))
        };

        let first = cache.get_or_list(&path, list).unwrap();
        let again = cache.get_or_list(&path, list).unwrap();
        assert_eq!(reads.load(Ordering::SeqCst), 1);
        assert!(std::sync::Arc::ptr_eq(&first, &again));

        std::fs::write(&archive, b"written again, longer").unwrap();
        cache.get_or_list(&path, list).unwrap();
        assert_eq!(reads.load(Ordering::SeqCst), 2);

        cache.forget(&archive);
        cache.get_or_list(&path, list).unwrap();
        assert_eq!(reads.load(Ordering::SeqCst), 3);
        let _ = std::fs::remove_dir_all(dir);
    }

    #[test]
    fn only_the_archives_browsed_last_are_kept_and_a_failed_read_is_not() {
        let dir = scratch("last");
        let paths: Vec<String> = (0..3)
            .map(|index| {
                let archive = dir.join(format!("{index}.tar"));
                std::fs::write(&archive, b"tar").unwrap();
                archive.to_string_lossy().to_string()
            })
            .collect();
        let cache = MemberCache::new(2);
        let reads = AtomicUsize::new(0);
        let read = |path: &str| {
            cache
                .get_or_list(path, || {
                    reads.fetch_add(1, Ordering::SeqCst);
                    Ok(info(path))
                })
                .unwrap();
        };

        read(&paths[0]);
        read(&paths[1]);
        read(&paths[2]);
        read(&paths[1]);
        read(&paths[2]);
        assert_eq!(reads.load(Ordering::SeqCst), 3, "the last two are kept");
        read(&paths[0]);
        assert_eq!(reads.load(Ordering::SeqCst), 4, "the first was let go");

        let failed = cache.get_or_list(&paths[1], || Err("unreadable".to_string()));
        assert!(failed.is_err() || reads.load(Ordering::SeqCst) == 4);
        // A file that is not there is read for its error, and nothing is kept.
        let missing = dir.join("missing.tar").to_string_lossy().to_string();
        assert!(cache
            .get_or_list(&missing, || Err("not found".to_string()))
            .is_err());
        let _ = std::fs::remove_dir_all(dir);
    }
}
