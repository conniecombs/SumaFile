//! The record of a file that can be continued ([`crate::resume`]): keeping
//! a file that stopped, taking it over, and deleting it on request.

use super::*;
use crate::resume::{Checkpoint, Header, Kept};

/// A kept file that a pass took over.
pub struct TakenOver {
    /// The lease of the kept file, which the pass holds from here on.
    pub lease: StagingLease,
    /// Whether the partial file is still the file the record names, by its
    /// identity on the volume. One that is not is the pass's by its name
    /// alone, and is continued only after its bytes were compared.
    pub proven: bool,
}

/// A file that was kept to be continued.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct KeptFile {
    pub source: String,
    pub destination: PathBuf,
    pub staged: PathBuf,
    /// How many of its bytes are on the drive.
    pub bytes: u64,
    /// The ID of the pass that made the file and named it.
    pub pass: String,
    pub generation: u64,
}

pub(super) fn new_generation() -> u64 {
    // Process IDs and the clock distinguish separate file services, the
    // process-wide sequence distinguishes leases taken within one tick.
    let now = SystemTime::now()
        .duration_since(SystemTime::UNIX_EPOCH)
        .unwrap_or_default();
    crate::staging::fnv1a_64(&[
        &now.as_nanos().to_le_bytes(),
        &std::process::id().to_le_bytes(),
        crate::ids::generate_transfer_operation_id().as_bytes(),
    ])
    .max(1)
}

pub(super) fn record_id(path: &Path) -> String {
    blake3::hash(path.file_name().unwrap_or_default().as_encoded_bytes())
        .to_hex()
        .to_string()
}

impl KeptFile {
    /// Opaque lookup key. A client never supplies a staging path.
    pub fn record_id(&self) -> String {
        record_path(&self.staged)
            .as_deref()
            .map(record_id)
            .unwrap_or_default()
    }

    pub fn discard(&self) -> Result<Discard, String> {
        discard_checkpoint(&self.destination, &self.record_id(), self.generation)
    }

    /// What the record of a kept file and its checkpoints say of it.
    pub(super) fn of(record: Record, checkpoints: &Kept) -> Self {
        Self {
            pass: record.resume.map(|header| header.pass).unwrap_or_default(),
            source: record.source,
            destination: record.destination,
            staged: record.staged,
            generation: record.generation.unwrap_or_default(),
            bytes: checkpoints.at,
        }
    }
}

/// The state of a file's own record and what its checkpoints add up to, from
/// the record's complete lines. The state is the last line that is one.
pub(super) fn state_of(lines: &[u8]) -> Option<(Record, Kept)> {
    let lines = || lines.split(|byte| *byte == b'\n');
    let record = lines()
        .rev()
        .find_map(|line| serde_json::from_slice::<Record>(line).ok())?;
    Some((record, crate::resume::fold(lines())))
}

/// Whether recovery leaves the file alone: it has a checkpoint, is there,
/// and its time is not up.
pub(super) fn is_kept(record: &Record, checkpoints: &Kept, now: SystemTime) -> bool {
    checkpoints.at > 0
        && !checkpoints.expired(now)
        && path_exists_no_follow(&record.staged)
        && !original_is_aside(record)
}

/// Whether a Replace has moved the file that had the name aside and it is
/// still under its backup name. That is an interrupted Replace, whatever
/// checkpoints the new file has: the original is put back by whoever comes
/// to the folder next, and the new file is not kept in the meantime with
/// the original hidden. A backup the record names but that was never made
/// (the original could not be moved: another program has it open) is the
/// ordinary case of a kept file.
pub(super) fn original_is_aside(record: &Record) -> bool {
    record
        .backup
        .as_ref()
        .is_some_and(|(backup, _)| !matches!(name_present(backup), Ok(false)))
}

/// Whether the partial file's name is the one the record's pass made for
/// the destination. The name is SumaFile's own: when the file's identity on
/// the volume has changed (a share that reconnected, a sync client that put
/// a copy in its place), this is what says that a copy's partial file is
/// still that transfer's. Whether a move's file may be the only copy is
/// another question, which [`is_only_copy`] answers before anything is
/// deleted.
pub(super) fn is_named_by_its_pass(record: &Record) -> bool {
    let Some(header) = &record.resume else {
        return false;
    };
    record.version == RESUME_RECORD
        && crate::staging::staging_path_for(&record.destination, &header.pass)
            .is_ok_and(|made| made == record.staged)
}

