//! Whole transfers between two folders of one file server: the server
//! copies the bytes itself, and this PC reads none of them.

use super::execute::test_faults;
use super::tuning::{CheckMode, Mode, Policy};
use std::collections::HashMap;
use std::fs::{self, File};
use std::io;
use std::path::PathBuf;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Mutex;
use sumafile_transfer::ops::{Counter, Op};
use sumafile_transfer::server_copy::{Chunk, Key, Server, CHUNK};

/// What a test says its server does with a request.
#[derive(Clone, Copy, PartialEq, Eq)]
enum Refuses {
    Nothing,
    /// It gives no key for a source: it does not copy at all.
    Keys,
    /// It refuses every request to copy.
    Copies,
    /// It refuses every request to copy with this Windows error code, as a
    /// real server's status reaches this PC (50: not supported, 1: a request
    /// it does not know).
    CopiesWith(i32),
    /// It takes one range a request, and says "invalid parameter" to more.
    MoreThanOneRange,
    SmallRanges,
    /// It takes this many requests, and then refuses.
    After(usize),
    /// It says it copied every range, and leaves the last one of each
    /// request unwritten.
    ToWriteTheLastRange,
    /// It says it copied every range, and writes none.
    ToWriteAnything,
    ShortFirstReply,
}

/// A server as the engine sees one: it copies ranges between two files it
/// is given, as the real one does on its own disks.
struct Nas {
    refuses: Refuses,
    sources: Mutex<HashMap<Key, File>>,
    keys: AtomicUsize,
    /// The number of ranges of every request, refused or taken.
    requests: Mutex<Vec<usize>>,
    taken: AtomicUsize,
    after_taken: Mutex<Option<AfterTaken>>,
}

/// What a test has a server do once it has taken so many requests.
type AfterTaken = (usize, Box<dyn Fn() + Send>);

impl Nas {
    /// A server for the life of the test run: the engine keeps it by
    /// reference.
    fn new(refuses: Refuses) -> &'static Self {
        Box::leak(Box::new(Self {
            refuses,
            sources: Mutex::new(HashMap::new()),
            keys: AtomicUsize::new(0),
            requests: Mutex::new(Vec::new()),
            taken: AtomicUsize::new(0),
            after_taken: Mutex::new(None),
        }))
    }

    fn requests(&self) -> Vec<usize> {
        self.requests.lock().unwrap().clone()
    }

    fn taken(&self) -> usize {
        self.taken.load(Ordering::Relaxed)
    }

    /// `then` is run once, when the server has taken `requests` requests.
    fn after(&self, requests: usize, then: impl Fn() + Send + 'static) {
        *self.after_taken.lock().unwrap() = Some((requests, Box::new(then)));
    }
}

#[cfg(unix)]
fn read_at(file: &File, buffer: &mut [u8], offset: u64) -> io::Result<()> {
    std::os::unix::fs::FileExt::read_exact_at(file, buffer, offset)
}

#[cfg(unix)]
fn write_at(file: &File, buffer: &[u8], offset: u64) -> io::Result<()> {
    std::os::unix::fs::FileExt::write_all_at(file, buffer, offset)
}

#[cfg(windows)]
fn read_at(file: &File, buffer: &mut [u8], offset: u64) -> io::Result<()> {
    let mut done = 0;
    while done < buffer.len() {
        let read = std::os::windows::fs::FileExt::seek_read(
            file,
            &mut buffer[done..],
            offset + done as u64,
        )?;
        if read == 0 {
            return Err(io::ErrorKind::UnexpectedEof.into());
        }
        done += read;
    }
    Ok(())
}

#[cfg(windows)]
fn write_at(file: &File, buffer: &[u8], offset: u64) -> io::Result<()> {
    let mut done = 0;
    while done < buffer.len() {
        done +=
            std::os::windows::fs::FileExt::seek_write(file, &buffer[done..], offset + done as u64)?;
    }
    Ok(())
}

impl Server for Nas {
    fn key(&self, source: &File) -> io::Result<Key> {
        if self.refuses == Refuses::Keys {
            return Err(io::ErrorKind::Unsupported.into());
        }
        let number = self.keys.fetch_add(1, Ordering::Relaxed) as u64 + 1;
        let mut key = [0u8; 24];
        key[..8].copy_from_slice(&number.to_le_bytes());
        self.sources
            .lock()
            .unwrap()
            .insert(key, source.try_clone()?);
        Ok(key)
    }

