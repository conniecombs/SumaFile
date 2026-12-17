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
use std::io::{self, Read, Write};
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

/// A file opened past the Windows cache.
///
/// It reads and writes whole sectors only: from a position on a sector
/// boundary, a whole number of sectors, to or from a buffer that starts on
/// a boundary ([`AlignedBuffer`]). Windows refuses anything else, and so
/// does this type, before Windows is asked: a mistake then shows on every
/// system the tests run on, with one error.
pub struct DirectFile {
    file: File,
    position: u64,
    /// What a test says of the drive the file is on.
    #[cfg(any(test, feature = "test-support"))]
    faults: seam::Faults,
}

impl DirectFile {
    fn new(file: File, _path: &Path) -> Self {
        Self {
            file,
            position: 0,
            #[cfg(any(test, feature = "test-support"))]
            faults: seam::faults_of(_path),
        }
    }

    pub fn metadata(&self) -> io::Result<std::fs::Metadata> {
        self.file.metadata()
    }

    /// Compare a cache-bypassing handle with the original open file before
    /// reading or writing a range through this second handle.
    pub fn identity(&self) -> Option<crate::staging::FileIdentity> {
        crate::staging::open_file_identity(&self.file)
    }

    /// Goes to `position`, which is on a sector boundary: the next read or
    /// write is from there.
    pub fn seek_to(&mut self, position: u64) -> io::Result<()> {
        use std::io::{Seek, SeekFrom};
        if !position.is_multiple_of(ALIGNMENT as u64) {
            return Err(io::Error::new(
                io::ErrorKind::InvalidInput,
                "a file opened past the cache is read from a sector boundary",
            ));
        }
        self.file.seek(SeekFrom::Start(position))?;
        self.position = position;
        Ok(())
    }

    fn whole_sectors(&self, buffer: &[u8]) -> io::Result<()> {
        let sector = ALIGNMENT as u64;
        if !self.position.is_multiple_of(sector)
            || !buffer.len().is_multiple_of(ALIGNMENT)
            || !(buffer.as_ptr() as usize).is_multiple_of(ALIGNMENT)
        {
            return Err(io::Error::new(
                io::ErrorKind::InvalidInput,
                "a file opened past the cache takes whole sectors only",
            ));
        }
        Ok(())
    }
}

impl Read for DirectFile {
    fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        self.whole_sectors(buffer)?;
        // The handle is asked for the whole buffer, which is all it takes;
        // a test's short answer is the start of what came.
        #[cfg(any(test, feature = "test-support"))]
        let at_most = self.faults.cut_short(buffer.len());
        let read = self.file.read(buffer)?;
        #[cfg(any(test, feature = "test-support"))]
        let read = read.min(at_most);
        self.position += read as u64;
        Ok(read)
    }
}

impl Write for DirectFile {
    fn write(&mut self, buffer: &[u8]) -> io::Result<usize> {
        self.whole_sectors(buffer)?;
        #[cfg(any(test, feature = "test-support"))]
        if self.faults.refuses_this_write() {
            return Err(io::Error::new(
                io::ErrorKind::InvalidInput,
                "this drive's sectors are larger (a test says so)",
            ));
        }
        let written = self.file.write(buffer)?;
        self.position += written as u64;
        #[cfg(any(test, feature = "test-support"))]
        self.faults.wrote();
        Ok(written)
    }

    fn flush(&mut self) -> io::Result<()> {
        self.file.flush()
    }
}

/// Opens `path` for reading past the Windows cache. `None` elsewhere than on
/// Windows: there is no such handle to open.
pub fn open_for_reading(path: &Path) -> Option<io::Result<DirectFile>> {
    open(path, false)
}

