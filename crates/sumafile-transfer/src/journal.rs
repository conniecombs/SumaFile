//! Locked ownership records for temporary files and replacement rollback.
//! Recovery only touches recorded file identities. It never deletes a source.
//!
//! There are two kinds of record, both named `*.sumafile-partial.state`:
//!
//! - A file's own record (version 1), beside the file it describes. It is
//!   written to disk before the step it describes. Writes straight to the
//!   destination, and links and folders created under a temporary name, use it.
//! - A folder record (version 2): one per destination folder of a pass, shared
//!   by every file the pass copies into that folder, a line per file. See
//!   [`FolderRecords`].
use crate::interrupted::Report;
use crate::path_conflict::{path_collision_key, path_exists_no_follow, rename_exclusive};
use crate::staging::{cleanup_owned_file, cleanup_owned_path, file_identity, FileIdentity};
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::fs::{self, File, OpenOptions};
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, SystemTime};

const RECORD_LIMIT: u64 = 4 * 1024 * 1024;

/// A file's own record.
const OWN_RECORD: u32 = 1;
/// A line of a folder record.
const FOLDER_RECORD: u32 = 2;
/// The own record of a file that can be continued; see [`crate::resume`].
/// Builds that do not know the version leave such a record, and the file it
/// names, alone.
const RESUME_RECORD: u32 = 3;
/// An uncertain publication. Both standalone records and folder lines can
/// enter this terminal state. Older readers ignore an unknown version instead
/// of deleting a file on the strength of an earlier checkpoint.
const REVIEW_RECORD: u32 = 4;

mod kept;
#[cfg(test)]
mod kept_tests;
mod renumbered;
use renumbered::ReplaceLook;
pub use renumbered::VerifiedBackup;

pub use kept::{discard_checkpoint, kept_files, Discard, KeptFile, TakenOver};

#[derive(Clone, Serialize, Deserialize)]
struct Record {
    version: u32,
    source: String,
    destination: PathBuf,
    staged: PathBuf,
    staged_id: FileIdentity,
    backup: Option<(PathBuf, FileIdentity)>,
    #[serde(default)]
    committed: bool,
    /// Set for a file whose source is deleted once the file has its final
    /// name (a move): the length of the complete file. When the source is
    /// gone, what lies under the partial name is the only copy.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    moved: Option<u64>,
    /// New direct copies record the intended length before the first write.
    /// When finalization failed without a writable journal, recovery still
    /// knows which files may have completed under their real names.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    direct_len: Option<u64>,
    /// A completed move of a hidden source cannot advertise completion
    /// by dropping Hidden. Bind the completed bytes to the staged identity.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    hidden_digest: Option<[u8; 32]>,
    /// Set with `backup` on a volume that gives a renamed file a new ID.
    #[serde(
        default,
        skip_serializing_if = "Option::is_none",
        deserialize_with = "renumbered::decode_look"
    )]
    look: Option<ReplaceLook>,
    /// The file that had the destination's name was sent to the Recycle Bin
    /// for this one to take the name, or was about to be. A stop before the
    /// new file had the name leaves the name free and the original in the
    /// bin: recovery says so.
    #[serde(default, skip_serializing_if = "is_false")]
    recycled: bool,
    /// Set for a file that can be continued (version 3): what its source
    /// was, and which pass made the partial file's name.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    resume: Option<crate::resume::Header>,
    /// Each new lease for a retained file gets its own cleanup receipt.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    generation: Option<u64>,
}

fn is_false(value: &bool) -> bool {
    !*value
}

impl Record {
    /// Keep the uncertain file, its rollback data and its record together.
    /// Do not infer that publication succeeded from an ID or size match.
    fn check_review(&self) -> Result<(), String> {
        if self.version == REVIEW_RECORD {
            return Err(format!(
                "{} Verify the source and destination before retrying [{}]",
                crate::reliability::UNCERTAIN_DESTINATION_PREFIX,
                self.destination.display()
            ));
        }
        Ok(())
    }

    /// Whether the file a Replace moved aside lies under its backup name.
    fn backup_is_there(&self) -> bool {
        let Some((backup, id)) = &self.backup else {
            return false;
        };
        match &self.look {
            Some(look) => look.matches_backup(backup),
            None => matches(backup, id),
        }
    }

    /// Whether the file under the final name is the one the Replace put
    /// there: only then may the original go.
    fn is_placed(&self) -> bool {
        let Some(look) = self.look else {
            return matches(&self.destination, &self.staged_id);
        };
        self.previous_name_absent() && look.matches_placed(&self.destination)
    }

    fn previous_name_absent(&self) -> bool {
        // Where a look was noted, the ID says nothing: the file was renamed
        // and has another, and the ID it had is the place of an entry in
        // its folder, which a stranger's new file can be given.
        // The name the file had before: its partial name, or, in a swap,
        // which has no partial file, the source.
        let came_from = if self.staged == self.destination {
            Path::new(&self.source)
        } else {
            self.staged.as_path()
        };
        matches!(name_present(came_from), Ok(false))
    }
}

pub struct StagingLease {
    record: Record,
    /// The staging file this lease created, still open, for the first copy
    /// attempt to write through (no second create/open round trip).
    staged_file: Option<File>,
    home: Home,
    /// Set by `finish` and by an `abort` that cleaned up. A lease that ends
    /// any other way leaves its record for recovery.
    settled: bool,
    /// The list of the folders the lease's transfer writes into, which is
    /// told when the lease ends with something left behind.
    list: Option<Arc<crate::open_list::OpenList>>,
    /// For a file that can be continued: what its record's checkpoints say
    /// is on the drive.
    kept: Option<crate::resume::Kept>,
}

#[derive(Default)]
struct Intent {
    moved: Option<u64>,
    direct_len: Option<u64>,
}

/// Where a lease's record is kept.
enum Home {
    /// The file's own record, open and locked.
    Own { path: PathBuf, file: File },
    /// A line in the folder record.
    Folder {
        record: Arc<FolderRecord>,
        unsettled: Arc<Unsettled>,
    },
}

/// Where the own record of the file staged at `staged` lies. `None` for a
/// path without a file name, which no transfer stages; a record that names
/// one is not a transfer's.
fn record_path(staged: &Path) -> Option<PathBuf> {
    let base = if staged
        .file_name()
        .is_some_and(|n| n.to_string_lossy().ends_with(".sumafile-partial"))
    {
        staged.to_path_buf()
    } else {
        crate::staging::staging_path_for(staged, "ownership").ok()?
    };
    let mut name = base.as_os_str().to_os_string();
    name.push(".state");
    Some(PathBuf::from(name))
}

/// A record left by an earlier attempt at the same staged path whose cleanup
/// failed (the partial was still held open, say): nobody holds it any more, so
/// its artifacts are recovered and the record reused, instead of every retry of
/// the file failing on "record exists" until the folder is visited again.
fn reclaim_abandoned(path: &Path, staged: &Path, original: String) -> Result<File, String> {
    let Ok(mut file) = open_locked(path, false) else {
        // Held by a live lease: the original refusal stands.
        return Err(original);
    };
    let mut bytes = Vec::new();
    (&mut file)
        .take(RECORD_LIMIT)
        .read_to_end(&mut bytes)
        .map_err(|e| format!("Read abandoned transfer record [{}]: {e}", path.display()))?;
    let Some(end) = bytes.iter().rposition(|byte| *byte == b'\n') else {
        // Not one complete line: a transfer stopped between creating the
        // record and writing it, or its first write was cut short. It names
        // nothing, and nobody holds it (it was locked just now), so it is
        // taken over. Left alone, it refused every later transfer of this
        // file until recovery found it a day old.
        return emptied(file, path);
    };
    // The record's state is its last line that is one: the record of a
    // file that can be continued has checkpoint lines after it.
    let Some((record, _)) = kept::state_of(&bytes[..end]) else {
        return Err(original);
    };
    record.check_review()?;
    if !matches!(record.version, OWN_RECORD | RESUME_RECORD) || !same_path(&record.staged, staged) {
        return Err(original);
    }
    recover(&record, &mut Report::default())?;
    emptied(file, path)
}

/// An abandoned record, emptied for the lease that takes it over.
fn emptied(mut file: File, path: &Path) -> Result<File, String> {
    crate::ops::crash_point(crate::ops::Op::Set, path);
    file.set_len(0)
        .and_then(|()| file.seek(SeekFrom::Start(0)).map(|_| ()))
        .map_err(|e| format!("Reset abandoned transfer record [{}]: {e}", path.display()))?;
    Ok(file)
}

fn open_locked(path: &Path, create: bool) -> Result<File, String> {
    crate::ops::record(crate::ops::Op::Open, path);
    if create {
        crate::ops::crash_point(crate::ops::Op::Open, path);
    }
    let file = OpenOptions::new()
        .read(true)
        .write(true)
        .create_new(create)
        .open(path)
        .map_err(|e| format!("Open transfer ownership record [{}]: {e}", path.display()))?;
    crate::ops::record(crate::ops::Op::Lock, path);
    file.try_lock()
        .map_err(|e| format!("Transfer artifact is in use [{}]: {e}", path.display()))?;
    Ok(file)
}

impl StagingLease {
    /// The object the journal recorded when the staging name was exclusively claimed.
    pub fn staged_identity(&self) -> FileIdentity {
        self.record.staged_id
    }

    /// `overwrite` is only for an in-place replacement (`staged == destination`):
    /// the existing destination is truncated and rewritten, so an interrupted
    /// copy leaves no original to restore.
    pub fn begin(
        source: &str,
        destination: &Path,
        staged: &Path,
        overwrite: bool,
    ) -> Result<Self, String> {
        Self::begin_recorded(
            source,
            destination,
            staged,
            overwrite,
            Intent::default(),
            None,
            false,
        )
    }

    /// A direct copy creates its final name exclusively. The initial record
    /// must already protect a possibly complete file on a disconnected share.
    pub fn begin_direct(source: &str, destination: &Path, length: u64) -> Result<Self, String> {
        Self::begin_recorded(
            source,
            destination,
            destination,
            false,
            Intent {
                moved: None,
                direct_len: Some(length),
            },
            None,
            false,
        )
    }

    /// [`Self::begin`] for a file that is never written over, of a transfer
    /// that may be a move. `moved` is the source's length when the source is
    /// deleted once the file is complete; recovery then never deletes the
    /// file while its source is gone.
    pub fn begin_for_move(
        source: &str,
        destination: &Path,
        staged: &Path,
        moved: Option<u64>,
    ) -> Result<Self, String> {
        Self::begin_recorded(
            source,
            destination,
            staged,
            false,
            Intent {
                moved,
                direct_len: None,
            },
            None,
            false,
        )
    }

    fn begin_recorded(
        source: &str,
        destination: &Path,
        staged: &Path,
        overwrite: bool,
        intent: Intent,
        resume: Option<crate::resume::Header>,
        deny_writers: bool,
    ) -> Result<Self, String> {
        let path = record_path(staged).ok_or_else(|| {
            format!(
                "Transfer destination has no file name: {}",
                staged.display()
            )
        })?;
        // Recovery runs once per directory before scheduling. An existing
        // unrecorded partial cannot establish ownership and is left intact.
        let file = match open_locked(&path, true) {
            Ok(file) => file,
            Err(error) if path_exists_no_follow(&path) => reclaim_abandoned(&path, staged, error)?,
            Err(error) => return Err(error),
        };
        let stage = match open_staged(
            staged,
            overwrite && staged == destination,
            staged != destination,
            deny_writers,
            false,
        ) {
            Ok(file) => file,
            Err(error) => {
                crate::ops::crash_point(crate::ops::Op::Delete, &path);
                let _ = fs::remove_file(&path);
                return Err(format!(
                    "Create owned transfer staging [{}]: {error}",
                    staged.display()
                ));
            }
        };
        Self::with_record(
            source,
            destination,
            staged,
            path,
            file,
            Some(stage),
            intent,
            resume,
        )
    }

    pub fn record_created(source: &str, destination: &Path, staged: &Path) -> Result<Self, String> {
        let path = record_path(staged).ok_or_else(|| {
            format!(
                "Transfer destination has no file name: {}",
                staged.display()
            )
        })?;
        let file = open_locked(&path, true)?;
        Self::with_record(
            source,
            destination,
            staged,
            path,
            file,
            None,
            Intent::default(),
            None,
        )
    }

    #[allow(clippy::too_many_arguments)]
    fn with_record(
        source: &str,
        destination: &Path,
        staged: &Path,
        path: PathBuf,
        file: File,
        staged_file: Option<File>,
        intent: Intent,
        resume: Option<crate::resume::Header>,
    ) -> Result<Self, String> {
        let staged_id = match &staged_file {
            Some(handle) => identity_from_handle(handle, staged)?,
            None => file_identity(staged)?,
        };
        let mut lease = Self {
            kept: resume.as_ref().map(|_| crate::resume::Kept::default()),
            record: Record {
                version: if resume.is_some() {
                    RESUME_RECORD
                } else {
                    OWN_RECORD
                },
                source: source.into(),
                destination: destination.into(),
                staged: staged.into(),
                staged_id,
                backup: None,
                committed: false,
                moved: intent.moved,
                direct_len: intent.direct_len,
                look: None,
                recycled: false,
                hidden_digest: None,
                generation: resume.as_ref().map(|_| kept::new_generation()),
                resume,
            },
            staged_file,
            home: Home::Own { path, file },
            settled: false,
            list: None,
        };
        if let Err(error) = lease.persist() {
            // Nothing was recorded, so nothing must be left behind: an empty
            // record plus an unowned partial would otherwise live on forever.
            let staged = lease.record.staged.clone();
            let owns_stage = lease.staged_file.is_some();
            let record_path = match &lease.home {
                Home::Own { path, .. } => Some(path.clone()),
                Home::Folder { .. } => None,
            };
            drop(lease);
            if let Some(record_path) = record_path {
                crate::ops::crash_point(crate::ops::Op::Delete, &record_path);
                let _ = fs::remove_file(&record_path);
            }
            if owns_stage {
                crate::ops::crash_point(crate::ops::Op::Delete, &staged);
                let _ = fs::remove_file(&staged);
            }
            return Err(error);
        }
        Ok(lease)
    }

    /// Names the list of the folders this lease's transfer writes into. A
    /// lease that ends with its file or its record left behind says so to
    /// the list, which then stays for the next start to recover the folder.
    /// The leases of [`FolderRecords::begin`] have their list already.
    pub fn in_list(mut self, list: Option<Arc<crate::open_list::OpenList>>) -> Self {
        self.list = list;
        self
    }

    /// The open staging handle, once. Later calls return `None` so retries
    /// reopen the partial file and resume it.
    pub fn take_staged_file(&mut self) -> Option<File> {
        self.staged_file.take()
    }

    /// Writes the record as it now stands: to the file's own record, synced,
    /// or as a line of the folder record, synced when `durable`.
    fn persist_as(&mut self, durable: bool) -> Result<(), String> {
        match &mut self.home {
            Home::Own { path, file } => persist_own(file, path, &self.record),
            Home::Folder { record, .. } => record.append(&self.record, durable),
        }
    }

    fn persist(&mut self) -> Result<(), String> {
        self.persist_as(true)
    }

    /// Records where the existing destination is moved aside to, before it is
    /// moved. This is written to disk whichever kind of record the lease has:
    /// it is what brings the original back after an interrupted Replace.
    pub fn backup_intent(&mut self, path: &Path, original: &Path) -> Result<(), String> {
        let (id, look) = crate::staging::identity_and_look(original)?;
        let backup = (path.into(), id);
        // Where a rename gives a file a new ID, the record also says what
        // the original and the file that takes its name look like. The
        // partial file is complete by now.
        let look = if let Some(info) = look {
            // Close any unused writer before taking a read-only snapshot.
            drop(self.staged_file.take());
            Some(ReplaceLook::capture(
                original,
                id,
                info,
                &self.record.staged,
                self.record.staged_id,
            )?)
        } else {
            None
        };
        if self.record.backup.as_ref() == Some(&backup) && self.record.look == look {
            return Ok(());
        }
        let previous = (
            self.record.backup.replace(backup),
            std::mem::replace(&mut self.record.look, look),
        );
        if let Err(error) = self.persist() {
            (self.record.backup, self.record.look) = previous;
            return Err(error);
        }
        Ok(())
    }

    /// Records that the existing destination goes to the Recycle Bin, before
    /// it goes. Written to disk whichever kind of record the lease has: a
    /// stop before the new file has the name leaves the name free, and this
    /// is what tells recovery where the original is.
    pub fn recycle_intent(&mut self) -> Result<(), String> {
        if self.record.recycled {
            return Ok(());
        }
        self.record.recycled = true;
        if let Err(error) = self.persist() {
            self.record.recycled = false;
            return Err(error);
        }
        // Recovery at start reads this record only if it looks into the
        // folder, and it looks into the folders of the task's list on disk.
        if let Some(list) = &self.list {
            list.settle();
        }
        Ok(())
    }

    /// Written after verification and before the file is given its final
    /// name. A later read checks the digest again before recovering this move.
    pub fn confirm_hidden_move(&mut self, digest: [u8; 32]) -> Result<(), String> {
        if self.record.moved.is_none() || self.record.destination == self.record.staged {
            return Err("Expected a staged move of a hidden file".into());
        }
        let previous = self.record.hidden_digest.replace(digest);
        if let Err(error) = self.persist() {
            self.record.hidden_digest = previous;
            return Err(error);
        }
        Ok(())
    }

    pub fn owns_staged(&self) -> bool {
        self.check_staged().is_ok()
    }

    /// Preserve the difference between lookup failure, a missing name and
    /// a replaced file. None of them authorizes another rename or cleanup.
    pub fn check_staged(&self) -> Result<(), String> {
        self.record.check_review()?;
        crate::staging::check_identity(&self.record.staged, self.record.staged_id)
    }

    /// A path rename does not pin either object. Before removing the original,
    /// require the same proof of both identities as interrupted recovery.
    pub(crate) fn check_replacement(
        &mut self,
    ) -> Result<VerifiedBackup, crate::reliability::Failure> {
        self.record
            .verified_backup()
            .map_err(|error| self.uncertain_destination(error))
    }

    /// Freeze this lease before reporting a publication that may have been
    /// applied. Leave the in-memory guard in effect even if the share is
    /// unavailable and the review line cannot be made durable.
    pub fn uncertain_destination(
        &mut self,
        reason: impl std::fmt::Display,
    ) -> crate::reliability::Failure {
        let mut message = format!(
            "{} {}. Verify the original and destination before retrying [{}]",
            crate::reliability::UNCERTAIN_DESTINATION_PREFIX,
            reason,
            self.record.destination.display()
        );
        if self.record.version != REVIEW_RECORD {
            self.record.version = REVIEW_RECORD;
            if let Err(error) = self.persist() {
                message.push_str(&format!(". Could not persist the review record: {error}"));
            }
        }
        crate::reliability::Failure::from(message)
    }

    /// Retire only this attempt's record after a lost rename response.
    /// The caller matched stable source and destination contents, with no
    /// staging name left. This cannot authorize deletion or a replacement.
    pub fn finish_verified_copy(mut self) -> Result<(), String> {
        if self.record.moved.is_some()
            || self.record.backup.is_some()
            || self.record.recycled
            || self.record.staged == self.record.destination
            || !fs::symlink_metadata(&self.record.staged)
                .is_err_and(|e| e.kind() == std::io::ErrorKind::NotFound)
        {
            return Err("Cannot retire the unresolved staging record".into());
        }
        if self.record.version == REVIEW_RECORD {
            // A folder log can outlive a sibling failure, and removal of an
            // individual journal can fail on a share. Supersede the uncertain
            // line in either case before declaring this attempt complete.
            self.record.version = match self.home {
                Home::Folder { .. } => FOLDER_RECORD,
                Home::Own { .. } if self.record.resume.is_some() => RESUME_RECORD,
                Home::Own { .. } => OWN_RECORD,
            };
            if let Err(error) = self.persist() {
                self.record.version = REVIEW_RECORD;
                return Err(error);
            }
        }
        self.finish()
    }

    /// Ends a completed lease. A direct copy without a durable completion
    /// or removal receipt is reported for review.
    pub fn finish(mut self) -> Result<(), String> {
        self.record.check_review()?;
        if matches!(self.home, Home::Folder { .. }) {
            // A line needs no ending: the file is no longer under its partial
            // name, which is all recovery looks for. The folder record goes
            // when the pass is done with the folder.
            self.settled = true;
            return Ok(());
        }
        let Home::Own { path, .. } = &self.home else {
            self.settled = true;
            return Ok(());
        };
        let path = path.clone();
        // Removing the record is the completion: with no record, recovery has
        // nothing to act on. It needs no space, where writing a completion
        // mark first failed on a full volume and left a finished file to be
        // deleted as unfinished.
        crate::ops::record(crate::ops::Op::Delete, &path);
        crate::ops::crash_point(crate::ops::Op::Delete, &path);
        let removed = fs::remove_file(&path)
            .map_err(|e| format!("Remove transfer ownership record [{}]: {e}", path.display()));
        let Err(error) = removed else {
            self.settled = true;
            return Ok(());
        };
        if self.record.staged == self.record.destination {
            // A file written under its final name whose record cannot be
            // removed: the record must at least say that the file is
            // complete. When that cannot be written either, the lease stays
            // unsettled and the file must not be reported as copied.
            self.record.committed = true;
            if let Err(mark) = self.persist() {
                if self.record.direct_len.is_some() {
                    return Err(self
                        .uncertain_destination(format!("{error}. {mark}"))
                        .to_string());
                }
                // Left in place, the file would be deleted by recovery at
                // some later transfer into the folder, perhaps after it had
                // been opened or changed. It is removed now, while it is
                // still nobody's but this transfer's.
                self.record.committed = false;
                let removed = if self.owns_staged() {
                    cleanup_owned_file(&self.record.staged)
                } else {
                    Ok(())
                };
                return Err(match removed {
                    Ok(()) => format!("{error}; {mark}"),
                    Err(removed) => format!("{error}; {mark}; {removed}"),
                });
            }
        }
        // The file is complete and recovery will leave it alone: a record that
        // names a partial file that is gone, or one marked complete, is
        // removed the next time the folder is visited, or at the next start:
        // the list stays.
        log::warn!("{error}");
        if let Some(list) = &self.list {
            list.left_behind();
        }
        self.settled = true;
        Ok(())
    }

