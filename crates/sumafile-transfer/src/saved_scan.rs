//! A saved scan: which folders below a selected folder a pass finished.
//!
//! A copy of many folders that is run again reads every folder again to find
//! that most of them need nothing. While a pass runs, a [`Ledger`] tells when
//! a folder is finished (every file directly in it has its outcome and is at
//! the destination now) and when it is whole (finished, and so is everything
//! below it). The pass writes those marks to a small file beside the lists
//! of running transfers; a later pass over the same two folders, when it is
//! asked to, does not read the folders the file calls finished.
//!
//! A saved scan only makes a pass not look. It never makes one write,
//! replace or delete, and deleting the file loses nothing but time.

use serde::{Deserialize, Serialize};
use std::collections::{HashSet, VecDeque};
use std::fs::{self, File};
use std::io::{BufRead, BufReader, BufWriter, Write};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

/// The version of the files this SumaFile writes. One of another version is
/// not used.
pub const VERSION: u32 = 1;
/// A file larger than this is not used.
pub const MOST_BYTES: u64 = 64 * 1024 * 1024;
/// A file last written longer ago than this is not used, and is deleted
/// when it is met.
pub const KEPT_FOR: Duration = Duration::from_secs(7 * 24 * 60 * 60);
/// What a saved scan's file is called after its two folders.
pub const EXTENSION: &str = "scan";
/// The answer a comparison's scan is saved under. A folder it calls
/// finished held only files that were the same, which no answer touches.
pub const COMPARED: &str = "compare";
/// Marks are written to the disk at most this often.
const FLUSH_EVERY: Duration = Duration::from_secs(1);
/// How long a copy's mark is held back before it is written. A folder is
/// finished when its last file has its name, and a name given a moment ago
/// may not be on the drive yet: a power loss, or a drive pulled out, can
/// take it back. A mark that was written by then would call a folder
/// finished whose files recovery has since removed.
pub const HOLD: Duration = Duration::from_secs(60);

/// What a folder is to a saved scan.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum State {
    /// Nothing is known of it: it is read.
    Unknown,
    /// Every file directly in it was at the destination when the scan was
    /// saved. Its subfolders are not all whole.
    Finished,
    /// Finished, and so is every folder below it.
    Whole,
}

/// What a [`Ledger`] tells of a folder, by its path below the selected
/// folder (empty for the selected folder itself).
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Mark {
    Finished(String),
    Whole(String),
    /// Told by a comparison, which sees more than a copy does: no file
    /// directly in the folder is missing at the destination, though some
    /// are of another size or time. That is finished to a pass that leaves
    /// every file that is there, and nothing to any other pass.
    Present(String),
    /// Present, and so is every folder below it.
    PresentWhole(String),
}

#[derive(Debug)]
struct Entry {
    parent: Option<usize>,
    relative: String,
    /// Files handed to a worker whose outcome is not known yet.
    pending: u64,
    /// Every entry of the folder has been read.
    listed: bool,
    /// A file in it failed or was left, or it could not be read: it does
    /// not become finished in this pass.
    spoiled: bool,
    /// Subfolders that are not whole.
    open: usize,
    finished: bool,
    whole: bool,
}

/// Tells, while a pass runs, when a folder becomes finished and whole.
#[derive(Debug, Default)]
pub struct Ledger {
    folders: Vec<Entry>,
}

impl Ledger {
    pub fn new() -> Self {
        Self::default()
    }

    /// A folder the pass will read: below `parent`, or the selected folder
    /// itself. `relative` is its path below the selected folder. Its parent
    /// must not have been [`listed`](Self::listed) yet.
    pub fn folder(&mut self, parent: Option<usize>, relative: &str) -> usize {
        if let Some(parent) = parent {
            self.folders[parent].open += 1;
        }
        self.folders.push(Entry {
            parent,
            relative: relative.to_string(),
            pending: 0,
            listed: false,
            spoiled: false,
            open: 0,
            finished: false,
            whole: false,
        });
        self.folders.len() - 1
    }

    /// A folder an earlier scan called whole, which the pass does not read.
    pub fn whole(&mut self, parent: Option<usize>, relative: &str) -> Vec<Mark> {
        let folder = self.folder(parent, relative);
        self.listed(folder)
    }

    /// A file directly in `folder` was handed to a worker.
    pub fn file_sent(&mut self, folder: usize) {
        self.folders[folder].pending += 1;
    }

    /// A file directly in `folder` has its outcome. `there` says that it is
    /// at the destination now: it was copied, or it was there and was left.
    pub fn file_ended(&mut self, folder: usize, there: bool) -> Vec<Mark> {
        let entry = &mut self.folders[folder];
        entry.pending = entry.pending.saturating_sub(1);
        if !there {
            entry.spoiled = true;
        }
        self.settle(folder)
    }

    /// Every entry of `folder` has been read: its files were sent or were
    /// settled, and its subfolders were added.
    pub fn listed(&mut self, folder: usize) -> Vec<Mark> {
        self.folders[folder].listed = true;
        self.settle(folder)
    }

    /// `folder` does not become finished in this pass.
    pub fn spoil(&mut self, folder: usize) {
        self.folders[folder].spoiled = true;
    }

    /// The marks `folder` and the folders above it have earned by now. A
    /// folder that becomes finished and whole at once is told as whole.
    fn settle(&mut self, folder: usize) -> Vec<Mark> {
        let mut marks = Vec::new();
        let mut at = Some(folder);
        while let Some(index) = at {
            let entry = &mut self.folders[index];
            let finished = entry.listed && entry.pending == 0 && !entry.spoiled;
            if !finished || entry.whole {
                break;
            }
            let newly_finished = !std::mem::replace(&mut entry.finished, true);
            if entry.open > 0 {
                if newly_finished {
                    marks.push(Mark::Finished(entry.relative.clone()));
                }
                break;
            }
            entry.whole = true;
            marks.push(Mark::Whole(entry.relative.clone()));
            at = entry.parent;
            if let Some(parent) = at {
                self.folders[parent].open -= 1;
            }
        }
        marks
    }
}

/// What a saved scan belongs to: the first line of its file.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Header {
    pub v: u32,
    /// The selected folder, and the folder it was copied into.
    pub source: String,
    pub destination: String,
    /// The answer for files that are there, and the check mode, the marks
    /// were made under.
    pub answer: String,
    pub check: String,
    /// Seconds since 1970 at which the pass began.
    pub started: u64,
    /// Seconds since 1970 at which the oldest of its marks was made. A
    /// pass that goes by an earlier scan carries that scan's marks into
    /// its own without looking at their folders, and so carries their age:
    /// the days a scan is used for are counted from here. 0 in a file
    /// that has no such marks: the same as `started`.
    #[serde(default)]
    pub since: u64,
}

