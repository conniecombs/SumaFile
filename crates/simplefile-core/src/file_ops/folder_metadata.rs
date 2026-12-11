//! What became of a folder's own metadata (its named streams and extended
//! attributes) when the folder was made at the destination, and what a move
//! then needs before it deletes the source folder. The decisions only: the
//! Windows calls are in `metadata_preserve`.

/// What became of a folder's named streams and extended attributes.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub enum FolderMetadata {
    /// Nothing was written: the source folder has none, or the folder was
    /// already at the destination in a copy and keeps its own. (In a move,
    /// `existing_folder` decides for a folder that was there.)
    #[default]
    Untouched,
    /// The folder at the destination holds all of it: this pass wrote it, or
    /// found it there.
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
/// `outcome` (`None`: nothing of its own to carry, or the march did not reach
/// it in this pass). A folder with nothing to carry, or whose metadata the
/// destination cannot hold, needs no metadata at the destination; one whose
/// metadata is at the destination needs it to still match; one whose
/// metadata failed to be written, or that was moved into a folder with other
/// metadata of its own, keeps its source, with that metadata.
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

/// What a moved folder's destination already had of its own when it was
/// there: each user extended attribute as (name, flags, value) and each named
/// stream as (name, hash of its contents). Names are compared in capitals, as
/// Windows compares them.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct OwnMetadata {
    attributes: Vec<(Vec<u8>, u8, Vec<u8>)>,
    /// Each stream as (name in capitals, hash, name as it was read): compared
    /// by the first two, opened by the last.
    streams: Vec<(String, [u8; 32], String)>,
    /// Streams that hold only a beginning of the moved folder's stream of
    /// the same name: what a pass stopped or failed while writing it leaves.
    unfinished: Vec<String>,
}

impl OwnMetadata {
    pub fn new(attributes: Vec<(Vec<u8>, u8, Vec<u8>)>, streams: Vec<(String, [u8; 32])>) -> Self {
        let mut attributes: Vec<_> = attributes
            .into_iter()
            .map(|(name, flags, value)| (name.to_ascii_uppercase(), flags, value))
            .collect();
        attributes.sort();
        let mut streams: Vec<_> = streams
            .into_iter()
            .map(|(name, hash)| (name.to_uppercase(), hash, name))
            .collect();
        streams.sort();
        Self {
            attributes,
            streams,
            unfinished: Vec::new(),
        }
    }

    /// The same, with the streams named (`unfinished_against`, checked with
    /// `unfinished_copy`) holding only a beginning of the moved folder's.
    pub fn with_unfinished(mut self, names: Vec<String>) -> Self {
        self.unfinished = names.into_iter().map(|name| name.to_uppercase()).collect();
        self
    }

    /// The names, as read, of its streams that `source` has with another
    /// value: the ones that may be an unfinished copy of the source's.
    pub fn unfinished_against(&self, source: &Self) -> Vec<String> {
        self.streams
            .iter()
            .filter(|(key, hash, _)| {
                source
                    .streams
                    .iter()
                    .any(|(other, value, _)| other == key && value != hash)
            })
            .map(|(_, _, read)| read.clone())
            .collect()
    }

    pub fn is_empty(&self) -> bool {
        self.attributes.is_empty() && self.streams.is_empty()
    }

    /// Whether both hold the same extended attributes and streams.
    fn same_as(&self, other: &Self) -> bool {
        let compared = |streams: &[(String, [u8; 32], String)]| -> Vec<(String, [u8; 32])> {
            streams
                .iter()
                .map(|(key, hash, _)| (key.clone(), *hash))
                .collect()
        };
        self.attributes == other.attributes && compared(&self.streams) == compared(&other.streams)
    }

    /// Whether everything in it is also in `other`, with the same value, or,
    /// for an unfinished stream, at least under the same name.
    fn within(&self, other: &Self) -> bool {
        self.attributes
            .iter()
            .all(|entry| other.attributes.contains(entry))
            && self.streams.iter().all(|(key, hash, _)| {
                other.streams.iter().any(|(name, value, _)| {
                    name == key && (value == hash || self.unfinished.contains(key))
                })
            })
    }
}