    pub fn abort(self) -> Result<(), String> {
        // A clean-up that fails leaves the lease unsettled, and with it the
        // record, for the next try of this file or the next visit to the folder.
        self.abort_or_keep().map_err(|(_, error)| error)
    }

    /// [`Self::abort`] that hands the lease back, unsettled and with its
    /// partial file and record as they were, when the partial cannot be
    /// deleted yet: its owner can try again.
    pub fn abort_or_keep(self) -> Result<(), (Option<Box<Self>>, String)> {
        if let Err(error) = clean_up(&self.record, &mut Report::default()) {
            return Err((Some(Box::new(self)), error));
        }
        self.finish().map_err(|error| (None, error))
    }
}

impl Drop for StagingLease {
    fn drop(&mut self) {
        if self.settled {
            return;
        }
        if let Some(list) = &self.list {
            list.left_behind();
        }
        // The file's own record simply stays on disk. A line of the folder
        // record is remembered, so that the record is kept when the pass ends
        // and a later try of the same file can take the partial over.
        if let Home::Folder { record, unsettled } = &self.home {
            unsettled.add(self.record.clone(), record.clone());
        }
    }
}

/// Creates the staging file for exclusive use. `overwrite` is for a write
/// straight over an existing destination; `hidden` for a file under a
/// temporary name, which is hidden while it is written.
#[cfg_attr(not(windows), allow(unused_variables))]
fn open_staged(
    staged: &Path,
    overwrite: bool,
    hidden: bool,
    deny_writers: bool,
    read_data: bool,
) -> std::io::Result<File> {
    crate::ops::record(crate::ops::Op::Open, staged);
    crate::ops::crash_point(crate::ops::Op::Open, staged);
    let mut options = OpenOptions::new();
    if overwrite {
        options.write(true).create(true).truncate(true);
    } else {
        options.write(true).create_new(true);
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::{
            FILE_ATTRIBUTE_HIDDEN, FILE_FLAG_SEQUENTIAL_SCAN,
        };
        const GENERIC_WRITE: u32 = 0x4000_0000;
        const DELETE: u32 = 0x0001_0000;
        options.custom_flags(FILE_FLAG_SEQUENTIAL_SCAN);
        // A partial file, under its temporary name, is hidden and is given
        // its final name through this handle, which takes delete access; see
        // `staging::promote_leased_with_policy`. Other handles to it share
        // delete access, as `std` opens files. A file written directly under
        // its final name is never renamed, and a folder may let a file be
        // created and written but not deleted.
        if hidden {
            // Compression control and EA verification must use this same
            // guarded file object. Never reopen the staging name for them.
            let read = if read_data {
                windows_sys::Win32::Storage::FileSystem::FILE_READ_DATA
                    | windows_sys::Win32::Storage::FileSystem::FILE_READ_EA
            } else {
                0
            };
            options.access_mode(GENERIC_WRITE | DELETE | read);
            if deny_writers {
                options.share_mode(windows_sys::Win32::Storage::FileSystem::FILE_SHARE_READ);
            }
            options.attributes(FILE_ATTRIBUTE_HIDDEN);
        }
    }
    options.open(staged)
}

/// The record of every destination folder a pass writes into: one file per
/// folder, shared by the files the pass copies there, a line per file.
///
/// A file's own record costs a create, a write, a sync and a delete for every
/// file copied. Here a file costs one line appended to a record that is
/// already open. A line holds what a file's own record holds, so recovery
/// still acts only on the very file that was recorded.
///
/// A line is not written to disk before the file's bytes are. After a power
/// loss a partial file may therefore have no line; recovery leaves such a file
/// alone, as it leaves every unrecorded file. The line that says where a
/// replaced file was moved aside to is written to disk first, as before.
///
/// A folder's record is replaced by a fresh one when it is full, and is
/// deleted when the last file recorded in it is done. A pass keeps the records
/// of the folders it used last open, and closes them all when it ends.
pub struct FolderRecords {
    operation: String,
    rotate_at: u64,
    keep_open: usize,
    open: Mutex<OpenRecords>,
    unsettled: Arc<Unsettled>,
    /// The list of the folders the pass's transfer writes into, when it
    /// keeps one.
    list: Option<Arc<crate::open_list::OpenList>>,
}

#[derive(Default)]
struct OpenRecords {
    by_folder: HashMap<String, OpenRecord>,
    clock: u64,
}

struct OpenRecord {
    slot: Arc<FolderSlot>,
    used: u64,
}

/// A folder's current record, behind a lock of the folder's own: creating,
/// replacing and closing a record holds up only the files of its folder.
#[derive(Default)]
struct FolderSlot {
    record: Mutex<Option<Arc<FolderRecord>>>,
}

impl FolderSlot {
    /// Whether no file of the pass is being recorded in this folder: nothing
    /// but the slot refers to its record, and nobody is changing it now.
    fn idle(&self) -> bool {
        self.record.try_lock().is_ok_and(|record| {
            record
                .as_ref()
                .is_none_or(|record| Arc::strong_count(record) == 1)
        })
    }
}

/// A folder record holds this much before a fresh one takes over.
const ROTATE_BYTES: u64 = 256 * 1024;
/// How many folder records a pass keeps open for folders it is not writing to.
const OPEN_FOLDER_RECORDS: usize = 64;

impl FolderRecords {
    /// The records of a pass of the running task `operation_id`, with the
    /// list that task keeps, when it keeps one.
    pub fn new(operation_id: &str) -> Self {
        Self::listed(operation_id, crate::open_list::of(operation_id))
    }

    /// The records of a pass that writes the folders it enters into `list`.
    pub fn listed(operation_id: &str, list: Option<Arc<crate::open_list::OpenList>>) -> Self {
        Self {
            list,
            ..Self::with_limits(operation_id, ROTATE_BYTES, OPEN_FOLDER_RECORDS)
        }
    }

    /// The list of the folders this pass's transfer writes into.
    pub fn list(&self) -> Option<Arc<crate::open_list::OpenList>> {
        self.list.clone()
    }

    /// Says that the pass is about to create something in `folder`, for a
    /// file that keeps a record of its own (one written directly, a link, a
    /// file a same-drive Replace moves aside). [`Self::begin`] says it for
    /// its own files.
    pub fn enter(&self, folder: &Path) {
        if let Some(list) = &self.list {
            list.enter(folder);
        }
    }

    fn with_limits(operation_id: &str, rotate_at: u64, keep_open: usize) -> Self {
        Self {
            operation: operation_id.to_string(),
            rotate_at,
            keep_open,
            open: Mutex::new(OpenRecords::default()),
            unsettled: Arc::new(Unsettled::default()),
            list: None,
        }
    }

    /// Creates the partial file `staged` for `destination` and records it in
    /// the record of its folder. A partial file already there is taken over
    /// only when an earlier try of this pass left it.
    ///
    /// `moved` is the source's length when the source is deleted once the
    /// file has its final name; recovery then never deletes the file while
    /// its source is gone.
    pub fn begin(
        &self,
        source: &str,
        destination: &Path,
        staged: &Path,
        moved: Option<u64>,
    ) -> Result<StagingLease, String> {
        self.begin_with_sharing(source, destination, staged, moved, false)
    }

    /// Deny other writers and deletion while a single-handle move is in progress.
    pub fn begin_with_sharing(
        &self,
        source: &str,
        destination: &Path,
        staged: &Path,
        moved: Option<u64>,
        deny_writers: bool,
    ) -> Result<StagingLease, String> {
        self.begin_with_access(source, destination, staged, moved, deny_writers, false)
    }

    /// A create-only copy whose compression is set and extended attributes
    /// verified on the original handle. Ordinary writes and moves keep their
    /// original permissions.
    pub fn begin_compression_capable_copy(
        &self,
        source: &str,
        destination: &Path,
        staged: &Path,
    ) -> Result<StagingLease, String> {
        self.begin_with_access(source, destination, staged, None, true, true)
    }

    fn begin_with_access(
        &self,
        source: &str,
        destination: &Path,
        staged: &Path,
        moved: Option<u64>,
        deny_writers: bool,
        read_data: bool,
    ) -> Result<StagingLease, String> {
        let directory = staged
            .parent()
            .ok_or_else(|| "Cannot get destination directory".to_string())?;
        // Before the partial file exists: a stop right after it is created
        // leaves a file no record names, and the list is what finds it.
        self.enter(directory);
        let create = || open_staged(staged, false, true, deny_writers, read_data);
        let stage = match create() {
            Ok(file) => file,
            Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => {
                match self.unsettled.reclaim(staged) {
                    Ok(()) => {}
                    // Not left by this pass. An earlier pass of the task may
                    // have left it with its record, which is no longer held:
                    // recovery of the folder deals with exactly that, and
                    // with nothing a running pass or anyone else owns.
                    Err(Reclaim::NotOurs) => {
                        let _ = recover_directory(directory);
                    }
                    Err(Reclaim::Failed(reason)) => {
                        return Err(format!(
                            "Create owned transfer staging [{}]: {error}; {reason}",
                            staged.display()
                        ))
                    }
                }
                create().map_err(|error| {
                    format!(
                        "Create owned transfer staging [{}]: {error}",
                        staged.display()
                    )
                })?
            }
            Err(error) => {
                return Err(format!(
                    "Create owned transfer staging [{}]: {error}",
                    staged.display()
                ))
            }
        };
        // From here the partial file is this pass's own: it was created just
        // now, so removing it when it cannot be recorded loses nothing.
        let recorded = identity_from_handle(&stage, staged).and_then(|staged_id| {
            let record = Record {
                version: FOLDER_RECORD,
                source: source.into(),
                destination: destination.into(),
                staged: staged.into(),
                staged_id,
                backup: None,
                committed: false,
                moved,
                direct_len: None,
                look: None,
                recycled: false,
                resume: None,
                hidden_digest: None,
                generation: None,
            };
            let home = self.record_for(directory)?;
            home.append(&record, false)?;
            Ok((record, home))
        });
        match recorded {
            Ok((record, home)) => Ok(StagingLease {
                record,
                staged_file: Some(stage),
                home: Home::Folder {
                    record: home,
                    unsettled: self.unsettled.clone(),
                },
                settled: false,
                list: self.list.clone(),
                kept: None,
            }),
            Err(error) => {
                drop(stage);
                crate::ops::crash_point(crate::ops::Op::Delete, staged);
                let _ = fs::remove_file(staged);
                Err(error)
            }
        }
    }

    /// Lets go of the records of the folders under `root`, a drive that
    /// dropped out and is back: their handles died with it, and a line
    /// written through one would fail. The next file of such a folder gets a
    /// fresh record. A record a file still refers to lives on until that file
    /// is done with it, and what an interrupted file left recorded on disk is
    /// taken over by the file's next try, or by recovery.
    pub fn forget_under(&self, root: &Path) {
        let prefix = path_collision_key(root);
        let forgotten: Vec<OpenRecord> = match self.open.lock() {
            Ok(mut open) => {
                let folders: Vec<String> = open
                    .by_folder
                    .keys()
                    .filter(|folder| Path::new(folder.as_str()).starts_with(&prefix))
                    .cloned()
                    .collect();
                folders
                    .iter()
                    .filter_map(|folder| open.by_folder.remove(folder))
                    .collect()
            }
            Err(_) => Vec::new(),
        };
        // Closed, and their files deleted where nothing is owed, outside
        // the lock every worker takes.
        drop(forgotten);
    }

    /// The open record of `directory`, a fresh one when there is none or the
    /// open one is full.
    ///
    /// The lock every worker takes here is held only to find the folder's
    /// slot and to choose what to close: no file is created, written or
    /// deleted under it. A record file is created under the folder's own lock,
    /// and the records closed to make room are closed after both locks are
    /// released.
    fn record_for(&self, directory: &Path) -> Result<Arc<FolderRecord>, String> {
        let key = path_collision_key(directory);
        let (slot, closed) = {
            let mut open = self
                .open
                .lock()
                .map_err(|_| "Transfer ownership records are unusable".to_string())?;
            open.clock += 1;
            let now = open.clock;
            let entry = open.by_folder.entry(key).or_insert_with(|| OpenRecord {
                slot: Arc::default(),
                used: now,
            });
            entry.used = now;
            let slot = entry.slot.clone();
            let mut closed = Vec::new();
            while open.by_folder.len() > self.keep_open {
                let idle = open
                    .by_folder
                    .iter()
                    // The slot just selected has the extra reference held above.
                    .filter(|(_, entry)| Arc::strong_count(&entry.slot) == 1 && entry.slot.idle())
                    .min_by_key(|(_, entry)| entry.used)
                    .map(|(folder, _)| folder.clone());
                let Some(idle) = idle else {
                    // Every open record has a file being copied.
                    break;
                };
                closed.extend(open.by_folder.remove(&idle));
            }
            (slot, closed)
        };
        // Closing a record deletes its file when every file in it is done.
        drop(closed);

        let mut current = slot
            .record
            .lock()
            .map_err(|_| "Transfer ownership record is unusable".to_string())?;
        if let Some(record) = current.as_ref() {
            if record.written.load(Ordering::Relaxed) < self.rotate_at {
                return Ok(record.clone());
            }
        }
        let record = FolderRecord::create(directory, &self.operation, self.list.clone())?;
        // A full record that this replaces is deleted when the last file
        // recorded in it is done, after the folder's lock is released.
        let replaced = current.replace(record.clone());
        drop(current);
        drop(replaced);
        Ok(record)
    }
}

/// One folder record on disk, open and locked for as long as anything refers
/// to it. It is deleted when the last reference goes, unless a file recorded
/// in it was left for recovery.
struct FolderRecord {
    path: PathBuf,
    file: File,
    /// Held while a line is written, so that lines do not interleave. A
    /// line's flush to disk happens after it is released.
    writing: Mutex<()>,
    written: AtomicU64,
    /// Files recorded here whose clean-up is still owed.
    unsettled: AtomicUsize,
    /// The last write failed and may have left a fragment of a line.
    torn: AtomicBool,
    /// The list of the pass's folders, told when the record could not be
    /// deleted.
    list: Option<Arc<crate::open_list::OpenList>>,
    /// When the record was opened, in the count of [`kill_open_records_under`]:
    /// a test can say that the records open at a moment died with their
    /// drive.
    #[cfg(any(test, feature = "test-support"))]
    born: u64,
}

#[cfg(any(test, feature = "test-support"))]
static KILLED: Mutex<Vec<(PathBuf, u64)>> = Mutex::new(Vec::new());
#[cfg(any(test, feature = "test-support"))]
static KILLS: AtomicU64 = AtomicU64::new(0);

/// The folder records under `root` that are open now take no further line,
/// as after their drive dropped out and came back: their handles died with
/// it. Records opened from now on are sound. For a test.
#[cfg(any(test, feature = "test-support"))]
pub fn kill_open_records_under(root: &Path) {
    let kill = KILLS.fetch_add(1, Ordering::SeqCst) + 1;
    KILLED
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .push((root.to_path_buf(), kill));
}

impl FolderRecord {
    fn create(
        directory: &Path,
        operation: &str,
        list: Option<Arc<crate::open_list::OpenList>>,
    ) -> Result<Arc<Self>, String> {
        #[cfg(test)]
        pause::at(pause::Point::Create, directory);
        let mut refused = None;
        // The number tells apart the records one pass has in a folder: a full
        // one and its successor, or one an earlier pass of the task left.
        for number in 0..1000u32 {
            let path = folder_record_path(directory, operation, number);
            match open_locked(&path, true) {
                Ok(file) => {
                    return Ok(Arc::new(Self {
                        path,
                        file,
                        writing: Mutex::new(()),
                        written: AtomicU64::new(0),
                        unsettled: AtomicUsize::new(0),
                        torn: AtomicBool::new(false),
                        list,
                        #[cfg(any(test, feature = "test-support"))]
                        born: KILLS.load(Ordering::SeqCst),
                    }))
                }
                Err(_) if path_exists_no_follow(&path) => continue,
                Err(error) => {
                    refused = Some(error);
                    break;
                }
            }
        }
        Err(refused.unwrap_or_else(|| {
            format!(
                "Could not choose a transfer ownership record name in [{}]",
                directory.display()
            )
        }))
    }

    /// Adds `record` as one line, in one write. `durable` writes it to disk
    /// before returning.
    fn append(&self, record: &Record, durable: bool) -> Result<(), String> {
        // Path conversion and JSON escaping can run on all the workers.
        // Reserve the first byte for the separator needed after a torn write.
        let mut encoded = Vec::with_capacity(
            256 + record.source.len()
                + record.destination.as_os_str().len()
                + record.staged.as_os_str().len(),
        );
        encoded.push(b'\n');
        serde_json::to_writer(&mut encoded, &record.for_storage()).map_err(|e| e.to_string())?;
        encoded.push(b'\n');
        let writing = self
            .writing
            .lock()
            .map_err(|_| "Transfer ownership record is unusable".to_string())?;
        let mut file = &self.file;
        let line = if self.torn.load(Ordering::Relaxed) {
            &encoded[..]
        } else {
            &encoded[1..]
        };
        let written = self.written.load(Ordering::Relaxed);
        if written.saturating_add(line.len() as u64) > RECORD_LIMIT {
            return Err(
                "Transfer ownership record is full; artifacts retained for recovery".into(),
            );
        }
        #[cfg(any(test, feature = "test-support"))]
        if KILLED
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .iter()
            .any(|(root, kill)| self.born < *kill && self.path.starts_with(root))
        {
            return Err(format!(
                "Write transfer ownership [{}]: the drive left (a test says so)",
                self.path.display()
            ));
        }
        // Nothing else writes to this file, so it is always at its end.
        crate::ops::record(crate::ops::Op::Write, &self.path);
        crate::ops::crash_point(crate::ops::Op::Write, &self.path);
        if let Err(error) = file.write_all(line) {
            self.torn.store(true, Ordering::Relaxed);
            return Err(format!(
                "Write transfer ownership [{}]: {error}",
                self.path.display()
            ));
        }
        self.torn.store(false, Ordering::Relaxed);
        self.written
            .store(written + line.len() as u64, Ordering::Relaxed);
        // The other files of the folder add their lines while this one waits
        // for the disk; the flush writes theirs too, which does no harm. It
        // goes through a handle of its own: Windows carries out the requests
        // on one handle opened without overlapped I/O one after another, so a
        // flush on the record's handle held up the other files' writes on it.
        drop(writing);
        if durable {
            #[cfg(test)]
            pause::at(pause::Point::Flush, &self.path);
            crate::ops::record(crate::ops::Op::Open, &self.path);
            let flushed = match OpenOptions::new().write(true).open(&self.path) {
                Ok(own) => {
                    crate::ops::record(crate::ops::Op::Flush, &self.path);
                    crate::ops::crash_point(crate::ops::Op::Flush, &self.path);
                    own.sync_all()
                }
                Err(_) => {
                    crate::ops::record(crate::ops::Op::Flush, &self.path);
                    crate::ops::crash_point(crate::ops::Op::Flush, &self.path);
                    self.file.sync_all()
                }
            };
            flushed.map_err(|e| {
                format!("Persist transfer ownership [{}]: {e}", self.path.display())
            })?;
        }
        Ok(())
    }
}

impl Drop for FolderRecord {
    fn drop(&mut self) {
        if self.unsettled.load(Ordering::Relaxed) == 0 {
            // Every file recorded here was published or cleaned up.
            crate::ops::record(crate::ops::Op::Delete, &self.path);
            crate::ops::crash_point(crate::ops::Op::Delete, &self.path);
            match fs::remove_file(&self.path) {
                Ok(()) => {}
                Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
                Err(error) => {
                    // Left on disk, it is recovery's to remove: the list
                    // stays so that the next start looks here.
                    log::warn!(
                        "Remove transfer ownership record [{}]: {error}",
                        self.path.display()
                    );
                    if let Some(list) = &self.list {
                        list.left_behind();
                    }
                }
            }
        }
    }
}

/// The files of a pass whose lease ended without `finish` or a clean `abort`:
/// what recovery, or a later try of the same file, still has to deal with.
#[derive(Default)]
struct Unsettled {
    by_staged: Mutex<HashMap<String, (Record, Arc<FolderRecord>)>>,
}

impl Unsettled {
    fn add(&self, record: Record, home: Arc<FolderRecord>) {
        let Ok(mut by_staged) = self.by_staged.lock() else {
            // The count is never taken back, so the record stays on disk.
            home.unsettled.fetch_add(1, Ordering::Relaxed);
            return;
        };
        home.unsettled.fetch_add(1, Ordering::Relaxed);
        if let Some((_, previous)) =
            by_staged.insert(path_collision_key(&record.staged), (record, home))
        {
            // The same partial again: the earlier line is superseded.
            previous.unsettled.fetch_sub(1, Ordering::Relaxed);
        }
    }

    /// Cleans up what an earlier try of this pass left at `staged`.
    fn reclaim(&self, staged: &Path) -> Result<(), Reclaim> {
        let key = path_collision_key(staged);
        let Ok(mut by_staged) = self.by_staged.lock() else {
            return Err(Reclaim::NotOurs);
        };
        let Some((record, _)) = by_staged.get(&key) else {
            return Err(Reclaim::NotOurs);
        };
        clean_up(record, &mut Report::default()).map_err(Reclaim::Failed)?;
        if let Some((_, home)) = by_staged.remove(&key) {
            home.unsettled.fetch_sub(1, Ordering::Relaxed);
        }
        Ok(())
    }
}

/// Why a partial file already in place was not taken over.
enum Reclaim {
    /// This pass has no unsettled file under that name.
    NotOurs,
    /// It is this pass's, and cleaning it up failed.
    Failed(String),
}

/// The record of a same-volume Replace done by two renames: the file at the
/// destination is moved aside to a backup name, then the source is renamed
/// into its place.
///
/// It is the destination's own record, on disk before the first rename. It
/// says where the original goes and which file takes its place, so recovery
/// reads it like the record of any other Replace: it puts the original back
/// while the destination's name is free, and removes the backup once the
/// destination is the file that was moved in. It names no partial file, so
/// recovery removes neither the source nor the destination.
pub struct SwapRecord {
    path: PathBuf,
    /// Held, and so locked, for as long as the swap runs.
    file: File,
    record: Record,
}