impl Header {
    pub fn new(source: &str, destination: &str, answer: &str, check: &str) -> Self {
        Self {
            v: VERSION,
            source: source.to_string(),
            destination: destination.to_string(),
            answer: answer.to_string(),
            check: check.to_string(),
            started: SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap_or_default()
                .as_secs(),
            since: 0,
        }
    }

    /// When the oldest of the scan's marks was made.
    pub fn since(&self) -> u64 {
        match self.since {
            0 => self.started,
            since => since.min(self.started),
        }
    }

    /// The header of a scan that carries the marks of `earlier`: as old as
    /// they are.
    pub fn carrying(mut self, earlier: &Header) -> Self {
        self.since = earlier.since().min(self.started);
        self
    }
}

#[derive(Serialize, Deserialize)]
struct Line {
    #[serde(default, skip_serializing_if = "Option::is_none")]
    f: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    w: Option<String>,
    /// Nothing missing in the folder, and in it and everything below it.
    /// A SumaFile that does not know these reads such a line as no mark.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    p: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pw: Option<String>,
}

/// The name of the file a scan of `source` into `destination` is saved in:
/// a hash of the two, so that no path is a file's name.
pub fn file_name(source: &str, destination: &str) -> String {
    let fold = |text: &str| crate::path_conflict::path_collision_key(Path::new(text));
    let input = format!("scan-file-v1\0{}\0{}", fold(source), fold(destination));
    let hash = input.bytes().fold(0xcbf2_9ce4_8422_2325_u64, |hash, byte| {
        (hash ^ u64::from(byte)).wrapping_mul(0x0100_0000_01b3)
    });
    format!("{hash:016x}.{EXTENSION}")
}

/// Writes a saved scan as a pass goes.
pub struct Writer {
    file: BufWriter<File>,
    flushed: Instant,
    /// Marks that are held back, with when each was made.
    held: VecDeque<(Instant, Mark)>,
    hold: Duration,
    /// Lines were written that are not on the disk yet.
    unflushed: bool,
}

impl Writer {
    /// Begins the file at `path`, in place of one that is there, with its
    /// first line on the disk.
    pub fn create(path: &Path, header: &Header) -> std::io::Result<Self> {
        if let Some(folder) = path.parent() {
            // crash-point: the folder for saved scans is SumaFile's own, beside its lists.
            fs::create_dir_all(folder)?;
        }
        // crash-point: a saved scan is no part of a transfer's destination; a file cut short is read up to its last whole line.
        let mut file = BufWriter::new(File::create(path)?);
        let line = serde_json::to_string(header).map_err(std::io::Error::other)?;
        // crash-point: as above.
        file.write_all(line.as_bytes())?;
        // crash-point: as above.
        file.write_all(b"\n")?;
        file.flush()?;
        Ok(Self {
            file,
            flushed: Instant::now(),
            held: VecDeque::new(),
            hold: Duration::ZERO,
            unflushed: false,
        })
    }

    /// Holds every mark back for `hold` before it is written: for a pass
    /// that gives files their names (see [`HOLD`]).
    pub fn holding(mut self, hold: Duration) -> Self {
        self.hold = hold;
        self
    }

    /// Adds a mark. It is written once it has been held for as long as
    /// this writer holds marks back, with the next mark or the next
    /// [`Self::tick`], and reaches the disk within a second of that.
    pub fn mark(&mut self, mark: &Mark) -> std::io::Result<()> {
        self.held.push_back((Instant::now(), mark.clone()));
        self.tick()
    }

    /// Writes the marks that have been held long enough.
    pub fn tick(&mut self) -> std::io::Result<()> {
        while self
            .held
            .front()
            .is_some_and(|(made, _)| made.elapsed() >= self.hold)
        {
            let (_, mark) = self.held.pop_front().expect("a mark at the front");
            // crash-point: delegates to the saved scan cache writer below.
            self.write(&mark)?;
        }
        if self.unflushed && self.flushed.elapsed() >= FLUSH_EVERY {
            self.flush()?;
        }
        Ok(())
    }

    /// Forgets the marks that are still held back: what they speak of may
    /// not have reached the drive (it dropped out).
    pub fn forget_held(&mut self) {
        self.held.clear();
    }

    /// The pass has ended. Marks that were held long enough are written;
    /// the others only when the pass ended as it should (`clean`), not
    /// when it was cancelled, stopped or cut short.
    pub fn end(&mut self, clean: bool) -> std::io::Result<()> {
        self.tick()?;
        if clean {
            while let Some((_, mark)) = self.held.pop_front() {
                // crash-point: delegates to the saved scan cache writer below.
                self.write(&mark)?;
            }
        }
        self.held.clear();
        self.flush()
    }

    fn write(&mut self, mark: &Mark) -> std::io::Result<()> {
        let (mut f, mut w, mut p, mut pw) = (None, None, None, None);
        match mark {
            Mark::Finished(relative) => f = Some(relative.clone()),
            Mark::Whole(relative) => w = Some(relative.clone()),
            Mark::Present(relative) => p = Some(relative.clone()),
            Mark::PresentWhole(relative) => pw = Some(relative.clone()),
        }
        let line = Line { f, w, p, pw };
        let line = serde_json::to_string(&line).map_err(std::io::Error::other)?;
        // crash-point: as in `create`.
        self.file.write_all(line.as_bytes())?;
        // crash-point: as in `create`.
        self.file.write_all(b"\n")?;
        self.unflushed = true;
        Ok(())
    }

    pub fn flush(&mut self) -> std::io::Result<()> {
        self.flushed = Instant::now();
        self.unflushed = false;
        self.file.flush()
    }
}

/// What a saved scan says in short, for the question before a copy.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Summary {
    /// The selected folder is whole: a pass that uses the scan reads
    /// nothing of it.
    pub whole: bool,
    /// The folders it calls finished or whole, apart from those below a
    /// whole one, which are not named.
    pub folders: u64,
    /// Seconds since 1970 at which the oldest of its marks was made.
    pub since: u64,
}

/// A saved scan, read back.
#[derive(Debug)]
pub struct SavedScan {
    pub header: Header,
    finished: HashSet<String>,
    whole: HashSet<String>,
    /// The folders in which nothing was missing, and those of which that
    /// holds for everything below them too ([`Mark::Present`]). They count
    /// for a pass under Skip only: see [`Self::under`].
    present: HashSet<String>,
    present_whole: HashSet<String>,
}

/// The answer under which a folder with nothing missing needs no visit: a
/// pass that leaves every file that is there.
const LEAVES_WHAT_IS_THERE: &str = "skip";