/// Opens the file at `path`, which is there, for writing past the Windows
/// cache from its first byte on. `None` elsewhere than on Windows.
///
/// Such a handle writes whole sectors. What is left of a file's last sector
/// is written through an ordinary handle to the same file.
pub fn open_for_writing(path: &Path) -> Option<io::Result<DirectFile>> {
    let opened = open(path, true);
    #[cfg(any(test, feature = "test-support"))]
    if matches!(opened, Some(Ok(_))) {
        seam::wrote(path);
    }
    opened
}

fn open(path: &Path, writing: bool) -> Option<io::Result<DirectFile>> {
    #[cfg(any(test, feature = "test-support"))]
    if seam::refuses(path) {
        return Some(Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "this drive gives no handle past the cache (a test says so)",
        )));
    }
    Some(open_file(path, writing)?.map(|file| DirectFile::new(file, path)))
}

#[cfg(windows)]
fn open_file(path: &Path, writing: bool) -> Option<io::Result<File>> {
    use std::os::windows::fs::OpenOptionsExt;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_NO_BUFFERING, FILE_FLAG_SEQUENTIAL_SCAN,
    };
    crate::ops::record(crate::ops::Op::Open, path);
    Some(
        std::fs::OpenOptions::new()
            .read(!writing)
            .write(writing)
            .custom_flags(FILE_FLAG_NO_BUFFERING | FILE_FLAG_SEQUENTIAL_SCAN)
            .open(path),
    )
}

#[cfg(not(windows))]
fn open_file(_path: &Path, _writing: bool) -> Option<io::Result<File>> {
    // For a test: an ordinary file, held to the rules by `DirectFile`.
    #[cfg(any(test, feature = "test-support"))]
    if seam::allows(_path) {
        return Some(
            std::fs::OpenOptions::new()
                .read(!_writing)
                .write(_writing)
                .open(_path),
        );
    }
    None
}

/// What tests say about the drives they copy between.
#[cfg(any(test, feature = "test-support"))]
pub mod seam {
    use std::path::{Path, PathBuf};
    use std::sync::{Arc, Mutex, PoisonError};

    static ALLOWED: Mutex<Vec<PathBuf>> = Mutex::new(Vec::new());
    static REFUSED: Mutex<Vec<PathBuf>> = Mutex::new(Vec::new());
    static NO_WRITES: Mutex<Vec<(PathBuf, u64)>> = Mutex::new(Vec::new());
    static SHORT_READS: Mutex<Vec<(PathBuf, u64, usize)>> = Mutex::new(Vec::new());
    type Then = Arc<dyn Fn() + Send + Sync>;
    static AFTER_WRITES: Mutex<Vec<(PathBuf, u64, Then)>> = Mutex::new(Vec::new());
    static WRITTEN: Mutex<Vec<PathBuf>> = Mutex::new(Vec::new());

    fn add<T>(list: &Mutex<Vec<T>>, entry: T) {
        list.lock()
            .unwrap_or_else(PoisonError::into_inner)
            .push(entry);
    }

    fn under(list: &Mutex<Vec<PathBuf>>, path: &Path) -> bool {
        list.lock()
            .unwrap_or_else(PoisonError::into_inner)
            .iter()
            .any(|root| path.starts_with(root))
    }

    /// Files under `root` open past the cache on a system that has no such
    /// handle, as ordinary files held to the rules of one. On Windows they
    /// open past the cache anyway, and this changes nothing.
    pub fn allow_under(root: &Path) {
        add(&ALLOWED, root.to_path_buf());
    }

    /// No file under `root` opens past the cache, as on a drive that gives
    /// no such handle.
    pub fn refuse_under(root: &Path) {
        add(&REFUSED, root.to_path_buf());
    }

    /// A file under `root` opens for writing past the cache and then takes
    /// no write, as on a drive whose sectors are larger than
    /// [`super::ALIGNMENT`].
    pub fn refuse_writes_under(root: &Path) {
        refuse_writes_after(root, 0);
    }

