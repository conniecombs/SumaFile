//! What Quick Look shows of a file that is a package of other files: the text
//! of a Word, PowerPoint or OpenDocument file, the first sheet of a workbook,
//! the names in an archive and the cover of an EPUB.
//!
//! Every reader here is bounded. A part of a package is read up to
//! [`MAX_PART_BYTES`] whatever its header declares, the text taken from it up
//! to [`MAX_TEXT_BYTES`], and a sheet up to [`MAX_ROWS`] rows of
//! [`MAX_COLUMNS`] cells, so a file made to be large costs a bounded read and
//! then shows its icon or a cut-off text. A file that is not what its name
//! says gives `None`, and the preview falls back to the file-type icon.

use base64::{engine::general_purpose, Engine as _};
use std::fs::File;
use std::io::{BufReader, Read, Seek};
use std::path::Path;
use zip::ZipArchive;

/// The most of one part of a package that is inflated.
const MAX_PART_BYTES: u64 = 8 * 1024 * 1024;
/// The most text a preview carries.
const MAX_TEXT_BYTES: usize = 256 * 1024;
/// The most rows and cells of a sheet that are shown.
const MAX_ROWS: usize = 200;
const MAX_COLUMNS: usize = 50;
/// The most shared strings of a workbook that are kept.
const MAX_SHARED_STRINGS: usize = 100_000;
/// The most slides whose text is read.
const MAX_SLIDES: usize = 200;
/// The most names of an archive that are listed.
const MAX_ARCHIVE_NAMES: usize = 500;
/// The largest cover picture that is passed on.
const MAX_COVER_BYTES: u64 = 4 * 1024 * 1024;
/// The largest tar (plain or compressed) whose names are listed. A tar has
/// no index: its names are found by reading, and inflating, all of it.
const MAX_TAR_BYTES: u64 = 64 * 1024 * 1024;

const CUT_OFF: &str = "\n\n[Preview cut off...]";

/// What was taken out of a file, named by the `encoding` the preview carries.
#[derive(Debug, PartialEq, Eq)]
pub(crate) enum Extracted {
    /// Plain text. `encoding` is [`ENCODING_TEXT`].
    Text(String),
    /// A table as CSV. `encoding` is [`ENCODING_CSV`].
    Csv(String),
    /// A picture as base64. `encoding` is [`ENCODING_IMAGE`].
    Image(String),
}

pub const ENCODING_TEXT: &str = "extracted-text";
pub const ENCODING_CSV: &str = "extracted-csv";
pub const ENCODING_IMAGE: &str = "extracted-image";

impl Extracted {
    pub(crate) fn into_content_and_encoding(self) -> (String, &'static str) {
        match self {
            Extracted::Text(text) => (text, ENCODING_TEXT),
            Extracted::Csv(csv) => (csv, ENCODING_CSV),
            Extracted::Image(base64) => (base64, ENCODING_IMAGE),
        }
    }
}

/// What Quick Look shows of `path`, by its extension; `None` when the
/// extension is not one of these, or the file could not be read as one.
pub(crate) fn extract(path: &Path, extension: &str) -> Option<Extracted> {
    match extension {
        "docx" | "docm" => open(path).and_then(|mut zip| docx_text(&mut zip)),
        "pptx" | "pptm" => open(path).and_then(|mut zip| pptx_text(&mut zip)),
        "xlsx" | "xlsm" => open(path).and_then(|mut zip| xlsx_sheet(&mut zip)),
        "odt" => open(path).and_then(|mut zip| odf_text(&mut zip, false)),
        "odp" => open(path).and_then(|mut zip| odf_text(&mut zip, true)),
        "ods" => open(path).and_then(|mut zip| ods_sheet(&mut zip)),
        "epub" => open(path).and_then(|mut zip| epub_cover(&mut zip)),
        "zip" | "zipx" | "jar" => open(path).and_then(|mut zip| zip_names(&mut zip)),
        "7z" | "rar" => listed_names(path),
        "tar" | "gz" | "tgz" | "bz2" | "tbz" | "tbz2" | "xz" | "txz" | "zst" | "tzst" => {
            let small = std::fs::metadata(path).is_ok_and(|about| about.len() <= MAX_TAR_BYTES);
            small.then(|| listed_names(path)).flatten()
        }
        _ => None,
    }
    .filter(|extracted| match extracted {
        Extracted::Text(text) | Extracted::Csv(text) => !text.trim().is_empty(),
        Extracted::Image(base64) => !base64.is_empty(),
    })
}

fn open(path: &Path) -> Option<ZipArchive<BufReader<File>>> {
    ZipArchive::new(BufReader::new(File::open(path).ok()?)).ok()
}

/// A part of the package as text, read to [`MAX_PART_BYTES`] at most. The
/// bytes are counted as they are inflated: the size in the entry's header is
/// the package's own word, and is not believed.
fn read_part<R: Read + Seek>(zip: &mut ZipArchive<R>, name: &str) -> Option<String> {
    let bytes = read_part_bytes(zip, name, MAX_PART_BYTES)?;
    Some(String::from_utf8_lossy(&bytes).into_owned())
}

fn read_part_bytes<R: Read + Seek>(
    zip: &mut ZipArchive<R>,
    name: &str,
    limit: u64,
) -> Option<Vec<u8>> {
    let file = zip.by_name(name).ok()?;
    let mut bytes = Vec::new();
    file.take(limit + 1).read_to_end(&mut bytes).ok()?;
    // A part that goes past the limit is not shown in half: half an XML
    // part is a document cut at a place nobody chose.
    (bytes.len() as u64 <= limit).then_some(bytes)
}

// ---------------------------------------------------------------------------
// XML, as much of it as these formats need.

#[derive(Debug, PartialEq, Eq)]
enum Xml<'a> {
    /// `<name ...>`; `empty` for `<name .../>`. `attributes` is the text
    /// between the name and the closing bracket.
    Start {
        name: &'a str,
        attributes: &'a str,
        empty: bool,
    },
    End {
        name: &'a str,
    },
    /// Character data, entities not yet decoded.
    Text(&'a str),
}

