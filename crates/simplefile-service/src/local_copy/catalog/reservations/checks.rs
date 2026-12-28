//! Each transaction can affect two names and two existing files. Test all of
//! them against the very same reservations and unfinished history actions.
//! A previous rename may still own a file even after its name has changed.
use super::{identity, move_guard, pending_checksum};
use crate::local_copy::admission;

// Both kinds check the original object. Only a direct rename records a
// move guard. Staged operations retain the existing copy-style claim so
// PendingCopies can also protect the staged file after a restart.
#[derive(Clone, Copy)]
pub(in crate::local_copy) enum Mutation<'a> {
    Rename(&'a str, &'a str),
    Staged(&'a str, &'a str),
}

impl<'a> Mutation<'a> {
    pub(in crate::local_copy) fn revision(self) -> &'a str {
        match self {
            Self::Rename(_, revision) | Self::Staged(_, revision) => revision,
        }
    }

    fn path(self) -> &'a str {
        match self {
            Self::Rename(path, _) | Self::Staged(path, _) => path,
        }
    }
}

#[derive(Default)]
pub(in crate::local_copy) struct Checks<'a> {
    paths: [Option<&'a str>; 2],
    files: [Option<&'a str>; 2],
}

fn file(revision: &str) -> Result<&str, String> {
    identity(revision).ok_or_else(|| "Missing move identity".into())
}

impl<'a> Checks<'a> {
    pub(super) fn destination(path: Option<&'a str>) -> Self {
        Self {
            paths: [path, None],
            ..Self::default()
        }
    }

    pub(super) fn transfer(
        id: &str,
        destination: &'a str,
        mutation: Option<Mutation<'a>>,
    ) -> Result<(Self, String), String> {
        let mut checks = Self::destination(Some(destination));
        if let Some(change) = mutation {
            let current = file(change.revision())?;
            checks.files[0] = Some(current);
            if change.path() != destination {
                checks.paths[1] = Some(change.path());
            }
            if matches!(change, Mutation::Rename(..)) {
                return Ok((checks, move_guard(id, destination, current)));
            }
        }
        Ok((checks, pending_checksum(id, destination)))
    }

    pub(super) fn history(
        (path, revision): (&'a str, &'a str),
        other: Option<(&'a str, &'a str)>,
    ) -> Result<Self, String> {
        Ok(Self {
            paths: [Some(path), other.map(|(name, _)| name)],
            files: [
                Some(file(revision)?),
                other.map(|(_, r)| file(r)).transpose()?,
            ],
        })
    }

    pub(super) fn moving(&self) -> bool {
        self.files[0].is_some()
    }

    pub(in crate::local_copy) fn owns(&self, object: Option<&str>) -> bool {
        object.is_some() && self.files.contains(&object)
    }

    pub(in crate::local_copy) fn overlaps(&self, target: &str) -> Result<bool, String> {
        for path in self.paths.iter().flatten() {
            if admission::pending_overlap(path, target)? {
                return Ok(true);
            }
        }
        Ok(false)
    }
}
