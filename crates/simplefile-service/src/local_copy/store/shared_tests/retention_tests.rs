//! Retention uses real attached v4 tickets. Faults in the first transaction
//! must never leave a partial schema fence or affect original queue bytes.
use super::*;
use crate::local_copy::retention;
use rusqlite::params;

// Deliberately separate from the fast suite. Exercise the actual limit on
// disk, including a frozen engine restart and an old pinned cursor.
#[test]
#[ignore = "writes and reopens 4097 SQLite tickets on a disposable NTFS volume"]
fn full_catalog_reopens_on_thaw_without_forgetting_any_guid() {
    fixture(|profile, shared| {
        let projected = projection(profile);
        settle(profile, &shared, &projected, FIRST);
        let mut pinned = shared.page("session", request(0, 0, 3)).unwrap();
        // Active controls describe the live head only. An explicit replay of
        // this watermark must retain the exact page without that live list.
        assert_eq!(pinned.active_operations.take(), Some(vec![]));
        for n in 1..4096 {
            let id = format!("{n:032x}");
            proposal(profile, &id, &format!("item-{n}"));
            settle(profile, &shared, &projected, &id);
        }
        drop(projected);
        let state = shared.control("session", None).unwrap();
        assert_eq!(state.capacity_block.as_deref(), Some("catalogFull"));
        proposal(profile, SECOND, "later");
        assert!(attached(profile, &shared, SECOND).accept("source").is_err());
        let freeze = shared
            .control(
                "session",
                Some(SetAdmission {
                    epoch: "session".into(),
                    command_id: "e".repeat(32),
                    expected_version: 0,
                    frozen: true,
                }),
            )
            .unwrap();
        assert!(freeze.drained);
        drop(shared);

        let shared = Shared::open(profile).unwrap();
        let frozen = shared.control("new", None).unwrap();
        assert!(frozen.frozen && frozen.drained && frozen.capacity_block.is_some());
        let open = shared
            .control(
                "new",
                Some(SetAdmission {
                    epoch: "new".into(),
                    command_id: "d".repeat(32),
                    expected_version: 1,
                    frozen: false,
                }),
            )
            .unwrap();
        assert!(!open.frozen && open.capacity_block.is_none());
        let db = shared.history_connection().unwrap();
        assert_eq!(retention::counts(&db, "main").unwrap(), (4096, 256));
        drop(db);
        let projected = Connection::open(profile.join("copy-history.db")).unwrap();
        settle(profile, &shared, &projected, SECOND);
        drop(projected);
        drop(shared);
        let owner = Shared::open(profile).unwrap();
        assert_eq!(owner.page("session", request(0, 3, 3)).unwrap(), pinned);
        let retry = attached(profile, &owner, FIRST).recover().unwrap().unwrap();
        assert_eq!(Some(&retry), pinned.entries[1].receipt.as_ref());
        assert!(attached(profile, &owner, FIRST)
            .matches("different", "destination")
            .is_err());
        let mut after = 0;
        loop {
            let page = owner.page("session", request(after, 4097 * 3, 64)).unwrap();
            after = page.next_sequence;
            if !page.has_more {
                break;
            }
        }
        assert_eq!(after, 4097 * 3);
    });
}

pub(super) fn projection(profile: &Path) -> Connection {
    let db = Connection::open(profile.join("copy-history.db")).unwrap();
    db.execute_batch(
        "CREATE TABLE copy_history(
        receipt_id TEXT PRIMARY KEY,operation_id TEXT,attempt_id TEXT,intent_digest TEXT,
        status TEXT,source TEXT,destination TEXT,revision TEXT,source_revision TEXT,
        sequence INTEGER,reason TEXT,undo_eligible INTEGER);",
    )
    .unwrap();
    db
}

fn settle(profile: &Path, shared: &Shared, db: &Connection, id: &str) {
    let mut job = attached(profile, shared, id);
    job.accept("source").unwrap();
    job.record_test_stage();
    let r = job
        .finish("completed", "published", Some("1.2.3.4.5.6".into()))
        .unwrap();
    project(db, &r);
    job.acknowledge(&ack(&r)).unwrap();
}

pub(super) fn project(db: &Connection, r: &LocalCopyReceipt) {
    db.execute(
        "INSERT INTO copy_history VALUES(?1,?2,?3,?4,?5,?6,?7,?8,?9,2,?10,?11)",
        params![
            r.receipt_id,
            r.operation_id,
            r.attempt_id,
            r.intent_digest,
            r.status,
            r.source,
            r.destination,
            r.revision,
            r.source_revision,
            r.reason,
            r.undo_eligible
        ],
    )
    .unwrap();
}

