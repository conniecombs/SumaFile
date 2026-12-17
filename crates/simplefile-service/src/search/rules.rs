//! Compile a folder search once, before opening the root. The dialog's
//! validation call uses exactly the same code as a saved search and F5.
use regex::{Regex, RegexBuilder};
use simplefile_core::models::{ContentHit, SearchOptions};
use std::path::Path;

#[derive(Clone, Copy)]
pub(super) enum LineMode {
    BatchLiteral,
    EachLine,
}

#[derive(Default)]
pub(super) struct Plan {
    names: Option<Regex>,
    excluded: Option<Regex>,
    excluded_dirs: Option<Regex>,
    excluded_paths: Option<Regex>,
    excluded_subtrees: Option<Regex>,
    pub(super) content: Option<Regex>,
    pub(super) line_search: Option<LineMode>,
    files_only: bool,
    folders_only: bool,
}

fn compile(pattern: &str, exact_case: bool, field: &str) -> Result<Regex, String> {
    RegexBuilder::new(pattern)
        .case_insensitive(!exact_case)
        .multi_line(false)
        .size_limit(2 * 1024 * 1024)
        .dfa_size_limit(1024 * 1024)
        .nest_limit(64)
        .build()
        .map_err(|error| format!("Check {field}.\n{error}"))
}

// A mask matches an entire component. A slash in an exclusion anchors it at
// the search root. Only ** crosses directories, and **/ also matches no level.
fn glob(mask: &str) -> String {
    let mut out = String::new();
    let mut chars = mask.chars().peekable();
    while let Some(ch) = chars.next() {
        match ch {
            '*' if chars.next_if_eq(&'*').is_some() => {
                if chars.next_if_eq(&'/').is_some() {
                    out.push_str("(?:.*/)?");
                } else {
                    out.push_str(".*");
                }
            }
            '*' => out.push_str("[^/]*"),
            '?' => out.push_str("[^/]"),
            _ => out.push_str(&regex::escape(&ch.to_string())),
        }
    }
    out
}

fn pieces(input: &str) -> impl Iterator<Item = &str> {
    input
        .split([';', '\n'])
        .map(str::trim)
        .filter(|v| !v.is_empty())
}

fn masks(values: &[String], case: bool, field: &str) -> Result<Option<Regex>, String> {
    if values.is_empty() {
        return Ok(None);
    }
    compile(&format!(r"\A(?:{})\z", values.join("|")), case, field).map(Some)
}

impl Plan {
    pub(super) fn new(options: &SearchOptions) -> Result<Self, String> {
        let Some(rules) = &options.rules else {
            let mut plan = Self::default();
            if options.content_search {
                // Keep the omnibar's *word* shortcut for plain text. An
                // interior wildcard only has meaning in the file name.
                let needle = options.query.trim_matches(['*', '?']);
                if !needle.is_empty() && !needle.contains(['*', '?']) {
                    plan.content = Some(compile(
                        &regex::escape(needle),
                        options.case_sensitive,
                        "the text",
                    )?);
                }
            }
            return Ok(plan);
        };
        let sensitive = options.case_sensitive;
        if options.query.chars().count() > 4096
            || rules.exclude.chars().count() > 4096
            || rules.text.chars().count() > 4096
        {
            return Err("Use at most 4,096 characters in each search field.".into());
        }
        let mut plan = Self::default();
        match rules.kind.as_str() {
            "" | "all" => {}
            "files" => plan.files_only = true,
            "folders" => plan.folders_only = true,
            _ => return Err("Choose files, folders or both.".into()),
        }
        if options.min_size.is_some() || options.max_size.is_some() {
            if plan.folders_only {
                return Err("Choose files to search by size.".into());
            }
            plan.files_only = true;
        }
        let name = options.query.as_str();
        plan.names = match rules.mode.as_str() {
            "literal" => Some(compile(&regex::escape(name), sensitive, "the file name")?),
            "regex" => Some(compile(name, sensitive, "the name expression")?),
            "" | "wildcard" => {
                if name.contains(['/', '\\']) {
                    return Err(
                        "Use file names without folder separators in the name field.".into(),
                    );
                }
                let patterns: Vec<_> = pieces(name).map(glob).collect();
                if patterns.is_empty() && !name.trim().is_empty() {
                    return Err("Enter a name mask such as *.txt.".into());
                }
                masks(&patterns, sensitive, "the file name masks")?
            }
            _ => return Err("Choose a name matching mode.".into()),
        };
        let mut names = Vec::new();
        let mut folders = Vec::new();
        let mut paths = Vec::new();
        let mut subtrees = Vec::new();
        for mask in pieces(&rules.exclude) {
            let pattern = mask.replace('\\', "/");
            let part = pattern.trim_end_matches('/');
            if part.is_empty()
                || part.starts_with('/')
                || part.contains(':')
                || part.split('/').any(|v| matches!(v, "" | "." | ".."))
            {
                return Err(
                    "Exclusions must be names or paths relative to the search folder.".into(),
                );
            }
            let group = match (part.contains('/'), pattern.ends_with('/')) {
                (false, false) => &mut names,
                (false, true) => &mut folders,
                (true, false) => &mut paths,
                (true, true) => &mut subtrees,
            };
            group.push(glob(part));
        }
        plan.excluded = masks(&names, sensitive, "excluded names")?;
        plan.excluded_dirs = masks(&folders, sensitive, "excluded folders")?;
        plan.excluded_paths = masks(&paths, sensitive, "excluded paths")?;
        plan.excluded_subtrees = masks(&subtrees, sensitive, "excluded folders")?;
        if !rules.text.is_empty() {
            if plan.folders_only {
                return Err("Search files to look inside their contents.".into());
            }
            let mut expression = if rules.text_regex {
                rules.text.clone()
            } else {
                regex::escape(&rules.text)
            };
            if rules.whole_words {
                expression = format!(r"\b(?:{expression})\b");
            }
            let pattern = compile(&expression, sensitive, "the text expression")?;
            if pattern.is_match("") {
                return Err("The text expression must require a match in the file.".into());
            }
            plan.content = Some(pattern);
            if rules.line_search {
                plan.line_search = Some(if !rules.text_regex && !rules.text.contains(line_break) {
                    LineMode::BatchLiteral
                } else {
                    LineMode::EachLine
                });
            }
        }
        Ok(plan)
    }

