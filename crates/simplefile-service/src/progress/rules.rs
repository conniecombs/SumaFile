//! Whole transfers, for conflicts answered with a rule: replace a file when
//! the incoming one is newer, or when the two differ.

use super::tuning::{CheckMode, Mode, Policy};
use super::{transfer_with_policy_blocking, Request, TransferItem};
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::AtomicBool;
use std::sync::Arc;
use std::time::{Duration, SystemTime};

fn unique_root(name: &str) -> PathBuf {
    let root = std::env::temp_dir().join(format!(
        "sumafile_rules_{name}_{}",
        super::generate_transfer_operation_id()
    ));
    fs::create_dir_all(&root).unwrap();
    root
}

fn one_at_a_time() -> Policy {
    Policy {
        mode: Mode::Manual,
        manual_concurrency: 1,
        ..Policy::default()
    }
}

/// A day in the past, `seconds` after noon.
fn at(seconds: u64) -> SystemTime {
    SystemTime::UNIX_EPOCH + Duration::from_secs(1_750_000_000 + seconds)
}

fn write(path: &Path, contents: &str, modified: SystemTime) {
    fs::create_dir_all(path.parent().unwrap()).unwrap();
    fs::write(path, contents).unwrap();
    fs::File::options()
        .write(true)
        .open(path)
        .unwrap()
        .set_modified(modified)
        .unwrap();
}

fn read(path: &Path) -> String {
    fs::read_to_string(path).unwrap()
}

/// An album on its way into a folder that has an album of that name.
struct Merge {
    root: PathBuf,
    source: PathBuf,
    destination: PathBuf,
}

impl Merge {
    fn new(name: &str) -> Self {
        let root = unique_root(name);
        let (source, destination) = (root.join("album"), root.join("out"));
        fs::create_dir_all(&source).unwrap();
        fs::create_dir_all(destination.join("album")).unwrap();
        Self {
            root,
            source,
            destination,
        }
    }

    /// A file of the album as it comes in, and the one of its name that is
    /// there.
    fn both(&self, name: &str, incoming: (&str, SystemTime), existing: (&str, SystemTime)) {
        write(&self.source.join(name), incoming.0, incoming.1);
        write(&self.there(name), existing.0, existing.1);
    }

    fn there(&self, name: &str) -> PathBuf {
        self.destination.join("album").join(name)
    }

    fn transfer(&self, operation: &'static str, rule: &str, policy: Policy) {
        super::bench::transfer(
            operation,
            vec![self.source.clone()],
            &self.destination,
            rule,
            policy,
        )
        .unwrap_or_else(|error| panic!("{rule}: {}", error.message));
    }
}

impl Drop for Merge {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.root);
    }
}

/// "Replace if the copied file is newer": an existing file is replaced when
/// the incoming one was changed more than two seconds after it, and is
/// otherwise left as it is. A file that is not there yet is copied.
#[test]
fn replace_older_replaces_what_is_older_and_leaves_the_rest() {
    let merge = Merge::new("older");
    merge.both("newer.txt", ("incoming", at(100)), ("existing", at(10)));
    merge.both("older.txt", ("incoming", at(10)), ("existing", at(100)));
    merge.both("same.txt", ("incoming", at(50)), ("existing", at(50)));
    // FAT keeps times in steps of two seconds: such a difference is none.
    merge.both("a moment.txt", ("incoming", at(52)), ("existing", at(50)));
    merge.both("just newer.txt", ("incoming", at(53)), ("existing", at(50)));
    write(&merge.source.join("new.txt"), "incoming", at(1));
    write(
        &merge.source.join("disc 2").join("deep.txt"),
        "incoming",
        at(100),
    );
    write(&merge.there("disc 2").join("deep.txt"), "existing", at(10));

    merge.transfer("copy", "replace-older", one_at_a_time());

    assert_eq!(read(&merge.there("newer.txt")), "incoming");
    assert_eq!(read(&merge.there("just newer.txt")), "incoming");
    assert_eq!(read(&merge.there("older.txt")), "existing");
    assert_eq!(read(&merge.there("same.txt")), "existing");
    assert_eq!(read(&merge.there("a moment.txt")), "existing");
    assert_eq!(read(&merge.there("new.txt")), "incoming");
    assert_eq!(read(&merge.there("disc 2").join("deep.txt")), "incoming");
    // A copy changes no source.
    assert_eq!(read(&merge.source.join("older.txt")), "incoming");
}

