//! Every call a transfer makes that changes the file system has a crash
//! point before it.
//!
//! The crash tests (`simplefile-service`, `progress::crash`) stop the engine
//! at its crash points. A change to the disk without one is a state they
//! never see, so a new call must not slip in without its marker. This reads
//! the engine's sources and fails for such a call.
//!
//! A call that needs none says why on the line before it:
//! `// crash-point: <reason>`.

use std::fs;
use std::path::{Path, PathBuf};

/// Helpers outside the transfer source trees that also mutate transfer files.
const SHARED_HELPERS: [&str; 4] = [
    "../simplefile-core/src/file_ops/metadata_preserve.rs",
    "../simplefile-core/src/utils.rs",
    "../simplefile-core/src/links/make.rs",
    "../simplefile-core/src/copy_junction.rs",
];

fn test_only(attribute: &str) -> bool {
    attribute == "#[cfg(test)]"
        || attribute.starts_with("#[cfg(all(test,")
        || attribute == r#"#[cfg(any(test, feature = "test-support"))]"#
}

/// Include new .rs files by default, even before they have a crash point. Omit
/// files and subtrees explicitly declared as test modules by their parent.
fn discover(folder: &Path, parent: &Path, files: &mut Vec<PathBuf>) {
    let source = if parent.exists() {
        fs::read_to_string(parent).unwrap()
    } else {
        String::new()
    };
    let tests: Vec<_> = source
        .lines()
        .zip(source.lines().skip(1))
        .filter(|(attr, _)| test_only(attr.trim()))
        .filter_map(|(_, declaration)| {
            let mut words = declaration.split_whitespace();
            words.find(|word| *word == "mod")?;
            Some(words.next()?.trim_end_matches(';'))
        })
        .collect();
    for entry in fs::read_dir(folder).unwrap() {
        let entry = entry.unwrap();
        let path = entry.path();
        let name = path.file_stem().unwrap().to_str().unwrap();
        if tests.contains(&name) {
            continue;
        }
        if entry.file_type().unwrap().is_dir() {
            let sibling = path.with_extension("rs");
            let module = if sibling.exists() {
                sibling
            } else {
                path.join("mod.rs")
            };
            discover(&path, &module, files);
        } else if path.extension().is_some_and(|ext| ext == "rs") {
            files.push(path);
        }
    }
}

fn transfer_sources(here: &Path) -> Vec<PathBuf> {
    let mut files: Vec<_> = SHARED_HELPERS.iter().map(|file| here.join(file)).collect();
    let src = here.join("src");
    discover(&src, &src.join("lib.rs"), &mut files);
    let progress = here.join("../simplefile-service/src/progress");
    let root = progress.with_extension("rs");
    discover(&progress, &root, &mut files);
    let operations = here.join("../simplefile-service/src/local_copy");
    discover(&operations, &operations.join("mod.rs"), &mut files);
    // The benchmark includes its Windows test sink using #[path] in bench.rs.
    let benchmark_sink = progress.join("shell_progress.rs");
    files.retain(|file| file != &benchmark_sink);
    files.push(root);
    files.sort();
    files
}

/// Calls that change the file system. `rename_exclusive` and
/// `recreate_symlink` are not among them: their crash points are where they
/// are defined (`path_conflict.rs`, `utils.rs`), which covers every caller.
const CHANGES: &[&str] = &[
    "trash::delete(",
    "File::create_new(",
    "fs::rename(",
    "fs::copy(",
    "fs::remove_file(",
    "fs::remove_dir(",
    "fs::remove_dir_all(",
    "fs::create_dir(",
    "fs::create_dir_all(",
    "fs::write(",
    "fs::set_permissions(",
    "fs::hard_link(",
    "File::create(",
    ".write_all(",
    ".write(&",
    "io::copy(",
    ".sync_all(",
    ".sync_data(",
    ".set_len(",
    ".set_permissions(",
    ".create(",
    ".create_new(",
    "fs::symlink(",
    "symlink_file(",
    "symlink_dir(",
    "SetFileInformationByHandle(",
    "SetFileAttributesW(",
    "DeleteFileW(",
    "MoveFileExW(",
    "LockFileEx(",
    ".set_times(",
    ".set_modified(",
    "DeviceIoControl(",
    "NtCreateFile(",
    "NtSetEaFile(",
    "EncryptFileW(",
];

/// A crash point this many lines above a call, or on its line, covers it.
const REACH: usize = 6;

// These wrappers can change a user file or publish an ownership marker.
// The service needs its own immediately preceding interruption point even
// when the underlying Windows call has one in the transfer library.
const ENGINE_CHANGES: &[&str] = &[
    "rename_handle_exclusive(",
    "create_directory_exclusive(",
    "replacement::rename(",
    "= rename(",
    "persist(owner,",
];

