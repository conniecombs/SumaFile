use super::path::{
    extension_for_name, join_remote_path, normalize_remote_path, parent_remote_path,
    sibling_remote_path, system_time_to_rfc3339,
};
use super::provider::RemoteProvider;
use super::secrets::RemoteSecret;
use crate::models::{DirectoryListing, FileEntry};
use crate::models::{RemoteAuthKind, RemoteProfile, RemoteProtocol};
use std::io::{Read, Write};
use std::net::{SocketAddr, TcpStream, ToSocketAddrs};
use std::time::Duration;
use sumafile_transfer::reliability::Failure;
use suppaftp::list::{File as FtpListFile, ListParser, PosixPexQuery};
use suppaftp::{FtpStream, NativeTlsConnector, NativeTlsFtpStream};

const REMOTE_CONNECT_TIMEOUT: Duration = Duration::from_secs(15);

pub fn connect_typed(
    profile: &RemoteProfile,
    secret: Option<&RemoteSecret>,
) -> Result<Box<dyn RemoteProvider>, Failure> {
    connect_with_tls(profile, secret, suppaftp::native_tls::TlsConnector::new)
}

fn connect_with_tls(
    profile: &RemoteProfile,
    secret: Option<&RemoteSecret>,
    tls: impl FnOnce() -> Result<suppaftp::native_tls::TlsConnector, suppaftp::native_tls::Error>,
) -> Result<Box<dyn RemoteProvider>, Failure> {
    if profile.protocol == RemoteProtocol::Ftp && !profile.insecure_plain_ftp {
        return Err(Failure::new(
            "Confirm the unencrypted connection to use plain FTP",
            false,
        ));
    }

    let (username, password) =
        ftp_credentials(profile, secret).map_err(|msg| Failure::new(msg, false))?;
    let host = host_for_connection(&profile.host);
    let addresses = (host, profile.port).to_socket_addrs().map_err(|error| {
        let message = format!("Could not resolve {host}:{}: {error}", profile.port);
        let retryable = Failure::io("Resolve host", host, error).retryable();
        Failure::new(message, retryable)
    })?;
    let socket = connect_resolved(host, addresses, TcpStream::connect_timeout)?;
    let ipv6 = socket
        .peer_addr()
        .map_err(|e| Failure::io("FTP peer address", host, e))?
        .is_ipv6();
    // Configure the control socket before reading the greeting or negotiating TLS.
    // Data completion and cleanup commands must also stop on an unresponsive server.
    socket
        .set_read_timeout(Some(REMOTE_CONNECT_TIMEOUT))
        .map_err(|e| Failure::new(e.to_string(), false))?;
    socket
        .set_write_timeout(Some(REMOTE_CONNECT_TIMEOUT))
        .map_err(|e| Failure::new(e.to_string(), false))?;
    let client = match profile.protocol {
        RemoteProtocol::Ftp => {
            let mut stream = FtpStream::connect_with_stream(socket).map_err(|error| {
                let message = format!("FTP connection failed: {error}");
                let retryable = ftp_failure(error).retryable();
                Failure::new(message, retryable)
            })?;
            stream = stream.passive_stream_builder(connect_data_socket);
            if profile.passive_mode && ipv6 {
                stream.set_mode(suppaftp::types::Mode::ExtendedPassive);
            } else if profile.passive_mode {
                stream.set_passive_nat_workaround(true);
            } else {
                stream = stream.active_mode(REMOTE_CONNECT_TIMEOUT);
            }
            stream.login(&username, &password).map_err(|error| {
                let message = format!("FTP login failed: {error}");
                let retryable = ftp_failure(error).retryable();
                Failure::new(message, retryable)
            })?;
            stream
                .transfer_type(suppaftp::types::FileType::Binary)
                .map_err(|error| {
                    let message = format!("FTP binary mode setup failed: {error}");
                    let retryable = ftp_failure(error).retryable();
                    Failure::new(message, retryable)
                })?;
            FtpClient::Plain(stream)
        }
        RemoteProtocol::Ftps => {
            let mut stream = NativeTlsFtpStream::connect_with_stream(socket).map_err(|error| {
                let message = format!("FTPS connection failed: {error}");
                let retryable = ftp_failure(error).retryable();
                Failure::new(message, retryable)
            })?;
            stream = stream.passive_stream_builder(connect_data_socket);
            if profile.passive_mode && ipv6 {
                stream.set_mode(suppaftp::types::Mode::ExtendedPassive);
            } else if profile.passive_mode {
                stream.set_passive_nat_workaround(true);
            } else {
                stream = stream.active_mode(REMOTE_CONNECT_TIMEOUT);
            }
            let connector = tls()
                .map(NativeTlsConnector::from)
                .map_err(|error| Failure::new(format!("FTPS TLS setup failed: {error}"), false))?;
            let mut stream = stream.into_secure(connector, host).map_err(|error| {
                Failure::new(format!("FTPS TLS negotiation failed: {error}"), false)
            })?;
            stream.login(&username, &password).map_err(|error| {
                let message = format!("FTPS login failed: {error}");
                let retryable = ftp_failure(error).retryable();
                Failure::new(message, retryable)
            })?;
            stream
                .transfer_type(suppaftp::types::FileType::Binary)
                .map_err(|error| {
                    let message = format!("FTPS binary mode setup failed: {error}");
                    let retryable = ftp_failure(error).retryable();
                    Failure::new(message, retryable)
                })?;
            FtpClient::Tls(stream)
        }
        RemoteProtocol::Sftp => {
            return Err(Failure::new(
                "FTP adapter cannot connect SFTP profiles",
                false,
            ));
        }
    };

    Ok(Box::new(FtpRemoteProvider {
        client,
        mlst_supported: true,
        mlsd_supported: true,
        known: None,
    }))
}

