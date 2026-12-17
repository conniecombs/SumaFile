//! `preflight_transfer`: what can be told about a transfer before its first
//! byte is copied.
//!
//! A copy that cannot work used to find out on the way: the drive filled up
//! two hours in, or a film of 5 GiB failed after 4 GiB had been written to a
//! FAT32 stick. The app asks here first. The sources are walked for a short
//! while, the destination's volume is asked what it is and how much it has
//! free, and the answer lists what is in the way. With nothing in the way the
//! transfer starts and the user sees nothing.

use serde::Serialize;
use std::fs;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

/// How long the sources are walked. A tree that takes longer is reported as
/// far as it got. An OS call already in progress can outlast this deadline.
const BUDGET: Duration = Duration::from_secs(2);
/// How long the scans earlier passes saved are read for, after the walk.
const SCANS_BUDGET: Duration = Duration::from_secs(1);
/// How many files a finding names.
const EXAMPLES: usize = 3;

/// One thing in the way of a transfer.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Finding {
    /// `no_space`: the destination has less free than the transfer needs.
    /// `too_large`: files larger than the destination's file system holds.
    /// `not_writable`: nothing can be created in the destination.
    kind: String,
    /// The files concerned.
    count: u64,
    /// Their bytes.
    bytes: u64,
    /// The first of them.
    examples: Vec<String>,
    /// For `not_writable`, the system's reason.
    detail: String,
}

/// Conflict costs keyed by the index of the selected source. Do not send
/// every path back over IPC. One total per top-level choice is enough.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize)]
pub struct Occupied {
    source: usize,
    bytes: u64,
    space: u64,
}

const GROUP_LIMIT: usize = 4096;

/// `preflight_transfer`'s answer.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct TransferPreflight {
    /// Files found in the sources, and their bytes.
    files: u64,
    bytes: u64,
    /// Whether the sources were walked to the end. When not, the figures are
    /// of what was seen in the time there was.
    complete: bool,
    /// The bytes the destination's volume has to take for names that are
    /// free there: none for what a move within one volume renames. Too
    /// little room is told by these alone.
    needed_bytes: u64,
    /// Files whose names are taken at the destination already, and their
    /// bytes: Skip writes nothing for them, while Replace and Keep both
    /// need room for them besides `needed_bytes`. A replaced file goes to
    /// the Recycle Bin, on the same drive, so a Replace frees nothing.
    taken_files: u64,
    taken_bytes: u64,
    /// Estimated destination footprint, rounded for each file separately.
    allocation_unit: Option<u64>,
    needed_space: u64,
    taken_space: u64,
    occupied: Vec<Occupied>,
    /// The bytes free to the user there; `None` when the volume did not say.
    free_bytes: Option<u64>,
    /// The destination's file system; empty when the volume did not say.
    file_system: String,
    /// The largest file that file system holds, when it has such a limit.
    max_file_bytes: Option<u64>,
    findings: Vec<Finding>,
    /// What earlier passes over these sources and this destination saved
    /// of the folders they finished, for each answer a copy would go by it
    /// under: nothing of it for a move.
    saved_scans: Vec<crate::progress::SavedScans>,
}

/// What is known of the destination's volume.
#[derive(Clone, Debug, Default)]
struct Destination {
    file_system: Option<String>,
    free_bytes: Option<u64>,
    max_file_bytes: Option<u64>,
    /// Why nothing can be created there, when nothing can.
    refuses: Option<String>,
}

#[derive(Default)]
struct Walk {
    files: u64,
    bytes: u64,
    /// The files that need room under a name that is free, and their bytes.
    needed_files: u64,
    needed_bytes: u64,
    /// The files that need room under a name that is taken, and their bytes.
    taken_files: u64,
    taken_bytes: u64,
    allocation_unit: Option<u64>,
    needed_space: u64,
    taken_space: u64,
    occupied: Vec<Occupied>,
    complete: bool,
    too_large: Finding,
}

/// How a source gets to the destination.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Takes {
    /// It is copied: every byte needs room.
    Copy,
    /// It is renamed file by file, because its name is taken (a folder that
    /// merges, a file that is replaced or kept beside): no room, but its
    /// files are counted.
    Renames,
    /// One rename to a free name: no room, and nothing below it is read.
    OneRename,
}

