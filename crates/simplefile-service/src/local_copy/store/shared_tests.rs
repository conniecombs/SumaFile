//! Exercise the real attached databases. A ticket, its destination claim and
//! the profile replay sequence must all advance in the same SQLite commit.

use super::{checksum, Job};
use crate::local_copy::{
    catalog::Shared, migration, Acknowledge, LocalCopyReceipt, PageRequest, SetAdmission,
};
use rusqlite::{params, Connection};
use std::fs;
use std::os::windows::fs::OpenOptionsExt;
use std::path::Path;
use windows_sys::Win32::Storage::FileSystem::FILE_SHARE_READ;

mod catalog_upgrade_tests;
mod commit_tests;
mod control_tests;
mod folder_tests;
mod keep_both_tests;
mod move_tests;
mod pressure_tests;
mod retention_tests;
mod review_tests;
mod skip_tests;

const FIRST: &str = "1234567890abcdef1234567890abcdef";
const SECOND: &str = "abcdef1234567890abcdef1234567890";

// Windows can supply TEMP through a short name or a redirected folder.
// Record the real spelling up front, just like a reviewed Explorer ticket.
fn fixture_temp() -> std::path::PathBuf {
    let resolved = fs::canonicalize(std::env::temp_dir()).unwrap();
    let path = resolved.to_str().unwrap().strip_prefix(r"\\?\").unwrap();
    assert!(Path::new(path).is_absolute());
    Path::new(path).to_owned()
}

fn fixture(check: impl FnOnce(&Path, Shared)) {
    let root = fixture_temp().join(format!(
        "sumafile-shared-{}",
        crate::progress::generate_transfer_operation_id()
    ));
    let profile = root.join("profile");
    fs::create_dir_all(profile.join("transfer-queue")).unwrap();
    fs::write(profile.join("local-copy.owner"), "shared-v1").unwrap();
    fs::write(profile.join("local-copy.new"), []).unwrap();
    proposal(&profile, FIRST, "photo.jpg");
    check(&profile, Shared::open(&profile).unwrap());
    fs::remove_dir_all(root).unwrap();
}

fn single_ticket(check: impl FnOnce(&Path, &Path, &Path)) {
    let root = fixture_temp().join(format!(
        "sumafile-migration-{}",
        crate::progress::generate_transfer_operation_id()
    ));
    let profile = root.join("profile");
    let folder = profile.join("transfer-queue");
    fs::create_dir_all(&folder).unwrap();
    fs::write(profile.join("local-copy.owner"), FIRST).unwrap();
    proposal(&profile, FIRST, "photo.jpg");
    check(
        &profile,
        &folder.join(format!("{FIRST}.queue")),
        &folder.join("copy-index.db"),
    );
    fs::remove_dir_all(root).unwrap();
}

fn migrate(profile: &Path, cut: &str) -> Result<(), String> {
    let mut owner = fs::OpenOptions::new()
        .read(true)
        .write(true)
        .share_mode(FILE_SHARE_READ)
        .open(profile.join("local-copy.owner"))
        .unwrap();
    migration::migrate(profile, &mut owner, FIRST, |point| {
        if point == cut {
            return Err("injected migration failure".into());
        }
        Ok(())
    })
}

fn proposal(profile: &Path, id: &str, name: &str) {
    let root = profile.parent().unwrap();
    let source = root.join("input").join(name);
    let destination = root.join("output").join(name);
    let source = source.to_str().unwrap();
    let destination = destination.to_str().unwrap();
    let db = Connection::open(profile.join("transfer-queue").join(format!("{id}.queue"))).unwrap();
    db.execute_batch(
        "PRAGMA user_version=4;
         CREATE TABLE proposal(id TEXT PRIMARY KEY, source TEXT NOT NULL, destination TEXT NOT NULL,
             checksum TEXT NOT NULL, accepted INTEGER NOT NULL DEFAULT 0);",
    )
    .unwrap();
    db.execute(
        "INSERT INTO proposal VALUES (?1, ?2, ?3, ?4, 0)",
        params![
            id,
            source,
            destination,
            checksum(&[id, source, destination])
        ],
    )
    .unwrap();
}

fn attached(profile: &Path, shared: &Shared, id: &str) -> Job {
    let mut job = Job::claim(profile, id).unwrap();
    job.attach(shared).unwrap();
    job
}

// Model a desktop client reading the catalog throughout a publication.
// A lock conflict must fail immediately instead of waiting for the test itself.
fn catalog_reader(shared: &Shared, job: &Job) -> Connection {
    job.db.busy_timeout(std::time::Duration::ZERO).unwrap();
    let reader = shared.history_connection().unwrap();
    reader
        .execute_batch("BEGIN; SELECT count(*) FROM pending")
        .unwrap();
    reader
}

fn request(after_sequence: i64, through_sequence: i64, limit: i64) -> PageRequest {
    PageRequest {
        epoch: "session".into(),
        after_sequence,
        through_sequence,
        limit,
    }
}

fn ack(receipt: &LocalCopyReceipt) -> Acknowledge {
    Acknowledge {
        operation_id: receipt.operation_id.clone(),
        receipt_id: receipt.receipt_id.clone(),
        intent_digest: receipt.intent_digest.clone(),
        sequence: receipt.sequence,
    }
}

fn inject_failure<T: std::fmt::Debug>(
    job: &mut Job,
    event: &str,
    change: impl FnOnce(&mut Job) -> Result<T, String>,
) {
    // ABORT only undoes the triggering statement. Rolling back the rest of
    // the transaction, including writes to the other database, is up to Job.
    job.db
        .execute_batch(&format!(
            "CREATE TEMP TRIGGER fail_write AFTER {event}
         BEGIN SELECT RAISE(ABORT, 'injected write failure'); END;"
        ))
        .unwrap();
    let error = change(job).unwrap_err();
    assert!(error.contains("injected write failure"), "{error}");
    assert!(job.db.is_autocommit());
    job.db
        .execute_batch("DROP TRIGGER temp.fail_write")
        .unwrap();
}

fn assert_committed(profile: &Path, shared: &Shared, sequence: i64) {
    assert_committed_outcome(profile, shared, sequence, "completed");
}

fn assert_committed_outcome(profile: &Path, shared: &Shared, sequence: i64, outcome: &str) {
    // All three observations use separate connections from the writer.
    let ticket = Job::snapshot_shared(profile, FIRST, "session", shared).unwrap();
    assert_eq!(ticket.high_water, sequence);
    assert_eq!(ticket.acknowledged, sequence == 3);
    assert_eq!(ticket.receipt.is_some(), sequence >= 2);
    let page = shared.page("session", request(0, 0, 8)).unwrap();
    assert_eq!(page.high_water, sequence);
    assert!(shared.subscribe(sequence).is_ok());
    assert!(shared.subscribe(sequence + 1).is_err());
    assert_eq!(page.next_sequence, sequence);
    assert!(!page.has_more);
    assert_eq!(page.entries.len(), sequence as usize);
    for (index, entry) in page.entries.iter().enumerate() {
        assert_eq!(entry.sequence, index as i64 + 1);
        assert_eq!(entry.operation_id, FIRST);
        assert_eq!(entry.state, ["accepted", outcome, "acknowledged"][index]);
        if index == 1 {
            assert_eq!(entry.receipt, ticket.receipt);
        } else {
            assert!(entry.receipt.is_none());
        }
    }
    let db = Connection::open(profile.join("transfer-queue").join("copy-index.db")).unwrap();
    let counts: (i64, i64) = db
        .query_one(
            "SELECT jobs, (SELECT count(*) FROM pending) FROM profile",
            [],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )
        .unwrap();
    assert_eq!(counts, (i64::from(sequence > 0), i64::from(sequence == 1)));
}

#[test]
fn conflict_decision_and_both_events_commit_or_roll_back_together() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        inject_failure(&mut job, "INSERT ON catalog.skips", |job| {
            job.skip("source-revision", SECOND, "reviewed-version")
        });
        assert_committed(profile, &shared, 0);
        assert!(job
            .replay_skip(SECOND, "reviewed-version")
            .unwrap()
            .is_none());
        let receipt = job
            .skip("source-revision", SECOND, "reviewed-version")
            .unwrap();
        assert_eq!(receipt.status, "failed");
        assert!(!receipt.undo_eligible);
        assert!(job.replay_skip(SECOND, "other-version").is_err());
        assert_eq!(
            job.replay_skip(SECOND, "reviewed-version").unwrap(),
            Some(receipt)
        );
        let page = shared.page("session", request(0, 0, 8)).unwrap();
        assert_eq!(page.high_water, 2);
        assert_eq!(page.entries[0].state, "accepted");
        assert_eq!(page.entries[1].state, "failed");
        assert_eq!(
            page.entries[1].receipt,
            Job::snapshot_shared(profile, FIRST, "session", &shared)
                .unwrap()
                .receipt
        );
    });
}

