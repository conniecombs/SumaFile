//! Comparing a source folder with a destination folder from their two
//! listings.
//!
//! A copy into a folder that exists used to ask about each file by its path:
//! whether the name is taken, and whether the file there is the same. A
//! listing of each folder answers both for every file at once. This module is
//! the deciding part and touches no file: the caller lists, and asks here.

use std::collections::HashMap;
use std::ffi::{OsStr, OsString};
use std::path::Path;
use std::time::{Duration, SystemTime};

/// Two times no further apart than this count as the same time: FAT keeps a
/// file's time in steps of two seconds, exFAT in steps of ten milliseconds.
pub const SAME_TIME_WITHIN: Duration = Duration::from_secs(2);

/// What a listed entry is.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Kind {
    File,
    Folder,
    /// A symbolic link or a junction, whatever it points to.
    Link,
}

/// What a listing says of one entry.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Listed {
    pub kind: Kind,
    pub size: u64,
    /// `None` when the listing gave no time.
    pub modified: Option<SystemTime>,
}

/// The pass's answer for files that are already at the destination.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Answer {
    /// Nothing was decided: a file that is the same is done, another is asked
    /// about after the pass.
    Ask,
    Skip,
    /// The rule "replace if the files are different".
    ReplaceDifferent,
    /// The rule "replace if the copied file is newer".
    ReplaceOlder,
    /// Replace, Keep both, and the replay of an Undo: decided by the worker.
    Other,
}

/// How two files are told apart ("Decide a file is already up to date by").
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Check {
    SizeAndTime,
    SizeOnly,
    /// Checksum, and "Contents, read in full": only reading tells.
    Contents,
}

/// What a destination folder's listing holds under a source entry's name.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum There<'a> {
    Nothing,
    /// An entry of exactly that name.
    Named(&'a Listed),
    /// An entry whose name differs only as the key folds it (by case): on a
    /// drive that does not tell the two apart it is the same entry, on one
    /// that does it is another. The worker finds out, as it always has.
    OtherSpelling,
}

/// What the scanner does with a source entry.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Decision {
    /// Nothing has the name: to the workers, to be copied without a look.
    Absent,
    /// Done here: the file stays as it is and counts as skipped.
    Settled,
    /// To the workers, which do what they always did.
    Worker,
}

/// Whether two listed files are the same by `check`. `None` when only
/// reading them tells.
pub fn same(source: &Listed, there: &Listed, check: Check) -> Option<bool> {
    if check == Check::Contents {
        return None;
    }
    if source.kind != Kind::File || there.kind != Kind::File || source.size != there.size {
        return Some(false);
    }
    Some(match check {
        Check::SizeOnly => true,
        _ => times_apart(source, there).is_some_and(|apart| apart <= SAME_TIME_WITHIN),
    })
}

/// How far apart the two times are, whichever is the later. `None` when a
/// listing gave no time.
fn times_apart(source: &Listed, there: &Listed) -> Option<Duration> {
    let (source, there) = (source.modified?, there.modified?);
    Some(
        source
            .duration_since(there)
            .unwrap_or_else(|earlier| earlier.duration()),
    )
}

/// Whether the incoming file is newer than the one there by more than
/// [`SAME_TIME_WITHIN`]. `None` when a listing gave no time.
fn newer(source: &Listed, there: &Listed) -> Option<bool> {
    let (source, there) = (source.modified?, there.modified?);
    Some(
        source
            .duration_since(there)
            .is_ok_and(|by| by > SAME_TIME_WITHIN),
    )
}

/// What the scanner does with `source`, given what the destination folder's
/// listing holds under its name.
pub fn decide(
    source: &Listed,
    there: There<'_>,
    answer: Answer,
    check: Check,
    moving: bool,
) -> Decision {
    if source.kind != Kind::File {
        return Decision::Worker;
    }
    let there = match there {
        There::Nothing => return Decision::Absent,
        There::OtherSpelling => return Decision::Worker,
        There::Named(there) => there,
    };
    // A move deletes its source: it asks about each file that is there.
    if moving {
        return Decision::Worker;
    }
    if answer == Answer::Skip {
        return Decision::Settled;
    }
    if there.kind != Kind::File {
        return Decision::Worker;
    }
    let settled = match answer {
        Answer::ReplaceOlder => newer(source, there) == Some(false),
        Answer::Ask | Answer::ReplaceDifferent => same(source, there, check) == Some(true),
        Answer::Skip | Answer::Other => false,
    };
    if settled {
        Decision::Settled
    } else {
        Decision::Worker
    }
}