/// A missing entry is a usable answer. Other errors make the totals partial.
/// On an unreadable folder keep checking individual names, since treating the
/// whole folder as absent could produce a spurious out-of-space warning.
fn folder_there(
    walk: &mut Walk,
    destination: Option<&Path>,
    name: &std::ffi::OsStr,
) -> Option<PathBuf> {
    let path = destination?.join(name);
    match fs::symlink_metadata(&path) {
        Ok(meta) => meta.is_dir().then_some(path),
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => None,
        Err(_) => {
            walk.complete = false;
            Some(path)
        }
    }
}

/// Walks the sources until `deadline`. Links are counted and not followed,
/// as a transfer recreates them. `takes` says how each source gets there.
///
/// With `destination`, the folder the sources go into, each file that is
/// copied is also looked for there, under the path it would get, and
/// counted as new or as taken. That costs one more look per file, in the
/// same time, so on a slow share the walk sees fewer files.
fn walk(
    sources: &[PathBuf],
    max_file_bytes: Option<u64>,
    takes: &dyn Fn(&Path) -> Takes,
    destination: Option<&Path>,
    deadline: Instant,
) -> Walk {
    walk_with_reader(
        sources,
        max_file_bytes,
        takes,
        destination,
        deadline,
        None,
        |path| fs::read_dir(path),
    )
}

fn walk_with_reader<I: Iterator<Item = std::io::Result<fs::DirEntry>>>(
    sources: &[PathBuf],
    max_file_bytes: Option<u64>,
    takes: &dyn Fn(&Path) -> Takes,
    destination: Option<&Path>,
    deadline: Instant,
    allocation_unit: Option<u64>,
    read: impl Fn(&Path) -> std::io::Result<I>,
) -> Walk {
    let mut walk = Walk {
        allocation_unit,
        complete: true,
        too_large: Finding {
            kind: "too_large".into(),
            ..Finding::default()
        },
        ..Walk::default()
    };
    for (index, source) in sources.iter().enumerate() {
        if Instant::now() >= deadline {
            walk.complete = false;
            return walk;
        }
        let how = takes(source);
        if Instant::now() >= deadline {
            walk.complete = false;
            return walk;
        }
        let needs_room = how == Takes::Copy;
        // Each folder to read, with the folder it merges into when one is
        // there.
        let mut folders: Vec<(PathBuf, Option<PathBuf>)> = Vec::new();
        let file = |walk: &mut Walk, path: &Path, length: u64, there: Option<PathBuf>| {
            walk.files += 1;
            walk.bytes = walk.bytes.saturating_add(length);
            if !needs_room {
                return;
            }
            let space = sumafile_transfer::volume::allocation_bytes(length, allocation_unit);
            let taken = match there.as_deref().map(fs::symlink_metadata) {
                Some(Ok(_)) => Some(true),
                Some(Err(error)) if error.kind() != std::io::ErrorKind::NotFound => None,
                _ => Some(false),
            };
            match taken {
                Some(true) => {
                    walk.taken_files += 1;
                    walk.taken_bytes = walk.taken_bytes.saturating_add(length);
                    walk.taken_space = walk.taken_space.saturating_add(space);
                    if length > 0 {
                        if let Some(current) =
                            walk.occupied.last_mut().filter(|v| v.source == index)
                        {
                            current.bytes = current.bytes.saturating_add(length);
                            current.space = current.space.saturating_add(space);
                        } else if walk.occupied.len() < GROUP_LIMIT {
                            walk.occupied.push(Occupied {
                                source: index,
                                bytes: length,
                                space,
                            });
                        }
                    }
                }
                Some(false) => {
                    walk.needed_files += 1;
                    walk.needed_bytes = walk.needed_bytes.saturating_add(length);
                    walk.needed_space = walk.needed_space.saturating_add(space);
                }
                None => walk.complete = false,
            }
            if max_file_bytes.is_some_and(|limit| length > limit) {
                walk.too_large.count += 1;
                walk.too_large.bytes = walk.too_large.bytes.saturating_add(length);
                if walk.too_large.examples.len() < EXAMPLES {
                    walk.too_large
                        .examples
                        .push(path.to_string_lossy().into_owned());
                }
            }
        };
        let name = source.file_name().unwrap_or_default();
        let there = || {
            destination
                .filter(|_| needs_room)
                .map(|destination| destination.join(name))
        };
        match fs::symlink_metadata(source) {
            // A free-name directory rename neither reads nor allocates its descendants.
            Ok(meta) if meta.is_dir() && how == Takes::OneRename => continue,
            Ok(meta) if meta.is_dir() => folders.push((
                source.clone(),
                folder_there(&mut walk, destination.filter(|_| needs_room), name),
            )),
            Ok(meta) if meta.is_file() => file(&mut walk, source, meta.len(), there()),
            // A link, or a source that is gone: the transfer says what it
            // makes of it.
            Ok(_) => file(&mut walk, source, 0, there()),
            Err(_) => walk.complete = false,
        }
        while let Some((folder, merges_into)) = folders.pop() {
            if Instant::now() >= deadline {
                walk.complete = false;
                return walk;
            }
            let Ok(mut entries) = read(&folder) else {
                walk.complete = false;
                continue;
            };
            loop {
                // Advancing the iterator can itself request the next
                // page of entries over the network.
                if Instant::now() >= deadline {
                    walk.complete = false;
                    return walk;
                }
                let Some(entry) = entries.next() else { break };
                let Ok(entry) = entry else {
                    walk.complete = false;
                    continue;
                };
                let Ok(kind) = entry.file_type() else {
                    walk.complete = false;
                    continue;
                };
                let name = entry.file_name();
                if kind.is_dir() {
                    folders.push((
                        entry.path(),
                        folder_there(&mut walk, merges_into.as_deref(), &name),
                    ));
                } else {
                    let there = merges_into.as_ref().map(|folder| folder.join(&name));
                    let length = if kind.is_file() {
                        let Ok(meta) = entry.metadata() else {
                            walk.complete = false;
                            continue;
                        };
                        meta.len()
                    } else {
                        0
                    };
                    file(&mut walk, &entry.path(), length, there);
                }
            }
        }
    }
    walk
}

