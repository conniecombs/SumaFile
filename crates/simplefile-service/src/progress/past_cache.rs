//! Whole transfers with "Bypass the Windows cache for large files" on: a
//! large file is read and written through handles that do not go through
//! the cache, and arrives as it would otherwise.

use super::execute::test_faults;
use super::tuning::{CheckMode, Mode, Policy};
use std::fs;
use std::path::{Path, PathBuf};
use sumafile_transfer::direct_io::seam;

/// "Large" begins here in these tests, so that they copy kilobytes.
const LARGE: u64 = 100_000;

struct Album {
    root: PathBuf,
    source: PathBuf,
    destination: PathBuf,
}

impl Album {
    /// An album under a folder of its own, where files open past the cache
    /// on every system the tests run on, and where a file is large from
    /// [`LARGE`] bytes.
    fn new(name: &str) -> Self {
        let album = Self::with_production_threshold(name);
        test_faults::past_the_cache_from(&album.root, LARGE);
        album
    }

    fn with_production_threshold(name: &str) -> Self {
        let root = std::env::temp_dir().join(format!(
            "sumafile_past_cache_{name}_{}",
            super::generate_transfer_operation_id()
        ));
        let (source, destination) = (root.join("album"), root.join("out"));
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&destination).unwrap();
        seam::allow_under(&root);
        Self {
            root,
            source,
            destination,
        }
    }

    fn file(&self, name: &str, length: usize) {
        let bytes: Vec<u8> = (0..length).map(|at| (at * 31 % 251) as u8).collect();
        fs::write(self.source.join(name), bytes).unwrap();
    }

    fn transfer(&self, operation: &'static str, policy: Policy) {
        super::bench::transfer(
            operation,
            vec![self.source.clone()],
            &self.destination,
            "error",
            policy,
        )
        .unwrap_or_else(|error| panic!("{operation}: {}", error.message));
    }

    fn copy_of(&self, name: &str) -> PathBuf {
        self.destination.join("album").join(name)
    }

    /// Whether the copy of `name` was opened for writing past the cache: under its
    /// partial name, before it got its own.
    fn went_past_the_cache(&self, name: &str) -> bool {
        let copy = self.copy_of(name);
        written_past_the_cache(&copy)
    }
}

impl Drop for Album {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.root);
    }
}

fn written_past_the_cache(copy: &Path) -> bool {
    let name = copy.file_name().unwrap().to_string_lossy().into_owned();
    seam::written_log().iter().any(|path| {
        path.parent() == copy.parent()
            && path
                .file_name()
                .is_some_and(|file| file.to_string_lossy().contains(&name))
    })
}

/// The setting on, with buffers of 64 KiB: a file of a few hundred
/// kilobytes then takes several of them.
fn bypassing() -> Policy {
    Policy {
        direct_io: true,
        buffer_size_kib: 64,
        mode: Mode::Manual,
        manual_concurrency: 1,
        ..Policy::default()
    }
}

