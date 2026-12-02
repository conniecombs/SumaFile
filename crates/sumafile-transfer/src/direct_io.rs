//! Reading and writing past the Windows cache.
//!
//! A handle opened with `FILE_FLAG_NO_BUFFERING` talks to the drive: what it
//! reads is what the drive holds, not what a write left in memory. Windows
//! asks three things of such a handle: the buffer starts on a sector
//! boundary, and every offset and every length is a whole number of sectors.
//! A read may ask for more than the file has left and is given what there
//! is.

use std::alloc::{alloc_zeroed, dealloc, Layout};
use std::fs::File;
use std::path::Path;
use std::ptr::NonNull;

/// The boundary buffers start on, and the unit their lengths are counted in.
/// Sectors are 512 or 4,096 bytes on the drives there are; a drive with
/// larger ones refuses the read, and the caller falls back to the cache.
pub const ALIGNMENT: usize = 4096;

/// A zeroed buffer that starts on an [`ALIGNMENT`] boundary.
pub struct AlignedBuffer {
    start: NonNull<u8>,
    layout: Layout,
}

// SAFETY: the buffer owns its memory and hands out slices under the usual
// borrow rules, as a `Vec<u8>` does.
unsafe impl Send for AlignedBuffer {}

impl AlignedBuffer {
    /// A buffer of at least `length` bytes, rounded up to whole sectors.
    pub fn new(length: usize) -> Self {
        let length = length.max(1).div_ceil(ALIGNMENT) * ALIGNMENT;
        let layout = Layout::from_size_align(length, ALIGNMENT).expect("a sector-aligned layout");
        // SAFETY: the layout has a size above zero.
        let start = unsafe { alloc_zeroed(layout) };
        let Some(start) = NonNull::new(start) else {
            std::alloc::handle_alloc_error(layout);
        };
        Self { start, layout }
    }

    pub fn len(&self) -> usize {
        self.layout.size()
    }

    pub fn is_empty(&self) -> bool {
        false
    }

    pub fn as_slice(&self) -> &[u8] {
        // SAFETY: `start` points at `layout.size()` initialised bytes that
        // live as long as `self`.
        unsafe { std::slice::from_raw_parts(self.start.as_ptr(), self.layout.size()) }
    }

    pub fn as_mut_slice(&mut self) -> &mut [u8] {
        // SAFETY: as in `as_slice`, and `&mut self` makes the borrow unique.
        unsafe { std::slice::from_raw_parts_mut(self.start.as_ptr(), self.layout.size()) }
    }
}

impl Drop for AlignedBuffer {
    fn drop(&mut self) {
        // SAFETY: allocated in `new` with this layout, and freed once.
        unsafe { dealloc(self.start.as_ptr(), self.layout) };
    }
}

/// Opens `path` for reading past the Windows cache. `None` elsewhere than on
/// Windows: there is no such handle to open.
#[cfg(windows)]
pub fn open_for_reading(path: &Path) -> Option<std::io::Result<File>> {
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_NO_BUFFERING, FILE_FLAG_SEQUENTIAL_SCAN,
    };
    crate::ops::record(crate::ops::Op::Open, path);
    Some(
        std::fs::OpenOptions::new()
            .read(true)
            .custom_flags(FILE_FLAG_NO_BUFFERING | FILE_FLAG_SEQUENTIAL_SCAN)
            .open(path),
    )
}

#[cfg(not(windows))]
pub fn open_for_reading(_path: &Path) -> Option<std::io::Result<File>> {
    None
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_buffer_starts_on_a_sector_boundary_and_holds_whole_sectors() {
        for asked in [0usize, 1, 4095, 4096, 4097, 1024 * 1024] {
            let mut buffer = AlignedBuffer::new(asked);
            assert_eq!(buffer.as_slice().as_ptr() as usize % ALIGNMENT, 0);
            assert!(buffer.len() >= asked.max(1));
            assert_eq!(buffer.len() % ALIGNMENT, 0);
            assert!(buffer.as_slice().iter().all(|byte| *byte == 0));
            buffer.as_mut_slice()[0] = 7;
            let last = buffer.len() - 1;
            buffer.as_mut_slice()[last] = 9;
            assert_eq!((buffer.as_slice()[0], buffer.as_slice()[last]), (7, 9));
        }
    }
}
