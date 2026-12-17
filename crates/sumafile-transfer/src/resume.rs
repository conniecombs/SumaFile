//! A large file that stops is continued, not copied again.
//!
//! A file of [`RESUMABLE_FROM`] bytes or more keeps a record of its own
//! beside its partial file ([`crate::journal`], version 3). The record's first
//! line names the file and its source ([`Header`]); every later line is a
//! checkpoint: the first `at` bytes of the partial file are on the drive. A
//! checkpoint is written only after the partial file was flushed, so what it
//! says holds after a power loss as well. Between two checkpoints the file
//! is flushed in smaller steps ([`FlushPacer`]), so that no flush has much
//! to wait for.
//!
//! This module is the record's content: its lines and what they add up to.
//! It reads and writes no file.

use serde::{Deserialize, Serialize};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

/// From this length a file is continued where it stopped.
pub const RESUMABLE_FROM: u64 = 64 * 1024 * 1024;
/// A checkpoint is taken when this much time has passed since the last one
pub const CHECKPOINT_AFTER: Duration = Duration::from_secs(15);
/// and this many bytes were written since.
pub const CHECKPOINT_BYTES: u64 = 64 * 1024 * 1024;
/// A file that was kept and never continued is cleaned up this long after
/// its record's last line.
pub const KEEP_FOR: Duration = Duration::from_secs(7 * 24 * 60 * 60);

/// A file that keeps checkpoints is flushed for the first time when this
/// many bytes of it were written ([`FlushPacer`]).
pub const FLUSH_STEP_FIRST: u64 = 16 * 1024 * 1024;
/// The fewest bytes between two flushes of such a file: one copy buffer.
pub const FLUSH_STEP_MIN: u64 = 4 * 1024 * 1024;
/// The most bytes between two flushes of such a file.
pub const FLUSH_STEP_MAX: u64 = 256 * 1024 * 1024;
/// How long a flush of such a file should take at most. One that takes
/// longer has the next come after fewer bytes.
pub const FLUSH_TARGET: Duration = Duration::from_millis(250);
/// On a drive that takes long for a flush whatever the flush has to write,
/// a flush may take this many times that long, when that is more than
/// [`FLUSH_TARGET`].
pub const FLUSH_FIXED_TIMES: u32 = 4;

/// When a file that keeps checkpoints is flushed while it is written.
///
/// Windows takes writes into its cache faster than most drives take them,
/// and a flush then waits for everything the cache still holds. A flush
/// only every [`CHECKPOINT_AFTER`] waits for all that was written in that
/// time; the copy stands still meanwhile. So the file is flushed whenever a
/// step of bytes was written since its last flush, and each flush has
/// little to wait for.
///
/// Only bytes count, never time: a fast source hands Windows gigabytes
/// within a second.
///
/// The step follows the drive. It begins at [`FLUSH_STEP_FIRST`]. A flush
/// of a whole step doubles it when twice the bytes would still have been
/// flushed in the time allowed. A flush that took longer than allowed sets
/// it to the bytes the drive would have taken in that time, by the flush
/// just timed, and never raises it. Between the two it stays. It is never
/// less than [`FLUSH_STEP_MIN`] nor more than [`FLUSH_STEP_MAX`].
///
/// A flush takes a drive some time whatever it has to write (a request to
/// a file server and its answer, a USB stick that empties its own cache),
/// and more time for every byte. Two flushes of different sizes, one after
/// the other, tell the two parts apart: what a flush of no bytes would have
/// taken is the fixed part, and until two such flushes were seen it is
/// taken to be nothing. Only the time for the bytes is counted against the
/// step, so "twice the bytes" is twice that time and the fixed part once.
/// The time allowed is [`FLUSH_TARGET`], or [`FLUSH_FIXED_TIMES`] times the
/// fixed part when that is more: where every flush takes long, flushing
/// after fewer bytes does not shorten a flush, it only makes more of them,
/// and each then holds the copy for the fixed part again.
///
/// Until two flushes of different sizes were seen, the step is made to
/// move so that they are: a flush that took too long has the next come
/// after half its bytes at most, and a flush of a whole step that neither
/// raises nor lowers the step halves it, once.
///
/// This decides flushes only. A checkpoint's line is written by the rule of
/// [`CHECKPOINT_AFTER`] and [`CHECKPOINT_BYTES`], directly after a flush.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct FlushPacer {
    step: u64,
    least: u64,
    most: u64,
    /// The flush before: its bytes and how long it took.
    last: Option<(u64, Duration)>,
    /// What a flush takes whatever it has to write, by the last two flushes
    /// of different sizes; nothing before there were two.
    fixed: Duration,
    /// Whether two flushes of different sizes were seen.
    told_apart: bool,
    /// Whether the step was halved to see two flushes of different sizes.
    halved: bool,
}

