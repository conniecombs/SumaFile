//! The signed Setup declaration is checked at offer, download and launch.
//! The existing independent signature over the installer remains mandatory.
use super::{current_platform_key, profile, verify_payload_signature, LatestManifest};
use serde::Deserialize;

// A v2 installer verifies the saved workspace and transfer inventory again
// after the desktop has exited, before touching the registered installation.
const SETUP_SCHEMA: u16 = 2;

#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct SetupGeneration {
    schema: u16,
    readers: Vec<(String, u16, u16)>,
    signature: String,
}

const INCOMPATIBLE: &str =
    "This release does not confirm compatibility with saved settings and transfers. Use the download page.";

// The queue is separate from the six SQLite settings rows in the RPC
// digest. Ticket 6 is an unresolved skip, never a settled reader format.
const TRANSFERS: [(&str, u16, u16); 4] = [
    ("saved-transfer", 1, 3),
    ("transfer-catalog", 1, 8),
    ("copy-proposal", 4, 5),
    ("reviewed-transfer", 7, 12),
];

fn readers() -> Vec<(&'static str, u16, u16)> {
    profile::READERS.into_iter().chain(TRANSFERS).collect()
}

impl LatestManifest {
    // This format uses fixed-order arrays of strings and integers. The
    // release writer and signed Setup test exercise the same byte contract.
    fn generation_bytes(&self) -> Result<Vec<u8>, String> {
        let package = self.update_package()?;
        let channel = self.channel.as_deref().ok_or(INCOMPATIBLE)?;
        serde_json::to_vec(&(
            "SumaFile.Setup",
            SETUP_SCHEMA,
            current_platform_key(),
            &self.version,
            channel,
            package.url,
            package.size,
            package.sha256,
            readers(),
        ))
        .map_err(|e| e.to_string())
    }

    pub(super) fn verify_generation(&self, public_key: &str) -> Result<(), String> {
        let generation = self.generation.as_ref().ok_or(INCOMPATIBLE)?;
        let advertised = generation
            .readers
            .iter()
            .map(|(key, first, last)| (key.as_str(), *first, *last));
        if self.install_ready != Some(true)
            || generation.schema != SETUP_SCHEMA
            || !advertised.eq(readers())
        {
            return Err(INCOMPATIBLE.into());
        }
        verify_payload_signature(&self.generation_bytes()?, &generation.signature, public_key)
            .map_err(|_| "The Setup generation signature did not verify.".into())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use base64::{engine::general_purpose::STANDARD, Engine as _};
    use ed25519_dalek::{Signer, SigningKey};
    use serde_json::json;

    #[test]
    fn a_generation_is_specific_to_the_release_and_the_supported_readers() {
        let mut seed = [0; 32];
        getrandom::fill(&mut seed).unwrap();
        let key = SigningKey::from_bytes(&seed);
        let public = STANDARD.encode(key.verifying_key().to_bytes());
        let platform = current_platform_key();
        let mut data = json!({
            "version": "1.2.3", "channel": "stable", "install_ready": true,
            "platforms": { (platform): {
                "url": "https://github.com/conniecombs/SumaFile/releases/latest/download/SumaFile_1.2.3_x64-winui-setup.exe",
                "sha256": "a".repeat(64), "size": 123, "signature": STANDARD.encode([0; 64])
            }}
        });
        let legacy: LatestManifest = serde_json::from_value(data.clone()).unwrap();
        assert!(legacy.update_package().is_ok());
        assert!(legacy.verify_generation(&public).is_err());
        let sig = key.sign(&legacy.generation_bytes().unwrap());
        data["generation"] = json!({"schema": 2, "readers": readers(), "signature": STANDARD.encode(sig.to_bytes())});
        let verified = |data| {
            serde_json::from_value::<LatestManifest>(data)
                .is_ok_and(|m| m.verify_generation(&public).is_ok())
        };
        assert!(verified(data.clone()));
        for (field, value) in [
            ("/generation/schema".to_owned(), json!(1)),
            ("/generation/schema".to_owned(), json!(3)),
            ("/generation/readers/0/2".to_owned(), json!(3)),
            ("/generation/readers/7/2".to_owned(), json!(7)),
            ("/generation/readers/9/1".to_owned(), json!(6)),
            ("/generation/readers/9/2".to_owned(), json!(11)),
            (
                "/generation/signature".to_owned(),
                json!(STANDARD.encode([1; 64])),
            ),
            ("/channel".to_owned(), json!("beta")),
            ("/install_ready".to_owned(), json!(false)),
            ("/install_ready".to_owned(), json!(null)),
            (format!("/platforms/{platform}/size"), json!(124)),
            (
                format!("/platforms/{platform}/sha256"),
                json!("b".repeat(64)),
            ),
        ] {
            let mut changed = data.clone();
            *changed.pointer_mut(&field).unwrap() = value;
            assert!(!verified(changed), "accepted change to {field}");
        }
    }
}
