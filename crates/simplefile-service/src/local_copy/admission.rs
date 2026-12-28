//! Path ownership inside the process holding the profile lease. Storage
//! concurrency and bandwidth still belong to the transfer worker.

use std::collections::HashMap;
use std::fs::{self, File, OpenOptions};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::os::windows::io::AsRawHandle;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex, MutexGuard};
use sumafile_transfer::staging::{file_id_from_handle, FileIdentity};
use sumafile_transfer::volume;
use windows_sys::Win32::Foundation::ERROR_FILE_NOT_FOUND;
use windows_sys::Win32::Globalization::{CompareStringOrdinal, CSTR_EQUAL};
use windows_sys::Win32::Storage::FileSystem::{
    FileCaseSensitiveInfo, GetFileInformationByHandleEx, FILE_ATTRIBUTE_DEVICE,
    FILE_ATTRIBUTE_OFFLINE, FILE_ATTRIBUTE_REPARSE_POINT, FILE_CASE_SENSITIVE_INFO,
    FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT, FILE_READ_ATTRIBUTES,
    FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE,
};

// Match the default transfer lane. Also bound the number of handles any
// one operation may pin, including the ancestors of each requested path.
const MAX_ACTIVE: usize = 8;
const MAX_HANDLES: usize = 256;

// The engine can outlive every UI. Stop granting new ownership as soon as
// Windows reports session end, without relying on an IPC shutdown callback.
// A worker which already committed acceptance still owns its normal receipt.
pub(super) fn require_session() -> Result<(), String> {
    use windows_sys::Win32::UI::WindowsAndMessaging::{GetSystemMetrics, SM_SHUTTINGDOWN};
    // SAFETY: this metric has no input or output pointers.
    if unsafe { GetSystemMetrics(SM_SHUTTINGDOWN) } != 0 {
        return Err("Windows is ending this session".into());
    }
    Ok(())
}

#[derive(Default)]
struct State {
    frozen: bool,
    active: HashMap<String, Vec<Scope>>,
}

#[derive(Clone, Default)]
pub(super) struct Admission(Arc<Mutex<State>>);

#[must_use]
pub(super) struct Reservation {
    admission: Admission,
    id: String,
    pins: Vec<File>,
}

#[must_use]
pub(super) struct Freeze(Admission);

impl Reservation {
    pub(super) fn require_folder(
        &self,
        source: &File,
        kind: super::folder::Creation,
    ) -> Result<(), String> {
        let identity = file_id_from_handle(source).ok_or("Cannot identify the source directory")?;
        let state = self.admission.state()?;
        let Some([from, to]) = state.active.get(&self.id).map(Vec::as_slice) else {
            return Err("Expected two reserved directory paths".into());
        };
        if from.write
            || !to.write
            || identity.1 == 0
            || from.leaf.object != Some(identity)
            || identity.0 != from.leaf.parent.0
            || (identity.0 != to.leaf.parent.0) != (kind == super::folder::Creation::CrossVolume)
            || to.leaf.object.is_some()
        {
            return Err("The directory selection changed or the destination is occupied".into());
        }
        Ok(())
    }

    pub(super) fn require_replacement(&self, source: &File, existing: &File) -> Result<(), String> {
        let input = file_id_from_handle(source).ok_or("Cannot identify the copy source")?;
        let original = file_id_from_handle(existing).ok_or("Cannot identify the original")?;
        let state = self.admission.state()?;
        let Some([from, occupied, ready, kept]) = state.active.get(&self.id).map(Vec::as_slice)
        else {
            return Err("Replacement requires four reserved names".into());
        };
        if from.write
            || !occupied.write
            || !ready.write
            || !kept.write
            || input == original
            || input.1 == 0
            || original.1 == 0
            || from.leaf.object != Some(input)
            || occupied.leaf.object != Some(original)
            || occupied.leaf.parent != ready.leaf.parent
            || kept.leaf.parent.0 != original.0
            || ready.leaf.object.is_some()
            || kept.leaf.object.is_some()
        {
            return Err("The replacement selection changed or a retention name is occupied".into());
        }
        Ok(())
    }

