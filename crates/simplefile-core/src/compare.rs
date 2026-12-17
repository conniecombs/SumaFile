use crate::utils::resolve_readable_path;
use serde::Serialize;
use std::fs;
use std::io::Read;
use std::path::Path;

const MAX_COMPARE_BYTES: u64 = 2 * 1024 * 1024;
const MAX_COMPARE_LINES: usize = 2_000;
const BINARY_ROW_BYTES: usize = 16;
const BINARY_READ_CHUNK: usize = 64 * 1024;
const MAX_BINARY_DIFF_ROWS: usize = 128;

#[derive(Debug, Serialize)]
pub struct DiffRow {
    pub kind: String,
    pub left_line: Option<usize>,
    pub right_line: Option<usize>,
    pub left_text: Option<String>,
    pub right_text: Option<String>,
}

#[derive(Debug, Serialize)]
pub struct BinaryDiffRow {
    pub offset: u64,
    pub left_hex: String,
    pub right_hex: String,
    pub left_ascii: String,
    pub right_ascii: String,
    pub different: bool,
}

#[derive(Debug, Serialize)]
pub struct FileComparison {
    pub left_path: String,
    pub right_path: String,
    pub left_name: String,
    pub right_name: String,
    pub left_size: u64,
    pub right_size: u64,
    pub identical: bool,
    pub added: usize,
    pub removed: usize,
    pub changed: usize,
    pub comparison_type: String,
    pub compared_bytes: Option<u64>,
    pub different_bytes: Option<u64>,
    pub first_difference: Option<u64>,
    pub binary_rows_truncated: bool,
    pub rows: Vec<DiffRow>,
    pub binary_rows: Vec<BinaryDiffRow>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum DiffOp {
    Equal(usize, usize),
    Delete(usize),
    Insert(usize),
}

enum CompareInput {
    Text { text: String, size: u64 },
    Binary,
}

#[derive(Default)]
struct BinaryScan {
    changed_bytes: u64,
    added_bytes: u64,
    removed_bytes: u64,
    first_difference: Option<u64>,
    row_offsets: Vec<u64>,
    samples: Vec<BinaryDiffRow>,
    rows_truncated: bool,
}

pub fn compare_files(path_a: String, path_b: String) -> Result<FileComparison, String> {
    let left_path = resolve_readable_path(&path_a)?;
    let right_path = resolve_readable_path(&path_b)?;

    let left = read_compare_input(&left_path)?;
    let right = read_compare_input(&right_path)?;

    let (
        CompareInput::Text {
            text: left_text,
            size: left_size,
        },
        CompareInput::Text {
            text: right_text,
            size: right_size,
        },
    ) = (&left, &right)
    else {
        return compare_binary_files(path_a, path_b, &left_path, &right_path);
    };

    let Some(left_lines) = split_lines(left_text) else {
        return compare_binary_files(path_a, path_b, &left_path, &right_path);
    };
    let Some(right_lines) = split_lines(right_text) else {
        return compare_binary_files(path_a, path_b, &left_path, &right_path);
    };

    let ops = build_diff_ops(&left_lines, &right_lines);
    let (rows, added, removed, changed) = build_rows(&ops, &left_lines, &right_lines);

    Ok(FileComparison {
        left_path: path_a,
        right_path: path_b,
        left_name: file_name(&left_path),
        right_name: file_name(&right_path),
        left_size: *left_size,
        right_size: *right_size,
        // Lines are compared without their endings. Files whose lines are the
        // same can still differ, in their line endings, a final newline or
        // their encoding: identical is for files that are the same.
        identical: added == 0
            && removed == 0
            && changed == 0
            && left_size == right_size
            && left_text == right_text,
        added,
        removed,
        changed,
        comparison_type: "text".to_string(),
        compared_bytes: None,
        different_bytes: None,
        first_difference: None,
        binary_rows_truncated: false,
        rows,
        binary_rows: Vec::new(),
    })
}

fn read_compare_input(path: &Path) -> Result<CompareInput, String> {
    let metadata = fs::metadata(path).map_err(|e| format!("Failed to read metadata: {e}"))?;
    if metadata.is_dir() {
        return Err("File comparison is available for files, not folders.".to_string());
    }
    if metadata.len() > MAX_COMPARE_BYTES {
        return Ok(CompareInput::Binary);
    }

    // A writer may have grown a file since the metadata check.
    let mut bytes = Vec::with_capacity(metadata.len() as usize);
    fs::File::open(path)
        .and_then(|file| file.take(MAX_COMPARE_BYTES + 1).read_to_end(&mut bytes))
        .map_err(|e| format!("Failed to read file: {e}"))?;
    if bytes.len() as u64 > MAX_COMPARE_BYTES || crate::native_accel::contains_zero_byte(&bytes) {
        return Ok(CompareInput::Binary);
    }

    match String::from_utf8(bytes) {
        Ok(text) => Ok(CompareInput::Text {
            size: text.len() as u64,
            text,
        }),
        Err(_) => Ok(CompareInput::Binary),
    }
}

fn split_lines(text: &str) -> Option<Vec<&str>> {
    let lines: Vec<_> = text
        .lines()
        .take(MAX_COMPARE_LINES + 1)
        .map(|line| line.trim_end_matches('\r'))
        .collect();
    (lines.len() <= MAX_COMPARE_LINES).then_some(lines)
}

fn file_name(path: &Path) -> String {
    path.file_name().map_or_else(
        || path.to_string_lossy().to_string(),
        |name| name.to_string_lossy().to_string(),
    )
}

fn build_diff_ops(left: &[&str], right: &[&str]) -> Vec<DiffOp> {
    let left_len = left.len();
    let right_len = right.len();
    let width = right_len + 1;
    // LCS lengths never exceed MAX_COMPARE_LINES, so u16 cells cut the table
    // from 32 MB to 8 MB for two 2000-line files.
    let mut table = vec![0u16; (left_len + 1) * width];

    for i in (0..left_len).rev() {
        for j in (0..right_len).rev() {
            let idx = i * width + j;
            table[idx] = if left[i] == right[j] {
                1 + table[(i + 1) * width + j + 1]
            } else {
                table[(i + 1) * width + j].max(table[i * width + j + 1])
            };
        }
    }

    let mut ops = Vec::new();
    let mut i = 0usize;
    let mut j = 0usize;
    while i < left_len && j < right_len {
        if left[i] == right[j] {
            ops.push(DiffOp::Equal(i, j));
            i += 1;
            j += 1;
        } else if table[(i + 1) * width + j] >= table[i * width + j + 1] {
            ops.push(DiffOp::Delete(i));
            i += 1;
        } else {
            ops.push(DiffOp::Insert(j));
            j += 1;
        }
    }

    while i < left_len {
        ops.push(DiffOp::Delete(i));
        i += 1;
    }
    while j < right_len {
        ops.push(DiffOp::Insert(j));
        j += 1;
    }

    ops
}

fn build_rows(
    ops: &[DiffOp],
    left: &[&str],
    right: &[&str],
) -> (Vec<DiffRow>, usize, usize, usize) {
    let mut rows = Vec::new();
    let mut added = 0usize;
    let mut removed = 0usize;
    let mut changed = 0usize;
    let mut index = 0usize;

    while index < ops.len() {
        match ops[index] {
            DiffOp::Equal(left_idx, right_idx) => {
                rows.push(DiffRow {
                    kind: "equal".to_string(),
                    left_line: Some(left_idx + 1),
                    right_line: Some(right_idx + 1),
                    left_text: Some(left[left_idx].to_owned()),
                    right_text: Some(right[right_idx].to_owned()),
                });
                index += 1;
            }
            DiffOp::Delete(_) | DiffOp::Insert(_) => {
                let mut deletes = Vec::new();
                let mut inserts = Vec::new();

                while index < ops.len() {
                    match ops[index] {
                        DiffOp::Delete(left_idx) => deletes.push(left_idx),
                        DiffOp::Insert(right_idx) => inserts.push(right_idx),
                        DiffOp::Equal(_, _) => break,
                    }
                    index += 1;
                }

                let row_count = deletes.len().max(inserts.len());
                for offset in 0..row_count {
                    match (deletes.get(offset), inserts.get(offset)) {
                        (Some(&left_idx), Some(&right_idx)) => {
                            changed += 1;
                            rows.push(DiffRow {
                                kind: "modified".to_string(),
                                left_line: Some(left_idx + 1),
                                right_line: Some(right_idx + 1),
                                left_text: Some(left[left_idx].to_owned()),
                                right_text: Some(right[right_idx].to_owned()),
                            });
                        }
                        (Some(&left_idx), None) => {
                            removed += 1;
                            rows.push(DiffRow {
                                kind: "removed".to_string(),
                                left_line: Some(left_idx + 1),
                                right_line: None,
                                left_text: Some(left[left_idx].to_owned()),
                                right_text: None,
                            });
                        }
                        (None, Some(&right_idx)) => {
                            added += 1;
                            rows.push(DiffRow {
                                kind: "added".to_string(),
                                left_line: None,
                                right_line: Some(right_idx + 1),
                                left_text: None,
                                right_text: Some(right[right_idx].to_owned()),
                            });
                        }
                        (None, None) => {}
                    }
                }
            }
        }
    }

    (rows, added, removed, changed)
}

fn compare_binary_files(
    left_display_path: String,
    right_display_path: String,
    left_path: &Path,
    right_path: &Path,
) -> Result<FileComparison, String> {
    let left_size = binary_file_size(left_path)?;
    let right_size = binary_file_size(right_path)?;
    let scan = scan_binary_differences(left_path, right_path)?;
    let different_bytes = scan.changed_bytes + scan.added_bytes + scan.removed_bytes;
    Ok(FileComparison {
        left_path: left_display_path,
        right_path: right_display_path,
        left_name: file_name(left_path),
        right_name: file_name(right_path),
        left_size,
        right_size,
        identical: different_bytes == 0,
        added: cap_legacy_count(scan.added_bytes),
        removed: cap_legacy_count(scan.removed_bytes),
        changed: cap_legacy_count(scan.changed_bytes),
        comparison_type: "binary".to_string(),
        compared_bytes: Some(left_size.max(right_size)),
        different_bytes: Some(different_bytes),
        first_difference: scan.first_difference,
        binary_rows_truncated: scan.rows_truncated,
        rows: Vec::new(),
        binary_rows: scan.samples,
    })
}

fn binary_file_size(path: &Path) -> Result<u64, String> {
    let metadata = fs::metadata(path).map_err(|e| format!("Failed to read metadata: {e}"))?;
    if metadata.is_dir() {
        return Err("File comparison is available for files, not folders.".to_string());
    }

    Ok(metadata.len())
}

fn scan_binary_differences(left_path: &Path, right_path: &Path) -> Result<BinaryScan, String> {
    let mut left_file =
        fs::File::open(left_path).map_err(|e| format!("Failed to read left file: {e}"))?;
    let mut right_file =
        fs::File::open(right_path).map_err(|e| format!("Failed to read right file: {e}"))?;
    let mut left = vec![0u8; BINARY_READ_CHUNK];
    let mut right = vec![0u8; BINARY_READ_CHUNK];
    let mut offset = 0u64;
    let mut scan = BinaryScan::default();

    loop {
        let left_read = read_full_chunk(&mut left_file, &mut left)
            .map_err(|e| format!("Failed to read left file: {e}"))?;
        let right_read = read_full_chunk(&mut right_file, &mut right)
            .map_err(|e| format!("Failed to read right file: {e}"))?;
        if left_read == 0 && right_read == 0 {
            break;
        }

        let previous_rows = scan.row_offsets.len();
        let common = left_read.min(right_read);
        if left[..common] != right[..common] {
            if scan.rows_truncated {
                // Every row that is shown has been found, and the first
                // difference with them: what is left is counting, which
                // takes the bytes many at a time.
                scan.changed_bytes += differing_bytes(&left[..common], &right[..common]);
            } else {
                for index in 0..common {
                    if left[index] != right[index] {
                        scan.changed_bytes += 1;
                        record_binary_difference(&mut scan, offset + index as u64);
                    }
                }
            }
        }

        // What one file has more than the other differs in every byte.
        let longer = left_read.max(right_read);
        if longer > common {
            if left_read > common {
                scan.removed_bytes += (left_read - common) as u64;
            } else {
                scan.added_bytes += (right_read - common) as u64;
            }
            record_binary_differences(&mut scan, offset + common as u64, offset + longer as u64);
        }

        // The chunk is a whole number of rows; only its final row can be short.
        // Format each newly discovered row directly from these buffers before
        // they are reused. No reopen/seek, and the samples describe the counted bytes.
        const _: () = assert!(BINARY_READ_CHUNK.is_multiple_of(BINARY_ROW_BYTES));
        for &row_offset in &scan.row_offsets[previous_rows..] {
            let start = (row_offset - offset) as usize;
            let end = start + BINARY_ROW_BYTES;
            let a = &left[start.min(left_read)..end.min(left_read)];
            let b = &right[start.min(right_read)..end.min(right_read)];
            scan.samples.push(BinaryDiffRow {
                offset: row_offset,
                left_hex: format_hex_row(a),
                right_hex: format_hex_row(b),
                left_ascii: format_ascii_row(a),
                right_ascii: format_ascii_row(b),
                different: a != b,
            });
        }
        offset += longer as u64;
    }

    Ok(scan)
}

fn read_full_chunk(file: &mut fs::File, buffer: &mut [u8]) -> std::io::Result<usize> {
    let mut filled = 0usize;
    while filled < buffer.len() {
        let read = file.read(&mut buffer[filled..])?;
        if read == 0 {
            break;
        }

        filled += read;
    }

    Ok(filled)
}

/// How many bytes of two pieces of one length differ.
fn differing_bytes(left: &[u8], right: &[u8]) -> u64 {
    left.iter()
        .zip(right)
        .filter(|(left, right)| left != right)
        .count() as u64
}

/// Records that every byte from `from` up to `to` differs: a row at a time,
/// and no further than the rows that are shown.
fn record_binary_differences(scan: &mut BinaryScan, from: u64, to: u64) {
    let row = BINARY_ROW_BYTES as u64;
    let mut offset = from;
    while offset < to {
        record_binary_difference(scan, offset);
        if scan.rows_truncated {
            return;
        }
        offset = offset - offset % row + row;
    }
}

fn record_binary_difference(scan: &mut BinaryScan, offset: u64) {
    scan.first_difference.get_or_insert(offset);
    // Called once per differing byte, so everything here must be O(1): offsets
    // arrive in increasing order, and once the row cap is hit nothing more is
    // recorded.
    if scan.rows_truncated {
        return;
    }
    let row_offset = offset - (offset % BINARY_ROW_BYTES as u64);
    if scan.row_offsets.last() == Some(&row_offset) {
        return;
    }
    if scan.row_offsets.len() >= MAX_BINARY_DIFF_ROWS {
        scan.rows_truncated = true;
        return;
    }
    scan.row_offsets.push(row_offset);
}

fn format_hex_row(bytes: &[u8]) -> String {
    let mut values = Vec::with_capacity(BINARY_ROW_BYTES);
    for index in 0..BINARY_ROW_BYTES {
        if let Some(byte) = bytes.get(index) {
            values.push(format!("{byte:02X}"));
        } else {
            values.push("  ".to_string());
        }
    }

    values.join(" ")
}

fn format_ascii_row(bytes: &[u8]) -> String {
    let mut text = String::with_capacity(BINARY_ROW_BYTES);
    for byte in bytes {
        let value = if byte.is_ascii_graphic() || *byte == b' ' {
            *byte as char
        } else {
            '.'
        };
        text.push(value);
    }

    while text.len() < BINARY_ROW_BYTES {
        text.push(' ');
    }

    text
}

fn cap_legacy_count(value: u64) -> usize {
    value.min(i32::MAX as u64) as usize
}

#[cfg(test)]
mod tests {
    use super::{build_diff_ops, build_rows, compare_files, MAX_COMPARE_BYTES};
    use std::fs;
    use std::path::PathBuf;
    use std::time::{SystemTime, UNIX_EPOCH};