/// The elements and text of `xml` in order. Comments, processing
/// instructions and the document type are passed over; a CDATA section is
/// given as text. A file that stops in the middle of a tag ends there.
struct XmlReader<'a> {
    rest: &'a str,
    cdata: bool,
}

impl<'a> XmlReader<'a> {
    fn new(xml: &'a str) -> Self {
        Self {
            rest: xml,
            cdata: false,
        }
    }

    /// True when the text last given came from a CDATA section, whose
    /// characters are not entities.
    fn last_was_cdata(&self) -> bool {
        self.cdata
    }
}

impl<'a> Iterator for XmlReader<'a> {
    type Item = Xml<'a>;

    fn next(&mut self) -> Option<Xml<'a>> {
        loop {
            self.cdata = false;
            if self.rest.is_empty() {
                return None;
            }
            if !self.rest.starts_with('<') {
                let end = self.rest.find('<').unwrap_or(self.rest.len());
                let (text, rest) = self.rest.split_at(end);
                self.rest = rest;
                return Some(Xml::Text(text));
            }
            if let Some(after) = self.rest.strip_prefix("<![CDATA[") {
                let end = after.find("]]>")?;
                self.rest = &after[end + 3..];
                self.cdata = true;
                return Some(Xml::Text(&after[..end]));
            }
            if let Some(after) = self.rest.strip_prefix("<!--") {
                let end = after.find("-->")?;
                self.rest = &after[end + 3..];
                continue;
            }
            if self.rest.starts_with("<?") || self.rest.starts_with("<!") {
                let end = self.rest.find('>')?;
                self.rest = &self.rest[end + 1..];
                continue;
            }
            let end = tag_end(self.rest)?;
            let tag = &self.rest[1..end];
            self.rest = &self.rest[end + 1..];
            if let Some(name) = tag.strip_prefix('/') {
                return Some(Xml::End { name: name.trim() });
            }
            let (tag, empty) = match tag.strip_suffix('/') {
                Some(tag) => (tag, true),
                None => (tag, false),
            };
            let name_end = tag.find(|c: char| c.is_whitespace()).unwrap_or(tag.len());
            return Some(Xml::Start {
                name: &tag[..name_end],
                attributes: &tag[name_end..],
                empty,
            });
        }
    }
}

/// Where the tag that `text` begins with ends: its `>`, not one inside a
/// quoted attribute value.
fn tag_end(text: &str) -> Option<usize> {
    let mut quote = None;
    for (index, byte) in text.bytes().enumerate() {
        match (quote, byte) {
            (None, b'"') | (None, b'\'') => quote = Some(byte),
            (Some(open), _) if open == byte => quote = None,
            (None, b'>') => return Some(index),
            _ => {}
        }
    }
    None
}

/// A name without its namespace prefix: `w:t` and `t` are both `t`.
fn local(name: &str) -> &str {
    name.rsplit(':').next().unwrap_or(name)
}

/// The value of the attribute whose name without prefix is `wanted`.
fn attribute(attributes: &str, wanted: &str) -> Option<String> {
    let mut rest = attributes;
    loop {
        rest = rest.trim_start();
        let equals = rest.find('=')?;
        let name = rest[..equals].trim();
        let after = rest[equals + 1..].trim_start();
        let quote = after.chars().next().filter(|c| *c == '"' || *c == '\'')?;
        let value_end = after[1..].find(quote)?;
        let value = &after[1..1 + value_end];
        if local(name) == wanted {
            return Some(decode_entities(value));
        }
        rest = &after[value_end + 2..];
    }
}

fn decode_entities(text: &str) -> String {
    if !text.contains('&') {
        return text.to_string();
    }
    let mut out = String::with_capacity(text.len());
    let mut rest = text;
    while let Some(start) = rest.find('&') {
        out.push_str(&rest[..start]);
        rest = &rest[start..];
        let decoded = rest[1..]
            .find(';')
            .filter(|end| *end <= 10)
            .and_then(|end| {
                let name = &rest[1..1 + end];
                let character = match name {
                    "amp" => Some('&'),
                    "lt" => Some('<'),
                    "gt" => Some('>'),
                    "quot" => Some('"'),
                    "apos" => Some('\''),
                    _ => name
                        .strip_prefix("#x")
                        .or_else(|| name.strip_prefix("#X"))
                        .map(|hex| u32::from_str_radix(hex, 16))
                        .or_else(|| name.strip_prefix('#').map(str::parse::<u32>))
                        .and_then(Result::ok)
                        .and_then(char::from_u32),
                };
                character.map(|character| (character, end + 2))
            });
        match decoded {
            Some((character, length)) => {
                out.push(character);
                rest = &rest[length..];
            }
            None => {
                out.push('&');
                rest = &rest[1..];
            }
        }
    }
    out.push_str(rest);
    out
}

/// Text that stops taking more at [`MAX_TEXT_BYTES`].
struct Bounded {
    text: String,
    full: bool,
}

impl Bounded {
    fn new() -> Self {
        Self {
            text: String::new(),
            full: false,
        }
    }

    fn push(&mut self, more: &str) {
        if self.full {
            return;
        }
        let room = MAX_TEXT_BYTES.saturating_sub(self.text.len());
        if more.len() <= room {
            self.text.push_str(more);
            return;
        }
        let mut end = room;
        while !more.is_char_boundary(end) {
            end -= 1;
        }
        self.text.push_str(&more[..end]);
        self.full = true;
    }

    /// Ends the line in progress; never more than one empty line in a row.
    fn end_paragraph(&mut self) {
        if !self.text.is_empty() && !self.text.ends_with("\n\n") {
            self.push("\n");
        }
    }

    fn finish(mut self) -> String {
        let kept = self.text.trim_end().len();
        self.text.truncate(kept);
        if self.full {
            self.text.push_str(CUT_OFF);
        }
        self.text
    }
}

// ---------------------------------------------------------------------------
// Word and PowerPoint (Office Open XML).

fn docx_text<R: Read + Seek>(zip: &mut ZipArchive<R>) -> Option<Extracted> {
    let xml = read_part(zip, "word/document.xml")?;
    let mut out = Bounded::new();
    ooxml_paragraphs(&xml, &mut out);
    Some(Extracted::Text(out.finish()))
}

