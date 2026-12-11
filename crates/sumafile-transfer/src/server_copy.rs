//! Copies inside one file server, done by the server.
//!
//! A copy between two folders of a NAS normally brings every byte to this
//! PC and sends it back. SMB lets a client ask instead: "copy these ranges
//! of the file I have open here into the file I have open there"
//! (`FSCTL_SRV_COPYCHUNK`). The bytes then never leave the server. It is
//! what Windows' own copy does between two paths on one server.
//!
//! The client first asks the server for a key that names its open source
//! file, then sends requests on the destination's handle, each with that
//! key and a list of ranges. A server answers how many bytes it wrote.

use std::fs::File;
use std::io;

/// The longest range of one request's list that servers take by default.
pub const CHUNK: u64 = 1024 * 1024;

/// How many ranges servers take in one request by default: 16 MiB a request.
pub const CHUNKS_PER_REQUEST: usize = 16;

/// The key by which a server knows a source file a client has open.
pub type Key = [u8; 24];

/// One range to copy: `length` bytes at `offset`, to the same offset of the
/// destination.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Chunk {
    pub offset: u64,
    pub length: u32,
}

/// A file server that copies between two of its own files.
///
/// The file service has the real one ([`windows`]). The engine's tests have
/// one that copies as a server would, and refuses when a test says so.
pub trait Server: Send + Sync {
    /// The key that names `source`, which is open for reading, to its
    /// server.
    fn key(&self, source: &File) -> io::Result<Key>;

    /// Has the server copy `chunks` of the file `key` names into
    /// `destination`, which is open for writing on the same server. Answers
    /// the bytes the server says it wrote.
    fn copy(&self, destination: &File, key: &Key, chunks: &[Chunk]) -> io::Result<u64>;
}

/// The ranges of one request for the bytes from `from` up to `to`: at most
/// `at_most` of them, each of [`CHUNK`] bytes but the last. Empty when
/// nothing is left.
pub fn chunks(from: u64, to: u64, at_most: usize) -> Vec<Chunk> {
    chunks_with_limit(from, to, at_most, CHUNK)
}

/// Construct a request using the size negotiated for this share pair.
pub fn chunks_with_limit(from: u64, to: u64, at_most: usize, range_bytes: u64) -> Vec<Chunk> {
    let mut list = Vec::with_capacity(at_most.min(CHUNKS_PER_REQUEST));
    let mut offset = from;
    while offset < to && list.len() < at_most {
        let length = range_bytes.clamp(1, CHUNK).min(to - offset);
        list.push(Chunk {
            offset,
            length: length as u32,
        });
        offset += length;
    }
    list
}

/// The bytes of a request, as the server reads them (`SRV_COPYCHUNK_COPY`):
/// the key, the number of ranges, four bytes that are zero, and for each
/// range its offset in the source, its offset in the destination, its
/// length and four bytes that are zero. Numbers are little-endian.
pub fn request_bytes(key: &Key, chunks: &[Chunk]) -> Vec<u8> {
    let mut bytes = Vec::with_capacity(32 + 24 * chunks.len());
    bytes.extend_from_slice(key);
    bytes.extend_from_slice(&(chunks.len() as u32).to_le_bytes());
    bytes.extend_from_slice(&0u32.to_le_bytes());
    for chunk in chunks {
        bytes.extend_from_slice(&chunk.offset.to_le_bytes());
        bytes.extend_from_slice(&chunk.offset.to_le_bytes());
        bytes.extend_from_slice(&chunk.length.to_le_bytes());
        bytes.extend_from_slice(&0u32.to_le_bytes());
    }
    bytes
}

/// The bytes a server says it wrote, from its answer to a request
/// (`SRV_COPYCHUNK_RESPONSE`: ranges written, bytes of the last range
/// written, bytes written in all). `None` for an answer that is too short.
pub fn bytes_written(answer: &[u8]) -> Option<u64> {
    let total = answer.get(8..12)?;
    Some(u64::from(u32::from_le_bytes(total.try_into().ok()?)))
}