    pub(super) fn skip(&self, name: &str, path: &Path, root: &Path, dir: bool) -> bool {
        if self.excluded.as_ref().is_some_and(|re| re.is_match(name))
            || (dir
                && self
                    .excluded_dirs
                    .as_ref()
                    .is_some_and(|re| re.is_match(name)))
        {
            return true;
        }
        if self.excluded_paths.is_none() && (!dir || self.excluded_subtrees.is_none()) {
            return false;
        }
        let Ok(relative) = path.strip_prefix(root) else {
            return true;
        };
        let normalized = relative.to_string_lossy().replace('\\', "/");
        self.excluded_paths
            .as_ref()
            .is_some_and(|re| re.is_match(&normalized))
            || (dir
                && self
                    .excluded_subtrees
                    .as_ref()
                    .is_some_and(|re| re.is_match(&normalized)))
    }

    pub(super) fn accepts(&self, name: &str, dir: bool) -> bool {
        !(dir && self.files_only || !dir && self.folders_only)
            && self.names.as_ref().is_none_or(|rule| rule.is_match(name))
    }
}

// Keep line numbers consistent with Go to line in the text viewer,
// including mixed line endings and Unicode paragraph separators.
pub(super) fn line_break(ch: char) -> bool {
    matches!(
        ch,
        '\r' | '\n' | '\u{c}' | '\u{85}' | '\u{2028}' | '\u{2029}'
    )
}

fn visible(ch: char) -> char {
    match ch {
        '\t' => ' ',
        ch if line_break(ch) => ' ',
        '\u{202a}'..='\u{202e}' | '\u{2066}'..='\u{2069}' => '\u{fffd}',
        _ if ch.is_control() => '\u{fffd}',
        _ => ch,
    }
}

// Only the first matching line crosses IPC. Bound the excerpt by Unicode
// scalar values even when the line or the matched text is megabytes long.
pub(super) fn excerpt(content: &str, pattern: &Regex, raw: &[u8]) -> Option<ContentHit> {
    let wide = raw.starts_with(&[0xff, 0xfe]) || raw.starts_with(&[0xfe, 0xff]);
    let start = if wide { 2 } else { raw.len() - content.len() };
    let mut result = excerpt_at(content, pattern, wide, start, 1)?;
    result.sha256 = simplefile_core::checksum::sha256_bytes(raw);
    Some(result)
}

pub(super) fn excerpt_at(
    content: &str,
    pattern: &Regex,
    wide: bool,
    start: usize,
    mut line: u32,
) -> Option<ContentHit> {
    let hit = pattern.find(content)?;
    let before = &content[..hit.start()];
    let mut line_start = 0;
    for (at, ch) in before.char_indices().filter(|&(_, ch)| line_break(ch)) {
        if ch != '\n' || at == 0 || before.as_bytes()[at - 1] != b'\r' {
            line += 1;
        }
        line_start = at + ch.len_utf8();
    }
    let prefix = &before[line_start..];
    let left = prefix.char_indices().rev().nth(47).map_or(0, |(i, _)| i);
    let mut before: String = prefix[left..].chars().map(visible).collect();
    if left > 0 {
        before.insert(0, '…');
    }
    let mut matched = hit.as_str().chars().map(visible);
    let mut text: String = matched.by_ref().take(96).collect();
    if matched.next().is_some() {
        text.push('…');
    }
    let mut after = content[hit.end()..]
        .chars()
        .take_while(|&ch| !line_break(ch))
        .map(visible);
    let mut suffix: String = after.by_ref().take(96).collect();
    if after.next().is_some() {
        suffix.push('…');
    }
    // Regex positions are UTF-8 offsets into decoded text without the BOM.
    // The file viewer addresses the original byte stream, including its BOM.
    let (offset, length) = if wide {
        (
            start + content[..hit.start()].encode_utf16().count() * 2,
            hit.as_str().encode_utf16().count() * 2,
        )
    } else {
        (start + hit.start(), hit.len())
    };
    Some(ContentHit {
        byte_offset: offset as u32,
        byte_length: length as u32,
        sha256: String::new(),
        line,
        before,
        matched: text,
        after: suffix,
    })
}
