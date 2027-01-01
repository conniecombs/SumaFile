use super::*;
use crate::local_copy::{catalog, store::Proposal};

const SOURCE: &str = "reviewed-source";
const TARGET: &str = "reviewed-target";

// Write the client format independently, including the original receipt
// digest. No target file is needed for any of the store-level guards.
fn guard(profile: &Path, layout: i64) -> (String, String) {
    let mut db = Connection::open(Job::ticket_path(profile, FIRST).unwrap()).unwrap();
    let tx = db.transaction().unwrap();
    let mut digest = Proposal::read(&tx, FIRST).unwrap().checksum;
    if layout == 5 {
        let root = profile.parent().unwrap();
        let source = root.join(r"input\folder\photo.jpg");
        let target = root.join(r"output\folder\photo.jpg");
        let source = source.to_str().unwrap();
        let target = target.to_str().unwrap();
        digest = checksum(&[FIRST, source, target, "from", "to", SOURCE]);
        tx.execute_batch(
            "ALTER TABLE proposal ADD COLUMN source_parent TEXT;
             ALTER TABLE proposal ADD COLUMN destination_parent TEXT;
             ALTER TABLE proposal ADD COLUMN selected_revision TEXT;",
        )
        .unwrap();
        tx.execute(
            "UPDATE proposal SET source=?1,destination=?2,source_parent='from',
             destination_parent='to',selected_revision=?3",
            params![source, target, SOURCE],
        )
        .unwrap();
    }
    let version = checksum(&["create-only-conflict-v1", FIRST, SOURCE, TARGET]);
    let sealed = checksum(&[
        "skip-only-v1",
        &digest,
        SECOND,
        &version,
        &layout.to_string(),
    ]);
    tx.execute_batch(
        "PRAGMA user_version=6;
         CREATE TABLE skip_choice(command TEXT PRIMARY KEY, version TEXT NOT NULL, layout INTEGER NOT NULL);",
    )
    .unwrap();
    tx.execute(
        "INSERT INTO skip_choice VALUES (?1, ?2, ?3)",
        params![SECOND, version, layout],
    )
    .unwrap();
    tx.execute("UPDATE proposal SET checksum=?1", [sealed])
        .unwrap();
    tx.commit().unwrap();
    (digest, version)
}

#[test]
fn skip_only_survives_restart_and_failed_conversion_then_replays_the_original_receipt() {
    for layout in [4, 5] {
        fixture(|profile, shared| {
            let (digest, version) = guard(profile, layout);
            drop(shared);
            let shared = Shared::open(profile).unwrap();
            assert_committed(profile, &shared, 0);
            let mut job = attached(profile, &shared, FIRST);
            assert_eq!(job.nested(), layout == 5);
            let request = job.proposed().unwrap();
            assert!(job.matches(&request.source, &request.destination).is_err());
            assert!(job.accept(SOURCE).is_err());
            assert!(job.replay_skip(FIRST, &version).is_err());
            assert!(job.skip(SOURCE, FIRST, &version).is_err());
            assert!(job.skip(SOURCE, SECOND, &digest).is_err());
            if layout == 5 {
                assert!(job.skip("changed-source", SECOND, &version).is_err());
            }
            inject_failure(&mut job, "INSERT ON catalog.skips", |job| {
                job.skip(SOURCE, SECOND, &version)
            });
            drop(job);
            assert_committed(profile, &shared, 0);
            let mut job = attached(profile, &shared, FIRST);
            assert!(job.accept(SOURCE).is_err());
            let receipt = job.skip(SOURCE, SECOND, &version).unwrap();
            assert_eq!(receipt.status, "failed");
            assert_eq!(receipt.reason, "destinationExists");
            assert!(receipt.revision.is_none() && !receipt.undo_eligible);
            assert_eq!(
                receipt.intent_digest,
                checksum(&[
                    "local-copy-v1:create-only:staged:flush",
                    profile.to_str().unwrap(),
                    &digest,
                    SOURCE
                ])
            );
            assert_eq!(
                job.db
                    .query_one("PRAGMA user_version", [], |r| r.get::<_, i64>(0))
                    .unwrap(),
                layout
            );
            assert!(Proposal::read(&job.db, FIRST).unwrap().skip_only.is_none());
            job.acknowledge(&ack(&receipt)).unwrap();
            drop(job);
            drop(shared);

            let shared = Shared::open(profile).unwrap();
            let mut job = attached(profile, &shared, FIRST);
            assert_eq!(job.replay_skip(SECOND, &version).unwrap(), Some(receipt));
            assert_committed_outcome(profile, &shared, 3, "failed");
        });
    }
}