#[test]
fn failed_acceptance_finish_and_ack_roll_back_both_databases_without_gaps() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        inject_failure(&mut job, "UPDATE OF accepted ON main.proposal", |job| {
            job.accept("source-revision")
        });
        assert_committed(profile, &shared, 0);
        job.accept("source-revision").unwrap();
        job.record_test_stage();
        let publish = |job: &mut Job| job.finish("completed", "published", Some("owned".into()));
        inject_failure(&mut job, "INSERT ON catalog.changes", publish);
        assert_committed(profile, &shared, 1);
        let receipt = publish(&mut job).unwrap();
        let command = ack(&receipt);
        inject_failure(&mut job, "INSERT ON catalog.changes", |job| {
            job.acknowledge(&command)
        });
        assert_committed(profile, &shared, 2);
        job.acknowledge(&command).unwrap();
        drop(job);
        drop(shared);

        let reopened = Shared::open(profile).unwrap();
        let mut retry = attached(profile, &reopened, FIRST);
        assert_eq!(retry.recover().unwrap(), Some(receipt));
        retry.acknowledge(&command).unwrap();
        assert_committed(profile, &reopened, 3);
    });
}

#[test]
fn recovery_retains_an_unresolved_destination_and_respects_a_pinned_watermark() {
    fixture(|profile, shared| {
        attached(profile, &shared, FIRST)
            .accept("source-revision")
            .unwrap();
        drop(shared);
        let reopened = Shared::open(profile).unwrap();
        let mut job = attached(profile, &reopened, FIRST);
        let review = job.recover().unwrap().unwrap();
        assert_eq!(review.status, "needsReview");
        let first = reopened.page("session", request(0, 0, 1)).unwrap();
        assert_eq!(first.high_water, 2);
        assert_eq!(first.active_operations, Some(vec![]));
        assert!(first.has_more);
        job.acknowledge(&ack(&review)).unwrap();
        let last = reopened
            .page("session", request(first.next_sequence, first.high_water, 1))
            .unwrap();
        assert!(!last.has_more);
        assert!(last.active_operations.is_none());
        assert_eq!(last.next_sequence, 2);
        assert_eq!(last.entries[0].receipt, Some(review));
        assert!(reopened.page("other-session", request(2, 0, 1)).is_err());

        proposal(profile, SECOND, "PHOTO.JPG");
        let mut other = attached(profile, &reopened, SECOND);
        assert!(other.accept("second-revision").is_err());
        assert_eq!(
            Job::snapshot(profile, SECOND, "session")
                .unwrap()
                .high_water,
            0
        );
        let tail = reopened.page("session", request(2, 0, 8)).unwrap();
        assert_eq!(tail.high_water, 3);
        assert_eq!(tail.entries.len(), 1);
        assert_eq!(tail.entries[0].state, "acknowledged");
    });
}

