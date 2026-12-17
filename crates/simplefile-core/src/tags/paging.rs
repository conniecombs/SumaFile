use super::{normalize_tag_path, read_tag, Tag};
use crate::settings_store::open_metadata_db_reader;
use rusqlite::{params, Connection};
use serde::Serialize;

const ROW_LIMIT: usize = 4096;
const BYTE_LIMIT: usize = 2 * 1024 * 1024;

#[derive(Debug, Serialize)]
pub struct Assignment {
    path: String,
    id: i64,
}

#[derive(Debug, Serialize)]
pub struct LabelPage {
    revision: i64,
    next: i64,
    unchanged: bool,
    tags: Vec<Tag>,
    items: Vec<Assignment>,
}

pub(crate) fn init_label_revision(db: &Connection) -> rusqlite::Result<()> {
    db.execute_batch(
        "CREATE TABLE IF NOT EXISTS label_state (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            revision INTEGER NOT NULL
         );
         INSERT OR IGNORE INTO label_state (id, revision) VALUES (1, 0);",
    )?;
    for table in ["tags", "file_tags"] {
        for action in ["INSERT", "UPDATE", "DELETE"] {
            db.execute_batch(&format!(
                "CREATE TRIGGER IF NOT EXISTS sumafile_{table}_{action}
                 AFTER {action} ON {table} BEGIN
                    UPDATE label_state SET revision=revision+1 WHERE id=1;
                 END;"
            ))?;
        }
    }
    Ok(())
}

/// Read definitions first, then assignments under the same revision. A new
/// revision at any later cursor tells the caller to discard its partial result.
pub fn label_page(after: i64, known: i64, definitions: bool) -> Result<LabelPage, String> {
    let mut db = open_metadata_db_reader()?;
    read_page(&mut db, after, known, definitions)
}

fn read_page(
    db: &mut Connection,
    after: i64,
    known: i64,
    definitions: bool,
) -> Result<LabelPage, String> {
    if after < 0 || known < -1 {
        return Err("Invalid label page cursor".into());
    }
    let error = |e: rusqlite::Error| format!("Reading labels: {e}");
    let tx = db.transaction().map_err(error)?;
    let revision = tx
        .query_row("SELECT revision FROM label_state WHERE id=1", [], |row| {
            row.get::<_, i64>(0)
        })
        .map_err(error)?;
    let first = definitions && after == 0;
    let mut page = LabelPage {
        revision,
        next: 0,
        unchanged: first && known == revision,
        tags: Vec::new(),
        items: Vec::new(),
    };
    if page.unchanged || (!first && revision != known) {
        return Ok(page);
    }
    let sql = if definitions {
        "SELECT id, name, color FROM tags WHERE id > ?1 ORDER BY id LIMIT ?2"
    } else {
        "SELECT ft.rowid, ft.file_path, ft.tag_id FROM file_tags ft
         JOIN tags t ON ft.tag_id=t.id WHERE ft.rowid > ?1 ORDER BY ft.rowid LIMIT ?2"
    };
    let mut stmt = tx.prepare_cached(sql).map_err(error)?;
    let mut rows = stmt
        .query(params![after, ROW_LIMIT as i64 + 1])
        .map_err(error)?;
    let mut last = after;
    let mut size = 0;
    while let Some(row) = rows.next().map_err(error)? {
        if size >= BYTE_LIMIT || page.tags.len() + page.items.len() == ROW_LIMIT {
            page.next = last;
            break;
        }
        last = row.get(0).map_err(error)?;
        if definitions {
            let tag = read_tag(row).map_err(error)?;
            size += tag.name.len() + tag.color.len() + 64;
            page.tags.push(tag);
        } else {
            let path = normalize_tag_path(
                row.get_ref(1)
                    .map_err(error)?
                    .as_str()
                    .map_err(|e| e.to_string())?,
            );
            let id = row.get(2).map_err(error)?;
            size += path.len() + 48;
            page.items.push(Assignment { path, id });
        }
    }
    Ok(page)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn setup() -> Connection {
        let db = Connection::open_in_memory().unwrap();
        db.execute_batch(
            "PRAGMA foreign_keys=ON;
             CREATE TABLE tags(id INTEGER PRIMARY KEY, name TEXT, color TEXT);
             CREATE TABLE file_tags(file_path TEXT, tag_id INTEGER REFERENCES tags(id) ON DELETE CASCADE,
                PRIMARY KEY(file_path, tag_id));"
        ).unwrap();
        init_label_revision(&db).unwrap();
        init_label_revision(&db).unwrap();
        db.execute("INSERT INTO tags VALUES(1,'Work','#123456')", [])
            .unwrap();
        db
    }

    #[test]
    fn current_revision_skips_assignments_and_all_edits_invalidate_it() {
        let mut db = setup();
        let first = read_page(&mut db, 0, -1, true).unwrap();
        assert_eq!(first.tags[0].name, "Work");
        assert_eq!(first.revision, 1);
        let cached = read_page(&mut db, 0, first.revision, true).unwrap();
        assert!(cached.unchanged && cached.tags.is_empty() && cached.items.is_empty());
        let mut last = first.revision;
        for sql in [
            "INSERT INTO file_tags VALUES('x',1)",
            "UPDATE file_tags SET file_path='y'",
            "UPDATE tags SET color='#987654'",
            "DELETE FROM tags",
        ] {
            db.execute(sql, []).unwrap();
            let now = read_page(&mut db, 0, last, true).unwrap();
            assert!(!now.unchanged && now.revision > last);
            last = now.revision;
        }
        assert!(read_page(&mut db, 0, last, false).unwrap().items.is_empty());
        assert!(read_page(&mut db, -1, last, false).is_err());
    }

    #[test]
    fn thousands_of_items_survive_page_boundaries_and_refresh_after_a_racing_write() {
        let mut db = setup();
        db.execute_batch(
            "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM n WHERE x < 5100)
             INSERT INTO file_tags SELECT 'folder/' || x, 1 FROM n;",
        )
        .unwrap();
        let revision = read_page(&mut db, 0, -1, true).unwrap().revision;
        let first = read_page(&mut db, 0, revision, false).unwrap();
        assert_eq!(first.items.len(), ROW_LIMIT);
        let next = read_page(&mut db, first.next, revision, false).unwrap();
        assert_eq!(next.items.len(), 5100 - ROW_LIMIT);
        assert_eq!(next.next, 0);
        let names = first
            .items
            .iter()
            .chain(&next.items)
            .map(|item| &item.path)
            .collect::<std::collections::HashSet<_>>();
        assert_eq!(names.len(), 5100);
        db.execute("DELETE FROM file_tags WHERE rowid=1", [])
            .unwrap();
        let stale = read_page(&mut db, first.next, revision, false).unwrap();
        assert!(stale.revision != revision && stale.items.is_empty());
    }
}
