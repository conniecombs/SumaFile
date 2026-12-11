//! Recovery at start, and the large files that were kept to be continued
//! ([`crate::resume`]): they are left where they are, the transfer they
//! belong to is offered for them, and its list stays for as long as one of
//! them is there.

use super::*;
use crate::journal::{discard_kept, KeptFile, StagingLease};
use crate::resume::{modified_nanos, Header, KEEP_FOR};

/// A file `name` that the pass `pass` was copying from `root/src` into
/// `root/out` when it stopped, with `bytes` of it on the drive.
fn kept_file(root: &Path, name: &str, pass: &str, bytes: usize) -> KeptFile {
    let source = root.join("src").join(name);
    fs::create_dir_all(root.join("src")).unwrap();
    fs::create_dir_all(root.join("out")).unwrap();
    fs::write(&source, vec![7u8; 2 * bytes]).unwrap();
    let destination = root.join("out").join(name);
    let staged = crate::staging::staging_path_for(&destination, pass).unwrap();
    let meta = fs::metadata(&source).unwrap();
    let mut lease = StagingLease::begin_resumable(
        &source.to_string_lossy(),
        &destination,
        &staged,
        None,
        Header {
            pass: pass.to_string(),
            source_len: meta.len(),
            source_id: None,
            source_change: None,
            source_modified: modified_nanos(meta.modified().unwrap()),
        },
    )
    .unwrap();
    let mut partial = lease.take_staged_file().unwrap();
    partial.write_all(&vec![7u8; bytes]).unwrap();
    partial.sync_all().unwrap();
    drop(partial);
    lease.checkpoint(bytes as u64, None, &[]).unwrap();
    lease.keep()
}

/// The list of a transfer that ran to its end and left something behind.
fn ended(root: &Path, task: &str, origin: &Origin) -> PathBuf {
    let list = OpenList::begin(
        &lists(root),
        task,
        TaskKind::Copy,
        &root.join("out"),
        origin,
    )
    .unwrap();
    list.enter(&root.join("out"));
    list.left_behind();
    list.end();
    list.path().to_path_buf()
}

/// A crash, a kill or a power loss in the middle of a large file: the file
/// stays, and the transfer is offered as before, with what it kept.
#[test]
fn a_transfer_cut_short_keeps_its_large_file_and_offers_it() {
    let root = root("kept_cut_short");
    let kept = kept_file(&root, "film.mkv", "cut", 3 * 1024);
    let (film, small) = (
        root.join("src").join("film.mkv"),
        root.join("src").join("a.txt"),
    );
    fs::write(&small, "a").unwrap();
    let list = cut_short(&root, "cut", TaskKind::Copy, &selection(&[&film, &small]));

    let report = recover_later(&root);

    assert!(kept.staged.exists());
    assert_eq!(report.removed, Vec::<PathBuf>::new());
    assert_eq!(report.kept, Vec::<PathBuf>::new());
    assert_eq!(
        report.resumable,
        vec![Resumable {
            kind: TaskKind::Copy,
            destination: root.join("out"),
            items: vec![
                (film, root.join("out").join("film.mkv")),
                (small, root.join("out").join("a.txt")),
            ],
            kept: vec![kept.clone()],
            ended: false,
        }]
    );
    assert_eq!(kept.pass, "cut");
    assert!(list.exists(), "the list stays while the file is kept");
    fs::remove_dir_all(root).unwrap();
}

/// A transfer that ended told the user how it went. With a file of it kept,
/// it is offered for that file alone: nothing else of it is done again.
#[test]
fn a_transfer_that_ended_with_kept_files_is_offered_for_them() {
    let root = root("kept_ended");
    let kept = kept_file(&root, "film.mkv", "over", 3 * 1024);
    let small = root.join("src").join("a.txt");
    fs::write(&small, "a").unwrap();
    ended(
        &root,
        "over",
        &selection(&[&root.join("src").join("film.mkv"), &small]),
    );

    let report = recover_later(&root);

    assert_eq!(
        report.resumable,
        vec![Resumable {
            kind: TaskKind::Copy,
            destination: root.join("out"),
            items: Vec::new(),
            kept: vec![kept],
            ended: true,
        }]
    );
    fs::remove_dir_all(root).unwrap();
}