fn assess(walk: Walk, destination: Destination) -> TransferPreflight {
    let mut findings = Vec::new();
    if let Some(reason) = destination.refuses {
        findings.push(Finding {
            kind: "not_writable".into(),
            detail: reason,
            ..Finding::default()
        });
    }
    // The names that are taken need no room under Skip: too little room is
    // told by the new names alone. The answer says what the others add.
    if destination
        .free_bytes
        .is_some_and(|free| walk.needed_bytes > free)
    {
        findings.push(Finding {
            kind: "no_space".into(),
            count: walk.needed_files,
            bytes: walk.needed_bytes,
            ..Finding::default()
        });
    }
    if walk.too_large.count > 0 {
        findings.push(walk.too_large);
    }
    TransferPreflight {
        files: walk.files,
        bytes: walk.bytes,
        complete: walk.complete,
        needed_bytes: walk.needed_bytes,
        taken_files: walk.taken_files,
        taken_bytes: walk.taken_bytes,
        allocation_unit: walk.allocation_unit,
        needed_space: walk.needed_space,
        taken_space: walk.taken_space,
        occupied: walk.occupied,
        free_bytes: destination.free_bytes,
        file_system: destination.file_system.unwrap_or_default(),
        max_file_bytes: destination.max_file_bytes,
        findings,
        saved_scans: Vec::new(),
    }
}

/// Ask for permission to add a file without creating one. Even a zero-byte
/// probe and its deletion can trigger remote recycle handling, or leave an
/// untracked file if a share disconnects. The real create remains authoritative.
fn refusal_to_create_in(folder: &Path) -> Option<String> {
    match fs::metadata(folder) {
        Ok(meta) if !meta.is_dir() => return Some("The destination is not a folder.".into()),
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => return None,
        Err(error) => return Some(error.to_string()),
        #[cfg(not(windows))]
        Ok(meta) if meta.permissions().readonly() => {
            return Some("The folder is read-only.".into())
        }
        Ok(_) => {}
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{FILE_ADD_FILE, FILE_FLAG_BACKUP_SEMANTICS};

        fs::OpenOptions::new()
            .access_mode(FILE_ADD_FILE)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
            .open(folder)
            .err()
            .map(|error| error.to_string())
    }
    #[cfg(not(windows))]
    None
}

