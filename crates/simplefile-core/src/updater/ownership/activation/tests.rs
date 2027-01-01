use super::*;
use windows_sys::Win32::System::Threading::{OpenEventW, SetEvent, EVENT_MODIFY_STATE};

fn checkpoint() -> String {
    "a".repeat(64) + &"b".repeat(64)
}

// Use this test binary as a disposable desktop. No registered installation,
// production update key, user profile or live file service participates.
#[test]
fn desktop_child() {
    let Ok(mode) = std::env::var("SUMAFILE_TEST_SETUP_RESULT") else {
        return;
    };
    let challenge = std::env::var(ACTIVATION_ENV).unwrap();
    let (token, profile) = challenge.split_once(':').unwrap();
    assert_eq!(profile, checkpoint());
    assert_eq!(token.len(), 32);
    assert!(token
        .bytes()
        .all(|b| b.is_ascii_hexdigit() && !b.is_ascii_uppercase()));
    if mode == "Exit" {
        return;
    }
    if mode == "Crash" {
        std::process::exit(9);
    }
    if mode != "Stall" {
        let signal = if mode == "ReadyExit" { "Ready" } else { &mode };
        let name: Vec<_> = format!("Local\\SumaFile.SetupActivation.v1.{token}.{signal}\0")
            .encode_utf16()
            .collect();
        // SAFETY: the name is NUL-terminated and the handle is used only
        // after a successful open, with ownership transferred exactly once.
        unsafe {
            let raw = OpenEventW(EVENT_MODIFY_STATE, 0, name.as_ptr());
            assert!(!raw.is_null());
            let event = OwnedHandle::from_raw_handle(raw);
            assert_ne!(SetEvent(event.as_raw_handle()), 0);
        }
    }
    if mode == "ReadyExit" {
        std::process::exit(9);
    }
    std::thread::sleep(std::time::Duration::from_secs(1));
}

fn desktop(mode: &str) -> Command {
    let mut desktop = Command::new(std::env::current_exe().unwrap());
    desktop
        .args([
            "--exact",
            "updater::ownership::activation::tests::desktop_child",
        ])
        .env("SUMAFILE_TEST_SETUP_RESULT", mode);
    desktop
}

#[test]
fn only_explicit_readiness_from_a_running_process_confirms_startup() {
    assert_eq!(
        await_startup(&mut desktop("Ready"), &checkpoint(), 15_000).unwrap(),
        Startup::Ready
    );
    assert_eq!(
        await_startup(&mut desktop("Crash"), &checkpoint(), 15_000).unwrap(),
        Startup::FailedExit
    );
    // A crash after reporting Ready never authorizes automatic replacement.
    assert!(!matches!(
        await_startup(&mut desktop("ReadyExit"), &checkpoint(), 15_000),
        Ok(Startup::FailedExit)
    ));
    for mode in ["Failed", "Exit"] {
        assert!(await_startup(&mut desktop(mode), &checkpoint(), 15_000).is_err());
    }
    assert_eq!(
        await_startup(&mut desktop("Stall"), &checkpoint(), 30)
            .unwrap_err()
            .kind(),
        io::ErrorKind::TimedOut
    );
}

#[test]
fn an_existing_signal_is_never_reused() {
    let mut bytes = [0; 16];
    getrandom::fill(&mut bytes).unwrap();
    let token = hex_encode(bytes);
    let _owner = create_signal(&token, "Ready").unwrap();
    assert_eq!(
        create_signal(&token, "Ready").unwrap_err().raw_os_error(),
        Some(ERROR_ALREADY_EXISTS as i32)
    );
}
