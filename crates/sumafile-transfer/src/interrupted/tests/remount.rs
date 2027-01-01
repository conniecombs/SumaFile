//! Separate test processes let Windows eject a real disk between starts.
//! The caller pins a fresh folder and checks the physical disk associations.

use super::*;
use crate::staging::{file_identity, staging_path_for, FileIdentity};
use std::collections::BTreeMap;
use std::os::windows::fs::MetadataExt;
use std::sync::Arc;
use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;

const TASK: &str = "remount";
const NAME: &str = "payload.bin";

fn plain(path: &Path, directory: bool) {
    let meta = fs::symlink_metadata(path).unwrap();
    assert_eq!(meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT, 0);
    assert_eq!(meta.is_dir(), directory);
}

fn empty(folder: &Path) {
    plain(folder, true);
    assert!(fs::read_dir(folder).unwrap().next().is_none());
}

#[derive(Debug, PartialEq, Eq, Serialize, Deserialize)]
struct Snapshot {
    folder: FileIdentity,
    files: BTreeMap<String, (FileIdentity, [u8; 32])>,
}

fn snapshot(folder: &Path) -> Snapshot {
    plain(folder, true);
    let mut files = BTreeMap::new();
    for entry in fs::read_dir(folder).unwrap() {
        let entry = entry.unwrap();
        let path = entry.path();
        plain(&path, false);
        assert!(entry.metadata().unwrap().len() <= 65536);
        let hash = *blake3::hash(&fs::read(&path).unwrap()).as_bytes();
        let name = entry.file_name().into_string().unwrap();
        files.insert(name, (file_identity(&path).unwrap(), hash));
    }
    assert_eq!(files.len(), 2, "the journal and the partial");
    Snapshot {
        folder: file_identity(folder).unwrap(),
        files,
    }
}

fn interrupt(folder: &Path, source: &Path, list: Option<Arc<OpenList>>) {
    empty(folder);
    let destination = folder.join(NAME);
    let stage = staging_path_for(&destination, TASK).unwrap();
    let records = FolderRecords::listed(TASK, list);
    let mut lease = records
        .begin(source.to_str().unwrap(), &destination, &stage, None)
        .unwrap();
    let mut file = lease.take_staged_file().unwrap();
    file.write_all(b"first half").unwrap();
    file.sync_all().unwrap();
    // Dropping without settling leaves a real copy record for startup.
}

// The recovery entry point scans a whole directory. Limit it to our own
// single task and never follow a saved folder from a different run.
fn checked_list(directory: &Path, folder: &Path, source: &Path) -> String {
    plain(directory, true);
    let path = directory.join(format!("{TASK}.{LIST_EXTENSION}"));
    assert_eq!(fs::read_dir(directory).unwrap().count(), 1);
    plain(&path, false);
    let text = fs::read_to_string(path).unwrap();
    let list = parse(&text).unwrap();
    assert_eq!(list.task, TASK);
    assert_eq!(list.destination, folder);
    assert_eq!(list.folders, [folder.to_path_buf()]);
    assert_eq!(list.sources, [source.to_str().unwrap()]);
    assert!(list.pairs.is_empty());
    text
}

