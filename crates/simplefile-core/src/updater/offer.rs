use super::{LatestManifest, UpdatePackage};
use serde::Deserialize;

/// The fields displayed or selected at check time. These restrict the choice
/// of installer. The trusted URL and all verification inputs still come from
/// a freshly validated manifest, never from a client-supplied download path.
#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct UpdateOffer {
    version: String,
    channel: Option<String>,
    url: String,
    sha256: String,
    size: u64,
    #[serde(rename = "profileSha256")]
    pub(super) profile_sha256: Option<String>,
    #[serde(rename = "transfersSha256")]
    pub(super) transfers_sha256: Option<String>,
    #[serde(rename = "installationSha256")]
    installation_sha256: Option<String>,
}

const CHANGED: &str = "The update changed. Check for updates again before installing.";

impl UpdateOffer {
    pub(super) fn confirm_source(&self, current: &str) -> Result<(), String> {
        if self.installation_sha256.as_deref() == Some(current) {
            Ok(())
        } else {
            Err(
                "The installed files or selected components changed. Check for updates again."
                    .into(),
            )
        }
    }

    pub(super) fn confirm<'a>(
        &self,
        manifest: &'a LatestManifest,
    ) -> Result<UpdatePackage<'a>, String> {
        let package = manifest.update_package()?;
        if manifest.version != self.version
            || manifest.channel != self.channel
            || package.url != self.url
            || package.sha256 != self.sha256
            || package.size != self.size
        {
            return Err(CHANGED.into());
        }
        Ok(package)
    }

    pub(super) fn recheck(&self, manifest: &LatestManifest, signature: &str) -> Result<(), String> {
        if self.confirm(manifest)?.signature != signature {
            return Err(CHANGED.into());
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::updater::current_platform_key;
    use base64::{engine::general_purpose::STANDARD, Engine as _};
    use serde_json::json;

    #[test]
    fn a_checked_offer_cannot_authorize_another_package_or_a_withdrawn_release() {
        let platform = current_platform_key();
        let signature = STANDARD.encode([17u8; 64]);
        let mut offer = json!({
            "version": "0.9.9",
            "channel": "beta",
            "url": "https://github.com/conniecombs/SumaFile/releases/latest/download/SumaFile_0.9.9_x64-winui-setup.exe",
            "sha256": "a".repeat(64),
            "size": 123
        });
        let mut manifest: LatestManifest = serde_json::from_value(json!({
            "version": offer["version"], "channel": offer["channel"],
            "platforms": { (platform): {
                "url": offer["url"], "sha256": offer["sha256"], "size": offer["size"],
                "signature": signature
            }}
        }))
        .unwrap();
        let checked: UpdateOffer = serde_json::from_value(offer.clone()).unwrap();
        checked.recheck(&manifest, &signature).unwrap();
        let source = "c".repeat(64);
        assert!(checked.confirm_source(&source).is_err());
        offer["installationSha256"] = json!(source);
        let bound: UpdateOffer = serde_json::from_value(offer.clone()).unwrap();
        bound.confirm_source(&source).unwrap();
        assert!(bound.confirm_source(&"d".repeat(64)).is_err());
        for (field, change) in [
            ("version", json!("0.9.8")),
            ("channel", json!(null)),
            ("url", json!("https://example.invalid/setup.exe")),
            ("sha256", json!("b".repeat(64))),
            ("size", json!(122)),
        ] {
            let original = offer[field].take();
            offer[field] = change;
            let other: UpdateOffer = serde_json::from_value(offer.clone()).unwrap();
            assert_eq!(other.confirm(&manifest).unwrap_err(), CHANGED);
            offer[field] = original;
        }
        assert!(checked.recheck(&manifest, "previous signature").is_err());
        manifest.install_ready = Some(false);
        assert!(checked.recheck(&manifest, &signature).is_err());
    }
}
