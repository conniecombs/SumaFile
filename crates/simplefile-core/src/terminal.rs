use crate::utils::validate_existing_path_no_resolve;
use std::path::Path;
use std::process::Command;

pub fn open_terminal(path: String) -> Result<(), String> {
    let directory = validate_terminal_directory(&path)?;
    let mut command = Command::new("powershell");
    command.args(terminal_args(&directory));
    spawn_terminal(&mut command)
}

/// The folder never appears in a PowerShell string: a single-quoted string
/// ends at any of five quote characters (`'` and U+2018 to U+201B), all of
/// them legal in a folder's name, and a name with one could end the string
/// and run what follows it. The command is passed encoded, and the folder
/// inside it too; base64 holds no character that ends a string.
fn terminal_args(directory: &Path) -> Vec<String> {
    vec![
        "-NoExit".into(),
        "-EncodedCommand".into(),
        utf16le_base64(&set_location_command(directory)),
    ]
}

/// `Set-Location` to `directory`, which the command decodes from base64.
fn set_location_command(directory: &Path) -> String {
    format!(
        "Set-Location -LiteralPath ([Text.Encoding]::Unicode.GetString([Convert]::FromBase64String('{}')))",
        base64_of_utf16le(&wide(directory))
    )
}

/// The path as UTF-16, exactly as Windows holds it.
#[cfg(windows)]
fn wide(path: &Path) -> Vec<u16> {
    use std::os::windows::ffi::OsStrExt;
    path.as_os_str().encode_wide().collect()
}

#[cfg(not(windows))]
fn wide(path: &Path) -> Vec<u16> {
    path.to_string_lossy().encode_utf16().collect()
}

fn utf16le_base64(text: &str) -> String {
    base64_of_utf16le(&text.encode_utf16().collect::<Vec<_>>())
}

fn base64_of_utf16le(units: &[u16]) -> String {
    use base64::Engine;

    let bytes: Vec<u8> = units.iter().flat_map(|unit| unit.to_le_bytes()).collect();
    base64::engine::general_purpose::STANDARD.encode(bytes)
}

pub fn open_powershell_admin(path: String) -> Result<(), String> {
    let directory = validate_terminal_directory(&path)?;
    let encoded = powershell_encoded_command(&directory);

    let mut command = Command::new("powershell");
    command
        .arg("-NoProfile")
        .arg("-ExecutionPolicy")
        .arg("Bypass")
        .arg("-EncodedCommand")
        .arg(encoded);
    spawn_terminal(&mut command)
}

fn validate_terminal_directory(path: &str) -> Result<std::path::PathBuf, String> {
    let path = validate_existing_path_no_resolve(path)?;
    if !path.is_dir() {
        return Err("Terminal can only be opened for directories".to_string());
    }
    Ok(path)
}

fn spawn_terminal(command: &mut Command) -> Result<(), String> {
    command
        .spawn()
        .map(|_| ())
        .map_err(|error| format!("Failed to open terminal: {error}"))
}

fn powershell_encoded_command(path: &Path) -> String {
    // The elevated PowerShell gets its command encoded as well: nothing of
    // the folder is quoted at either level.
    let command = format!(
        "Start-Process PowerShell -Verb RunAs -ArgumentList '-NoExit','-EncodedCommand','{}'",
        utf16le_base64(&set_location_command(path))
    );
    utf16le_base64(&command)
}

#[cfg(test)]
mod tests {
    use super::{powershell_encoded_command, terminal_args};
    use base64::Engine;
    use std::path::Path;

    fn decode(encoded: &str) -> String {
        let bytes = base64::engine::general_purpose::STANDARD
            .decode(encoded)
            .unwrap();
        let utf16: Vec<u16> = bytes
            .chunks(2)
            .map(|pair| u16::from_le_bytes([pair[0], pair[1]]))
            .collect();
        String::from_utf16(&utf16).unwrap()
    }

    /// The text between the first `'` after `after` and the next `'`.
    fn quoted_after<'a>(text: &'a str, after: &str) -> &'a str {
        let start = text
            .find(after)
            .unwrap_or_else(|| panic!("{after:?} in {text:?}"))
            + after.len();
        let rest = &text[start..];
        let open = rest.find('\'').unwrap() + 1;
        let close = rest[open..].find('\'').unwrap() + open;
        &rest[open..close]
    }

    /// PowerShell ends a single-quoted string at any of these five, not only
    /// at the ASCII one, so no escaping of the ASCII quote alone keeps a
    /// folder name inside the string.
    const QUOTES: [char; 5] = ['\'', '\u{2018}', '\u{2019}', '\u{201A}', '\u{201B}'];

    /// Base64 only: nothing a folder's name holds can end a string.
    fn assert_only_base64(literal: &str) {
        assert!(
            literal
                .chars()
                .all(|c| c.is_ascii_alphanumeric() || matches!(c, '+' | '/' | '=')),
            "{literal:?}"
        );
    }

    /// The path, as the `Set-Location` of `command` decodes it.
    fn location_of(command: &str) -> String {
        assert!(
            command.starts_with("Set-Location -LiteralPath "),
            "{command}"
        );
        let encoded = quoted_after(command, "FromBase64String(");
        assert_only_base64(encoded);
        decode(encoded)
    }

    #[test]
    fn a_terminal_gets_its_folder_without_quoting_it() {
        for quote in QUOTES {
            let path = format!(r"C:\x\dir{quote}; calc; {quote}\Bob{quote}s Docs");
            let args = terminal_args(Path::new(&path));
            assert_eq!(args[..2], ["-NoExit", "-EncodedCommand"]);
            assert_only_base64(&args[2]);
            for quote in QUOTES {
                assert!(!args.iter().any(|arg| arg.contains(quote)), "{args:?}");
            }
            assert_eq!(location_of(&decode(&args[2])), path);
        }
    }

    #[test]
    fn an_administrator_terminal_gets_its_folder_without_quoting_it() {
        for quote in QUOTES {
            let path = format!(r"C:\x\dir{quote}{quote}; calc; {quote}{quote}\a");
            let outer = decode(&powershell_encoded_command(Path::new(&path)));
            assert!(
                outer.starts_with(
                    "Start-Process PowerShell -Verb RunAs -ArgumentList '-NoExit','-EncodedCommand','"
                ),
                "{outer}"
            );
            for quote in &QUOTES[1..] {
                assert!(!outer.contains(*quote), "{outer}");
            }
            let inner = quoted_after(&outer, "'-EncodedCommand',");
            assert_only_base64(inner);
            assert_eq!(location_of(&decode(inner)), path);
        }
    }

    #[test]
    fn a_plain_folder_is_unchanged() {
        let args = terminal_args(Path::new(r"C:\Users\me"));
        assert_eq!(location_of(&decode(&args[2])), r"C:\Users\me");
    }
}
