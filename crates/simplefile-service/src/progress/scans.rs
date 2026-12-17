//! The saved scans of one pass: for each selected folder of a copy, which
//! folders below it are finished (`sumafile_transfer::saved_scan`).
//!
//! A pass writes one as it goes. When it was asked to, it also goes by the
//! one an earlier pass over the same two folders left: a folder that scan
//! calls whole is not read, and one it calls finished is read at the source
//! for its subfolders only.

use std::collections::HashSet;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, PoisonError};
use std::time::{Instant, SystemTime};
use sumafile_transfer::saved_scan::{self, Header, Ledger, Mark, SavedScan, State, Writer};

/// The passes that were asked to go by an earlier scan, by their ID. A pass
/// is asked through the request that starts it; the engine below learns it
/// here, as it learns a task's own settings by its ID.
static ASKED: Mutex<Option<HashSet<String>>> = Mutex::new(None);

/// The pass with this ID goes by the scans earlier passes saved.
pub(crate) fn use_earlier_for(operation_id: &str) {
    ASKED
        .lock()
        .unwrap_or_else(PoisonError::into_inner)
        .get_or_insert_with(HashSet::new)
        .insert(operation_id.to_string());
}

/// The pass with this ID has ended: whether it was asked is forgotten, also
/// when it ended before it began a scan.
pub(crate) fn forget(operation_id: &str) {
    asked(operation_id);
}

/// The files of the scans that passes are writing now. Two passes over the
/// same two folders at once (a copy and a comparison) would write one file
/// through two handles, and their lines would mix under one first line: the
/// second saves none.
static WRITING: Mutex<Option<HashSet<PathBuf>>> = Mutex::new(None);

/// Whether the pass with this ID was asked to; asked once, it is forgotten.
fn asked(operation_id: &str) -> bool {
    ASKED
        .lock()
        .unwrap_or_else(PoisonError::into_inner)
        .as_mut()
        .is_some_and(|asked| asked.remove(operation_id))
}

/// Where the tests keep saved scans, for the destinations below a folder.
#[cfg(test)]
static KEPT_UNDER: Mutex<Vec<(PathBuf, PathBuf)>> = Mutex::new(Vec::new());

/// Saved scans of passes into folders below `root` are kept in `scans`.
#[cfg(test)]
pub(crate) fn keep_under(root: &Path, scans: &Path) {
    KEPT_UNDER
        .lock()
        .unwrap_or_else(PoisonError::into_inner)
        .push((root.to_path_buf(), scans.to_path_buf()));
}

/// The folder for saved scans: `scans`, beside the lists of running
/// transfers. `None` when the service has no folder for its data.
pub(crate) fn directory(destination: &Path) -> Option<PathBuf> {
    #[cfg(test)]
    {
        let kept = KEPT_UNDER.lock().unwrap_or_else(PoisonError::into_inner);
        if let Some((_, scans)) = kept.iter().find(|(root, _)| destination.starts_with(root)) {
            return Some(scans.clone());
        }
    }
    let _ = destination;
    sumafile_transfer::open_list::directory()
        .and_then(|lists| lists.parent().map(|data| data.join("scans")))
}

/// The scan of one selected folder while its pass runs.
struct Root {
    ledger: Ledger,
    /// For a comparison: the same folders, told when nothing is missing in
    /// them (`Mark::Present`). A folder is in both ledgers under one
    /// number.
    present: Option<Ledger>,
    writer: Option<Writer>,
    /// What an earlier pass saved, when this pass goes by it.
    earlier: Option<SavedScan>,
    /// The file this pass writes, for as long as it does.
    writing: Option<PathBuf>,
}

impl Drop for Root {
    fn drop(&mut self) {
        if let Some(path) = &self.writing {
            if let Some(writing) = WRITING
                .lock()
                .unwrap_or_else(PoisonError::into_inner)
                .as_mut()
            {
                writing.remove(path);
            }
        }
    }
}

impl Root {
    /// Writes what the two ledgers told of one event: `marks` of folders
    /// that are finished, and `present` of folders in which nothing is
    /// missing. A folder that is finished needs no second line to say that
    /// nothing is missing in it.
    fn write_both(&mut self, marks: Vec<Mark>, present: Vec<Mark>) {
        let present: Vec<Mark> = present
            .into_iter()
            .filter_map(|mark| match mark {
                Mark::Whole(folder) => (!marks.contains(&Mark::Whole(folder.clone())))
                    .then_some(Mark::PresentWhole(folder)),
                Mark::Finished(folder) => (!marks.contains(&Mark::Finished(folder.clone()))
                    && !marks.contains(&Mark::Whole(folder.clone())))
                .then_some(Mark::Present(folder)),
                other => Some(other),
            })
            .collect();
        self.write(marks);
        self.write(present);
    }

