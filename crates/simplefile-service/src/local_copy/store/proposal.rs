//! Versioned queue records. Decode and authenticate the immutable selection
//! without opening either data volume. Live validation belongs to admission.

use super::{checksum, storage_error};
use crate::local_copy::{catalog, folder, membership, scope};
use rusqlite::{params, Connection};
use std::path::Path;

#[derive(PartialEq)]
pub(super) struct Proposal {
    pub(super) id: String,
    pub(super) source: String,
    pub(super) destination: String,
    // Always the underlying operation checksum, including while a v6 choice
    // protects the on-disk proposal. Receipt identities never change.
    pub(super) checksum: String,
    pub(super) accepted: i64,
    // Unlike a temporary skip choice the operation stays distinct through
    // acceptance, recovery, projection and every history action.
    pub(super) action: Action,
    pub(super) reviewed: Option<Reviewed>,
    pub(super) selection: Option<Selection>,
    pub(super) skip_only: Option<SkipChoice>,
}

#[derive(PartialEq)]
pub(super) enum Action {
    Copy,
    Rename,
    VerifiedMove,
    CreateFolder(folder::Creation),
}

#[derive(PartialEq)]
pub(super) enum Reviewed {
    KeepBoth(String),
    Replace(String),
}

impl Reviewed {
    pub(super) fn revision(&self) -> &str {
        match self {
            Self::KeepBoth(r) | Self::Replace(r) => r,
        }
    }

    fn tag(&self) -> &'static str {
        match self {
            Self::KeepBoth(_) => "keep-both-v1",
            Self::Replace(_) => "replace-proposal-v1",
        }
    }
}

#[derive(PartialEq)]
pub(super) struct Selection {
    pub(super) from: String,
    pub(super) to: String,
    pub(super) revision: String,
}

#[derive(PartialEq)]
pub(super) struct SkipChoice {
    command: String,
    version: String,
    layout: i64,
}

impl SkipChoice {
    fn read(db: &Connection) -> Result<Self, String> {
        // query_one rejects both a missing choice and multiple choices.
        let choice = db
            .query_one(
                "SELECT command,version,layout FROM main.skip_choice",
                [],
                |row| {
                    Ok(Self {
                        command: row.get(0)?,
                        version: row.get(1)?,
                        layout: row.get(2)?,
                    })
                },
            )
            .map_err(storage_error)?;
        if !catalog::valid_id(&choice.command)
            || choice.version.len() != 64
            || !choice
                .version
                .bytes()
                .all(|b| b.is_ascii_digit() || matches!(b, b'a'..=b'f'))
            || !matches!(choice.layout, 4 | 5)
        {
            return Err("Invalid skip-only choice".into());
        }
        Ok(choice)
    }

    fn wrap(&self, digest: &str) -> String {
        checksum(&[
            "skip-only-v1",
            digest,
            &self.command,
            &self.version,
            &self.layout.to_string(),
        ])
    }
}

impl Proposal {
    pub(super) fn replacement_revision(&self) -> Option<&str> {
        match &self.reviewed {
            Some(Reviewed::Replace(revision)) => Some(revision),
            _ => None,
        }
    }

