//! Exercise SQLite's own SQLITE_FULL rollback, including writes across
//! the ticket and its attached catalog. The page limits are per connection.
//! No fixture fills a drive or changes a filesystem quota.
use super::{ack, assert_committed, attached, fixture, Job, Shared, FIRST};
use crate::local_copy::catalog;

fn limit_catalog(job: &Job) {
    // Force a page allocation even when a small event would fit in the
    // current leaf. The TEMP trigger disappears when the connection closes.
    job.db
        .execute_batch(
            "PRAGMA catalog.max_page_count=1;
             CREATE TEMP TRIGGER require_page AFTER INSERT ON catalog.changes
             BEGIN UPDATE changes SET body=zeroblob(1048576) WHERE seq=NEW.seq; END;",
        )
        .unwrap();
}

fn expect_full<T: std::fmt::Debug>(job: &Job, result: Result<T, String>) {
    let message = result.unwrap_err();
    assert!(message.contains("database or disk is full"), "{message}");
    assert!(job.db.is_autocommit());
}

#[test]
fn a_full_ticket_cannot_leave_a_catalog_claim() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.db
            .execute_batch("PRAGMA main.max_page_count=1")
            .unwrap();
        let result = job.accept("source");
        expect_full(&job, result);
        assert_committed(profile, &shared, 0);
        drop(job);
        let mut retry = attached(profile, &shared, FIRST);
        assert!(retry.recover().unwrap().is_none());
        retry.accept("source").unwrap();
        assert_committed(profile, &shared, 1);
    });
}

#[test]
fn a_full_catalog_keeps_the_accepted_claim_until_explicit_review() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source").unwrap();
        job.record_test_stage();
        limit_catalog(&job);
        let result = job.finish("completed", "published", Some("owned".into()));
        expect_full(&job, result);
        assert_committed(profile, &shared, 1);
        drop(job);
        drop(shared);

        let reopened = Shared::open(profile).unwrap();
        let mut job = attached(profile, &reopened, FIRST);
        let receipt = job.recover().unwrap().unwrap();
        assert_eq!(receipt.status, "needsReview");
        assert_eq!(receipt.reason, "interrupted");
        assert!(!receipt.undo_eligible);
        assert!(receipt.revision.is_none());
        job.acknowledge(&ack(&receipt)).unwrap();
        assert!(catalog::check_pending(&job.db, "catalog", Some(&receipt.destination)).is_err());
        assert_eq!(job.recover().unwrap().unwrap(), receipt);
    });
}

#[test]
fn a_full_catalog_cannot_acknowledge_a_receipt_in_one_database_only() {
    fixture(|profile, shared| {
        let mut job = attached(profile, &shared, FIRST);
        job.accept("source").unwrap();
        job.record_test_stage();
        let receipt = job
            .finish("completed", "published", Some("owned".into()))
            .unwrap();
        let command = ack(&receipt);
        limit_catalog(&job);
        let result = job.acknowledge(&command);
        expect_full(&job, result);
        assert_committed(profile, &shared, 2);
        drop(job);
        drop(shared);

        let reopened = Shared::open(profile).unwrap();
        let mut retry = attached(profile, &reopened, FIRST);
        assert_eq!(retry.recover().unwrap().unwrap(), receipt);
        retry.acknowledge(&command).unwrap();
        retry.acknowledge(&command).unwrap();
        assert_committed(profile, &reopened, 3);
    });
}