/// The list is what makes the next start look into the folder. It stays
/// for as long as a file is kept there, and the transfer is offered that
/// long: after the first time, for its kept files only.
#[test]
fn a_list_stays_while_something_is_kept() {
    let root = root("kept_list");
    let kept = kept_file(&root, "film.mkv", "stays", 3 * 1024);
    let film = root.join("src").join("film.mkv");
    let list = cut_short(&root, "stays", TaskKind::Copy, &selection(&[&film]));

    let first = recover_later(&root);
    assert_eq!(first.resumable.len(), 1);
    assert!(list.exists());

    // Offered as cut short once, as every transfer is.
    let second = recover_later(&root);
    assert_eq!(
        second.resumable,
        vec![Resumable {
            kind: TaskKind::Copy,
            destination: root.join("out"),
            items: Vec::new(),
            kept: vec![kept.clone()],
            ended: true,
        }]
    );
    assert!(list.exists());

    // Continued and finished, or deleted: the file is gone.
    assert_eq!(discard_kept(&kept.destination), Ok(Some(3 * 1024)));
    let third = recover_later(&root);
    assert!(third.is_empty(), "{third:?}");
    assert!(!list.exists());
    fs::remove_dir_all(root).unwrap();
}

/// Seven days after its last checkpoint a kept file is cleaned up like any
/// partial file, and the list that stayed for it goes with it.
#[test]
fn a_kept_file_whose_time_is_up_is_cleaned_up_with_its_list() {
    let root = root("kept_expired");
    let kept = kept_file(&root, "film.mkv", "old", 3 * 1024);
    let list = ended(
        &root,
        "old",
        &selection(&[&root.join("src").join("film.mkv")]),
    );

    let report = recover_with(
        &lists(&root),
        SystemTime::now() + KEEP_FOR + Duration::from_secs(60),
        &reach,
    );

    assert_eq!(report.removed, vec![kept.staged.clone()]);
    assert!(report.resumable.is_empty(), "{:?}", report.resumable);
    assert!(!kept.staged.exists() && !list.exists());
    fs::remove_dir_all(root).unwrap();
}

/// SumaFile was closed in the middle of a transfer of small files: nothing
/// of it is kept, and most of it is not done. The next start offers it as
/// it offers a transfer that a crash cut short, with everything that was
/// selected, and once.
#[test]
fn a_transfer_that_was_stopped_is_offered_with_all_that_was_selected() {
    let root = root("kept_stopped");
    let (done, waiting) = (
        root.join("src").join("done.txt"),
        root.join("src").join("waiting.txt"),
    );
    fs::create_dir_all(root.join("src")).unwrap();
    fs::create_dir_all(root.join("out")).unwrap();
    fs::write(&done, "a").unwrap();
    fs::write(&waiting, "b").unwrap();
    fs::copy(&done, root.join("out").join("done.txt")).unwrap();
    let list = OpenList::begin(
        &lists(&root),
        "stopped",
        TaskKind::Copy,
        &root.join("out"),
        &selection(&[&done, &waiting]),
    )
    .unwrap();
    list.enter(&root.join("out"));
    list.cut_short();
    list.end();
    let path = list.path().to_path_buf();

    let report = recover_later(&root);

    assert_eq!(
        report.resumable,
        vec![Resumable {
            kind: TaskKind::Copy,
            destination: root.join("out"),
            items: vec![
                (done, root.join("out").join("done.txt")),
                (waiting, root.join("out").join("waiting.txt")),
            ],
            kept: Vec::new(),
            ended: false,
        }]
    );
    assert!(!path.exists(), "offered once");
    assert!(recover_later(&root).resumable.is_empty());
    fs::remove_dir_all(root).unwrap();
}

#[test]
fn a_transfer_is_not_offered_when_nothing_is_kept_and_it_ended() {
    let root = root("kept_nothing");
    let file = root.join("src").join("a.txt");
    fs::create_dir_all(root.join("src")).unwrap();
    fs::create_dir_all(root.join("out")).unwrap();
    fs::write(&file, "a").unwrap();
    let list = ended(&root, "nothing", &selection(&[&file]));

    let report = recover_later(&root);

    assert!(report.resumable.is_empty(), "{:?}", report.resumable);
    assert!(!list.exists());
    fs::remove_dir_all(root).unwrap();
}