    fn write(&mut self, marks: Vec<Mark>) {
        let Some(writer) = &mut self.writer else {
            return;
        };
        for mark in &marks {
            if let Err(error) = writer.mark(mark) {
                // Without its file the pass goes on as it would have.
                log::warn!("Could not write a saved scan, and stopped writing it: {error}");
                self.writer = None;
                return;
            }
        }
    }
}

/// The saved scans of a pass, one for each of its selected folders.
pub(crate) struct Scans {
    roots: Vec<Mutex<Option<Root>>>,
}

/// What a pass says of itself when its scans begin.
pub(crate) struct Pass<'a> {
    pub operation_id: &'a str,
    /// The check mode, as the file of a scan names it.
    pub check: &'a str,
    /// Whether marks are held back before they are written
    /// (`saved_scan::HOLD`): for a pass that gives files their names. A
    /// comparison names nothing.
    pub holds: bool,
    /// Whether the pass writes scans: a copy whose files are flushed.
    pub writes: bool,
    /// Whether the pass also tells where nothing is missing
    /// ([`Scans::nothing_missing`]): a comparison, which sees every file
    /// of a folder at both ends and does nothing about it.
    pub presence: bool,
}

impl Scans {
    /// No scan is written or used: a move, or a pass without folders.
    pub(crate) fn none(roots: usize) -> Self {
        Self {
            roots: (0..roots).map(|_| Mutex::new(None)).collect(),
        }
    }

    /// Begins a scan for each of `roots` (a selected folder, the folder it
    /// is copied into, and the answer for files that are there, as the
    /// file of a scan names it; `None` for a selected item that has none),
    /// and reads the earlier one of each when the pass was asked to go by
    /// it and it was made under that answer.
    pub(crate) fn begin(pass: &Pass<'_>, roots: &[Option<(PathBuf, PathBuf, &str)>]) -> Self {
        let uses_earlier = asked(pass.operation_id);
        let scans = roots
            .iter()
            .map(|root| {
                let (source, destination, answer) = root.as_ref()?;
                let folder = directory(destination)?;
                let (source, destination) =
                    (source.to_string_lossy(), destination.to_string_lossy());
                let path = saved_scan::path_in(&folder, &source, &destination);
                let earlier = uses_earlier
                    .then(|| SavedScan::read(&path, &source, &destination, SystemTime::now()))
                    .flatten()
                    .filter(|scan| scan.usable_by(answer, pass.check))
                    // To a pass that leaves what is there, a folder with
                    // nothing missing is finished as well.
                    .map(|scan| scan.under(answer));
                // One pass writes a scan's file at a time.
                let free = pass.writes
                    && WRITING
                        .lock()
                        .unwrap_or_else(PoisonError::into_inner)
                        .get_or_insert_with(HashSet::new)
                        .insert(path.clone());
                let writer = free.then(|| {
                    // A scan that carries the marks of an earlier one is
                    // as old as they are.
                    let mut header = Header::new(&source, &destination, answer, pass.check);
                    if let Some(earlier) = &earlier {
                        header = header.carrying(&earlier.header);
                    }
                    let hold = if pass.holds {
                        saved_scan::HOLD
                    } else {
                        std::time::Duration::ZERO
                    };
                    Writer::create(&path, &header)
                        .map(|writer| writer.holding(hold))
                        .map_err(|error| log::warn!("Could not begin a saved scan: {error}"))
                        .ok()
                });
                Some(Root {
                    ledger: Ledger::new(),
                    present: pass.presence.then(Ledger::new),
                    writer: writer.flatten(),
                    earlier,
                    writing: free.then_some(path),
                })
            })
            .map(Mutex::new)
            .collect();
        Self { roots: scans }
    }

    fn with<T>(&self, root: usize, then: impl FnOnce(&mut Root) -> T) -> Option<T> {
        self.roots
            .get(root)?
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .as_mut()
            .map(then)
    }

    /// What an earlier pass saved of the folder at `relative` below the
    /// selected folder `root`.
    pub(crate) fn state(&self, root: usize, relative: &str) -> State {
        self.with(root, |scan| {
            scan.earlier
                .as_ref()
                .map_or(State::Unknown, |earlier| earlier.state(relative))
        })
        .unwrap_or(State::Unknown)
    }

    /// What an earlier pass saved of the selected folder `root` is not gone
    /// by after all: the folder it speaks of is not there.
    pub(crate) fn distrust(&self, root: usize) {
        self.with(root, |scan| scan.earlier = None);
    }

