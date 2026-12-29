//! Existing service and plugin profiles must agree on the location of
//! their interrupted transfers and durable review records.
use std::path::PathBuf;
pub const APP_IDENTIFIER: &str = "com.simplefile.desktop";
pub const PRODUCT_NAME: &str = "SumaFile";
pub const LEGACY_PRODUCT_NAME: &str = "SimpleFile";
pub const APP_DATA_DIR_ENV: &str = "SIMPLEFILE_APP_DATA_DIR";

/// The desktop queue follows SumaFilePaths.DataDirectory. Keep this separate
/// from the search for an existing, possibly roaming, metadata database.
pub fn desktop_data_dir() -> Option<PathBuf> {
    std::env::var_os(APP_DATA_DIR_ENV)
        .map(PathBuf::from)
        .filter(|path| path.is_absolute())
        .or_else(|| {
            std::env::var_os("LOCALAPPDATA")
                .filter(|value| !value.is_empty())
                .map(|root| PathBuf::from(root).join(PRODUCT_NAME))
        })
}

pub fn app_data_dir() -> Result<PathBuf, String> {
    let candidates = app_data_dir_candidates();
    if candidates.is_empty() {
        return Err("Could not resolve an app data directory".to_string());
    }

    if let Some(existing) = candidates.iter().find(|candidate| candidate.exists()) {
        return Ok(existing.clone());
    }

    Ok(candidates[0].clone())
}

pub fn app_data_dir_candidates() -> Vec<PathBuf> {
    let mut candidates = Vec::new();

    if let Some(path) = std::env::var_os(APP_DATA_DIR_ENV).filter(|value| !value.is_empty()) {
        candidates.push(PathBuf::from(path));
    }

    #[cfg(windows)]
    {
        if let Some(app_data) = std::env::var_os("APPDATA").filter(|value| !value.is_empty()) {
            let root = PathBuf::from(app_data);
            candidates.push(root.join(APP_IDENTIFIER));
            candidates.push(root.join(PRODUCT_NAME));
            candidates.push(root.join(LEGACY_PRODUCT_NAME));
        }

        if let Some(local_app_data) =
            std::env::var_os("LOCALAPPDATA").filter(|value| !value.is_empty())
        {
            let root = PathBuf::from(local_app_data);
            candidates.push(root.join(PRODUCT_NAME));
            candidates.push(root.join(APP_IDENTIFIER));
            candidates.push(root.join(LEGACY_PRODUCT_NAME));
        }
    }

    #[cfg(not(windows))]
    {
        if let Some(xdg_config_home) =
            std::env::var_os("XDG_CONFIG_HOME").filter(|value| !value.is_empty())
        {
            candidates.push(PathBuf::from(xdg_config_home).join(APP_IDENTIFIER));
        }

        if let Some(home) = std::env::var_os("HOME").filter(|value| !value.is_empty()) {
            candidates.push(PathBuf::from(home).join(".config").join(APP_IDENTIFIER));
        }
    }

    dedupe_paths(candidates)
}

fn dedupe_paths(paths: Vec<PathBuf>) -> Vec<PathBuf> {
    let mut unique = Vec::new();
    for path in paths {
        if !unique.iter().any(|candidate| candidate == &path) {
            unique.push(path);
        }
    }

    unique
}
