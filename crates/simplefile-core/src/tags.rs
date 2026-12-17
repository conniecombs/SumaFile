mod paging;
pub(crate) use paging::init_label_revision;
pub use paging::{label_page, LabelPage};

use crate::models::Tag;
use crate::settings_store::{open_metadata_db, open_metadata_db_reader};
use rusqlite::params;
use std::collections::{BTreeSet, HashMap, HashSet};

// The reads go through the reading connection: the writing one is held for
// a whole batch of cached facts, and a reader sees the last committed state
// without waiting for it.
pub fn get_all_tags() -> Result<Vec<Tag>, String> {
    let connection = open_metadata_db_reader()?;
    let mut statement = connection
        .prepare_cached("SELECT id, name, color FROM tags ORDER BY name")
        .map_err(|error| error.to_string())?;

    let rows = statement
        .query_map([], read_tag)
        .map_err(|error| error.to_string())?;

    collect_rows(rows)
}

pub fn create_tag(name: String, color: String) -> Result<Tag, String> {
    validate_tag_input(&name, &color)?;
    let connection = open_metadata_db()?;

    connection
        .execute(
            "INSERT INTO tags (name, color) VALUES (?1, ?2)",
            params![name, color],
        )
        .map_err(|error| error.to_string())?;

    Ok(Tag {
        id: connection.last_insert_rowid(),
        name,
        color,
    })
}

pub fn update_tag(id: i64, name: String, color: String) -> Result<Tag, String> {
    validate_tag_input(&name, &color)?;
    validate_tag_id(id)?;
    let connection = open_metadata_db()?;

    let changed = connection
        .execute(
            "UPDATE tags SET name = ?1, color = ?2 WHERE id = ?3",
            params![name, color, id],
        )
        .map_err(|error| error.to_string())?;
    if changed == 0 {
        return Err(format!("Tag not found: {id}"));
    }

    Ok(Tag { id, name, color })
}

pub fn delete_tag(id: i64) -> Result<(), String> {
    validate_tag_id(id)?;
    let connection = open_metadata_db()?;
    connection
        .execute("DELETE FROM tags WHERE id = ?1", params![id])
        .map_err(|error| error.to_string())?;
    Ok(())
}

/// How label paths are compared on this platform, and what tells one file
/// from another when two paths differ only by case.
struct Spelling<'a> {
    /// Windows: a path names the same file however its case is written,
    /// except in a folder that was made case-sensitive.
    fold: bool,
    /// Whether the two paths name two different files that both exist.
    another_file: &'a dyn Fn(&str, &str) -> bool,
}

impl Spelling<'static> {
    fn of_this_platform() -> Self {
        Self {
            fold: cfg!(windows),
            another_file: &names_another_file,
        }
    }
}

fn names_another_file(one: &str, other: &str) -> bool {
    use sumafile_transfer::staging::file_identity;
    match (
        file_identity(std::path::Path::new(one)),
        file_identity(std::path::Path::new(other)),
    ) {
        (Ok(one), Ok(other)) => one != other,
        // One of them is not there: nothing shows they are two files.
        _ => false,
    }
}

impl Spelling<'_> {
    /// Whether `normalized` goes by its exact spelling: always where case
    /// counts, and on Windows when the store holds labels for another
    /// spelling of it that is another file. Two such files exist only in a
    /// case-sensitive folder, and there each has its own labels.
    fn exact(&self, connection: &rusqlite::Connection, normalized: &str) -> Result<bool, String> {
        if !self.fold {
            return Ok(true);
        }
        let mut statement = connection
            .prepare_cached(
                "SELECT DISTINCT file_path FROM file_tags
                 WHERE file_path = ?1 COLLATE NOCASE AND file_path <> ?1",
            )
            .map_err(|error| error.to_string())?;
        let others = statement
            .query_map(params![normalized], |row| row.get::<_, String>(0))
            .map_err(|error| error.to_string())?
            .collect::<Result<Vec<_>, _>>()
            .map_err(|error| error.to_string())?;
        Ok(others
            .iter()
            .any(|other| (self.another_file)(normalized, other)))
    }
}

pub fn get_tags_for_path(path: String) -> Result<Vec<Tag>, String> {
    tags_for_path_by(path, &Spelling::of_this_platform())
}

fn tags_for_path_by(path: String, spelling: &Spelling<'_>) -> Result<Vec<Tag>, String> {
    validate_path_key(&path)?;
    let normalized = normalize_tag_path(&path);
    let connection = open_metadata_db_reader()?;
    const ANY_CASE: &str = "SELECT DISTINCT t.id, t.name, t.color
             FROM tags t
             JOIN file_tags ft ON t.id = ft.tag_id
             WHERE ft.file_path = ?1 COLLATE NOCASE
             ORDER BY t.name";
    const EXACT: &str = "SELECT t.id, t.name, t.color
             FROM tags t
             JOIN file_tags ft ON t.id = ft.tag_id
             WHERE ft.file_path = ?1
             ORDER BY t.name";
    let sql = if spelling.exact(&connection, &normalized)? {
        EXACT
    } else {
        ANY_CASE
    };

    let mut statement = connection
        .prepare_cached(sql)
        .map_err(|error| error.to_string())?;

    let rows = statement
        .query_map(params![normalized], read_tag)
        .map_err(|error| error.to_string())?;

    collect_rows(rows)
}

pub fn set_tags_for_path(path: String, tag_ids: Vec<i64>) -> Result<(), String> {
    set_tags_for_path_by(path, tag_ids, &Spelling::of_this_platform())
}

fn set_tags_for_path_by(
    path: String,
    tag_ids: Vec<i64>,
    spelling: &Spelling<'_>,
) -> Result<(), String> {
    set_batch(vec![path], tag_ids, "replace", spelling)
}

/// One transaction for a selection. A missing definition or invalid path
/// leaves every label as it was. Only Replace clears unrelated labels.
pub fn set_tags_for_paths(paths: Vec<String>, tag_ids: Vec<i64>, mode: &str) -> Result<(), String> {
    set_batch(paths, tag_ids, mode, &Spelling::of_this_platform())
}

