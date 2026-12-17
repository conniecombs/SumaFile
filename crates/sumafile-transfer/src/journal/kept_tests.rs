//! A large file that stops is kept with its record, and taken over by the
//! pass that copies the same source to the same destination.

use super::*;
use crate::resume::{Header, KEEP_FOR};
use std::time::{Duration, SystemTime};

const WRITTEN: u64 = 3 * 1024;

fn root() -> PathBuf {
    let root = crate::test_folder().join(crate::ids::generate_transfer_operation_id());
    fs::create_dir(&root).unwrap();
    root
}

/// A source of 8 KiB in `root`, a destination folder, and what a pass
/// called `pass` names the partial file.
struct Copying {
    root: PathBuf,
    source: PathBuf,
    destination: PathBuf,
    stage: PathBuf,
    record: PathBuf,
    header: Header,
}

impl Copying {
    fn new(pass: &str) -> Self {
        let root = root();
        let source = root.join("film.mkv");
        fs::write(&source, vec![7u8; 8 * 1024]).unwrap();
        fs::create_dir(root.join("out")).unwrap();
        let destination = root.join("out").join("film.mkv");
        let stage = crate::staging::staging_path_for(&destination, pass).unwrap();
        let record = record_path(&stage).unwrap();
        let header = header_of(&source, pass);
        Self {
            root,
            source,
            destination,
            stage,
            record,
            header,
        }
    }

    fn source(&self) -> String {
        self.source.to_string_lossy().into_owned()
    }

    fn begin(&self, moved: Option<u64>) -> StagingLease {
        StagingLease::begin_resumable(
            &self.source(),
            &self.destination,
            &self.stage,
            moved,
            self.header.clone(),
        )
        .unwrap()
    }

    /// Begins the file, writes [`WRITTEN`] bytes of it, notes a checkpoint
    /// there, and stops: the file is kept.
    fn keep(&self, moved: Option<u64>) -> KeptFile {
        let mut lease = self.begin(moved);
        let mut partial = lease.take_staged_file().unwrap();
        partial.write_all(&vec![7u8; WRITTEN as usize]).unwrap();
        partial.sync_all().unwrap();
        drop(partial);
        lease.checkpoint(WRITTEN, None, &[]).unwrap();
        // What was kept is named as the record names it.
        let generation = lease.record.generation.unwrap();
        let kept = lease.keep();
        assert_eq!(
            kept,
            KeptFile {
                generation,
                source: self.source.to_string_lossy().into_owned(),
                destination: self.destination.clone(),
                staged: self.stage.clone(),
                bytes: WRITTEN,
                pass: self.header.pass.clone(),
            }
        );
        kept
    }

    fn take_over(&self) -> Option<TakenOver> {
        StagingLease::take_over(
            &self.source(),
            &self.destination,
            &self.header,
            None,
            SystemTime::now(),
        )
    }

    fn both_are_there(&self) -> bool {
        self.stage.exists() && self.record.exists()
    }

    fn neither_is_there(&self) -> bool {
        !self.stage.exists() && !self.record.exists()
    }
}

impl Drop for Copying {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.root);
    }
}

fn header_of(source: &Path, pass: &str) -> Header {
    let meta = fs::metadata(source).unwrap();
    Header {
        pass: pass.into(),
        source_len: meta.len(),
        source_id: None,
        source_change: None,
        source_modified: crate::resume::modified_nanos(meta.modified().unwrap()),
    }
}

#[test]
fn a_resumable_lease_keeps_its_file_and_record() {
    let copying = Copying::new("pass-1");

    copying.keep(None);

    assert!(copying.both_are_there());
    // Every transfer cleans up the folders it writes into. This is not
    // something to clean up.
    recover_directory(copying.destination.parent().unwrap()).unwrap();
    assert!(copying.both_are_there());
    assert_eq!(fs::metadata(&copying.stage).unwrap().len(), WRITTEN);
    let kept = kept_files(copying.destination.parent().unwrap(), SystemTime::now());
    assert_eq!(kept.len(), 1);
    assert_eq!(
        (&kept[0].destination, &kept[0].staged, kept[0].bytes),
        (&copying.destination, &copying.stage, WRITTEN)
    );
    assert_eq!(kept[0].source, copying.source());
}

