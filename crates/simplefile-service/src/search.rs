mod content;
mod lines;
#[cfg(test)]
mod rule_tests;
mod rules;

use chrono::{DateTime, Local, NaiveDateTime, TimeZone};
use glob::Pattern;
use simplefile_core::models::{SearchOptions, SearchResult};
use simplefile_core::utils::{
    hidden_system_from_metadata, name_looks_hidden, validate_existing_path_no_resolve,
};
use std::collections::VecDeque;
use std::fs;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

fn parse_search_datetime(value: &str) -> Option<DateTime<Local>> {
    DateTime::parse_from_rfc3339(value)
        .ok()
        .map(|dt| dt.with_timezone(&Local))
        .or_else(|| {
            NaiveDateTime::parse_from_str(value, "%Y-%m-%dT%H:%M:%S")
                .ok()
                .and_then(|naive| Local.from_local_datetime(&naive).single())
        })
}

fn is_cancelled(flag: &Arc<AtomicBool>) -> bool {
    flag.load(Ordering::Relaxed)
}

fn name_matches(
    name: &str,
    query: &str,
    case_sensitive: bool,
    glob_pattern: &Option<Pattern>,
) -> bool {
    if query.is_empty() {
        return true;
    }

    if glob_pattern.is_none() {
        if case_sensitive {
            return name.contains(query);
        }
        // One search without regard to case for names and for contents:
        // the core's, which takes ASCII many bytes at a time.
        if name.is_ascii() && query.is_ascii() {
            return simplefile_core::native_accel::contains_case_insensitive(name, query);
        }
    }

    let name_to_match = if case_sensitive {
        name.to_string()
    } else {
        simplefile_core::native_accel::case_fold_for_sort(name)
    };

    if let Some(pattern) = glob_pattern {
        pattern.matches(&name_to_match)
    } else {
        name_to_match.contains(query)
    }
}

fn format_search_modified(modified_time: Option<std::time::SystemTime>) -> String {
    modified_time
        .map(|time| {
            DateTime::<Local>::from(time)
                .format("%Y-%m-%d %H:%M")
                .to_string()
        })
        .unwrap_or_else(|| "-".to_string())
}

struct FilterCandidate<'a> {
    is_dir: bool,
    is_file: bool,
    size: u64,
    extension: &'a str,
    after_dt: &'a Option<DateTime<Local>>,
    before_dt: &'a Option<DateTime<Local>>,
    modified_time: Option<std::time::SystemTime>,
}

fn extension_matches_any(ext: &str, types: &[String]) -> bool {
    if ext.is_ascii() && types.iter().all(|item| item.is_ascii()) {
        return types.iter().any(|item| item.eq_ignore_ascii_case(ext));
    }
    let ext_lower = ext.to_lowercase();
    types.iter().any(|item| item.to_lowercase() == ext_lower)
}

fn passes_filters(candidate: &FilterCandidate<'_>, options: &SearchOptions) -> bool {
    if let Some(types) = options
        .file_types
        .as_ref()
        .filter(|types| !types.is_empty())
    {
        // A type filter asks for files of those kinds; a directory whose name
        // happens to match the query is not one of them.
        if !candidate.is_file || !extension_matches_any(candidate.extension, types) {
            return false;
        }
    }

    if let Some(min) = options.min_size {
        if !candidate.is_dir && candidate.size < min {
            return false;
        }
    }

    if let Some(max) = options.max_size {
        if !candidate.is_dir && candidate.size > max {
            return false;
        }
    }

    // A date bound can only be satisfied by an entry whose time is known.
    if let Some(ref after) = candidate.after_dt {
        let after_sys = std::time::SystemTime::from(*after);
        match candidate.modified_time {
            Some(mod_time) if mod_time >= after_sys => {}
            _ => return false,
        }
    }

    if let Some(ref before) = candidate.before_dt {
        let before_sys = std::time::SystemTime::from(*before);
        match candidate.modified_time {
            Some(mod_time) if mod_time <= before_sys => {}
            _ => return false,
        }
    }

    true
}