/// "Replace if the files are different": two files that count as the same
/// by the check mode are left alone, and any other existing file is
/// replaced, whichever of the two is newer.
#[test]
fn replace_different_leaves_what_counts_as_the_same() {
    let merge = Merge::new("different");
    merge.both("same.txt", ("12345", at(50)), ("abcde", at(50)));
    merge.both("other time.txt", ("12345", at(10)), ("abcde", at(90)));
    merge.both("other size.txt", ("123456789", at(50)), ("abcde", at(50)));
    // A stick keeps times in steps of two seconds (FAT) or ten milliseconds
    // (exFAT): the copy made last time is "the same" although its time is
    // not the source's to the nanosecond.
    merge.both("a moment.txt", ("12345", at(51)), ("abcde", at(50)));
    merge.both("a moment earlier.txt", ("12345", at(50)), ("abcde", at(52)));
    write(
        &merge.source.join("half a second.txt"),
        "12345",
        at(50) + Duration::from_millis(500),
    );
    write(&merge.there("half a second.txt"), "abcde", at(50));
    merge.both("moments later.txt", ("12345", at(53)), ("abcde", at(50)));

    merge.transfer("copy", "replace-different", one_at_a_time());

    // Size and time agree: the default mode looks no further.
    assert_eq!(read(&merge.there("same.txt")), "abcde");
    assert_eq!(read(&merge.there("other time.txt")), "12345");
    assert_eq!(read(&merge.there("other size.txt")), "123456789");
    for same in ["a moment.txt", "a moment earlier.txt", "half a second.txt"] {
        assert_eq!(read(&merge.there(same)), "abcde", "{same} was replaced");
    }
    assert_eq!(read(&merge.there("moments later.txt")), "12345");

    // In Checksum mode it is the bytes that count.
    let merge = Merge::new("different_bytes");
    merge.both("same bytes.txt", ("12345", at(10)), ("12345", at(90)));
    merge.both("other bytes.txt", ("12345", at(50)), ("abcde", at(50)));
    let checksum = Policy {
        check_mode: CheckMode::Checksum,
        ..one_at_a_time()
    };
    let untouched = fs::metadata(merge.there("same bytes.txt"))
        .unwrap()
        .modified()
        .unwrap();

    merge.transfer("copy", "replace-different", checksum);

    assert_eq!(
        fs::metadata(merge.there("same bytes.txt"))
            .unwrap()
            .modified()
            .unwrap(),
        untouched,
        "a file with the same bytes was written again"
    );
    assert_eq!(read(&merge.there("other bytes.txt")), "12345");
}

/// A move under a rule moves what the rule replaces, and leaves at the
/// source what it leaves at the destination: nothing is lost by a file that
/// was not taken.
#[test]
fn a_move_keeps_the_source_of_a_file_its_rule_did_not_take() {
    let merge = Merge::new("moved");
    merge.both("newer.txt", ("incoming", at(100)), ("existing", at(10)));
    merge.both("older.txt", ("incoming", at(10)), ("existing", at(100)));

    merge.transfer("move", "replace-older", one_at_a_time());

    assert_eq!(read(&merge.there("newer.txt")), "incoming");
    assert!(!merge.source.join("newer.txt").exists());
    assert_eq!(read(&merge.there("older.txt")), "existing");
    assert_eq!(read(&merge.source.join("older.txt")), "incoming");
}

/// A selected file, and a single item of a retry, are settled by the rule
/// like a file inside a folder.
#[test]
fn a_selected_file_and_a_retried_item_follow_the_rule() {
    let root = unique_root("items");
    let (source, destination) = (root.join("src"), root.join("out"));
    for (name, incoming, existing) in [("newer.txt", 100, 10), ("older.txt", 10, 100)] {
        write(&source.join(name), "incoming", at(incoming));
        write(&destination.join(name), "existing", at(existing));
    }

    super::bench::transfer(
        "copy",
        vec![source.join("newer.txt"), source.join("older.txt")],
        &destination,
        "replace-older",
        one_at_a_time(),
    )
    .unwrap();

    assert_eq!(read(&destination.join("newer.txt")), "incoming");
    assert_eq!(read(&destination.join("older.txt")), "existing");

    // The same two files the other way round, as a retry sends them.
    write(&source.join("newer.txt"), "second", at(5));
    write(&source.join("older.txt"), "second", at(500));
    let item = |name: &str| TransferItem {
        allow_stream_loss: false,
        source: source.join(name).to_string_lossy().into_owned(),
        destination: destination.join(name).to_string_lossy().into_owned(),
        action: "replace-older".into(),
    };
    transfer_with_policy_blocking(
        "copy",
        Request::Items(vec![item("newer.txt"), item("older.txt")]),
        destination.to_string_lossy().into_owned(),
        super::generate_transfer_operation_id(),
        Arc::new(AtomicBool::new(false)),
        &|_| {},
        &|_| {},
        &one_at_a_time,
    )
    .unwrap();

    assert_eq!(read(&destination.join("newer.txt")), "incoming");
    assert_eq!(read(&destination.join("older.txt")), "second");
    fs::remove_dir_all(root).unwrap();
}