fn engine_point(line: &str) -> bool {
    let code = line.trim_start();
    code.starts_with("boundary(")
        || code.starts_with("super::startup_boundary(")
        || code.starts_with("checkpoint(\"migration-")
}

/// The lines of a source file that ship, with their numbers: an item under
/// `#[cfg(test)]` (a test module, a helper for tests) is left out, to the
/// brace that closes it.
fn shipped(text: &str) -> Vec<(usize, &str)> {
    let mut kept = Vec::new();
    let mut lines = text.lines().enumerate().peekable();
    while let Some((index, line)) = lines.next() {
        let attribute = line.trim();
        // Also skip the test-support modules that implement the crash logger.
        // A conditional struct field isn't an item with a brace or semicolon.
        if !test_only(attribute)
            || lines
                .peek()
                .is_some_and(|(_, next)| next.trim_end().ends_with(','))
        {
            kept.push((index + 1, line));
            continue;
        }
        // The item the attribute is on: up to its `;`, or to the brace that
        // closes the block it opens.
        let mut depth = 0i32;
        let mut opened = false;
        for (_, item) in lines.by_ref() {
            depth += item.matches('{').count() as i32;
            depth -= item.matches('}').count() as i32;
            opened |= item.contains('{');
            if (opened && depth <= 0) || (!opened && item.trim_end().ends_with(';')) {
                break;
            }
        }
    }
    kept
}

fn uncovered(path: &Path) -> Vec<String> {
    let text = std::fs::read_to_string(path)
        .unwrap_or_else(|error| panic!("read {}: {error}", path.display()));
    let lines = shipped(&text);
    let engine = path.iter().any(|part| part == "local_copy");
    let extra = if engine { ENGINE_CHANGES } else { &[] };
    let mut found = Vec::new();
    for (index, (number, line)) in lines.iter().enumerate() {
        let code = line.trim_start();
        if code.starts_with("//") {
            continue;
        }
        let Some(call) = CHANGES
            .iter()
            .chain(extra)
            .find(|call| code.contains(**call))
        else {
            continue;
        };
        // The line that defines such a function is not a call of it.
        if code.contains("fn ") && code.contains(&format!("fn {call}")) {
            continue;
        }
        // Looking up from the call, as far as REACH lines and no further
        // than the start of the function it is in.
        let from = index.saturating_sub(REACH);
        let covered = lines[from..=index]
            .iter()
            .rev()
            .scan(false, |past_the_function, (_, near)| {
                if *past_the_function {
                    return None;
                }
                let start = near.trim_start();
                *past_the_function = start.starts_with("fn ") || start.contains(" fn ");
                Some(near)
            })
            .any(|near| {
                (!near.trim_start().starts_with("//") && near.contains("crash_point("))
                    || near.trim_start().starts_with("// crash-point: ")
                    || engine && engine_point(near)
            });
        if !covered {
            found.push(format!("{}:{number}: {code}", path.display()));
        }
    }
    found
}

#[test]
fn operation_helpers_need_an_actual_boundary_in_the_mutating_function() {
    let root = std::env::temp_dir().join(format!("sumafile_engine_{}", std::process::id()));
    let folder = root.join("local_copy").join("history");
    fs::create_dir(&root).unwrap();
    fs::create_dir_all(&folder).unwrap();
    let file = folder.join("plan.rs");
    fs::write(
        &file,
        r#"fn old() {
    boundary(fixture, id, "before-a-different-operation");
}
fn missing() {
    // boundary(fixture, id, "commented-out");
    staging::rename_handle_exclusive(file, target)?;
}
fn copy() {
    boundary(fixture, id, "before-history-rename");
    staging::rename_handle_exclusive(file, target)?;
}
fn migrate() {
    checkpoint("migration-indexed")?;
    persist(owner, bytes)?;
}
fn publish() {
    super::startup_boundary("catalog-before-publish");
    fs::remove_file(fresh)?;
}"#,
    )
    .unwrap();
    let found = uncovered(&file);
    fs::remove_dir_all(root).unwrap();
    assert_eq!(found.len(), 1, "{found:?}");
    assert!(found[0].contains(":6: staging::rename_handle_exclusive("));
}

#[test]
fn every_change_to_the_file_system_has_a_crash_point_before_it() {
    let here = PathBuf::from(env!("CARGO_MANIFEST_DIR"));
    let found: Vec<String> = transfer_sources(&here)
        .iter()
        .flat_map(|file| uncovered(file))
        .collect();

    assert!(
        found.is_empty(),
        "{} calls change the file system with no crash point before them:\n{}",
        found.len(),
        found.join("\n")
    );
}