impl Default for FlushPacer {
    fn default() -> Self {
        Self::within(FLUSH_STEP_FIRST, FLUSH_STEP_MIN, FLUSH_STEP_MAX)
    }
}

impl FlushPacer {
    /// A pacer whose step begins at `first` and stays between `least` and
    /// `most` bytes. A step is at least one byte, and `most` at least
    /// `least`.
    pub fn within(first: u64, least: u64, most: u64) -> Self {
        let least = least.max(1);
        let most = most.max(least);
        Self {
            step: first.clamp(least, most),
            least,
            most,
            last: None,
            fixed: Duration::ZERO,
            told_apart: false,
            halved: false,
        }
    }

    /// How many bytes are written between two flushes now.
    pub fn step(&self) -> u64 {
        self.step
    }

    /// Whether a flush is due, with `unflushed` bytes written since the
    /// last one.
    pub fn due(&self, unflushed: u64) -> bool {
        unflushed >= self.step
    }

    /// A flush of `bytes` bytes, all that was written since the one before
    /// it, took `took`.
    pub fn flushed(&mut self, bytes: u64, took: Duration) {
        let fixed = self.fixed_part(bytes, took);
        self.last = Some((bytes, took));
        let allowed = FLUSH_TARGET.max(fixed.saturating_mul(FLUSH_FIXED_TIMES));
        if took > allowed {
            // What the drive would have taken in the time allowed, by this
            // flush: the fixed part is taken whatever the bytes.
            let within = share(
                bytes,
                nanos(allowed.saturating_sub(fixed)),
                nanos(took.saturating_sub(fixed)),
            );
            // While nothing is known of the fixed part, half the bytes at
            // most: the next flush is then of another size and says what
            // part of the time was the fixed one.
            let within = if self.told_apart {
                within
            } else {
                within.min(bytes / 2)
            };
            self.step = self.step.min(within).clamp(self.least, self.most);
        } else if bytes >= self.step {
            // A flush of fewer bytes than a step (one a checkpoint asked
            // for) says nothing of a whole step.
            let doubled = took.saturating_mul(2).saturating_sub(fixed);
            if doubled <= allowed {
                self.step = self.step.saturating_mul(2).clamp(self.least, self.most);
            } else if !self.told_apart && !self.halved {
                self.halved = true;
                self.step = (self.step / 2).clamp(self.least, self.most);
            }
        }
    }

    /// What this flush would have taken with nothing to write, by it and
    /// the flush before when the two differ in size by half the smaller or
    /// more: the time grows with the bytes from one to the other, and the
    /// fixed part is what is left of the smaller flush's time when its
    /// bytes are taken off at that rate. A larger flush that took no longer
    /// than the smaller one says that all its time was the fixed part.
    /// Without two such flushes the part stays as it was, and is never more
    /// than this flush took.
    fn fixed_part(&mut self, bytes: u64, took: Duration) -> Duration {
        let apart = self.last.and_then(|(before, before_took)| {
            let (small, large) = if before <= bytes {
                ((before, before_took), (bytes, took))
            } else {
                ((bytes, took), (before, before_took))
            };
            let more = large.0 - small.0;
            (more > 0 && more >= small.0 / 2).then(|| match large.1.checked_sub(small.1) {
                Some(longer) if !longer.is_zero() => {
                    let for_bytes = Duration::from_nanos(share(nanos(longer), small.0, more));
                    small.1.saturating_sub(for_bytes)
                }
                _ => large.1,
            })
        });
        match apart {
            Some(fixed) => {
                self.told_apart = true;
                self.fixed = fixed.min(took);
            }
            None => self.fixed = self.fixed.min(took),
        }
        self.fixed
    }
}

/// A time in nanoseconds, the longest that fits when it is longer.
fn nanos(time: Duration) -> u64 {
    u64::try_from(time.as_nanos()).unwrap_or(u64::MAX)
}

/// `amount * part / whole`, the largest number when it does not fit; a
/// whole of nothing counts as one.
fn share(amount: u64, part: u64, whole: u64) -> u64 {
    let shared = u128::from(amount) * u128::from(part) / u128::from(whole.max(1));
    u64::try_from(shared).unwrap_or(u64::MAX)
}

