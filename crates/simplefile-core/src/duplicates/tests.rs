use super::*;
use std::collections::BTreeSet;
use std::fs;

fn folder(name: &str) -> PathBuf {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap()
        .as_nanos();
    let folder = std::env::temp_dir().join(format!("sumafile_dups_{name}_{nanos}"));
    fs::create_dir_all(&folder).unwrap();
    folder
}

fn options(roots: &[&Path]) -> DuplicateScanOptions {
    DuplicateScanOptions {
        roots: roots
            .iter()
            .map(|root| root.to_string_lossy().to_string())
            .collect(),
        ..DuplicateScanOptions::default()
    }
}

fn scan(options: DuplicateScanOptions) -> DuplicateCheckResult {
    scan_duplicates(options, &AtomicBool::new(false), |_, _, _| {}).unwrap()
}

fn scan_and_count(options: DuplicateScanOptions) -> (DuplicateCheckResult, Counts) {
    let cancel = AtomicBool::new(false);
    scan_counting(options, &Ctx::new(&cancel), |_, _, _| {}).unwrap()
}

/// Each group as the set of its files' names, the groups as a set.
fn named(result: &DuplicateCheckResult) -> BTreeSet<BTreeSet<String>> {
    result
        .groups
        .iter()
        .map(|group| group.files.iter().map(|file| file.name.clone()).collect())
        .collect()
}

fn set(groups: &[&[&str]]) -> BTreeSet<BTreeSet<String>> {
    groups
        .iter()
        .map(|group| group.iter().map(|name| name.to_string()).collect())
        .collect()
}

struct Seeded(u64);
impl Seeded {
    fn next(&mut self) -> u64 {
        self.0 = self.0.wrapping_add(0x9e37_79b9_7f4a_7c15);
        let mut mixed = self.0;
        mixed = (mixed ^ (mixed >> 30)).wrapping_mul(0xbf58_476d_1ce4_e5b9);
        mixed = (mixed ^ (mixed >> 27)).wrapping_mul(0x94d0_49bb_1331_11eb);
        mixed ^ (mixed >> 31)
    }
    fn below(&mut self, end: usize) -> usize {
        (self.next() % end.max(1) as u64) as usize
    }
    fn bytes(&mut self, length: usize) -> Vec<u8> {
        (0..length).map(|_| self.next() as u8).collect()
    }
}

/// The copies among `files`, worked out by comparing every byte.
fn by_every_byte(files: &[PathBuf], min_size: u64) -> BTreeSet<BTreeSet<String>> {
    let mut by_bytes: HashMap<Vec<u8>, BTreeSet<String>> = HashMap::new();
    for path in files {
        let bytes = fs::read(path).unwrap();
        if (bytes.len() as u64) < min_size {
            continue;
        }
        by_bytes
            .entry(bytes)
            .or_default()
            .insert(path.file_name().unwrap().to_string_lossy().to_string());
    }
    by_bytes
        .into_values()
        .filter(|names| names.len() > 1)
        .collect()
}

/// Whatever the files, their sizes, where they are the same and where they
/// differ, and however many are read at once, the groups are the files whose
/// bytes are the same. The quick look is 4 KiB at each end, so files of a
/// few KiB fall on both sides of the size from which only their ends are read,
/// and some differ only in their middle.
#[test]
fn a_scan_finds_the_copies_a_comparison_of_every_byte_finds() {
    let ends = MIN_QUICK_CHECK_BYTES as usize;
    let sizes = [
        0,
        1,
        100,
        ends - 1,
        ends,
        2 * ends - 1,
        2 * ends,
        2 * ends + 1,
        3 * ends + 7,
        40_000,
    ];
    for case in 0..crate::made_up::cases(24) {
        let mut random = Seeded(case);
        let root = folder(&format!("every-byte-{case}"));
        let mut paths = Vec::new();
        let mut contents: Vec<Vec<u8>> = Vec::new();
        for index in 0..(10 + random.below(30)) {
            let sub = root.join(format!("f{}", random.below(4)));
            fs::create_dir_all(&sub).unwrap();
            let bytes = match random.below(4) {
                // A copy of an earlier file.
                0 if !contents.is_empty() => contents[random.below(contents.len())].clone(),
                // An earlier file with one byte changed somewhere: often in
                // its middle, where the quick look does not reach.
                1 if !contents.is_empty() => {
                    let mut bytes = contents[random.below(contents.len())].clone();
                    if !bytes.is_empty() {
                        let at = if random.below(2) == 0 {
                            bytes.len() / 2
                        } else {
                            random.below(bytes.len())
                        };
                        bytes[at] ^= 0x55;
                    }
                    bytes
                }
                _ => {
                    let size = sizes[random.below(sizes.len())];
                    random.bytes(size)
                }
            };
            let path = sub.join(format!("file-{index:02}.bin"));
            fs::write(&path, &bytes).unwrap();
            contents.push(bytes);
            paths.push(path);
        }
        let result = scan(DuplicateScanOptions {
            quick_check_bytes: Some(ends as u64),
            min_size: Some(1),
            reads_at_once: Some(1 + random.below(8)),
            ..options(&[&root])
        });
        assert_eq!(named(&result), by_every_byte(&paths, 1), "case {case}");
        for group in &result.groups {
            assert!(group.confirmed);
            assert_eq!(
                group.wasted_bytes,
                group.size * (group.files.len() as u64 - 1)
            );
        }
        let _ = fs::remove_dir_all(root);
    }
}