/// Whether what `there` reads is what a pass stopped or failed while writing
/// `moved` leaves: its beginning (all of it, or nothing, counts), or, after a
/// power loss that kept the new length and lost the bytes, zeros no longer
/// than it.
pub fn unfinished_copy(
    there: &mut impl std::io::Read,
    moved: &mut impl std::io::Read,
) -> std::io::Result<bool> {
    let mut start = vec![0u8; 64 * 1024];
    let mut same = vec![0u8; 64 * 1024];
    let (mut beginning, mut zeros) = (true, true);
    loop {
        let read = there.read(&mut start)?;
        if read == 0 {
            return Ok(beginning || zeros);
        }
        zeros &= start[..read].iter().all(|byte| *byte == 0);
        if let Err(error) = moved.read_exact(&mut same[..read]) {
            // Longer than the moved stream: neither.
            return if error.kind() == std::io::ErrorKind::UnexpectedEof {
                Ok(false)
            } else {
                Err(error)
            };
        }
        beginning &= start[..read] == same[..read];
        if !beginning && !zeros {
            return Ok(false);
        }
    }
}

/// What a move does with a source folder's own metadata when the folder was
/// already at the destination.
#[derive(Debug, PartialEq, Eq)]
pub enum ExistingFolder {
    /// A copy (the source folder stays), or a source folder with nothing of
    /// its own: both folders are left as they are.
    Leave,
    /// The folder there has nothing of its own, or only part of the source
    /// folder's (an earlier pass that made it and failed partway): it is
    /// given the source folder's, as a folder the pass made would be.
    Give,
    /// It already holds the same: as if this pass had carried it.
    AlreadyThere,
    /// It has metadata of its own that the source folder does not: it keeps
    /// it, and the source folder is kept with its own.
    KeepBoth,
}

impl ExistingFolder {
    /// The outcome to record, or `None` when the metadata is to be written
    /// and the write decides it.
    pub fn outcome(&self) -> Option<FolderMetadata> {
        match self {
            ExistingFolder::Leave => Some(FolderMetadata::Untouched),
            ExistingFolder::Give => None,
            ExistingFolder::AlreadyThere => Some(FolderMetadata::Carried),
            ExistingFolder::KeepBoth => Some(FolderMetadata::Failed(
                "the folder already there has extended attributes or named streams that differ from the moved folder's, which it keeps".into(),
            )),
        }
    }
}

/// What a move (`moving`) or a copy does with the own metadata of a source
/// folder (`source`) whose destination folder was already there with
/// `destination` of its own. Without this, a move retried after its folder
/// metadata failed would find the folder the first pass made, leave it as it
/// is, and delete the source folder with the only copy of that metadata.
pub fn existing_folder(
    moving: bool,
    source: &OwnMetadata,
    destination: &OwnMetadata,
) -> ExistingFolder {
    if !moving || source.is_empty() {
        ExistingFolder::Leave
    } else if source.same_as(destination) {
        ExistingFolder::AlreadyThere
    } else if destination.within(source) {
        ExistingFolder::Give
    } else {
        ExistingFolder::KeepBoth
    }
}

#[cfg(test)]
mod tests {
    use super::{
        existing_folder, folder_part, folder_retirement, unfinished_copy, ExistingFolder,
        FolderMetadata, FolderRetirement, OwnMetadata,
    };

    fn own(attributes: &[(&str, &str)], streams: &[(&str, u8)]) -> OwnMetadata {
        OwnMetadata::new(
            attributes
                .iter()
                .map(|(name, value)| (name.as_bytes().to_vec(), 0, value.as_bytes().to_vec()))
                .collect(),
            streams
                .iter()
                .map(|(name, hash)| (name.to_string(), [*hash; 32]))
                .collect(),
        )
    }

    #[test]
    fn a_copy_leaves_a_folder_that_was_there_as_it_is() {
        let source = own(&[("A", "1")], &[("tag", 1)]);
        assert_eq!(
            existing_folder(false, &source, &OwnMetadata::default()),
            ExistingFolder::Leave
        );
    }

    #[test]
    fn a_moved_folder_without_metadata_of_its_own_leaves_the_folder_there() {
        let there = own(&[("B", "2")], &[]);
        assert_eq!(
            existing_folder(true, &OwnMetadata::default(), &there),
            ExistingFolder::Leave
        );
    }

    /// A folder an earlier pass made, whose write failed, or one that had
    /// nothing of its own: the moved folder's metadata goes to it, else the
    /// retry would delete the only copy.
    #[test]
    fn a_folder_there_with_none_or_part_of_the_moved_folder_s_metadata_is_given_it() {
        let source = own(&[("A", "1"), ("B", "2")], &[("tag", 1)]);
        assert_eq!(
            existing_folder(true, &source, &OwnMetadata::default()),
            ExistingFolder::Give
        );
        assert_eq!(
            existing_folder(true, &source, &own(&[("b", "2")], &[])),
            ExistingFolder::Give
        );
    }