    /// A file under `root` takes `writes` writes past the cache and refuses
    /// every one after: a drive that takes whole buffers and not the last,
    /// shorter one.
    pub fn refuse_writes_after(root: &Path, writes: u64) {
        add(&NO_WRITES, (root.to_path_buf(), writes));
    }

    /// Of a file under `root` that is read past the cache, the read after
    /// the first `reads` gives `bytes` bytes and no more, as a share may:
    /// less than was asked, and the file has not ended.
    pub fn cut_a_read_short_under(root: &Path, reads: u64, bytes: usize) {
        add(&SHORT_READS, (root.to_path_buf(), reads, bytes));
    }

    /// `then` is run when a file under `root` has taken `writes` writes
    /// past the cache: for what happens in the middle of a copy.
    pub fn after_writes_under(root: &Path, writes: u64, then: impl Fn() + Send + Sync + 'static) {
        add(&AFTER_WRITES, (root.to_path_buf(), writes, Arc::new(then)));
    }

    /// The files opened for writing past the cache since the process
    /// started.
    pub fn written_log() -> Vec<PathBuf> {
        WRITTEN
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .clone()
    }

    // Asked only where there is no such handle to open.
    #[cfg(not(windows))]
    pub(super) fn allows(path: &Path) -> bool {
        under(&ALLOWED, path)
    }

    pub(super) fn refuses(path: &Path) -> bool {
        under(&REFUSED, path)
    }

    pub(super) fn wrote(path: &Path) {
        add(&WRITTEN, path.to_path_buf());
    }

    /// What was said of the drive a file is on, as the file meets it.
    #[derive(Default)]
    pub(super) struct Faults {
        writes_taken: Option<u64>,
        short_read: Option<(u64, usize)>,
        after_writes: Option<(u64, Then)>,
        reads: u64,
        writes: u64,
    }

    pub(super) fn faults_of(path: &Path) -> Faults {
        fn of<T: Clone>(list: &Mutex<Vec<(PathBuf, u64, T)>>, path: &Path) -> Option<(u64, T)> {
            list.lock()
                .unwrap_or_else(PoisonError::into_inner)
                .iter()
                .rev()
                .find(|(root, ..)| path.starts_with(root))
                .map(|(_, count, what)| (*count, what.clone()))
        }
        Faults {
            writes_taken: NO_WRITES
                .lock()
                .unwrap_or_else(PoisonError::into_inner)
                .iter()
                .rev()
                .find(|(root, _)| path.starts_with(root))
                .map(|(_, writes)| *writes),
            short_read: of(&SHORT_READS, path),
            after_writes: of(&AFTER_WRITES, path),
            ..Faults::default()
        }
    }

    impl Faults {
        pub(super) fn refuses_this_write(&self) -> bool {
            self.writes_taken.is_some_and(|taken| self.writes >= taken)
        }

        pub(super) fn wrote(&mut self) {
            self.writes += 1;
            if let Some((_, then)) = self
                .after_writes
                .as_ref()
                .filter(|(writes, _)| *writes == self.writes)
            {
                then();
            }
        }

