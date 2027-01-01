//! Cache-bypassing checksum read-back. The file is already flushed.

use super::{go_on_verifying, ContentHasher, VERIFY_CHUNK};
use crate::direct_io::{open_for_reading, AlignedBuffer, DirectFile};
use std::io::Read;
use std::path::Path;

/// A refused or incomplete direct read falls back to a full cached pass.
/// Cancellation must propagate instead, including during read-ahead.
fn read(file: &mut DirectFile, path: &Path, bytes: &mut [u8]) -> Result<Option<usize>, String> {
    go_on_verifying()?;
    crate::ops::record(crate::ops::Op::Read, path);
    Ok(file.read(bytes).ok())
}

pub(super) fn direct_hash(path: &Path) -> Result<Option<[u8; 32]>, String> {
    let Some(Ok(mut file)) = open_for_reading(path) else {
        return Ok(None);
    };
    let Ok(metadata) = file.metadata() else {
        return Ok(None);
    };
    let length = metadata.len();
    let mut hasher = ContentHasher::new();
    if length < VERIFY_CHUNK as u64 {
        // Ask for at least one byte past EOF, rounded to a sector. This
        // also detects growth without a second read on a sector boundary.
        let mut buffer = AlignedBuffer::new(length as usize + 1);
        if read(&mut file, path, buffer.as_mut_slice())? != Some(length as usize) {
            return Ok(None);
        }
        hasher.update(&buffer.as_slice()[..length as usize]);
        return Ok(Some(hasher.finish()));
    }

    // Split the original allocation into two aligned slots. Read on the
    // task thread while the hash pool consumes the previous slot in order.
    let mut buffer = AlignedBuffer::new(VERIFY_CHUNK);
    let (mut current, mut next) = buffer.as_mut_slice().split_at_mut(VERIFY_CHUNK / 2);
    let mut remaining = length;
    let mut received = read(&mut file, path, current)?;
    while let Some(n) = received {
        if n < current.len() {
            // A partial final sector cannot be followed by another direct
            // read. Only the exact expected tail establishes EOF.
            if remaining != n as u64 {
                return Ok(None);
            }
            hasher.update(&current[..n]);
            return Ok(Some(hasher.finish()));
        }
        let Some(rest) = remaining.checked_sub(n as u64) else {
            return Ok(None);
        };
        remaining = rest;
        received = hasher.update_while(current, || read(&mut file, path, next))?;
        std::mem::swap(&mut current, &mut next);
    }
    Ok(None)
}