    /// A source of numbers that is the same on every run.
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
    }

    /// What a comparison of two files in bytes has to find, worked out one
    /// byte at a time: how many bytes differ where both files have one, how
    /// many one file has more than the other, where the first difference
    /// is, and the rows of sixteen bytes that hold a difference, of which
    /// the first 128 are shown.
    fn bytes_compared_one_by_one(
        left: &[u8],
        right: &[u8],
    ) -> (u64, u64, u64, Option<u64>, Vec<u64>, bool) {
        let common = left.len().min(right.len());
        let mut changed = 0u64;
        let mut first = None;
        let mut rows: Vec<u64> = Vec::new();
        let mut note = |index: usize, first: &mut Option<u64>| {
            first.get_or_insert(index as u64);
            let row = (index - index % super::BINARY_ROW_BYTES) as u64;
            if rows.last() != Some(&row) {
                rows.push(row);
            }
        };
        for index in 0..common {
            if left[index] != right[index] {
                changed += 1;
                note(index, &mut first);
            }
        }
        for index in common..left.len().max(right.len()) {
            note(index, &mut first);
        }
        let truncated = rows.len() > super::MAX_BINARY_DIFF_ROWS;
        rows.truncate(super::MAX_BINARY_DIFF_ROWS);
        (
            changed,
            right.len().saturating_sub(common) as u64,
            left.len().saturating_sub(common) as u64,
            first,
            rows,
            truncated,
        )
    }