fn set_batch(
    paths: Vec<String>,
    tag_ids: Vec<i64>,
    mode: &str,
    spelling: &Spelling<'_>,
) -> Result<(), String> {
    write_groups(
        vec![LabelChange {
            paths,
            before: Vec::new(),
            after: tag_ids,
        }],
        Some(mode),
        spelling,
    )
}

/// Each path belongs to one group with common prior and desired labels.
/// A subsequent edit in another window invalidates the entire transaction.
#[derive(Debug, serde::Deserialize)]
pub struct LabelChange {
    pub paths: Vec<String>,
    pub before: Vec<i64>,
    pub after: Vec<i64>,
}

pub fn apply_label_changes(changes: Vec<LabelChange>) -> Result<(), String> {
    write_groups(changes, None, &Spelling::of_this_platform())
}

fn write_groups(
    changes: Vec<LabelChange>,
    mode: Option<&str>,
    spelling: &Spelling<'_>,
) -> Result<(), String> {
    if !matches!(mode, None | Some("replace" | "add" | "remove")) {
        return Err("Unknown label operation".into());
    }
    let mut connection = open_metadata_db()?;
    let transaction = connection
        .transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)
        .map_err(|error| error.to_string())?;
    let mut checked = HashSet::new();
    let mut seen = HashSet::new();
    {
        let mut save = transaction
            .prepare_cached("INSERT INTO file_tags (file_path, tag_id) VALUES (?1, ?2)")
            .map_err(|error| error.to_string())?;
        let mut definition = transaction
            .prepare_cached("SELECT id FROM tags WHERE id=?1")
            .map_err(|error| error.to_string())?;
        for group in changes {
            if group.paths.is_empty() {
                return Err("Select at least one item to label".into());
            }
            let ids: BTreeSet<_> = group.after.into_iter().collect();
            let expected: BTreeSet<_> = group.before.into_iter().collect();
            for &id in ids.union(&expected) {
                if checked.insert(id) {
                    validate_tag_id(id)?;
                    if !definition.exists([id]).map_err(|error| error.to_string())? {
                        return Err(
                            "A label was removed. Reopen the editor to refresh the list.".into(),
                        );
                    }
                }
            }
            for path in group.paths {
                validate_path_key(&path)?;
                let normalized = normalize_tag_path(&path);
                if !seen.insert(normalized.clone()) {
                    return Err("A path occurs more than once in the label changes.".into());
                }
                let exact = spelling.exact(&transaction, &normalized)?;
                let mut applied = if mode == Some("remove") {
                    BTreeSet::new()
                } else {
                    ids.clone()
                };
                if mode != Some("replace") {
                    let select = if exact {
                        "SELECT tag_id FROM file_tags WHERE file_path=?1"
                    } else {
                        "SELECT tag_id FROM file_tags WHERE file_path=?1 COLLATE NOCASE"
                    };
                    let mut statement = transaction
                        .prepare_cached(select)
                        .map_err(|e| e.to_string())?;
                    let current = statement
                        .query_map([&normalized], |r| r.get::<_, i64>(0))
                        .map_err(|e| e.to_string())?
                        .collect::<Result<BTreeSet<_>, _>>()
                        .map_err(|e| e.to_string())?;
                    match mode {
                        None if expected != current => {
                            return Err(format!("Labels for {normalized} changed. Reopen the editor to review them. No changes were saved."));
                        }
                        Some("remove") => applied.extend(current.difference(&ids)),
                        Some("add") => applied.extend(&current),
                        _ => {}
                    }
                    if applied == current {
                        continue;
                    }
                }
                let delete = if exact {
                    "DELETE FROM file_tags WHERE file_path = ?1"
                } else {
                    "DELETE FROM file_tags WHERE file_path = ?1 COLLATE NOCASE"
                };
                transaction
                    .prepare_cached(delete)
                    .map_err(|e| e.to_string())?
                    .execute([&normalized])
                    .map_err(|e| e.to_string())?;
                for id in applied {
                    save.execute(params![normalized, id])
                        .map_err(|e| e.to_string())?;
                }
            }
        }
    }
    transaction.commit().map_err(|e| e.to_string())?;
    Ok(())
}

pub fn get_files_with_tag(tag_id: i64) -> Result<Vec<String>, String> {
    validate_tag_id(tag_id)?;
    let connection = open_metadata_db_reader()?;
    let mut statement = connection
        .prepare_cached("SELECT file_path FROM file_tags WHERE tag_id = ?1 ORDER BY file_path")
        .map_err(|error| error.to_string())?;

    let rows = statement
        .query_map(params![tag_id], |row| row.get::<_, String>(0))
        .map_err(|error| error.to_string())?;

    let mut paths = Vec::new();
    for row in rows {
        paths.push(row.map_err(|error| error.to_string())?);
    }
    Ok(paths)
}

/// Every tag of every tagged file. A file can carry several tags; the map
/// used to keep only the last one per path.
pub fn get_all_file_tags() -> Result<HashMap<String, Vec<Tag>>, String> {
    let connection = open_metadata_db_reader()?;
    let mut statement = connection
        .prepare_cached(
            "SELECT ft.file_path, t.id, t.name, t.color
             FROM file_tags ft
             JOIN tags t ON ft.tag_id = t.id
             ORDER BY ft.file_path, t.name",
        )
        .map_err(|error| error.to_string())?;

    let rows = statement
        .query_map([], |row| {
            Ok((
                row.get::<_, String>(0)?,
                Tag {
                    id: row.get(1)?,
                    name: row.get(2)?,
                    color: row.get(3)?,
                },
            ))
        })
        .map_err(|error| error.to_string())?;

    let mut map: HashMap<String, Vec<Tag>> = HashMap::new();
    for row in rows {
        let (path, tag) = row.map_err(|error| error.to_string())?;
        let key = normalize_tag_path(&path);
        let entry = map.entry(key).or_default();
        if !entry.iter().any(|existing| existing.id == tag.id) {
            entry.push(tag);
        }
    }
    Ok(map)
}

