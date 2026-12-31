//! The lease coordinates normal writers. If storage changes after attachment,
//! refuse to extend either database until the two records agree again.

use super::{
    ack, assert_committed, attached, catalog_reader, checksum, fixture, params, Job, SetAdmission,
    FIRST, SECOND,
};
use crate::local_copy::catalog;
use crate::local_copy::store::WriteIntent;

#[test]
fn compact_and_legacy_tickets_reopen_and_acknowledge_the_same_receipt() {
    for legacy in [false, true] {
        fixture(|profile, shared| {
            let mut job = attached(profile, &shared, FIRST);
            job.accept("source-revision").unwrap();
            job.record_test_stage();
            let receipt = job
                .finish("completed", "published", Some("owned".into()))
                .unwrap();
            for table in ["copy_attempt", "copy_stage"] {
                let ddl: String = job
                    .db
                    .query_one(
                        "SELECT sql FROM sqlite_schema WHERE type='table' AND name=?1",
                        [table],
                        |row| row.get(0),
                    )
                    .unwrap();
                let original = ddl.strip_suffix(" WITHOUT ROWID").unwrap();
                if legacy {
                    job.db
                        .execute_batch(&format!(
                            "ALTER TABLE {table} RENAME TO compact;
                         {original};
                         INSERT INTO {table} SELECT * FROM compact;
                         DROP TABLE compact;"
                        ))
                        .unwrap();
                }
            }
            drop(job);
            let mut reopened = attached(profile, &shared, FIRST);
            reopened.acknowledge(&ack(&receipt)).unwrap();
            assert_committed(profile, &shared, 3);
        });
    }
}

#[test]
fn ticket_queries_release_the_read_lock_and_observe_external_schema_changes() {
    fixture(|profile, shared| {
        let mut job = Job::claim(profile, FIRST).unwrap();
        let other = rusqlite::Connection::open(Job::ticket_path(profile, FIRST).unwrap()).unwrap();
        other.busy_timeout(std::time::Duration::ZERO).unwrap();
        // The claim must have released its initial read transaction already.
        other.execute_batch("BEGIN EXCLUSIVE; COMMIT;").unwrap();
        job.attach(&shared).unwrap();
        job.accept("source-revision").unwrap();
        job.record_test_stage();
        job.require_publication().unwrap();

        // A layout 4 ticket cannot gain a skip guard during a pause.
        other.execute_batch("CREATE TABLE skip_choice(id)").unwrap();
        assert!(job.require_publication().is_err());
        other.execute_batch("DROP TABLE skip_choice").unwrap();
        job.require_publication().unwrap();
        job.finish("completed", "published", Some("owned".into()))
            .unwrap();
        assert_committed(profile, &shared, 2);
    });
}

#[test]
fn a_change_to_the_catalog_schema_blocks_admission_and_control() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.db
            .execute_batch(
                "CREATE TRIGGER catalog.drift AFTER UPDATE ON profile
                 BEGIN DELETE FROM pending; END",
            )
            .unwrap();
        let freeze = || {
            Some(SetAdmission {
                epoch: "session".into(),
                command_id: SECOND.into(),
                expected_version: 0,
                frozen: true,
            })
        };
        assert!(job.accept("source-revision").is_err());
        assert!(shared.control("session", freeze()).is_err());
        job.db.execute_batch("DROP TRIGGER catalog.drift").unwrap();
        assert_committed(profile, &shared, 0);
        job.accept("source-revision").unwrap();
        assert_committed(profile, &shared, 1);
        assert!(shared.control("session", freeze()).unwrap().frozen);
    });
}

#[test]
fn catalog_reader_allows_stage_but_cannot_split_the_receipt_commit() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source-revision").unwrap();
        let reader = catalog_reader(&shared, &job);
        job.record_test_stage();
        job.require_publication().unwrap();
        assert!(job
            .finish("completed", "published", Some("owned".into()))
            .is_err());
        assert_committed(profile, &shared, 1);
        drop(reader);
        job.finish("completed", "published", Some("owned".into()))
            .unwrap();
        assert_committed(profile, &shared, 2);
    });
}

