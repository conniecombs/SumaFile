use serde::{Deserialize, Serialize};

// ============================================================================
// File System Types
// ============================================================================

/// Represents a file or directory entry
#[derive(Debug, Serialize, Deserialize, Clone)]
pub struct FileEntry {
    pub name: String,
    pub path: String,
    pub is_dir: bool,
    pub is_symlink: bool,
    /// Windows Hidden attribute, or a leading-dot name.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub is_hidden: bool,
    /// Windows System attribute (protected operating-system files).
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub is_system: bool,
    pub size: u64,
    pub modified: String,
    pub extension: String,
    /// Unix permission string like "rwxr-xr-x" (None on Windows or if unavailable)
    #[serde(skip_serializing_if = "Option::is_none")]
    pub permissions: Option<String>,
    /// Symlink target path (None if not a symlink)
    #[serde(skip_serializing_if = "Option::is_none")]
    pub symlink_target: Option<String>,
    /// Retired: always `None`. Git status moved to the `com.sumafile.git`
    /// plugin's row decorations in phase 4; the field stays so the v1 wire
    /// format and the binary listing frame keep their shape.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub git_status: Option<String>,
    /// Creation time in the form of `modified`, or empty when unknown.
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub created: String,
    /// Last access time in the form of `modified`, or empty when unknown.
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub accessed: String,
    /// Windows attribute letters as Explorer shows them (R H S A C E O T L),
    /// or empty.
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub attributes: String,
    /// What kind of link the entry is: `symbolic-file`, `symbolic-folder`,
    /// `junction` or `mount-point` (a drive mounted into the folder); absent
    /// for anything that is not a link. `is_symlink` is true for all four.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub link_kind: Option<String>,
    /// Whether a link's target is there: `ok`, `broken` or `not-checked`
    /// (a share, a removable or missing drive, or a link in a network
    /// folder); absent for anything that is not a link.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub link_state: Option<String>,
}

/// A link `create_link` made: its path and its own identity.
#[derive(Debug, Serialize, Deserialize, Clone, PartialEq, Eq)]
pub struct CreatedLink {
    pub path: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub identity: Option<String>,
}

/// What Properties says about a link, or about the names of a file.
#[derive(Debug, Serialize, Deserialize, Clone, Default, PartialEq, Eq)]
pub struct LinkInfo {
    /// The link's kind (`symbolic-file`, `symbolic-folder`, `junction`,
    /// `mount-point`); absent for anything that is not a link.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub kind: Option<String>,
    /// The target as the link holds it.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub target: Option<String>,
    /// The target as a full path, a relative one read from the link's folder.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub resolved_target: Option<String>,
    /// `ok` or `broken`; `not-checked` for a drive-letter target of a link in
    /// a network folder, which is the server's drive.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub state: Option<String>,
    /// How many names a file that is not a link has; absent where the drive
    /// does not say.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub name_count: Option<u32>,
    /// The file's other names as full paths, on a local NTFS drive.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub other_names: Option<Vec<String>>,
}

/// Represents the result of a directory listing
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DirectoryListing {
    pub path: String,
    pub parent: Option<String>,
    pub entries: Vec<FileEntry>,
    /// True when the listed path is a UNC share or a mapped network drive.
    #[serde(default)]
    pub is_network: bool,
}

/// Progressive listing chunk streamed to the frontend while enumeration runs.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DirectoryListingChunk {
    pub path: String,
    pub parent: Option<String>,
    pub entries: Vec<FileEntry>,
    pub chunk_index: u32,
    pub done: bool,
    pub is_network: bool,
}

/// Locations in one exact revision, in the order the names were requested.
/// Missing or filtered items have the sentinel position equal to total.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ListingPositions {
    pub revision: u64,
    pub total: u32,
    pub positions: Vec<u32>,
}

/// A window of a listing view: the rows `offset..offset + entries.len()` of
/// the `total` rows the view shows, as of `revision`.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ListingViewPage {
    pub view_id: String,
    pub path: String,
    pub parent: Option<String>,
    pub is_network: bool,
    pub total: u32,
    pub revision: u64,
    pub offset: u32,
    pub entries: Vec<FileEntry>,
}

/// One row change of a listing view. `kind` is `remove`, `insert` or
/// `update`; `index` is the row, counted after the changes before this one.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ListingViewChange {
    pub kind: String,
    pub index: u32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub entry: Option<FileEntry>,
    /// On the `insert` or `update` of an entry that was renamed inside the
    /// folder: the name it had. The host moves what it holds for that name
    /// (its selection) to the entry instead of dropping it.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub renamed_from: Option<String>,
}

impl ListingViewChange {
    pub fn remove(index: u32) -> Self {
        Self {
            kind: "remove".to_string(),
            index,
            entry: None,
            renamed_from: None,
        }
    }