#[test]
fn files_of_the_same_size_and_start_that_differ_further_on_are_not_copies() {
    let root = folder("prefix");
    fs::write(root.join("same-a.txt"), b"same content").unwrap();
    fs::write(root.join("same-b.txt"), b"same content").unwrap();
    fs::write(root.join("prefix-a.txt"), b"prefix-one").unwrap();
    fs::write(root.join("prefix-b.txt"), b"prefix-two").unwrap();
    let result = scan(DuplicateScanOptions {
        min_size: Some(1),
        ..options(&[&root])
    });
    assert_eq!(named(&result), set(&[&["same-a.txt", "same-b.txt"]]));
    assert_eq!(result.total_reclaimable_bytes, b"same content".len() as u64);
    assert_eq!(result.match_by, "content");
    let _ = fs::remove_dir_all(root);
}

#[test]
fn files_below_the_smallest_size_are_left_out_and_a_cancel_stops_the_scan() {
    let root = folder("min-size");
    fs::write(root.join("empty-a.txt"), b"").unwrap();
    fs::write(root.join("empty-b.txt"), b"").unwrap();
    fs::write(root.join("tiny-a.txt"), b"x").unwrap();
    fs::write(root.join("tiny-b.txt"), b"x").unwrap();
    assert!(scan(DuplicateScanOptions {
        min_size: Some(2),
        ..options(&[&root])
    })
    .groups
    .is_empty());
    assert_eq!(
        named(&scan(DuplicateScanOptions {
            min_size: Some(0),
            ..options(&[&root])
        })),
        set(&[
            &["empty-a.txt", "empty-b.txt"],
            &["tiny-a.txt", "tiny-b.txt"]
        ])
    );
    let cancel = AtomicBool::new(true);
    let cancelled = scan_duplicates(
        DuplicateScanOptions {
            min_size: Some(0),
            ..options(&[&root])
        },
        &cancel,
        |_, _, _| {},
    );
    assert_eq!(cancelled.unwrap_err(), "cancelled");
    let _ = fs::remove_dir_all(root);
}

#[test]
fn the_depth_and_the_patterns_to_skip_are_kept_and_progress_is_reported() {
    let root = folder("depth");
    let keep = root.join("keep");
    let skip = root.join("skip-me");
    let deep = keep.join("deep");
    fs::create_dir_all(&deep).unwrap();
    fs::create_dir_all(&skip).unwrap();
    fs::write(root.join("same-a.txt"), b"same content").unwrap();
    fs::write(keep.join("same-b.txt"), b"same content").unwrap();
    fs::write(skip.join("same-c.txt"), b"same content").unwrap();
    fs::write(deep.join("same-d.txt"), b"same content").unwrap();
    let mut progress = Vec::new();
    let result = scan_duplicates(
        DuplicateScanOptions {
            min_size: Some(1),
            max_depth: Some(1),
            exclude_patterns: vec!["skip-*".to_string()],
            network_mode: Some(true),
            ..options(&[&root])
        },
        &AtomicBool::new(false),
        |current, total, item| progress.push((current, total, item.to_string())),
    )
    .unwrap();
    assert_eq!(result.scanned_files, 2);
    assert_eq!(named(&result), set(&[&["same-a.txt", "same-b.txt"]]));
    assert!(progress
        .iter()
        .any(|(_, total, item)| *total == 0 && item.starts_with("Reading folders")));
    assert_eq!(
        progress.last().unwrap(),
        &(1, 1, "Duplicate scan complete".to_string())
    );
    let _ = fs::remove_dir_all(root);
}

