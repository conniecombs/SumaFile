use crate::open_with_policy_generated::{DENIED_EXECUTABLE_NAMES, DENIED_TARGET_EXTENSIONS};
use crate::utils::resolve_readable_path;
use std::fs;
use std::path::{Component, Path, PathBuf};
use std::process::{Child, Command};
use std::sync::Mutex;
use std::time::{Duration, Instant, SystemTime};

fn executable_stem(path: &Path) -> String {
    path.file_stem()
        .or_else(|| path.file_name())
        .map(|name| name.to_string_lossy().to_ascii_lowercase())
        .unwrap_or_default()
}

fn executable_name_is_denied(path: &Path) -> bool {
    let stem = executable_stem(path);
    if DENIED_EXECUTABLE_NAMES.contains(&stem.as_str()) {
        return true;
    }
    // `python3.12`, `node22`: a version suffix does not make a new interpreter.
    let unversioned = stem.trim_end_matches(|c: char| c.is_ascii_digit() || c == '.');
    !unversioned.is_empty() && DENIED_EXECUTABLE_NAMES.contains(&unversioned)
}

/// The name NTFS actually opens: an alternate-data-stream suffix (`::$DATA`)
/// and trailing dots or spaces are dropped by the file system, so the deny
/// list must look at the same name.
fn effective_target_name(path: &Path) -> String {
    let name = path
        .file_name()
        .map(|name| name.to_string_lossy().into_owned())
        .unwrap_or_default();
    let without_stream = name.split(':').next().unwrap_or_default();
    without_stream.trim_end_matches(['.', ' ']).to_string()
}

fn target_extension_is_denied(path: &Path) -> bool {
    let name = effective_target_name(path);
    Path::new(&name)
        .extension()
        .map(|ext| ext.to_string_lossy().to_ascii_lowercase())
        .is_some_and(|ext| DENIED_TARGET_EXTENSIONS.contains(&ext.as_str()))
}

/// Whether the program this path leads to is on the deny list under its own
/// name. The name that was asked for is checked before links are followed, so
/// a link called `viewer.exe` that points at a shell would otherwise pass.
fn resolved_name_is_denied(path: &Path) -> bool {
    path.canonicalize()
        .is_ok_and(|resolved| executable_name_is_denied(&resolved))
}

fn contains_path_separator(value: &str) -> bool {
    value.contains('/') || value.contains('\\')
}

fn normalized_windows_path(path: &Path) -> String {
    path.to_string_lossy()
        .replace('/', "\\")
        .trim_end_matches(['\\', '/'])
        .to_ascii_lowercase()
}

fn path_is_under_root(path: &Path, root: &Path) -> bool {
    let candidate = normalized_windows_path(path);
    let trusted = normalized_windows_path(root);
    candidate == trusted || candidate.starts_with(&format!("{trusted}\\"))
}

fn trusted_application_roots() -> Vec<PathBuf> {
    let mut roots = Vec::new();
    if let Ok(value) = std::env::var("ProgramFiles") {
        let program_files = PathBuf::from(value);
        roots.push(program_files.join("WindowsApps"));
        roots.push(program_files);
    }
    if let Ok(value) = std::env::var("ProgramFiles(x86)") {
        roots.push(PathBuf::from(value));
    }
    if let Ok(value) = std::env::var("LOCALAPPDATA") {
        roots.push(PathBuf::from(value).join("Programs"));
    }
    if let Ok(value) = std::env::var("SystemRoot") {
        let system_root = PathBuf::from(value);
        roots.push(system_root.join("System32"));
        roots.push(system_root.join("SysWOW64"));
    }
    roots
}

fn is_trusted_application_root(path: &Path) -> bool {
    // Prefer a logical prefix check so WindowsApps paths stay trusted even when
    // canonicalize() is access-denied. Fall back to canonical comparison when it works.
    let roots = trusted_application_roots();
    if roots.iter().any(|root| path_is_under_root(path, root)) {
        return true;
    }
    if let Ok(canonical) = path.canonicalize() {
        return roots.iter().any(|root| {
            root.canonicalize()
                .map(|trusted| path_is_under_root(&canonical, &trusted))
                .unwrap_or(false)
        });
    }
    false
}

