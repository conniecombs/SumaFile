//! The Recycle Bin, as a transfer reaches it for the file a Replace replaces.

use std::path::Path;
use std::sync::Arc;

use sumafile_transfer::task::Recycler;

/// The Recycle Bin of Windows.
struct RecycleBin;

impl Recycler for RecycleBin {
    /// A fixed local drive has a bin. A share has none, and neither has a
    /// memory stick, where Windows deletes at once.
    fn takes(&self, path: &Path) -> bool {
        simplefile_core::utils::is_local_fixed_volume(path)
    }

    fn recycle(&self, path: &Path) -> Result<(), String> {
        simplefile_core::recycle_bin::recycle_replaced(path)
    }

    fn restore(&self, path: &Path) -> Result<(), String> {
        simplefile_core::recycle_bin::restore_replaced(path)
    }
}

/// Gives transfers the Recycle Bin: once, when the service starts.
pub fn install() {
    sumafile_transfer::task::use_recycler(Arc::new(RecycleBin));
}