/// The reads a scan makes: a file no larger than its two ends once, a larger
/// one once for its ends and once whole only when another file of its size
/// has the same ends. A file whose size no other file has is not opened.
#[test]
fn a_small_file_is_read_once_and_a_larger_one_at_most_twice() {
    let root = folder("budget");
    let ends = MIN_QUICK_CHECK_BYTES as usize;
    // Six small files of one size, two of them copies.
    for index in 0..6u8 {
        fs::write(
            root.join(format!("small-{index}")),
            vec![if index < 2 { 9 } else { index }; 100],
        )
        .unwrap();
    }
    // Four large files of one size: two copies, one with other ends, one with the same ends and another middle.
    let large = |middle: u8, end: u8| {
        let mut bytes = vec![1u8; 4 * ends];
        bytes[2 * ends] = middle;
        bytes[4 * ends - 1] = end;
        bytes
    };
    fs::write(root.join("large-a"), large(0, 0)).unwrap();
    fs::write(root.join("large-b"), large(0, 0)).unwrap();
    fs::write(root.join("large-other-end"), large(0, 7)).unwrap();
    fs::write(root.join("large-other-middle"), large(7, 0)).unwrap();
    // A size no other file has.
    fs::write(root.join("alone"), vec![3u8; 12_345]).unwrap();
    let (result, counts) = scan_and_count(DuplicateScanOptions {
        quick_check_bytes: Some(ends as u64),
        ..options(&[&root])
    });
    assert_eq!(
        named(&result),
        set(&[&["small-0", "small-1"], &["large-a", "large-b"]])
    );
    // Six small files once, four large ends, three large files whole.
    let identity_opens = if cfg!(windows) { 4 } else { 0 };
    assert_eq!(counts.opens, 6 + 4 + 3 + identity_opens, "{counts:?}");
    assert_eq!(result.hashed_files, 10);
    assert_eq!(result.candidate_files, 10);
    let _ = fs::remove_dir_all(root);
}

/// A second scan of files that did not change reads none of them: their
/// hashes come from the cache. A file that changed is read again, and what
/// the scan finds is what it would find without a cache.
#[test]
fn a_second_scan_reads_only_what_changed() {
    let root = folder("cache-tree");
    let cache_folder = folder("cache-file");
    let ends = MIN_QUICK_CHECK_BYTES as usize;
    for index in 0..4u8 {
        fs::write(
            root.join(format!("small-{index}")),
            vec![if index < 2 { 1 } else { 2 }; 200],
        )
        .unwrap();
        fs::write(
            root.join(format!("large-{index}")),
            vec![if index < 3 { 5 } else { 6 }; 3 * ends],
        )
        .unwrap();
    }
    let scan_options = || DuplicateScanOptions {
        quick_check_bytes: Some(ends as u64),
        cache_file: Some(cache_folder.join(CACHE_FILE_NAME)),
        ..options(&[&root])
    };
    let (first, first_counts) = scan_and_count(scan_options());
    assert!(first_counts.opens > 0);
    assert_eq!(first.cached_files, 0);
    assert!(first
        .groups
        .iter()
        .flat_map(|group| &group.files)
        .all(|file| !file.from_cache));

    let (second, counts) = scan_and_count(scan_options());
    assert_eq!(named(&second), named(&first));
    // On Windows the seven files in groups are opened for their identity, and nothing else.
    let identity_opens = if cfg!(windows) { 7 } else { 0 };
    assert_eq!(counts.opens, identity_opens, "nothing is read for its hash");
    assert!(second
        .groups
        .iter()
        .flat_map(|group| &group.files)
        .all(|file| file.from_cache));
    // Seven of the eight files are in a group: large-3 has no copy.
    assert_eq!(second.cached_files, 7);
    assert_eq!(second.hashed_files, 0);

    // One small and one large file change: those two are read, and the groups follow.
    std::thread::sleep(Duration::from_millis(20));
    fs::write(root.join("small-1"), vec![2u8; 200]).unwrap();
    fs::write(root.join("large-0"), vec![6u8; 3 * ends]).unwrap();
    let (third, _) = scan_and_count(scan_options());
    let without_cache = scan(DuplicateScanOptions {
        cache_file: None,
        ..scan_options()
    });
    assert_eq!(named(&third), named(&without_cache));
    assert_eq!(
        named(&third),
        set(&[
            &["small-1", "small-2", "small-3"],
            &["large-0", "large-3"],
            &["large-1", "large-2"]
        ])
    );
    let read_again: BTreeSet<String> = third
        .groups
        .iter()
        .flat_map(|group| &group.files)
        .filter(|file| !file.from_cache)
        .map(|file| file.name.clone())
        .collect();
    assert!(
        read_again.contains("small-1") && read_again.contains("large-0"),
        "{read_again:?}"
    );
    let _ = fs::remove_dir_all(root);
    let _ = fs::remove_dir_all(cache_folder);
}

