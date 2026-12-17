//! Recycle Bin receipts and rollback for local and downloaded files.
//! The UI and plugins use the same Windows record parser and matching rules.
use std::fs;
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

/// What a Replace notes of the file it sends to the Recycle Bin, so that the
/// bin's item of that file can be told from any other of the same name: one
/// the user deleted last month, or one an earlier Replace sent there.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Receipt {
    /// The moment before the file was sent.
    pub since: SystemTime,
    /// The file's length.
    pub size: u64,
}

/// How far the time in a bin item's record may lie before the moment its
/// file was sent: the two come from one clock, read through two calls.
const RECEIPT_SLACK: Duration = Duration::from_secs(2);

impl Receipt {
    fn is_for(&self, item: &RecycleInfo) -> bool {
        item.size == self.size
            && item
                .deleted
                .checked_add(RECEIPT_SLACK)
                .is_some_and(|deleted| deleted >= self.since)
    }
}

/// Sends the file a transfer is about to replace to the Recycle Bin, and
/// sees that the bin holds it. After `Ok` nothing is under `path`.
///
/// A file the bin refuses (too large for it) is an error and stays where it
/// is. So is a file that is gone and not in the bin: on a drive whose bin is
/// turned off, the system deletes for good and reports nothing. The error
/// then says so; [`keeps_files`] is how a caller avoids it.
pub fn recycle_replaced(path: &Path) -> Result<Receipt, String> {
    let meta =
        fs::symlink_metadata(path).map_err(|error| format!("{}: {error}", path.display()))?;
    if !meta.is_file() || meta.file_type().is_symlink() {
        return Err(format!("{} is no longer a regular file", path.display()));
    }
    let size = meta.len();
    let receipt = Receipt {
        since: SystemTime::now(),
        size,
    };
    crate::ops::crash_point(crate::ops::Op::Delete, path);
    trash::delete(path).map_err(|error| format!("{}: {error}", path.display()))?;
    match fs::symlink_metadata(path) {
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
        _ => {
            return Err(format!(
                "{}: the Recycle Bin did not take the file",
                path.display()
            ))
        }
    }
    if !bin_holds(&bins_of(path), path, &receipt) {
        return Err(format!(
            "{}: the file was deleted and is not in the Recycle Bin; the bin of its drive keeps no files",
            path.display()
        ));
    }
    Ok(receipt)
}

/// Whether the Recycle Bin of the drive `folder` is on keeps the files sent
/// to it. A drive whose bin is turned off, and a letter that stands for a
/// folder of another drive, delete for good instead, without a word.
///
/// Found out by sending the bin a small file made for it in `folder`, which
/// is taken out of the bin again: what the bin does is the only thing that
/// says what it does. Slow enough that a caller asks once for a drive.
#[cfg(windows)]
pub fn keeps_files(folder: &Path) -> bool {
    static CHECKS: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    let check = folder.join(format!(
        ".sumafile-recycle-check-{}-{}.tmp",
        std::process::id(),
        CHECKS.fetch_add(1, std::sync::atomic::Ordering::Relaxed)
    ));
    // Do not truncate an existing file that happens to have the probe's name.
    crate::ops::crash_point(crate::ops::Op::Open, &check);
    let Ok(file) = fs::File::create_new(&check) else {
        return false;
    };
    let identity = crate::staging::open_file_identity(&file);
    drop(file);
    let Some(identity) = identity else {
        return false;
    };
    if crate::staging::file_identity(&check).ok() != Some(identity) {
        return false;
    }
    match recycle_replaced(&check) {
        Ok(receipt) => {
            let _ = discard_replaced_from_roots(&bins_of(&check), &check, &receipt);
            true
        }
        Err(_) => {
            if crate::staging::file_identity(&check).ok() == Some(identity) {
                crate::ops::crash_point(crate::ops::Op::Delete, &check);
                let _ = fs::remove_file(&check);
            }
            false
        }
    }
}

/// Elsewhere than on Windows there is no Recycle Bin of this kind.
#[cfg(not(windows))]
pub fn keeps_files(_folder: &Path) -> bool {
    false
}