    /// Files are compared a block of 64 KiB at a time, and once the rows
    /// that are shown have been found the rest is only counted. Whatever
    /// the sizes of the two files, wherever they differ and however much,
    /// the result is the one a comparison of every byte gives.
    #[test]
    fn a_comparison_in_blocks_finds_what_a_comparison_of_every_byte_finds() {
        let block = super::BINARY_READ_CHUNK;
        let sizes = [0, 1, 15, 16, 17, block - 1, block, block + 1, 3 * block + 5];
        let left_path = unique_temp_path("blocks_left.bin");
        let right_path = unique_temp_path("blocks_right.bin");
        for case in 0..crate::made_up::cases(120) {
            let mut random = Seeded(case);
            let left_len = sizes[random.below(sizes.len())];
            // Two files of one size more often than not: that is where bytes are compared.
            let right_len = if random.below(3) == 0 {
                sizes[random.below(sizes.len())]
            } else {
                left_len
            };
            let left: Vec<u8> = (0..left_len).map(|_| random.next() as u8).collect();
            let mut right: Vec<u8> = left.iter().copied().take(right_len).collect();
            right.resize(right_len, 0x5a);
            // Nothing changed, one byte, a byte here and there, every byte, or a run of them.
            match random.below(5) {
                0 => {}
                1 if right_len > 0 => {
                    let at = random.below(right_len);
                    right[at] ^= 0xff;
                }
                2 => {
                    let step = 1 + random.below(5000);
                    for byte in right.iter_mut().step_by(step) {
                        *byte ^= 1;
                    }
                }
                3 => {
                    for byte in right.iter_mut() {
                        *byte ^= 0x80;
                    }
                }
                _ if right_len > 0 => {
                    let from = random.below(right_len);
                    let to = (from + 1 + random.below(2 * block)).min(right_len);
                    for byte in &mut right[from..to] {
                        *byte = byte.wrapping_add(1);
                    }
                }
                _ => {}
            }
            fs::write(&left_path, &left).unwrap();
            fs::write(&right_path, &right).unwrap();

            let scan = super::scan_binary_differences(&left_path, &right_path).unwrap();

            assert_eq!(
                (
                    scan.changed_bytes,
                    scan.added_bytes,
                    scan.removed_bytes,
                    scan.first_difference,
                    scan.row_offsets,
                    scan.rows_truncated,
                ),
                bytes_compared_one_by_one(&left, &right),
                "case {case}: {left_len} and {right_len} bytes"
            );
        }
        // Every pair of small sizes: what one file has more than the other
        // begins and ends anywhere in a row.
        let small = [0usize, 1, 15, 16, 17, 31, 33, 47, 2100];
        for left_len in small {
            for right_len in small {
                let left = vec![3u8; left_len];
                let right = vec![3u8; right_len];
                fs::write(&left_path, &left).unwrap();
                fs::write(&right_path, &right).unwrap();
                let scan = super::scan_binary_differences(&left_path, &right_path).unwrap();
                assert_eq!(
                    (
                        scan.changed_bytes,
                        scan.added_bytes,
                        scan.removed_bytes,
                        scan.first_difference,
                        scan.row_offsets,
                        scan.rows_truncated,
                    ),
                    bytes_compared_one_by_one(&left, &right),
                    "{left_len} and {right_len} bytes"
                );
            }
        }
        let _ = fs::remove_file(left_path);
        let _ = fs::remove_file(right_path);
    }