#[test]
fn a_late_ticket_trigger_cannot_erase_staging_or_authorize_publication() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source-revision").unwrap();
        let drift = "CREATE TRIGGER drift AFTER UPDATE ON copy_attempt
                     BEGIN DELETE FROM copy_stage; END";
        job.db.execute_batch(drift).unwrap();
        assert!(job
            .record_stage(std::path::Path::new("stage"), "v.f")
            .is_err());
        job.db.execute_batch("DROP TRIGGER drift").unwrap();
        job.record_test_stage();
        job.db.execute_batch(drift).unwrap();
        assert!(job.require_write(WriteIntent::Transfer).is_err());
        assert!(job
            .finish("completed", "published", Some("owned".into()))
            .is_err());
        job.db.execute_batch("DROP TRIGGER drift").unwrap();
        assert_committed(profile, &shared, 1);
        job.require_write(WriteIntent::Transfer).unwrap();
        job.finish("completed", "published", Some("owned".into()))
            .unwrap();
        assert_committed(profile, &shared, 2);
    });
}

fn reserve(job: &Job, destination: &str) {
    job.db
        .execute(
            "INSERT OR REPLACE INTO catalog.pending VALUES(?1,?2,?3)",
            params![FIRST, destination, checksum(&[FIRST, destination])],
        )
        .unwrap();
}

#[test]
fn a_redirected_reservation_cannot_be_consumed_by_settlement() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source-revision").unwrap();
        let destination = job.proposal.destination.clone();
        reserve(&job, &format!("{destination}.other"));
        assert!(Job::snapshot_shared(profile, FIRST, "session", &shared).is_err());
        assert!(job
            .finish("completed", "published", Some("owned".into()))
            .is_err());
        reserve(&job, &destination);
        assert_committed(profile, &shared, 1);
    });
}

#[test]
fn interrupted_work_keeps_its_reservation_through_review_and_ack() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source-revision").unwrap();
        job.db.execute("DELETE FROM catalog.pending", []).unwrap();
        assert!(job.recover().is_err());
        reserve(&job, &job.proposal.destination);
        let receipt = job.recover().unwrap().unwrap();
        assert_eq!(receipt.status, "needsReview");
        job.db.execute("DELETE FROM catalog.pending", []).unwrap();
        assert!(job.acknowledge(&ack(&receipt)).is_err());
        reserve(&job, &job.proposal.destination);
        job.acknowledge(&ack(&receipt)).unwrap();
    });
}

#[test]
fn settled_work_cannot_be_acknowledged_with_a_leftover_reservation() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source-revision").unwrap();
        job.record_test_stage();
        let receipt = job
            .finish("completed", "published", Some("owned".into()))
            .unwrap();
        reserve(&job, &job.proposal.destination);
        assert!(job.acknowledge(&ack(&receipt)).is_err());
        job.db.execute("DELETE FROM catalog.pending", []).unwrap();
        assert_committed(profile, &shared, 2);
    });
}

#[test]
fn a_missing_or_unknown_terminal_state_cannot_release_a_destination() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source-revision").unwrap();
        job.recover().unwrap().unwrap();
        job.db.execute("DELETE FROM catalog.pending", []).unwrap();
        for body in ["{}", r#"{"state":"unknown"}"#] {
            job.db
                .execute("UPDATE catalog.changes SET body=?1 WHERE phase=2", [body])
                .unwrap();
            assert!(catalog::check_pending(&job.db, "catalog", None).is_err());
        }
    });
}

#[test]
fn balanced_counts_cannot_hide_a_misplaced_reservation_or_orphan_receipt() {
    fixture(|profile, shared| {
        let mut done = attached(profile, &shared, FIRST);
        done.accept("first").unwrap();
        let receipt = done.finish("failed", "cancelledBeforeStart", None).unwrap();
        done.acknowledge(&ack(&receipt)).unwrap();
        super::proposal(profile, SECOND, "unsettled");
        let mut pending = attached(profile, &shared, SECOND);
        pending.accept("second").unwrap();
        let count = || catalog::check_pending(&done.db, "catalog", None);
        assert_eq!(count().unwrap(), 1);
        pending.recover().unwrap().unwrap();
        assert_eq!(count().unwrap(), 1);

        // Swap the review for a checksum-valid reservation on the settled
        // name. The numbers still add up, but the sets are no longer disjoint.
        done.db
            .execute_batch("SAVEPOINT swap; DELETE FROM catalog.pending")
            .unwrap();
        reserve(&done, &done.proposal.destination);
        assert!(count().is_err());
        done.db
            .execute_batch("ROLLBACK TO swap; RELEASE swap")
            .unwrap();
        assert_eq!(count().unwrap(), 1);

        // Reassign just the acceptance. The orphan terminal cannot count
        // towards covering this new operation, even with an unchanged total.
        let change = "UPDATE catalog.changes SET operation=?1 WHERE phase=1 AND operation=?2";
        done.db
            .execute(change, params!["e".repeat(32), FIRST])
            .unwrap();
        assert!(count().is_err());
    });
}

