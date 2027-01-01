//! The checkpoints of a file that can be continued
//! (`sumafile_transfer::resume`): when one is due, the flush that comes
//! before it, and the line that says so.
//!
//! Such a file is also flushed between two checkpoints, each time a step of
//! bytes was written (`sumafile_transfer::resume::FlushPacer`): Windows then
//! never holds more of it than one flush writes out in a moment. Those
//! flushes write no line.

use super::reporting::{log_flush, ProgressContext, Saving};
use crate::transfer_journal::StagingLease;
use crate::transfer_reliability::Failure;
use crate::transfer_staging::ContentHasher;
use std::fs;
use std::path::Path;
use std::sync::atomic::AtomicBool;
use std::time::{Duration, Instant};
use sumafile_transfer::ops::{crash_point, record as count, Op};
use sumafile_transfer::resume::FlushPacer;
use sumafile_transfer::task::{IoPhase, Task};

/// Notes how far a file has got, for one try of the file.
///
/// A checkpoint says that so many bytes of the partial file are on the
/// drive, so the file is flushed before each. A line that cannot be written
/// costs the file its further checkpoints, and the flushes between them,
/// and nothing else: it is copied as a file without them.
pub(crate) struct Checkpointer<'a> {
    task: &'a Task,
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
    /// For a file written in several streams: how many of its bytes the
    /// streams had written, all together, at the last checkpoint.
    ranged: u64,
    /// The partial file was taken over by its name alone (its identity on
    /// the volume is not the recorded one), and no try has yet compared its
    /// bytes or written it again.
    unproven: bool,
    /// How many of the file's bytes were written when it was last flushed:
    /// its length then, or for a file written in several streams what the
    /// streams had written all together.
    flushed: u64,
    /// After how many bytes more the file is flushed again, with or
    /// without a checkpoint.
    pacer: FlushPacer,
    /// Set while the file is flushed; see `ProgressContext::saving`.
    saving: Option<&'a AtomicBool>,
}

