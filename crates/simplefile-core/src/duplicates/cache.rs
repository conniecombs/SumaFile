//! What earlier duplicate scans read, so that a scan of the same files again
//! reads only what changed.
//!
//! An entry is a file's path, size and modified time, with the hashes a scan
//! made of it: of its two ends (and how many bytes those were) and of all of
//! it. A file whose size or time is not what the entry says is read again.
//! A file can be changed and given its old size and time back. The cache
//! is only for scans. Removal and hard-link replacement always rehash
//! selected files and a retained copy, even after a fresh scan.
//!
//! The file is text, a line for each entry, and is replaced as a whole.
//! Each line carries a check of the rest of it, so that a line that was
//! damaged is left out instead of read with a wrong hash in it: a wrong hash
//! would show files as copies of each other that are not. A file that cannot
//! be read at all is an empty cache. Entries no scan used for [`KEEP_DAYS`] go, and so do
//! the oldest beyond [`MOST_ENTRIES`].

use std::collections::HashMap;
use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

const HEADER: &str = "sumafile-duplicate-hashes\t2";
pub(super) const KEEP_DAYS: u32 = 90;
pub(super) const MOST_ENTRIES: usize = 1_000_000;
/// A cache larger than this is not read: it is not one this writes.
const MOST_BYTES: u64 = 512 * 1024 * 1024;

#[derive(Clone, Debug, PartialEq, Eq)]
pub(super) struct Entry {
    pub size: u64,
    pub modified_ns: u64,
    pub ends: u64,
    pub quick: Option<[u8; 32]>,
    pub whole: Option<[u8; 32]>,
    /// The day, counted from 1970, a scan last used it.
    pub used: u32,
}

pub(super) struct Cache {
    path: PathBuf,
    entries: HashMap<String, Entry>,
    today: u32,
}

/// Nanoseconds since 1970: what an entry knows a file's time by. None for
/// a time before 1970, which is then not cached.
pub(super) fn nanoseconds(time: Option<SystemTime>) -> Option<u64> {
    let since = time?.duration_since(UNIX_EPOCH).ok()?;
    u64::try_from(since.as_nanos()).ok()
}

fn day(now: SystemTime) -> u32 {
    let days = now
        .duration_since(UNIX_EPOCH)
        .map_or(0, |since| since.as_secs() / 86_400);
    u32::try_from(days).unwrap_or(u32::MAX)
}

impl Cache {
    /// The cache at `path`, or an empty one.
    pub(super) fn load(path: &Path, now: SystemTime) -> Self {
        let today = day(now);
        let mut entries = HashMap::new();
        let readable = fs::metadata(path).is_ok_and(|about| about.len() <= MOST_BYTES);
        if let Some(text) = readable.then(|| fs::read(path).ok()).flatten() {
            let text = String::from_utf8_lossy(&text);
            let mut lines = text.lines();
            if lines.next() == Some(HEADER) {
                for line in lines {
                    if let Some((path, entry)) = parse(line) {
                        entries.insert(path, entry);
                    }
                }
            }
        }
        Self {
            path: path.to_path_buf(),
            entries,
            today,
        }
    }

    fn current(&mut self, path: &str, size: u64, modified_ns: u64) -> Option<&mut Entry> {
        let today = self.today;
        let entry = self.entries.get_mut(path)?;
        if entry.size != size || entry.modified_ns != modified_ns {
            return None;
        }
        entry.used = today;
        Some(entry)
    }

    /// The hash of all of the file, when a scan made it of the file as it is.
    pub(super) fn whole(&mut self, path: &str, size: u64, modified_ns: u64) -> Option<[u8; 32]> {
        self.current(path, size, modified_ns)?.whole
    }

    /// The hash of its two ends, when a scan made it of the file as it is
    /// with ends of the same size.
    pub(super) fn quick(
        &mut self,
        path: &str,
        size: u64,
        modified_ns: u64,
        ends: u64,
    ) -> Option<[u8; 32]> {
        self.current(path, size, modified_ns)
            .filter(|entry| entry.ends == ends)?
            .quick
    }

    /// Notes what a scan read of a file. A hash not given is kept from the
    /// entry, when the entry is of the file as it is.
    pub(super) fn remember(
        &mut self,
        path: &str,
        size: u64,
        modified_ns: u64,
        quick: Option<(u64, [u8; 32])>,
        whole: Option<[u8; 32]>,
    ) {
        // A path the file could not keep apart from the next field is not cached.
        if path.contains(['\t', '\n', '\r']) {
            return;
        }
        let today = self.today;
        let entry = self
            .entries
            .entry(path.to_string())
            .and_modify(|entry| {
                if entry.size != size || entry.modified_ns != modified_ns {
                    *entry = Entry {
                        size,
                        modified_ns,
                        ends: 0,
                        quick: None,
                        whole: None,
                        used: today,
                    };
                }
            })
            .or_insert(Entry {
                size,
                modified_ns,
                ends: 0,
                quick: None,
                whole: None,
                used: today,
            });
        entry.used = today;
        if let Some((ends, hash)) = quick {
            entry.ends = ends;
            entry.quick = Some(hash);
        }
        if whole.is_some() {
            entry.whole = whole;
        }
    }

