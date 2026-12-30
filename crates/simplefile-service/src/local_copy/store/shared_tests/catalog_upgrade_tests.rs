//! Both upgrade orders must preserve every command ID, including catalogs
//! written by older engines that placed the review table before history.
use super::*;
use crate::local_copy::{catalog, history, retention, review};

const REVIEW: &str = "cccccccccccccccccccccccccccccccc";
const HISTORY: &str = "dddddddddddddddddddddddddddddddd";

#[test]
fn history_after_review_keeps_both_replay_ledgers_in_either_order() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source").unwrap();
        let interrupted = job.finish("needsReview", "interrupted", None).unwrap();
        job.acknowledge(&ack(&interrupted)).unwrap();
        drop(job);
        review::record(&shared, &interrupted, REVIEW, 0).unwrap();

        proposal(profile, SECOND, "other.jpg");
        let mut job = attached(profile, &shared, SECOND);
        job.accept("1.a.3.4.5.6").unwrap();
        job.record_test_stage();
        let receipt = job
            .finish("completed", "published", Some("1.b.3.4.5.6".into()))
            .unwrap();
        job.acknowledge(&ack(&receipt)).unwrap();
        drop(job);
        let db = shared.history_connection().unwrap();
        assert_eq!(retention::version(&db, "main").unwrap(), 5);
        history::enable(&db).unwrap();
        let checksum = history::pending_stamp(&receipt, HISTORY, 1, None);
        db.execute(
            "INSERT INTO history_actions VALUES(?1,?2,1,?3,NULL,?4)",
            params![HISTORY, SECOND, receipt.intent_digest, checksum],
        )
        .unwrap();
        db.execute(
            "INSERT INTO history_heads VALUES(?1,1,?2,1)",
            params![SECOND, checksum],
        )
        .unwrap();
        assert_eq!(retention::version(&db, "main").unwrap(), 6);
        drop(shared);
        for legacy in [false, true] {
            if legacy {
                db.execute_batch(
                    "DROP VIEW used_commands;
                     CREATE VIEW used_commands AS SELECT id FROM commands UNION ALL
                        SELECT id FROM cancellations UNION ALL SELECT id FROM skips UNION ALL
                        SELECT id FROM pauses UNION ALL SELECT id FROM reviews UNION ALL
                        SELECT id FROM history_actions;",
                )
                .unwrap();
            }
            let reopened = Shared::open(profile).unwrap();
            for command in [REVIEW, HISTORY] {
                let freeze = SetAdmission {
                    epoch: "session".into(),
                    command_id: command.into(),
                    expected_version: 0,
                    frozen: true,
                };
                assert!(reopened.control("session", Some(freeze)).is_err());
            }
            assert!(!reopened.control("session", None).unwrap().frozen);
        }
        db.execute_batch("PRAGMA user_version=1").unwrap();
        let error = catalog::validate_index(&db, "main").unwrap_err();
        assert!(error.contains("history"), "{error}");
        assert!(Shared::open(profile).is_err());
        assert_eq!(retention::version(&db, "main").unwrap(), 1);
    });
}

#[test]
fn history_upgrade_cannot_overwrite_a_damaged_command_view() {
    fixture(|_, shared| {
        let db = shared.history_connection().unwrap();
        db.execute_batch(
            "DROP VIEW used_commands;
             CREATE VIEW used_commands AS SELECT id FROM commands UNION ALL
                SELECT id FROM cancellations UNION ALL SELECT id FROM pauses;",
        )
        .unwrap();
        assert!(history::enable(&db).is_err());
        assert_eq!(retention::version(&db, "main").unwrap(), 1);
        assert!(db.prepare("SELECT * FROM history_actions").is_err());
        assert!(catalog::validate_index(&db, "main").is_err());
    });
}
