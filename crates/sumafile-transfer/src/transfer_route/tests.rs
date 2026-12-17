#[cfg(windows)]
use super::probe::{resolve_with, Found};
use super::*;
#[cfg(windows)]
use std::{
    sync::mpsc,
    time::{Duration, Instant},
};

#[cfg(windows)]
fn strings(paths: &[&str]) -> Vec<String> {
    paths.iter().map(|s| s.to_string()).collect()
}

#[test]
#[cfg(windows)]
fn mapped_subfolders_and_unc_spelling_agree_on_share_and_server() {
    let paths = strings(&[
        r"Z:\a",
        r"\\Lab-Server\Shared\A",
        r"\\?\UNC\LAB-SERVER\shared\B",
        r"\\?\unc\lab-server\SHARED\c",
        r"//lab-server/shared/c",
        r"\\lab-server\Other\file.txt",
    ]);
    // Fixture replaces only the provider answer. No server is contacted.
    let result = resolve_with(&paths, Duration::from_secs(2), |groups, tx, _| {
        assert_eq!(groups.len(), 3);
        let mapped = Root::parse(r"\\lab-server\shared\nested\folder");
        tx.send(Found::Root(0, mapped.fallback())).unwrap();
    });
    for item in &result[1..5] {
        assert_eq!(item, &result[0]);
        assert_eq!(item.kind, DriveKind::Network);
        assert!(item.confirmed);
        assert_eq!(item.learning_key(), result[0].learning_key());
        assert!(item.constrained());
    }
    assert_ne!(result[5].id, result[0].id);
    assert_eq!(result[5].server, result[0].server);
    assert!(result[0].resources().contains(&server_key("LAB-server.")));
    let text = format!("{result:?}").to_lowercase();
    for needle in ["lab-server", "shared", "file.txt", "nested"] {
        assert!(!text.contains(needle));
    }
}

#[test]
fn host_hash_agrees_across_protocols_and_v6_spellings() {
    assert_eq!(server_key("test.invalid"), server_key("TEST.INVALID."));
    assert_eq!(server_key("::ffff:192.0.2.5"), server_key("192.0.2.5"));
    assert_eq!(server_key("[2001:db8::1]"), server_key("2001:DB8:0:0::1"));
    assert_ne!(server_key("a.invalid"), server_key("b.invalid"));
}

#[test]
fn local_identifier_forms_do_not_open_devices_or_interpret_relative_paths() {
    assert_eq!(Root::parse(r"\\?\c:\nested"), Root::parse(r"C:\other"));
    assert!(matches!(
        Root::parse(r"\\?\Volume{11111111-1111-1111-1111-111111111111}\folder"),
        Root::Local(_)
    ));
    for name in [
        "",
        "relative",
        r"C:drive-local",
        r"\\.\PhysicalDrive1",
        r"\\?\GLOBALROOT\Device\HarddiskVolume2",
        r"\\?\Volume{bogus}\file",
        "C:\\bad\0x",
        r"\\host",
    ] {
        assert_eq!(Root::parse(name), Root::Unknown, "{name}");
        assert!(Root::parse(name).fallback().constrained());
    }
}

#[test]
fn route_history_tracks_changes_without_splitting_shared_resource_limits() {
    let mut item = Endpoint::share("lab.invalid", "docs");
    let initial = item.resources();
    let cold = item.learning_key();
    item.link = Link::Ethernet;
    item.metered = Some(false);
    assert!(!item.constrained());
    let fast = item.learning_key();
    assert_ne!(cold, fast);
    item.metered = Some(true);
    assert!(item.constrained());
    assert_ne!(item.learning_key(), fast);
    item.link = Link::Tunnel;
    item.metered = Some(false);
    assert!(item.constrained());
    assert_ne!(item.learning_key(), fast);
    assert_eq!(item.resources(), initial);
}

#[test]
fn different_partitions_on_the_same_spindle_share_one_disk_budget() {
    let mut a = Endpoint::unknown("volume-a");
    let mut b = Endpoint::unknown("volume-b");
    assert!(!a.shares_disk(&b));
    a.disks = vec![2, 7];
    b.disks = vec![7, 14];
    assert!(a.shares_disk(&b));
    assert!(b.shares_disk(&a));
    assert_ne!(a.id, b.id);
    assert!(a.resources().iter().any(|key| b.resources().contains(key)));
    b.disks.clear();
    assert!(!a.shares_disk(&b));
}

