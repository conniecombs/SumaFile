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

use std::path::{Path, PathBuf};

/// The engine's files, from this crate's folder.
const FILES: [&str; 14] = [
    "src/recycle.rs",
    "src/journal.rs",
    "src/journal/kept.rs",
    "src/open_list.rs",
    "src/interrupted.rs",
    "src/staging.rs",
    "src/path_conflict.rs",
    "../simplefile-service/src/progress/execute.rs",
    "../simplefile-service/src/progress/parallel.rs",
    "../simplefile-service/src/progress/checkpoint.rs",
    "../simplefile-core/src/file_ops/metadata_preserve.rs",
    "../simplefile-core/src/utils.rs",
    "../simplefile-core/src/links/make.rs",
    "../simplefile-core/src/copy_junction.rs",
];

/// Files that call `crash_point(` and are not scanned, and why.
const NOT_SCANNED: [(&str, &str); 2] = [
    ("src/ops.rs", "where crash points are defined"),
    (
        "../simplefile-service/src/progress/native_trials.rs",
        "built only for the tests on Windows",
    ),
];

/// Calls that change the file system. `rename_exclusive` and
/// `recreate_symlink` are not among them: their crash points are where they
/// are defined (`path_conflict.rs`, `utils.rs`), which covers every caller.
const CHANGES: [&str; 35] = [
    "trash::delete(",
    "File::create_new(",
    "fs::rename(",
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

/// The lines of a source file that ship, with their numbers: an item under
/// `#[cfg(test)]` (a test module, a helper for tests) is left out, to the
/// brace that closes it.
fn shipped(text: &str) -> Vec<(usize, &str)> {
    let mut kept = Vec::new();
    let mut lines = text.lines().enumerate().peekable();
    while let Some((index, line)) = lines.next() {
        let attribute = line.trim();
        if !(attribute.starts_with("#[cfg(test)]") || attribute.starts_with("#[cfg(all(test")) {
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
    let mut found = Vec::new();
    for (index, (number, line)) in lines.iter().enumerate() {
        let code = line.trim_start();
        if code.starts_with("//") {
            continue;
        }
        let Some(call) = CHANGES.iter().find(|call| code.contains(**call)) else {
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
            .any(|near| near.contains("crash_point(") || near.contains("// crash-point:"));
        if !covered {
            found.push(format!("{}:{number}: {code}", path.display()));
        }
    }
    found
}

#[test]
fn every_change_to_the_file_system_has_a_crash_point_before_it() {
    let here = PathBuf::from(env!("CARGO_MANIFEST_DIR"));
    let found: Vec<String> = FILES
        .iter()
        .flat_map(|file| uncovered(&here.join(file)))
        .collect();

    assert!(
        found.is_empty(),
        "{} calls change the file system with no crash point before them:\n{}",
        found.len(),
        found.join("\n")
    );
}

#[test]
fn the_check_sees_a_call_without_a_crash_point_and_one_with() {
    let folder = std::env::temp_dir().join(format!("sumafile_coverage_{}", std::process::id()));
    std::fs::create_dir_all(&folder).unwrap();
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
    let canonical = |file: &str| here.join(file).canonicalize().unwrap();
    let scanned: Vec<PathBuf> = FILES.iter().map(|file| canonical(file)).collect();
    let exempt: Vec<PathBuf> = NOT_SCANNED
        .iter()
        .map(|(file, _)| canonical(file))
        .collect();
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
                !code.starts_with("//") && code.contains("crash_point(")
            });
            let path = path.canonicalize().unwrap();
            if calls && !scanned.contains(&path) && !exempt.contains(&path) {
                missing.push(path.display().to_string());
            }
        }
    }
    missing.sort();
    assert!(missing.is_empty(), "not scanned: {missing:#?}");
}