/// The paragraphs of a WordprocessingML or DrawingML part: the text of each
/// `t` element, a tab for `tab`, a line break for `br` and `cr`, and a new
/// line at the end of each `p`.
fn ooxml_paragraphs(xml: &str, out: &mut Bounded) {
    let mut reader = XmlReader::new(xml);
    let mut in_text = false;
    while let Some(event) = reader.next() {
        if out.full {
            return;
        }
        match event {
            Xml::Start { name, empty, .. } => match local(name) {
                "t" => in_text = !empty,
                "tab" => out.push("\t"),
                "br" | "cr" => out.push("\n"),
                _ => {}
            },
            Xml::End { name } => match local(name) {
                "t" => in_text = false,
                "p" => out.end_paragraph(),
                _ => {}
            },
            Xml::Text(text) if in_text => {
                if reader.last_was_cdata() {
                    out.push(text);
                } else {
                    out.push(&decode_entities(text));
                }
            }
            Xml::Text(_) => {}
        }
    }
}

fn pptx_text<R: Read + Seek>(zip: &mut ZipArchive<R>) -> Option<Extracted> {
    // Slides are numbered by their file names; the order of the show is in
    // presentation.xml, which for nearly every file is the same order.
    let mut slides: Vec<(u32, String)> = zip
        .file_names()
        .filter_map(|name| {
            let name = name.ok()?;
            let number = name
                .strip_prefix("ppt/slides/slide")?
                .strip_suffix(".xml")?
                .parse::<u32>()
                .ok()?;
            Some((number, name.to_string()))
        })
        .collect();
    if slides.is_empty() {
        return None;
    }
    slides.sort();
    let mut out = Bounded::new();
    for (position, (_, name)) in slides.iter().take(MAX_SLIDES).enumerate() {
        if out.full {
            break;
        }
        if position > 0 {
            out.push("\n");
        }
        out.push(&format!("Slide {}\n", position + 1));
        if let Some(xml) = read_part(zip, name) {
            ooxml_paragraphs(&xml, &mut out);
        }
    }
    Some(Extracted::Text(out.finish()))
}

// ---------------------------------------------------------------------------
// OpenDocument text and presentations.

fn odf_text<R: Read + Seek>(zip: &mut ZipArchive<R>, slides: bool) -> Option<Extracted> {
    let xml = read_part(zip, "content.xml")?;
    let mut out = Bounded::new();
    let mut reader = XmlReader::new(&xml);
    let mut depth = 0usize;
    let mut slide = 0usize;
    while let Some(event) = reader.next() {
        if out.full {
            break;
        }
        match event {
            Xml::Start {
                name,
                empty,
                attributes,
            } => match local(name) {
                "p" | "h" if name.starts_with("text:") => {
                    if empty {
                        out.end_paragraph();
                    } else {
                        depth += 1;
                    }
                }
                "page" if slides && name.starts_with("draw:") => {
                    slide += 1;
                    if slide > 1 {
                        out.push("\n");
                    }
                    out.push(&format!("Slide {slide}\n"));
                }
                "tab" if depth > 0 => out.push("\t"),
                "line-break" if depth > 0 => out.push("\n"),
                "s" if depth > 0 => {
                    let count = attribute(attributes, "c")
                        .and_then(|count| count.parse::<usize>().ok())
                        .unwrap_or(1)
                        .min(64);
                    out.push(&" ".repeat(count));
                }
                _ => {}
            },
            Xml::End { name } => {
                if matches!(local(name), "p" | "h") && name.starts_with("text:") && depth > 0 {
                    depth -= 1;
                    if depth == 0 {
                        out.end_paragraph();
                    }
                }
            }
            Xml::Text(text) if depth > 0 => {
                if reader.last_was_cdata() {
                    out.push(text);
                } else {
                    out.push(&decode_entities(text));
                }
            }
            Xml::Text(_) => {}
        }
    }
    Some(Extracted::Text(out.finish()))
}

// ---------------------------------------------------------------------------
// Sheets.

/// Rows of cells, written as CSV with trailing empty cells and rows dropped.
struct Sheet {
    rows: Vec<Vec<String>>,
    /// Rows or cells were left out.
    cut: bool,
}

impl Sheet {
    fn new() -> Self {
        Self {
            rows: Vec::new(),
            cut: false,
        }
    }

    /// Puts `value` at `column` of the last row, if it is within the limits.
    fn set(&mut self, column: usize, value: String) {
        if column >= MAX_COLUMNS {
            self.cut |= !value.is_empty();
            return;
        }
        let Some(row) = self.rows.last_mut() else {
            return;
        };
        if row.len() <= column {
            row.resize(column + 1, String::new());
        }
        row[column] = value;
    }

    fn into_csv(mut self) -> String {
        for row in &mut self.rows {
            while row.last().is_some_and(String::is_empty) {
                row.pop();
            }
        }
        while self.rows.last().is_some_and(Vec::is_empty) {
            self.rows.pop();
        }
        let width = self.rows.iter().map(Vec::len).max().unwrap_or(0);
        let mut csv = String::new();
        for row in &self.rows {
            for column in 0..width {
                if column > 0 {
                    csv.push(',');
                }
                let cell = row.get(column).map(String::as_str).unwrap_or("");
                if cell.contains([',', '"', '\n', '\r']) {
                    csv.push('"');
                    csv.push_str(&cell.replace('"', "\"\""));
                    csv.push('"');
                } else {
                    csv.push_str(cell);
                }
            }
            csv.push('\n');
            if csv.len() > MAX_TEXT_BYTES {
                self.cut = true;
                break;
            }
        }
        if self.cut && !csv.is_empty() {
            csv.push_str("[Preview cut off...]\n");
        }
        csv
    }
}