#[test]
fn a_file_without_a_checkpoint_is_cleaned_up_as_before() {
    let copying = Copying::new("pass-1");
    let mut lease = copying.begin(None);
    lease
        .take_staged_file()
        .unwrap()
        .write_all(b"a few bytes")
        .unwrap();
    assert_eq!(lease.keep().bytes, 0);

    assert!(kept_files(copying.destination.parent().unwrap(), SystemTime::now()).is_empty());
    recover_directory(copying.destination.parent().unwrap()).unwrap();

    assert!(copying.neither_is_there());
}

#[test]
fn a_file_without_a_checkpoint_is_not_taken_over() {
    let copying = Copying::new("pass-1");
    let mut lease = copying.begin(None);
    lease
        .take_staged_file()
        .unwrap()
        .write_all(b"a few bytes")
        .unwrap();
    lease.keep();

    assert!(copying.take_over().is_none());

    assert!(copying.neither_is_there());
}

/// Two files of one folder were kept. Each is its own destination's.
#[test]
fn a_kept_file_for_another_destination_is_not_touched() {
    let copying = Copying::new("pass-1");
    let receipt = copying.keep(None);
    let other = copying.root.join("out").join("film.mkv.srt");
    let other_stage = crate::staging::staging_path_for(&other, "pass-1").unwrap();
    let mut lease = StagingLease::begin_resumable(
        "elsewhere",
        &other,
        &other_stage,
        None,
        copying.header.clone(),
    )
    .unwrap();
    let mut partial = lease.take_staged_file().unwrap();
    partial.write_all(&vec![1u8; WRITTEN as usize]).unwrap();
    partial.sync_all().unwrap();
    drop(partial);
    lease.checkpoint(WRITTEN, None, &[]).unwrap();
    lease.keep();

    assert_eq!(receipt.discard(), Ok(Discard::Removed(WRITTEN)));

    assert!(copying.neither_is_there());
    assert!(other_stage.exists());
    let kept = kept_files(copying.destination.parent().unwrap(), SystemTime::now());
    assert_eq!(kept.len(), 1);
    assert_eq!(kept[0].destination, other);
}

#[test]
fn a_kept_file_is_taken_over_by_its_record() {
    let copying = Copying::new("pass-1");
    copying.keep(None);

    // The pass that takes it over has another ID, and so another name for
    // its own partial files. It goes on under the name the file has.
    let taken = copying.take_over().expect("the kept file fits this source");

    assert!(taken.proven);
    assert_eq!(taken.lease.staged(), copying.stage);
    assert_eq!(taken.lease.kept().unwrap().at, WRITTEN);
    // It is this pass's now: nobody else takes it, and recovery leaves it.
    assert!(copying.take_over().is_none());
    recover_directory(copying.destination.parent().unwrap()).unwrap();
    assert!(copying.both_are_there());
    // A file that is completed leaves nothing.
    fs::rename(&copying.stage, &copying.destination).unwrap();
    taken.lease.finish().unwrap();
    assert!(!copying.record.exists());
}

#[test]
fn a_kept_file_of_another_source_is_deleted_not_taken_over() {
    for change in ["another path", "another length", "another time"] {
        let copying = Copying::new("pass-1");
        copying.keep(None);
        let mut wanted = copying.header.clone();
        let mut source = copying.source();
        match change {
            "another path" => source = copying.root.join("other.mkv").to_string_lossy().into(),
            "another length" => wanted.source_len += 1,
            _ => wanted.source_modified += 1,
        }

        let taken = StagingLease::take_over(
            &source,
            &copying.destination,
            &wanted,
            None,
            SystemTime::now(),
        );

        assert!(taken.is_none(), "{change}");
        assert!(copying.neither_is_there(), "{change}");
    }
}