pub(crate) fn validate_search(options: &SearchOptions) -> Result<(), String> {
    rules::Plan::new(options).map(|_| ())
}

#[derive(Default, Debug)]
pub struct SearchCoverage {
    pub unreadable: usize,
    pub depth_excluded: usize,
    pub content_skipped: usize,
    pub limited: bool,
}

pub fn search_files_blocking(
    options: SearchOptions,
    cancel: Arc<AtomicBool>,
    emit_batch: &dyn Fn(Vec<SearchResult>),
) -> Result<(Vec<SearchResult>, SearchCoverage), String> {
    let mut results = Vec::new();
    let coverage = scan_files(options, cancel, |batch| {
        results.extend_from_slice(&batch);
        emit_batch(batch);
    })?;
    results.sort_by_cached_key(|entry| {
        simplefile_core::native_accel::dirs_first_name_key(entry.is_dir, &entry.name)
    });
    Ok((results, coverage))
}

/// The client already holds the streamed rows. Retain only the sort keys
/// and original positions, and send a permutation instead of every path again.
pub(crate) fn search_files_order(
    options: SearchOptions,
    cancel: Arc<AtomicBool>,
    emit_batch: &dyn Fn(Vec<SearchResult>),
) -> Result<(Vec<usize>, SearchCoverage), String> {
    let mut keys = Vec::new();
    let coverage = scan_files(options, cancel, |batch| {
        for entry in &batch {
            let key = simplefile_core::native_accel::dirs_first_name_key(entry.is_dir, &entry.name);
            keys.push((key, keys.len()));
        }
        emit_batch(batch);
    })?;
    // The position breaks ties in arrival order, like the stable full-row sort.
    keys.sort_unstable();
    Ok((keys.into_iter().map(|(_, i)| i).collect(), coverage))
}