/// A file that failed, was retried and failed again is in the folders of
/// two lists: the first pass's, which made it, and the retry's, which took
/// it over. It is offered once, by the transfer that worked on it last.
#[test]
fn a_kept_file_is_offered_by_the_last_transfer_that_worked_on_it() {
    let root = root("kept_twice");
    let kept = kept_file(&root, "film.mkv", "op_1700000000_1", 3 * 1024);
    let film = root.join("src").join("film.mkv");
    let first = ended(&root, "op_1700000000_1", &selection(&[&film]));
    let retry = ended(
        &root,
        "op_1700000090_2",
        &Origin::of_items(&[(
            film.to_string_lossy().into_owned(),
            kept.destination.to_string_lossy().into_owned(),
        )]),
    );

    let report = recover_later(&root);

    assert_eq!(report.resumable.len(), 1, "{:?}", report.resumable);
    assert_eq!(report.resumable[0].kept, vec![kept]);
    assert!(retry.exists(), "the list that offers the file stays");
    assert!(
        !first.exists(),
        "nothing of the first pass is kept any more"
    );
    fs::remove_dir_all(root).unwrap();
}

/// Two transfers into one folder: what one of them kept is not the
/// other's to offer.
#[test]
fn a_kept_file_is_not_offered_by_another_transfer_into_its_folder() {
    let root = root("kept_neighbour");
    let kept = kept_file(&root, "film.mkv", "op_1700000000_1", 3 * 1024);
    let film = root.join("src").join("film.mkv");
    ended(&root, "op_1700000000_1", &selection(&[&film]));
    let other = root.join("src").join("other.txt");
    fs::write(&other, "o").unwrap();
    // The later one, which is looked at first.
    let neighbour = cut_short(
        &root,
        "op_1700000090_2",
        TaskKind::Copy,
        &selection(&[&other]),
    );

    let mut report = recover_later(&root);

    report
        .resumable
        .sort_by_key(|resumable| resumable.kept.len());
    assert_eq!(
        report.resumable,
        vec![
            Resumable {
                kind: TaskKind::Copy,
                destination: root.join("out"),
                items: vec![(other, root.join("out").join("other.txt"))],
                kept: Vec::new(),
                ended: false,
            },
            Resumable {
                kind: TaskKind::Copy,
                destination: root.join("out"),
                items: Vec::new(),
                kept: vec![kept],
                ended: true,
            },
        ]
    );
    assert!(!neighbour.exists(), "offered once, as before");
    fs::remove_dir_all(root).unwrap();
}

/// A selection too long for the list is not known, so the list cannot say
/// which files below its destination are its own. The file its own pass
/// made is: the record names the pass.
#[test]
fn a_list_without_its_selection_still_offers_what_its_pass_made() {
    let root = root("kept_unknown");
    let kept = kept_file(&root, "film.mkv", "many", 3 * 1024);
    let film = root.join("src").join("film.mkv");
    let many: Vec<String> = (0..=crate::open_list::MOST_ORIGINS)
        .map(|_| film.to_string_lossy().into_owned())
        .collect();
    ended(&root, "many", &Origin::of_selection(&many));

    let report = recover_later(&root);

    assert_eq!(report.resumable.len(), 1, "{:?}", report.resumable);
    assert_eq!(report.resumable[0].kept, vec![kept]);
    fs::remove_dir_all(root).unwrap();
}

/// Two transfers put a file of the same name into one folder, from two
/// sources. The file that was kept is the one its record names the source
/// of: the other transfer does not offer it.
#[test]
fn a_kept_file_from_another_source_is_not_this_transfers() {
    let root = root("kept_same_name");
    let kept = kept_file(&root, "film.mkv", "op_1700000000_1", 3 * 1024);
    let made_it = ended(
        &root,
        "op_1700000000_1",
        &selection(&[&root.join("src").join("film.mkv")]),
    );
    let elsewhere = root.join("elsewhere").join("film.mkv");
    fs::create_dir_all(root.join("elsewhere")).unwrap();
    fs::write(&elsewhere, "another film").unwrap();
    // The later one, which is looked at first.
    let same_name = ended(&root, "op_1700000090_2", &selection(&[&elsewhere]));

    let report = recover_later(&root);

    assert_eq!(report.resumable.len(), 1, "{:?}", report.resumable);
    assert_eq!(report.resumable[0].kept, vec![kept]);
    assert!(made_it.exists() && !same_name.exists());
    fs::remove_dir_all(root).unwrap();
}
