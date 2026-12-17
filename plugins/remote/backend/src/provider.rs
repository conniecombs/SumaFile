use super::secrets::RemoteSecret;
use crate::models::{DirectoryListing, FileEntry};
use crate::models::{RemoteProfile, RemoteProtocol};
use std::io::{Read, Write};
pub use sumafile_transfer::reliability::Failure as RemoteTransferError;

pub trait RemoteProvider: Send {
    fn transfer_buffer_bytes(&self) -> usize {
        super::transfer::TRANSFER_BUFFER_SIZE
    }

    /// True when `list_directory` entries carry the same modification-time
    /// precision and timezone as `stat`, so downloads can trust `source_entry`
    /// without issuing an extra baseline `stat` round-trip.
    fn list_matches_stat_precision(&self) -> bool {
        true
    }

    fn list_directory(&mut self, path: &str) -> Result<DirectoryListing, String>;

    /// Inspect one entry without following links. Providers with a stat command
    /// override this fallback to avoid repeatedly listing large parent folders.
    fn stat(&mut self, path: &str) -> Result<Option<FileEntry>, String> {
        let path = super::path::normalize_remote_path(path);
        let parent = super::path::parent_remote_path(&path)
            .ok_or("A server root cannot be transferred as a file")?;
        let name = super::path::remote_file_name(&path);
        Ok(self
            .list_directory(&parent)?
            .entries
            .into_iter()
            .find(|entry| entry.name == name))
    }

    /// Plan a likely upload name. A provider can use a recent negative
    /// listing here because publication checks the target again.
    fn plan_upload(&mut self, path: &str) -> Result<Option<FileEntry>, String> {
        self.stat(path)
    }

    /// Check the actual name again after the file has streamed.
    fn publication_target(&mut self, path: &str) -> Result<Option<FileEntry>, String> {
        self.stat(path)
    }

    fn create_directory(&mut self, path: &str, name: &str) -> Result<FileEntry, String>;

    fn rename_entry(&mut self, path: &str, new_name: &str) -> Result<FileEntry, String>;

    /// Rename without requiring a post-rename `stat` round-trip when the caller
    /// does not need the resulting `FileEntry` (e.g. staging promotion).
    fn rename_path(&mut self, path: &str, new_name: &str) -> Result<(), String> {
        self.rename_entry(path, new_name).map(|_| ())
    }

    fn delete_entries(&mut self, paths: &[String]) -> Result<Vec<String>, String>;

    fn download(
        &mut self,
        path: &str,
        destination: &mut dyn Write,
    ) -> Result<u64, crate::provider::RemoteTransferError>;

    fn upload(
        &mut self,
        path: &str,
        source: &mut dyn Read,
    ) -> Result<u64, crate::provider::RemoteTransferError>;

    fn reconnect(&mut self) -> Result<(), crate::provider::RemoteTransferError> {
        Ok(())
    }

    fn disconnect(&mut self) -> Result<(), String> {
        Ok(())
    }
}

pub trait RemoteProviderFactory: Send + Sync {
    fn connect(
        &self,
        profile: &RemoteProfile,
        secret: Option<&RemoteSecret>,
    ) -> Result<Box<dyn RemoteProvider>, String>;
}

pub struct DefaultRemoteProviderFactory;

impl RemoteProviderFactory for DefaultRemoteProviderFactory {
    fn connect(
        &self,
        profile: &RemoteProfile,
        secret: Option<&RemoteSecret>,
    ) -> Result<Box<dyn RemoteProvider>, String> {
        let inner = connect_raw_typed(profile, secret).map_err(String::from)?;
        Ok(Box::new(ReconnectingProvider {
            inner,
            profile: profile.clone(),
            secret: secret.cloned(),
            coarse_lists: false,
        }))
    }
}

// Credentials stay in memory with the session. Reconnect always repeats the original
// TLS certificate / SSH host-key verification; it never downgrades the protocol.
struct ReconnectingProvider {
    inner: Box<dyn RemoteProvider>,
    profile: RemoteProfile,
    secret: Option<RemoteSecret>,
    coarse_lists: bool,
}