fn xlsx_sheet<R: Read + Seek>(zip: &mut ZipArchive<R>) -> Option<Extracted> {
    let sheet_part = first_xlsx_sheet(zip)?;
    let xml = read_part(zip, &sheet_part)?;
    let strings = read_part(zip, "xl/sharedStrings.xml")
        .map(|xml| shared_strings(&xml))
        .unwrap_or_default();

    let mut sheet = Sheet::new();
    let mut reader = XmlReader::new(&xml);
    // The cell being read: its column, its type, and the text of its value.
    let mut cell: Option<(usize, String, String)> = None;
    let mut next_column = 0usize;
    let mut in_value = false;
    while let Some(event) = reader.next() {
        match event {
            Xml::Start {
                name,
                attributes,
                empty,
            } => match local(name) {
                "row" => {
                    if sheet.rows.len() >= MAX_ROWS {
                        sheet.cut = true;
                        break;
                    }
                    // Rows the file leaves out are empty rows of the sheet.
                    let number = attribute(attributes, "r")
                        .and_then(|row| row.parse::<usize>().ok())
                        .unwrap_or(sheet.rows.len() + 1);
                    while sheet.rows.len() + 1 < number && sheet.rows.len() < MAX_ROWS - 1 {
                        sheet.rows.push(Vec::new());
                    }
                    sheet.rows.push(Vec::new());
                    next_column = 0;
                }
                "c" => {
                    let column = attribute(attributes, "r")
                        .and_then(|reference| column_of(&reference))
                        .unwrap_or(next_column);
                    next_column = column + 1;
                    if !empty {
                        let kind = attribute(attributes, "t").unwrap_or_default();
                        cell = Some((column, kind, String::new()));
                    }
                }
                // `v` is the value; `t` is the text of an inline string.
                "v" | "t" if cell.is_some() => in_value = !empty,
                _ => {}
            },
            Xml::End { name } => match local(name) {
                "v" | "t" => in_value = false,
                "c" => {
                    if let Some((column, kind, raw)) = cell.take() {
                        let value = match kind.as_str() {
                            "s" => raw
                                .trim()
                                .parse::<usize>()
                                .ok()
                                .and_then(|index| strings.get(index).cloned())
                                .unwrap_or_default(),
                            "b" => match raw.trim() {
                                "1" => "TRUE".to_string(),
                                "0" => "FALSE".to_string(),
                                other => other.to_string(),
                            },
                            _ => raw,
                        };
                        sheet.set(column, value);
                    }
                }
                _ => {}
            },
            Xml::Text(text) if in_value => {
                if let Some((_, _, raw)) = cell.as_mut() {
                    if raw.len() < 4096 {
                        if reader.last_was_cdata() {
                            raw.push_str(text);
                        } else {
                            raw.push_str(&decode_entities(text));
                        }
                    }
                }
            }
            Xml::Text(_) => {}
        }
    }
    Some(Extracted::Csv(sheet.into_csv()))
}

/// The part that holds the workbook's first sheet: the target of the first
/// `sheet` of `xl/workbook.xml`, looked up in the workbook's relationships.
/// `xl/worksheets/sheet1.xml` when either cannot be read.
fn first_xlsx_sheet<R: Read + Seek>(zip: &mut ZipArchive<R>) -> Option<String> {
    const USUAL: &str = "xl/worksheets/sheet1.xml";
    let target = (|| {
        let workbook = read_part(zip, "xl/workbook.xml")?;
        let id = XmlReader::new(&workbook).find_map(|event| match event {
            Xml::Start {
                name, attributes, ..
            } if local(name) == "sheet" => attribute(attributes, "id"),
            _ => None,
        })?;
        let relationships = read_part(zip, "xl/_rels/workbook.xml.rels")?;
        XmlReader::new(&relationships).find_map(|event| match event {
            Xml::Start {
                name, attributes, ..
            } if local(name) == "Relationship"
                && attribute(attributes, "Id").as_deref() == Some(id.as_str()) =>
            {
                attribute(attributes, "Target")
            }
            _ => None,
        })
    })();
    let part = match target {
        Some(target) => match target.strip_prefix('/') {
            Some(absolute) => absolute.to_string(),
            None => format!("xl/{target}"),
        },
        None => USUAL.to_string(),
    };
    if zip.by_name(&part).is_ok() {
        Some(part)
    } else if zip.by_name(USUAL).is_ok() {
        Some(USUAL.to_string())
    } else {
        None
    }
}

/// The strings of `xl/sharedStrings.xml` in order: for each `si`, the text
/// of its `t` elements, the phonetic reading (`rPh`) left out.
fn shared_strings(xml: &str) -> Vec<String> {
    let mut strings = Vec::new();
    let mut current = String::new();
    let mut in_text = false;
    let mut phonetic = 0usize;
    let mut kept_bytes = 0usize;
    let mut reader = XmlReader::new(xml);
    while let Some(event) = reader.next() {
        match event {
            Xml::Start { name, empty, .. } => match local(name) {
                "rPh" if !empty => phonetic += 1,
                "t" => in_text = !empty && phonetic == 0,
                "si" if empty => strings.push(String::new()),
                _ => {}
            },
            Xml::End { name } => match local(name) {
                "rPh" => phonetic = phonetic.saturating_sub(1),
                "t" => in_text = false,
                "si" => {
                    kept_bytes += current.len();
                    strings.push(std::mem::take(&mut current));
                    // Enough for the rows that are shown many times over; the
                    // rest would only be memory.
                    if strings.len() >= MAX_SHARED_STRINGS || kept_bytes > MAX_PART_BYTES as usize {
                        break;
                    }
                }
                _ => {}
            },
            Xml::Text(text) if in_text && current.len() < 4096 => {
                if reader.last_was_cdata() {
                    current.push_str(text);
                } else {
                    current.push_str(&decode_entities(text));
                }
            }
            Xml::Text(_) => {}
        }
    }
    strings
}

/// The column of a cell reference, from 0: `A1` is 0, `AB7` is 27.
fn column_of(reference: &str) -> Option<usize> {
    let mut column = 0usize;
    let mut letters = 0;
    for byte in reference.bytes() {
        if !byte.is_ascii_alphabetic() {
            break;
        }
        column = column
            .checked_mul(26)?
            .checked_add(usize::from(byte.to_ascii_uppercase() - b'A') + 1)?;
        letters += 1;
    }
    (letters > 0).then(|| column - 1)
}