    /// A folder the pass will read. Returns what the scan knows it by.
    pub(crate) fn folder(
        &self,
        root: usize,
        parent: Option<usize>,
        relative: &str,
    ) -> Option<usize> {
        self.with(root, |scan| {
            let folder = scan.ledger.folder(parent, relative);
            if let Some(present) = &mut scan.present {
                let same = present.folder(parent, relative);
                debug_assert_eq!(same, folder, "a folder has one number in both ledgers");
            }
            folder
        })
    }

    /// A folder an earlier pass left whole: it is not read, and is whole
    /// in this pass's scan as well.
    pub(crate) fn whole(&self, root: usize, parent: Option<usize>, relative: &str) {
        self.with(root, |scan| {
            let marks = scan.ledger.whole(parent, relative);
            let present = scan
                .present
                .as_mut()
                .map_or_else(Vec::new, |present| present.whole(parent, relative));
            scan.write_both(marks, present);
        });
    }

    pub(crate) fn file_sent(&self, root: usize, folder: Option<usize>) {
        if let Some(folder) = folder {
            self.with(root, |scan| scan.ledger.file_sent(folder));
        }
    }

    /// A file directly in `folder` has its outcome; `there` says that it
    /// is at the destination now.
    pub(crate) fn file_ended(&self, root: usize, folder: usize, there: bool) {
        self.with(root, |scan| {
            let marks = scan.ledger.file_ended(folder, there);
            scan.write(marks);
        });
    }

    /// Every entry of `folder` has been read.
    pub(crate) fn listed(&self, root: usize, folder: Option<usize>) {
        if let Some(folder) = folder {
            self.with(root, |scan| {
                let marks = scan.ledger.listed(folder);
                let present = scan
                    .present
                    .as_mut()
                    .map_or_else(Vec::new, |present| present.listed(folder));
                scan.write_both(marks, present);
            });
        }
    }

    /// Every entry of `folder` has been read, and none of its files is
    /// missing at the destination, though some are of another size or
    /// time. The folder is not finished, and it is one a pass that leaves
    /// what is there need not read. Told by a pass that began with
    /// [`Pass::presence`]; to any other it is [`Self::spoil`].
    pub(crate) fn nothing_missing(&self, root: usize, folder: Option<usize>) {
        if let Some(folder) = folder {
            self.with(root, |scan| {
                scan.ledger.spoil(folder);
                let present = scan
                    .present
                    .as_mut()
                    .map_or_else(Vec::new, |present| present.listed(folder));
                scan.write_both(Vec::new(), present);
            });
        }
    }

    /// `folder` does not become finished in this pass.
    pub(crate) fn spoil(&self, root: usize, folder: Option<usize>) {
        if let Some(folder) = folder {
            self.with(root, |scan| {
                scan.ledger.spoil(folder);
                if let Some(present) = &mut scan.present {
                    present.spoil(folder);
                }
            });
        }
    }

    /// Called now and then while the pass runs: marks that were held long
    /// enough are written. `drive_lost` says that a drive of the pass has
    /// dropped out: what is still held is then forgotten, since the names
    /// it speaks of may not have reached the drive.
    pub(crate) fn tick(&self, drive_lost: bool) {
        for root in 0..self.roots.len() {
            self.with(root, |scan| {
                if let Some(writer) = &mut scan.writer {
                    if drive_lost {
                        writer.forget_held();
                    }
                    if let Err(error) = writer.tick() {
                        log::warn!("Could not write a saved scan, and stopped writing it: {error}");
                        scan.writer = None;
                    }
                }
            });
        }
    }

    /// The pass has ended. `clean` says that it ended as it should: not
    /// cancelled, stopped or cut short. Only then are the marks written
    /// that were still held back.
    pub(crate) fn end(&self, clean: bool) {
        for root in 0..self.roots.len() {
            self.with(root, |scan| {
                if let Some(writer) = &mut scan.writer {
                    if let Err(error) = writer.end(clean) {
                        log::warn!("Could not write a saved scan: {error}");
                    }
                }
            });
        }
    }
}

/// The answers a copy can begin under, as the file of a scan names them.
pub(crate) const ANSWERS: [&str; 5] = [
    "error",
    "skip",
    "replace",
    "replace_different",
    "replace_older",
];

/// The check mode, as the file of a scan names it.
pub(crate) fn check_name(mode: super::tuning::CheckMode) -> &'static str {
    use super::tuning::CheckMode;
    match mode {
        CheckMode::SizeAndModTime => "size_and_mod_time",
        CheckMode::SizeOnly => "size_only",
        CheckMode::Checksum => "checksum",
        CheckMode::IgnoreTimes => "ignore_times",
    }
}