#[test]
fn interrupted_compaction_never_changes_an_existing_page_or_ticket() {
    for cut in [
        "retention-fence",
        "retention-rewritten",
        "retention-counted",
        "retention-committed",
    ] {
        fixture(|profile, shared| {
            let projection = projection(profile);
            settle(profile, &shared, &projection, FIRST);
            let ticket = Job::ticket_path(profile, FIRST).unwrap();
            let original = fs::read(&ticket).unwrap();
            let before = shared.page("session", request(0, 0, 64)).unwrap();
            let mut index = shared.history_connection().unwrap();
            let result = retention::compact(&mut index, &projection, 0, |point| {
                if point == cut {
                    Err("stop".into())
                } else {
                    Ok(())
                }
            });
            assert_eq!(result.unwrap_err(), "stop");
            let committed = cut == "retention-committed";
            assert_eq!(
                retention::version(&index, "main").unwrap(),
                if committed { 3 } else { 1 }
            );
            drop(index);
            drop(shared);
            let owner = Shared::open(profile).unwrap();
            assert_eq!(owner.page("session", request(0, 0, 64)).unwrap(), before);
            let mut index = owner.history_connection().unwrap();
            assert_eq!(
                retention::compact(&mut index, &projection, 0, |_| Ok(())).unwrap(),
                i64::from(!committed)
            );
            assert_eq!(retention::counts(&index, "main").unwrap(), (1, 0));
            assert_eq!(owner.page("session", request(0, 0, 64)).unwrap(), before);
            assert_eq!(fs::read(&ticket).unwrap(), original);
            let mut job = attached(profile, &owner, FIRST);
            assert!(job.accept("new source").is_err());
        });
    }
}

#[test]
fn compaction_fences_downgrade_tampering_and_missing_evidence() {
    for change in [
        "PRAGMA user_version=1",
        "UPDATE profile SET compacted=0",
        "UPDATE changes SET body=json_set(body,'$.retained.source','other') WHERE phase=2",
        "UPDATE changes SET digest=lower(hex(randomblob(32))) WHERE phase=2",
        "DELETE FROM changes WHERE phase=3",
    ] {
        fixture(|profile, shared| {
            let projection = projection(profile);
            settle(profile, &shared, &projection, FIRST);
            let mut index = shared.history_connection().unwrap();
            retention::compact(&mut index, &projection, 0, |_| Ok(())).unwrap();
            index.execute_batch(change).unwrap();
            drop(index);
            drop(shared);
            let path = profile.join("transfer-queue").join("copy-index.db");
            let before = fs::read(&path).unwrap();
            assert!(Shared::open(profile).is_err());
            assert_eq!(fs::read(&path).unwrap(), before);
        });
    }
}

#[test]
fn compaction_skips_only_the_ambiguous_identity_until_the_projection_is_repaired() {
    fixture(|profile, shared| {
        let projected = projection(profile);
        settle(profile, &shared, &projected, FIRST);
        proposal(profile, SECOND, "second.bin");
        settle(profile, &shared, &projected, SECOND);
        // Older projections may not have a unique operation index.
        projected
            .execute(
                "INSERT INTO copy_history(receipt_id,operation_id) VALUES('other',?1)",
                [FIRST],
            )
            .unwrap();
        let mut index = shared.history_connection().unwrap();
        let mut compact = || retention::compact(&mut index, &projected, 0, |_| Ok(())).unwrap();
        assert_eq!(compact(), 1);
        assert_eq!(compact(), 0);
        projected
            .execute("DELETE FROM copy_history WHERE receipt_id='other'", [])
            .unwrap();
        assert_eq!(compact(), 1);
        assert_eq!(retention::counts(&index, "main").unwrap(), (2, 0));
    });
}

#[test]
fn compaction_protects_recent_receipts_and_refuses_bad_projection_or_sidecars() {
    fixture(|profile, shared| {
        let projection = projection(profile);
        settle(profile, &shared, &projection, FIRST);
        proposal(profile, SECOND, "second.bin");
        settle(profile, &shared, &projection, SECOND);
        let mut index = shared.history_connection().unwrap();
        projection
            .execute(
                "UPDATE copy_history SET source='other' WHERE operation_id=?1",
                [FIRST],
            )
            .unwrap();
        assert_eq!(
            retention::compact(&mut index, &projection, 1, |_| Ok(())).unwrap(),
            0
        );
        drop(projection);
        for suffix in ["-wal", "-shm", "-journal"] {
            let sidecar = profile.join(format!("copy-history.db{suffix}"));
            fs::write(&sidecar, "preserve").unwrap();
            retention::on_open(&mut index, profile, retention::START_AT).unwrap();
            assert_eq!(fs::read(&sidecar).unwrap(), b"preserve");
            fs::remove_file(sidecar).unwrap();
        }
        let projection = Connection::open(profile.join("copy-history.db")).unwrap();
        projection
            .execute(
                "UPDATE copy_history SET source=?1 WHERE operation_id=?2",
                params![
                    profile
                        .parent()
                        .unwrap()
                        .join("input")
                        .join("photo.jpg")
                        .to_str(),
                    FIRST
                ],
            )
            .unwrap();
        assert_eq!(
            retention::compact(&mut index, &projection, 1, |_| Ok(())).unwrap(),
            1
        );
        assert_eq!(
            index
                .query_one(
                    "SELECT operation FROM changes WHERE json_type(body,'$.retained') IS NOT NULL",
                    [],
                    |r| r.get::<_, String>(0)
                )
                .unwrap(),
            FIRST
        );
        assert_eq!(retention::counts(&index, "main").unwrap(), (2, 1));
    });
}
