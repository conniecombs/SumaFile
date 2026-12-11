//! The Recycle Bin, as a transfer reaches it for the file a Replace replaces.

use std::cell::RefCell;
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex, PoisonError};

use simplefile_core::recycle_bin::Receipt;
use sumafile_transfer::task::Recycler;

/// The Recycle Bin of Windows.
#[derive(Default)]
struct RecycleBin {
    drives: Drives,
}

/// Which drives' bins keep the files sent to them, each asked once for as
/// long as the service runs: the answer takes a file sent to the bin.
#[derive(Default)]
struct Drives(Mutex<HashMap<PathBuf, bool>>);

impl Drives {
    /// Whether the bin of the drive at `root` keeps files, asking `check`
    /// the first time. Two threads that ask at once may both check; they
    /// get the same answer.
    fn keep_files(&self, root: &Path, check: impl FnOnce() -> bool) -> bool {
        let known = |drives: &Self| {
            drives
                .0
                .lock()
                .unwrap_or_else(PoisonError::into_inner)
                .get(root)
                .copied()
        };
        if let Some(keeps) = known(self) {
            return keeps;
        }
        let keeps = check();
        *self
            .0
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .entry(root.to_path_buf())
            .or_insert(keeps)
    }
}

thread_local! {
    /// What the file this thread sent to the bin last was: a Replace puts
    /// its own file back, on the thread that sent it, and no other of that
    /// name.
    static SENT: RefCell<Option<(PathBuf, Receipt)>> = const { RefCell::new(None) };
}

impl Recycler for RecycleBin {
    /// A fixed local drive whose bin keeps what it is sent. A share has no
    /// bin, and neither has a memory stick, where Windows deletes at once.
    /// A drive whose bin is turned off deletes for good, and so does a
    /// letter that stands for a folder of another drive: found out once for
    /// a drive, by sending its bin a file.
    fn takes(&self, path: &Path) -> bool {
        if !simplefile_core::utils::is_local_fixed_volume(path) {
            return false;
        }
        let (Some(root), Some(folder)) = (crate::progress::drive_root_of(path), path.parent())
        else {
            return false;
        };
        self.drives.keep_files(&root, || {
            let keeps = simplefile_core::recycle_bin::keeps_files(folder);
            if !keeps {
                log::warn!(
                    "The Recycle Bin of {} keeps no files: a file that is replaced there is replaced as without a bin",
                    root.display()
                );
            }
            keeps
        })
    }

    fn recycle(&self, path: &Path) -> Result<(), String> {
        let receipt = simplefile_core::recycle_bin::recycle_replaced(path)?;
        SENT.with(|sent| *sent.borrow_mut() = Some((path.to_path_buf(), receipt)));
        Ok(())
    }

    fn restore(&self, path: &Path) -> Result<(), String> {
        let receipt = SENT
            .with(|sent| sent.borrow_mut().take())
            .filter(|(sent, _)| sent == path)
            .map(|(_, receipt)| receipt)
            .ok_or_else(|| {
                format!(
                    "{} is in the Recycle Bin; which of the bin's files it is was not kept",
                    path.display()
                )
            })?;
        simplefile_core::recycle_bin::restore_replaced(path, &receipt)
    }
}

/// Gives transfers the Recycle Bin: once, when the service starts.
pub fn install() {
    sumafile_transfer::task::use_recycler(Arc::new(RecycleBin::default()));
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicUsize, Ordering};

    /// Whether a drive's bin keeps files is found out by sending it a file,
    /// which takes a while and shows in the bin for a moment: once for a
    /// drive, whatever the answer.
    #[test]
    fn a_drive_is_asked_once_whether_its_bin_keeps_files() {
        let drives = Drives::default();
        let asked = AtomicUsize::new(0);
        let ask = |answer: bool| {
            let asked = &asked;
            move || {
                asked.fetch_add(1, Ordering::Relaxed);
                answer
            }
        };
        let (c, d) = (Path::new(r"C:\"), Path::new(r"D:\"));

        assert!(drives.keep_files(c, ask(true)));
        assert!(drives.keep_files(c, ask(false)), "the first answer stands");
        assert!(!drives.keep_files(d, ask(false)));
        assert!(!drives.keep_files(d, ask(true)));
        assert_eq!(asked.load(Ordering::Relaxed), 2);
    }

    /// A Replace puts back the file it sent to the bin itself. Asked for a
    /// file this thread did not send last, the bin is not searched for one
    /// of that name: it could hold an older one.
    #[test]
    fn a_file_this_thread_did_not_send_is_not_looked_for() {
        let bin = RecycleBin::default();
        let error = bin.restore(Path::new(r"C:\notes.txt")).unwrap_err();
        assert!(error.contains("notes.txt"), "{error}");
        assert!(error.contains("was not kept"), "{error}");
    }
}
