use super::*;
use crate::local_copy::{catalog, directory, folder, membership, retention, staging};
use simplefile_core::utils::create_directory_exclusive;

const SOURCE: &str = "1.2.0.4.5.6";
const CREATED: &str = "1.3.0.7.8.9";

#[test]
fn cross_volume_creation_binds_both_volumes_and_is_never_a_legacy_folder() {
    let root = Path::new(r"R:\state\background-v1");
    let kind = folder::Creation::CrossVolume;
    let destination = "2.3.0.7";
    assert!(kind.valid_selection(root, "1.7.0.4", destination, SOURCE));
    assert!(!kind.valid_selection(Path::new(r"R:\fixture"), "1.7.0.4", destination, SOURCE));
    for from in ["", "1.0.0.4", "2.7.0.4", "1.7.1.4", "1.7.0.0"] {
        assert!(!kind.valid_selection(root, from, destination, SOURCE));
    }
    for to in ["1.3.0.7", "2.0.0.7", "02.3.0.7", "2.3.0.7.8"] {
        assert!(!kind.valid_selection(root, "1.7.0.4", to, SOURCE));
    }
    // The same file index on two different disks is legitimate.
    assert!(kind.matches(SOURCE, destination, "2.2.0.7.8.9"));
    for stamp in [
        CREATED,
        "2.3.0.7.8.9",
        "3.2.0.7.8.9",
        "2.2.1.7.8.9",
        "2.2.0.7.8.0",
    ] {
        assert!(!kind.matches(SOURCE, destination, stamp));
    }
    assert!(!folder::Creation::Local.matches(SOURCE, destination, "2.2.0.7.8.9"));
}

fn ticket(profile: &Path) -> (String, String, String) {
    let root = profile.parent().unwrap();
    let source = root.join(r"input\album");
    let target = root.join(r"output\parent\album");
    let source = source.to_str().unwrap();
    let target = target.to_str().unwrap();
    let digest = bind_folder_ticket(profile, source, target);
    (source.into(), target.into(), digest)
}

fn bind_folder_ticket(profile: &Path, source: &str, target: &str) -> String {
    let from = "1.7.0.4";
    let to = "1.8.0.7";
    let digest = checksum(&[
        "folder-proposal-v1",
        FIRST,
        source,
        target,
        from,
        to,
        SOURCE,
    ]);
    let db = Connection::open(Job::ticket_path(profile, FIRST).unwrap()).unwrap();
    db.execute_batch(
        "PRAGMA user_version=11;
         ALTER TABLE proposal ADD COLUMN source_parent TEXT;
         ALTER TABLE proposal ADD COLUMN destination_parent TEXT;
         ALTER TABLE proposal ADD COLUMN selected_revision TEXT;",
    )
    .unwrap();
    db.execute(
        "UPDATE proposal SET source=?1,destination=?2,source_parent=?3,
         destination_parent=?4,selected_revision=?5,checksum=?6",
        params![source, target, from, to, SOURCE, digest],
    )
    .unwrap();
    digest
}

#[test]
fn local_folder_cannot_be_accepted_across_drive_letters_with_matching_serials() {
    fixture(|parent, _| {
        // Only the ticket is real. The engine must reject the mismatch
        // without probing either of these synthetic drive paths.
        let profile = parent.join(r"background-v1\profile");
        fs::create_dir_all(profile.join("transfer-queue")).unwrap();
        fs::write(profile.join("local-copy.owner"), "shared-v1").unwrap();
        fs::write(profile.join("local-copy.new"), []).unwrap();
        let shared = Shared::open(&profile).unwrap();
        proposal(&profile, FIRST, "album");
        let source = r"X:\input\album";
        let destination = r"Y:\output\album";
        bind_folder_ticket(&profile, source, destination);
        let mut job = attached(&profile, &shared, FIRST);
        job.matches_folder(source, destination, SOURCE).unwrap();
        assert!(job.accept_folder(SOURCE).is_err());
        drop(job);
        let snapshot = Job::snapshot_shared(&profile, FIRST, "epoch", &shared).unwrap();
        assert_eq!(snapshot.state, "proposed");
        assert_eq!(snapshot.high_water, 0);

        // Model a v11 receipt committed by a previous writer. An upgrade
        // must still be able to display it without repeating the creation.
        let mut old = attached(&profile, &shared, FIRST);
        old.accept_intent(SOURCE, None).unwrap();
        let receipt = old
            .finish("completed", "folderCreated", Some(CREATED.into()))
            .unwrap();
        drop(old);
        let mut reader = attached(&profile, &shared, FIRST);
        reader.matches_folder(source, destination, SOURCE).unwrap();
        assert_eq!(reader.recover().unwrap(), Some(receipt));
    });
}

