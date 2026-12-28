//! The lease coordinates normal writers. If storage changes after attachment,
//! refuse to extend either database until the two records agree again.

use super::{
    ack, assert_committed, attached, checksum, fixture, params, Job, SetAdmission, FIRST, SECOND,
};
use crate::local_copy::catalog;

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
