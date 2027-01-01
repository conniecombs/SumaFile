//! Standalone Windows transfer worker. Only accepts a supervisor launch pipe.
#[cfg(windows)]
#[tokio::main]
async fn main() {
    if let Err(error) = simplefile_service::engine::run().await {
        eprintln!("sumafile-engine: {error}");
        std::process::exit(1);
    }
}

#[cfg(not(windows))]
fn main() {
    eprintln!("The transfer engine requires Windows.");
    std::process::exit(1);
}