fn scan_files(
    options: SearchOptions,
    cancel: Arc<AtomicBool>,
    mut emit_batch: impl FnMut(Vec<SearchResult>),
) -> Result<SearchCoverage, String> {
    let mut coverage = SearchCoverage::default();
    let plan = rules::Plan::new(&options)?;
    let advanced = options.rules.is_some();
    let search_path = validate_existing_path_no_resolve(&options.search_path)?;
    if !search_path.is_dir() {
        return Err(format!(
            "Search path is not a directory: {}",
            options.search_path
        ));
    }

    let query = if options.case_sensitive {
        options.query.clone()
    } else {
        simplefile_core::native_accel::case_fold_for_sort(&options.query)
    };
    let glob_pattern = if !advanced && options.query.contains(['*', '?']) {
        Pattern::new(&query).ok()
    } else {
        None
    };

    let max_results = options.max_results.unwrap_or(1000);
    let max_depth = options.max_depth.unwrap_or(10);
    let after_dt = options
        .date_after
        .as_deref()
        .and_then(parse_search_datetime);
    let before_dt = options
        .date_before
        .as_deref()
        .and_then(parse_search_datetime);

    let mut count = 0;
    let mut batch: Vec<SearchResult> = Vec::with_capacity(64);
    let batch_size = 64;
    let batch_interval = Duration::from_millis(80);
    let mut last_batch_emit = Instant::now();
    let mut queue: VecDeque<(PathBuf, usize)> = VecDeque::new();
    queue.push_back((search_path.clone(), 0));

    while let Some((dir, depth)) = queue.pop_front() {
        if count >= max_results || is_cancelled(&cancel) {
            break;
        }

        if depth > max_depth {
            continue;
        }

        let read = match fs::read_dir(&dir) {
            Ok(read) => read,
            Err(error) if depth == 0 => {
                return Err(format!("Could not search {}: {error}", dir.display()))
            }
            Err(_) => {
                coverage.unreadable += 1;
                continue;
            }
        };

        for entry in read {
            let Ok(entry) = entry else {
                coverage.unreadable += 1;
                continue;
            };
            if count >= max_results || is_cancelled(&cancel) {
                break;
            }

            let path = entry.path();
            let name = entry.file_name().to_string_lossy().to_string();
            let metadata = entry
                .metadata()
                .or_else(|_| fs::symlink_metadata(&path))
                .ok();

            if !options.include_hidden {
                let skip = match &metadata {
                    Some(meta) => {
                        let (hidden, system) = hidden_system_from_metadata(&name, meta);
                        hidden || system
                    }
                    None => name_looks_hidden(&name),
                };
                if skip {
                    continue;
                }
            }

            let Some(metadata) = metadata else {
                coverage.unreadable += 1;
                continue;
            };
            let file_type = metadata.file_type();
            let link = file_type.is_symlink();
            let is_dir = file_type.is_dir() || simplefile_core::utils::link_is_dir(&file_type);
            let is_file = file_type.is_file();
            let size = if is_dir { 0 } else { metadata.len() };
            let modified_time = metadata.modified().ok();

            if advanced && plan.skip(&name, &path, &search_path, is_dir) {
                continue;
            }
            // A directory link belongs in folder results but is never a second search root.
            if is_dir && !link {
                if depth < max_depth {
                    queue.push_back((path.clone(), depth + 1));
                } else {
                    coverage.depth_excluded += 1;
                }
            }

            let raw_extension = if is_dir {
                std::borrow::Cow::Borrowed("")
            } else {
                path.extension()
                    .map(|ext| ext.to_string_lossy())
                    .unwrap_or(std::borrow::Cow::Borrowed(""))
            };

            let candidate = FilterCandidate {
                is_dir,
                is_file,
                size,
                extension: raw_extension.as_ref(),
                after_dt: &after_dt,
                before_dt: &before_dt,
                modified_time,
            };
            if !passes_filters(&candidate, &options) {
                continue;
            }

            let hit = if advanced {
                if !plan.accepts(&name, is_dir) {
                    continue;
                }
                if plan.content.is_some() {
                    if !is_file || link {
                        continue;
                    }
                    let Some(hit) =
                        content::read_hit(&path, &metadata, &plan, &mut coverage, &cancel)
                    else {
                        continue;
                    };
                    Some(hit)
                } else {
                    None
                }
            } else if name_matches(&name, &query, options.case_sensitive, &glob_pattern) {
                None
            } else if options.content_search && is_file && !link {
                let Some(hit) = content::read_hit(&path, &metadata, &plan, &mut coverage, &cancel)
                else {
                    continue;
                };
                Some(hit)
            } else {
                continue;
            };

            let modified = format_search_modified(modified_time);
            let extension = if is_dir || raw_extension.is_empty() {
                String::new()
            } else {
                raw_extension.to_lowercase()
            };

            let result = SearchResult {
                name,
                path: path.to_string_lossy().to_string(),
                is_dir,
                size,
                modified,
                extension,
                match_type: if link {
                    "name-link".to_string()
                } else if hit.is_none() {
                    "name".to_string()
                } else {
                    "content".to_string()
                },
                hit,
            };
            batch.push(result);
            count += 1;

            if batch.len() >= batch_size || last_batch_emit.elapsed() >= batch_interval {
                emit_batch(std::mem::replace(
                    &mut batch,
                    Vec::with_capacity(batch_size),
                ));
                last_batch_emit = Instant::now();
            }
        }
    }

    if !batch.is_empty() {
        emit_batch(batch);
    }

    coverage.limited = count >= max_results;
    Ok(coverage)
}

#[cfg(test)]
mod tests {
    use super::{name_matches, search_files_blocking};
    use simplefile_core::models::SearchOptions;
    use std::fs;
    use std::path::PathBuf;
    use std::sync::atomic::AtomicBool;
    use std::sync::{Arc, Mutex};
    use std::time::{SystemTime, UNIX_EPOCH};