#[test]
fn only_a_matching_shared_folder_ticket_can_record_creation_without_file_undo() {
    fixture(|profile, shared| {
        assert!(attached(profile, &shared, FIRST)
            .accept_folder(SOURCE)
            .is_err());
        let (source, target, digest) = ticket(profile);
        assert!(Job::snapshot(profile, FIRST, "isolated").is_err());
        assert!(Job::claim(profile, FIRST)
            .unwrap()
            .accept_folder(SOURCE)
            .is_err());
        let mut job = attached(profile, &shared, FIRST);
        assert!(job.matches(&source, &target).is_err());
        assert!(job.matches_move(&source, &target, SOURCE).is_err());
        assert!(job.matches_folder(&source, &target, CREATED).is_err());
        assert!(job.matches_folder(&target, &source, SOURCE).is_err());
        job.matches_folder(&source, &target, SOURCE).unwrap();
        assert!(job.proposed().is_err());
        assert!(job.accept(SOURCE).is_err());
        assert!(job.accept_move(SOURCE).is_err());
        assert!(job.skip(SOURCE, SECOND, "version").is_err());
        assert!(job.accept_folder(CREATED).is_err());
        job.accept_folder(SOURCE).unwrap();
        for reason in ["published", "moved", "verifiedMove"] {
            assert!(job
                .finish("completed", reason, Some(CREATED.into()))
                .is_err());
        }
        for stamp in [
            SOURCE,
            "2.3.0.7.8.9",
            "1.3.1.7.8.9",
            "1.3.0.7.8.0",
            "1.3.0.0.8.9",
        ] {
            assert!(job
                .finish("completed", "folderCreated", Some(stamp.into()))
                .is_err());
        }
        let receipt = job
            .finish("completed", "folderCreated", Some(CREATED.into()))
            .unwrap();
        assert!(!receipt.undo_eligible);
        assert_eq!(
            receipt.intent_digest,
            checksum(&[
                "local-folder-v1:create-only",
                profile.to_str().unwrap(),
                &digest,
                SOURCE
            ])
        );
        let projection = retention_tests::projection(profile);
        retention_tests::project(&projection, &receipt);
        job.acknowledge(&ack(&receipt)).unwrap();
        drop(job);
        let mut index = shared.history_connection().unwrap();
        assert_eq!(
            retention::compact(&mut index, &projection, 0, |_| Ok(())).unwrap(),
            1
        );
        drop(index);
        drop(shared);
        let shared = Shared::open(profile).unwrap();
        assert_eq!(
            attached(profile, &shared, FIRST).recover().unwrap(),
            Some(receipt)
        );
        assert_committed(profile, &shared, 3);
    });
}

#[test]
fn interrupted_creation_keeps_the_directory_and_children_blocked_after_restart() {
    fixture(|profile, shared| {
        let (_, target, _) = ticket(profile);
        attached(profile, &shared, FIRST)
            .accept_folder(SOURCE)
            .unwrap();
        drop(shared);
        let shared = Shared::open(profile).unwrap();
        let mut job = attached(profile, &shared, FIRST);
        let result = job.recover().unwrap().unwrap();
        assert_eq!(result.status, "needsReview");
        assert_eq!(result.reason, "interrupted");
        job.acknowledge(&ack(&result)).unwrap();
        drop(job);
        drop(shared);
        let shared = Shared::open(profile).unwrap();
        let db = shared.history_connection().unwrap();
        for name in [&target, &format!(r"{target}\photo.jpg")] {
            assert!(catalog::check_pending(&db, "main", Some(name)).is_err());
        }
        assert_eq!(
            attached(profile, &shared, FIRST).recover().unwrap(),
            Some(result)
        );
    });
}

