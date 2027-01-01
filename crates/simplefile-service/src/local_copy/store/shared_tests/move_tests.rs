use super::*;
use crate::local_copy::{catalog, store::PendingCopies};

const SOURCE: &str = "1.2.3.4.5.6";
const MOVED: &str = "1.2.3.4.5.7";

// Build the client ticket independently. Even a flat move must bind both
// parents and the selected revision before the service can accept it.
fn move_ticket(profile: &Path, id: &str, nested: bool) -> (String, String, String) {
    let root = profile.parent().unwrap();
    let name = if nested {
        r"folder\photo.jpg"
    } else {
        "photo.jpg"
    };
    let source = root.join("input").join(name);
    let target = root.join("output").join(name);
    let source = source.to_str().unwrap();
    let target = target.to_str().unwrap();
    let digest = checksum(&["move-proposal-v1", id, source, target, "from", "to", SOURCE]);
    let mut db = Connection::open(Job::ticket_path(profile, id).unwrap()).unwrap();
    let tx = db.transaction().unwrap();
    tx.execute_batch(
        "PRAGMA user_version=7;
         ALTER TABLE proposal ADD COLUMN source_parent TEXT;
         ALTER TABLE proposal ADD COLUMN destination_parent TEXT;
         ALTER TABLE proposal ADD COLUMN selected_revision TEXT;",
    )
    .unwrap();
    tx.execute(
        "UPDATE proposal SET source=?1,destination=?2,source_parent='from',
         destination_parent='to',selected_revision=?3,checksum=?4",
        params![source, target, SOURCE, digest],
    )
    .unwrap();
    tx.commit().unwrap();
    (source.into(), target.into(), digest)
}

// Measure the acceptance transaction, including the move's pending-copy
// preflight. No copy or rename I/O is timed. Alternate routes against a
// single, growing catalog and keep raw microseconds for paired comparisons.
#[test]
#[ignore = "writes and reopens 3,328 tickets on a disposable NTFS volume"]
fn measure_mixed_local_intents() {
    mixed_local_intents(3072, 128);
}

#[test]
fn mixed_admission_settles_every_intent() {
    mixed_local_intents(2, 2);
}

fn mixed_local_intents(history: usize, pairs: usize) {
    fixture(|profile, shared| {
        let mut moves = Vec::with_capacity(pairs);
        let mut copies = Vec::with_capacity(pairs);
        let total = history + 2 * pairs;
        for n in 0..total {
            let id = if n == 0 {
                FIRST.to_owned()
            } else {
                let id = format!("{n:032x}");
                proposal(profile, &id, "photo.jpg");
                id
            };
            let moving = n >= history && n % 2 == 1;
            if moving {
                move_ticket(profile, &id, false);
            }
            let mut job = attached(profile, &shared, &id);
            let start = std::time::Instant::now();
            let reason = if moving {
                job.accept_move(SOURCE).unwrap();
                moves.push(start.elapsed().as_micros());
                "moved"
            } else {
                job.accept(SOURCE).unwrap();
                if n >= history {
                    copies.push(start.elapsed().as_micros());
                }
                job.record_test_stage();
                "published"
            };
            let receipt = job.finish("completed", reason, Some(MOVED.into())).unwrap();
            assert_eq!(receipt.status, "completed");
            job.acknowledge(&ack(&receipt)).unwrap();
        }
        drop(shared);
        let reopened = Shared::open(profile).unwrap();
        let page = reopened.page("session", request(0, 0, 1)).unwrap();
        assert_eq!(page.high_water, (3 * total) as i64);
        for (action, mut samples) in [("move", moves), ("copy", copies)] {
            assert_eq!(samples.len(), pairs);
            samples.sort_unstable();
            println!("{action} us {samples:?}");
        }
    });
}