impl<'a> Checkpointer<'a> {
    /// For the file `lease` is of, which keeps checkpoints: one is due
    /// `every` so long and so many bytes, and a flush whenever `pacer` says
    /// so. `progress.saving` is set for as long as a flush made here takes.
    pub(crate) fn new(
        lease: &'a mut StagingLease,
        dst: &'a Path,
        whole: u64,
        every: (Duration, u64),
        fingerprints: bool,
        pacer: FlushPacer,
        progress: &ProgressContext<'a>,
    ) -> Self {
        let at = lease.kept().map_or(0, |kept| kept.at);
        let ranged = lease.kept().map_or(0, |kept| written_in(&kept.ranges));
        Self {
            hasher: fingerprints.then(ContentHasher::new),
            whole_block: true,
            ranged,
            unproven: false,
            flushed: at,
            pacer,
            saving: progress.saving,
            task: progress.task,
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
        // What the file held before this try is not this try's to flush.
        self.flushed = from;
        if let Some(hasher) = &mut self.hasher {
            *hasher = ContentHasher::new();
        }
        self.whole_block = from == self.at;
    }

    /// The try writes the file in several streams, which had written
    /// `already` bytes all together before it. Such a file is not said to
    /// be saving while it is flushed: its streams write on meanwhile.
    pub(crate) fn in_streams(&mut self, already: u64) {
        self.flushed = already;
        self.saving = None;
    }

    /// How many of `upto` bytes were written since the file's last flush.
    pub(crate) fn unflushed(&self, upto: u64) -> u64 {
        upto.saturating_sub(self.flushed)
    }

    /// The blocks the record's checkpoints name, each with its fingerprint
    /// when it has one.
    pub(crate) fn blocks(&self) -> Vec<sumafile_transfer::resume::Block> {
        self.lease
            .kept()
            .map(|kept| kept.blocks.clone())
            .unwrap_or_default()
    }

    /// The partial file is the pass's by its name alone, and stays so until
    /// a try has compared its bytes with the source's or written it again:
    /// a try that failed before it got there has proven nothing.
    pub(crate) fn not_yet_proven(&mut self) {
        self.unproven = true;
    }

    /// Whether the file still is the pass's by its name alone.
    pub(crate) fn awaits_proof(&self) -> bool {
        self.unproven
    }

    /// The bytes the file is continued from were compared and are the
    /// source's, or the file was emptied to be written again: the partial
    /// file is the recorded one from here on, also when a share had given
    /// it another identity.
    pub(crate) fn proven(&mut self) {
        match self.lease.adopt_identity() {
            Ok(()) => self.unproven = false,
            Err(error) => log::warn!(
                "The identity of a partial file could not be noted [{}]: {error}",
                self.dst.display()
            ),
        }
    }

    /// The partial file is about to be cut to `at` bytes; emptied, with 0.
    /// The checkpoints after `at` are taken back first, and the ranges of a
    /// file that is emptied with them: a record must not say for a moment
    /// that bytes are on the drive which are about to go, or which were
    /// found not to be the source's. `Err` when the line cannot be
    /// written, and the file is then left as it is.
    pub(crate) fn cut(&mut self, at: u64) -> Result<(), Failure> {
        let ranges = at == 0
            && self
                .lease
                .kept()
                .is_some_and(|kept| !kept.ranges.is_empty());
        if at >= self.at && !ranges {
            return Ok(());
        }
        self.lease.cut_to(at).map_err(|error| {
            Failure::new(
                format!(
                    "Take back the checkpoints of a file that is written again [{}]: {error}",
                    self.dst.display()
                ),
                true,
            )
            .restart_file()
        })?;
        self.at = self.lease.kept().map_or(0, |kept| kept.at.min(at));
        Ok(())
    }

    /// `bytes` were written, and the file holds `upto` bytes now. Flushes
    /// the file when a step of bytes was written since its last flush, or
    /// when a checkpoint is due, and takes the checkpoint then: its line is
    /// written directly after a flush of every byte it names, and after no
    /// other. `Err` is a flush of the file that failed.
    pub(crate) fn wrote(
        &mut self,
        bytes: &[u8],
        upto: u64,
        source_prefix: Option<&ContentHasher>,
    ) -> Result<(), Failure> {
        self.written = upto;
        if let Some(hasher) = &mut self.hasher {
            // Until the first checkpoint the block and the verified source
            // cover exactly the same bytes. Keep a snapshot after each
            // successful write so give_up() can still note a partial copy.
            // Later blocks and resumed copies need their own fingerprint.
            let snapshot = source_prefix
                .filter(|_| self.whole_block && self.at == 0)
                .and_then(|source| source.snapshot_at(upto));
            if let Some(snapshot) = snapshot {
                *hasher = snapshot;
            } else {
                hasher.update(bytes);
            }
        }
        // The end of the file has its own flush, and its checkpoint with it.
        if self.off || upto >= self.whole {
            return Ok(());
        }
        let checkpoint =
            upto.saturating_sub(self.at) >= self.bytes && self.taken.elapsed() >= self.after;
        if !checkpoint && !self.pacer.due(self.unflushed(upto)) {
            return Ok(());
        }
        self.flush(upto)?;
        // A flush between two checkpoints leaves the fingerprint of the
        // block alone: it runs on to the next line.
        if checkpoint {
            self.note(upto);
        }
        Ok(())
    }

    /// The file's last byte is written, and `flushed` says whether the file
    /// was flushed since: then that is the checkpoint.
    ///
    /// A file whose record notes ranges is flushed here when it was not: the
    /// record would otherwise go on saying that the file has holes, and its
    /// length cannot say that it is whole, which it has as soon as its last
    /// stream is done.
    pub(crate) fn complete(&mut self, upto: u64, flushed: bool) {
        self.written = upto;
        if flushed {
            self.flushed = upto;
        }
        let flushed = flushed || (!self.off && self.keeps_ranges() && self.flush(upto).is_ok());
        if flushed && !self.off && upto > self.at {
            self.note(upto);
        }
    }

    /// The ranges the record's last checkpoint noted, for a file that was
    /// written in several streams; empty for any other.
    pub(crate) fn kept_ranges(&self) -> Vec<[u64; 3]> {
        self.lease
            .kept()
            .map(|kept| kept.ranges.clone())
            .unwrap_or_default()
    }

    /// Whether the record has a checkpoint that notes ranges: the file then
    /// reaches as far as its furthest stream has written, with holes below
    /// that, and the record says where.
    pub(crate) fn keeps_ranges(&self) -> bool {
        self.lease
            .kept()
            .is_some_and(|kept| kept.at > 0 && !kept.ranges.is_empty())
    }

    /// Whether a checkpoint is due for a file whose streams have written
    /// `written` bytes all together.
    pub(crate) fn ranges_due(&self, written: u64) -> bool {
        !self.off
            && written < self.whole
            && written.saturating_sub(self.ranged) >= self.bytes
            && self.taken.elapsed() >= self.after
    }

    /// Whether a file whose streams have written `written` bytes all
    /// together is due a flush between two checkpoints.
    pub(crate) fn streams_due(&self, written: u64) -> bool {
        !self.off && written < self.whole && self.pacer.due(self.unflushed(written))
    }

    /// The flush between two checkpoints of a file written in several
    /// streams, which have written `written` bytes all together. No line
    /// is written: the streams write on while the file is flushed, and
    /// only positions read before a flush are covered by it. `Err` is the
    /// flush failing.
    pub(crate) fn streams_flush(&mut self, written: u64) -> Result<(), Failure> {
        if self.off {
            return Ok(());
        }
        self.flush(written)?;
        #[cfg(test)]
        super::execute::test_faults::streams_were_flushed(self.dst);
        Ok(())
    }

    /// A checkpoint of a file written in several streams: each stream's
    /// `[start, done, end]`, read before this was called, so that the flush
    /// made here covers every byte they name. `Err` is that flush failing.
    pub(crate) fn ranges(&mut self, ranges: &[[u64; 3]]) -> Result<(), Failure> {
        if self.off {
            return Ok(());
        }
        self.flush(written_in(ranges))?;
        let at = sumafile_transfer::resume::contiguous(ranges);
        match self.lease.checkpoint(at, None, ranges) {
            Ok(()) => {
                self.at = at;
                self.written = at;
                self.ranged = written_in(ranges);
                self.taken = Instant::now();
                #[cfg(test)]
                super::execute::test_faults::ranges_were_noted(self.dst);
            }
            Err(error) => self.give_no_more(&error),
        }
        Ok(())
    }

    /// The file goes on in one stream from its first gap: the ranges the
    /// record noted are taken back before the file is cut there. A record
    /// that still named them would, after a later stop, have a file that
    /// one stream wrote on continued as if the other streams' bytes were
    /// there.
    pub(crate) fn end_ranges(&mut self) -> Result<(), Failure> {
        let at = self.lease.kept().map_or(0, |kept| kept.at);
        self.lease.cut_to(at).map_err(|error| {
            Failure::new(
                format!(
                    "Note that the file goes on in one stream [{}]: {error}",
                    self.dst.display()
                ),
                true,
            )
            .restart_file()
        })
    }

    /// The try is given up, and what it has written is not in doubt: it is
    /// flushed and noted, so that the next try goes on from there. A flush
    /// that fails leaves the checkpoint before.
    pub(crate) fn give_up(&mut self) {
        if !self.off && self.written > self.at && self.flush(self.written).is_ok() {
            self.note(self.written);
        }
    }

    /// Flushes the partial file, of which `upto` bytes are written, and
    /// tells the pacer and the log how long that took for the bytes written
    /// since the flush before.
    fn flush(&mut self, upto: u64) -> Result<(), Failure> {
        let Some(file) = &self.file else {
            return Ok(());
        };
        let unflushed = self.unflushed(upto);
        let saving = Saving::begin(self.saving);
        let began = Instant::now();
        count(Op::Flush, self.dst);
        crash_point(Op::Flush, self.dst);
        let flushed = file.sync_all();
        let took = began.elapsed();
        self.task.record_io(IoPhase::Flush, took);
        flushed
            .map_err(|e| Failure::io("Flush temporary destination", self.dst, e).restart_file())?;
        drop(saving);
        self.flushed = upto;
        self.pacer.flushed(unflushed, took);
        log_flush("Flush of a partial file", self.dst, unflushed, took);
        Ok(())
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

/// How many bytes the streams of a file have written, by their ranges.
fn written_in(ranges: &[[u64; 3]]) -> u64 {
    ranges
        .iter()
        .map(|[start, done, _]| done.saturating_sub(*start))
        .sum()
}

/// Whether ranges a record noted can be gone on with, for a file of
/// `file_len` bytes whose partial file is `on_drive` bytes long: at most
/// sixteen, one after the other from the first byte to the last, each
/// written no further than its end, and none further than the partial file
/// reaches. A partial file reaches as far as its furthest stream has
/// written, so a stream that has written nothing is no reason against it.
/// Anything else is not what this version notes, or not this file, and the
/// file goes on in one stream from its first gap.
pub(crate) fn ranges_go_on(ranges: &[[u64; 3]], file_len: u64, on_drive: u64) -> bool {
    let mut next = 0;
    for [start, done, end] in ranges {
        if *start != next || done < start || done > end || (done > start && *done > on_drive) {
            return false;
        }
        next = *end;
    }
    (1..=16).contains(&ranges.len()) && next == file_len
}