#[cfg(windows)]
pub(crate) const SEPARATOR: char = '\\';
#[cfg(not(windows))]
pub(crate) const SEPARATOR: char = '/';

/// What two label paths are compared by: Windows paths without regard to case.
pub(crate) fn path_key(path: &str) -> String {
    #[cfg(windows)]
    {
        path.to_lowercase()
    }
    #[cfg(not(windows))]
    {
        path.to_string()
    }
}

/// `path` itself and then each folder above it, nearest first.
pub(crate) fn self_and_ancestors(path: &str) -> impl Iterator<Item = &str> {
    let mut end = Some(path.len());
    std::iter::from_fn(move || {
        let current = end?;
        end = path[..current].rfind(SEPARATOR).filter(|cut| *cut > 0);
        Some(&path[..current])
    })
}

fn labelled_paths(connection: &rusqlite::Connection) -> Result<Vec<String>, String> {
    let mut statement = connection
        .prepare_cached("SELECT DISTINCT file_path FROM file_tags")
        .map_err(|error| error.to_string())?;
    let rows = statement
        .query_map([], |row| row.get::<_, String>(0))
        .map_err(|error| error.to_string())?;
    rows.collect::<Result<Vec<_>, _>>()
        .map_err(|error| error.to_string())
}

/// The labelled paths that are one of `roots` or lie below one, read by the
/// store's own order of paths and not by reading every labelled path there
/// is. The callers still hold each path against the roots themselves: where
/// case does not count, the store folds only ASCII letters and may leave a
/// path out that they would take, so a root with any other letter is
/// answered from all the paths, as before.
fn labelled_paths_under(
    connection: &rusqlite::Connection,
    roots: &[String],
) -> Result<Vec<String>, String> {
    let fold = cfg!(windows);
    if fold && roots.iter().any(|root| !root.is_ascii()) {
        return labelled_paths(connection);
    }
    let sql = if fold {
        "SELECT DISTINCT file_path FROM file_tags
         WHERE file_path = ?1 COLLATE NOCASE
            OR (file_path >= ?2 COLLATE NOCASE AND file_path < ?3 COLLATE NOCASE)"
    } else {
        "SELECT DISTINCT file_path FROM file_tags
         WHERE file_path = ?1 OR (file_path >= ?2 AND file_path < ?3)"
    };
    let mut statement = connection
        .prepare_cached(sql)
        .map_err(|error| error.to_string())?;
    let mut found = std::collections::BTreeSet::new();
    for root in roots {
        // Everything below `root` begins with it and a separator, and so
        // lies between that and the same with the next character after the
        // separator. A drive's root already ends with one.
        let base = root.trim_end_matches(SEPARATOR);
        let from = format!("{base}{SEPARATOR}");
        let until = format!("{base}{}", (SEPARATOR as u8 + 1) as char);
        let rows = statement
            .query_map(params![root, from, until], |row| row.get::<_, String>(0))
            .map_err(|error| error.to_string())?;
        for row in rows {
            found.insert(row.map_err(|error| error.to_string())?);
        }
    }
    Ok(found.into_iter().collect())
}

#[cfg(windows)]
const DELETE_PATH_SQL: &str = "DELETE FROM file_tags WHERE file_path = ?1 COLLATE NOCASE";
#[cfg(not(windows))]
const DELETE_PATH_SQL: &str = "DELETE FROM file_tags WHERE file_path = ?1";

/// Prefer the spelling returned by the directory listing. A case-insensitive
/// fallback is valid only if the source and the metadata each have a single
/// spelling. Never probe a possibly disconnected drive to make that decision.
pub(crate) enum MetadataAction {
    Move(String),
    Remove,
}

pub(crate) struct MetadataRoutes {
    exact: HashMap<String, MetadataAction>,
    folded: HashMap<String, Option<String>>,
}

impl MetadataRoutes {
    fn new(exact: HashMap<String, MetadataAction>) -> Self {
        let mut folded = HashMap::new();
        for path in exact.keys() {
            folded
                .entry(path_key(path))
                .and_modify(|p| *p = None)
                .or_insert_with(|| Some(path.clone()));
        }
        Self { exact, folded }
    }

    fn observe<'a>(&mut self, paths: impl Iterator<Item = &'a String>) {
        if !cfg!(windows) {
            return;
        }
        let mut first = HashMap::new();
        for path in paths {
            for root in self_and_ancestors(path) {
                let key = path_key(root);
                if let Some(candidate) = self.folded.get_mut(&key) {
                    if *first.entry(key).or_insert(root) != root {
                        *candidate = None;
                    }
                }
            }
        }
    }

    pub(crate) fn resolve(&self, path: &str) -> Option<MetadataAction> {
        self_and_ancestors(path).find_map(|root| {
            let action = self.exact.get(root).or_else(|| {
                let source = self.folded.get(&path_key(root))?.as_ref()?;
                self.exact.get(source)
            })?;
            Some(match action {
                MetadataAction::Remove => MetadataAction::Remove,
                MetadataAction::Move(to) => {
                    MetadataAction::Move(format!("{to}{}", &path[root.len()..]))
                }
            })
        })
    }
}

