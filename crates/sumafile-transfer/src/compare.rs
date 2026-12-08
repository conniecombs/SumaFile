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
#[derive(Debug, Default)]
pub struct Table {
    entries: HashMap<String, (OsString, Listed)>,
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
        self.entries.insert(Self::key(&name), (name, listed));
    }

    pub fn len(&self) -> usize {
        self.entries.len()
    }

    pub fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }

    /// What the folder holds under `name`.
    pub fn find(&self, name: &OsStr) -> There<'_> {
        match self.entries.get(&Self::key(name)) {
            None => There::Nothing,
            Some((spelled, listed)) if spelled == name => There::Named(listed),
            Some(_) => There::OtherSpelling,
        }
    }

    /// The entry under `name` or under another spelling of it.
    pub fn any_spelling(&self, name: &OsStr) -> Option<&Listed> {
        self.entries.get(&Self::key(name)).map(|(_, listed)| listed)
    }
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
}