impl SwapRecord {
    /// Records the swap before anything is renamed. `source` and
    /// `destination` are still where they were; nothing is at `backup`.
    pub fn begin(source: &Path, destination: &Path, backup: &Path) -> Result<Self, String> {
        Self::begin_with_backup(source, destination, backup).map_err(|error| {
            let prefix = crate::reliability::UNCERTAIN_DESTINATION_PREFIX;
            if error.starts_with(prefix) {
                return error;
            }
            // A full disk, or a directory occupying the record name, can
            // still allow a single atomic rename. Never use this fallback
            // to bypass a locked, unreadable or unresolved swap record.
            if let Some(path) = record_path(destination) {
                crate::ops::record(crate::ops::Op::Stat, &path);
                match fs::symlink_metadata(&path) {
                    Ok(metadata) if metadata.is_dir() => return error,
                    Err(missing) if definitely_absent(&missing) => return error,
                    _ => {}
                }
            }
            format!(
                "{prefix} Cannot rule out an unfinished replacement [{}]. {error}",
                destination.display()
            )
        })
    }

    fn begin_with_backup(source: &Path, destination: &Path, backup: &Path) -> Result<Self, String> {
        let path = record_path(destination).ok_or_else(|| {
            format!(
                "Transfer destination has no file name: {}",
                destination.display()
            )
        })?;
        // Failure to prove either participant must not trigger the
        // single-rename fallback used when a journal cannot be created.
        let uncertain = |error: String| {
            format!(
                "{} {error}",
                crate::reliability::UNCERTAIN_DESTINATION_PREFIX
            )
        };
        let source_id = file_identity(source).map_err(uncertain)?;
        let (destination_id, destination_look) =
            crate::staging::identity_and_look(destination).map_err(uncertain)?;
        let look = destination_look
            .map(|info| ReplaceLook::capture(destination, destination_id, info, source, source_id))
            .transpose()
            .map_err(uncertain)?;
        let record = Record {
            version: OWN_RECORD,
            source: source.to_string_lossy().into_owned(),
            destination: destination.into(),
            // The destination stands for its own partial file, complete from
            // the start: with `committed`, recovery never removes it.
            staged: destination.into(),
            // What the destination is once the swap is done: the source,
            // which keeps its identity under its new name where a volume
            // lets it. Where not, the record says what both files look like.
            staged_id: source_id,
            backup: Some((backup.into(), destination_id)),
            committed: true,
            moved: None,
            direct_len: None,
            look,
            recycled: false,
            resume: None,
            hidden_digest: None,
            generation: None,
        };
        let mut file = match open_locked(&path, true) {
            Ok(file) => file,
            Err(error) if path_exists_no_follow(&path) => {
                reclaim_abandoned(&path, destination, error)?
            }
            Err(error) => return Err(error),
        };
        if let Err(error) = persist_own(&mut file, &path, &record) {
            drop(file);
            crate::ops::crash_point(crate::ops::Op::Delete, &path);
            let _ = fs::remove_file(&path);
            return Err(error);
        }
        Ok(Self { path, file, record })
    }

    /// Records a swap that sends the existing destination to the Recycle Bin
    /// instead of moving it aside, before anything is done. There is no
    /// backup to put back: a stop after the file went to the bin leaves the
    /// name free and the source where it was, and recovery reports the name.
    pub fn begin_recycling(source: &Path, destination: &Path) -> Result<Self, String> {
        let path = record_path(destination).ok_or_else(|| {
            format!(
                "Transfer destination has no file name: {}",
                destination.display()
            )
        })?;
        let (source_id, _) = crate::staging::identity_and_look(source)?;
        let record = Record {
            version: OWN_RECORD,
            source: source.to_string_lossy().into_owned(),
            destination: destination.into(),
            // As in `begin`: the destination stands for its own partial
            // file, and with `committed` recovery never removes it.
            staged: destination.into(),
            staged_id: source_id,
            backup: None,
            committed: true,
            moved: None,
            direct_len: None,
            look: None,
            recycled: true,
            resume: None,
            hidden_digest: None,
            generation: None,
        };
        let mut file = match open_locked(&path, true) {
            Ok(file) => file,
            Err(error) if path_exists_no_follow(&path) => {
                reclaim_abandoned(&path, destination, error)?
            }
            Err(error) => return Err(error),
        };
        if let Err(error) = persist_own(&mut file, &path, &record) {
            drop(file);
            crate::ops::crash_point(crate::ops::Op::Delete, &path);
            let _ = fs::remove_file(&path);
            return Err(error);
        }
        Ok(Self { path, file, record })
    }

    /// A swap, like a staged copy, can lose its rename acknowledgement.
    /// Preserve its preconditions for review instead of replaying a rollback.
    pub fn hold_for_review(
        mut self,
        mut failure: crate::reliability::Failure,
    ) -> crate::reliability::Failure {
        self.record.version = REVIEW_RECORD;
        if !failure.is_uncertain_destination() {
            failure = crate::reliability::Failure::from(format!(
                "{} {failure}. Verify the source and destination before retrying [{}]",
                crate::reliability::UNCERTAIN_DESTINATION_PREFIX,
                self.record.destination.display()
            ));
        }
        if let Err(error) = persist_own(&mut self.file, &self.path, &self.record) {
            failure
                .message
                .push_str(&format!(". Could not persist the review record: {error}"));
        }
        failure
    }

    /// The source and the original have both been renamed by path. Do not
    /// unlink a backup unless both still match their pre-rename observations.
    pub fn verified_replacement(&self) -> Result<VerifiedBackup, String> {
        self.record.verified_backup()
    }

    /// The swap is over: both renames are done and the backup is gone, or
    /// the destination is back under its name. A swap that ends any other
    /// way drops its record without this, and recovery finishes it.
    pub fn finish(self) {
        crate::ops::record(crate::ops::Op::Delete, &self.path);
        crate::ops::crash_point(crate::ops::Op::Delete, &self.path);
        if let Err(error) = fs::remove_file(&self.path) {
            // Recovery removes it: the state it describes needs nothing done.
            log::warn!(
                "Remove transfer ownership record [{}]: {error}",
                self.path.display()
            );
        }
    }
}

fn persist_own(file: &mut File, path: &Path, record: &Record) -> Result<(), String> {
    let text = serde_json::to_vec(&record.for_storage()).map_err(|e| e.to_string())?;
    append_line(file, path, &text)
}

/// Appends one line to a file's own record, and forces it to disk.
fn append_line(file: &mut File, path: &Path, text: &[u8]) -> Result<(), String> {
    // The line and its terminator go out in one write. Recovery ignores a
    // record without a complete line, so a stop between two writes would
    // leave a record, and the partial file it names, that nothing ever
    // cleans up. It is also one request fewer for every file copied.
    let mut line = Vec::new();
    let end = file.seek(SeekFrom::End(0)).map_err(|e| e.to_string())?;
    if end > 0 {
        // An earlier write that failed may have left part of a line. Glued
        // to it, this line could not be read, and it is the record's state.
        let mut last = [0u8; 1];
        crate::ops::record(crate::ops::Op::Read, path);
        file.seek(SeekFrom::Start(end - 1))
            .and_then(|_| file.read_exact(&mut last))
            .map_err(|e| e.to_string())?;
        if last[0] != b'\n' {
            line.push(b'\n');
        }
        file.seek(SeekFrom::End(0)).map_err(|e| e.to_string())?;
    }
    line.extend_from_slice(text);
    line.push(b'\n');
    if end.saturating_add(line.len() as u64) > RECORD_LIMIT {
        return Err("Transfer ownership record is full; artifacts retained for recovery".into());
    }
    crate::ops::record(crate::ops::Op::Write, path);
    crate::ops::crash_point(crate::ops::Op::Write, path);
    file.write_all(&line).map_err(|e| e.to_string())?;
    crate::ops::record(crate::ops::Op::Flush, path);
    crate::ops::crash_point(crate::ops::Op::Flush, path);
    file.sync_all()
        .map_err(|e| format!("Persist transfer ownership [{}]: {e}", path.display()))
}

#[cfg(windows)]
fn identity_from_handle(handle: &File, staged: &Path) -> Result<FileIdentity, String> {
    crate::ops::record(crate::ops::Op::Query, staged);
    crate::staging::query_handle_id(handle).map_err(|error| {
        format!(
            "Cannot establish file identity [{}]: {error}",
            staged.display()
        )
    })
}

#[cfg(not(windows))]
fn identity_from_handle(handle: &File, staged: &Path) -> Result<FileIdentity, String> {
    use std::os::unix::fs::MetadataExt;
    crate::ops::record(crate::ops::Op::Query, staged);
    let meta = handle
        .metadata()
        .map_err(|e| format!("Cannot establish file identity [{}]: {e}", staged.display()))?;
    Ok(FileIdentity(meta.dev(), u128::from(meta.ino())))
}

fn matches(path: &Path, id: &FileIdentity) -> bool {
    crate::staging::is_recorded_file(path, id)
}

/// Absence is evidence during rollback. A timeout or access error cannot
/// establish it, nor can a missing parent directory on a disconnected share.
fn definitely_absent(error: &std::io::Error) -> bool {
    error.kind() == std::io::ErrorKind::NotFound
        && (!cfg!(windows) || error.raw_os_error() != Some(3))
}

fn name_present(path: &Path) -> Result<bool, String> {
    crate::ops::record(crate::ops::Op::Stat, path);
    match fs::symlink_metadata(path) {
        Ok(_) => Ok(true),
        Err(error) if definitely_absent(&error) => Ok(false),
        Err(error) => Err(format!(
            "Inspect recovery path [{}]: {error}",
            path.display()
        )),
    }
}

/// A move deletes its source once the file has its final name. If that rename
/// did not survive (a power loss, a drive pulled out), the file is back under
/// its partial name while its source is gone: it is the only copy, and an
/// "abandoned partial" only by its name.
fn is_only_copy(record: &Record) -> bool {
    moved_source_guard(record).is_err()
}

/// A dead move may discard its staged data only when the original survives.
/// Keep the source stable through cleanup. Old records have no source ID and
/// even a file that kept its ID may have been edited in place. Compare full
/// length candidates on open handles, including hidden files and expired
/// checkpoints. Short partials cannot be the published file of a finished move.
fn moved_source_guard(record: &Record) -> Result<Option<File>, ()> {
    let Some(length) = record.moved else {
        return Ok(None);
    };
    if record.committed || !name_present(&record.staged).map_err(|_| ())? {
        return Ok(None);
    }
    let open = |path: &Path| -> Result<File, ()> {
        if !fs::symlink_metadata(path).is_ok_and(|meta| meta.is_file()) {
            return Err(());
        }
        let mut options = OpenOptions::new();
        options.read(true);
        #[cfg(windows)]
        {
            use std::os::windows::fs::OpenOptionsExt;
            use windows_sys::Win32::Storage::FileSystem::{
                FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ,
            };
            options
                .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT)
                .share_mode(FILE_SHARE_READ);
        }
        options.open(path).map_err(|_| ())
    };
    let mut source = open(Path::new(&record.source))?;
    let meta = source.metadata().map_err(|_| ())?;
    if !meta.is_file() || meta.len() != length {
        return Err(());
    }
    if let Some(header) = &record.resume {
        if header.source_len != length
            || meta.modified().ok().map(crate::resume::modified_nanos)
                != Some(header.source_modified)
            || header
                .source_id
                .is_some_and(|id| crate::staging::open_file_identity(&source) != Some(id))
        {
            return Err(());
        }
        #[cfg(windows)]
        if header
            .source_change
            .is_some_and(|stamp| crate::staging::file_change_time(&source) != Some(stamp))
        {
            return Err(());
        }
    }
    let mut staged = open(&record.staged)?;
    let part = staged.metadata().map_err(|_| ())?;
    if !part.is_file() || part.len() > length {
        return Err(());
    }
    if part.len() == length {
        let mut left = vec![0; 64 * 1024];
        let mut right = vec![0; 64 * 1024];
        let mut remaining = length;
        while remaining != 0 {
            let n = remaining.min(left.len() as u64) as usize;
            source.read_exact(&mut left[..n]).map_err(|_| ())?;
            staged.read_exact(&mut right[..n]).map_err(|_| ())?;
            if left[..n] != right[..n] {
                return Err(());
            }
            remaining -= n as u64;
        }
    }
    Ok(Some(source))
}

/// A hidden file can have reached its full length with holes, and a FAT
/// directory entry can be reused. Confirm the completed bytes on a handle
/// that denies both writers and replacement.
/// Keep it open until the exclusive rename has finished.
fn finish_verified_move(record: &Record, expected: [u8; 32]) -> Result<(), String> {
    let error = |why: String| format!("Retained staged move [{}]. {why}", record.staged.display());
    let mut options = OpenOptions::new();
    options.read(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Foundation::GENERIC_READ;
        use windows_sys::Win32::Storage::FileSystem::{
            DELETE, FILE_FLAG_OPEN_REPARSE_POINT, FILE_SHARE_READ,
        };
        options
            .access_mode(GENERIC_READ | DELETE)
            .share_mode(FILE_SHARE_READ)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    }
    let mut file = options
        .open(&record.staged)
        .map_err(|e| error(e.to_string()))?;
    if crate::staging::open_file_identity(&file) != Some(record.staged_id)
        || !file
            .metadata()
            .is_ok_and(|m| m.is_file() && Some(m.len()) == record.moved)
        || crate::staging::hash_file_contents(&mut file).map_err(error)? != expected
    {
        return Err(error("The completed bytes could not be verified.".into()));
    }
    #[cfg(windows)]
    let renamed = crate::staging::rename_handle_exclusive(&file, &record.destination);
    #[cfg(not(windows))]
    let renamed = rename_exclusive(&record.staged, &record.destination);
    renamed.map_err(|e| error(e.to_string()))
}

/// Gives the only copy of a moved file its final name when it is complete and
/// the name is free; otherwise keeps it, with its record. Never deletes it.
fn keep_only_copy(record: &Record, report: &mut Report) -> Result<(), String> {
    if !matches(&record.staged, &record.staged_id) {
        return Err(format!(
            "Recovery staging identity changed; retained {}",
            record.staged.display()
        ));
    }
    // The partial file is hidden until its last byte is written and flushed,
    // so a full length alone (a copy written in several streams reaches it
    // early) is not taken for a complete file. A hidden move must also
    // have proof of its completed bytes. Older copies have no such record
    // and are kept under the temporary name.
    // A file written directly under its final name is never created hidden,
    // and has its source's attributes once it is finished: its length is all
    // there is to go by. A move deletes its source only after the file was
    // forced to disk, and such a file is written from its first byte to its
    // last, so at full length it is whole.
    let complete = fs::symlink_metadata(&record.staged)
        .is_ok_and(|meta| meta.is_file() && Some(meta.len()) == record.moved)
        && (record.staged == record.destination
            || record.hidden_digest.is_some()
            || !crate::staging::is_hidden(&record.staged));
    if complete && record.staged == record.destination {
        // Written under its final name and complete: nothing is left to do.
        return Ok(());
    }
    if !complete || name_present(&record.destination)? {
        return Err(format!(
            "The original moved file could not be confirmed. Its copy is kept at {}",
            record.staged.display()
        ));
    }
    let mut digest = record.hidden_digest;
    if let Some(look) = &record.look {
        let expected = look.placed_digest()?;
        if !record.backup_is_there() || digest.is_some_and(|d| d != expected) {
            return Err("Cannot verify interrupted replacement. Both files retained.".into());
        }
        digest = Some(expected);
    }
    if let Some(digest) = digest {
        finish_verified_move(record, digest)?;
    } else {
        rename_exclusive(&record.staged, &record.destination)
            .map_err(|e| format!("Finish interrupted move [{}]: {e}", record.staged.display()))?;
    }
    report.finished_moves.push(record.destination.clone());
    // The file a Replace had moved aside: the move is now finished.
    if let Some((backup, _)) = &record.backup {
        if record.look.is_some() {
            record.verified_backup()?.remove()?;
            report.removed.push(backup.clone());
        } else if record.backup_is_there() {
            cleanup_owned_file(backup)?;
            report.removed.push(backup.clone());
        }
    }
    Ok(())
}

/// What recovery does with a recorded file found when a folder is visited,
/// after a crash or a power loss: the only copy of a moved file is kept,
/// and anything else is cleaned up.
fn recover(record: &Record, report: &mut Report) -> Result<(), String> {
    if let Err(reason) = record.check_review() {
        return Err(format!(
            "{reason}. Staging: {}. Destination: {}",
            crate::staging::describe_identity(&record.staged, record.staged_id),
            crate::staging::describe_identity(&record.destination, record.staged_id),
        ));
    }
    if let Some(length) = record.direct_len {
        if !record.committed && record.staged == record.destination && name_present(&record.staged)?
        {
            let meta = fs::symlink_metadata(&record.staged).map_err(|e| e.to_string())?;
            if meta.len() >= length {
                // A completion line or the removal itself could have been
                // lost. Do not delete the file or call it a successful copy.
                // Retire the stale cleanup authority after reporting review.
                report.review_required += 1;
                report.kept.push(record.destination.clone());
                return Ok(());
            }
        }
    }
    let done = match moved_source_guard(record) {
        Err(()) => keep_only_copy(record, report),
        Ok(_source) => clean_up(record, report),
    };
    // The original went to the Recycle Bin and the new file never got the
    // name (a move whose file was complete has been given it just now). The
    // name is free and the user is told where the file that had it is.
    if record.recycled && matches!(name_present(&record.destination), Ok(false)) {
        report.recycled.push(record.destination.clone());
    }
    done
}

/// What a pass that is still running does with a file it gives up: a file a
/// Replace moved aside is put back and the partial file is removed. A move
/// deletes its source only once the file has its name, so in the pass that
/// writes it the partial file is never the only copy, whatever the source
/// looks like by then: a source that grew or shrank while it was copied is
/// not a source that is gone.
fn clean_up(record: &Record, report: &mut Report) -> Result<(), String> {
    record.check_review()?;
    if let Some(look) = &record.look {
        if !record.committed
            && name_present(&record.staged)?
            && !look.matches_placed(&record.staged)
        {
            return Err("Replacement staging contents changed. Both files retained.".into());
        }
    }
    if let Some((backup, _)) = &record.backup {
        if let Some(look) = record.look {
            if name_present(backup)? {
                if name_present(&record.destination)? {
                    record.verified_backup()?.remove()?;
                    report.removed.push(backup.clone());
                } else {
                    look.restore(backup, &record.destination)?;
                    report.restored.push(record.destination.clone());
                }
            }
        } else if record.backup_is_there() {
            if !name_present(&record.destination)? {
                rename_exclusive(backup, &record.destination).map_err(|e| {
                    format!(
                        "Restore interrupted replacement [{}]: {e}",
                        backup.display()
                    )
                })?;
                report.restored.push(record.destination.clone());
            } else if record.is_placed() {
                cleanup_owned_file(backup)?;
                report.removed.push(backup.clone());
            } else {
                return Err(format!(
                    "Interrupted replacement needs recovery; original retained at {}",
                    backup.display()
                ));
            }
        } else if name_present(backup)? {
            return Err(format!(
                "Recovery backup identity changed; retained {}",
                backup.display()
            ));
        }
    }
    if !record.committed && name_present(&record.staged)? {
        if !crate::staging::recorded_identity_matches(&record.staged, &record.staged_id)?
            && !kept::is_named_by_its_pass(record)
        {
            return Err(format!(
                "Recovery staging identity changed; retained {}",
                record.staged.display()
            ));
        }
        // Versions that staged whole folders left a tree under a partial
        // name, and its record is the folder's own. Everything else a record
        // names is one file: a file written under its final name can carry
        // any name, so a folder found under it is never removed.
        let staged_tree = record.version == OWN_RECORD
            && record.staged != record.destination
            && record
                .staged
                .file_name()
                .is_some_and(|name| name.to_string_lossy().ends_with(PARTIAL_SUFFIX));
        if staged_tree {
            cleanup_owned_path(&record.staged)?;
        } else {
            cleanup_owned_file(&record.staged)?;
        }
        report.removed.push(record.staged.clone());
    }
    Ok(())
}

/// Windows paths differ only by spelling (`C:` vs `c:`, mapped drive vs UNC
/// prefix); a record written under one spelling must still be recovered when
/// the directory is visited under another.
fn same_path(left: &Path, right: &Path) -> bool {
    left == right
        || crate::path_conflict::path_collision_key(left)
            == crate::path_conflict::path_collision_key(right)
}

/// The end of an ownership record's file name.
pub(crate) const RECORD_SUFFIX: &str = ".sumafile-partial.state";
/// The end of a partial file's name.
pub(crate) const PARTIAL_SUFFIX: &str = ".sumafile-partial";
/// The start of a folder record's file name. A file's own record starts with
/// the name of the file it describes.
pub(crate) const FOLDER_RECORD_PREFIX: &str = ".sumafile-transfer.";

/// What the record that the pass `operation` keeps in `directory` is called.
/// The number tells apart the records one pass has in a folder.
pub(crate) fn folder_record_path(directory: &Path, operation: &str, number: u32) -> PathBuf {
    let key = crate::staging::fnv1a_64(&[
        path_collision_key(directory).as_bytes(),
        &[0xff],
        operation.as_bytes(),
    ]);
    directory.join(format!(
        "{FOLDER_RECORD_PREFIX}{key:016x}.{number}{RECORD_SUFFIX}"
    ))
}

/// Where the own record of a file lies: see [`record_path`].
pub(crate) fn own_record_path(staged: &Path) -> Option<PathBuf> {
    record_path(staged)
}

/// A record nobody holds, held from now until the handle is dropped. `None`
/// for one that a running transfer holds, or that cannot be opened.
pub(crate) fn hold_record(path: &Path) -> Option<File> {
    open_locked(path, false).ok()
}

/// Whether a record's text has one complete line. A record without one
/// names nothing.
pub(crate) fn names_something(record: &mut File) -> bool {
    let mut bytes = Vec::new();
    record
        .take(RECORD_LIMIT)
        .read_to_end(&mut bytes)
        .is_ok_and(|_| bytes.contains(&b'\n'))
}

fn is_record_name(name: &std::ffi::OsStr) -> bool {
    name.to_string_lossy().ends_with(RECORD_SUFFIX)
}

/// Whether `name` is an ownership record's: one of the names
/// [`recover_directory`] searches a folder for. A full listing of a folder
/// that holds no such name says that the search would find nothing.
pub fn names_a_record(name: &std::ffi::OsStr) -> bool {
    is_record_name(name)
}

/// The ownership records directly in `directory`.
///
/// On Windows the filesystem is asked for the records by name, so a folder of
/// a hundred thousand files on a share is not listed over the network to find
/// none. Where that is not possible the folder is listed and filtered here.
fn record_files(directory: &Path) -> std::io::Result<Vec<PathBuf>> {
    files_named(directory, RECORD_SUFFIX, is_record_name)
}

