//! A folder copied again into the folder it went to before. Nothing was
//! decided about the files already there; the task asks about them after its
//! pass. A file that is the same as the incoming one, by the check mode that
//! decides when a file is up to date, is no question: it is there already, and
//! counts as done in the readout while the pass goes on.

use super::tuning::Policy;
use super::{transfer_with_policy_blocking, Request, TransferBatchError, TransferResult};
use simplefile_core::models::ProgressUpdate;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::AtomicBool;
use std::sync::{Arc, Mutex};
use std::time::{Duration, SystemTime};

const MIB: u64 = 1024 * 1024;

/// A folder of ten files of 1 MiB, and a folder of its name at the
/// destination that holds eight of them as they are, one changed since (the
/// same length, other bytes, a later time) and not the tenth.
struct Again {
    root: PathBuf,
}

impl Again {
    fn new(name: &str) -> Self {
        let root = std::env::temp_dir().join(format!(
            "sumafile_copied_again_{name}_{}",
            super::generate_transfer_operation_id()
        ));
        for index in 0..10u8 {
            let name = format!("{index}.bin");
            write(&root.join("album").join(&name), index, at(0));
            match index {
                0..=7 => write(&root.join("out").join("album").join(&name), index, at(0)),
                8 => write(&root.join("out").join("album").join(&name), 99, at(60)),
                _ => {}
            }
        }
        Self { root }
    }

    fn there(&self, index: u8) -> PathBuf {
        self.root
            .join("out")
            .join("album")
            .join(format!("{index}.bin"))
    }

    fn transfer(
        &self,
        operation: &'static str,
    ) -> (
        Result<Vec<TransferResult>, TransferBatchError>,
        Vec<ProgressUpdate>,
    ) {
        let seen = Mutex::new(Vec::new());
        let outcome = transfer_with_policy_blocking(
            operation,
            Request::Selection {
                sources: vec![self.root.join("album").to_string_lossy().into_owned()],
                // Nothing decided: what is there comes back as a question.
                conflict_action: "error".into(),
            },
            self.root.join("out").to_string_lossy().into_owned(),
            super::generate_transfer_operation_id(),
            Arc::new(AtomicBool::new(false)),
            &|update| seen.lock().unwrap().push(update),
            &|_| {},
            &Policy::default,
        );
        (outcome, seen.into_inner().unwrap())
    }
}

impl Drop for Again {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.root);
    }
}

fn at(seconds: u64) -> SystemTime {
    SystemTime::UNIX_EPOCH + Duration::from_secs(1_750_000_000 + seconds)
}

fn write(path: &Path, byte: u8, modified: SystemTime) {
    fs::create_dir_all(path.parent().unwrap()).unwrap();
    fs::write(path, vec![byte; MIB as usize]).unwrap();
    fs::File::options()
        .write(true)
        .open(path)
        .unwrap()
        .set_modified(modified)
        .unwrap();
}

fn failed_names(error: &TransferBatchError) -> Vec<String> {
    let mut names: Vec<String> = error
        .outcome
        .failed
        .iter()
        .map(|failure| {
            Path::new(&failure.destination)
                .file_name()
                .unwrap()
                .to_string_lossy()
                .into_owned()
        })
        .collect();
    names.sort();
    names
}

#[test]
fn files_already_there_count_as_done_and_only_a_changed_one_is_asked_about() {
    let again = Again::new("copy");
    #[cfg(unix)]
    let ids: Vec<u64> = (0..8)
        .map(|index| {
            std::os::unix::fs::MetadataExt::ino(&fs::metadata(again.there(index)).unwrap())
        })
        .collect();

    let (outcome, updates) = again.transfer("copy");

    let error = outcome.expect_err("the changed file is a question");
    assert_eq!(failed_names(&error), ["8.bin"]);
    assert_eq!(fs::read(again.there(9)).unwrap(), vec![9u8; MIB as usize]);
    assert_eq!(fs::read(again.there(8)).unwrap(), vec![99u8; MIB as usize]);
    // What was there is left as it was, not written again.
    #[cfg(unix)]
    for (index, id) in (0..8).zip(ids) {
        let now = std::os::unix::fs::MetadataExt::ino(&fs::metadata(again.there(index)).unwrap());
        assert_eq!(now, id, "{index}.bin was written again");
    }
    // The readout counts the eight with the new one: 9 of 10 MiB, 9 of 10
    // files. It used to count the new one only, and showed 1 of 10.
    let last = updates.last().unwrap();
    assert_eq!(
        (
            last.current,
            last.total,
            last.current_files,
            last.total_files
        ),
        (9 * MIB, 10 * MIB, 9, 10),
        "{}",
        last.status
    );
    assert!(updates
        .windows(2)
        .all(|pair| pair[0].current <= pair[1].current));
}

/// A move asks about every file that is there, as before: its source is not to
/// be deleted for a file that was only compared.
#[test]
fn a_move_still_asks_about_the_files_already_there() {
    let again = Again::new("move");

    let (outcome, _) = again.transfer("move");

    let error = outcome.expect_err("the files there are questions");
    assert_eq!(
        failed_names(&error),
        ["0.bin", "1.bin", "2.bin", "3.bin", "4.bin", "5.bin", "6.bin", "7.bin", "8.bin"]
    );
    for index in 0..9u8 {
        assert!(
            again
                .root
                .join("album")
                .join(format!("{index}.bin"))
                .exists(),
            "{index}.bin left its source"
        );
    }
}