fn ods_sheet<R: Read + Seek>(zip: &mut ZipArchive<R>) -> Option<Extracted> {
    let xml = read_part(zip, "content.xml")?;
    let mut sheet = Sheet::new();
    let mut reader = XmlReader::new(&xml);
    let mut tables = 0usize;
    let mut row_repeat = 1usize;
    let mut column = 0usize;
    // The cell being read: how many columns it stands for, and its text.
    let mut cell: Option<(usize, String)> = None;
    let mut paragraphs = 0usize;
    let mut in_paragraph = 0usize;
    for_each_event(&mut reader, |reader, event| {
        match event {
            Xml::Start {
                name,
                attributes,
                empty,
            } => match name {
                "table:table" => {
                    tables += 1;
                    // The first sheet only.
                    if tables > 1 {
                        return false;
                    }
                }
                "table:table-row" => {
                    if sheet.rows.len() >= MAX_ROWS {
                        sheet.cut = true;
                        return false;
                    }
                    row_repeat = attribute(attributes, "number-rows-repeated")
                        .and_then(|count| count.parse::<usize>().ok())
                        .unwrap_or(1);
                    sheet.rows.push(Vec::new());
                    column = 0;
                }
                "table:table-cell" | "table:covered-table-cell" => {
                    let repeat = attribute(attributes, "number-columns-repeated")
                        .and_then(|count| count.parse::<usize>().ok())
                        .unwrap_or(1);
                    if empty {
                        column = column.saturating_add(repeat);
                    } else {
                        cell = Some((repeat, String::new()));
                        paragraphs = 0;
                    }
                }
                "text:p" | "text:h" if cell.is_some() && !empty => {
                    if in_paragraph == 0 {
                        paragraphs += 1;
                        if paragraphs > 1 {
                            if let Some((_, text)) = cell.as_mut() {
                                text.push('\n');
                            }
                        }
                    }
                    in_paragraph += 1;
                }
                "text:s" if in_paragraph > 0 => {
                    if let Some((_, text)) = cell.as_mut() {
                        text.push(' ');
                    }
                }
                _ => {}
            },
            Xml::End { name } => match name {
                "text:p" | "text:h" => in_paragraph = in_paragraph.saturating_sub(1),
                "table:table-cell" | "table:covered-table-cell" => {
                    if let Some((repeat, text)) = cell.take() {
                        // A value repeated across columns is written into each,
                        // as far as the sheet is shown.
                        for offset in 0..repeat.min(MAX_COLUMNS) {
                            sheet.set(column.saturating_add(offset), text.clone());
                        }
                        column = column.saturating_add(repeat);
                    }
                }
                "table:table-row" => {
                    // A row repeated is the same row again. An empty one
                    // repeated a million times is how a sheet ends: only
                    // rows with something in them are written again.
                    let last = sheet.rows.last().cloned().unwrap_or_default();
                    if last.iter().any(|value| !value.is_empty()) {
                        for _ in 1..row_repeat {
                            if sheet.rows.len() >= MAX_ROWS {
                                sheet.cut = true;
                                break;
                            }
                            sheet.rows.push(last.clone());
                        }
                    } else {
                        for _ in 1..row_repeat.min(MAX_ROWS) {
                            if sheet.rows.len() >= MAX_ROWS {
                                break;
                            }
                            sheet.rows.push(Vec::new());
                        }
                    }
                }
                _ => {}
            },
            Xml::Text(text) if in_paragraph > 0 => {
                if let Some((_, value)) = cell.as_mut() {
                    if value.len() < 4096 {
                        if reader.last_was_cdata() {
                            value.push_str(text);
                        } else {
                            value.push_str(&decode_entities(text));
                        }
                    }
                }
            }
            Xml::Text(_) => {}
        }
        true
    });
    if tables == 0 {
        return None;
    }
    Some(Extracted::Csv(sheet.into_csv()))
}

/// Calls `each` for the events of `reader` until it answers false.
fn for_each_event<'a>(
    reader: &mut XmlReader<'a>,
    mut each: impl FnMut(&XmlReader<'a>, Xml<'a>) -> bool,
) {
    while let Some(event) = reader.next() {
        if !each(reader, event) {
            return;
        }
    }
}

// ---------------------------------------------------------------------------
// Archives.

fn format_size(bytes: u64) -> String {
    const UNITS: [&str; 5] = ["bytes", "KB", "MB", "GB", "TB"];
    if bytes < 1024 {
        return format!("{bytes} bytes");
    }
    let mut value = bytes as f64;
    let mut unit = 0;
    while value >= 1024.0 && unit < UNITS.len() - 1 {
        value /= 1024.0;
        unit += 1;
    }
    format!("{value:.1} {}", UNITS[unit])
}

/// The names in a zip, in the archive's order, with the size of each file.
/// Only the directory at the end of the file is read; nothing is inflated.
fn zip_names<R: Read + Seek>(zip: &mut ZipArchive<R>) -> Option<Extracted> {
    let total = zip.len();
    let mut out = Bounded::new();
    out.push(&match total {
        1 => "1 item\n\n".to_string(),
        count => format!("{count} items\n\n"),
    });
    for index in 0..total.min(MAX_ARCHIVE_NAMES) {
        let Ok(entry) = zip.by_index_raw(index) else {
            continue;
        };
        let Ok(name) = entry.name() else {
            continue;
        };
        let name = name.replace('\\', "/");
        // A name is shown, never used as a path: control characters would
        // only break the lines of the list.
        let name: String = name
            .chars()
            .map(|c| if c.is_control() { '?' } else { c })
            .collect();
        if entry.is_dir() {
            out.push(&format!("{name}\n"));
        } else {
            out.push(&format!("{name}  ({})\n", format_size(entry.size())));
        }
    }
    if total > MAX_ARCHIVE_NAMES {
        out.push(&format!("\n... and {} more", total - MAX_ARCHIVE_NAMES));
    }
    Some(Extracted::Text(out.finish()))
}

/// The top folder of an archive that is not a zip, as the file list shows it
/// when the archive is opened: a tar or RAR is read by the file service, a
/// 7z by its plugin when that is installed, and not at all without it.
fn listed_names(path: &Path) -> Option<Extracted> {
    let listing = crate::archive::list_archive_directory(&path.to_string_lossy())
        .ok()
        .flatten()?;
    let total = listing.entries.len();
    let mut out = Bounded::new();
    out.push(&match total {
        1 => "1 item at the top of this archive\n\n".to_string(),
        count => format!("{count} items at the top of this archive\n\n"),
    });
    for entry in listing.entries.iter().take(MAX_ARCHIVE_NAMES) {
        if entry.is_dir {
            out.push(&format!("{}/\n", entry.name));
        } else {
            out.push(&format!("{}  ({})\n", entry.name, format_size(entry.size)));
        }
    }
    if total > MAX_ARCHIVE_NAMES {
        out.push(&format!("\n... and {} more", total - MAX_ARCHIVE_NAMES));
    }
    Some(Extracted::Text(out.finish()))
}