/// The file server `path` is on, in lower case: `nas` for
/// `\\NAS\media\Films`. `None` for a path on a drive of this PC.
///
/// `leads_to` says where a drive letter leads when it is mapped to a share
/// (`Z:\` to `\\nas\media`), and `None` for any other letter.
pub fn server_of(path: &str, leads_to: &dyn Fn(&str) -> Option<String>) -> Option<String> {
    fn of_share(path: &str) -> Option<String> {
        let path = path.replace('/', "\\");
        let rest = match path.strip_prefix(r"\\?\") {
            Some(verbatim) => {
                let start = verbatim.get(..4)?;
                if !start.eq_ignore_ascii_case(r"UNC\") {
                    return None;
                }
                &verbatim[4..]
            }
            None => path.strip_prefix(r"\\")?,
        };
        let mut parts = rest.split('\\').filter(|part| !part.is_empty());
        let (server, _share) = (parts.next()?, parts.next()?);
        Some(server.to_lowercase())
    }
    if let Some(server) = of_share(path) {
        return Some(server);
    }
    let plain = path.strip_prefix(r"\\?\").unwrap_or(path);
    let bytes = plain.as_bytes();
    if bytes.len() < 2 || !bytes[0].is_ascii_alphabetic() || bytes[1] != b':' {
        return None;
    }
    let letter = format!(r"{}:\", bytes[0].to_ascii_uppercase() as char);
    of_share(&leads_to(&letter)?)
}

/// The file servers of Windows' network, reached through the handles of
/// their files. `None` elsewhere than on Windows.
pub fn windows() -> Option<&'static dyn Server> {
    #[cfg(windows)]
    {
        Some(&smb::Smb)
    }
    #[cfg(not(windows))]
    {
        None
    }
}

#[cfg(windows)]
mod smb {
    use super::{Chunk, Key, Server};
    use std::fs::File;
    use std::io;
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Wdk::Storage::FileSystem::NtFsControlFile;
    use windows_sys::Win32::Foundation::RtlNtStatusToDosError;
    use windows_sys::Win32::System::IO::IO_STATUS_BLOCK;

    /// `FSCTL_SRV_REQUEST_RESUME_KEY`: asked of the source's handle.
    const REQUEST_RESUME_KEY: u32 = 0x0014_0078;
    /// `FSCTL_SRV_COPYCHUNK_WRITE`: asked of the destination's handle, which
    /// needs no more than the right to write.
    const COPYCHUNK_WRITE: u32 = 0x0014_80F2;
    /// `STATUS_PENDING`: the request goes on after the call. Not answered
    /// for a handle opened as `std` opens files.
    const PENDING: i32 = 0x103;

    pub(super) struct Smb;

    /// Asks the file system `file` is on, which for a file on a share is the
    /// network's, and answers how many bytes of `output` it filled.
    ///
    /// Through `NtFsControlFile`, not `DeviceIoControl`: that one sends a
    /// code to the file system only when the code carries the device type
    /// of a disk file system. These carry the network file system's, and
    /// would go out as requests to a device, which Windows answers with
    /// "Incorrect function".
    fn control(file: &File, code: u32, input: &[u8], output: &mut [u8]) -> io::Result<usize> {
        let mut answered = IO_STATUS_BLOCK::default();
        // SAFETY: the handle is open for the life of `file`; the two buffers
        // are valid for the lengths given, and `answered` outlives the
        // call, which is over when it returns: the handle is one that waits.
        let status = unsafe {
            NtFsControlFile(
                file.as_raw_handle() as _,
                std::ptr::null_mut(),
                None,
                std::ptr::null(),
                &mut answered,
                code,
                if input.is_empty() {
                    std::ptr::null()
                } else {
                    input.as_ptr().cast()
                },
                input.len() as u32,
                output.as_mut_ptr().cast(),
                output.len() as u32,
            )
        };
        if status == PENDING {
            return Err(io::Error::other(
                "the file is open for requests that are not waited for",
            ));
        }
        if status < 0 {
            // SAFETY: a function of a number.
            let code = unsafe { RtlNtStatusToDosError(status) };
            return Err(io::Error::from_raw_os_error(code as i32));
        }
        Ok(answered.Information)
    }

    impl Server for Smb {
        fn key(&self, source: &File) -> io::Result<Key> {
            // The key, then the length of a context and the context, which
            // this client has no use for.
            let mut answer = [0u8; 64];
            let returned = control(source, REQUEST_RESUME_KEY, &[], &mut answer)?;
            if returned < 24 {
                return Err(io::Error::new(
                    io::ErrorKind::InvalidData,
                    "the server's key for the source is too short",
                ));
            }
            let mut key = [0u8; 24];
            key.copy_from_slice(&answer[..24]);
            Ok(key)
        }

        fn copy(&self, destination: &File, key: &Key, chunks: &[Chunk]) -> io::Result<u64> {
            let request = super::request_bytes(key, chunks);
            let mut answer = [0u8; 12];
            let returned = control(destination, COPYCHUNK_WRITE, &request, &mut answer)?;
            let written =
                super::bytes_written(&answer[..returned.min(answer.len())]).ok_or_else(|| {
                    io::Error::new(
                        io::ErrorKind::InvalidData,
                        "the server's answer to a copy is too short",
                    )
                })?;
            #[cfg(any(test, feature = "test-support"))]
            super::seam::copied(written);
            Ok(written)
        }
    }
}

/// What tests ask about the servers of the network.
#[cfg(any(test, feature = "test-support"))]
pub mod seam {
    use std::sync::atomic::{AtomicU64, Ordering};

    static COPIED: AtomicU64 = AtomicU64::new(0);

    /// The bytes real servers said they copied since the process started:
    /// for a test on a real share to see that the server did the copying.
    pub fn bytes_copied_by_servers() -> u64 {
        COPIED.load(Ordering::Relaxed)
    }

    #[cfg_attr(not(windows), allow(dead_code))]
    pub(super) fn copied(bytes: u64) {
        COPIED.fetch_add(bytes, Ordering::Relaxed);
    }

    /// The share a test is to copy on: the folder `SUMAFILE_SMB_SHARE`
    /// names (`\\localhost\sumafile-test`), which CI makes of one of the
    /// runner's own folders. `None` where no share was made: the test then
    /// has nothing to ask, and passes.
    pub fn share() -> Option<std::path::PathBuf> {
        std::env::var_os("SUMAFILE_SMB_SHARE")
            .filter(|share| !share.is_empty())
            .map(std::path::PathBuf::from)
    }
}

/// Whether `error` is a server's answer that refused a copy request. Such an
/// answer ends the request: nothing the server does for it comes later. A
/// connection that failed does not end it, as the request may still be
/// carried out. The codes are the Windows error codes `Smb::copy` gives for
/// the server's status; on other systems only the test servers answer.
pub fn is_refusal(error: &io::Error) -> bool {
    const REFUSALS: [i32; 6] = [
        1,   // ERROR_INVALID_FUNCTION: STATUS_INVALID_DEVICE_REQUEST, STATUS_NOT_IMPLEMENTED
        2,   // ERROR_FILE_NOT_FOUND: a key the server does not know
        5,   // ERROR_ACCESS_DENIED
        50,  // ERROR_NOT_SUPPORTED
        87,  // ERROR_INVALID_PARAMETER: beyond its limits
        120, // ERROR_CALL_NOT_IMPLEMENTED
    ];
    error.kind() == io::ErrorKind::Unsupported
        || error
            .raw_os_error()
            .is_some_and(|code| REFUSALS.contains(&code))
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A server's answer that refuses a request ends it; a connection that
    /// failed does not, as the request may still be carried out later.
    #[test]
    fn a_refusal_is_told_from_a_connection_that_failed() {
        assert!(is_refusal(&io::Error::from(io::ErrorKind::Unsupported)));
        for code in [1, 2, 5, 50, 87, 120] {
            assert!(is_refusal(&io::Error::from_raw_os_error(code)), "{code}");
        }
        for code in [59, 64, 121, 1231, 1236] {
            assert!(!is_refusal(&io::Error::from_raw_os_error(code)), "{code}");
        }
        for kind in [
            io::ErrorKind::ConnectionReset,
            io::ErrorKind::TimedOut,
            io::ErrorKind::InvalidData,
        ] {
            assert!(!is_refusal(&io::Error::from(kind)), "{kind:?}");
        }
        assert!(!is_refusal(&io::Error::other("pending")));
    }

    /// On a real share, Windows' own file server copies ranges between two
    /// of its files when asked as this module asks: the key of the source,
    /// then a request on the destination. Run where `SUMAFILE_SMB_SHARE`
    /// names a share (CI makes one).
    #[cfg(windows)]
    #[test]
    fn a_real_server_copies_ranges_between_two_of_its_files() {
        use std::io::Write;
        let Some(share) = seam::share() else {
            return;
        };
        let folder = share.join(format!("server-copy-{}", std::process::id()));
        std::fs::create_dir_all(&folder).unwrap();
        let bytes: Vec<u8> = (0..3 * CHUNK as usize + 4321)
            .map(|at| (at * 31 % 251) as u8)
            .collect();
        let (from, to) = (folder.join("source.bin"), folder.join("copy.bin"));
        std::fs::File::create(&from)
            .and_then(|mut file| file.write_all(&bytes))
            .unwrap();
        let source = std::fs::File::open(&from).unwrap();
        let destination = std::fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&to)
            .unwrap();
        let server = windows().expect("Windows has file servers");
        let before = seam::bytes_copied_by_servers();

        let key = server.key(&source).expect("the server names the source");
        let mut at = 0u64;
        while at < bytes.len() as u64 {
            let ranges = chunks(at, bytes.len() as u64, CHUNKS_PER_REQUEST);
            let asked: u64 = ranges.iter().map(|range| u64::from(range.length)).sum();
            assert_eq!(server.copy(&destination, &key, &ranges).unwrap(), asked);
            at += asked;
        }
        // Windows knows the length of a file its server has just written,
        // asked through the handle the requests went through. The engine
        // checks a server's word by it, so a Windows that answers the
        // length it knew before must show here.
        let known = destination.metadata().unwrap().len();
        println!(
            "the length Windows knows of after the server's copy: {known} of {}",
            bytes.len()
        );
        assert_eq!(
            known,
            bytes.len() as u64,
            "Windows does not know what its server wrote"
        );
        drop(destination);

        assert_eq!(seam::bytes_copied_by_servers() - before, bytes.len() as u64);
        assert!(std::fs::read(&to).unwrap() == bytes, "the copy differs");
        // The same server is the server of both paths.
        let none = |_: &str| None;
        let server_of = |path: &std::path::Path| server_of(&path.to_string_lossy(), &none);
        assert!(server_of(&from).is_some() && server_of(&from) == server_of(&to));
        // A share does not give up a folder with a file still open in it.
        drop(source);
        std::fs::remove_dir_all(folder).unwrap();
    }

    /// A request takes ranges of a megabyte, sixteen at most: what servers
    /// take by default. The ranges follow each other and end where the file
    /// ends.
    #[test]
    fn a_request_asks_for_sixteen_megabytes_in_ranges_of_one() {
        let whole = chunks(0, 40 * CHUNK + 5, CHUNKS_PER_REQUEST);
        assert_eq!(whole.len(), 16);
        assert_eq!(
            whole[0],
            Chunk {
                offset: 0,
                length: CHUNK as u32
            }
        );
        assert_eq!(
            whole[15],
            Chunk {
                offset: 15 * CHUNK,
                length: CHUNK as u32
            }
        );

        // The end of the file: full ranges, then what is left.
        let end = chunks(38 * CHUNK, 40 * CHUNK + 5, CHUNKS_PER_REQUEST);
        assert_eq!(
            end,
            vec![
                Chunk {
                    offset: 38 * CHUNK,
                    length: CHUNK as u32
                },
                Chunk {
                    offset: 39 * CHUNK,
                    length: CHUNK as u32
                },
                Chunk {
                    offset: 40 * CHUNK,
                    length: 5
                },
            ]
        );
        // From the middle of a range, as after a file that is continued.
        let odd = chunks(CHUNK + 7, 3 * CHUNK, 2);
        assert_eq!(
            odd,
            vec![
                Chunk {
                    offset: CHUNK + 7,
                    length: CHUNK as u32
                },
                Chunk {
                    offset: 2 * CHUNK + 7,
                    length: (CHUNK - 7) as u32
                },
            ]
        );
        assert!(chunks(10, 10, CHUNKS_PER_REQUEST).is_empty());
        assert!(chunks(11, 10, CHUNKS_PER_REQUEST).is_empty());
        assert_eq!(
            chunks(0, 100, 1),
            vec![Chunk {
                offset: 0,
                length: 100
            }]
        );

        // Request after request, every byte is asked for once.
        let (mut at, to, mut asked) = (3u64, 37 * CHUNK + 1234, 0u64);
        while at < to {
            let list = chunks(at, to, CHUNKS_PER_REQUEST);
            for chunk in &list {
                assert_eq!(chunk.offset, at);
                assert!(u64::from(chunk.length) <= CHUNK && chunk.length > 0);
                at += u64::from(chunk.length);
                asked += u64::from(chunk.length);
            }
        }
        assert_eq!((at, asked), (to, to - 3));
    }

    /// The request as the protocol writes it: 32 bytes, then 24 for each
    /// range, every number with its low byte first.
    #[test]
    fn a_request_is_written_as_the_protocol_says() {
        let key: Key = std::array::from_fn(|index| index as u8 + 1);
        let request = request_bytes(
            &key,
            &[
                Chunk {
                    offset: 0x0102_0304_0506_0708,
                    length: 0x000F_4240,
                },
                Chunk {
                    offset: 5,
                    length: 7,
                },
            ],
        );

        assert_eq!(request.len(), 32 + 2 * 24);
        assert_eq!(&request[..24], &key);
        assert_eq!(&request[24..28], &[2, 0, 0, 0], "two ranges");
        assert_eq!(&request[28..32], &[0, 0, 0, 0]);
        let first = &request[32..56];
        assert_eq!(&first[..8], &[8, 7, 6, 5, 4, 3, 2, 1], "where it is read");
        assert_eq!(
            &first[8..16],
            &[8, 7, 6, 5, 4, 3, 2, 1],
            "where it is written"
        );
        assert_eq!(&first[16..20], &[0x40, 0x42, 0x0F, 0], "how much");
        assert_eq!(&first[20..24], &[0, 0, 0, 0]);
        let second = &request[56..80];
        assert_eq!(second[0], 5);
        assert_eq!(second[8], 5);
        assert_eq!(second[16], 7);
        assert_eq!(request_bytes(&key, &[]).len(), 32);
    }

    #[test]
    fn the_answer_says_how_many_bytes_were_written() {
        // Ranges written, bytes of the last range, bytes in all.
        let answer = [16, 0, 0, 0, 0, 0, 16, 0, 0x34, 0x12, 0, 1];
        assert_eq!(bytes_written(&answer), Some(0x0100_1234));
        assert_eq!(bytes_written(&answer[..11]), None);
        assert_eq!(bytes_written(&[]), None);
    }

    /// Two paths are on one server when the server's name is the same,
    /// however the paths are written. A mapped letter is on the server it
    /// leads to; a drive of this PC is on none.
    #[test]
    fn a_path_is_on_the_server_its_share_is_on() {
        let mapped = |letter: &str| match letter {
            r"Z:\" => Some(r"\\NAS\media".to_string()),
            r"Y:\" => Some(r"\\backup\store\deep\".to_string()),
            _ => None,
        };
        for (path, server) in [
            (r"\\nas\media\Films\a.mkv", Some("nas")),
            (r"\\NAS\Media", Some("nas")),
            (r"//nas/media/Films", Some("nas")),
            (r"\\?\UNC\Nas\media\Films\a.mkv", Some("nas")),
            (r"\\?\unc\nas\media", Some("nas")),
            (r"\\192.168.1.20\media\a", Some("192.168.1.20")),
            (r"Z:\Films\a.mkv", Some("nas")),
            (r"z:\Films", Some("nas")),
            (r"\\?\Z:\Films", Some("nas")),
            (r"Y:\x", Some("backup")),
            (r"C:\Users\a", None),
            (r"\\?\C:\Users\a", None),
            (r"\\nas", None),
            (r"\\", None),
            (r"relative\path", None),
            ("", None),
        ] {
            assert_eq!(server_of(path, &mapped).as_deref(), server, "{path}");
        }
    }
}