    fn unique_temp_dir(label: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|duration| duration.as_nanos())
            .unwrap_or(0);
        let dir = std::env::temp_dir().join(format!("simplefile-service-search-{label}-{nanos}"));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).expect("create temp dir");
        dir
    }

    #[test]
    fn name_matches_substring_case_insensitive() {
        assert!(name_matches("2000 Mules (2022)", "2000", false, &None));
        assert!(name_matches("2000 Mules (2022)", "mules", false, &None));
        assert!(!name_matches("2000 Mules (2022)", "1999", false, &None));
        assert!(!name_matches("2000 Mules (2022)", "MULES", true, &None));
        assert!(name_matches("2000 Mules (2022)", "Mules", true, &None));
    }

    #[test]
    fn streaming_order_restores_the_same_directory_first_sort_across_batches() {
        let root = unique_temp_dir("order");
        fs::create_dir(root.join("z-photos")).unwrap();
        for i in 0..347 {
            let folder = if i % 2 == 0 {
                root.clone()
            } else {
                root.join("z-photos")
            };
            fs::write(folder.join(format!("photo-{i:03}.jpg")), b"data").unwrap();
        }
        let options: SearchOptions = serde_json::from_value(serde_json::json!({
            "query": "photo", "search_path": root, "case_sensitive": false,
            "include_hidden": false, "search_id": "order-test",
        }))
        .unwrap();
        let cancel = Arc::new(AtomicBool::new(false));
        let (rows, _) = search_files_blocking(options.clone(), cancel.clone(), &|_| {}).unwrap();
        let streamed = Mutex::new(Vec::new());
        let (order, coverage) = super::search_files_order(options, cancel, &|batch| {
            streamed.lock().unwrap().extend(batch);
        })
        .unwrap();
        let streamed = streamed.into_inner().unwrap();
        assert!(!coverage.limited);
        assert_eq!(order.len(), 348);
        assert!(streamed[order[0]].is_dir);
        assert!(order
            .iter()
            .map(|&i| &streamed[i].path)
            .eq(rows.iter().map(|row| &row.path)));
        assert!(
            serde_json::to_vec(&order).unwrap().len() * 15
                < serde_json::to_vec(&rows).unwrap().len()
        );
        fs::remove_dir_all(root).unwrap();
    }

    #[cfg(windows)]
    #[test]
    fn flat_view_reports_junctions_as_folders_without_following_them() {
        let root = unique_temp_dir("junction");
        let other = unique_temp_dir("outside");
        fs::write(other.join("private.txt"), b"outside").unwrap();
        let link = root.join("Other");
        simplefile_core::links::make_junction(&link, &other).unwrap();
        let options = serde_json::from_value(serde_json::json!({
            "query": "*", "search_path": root, "case_sensitive": false,
            "include_hidden": true, "max_depth": 1024, "max_results": 250000
        }))
        .unwrap();
        let (rows, _) =
            search_files_blocking(options, Arc::new(AtomicBool::new(false)), &|_| {}).unwrap();
        assert_eq!(rows.len(), 1);
        assert!(rows[0].is_dir);
        assert_eq!(rows[0].match_type, "name-link");
        assert_eq!(rows[0].name, "Other");
        fs::remove_dir(&link).unwrap();
        fs::remove_dir_all(&root).unwrap();
        fs::remove_dir_all(&other).unwrap();
    }

    #[test]
    fn search_streams_batches_and_respects_cancel() {
        let root = unique_temp_dir("cancel");
        fs::write(root.join("alpha.txt"), b"alpha").unwrap();
        fs::write(root.join("beta.txt"), b"beta").unwrap();

        let cancel = Arc::new(AtomicBool::new(false));
        let batches = Arc::new(Mutex::new(Vec::new()));
        let batch_target = batches.clone();
        let (results, coverage) = search_files_blocking(
            SearchOptions {
                query: ".txt".to_string(),
                search_path: root.to_string_lossy().to_string(),
                case_sensitive: false,
                include_hidden: false,
                file_types: None,
                max_results: Some(10),
                max_depth: Some(1),
                search_id: Some("search-test".to_string()),
                content_search: false,
                rules: None,
                min_size: None,
                max_size: None,
                date_after: None,
                date_before: None,
            },
            cancel,
            &|batch| {
                batch_target.lock().unwrap().push(batch);
            },
        )
        .expect("search should succeed");

        assert_eq!(results.len(), 2);
        assert!(!coverage.limited);
        assert_eq!(coverage.unreadable, 0);
        assert!(!batches.lock().unwrap().is_empty());

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn reports_depth_limit_and_skipped_contents() {
        let root = unique_temp_dir("coverage");
        fs::create_dir(root.join("deeper")).unwrap();
        fs::write(root.join("unrelated.dat"), [0u8; 128]).unwrap();
        fs::write(root.join("deeper/hit"), b"hit").unwrap();
        let options = SearchOptions {
            query: "hit".into(),
            search_path: root.to_string_lossy().into_owned(),
            case_sensitive: false,
            include_hidden: true,
            file_types: None,
            max_results: Some(5),
            max_depth: Some(0),
            search_id: None,
            content_search: true,
            rules: None,
            min_size: None,
            max_size: None,
            date_after: None,
            date_before: None,
        };
        let (hits, coverage) =
            search_files_blocking(options.clone(), Arc::new(AtomicBool::new(false)), &|_| {})
                .unwrap();
        assert!(hits.is_empty());
        assert_eq!(coverage.depth_excluded, 1);
        assert_eq!(coverage.content_skipped, 1);
        let (hits, coverage) = search_files_blocking(
            SearchOptions {
                max_results: Some(1),
                max_depth: Some(2),
                ..options
            },
            Arc::new(AtomicBool::new(false)),
            &|_| {},
        )
        .unwrap();
        assert_eq!(hits.len(), 1);
        assert!(coverage.limited);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn name_matches_glob() {
        let pattern = glob::Pattern::new("*mules*").unwrap();
        let folded = simplefile_core::native_accel::case_fold_for_sort("2000 Mules (2022)");
        assert!(pattern.matches(&folded));
        assert!(name_matches(
            "2000 Mules (2022)",
            "*mules*",
            false,
            &Some(pattern)
        ));
    }
}

#[cfg(test)]
mod filter_tests {
    use super::{passes_filters, FilterCandidate};
    use simplefile_core::models::SearchOptions;

    fn options(json: &str) -> SearchOptions {
        serde_json::from_str(json).unwrap()
    }

    fn candidate<'a>(is_dir: bool, extension: &'a str) -> FilterCandidate<'a> {
        FilterCandidate {
            is_dir,
            is_file: !is_dir,
            size: 10,
            extension,
            after_dt: &None,
            before_dt: &None,
            modified_time: None,
        }
    }

    #[test]
    fn a_type_filter_excludes_directories() {
        let options = options(
            r#"{"query":"report","search_path":"C:/","case_sensitive":false,"include_hidden":false,"file_types":["txt"]}"#,
        );
        assert!(passes_filters(&candidate(false, "txt"), &options));
        assert!(!passes_filters(&candidate(false, "png"), &options));
        assert!(!passes_filters(&candidate(true, ""), &options));
    }

    #[test]
    fn date_bounds_exclude_entries_without_a_known_time() {
        let options = options(
            r#"{"query":"x","search_path":"C:/","case_sensitive":false,"include_hidden":false}"#,
        );
        let after = Some(chrono::Local::now());
        let mut unknown = candidate(false, "txt");
        unknown.after_dt = &after;
        assert!(!passes_filters(&unknown, &options));
    }
}