    fn unique_temp_path(name: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        std::env::temp_dir().join(format!("simplefile_compare_test_{}_{}", name, nanos))
    }

    #[test]
    fn pairs_adjacent_delete_and_insert_as_modified() {
        let left = ["alpha", "bravo", "charlie"];
        let right = ["alpha", "beta", "charlie"];
        let ops = build_diff_ops(&left, &right);
        let (rows, added, removed, changed) = build_rows(&ops, &left, &right);

        assert_eq!(added, 0);
        assert_eq!(removed, 0);
        assert_eq!(changed, 1);
        assert_eq!(rows[1].kind, "modified");
        assert_eq!(rows[1].left_text.as_deref(), Some("bravo"));
        assert_eq!(rows[1].right_text.as_deref(), Some("beta"));
    }

    #[test]
    fn records_unpaired_inserts_and_deletes() {
        let left = ["alpha", "bravo", "charlie"];
        let right = ["alpha", "charlie", "delta"];
        let ops = build_diff_ops(&left, &right);
        let (rows, added, removed, changed) = build_rows(&ops, &left, &right);

        assert_eq!(added, 1);
        assert_eq!(removed, 1);
        assert_eq!(changed, 0);
        assert!(rows.iter().any(|row| row.kind == "removed"));
        assert!(rows.iter().any(|row| row.kind == "added"));
    }

