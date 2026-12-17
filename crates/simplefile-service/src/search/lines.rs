//! Opt-in line search for large logs. The snapshot is hashed and validated
//! to the end, including bytes after the first hit. No full-file buffer.
use super::{is_cancelled, rules, rules::LineMode};
use regex::Regex;
use simplefile_core::{checksum::SnapshotHash, models::ContentHit};
use std::io::{self, Read};
use std::sync::atomic::AtomicBool;
use std::sync::Arc;

pub(super) const MAX_BYTES: u64 = 256 * 1024 * 1024;
const LINE_LIMIT: usize = 2 * 1024 * 1024;
const BLOCK: usize = 64 * 1024;
// A complete line contained in a single block (including carried bytes)
// is always within the limit. Only lines spanning blocks need a count.
const _: () = assert!(BLOCK + 4 <= LINE_LIMIT);

#[derive(Clone, Copy)]
enum Encoding {
    Utf8,
    Utf16(fn([u8; 2]) -> u16),
}

impl Encoding {
    fn detect(data: &[u8]) -> (Self, usize) {
        match data {
            [0xff, 0xfe, ..] => (Self::Utf16(u16::from_le_bytes), 2),
            [0xfe, 0xff, ..] => (Self::Utf16(u16::from_be_bytes), 2),
            [0xef, 0xbb, 0xbf, ..] => (Self::Utf8, 3),
            _ => (Self::Utf8, 0),
        }
    }

    fn bytes(self, text: &str) -> usize {
        match self {
            Self::Utf8 => text.len(),
            Self::Utf16(_) => text.encode_utf16().count() * 2,
        }
    }

    // Carry a partial final code point into the next read. Reject invalid
    // sequences, including an unmatched high surrogate on the last block.
    fn decode<'a>(
        self,
        data: &'a [u8],
        last: bool,
        decoded: &'a mut String,
    ) -> Option<(&'a str, usize)> {
        match self {
            Self::Utf8 => match std::str::from_utf8(data) {
                Ok(text) => Some((text, 0)),
                Err(err) if !last && err.error_len().is_none() => {
                    let end = err.valid_up_to();
                    let text = std::str::from_utf8(&data[..end]).ok()?;
                    Some((text, data.len() - end))
                }
                _ => None,
            },
            Self::Utf16(decode) => {
                let (pairs, rest) = data.as_chunks::<2>();
                if !rest.is_empty() {
                    return None;
                }
                let carry = usize::from(
                    !last
                        && pairs
                            .last()
                            .is_some_and(|&unit| matches!(decode(unit), 0xd800..=0xdbff)),
                );
                let units = pairs[..pairs.len() - carry].iter().copied().map(decode);
                decoded.clear();
                decoded.reserve(pairs.len());
                for ch in char::decode_utf16(units) {
                    decoded.push(ch.ok()?);
                }
                Some((decoded, carry * 2))
            }
        }
    }
}

/// Whole-file searches use the same BOM and malformed-input rules.
pub(super) fn decode_complete<'a>(bytes: &'a [u8], decoded: &'a mut String) -> Option<&'a str> {
    let (encoding, bom) = Encoding::detect(bytes);
    let (text, _) = encoding.decode(&bytes[bom..], true, decoded)?;
    Some(text)
}

#[derive(Default)]
struct Lines {
    current: String,
    width: usize,
    start: usize,
    number: u32,
    after_cr: bool,
    first: Option<ContentHit>,
}

impl Lines {
    fn append(&mut self, part: &str, encoding: Encoding) -> bool {
        if !part.is_empty() {
            self.after_cr = false;
            self.width += encoding.bytes(part);
            if self.width > LINE_LIMIT {
                return false;
            }
            if self.first.is_none() {
                self.current.push_str(part);
            }
        }
        true
    }

    fn finish_line(&mut self, pattern: &Regex, encoding: Encoding) {
        if self.first.is_none() && !self.current.is_empty() {
            self.first = rules::excerpt_at(
                &self.current,
                pattern,
                matches!(encoding, Encoding::Utf16(_)),
                self.start,
                self.number,
            );
        }
        self.current.clear();
        self.start += self.width;
        self.width = 0;
        self.number += 1;
    }