    pub(super) fn require_verified_move(&self, source: &File) -> Result<(), String> {
        let identity = file_id_from_handle(source).ok_or("Cannot identify move source")?;
        let state = self.admission.state()?;
        let Some([from, output, kept, undo]) = state.active.get(&self.id).map(Vec::as_slice) else {
            return Err("Expected four reserved move paths".into());
        };
        if !from.write
            || from.leaf.object != Some(identity)
            || identity.1 == 0
            || kept.leaf.parent.0 != identity.0
            || output.leaf.parent != undo.leaf.parent
            || [output, kept, undo]
                .iter()
                .any(|s| !s.write || s.leaf.object.is_some())
        {
            return Err("A move path changed or a reserved name is occupied".into());
        }
        Ok(())
    }

    // Reads of the two reviewed files are distinct from the single write.
    // An existing short-name alias also has an object ID and is not vacant.
    pub(super) fn require_alternate(&self, source: &File, existing: &File) -> Result<(), String> {
        let input = file_id_from_handle(source).ok_or("Cannot identify the copy source")?;
        let original = file_id_from_handle(existing).ok_or("Cannot identify the existing file")?;
        let state = self.admission.state()?;
        let Some([from, occupied, to]) = state.active.get(&self.id).map(Vec::as_slice) else {
            return Err("Keep both requires three reserved names".into());
        };
        if from.write
            || occupied.write
            || !to.write
            || input == original
            || input.1 == 0
            || original.1 == 0
            || from.leaf.object != Some(input)
            || occupied.leaf.object != Some(original)
            || occupied.leaf.parent != to.leaf.parent
            || to.leaf.object.is_some()
        {
            return Err("The reviewed files changed or the alternate name is occupied".into());
        }
        Ok(())
    }

    /// The original object's claim follows the file through the rename.
    /// Both directory entries remain reserved until the receipt commits.
    pub(super) fn move_vacant(&self, file: &File) -> Result<bool, String> {
        let identity = file_id_from_handle(file).ok_or("Cannot identify the move source")?;
        let state = self.admission.state()?;
        let Some([from, to]) = state.active.get(&self.id).map(Vec::as_slice) else {
            return Err("A move requires two reserved names".into());
        };
        if !from.write
            || !to.write
            || identity.1 == 0
            || from.leaf.object != Some(identity)
            || identity.0 != from.leaf.parent.0
            || identity.0 != to.leaf.parent.0
        {
            return Err("Expected the selected file and its target on the same volume".into());
        }
        Ok(to.leaf.object.is_none())
    }
}