struct FtpRemoteProvider {
    client: FtpClient,
    mlst_supported: bool,
    mlsd_supported: bool,
    /// The folder last listed to answer a stat; see [`KnownNames`].
    known: Option<KnownNames>,
}

/// The names one folder held when it was listed to answer a stat, kept up
/// with what this session has done there since.
///
/// A server says of a file that is not there only that the stat failed,
/// which it also says of one that may not be read; so the folder is listed
/// before a file is called absent. An upload asks that of every file it is
/// about to write, and each of those listings held every file written
/// before it: N files into one folder read about N×N/2 listing records.
///
/// Only "not there" is answered from here, and only for a short while. A
/// name that is here is listed again for what it is now. Publication
/// never relies on a cached negative result.
struct KnownNames {
    folder: String,
    names: std::collections::HashSet<String>,
    listed: std::time::Instant,
}

impl KnownNames {
    /// For how long a listing answers for names that are not in it.
    const KEPT_FOR: std::time::Duration = std::time::Duration::from_secs(30);

    fn of(folder: &str, entries: &[FileEntry], now: std::time::Instant) -> Self {
        Self {
            folder: folder.to_string(),
            names: entries.iter().map(|entry| entry.name.clone()).collect(),
            listed: now,
        }
    }

    /// Whether `path` is known not to be there at `now`.
    fn absent(&self, path: &str, now: std::time::Instant) -> bool {
        let Some(folder) = parent_remote_path(path) else {
            return false;
        };
        folder == self.folder
            && now.duration_since(self.listed) < Self::KEPT_FOR
            && !self.names.contains(&super::path::remote_file_name(path))
    }

    /// This session put `path` there, or took it away.
    fn note(&mut self, path: &str, there: bool) {
        if parent_remote_path(path).as_deref() != Some(self.folder.as_str()) {
            return;
        }
        let name = super::path::remote_file_name(path);
        if there {
            self.names.insert(name);
        } else {
            self.names.remove(&name);
        }
    }
}

fn connect_data_socket(address: SocketAddr) -> suppaftp::FtpResult<TcpStream> {
    let socket = TcpStream::connect_timeout(&address, REMOTE_CONNECT_TIMEOUT)
        .map_err(suppaftp::FtpError::ConnectionError)?;
    socket
        .set_read_timeout(Some(REMOTE_CONNECT_TIMEOUT))
        .map_err(suppaftp::FtpError::ConnectionError)?;
    socket
        .set_write_timeout(Some(REMOTE_CONNECT_TIMEOUT))
        .map_err(suppaftp::FtpError::ConnectionError)?;
    Ok(socket)
}

impl RemoteProvider for FtpRemoteProvider {
    fn list_matches_stat_precision(&self) -> bool {
        self.mlsd_supported || !self.mlst_supported
    }

    fn plan_upload(&mut self, path: &str) -> Result<Option<FileEntry>, String> {
        if self
            .known
            .as_ref()
            .is_some_and(|known| known.absent(path, std::time::Instant::now()))
        {
            return Ok(None);
        }
        self.stat(path)
    }

    fn publication_target(&mut self, path: &str) -> Result<Option<FileEntry>, String> {
        // A 550 response can also mean the server refused to describe an
        // existing file. The fallback listing must be newer than the upload,
        // including when MLST was supported earlier in this session.
        self.known = None;
        self.stat(path)
    }

