use super::*;
use serde_json::json;
struct TempDir(PathBuf);

impl TempDir {
    fn new() -> std::io::Result<Self> {
        static NEXT: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);
        let path = std::env::temp_dir().join(format!(
            "sumafile-find-{}-{}",
            std::process::id(),
            NEXT.fetch_add(1, Ordering::Relaxed)
        ));
        fs::create_dir(&path)?;
        Ok(Self(path))
    }
    fn path(&self) -> &std::path::Path {
        &self.0
    }
}

impl Drop for TempDir {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

fn request(root: &TempDir, query: &str, rules: serde_json::Value) -> SearchOptions {
    serde_json::from_value(json!({
        "query":query, "search_path":root.path(), "case_sensitive":false,
        "content_search":true, "include_hidden":true, "rules":rules
    }))
    .unwrap()
}

fn scan(options: SearchOptions) -> (Vec<SearchResult>, SearchCoverage) {
    search_files_blocking(options, Arc::new(AtomicBool::new(false)), &|_| {}).unwrap()
}

#[test]
fn text_and_name_are_both_required_and_exclusions_prune_before_reading() {
    let dir = TempDir::new().unwrap();
    let root = dir.path();
    for sub in [
        "source",
        "source/output",
        "build",
        "thirdparty",
        "thirdparty/vendor",
        "foo",
    ] {
        fs::create_dir(root.join(sub)).unwrap();
    }
    for file in [
        "log.txt",
        "source/info.LOG",
        "source/output/report.log",
        "build/report.TXT",
        "thirdparty/vendor/info.log",
        "foo/debug.txt",
        "note.bin",
        "old.log",
    ] {
        fs::write(root.join(file), "build 1\r\nSummary\r\nError 你好 42.\r\n").unwrap();
    }
    fs::write(root.join("error.txt"), "terror terrors").unwrap();
    let (results, coverage) = scan(request(
        &dir,
        "*.log; *.txt",
        json!({"text":"error", "whole_words":true, "exclude":"**/output/;build/;thirdparty\\vendor/;\nold.*;debug.?xt"}),
    ));
    assert_eq!(
        results.iter().map(|r| &r.name[..]).collect::<Vec<_>>(),
        ["info.LOG", "log.txt"]
    );
    for row in results {
        let hit = row.hit.unwrap();
        assert_eq!(hit.line, 3);
        assert_eq!(hit.matched, "Error");
        assert_eq!(hit.after, " 你好 42.");
        assert_eq!(row.match_type, "content");
    }
    assert_eq!(coverage.content_skipped, 0);
    assert_eq!(coverage.unreadable, 0);
}

#[test]
fn content_excerpt_agrees_with_viewer_line_numbers() {
    let dir = TempDir::new().unwrap();
    let text = "a\rb\r\nc\n\n🌱\u{c}f\u{85}g\u{2028}h\u{2029}before alert after\u{2028}end";
    fs::write(dir.path().join("mixed.txt"), text).unwrap();
    let (hits, _) = scan(request(&dir, "*.txt", json!({"text":"alert"})));
    let hit = hits[0].hit.as_ref().unwrap();
    assert_eq!(hit.line, 9);
    assert_eq!(hit.before, "before ");
    assert_eq!(hit.after, " after");
    assert_eq!(hit.byte_offset as usize, text.find("alert").unwrap());
}

#[test]
fn content_expression_handles_byte_order_marks_binary_and_large_files() {
    let dir = TempDir::new().unwrap();
    let text = "\u{feff}Test 🌱 茶\r\n2026-12-15 value = 42\nDone";
    for little in [true, false] {
        let bytes: Vec<u8> = text
            .encode_utf16()
            .flat_map(|v| {
                if little {
                    v.to_le_bytes()
                } else {
                    v.to_be_bytes()
                }
            })
            .collect();
        fs::write(
            dir.path().join(if little { "l1.txt" } else { "b2.txt" }),
            bytes,
        )
        .unwrap();
    }
    fs::write(dir.path().join("u3.txt"), text).unwrap();
    fs::write(dir.path().join("bad4.txt"), [0xFF, 0xFE, 65]).unwrap();
    fs::write(dir.path().join("bad5.txt"), b"\0value = 42").unwrap();
    fs::File::create(dir.path().join("big6.txt"))
        .unwrap()
        .set_len(2_000_000)
        .unwrap();
    let mut opts = request(
        &dir,
        r"^[a-z]+\d\.txt$",
        json!({
        "mode":"regex", "text":r"VALUE\s*=\s*\d+", "text_regex":true}),
    );
    let (hits, coverage) = scan(opts.clone());
    assert_eq!(hits.len(), 3);
    assert_eq!(coverage.content_skipped, 3);
    for result in &hits {
        let hit = result.hit.as_ref().unwrap();
        let raw = fs::read(&result.path).unwrap();
        assert_eq!(hit.sha256, simplefile_core::checksum::sha256_bytes(&raw));
        let bytes = &raw[hit.byte_offset as usize..][..hit.byte_length as usize];
        if result.name == "u3.txt" {
            assert_eq!(bytes, b"value = 42");
        } else {
            let decoder = if result.name == "l1.txt" {
                u16::from_le_bytes
            } else {
                u16::from_be_bytes
            };
            let units = bytes
                .as_chunks::<2>()
                .0
                .iter()
                .copied()
                .map(decoder)
                .collect::<Vec<_>>();
            assert_eq!(String::from_utf16(&units).unwrap(), "value = 42");
        }
    }
    let excerpt = hits[0].hit.as_ref().unwrap();
    assert_eq!(
        (
            excerpt.line,
            excerpt.before.as_str(),
            excerpt.matched.as_str()
        ),
        (2, "2026-12-15 ", "value = 42")
    );
    opts.case_sensitive = true;
    assert!(scan(opts).0.is_empty());
}

#[test]
fn invalid_rules_are_reported_before_reading_any_files() {
    let dir = TempDir::new().unwrap();
    for rules in [
        json!({"mode":"regex"}),
        json!({"exclude":"C:/absolute"}),
        json!({"exclude":"../above"}),
        json!({"text_regex":true,"text":"(abc"}),
        json!({"text_regex":true,"text":"a*"}),
        json!({"kind":"folders","text":"hello"}),
        json!({"kind":"other"}),
        json!({"mode":"other"}),
        json!({"text":"x".repeat(4097)}),
    ] {
        let opts = request(&dir, "(", rules);
        let err = validate_search(&opts).unwrap_err();
        assert_eq!(
            search_files_blocking(opts, Arc::new(AtomicBool::new(false)), &|_| panic!())
                .unwrap_err(),
            err
        );
    }
}

#[test]
fn literal_mode_handles_metacharacters_and_folder_match_still_descends() {
    let dir = TempDir::new().unwrap();
    fs::create_dir_all(dir.path().join("sub").join("[a]")).unwrap();
    fs::write(dir.path().join("[a].txt"), "contents").unwrap();
    let opts = request(&dir, "[a]", json!({"mode":"literal","kind":"folders"}));
    let (hits, _) = scan(opts);
    assert_eq!(hits.len(), 1);
    assert!(hits[0].is_dir);
    assert_eq!(hits[0].name, "[a]");
    let (hits, _) = scan(request(&dir, "*[a]*", json!({"kind":"files"})));
    assert_eq!(hits.len(), 1);
    assert_eq!(hits[0].name, "[a].txt");
}

#[test]
fn excerpt_caps_multibyte_text_and_neutralizes_direction_changes() {
    let text = format!(
        "header\n{} \u{202e} {} {}",
        "λ".repeat(150),
        "🎉".repeat(120),
        "á".repeat(250)
    );
    let hit = rules::excerpt(&text, &regex::Regex::new("🎉+").unwrap(), text.as_bytes()).unwrap();
    assert_eq!(hit.line, 2);
    assert_eq!(hit.before.chars().count(), 49);
    assert!(!hit.before.contains('\u{202e}'));
    assert_eq!(hit.matched.chars().count(), 97);
    assert_eq!(hit.after.chars().count(), 97);
}

#[test]
fn traditional_content_toggle_keeps_name_or_text_semantics() {
    let dir = TempDir::new().unwrap();
    fs::write(dir.path().join("report.txt"), "not relevant").unwrap();
    fs::write(dir.path().join("notes.txt"), "REPORT goes here").unwrap();
    let (hits, _) = scan(request(&dir, "*report*", serde_json::Value::Null));
    assert_eq!(hits.len(), 2);
    assert_eq!(hits[0].hit.as_ref().unwrap().matched, "REPORT");
    assert!(hits[1].hit.is_none());
}

#[test]
fn large_text_search_is_explicit_and_checks_the_whole_snapshot() {
    let dir = TempDir::new().unwrap();
    let path = dir.path().join("archive.log");
    let mut raw = b"ordinary line\r\n".repeat(160_000);
    let before = raw.len();
    raw.extend_from_slice("📌 Event 1234: 花\ntrailer".as_bytes());
    fs::write(&path, &raw).unwrap();

    let (results, coverage) = scan(request(&dir, "*.log", json!({"text": "Event"})));
    assert!(results.is_empty());
    assert_eq!(coverage.content_skipped, 1);
    let options = request(
        &dir,
        "*.log",
        json!({"text": r"^📌 event \d+: 花$", "text_regex":true, "line_search": true}),
    );
    let (results, coverage) = scan(options.clone());
    assert_eq!(coverage.content_skipped, 0);
    assert_eq!(results.len(), 1);
    let hit = results[0].hit.as_ref().unwrap();
    assert_eq!(hit.line, 160_001);
    assert_eq!(hit.byte_offset as usize, before);
    assert_eq!(hit.byte_length as usize, "📌 Event 1234: 花".len());
    assert_eq!(hit.matched, "📌 Event 1234: 花");
    assert_eq!(hit.sha256, simplefile_core::checksum::sha256_bytes(&raw));
    raw.push(0);
    fs::write(path, raw).unwrap();
    let (results, coverage) = scan(options);
    assert!(
        results.is_empty(),
        "a binary tail must invalidate an early match"
    );
    assert_eq!(coverage.content_skipped, 1);
}

#[test]
fn line_search_handles_split_surrogates_mixed_breaks_and_both_byte_orders() {
    let dir = TempDir::new().unwrap();
    for encoding in ["utf8", "little", "big"] {
        let wide = encoding != "utf8";
        // End the first block partway through the emoji. End the second
        // precisely between CR and LF.
        let fill = if wide { 32766 } else { 65531 };
        let mut text = format!("\u{feff}{}🐝\n", "a".repeat(fill));
        let target = if wide { 65535 } else { 131071 };
        let used = if wide {
            text.encode_utf16().count()
        } else {
            text.len()
        };
        text.push_str(&"b".repeat(target - used));
        text.push_str("\r\nx\u{85}y\u{2028}z\u{2029}f\u{c}q\r☕ ");
        let offset = if wide {
            text.encode_utf16().count() * 2
        } else {
            text.len()
        };
        text.push_str("山🌲 End\nanother");
        let raw = match encoding {
            "little" => text.encode_utf16().flat_map(u16::to_le_bytes).collect(),
            "big" => text.encode_utf16().flat_map(u16::to_be_bytes).collect(),
            _ => text.into_bytes(),
        };
        let name = format!("{encoding}.txt");
        fs::write(dir.path().join(&name), &raw).unwrap();
        let (results, coverage) = scan(request(
            &dir,
            &name,
            json!({"text":"山🌲", "line_search":true}),
        ));
        assert_eq!(coverage.content_skipped, 0, "{name}");
        let hit = results[0].hit.as_ref().unwrap();
        assert_eq!(hit.line, 8, "{name}");
        assert_eq!(hit.before, "☕ ");
        assert_eq!(hit.after, " End");
        assert_eq!(hit.byte_offset as usize, offset, "{name}");
        assert_eq!(hit.byte_length, if wide { 6 } else { 7 });
        assert_eq!(hit.sha256, simplefile_core::checksum::sha256_bytes(&raw));
    }
}

#[test]
fn full_text_mode_preserves_multiline_matching_and_line_mode_has_strict_limits() {
    let dir = TempDir::new().unwrap();
    fs::write(dir.path().join("normal.txt"), "before\nmatch\nend").unwrap();
    let terms = json!({"text": r"before\s+match", "text_regex": true});
    assert_eq!(scan(request(&dir, "*.txt", terms.clone())).0.len(), 1);
    let mut line_terms = terms;
    line_terms["line_search"] = json!(true);
    assert!(scan(request(&dir, "*.txt", line_terms)).0.is_empty());
    fs::write(dir.path().join("invalid.txt"), b"match\n\xFF").unwrap();
    fs::write(dir.path().join("odd.txt"), [0xff, 0xfe, b'a']).unwrap();
    fs::write(dir.path().join("surrogate.txt"), [0xfe, 0xff, 0xd8, 0]).unwrap();
    fs::write(dir.path().join("binary.txt"), b"match\0text").unwrap();
    let mut long = "match\n".to_owned();
    long.push_str(&"x".repeat(2 * 1024 * 1024 + 1));
    fs::write(dir.path().join("long.txt"), long).unwrap();
    let (results, coverage) = scan(request(
        &dir,
        "*.txt",
        json!({"text":"match", "line_search":true}),
    ));
    assert_eq!(coverage.content_skipped, 5);
    assert_eq!(results.len(), 1);
    assert_eq!(results[0].name, "normal.txt");
}

#[test]
fn both_content_modes_reject_changed_entries_before_reporting_a_match() {
    let dir = TempDir::new().unwrap();
    let path = dir.path().join("active.log");
    for line_search in [false, true] {
        let options = request(
            &dir,
            "*",
            json!({"text":"match", "line_search":line_search}),
        );
        let plan = rules::Plan::new(&options).unwrap();
        let cancel = Arc::new(AtomicBool::new(false));
        let mut coverage = SearchCoverage::default();
        fs::write(&path, "match").unwrap();
        let listed = fs::metadata(&path).unwrap();
        fs::write(&path, "match more").unwrap();
        assert!(content::read_hit(&path, &listed, &plan, &mut coverage, &cancel).is_none());
        let listed = fs::metadata(&path).unwrap();
        let stamp = listed.modified().unwrap() - Duration::from_secs(20);
        fs::write(&path, "match here").unwrap();
        fs::File::options()
            .write(true)
            .open(&path)
            .unwrap()
            .set_modified(stamp)
            .unwrap();
        assert!(content::read_hit(&path, &listed, &plan, &mut coverage, &cancel).is_none());
        assert_eq!(coverage.content_skipped, 2);
        let listed = fs::metadata(&path).unwrap();
        cancel.store(true, Ordering::Relaxed);
        assert!(content::read_hit(&path, &listed, &plan, &mut coverage, &cancel).is_none());
        assert_eq!(coverage.content_skipped, 2);
        assert_eq!(coverage.unreadable, 0);
        cancel.store(false, Ordering::Relaxed);
        assert!(content::read_hit(&path, &listed, &plan, &mut coverage, &cancel).is_some());
    }
}

#[test]
fn batch_literals_keep_word_boundaries_and_offsets_across_blocks() {
    let dir = TempDir::new().unwrap();
    let path = dir.path().join("text.log");
    for prefix in ["A\nB\rC\r\nD\u{c}", "A\u{85}B\u{2028}C\u{2029}D\r\n"] {
        let previous = format!("{}rematch\n", prefix.repeat(20_000));
        fs::write(&path, format!("{previous}MATCH\r\nsecond match")).unwrap();
        for regex in [false, true] {
            let options = request(
                &dir,
                "*",
                json!({"text":"match", "whole_words":true,
                "text_regex":regex, "line_search":true}),
            );
            let (rows, coverage) = scan(options);
            assert_eq!(coverage.content_skipped, 0);
            let hit = rows[0].hit.as_ref().unwrap();
            assert_eq!(hit.byte_offset as usize, previous.len());
            assert_eq!(hit.line, 80_002);
            assert_eq!(hit.matched, "MATCH");
            assert!(hit.before.is_empty() && hit.after.is_empty());
        }
    }
    fs::write(&path, "one\r\ntwo\nthree\u{2028}four").unwrap();
    for phrase in ["one\r\ntwo", "two\nthree", "three\u{2028}four"] {
        let options = request(&dir, "*", json!({"text":phrase, "line_search":true}));
        assert!(scan(options).0.is_empty());
    }
}

#[test]
fn a_match_can_cross_a_read_boundary_but_cancellation_stops_the_digest() {
    use std::io::Read;
    let flag = Arc::new(AtomicBool::new(false));
    let pattern = regex::Regex::new("needle").unwrap();
    let text = format!("{}needle\n{}", "x".repeat(65_534), "tail\n".repeat(32_000));
    let size = text.len() as u64;
    let mode = rules::LineMode::BatchLiteral;
    let hit = lines::search(text.as_bytes(), size, &pattern, mode, &flag).unwrap();
    let lines::Scan::Checked(Some(hit)) = hit else {
        panic!("expected a cross-block hit")
    };
    assert_eq!(hit.byte_offset, 65_534);
    assert_eq!(hit.line, 1);
    assert_eq!(
        hit.sha256,
        simplefile_core::checksum::sha256_bytes(text.as_bytes())
    );

    struct CancelReader<'a>(&'a [u8], &'a AtomicBool);
    impl Read for CancelReader<'_> {
        fn read(&mut self, bytes: &mut [u8]) -> std::io::Result<usize> {
            assert!(
                !self.1.swap(true, Ordering::Relaxed),
                "read again after cancellation"
            );
            self.0.read(bytes)
        }
    }
    let reader = CancelReader(text.as_bytes(), &flag);
    assert!(matches!(
        lines::search(reader, size, &pattern, mode, &flag).unwrap(),
        lines::Scan::Cancelled
    ));
}

#[test]
#[cfg(any(unix, windows))]
fn a_file_replaced_with_a_link_to_the_same_data_is_not_a_content_candidate() {
    let dir = TempDir::new().unwrap();
    let path = dir.path().join("current.log");
    let moved = dir.path().join("prior.log");
    fs::write(&path, "match here").unwrap();
    let listed = fs::metadata(&path).unwrap();
    fs::rename(&path, &moved).unwrap();
    #[cfg(windows)]
    if let Err(error) = std::os::windows::fs::symlink_file(&moved, &path) {
        if error.raw_os_error() == Some(1314) {
            return; // Creating links needs Developer Mode or the symlink privilege.
        }
        panic!("link creation failed: {error}");
    }
    #[cfg(unix)]
    std::os::unix::fs::symlink(&moved, &path).unwrap();
    for line_search in [false, true] {
        let options = request(
            &dir,
            "*",
            json!({"text":"match", "line_search":line_search}),
        );
        let plan = rules::Plan::new(&options).unwrap();
        let mut coverage = SearchCoverage::default();
        let hit = content::read_hit(&path, &listed, &plan, &mut coverage, &Arc::default());
        assert!(hit.is_none());
        assert_eq!(coverage.content_skipped + coverage.unreadable, 1);
    }
}