/// A rule replaces a file with a file. A folder that has the file's name is
/// reported, as Replace reports it, and nothing is removed to make room.
#[test]
fn a_rule_never_puts_a_file_in_place_of_a_folder() {
    let merge = Merge::new("folder_in_the_way");
    write(&merge.source.join("notes"), "incoming", at(100));
    fs::create_dir_all(merge.there("notes")).unwrap();
    write(&merge.there("notes").join("kept.txt"), "existing", at(10));

    let error = super::bench::transfer(
        "copy",
        vec![merge.source.clone()],
        &merge.destination,
        "replace-older",
        one_at_a_time(),
    )
    .unwrap_err();

    assert!(
        error
            .outcome
            .failed
            .iter()
            .any(|failure| failure.kind == "conflict"),
        "{:?}",
        error.outcome.failed
    );
    assert_eq!(read(&merge.there("notes").join("kept.txt")), "existing");
}

#[test]
fn the_rules_are_read_under_their_names() {
    use super::ConflictAction;
    for (name, action) in [
        ("replace-older", ConflictAction::ReplaceOlder),
        ("replace_older", ConflictAction::ReplaceOlder),
        ("Replace-Older", ConflictAction::ReplaceOlder),
        ("replace-different", ConflictAction::ReplaceDifferent),
        ("replace_different", ConflictAction::ReplaceDifferent),
        ("replace", ConflictAction::Replace),
        ("replace-newer", ConflictAction::Error),
    ] {
        assert_eq!(ConflictAction::parse(name), action, "{name}");
    }
    for action in [
        ConflictAction::Replace,
        ConflictAction::ReplaceOlder,
        ConflictAction::ReplaceDifferent,
    ] {
        assert!(action.may_replace(), "{action:?}");
    }
    for action in [
        ConflictAction::Error,
        ConflictAction::CreateOnly,
        ConflictAction::Skip,
        ConflictAction::KeepBoth,
    ] {
        assert!(!action.may_replace(), "{action:?}");
    }
}

/// A rule protects files that are newer, or the same. When the file at the
/// destination cannot be looked at, the rule cannot say that it is neither:
/// the file fails with the reason, and nothing is replaced. With nothing at
/// the destination there is nothing to protect, and the file is copied.
#[test]
fn a_rule_that_cannot_look_at_the_destination_replaces_nothing() {
    use super::ConflictAction;
    let root = unique_root("cannot_look");
    let source = root.join("incoming.txt");
    write(&source, "incoming", at(100));
    // A name no drive takes: asking for it fails, and not with "not found".
    // (A path through a file would do on Linux; Windows calls that "not
    // found".)
    let no_such_name = root.join("exist\0ing.txt");
    let nothing_there = root.join("out").join("incoming.txt");
    let mode = CheckMode::SizeAndModTime;

    for rule in [
        ConflictAction::ReplaceOlder,
        ConflictAction::ReplaceDifferent,
    ] {
        let unknown = rule.for_file(&source, &no_such_name, mode);
        assert!(
            unknown.is_err(),
            "{rule:?} decided without seeing the file: {unknown:?}"
        );
        assert_eq!(
            rule.for_file(&source, &nothing_there, mode).unwrap(),
            ConflictAction::Replace,
            "{rule:?}"
        );
    }
    // Any other action is itself, and looks at nothing.
    assert_eq!(
        ConflictAction::Skip
            .for_file(&source, &no_such_name, mode)
            .unwrap(),
        ConflictAction::Skip
    );
    fs::remove_dir_all(root).unwrap();
}