#[test]
fn move_acceptance_binds_kind_selection_and_original_identity_through_restart() {
    for nested in [false, true] {
        fixture(|profile, shared| {
            let mut ordinary = attached(profile, &shared, FIRST);
            assert!(ordinary.accept_move(SOURCE).is_err());
            drop(ordinary);
            let (from, to, digest) = move_ticket(profile, FIRST, nested);
            assert!(Job::snapshot(profile, FIRST, "isolated").is_err());
            assert!(Job::claim(profile, FIRST)
                .unwrap()
                .accept_move(SOURCE)
                .is_err());
            let mut job = attached(profile, &shared, FIRST);
            assert!(job.matches(&from, &to).is_err());
            assert!(job.proposed().is_err());
            assert!(job.accept(SOURCE).is_err());
            assert!(job.skip(SOURCE, SECOND, "version").is_err());
            assert!(job.matches_move(&from, &to, MOVED).is_err());
            assert!(job.matches_move(&to, &from, SOURCE).is_err());
            assert!(job.accept_move(MOVED).is_err());
            job.matches_move(&from, &to, SOURCE).unwrap();
            inject_failure(&mut job, "UPDATE OF accepted ON main.proposal", |job| {
                job.accept_move(SOURCE)
            });
            assert_committed(profile, &shared, 0);
            job.accept_move(SOURCE).unwrap();
            assert!(job
                .finish("completed", "published", Some(MOVED.into()))
                .is_err());
            for revision in ["1.8.3.4.5.7", "1.2.3.4.5.0", "unknown"] {
                assert!(job
                    .finish("completed", "moved", Some(revision.into()))
                    .is_err());
            }
            let receipt = job
                .finish("completed", "moved", Some(MOVED.into()))
                .unwrap();
            assert!(receipt.undo_eligible);
            assert_eq!(
                receipt.intent_digest,
                checksum(&[
                    "local-move-v1:create-only:rename",
                    profile.to_str().unwrap(),
                    &digest,
                    SOURCE
                ])
            );
            job.acknowledge(&ack(&receipt)).unwrap();
            drop(job);
            drop(shared);
            let shared = Shared::open(profile).unwrap();
            let mut job = attached(profile, &shared, FIRST);
            assert!(job.matches(&from, &to).is_err());
            job.matches_move(&from, &to, SOURCE).unwrap();
            assert_eq!(job.recover().unwrap(), Some(receipt));
            assert_committed(profile, &shared, 3);
        });
    }
}

#[test]
fn interrupted_move_keeps_both_names_reserved_after_ack_and_restart() {
    fixture(|profile, shared| {
        move_ticket(profile, FIRST, false);
        attached(profile, &shared, FIRST)
            .accept_move(SOURCE)
            .unwrap();
        drop(shared);
        let shared = Shared::open(profile).unwrap();
        let renamed = profile.parent().unwrap().join(r"input\renamed.jpg");
        let check_alias = |db: &Connection| {
            let path = renamed.to_str().unwrap();
            assert!(catalog::check_move_sources(db, "main", (path, MOVED), None).is_err());
            catalog::check_move_sources(db, "main", (path, "1.3.3.4.5.7"), None).unwrap();
        };
        // Even before the original accepted ticket is recovered, the index
        // alone must protect the same object under an unrelated file name.
        check_alias(&shared.history_connection().unwrap());
        let mut job = attached(profile, &shared, FIRST);
        let receipt = job.recover().unwrap().unwrap();
        assert_eq!(receipt.status, "needsReview");
        assert_eq!(receipt.reason, "interrupted");
        assert!(!receipt.undo_eligible && receipt.revision.is_none());
        job.acknowledge(&ack(&receipt)).unwrap();
        drop(job);
        drop(shared);
        let shared = Shared::open(profile).unwrap();
        check_alias(&shared.history_connection().unwrap());
        let mut job = attached(profile, &shared, FIRST);
        assert_eq!(job.recover().unwrap(), Some(receipt));
        assert!(job.accept_move(SOURCE).is_err());
        proposal(profile, SECOND, "photo.jpg");
        assert!(attached(profile, &shared, SECOND).accept("other").is_err());
        move_ticket(profile, SECOND, true);
        assert!(attached(profile, &shared, SECOND)
            .accept_move(SOURCE)
            .is_err());
    });
}