/// A whole folder whose rename on one drive was refused because it is on
/// another volume than its path shows (a drive mounted in a folder) is copied:
/// whether the destination has room for it. A file too large for the
/// destination fails on its own when it is copied, as on any copy.
pub(crate) fn room_for_folder_copy(source: &Path, target: &Path) -> Option<String> {
    let free = simplefile_core::utils::volume_facts(target.parent()?).free_bytes?;
    let contents = walk(
        &[source.to_path_buf()],
        None,
        &|_| Takes::Copy,
        None,
        Instant::now() + BUDGET,
    );
    (free < contents.needed_bytes).then(|| {
        format!(
            "Not enough free space to move this folder [{}]: it is on another drive than its path shows (a drive mounted in a folder), so it has to be copied: {} bytes are needed and {free} are free",
            target.display(),
            contents.needed_bytes
        )
    })
}

#[derive(Debug, serde::Deserialize)]
pub(crate) struct RetryFile {
    pub source: String,
    /// Only a hint for the estimate. Adopting a partial file still requires
    /// the engine's proof of ownership and of its contents.
    #[serde(default)]
    pub saved: u64,
}

/// A retry contains exact names mixed with unfinished folders. Rewalking
/// the original roots would charge the user twice for finished work. Count
/// only remaining regular files, without creating anything at the destination.
pub(crate) fn retry(files: &[RetryFile], destination: &str, moving: bool) -> TransferPreflight {
    let into = Path::new(destination);
    let mut policy = if moving {
        crate::progress::load_policy()
    } else {
        Default::default()
    };
    policy.bind_mounted_cloud_aliases(
        std::iter::once(into).chain(files.iter().map(|f| Path::new(&f.source))),
    );
    let deadline = Instant::now() + Duration::from_millis(900);
    let facts = simplefile_core::utils::volume_facts(into);
    let unit = facts.allocation_unit;
    let space = |n| sumafile_transfer::volume::allocation_bytes(n, unit);
    let mut remaining = Walk {
        allocation_unit: unit,
        complete: true,
        ..Walk::default()
    };
    for file in files {
        if Instant::now() >= deadline {
            remaining.complete = false;
            break;
        }
        let path = Path::new(&file.source);
        if moving && crate::progress::same_volume_for_move(path, into, &policy) {
            continue;
        }
        let Ok(meta) = fs::symlink_metadata(path) else {
            remaining.complete = false;
            continue;
        };
        if !meta.is_file() {
            remaining.complete = false;
            continue;
        }
        let length = meta.len();
        let saved = file.saved.min(length);
        remaining.files += 1;
        remaining.bytes = remaining.bytes.saturating_add(length);
        remaining.needed_files += 1;
        remaining.needed_bytes = remaining.needed_bytes.saturating_add(length - saved);
        remaining.needed_space = remaining
            .needed_space
            .saturating_add(space(length) - space(saved));
    }
    assess(
        remaining,
        Destination {
            free_bytes: facts.free_bytes,
            file_system: facts.file_system,
            ..Destination::default()
        },
    )
}

/// The check the service makes for `preflight_transfer`.
pub fn check(sources: &[String], destination: &str, operation: &str) -> TransferPreflight {
    let destination = PathBuf::from(destination);
    let facts = simplefile_core::utils::volume_facts(&destination);
    let max_file_bytes = facts
        .file_system
        .as_deref()
        .and_then(sumafile_transfer::task::max_file_size_on);
    let moving = operation == "move";
    let sources: Vec<PathBuf> = sources.iter().map(PathBuf::from).collect();
    let mut policy = crate::progress::load_policy();
    policy.bind_mounted_cloud_aliases(
        std::iter::once(destination.as_path()).chain(sources.iter().map(PathBuf::as_path)),
    );
    // A move on one volume renames, whether the name is free or taken (a
    // merge, a Replace): only a copy needs room.
    let takes = |source: &Path| {
        if !moving || !crate::progress::same_volume_for_move(source, &destination, &policy) {
            return Takes::Copy;
        }
        let free = source.file_name().is_some_and(|name| {
            fs::symlink_metadata(destination.join(name))
                .is_err_and(|error| error.kind() == std::io::ErrorKind::NotFound)
        });
        if free {
            Takes::OneRename
        } else {
            Takes::Renames
        }
    };
    let walk = walk_with_reader(
        &sources,
        max_file_bytes,
        &takes,
        Some(&destination),
        Instant::now() + BUDGET,
        facts.allocation_unit,
        |path| fs::read_dir(path),
    );
    let mut found = assess(
        walk,
        Destination {
            file_system: facts.file_system,
            free_bytes: facts.free_bytes,
            max_file_bytes,
            refuses: refusal_to_create_in(&destination),
        },
    );
    let mounted_cloud = !policy.mounted_cloud_folders.is_empty()
        && (policy.is_mounted_cloud(&destination)
            || sources.iter().any(|source| {
                policy.touches_mounted_cloud(source)
                    || source
                        .file_name()
                        .is_some_and(|name| policy.touches_mounted_cloud(&destination.join(name)))
            }));
    if !moving && !mounted_cloud {
        let sources: Vec<String> = sources
            .iter()
            .map(|source| source.to_string_lossy().into_owned())
            .collect();
        found.saved_scans = crate::progress::saved_scans_for(
            &sources,
            &destination.to_string_lossy(),
            Instant::now() + SCANS_BUDGET,
        );
    }
    found
}

