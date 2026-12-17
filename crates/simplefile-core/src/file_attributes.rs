//! The Attributes column: Windows file attribute flags as the letters
//! Explorer shows.

use std::sync::Mutex;
use std::time::{Duration, Instant};

/// Explorer's letters for `attrs` (a `dwFileAttributes` value), in Explorer's
/// order: R read-only, H hidden, S system, A archive, C compressed,
/// E encrypted, O offline, T temporary, then L for a reparse point (a
/// symlink, junction or cloud placeholder), then a cloud folder's three:
/// P always kept on this device, U may be freed, M online only (its data is
/// fetched when it is read). Directory and Normal carry none.
pub fn attribute_letters(attrs: u32) -> String {
    const LETTERS: [(u32, char); 12] = [
        (0x0001, 'R'),      // FILE_ATTRIBUTE_READONLY
        (0x0002, 'H'),      // FILE_ATTRIBUTE_HIDDEN
        (0x0004, 'S'),      // FILE_ATTRIBUTE_SYSTEM
        (0x0020, 'A'),      // FILE_ATTRIBUTE_ARCHIVE
        (0x0800, 'C'),      // FILE_ATTRIBUTE_COMPRESSED
        (0x4000, 'E'),      // FILE_ATTRIBUTE_ENCRYPTED
        (0x1000, 'O'),      // FILE_ATTRIBUTE_OFFLINE
        (0x0100, 'T'),      // FILE_ATTRIBUTE_TEMPORARY
        (0x0400, 'L'),      // FILE_ATTRIBUTE_REPARSE_POINT
        (0x0008_0000, 'P'), // FILE_ATTRIBUTE_PINNED
        (0x0010_0000, 'U'), // FILE_ATTRIBUTE_UNPINNED
        (ATTRIBUTE_RECALL_ON_DATA_ACCESS, 'M'),
    ];
    LETTERS
        .iter()
        .filter(|(flag, _)| attrs & flag != 0)
        .map(|(_, letter)| *letter)
        .collect()
}

const ATTRIBUTE_OFFLINE: u32 = 0x0000_1000;
const ATTRIBUTE_RECALL_ON_DATA_ACCESS: u32 = 0x0040_0000;

/// Whether reading a file with these attributes fetches its data from
/// somewhere else first: an offline file, or an online-only file in a cloud
/// folder (OneDrive, Dropbox). `FILE_ATTRIBUTE_RECALL_ON_OPEN` is left out
/// on purpose: it shares its bit with `FILE_ATTRIBUTE_EA`, which a file with
/// extended attributes reports.
pub fn read_downloads(attrs: u32) -> bool {
    attrs & (ATTRIBUTE_OFFLINE | ATTRIBUTE_RECALL_ON_DATA_ACCESS) != 0
}

/// The setting that lets previews, thumbnails, column facts and content
/// search read online-only files, which downloads them. Off unless it holds
/// `true`.
pub const READ_ONLINE_ONLY_SETTING_KEY: &str = "readOnlineOnlyFiles";

/// What a reader answers for a file it left alone because reading it would
/// download it.
pub const ONLINE_ONLY: &str = "online-only";

fn may_read_online_only(stored: Option<&str>) -> bool {
    stored.is_some_and(|value| value.trim().eq_ignore_ascii_case("true"))
}

/// Whether a reader that only looks (a preview, a thumbnail, a column fact,
/// content search) is to leave `path` alone: reading it would download it,
/// and the setting does not allow that. An ordinary file costs one look at
/// its attributes; the setting is read only for an online-only file. A file
/// whose attributes cannot be read is not held back: its reader reports the
/// failure.
pub fn leave_unread(path: &std::path::Path) -> bool {
    let Some(attrs) = attributes_of(path) else {
        return false;
    };
    leave_unread_with(attrs)
}

/// [`leave_unread`] for a file whose attributes are already known.
pub fn leave_unread_with(attrs: u32) -> bool {
    read_downloads(attrs) && !online_only_reads_allowed()
}

static ONLINE_ONLY_SETTING: Mutex<Option<(Instant, bool)>> = Mutex::new(None);

/// Call after committing a settings change and releasing the database connection.
pub(crate) fn invalidate_online_only_setting() {
    *ONLINE_ONLY_SETTING
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner()) = None;
}

/// Amortize lookups across a folder of placeholders. Local writes invalidate
/// immediately. The short expiry also picks up changes from other processes.
fn online_only_reads_allowed() -> bool {
    let mut last = ONLINE_ONLY_SETTING
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    if let Some((when, allowed)) = *last {
        if when.elapsed() < Duration::from_secs(2) {
            return allowed;
        }
    }
    let stored = crate::settings_store::get_db_setting(READ_ONLINE_ONLY_SETTING_KEY.to_string())
        .ok()
        .flatten();
    let allowed = may_read_online_only(stored.as_deref());
    *last = Some((Instant::now(), allowed));
    allowed
}

#[cfg(windows)]
fn attributes_of(path: &std::path::Path) -> Option<u32> {
    use std::os::windows::fs::MetadataExt;
    // Asking for a file's attributes does not fetch its data.
    std::fs::metadata(path)
        .ok()
        .map(|meta| meta.file_attributes())
}

#[cfg(not(windows))]
fn attributes_of(_path: &std::path::Path) -> Option<u32> {
    None
}

#[cfg(test)]
mod tests {
    use super::{attribute_letters, may_read_online_only, read_downloads};

    #[test]
    fn a_cloud_folders_states_have_their_letters() {
        // ARCHIVE | REPARSE_POINT | UNPINNED | RECALL_ON_DATA_ACCESS
        assert_eq!(
            "ALUM",
            attribute_letters(0x0020 | 0x0400 | 0x0010_0000 | 0x0040_0000)
        );
        // ARCHIVE | PINNED
        assert_eq!("AP", attribute_letters(0x0020 | 0x0008_0000));
    }

    #[test]
    fn only_offline_and_recall_on_data_access_mean_a_read_downloads() {
        assert!(read_downloads(0x0000_1000));
        assert!(read_downloads(0x0020 | 0x0040_0000));
        // An ordinary file, a pinned one, and one with extended attributes
        // (the bit RECALL_ON_OPEN shares).
        assert!(!read_downloads(0x0020));
        assert!(!read_downloads(0x0020 | 0x0008_0000));
        assert!(!read_downloads(0x0004_0000));
    }

    #[test]
    fn online_only_files_are_read_only_when_the_setting_says_true() {
        assert!(!may_read_online_only(None));
        assert!(!may_read_online_only(Some("false")));
        assert!(!may_read_online_only(Some("")));
        assert!(may_read_online_only(Some(" True ")));
    }

    #[test]
    fn attribute_letters_follow_explorers_order() {
        // READONLY | HIDDEN | ARCHIVE
        assert_eq!("RHA", attribute_letters(0x0001 | 0x0002 | 0x0020));
        // REPARSE_POINT | OFFLINE
        assert_eq!("OL", attribute_letters(0x0400 | 0x1000));
        // SYSTEM | COMPRESSED | ENCRYPTED | TEMPORARY
        assert_eq!("SCET", attribute_letters(0x0004 | 0x0800 | 0x4000 | 0x0100));
        assert_eq!("", attribute_letters(0));
        // DIRECTORY and NORMAL carry no letter.
        assert_eq!("", attribute_letters(0x0010 | 0x0080));
    }
}