    /// A pass stopped or failed while it wrote a folder stream leaves an
    /// empty or shortened copy of it: the moved folder's, unfinished, not the
    /// folder's own. The next pass gives it the rest.
    #[test]
    fn a_folder_there_with_an_unfinished_copy_of_a_stream_is_given_it() {
        let source = own(&[("A", "1")], &[("tag", 1), ("note", 3)]);
        let there = own(&[("A", "1")], &[("TAG", 2)]);
        assert_eq!(
            there.unfinished_against(&source),
            vec!["TAG".to_string()],
            "a stream there with another value is the one to look at"
        );
        assert_eq!(
            existing_folder(
                true,
                &source,
                &there.clone().with_unfinished(vec!["TAG".into()])
            ),
            ExistingFolder::Give
        );
        assert_eq!(
            existing_folder(true, &source, &there),
            ExistingFolder::KeepBoth
        );
        // A stream the moved folder does not have is the folder's own.
        let other = own(&[], &[("note2", 2)]).with_unfinished(vec!["NOTE2".into()]);
        assert_eq!(
            existing_folder(true, &source, &other),
            ExistingFolder::KeepBoth
        );
        // Unfinished or not, the same streams are the same.
        let same = own(&[("A", "1")], &[("tag", 1), ("note", 3)]).with_unfinished(vec![]);
        assert_eq!(
            existing_folder(true, &source, &same),
            ExistingFolder::AlreadyThere
        );
    }

    /// Streams are compared by name in capitals, but opened by the name they
    /// were read with: NTFS's capitals are not always the same (ß).
    #[test]
    fn a_stream_to_look_at_is_named_as_it_was_read() {
        let source = own(&[], &[("maße", 1)]);
        let there = own(&[], &[("Maße", 2)]);
        assert_eq!(there.unfinished_against(&source), vec!["Maße".to_string()]);
        assert_eq!(
            existing_folder(
                true,
                &source,
                &there.clone().with_unfinished(vec!["Maße".into()])
            ),
            ExistingFolder::Give
        );
    }

    #[test]
    fn a_stream_is_unfinished_when_it_is_the_beginning_of_the_moved_one_or_zeros() {
        let whole: &[u8] = b"folder stream";
        let unfinished =
            |there: &[u8], moved: &[u8]| unfinished_copy(&mut &there[..], &mut &moved[..]).unwrap();
        assert!(unfinished(b"", whole));
        assert!(unfinished(b"folder", whole));
        assert!(unfinished(whole, whole));
        assert!(!unfinished(b"folder streams", whole));
        assert!(!unfinished(b"Folder", whole));
        // A power loss can keep a stream's new length and lose its bytes,
        // which then read as zeros.
        assert!(unfinished(&[0; 13], whole));
        assert!(unfinished(&[0; 5], whole));
        assert!(!unfinished(&[0; 14], whole));
        assert!(!unfinished(&[0, 0, 1], whole));
        // Longer than one read on each side.
        let long: Vec<u8> = (0..200_000u32).map(|at| (at % 253) as u8).collect();
        assert!(unfinished(&long[..150_001], &long));
        let mut changed = long[..150_001].to_vec();
        changed[150_000] ^= 1;
        assert!(!unfinished(&changed, &long));
        assert!(unfinished(&vec![0; 200_000], &long));
        assert!(!unfinished(&vec![0; 200_001], &long));
    }

    #[test]
    fn a_folder_there_with_the_same_metadata_counts_as_carried() {
        let source = own(&[("A", "1"), ("B", "2")], &[("tag", 1)]);
        let there = own(&[("b", "2"), ("a", "1")], &[("TAG", 1)]);
        assert_eq!(
            existing_folder(true, &source, &there),
            ExistingFolder::AlreadyThere
        );
        assert_eq!(
            ExistingFolder::AlreadyThere.outcome(),
            Some(FolderMetadata::Carried)
        );
    }

    #[test]
    fn a_folder_there_with_its_own_keeps_it_and_so_does_the_moved_folder() {
        let source = own(&[("A", "1")], &[("tag", 1)]);
        for there in [
            own(&[("A", "other")], &[]),
            own(&[], &[("tag", 2)]),
            own(&[], &[("note", 1)]),
        ] {
            assert_eq!(
                existing_folder(true, &source, &there),
                ExistingFolder::KeepBoth
            );
        }
        let outcome = ExistingFolder::KeepBoth.outcome().unwrap();
        match folder_retirement(Some(&outcome)) {
            FolderRetirement::Keep(reason) => {
                assert!(reason.contains("already there"), "{reason}")
            }
            other => panic!("{other:?}"),
        }
        assert_eq!(
            ExistingFolder::Leave.outcome(),
            Some(FolderMetadata::Untouched)
        );
        assert_eq!(ExistingFolder::Give.outcome(), None);
    }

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