#[cfg(test)]
mod tests {
    use super::*;

    fn root(name: &str) -> PathBuf {
        let root = std::env::temp_dir().join(format!(
            "sumafile_preflight_{name}_{}",
            crate::progress::generate_transfer_operation_id()
        ));
        fs::create_dir_all(&root).unwrap();
        root
    }

    fn later() -> Instant {
        Instant::now() + Duration::from_secs(60)
    }

    /// A folder with a file of 300 bytes, one of 2,000 below it, and a file
    /// of 50 beside the folder.
    fn sources(root: &Path) -> Vec<PathBuf> {
        let album = root.join("album");
        fs::create_dir_all(album.join("disc 2")).unwrap();
        fs::write(album.join("a.bin"), vec![0u8; 300]).unwrap();
        fs::write(album.join("disc 2").join("film.bin"), vec![0u8; 2000]).unwrap();
        fs::write(root.join("notes.txt"), vec![0u8; 50]).unwrap();
        vec![album, root.join("notes.txt")]
    }

    fn copied(_: &Path) -> Takes {
        Takes::Copy
    }

    #[test]
    fn the_sources_are_counted_and_nothing_is_in_the_way() {
        let root = root("clear");
        let walk = walk(&sources(&root), None, &copied, None, later());
        let answer = assess(
            walk,
            Destination {
                file_system: Some("NTFS".into()),
                free_bytes: Some(1_000_000),
                ..Destination::default()
            },
        );

        assert_eq!(
            answer,
            TransferPreflight {
                files: 3,
                bytes: 2350,
                complete: true,
                needed_bytes: 2350,
                allocation_unit: None,
                needed_space: 2350,
                taken_space: 0,
                occupied: Vec::new(),
                taken_files: 0,
                taken_bytes: 0,
                free_bytes: Some(1_000_000),
                file_system: "NTFS".into(),
                max_file_bytes: None,
                findings: Vec::new(),
                saved_scans: Vec::new(),
            }
        );
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn too_little_room_is_a_finding() {
        let root = root("room");
        let walk = walk(&sources(&root), None, &copied, None, later());
        let answer = assess(
            walk,
            Destination {
                free_bytes: Some(2349),
                ..Destination::default()
            },
        );

        assert_eq!(
            answer.findings,
            [Finding {
                kind: "no_space".into(),
                count: 3,
                bytes: 2350,
                ..Finding::default()
            }]
        );
        // Exactly enough is enough, and a volume that does not say is not
        // taken for full.
        for free in [Some(2350), None] {
            let walk = walk_again(&root);
            let answer = assess(
                walk,
                Destination {
                    free_bytes: free,
                    ..Destination::default()
                },
            );
            assert!(answer.findings.is_empty(), "{free:?}");
        }
        fs::remove_dir_all(root).unwrap();
    }

    fn walk_again(root: &Path) -> Walk {
        walk(
            &[root.join("album"), root.join("notes.txt")],
            None,
            &copied,
            None,
            later(),
        )
    }

    #[test]
    fn allocation_is_rounded_per_file_and_conflicts_remember_the_top_level_choice() {
        let root = root("cluster");
        let source = root.join("source");
        let target = root.join("out");
        fs::create_dir_all(source.join("album")).unwrap();
        fs::create_dir_all(target.join("album")).unwrap();
        for file in ["a", "b", "album/one", "album/two", "album/three"] {
            fs::write(source.join(file), [1]).unwrap();
        }
        for file in ["b", "album/one", "album/three"] {
            fs::write(target.join(file), [0]).unwrap();
        }
        let sources = [source.join("a"), source.join("b"), source.join("album")];
        let result = walk_with_reader(
            &sources,
            None,
            &copied,
            Some(&target),
            later(),
            Some(4096),
            |path| fs::read_dir(path),
        );
        assert_eq!((result.needed_bytes, result.needed_space), (2, 8192));
        assert_eq!((result.taken_bytes, result.taken_space), (3, 12288));
        assert_eq!(
            result.occupied,
            [
                Occupied {
                    source: 1,
                    bytes: 1,
                    space: 4096
                },
                Occupied {
                    source: 2,
                    bytes: 2,
                    space: 8192
                },
            ]
        );
        assert_eq!(
            sumafile_transfer::volume::allocation_bytes(u64::MAX, Some(4096)),
            u64::MAX
        );
        assert_eq!(
            sumafile_transfer::volume::allocation_bytes(0, Some(4096)),
            0
        );
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn retry_counts_unwritten_bytes_and_never_walks_a_partly_complete_folder() {
        let root = root("retry");
        fs::write(root.join("partial"), vec![0; 8193]).unwrap();
        fs::write(root.join("full"), "abc").unwrap();
        let files = [
            RetryFile {
                source: root.join("partial").to_string_lossy().into_owned(),
                saved: 4096,
            },
            RetryFile {
                source: root.join("full").to_string_lossy().into_owned(),
                saved: 100,
            },
            RetryFile {
                source: root.to_string_lossy().into_owned(),
                saved: 0,
            },
        ];
        let result = retry(&files, &root.to_string_lossy(), false);
        assert_eq!(result.needed_bytes, 4097);
        assert_eq!(result.files, 2);
        assert!(!result.complete);
        let taken =
            |bytes| sumafile_transfer::volume::allocation_bytes(bytes, result.allocation_unit);
        assert_eq!(result.needed_space, taken(8193) - taken(4096));
        assert_eq!(fs::read_dir(&root).unwrap().count(), 2);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_file_the_file_system_cannot_hold_is_a_finding_with_its_name() {
        let root = root("large");
        let walk = walk(&sources(&root), Some(1999), &copied, None, later());
        let answer = assess(
            walk,
            Destination {
                file_system: Some("FAT32".into()),
                max_file_bytes: Some(1999),
                ..Destination::default()
            },
        );

        assert_eq!(
            answer.findings,
            [Finding {
                kind: "too_large".into(),
                count: 1,
                bytes: 2000,
                examples: vec![root
                    .join("album")
                    .join("disc 2")
                    .join("film.bin")
                    .to_string_lossy()
                    .into_owned()],
                detail: String::new(),
            }]
        );
        assert_eq!(answer.max_file_bytes, Some(1999));
        fs::remove_dir_all(root).unwrap();
    }

    /// A move within one volume renames: it needs no room, and a file is
    /// never too large for the volume it is on already.
    #[test]
    fn what_a_move_renames_needs_no_room() {
        let root = root("renamed");
        let sources = sources(&root);
        let album = sources[0].clone();
        let walk = walk(
            &sources,
            Some(100),
            &|source: &Path| {
                if source == album {
                    Takes::OneRename
                } else {
                    Takes::Copy
                }
            },
            None,
            later(),
        );

        assert_eq!(
            (walk.files, walk.bytes),
            (1, 50),
            "rename did not enumerate the album"
        );
        assert_eq!(walk.needed_bytes, 50, "only the file from elsewhere");
        assert_eq!(walk.too_large.count, 0);
        fs::remove_dir_all(root).unwrap();
    }

    /// A move on one volume into a folder that is there (a merge), or onto a
    /// file whose name is taken, renames each file: no room is needed. Only
    /// a move onto free names skips reading the folder.
    #[test]
    fn a_same_volume_move_onto_taken_names_needs_no_room() {
        let root = root("taken");
        let sources: Vec<String> = sources(&root)
            .iter()
            .map(|source| source.to_string_lossy().into_owned())
            .collect();
        let out = root.join("out");
        fs::create_dir_all(out.join("album")).unwrap();
        fs::write(out.join("notes.txt"), b"old notes").unwrap();
        let destination = out.to_string_lossy().into_owned();

        let moved = check(&sources, &destination, "move");
        assert_eq!((moved.files, moved.bytes, moved.needed_bytes), (3, 2350, 0));
        assert!(moved
            .findings
            .iter()
            .all(|finding| finding.kind != "no_space"));

        fs::remove_dir_all(out.join("album")).unwrap();
        let moved = check(&sources, &destination, "move");
        assert_eq!(
            (moved.files, moved.bytes, moved.needed_bytes),
            (1, 50, 0),
            "a folder renamed to a free name is not read"
        );
        // A copy writes the notes again, under their name or beside it.
        let copied = check(&sources, &destination, "copy");
        assert_eq!(
            (copied.needed_bytes, copied.taken_files, copied.taken_bytes),
            (2300, 1, 50)
        );
        fs::remove_dir_all(root).unwrap();
    }

    /// A copy into a folder that already holds files of the same names
    /// (a daily backup, a copy made again) needs room for the new names
    /// only: Skip writes nothing for the others. What Replace or Keep both
    /// would write for them is counted apart.
    #[test]
    fn names_already_at_the_destination_are_counted_apart() {
        let root = root("taken_copy");
        let sources = sources(&root);
        let out = root.join("out");
        // The album is there with its first file; the film below it is not.
        // The notes are there too.
        fs::create_dir_all(out.join("album")).unwrap();
        fs::write(out.join("album").join("a.bin"), b"older").unwrap();
        fs::write(out.join("notes.txt"), b"old notes").unwrap();

        let walk = walk(&sources, Some(1999), &copied, Some(&out), later());

        assert_eq!((walk.files, walk.bytes), (3, 2350));
        assert_eq!((walk.needed_files, walk.needed_bytes), (1, 2000));
        assert_eq!((walk.taken_files, walk.taken_bytes), (2, 350));
        // A file too large is so whatever its name.
        assert_eq!(walk.too_large.count, 1);

        // A folder whose name is taken by a file merges into nothing: what
        // is in it is new.
        fs::remove_dir_all(out.join("album")).unwrap();
        fs::write(out.join("album"), b"a file").unwrap();
        let walk = walk_into(&root, &out);
        assert_eq!((walk.needed_files, walk.needed_bytes), (2, 2300));
        assert_eq!((walk.taken_files, walk.taken_bytes), (1, 50));
        fs::remove_dir_all(root).unwrap();
    }

    fn walk_into(root: &Path, out: &Path) -> Walk {
        walk(
            &[root.join("album"), root.join("notes.txt")],
            None,
            &copied,
            Some(out),
            later(),
        )
    }

    /// Too little room is only for the new names. When they fit, Skip needs
    /// no more, and nothing is in the way; when they do not, the answer
    /// says what the names already there would add.
    #[test]
    fn too_little_room_is_for_the_new_names_only() {
        let root = root("taken_room");
        let sources = sources(&root);
        let out = root.join("out");
        fs::create_dir_all(out.join("album").join("disc 2")).unwrap();
        fs::write(out.join("album").join("disc 2").join("film.bin"), b"x").unwrap();
        let fits = |free: u64| {
            assess(
                walk(&sources, None, &copied, Some(&out), later()),
                Destination {
                    free_bytes: Some(free),
                    ..Destination::default()
                },
            )
        };

        // 350 bytes are new, 2,000 are of a name that is there.
        let enough = fits(350);
        assert!(enough.findings.is_empty(), "{:?}", enough.findings);
        assert_eq!(
            (enough.needed_bytes, enough.taken_files, enough.taken_bytes),
            (350, 1, 2000)
        );

        let short = fits(349);
        assert_eq!(
            short.findings,
            [Finding {
                kind: "no_space".into(),
                count: 2,
                bytes: 350,
                ..Finding::default()
            }]
        );
        assert_eq!((short.taken_files, short.taken_bytes), (1, 2000));
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn an_expired_walk_starts_no_flat_source_or_empty_folder_probes() {
        let root = root("flat_deadline");
        let probes = std::cell::Cell::new(0);
        let probe = |_: &Path| {
            probes.set(probes.get() + 1);
            Takes::Copy
        };
        for directory in [false, true] {
            let sources: Vec<_> = (0..600)
                .map(|i| {
                    let path = root.join(format!("{directory}-{i}"));
                    if directory {
                        fs::create_dir(&path).unwrap();
                    } else {
                        fs::write(&path, b"x").unwrap();
                    }
                    path
                })
                .collect();
            let result = walk(&sources, None, &probe, None, Instant::now());
            assert!(!result.complete);
            assert_eq!(probes.get(), 0);
        }
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn an_entry_error_keeps_the_findings_but_marks_the_totals_incomplete() {
        let root = root("partial_listing");
        fs::write(root.join("big"), b"bytes").unwrap();
        fs::write(root.join("small"), b"x").unwrap();
        let result = walk_with_reader(
            std::slice::from_ref(&root),
            Some(4),
            &copied,
            None,
            later(),
            None,
            |path| {
                let mut entries: Vec<_> = fs::read_dir(path)?.collect();
                entries.insert(1, Err(std::io::ErrorKind::PermissionDenied.into()));
                Ok(entries.into_iter())
            },
        );
        assert!(!result.complete);
        assert_eq!(
            (result.files, result.bytes, result.too_large.count),
            (2, 6, 1)
        );
        assert!(!walk(&[root.join("missing")], None, &copied, None, later()).complete);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_walk_that_runs_out_of_time_says_so() {
        let root = root("slow");
        let folder = root.join("many");
        fs::create_dir_all(&folder).unwrap();
        for index in 0..600 {
            fs::write(folder.join(format!("{index}.bin")), b"x").unwrap();
        }

        let walk = walk(&[folder], None, &copied, None, Instant::now());

        assert!(!walk.complete);
        assert!(walk.files < 600, "{}", walk.files);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_destination_that_takes_no_file_is_a_finding_with_the_reason() {
        let answer = assess(
            Walk {
                complete: true,
                ..Walk::default()
            },
            Destination {
                refuses: Some("Access is denied. (os error 5)".into()),
                ..Destination::default()
            },
        );

        assert_eq!(
            answer.findings,
            [Finding {
                kind: "not_writable".into(),
                detail: "Access is denied. (os error 5)".into(),
                ..Finding::default()
            }]
        );
    }

    #[test]
    fn checking_create_permission_never_creates_a_temporary_file() {
        let root = root("probe");

        // Giving the directory a known old timestamp detects even a probe
        // that was successfully deleted before we list its contents.
        let mut options = fs::OpenOptions::new();
        #[cfg(windows)]
        {
            use std::os::windows::fs::OpenOptionsExt;
            use windows_sys::Win32::Storage::FileSystem::{
                FILE_FLAG_BACKUP_SEMANTICS, FILE_WRITE_ATTRIBUTES,
            };
            options
                .access_mode(FILE_WRITE_ATTRIBUTES)
                .custom_flags(FILE_FLAG_BACKUP_SEMANTICS);
        }
        #[cfg(not(windows))]
        options.read(true);
        let old = std::time::UNIX_EPOCH + Duration::from_secs(1_500_000_000);
        options.open(&root).unwrap().set_modified(old).unwrap();
        assert_eq!(refusal_to_create_in(&root), None);
        assert_eq!(fs::read_dir(&root).unwrap().count(), 0);
        assert_eq!(fs::metadata(&root).unwrap().modified().unwrap(), old);
        // A folder the transfer has yet to create is not asked.
        assert_eq!(refusal_to_create_in(&root.join("not yet")), None);
        let file = root.join("occupied");
        fs::write(&file, b"data").unwrap();
        assert!(refusal_to_create_in(&file).is_some());
        assert_eq!(fs::read(&file).unwrap(), b"data");
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn the_whole_check_answers_for_real_folders_in_the_apps_words() {
        let root = root("whole");
        let sources: Vec<String> = sources(&root)
            .iter()
            .map(|path| path.to_string_lossy().into_owned())
            .collect();
        let destination = root.join("out");
        fs::create_dir_all(&destination).unwrap();

        let answer = check(&sources, &destination.to_string_lossy(), "copy");

        assert_eq!(
            (answer.files, answer.bytes, answer.needed_bytes),
            (3, 2350, 2350)
        );
        assert_eq!((answer.taken_files, answer.taken_bytes), (0, 0));
        assert!(answer.complete);
        assert!(answer.findings.is_empty(), "{:?}", answer.findings);
        let json = serde_json::to_value(&answer).unwrap();
        for field in [
            "files",
            "bytes",
            "complete",
            "neededBytes",
            "takenFiles",
            "takenBytes",
            "freeBytes",
            "fileSystem",
            "maxFileBytes",
            "findings",
        ] {
            assert!(json.get(field).is_some(), "{field}: {json}");
        }
        fs::remove_dir_all(root).unwrap();
    }
}