/// Two names of one file are not two copies: removing one frees nothing.
#[test]
fn hard_links_to_one_file_count_once() {
    let root = folder("links");
    fs::write(root.join("a.bin"), b"contents").unwrap();
    fs::hard_link(root.join("a.bin"), root.join("a-link.bin")).unwrap();
    assert!(scan(options(&[&root])).groups.is_empty());
    fs::write(root.join("b.bin"), b"contents").unwrap();
    let result = scan(options(&[&root]));
    assert_eq!(result.groups.len(), 1);
    assert_eq!(
        result.groups[0].files.len(),
        2,
        "{:?}",
        result.groups[0].files
    );
    let _ = fs::remove_dir_all(root);
}

#[test]
fn sizes_and_types_choose_the_files() {
    let root = folder("filters");
    for name in ["a.jpg", "b.JPG", "c.png", "d.txt"] {
        fs::write(root.join(name), b"same").unwrap();
    }
    for name in ["big-1.jpg", "big-2.jpg"] {
        fs::write(root.join(name), vec![1u8; 5000]).unwrap();
    }
    let only = |include: &[&str], exclude: &[&str]| {
        named(&scan(DuplicateScanOptions {
            include_extensions: include.iter().map(|text| text.to_string()).collect(),
            exclude_extensions: exclude.iter().map(|text| text.to_string()).collect(),
            ..options(&[&root])
        }))
    };
    assert_eq!(
        only(&["jpg"], &[]),
        set(&[&["a.jpg", "b.JPG"], &["big-1.jpg", "big-2.jpg"]])
    );
    assert_eq!(
        only(&[".jpg", "*.png"], &[]),
        set(&[&["a.jpg", "b.JPG", "c.png"], &["big-1.jpg", "big-2.jpg"]])
    );
    assert_eq!(only(&[], &["jpg", "png"]), BTreeSet::new());
    assert_eq!(
        only(&[], &["txt"]),
        set(&[&["a.jpg", "b.JPG", "c.png"], &["big-1.jpg", "big-2.jpg"]])
    );
    let sized = named(&scan(DuplicateScanOptions {
        max_size: Some(100),
        ..options(&[&root])
    }));
    assert_eq!(sized, set(&[&["a.jpg", "b.JPG", "c.png", "d.txt"]]));
    let sized = named(&scan(DuplicateScanOptions {
        min_size: Some(100),
        ..options(&[&root])
    }));
    assert_eq!(sized, set(&[&["big-1.jpg", "big-2.jpg"]]));
    let _ = fs::remove_dir_all(root);
}