#[test]
fn folder_reservations_and_exclusive_create_protect_the_first_object() {
    fixture(|profile, shared| {
        let (from, to, _) = ticket(profile);
        let input = Path::new(&from);
        let output = Path::new(&to);
        let ancestor = output.parent().unwrap();
        fs::create_dir_all(input).unwrap();
        fs::create_dir_all(ancestor).unwrap();
        let reservation = shared
            .admission
            .try_reserve(FIRST, &[input], &[output])
            .unwrap();
        let source = directory(input).unwrap();
        let parent = directory(ancestor).unwrap();
        reservation
            .require_folder(&source, folder::Creation::Local)
            .unwrap();
        assert!(reservation
            .require_folder(&source, folder::Creation::CrossVolume)
            .is_err());
        let original = staging::published_revision(&source).unwrap();
        let created = create_directory_exclusive(&parent, output).unwrap();
        let stamp = staging::published_revision(&created).unwrap();
        assert!(folder::matches_creation(&original, &stamp));
        assert!(fs::remove_dir(output).is_err());
        drop(created);
        assert!(shared
            .admission
            .try_reserve(SECOND, &[], &[&output.join("child")])
            .is_err());
        drop(reservation);
        assert_eq!(
            create_directory_exclusive(&parent, output)
                .unwrap_err()
                .kind(),
            std::io::ErrorKind::AlreadyExists
        );
        assert_eq!(
            staging::published_revision(&directory(output).unwrap()),
            Some(stamp)
        );
        let occupied = shared
            .admission
            .try_reserve(FIRST, &[input], &[output])
            .unwrap();
        assert!(occupied
            .require_folder(&source, folder::Creation::Local)
            .is_err());
    });
}

#[test]
fn a_late_junction_never_redirects_directory_creation() {
    fixture(|profile, shared| {
        let (from, to, _) = ticket(profile);
        let input = Path::new(&from);
        let output = Path::new(&to);
        let ancestor = output.parent().unwrap();
        fs::create_dir_all(input).unwrap();
        fs::create_dir_all(ancestor).unwrap();
        let parent = directory(ancestor).unwrap();
        let _reservation = shared
            .admission
            .try_reserve(FIRST, &[input], &[output])
            .unwrap();
        let elsewhere = profile.parent().unwrap().join("elsewhere");
        fs::create_dir(&elsewhere).unwrap();
        simplefile_core::links::make_junction(output, &elsewhere).unwrap();
        fs::remove_dir(&elsewhere).unwrap();
        assert!(create_directory_exclusive(&parent, output).is_err());
        assert!(!elsewhere.exists());
        fs::remove_dir(output).unwrap();
    });
}

#[test]
fn directory_creation_refuses_unbound_membership_and_excessive_depth() {
    fixture(|profile, shared| {
        let (source, target, _) = ticket(profile);
        let root = profile.parent().unwrap();
        for name in [
            r".sumafile-abcdef1234567890abcdef1234567890.undo",
            r".SUMAFILE-ABCDEF1234567890ABCDEF1234567890.READY",
        ] {
            assert!(folder::validate_scope(
                root,
                &source.replace("album", name),
                &target.replace("album", name)
            )
            .is_err());
        }
        let deepest = target.replace("album", &format!("{}album", "x\\".repeat(30)));
        folder::validate_scope(root, &source, &deepest).unwrap();
        assert!(
            folder::validate_scope(root, &source, &deepest.replace("album", r"x\album")).is_err()
        );
        let mut job = attached(profile, &shared, FIRST);
        fs::write(profile.join("pilot-member.bin"), b"unexpected").unwrap();
        assert!(job.accept_folder(SOURCE).is_err());
        assert!(Job::snapshot_shared(profile, FIRST, "session", &shared).is_err());
        fs::remove_file(profile.join("pilot-member.bin")).unwrap();
        assert_committed(profile, &shared, 0);
    });
}