    fn stat(&mut self, path: &str) -> Result<Option<FileEntry>, String> {
        let path = normalize_remote_path(path);
        if self.mlst_supported {
            match self.client.mlst(Some(&path)) {
                Ok(line) => {
                    let mut entry = parse_ftp_list_line(
                        &parent_remote_path(&path).unwrap_or_else(|| "/".into()),
                        // The line opens with a space (RFC 3659); a name
                        // may end with one.
                        line.trim_start().trim_end_matches(['\r', '\n']),
                    )?;
                    entry.path = path.clone();
                    entry.name = super::path::remote_file_name(&path);
                    return Ok(Some(entry));
                }
                Err(suppaftp::FtpError::UnexpectedResponse(response)) => {
                    match response.status as u32 {
                        500 | 501 | 502 | 504 => self.mlst_supported = false,
                        // 550 can mean missing OR permission denied. A successful
                        // parent listing is required before declaring it absent.
                        550 => {}
                        _ => return Err(format!("FTP stat failed for {path}: {response:?}")),
                    }
                }
                Err(error) => return Err(format!("FTP stat failed for {path}: {error}")),
            }
        }
        let parent = parent_remote_path(&path).ok_or("Remote path has no parent")?;
        let now = std::time::Instant::now();
        if self
            .known
            .as_ref()
            .is_some_and(|known| known.absent(&path, now))
        {
            return Ok(None);
        }
        let listing = self.list_directory(&parent)?;
        self.known = Some(KnownNames::of(&parent, &listing.entries, now));
        Ok(listing.entries.into_iter().find(|entry| entry.path == path))
    }

    fn list_directory(&mut self, path: &str) -> Result<DirectoryListing, String> {
        let path = normalize_remote_path(path);
        let lines = if self.mlsd_supported {
            match self.client.mlsd(Some(&path)) {
                Ok(lines) => lines,
                Err(suppaftp::FtpError::UnexpectedResponse(response))
                    if matches!(response.status as u32, 500 | 501 | 502 | 504) =>
                {
                    self.mlsd_supported = false;
                    self.client
                        .list(Some(&path))
                        .map_err(|error| format!("FTP list failed for {path}: {error}"))?
                }
                Err(error) => return Err(format!("FTP list failed for {path}: {error}")),
            }
        } else {
            self.client
                .list(Some(&path))
                .map_err(|error| format!("FTP list failed for {path}: {error}"))?
        };
        let entries = entries_from_list_lines(&path, &lines)?;

        Ok(DirectoryListing {
            parent: parent_remote_path(&path),
            path,
            entries,
            is_network: true,
        })
    }

    fn create_directory(&mut self, path: &str, name: &str) -> Result<FileEntry, String> {
        let target = join_remote_path(path, name);
        let made = self.client.mkdir(&target);
        self.changed(&[], &[&target], made)
            .map_err(|error| format!("FTP create directory failed for {target}: {error}"))?;
        Ok(basic_remote_entry(&target, true, 0))
    }

    fn rename_entry(&mut self, path: &str, new_name: &str) -> Result<FileEntry, String> {
        let source = normalize_remote_path(path);
        let target = sibling_remote_path(&source, new_name);
        let renamed = self.client.rename(&source, &target);
        self.changed(&[&source], &[&target], renamed)
            .map_err(|error| format!("FTP rename failed for {source}: {error}"))?;
        match self.find_entry(&target) {
            Ok(entry) => Ok(entry),
            Err(_) => Ok(basic_remote_entry(&target, false, 0)),
        }
    }

    fn rename_path(&mut self, path: &str, new_name: &str) -> Result<(), String> {
        let source = normalize_remote_path(path);
        let target = sibling_remote_path(&source, new_name);
        let renamed = self.client.rename(&source, &target);
        self.changed(&[&source], &[&target], renamed)
            .map_err(|error| format!("FTP rename failed for {source}: {error}"))
    }

    fn delete_entries(&mut self, paths: &[String]) -> Result<Vec<String>, String> {
        let mut deleted = Vec::new();
        for path in paths {
            let normalized = normalize_remote_path(path);
            // Whatever comes of it, what the folder holds is no longer what was listed.
            self.known = None;
            if let Err(file_error) = self.client.rm(&normalized) {
                self.client.rmdir(&normalized).map_err(|directory_error| {
                    format!(
                        "FTP delete failed for {normalized}: file delete failed ({file_error}); directory delete failed ({directory_error})"
                    )
                })?;
            }
            deleted.push(normalized);
        }
        Ok(deleted)
    }

