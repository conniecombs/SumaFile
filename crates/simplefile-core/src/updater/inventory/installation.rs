//! The old registration and generated uninstaller must survive the checked
//! replacement intact until NSIS has verified the newly written files.
use super::{files, hex_encode, invalid, signed, Layout, Pinned, Trial, COMPONENTS, PENDING};
use sha2::{Digest, Sha256};
use std::fs::File;
use std::io;
use std::path::Path;
use sumafile_transfer::staging::open_file_identity;

#[derive(Clone, Copy)]
pub(in crate::updater) enum Phase {
    Original,
    Replaced,
}

#[derive(Clone, Copy)]
pub(in crate::updater) enum Admission {
    Current,
    Pending,
}

pub(in crate::updater) struct Installation<'a> {
    ancestors: Vec<File>,
    pins: Pinned<'a>,
    manifest: Vec<u8>,
    choices: [bool; 6],
    uninstaller: [u8; 32],
}

impl<'a> Installation<'a> {
    pub(in crate::updater) fn open(
        root: &'a Path,
        version: &str,
        choices: [bool; 6],
        key: &str,
        admission: Admission,
    ) -> io::Result<Self> {
        let ancestors = files::hold_root(root)?;
        let (mut pins, manifest) = signed(root, version, choices, key)?;
        // NSIS generates its uninstaller after packaging. It is not publisher
        // evidence. Bind its bytes to the handoff without executing it.
        let uninstall = pins.read("uninstall.exe", 16 * 1024 * 1024)?;
        // Only the maintenance checks accept the marker. Pinning it as
        // a directory also makes exact membership require it to be empty.
        if matches!(admission, Admission::Pending) {
            let marker = root.join(PENDING);
            let pin = files::hold_folder(&marker)?;
            pins.dirs.insert(marker, pin);
        }
        pins.check_members(Layout::Installed)?;
        Ok(Self {
            ancestors,
            pins,
            manifest,
            choices,
            uninstaller: Sha256::digest(uninstall).into(),
        })
    }

    pub(in crate::updater) fn verify_membership(&self) -> io::Result<()> {
        self.pins.check_members(Layout::Installed)
    }

    pub(in crate::updater) fn matches_trial(&self, trial: &Trial<'_>) -> bool {
        self.manifest == trial.manifest
    }

    fn bind_root(&self, digest: &mut Sha256) -> io::Result<()> {
        let id = self
            .ancestors
            .last()
            .and_then(open_file_identity)
            .ok_or_else(invalid)?;
        digest.update(self.pins.root.as_os_str().as_encoded_bytes());
        digest.update([0]);
        digest.update(id.0.to_le_bytes());
        digest.update(id.1.to_le_bytes());
        digest.update(self.choices.map(u8::from));
        Ok(())
    }

    pub(in crate::updater) fn source_proof(&self) -> io::Result<String> {
        let mut binding = Sha256::new();
        binding.update(b"SumaFile.Setup.Source.v1\0");
        self.bind_root(&mut binding)?;
        binding.update(Sha256::digest(&self.manifest));
        binding.update(self.uninstaller);
        self.pins.bind_identities(&mut binding, &[])?;
        Ok(hex_encode(binding.finalize()))
    }

    /// Bind the installed selection across the registration write. Setup
    /// regenerates uninstall.exe here, so neither authorize nor run it.
    pub(in crate::updater) fn activation_proof(&self) -> io::Result<String> {
        let mut binding = Sha256::new();
        binding.update(b"SumaFile.Setup.Activation.v1\0");
        self.bind_root(&mut binding)?;
        binding.update(Sha256::digest(&self.manifest));
        // The empty maintenance directory must be gone at ordinary launch.
        self.pins.bind_identities(
            &mut binding,
            &[
                self.pins.root.join("uninstall.exe"),
                self.pins.root.join(PENDING),
            ],
        )?;
        Ok(hex_encode(binding.finalize()))
    }

    /// Compare against the private host extracted from this Setup. The signed
    /// manifest covers the optional components even though the private host
    /// contains no plugin binaries. Only the installed selection is read.
    pub(in crate::updater) fn continuity(
        &self,
        trial: &Path,
        key: &str,
        registration: &[u8],
        phase: Phase,
    ) -> io::Result<String> {
        let host = Trial::open(trial, key)?;
        match phase {
            Phase::Original => self.require_supported_transition(&host.pins)?,
            Phase::Replaced if !self.matches_trial(&host) => return Err(invalid()),
            Phase::Replaced => (),
        }
        let id = self
            .pins
            .files
            .get(&self.pins.root.join("uninstall.exe"))
            .and_then(open_file_identity)
            .ok_or_else(invalid)?;
        let mut binding = Sha256::new();
        binding.update(b"SumaFile.Setup.Transition.v1\0");
        self.bind_root(&mut binding)?;
        binding.update(Sha256::digest(registration));
        binding.update(Sha256::digest(&host.manifest));
        binding.update(id.0.to_le_bytes());
        binding.update(id.1.to_le_bytes());
        binding.update(self.uninstaller);
        Ok(hex_encode(binding.finalize()))
    }

    fn require_supported_transition(&self, host: &Pinned<'_>) -> io::Result<()> {
        // NSIS clears the six bundled plugin trees. All other host paths are
        // overlaid, so a retired or renamed file would remain in the install
        // and make exact membership impossible after the first write.
        for path in self.pins.files.keys() {
            let name = path.strip_prefix(self.pins.root).map_err(|_| invalid())?;
            if name != Path::new("uninstall.exe")
                && !COMPONENTS.iter().any(|(_, root)| name.starts_with(root))
                && !host.files.contains_key(&host.root.join(name))
            {
                return Err(invalid());
            }
        }
        Ok(())
    }
}