/// The records in the destination's folder that may be of a kept file for
/// it, each locked: nobody holds them.
/// Whether the record file `record` may be that of a destination named
/// `name`. A partial file is named `.<name>.<hash>…`, and
/// `.<start of name>~.…` when the name was cut to fit.
///
/// `ignore_case`: on Windows two spellings of a name are one name, and the
/// destination is compared that way further on; compared exactly here, the
/// kept file of "Video.MKV" was not found for "video.mkv".
pub(super) fn may_be_record_of(record: &str, name: &str, ignore_case: bool) -> bool {
    let prefix = format!(".{name}.");
    let starts = if ignore_case {
        record.to_lowercase().starts_with(&prefix.to_lowercase())
    } else {
        record.starts_with(&prefix)
    };
    starts || record.contains('~')
}

fn records_for(destination: &Path) -> Vec<(PathBuf, File, Record, Kept)> {
    let (Some(directory), Some(name)) = (destination.parent(), destination.file_name()) else {
        return Vec::new();
    };
    let Ok(records) = record_files(directory) else {
        return Vec::new();
    };
    let name = name.to_string_lossy();
    let mut found = Vec::new();
    for path in records {
        let may_be = path.file_name().is_some_and(|record| {
            may_be_record_of(&record.to_string_lossy(), &name, cfg!(windows))
        });
        if !may_be {
            continue;
        }
        let Ok(mut file) = open_locked(&path, false) else {
            continue;
        };
        let mut bytes = Vec::new();
        if (&mut file)
            .take(RECORD_LIMIT)
            .read_to_end(&mut bytes)
            .is_err()
        {
            continue;
        }
        let Some(end) = bytes.iter().rposition(|byte| *byte == b'\n') else {
            continue;
        };
        let Some((record, checkpoints)) = state_of(&bytes[..end]) else {
            continue;
        };
        if record.version == RESUME_RECORD
            && record.resume.is_some()
            && same_path(&record.destination, destination)
            && record.staged != record.destination
            && within(&record, directory)
            && record_path(&record.staged).is_some_and(|own| same_path(&own, &path))
        {
            found.push((path, file, record, checkpoints));
        }
    }
    found
}

/// Deletes a kept file nobody holds, with its record. `Err` when the file
/// may be the only copy, or is no longer the pass's: it stays.
fn delete(path: &Path, mut file: File, record: &Record) -> Result<(), String> {
    let _source = moved_source_guard(record).map_err(|()| {
        format!(
            "The original moved file could not be confirmed. Its copy is kept at {}",
            record.staged.display()
        )
    })?;
    // The checkpoints are taken back first. A delete that is refused (the
    // file is open in another program) then leaves what any file left
    // behind is, removed at the next visit to the folder, and not a file
    // that goes on being kept and offered after it was to be deleted.
    if let Err(error) = append_line(&mut file, path, crate::resume::cut_line(0).as_bytes()) {
        log::warn!(
            "The checkpoints of a file that is deleted could not be taken back [{}]: {error}",
            path.display()
        );
    }
    clean_up(record, &mut Report::default())?;
    // Closed first: Windows deletes no file that is open like this.
    drop(file);
    crate::ops::record(crate::ops::Op::Delete, path);
    crate::ops::crash_point(crate::ops::Op::Delete, path);
    fs::remove_file(path)
        .map_err(|e| format!("Remove transfer ownership record [{}]: {e}", path.display()))
}

impl StagingLease {
    /// Begins a file that can be continued: its partial file, and a record
    /// of its own that gains a line for every checkpoint. `moved` as in
    /// [`Self::begin_for_move`].
    pub fn begin_resumable(
        source: &str,
        destination: &Path,
        staged: &Path,
        moved: Option<u64>,
        header: Header,
    ) -> Result<Self, String> {
        Self::begin_resumable_with_sharing(source, destination, staged, moved, header, false)
    }

