//! Named-pipe JSON-RPC service used by the WinUI host.

mod binary;
mod directory_readers;
pub mod dispatch;
#[cfg(all(windows, feature = "engine-pilot"))]
pub mod engine;
pub mod interrupted_transfers;
pub mod listing_views;
#[cfg(all(windows, feature = "local-copy-pilot"))]
pub mod local_copy;
pub mod logging;
pub mod media_provider;
pub mod media_status;
pub mod plugin_archive;
pub mod preflight;
pub mod progress;
pub mod recycler;
mod scheduler;
pub mod search;
#[cfg(windows)]
pub mod secure_pipe;
pub mod session;
pub mod session_cache;
pub mod shell;
pub mod watcher;
#[cfg(windows)]
pub mod writer_mode;

// The local-file transfer primitives live in the leaf crate `sumafile-transfer`
// so plugin backends can share them; these aliases keep `crate::transfer_*` paths.
#[cfg(test)]
use sumafile_transfer::test_io as transfer_test_io;
use sumafile_transfer::{
    journal as transfer_journal, reliability as transfer_reliability, staging as transfer_staging,
};

#[cfg(test)]
mod test_env;

pub use dispatch::SessionState;
pub use session::serve_connection;
pub use session_cache::SessionCache;

pub fn pipe_path(name: &str) -> String {
    if name.starts_with(r"\\.\pipe\") {
        name.to_string()
    } else {
        format!(r"\\.\pipe\{name}")
    }
}