/// What a record says of the file's source, and which pass made the partial
/// file's name.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Header {
    /// The ID of the pass that named the partial file: with the destination
    /// it gives the name again, which is the proof left when the file's
    /// identity on the volume has changed.
    pub pass: String,
    pub source_len: u64,
    /// The source's modification time, in nanoseconds since 1970.
    pub source_modified: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub source_id: Option<crate::staging::FileIdentity>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub source_change: Option<i64>,
}

/// A line of the record: the first `at` bytes are on the drive.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct Checkpoint {
    pub at: u64,
    /// When the line was written, in seconds since 1970.
    pub time: u64,
    /// BLAKE3 of the bytes since the checkpoint before, in hexadecimal; only
    /// when copies are verified with a checksum.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub hash: Option<String>,
    /// For a file written in several streams: each stream's `[start, done,
    /// end]`. `at` is then the first byte that is not on the drive.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub ranges: Vec<[u64; 3]>,
}

/// A line that takes checkpoints back: every block that ends after `cut` is
/// no longer on the drive (it failed its check and is written again).
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Cut {
    cut: u64,
}

/// The bytes between two checkpoints.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Block {
    /// Where the block ends; it begins where the block before it ends.
    pub end: u64,
    pub hash: Option<[u8; 32]>,
}

/// What a record's lines add up to.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Kept {
    /// The first `at` bytes of the partial file are on the drive.
    pub at: u64,
    /// When the last line was written, in seconds since 1970.
    pub time: u64,
    pub blocks: Vec<Block>,
    /// The ranges of the last checkpoint, when it had any.
    pub ranges: Vec<[u64; 3]>,
}

impl Kept {
    /// Whether every byte up to `at` has a fingerprint to be compared with.
    pub fn fingerprinted(&self) -> bool {
        !self.blocks.is_empty() && self.blocks.iter().all(|block| block.hash.is_some())
    }

    /// Whether the file was kept longer than [`KEEP_FOR`].
    pub fn expired(&self, now: SystemTime) -> bool {
        seconds(now).saturating_sub(self.time) > KEEP_FOR.as_secs()
    }
}

/// Seconds since 1970; 0 for a time before.
pub fn seconds(time: SystemTime) -> u64 {
    time.duration_since(UNIX_EPOCH)
        .map_or(0, |since| since.as_secs())
}

/// A modification time in nanoseconds since 1970, as [`Header`] keeps it.
pub fn modified_nanos(time: SystemTime) -> i64 {
    match time.duration_since(UNIX_EPOCH) {
        Ok(since) => i64::try_from(since.as_nanos()).unwrap_or(i64::MAX),
        Err(before) => i64::try_from(before.duration().as_nanos()).map_or(i64::MIN, |nanos| -nanos),
    }
}

impl Kept {
    /// Takes one more line of the record into account. A line that is
    /// neither a checkpoint nor a cut (the record's first line, a line a
    /// stop cut short) is passed over.
    pub fn apply(&mut self, line: &[u8]) {
        if let Ok(cut) = serde_json::from_slice::<Cut>(line) {
            self.blocks.retain(|block| block.end <= cut.cut);
            self.at = self.blocks.last().map_or(0, |block| block.end);
            self.ranges.clear();
            return;
        }
        let Ok(checkpoint) = serde_json::from_slice::<Checkpoint>(line) else {
            return;
        };
        // A checkpoint never goes back: bytes are taken back by a cut.
        if checkpoint.at < self.at {
            return;
        }
        self.time = checkpoint.time;
        self.ranges = checkpoint.ranges;
        if checkpoint.at > self.at {
            self.blocks.push(Block {
                end: checkpoint.at,
                hash: checkpoint.hash.as_deref().and_then(from_hex),
            });
            self.at = checkpoint.at;
        }
    }
}

/// What the lines of a record say is on the drive: the last complete line
/// counts.
pub fn fold<'a>(lines: impl Iterator<Item = &'a [u8]>) -> Kept {
    let mut kept = Kept::default();
    for line in lines {
        kept.apply(line);
    }
    kept
}

/// The line that takes back every block that ends after `at`.
pub fn cut_line(at: u64) -> String {
    format!("{{\"cut\":{at}}}")
}