/// The partial files and the records in `directory`: the files of its own
/// that recovery at start looks for. A record's name ends as a partial
/// file's does, with ".state" added, so one search finds both.
pub(crate) fn transfer_files(directory: &Path) -> std::io::Result<Vec<PathBuf>> {
    files_named(directory, PARTIAL_SUFFIX, |name| {
        let name = name.to_string_lossy();
        name.ends_with(PARTIAL_SUFFIX) || name.ends_with(RECORD_SUFFIX)
    })
}

/// The files in `directory` whose names `keep` accepts. On Windows the folder
/// is asked for names that contain `part`, and lists only those; in a folder
/// of many files that is a fraction of the full listing.
fn files_named(
    directory: &Path,
    part: &str,
    keep: fn(&std::ffi::OsStr) -> bool,
) -> std::io::Result<Vec<PathBuf>> {
    crate::ops::record(crate::ops::Op::List, directory);
    #[cfg(windows)]
    if let Some(found) = files_by_pattern(directory, part, keep) {
        return Ok(found);
    }
    #[cfg(not(windows))]
    let _ = part;
    let mut found = Vec::new();
    for entry in fs::read_dir(directory)? {
        let entry = entry?;
        if keep(&entry.file_name()) {
            found.push(entry.path());
        }
    }
    Ok(found)
}

/// `None` when the filtered search could not be made or did not finish, which
/// leaves the answer to the full listing: a folder that does not exist, a
/// filesystem that refuses the pattern, or a search that broke off part-way.
#[cfg(windows)]
fn files_by_pattern(
    directory: &Path,
    part: &str,
    keep: fn(&std::ffi::OsStr) -> bool,
) -> Option<Vec<PathBuf>> {
    use std::os::windows::ffi::OsStringExt;
    use windows_sys::Win32::Foundation::{
        GetLastError, ERROR_FILE_NOT_FOUND, ERROR_NO_MORE_FILES, INVALID_HANDLE_VALUE,
    };
    use windows_sys::Win32::Storage::FileSystem::{
        FindClose, FindExInfoBasic, FindExSearchNameMatch, FindFirstFileExW, FindNextFileW,
        FIND_FIRST_EX_LARGE_FETCH, WIN32_FIND_DATAW,
    };

    let pattern = crate::path_conflict::wide_path(&directory.join(format!("*{part}*")));
    // SAFETY: an all-zero WIN32_FIND_DATAW is a valid value of that plain data struct.
    let mut data: WIN32_FIND_DATAW = unsafe { std::mem::zeroed() };
    // SAFETY: `pattern` is nul-terminated and outlives the call; `data` is a
    // WIN32_FIND_DATAW, which is what FindExInfoBasic writes.
    let handle = unsafe {
        FindFirstFileExW(
            pattern.as_ptr(),
            FindExInfoBasic,
            (&mut data as *mut WIN32_FIND_DATAW).cast(),
            FindExSearchNameMatch,
            std::ptr::null(),
            FIND_FIRST_EX_LARGE_FETCH,
        )
    };
    if handle == INVALID_HANDLE_VALUE {
        // SAFETY: reads the calling thread's last error code.
        let error = unsafe { GetLastError() };
        // The folder is there and holds no record. A folder that is missing
        // answers ERROR_PATH_NOT_FOUND and is left to the full listing.
        return matches!(error, ERROR_FILE_NOT_FOUND | ERROR_NO_MORE_FILES).then(Vec::new);
    }

    let mut found = Vec::new();
    let complete = loop {
        let length = data
            .cFileName
            .iter()
            .position(|unit| *unit == 0)
            .unwrap_or(data.cFileName.len());
        let name = std::ffi::OsString::from_wide(&data.cFileName[..length]);
        // The filesystem matches without regard to case and may match a short
        // name; the name is checked here as the full listing checks it.
        if keep(&name) {
            found.push(directory.join(name));
        }
        // SAFETY: `handle` is the open search handle and `data` a valid buffer.
        if unsafe { FindNextFileW(handle, &mut data) } == 0 {
            // SAFETY: reads the calling thread's last error code.
            break unsafe { GetLastError() } == ERROR_NO_MORE_FILES;
        }
    };
    // SAFETY: `handle` came from FindFirstFileExW and is closed once.
    unsafe {
        FindClose(handle);
    }
    complete.then_some(found)
}

/// One scan per destination directory, rather than one scan per copied file.
/// A live lock, an invalid/torn record, or an unrelated partial is preserved.
pub fn recover_directory(directory: &Path) -> Result<(), String> {
    recover_directory_into(directory, &mut Report::default())
}

/// [`recover_directory`], adding what it did to `report`: files whose move
/// it finished, what it removed, originals it put back, and what a record it
/// had to leave names.
pub fn recover_directory_into(directory: &Path, report: &mut Report) -> Result<(), String> {
    recover_directory_as_of(directory, report, SystemTime::now())
}

/// [`recover_directory_into`] at the time `now`, which decides whether a file
/// that was kept to be continued has been kept long enough
/// ([`crate::resume::KEEP_FOR`]).
pub fn recover_directory_as_of(
    directory: &Path,
    report: &mut Report,
    now: SystemTime,
) -> Result<(), String> {
    recover_directory_noting(directory, report, now, &mut Vec::new(), true)
}

/// [`recover_directory_as_of`], adding to `kept` the files it left because
/// they are kept to be continued.
pub(crate) fn recover_directory_noting(
    directory: &Path,
    report: &mut Report,
    now: SystemTime,
    kept: &mut Vec<KeptFile>,
    report_unconfirmed: bool,
) -> Result<(), String> {
    let records = match record_files(directory) {
        Ok(records) => records,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(()),
        Err(e) => return Err(format!("Read transfer recovery directory: {e}")),
    };
    for path in records {
        let Ok(mut file) = open_locked(&path, false) else {
            continue;
        };
        if file.metadata().map_err(|e| e.to_string())?.len() > RECORD_LIMIT {
            continue;
        }
        let mut bytes = Vec::new();
        (&mut file)
            .take(RECORD_LIMIT)
            .read_to_end(&mut bytes)
            .map_err(|e| e.to_string())?;
        // Append-only records preserve the last synced state if a subsequent
        // update is torn. Ignore an incomplete trailing line.
        let Some(end) = bytes.iter().rposition(|byte| *byte == b'\n') else {
            // Not one complete line: the record names nothing. A pass that
            // stopped right after creating its record leaves such a file.
            // It is removed once it is old; a new one may belong to a pass
            // that is creating it at this moment and has yet to lock it.
            if names_nothing_for_long(&file) {
                crate::ops::crash_point(crate::ops::Op::Delete, &path);
                let _ = fs::remove_file(&path);
            }
            continue;
        };
        let lines: Vec<&[u8]> = bytes[..end].split(|byte| *byte == b'\n').collect();
        // The record of a file that can be continued: its state is the last
        // line that is one, and the lines after it are checkpoints.
        if let Some((record, checkpoints)) =
            kept::state_of(&bytes[..end]).filter(|(record, _)| record.version == RESUME_RECORD)
        {
            if !record_path(&record.staged).is_some_and(|own| same_path(&own, &path))
                || !within(&record, directory)
            {
                continue;
            }
            // Kept until its time is up; the only copy of a moved file is
            // not a kept file but the file, and `recover` sees to it first.
            if !is_only_copy(&record) && kept::is_kept(&record, &checkpoints, now) {
                kept.push(KeptFile::of(record, &checkpoints));
                continue;
            }
            if let Err(error) = recover(&record, report) {
                log::warn!(
                    "Retained unrecoverable transfer record [{}]: {error}",
                    path.display()
                );
                if path_exists_no_follow(&record.staged) {
                    report.kept.push(record.staged.clone());
                }
                continue;
            }
            crate::ops::record(crate::ops::Op::Delete, &path);
            crate::ops::crash_point(crate::ops::Op::Delete, &path);
            fs::remove_file(&path).map_err(|e| {
                format!("Remove recovered transfer record [{}]: {e}", path.display())
            })?;
            continue;
        }
        let last = lines.last().and_then(|line| Record::decode(line));
        let owned = match last {
            // A file's own record: its last line is its state.
            Some(last)
                if matches!(last.version, OWN_RECORD | REVIEW_RECORD)
                    && (record_path(&last.staged).is_some_and(|own| same_path(&own, &path))
                        || is_115_direct_record(&last, &path))
                    && within(&last, directory) =>
            {
                vec![last]
            }
            // A folder record: every line is a file. When its last line
            // cannot be read, the others still stand. A file's own record is
            // its last line, so with that line unreadable nothing is known.
            Some(Record {
                version: FOLDER_RECORD | REVIEW_RECORD,
                ..
            })
            | None => match folder_record_lines(&path, &lines, directory) {
                Some(records) => records,
                None => continue,
            },
            Some(_) => continue,
        };
        // A record that cannot be recovered safely (its artifact changed
        // identity) is retained for inspection and logged. It must not fail
        // every later transfer into this directory, nor keep the other files
        // of a folder record from being cleaned up.
        let mut retained = false;
        for record in &owned {
            if let Err(error) = recover(record, report) {
                log::warn!(
                    "Retained unrecoverable transfer record [{}]: {error}",
                    path.display()
                );
                retained = true;
                // A lost acknowledgement can leave no partial name. Keep
                // the review itself visible even when only the final name exists.
                if record.version == REVIEW_RECORD {
                    // A job that ended already reported its unresolved files.
                    // Retain the evidence without announcing the same record
                    // each time a sibling checkpoint is offered at startup.
                    if !report_unconfirmed {
                        continue;
                    }
                    report.review_required += 1;
                    if !report.kept.contains(&path) {
                        report.kept.push(path.clone());
                    }
                }
                // What the record names stays where it is: it may be the
                // only copy, or no longer the file that was recorded.
                let named = [
                    Some(&record.staged),
                    record.backup.as_ref().map(|(path, _)| path),
                ];
                for path in named.into_iter().flatten() {
                    if path != &record.destination && path_exists_no_follow(path) {
                        report.kept.push(path.clone());
                    }
                }
            }
        }
        if retained {
            continue;
        }
        crate::ops::record(crate::ops::Op::Delete, &path);
        crate::ops::crash_point(crate::ops::Op::Delete, &path);
        fs::remove_file(&path)
            .map_err(|e| format!("Remove recovered transfer record [{}]: {e}", path.display()))?;
    }
    Ok(())
}

/// A record without a complete line is removed when it is at least this old.
const EMPTY_RECORD_AGE: Duration = Duration::from_secs(24 * 60 * 60);

/// Whether an open record that names nothing has done so for a long time.
fn names_nothing_for_long(record: &File) -> bool {
    record
        .metadata()
        .and_then(|meta| meta.modified())
        .ok()
        .and_then(|modified| SystemTime::now().duration_since(modified).ok())
        .is_some_and(|age| age >= EMPTY_RECORD_AGE)
}

/// Whether everything `record` names lies directly in `directory`, and its
/// backup, if any, has a backup's name.
/// Whether `path` is where version 1.1.5 kept the record of the file
/// `record` names, written directly under its final name. 1.1.5 named that
/// record after another hash of the same path, so its name is
/// `.<name>.<16 hex digits>.sumafile-partial.state` in the file's folder, but
/// not the one [`record_path`] gives.
fn is_115_direct_record(record: &Record, path: &Path) -> bool {
    if record.staged != record.destination {
        return false;
    }
    let (Some(name), Some(record_name)) = (record.destination.file_name(), path.file_name()) else {
        return false;
    };
    let (Some(folder), Some(record_folder)) = (record.destination.parent(), path.parent()) else {
        return false;
    };
    if !same_path(folder, record_folder) {
        return false;
    }
    let name = name.to_string_lossy();
    let record_name = record_name.to_string_lossy();
    record_name
        .strip_prefix('.')
        .and_then(|rest| rest.strip_prefix(&*name))
        .and_then(|rest| rest.strip_suffix(".sumafile-partial.state"))
        .and_then(|hash| hash.strip_prefix('.'))
        .is_some_and(|hash| hash.len() == 16 && hash.bytes().all(|b| b.is_ascii_hexdigit()))
}

fn within(record: &Record, directory: &Path) -> bool {
    let inside = |path: &Path| path.parent().is_some_and(|p| same_path(p, directory));
    inside(&record.staged)
        && inside(&record.destination)
        && record.backup.as_ref().is_none_or(|(backup, _)| {
            inside(backup)
                && backup
                    .file_name()
                    .is_some_and(|n| n.to_string_lossy().ends_with(".sumafile-replace-backup"))
        })
}

/// The files a folder record names, each as its last line has it. `None` when
/// the file is not a folder record of this folder: a wrong name, no line that
/// can be read, a line that is not a folder record's, or a line that names
/// anything but a partial file in this folder.
///
/// A line that cannot be read at all is what a failed write leaves, and is
/// skipped: it names nothing, and the lines around it are as true as before.
fn folder_record_lines(path: &Path, lines: &[&[u8]], directory: &Path) -> Option<Vec<Record>> {
    let named = path.file_name().is_some_and(|name| {
        let name = name.to_string_lossy();
        name.starts_with(FOLDER_RECORD_PREFIX) && name.ends_with(RECORD_SUFFIX)
    });
    if !named || !path.parent().is_some_and(|p| same_path(p, directory)) {
        return None;
    }
    let mut records = Vec::<Record>::new();
    let mut position = HashMap::<String, usize>::new();
    let mut read = false;
    for line in lines {
        let Some(record) = Record::decode(line) else {
            continue;
        };
        read = true;
        let partial = record
            .staged
            .file_name()
            .is_some_and(|name| name.to_string_lossy().ends_with(PARTIAL_SUFFIX));
        if !matches!(record.version, FOLDER_RECORD | REVIEW_RECORD)
            || record.committed
            || !partial
            || record.staged == record.destination
            || !within(&record, directory)
        {
            return None;
        }
        // A later line for the same partial file replaces the earlier one.
        match position.get(&path_collision_key(&record.staged)) {
            Some(&index) => records[index] = record,
            None => {
                position.insert(path_collision_key(&record.staged), records.len());
                records.push(record);
            }
        }
    }
    read.then_some(records)
}

/// Points where a test can hold a record operation, to show what waits
/// for it and what does not.
#[cfg(test)]
mod pause {
    use std::path::{Path, PathBuf};
    use std::sync::{mpsc, Mutex};

    #[derive(Clone, Copy, PartialEq, Eq)]
    pub(super) enum Point {
        /// A folder record being created, for a folder.
        Create,
        /// A line being written to disk, for a record under a folder.
        Flush,
    }

    struct Armed {
        point: Point,
        under: PathBuf,
        entered: mpsc::Sender<()>,
        release: mpsc::Receiver<()>,
    }

    static ARMED: Mutex<Vec<Armed>> = Mutex::new(Vec::new());

    /// The operation is held here; it goes on once `release` is sent.
    pub(super) struct Gate {
        pub entered: mpsc::Receiver<()>,
        pub release: mpsc::Sender<()>,
    }

    /// Holds the next operation at `point` on a path under `under`, once.
    pub(super) fn arm(point: Point, under: &Path) -> Gate {
        let (entered_tx, entered) = mpsc::channel();
        let (release, release_rx) = mpsc::channel();
        ARMED.lock().unwrap().push(Armed {
            point,
            under: under.to_path_buf(),
            entered: entered_tx,
            release: release_rx,
        });
        Gate { entered, release }
    }

