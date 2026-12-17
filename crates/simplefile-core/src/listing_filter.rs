//! A pane's filter is parsed once per edit, never once per file. The WinUI fallback and
//! the service run the same examples in ipc/fixtures/folder-filters.json.
use crate::models::FileEntry;
use crate::native_accel::contains_case_insensitive;

#[derive(Default)]
pub(crate) struct ListingFilter {
    includes: Vec<Pattern>,
    excludes: Vec<Pattern>,
    folder: Option<bool>,
    minimum: Option<u64>,
    maximum: Option<u64>,
    invalid: bool,
}

enum Pattern {
    Contains(String),
    EndsWith(String),
    Mask(String),
}

impl Pattern {
    fn new(value: &str) -> Self {
        if let Some(suffix) = value.strip_prefix('*') {
            if suffix.is_ascii() && !suffix.contains(['*', '?']) {
                return Self::EndsWith(suffix.to_string());
            }
        }
        if value.contains(['*', '?']) {
            Self::Mask(value.to_string())
        } else {
            Self::Contains(value.to_string())
        }
    }

    fn matches(&self, name: &str) -> bool {
        match self {
            Self::Contains(value) => contains_case_insensitive(name, value),
            Self::EndsWith(suffix) => name
                .as_bytes()
                .get(name.len().saturating_sub(suffix.len())..)
                .is_some_and(|tail| tail.eq_ignore_ascii_case(suffix.as_bytes())),
            Self::Mask(mask) => wildcard(mask, name),
        }
    }

    fn capacity(&self) -> usize {
        match self {
            Self::Contains(text) | Self::EndsWith(text) | Self::Mask(text) => text.capacity(),
        }
    }
}

// The last star owns any retry. A question mark consumes one Unicode scalar, including
// supplementary characters, and a mask cannot recursively expand the stack.
fn wildcard(mut mask: &str, mut name: &str) -> bool {
    let mut star = None;
    while let Some(actual) = name.chars().next() {
        match mask.chars().next() {
            Some('*') => {
                mask = &mask[1..];
                if mask.is_empty() {
                    return true;
                }
                star = Some((mask, name));
            }
            Some(ch)
                if ch == '?' || ch == actual || ch.to_uppercase().eq(actual.to_uppercase()) =>
            {
                mask = &mask[ch.len_utf8()..];
                name = &name[actual.len_utf8()..];
            }
            _ => {
                let Some((resume, previous)) = star else {
                    return false;
                };
                let Some(next) = previous.chars().next() else {
                    return false;
                };
                name = &previous[next.len_utf8()..];
                mask = resume;
                star = Some((mask, name));
            }
        }
    }
    mask.bytes().all(|ch| ch == b'*')
}

fn bytes(text: &str) -> Option<u64> {
    let digits = text.bytes().take_while(u8::is_ascii_digit).count();
    let amount = text[..digits].parse::<u64>().ok()?;
    let factor = match text[digits..].trim() {
        "" | "b" => 1,
        "kb" => 1_000,
        "mb" => 1_000_000,
        "gb" => 1_000_000_000,
        "tb" => 1_000_000_000_000,
        "kib" => 1 << 10,
        "mib" => 1 << 20,
        "gib" => 1 << 30,
        "tib" => 1 << 40,
        _ => return None,
    };
    amount.checked_mul(factor)
}

impl ListingFilter {
    pub(crate) fn new(query: Option<&str>) -> Self {
        Self::parse(query.unwrap_or_default().trim()).unwrap_or_else(|| Self {
            invalid: true,
            ..Self::default()
        })
    }

    fn parse(query: &str) -> Option<Self> {
        let mut result = Self::default();
        if query.is_empty() {
            return Some(result);
        }
        if query.encode_utf16().count() > 2048 {
            return None;
        }
        // A semicolon or leading exclamation mark is ordinary Windows filename text.
        // Only characters not valid in a filename switch the input into expression mode.
        if !query.contains(['*', '?', ':']) {
            result.includes.push(Pattern::Contains(query.to_owned()));
            return Some(result);
        }
        if query
            .get(..5)
            .is_some_and(|s| s.eq_ignore_ascii_case("name:"))
        {
            result
                .includes
                .push(Pattern::Contains(query[5..].trim().to_owned()));
            return Some(result);
        }
        for (index, part) in query
            .split(';')
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .enumerate()
        {
            if index >= 32 {
                return None;
            }
            if let Some((key, arg)) = part.split_once(':') {
                let arg = arg.trim().to_ascii_lowercase();
                match key.trim().to_ascii_lowercase().as_str() {
                    "kind" => result.set_kind(match arg.as_str() {
                        "file" | "files" => false,
                        "folder" | "folders" => true,
                        _ => return None,
                    })?,
                    "size" => result.limit(&arg)?,
                    _ => return None,
                }
            } else if let Some(exclude) = part.strip_prefix('!') {
                let exclude = exclude.trim();
                if exclude.is_empty() {
                    return None;
                }
                result.excludes.push(Pattern::new(exclude));
            } else {
                result.includes.push(Pattern::new(part));
            }
        }
        Some(result)
    }

    fn set_kind(&mut self, folder: bool) -> Option<()> {
        if self.folder.is_some_and(|current| current != folder) {
            return None;
        }
        self.folder = Some(folder);
        Some(())
    }

    fn limit(&mut self, arg: &str) -> Option<()> {
        self.set_kind(false)?;
        let op = ["<=", ">=", ">", "<", "="]
            .into_iter()
            .find(|op| arg.starts_with(op))
            .unwrap_or("");
        let value = bytes(arg[op.len()..].trim())?;
        if !op.starts_with('<') {
            let min = if op == ">" {
                value.checked_add(1)?
            } else {
                value
            };
            self.minimum = Some(self.minimum.unwrap_or(0).max(min));
        }
        if !op.starts_with('>') {
            let max = if op == "<" {
                value.checked_sub(1)?
            } else {
                value
            };
            self.maximum = Some(self.maximum.unwrap_or(u64::MAX).min(max));
        }
        (self.minimum.unwrap_or(0) <= self.maximum.unwrap_or(u64::MAX)).then_some(())
    }

    pub(crate) fn matches(&self, entry: &FileEntry) -> bool {
        !self.invalid
            && self.folder.is_none_or(|folder| folder == entry.is_dir)
            && self.minimum.is_none_or(|min| entry.size >= min)
            && self.maximum.is_none_or(|max| entry.size <= max)
            && (self.includes.is_empty()
                || self.includes.iter().any(|rule| rule.matches(&entry.name)))
            && !self.excludes.iter().any(|rule| rule.matches(&entry.name))
    }

    pub(crate) fn retained_bytes(&self) -> usize {
        (self.includes.capacity() + self.excludes.capacity()) * std::mem::size_of::<Pattern>()
            + self
                .includes
                .iter()
                .chain(&self.excludes)
                .map(Pattern::capacity)
                .sum::<usize>()
    }
}