impl SavedScan {
    /// Reads the scan at `path` of copying `source` into `destination`.
    /// `None` when there is none to use: no file, one of another version
    /// or of other folders, one too large, or one that is too old, which is
    /// then deleted: last written, or with a mark made, more than
    /// [`KEPT_FOR`] before `now`. A last line that was cut short is left
    /// out.
    pub fn read(path: &Path, source: &str, destination: &str, now: SystemTime) -> Option<Self> {
        let about = fs::metadata(path).ok()?;
        let written = about.modified().ok()?;
        let too_old = |since: SystemTime| now.duration_since(since).unwrap_or_default() > KEPT_FOR;
        let discard = || {
            // crash-point: an old saved scan is SumaFile's own file, and nothing reads it again.
            let _ = fs::remove_file(path);
        };
        if too_old(written) {
            discard();
            return None;
        }
        if about.len() > MOST_BYTES {
            return None;
        }
        let mut lines = BufReader::new(File::open(path).ok()?).lines();
        let header: Header = serde_json::from_str(&lines.next()?.ok()?).ok()?;
        if header.v != VERSION {
            return None;
        }
        // The file is named by a hash of its two folders: the folders
        // themselves say whether it is theirs.
        let same = |one: &str, other: &str| {
            crate::path_conflict::path_collision_key(Path::new(one))
                == crate::path_conflict::path_collision_key(Path::new(other))
        };
        if !same(&header.source, source) || !same(&header.destination, destination) {
            return None;
        }
        // A number of seconds too large to be a time is not one a pass
        // wrote, and adding it to a time would panic: such a file is no
        // scan. It is left as it is, and goes when it is old by its own date.
        let since = UNIX_EPOCH.checked_add(Duration::from_secs(header.since()))?;
        if too_old(since) {
            drop(lines);
            discard();
            return None;
        }
        let (mut finished, mut whole) = (HashSet::new(), HashSet::new());
        let (mut present, mut present_whole) = (HashSet::new(), HashSet::new());
        for line in lines {
            // A line that is no mark ends the file: the pass was cut short
            // while it wrote it.
            let Some(Line { f, w, p, pw }) =
                line.ok().and_then(|line| serde_json::from_str(&line).ok())
            else {
                break;
            };
            if let Some(relative) = w {
                whole.insert(relative);
            } else if let Some(relative) = f {
                finished.insert(relative);
            } else if let Some(relative) = pw {
                present_whole.insert(relative);
            } else if let Some(relative) = p {
                present.insert(relative);
            }
        }
        Some(Self {
            header,
            finished,
            whole,
            present,
            present_whole,
        })
    }

    /// The scan as a pass under `answer` goes by it. To a pass that leaves
    /// every file that is there, a folder in which nothing was missing is
    /// finished: it would copy nothing into it. To every other pass such a
    /// folder is one to read, since a file in it may be one to replace or
    /// to ask about.
    #[must_use]
    pub fn under(mut self, answer: &str) -> Self {
        if answer == LEAVES_WHAT_IS_THERE {
            self.finished.extend(self.present.drain());
            self.whole.extend(self.present_whole.drain());
        } else {
            self.present.clear();
            self.present_whole.clear();
        }
        self
    }

    /// What the folder at `relative`, below the selected folder, is to
    /// this scan. A folder below a whole one is whole.
    pub fn state(&self, relative: &str) -> State {
        let below_whole = Path::new(relative)
            .ancestors()
            .any(|above| self.whole.contains(above.to_string_lossy().as_ref()));
        if below_whole {
            State::Whole
        } else if self.finished.contains(relative) {
            State::Finished
        } else {
            State::Unknown
        }
    }

    /// Whether a pass with this answer and check mode may go by the scan:
    /// when it would do nothing in a folder the scan calls finished.
    ///
    /// Every file directly in such a folder was at the destination, which
    /// is all Skip asks. What more the marks say depends on the answer they
    /// were made under. A copy with nothing decided, Replace and Replace
    /// different leave a file only when it is the same by the check of the
    /// pass, and a comparison marks a folder only when its files are the
    /// same by size and time. Such a scan holds for those three answers
    /// under the same check, and under size alone, which every "the same"
    /// includes; one made by size and time holds for Replace older as well,
    /// since the same time is not an older one. A scan made under any other
    /// answer holds for that answer and check, and for Skip.
    pub fn usable_by(&self, answer: &str, check: &str) -> bool {
        let made = self.header.answer.as_str();
        if answer == "skip" || (made == answer && self.header.check == check) {
            return true;
        }
        // The check its finished folders' files are the same by.
        let same_by = match made {
            COMPARED => "size_and_mod_time",
            "error" | "replace" | "replace_different" => self.header.check.as_str(),
            _ => return false,
        };
        match answer {
            "error" | "replace" | "replace_different" => same_by == check || check == "size_only",
            "replace_older" => {
                same_by == "size_and_mod_time" && matches!(check, "size_and_mod_time" | "size_only")
            }
            _ => false,
        }
    }

    pub fn summary(&self) -> Summary {
        Summary {
            whole: self.whole.contains(""),
            // A folder that was finished and became whole later has a
            // line for each.
            folders: self.finished.union(&self.whole).count() as u64,
            since: self.header.since(),
        }
    }

    /// [`Self::summary`] of the scan as a pass under `answer` goes by it
    /// ([`Self::under`]).
    pub fn summary_under(&self, answer: &str) -> Summary {
        if answer != LEAVES_WHAT_IS_THERE {
            return self.summary();
        }
        let named: HashSet<&String> = self
            .finished
            .iter()
            .chain(&self.whole)
            .chain(&self.present)
            .chain(&self.present_whole)
            .collect();
        Summary {
            whole: self.whole.contains("") || self.present_whole.contains(""),
            folders: named.len() as u64,
            since: self.header.since(),
        }
    }
}