/// What the scans earlier passes left say of copying `sources` into
/// `destination` under one answer, for the question before a copy: how many
/// of the selected folders have a scan such a copy would go by, how many of
/// those are whole, the folders they call finished, and when the oldest of
/// their marks was made (seconds since 1970). A scan of a folder that is no
/// longer at the destination is not counted: a copy does not go by it.
#[derive(Clone, Debug, Default, PartialEq, Eq, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SavedScans {
    pub answer: String,
    pub selected: u64,
    pub whole: u64,
    pub folders: u64,
    pub since: u64,
}

/// What was saved for a copy of `sources` into `destination` by a pass that
/// tells files apart by `check`: one entry for each answer under which such
/// a copy would go by at least one scan, in the order of [`ANSWERS`].
///
/// Scans are read until `until`. Those there was no time for are not
/// counted, so that the question may speak of fewer folders than the copy
/// will skip: the check before a copy has a few seconds for its answer.
pub(crate) fn saved_for(
    sources: &[String],
    destination: &str,
    check: &str,
    until: Instant,
) -> Vec<SavedScans> {
    let mut found: Vec<SavedScans> = ANSWERS
        .iter()
        .map(|answer| SavedScans {
            answer: (*answer).to_string(),
            ..SavedScans::default()
        })
        .collect();
    let into = Path::new(destination);
    let Some(folder) = directory(into) else {
        return Vec::new();
    };
    for source in sources {
        if Instant::now() >= until {
            break;
        }
        let Some(name) = Path::new(source).file_name() else {
            continue;
        };
        let there = into.join(name);
        let path = saved_scan::path_in(&folder, source, &there.to_string_lossy());
        // Most selections have no scan: the drive is asked for the folder
        // only when there is one.
        if !path.is_file() || !there.is_dir() {
            continue;
        }
        let there = there.to_string_lossy();
        let Some(scan) = SavedScan::read(&path, source, &there, SystemTime::now()) else {
            continue;
        };
        for told in &mut found {
            if !scan.usable_by(&told.answer, check) {
                continue;
            }
            // What a copy under this answer would go by: under Skip, the
            // folders in which nothing is missing as well.
            let summary = scan.summary_under(&told.answer);
            told.whole += u64::from(summary.whole);
            told.folders += summary.folders;
            told.since = match told.selected {
                0 => summary.since,
                _ => told.since.min(summary.since),
            };
            told.selected += 1;
        }
    }
    found.retain(|told| told.selected > 0);
    found
}

