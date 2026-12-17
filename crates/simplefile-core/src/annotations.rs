//! Ratings and notes live only in SumaFile's local metadata database.
//! Neither reading a page nor annotating an offline file opens it.
use crate::settings_store::{open_metadata_db, open_metadata_db_reader};
use crate::tags::{normalize_tag_path, path_key, self_and_ancestors, SEPARATOR};
use rusqlite::{params, Connection, OptionalExtension, Transaction, TransactionBehavior};
use serde::{Deserialize, Serialize};
use std::collections::{HashMap, HashSet};

const MAX_NOTE: usize = 2048;
const PAGE_ROWS: usize = 1024;
const PAGE_BYTES: usize = 2 * 1024 * 1024;

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct FileAnnotation {
    pub path: String,
    pub rating: u8,
    pub note: String,
}

#[derive(Debug, Serialize)]
pub struct AnnotationPage {
    pub revision: i64,
    pub next: i64,
    pub unchanged: bool,
    pub items: Vec<FileAnnotation>,
}

/// Group identical before and after values once for a multi-file edit.
/// Checking the old values makes Undo safe even after edits in another window.
#[derive(Debug, Clone, Deserialize)]
pub struct AnnotationChange {
    pub paths: Vec<String>,
    pub before_rating: u8,
    pub before_note: String,
    pub rating: u8,
    pub note: String,
}

fn db(error: rusqlite::Error) -> String {
    format!("File ratings and notes: {error}")
}

fn revision(connection: &Connection) -> Result<i64, String> {
    connection
        .query_row(
            "SELECT revision FROM annotation_state WHERE id=1",
            [],
            |row| row.get(0),
        )
        .map_err(db)
}

fn changed(connection: &Connection) -> Result<i64, String> {
    connection
        .execute(
            "UPDATE annotation_state SET revision=revision+1 WHERE id=1",
            [],
        )
        .map_err(db)?;
    revision(connection)
}

fn item(row: &rusqlite::Row<'_>) -> rusqlite::Result<FileAnnotation> {
    Ok(FileAnnotation {
        path: row.get(0)?,
        rating: row.get(1)?,
        note: row.get(2)?,
    })
}

pub fn page(after: i64, known: i64) -> Result<AnnotationPage, String> {
    let mut connection = open_metadata_db_reader()?;
    read_page(&mut connection, after, known)
}

fn read_page(
    connection: &mut Connection,
    after: i64,
    known: i64,
) -> Result<AnnotationPage, String> {
    if after < 0 || known < -1 {
        return Err("Invalid annotation page cursor".into());
    }
    let tx = connection.transaction().map_err(db)?;
    let current = revision(&tx)?;
    let mut page = AnnotationPage {
        revision: current,
        next: 0,
        unchanged: after == 0 && known == current,
        items: Vec::new(),
    };
    // A second commit between two pages invalidates the cursor. The reader
    // discards its partial map and starts again at the new revision.
    if page.unchanged || (after != 0 && current != known) {
        return Ok(page);
    }
    let mut statement = tx.prepare_cached(
        "SELECT file_path, rating, note, rowid FROM file_annotations WHERE rowid > ?1 ORDER BY rowid LIMIT ?2"
    ).map_err(db)?;
    let mut rows = statement
        .query(params![after, PAGE_ROWS as i64 + 1])
        .map_err(db)?;
    let mut bytes = 0;
    let mut last = 0;
    while let Some(row) = rows.next().map_err(db)? {
        let value = item(row).map_err(db)?;
        bytes += value.path.len() + value.note.len();
        if page.items.len() >= PAGE_ROWS || (bytes > PAGE_BYTES && !page.items.is_empty()) {
            page.next = last;
            break;
        }
        page.items.push(value);
        last = row.get(3).map_err(db)?;
    }
    Ok(page)
}

const UPSERT: &str =
    "INSERT INTO file_annotations(file_path,path_key,rating,note) VALUES(?1,?2,?3,?4)
    ON CONFLICT(file_path) DO UPDATE SET rating=excluded.rating, note=excluded.note";

pub fn apply(changes: Vec<AnnotationChange>) -> Result<i64, String> {
    let mut connection = open_metadata_db()?;
    apply_batch(&mut connection, changes)
}