impl Admission {
    fn state(&self) -> Result<MutexGuard<'_, State>, String> {
        self.0.lock().map_err(|_| "Profile admission failed".into())
    }

    pub(super) fn try_reserve(
        &self,
        operation_id: &str,
        reads: &[&Path],
        writes: &[&Path],
    ) -> Result<Reservation, String> {
        require_session()?;
        if operation_id.trim().is_empty() || (reads.is_empty() && writes.is_empty()) {
            return Err("Missing operation or path".into());
        }
        // Count probes too. A freeze must not report a drained profile while
        // another thread is acquiring handles. No file I/O under the mutex.
        {
            let mut state = self.state()?;
            if state.frozen || state.active.len() >= MAX_ACTIVE {
                return Err("Profile admission is frozen or full".into());
            }
            if state.active.contains_key(operation_id) {
                return Err("Operation already active".into());
            }
            state.active.insert(operation_id.into(), Vec::new());
        }
        let mut reservation = Reservation {
            admission: self.clone(),
            id: operation_id.into(),
            pins: Vec::new(),
        };
        let scopes = capture(reads, writes, &mut reservation.pins)?;
        {
            let mut state = self.state()?;
            for (index, scope) in scopes.iter().enumerate() {
                for other in scopes[..index]
                    .iter()
                    .chain(state.active.values().flatten())
                {
                    if scope.conflicts(other)? {
                        return Err("Overlapping file operation".into());
                    }
                }
            }
            state.active.insert(operation_id.into(), scopes);
        }
        // Other requests now see the whole reservation. Re-open every name,
        // including absent destinations, before giving the worker authority.
        let fresh = capture(reads, writes, &mut Vec::new())?;
        require_session()?;
        let state = self.state()?;
        if state.frozen || state.active.get(operation_id) != Some(&fresh) {
            return Err("Profile frozen or path identity changed during admission".into());
        }
        Ok(reservation)
    }

    /// Bind the staged handle before the exclusive rename. While the receipt
    /// is being recorded, another spelling (including a new hard link) can
    /// already identify the published file. Keep the original name claim too.
    pub(super) fn bind_publication(
        &self,
        operation_id: &str,
        staged: FileIdentity,
    ) -> Result<(), String> {
        self.bind_stage(operation_id, staged, false)
    }

    pub(super) fn bind_stage(
        &self,
        operation_id: &str,
        staged: FileIdentity,
        replacing: bool,
    ) -> Result<(), String> {
        let mut state = self.state()?;
        if staged.1 == 0
            || state.active.values().flatten().any(|scope| {
                scope.leaf.object == Some(staged)
                    || scope
                        .ancestors
                        .iter()
                        .any(|entry| entry.object == Some(staged))
            })
        {
            return Err("Unknown or already reserved staging identity".into());
        }
        let scopes = state
            .active
            .get_mut(operation_id)
            .ok_or("No active reservation")?;
        let target = if replacing {
            // Keep the occupied target's identity and the retention name
            // protected. The staged object's claim follows both renames.
            let [_, occupied, ready, kept] = scopes.as_mut_slice() else {
                return Err("Missing replacement reservations".into());
            };
            if !occupied.write || occupied.leaf.object.is_none() || !ready.write || !kept.write {
                return Err("Invalid replacement reservations".into());
            }
            ready
        } else if let [from, output, kept, undo] = scopes.as_mut_slice() {
            if !from.write
                || from.leaf.object.is_none()
                || !output.write
                || !kept.write
                || !undo.write
            {
                return Err("Invalid verified move reservations".into());
            }
            output
        } else {
            let mut writes = scopes.iter_mut().filter(|scope| scope.write);
            let only = writes.next().ok_or("No reserved destination")?;
            if writes.next().is_some() {
                return Err("Expected a single publication".into());
            }
            only
        };
        if target.leaf.object.is_some() || target.leaf.parent.0 != staged.0 {
            return Err("Expected one absent destination on the staging volume".into());
        }
        // A freeze stops new grants. It must still let existing grants finish.
        target.leaf.object = Some(staged);
        Ok(())
    }

    pub(super) fn freeze(&self) -> Result<Freeze, String> {
        let mut state = self.state()?;
        if state.frozen {
            return Err("Profile already frozen".into());
        }
        state.frozen = true;
        Ok(Freeze(self.clone()))
    }
}

impl Drop for Reservation {
    fn drop(&mut self) {
        self.pins.clear();
        if let Ok(mut state) = self.admission.state() {
            state.active.remove(&self.id);
        }
    }
}

impl Freeze {
    pub(super) fn is_drained(&self) -> Result<bool, String> {
        Ok(self.0.state()?.active.is_empty())
    }
}

impl Drop for Freeze {
    fn drop(&mut self) {
        if let Ok(mut state) = self.0.state() {
            state.frozen = false;
        }
    }
}

#[derive(PartialEq, Eq)]
struct Entry {
    parent: FileIdentity,
    name: Vec<u16>,
    object: Option<FileIdentity>,
}

impl Entry {
    fn overlaps(&self, other: &Self) -> Result<bool, String> {
        // Object identity includes hard links and existing short names.
        // Name ownership survives a create or replacement at the same path.
        if self.object.is_some() && self.object == other.object {
            return Ok(true);
        }
        Ok(self.parent == other.parent && ordinal_equal(&self.name, &other.name)?)
    }
}

#[derive(PartialEq, Eq)]
struct Scope {
    write: bool,
    ancestors: Vec<Entry>,
    leaf: Entry,
}

impl Scope {
    fn conflicts(&self, other: &Self) -> Result<bool, String> {
        if !self.write && !other.write {
            return Ok(false);
        }
        // Compare each leaf to the other path, never two ancestors. Siblings
        // may write concurrently even though their parents are identical.
        for entry in &other.ancestors {
            if self.leaf.overlaps(entry)? {
                return Ok(true);
            }
        }
        for entry in &self.ancestors {
            if other.leaf.overlaps(entry)? {
                return Ok(true);
            }
        }
        self.leaf.overlaps(&other.leaf)
    }
}

pub(super) fn same_name(a: &str, b: &str) -> Result<bool, String> {
    ordinal_equal(
        &a.encode_utf16().collect::<Vec<_>>(),
        &b.encode_utf16().collect::<Vec<_>>(),
    )
}