/// How a source entry stands to the destination, for a comparison that
/// copies nothing. By size and time whatever the check mode is: nothing is
/// read.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum Class {
    /// Nothing has the name.
    Missing,
    DifferentSize,
    /// The same size, and times more than [`SAME_TIME_WITHIN`] apart or
    /// unknown.
    OtherTime,
    Same,
    /// A folder where the source has a file, a file where it has a folder,
    /// or a link at either side.
    InTheWay,
}

/// The class of `source` against what the destination holds under its name.
/// Another spelling of the name counts as the name: a comparison says what a
/// copy to a drive that folds names would meet.
pub fn classify(source: &Listed, there: Option<&Listed>) -> Class {
    let Some(there) = there else {
        return Class::Missing;
    };
    match (source.kind, there.kind) {
        (Kind::Folder, Kind::Folder) => Class::Same,
        (Kind::File, Kind::File) if source.size != there.size => Class::DifferentSize,
        (Kind::File, Kind::File) => match times_apart(source, there) {
            Some(apart) if apart <= SAME_TIME_WITHIN => Class::Same,
            _ => Class::OtherTime,
        },
        _ => Class::InTheWay,
    }
}

/// The entries of one destination folder, by the key that folds their names.
/// A folder on a drive that tells names apart by case can hold several under
/// one key (`report` and `REPORT`): each is kept.
#[derive(Debug, Default)]
pub struct Table {
    entries: HashMap<String, Vec<(OsString, Listed)>>,
    count: usize,
}

impl Table {
    pub fn new() -> Self {
        Self::default()
    }

    /// The key of a name: what [`crate::path_conflict::path_collision_key`]
    /// makes of it.
    pub fn key(name: &OsStr) -> String {
        crate::path_conflict::path_collision_key(Path::new(name))
    }

    pub fn insert(&mut self, name: OsString, listed: Listed) {
        let spellings = self.entries.entry(Self::key(&name)).or_default();
        match spellings.iter_mut().find(|(spelled, _)| *spelled == name) {
            // Listed twice (a listing that was tried again): the later word counts.
            Some(entry) => entry.1 = listed,
            None => {
                spellings.push((name, listed));
                self.count += 1;
            }
        }
    }

    pub fn len(&self) -> usize {
        self.count
    }

    pub fn is_empty(&self) -> bool {
        self.count == 0
    }

    /// What the folder holds under `name`.
    pub fn find(&self, name: &OsStr) -> There<'_> {
        match self.entries.get(&Self::key(name)) {
            None => There::Nothing,
            Some(spellings) => spellings
                .iter()
                .find(|(spelled, _)| spelled == name)
                .map_or(There::OtherSpelling, |(_, listed)| There::Named(listed)),
        }
    }

    /// The entry under `name`, or else under another spelling of it, with
    /// the name it has in the folder.
    pub fn matched(&self, name: &OsStr) -> Option<(&OsStr, &Listed)> {
        let spellings = self.entries.get(&Self::key(name))?;
        spellings
            .iter()
            .find(|(spelled, _)| spelled == name)
            .or_else(|| spellings.first())
            .map(|(spelled, listed)| (spelled.as_os_str(), listed))
    }

    /// The entry under `name` or under another spelling of it.
    pub fn any_spelling(&self, name: &OsStr) -> Option<&Listed> {
        self.matched(name).map(|(_, listed)| listed)
    }

    /// The entries whose own name is not among `seen`: what the folder
    /// holds besides the source's entries, when `seen` holds the names
    /// [`Self::matched`] gave for those.
    pub fn besides<'a>(
        &'a self,
        seen: &'a std::collections::HashSet<OsString>,
    ) -> impl Iterator<Item = (&'a OsStr, &'a Listed)> {
        self.entries
            .values()
            .flatten()
            .filter(|(name, _)| !seen.contains(name))
            .map(|(name, listed)| (name.as_os_str(), listed))
    }
}

