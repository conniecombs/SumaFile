//! A large file that stops is continued, not copied again.
//!
//! A file of [`RESUMABLE_FROM`] bytes or more keeps a record of its own
//! beside its partial file ([`crate::journal`], version 3). The record's first
//! line names the file and its source ([`Header`]); every later line is a
//! checkpoint: the first `at` bytes of the partial file are on the drive. A
//! checkpoint is written only after the partial file was flushed, so what it
//! says holds after a power loss as well.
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