/// Use the production cut-off. A distinct first byte in every MiB also
/// checks the last, single byte copied through the ordinary handle.
#[test]
fn cache_bypass_starts_at_64_mib_and_leaves_staging_enabled() {
    use std::io::{Read, Write};
    use std::sync::atomic::{AtomicBool, Ordering};
    use std::sync::Arc;

    const MIB: usize = 1024 * 1024;
    const LIMIT: usize = 64 * MIB;
    let mut expected: Vec<_> = (0..MIB).map(|i| (i % 251) as u8).collect();
    let mut actual = vec![0; MIB];
    for (length, bypass) in [(LIMIT - 1, false), (LIMIT, true), (LIMIT + 1, true)] {
        let album = Album::with_production_threshold("boundary");
        let source = album.source.join("boundary.bin");
        let copy = album.copy_of("boundary.bin");
        let mut file = fs::File::create(&source).unwrap();
        for start in (0..length).step_by(MIB) {
            expected[0] = (start / MIB + 1) as u8;
            file.write_all(&expected[..MIB.min(length - start)])
                .unwrap();
        }
        drop(file);

        // Observe a successful unbuffered write as well as the open.
        let wrote = Arc::new(AtomicBool::new(false));
        let observed = Arc::clone(&wrote);
        seam::after_writes_under(&album.destination, 1, move || {
            observed.store(true, Ordering::Relaxed);
        });
        album.transfer(
            "copy",
            Policy {
                buffer_size_kib: 1024,
                server_side_copy: false,
                ..bypassing()
            },
        );

        assert_eq!(wrote.load(Ordering::Relaxed), bypass, "{length} bytes");
        assert_eq!(album.went_past_the_cache("boundary.bin"), bypass);
        assert!(!seam::written_log().contains(&copy));
        for path in [source, copy] {
            let mut file = fs::File::open(&path).unwrap();
            assert_eq!(file.metadata().unwrap().len(), length as u64);
            for start in (0..length).step_by(MIB) {
                let count = MIB.min(length - start);
                expected[0] = (start / MIB + 1) as u8;
                file.read_exact(&mut actual[..count]).unwrap();
                assert!(actual[..count] == expected[..count], "{path:?} at {start}");
            }
        }
    }
}

/// A large file is copied past the cache and arrives byte for byte, whatever
/// its length: whole sectors go through the handle that takes nothing else,
/// and what is left of the last sector through the ordinary one.
#[test]
fn a_large_file_goes_past_the_cache_and_arrives_byte_for_byte() {
    let album = Album::new("whole");
    let lengths = [
        ("just large.bin", LARGE as usize),
        ("two buffers.bin", 131_072),
        ("two buffers and a byte.bin", 131_073),
        ("a byte short of a sector.bin", 135_167),
        ("whole sectors.bin", 135_168),
        ("several buffers.bin", 300_001),
        ("a megabyte.bin", 1_000_000),
    ];
    for (name, length) in lengths {
        album.file(name, length);
    }
    album.file("small.bin", LARGE as usize - 1);

    album.transfer("copy", bypassing());

    for (name, length) in lengths {
        let copied = fs::read(album.copy_of(name)).unwrap();
        assert_eq!(copied.len(), length, "{name}");
        assert!(
            copied == fs::read(album.source.join(name)).unwrap(),
            "{name} arrived changed"
        );
        assert!(
            album.went_past_the_cache(name),
            "{name} went through the cache"
        );
    }
    // A file below the size is copied as ever.
    assert_eq!(
        fs::read(album.copy_of("small.bin")).unwrap(),
        fs::read(album.source.join("small.bin")).unwrap()
    );
    assert!(!album.went_past_the_cache("small.bin"));
}

/// The setting is off unless the user turns it on: nothing goes past the
/// cache then.
#[test]
fn without_the_setting_nothing_goes_past_the_cache() {
    let album = Album::new("off");
    album.file("large.bin", 300_001);

    album.transfer(
        "copy",
        Policy {
            direct_io: false,
            ..bypassing()
        },
    );

    assert_eq!(
        fs::read(album.copy_of("large.bin")).unwrap(),
        fs::read(album.source.join("large.bin")).unwrap()
    );
    assert!(!album.went_past_the_cache("large.bin"));
}

/// Checksum mode hashes what it reads and what the drive holds afterwards.
/// A file that went past the cache is hashed and verified the same.
#[test]
fn a_file_that_went_past_the_cache_is_verified() {
    let album = Album::new("verified");
    album.file("large.bin", 300_001);

    album.transfer(
        "copy",
        Policy {
            check_mode: CheckMode::Checksum,
            ..bypassing()
        },
    );

    assert!(album.went_past_the_cache("large.bin"));
    assert_eq!(
        fs::read(album.copy_of("large.bin")).unwrap(),
        fs::read(album.source.join("large.bin")).unwrap()
    );
    // Read back under its partial name, as every verified copy is.
    let name = "large.bin";
    assert!(crate::transfer_staging::read_back_log()
        .iter()
        .any(|path| path.parent() == album.copy_of(name).parent()
            && path.to_string_lossy().contains(name)));
}