/// The most example paths a class of a [`Report`] keeps.
pub const EXAMPLES: usize = 100;

/// The files of one class: how many, how large together, and the first of
/// them by path.
#[derive(Clone, Debug, Default, PartialEq, Eq, serde::Serialize)]
pub struct Count {
    pub files: u64,
    pub bytes: u64,
    /// Estimated allocated data bytes if this class were copied.
    pub space: u64,
    pub examples: Vec<String>,
}

impl Count {
    fn add(&mut self, path: &str, bytes: u64, unit: Option<u64>) {
        self.space = self
            .space
            .saturating_add(crate::volume::allocation_bytes(bytes, unit));
        self.files += 1;
        self.bytes = self.bytes.saturating_add(bytes);
        if self.examples.len() < EXAMPLES {
            self.examples.push(path.to_string());
        }
    }

    fn merge(&mut self, other: &Self) {
        self.files += other.files;
        self.space = self.space.saturating_add(other.space);
        self.bytes = self.bytes.saturating_add(other.bytes);
        let room = EXAMPLES.saturating_sub(self.examples.len());
        self.examples
            .extend(other.examples.iter().take(room).cloned());
    }
}

/// The folders that could not be listed, at either side.
#[derive(Clone, Debug, Default, PartialEq, Eq, serde::Serialize)]
pub struct Unreadable {
    pub folders: u64,
    /// The first of them, with its reason.
    pub first: Option<String>,
}

/// What a comparison found: every entry of the source in one class, and
/// what the destination holds besides.
#[derive(Clone, Debug, Default, PartialEq, Eq, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Report {
    pub missing: Count,
    /// Folders of the source the destination does not have, whether they
    /// hold anything or not. A copy would make them.
    pub missing_folders: u64,
    pub different_size: Count,
    pub other_time: Count,
    pub same: Count,
    pub in_the_way: Count,
    /// Files the source does not have.
    pub only_there: Count,
    /// Folders the source does not have. They are counted, and not looked
    /// into.
    pub folders_only_there: u64,
    pub unreadable: Unreadable,
}

impl Report {
    /// Counts a source entry at `path`, of `bytes`, in its class.
    pub fn add(&mut self, class: Class, path: &str, bytes: u64) {
        self.add_for_volume(class, path, bytes, None);
    }

    pub fn add_for_volume(&mut self, class: Class, path: &str, bytes: u64, unit: Option<u64>) {
        let count = match class {
            Class::Missing => &mut self.missing,
            Class::DifferentSize => &mut self.different_size,
            Class::OtherTime => &mut self.other_time,
            Class::Same => &mut self.same,
            Class::InTheWay => &mut self.in_the_way,
        };
        count.add(path, bytes, unit);
    }

    /// Counts an entry of the destination, `name` at `path`, that the
    /// source does not have. What SumaFile leaves there itself is not
    /// counted: a copy deals with it.
    pub fn only_there(&mut self, name: &OsStr, path: &str, listed: &Listed) {
        if left_by_sumafile(name) {
            return;
        }
        match listed.kind {
            Kind::Folder => self.folders_only_there += 1,
            Kind::File | Kind::Link => self.only_there.add(path, listed.size, None),
        }
    }

    /// Counts a folder that could not be listed.
    pub fn unreadable(&mut self, folder: &str, reason: &str) {
        self.unreadable.folders += 1;
        self.unreadable
            .first
            .get_or_insert_with(|| format!("{folder}: {reason}"));
    }

    /// Adds what `other` found to this report.
    pub fn merge(&mut self, other: &Self) {
        self.missing.merge(&other.missing);
        self.different_size.merge(&other.different_size);
        self.other_time.merge(&other.other_time);
        self.same.merge(&other.same);
        self.in_the_way.merge(&other.in_the_way);
        self.only_there.merge(&other.only_there);
        self.folders_only_there += other.folders_only_there;
        self.missing_folders += other.missing_folders;
        self.unreadable.folders += other.unreadable.folders;
        if self.unreadable.first.is_none() {
            self.unreadable.first.clone_from(&other.unreadable.first);
        }
    }