    /// A newly created move can exclude writers for the life of its handle.
    pub fn begin_resumable_with_sharing(
        source: &str,
        destination: &Path,
        staged: &Path,
        moved: Option<u64>,
        header: Header,
        deny_writers: bool,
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
            Some(header),
            deny_writers,
        )
    }

    /// Takes over the file that was kept for `destination`, when it is of
    /// this source as it is now: the same path, length and modification
    /// time. A kept file that does not fit is deleted, since the copy that
    /// is about to be made takes its place; one a running pass holds is
    /// left alone.
    ///
    /// The lease that comes back holds the record. Its partial file is not
    /// open: the caller opens it, cuts it to [`Self::kept`]'s last
    /// checkpoint and goes on from there.
    pub fn take_over(
        source: &str,
        destination: &Path,
        wanted: &Header,
        moved: Option<u64>,
        now: SystemTime,
    ) -> Option<TakenOver> {
        // A kept file is taken over whatever its age: `now` is for the
        // callers that list and clean up, and for a test's clock.
        let _ = now;
        let mut taken = None;
        for (path, file, mut record, checkpoints) in records_for(destination) {
            let header = record.resume.clone()?;
            let is_the_file = match crate::staging::recorded_identity_matches(
                &record.staged,
                &record.staged_id,
            ) {
                Ok(matches) => matches,
                Err(error) => {
                    log::warn!("Skipping an unavailable checkpoint: {error}");
                    continue;
                }
            };
            if !is_the_file && !is_named_by_its_pass(&record) {
                // Somebody's file under a name this record cannot prove.
                log::warn!(
                    "A kept file is no longer the recorded one and was left alone [{}]",
                    record.staged.display()
                );
                continue;
            }
            let stage_len = fs::symlink_metadata(&record.staged)
                .ok()
                .filter(|meta| meta.is_file())
                .map(|meta| meta.len());
            let fits = taken.is_none()
                && checkpoints.at > 0
                && stage_len.is_some_and(|length| length >= checkpoints.at)
                && same_path(Path::new(&record.source), Path::new(source))
                && header.source_len == wanted.source_len
                && header.source_modified == wanted.source_modified
                && header
                    .source_id
                    .is_none_or(|id| Some(id) == wanted.source_id)
                && header
                    .source_change
                    .is_none_or(|stamp| Some(stamp) == wanted.source_change)
                && !original_is_aside(&record);
            if !fits {
                if let Err(error) = delete(&path, file, &record) {
                    log::warn!("{error}");
                }
                continue;
            }
            // Taking ownership permits truncating the stage. A complete
            // interrupted move needs the same protection as explicit cleanup,
            // even on a volume with no trustworthy version information.
            if record
                .moved
                .is_some_and(|length| stage_len.is_some_and(|size| size >= length))
                && is_only_copy(&record)
            {
                continue;
            }
            let mut file = file;
            // The old row loses cleanup rights before this pass writes
            // anything, even when it reuses the same staged file and mode.
            record.moved = moved;
            // A new attempt must supply fresh proof after its last write.
            record.hidden_digest = None;
            record.generation = Some(new_generation());
            if persist_own(&mut file, &path, &record).is_err() {
                continue;
            }
            taken = Some(TakenOver {
                lease: StagingLease {
                    record,
                    staged_file: None,
                    home: Home::Own { path, file },
                    settled: false,
                    list: None,
                    kept: Some(checkpoints),
                },
                proven: is_the_file,
            });
        }
        taken
    }

    /// Notes that the first `at` bytes of the partial file are on the drive.
    /// The caller has flushed the file; the line is flushed here. `hash` is
    /// the fingerprint of the bytes since the checkpoint before, `ranges`
    /// the streams of a file written in several.
    pub fn checkpoint(
        &mut self,
        at: u64,
        hash: Option<[u8; 32]>,
        ranges: &[[u64; 3]],
    ) -> Result<(), String> {
        let line = serde_json::to_vec(&Checkpoint {
            at,
            time: crate::resume::seconds(SystemTime::now()),
            hash: hash.as_ref().map(crate::resume::to_hex),
            ranges: ranges.to_vec(),
        })
        .map_err(|e| e.to_string())?;
        self.note(&line)
    }

    /// Takes back every checkpoint after `at`: the bytes after it are
    /// written again.
    pub fn cut_to(&mut self, at: u64) -> Result<(), String> {
        self.note(crate::resume::cut_line(at).as_bytes())
    }

    fn note(&mut self, line: &[u8]) -> Result<(), String> {
        self.record.check_review()?;
        let (Home::Own { path, file }, Some(kept)) = (&mut self.home, &mut self.kept) else {
            return Err("This file keeps no checkpoints".into());
        };
        append_line(file, path, line)?;
        kept.apply(line);
        Ok(())
    }

    /// What the record's checkpoints say is on the drive; `None` for a file
    /// that cannot be continued.
    pub fn kept(&self) -> Option<&Kept> {
        self.kept.as_ref()
    }

    /// The partial file's path: for a file that was taken over, the name an
    /// earlier pass gave it.
    pub fn staged(&self) -> &Path {
        &self.record.staged
    }

    /// Ends the lease of a file that stopped and leaves the file with its
    /// record, to be continued. Answers what was kept, as the record names
    /// it; with 0 bytes when it has no checkpoint, and then recovery removes
    /// it.
    pub fn keep(self) -> KeptFile {
        // Dropped unsettled: the record stays, and the list of the folders
        // the transfer writes into stays with it for the next start.
        KeptFile::of(self.record.clone(), &self.kept.clone().unwrap_or_default())
    }

    /// Ends the lease of a file that is not to be kept and deletes it, as
    /// [`Self::abort`] does. The checkpoints are taken back first: when the
    /// delete is refused (the file is open in another program), what stays
    /// is a file left behind, removed at the next visit to its folder, and
    /// not a kept file that is offered again and stays for seven days.
    pub fn discard(mut self) -> Result<(), String> {
        self.record.check_review()?;
        if self.kept.as_ref().is_some_and(|kept| kept.at > 0) {
            if let Err(error) = self.cut_to(0) {
                log::warn!(
                    "The checkpoints of a file that is deleted could not be taken back [{}]: {error}",
                    self.record.staged.display()
                );
            }
        }
        self.abort()
    }

    /// Records the partial file's identity as it is now. For a file that
    /// was taken over by its name alone, once its bytes were compared: from
    /// here on it is the recorded file again.
    pub fn adopt_identity(&mut self) -> Result<(), String> {
        self.record.check_review()?;
        let staged_id = file_identity(&self.record.staged)?;
        if staged_id == self.record.staged_id {
            return Ok(());
        }
        let previous = std::mem::replace(&mut self.record.staged_id, staged_id);
        if let Err(error) = self.persist() {
            self.record.staged_id = previous;
            return Err(error);
        }
        Ok(())
    }
}