// The durable index predates folder identities. After a crash a directory
// could have been renamed, so reserve the unresolved leaf in *all* folders.
pub(super) fn pending_overlap(a: &str, b: &str) -> Result<bool, String> {
    let a: Vec<_> = a.split('\\').collect();
    let b: Vec<_> = b.split('\\').collect();
    let mut common = 0;
    while common + 1 < a.len().min(b.len()) && same_name(a[common], b[common])? {
        common += 1;
    }
    for (leaf, other) in [(a[a.len() - 1], &b), (b[b.len() - 1], &a)] {
        for part in &other[common..] {
            if same_name(leaf, part)? {
                return Ok(true);
            }
        }
    }
    Ok(false)
}

fn ordinal_equal(a: &[u16], b: &[u16]) -> Result<bool, String> {
    let length = |name: &[u16]| i32::try_from(name.len()).map_err(|_| "Name too long");
    // SAFETY: both slices remain live and their lengths are in UTF-16 units.
    match unsafe { CompareStringOrdinal(a.as_ptr(), length(a)?, b.as_ptr(), length(b)?, 1) } {
        0 => Err("Cannot compare Windows names".into()),
        result => Ok(result == CSTR_EQUAL),
    }
}

fn capture(reads: &[&Path], writes: &[&Path], pins: &mut Vec<File>) -> Result<Vec<Scope>, String> {
    let mut scopes = Vec::new();
    for (paths, write) in [(reads, false), (writes, true)] {
        for path in paths {
            scopes.push(inspect(path, write, pins)?);
        }
    }
    Ok(scopes)
}

pub(super) fn validate_part(name: &str) -> Result<(), String> {
    simplefile_core::utils::validate_name(name)?;
    let stem = name
        .split('.')
        .next()
        .unwrap_or_default()
        .trim_end()
        .to_ascii_uppercase();
    if name.encode_utf16().count() > 255
        || matches!(stem.as_str(), "CONIN$" | "CONOUT$")
        || ["COM", "LPT"]
            .iter()
            .any(|prefix| matches!(stem.strip_prefix(prefix), Some("¹" | "²" | "³")))
    {
        return Err("Unsupported Windows name".into());
    }
    Ok(())
}

fn inspect(path: &Path, write: bool, pins: &mut Vec<File>) -> Result<Scope, String> {
    let raw = path.to_str().ok_or("Invalid local path")?;
    if !matches!(raw.as_bytes(), [drive, b':', b'\\', ..] if drive.is_ascii_alphabetic()) {
        return Err("Expected a local drive path".into());
    }
    let mut at = PathBuf::from(&raw[..3]);
    let wide: Vec<_> = raw[..3].encode_utf16().chain([0]).collect();
    let local = if super::BACKGROUND {
        volume::is_local_data_volume(&at)
    } else {
        volume::is_local_fixed_volume(&at)
    };
    if !local
        || volume::windows_volume_file_system(&wide).as_deref() != Some("NTFS")
        || fs::canonicalize(&at)
            .map_err(|e| e.to_string())?
            .parent()
            .is_some()
    {
        return Err("Expected a supported local NTFS drive".into());
    }
    let mut parent = pin(&at, true, false, pins)?.ok_or("Missing volume root")?;
    let mut ancestors = Vec::new();
    let mut names = raw[3..].split('\\').peekable();
    while let Some(name) = names.next() {
        validate_part(name)?;
        let leaf = names.peek().is_none();
        at.push(name);
        let object = pin(&at, !leaf, write && leaf, pins)?;
        let entry = Entry {
            parent,
            name: name.encode_utf16().collect(),
            object,
        };
        if leaf {
            return Ok(Scope {
                write,
                ancestors,
                leaf: entry,
            });
        }
        ancestors.push(entry);
        parent = object.ok_or("Missing parent folder")?;
    }
    Err("Missing file name".into())
}