#[test]
fn a_missing_or_damaged_index_cannot_reset_a_live_ticket() {
    fixture(|profile, shared| {
        attached(profile, &shared, FIRST)
            .accept("source-revision")
            .unwrap();
        let path = profile.join("transfer-queue").join("copy-index.db");
        let backup = profile.join("saved-index.db");
        // The live owner pins its index. Simulate losing it while offline.
        drop(shared);
        fs::rename(&path, &backup).unwrap();
        assert!(Shared::open(profile).is_err());
        assert!(!path.exists());
        fs::rename(backup, &path).unwrap();
        let shared = Shared::open(profile).unwrap();
        let db = Connection::open(&path).unwrap();
        db.execute("UPDATE changes SET body=body || ' ' WHERE seq=1", [])
            .unwrap();
        assert!(shared.page("session", request(0, 0, 8)).is_err());
        assert!(Job::snapshot_shared(profile, FIRST, "session", &shared).is_err());
        db.execute("DELETE FROM changes WHERE seq=1", []).unwrap();
        drop(db);
        assert!(Shared::open(profile).is_err());
        assert!(Job::claim(profile, FIRST).unwrap().attach(&shared).is_err());
        assert_eq!(
            Job::snapshot(profile, FIRST, "session").unwrap().state,
            "accepted"
        );
    });
}