    fn accept(&mut self, text: &str, pattern: &Regex, encoding: Encoding, mode: LineMode) -> bool {
        if text.contains('\0') {
            return false;
        }
        let Some((last, delimiter)) = text.rmatch_indices(rules::line_break).next() else {
            return self.append(text, encoding);
        };
        let (mut complete, tail) = text.split_at(last + delimiter.len());
        if self.width != 0 {
            // Finish a line spanning two or more blocks exactly once.
            let (end, ch) = complete
                .match_indices(rules::line_break)
                .next()
                .expect("the last delimiter is included");
            if !self.append(&complete[..end], encoding) {
                return false;
            }
            self.finish_line(pattern, encoding);
            self.start += encoding.bytes(ch);
            self.after_cr = ch == "\r";
            complete = &complete[end + ch.len()..];
        }
        // A CR and LF can straddle the read boundary or the first line.
        if self.after_cr && complete.starts_with('\n') {
            self.start += encoding.bytes("\n");
            complete = &complete[1..];
        }
        if self.first.is_none() && !complete.is_empty() {
            self.complete_lines(complete, pattern, encoding, mode);
        }
        self.after_cr = delimiter == "\r";
        self.append(tail, encoding)
    }

    fn complete_lines(&mut self, text: &str, pattern: &Regex, encoding: Encoding, mode: LineMode) {
        let wide = matches!(encoding, Encoding::Utf16(_));
        if matches!(mode, LineMode::BatchLiteral) {
            // The query contains no separators. All boundaries between
            // lines are non-word characters, even in whole-word mode.
            self.first = rules::excerpt_at(text, pattern, wide, self.start, self.number);
            self.start += encoding.bytes(text);
            self.number += count_breaks(text);
            return;
        }
        // Anchors, word boundaries and multiline patterns have to
        // see exactly one line without a terminator.
        let mut begin = 0;
        for (i, ch) in text.match_indices(rules::line_break) {
            let part = &text[begin..i];
            if !part.is_empty() {
                self.first = rules::excerpt_at(part, pattern, wide, self.start, self.number);
                if self.first.is_some() {
                    break;
                }
            }
            if ch != "\n" || i == 0 || text.as_bytes()[i - 1] != b'\r' {
                self.number += 1;
            }
            let next = i + ch.len();
            self.start += encoding.bytes(&text[begin..next]);
            begin = next;
        }
    }
}

// Count CRLF once. For ASCII logs, the pairwise byte comparisons
// can be vectorized without decoding each character.
fn count_breaks(text: &str) -> u32 {
    if text.is_ascii() {
        let b = text.as_bytes();
        return u32::from(matches!(b.first(), Some(b'\r' | b'\n' | 0x0c)))
            + b.windows(2)
                .map(|p| {
                    u32::from(matches!(p[1], b'\r' | 0x0c) | ((p[1] == b'\n') & (p[0] != b'\r')))
                })
                .sum::<u32>();
    }
    text.char_indices()
        .filter(|&(i, ch)| {
            rules::line_break(ch) && (ch != '\n' || i == 0 || text.as_bytes()[i - 1] != b'\r')
        })
        .count() as u32
}

pub(super) enum Scan {
    Checked(Option<ContentHit>),
    Skipped,
    Cancelled,
}

pub(super) fn search(
    mut input: impl Read,
    size: u64,
    pattern: &Regex,
    mode: LineMode,
    cancel: &Arc<AtomicBool>,
) -> io::Result<Scan> {
    if size > MAX_BYTES {
        return Ok(Scan::Skipped);
    }
    let mut hash = SnapshotHash::default();
    let mut remaining = size as usize;
    let mut block = vec![0u8; remaining.min(BLOCK) + 4];
    let mut lines = Lines {
        number: 1,
        ..Default::default()
    };
    let mut encoding = Encoding::Utf8;
    let mut carry = 0;
    let mut decoded = String::new();
    while remaining != 0 {
        if is_cancelled(cancel) {
            return Ok(Scan::Cancelled);
        }
        let end = carry + remaining.min(BLOCK);
        input.read_exact(&mut block[carry..end])?;
        hash.update(&block[carry..end]);
        let mut bom = 0;
        if remaining == size as usize {
            (encoding, bom) = Encoding::detect(&block[..end]);
            lines.start = bom;
        }
        remaining -= end - carry;
        let Some((text, pending)) = encoding.decode(&block[bom..end], remaining == 0, &mut decoded)
        else {
            return Ok(Scan::Skipped);
        };
        if !lines.accept(text, pattern, encoding, mode) {
            return Ok(Scan::Skipped);
        }
        carry = pending;
        block.copy_within(end - carry..end, 0);
    }
    if is_cancelled(cancel) {
        return Ok(Scan::Cancelled);
    }
    lines.finish_line(pattern, encoding);
    if is_cancelled(cancel) {
        return Ok(Scan::Cancelled);
    }
    if let Some(hit) = &mut lines.first {
        hit.sha256 = hash.finish();
    }
    Ok(Scan::Checked(lines.first))
}