    fn download(
        &mut self,
        path: &str,
        destination: &mut dyn Write,
    ) -> Result<u64, crate::provider::RemoteTransferError> {
        self.client
            .download(&normalize_remote_path(path), destination)
    }

    fn upload(
        &mut self,
        path: &str,
        source: &mut dyn Read,
    ) -> Result<u64, crate::provider::RemoteTransferError> {
        let path = normalize_remote_path(path);
        // There from now on, also when the upload fails part-way.
        if let Some(known) = self.known.as_mut() {
            known.note(&path, true);
        }
        self.client.upload(&path, source)
    }

    fn disconnect(&mut self) -> Result<(), String> {
        self.client
            .quit()
            .map_err(|error| format!("FTP disconnect failed: {error}"))
    }
}

impl FtpRemoteProvider {
    /// Keeps [`KnownNames`] up with a change this session asked for: `gone`
    /// are no longer there and `there` are. After a change that failed
    /// nothing is known of the folder any more.
    fn changed<T, E>(
        &mut self,
        gone: &[&str],
        there: &[&str],
        result: Result<T, E>,
    ) -> Result<T, E> {
        match (&result, self.known.as_mut()) {
            (Ok(_), Some(known)) => {
                for path in gone {
                    known.note(path, false);
                }
                for path in there {
                    known.note(path, true);
                }
            }
            (Err(_), _) => self.known = None,
            (Ok(_), None) => {}
        }
        result
    }

    fn find_entry(&mut self, path: &str) -> Result<FileEntry, String> {
        self.stat(path)?
            .ok_or_else(|| format!("FTP entry not found after operation: {path}"))
    }
}

enum FtpClient {
    Plain(FtpStream),
    Tls(NativeTlsFtpStream),
}

impl FtpClient {
    fn mlst(&mut self, path: Option<&str>) -> suppaftp::FtpResult<String> {
        match self {
            Self::Plain(stream) => stream.mlst(path),
            Self::Tls(stream) => stream.mlst(path),
        }
    }

    fn mlsd(&mut self, path: Option<&str>) -> suppaftp::FtpResult<Vec<String>> {
        match self {
            Self::Plain(stream) => stream.mlsd(path),
            Self::Tls(stream) => stream.mlsd(path),
        }
    }

    fn list(&mut self, path: Option<&str>) -> suppaftp::FtpResult<Vec<String>> {
        match self {
            Self::Plain(stream) => stream.list(path),
            Self::Tls(stream) => stream.list(path),
        }
    }

    fn mkdir(&mut self, path: &str) -> suppaftp::FtpResult<()> {
        match self {
            Self::Plain(stream) => stream.mkdir(path),
            Self::Tls(stream) => stream.mkdir(path),
        }
    }

    fn rename(&mut self, source: &str, target: &str) -> suppaftp::FtpResult<()> {
        match self {
            Self::Plain(stream) => stream.rename(source, target),
            Self::Tls(stream) => stream.rename(source, target),
        }
    }

    fn rm(&mut self, path: &str) -> suppaftp::FtpResult<()> {
        match self {
            Self::Plain(stream) => stream.rm(path),
            Self::Tls(stream) => stream.rm(path),
        }
    }

    fn rmdir(&mut self, path: &str) -> suppaftp::FtpResult<()> {
        match self {
            Self::Plain(stream) => stream.rmdir(path),
            Self::Tls(stream) => stream.rmdir(path),
        }
    }

    fn download(
        &mut self,
        path: &str,
        destination: &mut dyn Write,
    ) -> Result<u64, crate::provider::RemoteTransferError> {
        macro_rules! transfer {
            ($client:expr) => {{
                let mut stream = $client.retr_as_stream(path).map_err(ftp_failure)?;
                stream
                    .get_ref()
                    .get_ref()
                    .set_read_timeout(Some(REMOTE_CONNECT_TIMEOUT))
                    .map_err(|e| Failure::io("Configure remote data stream", path, e))?;
                match super::transfer::copy_stream(&mut stream, destination) {
                    Ok(count) => {
                        stream.finish().map_err(ftp_failure)?;
                        Ok(count)
                    }
                    Err(error) => {
                        let _ = $client.abort(stream);
                        Err(error)
                    }
                }
            }};
        }
        match self {
            Self::Plain(client) => transfer!(client),
            Self::Tls(client) => transfer!(client),
        }
    }