    /// Whether a copy would find nothing to do: no entry of the source is
    /// missing, different or in the way, and every folder could be read.
    pub fn nothing_differs(&self) -> bool {
        self.missing.files == 0
            && self.different_size.files == 0
            && self.other_time.files == 0
            && self.in_the_way.files == 0
            && self.unreadable.folders == 0
    }

    /// Whether a copy that leaves every file that is there would find
    /// nothing to do: no entry of the source is missing or in the way, and
    /// every folder could be read. A file of another size or time is there,
    /// and such a copy leaves it.
    pub fn nothing_missing(&self) -> bool {
        self.missing.files == 0 && self.in_the_way.files == 0 && self.unreadable.folders == 0
    }
}

/// Whether `name` is one SumaFile leaves in a destination folder itself: a
/// recovery sibling, partial file, ownership record, Replace backup or the
/// file that asks a drive whether its Recycle Bin keeps files.
pub fn left_by_sumafile(name: &OsStr) -> bool {
    if crate::paths::is_recovery_name(name) {
        return true;
    }
    let name = name.to_string_lossy();
    name.starts_with('.')
        && (name.ends_with(".sumafile-partial")
            || name.ends_with(".sumafile-partial.state")
            || name.ends_with(".sumafile-replace-backup")
            || name.starts_with(".sumafile-recycle-check-"))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn at(seconds: u64) -> Option<SystemTime> {
        Some(SystemTime::UNIX_EPOCH + Duration::from_secs(1_750_000_000 + seconds))
    }

    fn file(size: u64, modified: Option<SystemTime>) -> Listed {
        Listed {
            kind: Kind::File,
            size,
            modified,
        }
    }

    fn folder() -> Listed {
        Listed {
            kind: Kind::Folder,
            size: 0,
            modified: at(0),
        }
    }

    fn link() -> Listed {
        Listed {
            kind: Kind::Link,
            size: 0,
            modified: at(0),
        }
    }

    const ANSWERS: [Answer; 5] = [
        Answer::Ask,
        Answer::Skip,
        Answer::ReplaceDifferent,
        Answer::ReplaceOlder,
        Answer::Other,
    ];
    const CHECKS: [Check; 3] = [Check::SizeAndTime, Check::SizeOnly, Check::Contents];

    #[test]
    fn every_row_of_the_table() {
        let source = file(10, at(100));
        let the_same = file(10, at(100));
        let changed = file(11, at(100));
        let older = file(10, at(50));
        let newer = file(10, at(150));
        let copying = |there: &Listed, answer| {
            decide(
                &source,
                There::Named(there),
                answer,
                Check::SizeAndTime,
                false,
            )
        };

        // No entry of the name: absent, under every answer and check.
        for answer in ANSWERS {
            for check in CHECKS {
                assert_eq!(
                    decide(&source, There::Nothing, answer, check, false),
                    Decision::Absent,
                    "{answer:?} {check:?}"
                );
            }
        }

        // Nothing decided: the same file is done, another is the worker's.
        assert_eq!(copying(&the_same, Answer::Ask), Decision::Settled);
        assert_eq!(copying(&changed, Answer::Ask), Decision::Worker);
        assert_eq!(copying(&older, Answer::Ask), Decision::Worker);

        // Replace if the files are different.
        assert_eq!(
            copying(&the_same, Answer::ReplaceDifferent),
            Decision::Settled
        );
        assert_eq!(
            copying(&changed, Answer::ReplaceDifferent),
            Decision::Worker
        );
        assert_eq!(copying(&newer, Answer::ReplaceDifferent), Decision::Worker);

        // Replace if the copied file is newer: by the times alone.
        assert_eq!(copying(&the_same, Answer::ReplaceOlder), Decision::Settled);
        assert_eq!(copying(&newer, Answer::ReplaceOlder), Decision::Settled);
        assert_eq!(copying(&older, Answer::ReplaceOlder), Decision::Worker);
        // Another size says nothing about which is newer.
        assert_eq!(
            copying(&file(11, at(150)), Answer::ReplaceOlder),
            Decision::Settled
        );

        // Skip: whatever is there.
        assert_eq!(copying(&changed, Answer::Skip), Decision::Settled);
        assert_eq!(copying(&folder(), Answer::Skip), Decision::Settled);
        assert_eq!(copying(&link(), Answer::Skip), Decision::Settled);

        // Replace and Keep both are the worker's.
        assert_eq!(copying(&the_same, Answer::Other), Decision::Worker);

        // A folder or a link in the way is the worker's under every other
        // answer.
        for answer in [
            Answer::Ask,
            Answer::ReplaceDifferent,
            Answer::ReplaceOlder,
            Answer::Other,
        ] {
            assert_eq!(copying(&folder(), answer), Decision::Worker, "{answer:?}");
            assert_eq!(copying(&link(), answer), Decision::Worker, "{answer:?}");
        }
    }

    #[test]
    fn a_source_that_is_no_plain_file_is_the_workers() {
        for source in [folder(), link()] {
            for answer in ANSWERS {
                assert_eq!(
                    decide(&source, There::Nothing, answer, Check::SizeAndTime, false),
                    Decision::Worker
                );
                assert_eq!(
                    decide(
                        &source,
                        There::Named(&file(0, at(0))),
                        answer,
                        Check::SizeAndTime,
                        false
                    ),
                    Decision::Worker
                );
            }
        }
    }

    #[test]
    fn times_one_two_and_three_seconds_apart() {
        let source = file(10, at(100));
        for (apart, the_same) in [(0, true), (1, true), (2, true), (3, false)] {
            for there in [file(10, at(100 + apart)), file(10, at(100 - apart))] {
                assert_eq!(
                    same(&source, &there, Check::SizeAndTime),
                    Some(the_same),
                    "{apart} s"
                );
            }
        }
        // "Not newer by more than two seconds."
        let rule = |there_at| {
            decide(
                &source,
                There::Named(&file(10, at(there_at))),
                Answer::ReplaceOlder,
                Check::SizeAndTime,
                false,
            )
        };
        assert_eq!(rule(98), Decision::Settled);
        assert_eq!(rule(97), Decision::Worker);
    }

    #[test]
    fn a_missing_time_is_not_the_same() {
        let source = file(10, at(100));
        assert_eq!(
            same(&source, &file(10, None), Check::SizeAndTime),
            Some(false)
        );
        assert_eq!(
            same(&file(10, None), &file(10, None), Check::SizeAndTime),
            Some(false)
        );
        assert_eq!(same(&source, &file(10, None), Check::SizeOnly), Some(true));
        // A rule that goes by the times cannot say without them.
        assert_eq!(
            decide(
                &source,
                There::Named(&file(10, None)),
                Answer::ReplaceOlder,
                Check::SizeAndTime,
                false
            ),
            Decision::Worker
        );
    }

    #[test]
    fn size_only_goes_by_the_size() {
        let source = file(10, at(100));
        assert_eq!(same(&source, &file(10, at(9)), Check::SizeOnly), Some(true));
        assert_eq!(
            same(&source, &file(9, at(100)), Check::SizeOnly),
            Some(false)
        );
        assert_eq!(
            decide(
                &source,
                There::Named(&file(10, at(9))),
                Answer::Ask,
                Check::SizeOnly,
                false
            ),
            Decision::Settled
        );
    }

    #[test]
    fn contents_are_never_decided_here() {
        let source = file(10, at(100));
        let there = file(10, at(100));
        assert_eq!(same(&source, &there, Check::Contents), None);
        for answer in [Answer::Ask, Answer::ReplaceDifferent] {
            assert_eq!(
                decide(
                    &source,
                    There::Named(&there),
                    answer,
                    Check::Contents,
                    false
                ),
                Decision::Worker
            );
        }
        // Skip and "replace if newer" need no comparison of the two files.
        assert_eq!(
            decide(
                &source,
                There::Named(&there),
                Answer::Skip,
                Check::Contents,
                false
            ),
            Decision::Settled
        );
        assert_eq!(
            decide(
                &source,
                There::Named(&there),
                Answer::ReplaceOlder,
                Check::Contents,
                false
            ),
            Decision::Settled
        );
    }

    #[test]
    fn a_move_settles_nothing_and_still_marks_absent() {
        let source = file(10, at(100));
        let there = file(10, at(100));
        for answer in ANSWERS {
            assert_eq!(
                decide(
                    &source,
                    There::Named(&there),
                    answer,
                    Check::SizeAndTime,
                    true
                ),
                Decision::Worker,
                "{answer:?}"
            );
            assert_eq!(
                decide(&source, There::Nothing, answer, Check::SizeAndTime, true),
                Decision::Absent
            );
        }
    }

    #[test]
    fn another_spelling_is_the_workers_under_every_answer() {
        let source = file(10, at(100));
        for answer in ANSWERS {
            for moving in [false, true] {
                assert_eq!(
                    decide(
                        &source,
                        There::OtherSpelling,
                        answer,
                        Check::SizeAndTime,
                        moving
                    ),
                    Decision::Worker
                );
            }
        }
    }

    /// F22 of the audit of 2026-12-09. A folder on a drive that tells
    /// `report` from `REPORT` holds both. The table kept one of them, which
    /// one by the order they were listed in: the other was neither compared
    /// nor reported as being there besides.
    #[test]
    fn two_names_that_differ_only_by_case_are_two_entries() {
        for order in [["report", "REPORT"], ["REPORT", "report"]] {
            let mut table = Table::new();
            for name in order {
                let size = if name == "report" { 10 } else { 25 };
                table.insert(name.into(), file(size, at(100)));
            }
            assert_eq!(table.len(), 2);

            // Each is found under its own spelling, whatever the order.
            assert_eq!(
                table.find(OsStr::new("report")),
                There::Named(&file(10, at(100)))
            );
            assert_eq!(
                table.find(OsStr::new("REPORT")),
                There::Named(&file(25, at(100)))
            );
            assert_eq!(table.find(OsStr::new("Report")), There::OtherSpelling);
            assert_eq!(
                table.any_spelling(OsStr::new("report")),
                Some(&file(10, at(100)))
            );
            assert_eq!(
                table.matched(OsStr::new("REPORT")).map(|(name, _)| name),
                Some(OsStr::new("REPORT"))
            );

            // The source has `report` alone: `REPORT` is there besides.
            let mut seen = std::collections::HashSet::new();
            seen.insert(
                table
                    .matched(OsStr::new("report"))
                    .unwrap()
                    .0
                    .to_os_string(),
            );
            let besides: Vec<_> = table.besides(&seen).map(|(name, _)| name).collect();
            assert_eq!(besides, [OsStr::new("REPORT")]);
        }
    }

    #[test]
    fn the_table_tells_the_name_from_its_other_spelling() {
        let mut table = Table::new();
        table.insert("Photo.JPG".into(), file(10, at(100)));
        table.insert("notes".into(), folder());
        assert_eq!(table.len(), 2);
        assert!(!table.is_empty());

        assert_eq!(
            table.find(OsStr::new("Photo.JPG")),
            There::Named(&file(10, at(100)))
        );
        assert_eq!(table.find(OsStr::new("photo.jpg")), There::OtherSpelling);
        assert_eq!(table.find(OsStr::new("other.jpg")), There::Nothing);
        assert_eq!(table.find(OsStr::new("notes")), There::Named(&folder()));

        assert_eq!(
            table.any_spelling(OsStr::new("PHOTO.jpg")),
            Some(&file(10, at(100)))
        );
        assert_eq!(table.any_spelling(OsStr::new("other.jpg")), None);
    }

    #[test]
    fn classes_for_the_comparison() {
        let source = file(10, at(100));
        assert_eq!(classify(&source, None), Class::Missing);
        assert_eq!(classify(&source, Some(&file(10, at(101)))), Class::Same);
        assert_eq!(classify(&source, Some(&file(10, at(98)))), Class::Same);
        assert_eq!(
            classify(&source, Some(&file(10, at(103)))),
            Class::OtherTime
        );
        assert_eq!(classify(&source, Some(&file(10, None))), Class::OtherTime);
        assert_eq!(
            classify(&source, Some(&file(11, at(100)))),
            Class::DifferentSize
        );
        assert_eq!(classify(&source, Some(&folder())), Class::InTheWay);
        assert_eq!(classify(&source, Some(&link())), Class::InTheWay);
        // A link at the source is not compared.
        assert_eq!(classify(&link(), Some(&file(0, at(0)))), Class::InTheWay);
        assert_eq!(classify(&link(), None), Class::Missing);
        // Folders are compared by what is in them, not here.
        assert_eq!(classify(&folder(), Some(&folder())), Class::Same);
        assert_eq!(classify(&folder(), Some(&file(1, at(0)))), Class::InTheWay);
        assert_eq!(classify(&folder(), None), Class::Missing);
    }

    // ----- the report of a comparison ----------------------------------------

    #[test]
    fn a_report_counts_each_class_and_keeps_a_hundred_examples() {
        let mut report = Report::default();
        for index in 0..150 {
            report.add(Class::Missing, &format!("a/{index}.jpg"), 10);
        }
        report.add(Class::DifferentSize, "b.jpg", 5);
        report.add(Class::OtherTime, "c.jpg", 6);
        report.add(Class::Same, "d.jpg", 7);
        report.add(Class::InTheWay, "e", 0);

        assert_eq!((report.missing.files, report.missing.bytes), (150, 1500));
        assert_eq!(report.missing.examples.len(), EXAMPLES);
        assert_eq!(report.missing.examples[0], "a/0.jpg");
        assert_eq!(report.missing.examples[99], "a/99.jpg");
        assert_eq!(
            (report.different_size.files, report.different_size.bytes),
            (1, 5)
        );
        assert_eq!(report.other_time.examples, ["c.jpg"]);
        assert_eq!((report.same.files, report.same.bytes), (1, 7));
        assert_eq!(report.in_the_way.examples, ["e"]);
    }

    /// Files the source does not have are counted with their sizes. Folders
    /// it does not have are counted and not looked into. What SumaFile
    /// itself leaves in a destination folder is neither.
    #[test]
    fn what_is_only_at_the_destination_is_counted_by_kind() {
        let mut report = Report::default();
        report.only_there(OsStr::new("old.jpg"), "out/old.jpg", &file(9, at(0)));
        report.only_there(OsStr::new("link"), "out/link", &link());
        report.only_there(OsStr::new("2019"), "out/2019", &folder());
        for left in [
            ".photo.jpg.0123456789abcdef.sumafile-partial",
            ".photo.jpg.0123456789abcdef.sumafile-partial.state",
            ".sumafile-transfer.0123456789abcdef.3.sumafile-partial.state",
            ".photo.jpg.4242.0.sumafile-replace-backup",
            ".sumafile-recycle-check-77.tmp",
            ".sumafile-0123456789ABCDEF0123456789abcdef.ready",
            ".SUMAFILE-0123456789abcdef0123456789abcdef.UNDO",
            ".sumafile-0123456789abcdef0123456789abcdef.Original",
        ] {
            assert!(left_by_sumafile(OsStr::new(left)), "{left}");
            report.only_there(OsStr::new(left), left, &file(1, at(0)));
        }
        for own in [
            "photo.sumafile-partial",
            ".hidden",
            "sumafile.txt",
            "photo.ready",
            ".sumafile-0123456789abcdef0123456789abcde.undo",
            ".sumafile-0123456789abcdef0123456789abcdeg.original",
            ".sumafile-0123456789abcdef0123456789abcdef.ready.old",
            ".sumafile-0123456789abcdef0123456789abcdeé.undo",
        ] {
            assert!(!left_by_sumafile(OsStr::new(own)), "{own}");
        }

        assert_eq!((report.only_there.files, report.only_there.bytes), (2, 9));
        assert_eq!(report.only_there.examples, ["out/old.jpg", "out/link"]);
        assert_eq!(report.folders_only_there, 1);
    }

    #[test]
    fn the_first_reason_a_folder_could_not_be_read_is_kept() {
        let mut report = Report::default();
        report.unreadable("src/a", "timed out");
        report.unreadable("out/b", "access denied");
        assert_eq!(report.unreadable.folders, 2);
        assert_eq!(report.unreadable.first.as_deref(), Some("src/a: timed out"));
    }

    /// The total of a comparison is the sum of its items, with a hundred
    /// examples at most for a class.
    #[test]
    fn reports_add_up() {
        let mut first = Report::default();
        for index in 0..80 {
            first.add(Class::Missing, &format!("a/{index}"), 1);
        }
        first.unreadable("src/a", "timed out");
        first.only_there(OsStr::new("x"), "out/x", &folder());
        let mut second = Report::default();
        for index in 0..80 {
            second.add(Class::Missing, &format!("b/{index}"), 2);
        }
        second.add(Class::Same, "same", 3);
        second.unreadable("src/b", "reset");
        second.only_there(OsStr::new("y"), "out/y", &folder());

        let mut total = Report::default();
        total.merge(&first);
        total.merge(&second);

        assert_eq!((total.missing.files, total.missing.bytes), (160, 240));
        assert_eq!(total.missing.examples.len(), EXAMPLES);
        assert_eq!(total.missing.examples[80], "b/0");
        assert_eq!(total.same.files, 1);
        assert_eq!(total.folders_only_there, 2);
        assert_eq!(total.unreadable.folders, 2);
        assert_eq!(total.unreadable.first.as_deref(), Some("src/a: timed out"));
    }

    /// What differs: a copy would have something to do there.
    #[test]
    fn a_report_says_how_much_a_copy_would_have_to_do() {
        let mut report = Report::default();
        assert!(report.nothing_differs());
        report.add(Class::Same, "same", 3);
        report.only_there(OsStr::new("x"), "out/x", &file(1, at(0)));
        assert!(report.nothing_differs(), "what is only there is not copied");
        report.add(Class::OtherTime, "c", 1);
        assert!(!report.nothing_differs());
    }

    /// What is missing: a copy that leaves every file that is there would
    /// have something to do. A file of another size or time is there, and
    /// such a copy leaves it.
    #[test]
    fn a_report_says_whether_anything_is_missing() {
        let mut report = Report::default();
        assert!(report.nothing_missing());
        report.add(Class::Same, "same", 3);
        report.add(Class::OtherTime, "b", 1);
        report.add(Class::DifferentSize, "c", 1);
        report.only_there(OsStr::new("x"), "out/x", &file(1, at(0)));
        assert!(report.nothing_missing());
        assert!(!report.nothing_differs());

        let mut missing = Report::default();
        missing.add(Class::Missing, "new", 1);
        assert!(!missing.nothing_missing());
        // What is in the way is not left in silence, and of a folder that
        // could not be read nothing is known.
        let mut clash = Report::default();
        clash.add(Class::InTheWay, "clash", 0);
        assert!(!clash.nothing_missing());
        let mut unread = Report::default();
        unread.unreadable("src/a", "timed out");
        assert!(!unread.nothing_missing());
    }

    /// The entries of a table that no source entry matched.
    #[test]
    fn a_table_tells_what_no_source_entry_has() {
        let mut table = Table::new();
        table.insert("Photo.JPG".into(), file(1, at(0)));
        table.insert("old.jpg".into(), file(2, at(0)));
        let mut seen = std::collections::HashSet::new();
        seen.insert(
            table
                .matched(OsStr::new("photo.jpg"))
                .expect("another spelling of it is there")
                .0
                .to_os_string(),
        );
        let names: Vec<_> = table
            .besides(&seen)
            .map(|(name, listed)| (name.to_string_lossy().into_owned(), listed.size))
            .collect();
        // Another spelling of a source's name is that name.
        assert_eq!(names, [("old.jpg".to_string(), 2)]);
    }
}