#[test]
fn move_guard_rejects_a_downgraded_claim_and_an_unresolved_copy_source() {
    fixture(|profile, shared| {
        let (_, target, _) = move_ticket(profile, FIRST, false);
        attached(profile, &shared, FIRST)
            .accept_move(SOURCE)
            .unwrap();
        let db = shared.history_connection().unwrap();
        // A valid old copy reservation must not replace a move's file ID.
        db.execute(
            "UPDATE pending SET checksum=?1",
            [checksum(&[FIRST, &target])],
        )
        .unwrap();
        drop(db);
        drop(shared);
        assert!(Shared::open(profile).is_err());
    });
    fixture(|profile, shared| {
        let mut copy = attached(profile, &shared, FIRST);
        copy.accept(SOURCE).unwrap();
        copy.finish("needsReview", "interrupted", None).unwrap();
        let db = shared.history_connection().unwrap();
        let renamed = profile.parent().unwrap().join(r"input\renamed.jpg");
        assert!(
            catalog::check_move_sources(&db, "main", (renamed.to_str().unwrap(), MOVED), None)
                .is_err()
        );
    });
}

#[test]
fn exchange_checks_both_names_and_both_identities_against_unsettled_transfers() {
    for rename in [true, false] {
        fixture(|profile, shared| {
            if rename {
                move_ticket(profile, FIRST, false);
                attached(profile, &shared, FIRST)
                    .accept_move(SOURCE)
                    .unwrap();
            } else {
                let mut copy = attached(profile, &shared, FIRST);
                copy.accept(SOURCE).unwrap();
                copy.finish("needsReview", "interrupted", None).unwrap();
            }
            let db = shared.history_connection().unwrap();
            let free = (r"D:\fixture\image.jpg", "1.a.3.4.5.7");
            let other = (r"D:\fixture\renamed.jpg", "1.b.3.4.5.7");
            let check =
                |first, second| catalog::check_move_sources(&db, "main", first, Some(second));
            check(free, other).unwrap();
            for conflict in [
                (r"D:\fixture\PHOTO.jpg", other.1),
                (other.0, MOVED),
                (other.0, "broken"),
            ] {
                assert!(check(free, conflict).is_err());
                assert!(check(conflict, free).is_err());
            }
        });
    }
}