    pub fn insert(index: u32, entry: FileEntry) -> Self {
        Self {
            kind: "insert".to_string(),
            index,
            entry: Some(entry),
            renamed_from: None,
        }
    }

    pub fn update(index: u32, entry: FileEntry) -> Self {
        Self {
            kind: "update".to_string(),
            index,
            entry: Some(entry),
            renamed_from: None,
        }
    }
}

/// What changed in a listing view between `base_revision` and `revision`.
/// `reset` means too much changed to list: the rows must be read again.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ListingViewDelta {
    pub view_id: String,
    pub base_revision: u64,
    pub revision: u64,
    pub total: u32,
    pub reset: bool,
    pub changes: Vec<ListingViewChange>,
    /// The last enumeration failed. Keep the rows and warn until a successful read.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub refresh_error: Option<String>,
}

/// Progress update for long-running operations
#[derive(Debug, Serialize, Deserialize, Clone)]
pub struct ProgressUpdate {
    pub operation_id: String,
    pub operation_type: String,
    pub current: u64,
    pub total: u64,
    pub current_files: u64,
    pub total_files: u64,
    pub current_item: String,
    pub status: String, // "running", "finalizing", "completed", "error", "cancelled"
    pub error: Option<String>,
    /// Bytes written to destinations in this pass so far, a count that only
    /// grows: a file copied again is counted again. The speed is measured on
    /// it. Files skipped, found already at the destination or moved by
    /// renaming them count toward `current`, not toward it.
    #[serde(default)]
    pub transferred: u64,
}

/// File system change event
#[derive(Debug, Serialize, Deserialize, Clone, PartialEq, Eq)]
pub struct FileChangeEvent {
    pub path: String,
    /// `create`, `modify`, `remove` or `rename` for an entry of a watched
    /// folder. `modify` with the path of a watched folder itself: more
    /// changed there than is listed, read the folder again. `gone` with the
    /// path of a watched folder: the folder is no longer at that path (it was
    /// deleted, renamed or moved, or its volume left) and is no longer
    /// watched.
    pub kind: String,
}

impl FileChangeEvent {
    /// The kind that reports a watched folder itself as no longer there.
    pub const GONE: &'static str = "gone";
}

// ============================================================================
// Drive Types
// ============================================================================

#[derive(Debug, Serialize, Deserialize, Clone)]
pub struct DriveInfo {
    pub name: String,
    pub path: String,
    pub drive_type: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub file_system: Option<String>,
    pub total_space: u64,
    pub free_space: u64,
    pub remote_path: Option<String>,
    pub drive_status: String,
    pub status_detail: Option<String>,
}

// ============================================================================
// Tree / Directory Types
// ============================================================================

#[derive(Debug, Serialize, Deserialize, Clone)]
pub struct TreeNode {
    pub name: String,
    pub path: String,
    pub has_children: bool,
    pub children: Vec<TreeNode>,
}

#[derive(Debug, Serialize, Deserialize, Clone)]
pub struct FolderMetrics {
    pub size: u64,
    pub item_count: u64,
    pub subdirectories: Vec<TreeNode>,
    /// Files at every depth below the folder.
    #[serde(default)]
    pub total_files: u64,
    /// Folders at every depth below the folder.
    #[serde(default)]
    pub total_folders: u64,
}

// ============================================================================
// Search Types
// ============================================================================

#[derive(Debug, Serialize, Deserialize, Clone)]
pub struct SearchResult {
    pub name: String,
    pub path: String,
    pub is_dir: bool,
    pub size: u64,
    pub modified: String,
    pub extension: String,
    pub match_type: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub hit: Option<ContentHit>,
}

#[derive(Debug, Serialize, Deserialize, Clone)]
pub struct ContentHit {
    pub line: u32,
    pub before: String,
    pub matched: String,
    pub after: String,
    #[serde(default)]
    pub byte_offset: u32,
    #[serde(default)]
    pub byte_length: u32,
    #[serde(default)]
    pub sha256: String,
}

/// Optional advanced rules use name AND content. Omitting them preserves
/// the original omnibar name OR text behavior for existing smart folders.
#[derive(Debug, Serialize, Deserialize, Clone, Default)]
#[serde(default)]
pub struct SearchRules {
    pub mode: String,
    pub kind: String,
    pub exclude: String,
    pub text: String,
    pub text_regex: bool,
    pub whole_words: bool,
    /// Opt in to bounded line-by-line searches of larger files.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub line_search: bool,
}