#[test]
fn a_lost_ticket_cannot_be_replaced_by_a_fresh_proposal_with_the_same_id() {
    fixture(|profile, shared| {
        attached(profile, &shared, FIRST)
            .accept("source-revision")
            .unwrap();
        let path = Job::ticket_path(profile, FIRST).unwrap();
        fs::rename(&path, profile.join("saved.queue")).unwrap();
        assert!(Job::claim(profile, FIRST).is_err());
        assert!(!path.exists());
        proposal(profile, FIRST, "photo.jpg");
        assert!(Job::claim(profile, FIRST).unwrap().attach(&shared).is_err());
        assert!(Job::snapshot_shared(profile, FIRST, "session", &shared).is_err());
        let page = shared.page("session", request(0, 0, 8)).unwrap();
        assert_eq!(page.high_water, 1);
        assert_eq!(page.entries[0].state, "accepted");
    });
}

#[test]
fn shared_snapshots_refuse_rollback_and_a_different_valid_terminal_receipt() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source-revision").unwrap();
        job.record_test_stage();
        let receipt = job
            .finish("completed", "published", Some("original".into()))
            .unwrap();
        job.acknowledge(&ack(&receipt)).unwrap();
        assert_committed(profile, &shared, 3);

        job.db
            .execute("UPDATE copy_attempt SET acknowledged=0", [])
            .unwrap();
        assert_eq!(
            Job::snapshot(profile, FIRST, "session").unwrap().high_water,
            2
        );
        assert!(Job::snapshot_shared(profile, FIRST, "session", &shared).is_err());

        // Even a consistent ticket checksum and a matching latest ACK cannot
        // authorize a different Undo revision than the phase-two event.
        let changed = checksum(&[&receipt.intent_digest, "completed", "published", "other"]);
        job.db
            .execute(
                "UPDATE copy_attempt SET acknowledged=1, revision='other', checksum=?1",
                [changed],
            )
            .unwrap();
        assert!(
            Job::snapshot(profile, FIRST, "session")
                .unwrap()
                .acknowledged
        );
        assert!(Job::snapshot_shared(profile, FIRST, "session", &shared).is_err());
        drop(job);
        assert!(Job::claim(profile, FIRST).unwrap().attach(&shared).is_err());
        assert!(Job::acknowledge_ticket(profile, Some(&shared), &ack(&receipt)).is_err());
    });
}

#[test]
fn concurrent_acks_wait_for_the_receipt_writer_and_append_once() {
    fixture(|profile, shared| {
        let mut writer = attached(profile, &shared, FIRST);
        writer.accept("source-revision").unwrap();
        writer.record_test_stage();
        let receipt = writer
            .finish("completed", "published", Some("owned".into()))
            .unwrap();
        let command = ack(&receipt);
        std::thread::scope(|threads| {
            let (ready, started) = std::sync::mpsc::channel();
            let listeners: Vec<_> = (0..2)
                .map(|_| {
                    let (ready, shared, command) = (ready.clone(), &shared, &command);
                    threads.spawn(move || {
                        assert!(Job::claim(profile, FIRST).is_err());
                        ready.send(()).unwrap();
                        Job::acknowledge_ticket(profile, Some(shared), command).unwrap();
                    })
                })
                .collect();
            drop(ready);
            for _ in &listeners {
                started.recv().unwrap();
            }
            std::thread::sleep(std::time::Duration::from_millis(40));
            assert!(listeners.iter().all(|task| !task.is_finished()));
            drop(writer);
        });
        assert_committed(profile, &shared, 3);
    });
}

#[test]
fn missing_or_altered_pending_destinations_block_new_acceptance_and_restart() {
    for (review, damage) in [
        (false, "DELETE FROM pending"),
        (true, "UPDATE pending SET destination='elsewhere'"),
    ] {
        fixture(|profile, shared| {
            let mut job = attached(profile, &shared, FIRST);
            job.accept("source-revision").unwrap();
            if review {
                let receipt = job.recover().unwrap().unwrap();
                job.acknowledge(&ack(&receipt)).unwrap();
            }
            drop(job);
            let db =
                Connection::open(profile.join("transfer-queue").join("copy-index.db")).unwrap();
            assert_eq!(db.execute(damage, []).unwrap(), 1);
            drop(db);
            proposal(profile, SECOND, "photo.jpg");
            let mut rival = attached(profile, &shared, SECOND);
            assert!(rival.accept("second-revision").is_err());
            assert_eq!(
                Job::snapshot(profile, SECOND, "session")
                    .unwrap()
                    .high_water,
                0
            );
            drop(rival);
            drop(shared);
            assert!(Shared::open(profile).is_err());
        });
    }
}