#[test]
fn move_blocks_renamed_source_and_stage_of_unresolved_flat_and_nested_copies() {
    for nested in [false, true] {
        fixture(|profile, shared| {
            move_ticket(profile, FIRST, false);
            let name = if nested {
                r"old\unrelated.bin"
            } else {
                "unrelated.bin"
            };
            let root = profile.parent().unwrap();
            let source = root.join("input").join(name);
            let target = root.join("output").join(name);
            let stage = sumafile_transfer::staging::staging_path_for(&target, SECOND).unwrap();
            let old = "1.a.3.4.5.6";
            proposal(profile, SECOND, name);
            if nested {
                let digest = checksum(&[
                    SECOND,
                    source.to_str().unwrap(),
                    target.to_str().unwrap(),
                    "from",
                    "to",
                    old,
                ]);
                let db = Connection::open(Job::ticket_path(profile, SECOND).unwrap()).unwrap();
                db.execute_batch(
                    "PRAGMA user_version=5;
                     ALTER TABLE proposal ADD COLUMN source_parent TEXT;
                     ALTER TABLE proposal ADD COLUMN destination_parent TEXT;
                     ALTER TABLE proposal ADD COLUMN selected_revision TEXT;",
                )
                .unwrap();
                db.execute(
                    "UPDATE proposal SET source_parent='from', destination_parent='to',
                     selected_revision=?1, checksum=?2",
                    params![old, digest],
                )
                .unwrap();
            }

            let mut copy = attached(profile, &shared, SECOND);
            copy.accept(old).unwrap();
            let mut movement = attached(profile, &shared, FIRST);
            let busy = movement.accept_move(SOURCE).unwrap_err();
            assert!(busy.contains("Wait for it to settle"), "{busy}");
            copy.record_stage(&stage, "1.2").unwrap();
            // The original job still holds its .busy lease. A move must be
            // able to verify both identities without waiting on that lease.
            let check = |db: &Connection| {
                for alias in ["1.a.3.4.5.7", "1.2.3.4.5.9"] {
                    assert!(PendingCopies::capture(db, "main", profile, alias).is_err());
                }
                PendingCopies::capture(db, "main", profile, "1.b.3.4.5.7").unwrap();
            };
            check(&shared.history_connection().unwrap());
            assert!(movement.accept_move(SOURCE).unwrap_err().contains("staged"));
            drop(movement);
            drop(copy);
            drop(shared);
            let shared = Shared::open(profile).unwrap();
            check(&shared.history_connection().unwrap());
            let mut copy = attached(profile, &shared, SECOND);
            let receipt = copy.recover().unwrap().unwrap();
            copy.acknowledge(&ack(&receipt)).unwrap();
            drop(copy);
            drop(shared);
            let shared = Shared::open(profile).unwrap();
            check(&shared.history_connection().unwrap());
            assert!(attached(profile, &shared, FIRST)
                .accept_move(SOURCE)
                .is_err());
            // A corrupt stage row cannot grant permission to move anything.
            let ticket = Connection::open(Job::ticket_path(profile, SECOND).unwrap()).unwrap();
            ticket
                .execute("UPDATE copy_stage SET file_id='unverified'", [])
                .unwrap();
            let db = shared.history_connection().unwrap();
            assert!(PendingCopies::capture(&db, "main", profile, "1.b.3.4.5.7").is_err());
        });
    }
}

#[test]
fn move_rechecks_pending_copy_set_before_writing_either_intent() {
    fixture(|profile, shared| {
        let mut db = shared.history_connection().unwrap();
        let before = PendingCopies::capture(&db, "main", profile, SOURCE).unwrap();
        let mut copy = attached(profile, &shared, FIRST);
        copy.accept("1.a.3.4.5.6").unwrap();
        let tx = db.transaction().unwrap();
        assert!(before.verify(&tx, "main").is_err());
        assert!(PendingCopies::capture(&tx, "main", profile, SOURCE).is_err());
        tx.rollback().unwrap();
        copy.finish("needsReview", "interrupted", None).unwrap();
        // The source is known but no evidence remains for the stage.
        assert!(PendingCopies::capture(&db, "main", profile, SOURCE).is_err());
    });
}

#[test]
fn move_refuses_unverified_members_and_tampered_kind_or_parent() {
    fixture(|profile, shared| {
        move_ticket(profile, FIRST, true);
        let mut db = Connection::open(Job::ticket_path(profile, FIRST).unwrap()).unwrap();
        for damage in [
            "PRAGMA user_version=5",
            "UPDATE proposal SET destination_parent='other'",
            "UPDATE proposal SET source_parent='other'",
            "UPDATE proposal SET selected_revision='changed'",
        ] {
            let tx = db.transaction().unwrap();
            tx.execute_batch(damage).unwrap();
            assert!(
                super::super::Proposal::read(&tx, FIRST).is_err(),
                "{damage}"
            );
            tx.rollback().unwrap();
        }
        fs::write(profile.join("pilot-member.bin"), []).unwrap();
        assert!(attached(profile, &shared, FIRST)
            .accept_move(SOURCE)
            .is_err());
        assert_committed(profile, &shared, 0);
        let managed = profile.join(r"pilot-install\profiles\member\profile");
        fs::create_dir_all(&managed).unwrap();
        use crate::local_copy::membership::{pin, Reader};
        assert!(pin(&managed, Reader::Reviewed).is_err());
        assert!(pin(&managed, Reader::Replacement).is_err());
    });
}