    // Capture the affected file before the catalog write lock and check
    // the same name and identity again inside the acceptance transaction.
    pub(super) fn mutation<'a>(
        &'a self,
        source_revision: &'a str,
    ) -> Option<catalog::Mutation<'a>> {
        use catalog::Mutation;
        match self.action {
            Action::Rename => Some(Mutation::Rename(&self.source, source_revision)),
            Action::VerifiedMove => Some(Mutation::Staged(&self.source, source_revision)),
            Action::Copy => self
                .replacement_revision()
                .map(|revision| Mutation::Staged(&self.destination, revision)),
            Action::CreateFolder(_) => None,
        }
    }

    pub(super) fn read(db: &Connection, operation_id: &str) -> Result<Self, String> {
        let (proposal, attempt_tables) = Self::identity(db, operation_id)?;
        // The acceptance flag and attempt table must agree after recovery.
        if proposal.accepted != attempt_tables {
            return Err("Damaged or mismatched local copy proposal".into());
        }
        Ok(proposal)
    }

    // The same ticket is checked at claim, attach, acceptance, promotion
    // and settlement. Reuse the SQL, never the rows from a previous check.
    pub(super) fn identity(db: &Connection, operation_id: &str) -> Result<(Self, i64), String> {
        let version: i64 = db
            .query_one("PRAGMA user_version", [], |row| row.get(0))
            .map_err(storage_error)?;
        let (guarded, attempt_tables): (bool, i64) = db
            .prepare_cached(
                "SELECT count(*) FILTER (WHERE name='skip_choice')>0,
                        count(*) FILTER (WHERE name='copy_attempt')
                 FROM main.sqlite_schema WHERE type='table'",
            )
            .map_err(storage_error)?
            .query_one([], |row| Ok((row.get(0)?, row.get(1)?)))
            .map_err(storage_error)?;
        if guarded != (version == 6) {
            return Err("Mismatched skip-only proposal".into());
        }
        let choice = guarded.then(|| SkipChoice::read(db)).transpose()?;
        let layout = choice.as_ref().map_or(version, |choice| choice.layout);
        let proposal = Self::read_layout(db, operation_id, layout, choice)?;
        Ok((proposal, attempt_tables))
    }

    fn read_layout(
        db: &Connection,
        operation_id: &str,
        layout: i64,
        choice: Option<SkipChoice>,
    ) -> Result<Self, String> {
        let fields = match layout {
            4 => "SELECT id,source,destination,checksum,accepted FROM proposal",
            5 | 7 | 10..=12 => "SELECT id,source,destination,checksum,accepted,source_parent,destination_parent,selected_revision FROM proposal",
            8 | 9 => "SELECT id,source,destination,checksum,accepted,source_parent,destination_parent,selected_revision,existing_revision FROM proposal",
            _ => return Err("Unsupported local copy proposal layout".into()),
        };
        let mut proposal = db
            .prepare_cached(fields)
            .map_err(storage_error)?
            .query_one([], |row| {
                Ok(Self {
                    id: row.get(0)?,
                    source: row.get(1)?,
                    destination: row.get(2)?,
                    checksum: row.get(3)?,
                    accepted: row.get(4)?,
                    action: match layout {
                        7 => Action::Rename,
                        10 => Action::VerifiedMove,
                        11 => Action::CreateFolder(folder::Creation::Local),
                        12 => Action::CreateFolder(folder::Creation::CrossVolume),
                        _ => Action::Copy,
                    },
                    reviewed: match layout {
                        8 => Some(Reviewed::KeepBoth(row.get(8)?)),
                        9 => Some(Reviewed::Replace(row.get(8)?)),
                        _ => None,
                    },
                    skip_only: choice,
                    selection: if matches!(layout, 5 | 7..=12) {
                        Some(Selection {
                            from: row.get(5)?,
                            to: row.get(6)?,
                            revision: row.get(7)?,
                        })
                    } else {
                        None
                    },
                })
            })
            .map_err(storage_error)?;
        let mut fields = vec![operation_id, &proposal.source, &proposal.destination];
        match proposal.action {
            Action::Copy => (),
            Action::Rename => fields.insert(0, "move-proposal-v1"),
            Action::VerifiedMove => fields.insert(0, "verified-move-proposal-v1"),
            Action::CreateFolder(kind) => fields.insert(0, kind.proposal_tag()),
        }
        if let Some(selected) = &proposal.selection {
            fields.extend([
                selected.from.as_str(),
                selected.to.as_str(),
                selected.revision.as_str(),
            ]);
        }
        if let Some(existing) = &proposal.reviewed {
            fields.insert(0, existing.tag());
            fields.push(existing.revision());
        }
        let digest = checksum(&fields);
        if proposal.id != operation_id
            || fields
                .iter()
                .any(|field| field.is_empty() || field.contains('\0'))
            || !matches!(proposal.accepted, 0 | 1)
            || match &proposal.skip_only {
                Some(choice) => proposal.accepted != 0 || proposal.checksum != choice.wrap(&digest),
                None => proposal.checksum != digest,
            }
        {
            return Err("Damaged or mismatched local copy proposal".into());
        }
        proposal.checksum = digest;
        Ok(proposal)
    }

    pub(super) fn require_copy(&self, skip: Option<(&str, &str)>) -> Result<(), String> {
        if self.action != Action::Copy {
            return Err("This ticket cannot authorize a copy or skip".into());
        }
        if self.reviewed.is_some() && skip.is_some() {
            return Err("A reviewed transfer cannot authorize a skip".into());
        }
        if let Some(choice) = &self.skip_only {
            if skip != Some((choice.command.as_str(), choice.version.as_str())) {
                return Err("Only the reviewed skip is permitted for this proposal".into());
            }
        }
        Ok(())
    }

    // SQLite may have spilled the accepted row but not page 1 (the schema)
    // when the writer died. Only the immutable journal probe can see that
    // mixed state. It has no authority to accept, submit or return a receipt.
    pub(super) fn journal_identity(db: &Connection, id: &str) -> Result<(Self, bool), String> {
        let version: i64 = db
            .query_one("PRAGMA user_version", [], |row| row.get(0))
            .map_err(storage_error)?;
        if version == 6 {
            let accepted: i64 = db
                .query_one("SELECT accepted FROM proposal", [], |row| row.get(0))
                .map_err(storage_error)?;
            if accepted == 1 {
                let columns: i64 = db
                    .query_one(
                        "SELECT count(*) FROM pragma_table_info('proposal')",
                        [],
                        |row| row.get(0),
                    )
                    .map_err(storage_error)?;
                let layout = match columns {
                    5 => 4,
                    8 => 5,
                    _ => return Err("Invalid skip-only journal layout".into()),
                };
                return Ok((Self::read_layout(db, id, layout, None)?, true));
            }
        }
        let (proposal, _) = Self::identity(db, id)?;
        Ok((proposal, version == 6))
    }

    // Convert a reviewed skip to the ordinary receipt layout only inside
    // the same transaction that records its command and terminal result.
    // Failure at any later step restores the guard with the proposal.
    pub(super) fn mark_accepted(&self, tx: &rusqlite::Transaction<'_>) -> Result<(), String> {
        let stored = match &self.skip_only {
            Some(choice) => choice.wrap(&self.checksum),
            None => self.checksum.clone(),
        };
        let changed = tx
            .execute(
                "UPDATE proposal SET accepted=1, checksum=?4
                 WHERE accepted=0 AND id=?1 AND source=?2 AND destination=?3 AND checksum=?5",
                params![
                    self.id,
                    self.source,
                    self.destination,
                    self.checksum,
                    stored
                ],
            )
            .map_err(storage_error)?;
        if changed != 1 {
            return Err("Local copy proposal changed before acceptance".into());
        }
        if let Some(choice) = &self.skip_only {
            tx.execute_batch("DROP TABLE main.skip_choice;")
                .map_err(storage_error)?;
            tx.pragma_update(None, "user_version", choice.layout)
                .map_err(storage_error)?;
        }
        Ok(())
    }

    pub(super) fn folder(&self) -> Option<folder::Creation> {
        if let Action::CreateFolder(kind) = self.action {
            Some(kind)
        } else {
            None
        }
    }

    pub(super) fn matches_creation(&self, stamp: &str) -> bool {
        match (self.folder(), &self.selection) {
            (Some(kind), Some(s)) => kind.matches(&s.revision, &s.to, stamp),
            _ => false,
        }
    }

    pub(super) fn check_scope(&self, profile: &Path) -> Result<(), String> {
        let root = profile.parent().ok_or("Missing fixture root")?;
        if let Some(kind) = self.folder() {
            // Opening a proposal for replay or recovery also requires the
            // enrolled folder reader, even before an attempt exists.
            let _membership = membership::pin(profile, membership::Reader::Folder)?;
            if self
                .selection
                .as_ref()
                .is_none_or(|s| !kind.valid_selection(root, &s.from, &s.to, &s.revision))
            {
                return Err("Invalid selected directory revision".into());
            }
            return folder::validate_scope(root, &self.source, &self.destination);
        }
        if self.action == Action::VerifiedMove {
            return scope::validate_verified_move(root, &self.source, &self.destination);
        }
        if matches!(self.reviewed, Some(Reviewed::KeepBoth(_))) {
            return scope::validate_keep_both(root, &self.source, &self.destination);
        }
        if self.reviewed.is_some() {
            return scope::validate_replacement(root, &self.source, &self.destination);
        }
        let nested = scope::validate_scope(root, &self.source, &self.destination)?;
        if (nested || self.action != Action::Copy) != self.selection.is_some() {
            return Err("Wrong ticket version for this copy scope".into());
        }
        Ok(())
    }
}