    fn upload(
        &mut self,
        path: &str,
        source: &mut dyn Read,
    ) -> Result<u64, crate::provider::RemoteTransferError> {
        macro_rules! transfer {
            ($client:expr) => {{
                let mut stream = $client.put_with_stream(path).map_err(ftp_failure)?;
                stream
                    .get_ref()
                    .get_ref()
                    .set_write_timeout(Some(REMOTE_CONNECT_TIMEOUT))
                    .map_err(|e| Failure::io("Configure remote data stream", path, e))?;
                match super::transfer::copy_stream(source, &mut stream) {
                    Ok(count) => {
                        stream.finish().map_err(ftp_failure)?;
                        Ok(count)
                    }
                    Err(error) => {
                        let _ = $client.abort(stream);
                        Err(error)
                    }
                }
            }};
        }
        match self {
            Self::Plain(client) => transfer!(client),
            Self::Tls(client) => transfer!(client),
        }
    }

    fn quit(&mut self) -> suppaftp::FtpResult<()> {
        match self {
            Self::Plain(stream) => stream.quit(),
            Self::Tls(stream) => stream.quit(),
        }
    }
}

/// A listing also establishes absence before a rename. Do not omit
/// unparsed entries or manufacture a filename from a server message.
fn entries_from_list_lines(parent: &str, lines: &[String]) -> Result<Vec<FileEntry>, String> {
    let mut entries = Vec::with_capacity(lines.len());
    for (index, line) in lines.iter().enumerate() {
        if line.trim().is_empty() || is_list_header(line) || is_pseudo_directory(line) {
            continue;
        }
        let row = index + 1;
        let mut entry = parse_ftp_list_line(parent, line).map_err(|error| {
            format!("Incomplete FTP listing for {parent} at row {row}. {error}")
        })?;
        if entry.name == "." || entry.name == ".." {
            continue;
        }
        // Some servers include an absolute name in a directory reply.
        // Accept it only if it identifies an immediate child of this folder.
        if entry.name.starts_with('/') {
            let prefix = format!("{}/", parent.trim_end_matches('/'));
            if let Some(child) = entry.name.strip_prefix(&prefix) {
                entry.name = child.to_owned();
                entry.path = join_remote_path(parent, &entry.name);
                entry.is_hidden = entry.name.starts_with('.');
            }
        }
        if entry.name.is_empty()
            || matches!(entry.name.as_str(), "." | "..")
            || entry.name.contains(['/', '\r', '\n', '\0'])
        {
            return Err(format!(
                "Unexpected FTP entry in {parent} at row {row}. Check the server's listing format."
            ));
        }
        entries.push(entry);
    }
    let mut seen = std::collections::HashSet::with_capacity(entries.len());
    if entries.iter().any(|e| !seen.insert(&e.name)) {
        return Err(format!("Duplicate names in the FTP listing for {parent}. Refresh the folder before continuing."));
    }
    Ok(entries)
}

fn is_list_header(line: &str) -> bool {
    let mut parts = line.split_ascii_whitespace();
    parts
        .next()
        .is_some_and(|word| word.eq_ignore_ascii_case("total"))
        && parts
            .next()
            .is_some_and(|number| number.parse::<u64>().is_ok())
        && parts.next().is_none()
}

fn is_pseudo_directory(line: &str) -> bool {
    line.split_once(' ').is_some_and(|(facts, _)| {
        facts.split(';').any(|fact| {
            fact.eq_ignore_ascii_case("type=cdir") || fact.eq_ignore_ascii_case("type=pdir")
        })
    })
}

fn parse_ftp_list_line(parent_path: &str, line: &str) -> Result<FileEntry, String> {
    // The generic parser treats arbitrary lines as fact-free MLSD records.
    // Distinguish structured facts from POSIX and DOS listings first.
    let facts = line
        .split_once(' ')
        .is_some_and(|(fields, _)| fields.ends_with(';') && fields.contains('='));
    let file = if facts {
        ListParser::parse_mlsd(line)
    } else {
        ListParser::parse_posix(line).or_else(|_| ListParser::parse_dos(line))
    }
    .map_err(|error| format!("Unrecognized FTP entry ({error})."))?;
    let name = file.name().to_string();
    let is_dir = file.is_directory();
    let is_symlink = file.is_symlink();
    let symlink_target = file
        .symlink()
        .map(|target| target.to_string_lossy().to_string());

    Ok(FileEntry {
        path: join_remote_path(parent_path, &name),
        extension: extension_for_name(&name, is_dir),
        is_hidden: name.starts_with('.'),
        is_system: false,
        size: file.size() as u64,
        modified: system_time_to_rfc3339(file.modified()),
        permissions: Some(ftp_permissions(&file)),
        symlink_target,
        git_status: None,
        name,
        is_dir,
        is_symlink,
    })
}

