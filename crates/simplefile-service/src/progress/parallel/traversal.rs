//! Decide what the parent listing and a previous scan prove about a child directory.
//! The caller still owns enumeration, exclusive creation, recovery and metadata.

use super::ConflictAction;
use std::ffi::OsStr;
use sumafile_transfer::compare::{Kind, Table};
use sumafile_transfer::saved_scan::State;

/// What is known of a destination folder before it is asked for.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum Known {
    /// Nothing: the drive is asked.
    Unknown,
    /// The listing of the folder above shows it, as a folder.
    There,
    /// The listing of the folder above holds nothing of its name, or the
    /// pass has just created the folder above.
    Absent,
}

impl ConflictAction {
    // Keep both chooses a new name for the selected root. Its descendants
    // use the normal merge rule. Exact Undo/Redo requires a new path throughout.
    pub(super) fn allows_directory_merge(self, selected_root: bool) -> bool {
        match self {
            Self::CreateOnly => false,
            Self::KeepBoth => !selected_root,
            _ => true,
        }
    }
}

#[derive(Debug, PartialEq, Eq)]
pub(super) enum ChildScan {
    Whole,
    Visit { files_finished: bool, known: Known },
}

impl ChildScan {
    pub(super) fn decide(
        name: &OsStr,
        listing: Option<&Table>,
        parent_created: bool,
        parent_finished: bool,
        saved: impl FnOnce() -> State,
    ) -> Self {
        // A different spelling can corroborate a saved scan. Only an exact
        // match can suppress the filesystem check on a case-sensitive drive.
        let (shown, known) = match listing {
            Some(table) => match table.matched(name) {
                Some((actual, entry)) if entry.kind == Kind::Folder => (
                    true,
                    if actual == name {
                        Known::There
                    } else {
                        Known::Unknown
                    },
                ),
                Some(_) => (false, Known::Unknown),
                None => (false, Known::Absent),
            },
            None if parent_created => (false, Known::Absent),
            None => (false, Known::Unknown),
        };
        let previous = if parent_finished || shown {
            saved()
        } else {
            State::Unknown
        };
        match previous {
            State::Whole => Self::Whole,
            _ => Self::Visit {
                files_finished: previous == State::Finished,
                known,
            },
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use sumafile_transfer::compare::Listed;

    #[test]
    fn only_keep_both_distinguishes_the_root_from_its_children() {
        use ConflictAction::*;
        for (action, root, child) in [
            (CreateOnly, false, false),
            (KeepBoth, false, true),
            (Error, true, true),
            (Replace, true, true),
            (ReplaceOlder, true, true),
            (ReplaceDifferent, true, true),
            (Skip, true, true),
        ] {
            assert_eq!(action.allows_directory_merge(true), root);
            assert_eq!(action.allows_directory_merge(false), child);
        }
    }

    #[test]
    fn a_missing_folder_or_different_type_invalidates_a_saved_subtree() {
        let mut listing = Table::new();
        for (name, kind) in [("file", Kind::File), ("link", Kind::Link)] {
            listing.insert(
                name.into(),
                Listed {
                    kind,
                    size: 0,
                    modified: None,
                },
            );
        }
        for (name, table, created, known) in [
            ("file", Some(&listing), false, Known::Unknown),
            ("link", Some(&listing), false, Known::Unknown),
            ("absent", Some(&listing), false, Known::Absent),
            ("unlisted", None, false, Known::Unknown),
            ("new", None, true, Known::Absent),
        ] {
            let decision = ChildScan::decide(OsStr::new(name), table, created, false, || {
                panic!("must not rely on a saved scan for {name}")
            });
            assert_eq!(
                decision,
                ChildScan::Visit {
                    files_finished: false,
                    known
                }
            );
        }
    }

    #[test]
    fn a_finished_directory_can_have_unfinished_descendants() {
        let mut listing = Table::new();
        listing.insert(
            "Photos".into(),
            Listed {
                kind: Kind::Folder,
                size: 0,
                modified: None,
            },
        );
        for (name, known) in [("Photos", Known::There), ("photos", Known::Unknown)] {
            let child =
                |state| ChildScan::decide(OsStr::new(name), Some(&listing), false, false, || state);
            assert_eq!(child(State::Whole), ChildScan::Whole);
            assert_eq!(
                child(State::Finished),
                ChildScan::Visit {
                    files_finished: true,
                    known
                }
            );
            assert_eq!(
                child(State::Unknown),
                ChildScan::Visit {
                    files_finished: false,
                    known
                }
            );
        }
        assert_eq!(
            ChildScan::decide(OsStr::new("Photos"), None, false, true, || State::Whole),
            ChildScan::Whole
        );
    }
}