    /// Lines are compared without their endings, so two files whose lines
    /// are the same may still differ: in their line endings, or in a last
    /// line that ends or does not. Such files were called identical.
    #[test]
    fn files_that_differ_only_in_line_endings_or_a_last_newline_are_not_identical() {
        for (name, left_bytes, right_bytes) in [
            (
                "endings",
                &b"alpha\r\nbravo\r\n"[..],
                &b"alpha\nbravo\n"[..],
            ),
            ("last-newline", &b"alpha\nbravo"[..], &b"alpha\nbravo\n"[..]),
        ] {
            let left = unique_temp_path(&format!("left-{name}"));
            let right = unique_temp_path(&format!("right-{name}"));
            fs::write(&left, left_bytes).unwrap();
            fs::write(&right, right_bytes).unwrap();

            let comparison = compare_files(
                left.to_string_lossy().to_string(),
                right.to_string_lossy().to_string(),
            )
            .unwrap();

            assert_eq!(comparison.comparison_type, "text", "{name}");
            assert_eq!(
                (comparison.added, comparison.removed, comparison.changed),
                (0, 0, 0),
                "{name}: the lines are the same"
            );
            assert!(!comparison.identical, "{name}");

            let _ = fs::remove_file(left);
            let _ = fs::remove_file(right);
        }
    }