    pub(super) fn at(point: Point, path: &Path) {
        let armed = {
            let mut armed = ARMED.lock().unwrap();
            let index = armed
                .iter()
                .position(|armed| armed.point == point && path.starts_with(&armed.under));
            index.map(|index| armed.remove(index))
        };
        if let Some(armed) = armed {
            let _ = armed.entered.send(());
            let _ = armed.release.recv();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    mod renumbered_recovery;

    fn root() -> PathBuf {
        let root = crate::test_folder().join(crate::ids::generate_transfer_operation_id());
        fs::create_dir(&root).unwrap();
        root
    }
    /// A lease whose partial file cannot be deleted yet is handed back, with
    /// the partial and its record as they were, so that its owner can try
    /// again; `abort` used to take it away all the same.
    #[cfg(unix)]
    #[test]
    fn abort_or_keep_hands_the_lease_back_while_the_partial_cannot_be_deleted() {
        let root = root();
        let destination = root.join("large.bin");
        let stage = crate::staging::staging_path_for(&destination, "keep").unwrap();
        let record = record_path(&stage).unwrap();
        let lease = StagingLease::begin("source", &destination, &stage, false).unwrap();
        // A folder with something in it under the partial's name, which no
        // file deletion removes.
        fs::remove_file(&stage).unwrap();
        fs::create_dir(&stage).unwrap();
        fs::write(stage.join("held.txt"), b"held").unwrap();

        let (kept, message) = lease.abort_or_keep().unwrap_err();

        let lease = kept.expect("the lease is handed back");
        assert!(
            message.contains(&*stage.file_name().unwrap().to_string_lossy()),
            "{message}"
        );
        assert!(record.exists(), "its record stays");
        fs::remove_dir_all(&stage).unwrap();
        (*lease)
            .abort_or_keep()
            .map_err(|(_, message)| message)
            .unwrap();
        assert!(!record.exists());
        fs::remove_dir_all(root).unwrap();
    }

    /// An attempt whose cleanup failed leaves its record and partial behind; the
    /// retry of the same file takes them over instead of failing on the record.
    #[test]
    fn a_new_lease_reclaims_the_abandoned_record_of_the_same_staged_path() {
        let root = root();
        let destination = root.join("movie.mp4");
        let stage = crate::staging::staging_path_for(&destination, "op").unwrap();
        let record = record_path(&stage).unwrap();
        {
            let mut abandoned = StagingLease::begin("source", &destination, &stage, false).unwrap();
            let mut partial = abandoned.take_staged_file().unwrap();
            partial.write_all(b"half of the movie").unwrap();
            drop(partial);
            // Dropped without finish or abort: the record and the partial stay.
        }
        assert!(record.exists());
        assert_eq!(fs::read(&stage).unwrap(), b"half of the movie");

        let mut retried = StagingLease::begin("source", &destination, &stage, false).unwrap();
        // The retry owns a fresh, empty partial under the same name and the one record.
        assert_eq!(fs::metadata(&stage).unwrap().len(), 0);
        assert!(retried.owns_staged());
        drop(retried.take_staged_file());
        retried.finish().unwrap();
        assert!(!record.exists());
        fs::remove_dir_all(root).unwrap();
    }

    /// A transfer that stops right after creating a file's own record, before
    /// the record says anything, leaves an empty record. It names nothing and
    /// nobody holds it: the next transfer of that file takes it over. It used
    /// to fail on "File exists" until the record was a day old. Found by the
    /// crash test of a copy written directly.
    #[test]
    fn a_record_that_says_nothing_does_not_stop_the_next_transfer_of_its_file() {
        let root = root();
        let destination = root.join("report.txt");
        let record = record_path(&destination).unwrap();
        // What the stop leaves: the record, created and never written.
        fs::write(&record, b"").unwrap();

        let mut lease = StagingLease::begin_for_move("source", &destination, &destination, None)
            .expect("an empty record nobody holds is taken over");

        assert!(lease.owns_staged());
        drop(lease.take_staged_file());
        lease.finish().unwrap();
        assert!(!record.exists());
        fs::remove_dir_all(root).unwrap();
    }

    /// The same for a record whose only line was cut short by a failed write.
    #[test]
    fn a_record_with_only_part_of_a_line_does_not_stop_the_next_transfer_of_its_file() {
        let root = root();
        let destination = root.join("report.txt");
        let record = record_path(&destination).unwrap();
        fs::write(&record, b"{\"version\":2,\"sour").unwrap();

        let mut lease = StagingLease::begin_for_move("source", &destination, &destination, None)
            .expect("a record without one complete line is taken over");

        drop(lease.take_staged_file());
        lease.finish().unwrap();
        assert!(!record.exists());
        fs::remove_dir_all(root).unwrap();
    }

    fn list_in(root: &Path, task: &str) -> Arc<crate::open_list::OpenList> {
        crate::open_list::OpenList::begin(
            &root.join("lists"),
            task,
            crate::open_list::TaskKind::Copy,
            root,
            &crate::open_list::Origin::default(),
        )
        .unwrap()
    }

    /// A stop between creating a partial file and writing its line leaves a
    /// file that no record names. Recovery at start finds it only when its
    /// folder is in the list by then.
    #[test]
    fn a_folder_is_in_the_list_before_its_first_partial_file_exists() {
        use crate::ops::{crash, Op};
        let _turn = crash::one_test_at_a_time();
        let root = root();
        let folder = root.join("dest");
        fs::create_dir(&folder).unwrap();
        let destination = folder.join("a.txt");
        let stage = crate::staging::staging_path_for(&destination, "listed").unwrap();
        let log = root.join("crash.log");
        let list = list_in(&root, "listed");
        let records = FolderRecords::listed("listed", Some(list.clone()));
        crash::arm(&root, None, &log);

        let mut lease = records.begin("source", &destination, &stage, None).unwrap();

        crash::disarm();
        let entries = crash::read_log(&log).unwrap();
        let listed = entries
            .iter()
            .position(|entry| entry.op == Op::Write && entry.path == list.path())
            .expect("the folder's line was written");
        let created = entries
            .iter()
            .position(|entry| entry.op == Op::Open && entry.path == stage)
            .expect("the partial file was created");
        assert!(listed < created, "{entries:?}");
        // Through the list's own handle: it is locked, and on Windows a
        // locked file can be read by nobody else.
        assert!(list
            .text()
            .contains(&serde_json::to_string(&folder.to_string_lossy()).unwrap()));
        drop(lease.take_staged_file());
        lease.abort().unwrap();
        drop(records);
        list.end();
        assert!(!list.path().exists(), "nothing was left: the list goes");
        fs::remove_dir_all(root).unwrap();
    }

    /// A file that is sent to the Recycle Bin leaves its name free until the
    /// new file takes it. A power cut in between is reported at the next
    /// start only if recovery looks into the folder, which it does for the
    /// folders in the task's list on disk: the list is flushed before the
    /// file goes to the bin, not up to a second later.
    #[test]
    fn the_list_is_on_disk_before_a_replaced_file_goes_to_the_bin() {
        use crate::ops::{crash, Op};
        let _turn = crash::one_test_at_a_time();
        let root = root();
        let folder = root.join("dest");
        fs::create_dir(&folder).unwrap();
        let destination = folder.join("a.txt");
        let stage = crate::staging::staging_path_for(&destination, "binned").unwrap();
        let log = root.join("crash.log");
        let list = list_in(&root, "binned");
        let records = FolderRecords::listed("binned", Some(list.clone()));
        let mut lease = records.begin("source", &destination, &stage, None).unwrap();
        crash::arm(&root, None, &log);

        lease.recycle_intent().unwrap();

        crash::disarm();
        let entries = crash::read_log(&log).unwrap();
        assert!(
            entries
                .iter()
                .any(|entry| entry.op == Op::Flush && entry.path == list.path()),
            "the list was not flushed: {entries:?}"
        );
        drop(lease.take_staged_file());
        lease.abort().unwrap();
        drop(records);
        list.end();
        fs::remove_dir_all(root).unwrap();
    }

    /// A lease that ends without having published or removed its file leaves
    /// the file and its record for recovery: the list stays, so the next
    /// start knows where to look.
    #[test]
    fn a_lease_that_could_not_clean_up_keeps_the_list() {
        let root = root();
        let destination = root.join("a.txt");
        let stage = crate::staging::staging_path_for(&destination, "kept").unwrap();
        let list = list_in(&root, "kept");
        let records = FolderRecords::listed("kept", Some(list.clone()));

        let lease = records.begin("source", &destination, &stage, None).unwrap();
        drop(lease);
        drop(records);
        list.end();

        assert!(list.path().exists());
        fs::remove_dir_all(root).unwrap();
    }

    /// Takes the name of a record that is open: the file goes and a folder
    /// with something in it gets its name, which no file deletion removes.
    /// Unix only: on Windows a file held open keeps its name.
    #[cfg(unix)]
    fn stuck_under_its_name(record: &Path) {
        fs::remove_file(record).unwrap();
        fs::create_dir(record).unwrap();
        fs::write(record.join("held.txt"), b"held").unwrap();
    }

    /// A folder record that could not be deleted when its pass was done with
    /// the folder is left for recovery: the list stays, so the next start
    /// looks there.
    #[cfg(unix)]
    #[test]
    fn a_folder_record_that_could_not_be_removed_keeps_the_list() {
        let root = root();
        let destination = root.join("a.txt");
        let stage = crate::staging::staging_path_for(&destination, "stuck").unwrap();
        let list = list_in(&root, "stuck");
        let records = FolderRecords::listed("stuck", Some(list.clone()));
        let mut lease = records.begin("source", &destination, &stage, None).unwrap();
        drop(lease.take_staged_file());
        fs::rename(&stage, &destination).unwrap();
        lease.finish().unwrap();
        stuck_under_its_name(&folder_record_path(&root, "stuck", 0));

        drop(records);
        list.end();

        assert!(list.path().exists(), "the record is still there");
        fs::remove_dir_all(root).unwrap();
    }

    /// The same for the own record of a file written directly: the file is
    /// complete and kept, its record is not gone.
    #[cfg(unix)]
    #[test]
    fn an_own_record_that_could_not_be_removed_keeps_the_list() {
        let root = root();
        let destination = root.join("direct.txt");
        let list = list_in(&root, "own-stuck");
        let records = FolderRecords::listed("own-stuck", Some(list.clone()));
        records.enter(&root);
        let mut lease = StagingLease::begin_for_move("source", &destination, &destination, None)
            .unwrap()
            .in_list(records.list());
        drop(lease.take_staged_file());
        stuck_under_its_name(&record_path(&destination).unwrap());

        lease.finish().unwrap();
        drop(records);
        list.end();

        assert!(destination.exists());
        assert!(list.path().exists(), "the record is still there");
        fs::remove_dir_all(root).unwrap();
    }

    /// The same for a file that keeps a record of its own (written directly,
    /// a link, a same-drive swap): its folder is entered by hand and its
    /// lease is told the list.
    #[test]
    fn a_file_with_its_own_record_that_is_left_keeps_the_list() {
        let root = root();
        let destination = root.join("direct.txt");
        let list = list_in(&root, "own");
        let records = FolderRecords::listed("own", Some(list.clone()));

        records.enter(&root);
        let lease = StagingLease::begin_for_move("source", &destination, &destination, None)
            .unwrap()
            .in_list(records.list());
        drop(lease);
        list.end();

        assert!(list.path().exists());
        assert!(fs::read_to_string(list.path())
            .unwrap()
            .contains(&serde_json::to_string(&root.to_string_lossy()).unwrap()));
        fs::remove_dir_all(root).unwrap();
    }

    /// The passes of a transfer find their task's list by its ID.
    #[test]
    fn records_made_for_a_task_without_a_list_keep_none() {
        let records = FolderRecords::new("no-such-running-task");

        assert!(records.list().is_none());
    }

    #[test]
    fn a_record_held_by_a_live_lease_is_not_reclaimed() {
        let root = root();
        let destination = root.join("file");
        let stage = crate::staging::staging_path_for(&destination, "live").unwrap();
        let live = StagingLease::begin("source", &destination, &stage, false).unwrap();

        let error = StagingLease::begin("source", &destination, &stage, false)
            .err()
            .expect("a second lease on a live record is refused");

        assert!(
            error.contains("in use") || error.contains("exists"),
            "{error}"
        );
        assert!(live.owns_staged());
        drop(live);
        fs::remove_dir_all(root).unwrap();
    }

    /// Recovery asks for the ownership records of a folder, not for the folder.
    #[test]
    fn record_files_are_the_ownership_records_of_a_folder_and_nothing_else() {
        let root = root();
        for index in 0..200 {
            fs::write(root.join(format!("photo-{index}.jpg")), b"x").unwrap();
        }
        fs::write(root.join("notes.sumafile-partial"), b"partial").unwrap();
        fs::write(root.join("notes.sumafile-partial.state.bak"), b"other").unwrap();
        fs::create_dir(root.join("sub")).unwrap();
        fs::write(
            root.join("sub").join("deep.sumafile-partial.state"),
            b"deeper",
        )
        .unwrap();
        let first = root.join("a.sumafile-partial.state");
        let second = root.join(".b.1234.sumafile-partial.state");
        fs::write(&first, b"{}\n").unwrap();
        fs::write(&second, b"{}\n").unwrap();

        let mut found = record_files(&root).unwrap();
        found.sort();
        let mut expected = vec![first, second];
        expected.sort();
        assert_eq!(found, expected);

        fs::remove_dir_all(&root).unwrap();
        fs::create_dir(&root).unwrap();
        assert!(record_files(&root).unwrap().is_empty());

        fs::remove_dir_all(&root).unwrap();
        let missing = record_files(&root).unwrap_err();
        assert_eq!(missing.kind(), std::io::ErrorKind::NotFound);
        recover_directory(&root).expect("a folder that is gone has nothing to recover");
    }

    /// Recovery at start looks in a folder for partial files no record names
    /// and for records. In a folder of a hundred thousand photos it asks for
    /// those names, not for every name in the folder.
    #[test]
    fn transfer_files_are_the_partial_files_and_records_of_a_folder_and_nothing_else() {
        let root = root();
        for index in 0..200 {
            fs::write(root.join(format!("photo-{index}.jpg")), b"x").unwrap();
        }
        fs::write(root.join("notes.sumafile-partial.bak"), b"other").unwrap();
        fs::write(root.join("notes.sumafile-partial.state.bak"), b"other").unwrap();
        fs::create_dir(root.join("sub")).unwrap();
        fs::write(root.join("sub").join("deep.sumafile-partial"), b"deeper").unwrap();
        let partial = root.join(".a.txt.0123456789abcdef.sumafile-partial");
        let record = root.join(".a.txt.0123456789abcdef.sumafile-partial.state");
        let folder_record = root.join(".sumafile-transfer.task.0.sumafile-partial.state");
        for path in [&partial, &record, &folder_record] {
            fs::write(path, b"").unwrap();
        }

        let mut found = transfer_files(&root).unwrap();
        found.sort();
        let mut expected = vec![partial, record, folder_record];
        expected.sort();
        assert_eq!(found, expected);

        fs::remove_dir_all(&root).unwrap();
        assert_eq!(
            transfer_files(&root).unwrap_err().kind(),
            std::io::ErrorKind::NotFound
        );
    }

    #[test]
    fn recovery_preserves_live_and_unowned_artifacts() {
        let root = root();
        let destination = root.join("file");
        let stage = crate::staging::staging_path_for(&destination, "active").unwrap();
        let lease = StagingLease::begin("source", &destination, &stage, false).unwrap();
        fs::write(&stage, b"active").unwrap();
        let unknown = root.join(".file.legacy.sumafile-partial");
        fs::write(&unknown, b"unrelated").unwrap();
        recover_directory(&root).unwrap();
        assert_eq!(fs::read(&stage).unwrap(), b"active");
        drop(lease);
        recover_directory(&root).unwrap();
        assert!(!stage.exists());
        assert_eq!(fs::read(&unknown).unwrap(), b"unrelated");
        fs::remove_dir_all(root).unwrap();
    }
    #[test]
    fn recovery_restores_backup_or_keeps_committed_destination() {
        for promoted in [false, true] {
            let root = root();
            let destination = root.join("file");
            let stage = crate::staging::staging_path_for(&destination, "crash").unwrap();
            let backup = root.join(".file.original.sumafile-replace-backup");
            fs::write(&destination, b"old").unwrap();
            let mut lease = StagingLease::begin("source", &destination, &stage, false).unwrap();
            fs::write(&stage, b"new").unwrap();
            lease.backup_intent(&backup, &destination).unwrap();
            fs::rename(&destination, &backup).unwrap();
            if promoted {
                fs::rename(&stage, &destination).unwrap();
            }
            // A torn later update must not erase the synced backup intent.
            let Home::Own { file, .. } = &mut lease.home else {
                panic!("a file's own record");
            };
            file.write_all(b"{\"version\":").unwrap();
            drop(lease);
            recover_directory(&root).unwrap();
            assert_eq!(
                fs::read(&destination).unwrap(),
                if promoted { b"new" } else { b"old" }
            );
            assert!(!backup.exists());
            assert!(!stage.exists());
            assert!(!record_path(&stage).unwrap().exists());
            fs::remove_dir_all(root).unwrap();
        }
    }

    /// A same-volume Replace by rename: the destination is moved aside, then
    /// the source is renamed into its place. The fixture stops after `renames`
    /// of the two, as a crash would, and returns (root, source, destination,
    /// backup).
    fn stopped_swap(renames: u32) -> (PathBuf, PathBuf, PathBuf, PathBuf) {
        stopped_swap_by(renames, |from, to| fs::rename(from, to).unwrap())
    }

    /// [`stopped_swap`], with the renames made by `rename`.
    fn stopped_swap_by(
        renames: u32,
        rename: fn(&Path, &Path),
    ) -> (PathBuf, PathBuf, PathBuf, PathBuf) {
        let root = root();
        let elsewhere = root.join("elsewhere");
        let folder = root.join("folder");
        fs::create_dir_all(&elsewhere).unwrap();
        fs::create_dir_all(&folder).unwrap();
        let source = elsewhere.join("file");
        let destination = folder.join("file");
        let backup = crate::staging::unique_backup_path(&destination).unwrap();
        fs::write(&source, b"new").unwrap();
        fs::write(&destination, b"old").unwrap();
        let record = SwapRecord::begin(&source, &destination, &backup).unwrap();
        if renames >= 1 {
            rename(&destination, &backup);
        }
        if renames >= 2 {
            rename(&source, &destination);
        }
        // The process stops here: the record is closed and stays on disk.
        drop(record);
        (root, source, destination, backup)
    }

    /// Between the two renames of a swap the destination's name is free and
    /// its file lies under a hidden backup name. No record said so, and
    /// recovery left the destination missing for good.
    #[test]
    fn recovery_puts_back_the_destination_of_a_swap_that_stopped_between_its_renames() {
        let (root, source, destination, backup) = stopped_swap(1);
        let folder = destination.parent().unwrap();
        assert!(!destination.exists());

        recover_directory(folder).unwrap();

        assert_eq!(fs::read(&destination).unwrap(), b"old");
        assert_eq!(
            fs::read(&source).unwrap(),
            b"new",
            "the source is never touched"
        );
        assert!(!backup.exists());
        assert_eq!(fs::read_dir(folder).unwrap().count(), 1);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn recovery_removes_the_backup_of_a_swap_that_stopped_after_both_renames() {
        let (root, source, destination, backup) = stopped_swap(2);
        let folder = destination.parent().unwrap();

        recover_directory(folder).unwrap();

        assert_eq!(fs::read(&destination).unwrap(), b"new");
        assert!(!source.exists());
        assert!(!backup.exists());
        assert_eq!(fs::read_dir(folder).unwrap().count(), 1);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn recovery_changes_nothing_for_a_swap_that_stopped_before_its_first_rename() {
        let (root, source, destination, _) = stopped_swap(0);
        let folder = destination.parent().unwrap();

        recover_directory(folder).unwrap();

        assert_eq!(fs::read(&destination).unwrap(), b"old");
        assert_eq!(fs::read(&source).unwrap(), b"new");
        assert_eq!(fs::read_dir(folder).unwrap().count(), 1);
        fs::remove_dir_all(root).unwrap();
    }

    /// Something else took the destination's name while its file lay under
    /// the backup name: neither is removed, and the record stays.
    #[test]
    fn recovery_keeps_the_backup_of_a_swap_whose_destination_is_now_another_file() {
        let (root, source, destination, backup) = stopped_swap(1);
        let folder = destination.parent().unwrap();
        fs::write(&destination, b"somebody else's").unwrap();

        recover_directory(folder).unwrap();

        assert_eq!(fs::read(&destination).unwrap(), b"somebody else's");
        assert_eq!(fs::read(&backup).unwrap(), b"old");
        assert_eq!(fs::read(&source).unwrap(), b"new");
        assert_eq!(fs::read_dir(folder).unwrap().count(), 3);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_finished_swap_leaves_no_record() {
        let root = root();
        let source = root.join("source");
        let folder = root.join("folder");
        fs::create_dir_all(&folder).unwrap();
        let destination = folder.join("file");
        let backup = crate::staging::unique_backup_path(&destination).unwrap();
        fs::write(&source, b"new").unwrap();
        fs::write(&destination, b"old").unwrap();

        let record = SwapRecord::begin(&source, &destination, &backup).unwrap();
        assert_eq!(fs::read_dir(&folder).unwrap().count(), 2);
        record.finish();

        assert_eq!(fs::read_dir(&folder).unwrap().count(), 1);
        fs::remove_dir_all(root).unwrap();
    }

    /// A Replace that sends the original to the Recycle Bin frees the name
    /// before the new file takes it. A stop in between leaves the name free:
    /// recovery removes the copy's partial file, as always, and says that
    /// the name's file is in the bin.
    #[test]
    fn a_copy_stopped_after_its_original_went_to_the_bin_is_reported() {
        let root = root();
        let destination = root.join("report.txt");
        let stage = crate::staging::staging_path_for(&destination, "binned").unwrap();
        fs::write(&destination, b"old").unwrap();
        let records = FolderRecords::listed("binned", None);
        let mut lease = records.begin("source", &destination, &stage, None).unwrap();
        drop(lease.take_staged_file());
        fs::write(&stage, b"new").unwrap();
        lease.recycle_intent().unwrap();
        // The bin took the original, and then the power went.
        fs::remove_file(&destination).unwrap();
        drop(lease);
        drop(records);

        let mut report = Report::default();
        recover_directory_into(&root, &mut report).unwrap();

        assert_eq!(report.recycled, vec![destination.clone()]);
        assert_eq!(report.removed, vec![stage.clone()]);
        assert!(!stage.exists() && !destination.exists());
        assert_eq!(fs::read_dir(&root).unwrap().count(), 0);
        fs::remove_dir_all(root).unwrap();
    }

    /// The stop came before the bin took the original, or after the new
    /// file had the name: something is under the name, and there is nothing
    /// to tell.
    #[test]
    fn a_name_that_holds_a_file_is_not_reported_as_recycled() {
        let root = root();
        let destination = root.join("report.txt");
        let stage = crate::staging::staging_path_for(&destination, "kept").unwrap();
        fs::write(&destination, b"old").unwrap();
        let records = FolderRecords::listed("kept", None);
        let mut lease = records.begin("source", &destination, &stage, None).unwrap();
        drop(lease.take_staged_file());
        lease.recycle_intent().unwrap();
        drop(lease);
        drop(records);

        let mut report = Report::default();
        recover_directory_into(&root, &mut report).unwrap();

        assert!(report.recycled.is_empty());
        assert_eq!(fs::read(&destination).unwrap(), b"old");
        fs::remove_dir_all(root).unwrap();
    }

    /// The same-drive move: its record says the original is recycled. After
    /// a stop with the name free, the source is where it was and the name is
    /// reported; the record goes.
    #[test]
    fn a_swap_stopped_after_its_original_went_to_the_bin_is_reported() {
        let root = root();
        let source = root.join("source");
        let folder = root.join("folder");
        fs::create_dir_all(&folder).unwrap();
        let destination = folder.join("file");
        fs::write(&source, b"new").unwrap();
        fs::write(&destination, b"old").unwrap();
        let record = SwapRecord::begin_recycling(&source, &destination).unwrap();
        fs::remove_file(&destination).unwrap();
        drop(record);

        let mut report = Report::default();
        recover_directory_into(&folder, &mut report).unwrap();

        assert_eq!(report.recycled, vec![destination.clone()]);
        assert_eq!(
            fs::read(&source).unwrap(),
            b"new",
            "the source is not touched"
        );
        assert_eq!(
            fs::read_dir(&folder).unwrap().count(),
            0,
            "the record is gone"
        );

        // Stopped before the bin took it, or after the rename: nothing to say.
        fs::write(&destination, b"old").unwrap();
        drop(SwapRecord::begin_recycling(&source, &destination).unwrap());
        let mut report = Report::default();
        recover_directory_into(&folder, &mut report).unwrap();
        assert!(report.recycled.is_empty());
        assert_eq!(fs::read(&destination).unwrap(), b"old");
        assert_eq!(fs::read_dir(&folder).unwrap().count(), 1);
        fs::remove_dir_all(root).unwrap();
    }

    /// A swap in progress holds its record, so recovery by another transfer
    /// into the folder does not act on a state that is still changing.
    #[test]
    fn recovery_leaves_a_swap_that_is_still_running() {
        let root = root();
        let source = root.join("source");
        let folder = root.join("folder");
        fs::create_dir_all(&folder).unwrap();
        let destination = folder.join("file");
        let backup = crate::staging::unique_backup_path(&destination).unwrap();
        fs::write(&source, b"new").unwrap();
        fs::write(&destination, b"old").unwrap();
        let record = SwapRecord::begin(&source, &destination, &backup).unwrap();
        fs::rename(&destination, &backup).unwrap();

        recover_directory(&folder).unwrap();

        assert!(
            !destination.exists(),
            "the running swap was interfered with"
        );
        assert_eq!(fs::read(&backup).unwrap(), b"old");
        fs::rename(&source, &destination).unwrap();
        fs::remove_file(&backup).unwrap();
        record.finish();
        assert_eq!(fs::read(&destination).unwrap(), b"new");
        assert_eq!(fs::read_dir(&folder).unwrap().count(), 1);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn an_unconfirmed_full_direct_copy_is_kept_for_review_even_without_its_final_marker() {
        for length in [0, 3, 4] {
            let root = root();
            let destination = root.join("direct");
            let lease = StagingLease::begin_direct("source", &destination, length).unwrap();
            fs::write(&destination, b"abc").unwrap();
            drop(lease);
            let mut report = Report::default();
            recover_directory_into(&root, &mut report).unwrap();
            if length <= 3 {
                assert_eq!(report.review_required, 1);
                assert_eq!(report.kept, vec![destination.clone()]);
                assert_eq!(fs::read(&destination).unwrap(), b"abc");
            } else {
                assert_eq!(report.removed, vec![destination.clone()]);
                assert!(!destination.exists());
            }
            assert!(!record_path(&destination).unwrap().exists());
            fs::remove_dir_all(root).unwrap();
        }
    }

    #[test]
    fn a_failed_review_write_still_suppresses_in_process_cleanup() {
        let root = root();
        let destination = root.join("copy");
        let stage = crate::staging::staging_path_for(&destination, "test").unwrap();
        let records = FolderRecords::new("test");
        let mut owner = records.begin("source", &destination, &stage, None).unwrap();
        drop(owner.take_staged_file());
        fs::write(&stage, b"kept").unwrap();
        kill_open_records_under(&root);
        let error = owner.uncertain_destination("Server disconnected");
        assert!(error.is_uncertain_destination());
        assert!(error.message.contains("Could not persist"));
        assert!(owner.abort().is_err());
        assert!(records.begin("source", &destination, &stage, None).is_err());
        assert_eq!(fs::read(&stage).unwrap(), b"kept");
        drop(records);
        assert_eq!(record_count(&root), 1);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn recovery_distinguishes_committed_and_abandoned_inplace_files() {
        for committed in [false, true] {
            let root = root();
            let destination = root.join("inplace");
            let mut lease =
                StagingLease::begin("source", &destination, &destination, false).unwrap();
            fs::write(&destination, b"downloaded").unwrap();
            if committed {
                lease.record.committed = true;
                lease.persist().unwrap();
            }
            drop(lease);
            recover_directory(&root).unwrap();
            assert_eq!(destination.exists(), committed);
            if committed {
                assert_eq!(fs::read(&destination).unwrap(), b"downloaded");
            }
            fs::remove_dir_all(root).unwrap();
        }
    }

    /// Finishing a file written under its final name must not need to write
    /// anything. On a full volume the completion mark could not be written,
    /// the file was reported as copied all the same, and the next recovery
    /// deleted it as unfinished. Removing the record is the completion.
    #[test]
    fn finishing_a_write_directly_file_writes_nothing_to_its_record() {
        let root = root();
        let destination = root.join("inplace");
        let lease = StagingLease::begin("source", &destination, &destination, false).unwrap();
        fs::write(&destination, b"downloaded").unwrap();
        let record = record_path(&destination).unwrap();
        // A second name for the record shows what it held when it was removed.
        let as_finished = root.join("record-as-finished");
        if let Err(error) = fs::hard_link(&record, &as_finished) {
            // FAT and exFAT have no hard links, and nothing else shows what
            // a record held when it was removed. What is checked here does
            // not depend on the volume; anywhere else the failure stands.
            assert!(crate::staging::ids_change_on_rename(&root), "{error}");
            drop(lease);
            fs::remove_dir_all(root).unwrap();
            return;
        }

        lease.finish().unwrap();

        assert!(!record.exists());
        let lines = fs::read_to_string(&as_finished).unwrap();
        assert_eq!(
            lines.lines().count(),
            1,
            "finish wrote to the record: {lines}"
        );
        recover_directory(&root).unwrap();
        assert_eq!(fs::read(&destination).unwrap(), b"downloaded");
        fs::remove_dir_all(root).unwrap();
    }

    /// A move with "write directly" on deletes its source once the file is
    /// complete. The file's own record did not say it was a move, so when the
    /// record's removal had not reached the disk, recovery took the complete
    /// file, by then the only copy, for an abandoned one and deleted it.
    #[test]
    fn recovery_keeps_a_file_a_move_wrote_directly_when_its_source_is_gone() {
        let root = root();
        let destination = root.join("inplace");
        let source = root.join("gone");
        let lease = StagingLease::begin_for_move(
            &source.to_string_lossy(),
            &destination,
            &destination,
            Some(10),
        )
        .unwrap();
        fs::write(&destination, b"downloaded").unwrap();
        // The process stops: the record stays, without a completion mark.
        drop(lease);

        recover_directory(&root).unwrap();

        assert_eq!(fs::read(&destination).unwrap(), b"downloaded");
        assert!(!record_path(&destination).unwrap().exists());
        fs::remove_dir_all(root).unwrap();
    }

    /// A file's own record gets a line each time the lease changes it (a
    /// backup recorded, a completion marked). Each line ends with its own
    /// newline: recovery reads the last complete line, and a line written
    /// straight after another without one read as no line at all.
    #[test]
    fn an_own_record_written_twice_holds_two_complete_lines() {
        let root = root();
        let destination = root.join("direct.bin");
        let mut lease = StagingLease::begin("source", &destination, &destination, false).unwrap();
        let existing = root.join("aside");
        fs::write(&existing, b"aside").unwrap();
        lease.backup_intent(&existing, &existing).unwrap();
        let path = record_path(&destination).unwrap();
        // The lease locks its record, and on Windows a locked file cannot be
        // read by anyone else. A lease that ends unsettled leaves the record.
        drop(lease);
        let bytes = fs::read(&path).unwrap();

        assert!(bytes.ends_with(b"\n"));
        let lines: Vec<&[u8]> = bytes
            .split(|byte| *byte == b'\n')
            .filter(|line| !line.is_empty())
            .collect();
        assert_eq!(lines.len(), 2, "{}", String::from_utf8_lossy(&bytes));
        for line in lines {
            serde_json::from_slice::<Record>(line).expect("each line is a whole record");
        }
        fs::remove_dir_all(root).unwrap();
    }

    /// Version 1.1.5 named the record of a file written directly under its
    /// final name with another hash: the record was found, then passed over
    /// because its name was not the one this version gives it, and the
    /// half-written file stayed under its name for good.
    #[test]
    fn recovery_removes_a_file_that_115_was_writing_directly() {
        let root = root();
        let destination = root.join("report.txt");
        fs::write(&destination, b"half of the rep").unwrap();
        let record = Record {
            version: OWN_RECORD,
            source: root.join("source.txt").to_string_lossy().into_owned(),
            destination: destination.clone(),
            staged: destination.clone(),
            staged_id: file_identity(&destination).unwrap(),
            backup: None,
            committed: false,
            moved: None,
            direct_len: None,
            look: None,
            recycled: false,
            resume: None,
            hidden_digest: None,
            generation: None,
        };
        // A name of the 1.1.5 form whose hash is not this version's.
        let old_name = root.join(".report.txt.0123456789abcdef.sumafile-partial.state");
        assert_ne!(Some(&old_name), record_path(&destination).as_ref());
        let mut line = serde_json::to_vec(&record).unwrap();
        line.push(b'\n');
        fs::write(&old_name, line).unwrap();

        recover_directory(&root).unwrap();

        assert!(!destination.exists(), "the half-written file is removed");
        assert!(!old_name.exists(), "and its record");
        fs::remove_dir_all(root).unwrap();
    }

    /// A record of that form that does not name a file of its own folder,
    /// written directly under the name the record's name holds, is not
    /// taken for one.
    #[test]
    fn recovery_leaves_a_record_of_the_old_form_that_names_another_file() {
        let root = root();
        let destination = root.join("report.txt");
        fs::write(&destination, b"someone's file").unwrap();
        let record = Record {
            version: OWN_RECORD,
            source: root.join("source.txt").to_string_lossy().into_owned(),
            destination: destination.clone(),
            staged: destination.clone(),
            staged_id: file_identity(&destination).unwrap(),
            backup: None,
            committed: false,
            moved: None,
            direct_len: None,
            look: None,
            recycled: false,
            resume: None,
            hidden_digest: None,
            generation: None,
        };
        let other_name = root.join(".notes.txt.0123456789abcdef.sumafile-partial.state");
        let mut line = serde_json::to_vec(&record).unwrap();
        line.push(b'\n');
        fs::write(&other_name, line).unwrap();

        recover_directory(&root).unwrap();

        assert_eq!(fs::read(&destination).unwrap(), b"someone's file");
        fs::remove_dir_all(root).unwrap();
    }

    /// A move gives a file up during its pass while the source is still in
    /// place: a move deletes its source only once the file has its name. The
    /// clean-up used the rule for recovery after a crash, so a source that
    /// had changed length since the copy began was taken for gone, and the
    /// partial file, at full length, was given the final name.
    #[test]
    fn a_move_given_up_during_its_pass_removes_its_partial_file_whatever_the_source_looks_like() {
        let root = root();
        let records = FolderRecords::new("pass");
        let source = root.join("growing.log");
        fs::write(&source, b"whole").unwrap();
        let (lease, stage, destination) = begin_moved(&records, &root, &source, 5, b"whole");
        // The source grew while it was copied, and the copy failed for it.
        fs::write(&source, b"whole and more").unwrap();

        lease.abort().unwrap();

        assert!(!stage.exists(), "the partial file is removed");
        assert!(!destination.exists(), "nothing was given the final name");
        assert_eq!(fs::read(&source).unwrap(), b"whole and more");
        drop(records);
        fs::remove_dir_all(root).unwrap();
    }

    /// The same for a file a move writes directly under its final name.
    #[test]
    fn a_direct_write_of_a_move_given_up_during_its_pass_removes_the_file() {
        let root = root();
        let source = root.join("shrinking.bin");
        fs::write(&source, b"ten bytes!").unwrap();
        let destination = root.join("copy.bin");
        let mut lease = StagingLease::begin_for_move(
            &source.to_string_lossy(),
            &destination,
            &destination,
            Some(10),
        )
        .unwrap();
        let mut file = lease.take_staged_file().unwrap();
        file.write_all(b"ten bytes!").unwrap();
        drop(file);
        fs::write(&source, b"short").unwrap();

        lease.abort().unwrap();

        assert!(
            !destination.exists(),
            "the file written for the move is removed"
        );
        assert!(!record_path(&destination).unwrap().exists());
        fs::remove_dir_all(root).unwrap();
    }

    /// A copy keeps its source's Hidden attribute, so a file a move wrote
    /// directly is hidden when its source was. Recovery took a hidden file
    /// for unfinished and kept its record for ever, with a warning on every
    /// visit to the folder. Only a partial file is hidden while it is written.
    #[cfg(windows)]
    #[test]
    fn recovery_settles_a_hidden_file_a_move_wrote_directly_when_its_source_is_gone() {
        let root = root();
        let destination = root.join("hidden.ini");
        let source = root.join("gone");
        let lease = StagingLease::begin_for_move(
            &source.to_string_lossy(),
            &destination,
            &destination,
            Some(6),
        )
        .unwrap();
        fs::write(&destination, b"hidden").unwrap();
        set_hidden(&destination, true);
        drop(lease);

        recover_directory(&root).unwrap();

        assert_eq!(fs::read(&destination).unwrap(), b"hidden");
        assert!(
            !record_path(&destination).unwrap().exists(),
            "the record is settled"
        );
        set_hidden(&destination, false);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn recovery_keeps_an_unfinished_file_a_move_wrote_directly_when_its_source_is_gone() {
        let root = root();
        let destination = root.join("inplace");
        let source = root.join("gone");
        let lease = StagingLease::begin_for_move(
            &source.to_string_lossy(),
            &destination,
            &destination,
            Some(10),
        )
        .unwrap();
        fs::write(&destination, b"down").unwrap();
        drop(lease);

        recover_directory(&root).unwrap();

        assert_eq!(fs::read(&destination).unwrap(), b"down");
        assert!(record_path(&destination).unwrap().exists());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn recovery_removes_a_file_a_move_wrote_directly_when_its_source_is_still_there() {
        let root = root();
        let destination = root.join("inplace");
        let source = root.join("source");
        fs::write(&source, b"downloaded").unwrap();
        let lease = StagingLease::begin_for_move(
            &source.to_string_lossy(),
            &destination,
            &destination,
            Some(10),
        )
        .unwrap();
        fs::write(&destination, b"down").unwrap();
        drop(lease);

        recover_directory(&root).unwrap();

        assert!(!destination.exists());
        assert_eq!(fs::read(&source).unwrap(), b"downloaded");
        fs::remove_dir_all(root).unwrap();
    }

    /// The source of a move is gone and something else has its name by now:
    /// a file of another length is not the source, and the partial file is
    /// still the only copy.
    #[test]
    fn recovery_keeps_a_moved_file_when_another_file_has_taken_its_source_name() {
        let root = root();
        let source = root.join("elsewhere");
        let folder = root.join("folder");
        fs::create_dir(&folder).unwrap();
        let records = FolderRecords::new("pass");
        let (lease, stage, destination) = begin_moved(&records, &folder, &source, 5, b"whole");
        drop(lease);
        drop(records);
        fs::write(&source, b"a different file").unwrap();

        recover_directory(&folder).unwrap();

        assert!(!stage.exists());
        assert_eq!(fs::read(&destination).unwrap(), b"whole");
        assert_eq!(fs::read(&source).unwrap(), b"a different file");
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn recovery_does_not_discard_a_move_for_a_reused_source_of_equal_length() {
        for occupied in [false, true] {
            let root = root();
            let source = root.join("source");
            let records = FolderRecords::new("pass");
            let (lease, stage, destination) = begin_moved(&records, &root, &source, 5, b"whole");
            drop(lease);
            drop(records);
            fs::write(&source, b"other").unwrap();
            File::options()
                .write(true)
                .open(&source)
                .unwrap()
                .set_modified(fs::metadata(&stage).unwrap().modified().unwrap())
                .unwrap();
            if occupied {
                fs::write(&destination, b"mine").unwrap();
            }
            for _ in 0..2 {
                recover_directory(&root).unwrap();
                assert_eq!(fs::read(&source).unwrap(), b"other");
                if occupied {
                    assert_eq!(fs::read(&destination).unwrap(), b"mine");
                    assert_eq!(fs::read(&stage).unwrap(), b"whole");
                } else {
                    assert_eq!(fs::read(&destination).unwrap(), b"whole");
                }
            }
            fs::remove_dir_all(root).unwrap();
        }
    }

    /// A file written under its final name whose record can be neither
    /// removed nor marked complete is reported as failed. It used to stay,
    /// for recovery to delete at some later transfer into the folder, by
    /// which time it might have been opened or changed. It is removed at once.
    #[test]
    fn a_write_directly_file_whose_record_cannot_be_settled_is_removed_at_once() {
        let root = root();
        let destination = root.join("inplace");
        let mut lease = StagingLease::begin("source", &destination, &destination, false).unwrap();
        // Written and closed, as a copy leaves the file before it finishes.
        let mut written = lease.take_staged_file().unwrap();
        written.write_all(b"downloaded").unwrap();
        drop(written);
        let record = record_path(&destination).unwrap();
        // The record cannot be removed: a folder with something in it has
        // its name. It cannot be marked either: it is full.
        let moved_away = root.join("record-moved-away");
        fs::rename(&record, &moved_away).unwrap();
        fs::create_dir(&record).unwrap();
        fs::write(record.join("occupant"), b"x").unwrap();
        // Filled through the lease's own handle, which holds the record's
        // lock. Windows refuses the change to any other handle.
        let Home::Own { file, .. } = &lease.home else {
            panic!("a file's own record");
        };
        file.set_len(RECORD_LIMIT).unwrap();

        let error = lease.finish().unwrap_err();

        assert!(error.contains("full"), "{error}");
        assert!(
            !destination.exists(),
            "the file was left for recovery to delete later"
        );
        fs::remove_dir_all(root).unwrap();
    }

    /// A crash during a transfer planned as `C:\\Dest` is still recovered when
    /// the folder is next visited as `c:\\dest`.
    #[test]
    fn recovery_ignores_path_spelling_differences() {
        let root = root();
        let destination = root.join("file");
        let stage = crate::staging::staging_path_for(&destination, "case").unwrap();
        let lease = StagingLease::begin("source", &destination, &stage, false).unwrap();
        drop(lease);
        assert!(stage.exists());

        let respelled = PathBuf::from(root.to_string_lossy().to_ascii_lowercase());
        recover_directory(&respelled).unwrap();
        assert!(!stage.exists(), "abandoned partial was not cleaned up");
        assert!(!record_path(&stage).unwrap().exists());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn recovery_retains_replaced_artifact_without_blocking_the_directory() {
        let root = root();
        let destination = root.join("file");
        let stage = crate::staging::staging_path_for(&destination, "swap").unwrap();
        let lease = StagingLease::begin("source", &destination, &stage, false).unwrap();
        fs::rename(&stage, root.join("original-stage")).unwrap();
        fs::write(&stage, b"another transfer").unwrap();
        drop(lease);
        // A record whose artifact changed identity is kept for inspection, but
        // it must not make every later transfer into this folder fail.
        recover_directory(&root).expect("conflicting record is retained, not fatal");
        assert_eq!(fs::read(&stage).unwrap(), b"another transfer");
        assert!(record_path(&stage).unwrap().exists());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn owned_staging_identity_holds_while_handles_are_open() {
        let root = root();
        let destination = root.join("file");
        let stage = crate::staging::staging_path_for(&destination, "open").unwrap();
        let mut lease = StagingLease::begin("source", &destination, &stage, false).unwrap();
        // The lease still holds the handle it created the staging file with.
        assert!(lease.owns_staged());
        // A writer that keeps the partial open is not a replacement either.
        let writer = OpenOptions::new().write(true).open(&stage).unwrap();
        assert!(lease.owns_staged());
        drop(writer);
        drop(lease.take_staged_file());
        assert!(lease.owns_staged());
        drop(lease);
        fs::remove_dir_all(root).unwrap();
    }

    // The folder records: one per destination folder of a pass, a line per file.

    fn record_count(directory: &Path) -> usize {
        record_files(directory).unwrap().len()
    }

    /// Begins a file of the pass in `directory` and writes `contents` to its partial.
    fn begin_in(
        records: &FolderRecords,
        directory: &Path,
        name: &str,
        contents: &[u8],
    ) -> (StagingLease, PathBuf, PathBuf) {
        let destination = directory.join(name);
        let stage = crate::staging::staging_path_for(&destination, "pass").unwrap();
        let mut lease = records.begin("source", &destination, &stage, None).unwrap();
        let mut partial = lease.take_staged_file().unwrap();
        partial.write_all(contents).unwrap();
        drop(partial);
        (lease, stage, destination)
    }

    /// Begins a file of a move in `directory`: `source` is deleted once the
    /// file has its final name, and is `length` bytes long.
    fn begin_moved(
        records: &FolderRecords,
        directory: &Path,
        source: &Path,
        length: u64,
        contents: &[u8],
    ) -> (StagingLease, PathBuf, PathBuf) {
        let destination = directory.join("file");
        let stage = crate::staging::staging_path_for(&destination, "pass").unwrap();
        let mut lease = records
            .begin(
                &source.to_string_lossy(),
                &destination,
                &stage,
                Some(length),
            )
            .unwrap();
        let mut partial = lease.take_staged_file().unwrap();
        partial.write_all(contents).unwrap();
        drop(partial);
        // A copy clears the Hidden attribute of its partial file once the last
        // byte is written and flushed; until then the file is unfinished,
        // whatever its length.
        if contents.len() as u64 == length {
            set_hidden(&stage, false);
        }
        (lease, stage, destination)
    }

    /// Sets or clears the Hidden attribute, which only Windows has.
    #[cfg(windows)]
    fn set_hidden(path: &Path, hidden: bool) {
        use std::os::windows::ffi::OsStrExt;
        use windows_sys::Win32::Storage::FileSystem::{
            GetFileAttributesW, SetFileAttributesW, FILE_ATTRIBUTE_HIDDEN, FILE_ATTRIBUTE_NORMAL,
            INVALID_FILE_ATTRIBUTES,
        };
        let wide: Vec<u16> = path.as_os_str().encode_wide().chain([0]).collect();
        let attributes = unsafe { GetFileAttributesW(wide.as_ptr()) };
        assert_ne!(attributes, INVALID_FILE_ATTRIBUTES, "{}", path.display());
        let changed = if hidden {
            attributes | FILE_ATTRIBUTE_HIDDEN
        } else {
            attributes & !FILE_ATTRIBUTE_HIDDEN
        };
        let changed = if changed == 0 {
            FILE_ATTRIBUTE_NORMAL
        } else {
            changed
        };
        assert_ne!(
            unsafe { SetFileAttributesW(wide.as_ptr(), changed) },
            0,
            "{}",
            path.display()
        );
    }

    #[cfg(not(windows))]
    fn set_hidden(_path: &Path, _hidden: bool) {}

    #[test]
    fn hidden_move_recovery_requires_the_verified_bytes_and_a_free_name() {
        for (tampered, occupied) in [(false, false), (true, false), (false, true)] {
            let root = root();
            let records = FolderRecords::new("pass");
            let (mut lease, stage, destination) =
                begin_moved(&records, &root, &root.join("gone-source"), 5, b"moved");
            set_hidden(&stage, true);
            lease
                .confirm_hidden_move(*blake3::hash(b"moved").as_bytes())
                .unwrap();
            drop(lease);
            drop(records);
            if tampered {
                OpenOptions::new()
                    .write(true)
                    .open(&stage)
                    .unwrap()
                    .write_all(b"other")
                    .unwrap();
            }
            if occupied {
                fs::write(&destination, b"late").unwrap();
            }
            recover_directory(&root).unwrap();
            if tampered || occupied {
                assert_eq!(
                    fs::read(&stage).unwrap(),
                    if tampered { b"other" } else { b"moved" }
                );
                if occupied {
                    assert_eq!(fs::read(&destination).unwrap(), b"late");
                } else {
                    assert!(!destination.exists());
                }
                assert_eq!(record_count(&root), 1);
            } else {
                assert_eq!(fs::read(&destination).unwrap(), b"moved");
                assert!(!stage.exists());
                #[cfg(windows)]
                assert!(crate::staging::is_hidden(&destination));
                assert_eq!(record_count(&root), 0);
            }
            fs::remove_dir_all(root).unwrap();
        }
    }

    /// A partial file of the full length that is still Hidden is not
    /// complete: a copy written in several streams reaches the full length
    /// with its first write. Recovery keeps it instead of publishing it.
    #[cfg(windows)]
    #[test]
    fn recovery_keeps_a_moved_file_of_full_length_that_is_still_hidden() {
        let root = root();
        let records = FolderRecords::new("pass");
        let (lease, stage, destination) =
            begin_moved(&records, &root, &root.join("gone-source"), 5, b"moved");
        set_hidden(&stage, true);
        drop(lease);
        drop(records);

        recover_directory(&root).unwrap();

        assert_eq!(fs::read(&stage).unwrap(), b"moved");
        assert!(!destination.exists());
        assert_eq!(record_count(&root), 1);
        fs::remove_dir_all(root).unwrap();
    }

    /// The record of a folder used to be created under the lock that every
    /// copy thread takes to begin a file, so a slow create (a share, a busy
    /// disk) held up the files of every other folder.
    #[test]
    fn a_folder_record_being_created_does_not_hold_up_another_folder() {
        let root = root();
        let slow = root.join("slow");
        let quick = root.join("quick");
        fs::create_dir(&slow).unwrap();
        fs::create_dir(&quick).unwrap();
        let records = FolderRecords::new("pass");
        let gate = pause::arm(pause::Point::Create, &slow);
        let (records_ref, slow_ref, quick_ref) = (&records, &slow, &quick);
        std::thread::scope(|scope| {
            let held = scope.spawn(move || begin_in(records_ref, slow_ref, "file", b"slow"));
            gate.entered
                .recv_timeout(Duration::from_secs(10))
                .expect("the slow folder's record is being created");
            let (done_tx, done) = std::sync::mpsc::channel();
            let other = scope.spawn(move || {
                let begun = begin_in(records_ref, quick_ref, "file", b"quick");
                let _ = done_tx.send(());
                begun
            });
            let other_done = done.recv_timeout(Duration::from_secs(5)).is_ok();
            gate.release.send(()).unwrap();
            assert!(
                other_done,
                "a file in another folder waited for the slow folder's record"
            );
            drop(held.join().unwrap());
            drop(other.join().unwrap());
        });
        drop(records);
        fs::remove_dir_all(root).unwrap();
    }

    /// A line that must reach the disk (where a Replace moves the existing
    /// file aside) used to be flushed while the record's write lock was
    /// held, so every other file of the folder waited for that flush.
    #[test]
    fn a_line_written_to_disk_does_not_hold_up_the_other_files_of_its_folder() {
        let root = root();
        let records = FolderRecords::new("pass");
        let (mut replacing, _, destination) = begin_in(&records, &root, "replaced", b"new");
        fs::write(&destination, b"old").unwrap();
        let backup = root.join(".replaced.backup.sumafile-replace-backup");
        let gate = pause::arm(pause::Point::Flush, &root);
        let (records_ref, root_ref) = (&records, &root);
        let (replacing_ref, backup_ref, destination_ref) = (&mut replacing, &backup, &destination);
        std::thread::scope(|scope| {
            let held =
                scope.spawn(move || replacing_ref.backup_intent(backup_ref, destination_ref));
            gate.entered
                .recv_timeout(Duration::from_secs(10))
                .expect("the line is being written to disk");
            let (done_tx, done) = std::sync::mpsc::channel();
            let other = scope.spawn(move || {
                let begun = begin_in(records_ref, root_ref, "other", b"other");
                let _ = done_tx.send(());
                begun
            });
            let other_done = done.recv_timeout(Duration::from_secs(5)).is_ok();
            gate.release.send(()).unwrap();
            assert!(
                other_done,
                "another file of the folder waited for the flush of a line"
            );
            held.join().unwrap().unwrap();
            drop(other.join().unwrap());
        });
        drop(replacing);
        drop(records);
        fs::remove_dir_all(root).unwrap();
    }

    /// A written partial file gets its final name through the handle that
    /// wrote it; a handle that cannot be renamed falls back to the rename by
    /// path, and a name that is taken is a conflict either way.
    #[test]
    fn a_partial_file_is_renamed_through_its_handle_or_else_by_path() {
        use std::sync::atomic::AtomicBool;
        let root = root();
        let records = FolderRecords::new("pass");
        fn promote(
            lease: &mut StagingLease,
            stage: &Path,
            destination: &Path,
            handle: Option<File>,
        ) -> Result<(), crate::reliability::Failure> {
            crate::staging::promote_leased_with_policy(
                stage,
                destination,
                false,
                &AtomicBool::new(false),
                &crate::policy::Policy::default(),
                lease,
                None,
                handle,
                |_, _| {},
            )
            .map(|_| ())
        }

        // Through the handle the lease created.
        let destination = root.join("first");
        let stage = crate::staging::staging_path_for(&destination, "pass").unwrap();
        let mut lease = records.begin("source", &destination, &stage, None).unwrap();
        let mut written = lease.take_staged_file().unwrap();
        written.write_all(b"first").unwrap();
        let counter = crate::ops::Counter::under(&root);
        promote(&mut lease, &stage, &destination, Some(written)).unwrap();
        let counts = counter.counts();
        drop(counter);
        lease.finish().unwrap();
        assert_eq!(fs::read(&destination).unwrap(), b"first");
        assert!(!stage.exists());
        // Through the handle: one rename and nothing looked up by path. A
        // rename through the handle that always failed would rename by path
        // and pass the checks above all the same.
        if cfg!(windows) {
            assert_eq!(
                (
                    counts.get(crate::ops::Op::Rename),
                    counts.get(crate::ops::Op::Stat)
                ),
                (1, 0),
                "{}",
                counts.describe()
            );
        }

        // Through a handle opened without delete access, as a later attempt
        // opens the partial file: by path.
        let destination = root.join("second");
        let stage = crate::staging::staging_path_for(&destination, "pass").unwrap();
        let mut lease = records.begin("source", &destination, &stage, None).unwrap();
        drop(lease.take_staged_file());
        let mut reopened = OpenOptions::new().write(true).open(&stage).unwrap();
        reopened.write_all(b"second").unwrap();
        promote(&mut lease, &stage, &destination, Some(reopened)).unwrap();
        lease.finish().unwrap();
        assert_eq!(fs::read(&destination).unwrap(), b"second");
        assert!(!stage.exists());

        // A name that is taken.
        let destination = root.join("taken");
        fs::write(&destination, b"someone else's").unwrap();
        let stage = crate::staging::staging_path_for(&destination, "pass").unwrap();
        let mut lease = records.begin("source", &destination, &stage, None).unwrap();
        let mut written = lease.take_staged_file().unwrap();
        written.write_all(b"new").unwrap();
        let error = promote(&mut lease, &stage, &destination, Some(written)).unwrap_err();
        assert!(error.is_conflict(), "{error}");
        assert_eq!(fs::read(&destination).unwrap(), b"someone else's");
        assert_eq!(fs::read(&stage).unwrap(), b"new");
        lease.abort().unwrap();
        drop(records);
        fs::remove_dir_all(root).unwrap();
    }

    /// A move deleted its source after giving the file its final name, and the
    /// power failed before that rename reached the disk: the complete file is
    /// back under its partial name and is the only copy. Recovery gives it
    /// its name; it must never delete it.
    #[test]
    fn recovery_publishes_a_complete_moved_file_whose_source_is_gone() {
        let root = root();
        let records = FolderRecords::new("pass");
        let (lease, stage, destination) =
            begin_moved(&records, &root, &root.join("gone-source"), 5, b"moved");
        drop(lease);
        drop(records);

        recover_directory(&root).unwrap();

        assert_eq!(fs::read(&destination).unwrap(), b"moved");
        assert!(!stage.exists());
        assert_eq!(record_count(&root), 0);
        fs::remove_dir_all(root).unwrap();
    }

    /// The same, but the copy is shorter than its source was: it cannot be
    /// given the final name, and it is still the only copy. It stays, with
    /// its record.
    #[test]
    fn recovery_keeps_an_incomplete_moved_file_whose_source_is_gone() {
        let root = root();
        let records = FolderRecords::new("pass");
        let (lease, stage, destination) =
            begin_moved(&records, &root, &root.join("gone-source"), 50, b"half");
        drop(lease);
        drop(records);

        recover_directory(&root).unwrap();

        assert_eq!(fs::read(&stage).unwrap(), b"half");
        assert!(!destination.exists());
        assert_eq!(record_count(&root), 1);
        fs::remove_dir_all(root).unwrap();
    }

    /// A move that stopped before it deleted its source lost nothing: the
    /// partial file is removed like any other.
    #[test]
    fn recovery_removes_a_moved_partial_whose_source_is_still_there() {
        let root = root();
        let source = root.join("source-kept");
        fs::write(&source, b"moved").unwrap();
        let records = FolderRecords::new("pass");
        let (lease, stage, destination) = begin_moved(&records, &root, &source, 5, b"moved");
        drop(lease);
        drop(records);

        recover_directory(&root).unwrap();

        assert!(!stage.exists());
        assert!(!destination.exists());
        assert_eq!(fs::read(&source).unwrap(), b"moved");
        assert_eq!(record_count(&root), 0);
        fs::remove_dir_all(root).unwrap();
    }

    /// A move with Replace stopped between its two renames after the power
    /// loss took the second one back: the old file is under its backup name,
    /// the complete new one under its partial name, and the source is gone.
    /// The user chose Replace and the new file is the only copy of what was
    /// moved: it gets the name, and the old file goes.
    #[test]
    fn recovery_finishes_a_replacing_move_whose_source_is_gone() {
        let root = root();
        let records = FolderRecords::new("pass");
        let destination = root.join("file");
        fs::write(&destination, b"old").unwrap();
        let (mut lease, stage, _) =
            begin_moved(&records, &root, &root.join("gone-source"), 3, b"new");
        let backup = root.join(".file.original.sumafile-replace-backup");
        lease.backup_intent(&backup, &destination).unwrap();
        fs::rename(&destination, &backup).unwrap();
        drop(lease);
        drop(records);

        recover_directory(&root).unwrap();

        assert_eq!(fs::read(&destination).unwrap(), b"new");
        assert!(!backup.exists());
        assert!(!stage.exists());
        assert_eq!(record_count(&root), 0);
        fs::remove_dir_all(root).unwrap();
    }

    /// A complete moved file whose name is taken (the old file was never moved
    /// aside) cannot be published and must not be deleted.
    #[test]
    fn recovery_keeps_a_complete_moved_file_when_its_name_is_taken() {
        let root = root();
        let records = FolderRecords::new("pass");
        let destination = root.join("file");
        fs::write(&destination, b"old").unwrap();
        let (lease, stage, _) = begin_moved(&records, &root, &root.join("gone-source"), 3, b"new");
        drop(lease);
        drop(records);

        recover_directory(&root).unwrap();

        assert_eq!(fs::read(&destination).unwrap(), b"old");
        assert_eq!(fs::read(&stage).unwrap(), b"new");
        assert_eq!(record_count(&root), 1);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_folder_has_one_record_for_all_the_files_a_pass_copies_into_it() {
        let root = root();
        let records = FolderRecords::new("pass");
        for index in 0..5 {
            let (lease, stage, destination) =
                begin_in(&records, &root, &format!("file-{index}"), b"contents");
            assert!(lease.owns_staged());
            assert_eq!(record_count(&root), 1, "file {index}");
            fs::rename(&stage, &destination).unwrap();
            lease.finish().unwrap();
        }
        // The record stays open between files and goes with the pass.
        assert_eq!(record_count(&root), 1);
        drop(records);
        assert_eq!(record_count(&root), 0);
        assert_eq!(fs::read_dir(&root).unwrap().count(), 5);
        fs::remove_dir_all(root).unwrap();
    }

    /// A drive that dropped out takes the handles of its folders' records
    /// with it. Once it is back the pass lets those records go: the next
    /// file of such a folder gets a fresh one, and the folders of other
    /// drives keep theirs.
    #[test]
    fn the_records_of_a_drive_that_came_back_are_begun_afresh() {
        let root = root();
        let (album, disk) = (root.join("stick").join("album"), root.join("disk"));
        fs::create_dir_all(&album).unwrap();
        fs::create_dir_all(&disk).unwrap();
        let records = FolderRecords::new("pass");
        let (first, first_stage, first_destination) = begin_in(&records, &album, "first", b"1");
        fs::rename(&first_stage, &first_destination).unwrap();
        first.finish().unwrap();
        let (elsewhere, elsewhere_stage, elsewhere_destination) =
            begin_in(&records, &disk, "elsewhere", b"2");
        fs::rename(&elsewhere_stage, &elsewhere_destination).unwrap();
        elsewhere.finish().unwrap();
        let record_of = |folder: &Path| -> Vec<PathBuf> {
            let mut records: Vec<PathBuf> = fs::read_dir(folder)
                .unwrap()
                .flatten()
                .map(|entry| entry.path())
                .filter(|path| path.to_string_lossy().ends_with(".state"))
                .collect();
            records.sort();
            records
        };
        let (before_on_stick, before_on_disk) = (record_of(&album), record_of(&disk));
        assert_eq!((before_on_stick.len(), before_on_disk.len()), (1, 1));

        records.forget_under(&root.join("stick"));

        // Nothing was owed in the stick's record: it went with its handle.
        assert!(record_of(&album).is_empty());
        assert_eq!(record_of(&disk), before_on_disk);
        let (next, next_stage, next_destination) = begin_in(&records, &album, "next", b"3");
        let (again, again_stage, again_destination) = begin_in(&records, &disk, "again", b"4");
        assert_eq!(record_of(&album).len(), 1, "a fresh record on the stick");
        assert_eq!(
            record_of(&disk),
            before_on_disk,
            "the disk's record is the same file"
        );
        fs::rename(&next_stage, &next_destination).unwrap();
        next.finish().unwrap();
        fs::rename(&again_stage, &again_destination).unwrap();
        again.finish().unwrap();

        drop(records);
        assert_eq!(record_count(&album) + record_count(&disk), 0);
        fs::remove_dir_all(root).unwrap();
    }

    /// A drive that dropped out and came back while nothing was written to
    /// a folder (the task was paused, or was reading its source) leaves the
    /// folder's record with a handle that died. A file begun through it
    /// fails and leaves no partial file; once the pass lets go of the
    /// folder's records, the next file gets a fresh one.
    #[test]
    fn a_record_that_died_fails_a_file_until_the_pass_lets_go_of_it() {
        let root = root();
        let records = FolderRecords::new("pass");
        let (first, first_stage, first_destination) = begin_in(&records, &root, "first", b"whole");
        fs::rename(&first_stage, &first_destination).unwrap();
        first.finish().unwrap();

        kill_open_records_under(&root);

        let destination = root.join("second");
        let stage = crate::staging::staging_path_for(&destination, "pass").unwrap();
        let refused = records
            .begin("source", &destination, &stage, None)
            .err()
            .expect("the record takes no line");
        assert!(refused.contains("Write transfer ownership"), "{refused}");
        assert!(!stage.exists(), "a partial file nobody recorded was left");

        records.forget_under(&root);
        let (second, second_stage, _) = begin_in(&records, &root, "second", b"whole");
        fs::rename(&second_stage, &destination).unwrap();
        second.finish().unwrap();

        drop(records);
        assert_eq!(record_count(&root), 0);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn recovery_removes_what_a_stopped_pass_left_and_keeps_what_it_published() {
        let root = root();
        let records = FolderRecords::new("pass");
        let (published, stage, destination) = begin_in(&records, &root, "published", b"whole");
        fs::rename(&stage, &destination).unwrap();
        published.finish().unwrap();
        let (first, first_stage, _) = begin_in(&records, &root, "first", b"half");
        let (second, second_stage, _) = begin_in(&records, &root, "second", b"half");

        // A running pass is left alone.
        recover_directory(&root).unwrap();
        assert!(first_stage.exists() && second_stage.exists());

        // The pass stops without cleaning up.
        drop(first);
        drop(second);
        drop(records);
        assert_eq!(record_count(&root), 1);
        assert!(first_stage.exists() && second_stage.exists());

        recover_directory(&root).unwrap();
        assert!(!first_stage.exists());
        assert!(!second_stage.exists());
        assert_eq!(fs::read(&destination).unwrap(), b"whole");
        assert_eq!(record_count(&root), 0);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn recovery_keeps_a_folder_record_whose_partial_is_now_another_file() {
        let root = root();
        let records = FolderRecords::new("pass");
        let (swapped, swapped_stage, _) = begin_in(&records, &root, "swapped", b"half");
        let (plain, plain_stage, _) = begin_in(&records, &root, "plain", b"half");
        fs::rename(&swapped_stage, root.join("moved-away")).unwrap();
        fs::write(&swapped_stage, b"another transfer").unwrap();
        drop(swapped);
        drop(plain);
        drop(records);

        recover_directory(&root).expect("a record that is kept does not fail the folder");

        // The file that is not the recorded one is kept, and so is the record
        // that names it; the other file of the same record is cleaned up.
        assert_eq!(fs::read(&swapped_stage).unwrap(), b"another transfer");
        assert!(!plain_stage.exists());
        assert_eq!(record_count(&root), 1);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn recovery_restores_a_replaced_file_from_a_folder_record() {
        for promoted in [false, true] {
            let root = root();
            let records = FolderRecords::new("pass");
            let destination = root.join("file");
            fs::write(&destination, b"old").unwrap();
            let (mut lease, stage, _) = begin_in(&records, &root, "file", b"new");
            let backup = root.join(".file.original.sumafile-replace-backup");
            lease.backup_intent(&backup, &destination).unwrap();
            fs::rename(&destination, &backup).unwrap();
            if promoted {
                fs::rename(&stage, &destination).unwrap();
            }
            drop(lease);
            drop(records);

            recover_directory(&root).unwrap();

            assert_eq!(
                fs::read(&destination).unwrap(),
                if promoted { b"new" } else { b"old" }
            );
            assert!(!backup.exists());
            assert!(!stage.exists());
            assert_eq!(record_count(&root), 0);
            fs::remove_dir_all(root).unwrap();
        }
    }

    #[test]
    fn a_full_folder_record_is_replaced_and_removed_when_its_files_are_done() {
        let root = root();
        // Room for three lines or so.
        let records = FolderRecords::with_limits("pass", 1024, OPEN_FOLDER_RECORDS);
        let mut most = 0;
        let (held, held_stage, held_destination) = begin_in(&records, &root, "held", b"x");
        for index in 0..40 {
            let (lease, stage, destination) =
                begin_in(&records, &root, &format!("file-{index}"), b"x");
            fs::rename(&stage, &destination).unwrap();
            lease.finish().unwrap();
            most = most.max(record_count(&root));
        }
        // The first record is kept for the file still being copied; every
        // other full one went when its last file was done.
        assert_eq!(most, 2);
        assert_eq!(record_count(&root), 2);
        fs::rename(&held_stage, &held_destination).unwrap();
        held.finish().unwrap();
        assert_eq!(record_count(&root), 1);
        drop(records);
        assert_eq!(record_count(&root), 0);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_pass_keeps_a_limited_number_of_idle_folder_records_open() {
        let root = root();
        let records = FolderRecords::with_limits("pass", ROTATE_BYTES, 2);
        let folders: Vec<PathBuf> = (0..5)
            .map(|index| {
                let folder = root.join(format!("folder-{index}"));
                fs::create_dir(&folder).unwrap();
                folder
            })
            .collect();
        for folder in &folders {
            let (lease, stage, destination) = begin_in(&records, folder, "file", b"x");
            fs::rename(&stage, &destination).unwrap();
            lease.finish().unwrap();
        }
        let open: usize = folders.iter().map(|folder| record_count(folder)).sum();
        assert_eq!(open, 2);
        // The folders used last are the ones still open.
        assert_eq!(record_count(&folders[4]), 1);
        assert_eq!(record_count(&folders[0]), 0);
        drop(records);
        let open: usize = folders.iter().map(|folder| record_count(folder)).sum();
        assert_eq!(open, 0);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_retry_takes_over_the_partial_its_own_pass_left() {
        let root = root();
        let records = FolderRecords::new("pass");
        let (abandoned, stage, destination) = begin_in(&records, &root, "movie.mp4", b"half");
        // Dropped without finish or abort, as when its clean-up failed.
        drop(abandoned);
        assert_eq!(fs::read(&stage).unwrap(), b"half");

        let mut retried = records.begin("source", &destination, &stage, None).unwrap();
        assert_eq!(fs::metadata(&stage).unwrap().len(), 0);
        assert!(retried.owns_staged());
        drop(retried.take_staged_file());
        fs::rename(&stage, &destination).unwrap();
        retried.finish().unwrap();
        drop(records);
        // Nothing is left for a later visit to the folder.
        assert_eq!(record_count(&root), 0);
        fs::remove_dir_all(root).unwrap();
    }

    /// A later pass of the same task finds what an earlier one left: the
    /// earlier pass's record is no longer held, so the folder is recovered.
    #[test]
    fn a_later_pass_takes_over_the_partial_an_earlier_pass_left() {
        let root = root();
        let earlier = FolderRecords::new("pass");
        let (abandoned, stage, destination) = begin_in(&earlier, &root, "movie.mp4", b"half");
        drop(abandoned);
        drop(earlier);
        assert_eq!(record_count(&root), 1);
        assert_eq!(fs::read(&stage).unwrap(), b"half");

        let later = FolderRecords::new("pass");
        let mut retried = later.begin("source", &destination, &stage, None).unwrap();
        assert_eq!(fs::metadata(&stage).unwrap().len(), 0);
        drop(retried.take_staged_file());
        fs::rename(&stage, &destination).unwrap();
        retried.finish().unwrap();
        drop(later);
        assert_eq!(record_count(&root), 0);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_partial_that_no_record_names_is_not_taken_over() {
        let root = root();
        let records = FolderRecords::new("pass");
        let destination = root.join("file");
        let stage = crate::staging::staging_path_for(&destination, "pass").unwrap();
        fs::write(&stage, b"someone else's").unwrap();

        let error = records
            .begin("source", &destination, &stage, None)
            .err()
            .expect("an unrecorded partial is not this pass's");

        assert!(error.contains("staging"), "{error}");
        assert_eq!(fs::read(&stage).unwrap(), b"someone else's");
        drop(records);
        assert_eq!(record_count(&root), 0);
        fs::remove_dir_all(root).unwrap();
    }

    /// A build from before folder records reads the last line of a record and
    /// acts only on version 1, so it leaves these alone.
    /// Writes `record` as the one line of a record file, the way a hand-made
    /// or damaged record would lie in a folder.
    fn plant_record(path: &Path, record: &Record) {
        let mut line = serde_json::to_vec(record).unwrap();
        line.push(b'\n');
        fs::write(path, line).unwrap();
    }

    /// A record of a file written under its final name can name anything in
    /// its folder. What it names is a file: a folder under that name is
    /// somebody's data and recovery must leave it alone.
    #[test]
    fn recovery_never_removes_a_folder_that_a_write_directly_record_names() {
        let root = root();
        let folder = root.join("Projects");
        fs::create_dir(&folder).unwrap();
        fs::write(folder.join("report.txt"), b"work").unwrap();
        let record = Record {
            version: OWN_RECORD,
            source: "source".into(),
            destination: folder.clone(),
            staged: folder.clone(),
            staged_id: file_identity(&folder).unwrap(),
            backup: None,
            committed: false,
            moved: None,
            direct_len: None,
            look: None,
            recycled: false,
            resume: None,
            hidden_digest: None,
            generation: None,
        };
        let mut name = crate::staging::staging_path_for(&folder, "ownership")
            .unwrap()
            .into_os_string();
        name.push(".state");
        plant_record(Path::new(&name), &record);

        recover_directory(&root).unwrap();

        assert_eq!(fs::read(folder.join("report.txt")).unwrap(), b"work");
        fs::remove_dir_all(root).unwrap();
    }

    /// A record whose staged path has no file name is nobody's record. It is
    /// skipped; it must not stop the transfer that found it.
    #[test]
    fn recovery_skips_a_record_whose_staged_path_has_no_file_name() {
        for staged in ["", "..", "/"] {
            let root = root();
            let kept = root.join("kept.txt");
            fs::write(&kept, b"x").unwrap();
            let record = Record {
                version: OWN_RECORD,
                source: "source".into(),
                destination: PathBuf::from(staged),
                staged: PathBuf::from(staged),
                staged_id: file_identity(&kept).unwrap(),
                backup: None,
                committed: false,
                moved: None,
                direct_len: None,
                look: None,
                recycled: false,
                resume: None,
                hidden_digest: None,
                generation: None,
            };
            plant_record(
                &root.join(".x.0000000000000000.sumafile-partial.state"),
                &record,
            );

            recover_directory(&root).expect("a malformed record is skipped");

            assert!(kept.exists(), "staged path {staged:?}");
            fs::remove_dir_all(root).unwrap();
        }
    }

    /// A write that fails part-way leaves a fragment of a line. Every line
    /// after it used to be glued to the fragment, and one line that could not
    /// be read kept recovery away from every file the record names.
    #[test]
    fn recovery_acts_on_the_readable_lines_of_a_folder_record() {
        for damage in [&b"{\"version\":2,\"sou\n"[..], &b"not a line at all\n"[..]] {
            let root = root();
            let records = FolderRecords::new("pass");
            let (first, first_stage, _) = begin_in(&records, &root, "first", b"half");
            // What a failed write leaves, between two good lines. It goes
            // through the record's own handle, which writes where it stands.
            let Home::Folder { record: home, .. } = &first.home else {
                panic!("a line of the folder record");
            };
            {
                let _writing = home.writing.lock().unwrap();
                (&home.file).write_all(damage).unwrap();
            }
            let (second, second_stage, _) = begin_in(&records, &root, "second", b"half");
            drop(first);
            drop(second);
            drop(records);
            assert_eq!(record_count(&root), 1);
            // Read once the pass has let go of it: Windows refuses a read of a
            // locked record from any other handle.
            let text = fs::read(record_files(&root).unwrap().remove(0)).unwrap();
            assert_eq!(text.split(|byte| *byte == b'\n').count(), 4, "three lines");

            recover_directory(&root).unwrap();

            assert!(
                !first_stage.exists(),
                "the line before the damage was not read"
            );
            assert!(
                !second_stage.exists(),
                "the line after the damage was not read"
            );
            assert_eq!(record_count(&root), 0);
            fs::remove_dir_all(root).unwrap();
        }
    }

    /// The same when the damaged line is the last one.
    #[test]
    fn recovery_acts_on_a_folder_record_whose_last_line_is_damaged() {
        let root = root();
        let records = FolderRecords::new("pass");
        let (lease, stage, _) = begin_in(&records, &root, "file", b"half");
        let record = record_files(&root).unwrap().remove(0);
        drop(lease);
        drop(records);
        let mut file = OpenOptions::new().append(true).open(&record).unwrap();
        file.write_all(b"{\"version\":2,\"sou\n").unwrap();
        drop(file);

        recover_directory(&root).unwrap();

        assert!(!stage.exists());
        assert_eq!(record_count(&root), 0);
        fs::remove_dir_all(root).unwrap();
    }

    /// After a write that failed, the next line starts on a line of its own.
    #[test]
    fn a_line_written_after_a_failed_write_is_not_glued_to_the_fragment() {
        let root = root();
        let records = FolderRecords::new("pass");
        let (first, _, _) = begin_in(&records, &root, "first", b"half");
        let record = record_files(&root).unwrap().remove(0);
        // A write that stopped part-way: a fragment with no line end.
        let Home::Folder { record: home, .. } = &first.home else {
            panic!("a line of the folder record");
        };
        {
            let _writing = home.writing.lock().unwrap();
            (&home.file).write_all(b"{\"version\":2,\"sou").unwrap();
        }
        home.torn.store(true, Ordering::Relaxed);

        let (second, _, _) = begin_in(&records, &root, "second", b"half");
        // Read once the pass has let go of it: Windows refuses a read of a
        // locked record from any other handle.
        drop(first);
        drop(second);
        drop(records);

        let text = fs::read_to_string(&record).unwrap();
        let lines: Vec<&str> = text.lines().collect();
        assert_eq!(lines.len(), 3, "{text}");
        assert!(serde_json::from_str::<Record>(lines[0]).is_ok());
        assert!(serde_json::from_str::<Record>(lines[1]).is_err());
        assert!(serde_json::from_str::<Record>(lines[2]).is_ok());
        fs::remove_dir_all(root).unwrap();
    }

    /// A pass that stopped right after creating its folder record left an
    /// empty record that nothing ever removed.
    #[test]
    fn recovery_removes_an_old_record_that_names_nothing() {
        let root = root();
        let old = SystemTime::now() - Duration::from_secs(2 * 24 * 60 * 60);
        let empty = root.join(".sumafile-transfer.0123456789abcdef.0.sumafile-partial.state");
        let torn = root.join(".sumafile-transfer.0123456789abcdef.1.sumafile-partial.state");
        let own = root.join(".file.0123456789abcdef.sumafile-partial.state");
        fs::write(&empty, b"").unwrap();
        fs::write(&torn, b"{\"version\":2,\"sou").unwrap();
        fs::write(&own, b"").unwrap();
        for path in [&empty, &torn, &own] {
            let file = OpenOptions::new().write(true).open(path).unwrap();
            file.set_times(fs::FileTimes::new().set_modified(old))
                .unwrap();
        }

        recover_directory(&root).unwrap();

        assert_eq!(fs::read_dir(&root).unwrap().count(), 0);
        fs::remove_dir_all(root).unwrap();
    }

    /// A record that names nothing yet may be one a pass is creating at this
    /// moment: only an old one is removed.
    #[test]
    fn recovery_keeps_a_new_record_that_names_nothing() {
        let root = root();
        let empty = root.join(".sumafile-transfer.0123456789abcdef.0.sumafile-partial.state");
        fs::write(&empty, b"").unwrap();

        recover_directory(&root).unwrap();

        assert!(empty.exists());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_folder_record_is_not_version_one() {
        let root = root();
        let records = FolderRecords::new("pass");
        let (lease, _, _) = begin_in(&records, &root, "file", b"x");
        let record = record_files(&root).unwrap().remove(0);
        // Left as a stopped pass leaves it: the record stays, unlocked.
        drop(lease);
        drop(records);
        let text = fs::read_to_string(&record).unwrap();
        let last: serde_json::Value = serde_json::from_str(text.lines().last().unwrap()).unwrap();
        assert_eq!(last["version"], 2);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn recovery_ignores_a_folder_record_that_names_files_elsewhere() {
        let root = root();
        let other = root.join("other");
        fs::create_dir(&other).unwrap();
        let records = FolderRecords::new("pass");
        let (lease, stage, _) = begin_in(&records, &other, "file", b"half");
        let record = record_files(&other).unwrap().remove(0);
        drop(lease);
        drop(records);
        // The same record, found in a folder it does not describe.
        let planted = root.join(record.file_name().unwrap());
        fs::copy(&record, &planted).unwrap();
        fs::remove_file(&record).unwrap();

        recover_directory(&root).unwrap();

        assert_eq!(fs::read(&stage).unwrap(), b"half");
        assert!(planted.exists());
        fs::remove_dir_all(root).unwrap();
    }

    // FAT and exFAT give a file a new ID when it is renamed. Recovery told
    // the files of an interrupted Replace by their IDs alone, so on such a
    // volume it knew neither the original under its backup name nor the new
    // file under the final name: the original stayed hidden and the name
    // stayed empty. There a record also notes what the two files look like.

    /// For the rest of the test, every volume counts as one where a rename
    /// gives a file a new ID.
    struct IdsChange;

    impl IdsChange {
        fn pretend() -> Self {
            crate::staging::pretend_ids_change_on_rename(true);
            Self
        }
    }

    impl Drop for IdsChange {
        fn drop(&mut self) {
            crate::staging::pretend_ids_change_on_rename(false);
        }
    }

    /// Renames as FAT and exFAT do: the same bytes, length and time under
    /// the new name, and another ID.
    fn rename_to_a_new_id(from: &Path, to: &Path) {
        let modified = fs::metadata(from).unwrap().modified().unwrap();
        fs::copy(from, to).unwrap();
        fs::File::options()
            .write(true)
            .open(to)
            .unwrap()
            .set_modified(modified)
            .unwrap();
        fs::remove_file(from).unwrap();
    }

    fn set_modified_earlier(path: &Path, seconds: u64) {
        let file = fs::File::options().write(true).open(path).unwrap();
        let modified = file.metadata().unwrap().modified().unwrap();
        file.set_modified(modified - std::time::Duration::from_secs(seconds))
            .unwrap();
    }

    /// A Replace through a partial file, stopped as a crash would stop it:
    /// after the original was moved aside, and, with `placed`, after the new
    /// file took its name. Returns (root, destination, stage, backup).
    fn stopped_replace(placed: bool) -> (PathBuf, PathBuf, PathBuf, PathBuf) {
        let root = root();
        let destination = root.join("file");
        let stage = crate::staging::staging_path_for(&destination, "crash").unwrap();
        let backup = root.join(".file.original.sumafile-replace-backup");
        fs::write(&destination, b"the old file").unwrap();
        set_modified_earlier(&destination, 86_400);
        let mut lease = StagingLease::begin("source", &destination, &stage, false).unwrap();
        fs::write(&stage, b"new").unwrap();
        lease.backup_intent(&backup, &destination).unwrap();
        rename_to_a_new_id(&destination, &backup);
        if placed {
            rename_to_a_new_id(&stage, &destination);
        }
        drop(lease);
        (root, destination, stage, backup)
    }

    #[test]
    fn where_a_rename_changes_a_files_id_recovery_puts_back_a_replaced_file() {
        let _volume = IdsChange::pretend();
        let (root, destination, stage, backup) = stopped_replace(false);

        recover_directory(&root).unwrap();

        assert_eq!(fs::read(&destination).unwrap(), b"the old file");
        assert!(!backup.exists());
        assert!(!stage.exists());
        assert_eq!(record_count(&root), 0);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn where_a_rename_changes_a_files_id_recovery_removes_the_backup_of_a_finished_replace() {
        let _volume = IdsChange::pretend();
        let (root, destination, stage, backup) = stopped_replace(true);

        recover_directory(&root).unwrap();

        assert_eq!(fs::read(&destination).unwrap(), b"new");
        assert!(!backup.exists());
        assert!(!stage.exists());
        assert_eq!(record_count(&root), 0);
        fs::remove_dir_all(root).unwrap();
    }

    /// The backup name is the record's word alone. A file under it of another
    /// length, or of another time, is not the file that was moved aside, and
    /// is neither put back nor deleted.
    #[test]
    fn where_a_rename_changes_a_files_id_a_file_that_looks_different_is_not_the_backup() {
        let _volume = IdsChange::pretend();
        for change in ["length", "time"] {
            let (root, destination, _, backup) = stopped_replace(false);
            if change == "length" {
                // Another file with the time of the original: only its
                // length says so.
                let modified = fs::metadata(&backup).unwrap().modified().unwrap();
                fs::write(&backup, b"something else").unwrap();
                fs::File::options()
                    .write(true)
                    .open(&backup)
                    .unwrap()
                    .set_modified(modified)
                    .unwrap();
            } else {
                set_modified_earlier(&backup, 3_600);
            }
            let before = fs::read(&backup).unwrap();

            recover_directory(&root).unwrap();

            assert!(!destination.exists(), "{change}");
            assert_eq!(fs::read(&backup).unwrap(), before, "{change}");
            assert_eq!(record_count(&root), 1, "{change}");
            fs::remove_dir_all(root).unwrap();
        }
    }

    /// The backup is the original, and it goes only when the new file is in
    /// its place. A file under the final name of another length, or one that
    /// is there while the partial file still is, was not put there by the
    /// Replace: the original is kept.
    #[test]
    fn where_a_rename_changes_a_files_id_another_file_under_the_final_name_keeps_the_backup() {
        let _volume = IdsChange::pretend();
        for case in ["another length", "the partial file is still there"] {
            let (root, destination, stage, backup) = stopped_replace(false);
            if case == "another length" {
                // Written before the partial file goes: a new file can be
                // given the ID of one just deleted, and would then be the
                // partial file by its ID.
                fs::write(&destination, b"somebody else's file").unwrap();
                fs::remove_file(&stage).unwrap();
            } else {
                fs::write(&destination, b"new").unwrap();
            }

            recover_directory(&root).unwrap();

            assert_eq!(fs::read(&backup).unwrap(), b"the old file", "{case}");
            assert_eq!(record_count(&root), 1, "{case}");
            fs::remove_dir_all(root).unwrap();
        }
    }

    /// On FAT and exFAT a file's ID is the place of its entry in the folder,
    /// and a new file can get the place a deleted one had. So where a record
    /// notes what its files look like, the ID is no evidence for the file
    /// under the final name: a stranger's file there with the partial file's
    /// old ID must not cost the original.
    #[test]
    fn where_a_rename_changes_a_files_id_the_id_alone_does_not_make_a_file_the_new_one() {
        let _volume = IdsChange::pretend();
        let (root, destination, stage, backup) = stopped_replace(false);
        // Another file, of another length, with the very ID the partial file
        // had: here by giving the partial file other contents and renaming it.
        fs::write(&stage, b"somebody else's file").unwrap();
        fs::rename(&stage, &destination).unwrap();

        recover_directory(&root).unwrap();

        assert_eq!(fs::read(&backup).unwrap(), b"the old file");
        assert_eq!(fs::read(&destination).unwrap(), b"somebody else's file");
        assert_eq!(record_count(&root), 1);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn where_a_rename_changes_a_files_id_a_stopped_swap_is_recovered() {
        let _volume = IdsChange::pretend();
        for renames in [1, 2] {
            let (root, source, destination, backup) = stopped_swap_by(renames, rename_to_a_new_id);
            let folder = destination.parent().unwrap();

            recover_directory(folder).unwrap();

            if renames == 1 {
                assert_eq!(fs::read(&destination).unwrap(), b"old");
                assert_eq!(fs::read(&source).unwrap(), b"new");
            } else {
                assert_eq!(fs::read(&destination).unwrap(), b"new");
                assert!(!source.exists());
            }
            assert!(!backup.exists(), "{renames}");
            assert_eq!(fs::read_dir(folder).unwrap().count(), 1, "{renames}");
            fs::remove_dir_all(root).unwrap();
        }
    }

    /// After both renames of a swap the source's name is free. While a file
    /// is still under it, the file under the final name is not the source.
    #[test]
    fn where_a_rename_changes_a_files_id_a_swap_whose_source_is_still_there_keeps_the_backup() {
        let _volume = IdsChange::pretend();
        let (root, source, destination, backup) = stopped_swap_by(1, rename_to_a_new_id);
        fs::write(&destination, b"new").unwrap();
        let folder = destination.parent().unwrap();

        recover_directory(folder).unwrap();

        assert_eq!(fs::read(&backup).unwrap(), b"old");
        assert_eq!(fs::read(&source).unwrap(), b"new");
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn where_a_rename_changes_a_files_id_recovery_finishes_a_replacing_move() {
        let _volume = IdsChange::pretend();
        let root = root();
        let records = FolderRecords::new("pass");
        let destination = root.join("file");
        fs::write(&destination, b"old").unwrap();
        let (mut lease, stage, _) =
            begin_moved(&records, &root, &root.join("gone-source"), 3, b"new");
        let backup = root.join(".file.original.sumafile-replace-backup");
        lease.backup_intent(&backup, &destination).unwrap();
        rename_to_a_new_id(&destination, &backup);
        drop(lease);
        drop(records);

        recover_directory(&root).unwrap();

        assert_eq!(fs::read(&destination).unwrap(), b"new");
        assert!(!backup.exists());
        assert!(!stage.exists());
        assert_eq!(record_count(&root), 0);
        fs::remove_dir_all(root).unwrap();
    }

    /// Where a file keeps its ID, the ID is all a record goes by, as before:
    /// it notes nothing more, and a file that only looks like the original
    /// is not taken for it.
    #[test]
    fn where_a_file_keeps_its_id_a_record_goes_by_the_id_alone() {
        let root = root();
        if crate::staging::ids_change_on_rename(&root) {
            // The FAT and exFAT disks of CI: the tests above are for them.
            fs::remove_dir_all(root).unwrap();
            return;
        }
        let destination = root.join("file");
        let stage = crate::staging::staging_path_for(&destination, "crash").unwrap();
        let backup = root.join(".file.original.sumafile-replace-backup");
        fs::write(&destination, b"old").unwrap();
        let mut lease = StagingLease::begin("source", &destination, &stage, false).unwrap();
        fs::write(&stage, b"new").unwrap();
        lease.backup_intent(&backup, &destination).unwrap();
        rename_to_a_new_id(&destination, &backup);
        // The lease locks its record, and on Windows a locked file cannot be
        // read by anyone else. A lease that ends unsettled leaves the record.
        drop(lease);
        let record = fs::read_to_string(record_path(&stage).unwrap()).unwrap();
        assert!(!record.contains("backup_size"), "{record}");
        assert!(!record.contains("placed_size"), "{record}");

        recover_directory(&root).unwrap();

        assert!(!destination.exists());
        assert_eq!(fs::read(&backup).unwrap(), b"old");
        fs::remove_dir_all(root).unwrap();
    }

    /// The times of a FAT volume are whole pairs of seconds, and one read
    /// while a file is open can be finer than the one read back later.
    #[test]
    fn a_files_look_allows_for_the_two_seconds_of_a_fat_volume() {
        let _volume = IdsChange::pretend();
        // Ten seconds, not three: on a FAT disk three would be rounded to
        // two or to four.
        for (seconds, the_backup) in [(2, true), (10, false)] {
            let (root, destination, _, backup) = stopped_replace(false);
            set_modified_earlier(&backup, seconds);

            recover_directory(&root).unwrap();

            assert_eq!(destination.exists(), the_backup, "{seconds}");
            fs::remove_dir_all(root).unwrap();
        }
    }
}

/// Many folders nobody thought of, each made from its case's number
/// ([`crate::fuzz`]): recovery reads records that a crash, a power loss or
/// a failing drive may have left in any state, and it deletes and renames.
#[cfg(test)]
mod properties {
    use super::*;
    use crate::fuzz;

    /// Names a user's own files may have, among them names that look like
    /// SumaFile's without being them.
    const USERS: [&str; 8] = [
        "photo.jpg",
        "notes.txt",
        ".hidden",
        "report.sumafile",
        "old.state",
        "film.bin",
        ".y.0123456789abcdef.sumafile-partial.txt",
        "sumafile-partial",
    ];

    fn record(staged: &Path, destination: &Path, staged_id: FileIdentity, version: u32) -> Record {
        Record {
            version,
            source: r"C:\somewhere\else".to_string(),
            destination: destination.to_path_buf(),
            staged: staged.to_path_buf(),
            staged_id,
            backup: None,
            committed: false,
            moved: None,
            direct_len: None,
            look: None,
            recycled: false,
            resume: None,
            hidden_digest: None,
            generation: None,
        }
    }

    fn line(record: &Record) -> Vec<u8> {
        let mut line = serde_json::to_vec(record).unwrap();
        line.push(b'\n');
        line
    }

    /// Whatever the records in a folder say, and however they were
    /// damaged, recovery removes and changes no file whose identity no
    /// record carries. A user's files are such files, also when a record
    /// names one of them as its own under another file's identity, and so
    /// is a partial file that no record names. Recovery does not panic.
    #[test]
    fn recovery_touches_nothing_a_record_does_not_carry_the_identity_of() {
        let root = crate::test_folder().join(format!(
            "sumafile_journal_properties_{}_{}",
            std::process::id(),
            crate::ids::generate_transfer_operation_id()
        ));
        // The partial files that a record carried the identity of and that
        // recovery removed: were there none, the records would be ignored
        // altogether, and the test would say nothing.
        let mut cleaned_up = 0;
        fuzz::cases(250, |number, random| {
            let folder = root.join(number.to_string());
            fs::create_dir_all(&folder).unwrap();

            // The user's files.
            let mut users: Vec<(PathBuf, Vec<u8>)> = Vec::new();
            for name in USERS {
                if random.chance(2) {
                    let length = 1 + random.below(64);
                    let bytes = random.bytes(length);
                    fs::write(folder.join(name), &bytes).unwrap();
                    users.push((folder.join(name), bytes));
                }
            }
            if users.is_empty() {
                fs::write(folder.join("photo.jpg"), b"a photo").unwrap();
                users.push((folder.join("photo.jpg"), b"a photo".to_vec()));
            }
            // A file to borrow a wrong identity from, which is nobody's.
            let other = folder.join("another file");
            fs::write(&other, b"another").unwrap();
            let Ok(wrong) = crate::staging::file_identity(&other) else {
                return;
            };

            // Partial files: some with an honest record, some with a record
            // under a wrong identity, some with none.
            let mut honest: Vec<PathBuf> = Vec::new();
            let mut left_alone: Vec<PathBuf> = Vec::new();
            let mut texts: Vec<(PathBuf, Vec<u8>)> = Vec::new();
            let mut folder_lines: Vec<u8> = Vec::new();
            for index in 0..random.below(4) {
                let base = format!("copied {index}.bin");
                let partial =
                    folder.join(format!(".{base}.{:016x}.sumafile-partial", random.next()));
                let length = 1 + random.below(64);
                fs::write(&partial, random.bytes(length)).unwrap();
                let identity = crate::staging::file_identity(&partial).unwrap();
                let version = if random.chance(2) {
                    OWN_RECORD
                } else {
                    FOLDER_RECORD
                };
                let (carried, owned) = match random.below(3) {
                    0 => (identity, true),
                    1 => (wrong, false),
                    _ => {
                        left_alone.push(partial);
                        continue;
                    }
                };
                let text = line(&record(&partial, &folder.join(&base), carried, version));
                if version == FOLDER_RECORD {
                    folder_lines.extend(text);
                } else {
                    texts.push((record_path(&partial).unwrap(), text));
                }
                if owned {
                    honest.push(partial);
                } else {
                    left_alone.push(partial);
                }
            }
            // Records that name a user's file as their own, under an
            // identity that is not that file's.
            for (user, _) in &users {
                match random.below(4) {
                    // As a file that was written under its final name.
                    0 => {
                        if let Some(path) = record_path(user) {
                            texts.push((path, line(&record(user, user, wrong, OWN_RECORD))));
                        }
                    }
                    // As the file a Replace moved aside.
                    1 => {
                        let partial =
                            folder.join(format!(".{:016x}.sumafile-partial", random.next()));
                        let mut lying =
                            record(&partial, &folder.join("replaced"), wrong, OWN_RECORD);
                        lying.backup = Some((user.clone(), wrong));
                        texts.push((record_path(&partial).unwrap(), line(&lying)));
                    }
                    // As a line of the folder's record.
                    2 => folder_lines.extend(line(&record(
                        user,
                        &folder.join("x"),
                        wrong,
                        FOLDER_RECORD,
                    ))),
                    _ => {}
                }
            }
            if !folder_lines.is_empty() {
                texts.push((folder_record_path(&folder, "a pass", 1), folder_lines));
            }
            // Bytes that were never a record's, under a record's name.
            if random.chance(3) {
                let length = random.below(200);
                let garbage = random.bytes(length);
                texts.push((
                    folder.join(format!(".x.{:016x}.sumafile-partial.state", random.next())),
                    garbage,
                ));
            }
            // And any of them damaged.
            for (path, text) in &texts {
                let text = if random.chance(2) {
                    fuzz::mutate(random, text)
                } else {
                    text.clone()
                };
                fs::write(path, text).unwrap();
            }

            let _ = recover_directory(&folder);

            for (user, bytes) in &users {
                assert_eq!(
                    fs::read(user).ok().as_ref(),
                    Some(bytes),
                    "recovery changed or removed the user's file {}",
                    user.display()
                );
            }
            for partial in &left_alone {
                assert!(
                    partial.is_file(),
                    "recovery removed {}, whose identity no record carried",
                    partial.display()
                );
            }
            cleaned_up += honest.iter().filter(|partial| !partial.exists()).count();
            let _ = fs::remove_dir_all(&folder);
        });
        assert!(
            cleaned_up >= 20,
            "recovery removed {cleaned_up} of the partial files a record carried the identity of"
        );
        let _ = fs::remove_dir_all(root);
    }
}
