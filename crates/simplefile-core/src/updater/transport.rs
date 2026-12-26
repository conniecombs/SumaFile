//! Network and local overrides share the same size limits. The feed's
//! advertised length is untrusted until the complete setup is verified.
use super::DownloadedUpdate;
use crate::utils::hex_encode;
use sha2::{Digest, Sha256};
use std::io::{Read, Write};
use std::path::Path;
use std::time::Duration;

const MAX_MANIFEST: u64 = 256 * 1024;
// The x64 setup signature covers the full installer. Bound both the scratch
// file and the contiguous message passed to the Ed25519 verifier.
pub(super) const MAX_SETUP: u64 = 512 * 1024 * 1024;

pub(super) fn manifest_text(url: &str) -> Result<String, String> {
    if let Some(json) = std::env::var_os("SIMPLEFILE_UPDATE_MANIFEST_JSON") {
        let json = json
            .into_string()
            .map_err(|_| "Invalid Unicode in the update manifest override.".to_string())?;
        return read_manifest(json.as_bytes());
    }
    if let Some(path) = std::env::var_os("SIMPLEFILE_UPDATE_MANIFEST_PATH") {
        let file = std::fs::File::open(path)
            .map_err(|error| format!("Failed to open update manifest: {error}"))?;
        return read_manifest(file);
    }
    download_text_with_agent(&http_agent(MANIFEST_TIMEOUTS, url), url)
}

fn read_manifest(reader: impl Read) -> Result<String, String> {
    // Count decoded bytes independently of Content-Length, including for
    // compressed responses. Require UTF-8 and reject a valid prefix plus junk.
    let mut content = String::new();
    reader
        .take(MAX_MANIFEST + 1)
        .read_to_string(&mut content)
        .map_err(|error| format!("Failed to read update manifest: {error}"))?;
    if content.len() as u64 > MAX_MANIFEST {
        return Err(format!("Update manifest exceeds {MAX_MANIFEST} bytes."));
    }
    Ok(content)
}

/// Timeouts for the updater's HTTP calls. ureq's default configuration has
/// none, which let a stalled connection freeze the caller indefinitely.
#[derive(Clone, Copy, Debug)]
struct HttpTimeouts {
    connect: Duration,
    response: Duration,
    idle_read: Duration,
    global: Duration,
}

const MANIFEST_TIMEOUTS: HttpTimeouts = HttpTimeouts {
    connect: Duration::from_secs(15),
    response: Duration::from_secs(30),
    idle_read: Duration::from_secs(30),
    global: Duration::from_secs(60),
};

const DOWNLOAD_TIMEOUTS: HttpTimeouts = HttpTimeouts {
    connect: Duration::from_secs(15),
    response: Duration::from_secs(60),
    idle_read: Duration::from_secs(60),
    // An idle timeout alone cannot stop a server that drips bytes indefinitely.
    global: Duration::from_secs(30 * 60),
};

fn http_agent(timeouts: HttpTimeouts, url: &str) -> ureq::Agent {
    // Only unit fixtures use cleartext loopback. Keep HTTPS across the
    // GitHub redirect to its asset server in every shipped build.
    let local_fixture = cfg!(test) && url.starts_with("http://127.0.0.1:");
    ureq::Agent::config_builder()
        .https_only(!local_fixture)
        .max_redirects(5)
        .timeout_connect(Some(timeouts.connect))
        .timeout_send_request(Some(timeouts.connect))
        .timeout_recv_response(Some(timeouts.response))
        .timeout_per_read(Some(timeouts.idle_read))
        .timeout_global(Some(timeouts.global))
        .build()
        .into()
}

fn download_text_with_agent(agent: &ureq::Agent, url: &str) -> Result<String, String> {
    let response = agent
        .get(url)
        .call()
        .map_err(|error| format!("Failed to check for updates: {error}"))?;
    read_manifest(response.into_body().into_reader())
}

pub(super) fn download_file<F>(
    url: &str,
    path: &Path,
    total: u64,
    progress: F,
) -> Result<DownloadedUpdate, String>
where
    F: FnMut(u64, u64),
{
    if !(1..=MAX_SETUP).contains(&total) {
        return Err("Unsupported update installer size.".to_string());
    }
    let response = http_agent(DOWNLOAD_TIMEOUTS, url)
        .get(url)
        .call()
        .map_err(|error| format!("Failed to download update: {error}"))?;
    let mut file = std::fs::File::create_new(path)
        .map_err(|error| format!("Failed to create update file: {error}"))?;
    let result = write_download(
        response.into_body().into_reader(),
        &mut file,
        path,
        total,
        progress,
    );
    drop(file);
    if result.is_err() {
        let _ = std::fs::remove_file(path);
    }
    result
}