/// The file a scan of `source` into `destination` is saved in, in `folder`.
pub fn path_in(folder: &Path, source: &str, destination: &str) -> PathBuf {
    folder.join(file_name(source, destination))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn finished(relative: &str) -> Mark {
        Mark::Finished(relative.to_string())
    }

    fn whole(relative: &str) -> Mark {
        Mark::Whole(relative.to_string())
    }

    /// A folder without subfolders is whole when it has been read and its
    /// last file has its outcome, whichever comes last.
    #[test]
    fn a_folder_is_whole_when_it_is_read_and_its_files_are_there() {
        let mut ledger = Ledger::new();
        let root = ledger.folder(None, "");
        ledger.file_sent(root);
        ledger.file_sent(root);
        assert_eq!(ledger.file_ended(root, true), []);
        assert_eq!(ledger.listed(root), [], "one file is still being copied");
        assert_eq!(ledger.file_ended(root, true), [whole("")]);

        // Read last: its files were done before the listing ended.
        let mut ledger = Ledger::new();
        let root = ledger.folder(None, "");
        ledger.file_sent(root);
        assert_eq!(ledger.file_ended(root, true), []);
        assert_eq!(ledger.listed(root), [whole("")]);

        // No file went to a worker: every one was settled by the scan.
        let mut ledger = Ledger::new();
        let root = ledger.folder(None, "");
        assert_eq!(ledger.listed(root), [whole("")]);
    }

    /// A file that failed, or was left as a conflict, keeps its folder from
    /// being finished, and with it every folder above from being whole.
    #[test]
    fn a_file_that_is_not_there_keeps_its_folder_open() {
        let mut ledger = Ledger::new();
        let root = ledger.folder(None, "");
        let a = ledger.folder(Some(root), "a");
        let b = ledger.folder(Some(root), "b");
        assert_eq!(ledger.listed(root), [finished("")]);
        ledger.file_sent(a);
        assert_eq!(ledger.listed(a), []);
        assert_eq!(ledger.file_ended(a, false), []);
        assert_eq!(ledger.listed(b), [whole("b")]);
        // Nothing more comes: the selected folder is finished, not whole.
    }

    /// A folder that could not be read is not finished.
    #[test]
    fn a_folder_that_could_not_be_read_is_not_finished() {
        let mut ledger = Ledger::new();
        let root = ledger.folder(None, "");
        let a = ledger.folder(Some(root), "a");
        ledger.spoil(a);
        assert_eq!(ledger.listed(a), []);
        assert_eq!(ledger.listed(root), [finished("")]);
    }

    /// Whole goes upward: a folder is whole when it is finished and the
    /// last of its subfolders has become whole.
    #[test]
    fn a_folder_is_whole_when_everything_below_it_is() {
        let mut ledger = Ledger::new();
        let root = ledger.folder(None, "");
        let a = ledger.folder(Some(root), "a");
        let deep = ledger.folder(Some(a), "a/deep");
        let b = ledger.folder(Some(root), "b");
        assert_eq!(ledger.listed(root), [finished("")]);
        assert_eq!(ledger.listed(a), [finished("a")]);
        assert_eq!(ledger.listed(b), [whole("b")]);
        ledger.file_sent(deep);
        assert_eq!(ledger.listed(deep), []);
        assert_eq!(
            ledger.file_ended(deep, true),
            [whole("a/deep"), whole("a"), whole("")]
        );
    }

    /// A folder an earlier scan called whole is not read, and counts as
    /// whole for the folder above it.
    #[test]
    fn a_folder_that_was_whole_before_counts_without_being_read() {
        let mut ledger = Ledger::new();
        let root = ledger.folder(None, "");
        assert_eq!(ledger.whole(Some(root), "a"), [whole("a")]);
        assert_eq!(ledger.whole(Some(root), "b"), [whole("b")]);
        assert_eq!(ledger.listed(root), [whole("")]);
    }

    fn scans() -> PathBuf {
        let folder = crate::test_folder().join(format!(
            "sumafile_saved_scan_{}_{}",
            std::process::id(),
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        fs::create_dir_all(&folder).unwrap();
        folder
    }

    #[test]
    fn a_saved_scan_is_read_back_as_it_was_written() {
        let folder = scans();
        let path = path_in(&folder, r"D:\Photos\2019", r"\\nas\photos\2019");
        let header = Header::new(
            r"D:\Photos\2019",
            r"\\nas\photos\2019",
            "skip",
            "size_and_mod_time",
        );
        let mut writer = Writer::create(&path, &header).unwrap();
        for mark in [
            finished(""),
            whole("july"),
            finished("august"),
            whole("august/day 1"),
        ] {
            writer.mark(&mark).unwrap();
        }
        writer.flush().unwrap();

        let scan = SavedScan::read(
            &path,
            r"D:\Photos\2019",
            r"\\nas\photos\2019",
            SystemTime::now(),
        )
        .expect("a scan to use");

        assert_eq!(scan.header, header);
        assert_eq!(scan.state(""), State::Finished);
        assert_eq!(scan.state("july"), State::Whole);
        assert_eq!(
            scan.state("july/deep/deeper"),
            State::Whole,
            "below a whole folder"
        );
        assert_eq!(scan.state("august"), State::Finished);
        assert_eq!(scan.state("august/day 1"), State::Whole);
        assert_eq!(scan.state("august/day 2"), State::Unknown);
        assert_eq!(scan.state("september"), State::Unknown);
        let summary = scan.summary();
        assert_eq!((summary.whole, summary.folders), (false, 4));
        // A folder that was finished before it was whole is one folder.
        writer.mark(&whole("august")).unwrap();
        writer.flush().unwrap();
        let later = SavedScan::read(
            &path,
            r"D:\Photos\2019",
            r"\\nas\photos\2019",
            SystemTime::now(),
        )
        .unwrap();
        assert_eq!(later.summary().folders, 4);
        assert_eq!(later.state("august/day 2"), State::Whole);
        assert_eq!(summary.since, header.started);
        let _ = fs::remove_dir_all(folder);
    }

    /// A comparison also tells of the folders in which no file is missing,
    /// though some are of another size or time. A pass that leaves every
    /// file that is there (Skip) has nothing to do in such a folder, and
    /// every other pass has: the mark is finished to the one and nothing
    /// to the others.
    #[test]
    fn a_folder_with_nothing_missing_is_finished_for_skip_alone() {
        let folder = scans();
        let path = folder.join("present.scan");
        let header = Header::new("a", "b", COMPARED, "size_and_mod_time");
        let mut writer = Writer::create(&path, &header).unwrap();
        // The selected folder: nothing missing in it, and a folder below it
        // with a file to copy.
        writer.mark(&Mark::Present(String::new())).unwrap();
        writer.mark(&whole("same")).unwrap();
        // Files of another time, here and in a folder below.
        writer.mark(&Mark::PresentWhole("times".into())).unwrap();
        // Its own files are the same, and below it some are not.
        writer.mark(&finished("mixed")).unwrap();
        writer.mark(&Mark::PresentWhole("mixed".into())).unwrap();
        writer.flush().unwrap();
        drop(writer);
        let read = || SavedScan::read(&path, "a", "b", SystemTime::now()).expect("a scan to use");

        // As it is read, it says what holds under every answer.
        let scan = read();
        assert_eq!(scan.state(""), State::Unknown);
        assert_eq!(scan.state("times"), State::Unknown);
        assert_eq!(scan.state("times/deep"), State::Unknown);
        assert_eq!(scan.state("mixed"), State::Finished);
        assert_eq!(scan.state("same"), State::Whole);
        assert_eq!(
            (scan.summary().whole, scan.summary().folders),
            (false, 2),
            "mixed and same"
        );

        let skip = read().under("skip");
        assert_eq!(skip.state(""), State::Finished);
        assert_eq!(skip.state("times"), State::Whole);
        assert_eq!(
            skip.state("times/deep"),
            State::Whole,
            "below a whole folder"
        );
        assert_eq!(skip.state("mixed"), State::Whole);
        assert_eq!(skip.state("same"), State::Whole);
        assert_eq!(skip.state("part"), State::Unknown);
        assert_eq!((skip.summary().whole, skip.summary().folders), (false, 4));

        for answer in ["error", "replace", "replace_different", "replace_older"] {
            let other = read().under(answer);
            assert_eq!(other.state(""), State::Unknown, "{answer}");
            assert_eq!(other.state("times"), State::Unknown, "{answer}");
            assert_eq!(other.state("mixed"), State::Finished, "{answer}");
            assert_eq!(other.state("same"), State::Whole, "{answer}");
            assert_eq!(other.summary().folders, 2, "{answer}");
        }

        // What the question before a copy counts, for each answer.
        assert_eq!(read().summary_under("skip").folders, 4);
        assert_eq!(read().summary_under("error").folders, 2);
        let _ = fs::remove_dir_all(folder);
    }

    /// A selected folder in which nothing is missing anywhere is whole to
    /// a pass under Skip: it reads nothing of it.
    #[test]
    fn a_selected_folder_with_nothing_missing_is_whole_for_skip() {
        let folder = scans();
        let path = folder.join("present-whole.scan");
        let header = Header::new("a", "b", COMPARED, "size_and_mod_time");
        let mut writer = Writer::create(&path, &header).unwrap();
        writer.mark(&Mark::PresentWhole(String::new())).unwrap();
        writer.flush().unwrap();
        drop(writer);
        let read = || SavedScan::read(&path, "a", "b", SystemTime::now()).expect("a scan to use");

        assert!(read().summary_under("skip").whole);
        assert!(!read().summary_under("error").whole);
        assert_eq!(read().under("skip").state("any/folder"), State::Whole);
        assert_eq!(read().under("error").state(""), State::Unknown);
        // The marks have lines of their own, which a SumaFile that does
        // not know them reads as no mark.
        let text = fs::read_to_string(&path).unwrap();
        assert_eq!(text.lines().nth(1), Some(r#"{"pw":""}"#));
        let _ = fs::remove_dir_all(folder);
    }

    /// A pass that was cut short while it wrote a line leaves half of one:
    /// what came before it is used.
    #[test]
    fn a_last_line_that_was_cut_short_is_left_out() {
        let folder = scans();
        let path = folder.join("torn.scan");
        let header = Header::new("a", "b", "skip", "size_only");
        let mut writer = Writer::create(&path, &header).unwrap();
        writer.mark(&whole("one")).unwrap();
        writer.flush().unwrap();
        drop(writer);
        let mut text = fs::read_to_string(&path).unwrap();
        text.push_str("{\"w\":\"tw");
        fs::write(&path, text).unwrap();

        let scan = SavedScan::read(&path, "a", "b", SystemTime::now()).expect("a scan to use");

        assert_eq!(scan.state("one"), State::Whole);
        assert_eq!(scan.state("tw"), State::Unknown);
        assert_eq!(scan.summary().folders, 1);
        let _ = fs::remove_dir_all(folder);
    }

    /// Too old, of another version, too large, or not a scan: not used. An
    /// old one is deleted when it is met.
    #[test]
    fn a_scan_that_is_old_or_strange_is_not_used() {
        let folder = scans();
        let now = SystemTime::now();
        let header = Header::new("a", "b", "skip", "size_only");

        let old = folder.join("old.scan");
        Writer::create(&old, &header).unwrap();
        let a_week_on = now + KEPT_FOR + Duration::from_secs(60);
        assert!(
            SavedScan::read(&old, "a", "b", now + KEPT_FOR - Duration::from_secs(60)).is_some()
        );
        assert!(SavedScan::read(&old, "a", "b", a_week_on).is_none());
        assert!(!old.exists(), "an old scan is deleted when it is met");

        let later = folder.join("later.scan");
        Writer::create(
            &later,
            &Header {
                v: VERSION + 1,
                ..header.clone()
            },
        )
        .unwrap();
        assert!(SavedScan::read(&later, "a", "b", now).is_none());
        assert!(later.exists(), "it is for the SumaFile that wrote it");

        let strange = folder.join("strange.scan");
        fs::write(&strange, "not a scan\n").unwrap();
        assert!(SavedScan::read(&strange, "a", "b", now).is_none());
        assert!(SavedScan::read(&folder.join("none.scan"), "a", "b", now).is_none());
        let _ = fs::remove_dir_all(folder);
    }

    /// A scan is used by a pass that would do nothing in the folders it
    /// calls finished. Every file in one of them is at the destination,
    /// which is all Skip asks. A copy with nothing decided, Replace and
    /// Replace different leave a file only when it is the same by the
    /// check, and a comparison marks a folder only when its files are the
    /// same by size and time: such a scan holds for each of those answers
    /// under the same check, and under size alone. What Skip called
    /// finished may hold files a rule would replace.
    #[test]
    fn a_scan_is_used_by_a_pass_that_would_do_nothing_there() {
        let folder = scans();
        let made = |answer: &str, check: &str| {
            let path = folder.join(format!("{answer}-{check}.scan"));
            Writer::create(&path, &Header::new("a", "b", answer, check)).unwrap();
            SavedScan::read(&path, "a", "b", SystemTime::now()).unwrap()
        };
        const CHECKS: [&str; 4] = ["size_and_mod_time", "size_only", "checksum", "ignore_times"];
        const ANSWERS: [&str; 5] = [
            "error",
            "skip",
            "replace",
            "replace_different",
            "replace_older",
        ];
        // The answers a scan is used under, for each check of the pass.
        let used = |scan: &SavedScan| -> Vec<(&str, Vec<&str>)> {
            CHECKS
                .into_iter()
                .map(|check| {
                    let answers = ANSWERS
                        .into_iter()
                        .filter(|answer| scan.usable_by(answer, check))
                        .collect();
                    (check, answers)
                })
                .collect()
        };
        let same = vec!["error", "skip", "replace", "replace_different"];
        let same_or_not_older = vec![
            "error",
            "skip",
            "replace",
            "replace_different",
            "replace_older",
        ];

        // Every file is there: Skip leaves it, whatever the check.
        let skip = made("skip", "size_and_mod_time");
        for (check, answers) in used(&skip) {
            assert_eq!(answers, ["skip"], "made by Skip, used by {check}");
        }

        // The same by size and time: not older either.
        for answer in ["error", "replace", "replace_different", COMPARED] {
            let scan = made(answer, "size_and_mod_time");
            assert_eq!(
                used(&scan),
                [
                    ("size_and_mod_time", same_or_not_older.clone()),
                    ("size_only", same_or_not_older.clone()),
                    ("checksum", vec!["skip"]),
                    ("ignore_times", vec!["skip"]),
                ],
                "made by {answer}"
            );
        }

        // The same contents are the same size, and may have another time.
        let read = made("replace_different", "checksum");
        assert_eq!(
            used(&read),
            [
                ("size_and_mod_time", vec!["skip"]),
                ("size_only", same.clone()),
                ("checksum", same.clone()),
                ("ignore_times", vec!["skip"]),
            ]
        );

        // The same size says nothing of the time, or of the contents.
        let sized = made("error", "size_only");
        assert_eq!(
            used(&sized),
            [
                ("size_and_mod_time", vec!["skip"]),
                ("size_only", same.clone()),
                ("checksum", vec!["skip"]),
                ("ignore_times", vec!["skip"]),
            ]
        );

        // Not older, and maybe not the same: for the same rule, and Skip.
        let older = made("replace_older", "size_and_mod_time");
        assert_eq!(
            used(&older),
            [
                ("size_and_mod_time", vec!["skip", "replace_older"]),
                ("size_only", vec!["skip"]),
                ("checksum", vec!["skip"]),
                ("ignore_times", vec!["skip"]),
            ]
        );

        // An answer this rule does not know holds for itself alone.
        let other = made("keep_both", "size_only");
        assert!(other.usable_by("keep_both", "size_only"));
        assert!(!other.usable_by("keep_both", "checksum"));
        assert!(!other.usable_by("error", "size_only"));
        let _ = fs::remove_dir_all(folder);
    }

    /// One file for a pair of folders, whatever the case they are written
    /// in, and another for the same folders the other way round.
    #[test]
    fn a_scan_is_filed_by_its_two_folders() {
        let name = file_name(r"D:\Photos", r"\\nas\photos");
        assert_eq!(name, file_name(r"d:\photos", r"\\NAS\Photos"));
        assert_ne!(name, file_name(r"\\nas\photos", r"D:\Photos"));
        assert_ne!(name, file_name(r"D:\Photos", r"\\nas\other"));
        assert!(name.ends_with(".scan") && name.len() == 16 + 5, "{name}");
    }

    /// The file is named by a hash of its two folders. Should two pairs
    /// ever share a name, the folders in the file say whose it is.
    #[test]
    fn a_scan_of_other_folders_is_not_used() {
        let folder = scans();
        let path = folder.join("pair.scan");
        Writer::create(
            &path,
            &Header::new(r"D:\Photos", r"E:\Backup", "skip", "size_only"),
        )
        .unwrap();
        let now = SystemTime::now();
        assert!(SavedScan::read(&path, r"d:\photos", r"E:\BACKUP", now).is_some());
        assert!(SavedScan::read(&path, r"D:\Other", r"E:\Backup", now).is_none());
        assert!(SavedScan::read(&path, r"D:\Photos", r"E:\Other", now).is_none());
        let _ = fs::remove_dir_all(folder);
    }

    /// A pass that goes by an earlier scan carries its marks unseen, and
    /// with them their age. The seven days are counted from the oldest
    /// mark, however lately the file was written.
    #[test]
    fn a_scan_is_as_old_as_the_oldest_mark_it_carries() {
        let folder = scans();
        let path = folder.join("carried.scan");
        let now = SystemTime::now();
        let seconds = |time: SystemTime| time.duration_since(UNIX_EPOCH).unwrap().as_secs();
        let six_days = Duration::from_secs(6 * 24 * 60 * 60);
        let earlier = Header {
            started: seconds(now - six_days),
            ..Header::new("a", "b", "skip", "size_only")
        };
        let carrying = Header::new("a", "b", "skip", "size_only").carrying(&earlier);
        assert_eq!(carrying.since(), earlier.started);
        // Carried again, it stays as old.
        let again = Header::new("a", "b", "skip", "size_only").carrying(&carrying);
        assert_eq!(again.since(), earlier.started);

        Writer::create(&path, &again).unwrap();
        let read = SavedScan::read(&path, "a", "b", now).expect("six days old");
        assert_eq!(read.summary().since, earlier.started);
        // Two days on its oldest mark is eight days old, though the file
        // was written two days ago.
        let two_days_on = now + Duration::from_secs(2 * 24 * 60 * 60);
        assert!(SavedScan::read(&path, "a", "b", two_days_on).is_none());
        assert!(!path.exists(), "it is deleted when it is met");
        let _ = fs::remove_dir_all(folder);
    }

    /// A copy's marks are held back before they are written: a name given
    /// a moment ago may not be on the drive yet. A pass that did not end as
    /// it should writes only what it had held long enough.
    #[test]
    fn a_copys_marks_are_held_back_before_they_are_written() {
        let folder = scans();
        let header = Header::new("a", "b", "skip", "size_only");
        let read = |path: &Path| SavedScan::read(path, "a", "b", SystemTime::now()).unwrap();
        let hold = Duration::from_millis(80);

        let path = folder.join("held.scan");
        let mut writer = Writer::create(&path, &header).unwrap().holding(hold);
        writer.mark(&whole("early")).unwrap();
        writer.flush().unwrap();
        assert_eq!(read(&path).state("early"), State::Unknown, "not yet");
        std::thread::sleep(hold + Duration::from_millis(20));
        writer.mark(&whole("late")).unwrap();
        // Cut short: what was held long enough is written, the rest is not.
        writer.end(false).unwrap();
        assert_eq!(read(&path).state("early"), State::Whole);
        assert_eq!(read(&path).state("late"), State::Unknown);

        // A pass that ended as it should writes everything.
        let path = folder.join("clean.scan");
        let mut writer = Writer::create(&path, &header).unwrap().holding(hold);
        writer.mark(&whole("late")).unwrap();
        writer.end(true).unwrap();
        assert_eq!(read(&path).state("late"), State::Whole);

        // A drive that dropped out: what is still held is forgotten.
        let path = folder.join("lost.scan");
        let mut writer = Writer::create(&path, &header).unwrap().holding(hold);
        writer.mark(&whole("unsure")).unwrap();
        writer.forget_held();
        writer.end(true).unwrap();
        assert_eq!(read(&path).state("unsure"), State::Unknown);
        let _ = fs::remove_dir_all(folder);
    }

    /// A mark that was written a moment after the file was last put on the
    /// disk is put there by a later tick, not only by the next mark: a
    /// pass that is killed keeps what it had marked a second before.
    #[test]
    fn a_written_mark_reaches_the_disk_with_a_later_tick() {
        let folder = scans();
        let path = folder.join("ticked.scan");
        let header = Header::new("a", "b", "skip", "size_only");
        let mut writer = Writer::create(&path, &header).unwrap();
        writer.mark(&whole("one")).unwrap();
        std::thread::sleep(FLUSH_EVERY + Duration::from_millis(100));
        writer.tick().unwrap();

        let scan = SavedScan::read(&path, "a", "b", SystemTime::now()).unwrap();
        assert_eq!(scan.state("one"), State::Whole);
        drop(writer);
        let _ = fs::remove_dir_all(folder);
    }
}

/// Many inputs nobody thought of, each made from its case's number
/// ([`crate::fuzz`]): what a saved scan is asked to be right about
/// whatever a pass does and whatever a crash leaves of its file.
#[cfg(test)]
mod properties {
    use super::*;
    use crate::fuzz::{self, Random};
    use std::path::{MAIN_SEPARATOR, MAIN_SEPARATOR_STR};

    fn scans(name: &str) -> PathBuf {
        let folder = crate::test_folder().join(format!(
            "sumafile_saved_scan_properties_{name}_{}_{}",
            std::process::id(),
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        fs::create_dir_all(&folder).unwrap();
        folder
    }

    /// A relative path of up to three of four names, or the selected
    /// folder itself.
    fn some_folder(random: &mut Random) -> String {
        let names = ["a", "b", "c d", "é"];
        let depth = random.below(4);
        (0..depth)
            .map(|_| *random.pick(&names))
            .collect::<Vec<_>>()
            .join(MAIN_SEPARATOR_STR)
    }

    fn some_mark(random: &mut Random) -> Mark {
        let folder = some_folder(random);
        match random.below(4) {
            0 => Mark::Finished(folder),
            1 => Mark::Whole(folder),
            2 => Mark::Present(folder),
            _ => Mark::PresentWhole(folder),
        }
    }

    /// The folder and every folder above it, the selected folder last.
    fn with_those_above(folder: &str) -> Vec<String> {
        let mut found = vec![folder.to_string()];
        let mut rest = folder;
        while let Some(at) = rest.rfind(MAIN_SEPARATOR) {
            rest = &rest[..at];
            found.push(rest.to_string());
        }
        if !folder.is_empty() {
            found.push(String::new());
        }
        found
    }

    /// What `marks` say of `folder` to a pass that leaves what is there
    /// (`skip`) and to any other, worked out from the rule and not from the
    /// reader.
    fn expected(marks: &[Mark], folder: &str, skip: bool) -> State {
        let says = |wanted: &Mark| marks.contains(wanted);
        let whole = with_those_above(folder).iter().any(|above| {
            says(&Mark::Whole(above.clone())) || (skip && says(&Mark::PresentWhole(above.clone())))
        });
        if whole {
            State::Whole
        } else if says(&Mark::Finished(folder.to_string()))
            || (skip && says(&Mark::Present(folder.to_string())))
        {
            State::Finished
        } else {
            State::Unknown
        }
    }

    fn written(path: &Path, marks: &[Mark]) -> Header {
        let header = Header::new("a source", "a destination", COMPARED, "size_and_mod_time");
        let mut writer = Writer::create(path, &header).unwrap();
        for mark in marks {
            writer.mark(mark).unwrap();
        }
        writer.end(true).unwrap();
        header
    }

    fn read(path: &Path) -> Option<SavedScan> {
        SavedScan::read(path, "a source", "a destination", SystemTime::now())
    }

    /// Whatever marks a pass wrote, in whatever order, the scan that is
    /// read back says of every folder what the marks say: to a pass under
    /// Skip, and to every other pass.
    #[test]
    fn what_is_read_back_is_what_the_marks_say() {
        let folder = scans("round_trip");
        let path = folder.join("any.scan");
        fuzz::cases(300, |_, random| {
            let marks: Vec<Mark> = (0..random.below(12)).map(|_| some_mark(random)).collect();
            written(&path, &marks);
            let probes: Vec<String> = (0..12).map(|_| some_folder(random)).collect();
            let scan = read(&path).expect("a scan that was just written");
            for probe in &probes {
                assert_eq!(
                    scan.state(probe),
                    expected(&marks, probe, false),
                    "{probe:?} of {marks:?}"
                );
            }
            let skip = read(&path).unwrap().under("skip");
            let other = read(&path).unwrap().under("replace_different");
            for probe in &probes {
                assert_eq!(
                    skip.state(probe),
                    expected(&marks, probe, true),
                    "{probe:?} of {marks:?} under Skip"
                );
                assert_eq!(
                    other.state(probe),
                    expected(&marks, probe, false),
                    "{probe:?} of {marks:?}"
                );
            }
        });
        let _ = fs::remove_dir_all(folder);
    }

    /// A file that was cut short anywhere (a crash, a power loss, a full
    /// disk) says what its whole lines say and nothing else. Cut within
    /// its first line it is no scan at all.
    #[test]
    fn a_file_cut_short_anywhere_says_what_its_whole_lines_say() {
        let folder = scans("cut_short");
        let path = folder.join("any.scan");
        fuzz::cases(120, |_, random| {
            let marks: Vec<Mark> = (0..1 + random.below(8))
                .map(|_| some_mark(random))
                .collect();
            written(&path, &marks);
            let whole = fs::read(&path).unwrap();
            // Where each line's own text ends, the line break not counted.
            let ends: Vec<usize> = whole
                .iter()
                .enumerate()
                .filter_map(|(at, byte)| (*byte == b'\n').then_some(at))
                .collect();
            assert_eq!(
                ends.len(),
                marks.len() + 1,
                "a line for the header and one for each mark"
            );
            for _ in 0..24 {
                let length = random.below(whole.len() + 1);
                fs::write(&path, &whole[..length]).unwrap();
                let lines = ends.iter().filter(|end| **end <= length).count();
                let scan = read(&path);
                if lines == 0 {
                    assert!(
                        scan.is_none(),
                        "{length} bytes are less than the first line"
                    );
                    continue;
                }
                let scan = scan.unwrap_or_else(|| panic!("{length} bytes hold the first line"));
                let kept = &marks[..lines - 1];
                let skip = read(&path).unwrap().under("skip");
                for probe in (0..8).map(|_| some_folder(random)) {
                    assert_eq!(
                        scan.state(&probe),
                        expected(kept, &probe, false),
                        "{probe:?} after {length} bytes of {marks:?}"
                    );
                    assert_eq!(
                        skip.state(&probe),
                        expected(kept, &probe, true),
                        "{probe:?} after {length} bytes of {marks:?}"
                    );
                }
            }
        });
        let _ = fs::remove_dir_all(folder);
    }

    /// The first line says when the pass began, in seconds since 1970. A
    /// number there that is too large to be a time is not one a pass wrote:
    /// the file is no scan, and reading it is no reason to stop. (Adding
    /// such a number to a time panics. A damaged file with a run of digits
    /// written twice has one; on Windows, where times end in the year
    /// 30828, thirteen digits are enough.)
    #[test]
    fn a_scan_that_says_it_began_at_no_time_is_not_used() {
        let folder = scans("no-time");
        let path = folder.join("any.scan");
        let with = |started: u64, since: u64| {
            let mut header = written(&path, &[Mark::Whole(String::new())]);
            header.started = started;
            header.since = since;
            let text = fs::read_to_string(&path).unwrap();
            let marks = text.split_once('\n').unwrap().1;
            let line = serde_json::to_string(&header).unwrap();
            fs::write(&path, format!("{line}\n{marks}")).unwrap();
            read(&path)
        };
        // As it was written, the scan is used.
        let now = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_secs();
        assert!(with(now, 0).is_some());
        // No time anywhere.
        assert!(with(u64::MAX, 0).is_none());
        assert!(with(u64::MAX, u64::MAX).is_none());
        assert!(with(u64::MAX / 2 + 1, 0).is_none());
        // A time on some systems and none on others: read without a panic
        // on both, whatever it is taken for.
        let _ = with(1_000_000_000_000, 0);
        let _ = with(u64::MAX / 2, 0);
        // The file is left as it is: it goes when it is old by its own date.
        assert!(with(u64::MAX, 0).is_none());
        assert!(path.exists());
        let _ = fs::remove_dir_all(folder);
    }

    /// A file with bytes that are not the writer's is read without a
    /// panic: it is no scan, or one of these two folders in this version.
    /// "These two folders" is what Windows takes for them: a name that
    /// differs in the case of a letter is the same folder, so a first line
    /// damaged in just that way is still this scan's (case 822 was the
    /// first to be).
    #[test]
    fn a_damaged_file_is_read_without_a_panic() {
        let folder = scans("damaged");
        let path = folder.join("any.scan");
        let mut used = 0u64;
        let same_folder = |one: &str, other: &str| {
            crate::path_conflict::path_collision_key(Path::new(one))
                == crate::path_conflict::path_collision_key(Path::new(other))
        };
        let damaged_files = fuzz::cases(600, |_, random| {
            let marks: Vec<Mark> = (0..random.below(8)).map(|_| some_mark(random)).collect();
            written(&path, &marks);
            let damaged = fuzz::mutate(random, &fs::read(&path).unwrap());
            fs::write(&path, &damaged).unwrap();
            if let Some(scan) = read(&path) {
                used += 1;
                assert_eq!(scan.header.v, VERSION);
                assert!(
                    same_folder(&scan.header.source, "a source"),
                    "{:?}",
                    scan.header.source
                );
                assert!(
                    same_folder(&scan.header.destination, "a destination"),
                    "{:?}",
                    scan.header.destination
                );
                let _ = scan.summary_under("skip");
                let scan = scan.under("skip");
                for _ in 0..4 {
                    let _ = scan.state(&some_folder(random));
                }
            }
        });
        // Both happen: a damaged first line is refused, a damaged mark is
        // not. Between a twelfth and eleven twelfths of the files are used,
        // however many there were.
        assert!(
            used * 12 > damaged_files && used * 12 < damaged_files * 11,
            "{used} of {damaged_files} damaged files were used"
        );
        let _ = fs::remove_dir_all(folder);
    }

    /// One folder of a made-up tree, and what a pass finds of it.
    struct Folder {
        parent: Option<usize>,
        /// Whether each file directly in it is at the destination in the end.
        files: Vec<bool>,
        /// Read to its end.
        listed: bool,
        /// Could not be read, or the pass left it.
        spoiled: bool,
    }

    /// The ledger tells a folder as whole exactly when the rule says so: it
    /// was read to its end, every file directly in it is at the
    /// destination, nothing spoiled it, and every folder below it is whole.
    /// It tells one as finished only when its own part of that holds. The
    /// order in which files end does not matter, and no mark is told twice.
    #[test]
    fn the_ledger_tells_whole_and_finished_by_the_rule() {
        fuzz::cases(400, |_, random| {
            let count = 1 + random.below(10);
            let tree: Vec<Folder> = (0..count)
                .map(|index| Folder {
                    parent: (index > 0).then(|| random.below(index)),
                    files: (0..random.below(4)).map(|_| !random.chance(5)).collect(),
                    listed: !random.chance(6),
                    spoiled: random.chance(7),
                })
                .collect();
            let finished = |index: usize| {
                let folder = &tree[index];
                folder.listed && !folder.spoiled && folder.files.iter().all(|there| *there)
            };
            let mut whole = vec![false; count];
            for index in (0..count).rev() {
                whole[index] = finished(index)
                    && (0..count).all(|child| tree[child].parent != Some(index) || whole[child]);
            }

            // A pass: each folder is read after the folder above it. Reading
            // one adds the folders below it and sends its files; the files
            // end whenever they do.
            let mut ledger = Ledger::new();
            let mut marks: Vec<Mark> = Vec::new();
            let mut numbers = vec![usize::MAX; count];
            let mut sent: Vec<(usize, bool)> = Vec::new();
            numbers[0] = ledger.folder(None, "0");
            for index in 0..count {
                for child in (0..count).filter(|child| tree[*child].parent == Some(index)) {
                    numbers[child] = ledger.folder(Some(numbers[index]), &child.to_string());
                }
                for there in &tree[index].files {
                    ledger.file_sent(numbers[index]);
                    sent.push((numbers[index], *there));
                }
                if tree[index].spoiled {
                    ledger.spoil(numbers[index]);
                }
                if tree[index].listed {
                    marks.extend(ledger.listed(numbers[index]));
                }
                while !sent.is_empty() && random.chance(2) {
                    let (folder, there) = sent.swap_remove(random.below(sent.len()));
                    marks.extend(ledger.file_ended(folder, there));
                }
            }
            while !sent.is_empty() {
                let (folder, there) = sent.swap_remove(random.below(sent.len()));
                marks.extend(ledger.file_ended(folder, there));
            }

            for (index, is_whole) in whole.iter().enumerate().take(count) {
                let name = index.to_string();
                let told_whole = marks
                    .iter()
                    .filter(|mark| **mark == Mark::Whole(name.clone()))
                    .count();
                let told_finished = marks
                    .iter()
                    .filter(|mark| **mark == Mark::Finished(name.clone()))
                    .count();
                assert!(
                    told_whole <= 1 && told_finished <= 1,
                    "folder {index} was told twice: {marks:?}"
                );
                assert_eq!(
                    told_whole == 1,
                    *is_whole,
                    "folder {index} whole, of {marks:?}"
                );
                if told_finished == 1 {
                    assert!(
                        finished(index),
                        "folder {index} was told finished: {marks:?}"
                    );
                }
                if finished(index) {
                    assert!(
                        told_whole + told_finished >= 1,
                        "folder {index} is finished and was not told: {marks:?}"
                    );
                }
            }
        });
    }
}