fn ftp_credentials(
    profile: &RemoteProfile,
    secret: Option<&RemoteSecret>,
) -> Result<(String, String), String> {
    match profile.auth_kind {
        RemoteAuthKind::Anonymous => {
            let username = if profile.username.trim().is_empty() {
                "anonymous".to_string()
            } else {
                profile.username.trim().to_string()
            };
            Ok((username, "anonymous@".to_string()))
        }
        RemoteAuthKind::Password => match secret {
            Some(RemoteSecret::Password(password)) if !password.is_empty() => {
                Ok((profile.username.clone(), password.clone()))
            }
            _ => Err(format!(
                "{} password authentication requires a saved or supplied password",
                profile.protocol.as_str()
            )),
        },
        RemoteAuthKind::PrivateKey | RemoteAuthKind::Agent => Err(format!(
            "{} supports password or anonymous authentication in this adapter",
            profile.protocol.as_str()
        )),
    }
}

fn host_for_connection(host: &str) -> &str {
    // A host copied from a URL can still have square brackets. Only
    // unwrap a literal IPv6 address, leaving DNS names and errors alone.
    host.strip_prefix('[')
        .and_then(|s| s.strip_suffix(']'))
        .filter(|s| s.parse::<std::net::Ipv6Addr>().is_ok())
        .unwrap_or(host)
}

/// Resolution can return both IPv6 and IPv4 even when the server only
/// listens on one. Share the TCP deadline between distinct addresses.
/// Once one accepts, TLS and login belong to that connection alone.
fn connect_resolved(
    host: &str,
    addresses: impl IntoIterator<Item = SocketAddr>,
    mut dial: impl FnMut(&SocketAddr, Duration) -> std::io::Result<TcpStream>,
) -> Result<TcpStream, Failure> {
    let mut seen = std::collections::HashSet::new();
    let addresses: Vec<_> = addresses
        .into_iter()
        .filter(|addr| seen.insert(*addr))
        .collect();
    let start = std::time::Instant::now();
    let mut retryable = false;
    let mut last_error = None;
    for (index, address) in addresses.iter().enumerate() {
        let remaining = REMOTE_CONNECT_TIMEOUT.saturating_sub(start.elapsed());
        if remaining.is_zero() {
            return Err(Failure::new(
                format!("FTP connection to {host} timed out"),
                true,
            ));
        }
        let allowance =
            (remaining / (addresses.len() - index) as u32).max(Duration::from_millis(1));
        match dial(address, allowance) {
            Ok(socket) => return Ok(socket),
            Err(error) => {
                last_error = Some(format!("FTP connection to {host} failed: {error}"));
                retryable |= Failure::io("FTP connection", host, error).retryable();
            }
        }
    }
    Err(Failure::new(
        last_error.unwrap_or_else(|| format!("Could not resolve {host}")),
        retryable,
    ))
}

fn basic_remote_entry(path: &str, is_dir: bool, size: u64) -> FileEntry {
    let normalized = normalize_remote_path(path);
    let name = super::path::remote_file_name(&normalized);
    FileEntry {
        extension: extension_for_name(&name, is_dir),
        is_hidden: name.starts_with('.'),
        is_system: false,
        is_symlink: false,
        modified: chrono::Utc::now().to_rfc3339(),
        name,
        path: normalized,
        permissions: None,
        size,
        symlink_target: None,
        git_status: None,
        is_dir,
    }
}

fn ftp_permissions(file: &FtpListFile) -> String {
    let mut permissions = String::with_capacity(9);
    for query in [
        PosixPexQuery::Owner,
        PosixPexQuery::Group,
        PosixPexQuery::Others,
    ] {
        permissions.push(if file.can_read(query) { 'r' } else { '-' });
        permissions.push(if file.can_write(query) { 'w' } else { '-' });
        permissions.push(if file.can_execute(query) { 'x' } else { '-' });
    }
    permissions
}

fn ftp_failure(error: suppaftp::FtpError) -> Failure {
    match error {
        suppaftp::FtpError::ConnectionError(error) => {
            Failure::io("FTP connection", "data stream", error)
        }
        suppaftp::FtpError::UnexpectedResponse(response) => {
            let code = response.status as u32;
            Failure::new(
                format!("FTP response: {response}"),
                (400..500).contains(&code) && code != 430,
            )
        }
        error => Failure::new(error.to_string(), false),
    }
}

#[cfg(test)]
mod connection_tests;

#[cfg(test)]
mod known_names_tests {
    use super::{basic_remote_entry, KnownNames};
    use std::time::{Duration, Instant};