fn is_executable_file(path: &Path) -> bool {
    if !path.is_file() {
        return false;
    }

    matches!(
        path.extension()
            .map(|ext| ext.to_string_lossy().to_ascii_lowercase()),
        Some(ext) if ext == "exe" || ext == "com"
    )
}

fn candidate_with_platform_extensions(path: PathBuf) -> Vec<PathBuf> {
    if path.extension().is_some() {
        vec![path]
    } else {
        vec![path.with_extension("exe"), path.with_extension("com")]
    }
}

fn resolve_from_path(application: &str) -> Option<PathBuf> {
    if contains_path_separator(application) || application.contains(':') {
        return None;
    }

    let path_var = std::env::var_os("PATH")?;
    std::env::split_paths(&path_var)
        .flat_map(|dir| candidate_with_platform_extensions(dir.join(application)))
        .find(|candidate| is_executable_file(candidate))
}

fn has_parent_component(path: &Path) -> bool {
    path.components()
        .any(|component| matches!(component, Component::ParentDir))
}

fn resolve_allowed_application(application: &str) -> Result<PathBuf, String> {
    let application = application.trim();
    if application.is_empty() {
        return Err("Application cannot be empty".to_string());
    }

    let application_path = if contains_path_separator(application) || application.contains(':') {
        let path = PathBuf::from(application);
        if has_parent_component(&path) {
            return Err("Application path cannot contain '..' components".to_string());
        }
        path
    } else {
        resolve_from_path(application).ok_or_else(|| {
            format!(
                "Application '{application}' was not found on PATH. Choose an installed desktop application."
            )
        })?
    };

    if executable_name_is_denied(&application_path) || resolved_name_is_denied(&application_path) {
        return Err("Shells and scripting runtimes are not allowed for Open With".to_string());
    }

    if !is_executable_file(&application_path) {
        return Err(format!(
            "Application is not an executable file: {}",
            application_path.to_string_lossy()
        ));
    }

    if !is_trusted_application_root(&application_path) {
        return Err(format!(
            "Application is outside trusted install locations: {}",
            application_path.to_string_lossy()
        ));
    }

    Ok(application_path)
}

/// Open a file using a specific trusted desktop application.
pub fn open_file_with(path: String, application: String) -> Result<(), String> {
    let target_path = resolve_readable_path(&path)?;
    if target_path.is_dir() {
        return Err("Open With is only supported for files".to_string());
    }
    if target_extension_is_denied(target_path.as_ref()) {
        return Err("Open With does not allow executable or script payload files".to_string());
    }

    let application_path = resolve_allowed_application(&application)?;
    // Archive materializations need the temp work root kept until the launched app exits.
    let (launch_path, cleanup_root) = target_path.into_open_with_handoff();
    let child = Command::new(&application_path)
        .arg(&launch_path)
        .spawn()
        .map_err(|e| format!("failed to launch {}: {}", application_path.display(), e))?;

    if let Some(root) = cleanup_root {
        // Best-effort orphan sweep for prior Open With temps left behind when the
        // service exited before a wait thread finished (or delete was locked).
        sweep_archive_open_temps_in_background();
        schedule_materialized_temp_cleanup(child, root, HANDOFF_WINDOW);
    }

    Ok(())
}

/// The path to hand to a program that opens it on its own time: the shell's
/// default application, or Explorer showing it. Neither can be waited for,
/// so an archive entry's extracted copy is left in place for it (deleted as
/// the call returned, the program found nothing), and copies older than a
/// day are swept, beside the call and not in it.
pub fn for_the_shell(source: crate::archive::MaterializedSource) -> PathBuf {
    let (path, cleanup_root) = source.into_open_with_handoff();
    if cleanup_root.is_some() {
        sweep_archive_open_temps_in_background();
    }
    path
}