#[test]
#[ignore = "requires a supervised physical disconnect, letter reuse and remount"]
fn physical_media_remount() {
    let phase = std::env::var("SUMAFILE_REMOUNT_PHASE").unwrap();
    let folder = PathBuf::from(std::env::var_os("SUMAFILE_REMOUNT_FOLDER").unwrap());
    let state = PathBuf::from(std::env::var_os("SUMAFILE_REMOUNT_STATE").unwrap());
    let name = folder.to_str().unwrap();
    let (drive, id) = name.split_once(r":\SumaFile-Remount-").unwrap();
    assert!(drive.len() == 1 && drive.as_bytes()[0].is_ascii_uppercase());
    assert_eq!(id.len(), 32);
    assert!(id.bytes().all(|c| matches!(c, b'0'..=b'9' | b'a'..=b'f')));
    let (local, tail) = state.to_str().unwrap().split_once(r":\").unwrap();
    assert!(local.len() == 1 && local.as_bytes()[0].is_ascii_alphabetic());
    assert!(!tail.is_empty() && !local.eq_ignore_ascii_case(drive));
    plain(&state, true);
    let directory = lists(&state);
    let source = state.join(NAME);
    let proof = state.join("original.json");
    let payload = b"first half and second half";

    if phase == "prepare" {
        fs::create_dir(&directory).unwrap();
        fs::File::create_new(&source)
            .unwrap()
            .write_all(payload)
            .unwrap();
        let origin = Origin::of_selection(&[source.to_str().unwrap().to_owned()]);
        let list = OpenList::begin(&directory, TASK, TaskKind::Copy, &folder, &origin).unwrap();
        interrupt(&folder, &source, Some(list.clone()));
        list.cut_short();
        list.end();
        let header = parse(&checked_list(&directory, &folder, &source)).unwrap();
        assert!(header.volumes.is_some() && media::matches(&header));
        serde_json::to_writer(fs::File::create_new(proof).unwrap(), &snapshot(&folder)).unwrap();
        return;
    }

    plain(&source, false);
    plain(&proof, false);
    assert_eq!(fs::read(&source).unwrap(), payload);
    let original: Snapshot = serde_json::from_reader(fs::File::open(proof).unwrap()).unwrap();
    let before = checked_list(&directory, &folder, &source);
    let pending = parse(&before).unwrap();
    assert_eq!(pending.told.unreachable, phase != "absent");
    match phase.as_str() {
        "identify" | "reformatted" => {
            let serial = file_identity(folder.parent().unwrap()).unwrap().0;
            if phase == "identify" {
                assert_eq!(serial, original.folder.0, "the NTFS format changed");
                assert!(media::matches(&pending));
            } else {
                assert_ne!(serial, original.folder.0);
                let report = recover_with(&directory, SystemTime::now(), &|_| {
                    panic!("recovery tried to scan the reformatted device")
                });
                assert!(report.is_empty());
                assert_eq!(checked_list(&directory, &folder, &source), before);
            }
        }
        "absent" => {
            assert!(fs::symlink_metadata(folder.parent().unwrap()).is_err());
            let expected = Report {
                unreachable: vec![folder.clone()],
                ..Report::default()
            };
            assert_eq!(recover_interrupted(&directory), expected);
            assert!(recover_interrupted(&directory).is_empty());
            assert!(
                parse(&checked_list(&directory, &folder, &source))
                    .unwrap()
                    .told
                    .unreachable
            );
        }
        "empty" => {
            assert!(folder.parent().unwrap().is_dir());
            assert!(!folder.try_exists().unwrap());
            assert!(recover_interrupted(&directory).is_empty());
            assert_eq!(checked_list(&directory, &folder, &source), before);
        }
        "replacement" => {
            assert_ne!(file_identity(&folder).unwrap().0, original.folder.0);
            interrupt(&folder, &source, None);
            let decoy = snapshot(&folder);
            assert!(decoy.files.keys().eq(original.files.keys()));
            assert!(recover_interrupted(&directory).is_empty());
            assert_eq!(snapshot(&folder), decoy);
            assert_eq!(checked_list(&directory, &folder, &source), before);
        }
        "return" => {
            assert_eq!(snapshot(&folder), original);
            let destination = folder.join(NAME);
            let expected = Report {
                removed: vec![staging_path_for(&destination, TASK).unwrap()],
                resumable: vec![Resumable {
                    kind: TaskKind::Copy,
                    destination: folder.clone(),
                    items: vec![(source.clone(), destination)],
                    kept: vec![],
                    ended: false,
                }],
                ..Report::default()
            };
            assert_eq!(recover_interrupted(&directory), expected);
            empty(&directory);
            empty(&folder);
            assert!(recover_interrupted(&directory).is_empty());
        }
        _ => panic!("unknown remount phase"),
    }
    assert_eq!(fs::read(source).unwrap(), payload);
}