/// Puts the file that [`recycle_replaced`] took from `original` back under
/// exactly that name: the bin's item of that very file, by `receipt`. A name
/// that is in use is not taken over; the error then says under which name
/// the file lies in the bin.
pub fn restore_replaced(original: &Path, receipt: &Receipt) -> Result<(), String> {
    restore_replaced_from_roots(&bins_of(original), original, receipt)
}

/// The bins a file deleted from `original` can lie in, under each spelling
/// of its path.
fn bins_of(original: &Path) -> Vec<PathBuf> {
    let mut roots = Vec::new();
    for spelling in spellings_of(original) {
        for bin in bins_above(&spelling) {
            if !roots.contains(&bin) {
                roots.push(bin);
            }
        }
    }
    roots
}

/// The bin's item of the file `receipt` was written for: its record and its
/// contents. Of several that fit, the one deleted last.
fn item_of(roots: &[PathBuf], original: &Path, receipt: &Receipt) -> Option<(PathBuf, PathBuf)> {
    let spellings = spellings_of(original);
    let mut last: Option<(SystemTime, PathBuf, PathBuf)> = None;
    for root in roots {
        for_each_item(root, |info, data, parsed| {
            let from_here = spellings
                .iter()
                .any(|spelling| same_original(&parsed.original_path, spelling));
            if from_here
                && receipt.is_for(&parsed)
                && last.as_ref().is_none_or(|(at, ..)| parsed.deleted > *at)
            {
                last = Some((parsed.deleted, info.to_path_buf(), data.to_path_buf()));
            }
        });
    }
    last.map(|(_, info, data)| (info, data))
}

/// Whether the bins hold the file `receipt` was written for.
fn bin_holds(roots: &[PathBuf], original: &Path, receipt: &Receipt) -> bool {
    item_of(roots, original, receipt).is_some()
}

fn restore_replaced_from_roots(
    roots: &[PathBuf],
    original: &Path,
    receipt: &Receipt,
) -> Result<(), String> {
    let Some((info, data)) = item_of(roots, original, receipt) else {
        return Err(format!(
            "The Recycle Bin does not hold {}",
            original.display()
        ));
    };
    // The bin of a volume lies on that volume, so a rename is all it takes,
    // and one that takes no name in use.
    crate::path_conflict::rename_exclusive(&data, original).map_err(|error| {
        format!(
            "{} is in the Recycle Bin as {}: {error}",
            original.display(),
            data.display()
        )
    })?;
    crate::ops::crash_point(crate::ops::Op::Delete, &info);
    let _ = fs::remove_file(&info);
    Ok(())
}

/// Takes the file `receipt` was written for out of the bin for good: one
/// that was sent there only as a check.
#[cfg_attr(not(any(windows, test)), allow(dead_code))]
fn discard_replaced_from_roots(
    roots: &[PathBuf],
    original: &Path,
    receipt: &Receipt,
) -> Result<(), String> {
    let Some((info, data)) = item_of(roots, original, receipt) else {
        return Err(format!(
            "The Recycle Bin does not hold {}",
            original.display()
        ));
    };
    crate::ops::crash_point(crate::ops::Op::Delete, &data);
    fs::remove_file(&data).map_err(|error| format!("{}: {error}", data.display()))?;
    crate::ops::crash_point(crate::ops::Op::Delete, &info);
    let _ = fs::remove_file(&info);
    Ok(())
}

/// The path as it was given and as the bin records it: with the folder under
/// its own full name, where the given path may reach it through a short name
/// (`C:\Users\RUNNER~1`) or a link.
fn spellings_of(original: &Path) -> Vec<PathBuf> {
    let mut all = vec![original.to_path_buf()];
    if let (Some(folder), Some(name)) = (original.parent(), original.file_name()) {
        if let Ok(folder) = folder.canonicalize() {
            let full = folder.join(name);
            if full != original {
                all.push(full);
            }
        }
    }
    all
}

/// The bins a file deleted from `path` can lie in, nearest first: that of
/// its drive, and that of a volume mounted in a folder above it.
fn bins_above(path: &Path) -> Vec<PathBuf> {
    path.ancestors()
        .skip(1)
        .map(|folder| folder.join("$Recycle.Bin"))
        .filter(|bin| bin.is_dir())
        .collect()
}