    fn copy(&self, destination: &File, key: &Key, chunks: &[Chunk]) -> io::Result<u64> {
        self.requests.lock().unwrap().push(chunks.len());
        match self.refuses {
            Refuses::Copies => return Err(io::ErrorKind::Unsupported.into()),
            Refuses::CopiesWith(code) => return Err(io::Error::from_raw_os_error(code)),
            Refuses::MoreThanOneRange if chunks.len() > 1 => {
                return Err(io::ErrorKind::InvalidInput.into())
            }
            Refuses::SmallRanges if chunks.len() > 1 || chunks[0].length > 128 * 1024 => {
                return Err(io::ErrorKind::InvalidInput.into())
            }
            Refuses::After(requests) if self.taken() >= requests => {
                return Err(io::ErrorKind::ConnectionReset.into())
            }
            _ => {}
        }
        let mut sources = self.sources.lock().unwrap();
        let source = sources.get(key).ok_or(io::ErrorKind::NotFound)?;
        let mut written = 0u64;
        for (index, chunk) in chunks.iter().enumerate() {
            assert!(
                u64::from(chunk.length) <= CHUNK,
                "a range longer than a server takes"
            );
            written += u64::from(chunk.length);
            if self.refuses == Refuses::ToWriteAnything
                || (self.refuses == Refuses::ToWriteTheLastRange && index + 1 == chunks.len())
            {
                continue;
            }
            let mut bytes = vec![0u8; chunk.length as usize];
            read_at(source, &mut bytes, chunk.offset)?;
            write_at(destination, &bytes, chunk.offset)?;
        }
        // A real server holds nothing of its client's: a key is good for as
        // long as the client has the source open. This one has a handle of
        // its own, and lets go of it with the file's last range, or Windows
        // would not let a move take the source away.
        let ends = source.metadata()?.len();
        if chunks
            .last()
            .is_some_and(|last| last.offset + u64::from(last.length) >= ends)
        {
            sources.remove(key);
        }
        drop(sources);
        let taken = self.taken.fetch_add(1, Ordering::Relaxed) + 1;
        let due = {
            let mut after = self.after_taken.lock().unwrap();
            match after.as_ref() {
                Some((requests, _)) if *requests == taken => after.take(),
                _ => None,
            }
        };
        if let Some((_, then)) = due {
            then();
        }
        Ok(if self.refuses == Refuses::ShortFirstReply {
            written / 2
        } else {
            written
        })
    }
}

/// Two folders of one server: a tree to copy, and where it goes.
struct Shares {
    root: PathBuf,
    source: PathBuf,
    destination: PathBuf,
    nas: &'static Nas,
}

impl Shares {
    fn on(name: &str, refuses: Refuses) -> Self {
        let root = std::env::temp_dir().join(format!(
            "sumafile_on_server_{name}_{}",
            super::generate_transfer_operation_id()
        ));
        let (source, destination) = (root.join("films"), root.join("backup"));
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(&destination).unwrap();
        let nas = Nas::new(refuses);
        test_faults::server_under(&root, nas);
        Self {
            root,
            source,
            destination,
            nas,
        }
    }

    fn file(&self, name: &str, length: usize) {
        let bytes: Vec<u8> = (0..length).map(|at| (at * 37 % 253) as u8).collect();
        fs::write(self.source.join(name), bytes).unwrap();
    }

    fn copy(&self, policy: Policy) {
        super::bench::transfer(
            "copy",
            vec![self.source.clone()],
            &self.destination,
            "error",
            policy,
        )
        .unwrap_or_else(|error| panic!("copy: {}", error.message));
    }

    fn arrived(&self, name: &str) -> bool {
        fs::read(self.destination.join("films").join(name)).unwrap()
            == fs::read(self.source.join(name)).unwrap()
    }
}

impl Drop for Shares {
    fn drop(&mut self) {
        // The handles of files the server did not finish.
        self.nas.sources.lock().unwrap().clear();
        let _ = fs::remove_dir_all(&self.root);
    }
}

fn one_at_a_time() -> Policy {
    Policy {
        mode: Mode::Manual,
        manual_concurrency: 1,
        ..Policy::default()
    }
}

const MIB: usize = 1024 * 1024;