#[test]
fn a_kept_file_a_pass_holds_is_left_alone() {
    let copying = Copying::new("pass-1");
    let mut lease = copying.begin(None);
    let mut partial = lease.take_staged_file().unwrap();
    partial.write_all(&vec![7u8; WRITTEN as usize]).unwrap();
    partial.sync_all().unwrap();
    lease.checkpoint(WRITTEN, None, &[]).unwrap();

    assert!(copying.take_over().is_none());
    assert_eq!(
        discard_checkpoint(
            &copying.destination,
            &super::kept::record_id(&copying.record),
            lease.record.generation.unwrap(),
        ),
        Ok(Discard::Busy)
    );
    assert!(kept_files(copying.destination.parent().unwrap(), SystemTime::now()).is_empty());
    let later = SystemTime::now() + KEEP_FOR + Duration::from_secs(60);
    recover_directory_as_of(
        copying.destination.parent().unwrap(),
        &mut Report::default(),
        later,
    )
    .unwrap();

    assert!(copying.both_are_there());
    drop(partial);
    lease.abort().unwrap();
    assert!(copying.neither_is_there());
}

#[test]
fn a_kept_file_is_cleaned_up_after_seven_days() {
    let copying = Copying::new("pass-1");
    copying.keep(None);
    let folder = copying.destination.parent().unwrap();
    let mut report = Report::default();

    let on_day_six = SystemTime::now() + KEEP_FOR - Duration::from_secs(24 * 60 * 60);
    recover_directory_as_of(folder, &mut report, on_day_six).unwrap();
    assert!(copying.both_are_there());
    assert!(report.removed.is_empty());

    let after = SystemTime::now() + KEEP_FOR + Duration::from_secs(60);
    assert!(kept_files(folder, after).is_empty());
    recover_directory_as_of(folder, &mut report, after).unwrap();
    assert!(copying.neither_is_there());
    assert_eq!(report.removed, std::slice::from_ref(&copying.stage));
}

/// A move deletes its source once the file has its name. A kept file whose
/// source is gone is the only copy: its age does not matter.
#[test]
fn a_kept_file_of_a_move_whose_source_is_gone_is_never_deleted() {
    let copying = Copying::new("pass-1");
    let receipt = copying.keep(Some(copying.header.source_len));
    fs::remove_file(&copying.source).unwrap();
    let folder = copying.destination.parent().unwrap();
    let mut report = Report::default();

    let a_month_later = SystemTime::now() + Duration::from_secs(30 * 24 * 60 * 60);
    recover_directory_as_of(folder, &mut report, a_month_later).unwrap();

    assert!(copying.both_are_there());
    assert_eq!(report.kept, std::slice::from_ref(&copying.stage));
    assert!(receipt.discard().is_err());
    assert!(copying.both_are_there());
}

/// A share can give a file another identity when it reconnects, and a sync
/// client can put a copy in a file's place. The record's identity then
/// proves nothing; the name is the pass's own, and says whose file it is.
#[test]
fn a_kept_file_that_changed_identity_is_unproven() {
    let copying = Copying::new("pass-1");
    if crate::staging::ids_change_on_rename(&copying.root) {
        return;
    }
    copying.keep(None);
    let copy = copying.root.join("out").join("a copy");
    fs::copy(&copying.stage, &copy).unwrap();
    fs::remove_file(&copying.stage).unwrap();
    fs::rename(&copy, &copying.stage).unwrap();

    let mut taken = copying
        .take_over()
        .expect("the name is the one the record's pass made");

    assert!(!taken.proven);
    // Once its bytes were compared, the file is the pass's like any other.
    taken.lease.adopt_identity().unwrap();
    taken.lease.abort().unwrap();
    assert!(copying.neither_is_there());
}

#[test]
fn a_changed_file_is_deleted_by_its_name_when_its_time_is_up() {
    let copying = Copying::new("pass-1");
    if crate::staging::ids_change_on_rename(&copying.root) {
        return;
    }
    copying.keep(None);
    let copy = copying.root.join("out").join("a copy");
    fs::copy(&copying.stage, &copy).unwrap();
    fs::remove_file(&copying.stage).unwrap();
    fs::rename(&copy, &copying.stage).unwrap();

    let after = SystemTime::now() + KEEP_FOR + Duration::from_secs(60);
    recover_directory_as_of(
        copying.destination.parent().unwrap(),
        &mut Report::default(),
        after,
    )
    .unwrap();

    assert!(copying.neither_is_there());
}