/// Sweeps the archive-open copies older than a day on a thread of its own,
/// and returns at once. Called at service start and after each Open of an
/// archive entry; a sweep runs at most once an hour. A copy is still open in
/// its program for as long as the user keeps it open, and the sweep that met
/// it ran inside every later Open, which waited.
pub fn sweep_archive_open_temps_in_background() {
    if !sweep_is_due(&LAST_SWEEP, Instant::now(), SWEEP_INTERVAL) {
        return;
    }
    let _ = std::thread::Builder::new()
        .name("sf-archive-open-sweep".into())
        .spawn(|| {
            #[cfg(test)]
            sweep_hold::wait_if_held();
            sweep_expired_archive_open_temps(ARCHIVE_OPEN_TEMP_MAX_AGE);
        });
}

/// The least time between two sweeps of the archive-open copies.
const SWEEP_INTERVAL: Duration = Duration::from_secs(60 * 60);

/// When the last sweep started; None before the first.
static LAST_SWEEP: Mutex<Option<Instant>> = Mutex::new(None);

/// Whether a sweep may start `now`, and if so, `now` is noted as its start.
fn sweep_is_due(last: &Mutex<Option<Instant>>, now: Instant, interval: Duration) -> bool {
    let mut last = last.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
    match *last {
        Some(started) if now.saturating_duration_since(started) < interval => false,
        _ => {
            *last = Some(now);
            true
        }
    }
}

/// A sweep that takes its time, as one that meets a folder it cannot
/// delete: the next one waits until the test lets it go.
#[cfg(test)]
pub(crate) mod sweep_hold {
    use std::sync::mpsc;
    use std::sync::Mutex;

    static NEXT: Mutex<Option<mpsc::Receiver<()>>> = Mutex::new(None);

    /// The next sweep waits until the returned sender sends, or is dropped.
    /// The hour between two sweeps starts again, so that one is due.
    pub(crate) fn hold_next() -> mpsc::Sender<()> {
        *super::LAST_SWEEP
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner()) = None;
        let (release, held) = mpsc::channel();
        *NEXT.lock().unwrap_or_else(|poisoned| poisoned.into_inner()) = Some(held);
        release
    }

    /// Whether a sweep has taken the hold.
    pub(crate) fn taken() -> bool {
        NEXT.lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .is_none()
    }

    pub(super) fn wait_if_held() {
        let held = NEXT
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
            .take();
        if let Some(held) = held {
            let _ = held.recv();
        }
    }
}

/// Age after which leftover `%TEMP%\SimpleFile\archive-open-*` dirs may be swept.
const ARCHIVE_OPEN_TEMP_MAX_AGE: Duration = Duration::from_secs(24 * 60 * 60);

const REMOVE_RETRY_ATTEMPTS: u32 = 8;
const REMOVE_RETRY_BASE_DELAY_MS: u64 = 250;

/// A process that ends this soon after it was started did not show the file
/// and close again: it handed the file to an instance that was already
/// running (most editors and office programs do) and left.
const HANDOFF_WINDOW: Duration = Duration::from_secs(3);

/// Wait for `child` to exit, then best-effort delete the archive materialization work root.
///
/// When the child exits within `handoff_window`, the file is most likely open
/// in another process that this one cannot wait for, so the work root is left
/// in place; the age-based sweep removes it a day later.
fn schedule_materialized_temp_cleanup(
    mut child: Child,
    cleanup_root: PathBuf,
    handoff_window: Duration,
) {
    let started = std::time::Instant::now();
    let _ = std::thread::Builder::new()
        .name("sf-archive-open-cleanup".into())
        .spawn(move || {
            let _ = child.wait();
            if started.elapsed() >= handoff_window {
                remove_path_with_retry(&cleanup_root);
            }
        });
}