/// Carry labels and notes in one snapshot. A swap must remove both original
/// assignments before either is published under its new path.
fn update_paths(mut routes: MetadataRoutes, spelling: &Spelling<'_>) -> Result<usize, String> {
    if routes.exact.is_empty() {
        return Ok(0);
    }
    let mut connection = open_metadata_db()?;
    let transaction = connection
        .transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)
        .map_err(|error| error.to_string())?;
    let roots: Vec<_> = routes.folded.keys().cloned().collect();
    let paths = if roots.len() > 128 {
        labelled_paths(&transaction)?
    } else {
        labelled_paths_under(&transaction, &roots)?
    };
    let notes = crate::annotations::affected(&transaction, &roots)?;
    routes.observe(paths.iter().chain(notes.keys()));
    crate::annotations::relocate(&transaction, notes, &routes)?;
    let mut count = 0;
    {
        let mut select = transaction
            .prepare_cached("SELECT tag_id FROM file_tags WHERE file_path = ?1")
            .map_err(|e| e.to_string())?;
        let mut remove = transaction
            .prepare_cached("DELETE FROM file_tags WHERE file_path = ?1")
            .map_err(|e| e.to_string())?;
        let mut carried = HashMap::new();
        let mut destinations = HashSet::new();
        let mut twins = HashSet::new();
        for path in paths {
            let Some(action) = routes.resolve(&path) else {
                continue;
            };
            if let MetadataAction::Move(target) = action {
                let tags = select
                    .query_map([&path], |row| row.get::<_, i64>(0))
                    .map_err(|e| e.to_string())?
                    .collect::<Result<Vec<_>, _>>()
                    .map_err(|e| e.to_string())?;
                let key = path_key(&target);
                if !destinations.insert(key.clone()) {
                    twins.insert(key);
                }
                if carried.insert(target, tags).is_some() {
                    return Err("Two labeled items would use the same name".into());
                }
            }
            remove.execute([&path]).map_err(|e| e.to_string())?;
            count += 1;
        }
        let mut clear_destination = transaction
            .prepare_cached(DELETE_PATH_SQL)
            .map_err(|e| e.to_string())?;
        let mut insert = transaction
            .prepare_cached("INSERT OR IGNORE INTO file_tags (file_path, tag_id) VALUES (?1, ?2)")
            .map_err(|e| e.to_string())?;
        for (path, ids) in carried {
            // A pair that differs only by case must keep both sets of labels.
            let clear =
                if twins.contains(&path_key(&path)) || spelling.exact(&transaction, &path)? {
                    &mut remove
                } else {
                    &mut clear_destination
                };
            clear.execute([&path]).map_err(|e| e.to_string())?;
            for id in ids {
                insert
                    .execute(params![path, id])
                    .map_err(|e| e.to_string())?;
            }
        }
    }
    transaction.commit().map_err(|e| e.to_string())?;
    Ok(count)
}

pub fn move_tags(moves: &[(String, String)]) -> Result<usize, String> {
    move_tags_by(moves, &Spelling::of_this_platform())
}

fn move_tags_by(moves: &[(String, String)], spelling: &Spelling<'_>) -> Result<usize, String> {
    let exact = moves
        .iter()
        .filter(|(from, to)| !from.trim().is_empty() && !to.trim().is_empty())
        .map(|(from, to)| (normalize_tag_path(from), normalize_tag_path(to)))
        .filter(|(from, to)| from != to)
        .map(|(from, to)| (from, MetadataAction::Move(to)))
        .collect();
    update_paths(MetadataRoutes::new(exact), spelling)
}

pub fn remove_tags_under(paths: &[String]) -> Result<usize, String> {
    let exact = paths
        .iter()
        .filter(|path| !path.trim().is_empty())
        .map(|path| (normalize_tag_path(path), MetadataAction::Remove))
        .collect();
    update_paths(MetadataRoutes::new(exact), &Spelling::of_this_platform())
}