/// Between two folders of one server, the server copies a file's bytes:
/// this PC asks for them range by range, sixteen megabytes a request, and
/// reads none of them itself. A small file is not worth the asking.
#[test]
fn a_file_on_one_server_is_copied_by_the_server() {
    let shares = Shares::on("copied", Refuses::Nothing);
    let files = [
        ("as small as it gets.bin", 64 * 1024),
        ("a megabyte and a bit.bin", MIB + 5),
        ("two requests.bin", 20 * MIB + 7),
    ];
    for (name, length) in files {
        shares.file(name, length);
    }
    shares.file("small.bin", 64 * 1024 - 1);
    let reads = Counter::under(&shares.source);

    shares.copy(one_at_a_time());

    for (name, _) in files {
        assert!(shares.arrived(name), "{name}");
    }
    assert!(shares.arrived("small.bin"));
    // One request for each of the first two, two for the third; the small
    // file was read here, in one read.
    let mut requests = shares.nas.requests();
    requests.sort_unstable();
    assert_eq!(requests, vec![1, 2, 5, 16]);
    assert_eq!(
        reads.counts().get(Op::Read),
        1,
        "this PC read files the server was to copy"
    );
}

/// A server that does not copy for its clients gets the ordinary copy. It
/// is asked once in a task, not once for every file.
#[test]
fn a_server_that_refuses_is_asked_once_and_the_files_are_copied_here() {
    for refuses in [
        Refuses::Keys,
        Refuses::Copies,
        Refuses::CopiesWith(50),
        Refuses::CopiesWith(1),
    ] {
        let shares = Shares::on("refused", refuses);
        for name in ["a.bin", "b.bin", "c.bin"] {
            shares.file(name, MIB + 3);
        }

        shares.copy(one_at_a_time());

        for name in ["a.bin", "b.bin", "c.bin"] {
            assert!(shares.arrived(name), "{name}");
        }
        assert_eq!(shares.nas.taken(), 0);
        assert_eq!(
            shares.nas.keys.load(Ordering::Relaxed),
            usize::from(refuses != Refuses::Keys)
        );
        assert!(
            shares.nas.requests().len() <= 2,
            "{:?}",
            shares.nas.requests()
        );
    }
}

/// A file kept to be continued, on a pair of shares whose server refuses to
/// copy for its clients with the codes a real server's status becomes: this
/// PC goes on from the checkpoint. The kept bytes used to be deleted and the
/// file written again from its first byte.
#[test]
fn a_kept_file_is_continued_from_its_checkpoint_when_the_server_refuses() {
    use super::kept::{assert_same, bytes_of, written, Copying};
    const MIB: u64 = 1024 * 1024;
    for code in [50, 1] {
        let copying = Copying::new(&format!("server_refused_{code}"));
        let name = format!("kept-refused-{code}.bin");
        let source = copying.stop_at(&name, 4 * MIB, 5 * MIB / 2);
        let nas = Nas::new(Refuses::CopiesWith(code));
        test_faults::server_under(&copying.root, nas);

        let (outcome, updates) = copying.retry(&[&source], Copying::policy());

        outcome.unwrap_or_else(|e| panic!("{code}: {}", e.message));
        assert_same(copying.there(&name), &bytes_of(4 * MIB));
        assert_eq!(
            written(&updates),
            3 * MIB / 2,
            "{code}: only the rest was written"
        );
        assert_eq!(nas.requests().len(), 1, "{code}: {:?}", nas.requests());
        assert_eq!(nas.taken(), 0);
        assert!(copying.left().is_empty(), "{code}: {:?}", copying.left());
    }
}