/// Best-effort recursive delete with short retries for sharing/lock races.
fn remove_path_with_retry(path: &Path) {
    for attempt in 1..=REMOVE_RETRY_ATTEMPTS {
        if !path.exists() {
            return;
        }
        match fs::remove_dir_all(path) {
            Ok(()) => return,
            Err(_) if attempt < REMOVE_RETRY_ATTEMPTS => {
                let delay_ms = REMOVE_RETRY_BASE_DELAY_MS.saturating_mul(u64::from(attempt));
                std::thread::sleep(Duration::from_millis(delay_ms));
            }
            Err(_) => return,
        }
    }
}

fn archive_open_temp_base() -> PathBuf {
    std::env::temp_dir().join("SimpleFile")
}

fn is_archive_open_work_dir(name: &str) -> bool {
    name.starts_with("archive-open-")
}

/// Delete aged `archive-open-*` work roots under `%TEMP%\SimpleFile` (best-effort).
///
/// Only removes directories older than `max_age` so concurrent Open With launches
/// are not raced. Locked temps are left alone (`remove_dir_all` fails) until the next sweep.
pub(crate) fn sweep_expired_archive_open_temps(max_age: Duration) {
    let base = archive_open_temp_base();
    let entries = match fs::read_dir(&base) {
        Ok(entries) => entries,
        Err(_) => return,
    };
    let now = SystemTime::now();
    for entry in entries.flatten() {
        let Ok(file_type) = entry.file_type() else {
            continue;
        };
        if !file_type.is_dir() {
            continue;
        }
        let name = entry.file_name();
        let Some(name) = name.to_str() else {
            continue;
        };
        if !is_archive_open_work_dir(name) {
            continue;
        }
        let path = entry.path();
        let Ok(modified) = entry
            .metadata()
            .and_then(|meta| meta.modified())
            .or_else(|_| fs::metadata(&path).and_then(|meta| meta.modified()))
        else {
            continue;
        };
        let Ok(age) = now.duration_since(modified) else {
            continue;
        };
        // One attempt: a copy still open in its program stays until the
        // next sweep, and the retries meant for a program that just closed
        // would only hold up this one.
        if age >= max_age {
            let _ = fs::remove_dir_all(&path);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::{
        contains_path_separator, executable_name_is_denied, is_archive_open_work_dir,
        path_is_under_root, remove_path_with_retry, resolved_name_is_denied,
        schedule_materialized_temp_cleanup, sweep_expired_archive_open_temps, sweep_is_due,
        target_extension_is_denied,
    };
    use std::fs;
    use std::path::{Path, PathBuf};
    use std::process::{Command, Stdio};
    use std::time::{Duration, SystemTime, UNIX_EPOCH};

    #[test]
    fn denied_executable_names_include_shells_and_interpreters() {
        for name in ["cmd.exe", "powershell.exe", "python3", "node"] {
            assert!(executable_name_is_denied(Path::new(name)));
        }
    }

    /// Interpreters with a windowless variant or a version suffix, and a
    /// script extension the interpreters run, must be denied too.
    #[test]
    fn denied_executables_cover_windowless_and_versioned_interpreters() {
        for name in [
            "pythonw.exe",
            "python3.12.exe",
            "pyw.exe",
            "javaw.exe",
            "conhost.exe",
        ] {
            assert!(executable_name_is_denied(Path::new(name)), "{name}");
        }
        for target in ["evil.py", "evil.pyw", "evil.psm1"] {
            assert!(target_extension_is_denied(Path::new(target)), "{target}");
        }
    }

    /// NTFS opens `payload.exe::$DATA` and `payload.exe.` as `payload.exe`;
    /// the deny list must see through both spellings.
    #[test]
    fn denied_target_extensions_see_through_ntfs_spellings() {
        assert!(target_extension_is_denied(Path::new("payload.exe::$DATA")));
        assert!(target_extension_is_denied(Path::new("payload.exe.")));
        assert!(target_extension_is_denied(Path::new("payload.exe ")));
    }

    #[test]
    fn denied_executable_names_include_common_lolbins() {
        for name in [
            "rundll32.exe",
            "mshta.exe",
            "regsvr32.exe",
            "certutil.exe",
            "wmic.exe",
            "bitsadmin.exe",
        ] {
            assert!(executable_name_is_denied(Path::new(name)));
        }
    }

    #[test]
    fn path_separator_detection_handles_all_platform_styles() {
        assert!(contains_path_separator("C:\\Program Files\\App\\app.exe"));
        assert!(contains_path_separator("/usr/bin/app"));
        assert!(!contains_path_separator("notepad"));
    }

    #[test]
    fn open_with_denies_executable_and_script_payload_extensions() {
        for name in [
            "payload.dll",
            "payload.hta",
            "installer.msi",
            "shortcut.lnk",
            "script.ps1",
            "program.exe",
        ] {
            assert!(target_extension_is_denied(Path::new(name)));
        }
        assert!(!target_extension_is_denied(Path::new("notes.txt")));
    }

    #[test]
    fn trusted_roots_cover_notepad_and_windowsapps_without_canonicalize() {
        assert!(path_is_under_root(
            Path::new(r"C:\Windows\System32\notepad.exe"),
            Path::new(r"C:\Windows\System32"),
        ));
        assert!(path_is_under_root(
            Path::new(r"C:\Program Files\WindowsApps\Microsoft.Windows.Photos\Photos.exe"),
            Path::new(r"C:\Program Files"),
        ));
        assert!(!path_is_under_root(
            Path::new(r"C:\Users\me\AppData\Roaming\payload.exe"),
            Path::new(r"C:\Program Files"),
        ));
        assert!(!path_is_under_root(
            Path::new(r"C:\Program Files Evil\app.exe"),
            Path::new(r"C:\Program Files"),
        ));
    }

    fn unique_test_dir(label: &str) -> PathBuf {
        let unique = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos();
        let path = std::env::temp_dir().join(format!(
            "simplefile-open-with-test-{label}-{}-{unique}",
            std::process::id()
        ));
        fs::create_dir_all(&path).unwrap();
        path
    }

    #[test]
    fn archive_open_work_dir_prefix_matches_unique_work_dir_naming() {
        assert!(is_archive_open_work_dir("archive-open-123-0"));
        assert!(!is_archive_open_work_dir("archive-source-123-0"));
        assert!(!is_archive_open_work_dir("other"));
    }

    #[test]
    fn remove_path_with_retry_deletes_work_root() {
        let root = unique_test_dir("remove-retry");
        let nested = root.join("nested");
        fs::create_dir_all(&nested).unwrap();
        fs::write(nested.join("file.txt"), b"data").unwrap();
        assert!(root.exists());
        remove_path_with_retry(&root);
        assert!(!root.exists(), "work root should be removed");
    }

    #[test]
    fn schedule_cleanup_deletes_temp_after_child_exits() {
        let root = unique_test_dir("cleanup-on-exit");
        fs::write(root.join("payload.txt"), b"open-with").unwrap();

        // Short-lived process we can wait on (not routed through Open With policy).
        let child = if cfg!(windows) {
            Command::new("cmd.exe")
                .args(["/C", "exit", "0"])
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .spawn()
                .expect("spawn cmd")
        } else {
            Command::new("true")
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .spawn()
                .expect("spawn true")
        };

        schedule_materialized_temp_cleanup(child, root.clone(), Duration::ZERO);

        let deadline = SystemTime::now() + Duration::from_secs(5);
        while root.exists() && SystemTime::now() < deadline {
            std::thread::sleep(Duration::from_millis(50));
        }
        assert!(
            !root.exists(),
            "archive-open work root must be removed after child exit"
        );
    }

    /// A launcher that hands the file to a running instance exits at once.
    /// The file is still open over there, so its folder must stay.
    #[test]
    fn a_child_that_exits_inside_the_handoff_window_keeps_its_work_root() {
        let root = unique_test_dir("handoff");
        fs::write(root.join("payload.txt"), b"open-with").unwrap();
        let mut child = if cfg!(windows) {
            Command::new("cmd.exe")
                .args(["/C", "exit", "0"])
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .spawn()
                .expect("spawn cmd")
        } else {
            Command::new("true")
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .spawn()
                .expect("spawn true")
        };
        // The child has already ended when the cleanup thread starts waiting.
        let _ = child.wait();

        schedule_materialized_temp_cleanup(child, root.clone(), Duration::from_secs(600));

        std::thread::sleep(Duration::from_millis(400));
        assert!(
            root.join("payload.txt").exists(),
            "the handed-off file was deleted"
        );
        let _ = fs::remove_dir_all(root);
    }

    /// The deny list is applied to the program a link leads to, not only to
    /// the link's own name.
    #[test]
    fn a_link_to_a_denied_program_is_denied() {
        let root = unique_test_dir("denied-link");
        let shell = root.join(if cfg!(windows) { "cmd.exe" } else { "cmd" });
        let viewer = root.join(if cfg!(windows) {
            "viewer.exe"
        } else {
            "viewer"
        });
        fs::write(&shell, b"not really a shell").unwrap();
        #[cfg(windows)]
        let linked = std::os::windows::fs::symlink_file(&shell, &viewer);
        #[cfg(unix)]
        let linked = std::os::unix::fs::symlink(&shell, &viewer);
        if linked.is_err() {
            // Creating a link needs a privilege this account does not have.
            let _ = fs::remove_dir_all(root);
            return;
        }

        assert!(!executable_name_is_denied(&viewer));
        assert!(resolved_name_is_denied(&viewer));
        assert!(!resolved_name_is_denied(&root.join("missing.exe")));
        let plain = root.join(if cfg!(windows) { "notes.exe" } else { "notes" });
        fs::write(&plain, b"plain").unwrap();
        assert!(!resolved_name_is_denied(&plain));

        let _ = fs::remove_dir_all(root);
    }

    /// The first sweep, at service start, always runs; after it, one an hour.
    #[test]
    fn a_sweep_runs_at_most_once_an_hour() {
        let last = std::sync::Mutex::new(None);
        let hour = Duration::from_secs(60 * 60);
        let start = std::time::Instant::now();
        assert!(sweep_is_due(&last, start, hour));
        assert!(!sweep_is_due(&last, start, hour));
        assert!(!sweep_is_due(
            &last,
            start + Duration::from_secs(59 * 60),
            hour
        ));
        assert!(sweep_is_due(&last, start + hour, hour));
        assert!(!sweep_is_due(
            &last,
            start + hour + Duration::from_secs(1),
            hour
        ));
    }

    #[test]
    fn sweep_expired_archive_open_temps_only_removes_aged_open_dirs() {
        let base = std::env::temp_dir().join("SimpleFile");
        fs::create_dir_all(&base).unwrap();

        let unique = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos();
        let stale = base.join(format!("archive-open-stale-{unique}-0"));
        let fresh = base.join(format!("archive-open-fresh-{unique}-0"));
        let other = base.join(format!("archive-source-{unique}-0"));
        fs::create_dir_all(&stale).unwrap();
        fs::create_dir_all(&fresh).unwrap();
        fs::create_dir_all(&other).unwrap();
        fs::write(stale.join("a.txt"), b"stale").unwrap();
        fs::write(fresh.join("b.txt"), b"fresh").unwrap();
        fs::write(other.join("c.txt"), b"other").unwrap();

        // Force stale mtime into the past.
        let old = std::time::UNIX_EPOCH + Duration::from_secs(1_600_000_000);
        crate::file_ops::set_path_times(&stale, fs::FileTimes::new().set_modified(old))
            .expect("set stale mtime");

        sweep_expired_archive_open_temps(Duration::from_secs(60));

        assert!(!stale.exists(), "aged archive-open dir should be swept");
        assert!(fresh.exists(), "recent archive-open dir must be kept");
        assert!(other.exists(), "non-open work dirs must be untouched");

        let _ = fs::remove_dir_all(&fresh);
        let _ = fs::remove_dir_all(&other);
    }
}
