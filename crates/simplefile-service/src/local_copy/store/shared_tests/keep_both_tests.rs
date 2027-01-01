use super::*;
use crate::local_copy::{admission::Reservation, directory, open_input, staging};
use std::os::windows::fs::MetadataExt;
use std::path::PathBuf;

struct Case {
    input: PathBuf,
    existing: PathBuf,
    alternate: PathBuf,
    source_revision: String,
    checksum: String,
}

fn parent(path: &Path) -> String {
    let folder = directory(path.parent().unwrap()).unwrap();
    let id = staging::file_id_from_handle(&folder).unwrap();
    let created = folder.metadata().unwrap().creation_time();
    format!("{:x}.{:x}.0.{created:x}", id.0, id.1)
}

fn revision(path: &Path) -> String {
    staging::published_revision(&fs::File::open(path).unwrap()).unwrap()
}

impl Case {
    fn new(profile: &Path, nested: bool) -> Self {
        Self::reviewed(profile, nested, false)
    }

    fn reviewed(profile: &Path, nested: bool, replace: bool) -> Self {
        let root = profile.parent().unwrap();
        let name = if nested {
            r"sub\photo.jpg"
        } else {
            "photo.jpg"
        };
        let input = root.join("input").join(name);
        let existing = root.join("output").join(name);
        let alternate = existing.with_file_name("photo (2).jpg");
        fs::create_dir_all(input.parent().unwrap()).unwrap();
        fs::create_dir_all(existing.parent().unwrap()).unwrap();
        fs::write(&input, b"new").unwrap();
        fs::write(&existing, b"original").unwrap();
        let source_revision = revision(&input);
        let original_revision = revision(&existing);
        let from = parent(&input);
        let to = parent(&alternate);
        let source = input.to_str().unwrap();
        let destination = if replace { &existing } else { &alternate }
            .to_str()
            .unwrap();
        let digest = checksum(&[
            if replace {
                "replace-proposal-v1"
            } else {
                "keep-both-v1"
            },
            FIRST,
            source,
            destination,
            &from,
            &to,
            &source_revision,
            &original_revision,
        ]);
        let db = Connection::open(Job::ticket_path(profile, FIRST).unwrap()).unwrap();
        db.pragma_update(None, "user_version", if replace { 9 } else { 8 })
            .unwrap();
        db.execute_batch(
            "ALTER TABLE proposal ADD COLUMN source_parent TEXT;
             ALTER TABLE proposal ADD COLUMN destination_parent TEXT;
             ALTER TABLE proposal ADD COLUMN selected_revision TEXT;
             ALTER TABLE proposal ADD COLUMN existing_revision TEXT NOT NULL DEFAULT '';",
        )
        .unwrap();
        db.execute(
            "UPDATE proposal SET source=?1,destination=?2,source_parent=?3,
             destination_parent=?4,selected_revision=?5,existing_revision=?6,checksum=?7",
            params![
                source,
                destination,
                from,
                to,
                source_revision,
                original_revision,
                digest
            ],
        )
        .unwrap();
        Self {
            input,
            existing,
            alternate,
            source_revision,
            checksum: digest,
        }
    }

    fn reserve(&self, shared: &Shared) -> Reservation {
        shared
            .admission
            .try_reserve(FIRST, &[&self.input, &self.existing], &[&self.alternate])
            .unwrap()
    }
}

#[test]
fn only_the_accepted_replacement_can_plan_its_exact_ready_copy() {
    fixture(|profile, shared| {
        let pair = Case::reviewed(profile, true, true);
        let source = pair.input.to_str().unwrap();
        let ready = pair
            .existing
            .with_file_name(format!(".sumafile-{FIRST}.ready"));
        let mut job = attached(profile, &shared, FIRST);
        assert!(!job.owns_ready(source, &ready));
        job.accept_intent(&pair.source_revision, None).unwrap();
        assert!(job.owns_ready(source, &ready));
        assert!(!job.owns_ready(pair.existing.to_str().unwrap(), &ready));
        for other in [
            pair.input.with_file_name(ready.file_name().unwrap()),
            ready.with_file_name(format!(".sumafile-{SECOND}.ready")),
            ready.with_extension("undo"),
            ready.with_extension("original"),
        ] {
            assert!(!job.owns_ready(source, &other));
        }
        drop(job);
        let reopened = attached(profile, &shared, FIRST);
        assert!(!reopened.owns_ready(source, &ready));
    });
}