#[test]
fn unknown_virtual_and_usb_storage_stay_conservative_even_with_no_seek_penalty() {
    let mut item = Endpoint::unknown("local");
    item.kind = DriveKind::SolidState;
    assert!(item.constrained());
    item.confirmed = true;
    item.bus = Bus::Nvme;
    assert!(!item.constrained());
    for bus in [
        Bus::Usb,
        Bus::Virtual,
        Bus::StoragePool,
        Bus::Network,
        Bus::Flash,
    ] {
        item.bus = bus;
        assert!(item.constrained());
    }
    item.bus = Bus::Nvme;
    item.cloud = true;
    assert!(item.constrained());
    item.cloud = false;
    item.ram = true;
    assert!(item.constrained());
}

#[test]
#[cfg(windows)]
fn mixed_source_sets_keep_mount_overrides_and_unchecked_paths_stay_unknown() {
    let paths = strings(&[r"D:\batch\a", r"D:\mount\b", r"D:\batch\c"]);
    let mut root = Endpoint::unknown("fixture");
    root.confirmed = true;
    root.disks = vec![7];
    root.kind = DriveKind::SolidState;
    let mut mounted = root.clone();
    mounted.disks = vec![8];
    mounted.id = "mounted".into();
    let answers = resolve_with(&paths, Duration::from_secs(2), move |_, tx, _| {
        tx.send(Found::Root(0, root)).unwrap();
        tx.send(Found::Path(1, mounted)).unwrap();
        tx.send(Found::CheckedThrough(0, 1)).unwrap();
    });
    assert_eq!(answers[0].disks, [7]);
    assert_eq!(answers[1].disks, [8]);
    assert_ne!(answers[1].id, answers[0].id);
    assert!(!answers[2].confirmed);
    assert_eq!(answers[2].kind, DriveKind::Unknown);
    assert!(answers[2].disks.is_empty());
}

#[test]
#[cfg(windows)]
fn a_stalled_provider_gets_one_budget_for_the_batch_and_no_stale_answers() {
    let mut paths = vec![r"V:\unavailable".to_owned(); 9_914];
    paths.push(r"\\lab.invalid\share".to_owned());
    let (release, wait) = mpsc::channel();
    let started = Instant::now();
    let result = resolve_with(&paths, Duration::from_millis(15), move |_, _tx, _| {
        let _ = wait.recv_timeout(Duration::from_secs(5));
    });
    let _ = release.send(());
    assert!(started.elapsed() < Duration::from_secs(3));
    assert_eq!(result.len(), paths.len());
    assert!(result[..9914]
        .iter()
        .all(|ep| !ep.confirmed && ep.constrained()));
    assert_eq!(
        result.last().unwrap().server,
        Some(server_key("lab.invalid"))
    );
}

#[test]
#[cfg(windows)]
fn local_commit_headroom_is_readable() {
    assert!(commit_headroom_bytes().is_some());
}

#[test]
fn unc_share_keys_are_portable_and_preserve_the_share_boundary() {
    let expected = Root::parse(r"\\LAB\Team\a").fallback();
    assert!(expected.confirmed);
    for alias in [r"\\?\UNC\lab\team\b", r"\\?\unc\Lab\TEAM\c", "//Lab/Team"] {
        assert_eq!(Root::parse(alias).fallback(), expected);
    }
    assert_ne!(Root::parse(r"\\lab\other").fallback().id, expected.id);
    assert_ne!(Root::parse(r"\\other\team").fallback().id, expected.id);
}

#[test]
fn plugin_link_uses_the_same_server_budget_without_a_share_or_user_info() {
    let remote = remote_server("127.0.0.1");
    let share = Root::parse(r"\\127.0.0.1\fixture").fallback();
    assert_eq!(share.server, remote.server);
    assert!(!remote.smb);
    assert_eq!(
        remote
            .resources()
            .iter()
            .filter(|k| k.starts_with("server:"))
            .count(),
        1
    );
    assert!(share.resources().contains(&remote.id));
    for invalid in [
        "sftp://test.invalid",
        "user:secret@test.invalid",
        "ftp.invalid:21",
        "",
    ] {
        assert!(!remote_server(invalid).confirmed);
    }
}