fn pin(
    path: &Path,
    ancestor: bool,
    write: bool,
    pins: &mut Vec<File>,
) -> Result<Option<FileIdentity>, String> {
    if pins.len() >= MAX_HANDLES {
        return Err("Too many paths in one reservation".into());
    }
    let mut options = OpenOptions::new();
    options.custom_flags(FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS);
    if write {
        // Do not prevent the admitted writer from changing its own leaf.
        options
            .access_mode(FILE_READ_ATTRIBUTES)
            .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE);
    } else {
        // Renaming a staged file into a folder requires write sharing on
        // that folder. The directory entry itself cannot be renamed.
        options.read(true).share_mode(if ancestor {
            FILE_SHARE_READ | FILE_SHARE_WRITE
        } else {
            FILE_SHARE_READ
        });
    }
    let handle = match options.open(path) {
        Ok(file) => file,
        Err(e) if write && e.raw_os_error() == Some(ERROR_FILE_NOT_FOUND as i32) => {
            return Ok(None)
        }
        Err(e) => return Err(format!("Cannot reserve [{}]: {e}", path.display())),
    };
    let meta = handle.metadata().map_err(|e| e.to_string())?;
    if meta.file_attributes()
        & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_OFFLINE | FILE_ATTRIBUTE_DEVICE)
        != 0
        || !(meta.is_dir() || !ancestor && meta.is_file())
    {
        return Err("Expected an ordinary file or folder".into());
    }
    if meta.is_dir() {
        let mut info = FILE_CASE_SENSITIVE_INFO::default();
        // SAFETY: the handle is live and the buffer matches the information class.
        let ok = unsafe {
            GetFileInformationByHandleEx(
                handle.as_raw_handle() as _,
                FileCaseSensitiveInfo,
                (&mut info as *mut FILE_CASE_SENSITIVE_INFO).cast(),
                std::mem::size_of_val(&info) as u32,
            )
        };
        if ok == 0 || info.Flags != 0 {
            return Err("Expected a case-insensitive NTFS folder".into());
        }
    }
    let id = file_id_from_handle(&handle).ok_or("Cannot establish local file identity")?;
    pins.push(handle);
    Ok(Some(id))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Barrier;
    use std::thread;

    fn fixture(check: impl FnOnce(&Admission, &Path)) {
        let root = std::env::temp_dir().join(format!(
            "sumafile-admission-{}-{}",
            std::process::id(),
            crate::progress::generate_transfer_operation_id()
        ));
        fs::create_dir(&root).unwrap();
        let admission = Admission::default();
        check(&admission, &root);
        assert!(admission.freeze().unwrap().is_drained().unwrap());
        fs::remove_dir_all(root).unwrap();
    }

    // These are path footprints only. The pilot RPCs still accept single-file
    // copies. Check that neither participant would fail in isolation, then
    // keep both results alive until both competing probes have returned.
    type Footprint<'a> = (&'a str, &'a [&'a Path], &'a [&'a Path]);

    fn race(gate: &Admission, left: Footprint<'_>, right: Footprint<'_>, expected: usize) {
        let contenders = [left, right];
        for (id, reads, writes) in contenders {
            drop(gate.try_reserve(id, reads, writes).unwrap());
        }
        let ready = Barrier::new(2);
        let held = thread::scope(|threads| {
            let tasks = contenders.map(|(id, reads, writes)| {
                let participant = gate.clone();
                let ready = &ready;
                threads.spawn(move || {
                    ready.wait();
                    participant.try_reserve(id, reads, writes)
                })
            });
            tasks.map(|task| task.join().unwrap())
        });
        assert_eq!(
            held.iter().filter(|result| result.is_ok()).count(),
            expected,
            "{} against {}",
            left.0,
            right.0,
        );
    }

    #[test]
    fn independent_windows_compete_by_identity_and_subtree_not_operation_kind() {
        fixture(|gate, root| {
            let album = root.join("album");
            fs::create_dir(&album).unwrap();
            let photo = album.join("photo.bin");
            let alias = root.join("linked.bin");
            fs::write(&photo, b"original").unwrap();
            fs::hard_link(&photo, &alias).unwrap();
            let output = root.join("output.bin");
            let other = root.join("another.bin");
            race(
                gate,
                ("window-a-copy", &[&photo], &[&output]),
                ("window-b-copy", &[&alias], &[&other]),
                2,
            );
            race(
                gate,
                ("copy", &[&photo], &[&output]),
                ("rename", &[], &[&alias, &other]),
                1,
            );
            race(
                gate,
                ("move", &[], &[&photo, &output]),
                ("delete-tree", &[], &[&album]),
                1,
            );
            fs::write(&other, b"replacement").unwrap();
            race(
                gate,
                ("undo", &[], &[&photo]),
                ("replace", &[&other], &[&album.join("PHOTO.BIN")]),
                1,
            );
        });
    }

    #[test]
    fn sync_archive_and_plugin_footprints_exclude_overlapping_writers() {
        fixture(|gate, root| {
            let tree = root.join("sync");
            let nested = tree.join("nested");
            fs::create_dir_all(&nested).unwrap();
            let entry = nested.join("file");
            let archive = root.join("bundle.zip");
            fs::write(&archive, b"archive input").unwrap();
            race(
                gate,
                ("sync-scan", &[&tree], &[]),
                ("archive-extract", &[&archive], &[&entry]),
                1,
            );
            race(
                gate,
                ("sync-write", &[], &[&tree]),
                ("plugin-scan", &[&nested], &[]),
                1,
            );
            race(
                gate,
                ("plugin-write", &[], &[&entry]),
                ("archive-replace", &[], &[&root.join("SYNC").join("nested")]),
                1,
            );
            race(
                gate,
                ("plugin-write", &[], &[&entry]),
                ("sync-write", &[], &[&nested.join("sibling")]),
                2,
            );
        });
    }

    #[test]
    fn freeze_and_a_new_probe_have_a_consistent_drain_result() {
        fixture(|gate, root| {
            let target = root.join("target");
            for _ in 0..8 {
                let start = Barrier::new(2);
                let (frozen, probe) = thread::scope(|threads| {
                    let task = threads.spawn(|| {
                        start.wait();
                        gate.try_reserve("submit", &[], &[&target])
                    });
                    start.wait();
                    let frozen = gate.freeze().unwrap();
                    (frozen, task.join().unwrap())
                });
                assert_eq!(frozen.is_drained().unwrap(), probe.is_err());
                assert!(gate
                    .try_reserve("late", &[], &[&root.join("late")])
                    .is_err());
                drop(probe);
                assert!(frozen.is_drained().unwrap());
                drop(frozen);
                drop(gate.try_reserve("submit", &[], &[&target]).unwrap());
            }
        });
    }

    #[test]
    fn unclassified_paths_and_reparse_aliases_refuse_the_entire_reservation() {
        fixture(|gate, root| {
            let data = root.join("data");
            let junction = root.join("junction");
            let input = data.join("file");
            fs::create_dir(&data).unwrap();
            fs::write(&input, b"original").unwrap();
            simplefile_core::links::make_junction(&junction, &data).unwrap();
            assert!(gate.try_reserve("unknown", &[], &[]).is_err());
            assert!(gate.try_reserve("unknown", &[&junction], &[]).is_err());
            for path in [
                junction.clone(),
                junction.join("nested"),
                root.join("CONOUT$.txt"),
                root.join("COM¹.log"),
                root.join("LPT²"),
                root.join("file:stream"),
                root.join("trailing "),
                PathBuf::from(r"\\?\C:\other"),
                PathBuf::from(r"\\.\C:\other"),
                PathBuf::from(r"provider://remote/object"),
            ] {
                assert!(
                    gate.try_reserve("batch", &[&input], &[&path]).is_err(),
                    "{path:?}"
                );
                drop(gate.try_reserve("batch", &[], &[&input]).unwrap());
            }
            fs::remove_dir(&junction).unwrap();
            assert_eq!(fs::read(input).unwrap(), b"original");
        });
    }

    #[test]
    fn shared_reads_and_exclusive_writes_follow_hard_links() {
        fixture(|gate, root| {
            let file = root.join("source.bin");
            let link = root.join("other.bin");
            fs::write(&file, b"contents").unwrap();
            fs::hard_link(&file, &link).unwrap();
            let first = gate.try_reserve("a", &[&file], &[]).unwrap();
            let second = gate.try_reserve("b", &[&link], &[]).unwrap();
            assert!(gate
                .try_reserve("a", &[], &[&root.join("sibling")])
                .is_err());
            assert!(gate.try_reserve("c", &[], &[&link]).is_err());
            drop(second);
            assert!(gate.try_reserve("c", &[], &[&link]).is_err());
            drop(first);
            assert!(gate.try_reserve("c", &[&file], &[&link]).is_err());
            let _writer = gate.try_reserve("c", &[], &[&link]).unwrap();
            assert!(gate.try_reserve("d", &[&file], &[]).is_err());
        });
    }

    #[test]
    fn publication_reserves_the_new_file_identity_through_commit() {
        fixture(|gate, root| {
            let stage = root.join("stage.tmp");
            let alias = root.join("alias.bin");
            let target = root.join("out.bin");
            fs::write(&stage, b"staged").unwrap();
            fs::hard_link(&stage, &alias).unwrap();
            let id = sumafile_transfer::staging::file_identity(&stage).unwrap();
            let writer = gate.try_reserve("w", &[], &[&target]).unwrap();
            let reader = gate.try_reserve("r", &[&alias], &[]).unwrap();
            assert!(gate.bind_publication("w", id).is_err());
            drop(reader);
            assert!(gate.bind_publication("r", id).is_err());
            let freeze = gate.freeze().unwrap();
            gate.bind_publication("w", id).unwrap();
            fs::rename(&stage, &target).unwrap();
            assert!(!freeze.is_drained().unwrap());
            drop(freeze);
            assert!(gate.try_reserve("r", &[&alias], &[]).is_err());
            let _other = gate
                .try_reserve("other", &[], &[&root.join("elsewhere")])
                .unwrap();
            drop(writer);
            let _reader = gate.try_reserve("r", &[&alias], &[]).unwrap();
        });
    }

    #[test]
    fn only_overlapping_subtrees_conflict_even_when_a_leaf_appears() {
        fixture(|gate, root| {
            let dir = root.join("album");
            fs::create_dir(&dir).unwrap();
            let photo = dir.join("Étoile.jpg");
            let other = dir.join("Étoile.jpg.bak");
            let writer = gate.try_reserve("w", &[], &[&photo]).unwrap();
            assert!(gate
                .try_reserve("case", &[], &[&dir.join("étoile.JPG")])
                .is_err());
            let sibling = gate.try_reserve("sibling", &[], &[&other]).unwrap();
            assert!(gate.try_reserve("parent", &[&dir], &[]).is_err());
            assert!(gate.try_reserve("grandparent", &[], &[root]).is_err());
            fs::write(&photo, b"just published").unwrap();
            assert!(gate.try_reserve("reader", &[&photo], &[]).is_err());
            drop((writer, sibling));
            let _tree = gate.try_reserve("parent", &[], &[&dir]).unwrap();
            assert!(gate.try_reserve("descendant", &[&photo], &[]).is_err());
            let _other = gate
                .try_reserve("other", &[], &[&root.join("album2")])
                .unwrap();
        });
    }

    #[test]
    fn exactly_one_competing_writer_gets_the_name_and_freeze_waits_for_release() {
        fixture(|gate, root| {
            let target = root.join("result");
            let barrier = Barrier::new(MAX_ACTIVE);
            let held = thread::scope(|threads| {
                let attempts: Vec<_> = (0..MAX_ACTIVE)
                    .map(|n| {
                        let (target, barrier) = (&target, &barrier);
                        threads.spawn(move || {
                            barrier.wait();
                            gate.try_reserve(&n.to_string(), &[], &[target])
                        })
                    })
                    .collect();
                attempts
                    .into_iter()
                    .filter_map(|task| task.join().unwrap().ok())
                    .collect::<Vec<_>>()
            });
            assert_eq!(held.len(), 1);
            let frozen = gate.freeze().unwrap();
            assert!(gate.freeze().is_err());
            assert!(!frozen.is_drained().unwrap());
            assert!(gate
                .try_reserve("fresh", &[], &[&root.join("another")])
                .is_err());
            drop(held);
            assert!(frozen.is_drained().unwrap());
            assert!(gate.try_reserve("fresh", &[], &[&target]).is_err());
            drop(frozen);
            let _next = gate.try_reserve("fresh", &[], &[&target]).unwrap();
        });
    }

    #[test]
    fn bad_paths_release_the_slot_and_capacity_is_bounded() {
        fixture(|gate, root| {
            let missing = root.join("missing");
            assert!(gate.try_reserve("same", &[&missing], &[]).is_err());
            for path in [
                missing.join("child"),
                root.join("a:stream"),
                root.join("device."),
                root.join("..").join("other"),
                root.join("CON.txt"),
                PathBuf::from(r"\\server\share\file"),
                PathBuf::from(r"c:relative"),
            ] {
                assert!(gate.try_reserve("same", &[], &[&path]).is_err(), "{path:?}");
            }
            let mut slots = Vec::new();
            for i in 0..MAX_ACTIVE {
                slots.push(
                    gate.try_reserve(&i.to_string(), &[], &[&root.join(format!("file{i}"))])
                        .unwrap(),
                );
            }
            assert!(gate.try_reserve("same", &[], &[&missing]).is_err());
            slots.pop();
            let _last = gate.try_reserve("same", &[], &[&missing]).unwrap();
        });
    }
}