#[test]
fn skip_only_refuses_malformed_choices_and_a_guard_swapped_after_claim() {
    fixture(|profile, shared| {
        let mut ordinary = attached(profile, &shared, FIRST);
        let (digest, _) = guard(profile, 4);
        assert!(ordinary.accept(SOURCE).is_err());
        drop(ordinary);
        let mut db = Connection::open(Job::ticket_path(profile, FIRST).unwrap()).unwrap();
        for damage in [
            "DELETE FROM skip_choice",
            "DROP TABLE skip_choice",
            "INSERT INTO skip_choice SELECT '1234567890abcdef1234567890abcdef',version,layout FROM skip_choice",
            "UPDATE skip_choice SET command=upper(command)",
            "UPDATE skip_choice SET version=upper(version)",
            "UPDATE skip_choice SET layout=6",
            "UPDATE skip_choice SET layout=5",
            "PRAGMA user_version=4",
            "UPDATE proposal SET accepted=1",
            "UPDATE proposal SET checksum='changed'",
        ] {
            let tx = db.transaction().unwrap();
            tx.execute_batch(damage).unwrap();
            assert!(Proposal::identity(&tx, FIRST).is_err(), "{damage}");
            tx.rollback().unwrap();
        }
        let mut guarded = attached(profile, &shared, FIRST);
        db.execute("UPDATE proposal SET checksum=?1", [digest])
            .unwrap();
        db.execute_batch("DROP TABLE skip_choice; PRAGMA user_version=4;")
            .unwrap();
        let version = checksum(&["create-only-conflict-v1", FIRST, SOURCE, TARGET]);
        assert!(guarded.skip(SOURCE, SECOND, &version).is_err());
        assert_committed(profile, &shared, 0);
    });
}

const CRASH_SKIP: &str = "SUMAFILE_TEST_HOT_SKIP_JOURNAL";

#[test]
fn crash_during_skip_conversion_child() {
    let Some(profile) = std::env::var_os(CRASH_SKIP) else {
        return;
    };
    let profile = Path::new(&profile);
    let shared = Shared::open(profile).unwrap();
    let mut job = attached(profile, &shared, FIRST);
    assert!(job.proposal.skip_only.is_some());
    let tx = job.db.transaction().unwrap();
    let digest = Job::intent(&job.profile, &job.proposal, SOURCE);
    catalog::accept(&tx, FIRST, &digest, &job.proposal.destination).unwrap();
    job.proposal.mark_accepted(&tx).unwrap();
    tx.cache_flush().unwrap();
    std::process::exit(86);
}

#[test]
fn skip_only_recovers_after_crash_during_schema_conversion() {
    for layout in [4, 5] {
        fixture(|profile, shared| {
            let (_, version) = guard(profile, layout);
            drop(shared);
            let child = std::process::Command::new(std::env::current_exe().unwrap())
                .args([
                    "--exact",
                    "local_copy::store::shared_tests::skip_tests::crash_during_skip_conversion_child",
                ])
                .env(CRASH_SKIP, profile)
                .output()
                .unwrap();
            assert_eq!(child.status.code(), Some(86), "{child:?}");
            let journal = Job::ticket_path(profile, FIRST)
                .unwrap()
                .with_extension("queue-journal");
            assert!(journal.exists());
            let recovered = Shared::open(profile).unwrap();
            assert!(!journal.exists());
            assert_committed(profile, &recovered, 0);
            let mut job = attached(profile, &recovered, FIRST);
            assert!(job.accept(SOURCE).is_err());
            assert!(job.skip(SOURCE, SECOND, &version).is_ok());
        });
    }
}