/// [`saved_for`], for a copy that begins now under the stored settings.
pub(crate) fn saved_for_a_copy(
    sources: &[String],
    destination: &str,
    until: Instant,
) -> Vec<SavedScans> {
    let check = check_name(super::tuning::load_policy().check_mode);
    saved_for(sources, destination, check, until)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::progress::listed::{at, files_of, told, write};
    use crate::progress::parallel::TuningUpdate;
    use crate::progress::tuning::Policy;
    use crate::progress::{transfer_with_policy_blocking, Request};
    use std::fs;
    use std::sync::atomic::AtomicBool;
    use std::sync::{Arc, Mutex};
    use sumafile_transfer::ops::{Counter, Op};

    /// An album of three folders, copied into `out`, with its saved scans
    /// kept in `scans`:
    ///
    /// * `a` with two files,
    /// * `b` with a file the destination has another version of, which a
    ///   copy with nothing decided leaves as a conflict,
    /// * `c` with nothing but the folder `deep` and its one file.
    struct Album {
        root: PathBuf,
    }

    impl Album {
        fn new(name: &str) -> Self {
            let root = std::env::temp_dir().join(format!(
                "sumafile_scans_{name}_{}",
                crate::progress::generate_transfer_operation_id()
            ));
            let album = root.join("src").join("album");
            for folder in ["a", "b", "c/deep"] {
                fs::create_dir_all(album.join(folder)).unwrap();
            }
            write(&album.join("a").join("1.bin"), 1, at(0));
            write(&album.join("a").join("2.bin"), 2, at(0));
            write(&album.join("b").join("x.bin"), 3, at(0));
            write(&album.join("c").join("deep").join("y.bin"), 4, at(0));
            fs::create_dir_all(root.join("out").join("album").join("b")).unwrap();
            write(
                &root.join("out").join("album").join("b").join("x.bin"),
                9,
                at(60),
            );
            keep_under(&root.join("out"), &root.join("scans"));
            Self { root }
        }

        fn source(&self) -> PathBuf {
            self.root.join("src").join("album")
        }

        fn there(&self) -> PathBuf {
            self.root.join("out").join("album")
        }

        /// The scan the last pass saved, read back.
        fn saved(&self) -> Option<SavedScan> {
            let path = saved_scan::path_in(
                &self.root.join("scans"),
                &self.source().to_string_lossy(),
                &self.there().to_string_lossy(),
            );
            SavedScan::read(
                &path,
                &self.source().to_string_lossy(),
                &self.there().to_string_lossy(),
                SystemTime::now(),
            )
        }

        fn pass(
            &self,
            operation: &'static str,
            answer: &str,
            policy: Policy,
            goes_by_earlier: bool,
        ) -> (String, Vec<TuningUpdate>) {
            let id = crate::progress::generate_transfer_operation_id();
            if goes_by_earlier {
                use_earlier_for(&id);
            }
            let said = Mutex::new(Vec::new());
            let result = transfer_with_policy_blocking(
                operation,
                Request::Selection {
                    sources: vec![self.source().to_string_lossy().into_owned()],
                    conflict_action: answer.into(),
                },
                self.root.join("out").to_string_lossy().into_owned(),
                id,
                Arc::new(AtomicBool::new(false)),
                &|_| {},
                &|update| said.lock().unwrap().push(update),
                &move || policy.clone(),
            );
            (told(&self.root, &result), said.into_inner().unwrap())
        }

        /// A copy whose files are flushed before they get their names,
        /// which is the copy that saves a scan.
        fn copy(&self, answer: &str, goes_by_earlier: bool) -> (String, Vec<TuningUpdate>) {
            self.pass("copy", answer, flushing(), goes_by_earlier)
        }

        /// "Compare with other pane…" for the album, which saves a scan.
        fn compare(&self) {
            crate::progress::comparing::compare_with_policy_blocking(
                self.sources().to_vec(),
                self.out(),
                crate::progress::generate_transfer_operation_id(),
                Arc::new(AtomicBool::new(false)),
                &|_| {},
                &|_| {},
                &Policy::default,
            )
            .expect("a comparison");
        }

        fn sources(&self) -> [String; 1] {
            [self.source().to_string_lossy().into_owned()]
        }

        fn out(&self) -> String {
            self.root.join("out").to_string_lossy().into_owned()
        }

        /// What the check before a copy under `answer` is told was saved.
        fn told_for(&self, answer: &str) -> Option<SavedScans> {
            saved_for(&self.sources(), &self.out(), "size_and_mod_time", later())
                .into_iter()
                .find(|saved| saved.answer == answer)
        }
    }

    impl Drop for Album {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.root);
        }
    }

    /// The default settings with "Flush to disk before finishing each
    /// file" on.
    fn flushing() -> Policy {
        Policy {
            flush_on_close: true,
            ..Policy::default()
        }
    }

    fn later() -> Instant {
        Instant::now() + std::time::Duration::from_secs(60)
    }

    fn state(scan: &SavedScan, relative: &[&str]) -> State {
        let path: PathBuf = relative.iter().collect();
        scan.state(&path.to_string_lossy())
    }

    /// A copy saves which folders it finished: those whose files are all
    /// at the destination now. A folder with a file that was left as a
    /// conflict is not finished, and so the album is not whole.
    #[test]
    fn a_copy_saves_which_folders_it_finished() {
        let album = Album::new("saves");

        album.copy("error", false);

        let scan = album.saved().expect("a saved scan");
        assert_eq!(scan.header.answer, "error");
        assert_eq!(scan.header.check, "size_and_mod_time");
        assert_eq!(
            state(&scan, &[]),
            State::Finished,
            "no file is directly in it"
        );
        assert_eq!(state(&scan, &["a"]), State::Whole);
        assert_eq!(state(&scan, &["b"]), State::Unknown, "its file was left");
        assert_eq!(state(&scan, &["c"]), State::Whole);
        assert_eq!(state(&scan, &["c", "deep"]), State::Whole);
        assert!(scan.usable_by("error", "size_and_mod_time"));
    }

    /// A later copy that is asked to go by the saved scan reads the folders
    /// that were not finished and nothing else. One that is not asked reads
    /// everything, as before.
    #[test]
    fn a_copy_that_is_asked_to_reads_only_what_was_not_finished() {
        let album = Album::new("goes_by");
        album.copy("error", false);

        let source = Counter::under(&album.source());
        let finished = [
            Counter::under(&album.there().join("a")),
            Counter::under(&album.there().join("c")),
        ];
        let (again, said) = album.copy("error", true);

        // The album for its folders, and `b`.
        assert_eq!(source.counts().get(Op::List), 2);
        for counter in &finished {
            let counts = counter.counts();
            assert_eq!(
                counts.describe(),
                "",
                "a finished folder was asked something"
            );
        }
        // The conflict is still told: `b` was read. Nothing was copied.
        assert!(
            again.starts_with("err CONFLICT: destination already exists: ROOT"),
            "{again}"
        );
        assert!(
            again.contains(r#""changes":{"files":[],"created_dirs":[],"#),
            "{again}"
        );
        // The row is told how many folders were not read: the album's own
        // files, `a` and `c`.
        assert_eq!(said.last().unwrap().scan_skipped, 3);
        drop(source);

        let source = Counter::under(&album.source());
        let (unasked, said) = album.copy("error", false);
        assert_eq!(source.counts().get(Op::List), 5, "album, a, b, c, deep");
        assert_eq!(unasked, again, "what a pass tells is the same either way");
        assert_eq!(said.last().unwrap().scan_skipped, 0);
    }

    /// "Copy missing files" after a comparison. A copy under Skip that
    /// goes by the comparison's scan does not read a folder in which
    /// nothing is missing, though a file in it is of another size: it would
    /// copy nothing into it. The folder with the missing file is read, and
    /// the file is brought.
    #[test]
    fn a_copy_of_what_is_missing_does_not_read_where_nothing_is_missing() {
        let album = Album::new("present");
        // Everything is brought once. `b/x.bin` was there in another
        // version and is left.
        album.copy("skip", false);
        // Since then a file was added to `a`.
        write(&album.source().join("a").join("3.bin"), 5, at(0));
        album.compare();

        let scan = album.saved().expect("the comparison's scan");
        assert_eq!(scan.header.answer, saved_scan::COMPARED);
        assert_eq!(
            state(&scan, &["b"]),
            State::Unknown,
            "its file is of another size: not the same"
        );
        // What the question before a copy counts: for Skip, `b` as well.
        let told_skip = album.told_for("skip").expect("scans for Skip");
        let told_error = album.told_for("error").expect("scans for nothing decided");
        assert_eq!((told_skip.selected, told_error.selected), (1, 1));
        assert_eq!(told_skip.folders, told_error.folders + 1);

        let source = Counter::under(&album.source());
        let left_alone = [
            Counter::under(&album.there().join("b")),
            Counter::under(&album.there().join("c")),
        ];
        let (told, said) = album.copy("skip", true);

        // At the source: the album for its folders, and `a`.
        assert_eq!(source.counts().get(Op::List), 2, "{told}");
        for counter in &left_alone {
            assert_eq!(
                counter.counts().describe(),
                "",
                "a folder with nothing missing was asked something"
            );
        }
        assert!(album.there().join("a").join("3.bin").is_file(), "{told}");
        // The album's own files, `b` and `c`.
        assert_eq!(said.last().unwrap().scan_skipped, 3);
    }

    /// The marks an earlier scan had are in the next one too: a third copy
    /// still leaves alone what the first one finished.
    #[test]
    fn what_an_earlier_scan_marked_is_carried_into_the_next() {
        let album = Album::new("carried");
        album.copy("error", false);
        album.copy("error", true);

        let scan = album.saved().expect("the second pass saved one too");
        assert_eq!(state(&scan, &["a"]), State::Whole);
        assert_eq!(state(&scan, &["c", "deep"]), State::Whole);
        assert_eq!(state(&scan, &["b"]), State::Unknown);
        assert_eq!(state(&scan, &[]), State::Finished);

        let source = Counter::under(&album.source());
        album.copy("error", true);
        assert_eq!(source.counts().get(Op::List), 2);
    }

    /// A scan is gone by under the answer it was made under. What Skip
    /// called finished may hold files a rule would replace.
    #[test]
    fn a_scan_made_under_another_answer_is_not_gone_by() {
        let album = Album::new("other_answer");
        album.copy("skip", false);
        let scan = album.saved().unwrap();
        assert_eq!(
            state(&scan, &[]),
            State::Whole,
            "Skip leaves the file that is there"
        );

        let source = Counter::under(&album.source());
        album.copy("replace_different", true);
        assert_eq!(source.counts().get(Op::List), 5);
        assert_eq!(
            files_of(&album.there().join("b"))["x.bin"],
            files_of(&album.source().join("b"))["x.bin"],
            "the rule replaced the file Skip had left"
        );
    }

    /// A selected folder that is whole is not touched: nothing is listed at
    /// either side. It is told as merged into with nothing added, so that
    /// Undo has nothing of it to take away.
    #[test]
    fn a_selected_folder_that_is_whole_is_not_touched() {
        let album = Album::new("whole");
        album.copy("skip", false);

        let counters = [
            Counter::under(&album.source()),
            Counter::under(&album.there()),
        ];
        let (again, said) = album.copy("skip", true);

        // Nothing at the source, and at the destination one look: that
        // the folder the scan speaks of is still there.
        assert_eq!(counters[0].counts().describe(), "");
        let there = counters[1].counts();
        assert_eq!(
            (there.get(Op::Stat), there.get(Op::List)),
            (1, 0),
            "{}",
            there.describe()
        );
        assert!(
            again.contains(r#""changes":{"files":[],"created_dirs":[],"removed_source_dirs":[]}"#),
            "{again}"
        );
        assert_eq!(said.last().unwrap().scan_skipped, 1);
        // Still whole for the pass after it.
        assert_eq!(state(&album.saved().unwrap(), &[]), State::Whole);
    }

    /// What an earlier pass saved is of the folder that was there then. A
    /// selected folder that is gone from the destination is read and
    /// copied, whatever a scan says of it, and the check before a copy does
    /// not offer the scan.
    #[test]
    fn a_scan_of_a_folder_that_is_gone_is_not_gone_by() {
        let album = Album::new("gone");
        album.copy("skip", false);
        assert_eq!(state(&album.saved().unwrap(), &[]), State::Whole);
        fs::remove_dir_all(album.there()).unwrap();
        assert_eq!(album.told_for("skip"), None);

        album.copy("skip", true);

        for file in ["a/1.bin", "a/2.bin", "b/x.bin", "c/deep/y.bin"] {
            assert!(album.there().join(file).is_file(), "{file} was not copied");
        }
    }

    /// What a scan says of a folder is of the folder that was there then.
    /// When the listing of the folder above shows that it is gone, it is
    /// read and copied again, whatever the scan calls it.
    #[test]
    fn a_folder_the_listing_above_it_does_not_show_is_read() {
        let album = Album::new("child_gone");
        // A conflict in `c` keeps it open, with `deep` below it whole.
        write(&album.source().join("c").join("z.bin"), 5, at(0));
        fs::create_dir_all(album.there().join("c")).unwrap();
        write(&album.there().join("c").join("z.bin"), 8, at(60));
        album.copy("error", false);
        let scan = album.saved().unwrap();
        assert_eq!(state(&scan, &["c"]), State::Unknown);
        assert_eq!(state(&scan, &["c", "deep"]), State::Whole);
        fs::remove_dir_all(album.there().join("c").join("deep")).unwrap();

        album.copy("error", true);

        assert!(
            album.there().join("c").join("deep").join("y.bin").is_file(),
            "a folder that was gone was taken for whole"
        );
    }

    /// The seven days are counted from when a folder was last looked at,
    /// not from when its mark was last copied into a newer scan: a pass
    /// that goes by an earlier scan keeps that scan's age.
    #[test]
    fn marks_carried_into_a_newer_scan_keep_their_age() {
        let album = Album::new("age");
        album.copy("error", false);
        let first = album.saved().unwrap().header;
        assert_eq!(first.since(), first.started);
        std::thread::sleep(std::time::Duration::from_millis(1100));

        album.copy("error", true);

        let second = album.saved().unwrap().header;
        assert!(second.started > first.started);
        assert_eq!(second.since(), first.since(), "as old as what it carries");
        assert_eq!(album.told_for("error").unwrap().since, first.since());

        // A pass that reads everything starts anew.
        album.copy("error", false);
        let third = album.saved().unwrap().header;
        assert_eq!(third.since(), third.started);
    }

    /// Two passes over the same two folders at once (a copy and a
    /// comparison) do not write one file: the second saves none.
    #[test]
    fn a_scan_is_written_by_one_pass_at_a_time() {
        let album = Album::new("one_writer");
        let roots = |answer: &'static str| vec![Some((album.source(), album.there(), answer))];
        let pass = |id: &'static str| Pass {
            operation_id: id,
            check: "size_and_mod_time",
            writes: true,
            holds: false,
            presence: false,
        };
        let first = Scans::begin(&pass("first"), &roots("skip"));
        let second = Scans::begin(&pass("second"), &roots(saved_scan::COMPARED));
        second.end(true);
        assert_eq!(album.saved().unwrap().header.answer, "skip");
        first.end(true);
        drop((first, second));
        // Once both have ended, the next pass writes again.
        let third = Scans::begin(&pass("third"), &roots(saved_scan::COMPARED));
        third.end(true);
        assert_eq!(album.saved().unwrap().header.answer, saved_scan::COMPARED);
    }

    /// A move saves no scan, whatever the flush setting says: what it
    /// finished is gone from its source. Nor does a copy whose files are
    /// not flushed to the disk, which is a copy with the default settings:
    /// a folder must not be called finished before its files are safe.
    #[test]
    fn a_move_and_a_copy_that_does_not_flush_save_nothing() {
        for (name, policy) in [("moved", Policy::default()), ("moved_flushed", flushing())] {
            let moved = Album::new(name);
            moved.pass("move", "skip", policy, false);
            assert!(moved.saved().is_none(), "{name}");
        }

        assert!(!Policy::default().flush_on_close);
        let unflushed = Album::new("unflushed");
        unflushed.pass("copy", "skip", Policy::default(), false);
        assert!(unflushed.saved().is_none());
    }

    /// A copy whose contents are verified flushes every file before it is
    /// read back, whatever the flush setting says: its files are on the
    /// disk as those of a copy with the setting on are, and it saves a
    /// scan with the setting off as well.
    #[test]
    fn a_verified_copy_saves_a_scan_whatever_the_flush_setting() {
        let verified = Policy {
            verify_contents: Some(true),
            ..Policy::default()
        };
        assert!(!verified.flush_on_close);
        let album = Album::new("verified");
        album.pass("copy", "skip", verified, false);
        let scan = album.saved().expect("a saved scan");
        assert_eq!(scan.header.answer, "skip");
        assert_eq!(scan.header.check, "size_and_mod_time");
    }

    /// Before a copy the app asks what earlier passes saved for it. The
    /// answer is given for each answer a copy can begin under: what a copy
    /// under that answer would go by.
    #[test]
    fn what_was_saved_for_a_copy_is_told_for_each_answer() {
        let album = Album::new("told");
        for answer in ANSWERS {
            assert_eq!(album.told_for(answer), None, "{answer}");
        }

        // With nothing decided the album's files are the same where they
        // are finished: that holds under every answer.
        album.copy("error", false);
        for answer in ANSWERS {
            let saved = album.told_for(answer).expect(answer);
            assert_eq!(saved.answer, answer);
            assert_eq!((saved.selected, saved.whole), (1, 0), "{answer}");
            // The album itself, `a`, `c` and `deep`.
            assert_eq!(saved.folders, 4, "{answer}");
            assert!(saved.since > 0, "{answer}");
        }

        // What Skip calls whole holds a file a rule would replace: it is
        // told to a copy that skips, and to no other.
        album.copy("skip", false);
        let saved = album.told_for("skip").unwrap();
        assert_eq!((saved.selected, saved.whole), (1, 1));
        for answer in ANSWERS.into_iter().filter(|answer| *answer != "skip") {
            assert_eq!(album.told_for(answer), None, "{answer}");
        }
    }

    /// A pass that tells files apart by their contents is not told of a
    /// scan made by size and time, which it would not go by.
    #[test]
    fn what_was_saved_is_told_for_the_check_in_force() {
        let album = Album::new("told_check");
        album.copy("error", false);
        let told = |check: &str| -> Vec<String> {
            saved_for(&album.sources(), &album.out(), check, later())
                .into_iter()
                .map(|saved| saved.answer)
                .collect()
        };
        assert_eq!(told("size_and_mod_time"), ANSWERS);
        assert_eq!(told("checksum"), ["skip"]);
    }

    /// The check before a copy has a few seconds for its answer. Scans that
    /// are not read in the time they are given are not counted: the
    /// question then speaks of fewer folders than the copy will skip.
    #[test]
    fn what_was_saved_is_told_in_the_time_there_is() {
        let album = Album::new("told_late");
        album.copy("error", false);
        let told = saved_for(
            &album.sources(),
            &album.out(),
            "size_and_mod_time",
            Instant::now(),
        );
        assert_eq!(told, []);
    }

    /// The copy of a selection that was begun with nothing decided is run
    /// again, and the user now answers that what is there is skipped. What
    /// the first copy finished is the same at both ends, which Skip leaves:
    /// the second copy goes by the first one's scan.
    #[test]
    fn a_scan_made_with_nothing_decided_is_gone_by_under_skip() {
        let album = Album::new("error_then_skip");
        album.copy("error", false);

        let source = Counter::under(&album.source());
        album.copy("skip", true);

        // The album itself, and `b`, which the first copy did not finish.
        assert_eq!(source.counts().get(Op::List), 2);
    }
}