    fn listed(now: Instant) -> KnownNames {
        KnownNames::of(
            "/up",
            &[
                basic_remote_entry("/up/a.bin", false, 1),
                basic_remote_entry("/up/sub", true, 0),
            ],
            now,
        )
    }

    /// A file that was not in the folder's listing is not there, without
    /// the folder being listed again for every file of an upload.
    #[test]
    fn a_name_the_listing_did_not_hold_is_absent_for_a_while() {
        let now = Instant::now();
        let known = listed(now);

        assert!(known.absent("/up/new.bin", now));
        assert!(known.absent("/up/new.bin", now + Duration::from_secs(29)));
        // A name that is there is never answered from here: it is listed
        // again for what it is now.
        assert!(!known.absent("/up/a.bin", now));
        assert!(!known.absent("/up/sub", now));
        // Another folder, and a listing that has grown old, answer nothing.
        assert!(!known.absent("/elsewhere/new.bin", now));
        assert!(!known.absent("/up/sub/new.bin", now));
        assert!(!known.absent("/up/new.bin", now + KnownNames::KEPT_FOR));
    }

    /// What this session wrote or removed there is kept up with.
    #[test]
    fn what_the_session_did_in_the_folder_is_kept_up_with() {
        let now = Instant::now();
        let mut known = listed(now);

        // An upload under a temporary name, then its final name.
        known.note("/up/.new.bin.part", true);
        assert!(!known.absent("/up/.new.bin.part", now));
        known.note("/up/.new.bin.part", false);
        known.note("/up/new.bin", true);
        assert!(known.absent("/up/.new.bin.part", now));
        assert!(!known.absent("/up/new.bin", now));

        known.note("/up/a.bin", false);
        assert!(known.absent("/up/a.bin", now));
        // A change in another folder says nothing about this one.
        known.note("/elsewhere/b.bin", true);
        assert!(known.absent("/up/b.bin", now));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ftp_and_ftps_retry_temporary_responses_but_not_auth_or_permission_failures() {
        for (code, retryable) in [
            (426, true),
            (451, true),
            (452, true),
            (430, false),
            (530, false),
            (550, false),
        ] {
            let error = ftp_failure(suppaftp::FtpError::UnexpectedResponse(
                suppaftp::types::Response {
                    status: suppaftp::Status::from(code),
                    body: b"test response".to_vec(),
                },
            ));
            assert_eq!(error.retryable(), retryable, "{code}");
        }
    }

    #[test]
    fn streams_binary_data_and_checks_server_completion_over_ftp() {
        use std::io::{BufRead, BufReader, Cursor};
        use std::net::TcpListener;

        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let address = listener.local_addr().unwrap();
        let server = std::thread::spawn(move || {
            let (mut control, _) = listener.accept().unwrap();
            control
                .set_read_timeout(Some(Duration::from_secs(5)))
                .unwrap();
            control
                .set_write_timeout(Some(Duration::from_secs(5)))
                .unwrap();
            let mut reader = BufReader::new(control.try_clone().unwrap());
            control.write_all(b"220 Local transfer test\r\n").unwrap();
            let mut passive = None;
            let mut uploaded = Vec::new();
            loop {
                let mut line = String::new();
                if reader.read_line(&mut line).unwrap() == 0 {
                    break;
                }
                let (command, argument) = line
                    .trim_end()
                    .split_once(' ')
                    .unwrap_or((line.trim_end(), ""));
                match command {
                    "USER" => control.write_all(b"230 Logged in\r\n").unwrap(),
                    "TYPE" => control.write_all(b"200 Binary mode\r\n").unwrap(),
                    "PASV" => {
                        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
                        let port = listener.local_addr().unwrap().port();
                        write!(
                            control,
                            "227 Entering Passive Mode (127,0,0,1,{},{})\r\n",
                            port / 256,
                            port % 256
                        )
                        .unwrap();
                        passive = Some(listener);
                    }
                    "STOR" | "RETR" => {
                        control
                            .write_all(b"150 Opening data connection\r\n")
                            .unwrap();
                        let (mut data, _) = passive.take().unwrap().accept().unwrap();
                        data.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
                        data.set_write_timeout(Some(Duration::from_secs(5)))
                            .unwrap();
                        if command == "STOR" {
                            uploaded.clear();
                            data.read_to_end(&mut uploaded).unwrap();
                        } else {
                            data.write_all(&uploaded).unwrap();
                        }
                        drop(data);
                        control
                            .write_all(if argument == "/rejected" {
                                b"426 Transfer failed\r\n"
                            } else {
                                b"226 Transfer complete\r\n"
                            })
                            .unwrap();
                    }
                    "QUIT" => {
                        control.write_all(b"221 Goodbye\r\n").unwrap();
                        break;
                    }
                    _ => panic!("Unexpected FTP command: {line}"),
                }
            }
        });
        let socket = connect_data_socket(address).unwrap();
        let mut stream = FtpStream::connect_with_stream(socket)
            .unwrap()
            .passive_stream_builder(connect_data_socket);
        stream.login("test", "test").unwrap();
        let mut client = FtpClient::Plain(stream);
        let bytes: Vec<u8> = (0..super::super::transfer::TRANSFER_BUFFER_SIZE * 19 + 7)
            .map(|index| (index % 256) as u8)
            .collect();
        assert_eq!(
            client.upload("/data", &mut Cursor::new(&bytes)).unwrap(),
            bytes.len() as u64
        );
        let mut downloaded = Vec::new();
        assert_eq!(
            client.download("/data", &mut downloaded).unwrap(),
            bytes.len() as u64
        );
        assert_eq!(downloaded, bytes);
        // A successful data copy is insufficient when the server rejects completion.
        assert!(client.download("/rejected", &mut std::io::sink()).is_err());
        assert!(client
            .upload("/rejected", &mut Cursor::new(&bytes))
            .is_err());
        client.quit().unwrap();
        server.join().unwrap();
    }

    #[test]
    fn parses_posix_ftp_list_entries_into_file_entries() {
        let entry = parse_ftp_list_line(
            "/var/www",
            "-rw-r--r-- 1 deploy staff 123 Sep 21 12:35 app.tar.gz",
        )
        .expect("parse file");

        assert_eq!(entry.name, "app.tar.gz");
        assert_eq!(entry.path, "/var/www/app.tar.gz");
        assert!(!entry.is_dir);
        assert_eq!(entry.size, 123);
        assert_eq!(entry.extension, "gz");
        assert!(!entry.modified.is_empty());
    }

    #[test]
    fn parses_mlsd_directories_and_hidden_entries() {
        let entry = parse_ftp_list_line("/var/www", "type=dir;modify=20260921123456; .well-known")
            .expect("parse directory");

        assert_eq!(entry.name, ".well-known");
        assert_eq!(entry.path, "/var/www/.well-known");
        assert!(entry.is_dir);
        assert!(entry.is_hidden);
        assert_eq!(entry.extension, "");
    }
}

#[cfg(test)]
mod listing_tests {
    use super::entries_from_list_lines;

