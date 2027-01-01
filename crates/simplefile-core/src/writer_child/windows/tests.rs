use super::*;
use std::time::{Duration, Instant};
use windows_sys::Win32::System::Threading::{CreateEventExW, OpenEventW, CREATE_NO_WINDOW};

#[test]
fn explicit_paths_and_final_setup_directory_are_preserved() {
    let program = Path::new(r"C:\new setup\setup.exe");
    let folder = Path::new(r"C:\分 Windows\portable folder");
    let checkpoint = "a1".repeat(96);
    let render = |line: Vec<u16>| String::from_utf16(&line[..line.len() - 1]).unwrap();
    assert_eq!(
        render(command_line(program, &[], Some((folder, &checkpoint))).unwrap()),
        format!(
            r#""C:\new setup\setup.exe" /S /SumaFileUpdateV2={checkpoint} /D=C:\分 Windows\portable folder"#
        )
    );
    assert_eq!(
        render(command_line(program, &[OsStr::new(r"C:\my & other\file.txt")], None).unwrap()),
        r#""C:\new setup\setup.exe" "C:\my & other\file.txt""#
    );
    for invalid in ["bad\"path", "nul\0here", "directory\\"] {
        assert!(command_line(program, &[OsStr::new(invalid)], None).is_err());
    }
    assert!(command_line(Path::new("viewer.exe"), &[], None).is_err());
    assert!(command_line(program, &[], Some((Path::new("relative"), &checkpoint))).is_err());
    assert!(command_line(
        program,
        &[OsStr::new("/silent")],
        Some((folder, &checkpoint))
    )
    .is_err());
    for invalid in [
        "",
        &"a".repeat(128),
        &"a".repeat(191),
        &"A".repeat(192),
        &format!("{} /S", "1".repeat(189)),
    ] {
        assert!(command_line(program, &[], Some((folder, invalid))).is_err());
    }
}

const SYNC: u32 = 0x0010_0000;

fn lease(label: &str) -> (OwnedHandle, Vec<u16>) {
    let name: Vec<_> = format!("SumaFile.WriterChild.Test.{}.{label}", std::process::id())
        .encode_utf16()
        .chain([0])
        .collect();
    // SAFETY: a terminated private name and non-inheritable attributes.
    let raw = unsafe { CreateEventExW(null(), name.as_ptr(), 0, SYNC) };
    assert!(!raw.is_null());
    // SAFETY: CreateEventExW returned one owned handle.
    (unsafe { OwnedHandle::from_raw_handle(raw) }, name)
}

fn live(name: &[u16]) -> bool {
    // SAFETY: the event names above are terminated and still live.
    let raw = unsafe { OpenEventW(SYNC, 0, name.as_ptr()) };
    if raw.is_null() {
        return false;
    }
    // SAFETY: close the open handle before checking the next transition.
    drop(unsafe { OwnedHandle::from_raw_handle(raw) });
    true
}

#[test]
fn launch_joins_only_required_leases_until_actual_exit() {
    // The same harmless system process exercises both inheritance policies.
    // The loopback interval keeps it live after the parent drops its copies.
    let program = system_directory().unwrap().join("ping.exe");
    let line = command_line(
        &program,
        &[OsStr::new("-n"), OsStr::new("3"), OsStr::new("127.0.0.1")],
        None,
    )
    .unwrap();
    for keep_install in [true, false] {
        let (gate, account) = lease("mode");
        let (installation, folder) = lease("installation");
        let mut mode = Mode {
            gate,
            installation,
            engine: true,
        };
        assert!(ordinary_gate(None).is_err());
        assert!(ordinary_gate(Some(&mode)).is_err());
        mode.engine = false;
        let child = launch(
            ordinary_gate(Some(&mode)).unwrap(),
            &program,
            line.clone(),
            keep_install,
            CREATE_NO_WINDOW,
        )
        .unwrap();
        drop(mode);
        assert!(live(&account));
        assert_eq!(live(&folder), keep_install);
        assert!(wait(child));
        let end = Instant::now() + Duration::from_secs(3);
        while live(&account) || live(&folder) {
            assert!(Instant::now() < end, "lease survived child exit");
            std::thread::sleep(Duration::from_millis(10));
        }
    }
}
