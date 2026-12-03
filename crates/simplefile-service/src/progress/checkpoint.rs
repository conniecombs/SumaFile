//! The checkpoints of a file that can be continued
//! (`sumafile_transfer::resume`): when one is due, the flush that comes
//! before it, and the line that says so.

use crate::transfer_journal::StagingLease;
use crate::transfer_reliability::Failure;
use crate::transfer_staging::ContentHasher;
use std::fs;
use std::path::Path;
use std::time::{Duration, Instant};
use sumafile_transfer::ops::{crash_point, record as count, Op};

/// Notes how far a file has got, for one try of the file.
///
/// A checkpoint says that so many bytes of the partial file are on the
/// drive, so the file is flushed before each. A line that cannot be written
/// costs the file its further checkpoints and nothing else: it is copied as
/// a file without them.
pub(crate) struct Checkpointer<'a> {
    lease: &'a mut StagingLease,
    dst: &'a Path,
    /// The partial file, through a handle of its own, to flush it.
    file: Option<fs::File>,
    /// The partial file's length at the last checkpoint.
    at: u64,
    /// How many bytes the partial file holds now.
    written: u64,
    /// The length of the whole file.
    whole: u64,
    taken: Instant,
    /// A checkpoint is due after this long
    after: Duration,
    /// and this many bytes.
    bytes: u64,
    off: bool,
    /// With "Verify copies with a checksum": the fingerprint of the bytes
    /// written since the last checkpoint, as they were read from the source.
    hasher: Option<ContentHasher>,
    /// Whether `hasher` has seen every byte since the last checkpoint. A try
    /// that goes on after the checkpoint has not, and the block it ends
    /// gets no fingerprint.
    whole_block: bool,
}

impl<'a> Checkpointer<'a> {
    /// For the file `lease` is of, which keeps checkpoints.
    pub(crate) fn new(
        lease: &'a mut StagingLease,
        dst: &'a Path,
        whole: u64,
        every: (Duration, u64),
        fingerprints: bool,
    ) -> Self {
        let at = lease.kept().map_or(0, |kept| kept.at);
        Self {
            hasher: fingerprints.then(ContentHasher::new),
            whole_block: true,
            lease,
            dst,
            file: None,
            at,
            written: at,
            whole,
            taken: Instant::now(),
            after: every.0,
            bytes: every.1.max(1),
            off: false,
        }
    }

    /// The try writes to `file` from byte `from` on. A try that begins
    /// before the last checkpoint writes those bytes again, and the
    /// checkpoints after `from` are taken back.
    pub(crate) fn writes_to(&mut self, file: &fs::File, from: u64) {
        self.file = file.try_clone().ok();
        self.off |= self.file.is_none();
        if from < self.at {
            if let Err(error) = self.lease.cut_to(from) {
                self.give_no_more(&error);
            }
            self.at = self.lease.kept().map_or(0, |kept| kept.at.min(from));
        }
        self.written = from;
        if let Some(hasher) = &mut self.hasher {
            *hasher = ContentHasher::new();
        }
        self.whole_block = from == self.at;
    }

    /// The blocks the record's checkpoints name, each with its fingerprint
    /// when it has one.
    pub(crate) fn blocks(&self) -> Vec<sumafile_transfer::resume::Block> {
        self.lease
            .kept()
            .map(|kept| kept.blocks.clone())
            .unwrap_or_default()
    }

    /// The bytes the file is continued from were compared and are the
    /// source's: the partial file is the recorded one from here on, also
    /// when a share had given it another identity.
    pub(crate) fn proven(&mut self) {
        if let Err(error) = self.lease.adopt_identity() {
            log::warn!(
                "The identity of a partial file could not be noted [{}]: {error}",
                self.dst.display()
            );
        }
    }

    /// `bytes` were written, and the file holds `upto` bytes now. Takes a
    /// checkpoint when one is due. `Err` is a flush of the file that failed.
    pub(crate) fn wrote(&mut self, bytes: &[u8], upto: u64) -> Result<(), Failure> {
        self.written = upto;
        if let Some(hasher) = &mut self.hasher {
            hasher.update(bytes);
        }
        // The end of the file has its own flush, and its checkpoint with it.
        if self.off
            || upto >= self.whole
            || upto.saturating_sub(self.at) < self.bytes
            || self.taken.elapsed() < self.after
        {
            return Ok(());
        }
        self.flush()?;
        self.note(upto);
        Ok(())
    }

    /// The file's last byte is written, and `flushed` says whether the file
    /// was flushed since: then that is the checkpoint.
    pub(crate) fn complete(&mut self, upto: u64, flushed: bool) {
        self.written = upto;
        if flushed && !self.off && upto > self.at {
            self.note(upto);
        }
    }

    /// The try is given up, and what it has written is not in doubt: it is
    /// flushed and noted, so that the next try goes on from there. A flush
    /// that fails leaves the checkpoint before.
    pub(crate) fn give_up(&mut self) {
        if !self.off && self.written > self.at && self.flush().is_ok() {
            self.note(self.written);
        }
    }

    fn flush(&mut self) -> Result<(), Failure> {
        let Some(file) = &self.file else {
            return Ok(());
        };
        count(Op::Flush, self.dst);
        crash_point(Op::Flush, self.dst);
        file.sync_all()
            .map_err(|e| Failure::io("Flush temporary destination", self.dst, e).restart_file())
    }

    fn note(&mut self, upto: u64) {
        let fingerprint = self
            .hasher
            .as_mut()
            .map(std::mem::take)
            .filter(|_| self.whole_block)
            .map(ContentHasher::finish);
        match self.lease.checkpoint(upto, fingerprint, &[]) {
            Ok(()) => {
                self.at = upto;
                self.taken = Instant::now();
                self.whole_block = true;
            }
            Err(error) => self.give_no_more(&error),
        }
    }

    fn give_no_more(&mut self, error: &str) {
        log::warn!(
            "No further checkpoints are kept for [{}]: {error}",
            self.dst.display()
        );
        self.off = true;
    }
}