#[test]
fn an_unpaired_acknowledgement_blocks_admission() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source").unwrap();
        let receipt = job.finish("failed", "cancelledBeforeStart", None).unwrap();
        job.acknowledge(&ack(&receipt)).unwrap();
        super::proposal(profile, SECOND, "no-result");
        let mut second = attached(profile, &shared, SECOND);
        second.accept("second").unwrap();
        assert_eq!(catalog::check_pending(&job.db, "catalog", None).unwrap(), 1);

        // Test an orphan and an accepted job that lacks a terminal slot.
        // Neither may acquire another operation's acknowledgement.
        for owner in ["eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", SECOND] {
            job.db
                .execute(
                    "UPDATE catalog.changes SET operation=?1 WHERE phase=3",
                    [owner],
                )
                .unwrap();
            assert!(catalog::check_pending(&job.db, "catalog", None).is_err());
        }
    });
}

#[test]
fn a_frozen_queue_with_a_lost_reservation_cannot_certify_drain_or_thaw() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source-revision").unwrap();
        let command = |id: &str, expected_version, frozen| {
            Some(SetAdmission {
                epoch: "session".into(),
                command_id: id.into(),
                expected_version,
                frozen,
            })
        };
        let frozen = shared.control("session", command(SECOND, 0, true)).unwrap();
        assert!(frozen.frozen && !frozen.drained);
        job.db.execute("DELETE FROM catalog.pending", []).unwrap();
        let drain = shared.control("session", None);
        let thaw = shared.control("session", command(FIRST, 1, false));
        reserve(&job, &job.proposal.destination);
        assert!(drain.is_err(), "Invalid drain report: {drain:?}");
        assert!(thaw.is_err(), "Unexpected thaw: {thaw:?}");
        assert_eq!(shared.control("session", None).unwrap(), frozen);
        job.finish("failed", "cancelledBeforeStart", None).unwrap();
        assert!(shared.control("session", None).unwrap().drained);
        let resumed = shared.control("session", command(FIRST, 1, false)).unwrap();
        assert!(!resumed.frozen);
    });
}

#[test]
fn a_changed_proposal_cannot_receive_the_original_outcome() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source-revision").unwrap();
        let destination = job.proposal.destination.clone();
        let redirect = |job: &Job, path: &str| {
            let digest = checksum(&[FIRST, &job.proposal.source, path]);
            job.db
                .execute(
                    "UPDATE proposal SET destination=?1, checksum=?2",
                    params![path, digest],
                )
                .unwrap();
        };
        redirect(&job, &format!("{destination}.other"));
        assert!(job
            .finish("completed", "published", Some("owned".into()))
            .is_err());
        redirect(&job, &destination);
        assert_committed(profile, &shared, 1);
    });
}

#[test]
fn a_changed_acceptance_cannot_be_extended_with_a_receipt() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source-revision").unwrap();
        job.db
            .execute(
                "UPDATE catalog.changes SET body=body||' ' WHERE phase=1",
                [],
            )
            .unwrap();
        assert!(job.finish("needsReview", "interrupted", None).is_err());
        job.db
            .execute(
                "UPDATE catalog.changes SET body=rtrim(body) WHERE phase=1",
                [],
            )
            .unwrap();
        assert_committed(profile, &shared, 1);
    });
}

#[test]
fn even_a_valid_ticket_checksum_cannot_acknowledge_a_different_outcome() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source-revision").unwrap();
        job.record_test_stage();
        let receipt = job
            .finish("completed", "published", Some("original".into()))
            .unwrap();
        let update = |job: &Job, revision: &str| {
            let digest = checksum(&[&receipt.intent_digest, "completed", "published", revision]);
            job.db
                .execute(
                    "UPDATE copy_attempt SET revision=?1, checksum=?2",
                    params![revision, digest],
                )
                .unwrap();
        };
        update(&job, "other");
        assert!(job.recover().is_err());
        assert!(job.acknowledge(&ack(&receipt)).is_err());
        update(&job, "original");
        assert_committed(profile, &shared, 2);
        job.acknowledge(&ack(&receipt)).unwrap();
        job.acknowledge(&ack(&receipt)).unwrap();
        assert_committed(profile, &shared, 3);
    });
}
