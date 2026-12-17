//! Local-file transfer primitives shared by the SumaFile service and the
//! first-party plugin backends: staging, the recovery journal, retries, rate
//! and memory limits, the policy model, path conflicts and operation ids.
//!
//! This is a leaf crate. It must never depend on `simplefile-core` or
//! `simplefile-service` (spec §12), so plugin backends can reuse it.

pub mod app_data;
pub mod compare;
pub mod coordination;
pub mod direct_io;
#[cfg(test)]
pub(crate) mod fuzz;
pub mod ids;
pub mod interrupted;
pub mod journal;
pub mod open_list;
pub mod ops;
pub mod path_conflict;
pub mod paths;
pub mod policy;
pub mod recycle;
pub mod recycler;
pub mod reliability;
pub mod resources;
pub mod resume;
pub mod review;
pub mod saved_scan;
pub mod server_copy;
pub mod staging;
pub mod task;
#[cfg(any(test, feature = "test-support"))]
pub mod test_io;
pub mod transfer_route;
pub mod tuning;
pub mod volume;

/// Where the tests make their folders: the system's temporary folder, or
/// SUMAFILE_TEST_ROOT when it is set. CI runs the recovery tests once more
/// with it on a FAT and on an exFAT disk, where a file may not keep its ID
/// when renamed and times are coarse.
#[cfg(test)]
pub(crate) fn test_folder() -> std::path::PathBuf {
    std::env::var_os("SUMAFILE_TEST_ROOT").map_or_else(std::env::temp_dir, std::path::PathBuf::from)
}