#[test]
fn unresolved_capacity_rejects_new_work_without_eviction_and_still_allows_settlement() {
    fixture(|profile, shared| {
        assert_eq!(
            shared.control("session", None).unwrap().capacity_block,
            None
        );
        let mut first = attached(profile, &shared, FIRST);
        first.accept("first-revision").unwrap();
        for n in 1..64 {
            let id = format!("{n:032x}");
            proposal(profile, &id, &format!("reserved-{n}"));
            attached(profile, &shared, &id).accept("revision").unwrap();
        }
        proposal(profile, SECOND, "waiting");
        let mut waiting = attached(profile, &shared, SECOND);
        let blocked = shared.control("session", None).unwrap();
        assert_eq!(blocked.capacity_block.as_deref(), Some("pendingFull"));
        assert!(!blocked.frozen && !blocked.drained);
        assert!(waiting
            .accept("waiting-revision")
            .unwrap_err()
            .contains("pendingFull"));
        let page = shared.page("session", request(0, 0, 64)).unwrap();
        assert_eq!(page.high_water, 64);
        assert_eq!(page.entries[0].operation_id, FIRST);
        let active = page.active_operations.unwrap();
        assert_eq!(active.len(), 64);
        assert_eq!(active[0], format!("{:032x}", 63));
        assert_eq!(active[63], FIRST);
        let receipt = first.finish("failed", "destinationExists", None).unwrap();
        first.acknowledge(&ack(&receipt)).unwrap();
        let available = shared.control("session", None).unwrap();
        assert_eq!(available.capacity_block, None);
        assert_eq!(available.version, blocked.version);
        waiting.accept("waiting-revision").unwrap();
        let tail = shared.page("session", request(64, 0, 64)).unwrap();
        assert_eq!(tail.high_water, 67);
        assert_eq!(tail.entries[0].receipt.as_ref(), Some(&receipt));
        assert_eq!(tail.entries[2].operation_id, SECOND);
    });
}

#[test]
fn catalog_limit_stops_fresh_work_but_allows_settlement_and_replay() {
    fixture(|profile, shared| {
        let mut accepted = attached(profile, &shared, FIRST);
        accepted.accept("revision").unwrap();
        // Inject the high count on an already-open test fixture. The startup
        // checks for missing tickets remain independently enforced.
        let index = Connection::open(profile.join("transfer-queue").join("copy-index.db")).unwrap();
        index
            .execute("UPDATE profile SET jobs=4096 WHERE id=1", [])
            .unwrap();
        let blocked = shared.control("session", None).unwrap();
        assert_eq!(blocked.capacity_block.as_deref(), Some("catalogFull"));
        assert!(!blocked.frozen && !blocked.drained);
        proposal(profile, SECOND, "other");
        let mut waiting = attached(profile, &shared, SECOND);
        assert!(waiting
            .accept("waiting-revision")
            .unwrap_err()
            .contains("catalogFull"));
        let receipt = accepted
            .finish("failed", "destinationExists", None)
            .unwrap();
        accepted.acknowledge(&ack(&receipt)).unwrap();
        let page = shared.page("session", request(0, 0, 64)).unwrap();
        assert_eq!(page.high_water, 3);
        assert_eq!(page.entries[1].receipt.as_ref(), Some(&receipt));
        assert_eq!(shared.control("session", None).unwrap(), blocked);
    });
}

#[test]
fn shared_startup_blocks_live_leases_legacy_tickets_and_missing_accepted_jobs() {
    fixture(|profile, shared| {
        let ticket = Job::ticket_path(profile, FIRST).unwrap();
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source-revision").unwrap();
        drop(shared);
        assert!(Shared::open(profile).is_err());
        drop(job);
        drop(Shared::open(profile).unwrap());

        let legacy = ticket.with_file_name(format!("{SECOND}.queue"));
        Connection::open(&legacy)
            .unwrap()
            .execute_batch("PRAGMA user_version=3; CREATE TABLE old_job(state);")
            .unwrap();
        let original = fs::read(&legacy).unwrap();
        assert!(Shared::open(profile).is_err());
        assert_eq!(original, fs::read(&legacy).unwrap());
        fs::remove_file(legacy).unwrap();
        fs::remove_file(ticket).unwrap();
        assert!(Shared::open(profile).is_err());
    });
}

