//! Receipt for one newly created, non-resumable copy on a mounted cloud
//! folder. The verified data still travels through a sibling staging file.
use super::{append_line, open_locked, open_staged, FolderRecords, Home, Intent, StagingLease};
use crate::policy::Policy;
use crate::staging::{fnv1a_64, staging_path_for};
use std::path::Path;

impl FolderRecords {
    /// The caller must publish exclusively, with no replacement or source
    /// removal. Never fall back to a destination journal on a local error.
    pub fn begin_cloud_copy(
        &self,
        source: &str,
        destination: &Path,
        policy: &Policy,
    ) -> Result<StagingLease, String> {
        if !policy.is_mounted_cloud(destination)
            || policy.inplace
            || policy.verify_contents != Some(true)
            || !policy.flush_on_close
        {
            return Err("Expected a verified staged copy to a mounted cloud folder".into());
        }
        let list = self
            .list
            .as_ref()
            .ok_or("Cloud copy needs a local transfer list")?;
        if list.path().file_stem().and_then(|stem| stem.to_str()) != Some(&self.operation) {
            return Err("Cloud copy belongs to a different transfer list".into());
        }
        // An older reader may delete an unjournaled partial if the name
        // matches its pass ID. ':' cannot occur in an ordinary list ID.
        let staged = staging_path_for(destination, &format!("cloud:{}", self.operation))?;
        self.enter(staged.parent().ok_or("Missing cloud destination folder")?);
        let directory = list.cloud_directory(policy)?;
        let key = fnv1a_64(&[staged.as_os_str().as_encoded_bytes()]);
        let path = directory.join(format!("{key:016x}.jsonl"));
        let mut file = open_locked(&path, true)?;

        // Write intent first. A disconnect during creation can lose the
        // reply before we have any staging identity. Keep the local evidence
        // even then. Neither this line nor a path authorizes remote cleanup.
        let intent = serde_json::json!({
            "cloud_copy": 1, "source": source, "destination": destination, "staged": staged
        });
        let claim = || {
            append_line(&mut file, &path, intent.to_string().as_bytes())?;
            let stage = open_staged(&staged, false, true, false, false).map_err(|error| {
                format!("Create cloud staging file [{}]: {error}", staged.display())
            })?;
            let mut lease = StagingLease::prepare_lease(
                source,
                destination,
                &staged,
                Home::Own { path, file },
                Some(stage),
                Intent::default(),
                None,
            )?
            .in_list(Some(list.clone()));
            lease.persist()?;
            Ok(lease)
        };
        claim().inspect_err(|_| list.left_behind())
    }
}