#[test]
fn failing_to_restage_does_not_unlink_a_reused_server_staging_name() {
    use super::kept::Copying;
    use sumafile_transfer::staging::staging_path_for;

    let copying = Copying::new("lost-server-lease");
    let source = copying.source("offload.bin", MIB as u64 / 2);
    let target = copying.there("offload.bin");
    let operation = super::generate_transfer_operation_id();
    let old = staging_path_for(&target, &operation).unwrap();
    let client = staging_path_for(&target, &format!("{operation}-client")).unwrap();
    let server = Nas::new(Refuses::After(0));
    test_faults::server_under(&copying.root, server);
    let (former, blocked) = (old.clone(), client.clone());
    test_faults::before_restaging(&copying.root, move |attempt| {
        if attempt == 1 {
            fs::write(&blocked, b"already in use").unwrap();
        } else if attempt == 2 {
            assert!(!former.exists());
            fs::write(&former, b"a different file").unwrap();
        }
    });
    let (outcome, _) = copying.pass_called(
        &operation,
        "copy",
        super::Request::Selection {
            sources: vec![source.to_string_lossy().into_owned()],
            conflict_action: "error".into(),
        },
        Policy {
            low_level_retries: 3,
            high_level_retries: 1,
            retry_sleep_ms: 10,
            ..one_at_a_time()
        },
    );
    server.sources.lock().unwrap().clear();
    assert!(outcome.is_err());
    assert_eq!(fs::read(old).unwrap(), b"a different file");
    assert_eq!(fs::read(client).unwrap(), b"already in use");
    assert!(!target.exists());
}

/// A server that took a request and then failed may still write: the
/// partial file it was given is deleted before this PC copies the file
/// itself under a new name. While that partial cannot be deleted, the file
/// is tried again like any other failure. It used to fail at once, for good.
#[cfg(unix)]
#[test]
fn a_partial_the_server_was_given_that_cannot_be_deleted_at_once_is_tried_again() {
    use std::sync::Arc;
    let shares = Shares::on("restage", Refuses::After(1));
    shares.file("large.bin", 40 * 1024 * 1024 + 11);
    let films = shares.destination.join("films");
    let stuck: Arc<Mutex<Option<PathBuf>>> = Arc::new(Mutex::new(None));
    {
        let (films, root, stuck) = (films.clone(), shares.root.clone(), stuck.clone());
        shares.nas.after(1, move || {
            let partial = fs::read_dir(&films)
                .unwrap()
                .map(|entry| entry.unwrap().path())
                .find(|path| path.to_string_lossy().ends_with(".sumafile-partial"))
                .expect("the partial the server writes");
            // The partial cannot be deleted for a while: a folder with
            // something in it has its name.
            fs::rename(&partial, root.join("aside.bin")).unwrap();
            fs::create_dir(&partial).unwrap();
            fs::write(partial.join("held.txt"), b"held").unwrap();
            *stuck.lock().unwrap() = Some(partial);
        });
    }
    let tries = Arc::new(AtomicUsize::new(0));
    {
        let (stuck, tries) = (stuck.clone(), tries.clone());
        test_faults::before_restaging(&shares.root, move |attempt| {
            tries.store(attempt as usize, Ordering::Relaxed);
            if attempt == 2 {
                if let Some(partial) = stuck.lock().unwrap().take() {
                    fs::remove_dir_all(partial).unwrap();
                }
            }
        });
    }

    shares.copy(Policy {
        low_level_retries: 3,
        high_level_retries: 1,
        retry_sleep_ms: 10,
        ..one_at_a_time()
    });

    assert!(shares.arrived("large.bin"));
    assert!(
        tries.load(Ordering::Relaxed) >= 2,
        "the switch was tried again"
    );
    let left: Vec<String> = fs::read_dir(&films)
        .unwrap()
        .map(|entry| entry.unwrap().file_name().to_string_lossy().into_owned())
        .filter(|name| name.contains(".sumafile-"))
        .collect();
    assert!(left.is_empty(), "{left:?}");
    assert_eq!(
        shares.nas.requests().len(),
        2,
        "{:?}",
        shares.nas.requests()
    );
}

/// A server may take fewer ranges in a request than the usual sixteen, and
/// says "invalid parameter" to more. One range is within any limit: the
/// request is asked again that way, and so are those of the task's other
/// files, without being refused first.
#[test]
fn a_server_with_a_lower_limit_is_asked_for_one_range_at_a_time() {
    let shares = Shares::on("one_range", Refuses::MoreThanOneRange);
    shares.file("a.bin", 3 * MIB + 9);
    shares.file("b.bin", 2 * MIB);
    let reads = Counter::under(&shares.source);

    shares.copy(one_at_a_time());

    assert!(shares.arrived("a.bin") && shares.arrived("b.bin"));
    assert_eq!(reads.counts().get(Op::Read), 0, "the server copied both");
    let requests = shares.nas.requests();
    assert_eq!(
        requests.iter().filter(|ranges| **ranges > 1).count(),
        1,
        "refused once, for the task: {requests:?}"
    );
    assert_eq!(
        requests.iter().filter(|ranges| **ranges == 1).count(),
        4 + 2
    );
}

