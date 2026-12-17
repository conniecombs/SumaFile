//! A private, one-file FTP fixture. No filesystem paths or external server.
use std::io::{BufRead, BufReader, Cursor, Read, Write};
use std::net::{TcpListener, TcpStream};
use std::time::Duration;
use sumafile_remote_backend::models::{RemoteAuthKind, RemoteProfile, RemoteProtocol};

fn serve(mut control: TcpStream, incomplete: bool) -> Vec<u8> {
    let timeout = Some(Duration::from_secs(10));
    control.set_read_timeout(timeout).unwrap();
    let reader = BufReader::new(control.try_clone().unwrap());
    let mut uploaded = Vec::new();
    let mut passive = None;
    let mut transferred = false;
    control.write_all(b"220 fixture\r\n").unwrap();
    for line in reader.lines() {
        let line = line.unwrap();
        let verb = line.split_whitespace().next().unwrap();
        let response = match verb {
            "USER" => "331 Password",
            "PASS" => "230 Welcome",
            "TYPE" => "200 Binary",
            "PASV" => {
                let socket = TcpListener::bind(("127.0.0.1", 0)).unwrap();
                let port = socket.local_addr().unwrap().port();
                write!(
                    control,
                    "227 Entering Passive Mode (127,0,0,1,{},{})\r\n",
                    port / 256,
                    port % 256
                )
                .unwrap();
                passive = Some(socket);
                continue;
            }
            "STOR" | "RETR" => {
                assert!(line.ends_with("/data.bin"));
                control.write_all(b"150 Data\r\n").unwrap();
                let (mut data, _) = passive.take().unwrap().accept().unwrap();
                data.set_read_timeout(timeout).unwrap();
                data.set_write_timeout(timeout).unwrap();
                if verb == "STOR" {
                    data.read_to_end(&mut uploaded).unwrap();
                } else {
                    if incomplete {
                        data.write_all(&uploaded[..123]).unwrap();
                        drop(data);
                        control.write_all(b"426 Data connection lost\r\n").unwrap();
                        return uploaded;
                    }
                    data.write_all(&uploaded).unwrap();
                    transferred = true;
                }
                drop(data);
                "226 Done"
            }
            "QUIT" => {
                control.write_all(b"221 Bye\r\n").unwrap();
                break;
            }
            _ => panic!("unexpected FTP verb {verb}"),
        };
        write!(control, "{response}\r\n").unwrap();
    }
    assert!(transferred);
    uploaded
}

#[test]
fn binary_round_trip_and_truncated_ftp_download() {
    for incomplete in [false, true] {
        let listener = TcpListener::bind(("127.0.0.1", 0)).unwrap();
        let profile = RemoteProfile {
            id: "test".into(),
            name: "loopback".into(),
            host: "127.0.0.1".into(),
            port: listener.local_addr().unwrap().port(),
            protocol: RemoteProtocol::Ftp,
            auth_kind: RemoteAuthKind::Anonymous,
            username: "anonymous".into(),
            root_path: "/".into(),
            insecure_plain_ftp: true,
            passive_mode: true,
            credential_target: None,
            private_key_path: None,
            trusted_host_fingerprint: None,
        };
        let server = std::thread::spawn(move || serve(listener.accept().unwrap().0, incomplete));
        let mut client = sumafile_remote_backend::ftp::connect_typed(&profile, None).unwrap();
        let data: Vec<u8> = (0..131_077).map(|i| (i % 251) as u8).collect();
        assert_eq!(
            client.upload("/data.bin", &mut Cursor::new(&data)).unwrap(),
            data.len() as u64
        );
        let mut output = Vec::new();
        let download = client.download("/data.bin", &mut output);
        if incomplete {
            assert!(download.is_err());
            assert_ne!(output, data);
        } else {
            assert_eq!(download.unwrap(), data.len() as u64);
            assert_eq!(output, data);
            client.disconnect().unwrap();
        }
        assert_eq!(server.join().unwrap(), data);
    }
}
