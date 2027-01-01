use super::*;
use crate::local_copy::{CancelRequest, SetPause};

fn transition(id: &str, expected_version: i64) -> Option<SetAdmission> {
    Some(SetAdmission {
        epoch: "session".into(),
        command_id: id.into(),
        expected_version,
        frozen: expected_version % 2 == 0,
    })
}

#[test]
fn restart_checks_earlier_transitions_even_when_the_latest_freeze_matches() {
    for damage in [
        "UPDATE commands SET expected=2 WHERE expected=0",
        "UPDATE commands SET expected=1 WHERE expected=0",
        "UPDATE commands SET frozen=0 WHERE expected=0",
        "UPDATE commands SET id=upper(id) WHERE expected=0",
    ] {
        fixture(|profile, shared| {
            shared.control("session", transition(FIRST, 0)).unwrap();
            shared.control("session", transition(SECOND, 1)).unwrap();
            let db = shared.history_connection().unwrap();
            db.execute_batch(damage).unwrap();
            assert!(
                shared.control("session", transition(FIRST, 0)).is_err(),
                "{damage}"
            );
            drop(shared);
            assert!(Shared::open(profile).is_err(), "{damage}");
        });
    }
}

#[test]
fn omitted_empty_ledger_cannot_certify_a_drain_or_reopen_admission() {
    fixture(|profile, shared| {
        shared.control("session", transition(FIRST, 0)).unwrap();
        let db = shared.history_connection().unwrap();
        db.execute_batch(
            "DROP VIEW used_commands;
             CREATE VIEW used_commands AS SELECT id FROM commands UNION ALL
                SELECT id FROM skips UNION ALL SELECT id FROM pauses;",
        )
        .unwrap();
        assert!(shared.control("session", None).is_err());
        assert!(shared.control("session", transition(SECOND, 1)).is_err());
        #[cfg(feature = "engine")]
        assert!(shared.seal_exit().is_err());
        drop(shared);
        assert!(Shared::open(profile).is_err());
        assert_eq!(
            db.query_one("SELECT version FROM profile", [], |r| r.get::<_, i64>(0))
                .unwrap(),
            1
        );
    });
}

#[test]
fn legacy_upgrade_preserves_a_valid_freeze_and_leaves_bad_evidence_untouched() {
    for damaged in [false, true] {
        fixture(|profile, shared| {
            let frozen = shared.control("session", transition(FIRST, 0)).unwrap();
            let db = shared.history_connection().unwrap();
            drop(shared);
            db.execute_batch(
                "DROP VIEW used_commands;
                 DROP TABLE pauses;
                 CREATE VIEW used_commands AS SELECT id FROM commands UNION ALL
                    SELECT id FROM cancellations UNION ALL SELECT id FROM skips;",
            )
            .unwrap();
            if damaged {
                db.execute_batch("UPDATE commands SET id='bad'").unwrap();
                assert!(Shared::open(profile).is_err());
                assert!(db.prepare("SELECT * FROM pauses").is_err());
            } else {
                let shared = Shared::open(profile).unwrap();
                assert_eq!(
                    shared.control("session", transition(FIRST, 0)).unwrap(),
                    frozen
                );
                assert!(db.prepare("SELECT * FROM pauses").is_ok());
            }
        });
    }
}

#[test]
fn interrupted_copy_replays_only_controls_bound_to_accepted_work() {
    for damage in [
        "UPDATE cancellations SET operation='missing'",
        "UPDATE cancellations SET expected=2",
        "UPDATE pauses SET operation='missing'",
        "UPDATE pauses SET id=(SELECT id FROM cancellations)",
    ] {
        fixture(|profile, shared| {
            let mut job = attached(profile, &shared, FIRST);
            job.accept("source-revision").unwrap();
            let pause: SetPause = serde_json::from_value(serde_json::json!({
                "epoch":"session", "operationId": FIRST, "commandId": FIRST,
                "expectedVersion":0, "paused":true
            }))
            .unwrap();
            let cancel = CancelRequest {
                epoch: "session".into(),
                operation_id: FIRST.into(),
                command_id: SECOND.into(),
                expected_version: 1,
            };
            assert_eq!(shared.pause(&pause, Some(0)).unwrap(), 1);
            shared.cancel(&cancel, true).unwrap();
            drop(job);
            drop(shared);
            let reopened = Shared::open(profile).unwrap();
            assert_eq!(reopened.pause(&pause, None).unwrap(), 1);
            reopened.cancel(&cancel, false).unwrap();
            assert_committed(profile, &reopened, 1);
            let db = reopened.history_connection().unwrap();
            db.execute_batch(damage).unwrap();
            drop(reopened);
            assert!(Shared::open(profile).is_err(), "{damage}");
        });
    }
}

#[test]
fn a_completed_copy_cannot_become_a_replayable_skip() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source-revision").unwrap();
        job.record_test_stage();
        job.finish("completed", "published", Some("owned".into()))
            .unwrap();
        drop(job);
        let db = shared.history_connection().unwrap();
        db.execute(
            "INSERT INTO skips VALUES (?1,?2,?3)",
            params![SECOND, FIRST, "a".repeat(64)],
        )
        .unwrap();
        drop(shared);
        assert!(Shared::open(profile).is_err());
    });
}

#[test]
fn a_staged_conflict_is_a_worker_outcome_even_if_the_reason_matches_a_skip() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source-revision").unwrap();
        job.record_test_stage();
        let receipt = job.finish("failed", "destinationExists", None).unwrap();
        job.acknowledge(&ack(&receipt)).unwrap();
        drop(job);
        drop(shared);

        let shared = Shared::open(profile).unwrap();
        let mut job = attached(profile, &shared, FIRST);
        let db = shared.history_connection().unwrap();
        let version = "a".repeat(64);
        db.execute(
            "INSERT INTO skips VALUES (?1,?2,?3)",
            params![SECOND, FIRST, version],
        )
        .unwrap();
        assert!(job.replay_skip(SECOND, &version).is_err());
        drop(job);
        drop(shared);
        assert!(Shared::open(profile).is_err());
    });
}