#[test]
fn freeze_survives_restart_and_only_a_current_command_can_reopen_admission() {
    fixture(|profile, shared| {
        let command = |epoch: &str, id: &str, expected_version, frozen| {
            Some(SetAdmission {
                epoch: epoch.into(),
                command_id: id.into(),
                expected_version,
                frozen,
            })
        };
        let frozen = shared
            .control("old", command("old", FIRST, 0, true))
            .unwrap();
        assert!(frozen.frozen && frozen.drained);
        assert_eq!(
            shared
                .control("old", command("old", FIRST, 0, true))
                .unwrap(),
            frozen
        );
        drop(shared);
        let reopened = Shared::open(profile).unwrap();
        let current = reopened.control("new", None).unwrap();
        assert!(current.frozen && current.drained);
        assert_eq!(current.version, 1);
        let mut job = attached(profile, &reopened, FIRST);
        assert!(job.accept("source-revision").is_err());
        assert!(reopened
            .control("new", command("old", SECOND, 1, false))
            .is_err());
        assert!(reopened
            .control("new", command("new", SECOND, 0, false))
            .is_err());
        assert!(reopened
            .control("new", command("new", FIRST, 1, false))
            .is_err());
        assert_eq!(reopened.control("new", None).unwrap(), current);
        let thaw = reopened
            .control("new", command("new", SECOND, 1, false))
            .unwrap();
        assert!(!thaw.frozen);
        assert_eq!(thaw.version, 2);
        job.accept("source-revision").unwrap();
        assert_committed(profile, &reopened, 1);
    });
}

#[test]
fn migration_restarts_at_each_cut_and_preserves_ack_review_and_stage() {
    for cut in [
        "migration-before-fence",
        "migration-fenced",
        "migration-created",
        "migration-before-commit",
        "migration-committed",
        "migration-indexed",
        "migration-before-truncate",
        "migration-bound",
    ] {
        single_ticket(|profile, ticket, index| {
            let mut job = Job::claim(profile, FIRST).unwrap();
            job.accept("original").unwrap();
            job.record_stage(Path::new("stage"), "v.f").unwrap();
            let receipt = job.finish("needsReview", "interrupted", None).unwrap();
            job.acknowledge(&ack(&receipt)).unwrap();
            drop(job);
            let original = fs::read(ticket).unwrap();
            let owner = profile.join("local-copy.owner");
            assert_eq!(
                migrate(profile, cut).unwrap_err(),
                "injected migration failure"
            );
            let marker = fs::read(&owner).unwrap();
            assert_eq!(marker == FIRST.as_bytes(), cut == "migration-before-fence");
            assert_eq!(marker == b"shared-v1", cut == "migration-bound");
            if matches!(cut, "migration-before-fence" | "migration-fenced") {
                assert!(!index.exists());
            } else if matches!(cut, "migration-created" | "migration-before-commit") {
                // Even the schema creation is part of the rolled back transaction.
                assert_eq!(fs::metadata(index).unwrap().len(), 0);
            }
            migrate(profile, "").unwrap();
            migrate(profile, "").unwrap();
            assert_eq!(fs::read(&owner).unwrap(), b"shared-v1");
            assert_eq!(original, fs::read(ticket).unwrap());
            let shared = Shared::open(profile).unwrap();
            let page = shared.page("session", request(0, 0, 64)).unwrap();
            assert_eq!(page.high_water, 3);
            assert_eq!(page.entries[0].state, "accepted");
            assert_eq!(page.entries[1].receipt.as_ref(), Some(&receipt));
            assert_eq!(page.entries[2].state, "acknowledged");
            proposal(profile, SECOND, "PHOTO.jpg");
            assert!(attached(profile, &shared, SECOND)
                .accept("replacement")
                .is_err());
        });
    }
}

#[test]
fn migration_neither_accepts_a_proposal_nor_settles_an_abandoned_copy() {
    for accepted in [false, true] {
        single_ticket(|profile, ticket, _| {
            if accepted {
                Job::claim(profile, FIRST)
                    .unwrap()
                    .accept("original")
                    .unwrap();
            }
            let source = fs::read(ticket).unwrap();
            migrate(profile, "").unwrap();
            assert_eq!(fs::read(ticket).unwrap(), source);
            let shared = Shared::open(profile).unwrap();
            let snapshot = Job::snapshot_shared(profile, FIRST, "session", &shared).unwrap();
            assert_eq!(snapshot.high_water, i64::from(accepted));
            assert!(snapshot.receipt.is_none());
            let mut job = attached(profile, &shared, FIRST);
            if accepted {
                assert!(job.accept("replacement").is_err());
                assert_eq!(job.recover().unwrap().unwrap().status, "needsReview");
            } else {
                job.accept("new").unwrap();
                job.record_test_stage();
                job.finish("completed", "published", Some("target".into()))
                    .unwrap();
            }
            drop(job);
            drop(shared);
            migrate(profile, "").unwrap();
            let reopened = Shared::open(profile).unwrap();
            let page = reopened.page("session", request(0, 0, 64)).unwrap();
            assert_eq!(page.high_water, 2);
            assert_eq!(
                page.entries[1].state,
                if accepted { "needsReview" } else { "completed" }
            );
        });
    }
}