/// A drive that gives no handle past the cache (a share, a virtual drive)
/// gets the ordinary copy, and so does one that gives the handle and then
/// refuses the first write through it. In Checksum mode, so that a hash
/// begun on the way past the cache would show.
#[test]
fn a_drive_that_refuses_gets_the_ordinary_copy() {
    for (refuse, opened) in [
        (seam::refuse_under as fn(&Path), false),
        (seam::refuse_writes_under, true),
    ] {
        let album = Album::new("refused");
        refuse(&album.root);
        album.file("large.bin", 300_001);

        album.transfer(
            "copy",
            Policy {
                check_mode: CheckMode::Checksum,
                ..bypassing()
            },
        );

        assert_eq!(album.went_past_the_cache("large.bin"), opened);
        assert_eq!(
            fs::read(album.copy_of("large.bin")).unwrap(),
            fs::read(album.source.join("large.bin")).unwrap()
        );
    }
}

/// A move to another drive copies, and past the cache it ends as every
/// such move does: the file at the destination, whole, and nowhere else.
#[test]
fn a_move_past_the_cache_leaves_the_file_at_the_destination_only() {
    let album = Album::new("moved");
    // The tests have one drive: the destination counts as another, or the
    // move would be a rename.
    super::crash::declare_other_volume(&album.destination);
    album.file("large.bin", 300_001);
    let expected = fs::read(album.source.join("large.bin")).unwrap();

    album.transfer("move", bypassing());

    assert!(album.went_past_the_cache("large.bin"));
    assert_eq!(fs::read(album.copy_of("large.bin")).unwrap(), expected);
    assert!(!album.source.exists());
    // Nothing is left under a partial name.
    let left: Vec<_> = fs::read_dir(album.copy_of("large.bin").parent().unwrap())
        .unwrap()
        .map(|entry| entry.unwrap().file_name())
        .collect();
    assert_eq!(left, vec![std::ffi::OsString::from("large.bin")]);
}

/// A file written directly under its final name goes past the cache too: it
/// grows as it is written and is never longer than what was copied of it,
/// which is all recovery can go by.
#[test]
fn a_file_written_under_its_own_name_goes_past_the_cache_too() {
    let album = Album::new("inplace");
    album.file("large.bin", 300_001);

    album.transfer(
        "copy",
        Policy {
            inplace: true,
            ..bypassing()
        },
    );

    assert_eq!(
        fs::read(album.copy_of("large.bin")).unwrap(),
        fs::read(album.source.join("large.bin")).unwrap()
    );
    assert!(seam::written_log().contains(&album.copy_of("large.bin")));
}

/// A drive may take whole buffers past the cache and refuse the last,
/// shorter write (its sectors are larger than the buffers are counted in).
/// The bytes written so far are then in doubt, and the file is written again
/// from its first byte the ordinary way: tried past the cache again, every
/// try would end the same.
#[test]
fn a_write_refused_part_way_is_followed_by_the_ordinary_copy() {
    let album = Album::new("refused_part_way");
    seam::refuse_writes_after(&album.destination, 2);
    album.file("large.bin", 300_001);

    album.transfer(
        "copy",
        Policy {
            check_mode: CheckMode::Checksum,
            retry_sleep_ms: 10,
            ..bypassing()
        },
    );

    assert_eq!(
        fs::read(album.copy_of("large.bin")).unwrap(),
        fs::read(album.source.join("large.bin")).unwrap()
    );
}