#[test]
fn catalog_reader_allows_replacement_evidence_to_commit() {
    use crate::local_copy::store::{Swap, SwapPhase, WriteIntent};

    fixture(|profile, shared| {
        let pair = Case::reviewed(profile, false, true);
        let mut job = attached(profile, &shared, FIRST);
        job.accept_intent(&pair.source_revision, None).unwrap();
        job.record_test_stage();
        let swap = Swap {
            original: revision(&pair.existing),
            replacement: pair.source_revision,
        };
        let _reader = catalog_reader(&shared, &job);
        job.record_swap(0, SwapPhase::Prepared, &swap).unwrap();
        job.require_swap(WriteIntent::Transfer, SwapPhase::Prepared, &swap)
            .unwrap();
    });
}

#[test]
fn interrupted_replacement_recovers_the_journal_without_repeating_a_rename() {
    fixture(|profile, shared| {
        let pair = Case::reviewed(profile, false, true);
        attached(profile, &shared, FIRST)
            .accept_intent(&pair.source_revision, None)
            .unwrap();
        drop(shared);
        crash_attached_write(profile);
        let ticket = Job::ticket_path(profile, FIRST).unwrap();
        assert!(ticket.with_extension("queue-journal").exists());
        let reopened = Shared::open(profile).unwrap();
        let mut job = attached(profile, &reopened, FIRST);
        assert_eq!(job.recover().unwrap().unwrap().status, "needsReview");
        assert_eq!(
            job.db
                .query_one("SELECT COUNT(*) FROM replacement_steps", [], |r| r
                    .get::<_, i64>(0))
                .unwrap(),
            0
        );
        assert_eq!(fs::read(pair.existing).unwrap(), b"original");
        assert_eq!(fs::read(pair.input).unwrap(), b"new");
    });
}

#[test]
fn keep_both_binds_the_review_and_preserves_the_exact_name_after_restart() {
    for nested in [false, true] {
        fixture(|profile, shared| {
            let case = Case::new(profile, nested);
            let from = case.input.to_str().unwrap();
            let to = case.alternate.to_str().unwrap();
            assert!(Job::snapshot(profile, FIRST, "single").is_err());
            assert!(Job::claim(profile, FIRST)
                .unwrap()
                .matches(from, to)
                .is_err());
            let mut job = attached(profile, &shared, FIRST);
            job.matches(from, to).unwrap();
            assert!(job.matches(from, case.existing.to_str().unwrap()).is_err());
            assert!(job.proposed().is_err());
            assert!(job.accept(&case.source_revision).is_err());
            assert!(job.accept_move(&case.source_revision).is_err());
            assert!(job.skip(&case.source_revision, SECOND, "version").is_err());
            assert!(job.replay_skip(SECOND, "version").is_err());
            let reservation = case.reserve(&shared);
            let source = open_input(from).unwrap();
            let pin = job
                .accept_keep_both(&source, &case.source_revision, &reservation)
                .unwrap();
            assert!(fs::write(&case.existing, b"unexpected").is_err());
            assert!(shared
                .admission
                .try_reserve(SECOND, &[], &[&case.existing])
                .is_err());
            assert_committed(profile, &shared, 1);
            let run = || {
                crate::progress::copy_staged_alternate(
                    from.into(),
                    to.into(),
                    case.alternate.parent().unwrap().to_str().unwrap().into(),
                    crate::progress::generate_transfer_operation_id(),
                    Default::default(),
                    &|_| {},
                )
            };
            let result = run().unwrap();
            assert_eq!(result[0].destination, to);
            assert!(run().is_err());
            assert_eq!(fs::read(&case.alternate).unwrap(), b"new");
            assert_eq!(fs::read(&case.existing).unwrap(), b"original");
            assert_eq!(
                fs::read_dir(case.existing.parent().unwrap())
                    .unwrap()
                    .count(),
                2
            );
            job.record_test_stage();
            let receipt = job
                .finish("completed", "published", Some(revision(&case.alternate)))
                .unwrap();
            assert_eq!(receipt.destination, to);
            assert_eq!(
                receipt.intent_digest,
                checksum(&[
                    "local-copy-v1:create-only:staged:flush",
                    profile.to_str().unwrap(),
                    &case.checksum,
                    &case.source_revision,
                ])
            );
            job.acknowledge(&ack(&receipt)).unwrap();
            drop((pin, job, source, reservation, shared));
            fs::remove_file(&case.existing).unwrap();
            let shared = Shared::open(profile).unwrap();
            assert_eq!(
                attached(profile, &shared, FIRST).recover().unwrap(),
                Some(receipt)
            );
            assert_committed(profile, &shared, 3);
        });
    }
}

