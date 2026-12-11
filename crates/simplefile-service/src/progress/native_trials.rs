//! Benchmark-only writers. All writes use the engine's owned, empty staging handle.
//! Publication, metadata, cancellation cleanup and retirement remain in the ordinary engine.
use std::fs::File;
use std::io::{self, Read, Seek, SeekFrom, Write};
use std::os::windows::fs::MetadataExt;
use std::os::windows::io::AsRawHandle;
use std::path::Path;
use sumafile_transfer::ops::{crash_point, Op};
use windows_sys::Win32::System::{Ioctl::*, IO::DeviceIoControl};

pub(super) fn selected(source: &File) -> Option<String> {
    let mode = std::env::var("SUMAFILE_NATIVE_TRIAL").ok()?;
    match mode.as_str() {
        "sparse"
            if source.metadata().ok()?.file_attributes()
                & windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_SPARSE_FILE
                != 0 =>
        {
            Some(mode)
        }
        "clone" => Some(mode),
        _ => None,
    }
}

fn control<I, O>(file: &File, code: u32, input: &[I], output: &mut [O]) -> (io::Result<()>, usize) {
    let mut got = 0;
    let ok = unsafe {
        DeviceIoControl(
            file.as_raw_handle().cast(),
            code,
            if input.is_empty() {
                std::ptr::null()
            } else {
                input.as_ptr().cast()
            },
            std::mem::size_of_val(input) as u32,
            if output.is_empty() {
                std::ptr::null_mut()
            } else {
                output.as_mut_ptr().cast()
            },
            std::mem::size_of_val(output) as u32,
            &mut got,
            std::ptr::null_mut(),
        )
    };
    (
        if ok != 0 {
            Ok(())
        } else {
            Err(io::Error::last_os_error())
        },
        got as usize,
    )
}

#[allow(clippy::too_many_arguments)]
pub(super) fn write(
    mode: &str,
    src: &mut File,
    dst: &mut File,
    path: &Path,
    length: u64,
    buffer_size: usize,
    mut progress: impl FnMut(u64, usize) -> io::Result<()>,
) -> io::Result<u64> {
    if length > i64::MAX as u64 || dst.metadata()?.len() != 0 {
        return Err(io::ErrorKind::InvalidInput.into());
    }
    if mode == "sparse" {
        crash_point(Op::Set, path);
        control::<u8, u8>(dst, FSCTL_SET_SPARSE, &[], &mut []).0?;
    }
    crash_point(Op::Set, path);
    dst.set_len(length)?;
    let mut offset = 0;
    let mut scratch = vec![0; buffer_size.clamp(1, 1024 * 1024)];
    while offset < length {
        progress(offset, 0)?;
        if mode == "clone" {
            // 64 KiB is a multiple of both ReFS cluster sizes. Copy the final partial cluster.
            let bytes = ((length - offset).min(16 * 1024 * 1024) / 65536) * 65536;
            if bytes == 0 {
                break;
            }
            let request = DUPLICATE_EXTENTS_DATA {
                FileHandle: src.as_raw_handle().cast(),
                SourceFileOffset: offset as i64,
                TargetFileOffset: offset as i64,
                ByteCount: bytes as i64,
            };
            progress(offset, bytes as usize)?;
            crash_point(Op::Write, path);
            control::<_, u8>(dst, FSCTL_DUPLICATE_EXTENTS_TO_FILE, &[request], &mut []).0?;
            offset += bytes;
            continue;
        }
        let request = FILE_ALLOCATED_RANGE_BUFFER {
            FileOffset: offset as i64,
            Length: (length - offset) as i64,
        };
        let mut ranges = [FILE_ALLOCATED_RANGE_BUFFER::default(); 64];
        let (status, returned) =
            control(src, FSCTL_QUERY_ALLOCATED_RANGES, &[request], &mut ranges);
        let more = status
            .as_ref()
            .is_err_and(|e| e.raw_os_error() == Some(234));
        if !more {
            status?;
        }
        let stride = std::mem::size_of::<FILE_ALLOCATED_RANGE_BUFFER>();
        if !returned.is_multiple_of(stride)
            || returned > std::mem::size_of_val(&ranges)
            || (more && returned == 0)
        {
            return Err(io::ErrorKind::InvalidData.into());
        }
        for range in &ranges[..returned / stride] {
            let start = u64::try_from(range.FileOffset).map_err(|_| io::ErrorKind::InvalidData)?;
            let size = u64::try_from(range.Length).map_err(|_| io::ErrorKind::InvalidData)?;
            let end = start
                .checked_add(size)
                .ok_or(io::ErrorKind::InvalidData)?
                .min(length);
            if end <= offset || start >= end {
                return Err(io::ErrorKind::InvalidData.into());
            }
            copy_range(
                src,
                dst,
                path,
                start.max(offset),
                end,
                &mut scratch,
                &mut progress,
            )?;
            offset = end;
        }
        if !more {
            offset = length;
            break;
        }
    }
    if offset < length {
        copy_range(src, dst, path, offset, length, &mut scratch, &mut progress)?;
    }
    Ok(length)
}

fn copy_range(
    src: &mut File,
    dst: &mut File,
    path: &Path,
    mut at: u64,
    end: u64,
    buf: &mut [u8],
    progress: &mut impl FnMut(u64, usize) -> io::Result<()>,
) -> io::Result<()> {
    src.seek(SeekFrom::Start(at))?;
    dst.seek(SeekFrom::Start(at))?;
    while at < end {
        let n = (end - at).min(buf.len() as u64) as usize;
        progress(at, n)?;
        src.read_exact(&mut buf[..n])?;
        crash_point(Op::Write, path);
        dst.write_all(&buf[..n])?;
        at += n as u64;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{Read, Seek, SeekFrom, Write};

    #[test]
    fn sparse_trial_preserves_holes_eof_and_independent_contents() {
        let root = super::super::bench::unique_root("native_sparse");
        std::fs::create_dir(&root).unwrap();
        let open = |p: &Path| {
            File::options()
                .create_new(true)
                .read(true)
                .write(true)
                .open(p)
                .unwrap()
        };
        let mut source = open(&root.join("source"));
        control::<u8, u8>(&source, FSCTL_SET_SPARSE, &[], &mut [])
            .0
            .unwrap();
        let length = 8 * 1024 * 1024 + 17;
        source.set_len(length).unwrap();
        source.write_all(b"begin").unwrap();
        source.seek(SeekFrom::End(-3)).unwrap();
        source.write_all(b"end").unwrap();
        let path = root.join("staging");
        let mut destination = open(&path);
        assert_eq!(
            write(
                "sparse",
                &mut source,
                &mut destination,
                &path,
                length,
                65536,
                |_, _| Ok(())
            )
            .unwrap(),
            length
        );
        assert!(
            destination.metadata().unwrap().file_attributes()
                & windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_SPARSE_FILE
                != 0
        );
        let hash = sumafile_transfer::staging::hash_file_contents;
        assert_eq!(hash(&mut source).unwrap(), hash(&mut destination).unwrap());
        destination.seek(SeekFrom::Start(0)).unwrap();
        destination.write_all(b"other").unwrap();
        source.seek(SeekFrom::Start(0)).unwrap();
        let mut head = [0; 5];
        source.read_exact(&mut head).unwrap();
        assert_eq!(&head, b"begin");
        drop((source, destination));
        std::fs::remove_dir_all(root).unwrap();
    }
}