/// A share may give less than was asked for although the file has not
/// ended. When such a read ends between two sectors, no further read past
/// the cache is possible; the try ends, and the next one goes on from what
/// was written, the ordinary way. The file is not taken for one that got
/// shorter, and arrives whole.
#[test]
fn a_read_that_ends_between_two_sectors_is_tried_again() {
    let album = Album::new("short_read");
    seam::cut_a_read_short_under(&album.source, 2, 5_000);
    album.file("large.bin", 300_001);

    album.transfer(
        "copy",
        Policy {
            check_mode: CheckMode::Checksum,
            ..bypassing()
        },
    );

    assert!(album.went_past_the_cache("large.bin"));
    assert_eq!(
        fs::read(album.copy_of("large.bin")).unwrap(),
        fs::read(album.source.join("large.bin")).unwrap()
    );
}

/// The file is read past the cache through a second handle, opened by its
/// path a moment after the first. A program that replaces the file in that
/// moment (an editor saving) must not get its bytes into the copy under the
/// length and times of the file that was there: the copy is of the file
/// that was opened first, whole.
#[cfg(unix)]
#[test]
fn a_source_replaced_before_it_is_read_past_the_cache_is_not_mixed_in() {
    let album = Album::new("replaced_source");
    album.file("large.bin", 300_001);
    let before = fs::read(album.source.join("large.bin")).unwrap();
    let other = album.root.join("other.bin");
    fs::write(&other, vec![0xEEu8; 400_000]).unwrap();
    test_faults::before_reading_past_the_cache(&album.source, move |source| {
        fs::rename(&other, source).unwrap();
    });

    album.transfer("copy", bypassing());

    let copied = fs::read(album.copy_of("large.bin")).unwrap();
    assert_eq!(copied.len(), before.len());
    assert!(copied == before, "bytes of the other file are in the copy");
}

/// Cancel reaches a copy past the cache in the middle of a file: the task
/// ends as cancelled, and neither the file nor a partial file is left.
#[test]
fn a_copy_past_the_cache_can_be_cancelled_in_the_middle_of_a_file() {
    use super::{transfer_with_policy_blocking, Request};
    use std::sync::atomic::AtomicBool;
    use std::sync::Arc;

    let album = Album::new("cancelled");
    album.file("large.bin", 1_000_000);
    let cancel = Arc::new(AtomicBool::new(false));
    {
        let cancel = cancel.clone();
        seam::after_writes_under(&album.destination, 3, move || {
            test_faults::cancel_worker(&cancel);
        });
    }
    let policy = bypassing();

    let error = transfer_with_policy_blocking(
        "copy",
        Request::Selection {
            sources: vec![album.source.to_string_lossy().into_owned()],
            conflict_action: "error".into(),
        },
        album.destination.to_string_lossy().into_owned(),
        super::generate_transfer_operation_id(),
        cancel,
        &|_| {},
        &|_| {},
        &move || policy.clone(),
    )
    .unwrap_err();

    assert_eq!(error.outcome.status, "cancelled");
    let left: Vec<_> = fs::read_dir(album.destination.join("album"))
        .map(|entries| entries.map(|entry| entry.unwrap().file_name()).collect())
        .unwrap_or_default();
    assert!(left.is_empty(), "left behind: {left:?}");
}

/// A read past the cache gives what the file has left, and over a network
/// it may give less than was asked without the file having ended. Whole
/// sectors are taken and the copy goes on; a read that ends between two
/// sectors before the file's length is reached means the source got
/// shorter.
#[test]
fn a_short_read_of_whole_sectors_goes_on_and_any_other_ends_the_copy() {
    use super::execute::piece_of;
    // (read, left of the file) -> the bytes that count
    assert_eq!(piece_of(65_536, 300_001), Some(65_536));
    assert_eq!(
        piece_of(37_857, 37_857),
        Some(37_857),
        "the end of the file"
    );
    assert_eq!(
        piece_of(8_192, 300_001),
        Some(8_192),
        "short, whole sectors"
    );
    assert_eq!(piece_of(8_192, 5_000), Some(5_000), "a file that grew");
    assert_eq!(piece_of(0, 300_001), None);
    assert_eq!(
        piece_of(5_000, 300_001),
        None,
        "it ended between two sectors"
    );
}