    #[test]
    fn the_same_text_twice_is_identical() {
        let left = unique_temp_path("left-same");
        let right = unique_temp_path("right-same");
        fs::write(&left, b"alpha\r\nbravo\n").unwrap();
        fs::write(&right, b"alpha\r\nbravo\n").unwrap();

        let comparison = compare_files(
            left.to_string_lossy().to_string(),
            right.to_string_lossy().to_string(),
        )
        .unwrap();

        assert!(comparison.identical);
        let _ = fs::remove_file(left);
        let _ = fs::remove_file(right);
    }

    #[test]
    fn compare_files_keeps_text_diff_for_utf8_text() {
        let left = unique_temp_path("left-text");
        let right = unique_temp_path("right-text");
        fs::write(&left, b"alpha\nbravo\n").unwrap();
        fs::write(&right, b"alpha\nbeta\n").unwrap();

        let comparison = compare_files(
            left.to_string_lossy().to_string(),
            right.to_string_lossy().to_string(),
        )
        .unwrap();

        assert_eq!(comparison.comparison_type, "text");
        assert_eq!(comparison.changed, 1);
        assert_eq!(comparison.different_bytes, None);
        assert!(comparison.binary_rows.is_empty());

        let _ = fs::remove_file(left);
        let _ = fs::remove_file(right);
    }