#[test]
fn keep_both_refuses_stale_or_occupied_names_before_acceptance() {
    for fault in [
        "source",
        "original",
        "alternate",
        "stream",
        "alias",
        "membership",
    ] {
        fixture(|profile, shared| {
            let case = Case::new(profile, false);
            match fault {
                "source" => fs::write(&case.input, b"changed source").unwrap(),
                "original" => fs::write(&case.existing, b"changed existing").unwrap(),
                "alternate" => fs::write(&case.alternate, b"occupied").unwrap(),
                "stream" => {
                    fs::write(format!("{}:extra", case.existing.display()), b"extra").unwrap()
                }
                "alias" => {
                    fs::hard_link(&case.existing, case.existing.with_file_name("alias")).unwrap()
                }
                "membership" => fs::write(profile.join("pilot-member.bin"), b"wrong").unwrap(),
                _ => unreachable!(),
            }
            let reservation = case.reserve(&shared);
            let mut job = attached(profile, &shared, FIRST);
            let source = open_input(case.input.to_str().unwrap()).unwrap();
            assert!(
                job.accept_keep_both(&source, &revision(&case.input), &reservation)
                    .is_err(),
                "{fault}"
            );
            assert_committed(profile, &shared, 0);
        });
    }
}

#[test]
fn interrupted_keep_both_reserves_the_alternate_after_ack_and_restart() {
    fixture(|profile, shared| {
        let case = Case::new(profile, false);
        let mut job = attached(profile, &shared, FIRST);
        let mut db = Connection::open(Job::ticket_path(profile, FIRST).unwrap()).unwrap();
        for damage in [
            "PRAGMA user_version=5",
            "PRAGMA user_version=7",
            "UPDATE proposal SET existing_revision='stale'",
            "UPDATE proposal SET destination='different'",
        ] {
            let tx = db.transaction().unwrap();
            tx.execute_batch(damage).unwrap();
            assert!(super::super::Proposal::read(&tx, FIRST).is_err());
        }
        let source = open_input(case.input.to_str().unwrap()).unwrap();
        let pin = job
            .accept_keep_both(&source, &case.source_revision, &case.reserve(&shared))
            .unwrap();
        drop((db, pin, job, source, shared));
        let shared = Shared::open(profile).unwrap();
        let mut job = attached(profile, &shared, FIRST);
        let receipt = job.recover().unwrap().unwrap();
        assert_eq!(receipt.status, "needsReview");
        assert_eq!(receipt.destination, case.alternate.to_str().unwrap());
        job.acknowledge(&ack(&receipt)).unwrap();
        drop((job, shared));
        let shared = Shared::open(profile).unwrap();
        proposal(profile, SECOND, "photo (2).jpg");
        assert!(attached(profile, &shared, SECOND).accept("new").is_err());
    });
}