/// A server that stops in the middle of a file (the connection dropped, it
/// changed its mind) leaves a file this PC has written none of, and whose
/// length this PC may not know yet. Nothing is written after the server's
/// ranges: the file is written again from its first byte, through this PC,
/// and the task asks no server again.
#[test]
fn a_file_its_server_stopped_copying_is_written_again_from_its_first_byte() {
    let fast_retry = Policy {
        retry_sleep_ms: 10,
        ..one_at_a_time()
    };
    // Enumeration can deliver either file first. Both must exceed one 16 MiB
    // request, or the first request could finish a file before the disconnect.
    let files = [("large.bin", 40 * MIB + 11), ("next.bin", 16 * MIB + 1)];
    // What it takes to read both files here, from their first bytes.
    let whole = {
        let never = Shares::on("part_way_never", Refuses::Keys);
        for (name, length) in files {
            never.file(name, length);
        }
        let reads = Counter::under(&never.source);
        never.copy(fast_retry.clone());
        reads.counts().get(Op::Read)
    };
    let shares = Shares::on("part_way", Refuses::After(1));
    for (name, length) in files {
        shares.file(name, length);
    }
    let reads = Counter::under(&shares.source);

    shares.copy(fast_retry);

    assert!(shares.arrived("large.bin") && shares.arrived("next.bin"));
    assert_eq!(shares.nas.taken(), 1);
    assert!(
        shares.nas.requests().len() == 2,
        "asked again after it stopped: {:?}",
        shares.nas.requests()
    );
    assert_eq!(
        reads.counts().get(Op::Read),
        whole,
        "the file was finished after the server's ranges, not written again"
    );
}

/// A server's word is checked where it costs one question: after it said
/// it copied the whole file, the file must have the source's length. A
/// server that left the end unwritten, or wrote nothing at all, is not
/// believed; the file is written again from its first byte, through this
/// PC, and arrives whole.
#[test]
fn a_server_that_reports_a_copy_it_did_not_make_is_not_believed() {
    for (name, refuses) in [
        ("lied_about_the_end", Refuses::ToWriteTheLastRange),
        ("lied_about_all", Refuses::ToWriteAnything),
        ("short_first_reply", Refuses::ShortFirstReply),
    ] {
        let shares = Shares::on(name, refuses);
        shares.file("film.bin", 3 * MIB + 9);
        shares.file("next.bin", 2 * MIB);
        let fast_retry = Policy {
            low_level_retries: 1,
            retry_sleep_ms: 10,
            ..one_at_a_time()
        };

        shares.copy(fast_retry);

        assert!(
            shares.arrived("film.bin"),
            "{name}: a file that is not the source was taken for it"
        );
        assert!(shares.arrived("next.bin"), "{name}");
        assert_eq!(shares.nas.requests().len(), 1, "{name}: it was asked again");
    }
}

/// Checksum mode promises that this PC hashed the bytes it read and the
/// bytes the drive holds, so the server is not asked. Neither is it with
/// the setting off.
#[test]
fn checksum_mode_and_the_switch_keep_the_copy_on_this_pc() {
    for (name, policy) in [
        (
            "verified",
            Policy {
                check_mode: CheckMode::Checksum,
                ..one_at_a_time()
            },
        ),
        (
            "switched_off",
            Policy {
                server_side_copy: false,
                ..one_at_a_time()
            },
        ),
    ] {
        let shares = Shares::on(name, Refuses::Nothing);
        shares.file("a.bin", 2 * MIB + 1);

        shares.copy(policy);

        assert!(shares.arrived("a.bin"), "{name}");
        assert!(
            shares.nas.requests().is_empty(),
            "{name}: the server was asked"
        );
        assert_eq!(shares.nas.keys.load(Ordering::Relaxed), 0, "{name}");
    }
}

