//! Opt-in Windows fixture. No installed application launches this executable.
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
    eprintln!("The isolated engine requires Windows.");
    std::process::exit(1);
}