impl ReconnectingProvider {
    /// Puts `fresh` in place of the connection that was lost. What that one
    /// had learned of the server's listings holds for the new one, which
    /// starts out believing they are exact: after a reconnect in the middle
    /// of a folder download, the coarse times of a listing read before were
    /// compared with exact ones, and every file left was refused as changed.
    fn replace_connection(&mut self, fresh: Box<dyn RemoteProvider>) {
        if !self.inner.list_matches_stat_precision() {
            self.coarse_lists = true;
        }
        self.inner = fresh;
    }
}
fn connect_raw_typed(
    profile: &RemoteProfile,
    secret: Option<&RemoteSecret>,
) -> Result<Box<dyn RemoteProvider>, RemoteTransferError> {
    match profile.protocol {
        RemoteProtocol::Sftp => crate::sftp::connect_typed(profile, secret),
        RemoteProtocol::Ftp | RemoteProtocol::Ftps => crate::ftp::connect_typed(profile, secret),
    }
}
impl RemoteProvider for ReconnectingProvider {
    fn transfer_buffer_bytes(&self) -> usize {
        self.inner.transfer_buffer_bytes()
    }
    fn list_matches_stat_precision(&self) -> bool {
        !self.coarse_lists && self.inner.list_matches_stat_precision()
    }
    fn stat(&mut self, path: &str) -> Result<Option<FileEntry>, String> {
        self.inner.stat(path)
    }
    fn plan_upload(&mut self, path: &str) -> Result<Option<FileEntry>, String> {
        self.inner.plan_upload(path)
    }
    fn publication_target(&mut self, path: &str) -> Result<Option<FileEntry>, String> {
        self.inner.publication_target(path)
    }
    fn list_directory(&mut self, path: &str) -> Result<DirectoryListing, String> {
        self.inner.list_directory(path)
    }
    fn create_directory(&mut self, path: &str, name: &str) -> Result<FileEntry, String> {
        self.inner.create_directory(path, name)
    }
    fn rename_entry(&mut self, path: &str, name: &str) -> Result<FileEntry, String> {
        self.inner.rename_entry(path, name)
    }
    fn rename_path(&mut self, path: &str, name: &str) -> Result<(), String> {
        self.inner.rename_path(path, name)
    }
    fn delete_entries(&mut self, paths: &[String]) -> Result<Vec<String>, String> {
        self.inner.delete_entries(paths)
    }
    fn download(
        &mut self,
        path: &str,
        destination: &mut dyn Write,
    ) -> Result<u64, RemoteTransferError> {
        self.inner.download(path, destination)
    }
    fn upload(&mut self, path: &str, source: &mut dyn Read) -> Result<u64, RemoteTransferError> {
        self.inner.upload(path, source)
    }
    fn reconnect(&mut self) -> Result<(), RemoteTransferError> {
        let fresh = connect_raw_typed(&self.profile, self.secret.as_ref())?;
        self.replace_connection(fresh);
        Ok(())
    }
    fn disconnect(&mut self) -> Result<(), String> {
        self.inner.disconnect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A connection that only says how exact its listings' times are.
    struct Lists(bool);

    impl RemoteProvider for Lists {
        fn list_matches_stat_precision(&self) -> bool {
            self.0
        }
        fn list_directory(&mut self, _: &str) -> Result<DirectoryListing, String> {
            Err("not listed".into())
        }
        fn create_directory(&mut self, _: &str, _: &str) -> Result<FileEntry, String> {
            Err("not created".into())
        }
        fn rename_entry(&mut self, _: &str, _: &str) -> Result<FileEntry, String> {
            Err("not renamed".into())
        }
        fn delete_entries(&mut self, _: &[String]) -> Result<Vec<String>, String> {
            Err("not deleted".into())
        }
        fn download(&mut self, _: &str, _: &mut dyn Write) -> Result<u64, RemoteTransferError> {
            Err(RemoteTransferError::new("not downloaded", false))
        }
        fn upload(&mut self, _: &str, _: &mut dyn Read) -> Result<u64, RemoteTransferError> {
            Err(RemoteTransferError::new("not uploaded", false))
        }
    }

    /// What a connection learned of the server's listings holds for the one
    /// that replaces it. A new connection starts out believing its listings
    /// are exact; after a reconnect in the middle of a folder download, the
    /// coarse times of the listing read before were compared with exact ones,
    /// and every file left was refused as "changed during download".
    #[test]
    fn a_reconnect_keeps_what_was_learned_of_the_servers_listings() {
        let profile = RemoteProfile {
            id: "p".into(),
            name: "p".into(),
            protocol: RemoteProtocol::Ftp,
            host: "h".into(),
            port: 21,
            username: "u".into(),
            root_path: "/".into(),
            auth_kind: crate::models::RemoteAuthKind::Password,
            insecure_plain_ftp: true,
            passive_mode: true,
            credential_target: None,
            private_key_path: None,
            trusted_host_fingerprint: None,
        };
        let mut provider = ReconnectingProvider {
            inner: Box::new(Lists(false)),
            profile,
            secret: None,
            coarse_lists: false,
        };
        assert!(!provider.list_matches_stat_precision());

        provider.replace_connection(Box::new(Lists(true)));

        assert!(!provider.list_matches_stat_precision());
    }
}