#[test]
fn hidden_files_and_folders_are_left_out_when_asked() {
    let root = folder("hidden");
    let hidden_folder = root.join(if cfg!(windows) { "store" } else { ".store" });
    fs::create_dir_all(&hidden_folder).unwrap();
    fs::write(root.join("a.txt"), b"same").unwrap();
    fs::write(hidden_folder.join("b.txt"), b"same").unwrap();
    let hidden_file = root.join(if cfg!(windows) { "c.txt" } else { ".c.txt" });
    fs::write(&hidden_file, b"same").unwrap();
    #[cfg(windows)]
    for path in [&hidden_folder, &hidden_file] {
        use std::os::windows::ffi::OsStrExt;
        use windows_sys::Win32::Storage::FileSystem::{SetFileAttributesW, FILE_ATTRIBUTE_HIDDEN};
        let wide: Vec<u16> = path
            .as_os_str()
            .encode_wide()
            .chain(std::iter::once(0))
            .collect();
        assert_ne!(
            unsafe { SetFileAttributesW(wide.as_ptr(), FILE_ATTRIBUTE_HIDDEN) },
            0
        );
    }
    assert_eq!(scan(options(&[&root])).groups[0].files.len(), 3);
    assert!(scan(DuplicateScanOptions {
        skip_hidden: true,
        ..options(&[&root])
    })
    .groups
    .is_empty());
    let _ = fs::remove_dir_all(root);
}

#[test]
fn several_folders_are_scanned_and_copies_across_them_can_be_asked_for_alone() {
    let (one, two) = (folder("one"), folder("two"));
    fs::write(one.join("a.txt"), b"in both").unwrap();
    fs::write(two.join("b.txt"), b"in both").unwrap();
    fs::write(one.join("c.txt"), b"only in one").unwrap();
    fs::write(one.join("d.txt"), b"only in one").unwrap();
    let both = scan(options(&[&one, &two]));
    assert_eq!(
        named(&both),
        set(&[&["a.txt", "b.txt"], &["c.txt", "d.txt"]])
    );
    let a = both
        .groups
        .iter()
        .flat_map(|group| &group.files)
        .find(|file| file.name == "a.txt")
        .unwrap();
    let b = both
        .groups
        .iter()
        .flat_map(|group| &group.files)
        .find(|file| file.name == "b.txt")
        .unwrap();
    assert_eq!((a.root, b.root), (0, 1));
    assert_eq!(both.roots.len(), 2);
    let across = scan(DuplicateScanOptions {
        across_roots_only: true,
        ..options(&[&one, &two])
    });
    assert_eq!(named(&across), set(&[&["a.txt", "b.txt"]]));
    let _ = fs::remove_dir_all(one);
    let _ = fs::remove_dir_all(two);
}

/// A folder chosen twice, or inside another chosen folder, is scanned once:
/// its files are not copies of themselves.
#[test]
fn a_folder_inside_another_chosen_folder_is_part_of_it() {
    let root = folder("nested");
    let inner = root.join("inner");
    fs::create_dir_all(&inner).unwrap();
    fs::write(inner.join("a.txt"), b"one file").unwrap();
    fs::write(root.join("b.txt"), b"another").unwrap();
    let result = scan(options(&[&inner, &root, &root]));
    assert!(result.groups.is_empty(), "{:?}", result.groups);
    assert_eq!(result.roots, vec![root.to_string_lossy().to_string()]);
    assert_eq!(result.scanned_files, 2);
    let _ = fs::remove_dir_all(root);
}

#[test]
fn files_can_be_matched_by_size_and_name_or_by_name_without_reading_them() {
    let (one, two) = (folder("names-1"), folder("names-2"));
    fs::write(one.join("report.pdf"), b"version one").unwrap();
    fs::write(two.join("Report.pdf"), b"version two").unwrap();
    fs::write(one.join("notes.txt"), b"short").unwrap();
    fs::write(two.join("notes.txt"), b"much longer notes").unwrap();
    let (by_size_and_name, counts) = scan_and_count(DuplicateScanOptions {
        match_by: MatchBy::SizeAndName,
        ..options(&[&one, &two])
    });
    assert_eq!(
        named(&by_size_and_name),
        set(&[&["report.pdf", "Report.pdf"]])
    );
    assert_eq!(counts.opens, 0);
    assert!(by_size_and_name
        .groups
        .iter()
        .all(|group| !group.confirmed && group.hash.is_empty()));
    let by_name = scan(DuplicateScanOptions {
        match_by: MatchBy::Name,
        ..options(&[&one, &two])
    });
    // The two notes have one name, so the set of their names has one member.
    assert_eq!(
        named(&by_name),
        set(&[&["notes.txt"], &["report.pdf", "Report.pdf"]])
    );
    let notes = by_name
        .groups
        .iter()
        .find(|group| group.files[0].name == "notes.txt")
        .unwrap();
    assert_eq!(notes.files.len(), 2);
    assert_eq!(notes.wasted_bytes, 5, "all but the largest");
    assert_eq!(by_name.match_by, "name");
    let _ = fs::remove_dir_all(one);
    let _ = fs::remove_dir_all(two);
}

