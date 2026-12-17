use super::*;
use std::io::{BufRead, BufReader, Cursor};
use std::net::TcpListener;
use std::time::Instant;

fn profile(protocol: RemoteProtocol, host: &str, port: u16) -> RemoteProfile {
    RemoteProfile {
        id: "sample".into(),
        name: "Local server".into(),
        host: host.into(),
        port,
        username: "fixture".into(),
        root_path: "/".into(),
        auth_kind: RemoteAuthKind::Password,
        insecure_plain_ftp: protocol == RemoteProtocol::Ftp,
        protocol,
        passive_mode: true,
        credential_target: None,
        private_key_path: None,
        trusted_host_fingerprint: None,
    }
}

#[test]
fn addresses_share_one_budget_and_duplicates_are_not_retried() {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let good = listener.local_addr().unwrap();
    let first = SocketAddr::new(std::net::Ipv6Addr::LOCALHOST.into(), good.port());
    let mut tried = vec![];
    let socket = connect_resolved("localhost", [first, first, good], |address, budget| {
        tried.push((*address, budget));
        if *address == first {
            return Err(std::io::ErrorKind::ConnectionRefused.into());
        }
        TcpStream::connect_timeout(address, budget)
    })
    .unwrap();
    assert_eq!(socket.peer_addr().unwrap(), good);
    assert_eq!(tried.len(), 2);
    assert_eq!(tried[0].0, first);
    assert!(tried[0].1 <= REMOTE_CONNECT_TIMEOUT / 2);
    assert_eq!(tried[1].0, good);
    assert!(tried[1].1 <= REMOTE_CONNECT_TIMEOUT);
}

#[test]
fn stops_after_tcp_success_and_reports_an_empty_resolution() {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let good = listener.local_addr().unwrap();
    let other = "[::1]:1".parse().unwrap();
    let socket = connect_resolved("localhost", [good, other], |address, budget| {
        assert_eq!(*address, good);
        TcpStream::connect_timeout(address, budget)
    })
    .unwrap();
    drop(socket);
    assert!(!connect_resolved("localhost", [], |_, _| unreachable!())
        .unwrap_err()
        .retryable());
    assert_eq!(host_for_connection("[::1]"), "::1");
    assert_eq!(host_for_connection("[invalid]"), "[invalid]");
}

#[test]
fn passive_ipv6_reads_a_listing_over_extended_passive_mode() {
    let listener = match TcpListener::bind("[::1]:0") {
        Ok(listener) => listener,
        Err(_) => return, // IPv6 is disabled on some test hosts.
    };
    let port = listener.local_addr().unwrap().port();
    let server = std::thread::spawn(move || {
        let (mut control, _) = listener.accept().unwrap();
        control
            .set_read_timeout(Some(Duration::from_secs(5)))
            .unwrap();
        let reader = BufReader::new(control.try_clone().unwrap());
        control.write_all(b"220 Local transfer test\r\n").unwrap();
        let mut passive = None;
        for command in reader.lines() {
            let command = command.unwrap();
            match command.split_whitespace().next().unwrap() {
                "USER" => control.write_all(b"230 Welcome\r\n").unwrap(),
                "TYPE" => control.write_all(b"200 Binary mode\r\n").unwrap(),
                "EPSV" => {
                    let data = TcpListener::bind("[::1]:0").unwrap();
                    let number = data.local_addr().unwrap().port();
                    write!(
                        control,
                        "229 Entering Extended Passive Mode (|||{number}|)\r\n"
                    )
                    .unwrap();
                    passive = Some(data);
                }
                "MLSD" => {
                    control.write_all(b"150 Listing\r\n").unwrap();
                    let (mut data, _) = passive.take().expect("Expected EPSV").accept().unwrap();
                    data.write_all(b"type=file;size=5;modify=20260921123456; log.txt\r\n")
                        .unwrap();
                    drop(data);
                    control.write_all(b"226 Complete\r\n").unwrap();
                }
                "QUIT" => {
                    control.write_all(b"221 Goodbye\r\n").unwrap();
                    break;
                }
                _ => panic!("Unexpected command {command}"),
            }
        }
    });
    let mut client = connect_typed(
        &profile(RemoteProtocol::Ftp, "[::1]", port),
        Some(&RemoteSecret::Password("test".into())),
    )
    .unwrap();
    let listing = client.list_directory("/").unwrap();
    assert_eq!(listing.entries.len(), 1);
    assert_eq!(listing.entries[0].path, "/log.txt");
    assert_eq!(listing.entries[0].size, 5);
    client.disconnect().unwrap();
    server.join().unwrap();
}