#[test]
fn discovery_catches_a_new_nested_write_without_a_marker() {
    let root = std::env::temp_dir().join(format!("sumafile_discovery_{}", std::process::id()));
    fs::create_dir(&root).unwrap();
    let folder = root.join("copy").join("finish");
    fs::create_dir_all(&folder).unwrap();
    fs::write(
        root.join("lib.rs"),
        "mod copy;\n#[cfg(test)]\nmod fixtures;",
    )
    .unwrap();
    fs::write(
        root.join("fixtures.rs"),
        "fn reset() { fs::remove_file(a); }",
    )
    .unwrap();
    fs::write(root.join("copy.rs"), "mod finish;").unwrap();
    fs::write(folder.join("mod.rs"), "mod publish;").unwrap();
    let file = folder.join("publish.rs");
    let check = || {
        let mut files = Vec::new();
        discover(&root, &root.join("lib.rs"), &mut files);
        files
            .iter()
            .flat_map(|file| uncovered(file))
            .collect::<Vec<_>>()
    };
    fs::write(&file, "fn publish() {\n    std::fs::copy(a, b)?;\n}").unwrap();
    let missing_copy = check();
    fs::write(&file, "fn publish() {\n    fs::rename(a, b);\n}").unwrap();
    let missing = check();
    fs::write(
        &file,
        "fn publish() {\n    crash_point(Op::Rename, b);\n    fs::rename(a, b);\n}",
    )
    .unwrap();
    let covered = check();
    fs::remove_dir_all(&root).unwrap();
    assert_eq!(
        missing_copy,
        [format!("{}:2: std::fs::copy(a, b)?;", file.display())]
    );
    assert_eq!(
        missing,
        [format!("{}:2: fs::rename(a, b);", file.display())]
    );
    assert!(covered.is_empty(), "{covered:?}");
}

#[test]
fn the_check_sees_a_call_without_a_crash_point_and_one_with() {
    let folder = std::env::temp_dir().join(format!("sumafile_coverage_{}", std::process::id()));
    std::fs::create_dir(&folder).unwrap();
    let file = folder.join("sample.rs");
    std::fs::write(
        &file,
        "fn a() {\n    fs::remove_file(path);\n}\nfn b() {\n    crash_point(Op::Delete, path);\n    fs::remove_file(path);\n}\nfn c() {\n    // crash-point: not a transfer's file\n    fs::remove_file(path);\n}\n#[cfg(test)]\nfn helper() {\n    fs::remove_file(path);\n}\nfn e() {\n    let link = meta.is_symlink();\n    fs::rename(a, b);\n}\n#[cfg(test)]\nmod tests {\n    fn d() { fs::remove_file(path); }\n}\n",
    )
    .unwrap();

    let found = uncovered(&file);

    let _ = std::fs::remove_dir_all(&folder);
    assert_eq!(found.len(), 2, "{found:?}");
    assert!(found[0].contains(":2:"), "{found:?}");
    assert!(found[1].contains(":18:"), "{found:?}");
}

/// A file of the engine with crash points of its own that the check above
/// does not read would let a change to the disk slip in unseen.
#[test]
fn every_file_that_has_crash_points_is_scanned() {
    let here = PathBuf::from(env!("CARGO_MANIFEST_DIR"));
    let scanned: Vec<PathBuf> = transfer_sources(&here)
        .iter()
        .map(|file| file.canonicalize().unwrap())
        .collect();
    // Windows-only benchmark built under #[cfg(all(test, windows))].
    let benchmark = here
        .join("../simplefile-service/src/progress/native_trials.rs")
        .canonicalize()
        .unwrap();
    let mut missing = Vec::new();
    let mut folders: Vec<PathBuf> = ["src", "../simplefile-core/src", "../simplefile-service/src"]
        .iter()
        .map(|folder| here.join(folder))
        .collect();
    while let Some(folder) = folders.pop() {
        for entry in std::fs::read_dir(&folder).unwrap() {
            let path = entry.unwrap().path();
            if path.is_dir() {
                folders.push(path);
                continue;
            }
            if path.extension().is_none_or(|end| end != "rs") {
                continue;
            }
            let text = std::fs::read_to_string(&path).unwrap();
            let calls = shipped(&text).iter().any(|(_, line)| {
                let code = line.trim_start();
                !code.starts_with("//") && (code.contains("crash_point(") || engine_point(code))
            });
            let path = path.canonicalize().unwrap();
            if calls && !scanned.contains(&path) && path != benchmark {
                missing.push(path.display().to_string());
            }
        }
    }
    missing.sort();
    assert!(missing.is_empty(), "not scanned: {missing:#?}");
}
