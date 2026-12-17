//! Bounded streaming for built-in ZIP and tar extraction. A checked entry
//! is published by exclusive rename only after the decoder reaches EOF.

use super::engine::{EngineContext, CANCELLED_MESSAGE};
use super::extract::ArchiveStaging;
use super::path::ensure_extract_path_within_destination;
use std::io::{Read, Write};
use std::path::Path;
use std::time::{Duration, Instant};

pub(super) struct CancellableReader<'a, R> {
    pub inner: R,
    pub ctx: &'a EngineContext<'a>,
}

impl<R: Read> Read for CancellableReader<'_, R> {
    fn read(&mut self, buffer: &mut [u8]) -> std::io::Result<usize> {
        if self.ctx.is_cancelled() {
            return Err(std::io::Error::other(CANCELLED_MESSAGE));
        }
        self.inner.read(buffer)
    }
}

pub(super) struct ArchiveMeter<'a> {
    ctx: &'a EngineContext<'a>,
    done: u64,
    total: u64,
    updated: Option<Instant>,
    buffer: Vec<u8>,
}

impl<'a> ArchiveMeter<'a> {
    pub fn new(ctx: &'a EngineContext<'a>, total: u64) -> Self {
        Self {
            ctx,
            done: 0,
            total,
            updated: None,
            buffer: vec![0; 128 * 1024],
        }
    }

    pub fn is_cancelled(&self) -> bool {
        self.ctx.is_cancelled()
    }

    pub fn advance(&mut self, bytes: u64, name: &str) -> Result<(), String> {
        let first_data = self.done == 0 && bytes > 0;
        self.done = self.done.saturating_add(bytes);
        if first_data
            || self
                .updated
                .is_none_or(|last| last.elapsed() >= Duration::from_millis(80))
            || (self.total != 0 && self.done == self.total && bytes != 0)
        {
            self.updated = Some(Instant::now());
            self.ctx.report(self.done, self.total, Some(name));
        }
        self.ctx.check_cancelled()
    }

    pub fn extract(
        &mut self,
        staging: &ArchiveStaging,
        dest: &Path,
        out: &Path,
        expected: u64,
        reader: &mut impl Read,
        set_times: impl FnOnce(&Path),
    ) -> Result<(), String> {
        self.ctx.check_cancelled()?;
        let name = out.file_name().unwrap_or_default().to_string_lossy();
        let relative = Path::new("pending");
        let stage = staging.path().join(relative);
        let mut file = std::fs::File::create_new(&stage)
            .map_err(|e| format!("Failed to stage {name}: {e}"))?;
        let mut left = expected;
        loop {
            self.ctx.check_cancelled()?;
            let read = reader
                .read(&mut self.buffer)
                .map_err(|e| format!("Failed to decode {name}: {e}"))?;
            if read == 0 {
                break;
            }
            left = left
                .checked_sub(read as u64)
                .ok_or_else(|| format!("The size of {name} exceeds its archive header"))?;
            file.write_all(&self.buffer[..read])
                .map_err(|e| format!("Failed to write {name}: {e}"))?;
            self.advance(read as u64, &name)?;
        }
        if left != 0 {
            return Err(format!("The archive ended before {name} was complete"));
        }
        file.flush()
            .map_err(|e| format!("Failed to finish {name}: {e}"))?;
        drop(file);
        set_times(&stage);
        self.ctx.check_cancelled()?;
        ensure_extract_path_within_destination(dest, out)?;
        super::extract::ensure_no_link_ancestors(dest, out)?;
        staging.move_entry(relative, out)
    }
}