#[test]
fn migration_never_rebuilds_a_committed_missing_or_truncated_index() {
    for cut in ["migration-indexed", "migration-bound"] {
        for truncate in [false, true] {
            single_ticket(|profile, ticket, index| {
                Job::claim(profile, FIRST)
                    .unwrap()
                    .accept("original")
                    .unwrap();
                let original = fs::read(ticket).unwrap();
                assert_eq!(
                    migrate(profile, cut).unwrap_err(),
                    "injected migration failure"
                );
                let owner = profile.join("local-copy.owner");
                let marker = fs::read(&owner).unwrap();
                if truncate {
                    fs::write(index, []).unwrap();
                } else {
                    fs::remove_file(index).unwrap();
                }
                assert!(migrate(profile, "").is_err());
                assert_eq!(fs::read(&owner).unwrap(), marker);
                assert_eq!(fs::read(ticket).unwrap(), original);
                assert_eq!(index.exists(), truncate);
                if truncate {
                    assert_eq!(fs::metadata(index).unwrap().len(), 0);
                }
            });
        }
    }
}

#[test]
fn migration_refuses_live_leases_foreign_tickets_and_legacy_schemas_before_fencing() {
    single_ticket(|profile, ticket, index| {
        let owner = profile.join("local-copy.owner");
        let live = Job::claim(profile, FIRST).unwrap();
        assert!(migrate(profile, "").is_err());
        drop(live);
        proposal(profile, SECOND, "other.jpg");
        assert!(migrate(profile, "").is_err());
        fs::remove_file(Job::ticket_path(profile, SECOND).unwrap()).unwrap();
        fs::remove_file(ticket.with_extension("busy")).unwrap();
        for version in 1..=3 {
            Connection::open(ticket)
                .unwrap()
                .pragma_update(None, "user_version", version)
                .unwrap();
            let original = fs::read(ticket).unwrap();
            assert!(migrate(profile, "").is_err());
            assert_eq!(fs::read(ticket).unwrap(), original);
            assert!(!ticket.with_extension("busy").exists());
        }
        assert_eq!(fs::read(owner).unwrap(), FIRST.as_bytes());
        assert!(!index.exists());
    });
}

#[test]
fn migration_refuses_a_rolled_back_ticket_and_a_truncated_or_downgraded_owner() {
    single_ticket(|profile, ticket, index| {
        let owner = profile.join("local-copy.owner");
        let proposed = fs::read(ticket).unwrap();
        Job::claim(profile, FIRST)
            .unwrap()
            .accept("accepted")
            .unwrap();
        let accepted = fs::read(ticket).unwrap();
        assert_eq!(
            migrate(profile, "migration-fenced").unwrap_err(),
            "injected migration failure"
        );
        let fence = fs::read(&owner).unwrap();
        fs::write(ticket, proposed).unwrap();
        assert!(migrate(profile, "").is_err());
        assert!(!index.exists());
        assert_eq!(fs::read(&owner).unwrap(), fence);

        fs::write(ticket, &accepted).unwrap();
        fs::write(&owner, &fence[..fence.len() - 1]).unwrap();
        assert!(migrate(profile, "").is_err());
        assert!(!index.exists());
        fs::write(&owner, fence).unwrap();
        migrate(profile, "").unwrap();
        let committed = fs::read(index).unwrap();
        fs::write(&owner, FIRST).unwrap();
        assert!(migrate(profile, "").is_err());
        assert_eq!(fs::read(index).unwrap(), committed);
        assert_eq!(fs::read(ticket).unwrap(), accepted);
    });
}

#[test]
fn migration_rejects_hard_linked_metadata_and_a_disguised_foreign_schema() {
    single_ticket(|profile, ticket, index| {
        let owner = profile.join("local-copy.owner");
        let alias = profile.join("other");
        for path in [owner.as_path(), ticket] {
            fs::hard_link(path, &alias).unwrap();
            assert!(migrate(profile, "").is_err());
            assert_eq!(fs::read(&alias).unwrap(), fs::read(path).unwrap());
            fs::remove_file(&alias).unwrap();
        }
        Connection::open(ticket)
            .unwrap()
            .execute_batch("CREATE TABLE legacy(state)")
            .unwrap();
        let original = fs::read(ticket).unwrap();
        assert!(migrate(profile, "").is_err());
        assert_eq!(fs::read(ticket).unwrap(), original);
        assert_eq!(fs::read(owner).unwrap(), FIRST.as_bytes());
        assert!(!index.exists());
    });
}

