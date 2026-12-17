//! IPC protocol constants for the WinUI ↔ Rust named-pipe JSON-RPC host.
//!
//! The schema both sides are generated from lives in `ipc/schema/v1/`. This
//! crate does not implement the pipe server.

pub const PROTOCOL_VERSION: u32 = 1;
pub const JSONRPC_VERSION: &str = "2.0";
pub const MAX_FRAME_BYTES: u32 = 80 * 1024 * 1024;

pub const BINARY_FRAME_MAGIC: [u8; 4] = *b"SFB1";
pub const BINARY_FRAME_VERSION: u8 = 4;

pub const ERR_APPLICATION: i32 = -32000;
pub const ERR_HOST_OWNED: i32 = -32001;
pub const ERR_HANDSHAKE: i32 = -32002;
pub const ERR_PARSE: i32 = -32700;
pub const ERR_INVALID_REQUEST: i32 = -32600;
pub const ERR_METHOD_NOT_FOUND: i32 = -32601;
pub const ERR_INVALID_PARAMS: i32 = -32602;
pub const ERR_INTERNAL: i32 = -32603;

pub const PREFIX_CONFLICT: &str = "CONFLICT:";
pub const PREFIX_TRASH_UNAVAILABLE: &str = "TRASH_UNAVAILABLE:";
pub const PREFIX_RESULT_TOO_LARGE: &str = "RESULT_TOO_LARGE:";
pub const PREFIX_HOST_OWNED: &str = "HOST_OWNED:";
/// A symbolic link could not be made for want of the right (Developer Mode
/// off, not elevated): the app can offer the admin prompt.
pub const PREFIX_NEEDS_ELEVATION: &str = "NEEDS_ELEVATION:";

pub const APP_IDENTIFIER: &str = "com.simplefile.desktop";

pub mod frame;
mod protocol_generated;
pub mod rpc;

pub use protocol_generated::*;