/// The files in `directory` that were kept to be continued and that nobody
/// holds.
pub fn kept_files(directory: &Path, now: SystemTime) -> Vec<KeptFile> {
    let Ok(records) = record_files(directory) else {
        return Vec::new();
    };
    let mut kept = Vec::new();
    for path in records {
        let Ok(mut file) = open_locked(&path, false) else {
            continue;
        };
        let mut bytes = Vec::new();
        if (&mut file)
            .take(RECORD_LIMIT)
            .read_to_end(&mut bytes)
            .is_err()
        {
            continue;
        }
        let Some(end) = bytes.iter().rposition(|byte| *byte == b'\n') else {
            continue;
        };
        let Some((record, checkpoints)) = state_of(&bytes[..end]) else {
            continue;
        };
        if record.version == RESUME_RECORD
            && within(&record, directory)
            && record_path(&record.staged).is_some_and(|own| same_path(&own, &path))
            && !is_only_copy(&record)
            && is_kept(&record, &checkpoints, now)
        {
            kept.push(KeptFile::of(record, &checkpoints));
        }
    }
    kept
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Discard {
    Removed(u64),
    Stale,
    Busy,
}

/// Match the receipt under the same lock used by takeover. A stale client
/// cannot remove a later pass, including one that kept the same stage name.
pub fn discard_checkpoint(
    destination: &Path,
    id: &str,
    generation: u64,
) -> Result<Discard, String> {
    let Some(directory) = destination.parent() else {
        return Ok(Discard::Stale);
    };
    if id.is_empty() {
        return Ok(Discard::Stale);
    }
    let paths = match record_files(directory) {
        Ok(paths) => paths,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(Discard::Stale),
        Err(e) => return Err(e.to_string()),
    };
    let Some(path) = paths.into_iter().find(|path| record_id(path) == id) else {
        return Ok(Discard::Stale);
    };
    crate::ops::record(crate::ops::Op::Open, &path);
    let mut file = match OpenOptions::new().read(true).write(true).open(&path) {
        Ok(file) => file,
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => return Ok(Discard::Stale),
        Err(e) => return Err(e.to_string()),
    };
    crate::ops::record(crate::ops::Op::Lock, &path);
    match file.try_lock() {
        Ok(()) => {}
        Err(fs::TryLockError::WouldBlock) => return Ok(Discard::Busy),
        Err(fs::TryLockError::Error(e)) => return Err(e.to_string()),
    }
    let mut bytes = Vec::new();
    (&mut file)
        .take(RECORD_LIMIT)
        .read_to_end(&mut bytes)
        .map_err(|e| e.to_string())?;
    let Some((record, checkpoints)) = bytes
        .iter()
        .rposition(|byte| *byte == b'\n')
        .and_then(|end| state_of(&bytes[..end]))
    else {
        return Err("Unreadable checkpoint record".into());
    };
    if record.version != RESUME_RECORD
        || record.resume.is_none()
        || record.generation.unwrap_or_default() != generation
        || !same_path(&record.destination, destination)
        || record.staged == record.destination
        || !within(&record, directory)
        || !record_path(&record.staged)
            .is_some_and(|own| same_path(&own, &path) && record_id(&own) == id)
        || checkpoints.at == 0
        || !path_exists_no_follow(&record.staged)
    {
        return Ok(Discard::Stale);
    }
    delete(&path, file, &record)?;
    Ok(Discard::Removed(checkpoints.at))
}