    #[test]
    fn compare_files_returns_binary_hex_rows_for_binary_inputs() {
        let left = unique_temp_path("left-binary");
        let right = unique_temp_path("right-binary");
        let left_bytes: Vec<u8> = (0u8..32).collect();
        let mut right_bytes = left_bytes.clone();
        right_bytes[5] = 0xFF;
        fs::write(&left, &left_bytes).unwrap();
        fs::write(&right, &right_bytes).unwrap();

        let comparison = compare_files(
            left.to_string_lossy().to_string(),
            right.to_string_lossy().to_string(),
        )
        .unwrap();

        assert_eq!(comparison.comparison_type, "binary");
        assert!(!comparison.identical);
        assert_eq!(comparison.first_difference, Some(5));
        assert_eq!(comparison.different_bytes, Some(1));
        assert_eq!(comparison.changed, 1);
        assert_eq!(comparison.added, 0);
        assert_eq!(comparison.removed, 0);
        assert!(comparison.rows.is_empty());
        assert_eq!(comparison.binary_rows.len(), 1);
        assert_eq!(comparison.binary_rows[0].offset, 0);
        assert!(comparison.binary_rows[0]
            .left_hex
            .starts_with("00 01 02 03 04 05"));
        assert!(comparison.binary_rows[0]
            .right_hex
            .starts_with("00 01 02 03 04 FF"));

        let _ = fs::remove_file(left);
        let _ = fs::remove_file(right);
    }

    #[test]
    fn compare_files_reports_binary_size_differences() {
        let left = unique_temp_path("left-short-binary");
        let right = unique_temp_path("right-long-binary");
        fs::write(&left, [0, 1]).unwrap();
        fs::write(&right, [0, 1, 2, 3]).unwrap();

        let comparison = compare_files(
            left.to_string_lossy().to_string(),
            right.to_string_lossy().to_string(),
        )
        .unwrap();

        assert_eq!(comparison.comparison_type, "binary");
        assert_eq!(comparison.first_difference, Some(2));
        assert_eq!(comparison.different_bytes, Some(2));
        assert_eq!(comparison.added, 2);
        assert_eq!(comparison.removed, 0);
        assert_eq!(comparison.changed, 0);
        assert_eq!(comparison.binary_rows[0].offset, 0);

        let _ = fs::remove_file(left);
        let _ = fs::remove_file(right);
    }