// ---------------------------------------------------------------------------
// EPUB.

/// The cover picture of an EPUB: the manifest item marked `cover-image`
/// (EPUB 3), or the one the `cover` meta names (EPUB 2). A JPEG, PNG, GIF or
/// WebP of [`MAX_COVER_BYTES`] at most; nothing else is passed on.
fn epub_cover<R: Read + Seek>(zip: &mut ZipArchive<R>) -> Option<Extracted> {
    let container = read_part(zip, "META-INF/container.xml")?;
    let opf_path = XmlReader::new(&container).find_map(|event| match event {
        Xml::Start {
            name, attributes, ..
        } if local(name) == "rootfile" => attribute(attributes, "full-path"),
        _ => None,
    })?;
    let opf = read_part(zip, &opf_path)?;

    let mut by_meta = None;
    let mut items: Vec<(String, String, String)> = Vec::new();
    for event in XmlReader::new(&opf) {
        let Xml::Start {
            name, attributes, ..
        } = event
        else {
            continue;
        };
        match local(name) {
            "meta" if attribute(attributes, "name").as_deref() == Some("cover") => {
                by_meta = attribute(attributes, "content");
            }
            "item" => {
                if let Some(href) = attribute(attributes, "href") {
                    items.push((
                        attribute(attributes, "id").unwrap_or_default(),
                        href,
                        attribute(attributes, "properties").unwrap_or_default(),
                    ));
                }
            }
            _ => {}
        }
    }
    let href = items
        .iter()
        .find(|(_, _, properties)| properties.split_whitespace().any(|p| p == "cover-image"))
        .or_else(|| {
            let id = by_meta.as_deref()?;
            items.iter().find(|(item, _, _)| item == id)
        })
        .map(|(_, href, _)| href.clone())?;

    let lower = href.to_ascii_lowercase();
    if ![".jpg", ".jpeg", ".png", ".gif", ".webp"]
        .iter()
        .any(|extension| lower.ends_with(extension))
    {
        return None;
    }
    let part = resolve_in_package(&opf_path, &href)?;
    let bytes = read_part_bytes(zip, &part, MAX_COVER_BYTES)?;
    Some(Extracted::Image(general_purpose::STANDARD.encode(bytes)))
}

/// The name in the package that `href`, written in the part `from`, means.
/// `None` for one that leaves the package (`../../x`) or names another site.
fn resolve_in_package(from: &str, href: &str) -> Option<String> {
    let href = href.split(['#', '?']).next().unwrap_or(href);
    if href.contains("://") || href.starts_with('/') {
        return None;
    }
    let href = decode_percent(href);
    let mut parts: Vec<&str> = from.split('/').collect();
    parts.pop();
    for segment in href.split('/') {
        match segment {
            "" | "." => {}
            ".." => {
                parts.pop()?;
            }
            name => parts.push(name),
        }
    }
    Some(parts.join("/"))
}