const CRASH_PROFILE: &str = "SUMAFILE_TEST_HOT_COPY_JOURNAL";

#[test]
fn crash_during_attached_write_child() {
    let Some(profile) = std::env::var_os(CRASH_PROFILE) else {
        return;
    };
    let profile = Path::new(&profile);
    let shared = Shared::open(profile).unwrap();
    let mut job = attached(profile, &shared, FIRST);
    let receipt = job.attempt().unwrap();
    let replacing = job.replacing();
    let tx = job.db.transaction().unwrap();
    if replacing {
        tx.execute_batch(
            "INSERT INTO replacement_steps VALUES(0,'prepared','old','new','uncommitted')",
        )
        .unwrap();
    }
    Job::settle(
        &tx,
        receipt,
        "completed",
        "published",
        Some("uncommitted-target".into()),
        true,
    )
    .unwrap();
    // Force real dirty pages into both database files, then bypass Drop.
    // Merely exiting after the UPDATE can leave all changes in SQLite's cache.
    tx.cache_flush().unwrap();
    std::process::exit(86);
}

fn crash_attached_write(profile: &Path) {
    let child = std::process::Command::new(std::env::current_exe().unwrap())
        .args([
            "--exact",
            "local_copy::store::shared_tests::crash_during_attached_write_child",
        ])
        .env(CRASH_PROFILE, profile)
        .output()
        .unwrap();
    assert_eq!(child.status.code(), Some(86), "{child:?}");
}

#[test]
fn startup_recovers_both_hot_journals_before_reconciling_the_accepted_ticket() {
    fixture(|profile, shared| {
        attached(profile, &shared, FIRST)
            .accept("original")
            .unwrap();
        drop(shared);
        crash_attached_write(profile);
        let ticket = Job::ticket_path(profile, FIRST).unwrap();
        let journal = ticket.with_extension("queue-journal");
        let index_journal = ticket.with_file_name("copy-index.db-journal");
        let marker = ticket.with_extension("busy");
        let before = || {
            [
                fs::read(&ticket).unwrap(),
                fs::read(&journal).unwrap(),
                fs::read(&index_journal).unwrap(),
            ]
        };
        let interrupted = before();
        assert!(Job::snapshot(profile, FIRST, "session").is_err());

        let live = Job::existing_lease(&marker).unwrap();
        assert!(Shared::open(profile).is_err());
        assert_eq!(before(), interrupted);
        drop(live);
        fs::remove_file(&marker).unwrap();
        assert!(Shared::open(profile).is_err());
        assert!(!marker.exists());
        assert_eq!(before(), interrupted);
        fs::write(&marker, []).unwrap();

        let reopened = Shared::open(profile).unwrap();
        assert!(!journal.exists() && !index_journal.exists());
        assert_committed(profile, &reopened, 1);
        let recovered = attached(profile, &reopened, FIRST)
            .recover()
            .unwrap()
            .unwrap();
        assert_eq!(recovered.status, "needsReview");
        assert_eq!(recovered.source_revision, "original");
        drop(reopened);
        let shared = Shared::open(profile).unwrap();
        let page = shared.page("session", request(0, 0, 8)).unwrap();
        assert_eq!(page.high_water, 2);
        assert_eq!(page.entries[1].receipt.as_ref(), Some(&recovered));
    });
}

#[test]
fn startup_does_not_touch_legacy_or_foreign_tickets_with_apparent_journals() {
    fixture(|profile, shared| {
        drop(shared);
        let ticket = Job::ticket_path(profile, FIRST).unwrap();
        let journal = ticket.with_extension("queue-journal");
        let marker = ticket.with_extension("busy");
        fs::write(&marker, []).unwrap();
        for version in 1..=4 {
            let db = Connection::open(&ticket).unwrap();
            db.pragma_update(None, "user_version", version).unwrap();
            if version == 4 {
                db.execute_batch("CREATE TABLE foreign_job(id TEXT)")
                    .unwrap();
            }
            drop(db);
            let prior = fs::read(&ticket).unwrap();
            let evidence = vec![7; 1024];
            fs::write(&journal, &evidence).unwrap();
            assert!(Shared::open(profile).is_err());
            assert_eq!(fs::read(&ticket).unwrap(), prior);
            assert_eq!(fs::read(&journal).unwrap(), evidence);
            fs::remove_file(&journal).unwrap();
        }
    });
}