    #[test]
    fn the_line_limit_stops_the_text_path_early_and_preserves_exact_equality() {
        let left = unique_temp_path("limit-left");
        let right = unique_temp_path("limit-right");
        for (count, mode) in [
            (2_000, "text"),
            (2_001, "binary"),
            (MAX_COMPARE_BYTES as usize, "binary"),
        ] {
            let text = "\n".repeat(count);
            assert_eq!(super::split_lines(&text).is_some(), mode == "text");
            fs::write(&left, &text).unwrap();
            fs::write(&right, &text).unwrap();
            let result =
                compare_files(left.display().to_string(), right.display().to_string()).unwrap();
            assert_eq!(result.comparison_type, mode);
            assert!(result.identical);
        }
        let _ = fs::remove_file(left);
        let _ = fs::remove_file(right);
    }

    #[test]
    fn samples_come_from_the_counted_chunk_and_stop_at_128_rows() {
        let left = unique_temp_path("samples-left");
        let right = unique_temp_path("samples-right");
        let offset = super::BINARY_READ_CHUNK;
        let mut data = vec![0; offset + 1];
        fs::write(&left, &data).unwrap();
        data[offset] = 0x41;
        data.resize(offset + 129 * 16, 0x42);
        fs::write(&right, &data).unwrap();
        let scan = super::scan_binary_differences(&left, &right).unwrap();
        fs::remove_file(&left).unwrap();
        fs::remove_file(&right).unwrap();
        assert_eq!(scan.samples.len(), 128);
        assert_eq!(scan.changed_bytes, 1);
        assert_eq!(scan.added_bytes, 129 * 16 - 1);
        assert!(scan.rows_truncated);
        assert_eq!(scan.samples[0].offset, offset as u64);
        assert_eq!(scan.samples[0].left_hex.trim(), "00");
        assert!(scan.samples[0].right_hex.starts_with("41 42"));
        assert!(scan.samples[127].left_hex.trim().is_empty());
        assert_eq!(scan.samples[127].right_ascii, "BBBBBBBBBBBBBBBB");
    }

    #[test]
    fn compare_files_falls_back_to_binary_for_oversized_text() {
        let left = unique_temp_path("left-large-text");
        let right = unique_temp_path("right-large-text");
        let left_bytes = vec![b'a'; MAX_COMPARE_BYTES as usize + 1];
        let mut right_bytes = left_bytes.clone();
        right_bytes[MAX_COMPARE_BYTES as usize] = b'b';
        fs::write(&left, &left_bytes).unwrap();
        fs::write(&right, &right_bytes).unwrap();

        let comparison = compare_files(
            left.to_string_lossy().to_string(),
            right.to_string_lossy().to_string(),
        )
        .unwrap();

        assert_eq!(comparison.comparison_type, "binary");
        assert_eq!(comparison.first_difference, Some(MAX_COMPARE_BYTES));
        assert_eq!(comparison.different_bytes, Some(1));
        assert_eq!(
            comparison.binary_rows[0].offset,
            MAX_COMPARE_BYTES - (MAX_COMPARE_BYTES % 16)
        );

        let _ = fs::remove_file(left);
        let _ = fs::remove_file(right);
    }
}

#[cfg(test)]
mod binary_scan_tests {
    use super::{record_binary_difference, BinaryScan, BINARY_ROW_BYTES, MAX_BINARY_DIFF_ROWS};

    /// After the row cap is reached, recording another differing byte must be
    /// O(1): the scan visits every differing byte of multi-gigabyte files.
    #[test]
    fn recording_past_the_row_cap_is_constant_time() {
        let mut scan = BinaryScan::default();
        for row in 0..(MAX_BINARY_DIFF_ROWS as u64 + 1) {
            record_binary_difference(&mut scan, row * BINARY_ROW_BYTES as u64);
        }
        assert!(scan.rows_truncated);
        assert_eq!(scan.row_offsets.len(), MAX_BINARY_DIFF_ROWS);

        let started = std::time::Instant::now();
        let base = (MAX_BINARY_DIFF_ROWS as u64 + 2) * BINARY_ROW_BYTES as u64;
        for offset in 0..2_000_000u64 {
            record_binary_difference(&mut scan, base + offset);
        }
        assert!(
            started.elapsed() < std::time::Duration::from_millis(400),
            "2M records took {:?}",
            started.elapsed()
        );
    }
}