    #[test]
    fn unknown_lines_cannot_hide_an_existing_target() {
        for invalid in [
            "file listing temporarily unavailable",
            "type=file;size=unknown; report.txt",
            "type=file;size=3; ../report.txt",
            "type=file;size=3; /other/report.txt",
            "type=file;size=3; /var/sub/report.txt",
            "type=file;size=3; ",
            "type=file;size=3; notes.txt",
        ] {
            let lines = ["type=file;size=1; notes.txt".into(), invalid.to_owned()];
            assert!(
                entries_from_list_lines("/var", &lines).is_err(),
                "{invalid:?}"
            );
        }
    }

    #[test]
    fn recognizes_headers_directory_facts_and_absolute_children() {
        let lines = [
            "total 120".into(),
            "type=cdir; /var".into(),
            "Type=Pdir; /".into(),
            "type=file;size=5; /var/.notes.txt".into(),
            "type=file;size=10;  draft; notes.txt ".into(),
        ];
        let entries = entries_from_list_lines("/var", &lines).unwrap();
        assert_eq!(entries.len(), 2);
        assert!(entries[0].is_hidden);
        assert_eq!(entries[0].name, ".notes.txt");
        assert_eq!(entries[0].path, "/var/.notes.txt");
        assert_eq!(entries[1].name, " draft; notes.txt ");
    }

    #[test]
    fn dot_entries_are_filtered_from_listings() {
        let lines = vec![
            "drwxr-xr-x   2 user group     4096 Jan 01 12:00 .".to_string(),
            "drwxr-xr-x   2 user group     4096 Jan 01 12:00 ..".to_string(),
            "-rw-r--r--   1 user group        5 Jan 01 12:00 notes.txt".to_string(),
            "drwxr-xr-x   2 user group     4096 Jan 01 12:00 sub".to_string(),
        ];
        let entries = entries_from_list_lines("/var", &lines).unwrap();
        let names: Vec<&str> = entries.iter().map(|entry| entry.name.as_str()).collect();
        assert_eq!(names, vec!["notes.txt", "sub"]);
        assert_eq!(entries[0].path, "/var/notes.txt");
    }
}