fn write_download(
    reader: impl Read,
    file: &mut std::fs::File,
    path: &Path,
    total: u64,
    mut progress: impl FnMut(u64, u64),
) -> Result<DownloadedUpdate, String> {
    let mut hasher = Sha256::new();
    let mut downloaded = 0u64;
    let mut reader = reader.take(total + 1);
    let mut buffer = [0u8; 64 * 1024];

    loop {
        let read = reader
            .read(&mut buffer)
            .map_err(|error| format!("Failed to read update response: {error}"))?;
        if read == 0 {
            break;
        }
        // Stop at the manifest's declared size: an oversized response is
        // rejected before it fills the disk or the hash is wasted on it.
        if downloaded.saturating_add(read as u64) > total {
            return Err(format!(
                "Downloaded update exceeds the declared size of {total} bytes."
            ));
        }
        file.write_all(&buffer[..read])
            .map_err(|error| format!("Failed to write update file: {error}"))?;
        hasher.update(&buffer[..read]);
        downloaded += read as u64;
        progress(downloaded, total);
    }

    file.flush()
        .map_err(|error| format!("Failed to flush update file: {error}"))?;

    Ok(DownloadedUpdate {
        path: path.to_path_buf(),
        size: downloaded,
        sha256: hex_encode(hasher.finalize()),
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::updater::{tests::serve_once, update_installer_path};

    #[test]
    fn github_requests_keep_https_and_deadlines_across_redirects() {
        for limits in [MANIFEST_TIMEOUTS, DOWNLOAD_TIMEOUTS] {
            let agent = http_agent(limits, crate::updater::UPDATE_MANIFEST_URL);
            let config = agent.config();
            assert!(config.https_only());
            assert_eq!(config.max_redirects(), 5);
            assert_eq!(config.timeouts().global, Some(limits.global));
        }
    }

    #[test]
    fn manifest_must_be_bounded_and_valid_utf8() {
        let body = vec![b' '; MAX_MANIFEST as usize];
        assert_eq!(read_manifest(&body[..]).unwrap().len() as u64, MAX_MANIFEST);
        assert!(read_manifest(&[0xff][..]).is_err());
        let mut oversized = std::io::repeat(b' ').take(MAX_MANIFEST + 20);
        assert!(read_manifest(&mut oversized)
            .unwrap_err()
            .contains("exceeds"));
        assert_eq!(oversized.limit(), 19);
    }

    #[test]
    fn unbounded_http_body_hits_the_same_manifest_limit() {
        let mut response = b"HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n".to_vec();
        response.resize(response.len() + MAX_MANIFEST as usize + 1, b' ');
        let url = serve_once(response);
        let agent = http_agent(MANIFEST_TIMEOUTS, &url);
        let error = download_text_with_agent(&agent, &url).unwrap_err();
        assert!(error.contains("exceeds"), "{error}");
    }

    #[test]
    fn setup_limit_precedes_transport_and_temp_file_creation() {
        for length in [0, MAX_SETUP + 1, u64::MAX] {
            let path = update_installer_path().unwrap();
            let error = download_file("invalid URL", &path, length, |_, _| unreachable!())
                .err()
                .unwrap();
            assert!(error.contains("size"));
            assert!(!path.exists());
        }
    }

    #[test]
    fn stalled_server_times_out_instead_of_hanging() {
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let address = listener.local_addr().unwrap();
        std::thread::spawn(move || {
            if let Ok((stream, _)) = listener.accept() {
                std::thread::sleep(Duration::from_secs(3));
                drop(stream);
            }
        });
        let url = format!("http://{address}/latest.json");
        let agent = http_agent(
            HttpTimeouts {
                connect: Duration::from_millis(500),
                response: Duration::from_millis(200),
                idle_read: Duration::from_millis(200),
                global: Duration::from_millis(400),
            },
            &url,
        );
        let started = std::time::Instant::now();
        let error =
            download_text_with_agent(&agent, &url).expect_err("a silent server must time out");
        assert!(started.elapsed() < Duration::from_secs(2), "{error}");
    }

    #[test]
    fn download_stops_once_the_body_exceeds_the_declared_size() {
        let declared = 1024u64;
        let body = vec![b'x'; 8 * 1024];
        let mut response = format!(
            "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
            body.len()
        )
        .into_bytes();
        response.extend_from_slice(&body);
        let url = serve_once(response);
        let path = update_installer_path().unwrap();

        let result = download_file(&url, &path, declared, |_, _| {});
        let error = result.err().expect("oversized body must be rejected");
        assert!(error.contains("exceeds"), "{error}");
        assert!(!path.exists(), "partial installer left on disk");
    }

    #[test]
    fn download_never_overwrites_or_removes_an_existing_file() {
        let path = update_installer_path().unwrap();
        std::fs::write(&path, b"other file").unwrap();
        let url = serve_once(b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok".to_vec());
        let result = download_file(&url, &path, 2, |_, _| {});
        let contents = std::fs::read(&path).unwrap();
        std::fs::remove_file(&path).unwrap();
        assert!(result.is_err());
        assert_eq!(contents, b"other file");
    }
}