fn decode_percent(text: &str) -> String {
    let bytes = text.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut index = 0;
    while index < bytes.len() {
        let escaped = (bytes[index] == b'%')
            .then(|| bytes.get(index + 1..index + 3))
            .flatten()
            .and_then(|hex| std::str::from_utf8(hex).ok())
            .and_then(|hex| u8::from_str_radix(hex, 16).ok());
        match escaped {
            Some(value) => {
                out.push(value);
                index += 3;
            }
            None => {
                out.push(bytes[index]);
                index += 1;
            }
        }
    }
    String::from_utf8_lossy(&out).into_owned()
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{Cursor, Write};

    fn package(parts: &[(&str, &[u8])]) -> ZipArchive<Cursor<Vec<u8>>> {
        let mut zip = zip::ZipWriter::new(Cursor::new(Vec::new()));
        let options = zip::write::SimpleFileOptions::default()
            .compression_method(zip::CompressionMethod::Stored);
        for (name, content) in parts {
            if name.ends_with('/') {
                zip.add_directory(name.trim_end_matches('/'), options)
                    .unwrap();
            } else {
                zip.start_file(*name, options).unwrap();
                zip.write_all(content).unwrap();
            }
        }
        ZipArchive::new(Cursor::new(zip.finish().unwrap().into_inner())).unwrap()
    }

    fn text(extracted: Option<Extracted>) -> String {
        match extracted {
            Some(Extracted::Text(text)) | Some(Extracted::Csv(text)) => text,
            other => panic!("no text: {other:?}"),
        }
    }

    #[test]
    fn xml_reader_gives_elements_text_and_cdata_and_passes_over_the_rest() {
        let xml = r#"<?xml version="1.0"?><!DOCTYPE a><a x="1>2"><!-- <b> --><b/>t &amp; u<![CDATA[<raw>]]></a>"#;
        let mut reader = XmlReader::new(xml);
        assert_eq!(
            reader.next(),
            Some(Xml::Start {
                name: "a",
                attributes: r#" x="1>2""#,
                empty: false
            })
        );
        assert_eq!(
            reader.next(),
            Some(Xml::Start {
                name: "b",
                attributes: "",
                empty: true
            })
        );
        assert_eq!(reader.next(), Some(Xml::Text("t &amp; u")));
        assert!(!reader.last_was_cdata());
        assert_eq!(reader.next(), Some(Xml::Text("<raw>")));
        assert!(reader.last_was_cdata());
        assert_eq!(reader.next(), Some(Xml::End { name: "a" }));
        assert_eq!(reader.next(), None);
        // A file that stops inside a tag ends there and does not loop.
        assert_eq!(XmlReader::new("<a><b attr=\"").count(), 1);
    }

    #[test]
    fn attributes_and_entities_are_decoded() {
        let attributes = r#" r:id="rId3" name='Q&amp;A' t = "s""#;
        assert_eq!(attribute(attributes, "id").as_deref(), Some("rId3"));
        assert_eq!(attribute(attributes, "name").as_deref(), Some("Q&A"));
        assert_eq!(attribute(attributes, "t").as_deref(), Some("s"));
        assert_eq!(attribute(attributes, "missing"), None);
        assert_eq!(
            decode_entities("a &lt;b&gt; &#65;&#x42; &quot;c&apos; &unknown; & d"),
            "a <b> AB \"c' &unknown; & d"
        );
    }

    #[test]
    fn a_word_document_gives_its_paragraphs_tabs_and_breaks() {
        let document = br#"<w:document><w:body>
            <w:p><w:r><w:t>First </w:t></w:r><w:r><w:t xml:space="preserve">&amp; second</w:t></w:r></w:p>
            <w:p><w:r><w:t>a</w:t><w:tab/><w:t>b</w:t><w:br/><w:t>c</w:t></w:r></w:p>
            <w:p/>
            <w:p><w:r><w:instrText>HIDDEN</w:instrText><w:t>Last</w:t></w:r></w:p>
            </w:body></w:document>"#;
        let mut zip = package(&[("word/document.xml", document)]);
        assert_eq!(text(docx_text(&mut zip)), "First & second\na\tb\nc\nLast");
    }

    #[test]
    fn a_presentation_gives_each_slides_text_in_slide_order() {
        let slide = |text: &str| {
            format!("<p:sld><a:p><a:r><a:t>{text}</a:t></a:r></a:p></p:sld>").into_bytes()
        };
        let (two, ten, one) = (slide("Second"), slide("Tenth"), slide("First"));
        let mut zip = package(&[
            ("ppt/slides/slide2.xml", &two),
            ("ppt/slides/slide10.xml", &ten),
            ("ppt/slides/slide1.xml", &one),
            ("ppt/slides/_rels/slide1.xml.rels", b"<x/>"),
        ]);
        assert_eq!(
            text(pptx_text(&mut zip)),
            "Slide 1\nFirst\n\nSlide 2\nSecond\n\nSlide 3\nTenth"
        );
    }

    #[test]
    fn an_opendocument_text_gives_paragraphs_headings_and_spaces() {
        let content = br#"<office:document-content><office:automatic-styles><style:style style:name="ignored"/></office:automatic-styles>
            <office:body><office:text>
            <text:h>Title</text:h>
            <text:p>One<text:s text:c="3"/>two<text:tab/>three<text:line-break/>four <text:span>bold</text:span></text:p>
            <text:p/>
            </office:text></office:body></office:document-content>"#;
        let mut zip = package(&[("content.xml", content)]);
        assert_eq!(
            text(odf_text(&mut zip, false)),
            "Title\nOne   two\tthree\nfour bold"
        );
    }

    #[test]
    fn an_opendocument_presentation_numbers_its_slides() {
        let content = br#"<office:body><office:presentation>
            <draw:page draw:name="a"><draw:frame><draw:text-box><text:p>Alpha</text:p></draw:text-box></draw:frame></draw:page>
            <draw:page draw:name="b"><text:p>Beta</text:p></draw:page>
            </office:presentation></office:body>"#;
        let mut zip = package(&[("content.xml", content)]);
        assert_eq!(
            text(odf_text(&mut zip, true)),
            "Slide 1\nAlpha\n\nSlide 2\nBeta"
        );
    }

    #[test]
    fn a_workbook_gives_its_first_sheet_as_csv() {
        let workbook = br#"<workbook><sheets><sheet name="Data" sheetId="7" r:id="rId9"/><sheet name="Other" sheetId="1" r:id="rId1"/></sheets></workbook>"#;
        let relationships = br#"<Relationships><Relationship Id="rId1" Target="worksheets/sheet1.xml"/><Relationship Id="rId9" Target="worksheets/data.xml"/></Relationships>"#;
        let strings = br#"<sst><si><t>Name</t></si><si><r><t>Smith, </t></r><r><t>J "Jo"</t></r><rPh><t>reading</t></rPh></si><si/></sst>"#;
        let data = br#"<worksheet><sheetData>
            <row r="1"><c r="A1" t="s"><v>0</v></c><c r="C1" t="inlineStr"><is><t>Inline</t></is></c></row>
            <row r="3"><c r="A3" t="s"><v>1</v></c><c r="B3"><v>12.5</v></c><c r="C3" t="b"><v>1</v></c><c r="D3" t="str"><f>A1</f><v>Name</v></c><c r="E3"/></row>
            </sheetData></worksheet>"#;
        let mut zip = package(&[
            ("xl/workbook.xml", workbook),
            ("xl/_rels/workbook.xml.rels", relationships),
            ("xl/sharedStrings.xml", strings),
            ("xl/worksheets/sheet1.xml", b"<worksheet><sheetData><row><c><v>wrong sheet</v></c></row></sheetData></worksheet>"),
            ("xl/worksheets/data.xml", data),
        ]);
        assert_eq!(
            xlsx_sheet(&mut zip),
            Some(Extracted::Csv(
                "Name,,Inline,\n,,,\n\"Smith, J \"\"Jo\"\"\",12.5,TRUE,Name\n".to_string()
            ))
        );
    }

    #[test]
    fn a_workbook_without_its_index_falls_back_to_sheet1_and_cuts_rows_and_columns() {
        let mut rows = String::from("<worksheet><sheetData>");
        for row in 1..=(MAX_ROWS + 5) {
            rows.push_str(&format!(
                "<row r=\"{row}\"><c r=\"A{row}\"><v>{row}</v></c><c r=\"ZZ{row}\"><v>far</v></c></row>"
            ));
        }
        rows.push_str("</sheetData></worksheet>");
        let mut zip = package(&[("xl/worksheets/sheet1.xml", rows.as_bytes())]);
        let csv = text(xlsx_sheet(&mut zip));
        let lines: Vec<&str> = csv.lines().collect();
        assert_eq!(lines.len(), MAX_ROWS + 1);
        assert_eq!(lines[0], "1");
        assert_eq!(lines[MAX_ROWS - 1], MAX_ROWS.to_string());
        assert_eq!(lines[MAX_ROWS], "[Preview cut off...]");
        assert_eq!(column_of("A1"), Some(0));
        assert_eq!(column_of("ab7"), Some(27));
        assert_eq!(column_of("7"), None);
    }

    #[test]
    fn an_opendocument_sheet_gives_its_first_table_and_bounds_repeats() {
        let content = br#"<office:body><office:spreadsheet>
            <table:table table:name="One">
              <table:table-row><table:table-cell><text:p>a</text:p></table:table-cell><table:table-cell table:number-columns-repeated="2"><text:p>b</text:p></table:table-cell><table:table-cell table:number-columns-repeated="16000"/></table:table-row>
              <table:table-row table:number-rows-repeated="2"><table:table-cell/><table:table-cell><text:p>l1</text:p><text:p>l2</text:p></table:table-cell></table:table-row>
              <table:table-row table:number-rows-repeated="1048000"><table:table-cell table:number-columns-repeated="16384"/></table:table-row>
            </table:table>
            <table:table table:name="Two"><table:table-row><table:table-cell><text:p>other</text:p></table:table-cell></table:table-row></table:table>
            </office:spreadsheet></office:body>"#;
        let mut zip = package(&[("content.xml", content)]);
        assert_eq!(
            ods_sheet(&mut zip),
            Some(Extracted::Csv(
                "a,b,b\n,\"l1\nl2\",\n,\"l1\nl2\",\n".to_string()
            ))
        );
    }

    #[test]
    fn a_zip_lists_its_names_and_sizes_without_reading_them() {
        let mut zip = package(&[
            ("docs/", b""),
            ("docs/read me.txt", b"hello"),
            ("big.bin", &[0u8; 2048]),
        ]);
        assert_eq!(
            text(zip_names(&mut zip)),
            "3 items\n\ndocs/\ndocs/read me.txt  (5 bytes)\nbig.bin  (2.0 KB)"
        );
    }

    #[test]
    fn an_epub_gives_its_cover_by_property_or_by_meta() {
        let container =
            br#"<container><rootfiles><rootfile full-path="OPS/content.opf"/></rootfiles></container>"#;
        let epub3 = br#"<package><manifest><item id="c" href="images/c%20over.png" properties="nav cover-image"/><item id="t" href="t.xhtml"/></manifest></package>"#;
        let mut zip = package(&[
            ("META-INF/container.xml", container),
            ("OPS/content.opf", epub3),
            ("OPS/images/c over.png", b"PNGDATA"),
        ]);
        assert_eq!(
            epub_cover(&mut zip),
            Some(Extracted::Image(
                general_purpose::STANDARD.encode(b"PNGDATA")
            ))
        );

        let epub2 = br#"<package><metadata><meta name="cover" content="cov"/></metadata><manifest><item id="cov" href="../cover.jpg"/></manifest></package>"#;
        let mut zip = package(&[
            ("META-INF/container.xml", container),
            ("OPS/content.opf", epub2),
            ("cover.jpg", b"JPEG"),
        ]);
        assert_eq!(
            epub_cover(&mut zip),
            Some(Extracted::Image(general_purpose::STANDARD.encode(b"JPEG")))
        );
    }

    #[test]
    fn an_epub_cover_that_leaves_the_package_or_is_no_picture_is_not_given() {
        let container =
            br#"<container><rootfiles><rootfile full-path="content.opf"/></rootfiles></container>"#;
        for href in [
            "../outside.png",
            "https://example.com/c.png",
            "cover.svg",
            "cover.xhtml",
        ] {
            let opf = format!(
                r#"<package><manifest><item id="c" href="{href}" properties="cover-image"/></manifest></package>"#
            );
            let mut zip = package(&[
                ("META-INF/container.xml", container),
                ("content.opf", opf.as_bytes()),
                ("cover.svg", b"<svg/>"),
                ("cover.xhtml", b"<html/>"),
                ("outside.png", b"x"),
            ]);
            assert_eq!(epub_cover(&mut zip), None, "{href}");
        }
        assert_eq!(
            resolve_in_package("a/b/c.opf", "../d/e.png#x").as_deref(),
            Some("a/d/e.png")
        );
        assert_eq!(resolve_in_package("c.opf", "../e.png"), None);
    }

    #[test]
    fn a_part_larger_than_the_limit_is_not_shown() {
        let big = vec![b'a'; 2048];
        let mut zip = package(&[("word/document.xml", &big)]);
        assert!(read_part_bytes(&mut zip, "word/document.xml", 2048).is_some());
        assert!(read_part_bytes(&mut zip, "word/document.xml", 2047).is_none());
        assert!(read_part_bytes(&mut zip, "missing.xml", 2048).is_none());
    }

    #[test]
    fn long_text_is_cut_off_and_says_so() {
        let mut document = String::from("<w:document>");
        let paragraph = format!("<w:p><w:t>{}</w:t></w:p>", "word ".repeat(200));
        while document.len() < MAX_TEXT_BYTES * 2 {
            document.push_str(&paragraph);
        }
        document.push_str("</w:document>");
        let mut zip = package(&[("word/document.xml", document.as_bytes())]);
        let text = text(docx_text(&mut zip));
        assert!(text.ends_with(CUT_OFF));
        assert!(text.len() <= MAX_TEXT_BYTES + CUT_OFF.len());
    }

    #[test]
    fn a_file_that_is_not_what_its_name_says_gives_nothing() {
        let dir = std::env::temp_dir().join(format!("sumafile-extract-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        for name in [
            "a.docx", "a.xlsx", "a.pptx", "a.odt", "a.ods", "a.epub", "a.zip",
        ] {
            let path = dir.join(name);
            std::fs::write(&path, b"not a package").unwrap();
            let extension = name.rsplit('.').next().unwrap();
            assert_eq!(extract(&path, extension), None, "{name}");
        }
        // A real zip with none of the expected parts.
        let path = dir.join("empty.docx");
        {
            let mut zip = zip::ZipWriter::new(File::create(&path).unwrap());
            zip.start_file("other.txt", zip::write::SimpleFileOptions::default())
                .unwrap();
            zip.finish().unwrap();
        }
        assert_eq!(extract(&path, "docx"), None);
        assert_eq!(extract(&path, "txt"), None);
        let _ = std::fs::remove_dir_all(dir);
    }
}