        /// How many bytes this read, which asks for `asked`, may answer.
        pub(super) fn cut_short(&mut self, asked: usize) -> usize {
            self.reads += 1;
            match self.short_read {
                Some((reads, bytes)) if self.reads == reads + 1 && bytes < asked => bytes,
                _ => asked,
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::ErrorKind;

    fn unique_root(name: &str) -> std::path::PathBuf {
        let root = std::env::temp_dir().join(format!(
            "sumafile_direct_{name}_{}_{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = std::fs::remove_dir_all(&root);
        std::fs::create_dir_all(&root).unwrap();
        root
    }

    /// Windows refuses a read or a write past the cache that is not whole
    /// sectors from a sector boundary into a buffer on one. The file refuses
    /// the same itself, so that a mistake shows wherever the tests run.
    #[test]
    fn a_file_opened_past_the_cache_takes_whole_sectors_only() {
        let root = unique_root("sectors");
        seam::allow_under(&root);
        let source = root.join("source.bin");
        std::fs::write(&source, vec![3u8; 5000]).unwrap();
        let mut two = AlignedBuffer::new(2 * ALIGNMENT);

        let mut file = open_for_reading(&source)
            .expect("a handle past the cache")
            .unwrap();
        let refused = |result: std::io::Result<usize>| result.unwrap_err().kind();
        assert_eq!(
            refused(file.read(&mut two.as_mut_slice()[..100])),
            ErrorKind::InvalidInput,
            "not a whole sector"
        );
        assert_eq!(
            refused(file.read(&mut two.as_mut_slice()[512..512 + ALIGNMENT])),
            ErrorKind::InvalidInput,
            "a buffer that starts on no boundary"
        );
        assert_eq!(
            file.read(&mut two.as_mut_slice()[..ALIGNMENT]).unwrap(),
            4096
        );
        // A read may ask for more than the file has left.
        assert_eq!(
            file.read(&mut two.as_mut_slice()[..ALIGNMENT]).unwrap(),
            904
        );
        assert!(two.as_slice()[..904].iter().all(|byte| *byte == 3));
        // After the last, partial sector the position is on no boundary.
        assert_eq!(
            refused(file.read(&mut two.as_mut_slice()[..ALIGNMENT])),
            ErrorKind::InvalidInput
        );

        let copy = root.join("copy.bin");
        std::fs::write(&copy, b"").unwrap();
        let mut file = open_for_writing(&copy)
            .expect("a handle past the cache")
            .unwrap();
        assert_eq!(
            refused(file.write(&two.as_slice()[..100])),
            ErrorKind::InvalidInput
        );
        two.as_mut_slice().fill(9);
        file.write_all(two.as_slice()).unwrap();
        drop(file);
        assert_eq!(std::fs::read(&copy).unwrap(), vec![9u8; 2 * ALIGNMENT]);
        assert!(seam::written_log().contains(&copy));
        std::fs::remove_dir_all(root).unwrap();
    }

    /// Some drives take no such handle (a share, a virtual drive). The
    /// caller then goes the ordinary way.
    #[test]
    fn a_drive_that_refuses_gives_no_handle_past_the_cache() {
        let root = unique_root("refused");
        seam::allow_under(&root);
        seam::refuse_under(&root);
        let file = root.join("file.bin");
        std::fs::write(&file, vec![1u8; ALIGNMENT]).unwrap();
        assert!(matches!(open_for_reading(&file), Some(Err(_))));
        assert!(matches!(open_for_writing(&file), Some(Err(_))));
        assert!(!seam::written_log().contains(&file));

        // A drive that takes the handle and then no write through it: one
        // with larger sectors than the buffers are counted in.
        let other = unique_root("no_writes");
        seam::allow_under(&other);
        seam::refuse_writes_under(&other);
        let file = other.join("file.bin");
        std::fs::write(&file, b"").unwrap();
        let mut handle = open_for_writing(&file).expect("a handle").unwrap();
        let buffer = AlignedBuffer::new(ALIGNMENT);
        assert!(handle.write(buffer.as_slice()).is_err());
        drop(handle);
        assert_eq!(std::fs::metadata(&file).unwrap().len(), 0);
        std::fs::remove_dir_all(root).unwrap();
        std::fs::remove_dir_all(other).unwrap();
    }

    /// Elsewhere than on Windows there is no such handle, and nothing
    /// pretends there is one unless a test asks for it.
    #[cfg(not(windows))]
    #[test]
    fn without_windows_there_is_no_handle_past_the_cache() {
        let root = unique_root("none");
        let file = root.join("file.bin");
        std::fs::write(&file, b"x").unwrap();
        assert!(open_for_reading(&file).is_none());
        assert!(open_for_writing(&file).is_none());
        std::fs::remove_dir_all(root).unwrap();
    }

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