    /// Writes the cache back: under a temporary name, then over the old one.
    pub(super) fn save(self) -> std::io::Result<()> {
        let today = self.today;
        let mut kept: Vec<(String, Entry)> = self
            .entries
            .into_iter()
            .filter(|(_, entry)| today.saturating_sub(entry.used) <= KEEP_DAYS)
            .collect();
        if kept.len() > MOST_ENTRIES {
            kept.sort_by(|a, b| b.1.used.cmp(&a.1.used).then_with(|| a.0.cmp(&b.0)));
            kept.truncate(MOST_ENTRIES);
        }
        kept.sort_by(|a, b| a.0.cmp(&b.0));
        if let Some(folder) = self.path.parent() {
            fs::create_dir_all(folder)?;
        }
        let partial = self.path.with_extension("partial");
        {
            let mut out = std::io::BufWriter::new(fs::File::create(&partial)?);
            writeln!(out, "{HEADER}")?;
            for (path, entry) in &kept {
                let fields = format!(
                    "{}\t{}\t{}\t{}\t{}\t{}",
                    entry.size,
                    entry.modified_ns,
                    entry.ends,
                    entry
                        .quick
                        .map_or("-".to_string(), crate::utils::hex_encode),
                    entry
                        .whole
                        .map_or("-".to_string(), crate::utils::hex_encode),
                    entry.used,
                );
                writeln!(out, "{fields}\t{}\t{path}", check(&fields, path))?;
            }
            out.flush()?;
        }
        fs::rename(&partial, &self.path)
    }

    #[cfg(test)]
    pub(super) fn len(&self) -> usize {
        self.entries.len()
    }
}

/// Sixteen hex digits of the hash of a line's fields and path.
fn check(fields: &str, path: &str) -> String {
    let mut hasher = sumafile_transfer::staging::ContentHasher::new();
    hasher.update(fields.as_bytes());
    hasher.update(b"\t");
    hasher.update(path.as_bytes());
    crate::utils::hex_encode(&hasher.finish()[..8])
}

fn parse(line: &str) -> Option<(String, Entry)> {
    // size, time, ends, quick, whole, used | check | path
    let (rest, path) = line
        .rsplit_once('\t')
        .filter(|(_, path)| !path.is_empty())?;
    // The path is the last field and may itself hold no tab: the check is the one before it.
    let (fields, said) = rest.rsplit_once('\t')?;
    if said != check(fields, path) {
        return None;
    }
    let mut parts = fields.split('\t');
    let size = parts.next()?.parse().ok()?;
    let modified_ns = parts.next()?.parse().ok()?;
    let ends = parts.next()?.parse().ok()?;
    let quick = hash_field(parts.next()?)?;
    let whole = hash_field(parts.next()?)?;
    let used = parts.next()?.parse().ok()?;
    if parts.next().is_some() {
        return None;
    }
    Some((
        path.to_string(),
        Entry {
            size,
            modified_ns,
            ends,
            quick,
            whole,
            used,
        },
    ))
}