/// The first byte that is not on the drive, by the ranges of a file written
/// in several streams: the end of the first range that is not complete.
pub fn contiguous(ranges: &[[u64; 3]]) -> u64 {
    let mut sorted = ranges.to_vec();
    sorted.sort_unstable();
    let mut at = 0;
    for [start, done, end] in sorted {
        if start > at {
            break;
        }
        // A range that is not complete ends before the next one begins,
        // which the next one's start then says.
        at = at.max(done.min(end));
    }
    at
}

/// A fingerprint as a checkpoint line holds it.
pub fn to_hex(hash: &[u8; 32]) -> String {
    use std::fmt::Write;
    hash.iter()
        .fold(String::with_capacity(64), |mut text, byte| {
            let _ = write!(text, "{byte:02x}");
            text
        })
}

fn from_hex(text: &str) -> Option<[u8; 32]> {
    if text.len() != 64 || !text.is_ascii() {
        return None;
    }
    let mut hash = [0u8; 32];
    for (index, byte) in hash.iter_mut().enumerate() {
        *byte = u8::from_str_radix(&text[index * 2..index * 2 + 2], 16).ok()?;
    }
    Some(hash)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn line(checkpoint: &Checkpoint) -> Vec<u8> {
        serde_json::to_vec(checkpoint).unwrap()
    }

    fn at(at: u64, time: u64) -> Checkpoint {
        Checkpoint {
            at,
            time,
            ..Checkpoint::default()
        }
    }

    #[test]
    fn the_last_complete_line_is_the_checkpoint() {
        let hash = to_hex(&[7u8; 32]);
        let lines = [
            br#"{"version":3,"source":"a","destination":"b"}"#.to_vec(),
            line(&at(100, 5)),
            line(&Checkpoint {
                hash: Some(hash),
                ..at(250, 9)
            }),
            br#"{"at":4"#.to_vec(),
        ];

        let kept = fold(lines.iter().map(Vec::as_slice));

        assert_eq!((kept.at, kept.time, kept.blocks.len()), (250, 9, 2));
        assert_eq!(kept.blocks[1].hash, Some([7u8; 32]));
        // One block has no fingerprint: the file is not proven by them.
        assert!(!kept.fingerprinted());
    }

    #[test]
    fn a_record_without_a_checkpoint_keeps_nothing() {
        let kept = fold([br#"{"version":3}"#.as_slice()].into_iter());
        assert_eq!(kept, Kept::default());
        assert!(!kept.fingerprinted());
    }

    #[test]
    fn a_cut_drops_the_blocks_after_it() {
        let lines = [
            line(&at(100, 1)),
            line(&at(250, 2)),
            line(&at(400, 3)),
            cut_line(250).into_bytes(),
            line(&at(300, 4)),
        ];

        let kept = fold(lines.iter().map(Vec::as_slice));

        assert_eq!(kept.at, 300);
        let ends: Vec<u64> = kept.blocks.iter().map(|block| block.end).collect();
        assert_eq!(ends, [100, 250, 300]);
    }

    #[test]
    fn a_cut_in_the_middle_of_a_block_drops_the_block() {
        let lines = [
            line(&at(100, 1)),
            line(&at(250, 2)),
            cut_line(200).into_bytes(),
        ];
        assert_eq!(fold(lines.iter().map(Vec::as_slice)).at, 100);
    }

    #[test]
    fn a_checkpoint_that_goes_back_is_passed_over() {
        let lines = [line(&at(250, 2)), line(&at(100, 3))];
        let kept = fold(lines.iter().map(Vec::as_slice));
        assert_eq!((kept.at, kept.time), (250, 2));
    }

    #[test]
    fn every_block_with_a_fingerprint_is_fingerprinted() {
        let hashed = |at: u64| Checkpoint {
            hash: Some(to_hex(&[1u8; 32])),
            ..self::at(at, 1)
        };
        let lines = [line(&hashed(100)), line(&hashed(200))];
        assert!(fold(lines.iter().map(Vec::as_slice)).fingerprinted());
    }

    #[test]
    fn the_ranges_of_the_last_checkpoint_say_what_is_missing() {
        assert_eq!(contiguous(&[[0, 40, 100], [100, 200, 200]]), 40);
        assert_eq!(contiguous(&[[0, 100, 100], [100, 150, 200]]), 150);
        assert_eq!(contiguous(&[[100, 150, 200], [0, 100, 100]]), 150);
        assert_eq!(contiguous(&[[0, 100, 100], [100, 200, 200]]), 200);
        assert_eq!(contiguous(&[]), 0);
        // A range that does not begin where the one before it ends leaves a gap.
        assert_eq!(contiguous(&[[0, 100, 100], [150, 200, 200]]), 100);

        let lines = [line(&Checkpoint {
            ranges: vec![[0, 40, 100], [100, 200, 200]],
            ..at(40, 1)
        })];
        let kept = fold(lines.iter().map(Vec::as_slice));
        assert_eq!((kept.at, kept.ranges.len()), (40, 2));
    }

    /// A file written in several streams notes its ranges with every
    /// checkpoint. While its first stream has a gap the first gap stays
    /// where it is, and the line still counts: it says how far the other
    /// streams are.
    #[test]
    fn ranges_are_noted_while_the_first_gap_stays() {
        let ranged = |ranges: Vec<[u64; 3]>, time| Checkpoint {
            ranges: ranges.clone(),
            ..at(contiguous(&ranges), time)
        };
        let lines = [
            line(&ranged(vec![[0, 40, 100], [100, 120, 200]], 1)),
            line(&ranged(vec![[0, 40, 100], [100, 190, 200]], 2)),
        ];

        let kept = fold(lines.iter().map(Vec::as_slice));

        assert_eq!((kept.at, kept.time), (40, 2));
        assert_eq!(kept.ranges, vec![[0, 40, 100], [100, 190, 200]]);
        assert_eq!(kept.blocks.len(), 1);
    }

    /// A file that went on in one stream has no ranges any more: its bytes
    /// are on the drive up to the checkpoint, and nowhere after it.
    #[test]
    fn a_checkpoint_without_ranges_ends_them() {
        let lines = [
            line(&Checkpoint {
                ranges: vec![[0, 40, 100], [100, 190, 200]],
                ..at(40, 1)
            }),
            line(&at(60, 2)),
        ];

        let kept = fold(lines.iter().map(Vec::as_slice));

        assert_eq!(kept.at, 60);
        assert!(kept.ranges.is_empty());
    }

    const MIB: u64 = 1024 * 1024;

    /// How many flushes a file of `length` bytes gets on a drive that
    /// takes `per_second` bytes a second, and the longest of them. The
    /// file is written a copy buffer at a time and every flush waits for
    /// all that was written since the last.
    fn flushes_of(length: u64, per_second: u64) -> (u32, Duration, FlushPacer) {
        let (flushes, longest, _, pacer) = flushes_on(length, per_second, Duration::ZERO);
        (flushes, longest, pacer)
    }

    /// The same on a drive that also takes `fixed` for every flush,
    /// whatever the flush has to write; with the time all the flushes took
    /// together.
    fn flushes_on(
        length: u64,
        per_second: u64,
        fixed: Duration,
    ) -> (u32, Duration, Duration, FlushPacer) {
        let mut pacer = FlushPacer::default();
        let (mut written, mut flushed) = (0u64, 0u64);
        let (mut flushes, mut longest, mut waited) = (0u32, Duration::ZERO, Duration::ZERO);
        while written < length {
            written = (written + 4 * MIB).min(length);
            let unflushed = written - flushed;
            if written < length && pacer.due(unflushed) {
                let took = fixed
                    + Duration::from_nanos(
                        u64::try_from(
                            u128::from(unflushed) * 1_000_000_000 / u128::from(per_second),
                        )
                        .unwrap(),
                    );
                pacer.flushed(unflushed, took);
                flushed = written;
                flushes += 1;
                longest = longest.max(took);
                waited += took;
            }
        }
        (flushes, longest, waited, pacer)
    }

    #[test]
    fn the_first_flush_is_due_after_sixteen_mebibytes() {
        let pacer = FlushPacer::default();
        assert_eq!(pacer.step(), FLUSH_STEP_FIRST);
        assert_eq!(FLUSH_STEP_FIRST, 16 * MIB);
        assert!(!pacer.due(0));
        assert!(!pacer.due(16 * MIB - 1));
        assert!(pacer.due(16 * MIB));
        assert!(pacer.due(u64::MAX));
    }

    /// A drive that takes two gigabytes a second: the step doubles from 16
    /// MiB to its most, and a file of eight gigabytes is flushed some
    /// thirty times, where a step that stayed at 16 MiB would flush it 511
    /// times.
    #[test]
    fn a_fast_drive_is_flushed_seldom() {
        let (flushes, longest, pacer) = flushes_of(8192 * MIB, 2048 * MIB);
        assert_eq!(pacer.step(), FLUSH_STEP_MAX);
        // 16 + 32 + 64 + 128 MiB, and then every 256 MiB of what is left.
        assert_eq!(flushes, 4 + 31);
        assert!(longest <= FLUSH_TARGET / 2, "{longest:?}");
    }

    /// A drive that takes ten megabytes a second: the first flush, of 16
    /// MiB, takes 1.6 seconds; every later one is of one copy buffer and
    /// takes 0.4 seconds.
    #[test]
    fn a_slow_drive_is_flushed_often_and_each_flush_is_short() {
        let mut pacer = FlushPacer::default();
        pacer.flushed(16 * MIB, Duration::from_millis(1600));
        // 16 MiB in 1.6 s is 2.5 MiB in a quarter second: below the least.
        assert_eq!(pacer.step(), FLUSH_STEP_MIN);
        pacer.flushed(4 * MIB, Duration::from_millis(400));
        assert_eq!(pacer.step(), FLUSH_STEP_MIN);

        let (flushes, longest, pacer) = flushes_of(1024 * MIB, 10 * MIB);
        assert_eq!(pacer.step(), FLUSH_STEP_MIN);
        // One of 16 MiB, then one for each further 4 MiB but the last.
        assert_eq!(flushes, 1 + (1024 - 16) / 4 - 1);
        assert_eq!(longest, Duration::from_millis(1600));
    }

    /// A drive in between settles: a flush that takes more than half the
    /// target and no more than the target leaves the step where it is.
    #[test]
    fn the_step_settles_where_a_flush_takes_about_the_target() {
        // 100 MiB a second: 16 MiB take 160 ms.
        let (_, longest, pacer) = flushes_of(2048 * MIB, 100 * MIB);
        assert_eq!(pacer.step(), 16 * MIB);
        assert_eq!(longest, Duration::from_millis(160));
        // 400 MiB a second: 16 and 32 MiB are quick, 64 MiB take 160 ms.
        let (_, longest, pacer) = flushes_of(4096 * MIB, 400 * MIB);
        assert_eq!(pacer.step(), 64 * MIB);
        assert_eq!(longest, Duration::from_millis(160));
    }

    #[test]
    fn a_slow_flush_shrinks_the_step_in_proportion() {
        let mut pacer = FlushPacer::default();
        // Twice the target: half the bytes.
        pacer.flushed(16 * MIB, Duration::from_millis(500));
        assert_eq!(pacer.step(), 8 * MIB);
        // A slow flush of more bytes than a step never raises it.
        pacer.flushed(64 * MIB, Duration::from_millis(2000));
        assert_eq!(pacer.step(), 8 * MIB);
        // A drive that recovers is given more again, step by step.
        pacer.flushed(8 * MIB, Duration::from_millis(20));
        assert_eq!(pacer.step(), 16 * MIB);

        // Four times the target: a quarter of the bytes.
        let mut pacer = FlushPacer::default();
        pacer.flushed(16 * MIB, Duration::from_millis(1000));
        assert_eq!(pacer.step(), 4 * MIB);
        // The first flush that is just over the target has the next come
        // after half its bytes, not after nearly as many: the two then
        // differ in size, and say what a flush of nothing takes.
        let mut pacer = FlushPacer::default();
        pacer.flushed(16 * MIB, Duration::from_millis(251));
        assert_eq!(pacer.step(), 8 * MIB);
    }

    /// The first flushes of whole steps can leave the step where it is, as
    /// on a drive that takes a hundred megabytes a second. The step is then
    /// halved once: the two flushes differ in size, and say here that the
    /// drive takes no time for a flush of nothing. It is not halved again.
    #[test]
    fn the_step_is_halved_once_to_tell_the_two_parts_of_a_flush_apart() {
        let mut pacer = FlushPacer::default();
        pacer.flushed(16 * MIB, Duration::from_millis(160));
        assert_eq!(pacer.step(), 8 * MIB);
        // Twice these bytes are within the target.
        pacer.flushed(8 * MIB, Duration::from_millis(80));
        assert_eq!(pacer.step(), 16 * MIB);
        for _ in 0..10 {
            pacer.flushed(16 * MIB, Duration::from_millis(160));
            assert_eq!(pacer.step(), 16 * MIB);
        }

        // With a fixed part the same two flushes say more: 130 ms for a
        // flush of nothing and a millisecond for each mebibyte. The step
        // then grows for as long as the bytes take little beside that.
        let mut pacer = FlushPacer::default();
        pacer.flushed(16 * MIB, Duration::from_millis(146));
        assert_eq!(pacer.step(), 8 * MIB);
        pacer.flushed(8 * MIB, Duration::from_millis(138));
        assert_eq!(pacer.step(), 16 * MIB);
        pacer.flushed(16 * MIB, Duration::from_millis(146));
        assert_eq!(pacer.step(), 32 * MIB);
    }

    /// A drive that takes 300 ms for every flush, whatever the flush has to
    /// write, and then a hundred megabytes a second: a file server, or a
    /// USB stick that empties its cache. No flush of it can take a quarter
    /// second, and one after fewer bytes takes hardly less. The step does
    /// not fall to its least and stay there, where every 4 MiB would cost
    /// 340 ms: it settles where the bytes of a flush take about twice the
    /// fixed part.
    #[test]
    fn a_drive_that_takes_long_for_every_flush_is_not_flushed_after_ever_fewer_bytes() {
        let fixed = Duration::from_millis(300);
        let mut pacer = FlushPacer::default();
        // 460 ms for 16 MiB: taken for a slow drive at first.
        pacer.flushed(16 * MIB, Duration::from_millis(460));
        assert_eq!(pacer.step(), 8 * MIB);
        // Half the bytes took 380 ms, not 230: 300 ms of it are fixed.
        pacer.flushed(8 * MIB, Duration::from_millis(380));
        assert_eq!(pacer.step(), 16 * MIB);
        pacer.flushed(16 * MIB, Duration::from_millis(460));
        assert_eq!(pacer.step(), 32 * MIB);
        pacer.flushed(32 * MIB, Duration::from_millis(620));
        assert_eq!(pacer.step(), 64 * MIB);
        // Twice 64 MiB would take 1580 ms, more than four times 300.
        pacer.flushed(64 * MIB, Duration::from_millis(940));
        assert_eq!(pacer.step(), 64 * MIB);

        let (flushes, longest, waited, pacer) = flushes_on(4096 * MIB, 100 * MIB, fixed);
        assert_eq!(pacer.step(), 64 * MIB);
        assert_eq!(longest, Duration::from_millis(940));
        assert!(longest <= fixed * FLUSH_FIXED_TIMES);
        // 16, 8, 16 and 32 MiB, and then every 64 MiB of what is left.
        assert_eq!(flushes, 4 + 62);
        // At the least step the fixed part alone would be paid 1023 times,
        // more than five minutes for a file the drive takes in 41 seconds.
        assert!(waited < Duration::from_secs(62), "{waited:?}");

        // The faster the drive takes the bytes, the further the step
        // goes: at a gigabyte a second to its most.
        let (_, longest, _, pacer) = flushes_on(8192 * MIB, 1024 * MIB, fixed);
        assert_eq!(pacer.step(), FLUSH_STEP_MAX);
        assert_eq!(longest, Duration::from_millis(550));
        // A fixed part of 130 ms is within the target, and so is a flush
        // of 16 MiB with it. The step still grows: 16 MiB at a time, more
        // than nine tenths of every flush would be the fixed part.
        let (_, longest, _, pacer) = flushes_on(8192 * MIB, 1024 * MIB, Duration::from_millis(130));
        assert_eq!(pacer.step(), FLUSH_STEP_MAX);
        assert_eq!(longest, Duration::from_millis(380));
    }

    /// A slow drive with a fixed part as well, 400 ms and ten megabytes a
    /// second: the step leaves its least, where a flush would be half
    /// fixed part, for twice that.
    #[test]
    fn a_slow_drive_that_takes_long_for_every_flush_leaves_the_least_step() {
        let (_, longest, _, pacer) = flushes_on(1024 * MIB, 10 * MIB, Duration::from_millis(400));
        assert_eq!(pacer.step(), 8 * MIB);
        // The first flush, of 16 MiB; every later one takes 1.2 seconds
        // or less.
        assert_eq!(longest, Duration::from_millis(2000));
    }

    /// A flush of few bytes that took long (one a checkpoint asked for
    /// straight after another flush) says what the drive takes for a flush
    /// of nothing, not that it is slow: the step stays.
    #[test]
    fn a_short_flush_that_took_long_does_not_lower_the_step() {
        let mut pacer = FlushPacer::default();
        pacer.flushed(16 * MIB, Duration::from_millis(100));
        assert_eq!(pacer.step(), 32 * MIB);
        pacer.flushed(MIB, Duration::from_millis(300));
        assert_eq!(pacer.step(), 32 * MIB);
        // The flush of a whole step after it is judged with that fixed
        // part, and the one after that by the two of them.
        pacer.flushed(32 * MIB, Duration::from_millis(200));
        assert_eq!(pacer.step(), 64 * MIB);
        // 200 ms more for 32 MiB more: nothing of it is fixed, and 40 MiB
        // are what this drive takes in the target.
        pacer.flushed(64 * MIB, Duration::from_millis(400));
        assert_eq!(pacer.step(), 40 * MIB);
    }

    /// A flush a checkpoint asked for, of fewer bytes than a step, raises
    /// nothing; a slow one lowers the step all the same.
    #[test]
    fn a_flush_of_less_than_a_step_does_not_raise_it() {
        let mut pacer = FlushPacer::default();
        pacer.flushed(MIB, Duration::from_millis(1));
        assert_eq!(pacer.step(), 16 * MIB);
        pacer.flushed(8 * MIB, Duration::from_millis(1000));
        assert_eq!(pacer.step(), FLUSH_STEP_MIN);
    }

    /// Whatever a flush reports, the step stays within its bounds: a flush
    /// of nothing, one that took no time, one that took a day, and counts
    /// near the largest a file can have.
    #[test]
    fn the_step_is_never_zero_and_never_overflows() {
        let mut pacer = FlushPacer::default();
        for (bytes, took) in [
            (0, Duration::ZERO),
            (0, Duration::from_secs(86_400)),
            (1, Duration::from_secs(86_400)),
            (u64::MAX, Duration::ZERO),
            (u64::MAX, Duration::from_nanos(1)),
            (u64::MAX, Duration::from_secs(86_400)),
            (u64::MAX, Duration::MAX),
            (16 * MIB, Duration::MAX),
        ] {
            pacer.flushed(bytes, took);
            assert!(
                (FLUSH_STEP_MIN..=FLUSH_STEP_MAX).contains(&pacer.step()),
                "{bytes} bytes in {took:?}: {}",
                pacer.step()
            );
        }
        // Quick flushes of a whole step stop at the most.
        for _ in 0..100 {
            let step = pacer.step();
            pacer.flushed(step, Duration::ZERO);
        }
        assert_eq!(pacer.step(), FLUSH_STEP_MAX);

        // Bounds that make no sense still give a step of a byte or more.
        let odd = FlushPacer::within(0, 0, 0);
        assert_eq!(odd.step(), 1);
        assert!(!odd.due(0));
        let mut wide = FlushPacer::within(u64::MAX, 1, u64::MAX);
        wide.flushed(u64::MAX, Duration::ZERO);
        assert_eq!(wide.step(), u64::MAX);
        let mut turned = FlushPacer::within(8, 100, 10);
        assert_eq!(turned.step(), 100);
        turned.flushed(1, Duration::from_secs(10));
        assert_eq!(turned.step(), 100);
    }

    /// With equal bounds the step never moves: what a test of the flushes
    /// between two checkpoints uses.
    #[test]
    fn a_pacer_with_equal_bounds_keeps_its_step() {
        let mut pacer = FlushPacer::within(128 * 1024, 128 * 1024, 128 * 1024);
        pacer.flushed(128 * 1024, Duration::ZERO);
        pacer.flushed(128 * 1024, Duration::from_secs(5));
        assert_eq!(pacer.step(), 128 * 1024);
    }

    #[test]
    fn a_kept_file_expires_seven_days_after_its_last_line() {
        let kept = Kept {
            at: 1,
            time: 1_000_000,
            ..Kept::default()
        };
        let written = UNIX_EPOCH + Duration::from_secs(1_000_000);
        assert!(!kept.expired(written + KEEP_FOR));
        assert!(kept.expired(written + KEEP_FOR + Duration::from_secs(1)));
        // A clock that went back is no reason to delete.
        assert!(!kept.expired(written - Duration::from_secs(60)));
    }

    /// As finely as a file's time is kept anywhere: Windows counts in
    /// hundreds of nanoseconds, and a time made here with a finer one loses
    /// what is below that before this function sees it.
    #[test]
    fn a_modification_time_is_kept_to_a_hundred_nanoseconds() {
        let time = UNIX_EPOCH + Duration::new(1_750_000_000, 123_456_700);
        assert_eq!(modified_nanos(time), 1_750_000_000_123_456_700);
        assert_eq!(
            modified_nanos(UNIX_EPOCH - Duration::from_secs(1)),
            -1_000_000_000
        );
    }
}