fn apply_batch(connection: &mut Connection, changes: Vec<AnnotationChange>) -> Result<i64, String> {
    let tx = connection
        .transaction_with_behavior(TransactionBehavior::Immediate)
        .map_err(db)?;
    let mut seen = HashSet::new();
    let mut touched = false;
    {
        let mut old = tx
            .prepare_cached("SELECT rating, note FROM file_annotations WHERE file_path=?1")
            .map_err(db)?;
        let mut save = tx.prepare_cached(UPSERT).map_err(db)?;
        let mut clear = tx
            .prepare_cached("DELETE FROM file_annotations WHERE file_path=?1")
            .map_err(db)?;
        for group in changes {
            for (rating, note) in [
                (group.rating, &group.note),
                (group.before_rating, &group.before_note),
            ] {
                if rating > 5 || note.contains('\0') || note.encode_utf16().count() > MAX_NOTE {
                    return Err(
                        "Use a rating from 0 to 5 and a note up to 2,048 characters.".into(),
                    );
                }
            }
            for path in group.paths {
                let path = normalize_tag_path(&path);
                if path.is_empty()
                    || path.contains('\0')
                    || path.encode_utf16().count() > 32767
                    || !seen.insert(path.clone())
                {
                    return Err("A file path is missing, repeated or invalid.".into());
                }
                let (rating, note) = old
                    .query_row([&path], |row| {
                        Ok((row.get::<_, u8>(0)?, row.get::<_, String>(1)?))
                    })
                    .optional()
                    .map_err(db)?
                    .unwrap_or_default();
                if (rating, &note) != (group.before_rating, &group.before_note) {
                    return Err(format!("Ratings or notes for {path} changed. Reopen the editor to review them. No changes were saved."));
                }
                if (rating, &note) == (group.rating, &group.note) {
                    continue;
                }
                if group.rating == 0 && group.note.is_empty() {
                    clear.execute([&path]).map_err(db)?;
                } else {
                    save.execute(params![&path, path_key(&path), group.rating, &group.note])
                        .map_err(db)?;
                }
                touched = true;
            }
        }
    }
    let current = if touched {
        changed(&tx)?
    } else {
        revision(&tx)?
    };
    tx.commit().map_err(db)?;
    Ok(current)
}

/// Read beneath the affected roots in the same transaction as color labels.
pub(crate) fn affected(
    tx: &Transaction<'_>,
    roots: &[String],
) -> Result<HashMap<String, FileAnnotation>, String> {
    if roots.is_empty()
        || !tx
            .query_row("SELECT EXISTS(SELECT 1 FROM file_annotations)", [], |r| {
                r.get::<_, bool>(0)
            })
            .map_err(db)?
    {
        return Ok(HashMap::new());
    }
    let mut rows = HashMap::new();
    if roots.len() > 128 {
        // Avoid a range lookup for every file in a large move.
        let selected: HashSet<_> = roots.iter().map(String::as_str).collect();
        let mut all = tx
            .prepare_cached("SELECT file_path, rating, note FROM file_annotations")
            .map_err(db)?;
        for row in all.query_map([], item).map_err(db)? {
            let value = row.map_err(db)?;
            if self_and_ancestors(&value.path).any(|p| selected.contains(path_key(p).as_str())) {
                rows.insert(value.path.clone(), value);
            }
        }
    } else {
        let mut query = tx
            .prepare_cached(
                "SELECT file_path, rating, note FROM file_annotations
             WHERE path_key=?1 OR (path_key>=?2 AND path_key<?3)",
            )
            .map_err(db)?;
        for root in roots {
            let base = root.trim_end_matches(SEPARATOR);
            let start = format!("{base}{SEPARATOR}");
            let end = format!("{base}{}", (SEPARATOR as u8 + 1) as char);
            for row in query
                .query_map(params![root, start, end], item)
                .map_err(db)?
            {
                let value = row.map_err(db)?;
                rows.insert(value.path.clone(), value);
            }
        }
    }
    Ok(rows)
}

/// Read all old values before writing any new ones so swaps are safe.
pub(crate) fn relocate(
    tx: &Transaction<'_>,
    rows: HashMap<String, FileAnnotation>,
    routes: &crate::tags::MetadataRoutes,
) -> Result<(), String> {
    if rows.is_empty() {
        return Ok(());
    }
    let mut remove = tx
        .prepare_cached("DELETE FROM file_annotations WHERE file_path=?1")
        .map_err(db)?;
    let mut destinations = HashMap::new();
    let mut modified = false;
    for (path, value) in rows {
        let Some(action) = routes.resolve(&path) else {
            continue;
        };
        remove.execute([path]).map_err(db)?;
        modified = true;
        if let crate::tags::MetadataAction::Move(target) = action {
            if destinations.insert(target, value).is_some() {
                return Err("Two annotations would use the same name".into());
            }
        }
    }
    if !modified {
        return Ok(());
    }
    let mut write = tx.prepare_cached(UPSERT).map_err(db)?;
    for (target, value) in destinations {
        write
            .execute(params![target, path_key(&target), value.rating, value.note])
            .map_err(db)?;
    }
    changed(tx)?;
    Ok(())
}