#[test]
fn only_enrollment_five_can_accept_and_reopen_a_managed_folder() {
    use membership::Reader;

    fn identity(path: &Path) -> String {
        let id = staging::file_id_from_handle(&directory(path).unwrap()).unwrap();
        format!("{:x}.{:x}", id.0, id.1)
    }

    fixture(|outer, _| {
        let root = outer.parent().unwrap().join("pilot-install");
        let profile = root.join("profiles").join(SECOND).join("profile");
        fs::create_dir_all(profile.join("transfer-queue")).unwrap();
        fs::write(profile.join("local-copy.owner"), "shared-v1").unwrap();
        fs::write(profile.join("local-copy.new"), []).unwrap();
        proposal(&profile, FIRST, "photo.jpg");
        let shared = Shared::open(&profile).unwrap();
        ticket(&profile);
        let marker = profile.join("pilot-member.bin");
        let install = checksum(&[
            "sumafile/pilot-trial/windows-x64",
            root.to_str().unwrap(),
            &identity(&root),
        ]);
        let suffix = format!("{install}:{}", identity(&profile));
        let enrolled = format!("folder-v11:{suffix}");
        let legacy = format!("verified-v10:{suffix}");

        // A missing, old, malformed or copied marker must never turn this
        // managed ticket into an ordinary unmanaged one.
        assert!(Job::claim(&profile, FIRST).is_err());
        for invalid in [
            install.clone(),
            format!("move-v7:{suffix}"),
            format!("replace-v9:{suffix}"),
            legacy.clone(),
            format!("folder-v11:{suffix}:extra"),
            format!("folder-v11:foreign:{}", identity(&profile)),
            format!("folder-v11:{install}:{}", identity(&root)),
        ] {
            fs::write(&marker, invalid).unwrap();
            assert!(Job::claim(&profile, FIRST).is_err());
        }
        fs::write(&marker, format!("review-v5:{suffix}")).unwrap();
        assert!(membership::pin(&profile, Reader::Preservation)
            .unwrap()
            .is_some());
        assert!(membership::pin(&profile, Reader::Folder).unwrap().is_some());
        fs::write(&marker, &enrolled).unwrap();
        assert!(membership::pin(&profile, Reader::Preservation).is_err());
        for reader in [
            Reader::Reviewed,
            Reader::Replacement,
            Reader::VerifiedMove,
            Reader::Folder,
        ] {
            assert!(membership::pin(&profile, reader).unwrap().is_some());
        }
        let mut job = attached(&profile, &shared, FIRST);
        fs::write(&marker, &legacy).unwrap();
        assert!(job.accept_folder(SOURCE).is_err());
        fs::write(&marker, &enrolled).unwrap();
        assert_committed(&profile, &shared, 0);

        let pin = job.accept_folder(SOURCE).unwrap().unwrap();
        assert!(fs::write(&marker, &legacy).is_err());
        let receipt = job
            .finish("completed", "folderCreated", Some(CREATED.into()))
            .unwrap();
        assert!(!receipt.undo_eligible);
        job.acknowledge(&ack(&receipt)).unwrap();
        drop(pin);
        drop(job);
        drop(shared);
        fs::write(&marker, &legacy).unwrap();
        assert!(Shared::open(&profile).is_err());
        fs::write(&marker, &enrolled).unwrap();
        let reopened = Shared::open(&profile).unwrap();
        assert_eq!(
            attached(&profile, &reopened, FIRST).recover().unwrap(),
            Some(receipt)
        );
        assert_committed(&profile, &reopened, 3);
    });
}

#[test]
fn folder_receipt_rejects_unexpected_file_transfer_evidence() {
    for damage in [
        "INSERT INTO copy_stage VALUES('digest','path','id')",
        "CREATE TABLE replacement_steps(version INTEGER)",
    ] {
        fixture(|profile, shared| {
            ticket(profile);
            let mut job = attached(profile, &shared, FIRST);
            assert!(job.accept_folder(SOURCE).unwrap().is_none());
            job.finish("completed", "folderCreated", Some(CREATED.into()))
                .unwrap();
            job.db.execute_batch(damage).unwrap();
            assert!(job.recover().is_err());
            drop(job);
            drop(shared);
            assert!(Shared::open(profile).is_err());
        });
    }
}