/// `-` for none, or 64 hex digits; anything else makes the line unreadable.
fn hash_field(text: &str) -> Option<Option<[u8; 32]>> {
    if text == "-" {
        return Some(None);
    }
    if text.len() != 64 || !text.is_ascii() {
        return None;
    }
    let mut hash = [0u8; 32];
    for (index, byte) in hash.iter_mut().enumerate() {
        *byte = u8::from_str_radix(&text[index * 2..index * 2 + 2], 16).ok()?;
    }
    Some(Some(hash))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::Duration;

    fn folder(name: &str) -> PathBuf {
        let folder = std::env::temp_dir().join(format!(
            "sumafile_dup_cache_{name}_{}",
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        fs::create_dir_all(&folder).unwrap();
        folder
    }

    #[test]
    fn what_is_remembered_is_read_back_for_the_file_as_it_was() {
        let folder = folder("roundtrip");
        let path = folder.join("hashes");
        let now = SystemTime::now();
        let mut cache = Cache::load(&path, now);
        cache.remember(
            "C:\\a\\one.jpg",
            10,
            5,
            Some((4096, [1; 32])),
            Some([2; 32]),
        );
        cache.remember("C:\\a\\two.jpg", 20, 6, Some((4096, [3; 32])), None);
        cache.save().unwrap();

        let mut cache = Cache::load(&path, now);
        assert_eq!(cache.whole("C:\\a\\one.jpg", 10, 5), Some([2; 32]));
        assert_eq!(cache.quick("C:\\a\\one.jpg", 10, 5, 4096), Some([1; 32]));
        assert_eq!(cache.whole("C:\\a\\two.jpg", 20, 6), None);
        assert_eq!(cache.quick("C:\\a\\two.jpg", 20, 6, 4096), Some([3; 32]));
        // Another size, another time, other ends: not the file the hash is of.
        assert_eq!(cache.whole("C:\\a\\one.jpg", 11, 5), None);
        assert_eq!(cache.whole("C:\\a\\one.jpg", 10, 7), None);
        assert_eq!(cache.quick("C:\\a\\one.jpg", 10, 5, 8192), None);
        assert_eq!(cache.whole("C:\\a\\three.jpg", 10, 5), None);
        let _ = fs::remove_dir_all(folder);
    }

    #[test]
    fn a_file_that_changed_forgets_what_was_read_of_it_before() {
        let folder = folder("changed");
        let mut cache = Cache::load(&folder.join("hashes"), SystemTime::now());
        cache.remember("a", 10, 5, Some((4096, [1; 32])), Some([2; 32]));
        cache.remember("a", 10, 6, Some((4096, [7; 32])), None);
        assert_eq!(
            cache.whole("a", 10, 6),
            None,
            "the whole hash was of the file before"
        );
        assert_eq!(cache.quick("a", 10, 6, 4096), Some([7; 32]));
        let _ = fs::remove_dir_all(folder);
    }

    #[test]
    fn entries_no_scan_used_for_ninety_days_go() {
        let folder = folder("old");
        let path = folder.join("hashes");
        let then = SystemTime::now();
        let mut cache = Cache::load(&path, then);
        cache.remember("old", 1, 1, None, Some([1; 32]));
        cache.save().unwrap();
        let later = then + Duration::from_secs(86_400 * u64::from(KEEP_DAYS + 1));
        let mut cache = Cache::load(&path, later);
        cache.remember("new", 1, 1, None, Some([1; 32]));
        cache.save().unwrap();
        let mut cache = Cache::load(&path, later);
        assert_eq!(cache.len(), 1);
        assert_eq!(cache.whole("new", 1, 1), Some([1; 32]));
        let _ = fs::remove_dir_all(folder);
    }

    #[test]
    fn a_damaged_cache_is_read_without_a_panic_and_says_only_what_its_whole_lines_say() {
        let folder = folder("damaged");
        let path = folder.join("hashes");
        let mut cache = Cache::load(&path, SystemTime::now());
        for index in 0..20u8 {
            cache.remember(
                &format!("C:\\f\\{index}.bin"),
                u64::from(index),
                9,
                Some((4096, [index; 32])),
                Some([index ^ 0xff; 32]),
            );
        }
        cache.save().unwrap();
        let good = fs::read(&path).unwrap();
        let mut used = 0u64;
        let cases = crate::made_up::cases(400);
        for case in 0..cases {
            let mut random = Seeded(case);
            let damaged = damage(&mut random, &good);
            fs::write(&path, &damaged).unwrap();
            let mut cache = Cache::load(&path, SystemTime::now());
            for index in 0..20u8 {
                let name = format!("C:\\f\\{index}.bin");
                // Whatever is read back is what was written for that file, or nothing.
                if let Some(whole) = cache.whole(&name, u64::from(index), 9) {
                    used += 1;
                    assert_eq!(whole, [index ^ 0xff; 32], "case {case}");
                }
            }
        }
        assert!(used > 0);
        // Not a cache at all.
        fs::write(&path, b"\xff\xfe\x00not a cache").unwrap();
        assert_eq!(Cache::load(&path, SystemTime::now()).len(), 0);
        let _ = fs::remove_dir_all(folder);
    }

    struct Seeded(u64);
    impl Seeded {
        fn next(&mut self) -> u64 {
            self.0 = self.0.wrapping_add(0x9e37_79b9_7f4a_7c15);
            let mut mixed = self.0;
            mixed = (mixed ^ (mixed >> 30)).wrapping_mul(0xbf58_476d_1ce4_e5b9);
            mixed = (mixed ^ (mixed >> 27)).wrapping_mul(0x94d0_49bb_1331_11eb);
            mixed ^ (mixed >> 31)
        }
        fn below(&mut self, end: usize) -> usize {
            (self.next() % end.max(1) as u64) as usize
        }
    }

    /// One to four changes of the kinds a file suffers: an end cut off, a
    /// byte changed, a run removed or written twice.
    fn damage(random: &mut Seeded, bytes: &[u8]) -> Vec<u8> {
        let mut changed = bytes.to_vec();
        for _ in 0..=random.below(4) {
            let at = random.below(changed.len() + 1);
            let run = 1 + random.below(40);
            match random.below(4) {
                0 => changed.truncate(at),
                1 => {
                    if let Some(byte) = changed.get_mut(at) {
                        *byte = random.next() as u8;
                    }
                }
                2 => {
                    let end = (at + run).min(changed.len());
                    changed.drain(at..end);
                }
                _ => {
                    let end = (at + run).min(changed.len());
                    let twice = changed[at..end].to_vec();
                    changed.splice(at..at, twice);
                }
            }
        }
        changed
    }
}
