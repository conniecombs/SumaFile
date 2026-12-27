//! The catalog stores only a pending copy's target. The ticket also binds
//! the source, the stage (possibly already published) and, for Keep both,
//! the original occupant. External renames must not release any of them.
//! Compare immutable ticket evidence before taking the catalog write lock.
use super::{catalog, storage_error, Job, Proposal};
use crate::local_copy::migration;
use rusqlite::{Connection, OpenFlags};
use std::path::Path;
use std::time::Duration;

const WAIT: &str = "A copy is still in progress. Wait for it to settle, then try again.";
const REVIEW: &str =
    "An interrupted copy lacks verified staging evidence. Review it before moving files.";

#[derive(PartialEq)]
struct Claim {
    id: String,
    destination: String,
    digest: String,
}

pub(in crate::local_copy) struct PendingCopies(Vec<Claim>);

impl PendingCopies {
    fn list(db: &Connection, schema: &str) -> Result<Vec<Claim>, String> {
        let filter = crate::local_copy::review::outstanding(db, schema, "p")?;
        let mut stmt = db
            .prepare(&format!(
                "SELECT p.operation,p.destination,a.digest FROM {schema}.pending p
             LEFT JOIN {schema}.changes a ON a.operation=p.operation AND a.phase=1
             WHERE instr(p.checksum,'move-v1:')<>1 AND {filter} ORDER BY p.operation LIMIT ?1"
            ))
            .map_err(storage_error)?;
        let claims = stmt
            .query_map([catalog::MAX_PENDING + 1], |row| {
                Ok(Claim {
                    id: row.get(0)?,
                    destination: row.get(1)?,
                    digest: row.get(2)?,
                })
            })
            .map_err(storage_error)?
            .collect::<Result<Vec<_>, _>>()
            .map_err(storage_error)?;
        if claims.len() > catalog::MAX_PENDING as usize {
            return Err("Too many unresolved copies".into());
        }
        Ok(claims)
    }

    // The caller already holds the move source against writes and renames.
    // A stage record is insert-only; neither settlement nor ACK rewrites it.
    // Release the catalog reader before opening a single read-only ticket.
    pub(in crate::local_copy) fn capture(
        db: &Connection,
        schema: &str,
        profile: &Path,
        revision: &str,
    ) -> Result<Self, String> {
        if !db.is_autocommit() {
            return Err("Cannot inspect copy tickets inside a catalog transaction".into());
        }
        let current = catalog::identity(revision).ok_or("Missing move identity")?;
        let claims = Self::list(db, schema)?;
        for claim in &claims {
            claim.check(profile, current)?;
        }
        Ok(Self(claims))
    }

    // No other ticket access under BEGIN IMMEDIATE. A newly accepted copy
    // cannot slip between the checks, and the same GUID cannot be reused.
    pub(in crate::local_copy) fn verify(
        self,
        db: &rusqlite::Transaction<'_>,
        schema: &str,
    ) -> Result<(), String> {
        if self.0 != Self::list(db, schema)? {
            return Err(
                "The pending copies changed. Check the files and try the move again.".into(),
            );
        }
        Ok(())
    }
}

fn valid_identity(value: &str) -> bool {
    let Some((volume, file)) = value.split_once('.') else {
        return false;
    };
    let (Ok(volume), Ok(file)) = (
        u64::from_str_radix(volume, 16),
        u128::from_str_radix(file, 16),
    ) else {
        return false;
    };
    file != 0 && value == format!("{volume:x}.{file:x}")
}

fn read_error(error: rusqlite::Error) -> String {
    match error.sqlite_error_code() {
        Some(rusqlite::ErrorCode::DatabaseBusy | rusqlite::ErrorCode::DatabaseLocked) => {
            WAIT.into()
        }
        _ => storage_error(error),
    }
}

impl Claim {
    fn check(&self, profile: &Path, current: &str) -> Result<(), String> {
        let path = Job::ticket_path(profile, &self.id)?;
        let _ticket = migration::pin(&path)?;
        let mut db = Connection::open_with_flags(
            &path,
            OpenFlags::SQLITE_OPEN_READ_ONLY | OpenFlags::SQLITE_OPEN_NOFOLLOW,
        )
        .map_err(read_error)?;
        db.busy_timeout(Duration::ZERO).map_err(read_error)?;
        db.execute_batch("PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;")
            .map_err(read_error)?;
        let tx = db.transaction().map_err(read_error)?;
        // Acquire the SQLite read lock now so even a busy first read gets
        // the wait-and-retry message rather than a generic database error.
        let _: i64 = tx
            .query_one("SELECT count(*) FROM sqlite_schema", [], |r| r.get(0))
            .map_err(read_error)?;
        let proposal = Proposal::read(&tx, &self.id)?;
        proposal.check_scope(profile)?;
        if proposal.accepted != 1
            || proposal.action == super::Action::Rename
            || proposal.destination != self.destination
        {
            return Err(REVIEW.into());
        }
        let (receipt, _) = Job::read_attempt(
            &tx,
            profile.to_str().ok_or("Invalid move profile")?,
            &proposal,
        )?;
        if receipt.intent_digest != self.digest {
            return Err(REVIEW.into());
        }
        if !matches!(receipt.status.as_str(), "accepted" | "needsReview") {
            return Err(WAIT.into());
        }
        // A mirror only reserves a directory name. It never owns a staged
        // file or moves an existing object, even after an interruption.
        if proposal.action == super::Action::CreateFolder {
            return Ok(());
        }
        let source = catalog::identity(&receipt.source_revision)
            .filter(|s| valid_identity(s))
            .ok_or(REVIEW)?;
        if source == current {
            return Err("A pending copy still owns this source file".into());
        }
        // The catalog's pending name is the alternate, not the original.
        // Even Undo of an earlier transfer must leave the original in place.
        let original = if let Some(reviewed) = &proposal.reviewed {
            let id = catalog::identity(reviewed.revision())
                .filter(|id| valid_identity(id) && *id != source)
                .ok_or(REVIEW)?;
            if id == current {
                return Err("A reviewed copy still owns the original file".into());
            }
            Some(id)
        } else {
            None
        };
        let (digest, path, stage): (String, String, String) = tx
            .query_one(
                "SELECT intent_digest,path,file_id FROM copy_stage",
                [],
                |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
            )
            .map_err(|e| match e {
                rusqlite::Error::QueryReturnedNoRows if receipt.status == "accepted" => {
                    WAIT.to_string()
                }
                _ => REVIEW.to_string(),
            })?;
        if digest != self.digest
            || !valid_identity(&stage)
            || source == stage
            || original == Some(stage.as_str())
            || Path::new(&path).parent() != Path::new(&self.destination).parent()
            || !path.ends_with(".sumafile-partial")
        {
            return Err(REVIEW.into());
        }
        if stage == current {
            return Err("A pending copy still owns this staged or published file".into());
        }
        Ok(())
    }
}
