//! Explicit, disposable route calibration. See docs/development/TRANSFER_CALIBRATION.md.
//! No desktop settings are updated. Only successful runs emit a suggestion.
#[cfg(windows)]
#[path = "transfer_calibration/windows.rs"]
mod cli;

#[cfg(windows)]
fn main() -> std::io::Result<()> {
    cli::run()
}

#[cfg(not(windows))]
fn main() -> std::io::Result<()> {
    Err(std::io::Error::other(
        "Transfer calibration requires Windows",
    ))
}