/// A record that names a file under a name its pass did not make is not a
/// reason to touch that file.
#[test]
fn a_file_under_a_name_the_pass_did_not_make_is_not_taken_over() {
    let copying = Copying::new("pass-1");
    if crate::staging::ids_change_on_rename(&copying.root) {
        return;
    }
    // The record says another pass made the name.
    let mut lease = StagingLease::begin_resumable(
        &copying.source(),
        &copying.destination,
        &copying.stage,
        None,
        Header {
            pass: "some other pass".into(),
            ..copying.header.clone()
        },
    )
    .unwrap();
    let mut partial = lease.take_staged_file().unwrap();
    partial.write_all(&vec![7u8; WRITTEN as usize]).unwrap();
    partial.sync_all().unwrap();
    drop(partial);
    lease.checkpoint(WRITTEN, None, &[]).unwrap();
    let receipt = lease.keep();
    // And the file is no longer the recorded one.
    let copy = copying.root.join("out").join("a copy");
    fs::copy(&copying.stage, &copy).unwrap();
    fs::remove_file(&copying.stage).unwrap();
    fs::rename(&copy, &copying.stage).unwrap();

    assert!(copying.take_over().is_none());
    assert!(receipt.discard().is_err());
    let after = SystemTime::now() + KEEP_FOR + Duration::from_secs(60);
    let mut report = Report::default();
    recover_directory_as_of(copying.destination.parent().unwrap(), &mut report, after).unwrap();

    assert!(copying.both_are_there());
    assert_eq!(report.kept, std::slice::from_ref(&copying.stage));
}