/// Cancel reaches a copy the server makes, between two requests: the task
/// ends as cancelled, and neither the file nor a partial file is left.
#[test]
fn a_copy_on_the_server_can_be_cancelled_between_two_requests() {
    use super::{transfer_with_policy_blocking, Request};
    use std::sync::atomic::AtomicBool;
    use std::sync::Arc;

    let shares = Shares::on("cancelled", Refuses::Nothing);
    shares.file("large.bin", 60 * MIB);
    let cancel = Arc::new(AtomicBool::new(false));
    {
        let cancel = cancel.clone();
        shares.nas.after(2, move || {
            cancel.store(true, Ordering::Relaxed);
            // A request to a real server takes far longer than the task
            // takes to hear of Cancel; this one is over in a moment.
            std::thread::sleep(std::time::Duration::from_millis(400));
        });
    }
    let policy = one_at_a_time();

    let error = transfer_with_policy_blocking(
        "copy",
        Request::Selection {
            sources: vec![shares.source.to_string_lossy().into_owned()],
            conflict_action: "error".into(),
        },
        shares.destination.to_string_lossy().into_owned(),
        super::generate_transfer_operation_id(),
        cancel,
        &|_| {},
        &|_| {},
        &move || policy.clone(),
    )
    .unwrap_err();

    assert_eq!(error.outcome.status, "cancelled");
    assert_eq!(shares.nas.taken(), 2, "it went on after Cancel");
    let left: Vec<_> = fs::read_dir(shares.destination.join("films"))
        .map(|entries| entries.map(|entry| entry.unwrap().file_name()).collect())
        .unwrap_or_default();
    assert!(left.is_empty(), "left behind: {left:?}");
}

/// A move between two folders of one server copies on the server too, and
/// then takes the source away as every move does.
#[test]
fn a_move_between_two_shares_is_copied_by_the_server() {
    let shares = Shares::on("moved", Refuses::Nothing);
    // The tests have one drive: the destination counts as another, or the
    // move would be a rename.
    super::crash::declare_other_volume(&shares.destination);
    shares.file("film.bin", 3 * MIB + 1);
    let expected = fs::read(shares.source.join("film.bin")).unwrap();

    super::bench::transfer(
        "move",
        vec![shares.source.clone()],
        &shares.destination,
        "error",
        one_at_a_time(),
    )
    .unwrap_or_else(|error| panic!("move: {}", error.message));

    assert_eq!(
        fs::read(shares.destination.join("films").join("film.bin")).unwrap(),
        expected
    );
    assert!(!shares.source.exists());
    assert_eq!(shares.nas.taken(), 1);
}

/// On a real share, a file copied between two of its folders is copied by
/// Windows' own file server: the engine finds that both ends are on one
/// server, asks it, and reads none of the file here. Run where
/// `SUMAFILE_SMB_SHARE` names a share (CI makes one of a folder of the
/// runner).
#[cfg(windows)]
#[test]
fn on_a_real_share_the_server_copies_the_file() {
    use sumafile_transfer::server_copy::seam;
    let Some(share) = seam::share() else {
        return;
    };
    let root = share.join(format!(
        "on-server-{}",
        super::generate_transfer_operation_id()
    ));
    let (source, destination) = (root.join("films"), root.join("backup"));
    fs::create_dir_all(&source).unwrap();
    fs::create_dir_all(&destination).unwrap();
    let files = [("a film.bin", 20 * MIB + 7), ("a photo.bin", 300_001)];
    for (name, length) in files {
        let bytes: Vec<u8> = (0..length).map(|at| (at * 37 % 253) as u8).collect();
        fs::write(source.join(name), bytes).unwrap();
    }
    let reads = Counter::under(&source);
    let before = seam::bytes_copied_by_servers();

    super::bench::transfer(
        "copy",
        vec![source.clone()],
        &destination,
        "error",
        one_at_a_time(),
    )
    .unwrap_or_else(|error| panic!("copy on the share: {}", error.message));

    for (name, _) in files {
        assert!(
            fs::read(destination.join("films").join(name)).unwrap()
                == fs::read(source.join(name)).unwrap(),
            "{name} arrived changed"
        );
    }
    assert_eq!(
        seam::bytes_copied_by_servers() - before,
        (20 * MIB + 7 + 300_001) as u64,
        "the server did not copy both files"
    );
    assert_eq!(reads.counts().get(Op::Read), 0, "this PC read the files");
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn a_server_with_a_sub_megabyte_limit_keeps_offloading() {
    let shares = Shares::on("small_ranges", Refuses::SmallRanges);
    shares.file("first.bin", 2 * MIB + 7);
    shares.file("second.bin", MIB);
    shares.copy(one_at_a_time());
    assert!(shares.arrived("first.bin") && shares.arrived("second.bin"));
    assert!(shares.nas.taken() >= 24);
}