#[derive(Debug, Serialize, Deserialize, Clone)]
pub struct SearchOptions {
    pub query: String,
    pub search_path: String,
    pub case_sensitive: bool,
    pub include_hidden: bool,
    pub file_types: Option<Vec<String>>,
    pub max_results: Option<usize>,
    pub max_depth: Option<usize>,
    /// Optional unique identifier for this search. When set, the
    /// backend will track cancellation using this ID and allow
    /// multiple searches to run concurrently. If None, a random ID
    /// may be assigned on the frontend.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub search_id: Option<String>,
    /// Enable full-text search of text file contents in addition to
    /// filename matching. Note: content search may be slow on large
    /// trees and should be used sparingly.
    #[serde(default)]
    pub content_search: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub rules: Option<Box<SearchRules>>,
    /// Minimum file size (in bytes) to include in results. When set,
    /// files smaller than this will be skipped.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub min_size: Option<u64>,
    /// Maximum file size (in bytes) to include in results. When set,
    /// files larger than this will be skipped.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub max_size: Option<u64>,
    /// Only include files modified on or after this date (ISO 8601
    /// format, e.g. "2024-01-01T00:00:00"). When None, no lower
    /// bound is applied.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub date_after: Option<String>,
    /// Only include files modified on or before this date (ISO 8601
    /// format). When None, no upper bound is applied.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub date_before: Option<String>,
}

#[derive(Debug, Serialize, Deserialize, Clone)]
pub struct SmartFolder {
    pub id: String,
    pub name: String,
    pub icon: Option<String>,
    pub search_options: SearchOptions,
}

#[derive(Debug, Serialize, Deserialize, Clone, PartialEq, Eq)]
pub struct Tag {
    pub id: i64,
    pub name: String,
    pub color: String,
}

// ============================================================================
// Disk Cleanup Types
// ============================================================================

/// Represents a group of duplicate files. All files in this group share
/// the same content hash. The `hash` field contains the computed checksum
/// (e.g. SHA-256) used to detect duplicates.
#[derive(Debug, Serialize, Deserialize)]
pub struct DuplicateGroup {
    pub hash: String,
    pub files: Vec<String>,
    #[serde(default)]
    pub size: u64,
    /// One timestamp per file, in the same order, for the post-confirmation check.
    #[serde(default)]
    pub modified_ms: Vec<u64>,
}

#[derive(Debug, Serialize, Deserialize, Clone)]
pub struct CleanupFile {
    pub path: String,
    pub size: u64,
    /// Windows file identity and times. A missing revision is suitable for display only.
    #[serde(default)]
    pub revision: Option<String>,
}

/// Result of a disk cleanup scan. The `large_files` vector lists files
/// meeting the size threshold. Each duplicate group includes all copies.
#[derive(Debug, Serialize, Deserialize)]
pub struct CleanupResult {
    pub large_files: Vec<CleanupFile>,
    pub duplicates: Vec<DuplicateGroup>,
    #[serde(default)]
    pub scanned_files: u64,
}

#[derive(Debug, Serialize, Deserialize)]
pub struct DuplicateCheckFile {
    pub path: String,
    pub name: String,
    pub size: u64,
    pub modified: String,
    /// The modified time in milliseconds since 1970; 0 when unknown.
    #[serde(default)]
    pub modified_ms: u64,
    /// Which of the scan's folders (`DuplicateCheckResult::roots`) it is in.
    #[serde(default)]
    pub root: u32,
    /// Its hash came from the hash cache, not from a read in this scan: it
    /// is read again before an action.
    #[serde(default)]
    pub from_cache: bool,
}

#[derive(Debug, Serialize, Deserialize)]
pub struct DuplicateCheckGroup {
    pub id: String,
    /// The hash of the files' contents; empty for a group matched by name.
    pub hash: String,
    pub size: u64,
    pub wasted_bytes: u64,
    pub files: Vec<DuplicateCheckFile>,
    /// The files were compared by content. A group matched by size and name,
    /// or by name, is not, and no action is taken on it.
    #[serde(default)]
    pub confirmed: bool,
}

#[derive(Debug, Serialize, Deserialize)]
pub struct DuplicateCheckResult {
    pub groups: Vec<DuplicateCheckGroup>,
    pub scanned_files: u64,
    pub candidate_files: u64,
    pub hashed_files: u64,
    pub skipped_files: u64,
    pub errors: Vec<String>,
    pub total_reclaimable_bytes: u64,
    /// Files in groups whose hash came from the hash cache.
    #[serde(default)]
    pub cached_files: u64,
    /// The folders scanned, each once, in the order given.
    #[serde(default)]
    pub roots: Vec<String>,
    /// `content`, `size_and_name` or `name`.
    #[serde(default)]
    pub match_by: String,
}

// ============================================================================
// App Types
// ============================================================================

#[derive(Debug, Serialize, Deserialize, Clone)]
pub struct AppAboutInfo {
    pub name: String,
    pub version: String,
    pub identifier: String,
    pub os: String,
    pub arch: String,
    pub authors: String,
    pub repository: String,
}