/// Whether a bin item's record names `wanted` as where it came from. Windows
/// records the path without the `\\?\` prefix and in the spelling it was
/// deleted under.
fn same_original(recorded: &str, wanted: &Path) -> bool {
    fn key(path: &str) -> String {
        path.strip_prefix(r"\\?\").unwrap_or(path).to_lowercase()
    }
    key(recorded) == key(&wanted.to_string_lossy())
}

pub fn parse_recycle_info(bytes: &[u8]) -> Option<RecycleInfo> {
    if bytes.len() < 24 {
        return None;
    }
    let version = u64::from_le_bytes(bytes[0..8].try_into().ok()?);
    let size = u64::from_le_bytes(bytes[8..16].try_into().ok()?);
    let filetime = u64::from_le_bytes(bytes[16..24].try_into().ok()?);
    let original_path = if version >= 2 {
        if bytes.len() < 28 {
            return None;
        }
        let chars = u32::from_le_bytes(bytes[24..28].try_into().ok()?) as usize;
        let end = 28usize.saturating_add(chars.saturating_mul(2));
        if bytes.len() < end {
            return None;
        }
        utf16_lossy(&bytes[28..end])
    } else {
        utf16_lossy_nul(&bytes[24..])
    };
    if original_path.is_empty() {
        return None;
    }
    Some(RecycleInfo {
        size,
        original_path,
        deleted: filetime_to_system(filetime),
    })
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RecycleInfo {
    pub size: u64,
    pub original_path: String,
    pub deleted: SystemTime,
}

/// Calls `found` for every item of one volume's bin, of every user: the
/// item's record (`$I…`), its contents (`$R…`), and what the record says.
/// A record without contents, or one that cannot be read, is passed over.
pub fn for_each_item(recycle_root: &Path, mut found: impl FnMut(&Path, &Path, RecycleInfo)) {
    let Ok(sids) = fs::read_dir(recycle_root) else {
        return;
    };
    for sid in sids.flatten() {
        let sid_path = sid.path();
        if !sid_path.is_dir() {
            continue;
        }
        let Some(name) = sid_path.file_name().and_then(|value| value.to_str()) else {
            continue;
        };
        if !name.starts_with("S-1-") {
            continue;
        }
        let Ok(files) = fs::read_dir(&sid_path) else {
            continue;
        };
        for file in files.flatten() {
            let info_path = file.path();
            let Some(file_name) = info_path.file_name().and_then(|value| value.to_str()) else {
                continue;
            };
            if file_name.len() < 2 || !file_name.as_bytes()[1].eq_ignore_ascii_case(&b'I') {
                continue;
            }
            if !file_name.as_bytes()[0].eq_ignore_ascii_case(&b'$') {
                continue;
            }
            let Ok(bytes) = fs::read(&info_path) else {
                continue;
            };
            let Some(parsed) = parse_recycle_info(&bytes) else {
                continue;
            };
            let data_path = paired_data_path(&info_path);
            if fs::symlink_metadata(&data_path).is_err() {
                continue;
            }
            found(&info_path, &data_path, parsed);
        }
    }
}

pub fn paired_info_path(data_path: &Path) -> PathBuf {
    match data_path.file_name().and_then(|name| name.to_str()) {
        Some(name) if name.len() >= 2 && name.as_bytes()[1].eq_ignore_ascii_case(&b'R') => {
            let mut info_name = name.to_string();
            info_name.replace_range(1..2, "I");
            data_path.with_file_name(info_name)
        }
        _ => data_path.with_file_name("$I"),
    }
}

fn paired_data_path(info_path: &Path) -> PathBuf {
    match info_path.file_name().and_then(|name| name.to_str()) {
        Some(name) if name.len() >= 2 => {
            let mut data_name = name.to_string();
            data_name.replace_range(1..2, "R");
            info_path.with_file_name(data_name)
        }
        _ => info_path.with_file_name("$R"),
    }
}

fn utf16_lossy(bytes: &[u8]) -> String {
    let units: Vec<u16> = bytes
        .as_chunks::<2>()
        .0
        .iter()
        .map(|chunk| u16::from_le_bytes(*chunk))
        .take_while(|unit| *unit != 0)
        .collect();
    String::from_utf16_lossy(&units)
}

fn utf16_lossy_nul(bytes: &[u8]) -> String {
    utf16_lossy(bytes)
}

fn filetime_to_system(filetime: u64) -> SystemTime {
    const EPOCH_DIFF: u64 = 116_444_736_000_000_000;
    if filetime <= EPOCH_DIFF {
        return UNIX_EPOCH;
    }
    let nanos = (filetime - EPOCH_DIFF).saturating_mul(100);
    UNIX_EPOCH + Duration::from_nanos(nanos)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn unique_temp(label: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let path = std::env::temp_dir().join(format!(
            "simplefile-recycle-{label}-{}-{nanos}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&path);
        fs::create_dir_all(&path).unwrap();
        path
    }

    fn write_info_v2_at(path: &Path, original: &str, size: u64, deleted: u64) {
        let utf16: Vec<u16> = original.encode_utf16().chain(std::iter::once(0)).collect();
        let mut bytes = Vec::new();
        bytes.extend_from_slice(&2u64.to_le_bytes());
        bytes.extend_from_slice(&size.to_le_bytes());
        bytes.extend_from_slice(&deleted.to_le_bytes());
        bytes.extend_from_slice(&(utf16.len() as u32).to_le_bytes());
        for unit in utf16 {
            bytes.extend_from_slice(&unit.to_le_bytes());
        }
        fs::write(path, bytes).unwrap();
    }

    /// One volume's bin with one user's folder in it, and the folder its
    /// items were deleted from.
    struct Bin {
        root: PathBuf,
        sid: PathBuf,
        folder: PathBuf,
    }

    impl Bin {
        fn new(label: &str) -> Self {
            let root = unique_temp(label);
            let sid = root.join("S-1-5-21-7");
            fs::create_dir_all(&sid).unwrap();
            let folder = unique_temp(&format!("{label}-from"));
            Self { root, sid, folder }
        }

        /// Puts an item in the bin as Windows does: its contents under
        /// `$R<id>` and where it came from under `$I<id>`.
        fn holds(&self, id: &str, original: &Path, contents: &str, deleted: u64) -> PathBuf {
            let data = self.sid.join(format!("$R{id}.txt"));
            fs::write(&data, contents).unwrap();
            write_info_v2_at(
                &self.sid.join(format!("$I{id}.txt")),
                &original.to_string_lossy(),
                contents.len() as u64,
                deleted,
            );
            data
        }

        fn roots(&self) -> &[PathBuf] {
            std::slice::from_ref(&self.root)
        }
    }

    impl Drop for Bin {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.root);
            let _ = fs::remove_dir_all(&self.folder);
        }
    }

    const EARLIER: u64 = 132_000_000_000_000_000;
    const LATER: u64 = 133_000_000_000_000_000;

    /// What a Replace notes of a file with these contents that it sends to
    /// the bin at `filetime`.
    fn since(filetime: u64, contents: &str) -> Receipt {
        Receipt {
            since: filetime_to_system(filetime),
            size: contents.len() as u64,
        }
    }

    #[test]
    fn a_replaced_file_comes_back_under_its_name_and_it_is_the_one_deleted_last() {
        let bin = Bin::new("replaced");
        let original = bin.folder.join("notes.txt");
        let later = bin.holds("later", &original, "replaced today", LATER);
        let earlier = bin.holds("earlier", &original, "replaced last week", EARLIER);
        let other = bin.holds(
            "other",
            &bin.folder.join("other.txt"),
            "another file",
            LATER,
        );

        restore_replaced_from_roots(bin.roots(), &original, &since(LATER, "replaced today"))
            .unwrap();

        assert_eq!(fs::read_to_string(&original).unwrap(), "replaced today");
        assert!(!later.exists(), "the item left the bin");
        assert!(!paired_info_path(&later).exists(), "and its record with it");
        assert_eq!(
            fs::read_to_string(&earlier).unwrap(),
            "replaced last week",
            "an earlier file of the same name stays in the bin"
        );
        assert!(paired_info_path(&earlier).exists());
        assert!(other.exists(), "a file of another name stays in the bin");
    }

    #[test]
    fn a_replaced_file_is_not_put_back_over_a_file_that_has_its_name() {
        let bin = Bin::new("taken");
        let original = bin.folder.join("notes.txt");
        let item = bin.holds("item", &original, "the replaced file", LATER);
        fs::write(&original, "someone else's file").unwrap();

        let error =
            restore_replaced_from_roots(bin.roots(), &original, &since(LATER, "the replaced file"))
                .unwrap_err();

        assert_eq!(
            fs::read_to_string(&original).unwrap(),
            "someone else's file"
        );
        assert_eq!(fs::read_to_string(&item).unwrap(), "the replaced file");
        assert!(
            paired_info_path(&item).exists(),
            "the item can still be restored by hand"
        );
        assert!(
            error.contains(&item.to_string_lossy().to_string()),
            "the error says where the file is: {error}"
        );
    }

    #[test]
    fn a_file_the_bin_does_not_hold_cannot_be_put_back() {
        let bin = Bin::new("absent");
        let original = bin.folder.join("notes.txt");
        bin.holds(
            "other",
            &bin.folder.join("other.txt"),
            "another file",
            LATER,
        );

        let error =
            restore_replaced_from_roots(bin.roots(), &original, &since(LATER, "another file"))
                .unwrap_err();

        assert!(!original.exists());
        assert!(error.contains("notes.txt"), "{error}");
    }

    /// The bin may hold older files of the same name: one the user deleted
    /// last month, or the file an earlier Replace sent there. Only the file
    /// this Replace recycled is put back, told by when it was deleted and by
    /// its length. With that one missing (the drive's bin deleted it for
    /// good), nothing is put back and the older file stays in the bin.
    #[test]
    fn only_the_file_this_replace_recycled_is_put_back() {
        let bin = Bin::new("only-this-one");
        let original = bin.folder.join("notes.txt");
        let last_month = bin.holds("old", &original, "deleted last month", EARLIER);
        let receipt = since(LATER, "the replaced file");

        assert!(!bin_holds(bin.roots(), &original, &receipt));
        let error = restore_replaced_from_roots(bin.roots(), &original, &receipt).unwrap_err();
        assert!(!original.exists(), "an older file was put back: {error}");
        assert_eq!(
            fs::read_to_string(&last_month).unwrap(),
            "deleted last month"
        );

        // A file of the same name deleted now, of another length, is not it.
        let another = bin.holds("another", &original, "another length", LATER);
        assert!(!bin_holds(bin.roots(), &original, &receipt));
        assert!(restore_replaced_from_roots(bin.roots(), &original, &receipt).is_err());
        assert!(another.exists() && !original.exists());

        // The clock of the bin's record may be a moment behind.
        let mine = bin.holds("mine", &original, "the replaced file", LATER - 10_000_000);
        assert!(bin_holds(bin.roots(), &original, &receipt));
        restore_replaced_from_roots(bin.roots(), &original, &receipt).unwrap();
        assert_eq!(fs::read_to_string(&original).unwrap(), "the replaced file");
        assert!(!mine.exists());
        assert!(last_month.exists() && another.exists());
    }

    /// A file the bin was given only to see whether it keeps files is taken
    /// out of it again, and nothing else is.
    #[test]
    fn a_file_recycled_as_a_check_is_taken_out_of_the_bin_again() {
        let bin = Bin::new("discard");
        let probe = bin.folder.join(".sumafile-recycle-check.tmp");
        let item = bin.holds("probe", &probe, "check", LATER);
        let other = bin.holds("other", &bin.folder.join("notes.txt"), "check", LATER);

        discard_replaced_from_roots(bin.roots(), &probe, &since(LATER, "check")).unwrap();

        assert!(!item.exists() && !paired_info_path(&item).exists());
        assert!(other.exists() && paired_info_path(&other).exists());
        assert!(!probe.exists(), "nothing is put back");
    }

    #[cfg(unix)]
    #[test]
    fn a_replaced_file_is_found_when_its_folder_was_reached_by_another_name() {
        let bin = Bin::new("linked");
        let link = bin.folder.with_extension("link");
        std::os::unix::fs::symlink(&bin.folder, &link).unwrap();
        // The bin records the folder under its own full name, whatever name
        // the file was deleted through: a short name, a link.
        let recorded = bin.folder.canonicalize().unwrap().join("notes.txt");
        bin.holds("item", &recorded, "the replaced file", LATER);

        let restored = restore_replaced_from_roots(
            bin.roots(),
            &link.join("notes.txt"),
            &since(LATER, "the replaced file"),
        );
        let _ = fs::remove_file(&link);

        restored.unwrap();
        assert_eq!(
            fs::read_to_string(bin.folder.join("notes.txt")).unwrap(),
            "the replaced file"
        );
    }

    /// The Recycle Bin of this PC takes a file and gives it back. The file
    /// lies in the temporary folder, which a short name can lead to.
    #[cfg(windows)]
    #[test]
    fn the_recycle_bin_takes_a_replaced_file_and_gives_it_back() {
        let folder = unique_temp("real");
        let file = folder.join("replaced by a transfer.txt");
        fs::write(&file, "the replaced file").unwrap();

        let receipt = recycle_replaced(&file).unwrap();
        assert!(!file.exists(), "the name is free for the new file");

        restore_replaced(&file, &receipt).unwrap();
        assert_eq!(fs::read_to_string(&file).unwrap(), "the replaced file");
        let _ = fs::remove_dir_all(&folder);
    }

    /// Whether a drive's bin keeps files is found out by sending it one,
    /// which is taken out again: nothing of the check is left in the folder
    /// or in the bin.
    #[cfg(windows)]
    #[test]
    fn the_check_whether_a_bin_keeps_files_leaves_nothing_behind() {
        let folder = unique_temp("keeps");
        assert!(
            keeps_files(&folder),
            "the temporary folder's drive has a bin"
        );
        assert_eq!(fs::read_dir(&folder).unwrap().count(), 0);
        let mut left = 0;
        for bin in bins_above(&folder.join("x")) {
            for_each_item(&bin, |_, _, parsed| {
                if Path::new(&parsed.original_path).parent() == Some(folder.as_path())
                    && parsed.original_path.contains(".sumafile-recycle-check")
                {
                    left += 1;
                }
            });
        }
        assert_eq!(left, 0, "the check left a file in the Recycle Bin");
        let _ = fs::remove_dir_all(&folder);
    }

    #[test]
    fn a_bin_item_is_matched_to_its_name_whatever_the_spelling_of_the_path() {
        let recorded = r"C:\Users\a\Notes.txt";
        for wanted in [
            r"C:\Users\a\Notes.txt",
            r"c:\users\A\notes.TXT",
            r"\\?\C:\Users\a\Notes.txt",
            r"\\?\c:\users\a\notes.txt",
        ] {
            assert!(same_original(recorded, Path::new(wanted)), "{wanted}");
        }
        for wanted in [
            r"C:\Users\a\Notes.txt.bak",
            r"C:\Users\b\Notes.txt",
            r"D:\Users\a\Notes.txt",
        ] {
            assert!(!same_original(recorded, Path::new(wanted)), "{wanted}");
        }
    }

    #[test]
    fn the_bins_searched_for_a_file_are_those_of_the_folders_above_it() {
        let volume = unique_temp("volume");
        let folder = volume.join("a").join("b");
        fs::create_dir_all(&folder).unwrap();
        fs::create_dir_all(volume.join("$Recycle.Bin")).unwrap();
        // A volume mounted in a folder has its own bin there.
        fs::create_dir_all(volume.join("a").join("$Recycle.Bin")).unwrap();
        let both = vec![
            volume.join("a").join("$Recycle.Bin"),
            volume.join("$Recycle.Bin"),
        ];

        // Nearest first. On a real drive its own bin lies further up, and
        // comes after these two.
        let above = |path: &Path| {
            let found = bins_above(path);
            assert!(
                found.iter().skip(2).all(|bin| !bin.starts_with(&volume)),
                "{found:?}"
            );
            found.into_iter().take(2).collect::<Vec<_>>()
        };
        assert_eq!(above(&folder.join("notes.txt")), both);
        // A file at the top of a volume lies beside that volume's bin.
        assert_eq!(above(&volume.join("a").join("notes.txt")), both);
        let _ = fs::remove_dir_all(&volume);
    }
}
