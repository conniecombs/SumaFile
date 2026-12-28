//! Review evidence is checked again at admission, including when the
//! catalog is attached to an independent queue ticket.
use super::*;
use crate::local_copy::{catalog, history, retention, review};

const DECISION: &str = "cc117788cc117788cc117788cc117788";

#[test]
fn a_damaged_decision_or_ack_cannot_release_a_live_claim() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("1.a.3.4.5.6").unwrap();
        let receipt = job.finish("needsReview", "interrupted", None).unwrap();
        assert!(review::record(&shared, &receipt, DECISION, 0).is_err());
        job.acknowledge(&ack(&receipt)).unwrap();
        drop(job);
        let db = shared.history_connection().unwrap();
        assert!(catalog::check_pending(&db, "main", Some(&receipt.destination)).is_err());
        review::record(&shared, &receipt, DECISION, 0).unwrap();
        assert_eq!(retention::version(&db, "main").unwrap(), 5);
        assert_eq!(
            catalog::check_pending(&db, "main", Some(&receipt.destination)).unwrap(),
            0
        );
        proposal(profile, SECOND, "photo.jpg");
        let mut retry = attached(profile, &shared, SECOND);
        for damage in [
            "UPDATE reviews SET checksum='other'",
            "UPDATE reviews SET version=1",
            "UPDATE changes SET checksum='damaged' WHERE phase=3",
            "UPDATE changes SET digest='other' WHERE phase=2",
            "DELETE FROM reviews",
            "DROP TABLE reviews",
        ] {
            db.execute_batch("BEGIN IMMEDIATE").unwrap();
            db.execute_batch(damage).unwrap();
            assert!(
                catalog::check_pending(&db, "main", None).is_err(),
                "{damage}"
            );
            db.execute_batch("ROLLBACK").unwrap();
        }
        let original: String = db
            .query_one("SELECT checksum FROM reviews", [], |r| r.get(0))
            .unwrap();
        db.execute("UPDATE reviews SET checksum='damaged'", [])
            .unwrap();
        assert!(retry.accept("source").is_err());
        db.execute("UPDATE reviews SET checksum=?1", [original])
            .unwrap();
        retry.accept("source").unwrap();
    });
}

#[test]
fn preserving_interrupted_history_checks_heads_and_never_restores_undo() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("1.a.3.4.5.6").unwrap();
        job.record_test_stage();
        let receipt = job
            .finish("completed", "published", Some("1.b.3.4.5.6".into()))
            .unwrap();
        job.acknowledge(&ack(&receipt)).unwrap();
        drop(job);
        let db = shared.history_connection().unwrap();
        history::enable(&db).unwrap();
        let action = "88990011889900118899001188990011";
        let checksum = history::pending_stamp(&receipt, action, 1, None);
        db.execute(
            "INSERT INTO history_actions VALUES(?1,?2,1,?3,NULL,?4)",
            params![action, FIRST, receipt.intent_digest, checksum],
        )
        .unwrap();
        db.execute(
            "INSERT INTO history_heads VALUES(?1,1,?2,1)",
            params![FIRST, checksum],
        )
        .unwrap();
        assert!(history::unsettled(&db).unwrap());
        let verify_write = |pending: &str| {
            let claimed = attached(profile, &shared, FIRST);
            claimed.require_write(super::super::WriteIntent::History {
                receipt: &receipt,
                version: 1,
                pending,
            })
        };
        verify_write(&checksum).unwrap();
        let other = history::pending_stamp(&receipt, DECISION, 1, None);
        assert!(verify_write(&other).is_err());
        for version in [0, 2] {
            assert!(review::record(&shared, &receipt, DECISION, version).is_err());
        }
        assert!(review::record(&shared, &receipt, action, 1).is_err());
        review::record(&shared, &receipt, DECISION, 1).unwrap();
        assert_eq!(retention::version(&db, "main").unwrap(), 6);
        assert!(!history::unsettled(&db).unwrap());
        assert!(verify_write(&checksum).is_err());
        history::confirmed_interruption(&db, "main", &receipt, 1).unwrap();
        drop(db);
        drop(shared);
        let shared = Shared::open(profile).unwrap();
        proposal(profile, SECOND, "other.jpg");
        let mut next = attached(profile, &shared, SECOND);
        let db = shared.history_connection().unwrap();
        db.execute("UPDATE history_heads SET pending=0", [])
            .unwrap();
        assert!(next.accept("source").is_err());
        db.execute("UPDATE history_heads SET pending=1", [])
            .unwrap();
        next.accept("source").unwrap();
        history::confirmed_interruption(&db, "main", &receipt, 1).unwrap();
    });
}