/// Fresh test authority and private server process. Only one connector in
/// this test trusts the authority. The operating system store is untouched.
#[test]
#[ignore = "requires Python with pyftpdlib, cryptography and pyOpenSSL"]
fn explicit_ftps_control_and_data() {
    use std::{
        fs,
        process::{Child, Command},
    };
    struct Server(Child);
    impl Drop for Server {
        fn drop(&mut self) {
            let _ = self.0.kill();
            let _ = self.0.wait();
        }
    }

    let temp = tempfile::Builder::new()
        .prefix("sumafile-ftps-")
        .tempdir()
        .unwrap();
    let path = temp.path();
    let server = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/ftps.py");
    let mut child = Server(
        Command::new(if cfg!(windows) { "python" } else { "python3" })
            .arg("-B")
            .arg(server)
            .current_dir(path)
            .spawn()
            .unwrap(),
    );
    let start = Instant::now();
    while !path.join("ready").is_file() {
        assert!(child.0.try_wait().unwrap().is_none(), "FTPS server stopped");
        assert!(
            start.elapsed() < Duration::from_secs(20),
            "FTPS server did not start"
        );
        std::thread::sleep(Duration::from_millis(50));
    }

    let ready = fs::read_to_string(path.join("ready")).unwrap();
    let mut settings = ready.lines();
    let port = settings.next().unwrap();
    let token = settings.next().unwrap();
    let profile = profile(RemoteProtocol::Ftps, "localhost", port.parse().unwrap());
    let secret = RemoteSecret::Password(token.into());
    let error = connect_typed(&profile, Some(&secret))
        .err()
        .expect("Untrusted server was accepted");
    assert!(error.to_string().contains("TLS negotiation"), "{error}");
    assert!(!error.retryable());
    assert!(!path.join("sessions").exists());

    let certificate = fs::read(path.join("public.der")).unwrap();
    let tls = || {
        let mut builder = suppaftp::native_tls::TlsConnector::builder();
        builder.add_root_certificate(suppaftp::native_tls::Certificate::from_der(&certificate)?);
        builder.build()
    };
    let mut wrong_host = profile.clone();
    wrong_host.host = "127.0.0.1".to_string();
    let error = connect_with_tls(&wrong_host, Some(&secret), tls)
        .err()
        .expect("Wrong hostname was accepted");
    assert!(error.to_string().contains("TLS negotiation"), "{error}");
    assert!(!path.join("sessions").exists());

    let mut client = connect_with_tls(&profile, Some(&secret), tls).unwrap();
    let bytes: Vec<u8> = (0..524_301usize).map(|n| (n % 251) as u8).collect();
    let name = "/binary file.bin";
    assert_eq!(
        client.upload(name, &mut Cursor::new(&bytes)).unwrap(),
        bytes.len() as u64
    );
    let entries = client.list_directory("/").unwrap().entries;
    assert_eq!(entries.len(), 1);
    assert_eq!(entries[0].path, name);
    assert_eq!(entries[0].size, bytes.len() as u64);
    let mut downloaded = Vec::new();
    assert_eq!(
        client.download(name, &mut downloaded).unwrap(),
        bytes.len() as u64
    );
    assert_eq!(downloaded, bytes);
    assert_eq!(fs::read(path.join("files/binary file.bin")).unwrap(), bytes);
    // The server creates a competing name after receiving the staged
    // bytes, then refuses the direct metadata lookup for that name.
    use crate::transfer::{
        transfer_entries, RemoteTransferRequest, TransferObserver, TransferProgress, TransferTuning,
    };
    struct Observer;
    impl TransferObserver for Observer {
        fn progress(&self, _: &TransferProgress) {}
        fn tuning(&self, _: &TransferTuning) {}
    }
    let source = path.join("arrived.bin");
    fs::write(&source, b"local source").unwrap();
    let request = RemoteTransferRequest {
        remote_session_id: "loopback".into(),
        direction: "upload".into(),
        sources: vec![source.to_string_lossy().into_owned()],
        destination: "/".into(),
        conflict_action: "error".into(),
        operation_id: "ftps-concurrent-publish".into(),
        finished_sources: Default::default(),
        finished_files: Default::default(),
        stream_receipts: false,
        prepared_count: 0,
    };
    let outcome = transfer_entries(
        client.as_mut(),
        &request,
        &std::sync::atomic::AtomicBool::new(false),
        &Observer,
        &sumafile_transfer::policy::Policy::default,
    )
    .unwrap();
    assert_eq!(outcome.retry_sources, request.sources);
    assert!(
        outcome.items.iter().any(|item| item
            .error
            .as_deref()
            .is_some_and(|message| message.contains("destination changed"))),
        "{outcome:?}"
    );
    assert_eq!(
        fs::read(path.join("files/arrived.bin")).unwrap(),
        b"from another client"
    );
    assert_eq!(fs::read(source).unwrap(), b"local source");
    assert_eq!(
        fs::read_dir(path.join("files")).unwrap().count(),
        2,
        "leftover staging file"
    );
    client.disconnect().unwrap();
    assert_eq!(
        fs::read_to_string(path.join("sessions"))
            .unwrap()
            .lines()
            .count(),
        1
    );
}