#[derive(Debug, Serialize, Deserialize, Clone)]
pub struct UpdateInfo {
    pub version: String,
    pub date: Option<String>,
    pub body: Option<String>,
    pub installable: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub installation_sha256: Option<String>,
    pub channel: Option<String>,
    pub url: Option<String>,
    pub sha256: Option<String>,
    pub size: Option<u64>,
}

// ============================================================================
// Preview / Thumbnail Types
// ============================================================================

#[derive(Debug, Serialize, Deserialize)]
pub struct FilePreview {
    pub file_type: String,
    pub content: Option<String>,
    pub mime_type: String,
    pub size: u64,
    pub encoding: Option<String>,
}

#[derive(Debug, Serialize, Deserialize)]
pub struct ThumbnailResult {
    pub path: String,
    pub data: Option<Vec<u8>>,
    pub error: Option<String>,
}

/// What a call that works through several paths did with one of them. Such a call goes on past a
/// path it cannot handle and answers one outcome for each path, in the order it was given.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct PathOutcome {
    pub path: String,
    /// What the path became: the Recycle Bin item it went to, or where an item was restored.
    /// `None` when that is not known, even though the path was done.
    pub result: Option<String>,
    /// Why the path was not done; `None` when it was.
    pub error: Option<String>,
}

impl PathOutcome {
    pub fn done(path: &str, result: Option<String>) -> Self {
        Self {
            path: path.to_string(),
            result,
            error: None,
        }
    }

    pub fn failed(path: &str, error: String) -> Self {
        Self {
            path: path.to_string(),
            result: None,
            error: Some(error),
        }
    }
}

// ============================================================================
// Metadata Types
// ============================================================================

/// Detailed metadata for an image file. In addition to the pixel
/// dimensions (`width` and `height`), this struct exposes a list of
/// EXIF fields found in the file. Each entry in the `exif` vector is a
/// `(tag, value)` tuple where `tag` is the human‑readable field name
/// (e.g. "ISO Speed Ratings") and `value` is its value. If no EXIF
/// metadata is present or the file could not be parsed, the `exif`
/// vector will be empty.
#[derive(Debug, Serialize, Clone)]
pub struct ImageMetadata {
    pub width: u32,
    pub height: u32,
    pub exif: Vec<(String, String)>,
}

/// Unified file metadata for the properties panel. `kind` is one of
/// `image`, `pdf`, `audio`, `video`, `office`, or `unsupported`.
/// `summary` is a short one-line description suitable for headers.
/// `fields` is an ordered list of `(label, value)` pairs for display.
#[derive(Debug, Serialize, Clone)]
pub struct FileMetadata {
    pub kind: String,
    pub summary: Option<String>,
    pub fields: Vec<(String, String)>,
}

// ============================================================================

#[derive(Debug, Serialize)]
pub struct ArchiveEntry {
    pub name: String,
    pub path: String,
    pub is_dir: bool,
    pub size: u64,
    pub compressed_size: u64,
}

#[derive(Debug, Serialize)]
pub struct ArchiveNameChange {
    pub path: String,
    pub output: String,
    pub is_dir: bool,
    pub size: u64,
}

#[derive(Debug, Default, Serialize)]
pub struct ArchiveInfo {
    pub path: String,
    pub format: String,
    pub entries: Vec<ArchiveEntry>,
    pub unsafe_entries: Vec<String>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub renamed_entries: Vec<ArchiveNameChange>,
    #[serde(skip_serializing_if = "Vec::is_empty")]
    pub skipped_entries: Vec<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub blocked_reason: Option<String>,
    pub total_size: u64,
    pub compressed_size: u64,
}

#[derive(Debug, Serialize)]
pub struct ArchiveFormatCapability {
    pub format: String,
    pub extension: String,
    pub can_list: bool,
    pub can_extract: bool,
    pub can_create: bool,
    pub can_modify: bool,
    pub engine: String,
    pub note: Option<String>,
}

#[derive(Debug, Serialize)]
pub struct ArchiveCapabilities {
    pub formats: Vec<ArchiveFormatCapability>,
}

// ============================================================================
// Entry facts (lazy columns)
// ============================================================================

/// One value of a lazy column for one entry: `kind` is a wire name from
/// `entry_facts::FactKind`, `state` is `ready`, `none` (nothing to show for
/// this entry), `unsupported` (the app may try its own fallback) or `failed`.
/// `text` is what the cell shows; `sort` orders the column (pixels, seconds,
/// pages, bytes, or unix milliseconds for a date).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct EntryFact {
    pub path: String,
    pub kind: String,
    pub state: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub text: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub sort: Option<f64>,
}

/// The reply to `get_entry_facts`: how many facts were sent for the request.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct EntryFactsResult {
    pub request_id: String,
    pub settled: u32,
}

/// A batch of facts streamed for one `get_entry_facts` request.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct EntryFactsBatch {
    pub request_id: String,
    pub facts: Vec<EntryFact>,
}