/// A stop in the middle of a checkpoint line leaves part of a line. The
/// checkpoint before it is what the drive holds.
#[test]
fn a_torn_checkpoint_line_is_passed_over() {
    let copying = Copying::new("pass-1");
    copying.keep(None);
    let mut record = OpenOptions::new()
        .append(true)
        .open(&copying.record)
        .unwrap();
    record.write_all(br#"{"at":7000,"ti"#).unwrap();
    drop(record);

    let mut taken = copying.take_over().unwrap();

    assert_eq!(taken.lease.kept().unwrap().at, WRITTEN);
    // The next line is not glued to the torn one.
    OpenOptions::new()
        .append(true)
        .open(&copying.stage)
        .unwrap()
        .write_all(&[7u8; 1024])
        .unwrap();
    taken.lease.checkpoint(4 * 1024, None, &[]).unwrap();
    assert_eq!(taken.lease.keep().bytes, 4 * 1024);
    assert_eq!(
        copying.take_over().unwrap().lease.kept().unwrap().at,
        4 * 1024
    );
}

#[test]
fn checkpoints_keep_their_fingerprints_and_a_cut_takes_them_back() {
    let copying = Copying::new("pass-1");
    let mut lease = copying.begin(None);
    lease.checkpoint(1024, Some([1u8; 32]), &[]).unwrap();
    lease.checkpoint(2048, Some([2u8; 32]), &[]).unwrap();
    lease.checkpoint(3072, Some([3u8; 32]), &[]).unwrap();
    assert!(lease.kept().unwrap().fingerprinted());

    lease.cut_to(2048).unwrap();

    let kept = lease.kept().unwrap().clone();
    assert_eq!(kept.at, 2048);
    assert_eq!(kept.blocks.last().unwrap().hash, Some([2u8; 32]));
    lease
        .take_staged_file()
        .unwrap()
        .write_all(&vec![7u8; 2048])
        .unwrap();
    lease.keep();
    // What the record says on disk is what the lease knew.
    assert_eq!(copying.take_over().unwrap().lease.kept(), Some(&kept));
}

#[test]
fn uncertain_publications_survive_expiry_takeover_and_explicit_discard() {
    let copying = Copying::new("review");
    let receipt = copying.keep(None);
    let mut lease = copying.take_over().unwrap().lease;
    let current = KeptFile::of(lease.record.clone(), lease.kept().unwrap());
    let failure = lease.uncertain_destination("A rename timed out");
    assert!(failure.is_uncertain_destination());
    assert!(lease.cut_to(0).is_err());
    assert!(lease.adopt_identity().is_err());
    assert!(lease.discard().is_err());
    assert_eq!(receipt.discard(), Ok(Discard::Stale));
    assert_eq!(current.discard(), Ok(Discard::Stale));
    let directory = copying.destination.parent().unwrap();
    assert!(kept_files(directory, SystemTime::now()).is_empty());
    assert!(copying.take_over().is_none());
    let mut report = Report::default();
    let after = SystemTime::now() + KEEP_FOR + Duration::from_secs(60);
    recover_directory_as_of(directory, &mut report, after).unwrap();
    assert!(copying.both_are_there());
    assert_eq!(report.review_required, 1);
    assert!(report.removed.is_empty());
    assert_eq!(fs::read(&copying.stage).unwrap(), vec![7; WRITTEN as usize]);
}

#[test]
fn discarding_deletes_the_file_and_its_record() {
    let copying = Copying::new("pass-1");
    let receipt = copying.keep(None);

    assert_eq!(receipt.discard(), Ok(Discard::Removed(WRITTEN)));

    assert!(copying.neither_is_there());
    assert!(kept_files(copying.destination.parent().unwrap(), SystemTime::now()).is_empty());
    // Nothing is kept for the destination now.
    assert_eq!(receipt.discard(), Ok(Discard::Stale));
}

/// Begins the file, writes [`WRITTEN`] bytes of it and notes a checkpoint
/// there. The lease is still held.
fn with_a_checkpoint(copying: &Copying) -> StagingLease {
    let mut lease = copying.begin(None);
    let mut partial = lease.take_staged_file().unwrap();
    partial.write_all(&vec![7u8; WRITTEN as usize]).unwrap();
    partial.sync_all().unwrap();
    drop(partial);
    lease.checkpoint(WRITTEN, None, &[]).unwrap();
    lease
}

/// The user cancelled, and the partial file could not be deleted: another
/// program has it open. Its record must not go on saying that the file is
/// kept, or the cancelled file would be offered at the next start and stay
/// for seven days. With its checkpoints taken back it is what any file left
/// behind is, and the next visit to the folder removes it.
#[test]
fn a_discarded_file_that_cannot_be_deleted_is_removed_at_the_next_visit() {
    let copying = Copying::new("pass-1");
    let lease = with_a_checkpoint(&copying);
    let folder = copying.destination.parent().unwrap();

    crate::staging::in_use::hold(&copying.root);
    let refused = lease.discard();
    crate::staging::in_use::release(&copying.root);

    assert!(refused.is_err(), "the delete was not refused");
    assert!(copying.both_are_there());
    assert_eq!(kept_files(folder, SystemTime::now()), []);
    recover_directory(folder).unwrap();
    assert!(copying.neither_is_there());
}

/// The same for a kept file nobody holds: the user removes its transfer,
/// or cancels the pass that would have gone on with it.
#[test]
fn a_kept_file_that_cannot_be_deleted_on_request_is_removed_at_the_next_visit() {
    let copying = Copying::new("pass-1");
    let receipt = copying.keep(None);
    let folder = copying.destination.parent().unwrap();

    crate::staging::in_use::hold(&copying.root);
    let discarded = receipt.discard();
    crate::staging::in_use::release(&copying.root);

    assert!(discarded.is_err());
    assert!(copying.both_are_there());
    assert_eq!(kept_files(folder, SystemTime::now()), []);
    recover_directory(folder).unwrap();
    assert!(copying.neither_is_there());
}

/// A Replace moves the file that has the name aside and gives the name to
/// the new file. One that stopped between the two (a crash, or a rename
/// refused twice over) leaves the original under a hidden name. That is an
/// interrupted Replace whatever checkpoints the new file has: the next
/// visit puts the original back, as it does for every other file, and does
/// not leave it hidden for as long as the new file is "kept".
#[test]
fn a_replace_that_moved_the_original_aside_is_recovered_not_kept() {
    let copying = Copying::new("pass-1");
    fs::write(&copying.destination, b"original").unwrap();
    let mut lease = with_a_checkpoint(&copying);
    let backup = crate::staging::unique_backup_path(&copying.destination).unwrap();
    lease.backup_intent(&backup, &copying.destination).unwrap();
    fs::rename(&copying.destination, &backup).unwrap();
    lease.keep();
    let folder = copying.destination.parent().unwrap();

    assert_eq!(kept_files(folder, SystemTime::now()), []);
    let mut report = Report::default();
    recover_directory_as_of(folder, &mut report, SystemTime::now()).unwrap();

    assert_eq!(fs::read(&copying.destination).unwrap(), b"original");
    assert_eq!(report.restored, std::slice::from_ref(&copying.destination));
    assert!(!backup.exists());
    assert!(copying.neither_is_there());
}

/// The pass that would take such a file over puts the original back first:
/// taken over, the new file would get the free name and the original would
/// stay under its hidden one for good.
#[test]
fn a_replace_that_moved_the_original_aside_is_not_taken_over() {
    let copying = Copying::new("pass-1");
    fs::write(&copying.destination, b"original").unwrap();
    let mut lease = with_a_checkpoint(&copying);
    let backup = crate::staging::unique_backup_path(&copying.destination).unwrap();
    lease.backup_intent(&backup, &copying.destination).unwrap();
    fs::rename(&copying.destination, &backup).unwrap();
    lease.keep();

    assert!(copying.take_over().is_none());

    assert_eq!(fs::read(&copying.destination).unwrap(), b"original");
    assert!(!backup.exists());
    assert!(copying.neither_is_there());
}

/// The file that has the name is open in another program, so it could not
/// be moved aside: the record names a backup that was never made. That is
/// the case a kept file is for, and it is taken over.
#[test]
fn a_replace_whose_original_never_moved_is_kept() {
    let copying = Copying::new("pass-1");
    fs::write(&copying.destination, b"original").unwrap();
    let mut lease = with_a_checkpoint(&copying);
    let backup = crate::staging::unique_backup_path(&copying.destination).unwrap();
    lease.backup_intent(&backup, &copying.destination).unwrap();
    lease.keep();
    let folder = copying.destination.parent().unwrap();

    assert_eq!(kept_files(folder, SystemTime::now()).len(), 1);
    recover_directory(folder).unwrap();
    assert!(copying.both_are_there());
    assert_eq!(fs::read(&copying.destination).unwrap(), b"original");
    assert!(copying.take_over().is_some());
}

/// Two passes want the kept file at the same moment: one gets it, and the
/// other is told there is none.
#[test]
fn only_one_pass_takes_a_kept_file_over() {
    let copying = Copying::new("pass-1");
    copying.keep(None);

    let taken: Vec<Option<TakenOver>> = std::thread::scope(|scope| {
        let both: Vec<_> = (0..2)
            .map(|_| scope.spawn(|| copying.take_over()))
            .collect();
        both.into_iter().map(|one| one.join().unwrap()).collect()
    });

    assert_eq!(taken.iter().filter(|one| one.is_some()).count(), 1);
    assert!(copying.both_are_there());
}

/// Earlier builds read the last line of a file's own record as its state,
/// and act only on versions they know. This record's lines are a state of
/// version 3 and checkpoints, and neither is one of those.
#[test]
fn an_earlier_build_leaves_the_record_alone() {
    #[derive(serde::Deserialize)]
    struct Earlier {
        version: u32,
        #[allow(dead_code)]
        source: String,
        #[allow(dead_code)]
        staged: PathBuf,
    }
    let copying = Copying::new("pass-1");
    copying.keep(None);

    let text = fs::read_to_string(&copying.record).unwrap();
    let lines: Vec<&str> = text.lines().collect();

    let first: Earlier = serde_json::from_str(lines[0]).unwrap();
    assert_eq!(first.version, 3);
    assert!(serde_json::from_str::<Earlier>(lines.last().unwrap()).is_err());
    // The record is beside the partial file, is named like the records of
    // today, and holds the partial file's name: recovery at start keeps a
    // partial file that a record in its folder names.
    assert_eq!(copying.record.parent(), copying.stage.parent());
    assert!(copying
        .record
        .to_string_lossy()
        .ends_with(".sumafile-partial.state"));
    let name = copying
        .stage
        .file_name()
        .unwrap()
        .to_string_lossy()
        .into_owned();
    assert!(text.contains(&name));
}

/// A kept file is found by the name of its destination, and Windows takes
/// "video.mkv" and "Video.MKV" for one name. Looked for by the exact
/// spelling, the kept file of a source whose name changed case was not
/// found: the copy started again from nothing and the kept file stayed.
#[test]
fn a_record_is_found_by_its_name_whatever_the_case_on_windows() {
    let record = ".Video.MKV.0123456789abcdef.sumafile-partial.state";

    assert!(super::kept::may_be_record_of(record, "Video.MKV", false));
    assert!(!super::kept::may_be_record_of(record, "video.mkv", false));
    assert!(super::kept::may_be_record_of(record, "video.mkv", true));
    assert!(!super::kept::may_be_record_of(record, "other.mkv", true));
    // A name that was cut to fit says so with a tilde, and is read to know.
    assert!(super::kept::may_be_record_of(
        ".Vide~.0123.sumafile-partial.state",
        "anything",
        false
    ));
}

#[test]
fn a_changed_source_cannot_discard_or_expire_a_full_moved_checkpoint() {
    let copying = Copying::new("complete-move");
    let length = copying.header.source_len;
    let mut lease = copying.begin(Some(length));
    let mut file = lease.take_staged_file().unwrap();
    file.write_all(&vec![7; length as usize]).unwrap();
    file.sync_all().unwrap();
    drop(file);
    lease.checkpoint(length, None, &[]).unwrap();
    let receipt = lease.keep();
    let time = fs::metadata(&copying.source).unwrap().modified().unwrap();
    fs::write(&copying.source, vec![1; length as usize]).unwrap();
    File::options()
        .write(true)
        .open(&copying.source)
        .unwrap()
        .set_modified(time)
        .unwrap();
    fs::write(&copying.destination, b"occupied").unwrap();
    for _ in 0..2 {
        assert!(copying.take_over().is_none());
        assert!(receipt.discard().is_err());
        let mut report = Report::default();
        recover_directory_as_of(
            copying.destination.parent().unwrap(),
            &mut report,
            SystemTime::now() + KEEP_FOR + Duration::from_secs(10),
        )
        .unwrap();
        assert!(copying.both_are_there());
        assert_eq!(fs::read(&copying.source).unwrap(), vec![1; length as usize]);
        assert_eq!(fs::read(&copying.stage).unwrap(), vec![7; length as usize]);
        assert_eq!(fs::read(&copying.destination).unwrap(), b"occupied");
    }
}

#[test]
fn removing_an_old_row_does_not_discard_another_sources_progress() {
    let copying = Copying::new("pass-A");
    let old = with_a_checkpoint(&copying).keep();
    let source = copying.root.join("other-source");
    fs::write(&source, vec![9u8; 8192]).unwrap();
    let header = header_of(&source, "pass-B");
    let name = source.to_string_lossy();
    let takeover = || {
        StagingLease::take_over(
            &name,
            &copying.destination,
            &header,
            None,
            SystemTime::now(),
        )
    };
    assert!(takeover().is_none());
    let staged = crate::staging::staging_path_for(&copying.destination, "pass-B").unwrap();
    let mut lease =
        StagingLease::begin_resumable(&name, &copying.destination, &staged, None, header.clone())
            .unwrap();
    let mut file = lease.take_staged_file().unwrap();
    file.write_all(&[9u8; 256]).unwrap();
    file.sync_all().unwrap();
    drop(file);
    lease.checkpoint(256, None, &[]).unwrap();
    assert_eq!(old.discard(), Ok(Discard::Stale));
    let newer = lease.keep();
    for _ in 0..2 {
        assert_eq!(old.discard(), Ok(Discard::Stale));
    }
    let taken = takeover().unwrap();
    assert_eq!(taken.lease.kept().unwrap().at, 256);
    assert_eq!(fs::read(&staged).unwrap(), vec![9u8; 256]);
    assert_eq!(newer.discard(), Ok(Discard::Busy));
    let current = taken.lease.keep();
    assert_eq!(current.record_id(), newer.record_id());
    assert_ne!(current.generation, newer.generation);
    assert_eq!(newer.discard(), Ok(Discard::Stale));
    assert_eq!(current.discard(), Ok(Discard::Removed(256)));
    assert_eq!(current.discard(), Ok(Discard::Stale));
}
