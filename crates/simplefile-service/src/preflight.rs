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
/// far as it got, and the transfer starts: the check never holds one up for
/// long.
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
    /// The bytes the destination's volume has to take: none for what a move
    /// within one volume renames.
    needed_bytes: u64,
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
    needed_bytes: u64,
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

/// Walks the sources until `deadline`. Links are counted and not followed,
/// as a transfer recreates them. `takes` says how each source gets there.
fn walk(
    sources: &[PathBuf],
    max_file_bytes: Option<u64>,
    takes: &dyn Fn(&Path) -> Takes,
    deadline: Instant,
) -> Walk {
    let mut walk = Walk {
        complete: true,
        too_large: Finding {
            kind: "too_large".into(),
            ..Finding::default()
        },
        ..Walk::default()
    };
    let mut seen = 0u32;
    for source in sources {
        let how = takes(source);
        let needs_room = how == Takes::Copy;
        let mut folders = Vec::new();
        let file = |walk: &mut Walk, path: &Path, length: u64| {
            walk.files += 1;
            walk.bytes += length;
            if !needs_room {
                return;
            }
            walk.needed_bytes += length;
            if max_file_bytes.is_some_and(|limit| length > limit) {
                walk.too_large.count += 1;
                walk.too_large.bytes += length;
                if walk.too_large.examples.len() < EXAMPLES {
                    walk.too_large
                        .examples
                        .push(path.to_string_lossy().into_owned());
                }
            }
        };
        match fs::symlink_metadata(source) {
            // A free-name directory rename neither reads nor allocates its descendants.
            Ok(meta) if meta.is_dir() && how == Takes::OneRename => continue,
            Ok(meta) if meta.is_dir() => folders.push(source.clone()),
            Ok(meta) if meta.is_file() => file(&mut walk, source, meta.len()),
            // A link, or a source that is gone: the transfer says what it
            // makes of it.
            Ok(_) => file(&mut walk, source, 0),
            Err(_) => {}
        }
        while let Some(folder) = folders.pop() {
            let Ok(entries) = fs::read_dir(&folder) else {
                continue;
            };
            for entry in entries.flatten() {
                seen += 1;
                if seen.is_multiple_of(256) && Instant::now() >= deadline {
                    walk.complete = false;
                    return walk;
                }
                let Ok(kind) = entry.file_type() else {
                    continue;
                };
                if kind.is_dir() {
                    folders.push(entry.path());
                } else if kind.is_file() {
                    let length = entry.metadata().map_or(0, |meta| meta.len());
                    file(&mut walk, &entry.path(), length);
                } else {
                    file(&mut walk, &entry.path(), 0);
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
    if destination
        .free_bytes
        .is_some_and(|free| walk.needed_bytes > free)
    {
        findings.push(Finding {
            kind: "no_space".into(),
            count: walk.files,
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
        free_bytes: destination.free_bytes,
        file_system: destination.file_system.unwrap_or_default(),
        max_file_bytes: destination.max_file_bytes,
        findings,
        saved_scans: Vec::new(),
    }
}

/// Whether a file can be created in `folder`: one is, and deleted again. A
/// folder that is not there yet is not asked; the transfer creates it.
fn refusal_to_create_in(folder: &Path) -> Option<String> {
    if !folder.is_dir() {
        return None;
    }
    let probe = folder.join(format!(
        ".sumafile-check-{}.tmp",
        crate::progress::generate_transfer_operation_id()
    ));
    match fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&probe)
    {
        Ok(file) => {
            drop(file);
            let _ = fs::remove_file(&probe);
            None
        }
        Err(error) => Some(error.to_string()),
    }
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
    // A move on one volume renames, whether the name is free or taken (a
    // merge, a Replace): only a copy needs room.
    let takes = |source: &Path| {
        if !moving || !crate::progress::same_volume_for_move(source, &destination) {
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
    let walk = walk(&sources, max_file_bytes, &takes, Instant::now() + BUDGET);
    let mut found = assess(
        walk,
        Destination {
            file_system: facts.file_system,
            free_bytes: facts.free_bytes,
            max_file_bytes,
            refuses: refusal_to_create_in(&destination),
        },
    );
    if !moving {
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
        let walk = walk(&sources(&root), None, &copied, later());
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
        let walk = walk(&sources(&root), None, &copied, later());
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
            later(),
        )
    }

    #[test]
    fn a_file_the_file_system_cannot_hold_is_a_finding_with_its_name() {
        let root = root("large");
        let walk = walk(&sources(&root), Some(1999), &copied, later());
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
        assert_eq!(check(&sources, &destination, "copy").needed_bytes, 2350);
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

        let walk = walk(&[folder], None, &copied, Instant::now());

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
    fn the_probe_leaves_nothing_in_a_folder_it_can_write_to() {
        let root = root("probe");

        assert_eq!(refusal_to_create_in(&root), None);
        assert_eq!(fs::read_dir(&root).unwrap().count(), 0);
        // A folder the transfer has yet to create is not asked.
        assert_eq!(refusal_to_create_in(&root.join("not yet")), None);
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
        assert!(answer.complete);
        assert!(answer.findings.is_empty(), "{:?}", answer.findings);
        let json = serde_json::to_value(&answer).unwrap();
        for field in [
            "files",
            "bytes",
            "complete",
            "neededBytes",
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
