//! What a duplicate scan reads of a file: its two ends, or all of it.
//!
//! The hash is BLAKE3 (`sumafile_transfer::staging::ContentHasher`), which
//! takes a piece of 128 KiB or more on several cores. Reads are 1 MiB.

use super::Ctx;
use std::fs::File;
use std::io::{self, Read, Seek, SeekFrom};
use std::path::Path;
use std::sync::atomic::Ordering;
use sumafile_transfer::staging::ContentHasher;

const READ_BYTES: usize = 1024 * 1024;

/// What tells two files of one size apart before all of them is read.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub(super) enum Key {
    /// The hash of all of the file: a file no larger than its two ends.
    Whole([u8; 32]),
    /// The hash of its first and its last `ends` bytes.
    Ends([u8; 32]),
}

/// The quick look at a file of `size` bytes: all of it when its two ends
/// would cover it, so that it is read once, and its two ends otherwise.
pub(super) fn quick(path: &Path, size: u64, ends: u64, ctx: &Ctx) -> io::Result<Key> {
    if size <= ends.saturating_mul(2) {
        return whole(path, ctx).map(Key::Whole);
    }
    let mut file = open(path, ctx)?;
    let mut hasher = ContentHasher::new();
    let mut buffer = vec![0u8; READ_BYTES.min(usize::try_from(ends).unwrap_or(READ_BYTES))];
    take(&mut file, ends, &mut buffer, &mut hasher, ctx)?;
    file.seek(SeekFrom::Start(size - ends))?;
    take(&mut file, ends, &mut buffer, &mut hasher, ctx)?;
    Ok(Key::Ends(hasher.finish()))
}

/// The hash of all of a file.
pub(super) fn whole(path: &Path, ctx: &Ctx) -> io::Result<[u8; 32]> {
    whole_open(&mut open(path, ctx)?, ctx)
}

pub(super) fn matches(path: &Path, hash: &str, ctx: &Ctx) -> io::Result<bool> {
    matches_open(&mut open(path, ctx)?, hash, ctx)
}

pub(super) fn matches_open(file: &mut File, hash: &str, ctx: &Ctx) -> io::Result<bool> {
    if let Some(expected) = hash.strip_prefix("sha256:") {
        return Ok(crate::cleanup::sha256_open(file, ctx.cancel)? == expected);
    }
    Ok(crate::utils::hex_encode(whole_open(file, ctx)?) == hash)
}

/// Hash the handle that will remain open through the duplicate action.
pub(super) fn whole_open(file: &mut File, ctx: &Ctx) -> io::Result<[u8; 32]> {
    let mut hasher = ContentHasher::new();
    let mut buffer = vec![0u8; READ_BYTES];
    loop {
        if ctx.cancel.load(Ordering::Relaxed) {
            return Err(io::Error::new(io::ErrorKind::Interrupted, "cancelled"));
        }
        let read = file.read(&mut buffer)?;
        if read == 0 {
            break;
        }
        hasher.update(&buffer[..read]);
    }
    Ok(hasher.finish())
}

fn open(path: &Path, ctx: &Ctx) -> io::Result<File> {
    ctx.wait_as_a_share_would();
    ctx.opens.fetch_add(1, Ordering::Relaxed);
    File::open(path)
}

/// Hashes up to `count` bytes from where the file is.
fn take(
    file: &mut File,
    count: u64,
    buffer: &mut [u8],
    hasher: &mut ContentHasher,
    ctx: &Ctx,
) -> io::Result<()> {
    let mut left = count;
    while left > 0 {
        if ctx.cancel.load(Ordering::Relaxed) {
            return Err(io::Error::new(io::ErrorKind::Interrupted, "cancelled"));
        }
        let most = usize::try_from(left)
            .unwrap_or(usize::MAX)
            .min(buffer.len());
        let read = file.read(&mut buffer[..most])?;
        if read == 0 {
            break;
        }
        hasher.update(&buffer[..read]);
        left -= read as u64;
    }
    Ok(())
}
