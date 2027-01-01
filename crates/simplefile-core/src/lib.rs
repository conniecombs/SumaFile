//! Host-independent SumaFile backend types and utilities.
//!
//! Shared domain logic lives here so the WinUI 3 named-pipe service can use it
//! without depending on a UI host.

/// User-facing SumaFile version shown in About, Settings, handshake, and updater.
/// Cargo / MSBuild `<Version>` stay numeric for packaging APIs that require x.y.z.
pub const APP_DISPLAY_VERSION: &str = "0.8.6";

/// The application's identifier: the name of its data folder under
/// `%APPDATA%`, and what the updater and the service's handshake report.
/// Settings, labels and cached values live in that folder, so the value never
/// changes. `simplefile-ipc` carries the same value for clients, which cannot
/// depend on this crate; a test in the service holds the two together.
pub const APP_IDENTIFIER: &str = "com.simplefile.desktop";

pub mod annotations;
pub mod archive;
pub mod checksum;
pub mod cleanup;
pub mod collation;
pub mod compare;
pub mod dir_list;
pub mod drives;
pub mod duplicates;
pub mod entry_facts;
pub mod fact_cache;
pub mod file_attributes;
pub mod file_ops;
#[cfg(windows)]
pub mod installation;
pub mod links;
mod listing_filter;
pub mod listing_view;
#[cfg(test)]
pub(crate) mod made_up;
pub mod media;
pub mod metadata;
pub mod models;
pub mod native_accel;
pub mod open_with;
mod open_with_policy_generated;
pub use sumafile_transfer::path_conflict;
pub mod preview;
mod preview_extract;
pub mod recycle_bin;
pub mod settings_store;
pub mod smart_folders;
pub mod tags;
pub mod terminal;
pub mod thumbnail_cache;
pub use sumafile_transfer::transfer_route;
pub mod updater;
pub mod utils;
pub mod writer_child;

#[cfg(test)]
pub(crate) mod test_support {
    use std::sync::{Mutex, OnceLock};

    pub(crate) fn env_lock() -> &'static Mutex<()> {
        static LOCK: OnceLock<Mutex<()>> = OnceLock::new();
        LOCK.get_or_init(|| Mutex::new(()))
    }
}
