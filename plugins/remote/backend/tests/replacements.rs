//! Exercise the real Windows bin in a separate test process. All names used by
//! the test belong to its temporary directories. Restore the old file at the end.
#![cfg(windows)]

mod common;

use common::Harness;
use serde_json::json;
use std::fs;
use std::time::SystemTime;
use sumafile_transfer::recycle::{restore_replaced, Receipt};

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn replaced_download_is_recoverable_when_enabled_and_respects_opt_out() {
    sumafile_transfer::recycler::install();
    for enabled in [true, false] {
        let harness = if enabled {
            Harness::start().await
        } else {
            Harness::with_settings(&[("recycleReplaced", "false")]).await
        };
        let session_id = harness.connect().await;
        let destination = harness.local.path();
        let local = destination.join("proof.txt");
        let old = b"the original contents";
        fs::write(&local, old).unwrap();
        fs::write(harness.remote.path().join("proof.txt"), b"new contents").unwrap();
        let receipt = Receipt {
            since: SystemTime::now(),
            size: old.len() as u64,
        };
        let outcome = harness
            .ok(
                "transfer.run",
                json!({
                    "remoteSessionId": session_id, "direction": "download",
                    "sources": ["/proof.txt"], "destination": destination,
                    "conflictAction": "replace", "operationId": "op-recover-download"
                }),
            )
            .await;
        assert_eq!(outcome["retry_sources"], json!([]), "{outcome}");
        assert_eq!(fs::read(&local).unwrap(), b"new contents");
        assert_eq!(common::names(destination), ["proof.txt"]);
        fs::remove_file(&local).unwrap();
        let restored = restore_replaced(&local, &receipt);
        if enabled {
            restored.unwrap();
            assert_eq!(fs::read(&local).unwrap(), old);
        } else {
            assert!(restored.is_err() && !local.exists());
        }
        harness.stop().await;
    }
}