pub(crate) fn normalize_tag_path(path: &str) -> String {
    let trimmed = path.trim();
    #[cfg(windows)]
    {
        let mut normalized = trimmed.replace('/', "\\");
        if normalized
            .get(..8)
            .is_some_and(|prefix| prefix.eq_ignore_ascii_case(r"\\?\UNC\"))
        {
            normalized = format!(r"\\{}", &normalized[8..]);
        } else if normalized.starts_with(r"\\?\")
            && matches!(&normalized.as_bytes()[4..], [drive, b':', b'\\', ..] if drive.is_ascii_alphabetic())
        {
            normalized.drain(..4);
        }
        while normalized.len() > 3 && normalized.ends_with('\\') {
            normalized.pop();
        }
        if normalized.len() == 2
            && normalized.as_bytes()[0].is_ascii_alphabetic()
            && normalized.as_bytes()[1] == b':'
        {
            normalized.push('\\');
        }
        normalized
    }
    #[cfg(not(windows))]
    {
        if trimmed.len() > 1 {
            trimmed.trim_end_matches('/').to_string()
        } else {
            trimmed.to_string()
        }
    }
}

fn read_tag(row: &rusqlite::Row<'_>) -> rusqlite::Result<Tag> {
    Ok(Tag {
        id: row.get(0)?,
        name: row.get(1)?,
        color: row.get(2)?,
    })
}

fn collect_rows<F>(rows: rusqlite::MappedRows<'_, F>) -> Result<Vec<Tag>, String>
where
    F: FnMut(&rusqlite::Row<'_>) -> rusqlite::Result<Tag>,
{
    let mut tags = Vec::new();
    for row in rows {
        tags.push(row.map_err(|error| error.to_string())?);
    }
    Ok(tags)
}

fn validate_tag_id(id: i64) -> Result<(), String> {
    if id <= 0 {
        return Err("tag id must be positive".to_string());
    }
    Ok(())
}

fn validate_tag_input(name: &str, color: &str) -> Result<(), String> {
    if name.trim().is_empty() {
        return Err("tag name cannot be empty".to_string());
    }
    if color.trim().is_empty() {
        return Err("tag color cannot be empty".to_string());
    }
    Ok(())
}

fn validate_path_key(path: &str) -> Result<(), String> {
    if path.trim().is_empty() {
        return Err("path cannot be empty".to_string());
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ffi::OsString;
    use std::fs;
    use std::time::{SystemTime, UNIX_EPOCH};

    struct EnvVarGuard {
        previous: Option<OsString>,
    }

    impl EnvVarGuard {
        fn set(path: &std::path::Path) -> Self {
            let previous = std::env::var_os("SIMPLEFILE_METADATA_DB");
            std::env::set_var("SIMPLEFILE_METADATA_DB", path);
            Self { previous }
        }
    }

    impl Drop for EnvVarGuard {
        fn drop(&mut self) {
            if let Some(previous) = &self.previous {
                std::env::set_var("SIMPLEFILE_METADATA_DB", previous);
            } else {
                std::env::remove_var("SIMPLEFILE_METADATA_DB");
            }
        }
    }

    fn temp_db() -> std::path::PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .expect("time")
            .as_nanos();
        std::env::temp_dir().join(format!("simplefile-tags-{nanos}.db"))
    }

    #[test]
    fn tags_round_trip_through_metadata_db() {
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let db = temp_db();
        let _env = EnvVarGuard::set(&db);

        let created = create_tag("Review".to_string(), "#123456".to_string()).expect("create");
        let updated =
            update_tag(created.id, "Reviewed".to_string(), "#654321".to_string()).expect("update");
        assert_eq!(updated.name, "Reviewed");

        let second = create_tag("Urgent".to_string(), "#ff0000".to_string()).expect("second");
        set_tags_for_path("C:\\file.txt".to_string(), vec![created.id, second.id])
            .expect("set tags");
        let tags = get_tags_for_path("C:\\file.txt".to_string()).expect("path tags");
        assert_eq!(tags, vec![updated.clone(), second.clone()]);
        assert_eq!(
            get_files_with_tag(created.id).expect("files"),
            vec!["C:\\file.txt".to_string()]
        );
        // Both tags survive the all-files map; it used to keep only one.
        let all = get_all_file_tags().expect("file tags");
        assert_eq!(
            all.get("C:\\file.txt").cloned(),
            Some(vec![updated, second.clone()])
        );
        delete_tag(second.id).expect("delete second");

        delete_tag(created.id).expect("delete");
        assert!(get_tags_for_path("C:\\file.txt".to_string())
            .expect("after delete")
            .is_empty());

        let _ = fs::remove_file(db);
    }

    /// The connection that writes is held for a whole batch of cached facts,
    /// and a prune of up to 200,000 of them. Reading labels does not wait
    /// for it: the reads have a connection of their own.
    #[test]
    fn bulk_changes_keep_unrelated_labels_and_roll_back_the_entire_selection() {
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let _env = EnvVarGuard::set(&temp_db());
        let a = create_tag("A".into(), "#123456".into()).unwrap().id;
        let b = create_tag("B".into(), "#654321".into()).unwrap().id;
        let paths = vec!["C:/item".to_string(), "C:/other".to_string()];
        tagged(&paths[0], &[a]);
        set_tags_for_paths(paths.clone(), vec![b, b], "add").unwrap();
        assert_eq!(ids_at(&paths[0]), [a, b]);
        assert_eq!(ids_at(&paths[1]), [b]);
        set_tags_for_paths(paths.clone(), vec![b], "remove").unwrap();
        assert_eq!(ids_at(&paths[0]), [a]);
        assert!(ids_at(&paths[1]).is_empty());
        let bad = vec![paths[0].clone(), " ".into()];
        assert!(set_tags_for_paths(bad, vec![b], "replace").is_err());
        assert!(set_tags_for_paths(paths.clone(), vec![b, i64::MAX], "replace").is_err());
        assert!(set_tags_for_paths(paths.clone(), vec![b], "unknown").is_err());
        assert_eq!(ids_at(&paths[0]), [a]);
        assert!(ids_at(&paths[1]).is_empty());
        set_tags_for_paths(paths.clone(), vec![a, b], "replace").unwrap();
        assert_eq!(ids_at(&paths[1]), [a, b]);
        set_tags_for_paths(paths.clone(), vec![], "replace").unwrap();
        assert!(ids_at(&paths[0]).is_empty() && ids_at(&paths[1]).is_empty());
    }

    #[test]
    fn checked_labels_can_restore_different_sets_and_reject_stale_undo() {
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let _env = EnvVarGuard::set(&temp_db());
        let a = create_tag("Red".into(), "#ff0000".into()).unwrap().id;
        let b = create_tag("Blue".into(), "#0000ff".into()).unwrap().id;
        let c = create_tag("Green".into(), "#00ff00".into()).unwrap().id;
        let change = |name: &str, before: &[i64], after: &[i64]| LabelChange {
            paths: vec![name.to_string()],
            before: before.to_vec(),
            after: after.to_vec(),
        };
        tagged("one", &[a]);
        tagged("two", &[b]);
        let edit = || vec![change("one", &[a], &[a, c]), change("two", &[b], &[b, c])];
        let undo = || vec![change("one", &[a, c], &[a]), change("two", &[b, c], &[b])];
        apply_label_changes(edit()).unwrap();
        apply_label_changes(undo()).unwrap();
        assert_eq!(ids_at("one"), [a]);
        assert_eq!(ids_at("two"), [b]);
        apply_label_changes(edit()).unwrap();
        tagged("two", &[a]);
        assert!(apply_label_changes(undo()).is_err());
        assert_eq!(ids_at("one"), [a, c]);
        assert_eq!(ids_at("two"), [a]);
        assert!(
            apply_label_changes(vec![change("one", &[a, c], &[]), change("one", &[], &[a])])
                .is_err()
        );
        assert_eq!(ids_at("one"), [a, c]);
        delete_tag(c).unwrap();
        assert!(apply_label_changes(edit()).is_err());
        assert_eq!(ids_at("one"), [a]);
    }

    fn mark(path: &str, rating: u8, note: &str) -> crate::annotations::AnnotationChange {
        crate::annotations::AnnotationChange {
            paths: vec![path.to_string()],
            before_rating: 0,
            before_note: String::new(),
            rating,
            note: note.to_string(),
        }
    }

    #[test]
    fn renaming_and_removing_one_case_twin_preserves_the_other() {
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let _env = EnvVarGuard::set(&temp_db());
        let first = create_tag("One".into(), "#123456".into()).unwrap().id;
        let second = create_tag("Two".into(), "#654321".into()).unwrap().id;
        let twins = Spelling {
            fold: true,
            another_file: &|_, _| true,
        };
        set_tags_for_path_by("C:/work/Report".into(), vec![first], &twins).unwrap();
        set_tags_for_path_by("C:/work/report".into(), vec![second], &twins).unwrap();
        crate::annotations::apply(vec![
            mark("C:/work/Report", 3, "One"),
            mark("C:/work/report", 5, "Two"),
        ])
        .unwrap();
        move_tags(&[pair("C:/work/Report", "D:/out/Paper")]).unwrap();
        let check = |path: &str, id, note: &str| {
            let key = normalize_tag_path(path);
            let files = get_all_file_tags().unwrap();
            assert_eq!(files[&key][0].id, id);
            let rows = crate::annotations::page(0, -1).unwrap().items;
            assert_eq!(
                rows.into_iter().find(|item| item.path == key).unwrap().note,
                note
            );
        };
        check("D:/out/Paper", first, "One");
        check("C:/work/report", second, "Two");
        move_tags_by(&[pair("C:/work/report", "D:/out/paper")], &twins).unwrap();
        check("D:/out/Paper", first, "One");
        check("D:/out/paper", second, "Two");
        move_tags(&[pair("D:/out", "E:/publish")]).unwrap();
        check("E:/publish/Paper", first, "One");
        check("E:/publish/paper", second, "Two");
        remove_tags_under(&["E:/publish/paper".to_owned()]).unwrap();
        check("E:/publish/Paper", first, "One");
        assert_eq!(crate::annotations::page(0, -1).unwrap().items.len(), 1);
    }

    #[cfg(windows)]
    #[test]
    fn extended_drive_and_unc_spellings_share_normal_paths() {
        assert_eq!(normalize_tag_path(r"\\?\C:\Reports\one"), r"C:\Reports\one");
        assert_eq!(
            normalize_tag_path(r"\\?\unc\Host\Share\file"),
            r"\\Host\Share\file"
        );
        assert_eq!(
            normalize_tag_path(r"\\?\Volume{uuid}\path"),
            r"\\?\Volume{uuid}\path"
        );
    }

    #[test]
    fn annotations_follow_renames_swaps_and_nested_moves_even_without_labels() {
        use crate::annotations::{apply, page};
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let _env = EnvVarGuard::set(&temp_db());
        assert!(page(0, -1).unwrap().items.is_empty());
        let first = apply(vec![
            mark("C:/a", 1, "first"),
            mark("C:/b", 2, "second"),
            mark("C:/input/é/a.jpg", 5, "selected\n✓"),
            mark("C:/input/c.jpg", 3, ""),
            mark("C:/input-old/c.jpg", 0, "leave this"),
        ])
        .unwrap();
        assert!(page(0, first).unwrap().unchanged);
        move_tags(&[
            pair("C:/a", "C:/b"),
            pair("C:/b", "C:/a"),
            pair("C:/input", "D:/archive"),
            pair("C:/input/é", "D:/final"),
        ])
        .unwrap();
        let second = page(0, first).unwrap();
        assert!(!second.unchanged && second.revision > first);
        assert_eq!(second.items.len(), 5);
        let at = |path: &str| {
            second
                .items
                .iter()
                .find(|x| x.path == normalize_tag_path(path))
                .unwrap()
        };
        assert_eq!(at("C:/a").note, "second");
        assert_eq!(at("C:/b").note, "first");
        assert_eq!(at("D:/final/a.jpg").note, "selected\n✓");
        assert_eq!(at("D:/archive/c.jpg").rating, 3);
        assert_eq!(at("C:/input-old/c.jpg").note, "leave this");
        remove_tags_under(&["D:/archive".into(), "C:/b".into()]).unwrap();
        let after = page(0, second.revision).unwrap();
        assert_eq!(after.items.len(), 3);
        assert!(after
            .items
            .iter()
            .any(|x| x.path == normalize_tag_path("D:/final/a.jpg")));
    }

    #[test]
    fn annotations_check_prior_values_and_reject_invalid_or_conflicting_batches_atomically() {
        use crate::annotations::{apply, page};
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let _env = EnvVarGuard::set(&temp_db());
        let first = apply(vec![mark("X:/offline", 3, "other window")]).unwrap();
        for invalid in [
            mark("X:/offline", 5, "stale edit"),
            mark("X:/unrelated", 6, ""),
            mark("X:/unrelated", 2, &"ü".repeat(2049)),
            mark("X:/unrelated", 2, "zero\0byte"),
            mark("X:/first", 4, "duplicate"),
            mark("", 1, "missing"),
        ] {
            assert!(apply(vec![mark("X:/first", 4, "ok"), invalid]).is_err());
            assert!(page(0, first).unwrap().unchanged);
            assert_eq!(page(0, -1).unwrap().items.len(), 1);
        }
        let mut clear = mark("X:/offline", 0, "");
        clear.before_rating = 3;
        clear.before_note = "other window".into();
        apply(vec![clear]).unwrap();
        assert!(page(0, first).unwrap().items.is_empty());
        assert!(page(-1, -1).is_err());
    }

    #[test]
    fn annotations_page_without_gaps_and_discard_mixed_revisions() {
        use crate::annotations::{apply, page};
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let _env = EnvVarGuard::set(&temp_db());
        let mut batch = mark("temp", 4, "batch");
        batch.paths = (0..2100).map(|i| format!("X:/root/{i}.txt")).collect();
        let revision = apply(vec![batch]).unwrap();
        let mut cursor = 0;
        let mut seen = std::collections::HashSet::new();
        let mut pages = 0;
        loop {
            let result = page(cursor, if cursor == 0 { -1 } else { revision }).unwrap();
            assert_eq!(result.revision, revision);
            for row in result.items {
                assert!(seen.insert(row.path));
            }
            pages += 1;
            if result.next == 0 {
                break;
            }
            assert!(result.next > cursor);
            cursor = result.next;
        }
        assert_eq!(seen.len(), 2100);
        assert_eq!(pages, 3);
        let moves: Vec<_> = (0..350)
            .map(|i| (format!("X:/root/{i}.txt"), format!("X:/done/{i}.txt")))
            .collect();
        move_tags(&moves).unwrap();
        let stale = page(cursor, revision).unwrap();
        assert_ne!(stale.revision, revision);
        assert!(stale.items.is_empty());
        remove_tags_under(&["X:/root".into()]).unwrap();
        let left = page(0, -1).unwrap();
        assert_eq!(left.items.len(), 350);
        assert!(left
            .items
            .iter()
            .all(|it| it.path.starts_with(&normalize_tag_path("X:/done"))));
    }

    #[test]
    fn labels_are_read_while_the_writer_is_held() {
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let db = temp_db();
        let _env = EnvVarGuard::set(&db);
        let review = create_tag("Review".to_string(), "#123456".to_string()).expect("create");
        set_tags_for_path("C:\\file.txt".to_string(), vec![review.id]).expect("set tags");

        let writer = open_metadata_db().expect("writer");
        let (answered, answers) = std::sync::mpsc::channel();
        let reads = std::thread::spawn(move || {
            let all = get_all_tags().map(|tags| tags.len());
            let at_path = get_tags_for_path("C:\\file.txt".to_string()).map(|tags| tags.len());
            let files = get_files_with_tag(review.id).map(|files| files.len());
            let every = get_all_file_tags().map(|map| map.len());
            let _ = answered.send((all, at_path, files, every));
        });
        let read = answers.recv_timeout(std::time::Duration::from_secs(3));
        drop(writer);
        let _ = reads.join();
        let _ = fs::remove_file(&db);

        let (all, at_path, files, every) = read.expect("the reads waited for the writer");
        assert!(all.expect("all tags") >= 1);
        assert_eq!(at_path.expect("tags for path"), 1);
        assert_eq!(files.expect("files with tag"), 1);
        assert_eq!(every.expect("all file tags"), 1);
    }

    /// A label path for the tests: written with `/`, which the store turns
    /// into the platform's separator where the two differ.
    fn tagged(path: &str, ids: &[i64]) {
        set_tags_for_path(path.to_string(), ids.to_vec()).expect("set tags");
    }

    fn ids_at(path: &str) -> Vec<i64> {
        let mut ids: Vec<i64> = get_tags_for_path(path.to_string())
            .expect("tags for path")
            .into_iter()
            .map(|tag| tag.id)
            .collect();
        ids.sort_unstable();
        ids
    }

    fn pair(from: &str, to: &str) -> (String, String) {
        (from.to_string(), to.to_string())
    }

    #[test]
    fn labels_follow_a_renamed_file_and_everything_below_a_moved_folder() {
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let db = temp_db();
        let _env = EnvVarGuard::set(&db);
        let red = create_tag("Red".into(), "#ff0000".into()).unwrap().id;
        let blue = create_tag("Blue".into(), "#0000ff".into()).unwrap().id;
        tagged("C:/work/report.txt", &[red, blue]);
        tagged("C:/work/photos", &[blue]);
        tagged("C:/work/photos/2025/a.jpg", &[red]);
        tagged("C:/work/photos-old/b.jpg", &[red]);
        tagged("C:/other/keep.txt", &[blue]);

        let moved = move_tags(&[
            pair("C:/work/report.txt", "C:/work/final.txt"),
            pair("C:/work/photos/", "D:/archive/pictures"),
        ])
        .expect("move tags");

        assert_eq!(moved, 3);
        assert_eq!(ids_at("C:/work/final.txt"), vec![red, blue]);
        assert!(ids_at("C:/work/report.txt").is_empty());
        assert_eq!(ids_at("D:/archive/pictures"), vec![blue]);
        assert_eq!(ids_at("D:/archive/pictures/2025/a.jpg"), vec![red]);
        assert!(ids_at("C:/work/photos/2025/a.jpg").is_empty());
        // A folder whose name only starts the same is another folder.
        assert_eq!(ids_at("C:/work/photos-old/b.jpg"), vec![red]);
        assert_eq!(ids_at("C:/other/keep.txt"), vec![blue]);
        let _ = fs::remove_file(db);
    }

    #[test]
    fn carried_labels_replace_the_labels_at_the_new_path_and_a_swap_swaps_them() {
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let db = temp_db();
        let _env = EnvVarGuard::set(&db);
        let red = create_tag("Red".into(), "#ff0000".into()).unwrap().id;
        let blue = create_tag("Blue".into(), "#0000ff".into()).unwrap().id;
        tagged("C:/a.txt", &[red]);
        tagged("C:/b.txt", &[blue]);
        tagged("C:/c.txt", &[red, blue]);

        // A file moved over a labelled one brings its own labels.
        assert_eq!(move_tags(&[pair("C:/a.txt", "C:/c.txt")]).unwrap(), 1);
        assert_eq!(ids_at("C:/c.txt"), vec![red]);

        // A file without labels leaves the labels at its new path alone.
        assert_eq!(move_tags(&[pair("C:/plain.txt", "C:/b.txt")]).unwrap(), 0);
        assert_eq!(ids_at("C:/b.txt"), vec![blue]);

        // Two files that take each other's names in one batch.
        let swapped = move_tags(&[pair("C:/b.txt", "C:/c.txt"), pair("C:/c.txt", "C:/b.txt")]);
        assert_eq!(swapped.unwrap(), 2);
        assert_eq!(ids_at("C:/c.txt"), vec![blue]);
        assert_eq!(ids_at("C:/b.txt"), vec![red]);

        // Nothing to do is not an error.
        assert_eq!(move_tags(&[]).unwrap(), 0);
        assert_eq!(
            move_tags(&[pair("C:/b.txt", "C:/b.txt"), pair("", "C:/x")]).unwrap(),
            0
        );
        assert_eq!(ids_at("C:/b.txt"), vec![red]);
        let _ = fs::remove_file(db);
    }

    #[test]
    fn labels_of_deleted_files_and_folders_are_removed() {
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let db = temp_db();
        let _env = EnvVarGuard::set(&db);
        let red = create_tag("Red".into(), "#ff0000".into()).unwrap().id;
        tagged("C:/work/gone.txt", &[red]);
        tagged("C:/work/folder", &[red]);
        tagged("C:/work/folder/deep/x.txt", &[red]);
        tagged("C:/work/folder2/y.txt", &[red]);

        let removed = remove_tags_under(&["C:/work/gone.txt".into(), "C:/work/folder".into()]);

        assert_eq!(removed.unwrap(), 3);
        assert!(ids_at("C:/work/gone.txt").is_empty());
        assert!(ids_at("C:/work/folder/deep/x.txt").is_empty());
        assert_eq!(ids_at("C:/work/folder2/y.txt"), vec![red]);
        assert_eq!(remove_tags_under(&[]).unwrap(), 0);
        assert_eq!(remove_tags_under(&["C:/nothing/here".into()]).unwrap(), 0);
        let _ = fs::remove_file(db);
    }

    /// A folder can be case-sensitive on Windows too, and then `Report` and
    /// `report` are two files. Labelling one used to delete the other's
    /// labels, and each showed the other's.
    #[test]
    fn two_files_whose_names_differ_only_by_case_keep_their_own_labels() {
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let db = temp_db();
        let _env = EnvVarGuard::set(&db);
        let red = create_tag("Red".into(), "#ff0000".into()).unwrap().id;
        let blue = create_tag("Blue".into(), "#0000ff".into()).unwrap().id;
        let two_files = Spelling {
            fold: true,
            another_file: &|_, _| true,
        };
        let ids = |path: &str| -> Vec<i64> {
            tags_for_path_by(path.to_string(), &two_files)
                .unwrap()
                .into_iter()
                .map(|tag| tag.id)
                .collect()
        };

        set_tags_for_path_by("C:/work/Report".into(), vec![red], &two_files).unwrap();
        set_tags_for_path_by("C:/work/report".into(), vec![blue], &two_files).unwrap();

        assert_eq!(ids("C:/work/Report"), vec![red]);
        assert_eq!(ids("C:/work/report"), vec![blue]);

        set_tags_for_path_by("C:/work/report".into(), vec![], &two_files).unwrap();
        assert_eq!(ids("C:/work/Report"), vec![red]);
        assert!(ids("C:/work/report").is_empty());
        let _ = fs::remove_file(db);
    }

    /// The usual Windows folder: one file, however its name is written. It
    /// has one set of labels, as before.
    #[test]
    fn one_file_written_in_two_spellings_has_one_set_of_labels() {
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let db = temp_db();
        let _env = EnvVarGuard::set(&db);
        let red = create_tag("Red".into(), "#ff0000".into()).unwrap().id;
        let blue = create_tag("Blue".into(), "#0000ff".into()).unwrap().id;
        let one_file = Spelling {
            fold: true,
            another_file: &|_, _| false,
        };
        let ids = |path: &str| -> Vec<i64> {
            tags_for_path_by(path.to_string(), &one_file)
                .unwrap()
                .into_iter()
                .map(|tag| tag.id)
                .collect()
        };

        set_tags_for_path_by("C:/work/Report".into(), vec![red], &one_file).unwrap();
        assert_eq!(ids("c:/WORK/report"), vec![red]);
        set_tags_for_path_by("c:/WORK/report".into(), vec![blue], &one_file).unwrap();

        assert_eq!(ids("C:/work/Report"), vec![blue]);
        assert_eq!(get_all_file_tags().unwrap().len(), 1);
        let _ = fs::remove_file(db);
    }

    /// After a move or a delete only the labels at and below the paths that
    /// changed are read from the store, not every labelled path there is.
    /// What is found is what the full read found: a neighbour whose name
    /// only begins like the path is not below it, and a name outside ASCII
    /// is matched as before.
    #[test]
    fn only_the_labels_at_and_below_a_path_are_read() {
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let db = temp_db();
        let _env = EnvVarGuard::set(&db);
        let red = create_tag("Red".into(), "#ff0000".into()).unwrap().id;
        for path in [
            "C:/work/album",
            "C:/work/album/a.jpg",
            "C:/work/album/deep/b.jpg",
            "C:/work/album2/c.jpg",
            "C:/work/albums.txt",
            "C:/work/other/d.jpg",
            "C:/work/été/e.jpg",
        ] {
            tagged(path, &[red]);
        }
        let connection = open_metadata_db().unwrap();
        let below = |root: &str| -> Vec<String> {
            let mut found = labelled_paths_under(&connection, &[normalize_tag_path(root)]).unwrap();
            found.sort();
            found
        };
        let shown = |paths: &[&str]| -> Vec<String> {
            let mut paths: Vec<String> =
                paths.iter().map(|path| normalize_tag_path(path)).collect();
            paths.sort();
            paths
        };

        assert_eq!(
            below("C:/work/album"),
            shown(&[
                "C:/work/album",
                "C:/work/album/a.jpg",
                "C:/work/album/deep/b.jpg"
            ])
        );
        // Where case does not count, a path with a letter outside ASCII is
        // answered from every labelled path, and the callers pick theirs.
        if cfg!(windows) {
            assert!(below("C:/work/été").contains(&normalize_tag_path("C:/work/été/e.jpg")));
            assert_eq!(below("C:/work/été").len(), 7);
        } else {
            assert_eq!(below("C:/work/été"), shown(&["C:/work/été/e.jpg"]));
        }
        assert!(below("C:/work/alb").is_empty());
        assert_eq!(below("C:/work").len(), 7);
        drop(connection);
        let _ = fs::remove_file(db);
    }

    #[cfg(windows)]
    #[test]
    fn a_rename_that_changes_only_the_case_keeps_the_labels() {
        let _lock = crate::test_support::env_lock().lock().expect("env lock");
        let db = temp_db();
        let _env = EnvVarGuard::set(&db);
        let red = create_tag("Red".into(), "#ff0000".into()).unwrap().id;
        tagged("C:/Work/Report.txt", &[red]);

        assert_eq!(
            move_tags(&[pair("c:/work/report.TXT", "C:/Work/REPORT.txt")]).unwrap(),
            1
        );

        assert_eq!(ids_at("C:/Work/REPORT.txt"), vec![red]);
        assert_eq!(
            get_files_with_tag(red).unwrap(),
            vec!["C:\\Work\\REPORT.txt".to_string()]
        );
        let _ = fs::remove_file(db);
    }
}