#[cfg(unix)]
#[test]
fn links_are_passed_over_or_followed_once_without_going_round_in_a_loop() {
    let root = folder("follow");
    let outside = folder("follow-outside");
    fs::write(root.join("a.txt"), b"same").unwrap();
    fs::write(outside.join("b.txt"), b"same").unwrap();
    std::os::unix::fs::symlink(&outside, root.join("to-outside")).unwrap();
    // A link to the folder it is in.
    std::os::unix::fs::symlink(&root, root.join("loop")).unwrap();
    assert!(scan(options(&[&root])).groups.is_empty());
    let followed = scan(DuplicateScanOptions {
        follow_links: true,
        ..options(&[&root])
    });
    assert_eq!(named(&followed), set(&[&["a.txt", "b.txt"]]));
    let _ = fs::remove_dir_all(root);
    let _ = fs::remove_dir_all(outside);
}

/// On a share each listing and each open waits for the server. Folders are
/// listed and files read several at once, so the waits overlap.
#[test]
fn a_slow_share_is_read_several_files_at_once() {
    let root = folder("slow");
    for sub in 0..8 {
        let folder = root.join(format!("f{sub}"));
        fs::create_dir_all(&folder).unwrap();
        for index in 0..6 {
            fs::write(
                folder.join(format!("{index}.bin")),
                vec![(index % 3) as u8; 500],
            )
            .unwrap();
        }
    }
    let timed = |reads: usize| {
        let cancel = AtomicBool::new(false);
        let ctx = Ctx {
            wait: Duration::from_millis(5),
            ..Ctx::new(&cancel)
        };
        let started = std::time::Instant::now();
        let (result, _) = scan_counting(
            DuplicateScanOptions {
                reads_at_once: Some(reads),
                ..options(&[&root])
            },
            &ctx,
            |_, _, _| {},
        )
        .unwrap();
        (started.elapsed(), named(&result))
    };
    let (one_at_a_time, found_one) = timed(1);
    let (eight_at_once, found_eight) = timed(8);
    assert_eq!(found_one, found_eight);
    assert!(
        eight_at_once * 2 < one_at_a_time,
        "eight at once took {eight_at_once:?}, one at a time {one_at_a_time:?}"
    );
    let _ = fs::remove_dir_all(root);
}

/// Not run with the other tests: the time of a scan of a tree made by
/// `make-dup-tree.py`, with and without a wait like a share's on each
/// listing and open.
///
/// ```text
/// DUP_TREE=/path cargo test -p simplefile-core --release --lib -- --ignored --nocapture duplicate_scan_benchmark
/// ```
#[test]
#[ignore]
fn duplicate_scan_benchmark() {
    let root = std::env::var("DUP_TREE").expect("DUP_TREE");
    let cache = folder("bench-cache").join(CACHE_FILE_NAME);
    for (wait, cache_file) in [
        (0, None),
        (1, None),
        (0, Some(cache.clone())),
        (1, Some(cache.clone())),
        (1, Some(cache)),
    ] {
        let cancel = AtomicBool::new(false);
        let ctx = Ctx {
            wait: Duration::from_millis(wait),
            ..Ctx::new(&cancel)
        };
        let started = std::time::Instant::now();
        let (result, counts) = scan_counting(
            DuplicateScanOptions {
                roots: vec![root.clone()],
                cache_file: cache_file.clone(),
                ..DuplicateScanOptions::default()
            },
            &ctx,
            |_, _, _| {},
        )
        .unwrap();
        println!(
            "BENCH wait {wait} ms, cache {}: {:.2} s, {} groups, {} in groups, {} read, {} from cache, {} opens",
            cache_file.is_some(),
            started.elapsed().as_secs_f64(),
            result.groups.len(),
            result.groups.iter().map(|group| group.files.len()).sum::<usize>(),
            result.hashed_files,
            result.cached_files,
            counts.opens
        );
    }
}
