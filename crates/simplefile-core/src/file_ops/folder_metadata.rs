//! What became of a folder's own metadata (its named streams and extended
//! attributes) when the folder was made at the destination, and what a move
//! then needs before it deletes the source folder. The decisions only: the
//! Windows calls are in `metadata_preserve`.

/// What became of a folder's named streams and extended attributes.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub enum FolderMetadata {
    /// Nothing was written: the source folder has none, or the folder was
    /// already at the destination (a merge, or a folder an earlier pass of
    /// the task made) and keeps its own.
    #[default]
    Untouched,
    /// The folder this pass made holds all of it.
    Carried,
    /// What the destination cannot hold was left out; any rest was carried.
    Dropped,
    /// The destination holds such metadata, but writing it failed.
    Failed(String),
}

impl FolderMetadata {
    /// The outcome of two parts together: a failure outweighs a drop, and a
    /// drop a carry. Two failures keep both reasons.
    pub fn and(self, other: Self) -> Self {
        use FolderMetadata::*;
        match (self, other) {
            (Failed(a), Failed(b)) => Failed(format!("{a}; {b}")),
            (Failed(a), _) | (_, Failed(a)) => Failed(a),
            (Dropped, _) | (_, Dropped) => Dropped,
            (Carried, _) | (_, Carried) => Carried,
            (Untouched, Untouched) => Untouched,
        }
    }
}

/// One part's outcome (the extended attributes, or the streams): written,
/// left out because the destination cannot hold it (`cannot_hold`), or
/// failed.
pub fn folder_part(result: Result<(), String>, cannot_hold: bool) -> FolderMetadata {
    match result {
        Ok(()) => FolderMetadata::Carried,
        Err(_) if cannot_hold => FolderMetadata::Dropped,
        Err(reason) => FolderMetadata::Failed(reason),
    }
}

/// What a move needs before it deletes a source folder.
#[derive(Debug, PartialEq, Eq)]
pub enum FolderRetirement {
    /// Only that the destination is still a real folder, held while the
    /// source folder is deleted.
    OnceTheDestinationIsAFolder,
    /// That, and that the metadata copied to it still matches the source's.
    OnceTheCopyStillMatches,
    /// The source folder is kept, for this reason.
    Keep(String),
}

/// What a move needs before it deletes a source folder whose metadata had
/// `outcome` (`None`: the march did not reach it in this pass). A folder that
/// was there, or whose metadata the destination cannot hold, needs no
/// metadata at the destination; one whose metadata failed to be written keeps
/// its source, with that metadata.
pub fn folder_retirement(outcome: Option<&FolderMetadata>) -> FolderRetirement {
    match outcome {
        Some(FolderMetadata::Carried) => FolderRetirement::OnceTheCopyStillMatches,
        Some(FolderMetadata::Failed(reason)) => FolderRetirement::Keep(format!(
            "its own extended attributes or named streams did not reach the destination folder ({reason}), so it was kept with them"
        )),
        None | Some(FolderMetadata::Untouched) | Some(FolderMetadata::Dropped) => {
            FolderRetirement::OnceTheDestinationIsAFolder
        }
    }
}

#[cfg(test)]
mod tests {
    use super::{folder_part, folder_retirement, FolderMetadata, FolderRetirement};

    #[test]
    fn a_folder_that_was_already_there_is_retired_once_its_destination_is_a_folder() {
        assert_eq!(
            folder_retirement(None),
            FolderRetirement::OnceTheDestinationIsAFolder
        );
        assert_eq!(
            folder_retirement(Some(&FolderMetadata::Untouched)),
            FolderRetirement::OnceTheDestinationIsAFolder
        );
    }

    #[test]
    fn a_folder_whose_metadata_the_destination_cannot_hold_is_retired_without_it() {
        assert_eq!(
            folder_retirement(Some(&FolderMetadata::Dropped)),
            FolderRetirement::OnceTheDestinationIsAFolder
        );
    }

    #[test]
    fn a_folder_that_took_its_metadata_is_retired_only_while_the_copy_still_matches() {
        assert_eq!(
            folder_retirement(Some(&FolderMetadata::Carried)),
            FolderRetirement::OnceTheCopyStillMatches
        );
    }

    #[test]
    fn a_folder_whose_metadata_failed_keeps_its_source_and_says_why() {
        match folder_retirement(Some(&FolderMetadata::Failed("Access is denied.".into()))) {
            FolderRetirement::Keep(reason) => {
                assert!(reason.contains("Access is denied."), "{reason}");
                assert!(reason.contains("extended attributes"), "{reason}");
            }
            other => panic!("{other:?}"),
        }
    }

    #[test]
    fn a_failure_outweighs_a_drop_and_a_drop_outweighs_a_carry() {
        use FolderMetadata::*;
        assert_eq!(Carried.and(Dropped), Dropped);
        assert_eq!(Dropped.and(Carried), Dropped);
        assert_eq!(Dropped.and(Failed("a".into())), Failed("a".into()));
        assert_eq!(
            Failed("a".into()).and(Failed("b".into())),
            Failed("a; b".into())
        );
        assert_eq!(Untouched.and(Carried), Carried);
        assert_eq!(Untouched.and(Untouched), Untouched);
        assert_eq!(folder_part(Ok(()), false), Carried);
        assert_eq!(folder_part(Ok(()), true), Carried);
        assert_eq!(folder_part(Err("e".into()), true), Dropped);
        assert_eq!(folder_part(Err("e".into()), false), Failed("e".into()));
    }
}
