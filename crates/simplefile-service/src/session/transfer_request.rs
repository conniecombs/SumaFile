//! A large retry still runs as one pass. All parts are consecutive under
//! the client's write lock. This reader owns the only unfinished upload.
//! A framing error or timeout drops it and closes the session before dispatch.
use super::io::read_frame_with_limit;
use crate::dispatch::{Dispatch, ProgressCopyMoveParams};
use serde::Deserialize;
use simplefile_ipc::{
    JSONRPC_VERSION, MAX_FRAME_BYTES, METHOD_COPY_WITH_PROGRESS, METHOD_MOVE_WITH_PROGRESS,
};
use tokio::io::AsyncRead;

pub(super) const MAGIC: &[u8] = b"SFT1";
const HEADER: usize = 12;
const PART_BYTES: u32 = 8 * 1024 * 1024;
const MAX_REQUEST: usize = 4 * MAX_FRAME_BYTES as usize;

/// Decode directly into transfer parameters. Building a JSON Value tree
/// then cloning the items for dispatch would hold several extra copies.
#[derive(Deserialize)]
struct TransferRequest {
    jsonrpc: String,
    id: i32,
    method: String,
    params: ProgressCopyMoveParams,
}

pub(super) async fn receive<R: AsyncRead + Unpin>(
    reader: &mut R,
    first: Vec<u8>,
) -> Result<(String, Dispatch), String> {
    tokio::time::timeout(
        std::time::Duration::from_secs(60),
        receive_parts(reader, first, MAX_REQUEST),
    )
    .await
    .map_err(|_| "Incomplete transfer request timed out".to_string())?
}

async fn receive_parts<R: AsyncRead + Unpin>(
    reader: &mut R,
    mut part: Vec<u8>,
    max_bytes: usize,
) -> Result<(String, Dispatch), String> {
    let mut bytes = Vec::new();
    let mut expected = 0;
    for _ in 0..MAX_REQUEST / PART_BYTES as usize {
        if !part.starts_with(MAGIC)
            || part.len() <= HEADER
            || part.len() > PART_BYTES as usize + HEADER
        {
            return Err("Invalid transfer frame".into());
        }
        let total = u32::from_le_bytes(part[4..8].try_into().unwrap()) as usize;
        let offset = u32::from_le_bytes(part[8..12].try_into().unwrap()) as usize;
        if total > max_bytes || offset != bytes.len() || offset + part.len() - HEADER > total {
            return Err("Invalid transfer length or offset".into());
        }
        if bytes.is_empty() {
            bytes.try_reserve_exact(total).map_err(|e| e.to_string())?;
            expected = total;
        } else if total != expected {
            return Err("Transfer request length changed".into());
        }
        bytes.extend_from_slice(&part[HEADER..]);
        if bytes.len() == total {
            let request: TransferRequest =
                serde_json::from_slice(&bytes).map_err(|e| e.to_string())?;
            if request.jsonrpc != JSONRPC_VERSION {
                return Err("Invalid JSON-RPC version".into());
            }
            let id = Some(request.id.into());
            let params = request.params;
            let action = match request.method.as_str() {
                METHOD_COPY_WITH_PROGRESS => Dispatch::CopyWithProgress { id, params },
                METHOD_MOVE_WITH_PROGRESS => Dispatch::MoveWithProgress { id, params },
                _ => return Err("Expected a transfer request".into()),
            };
            return Ok((request.method, action));
        }
        part = read_frame_with_limit(reader, PART_BYTES + HEADER as u32)
            .await
            .map_err(|e| e.to_string())?;
    }
    Err("Too many transfer request frames".into())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn part(total: usize, offset: usize, data: &[u8]) -> Vec<u8> {
        [
            MAGIC,
            &(total as u32).to_le_bytes(),
            &(offset as u32).to_le_bytes(),
            data,
        ]
        .concat()
    }

    #[tokio::test]
    async fn retry_is_one_pass_with_every_item_and_one_request_id() {
        let payload = serde_json::to_vec(&serde_json::json!({
            "jsonrpc":"2.0", "id":7, "method":METHOD_COPY_WITH_PROGRESS,
            "params":{"operationId":"retry", "destination":"dst", "savedScan":"use", "items":[
                {"source":"first", "destination":"dst/first", "action":"replace"},
                {"source":"second", "destination":"dst/second", "action":"skip"}
            ]}
        }))
        .unwrap();
        let n = payload.len();
        let first = part(n, 0, &payload[..20]);
        let rest = simplefile_ipc::frame::encode_frame(&part(n, 20, &payload[20..])).unwrap();
        let (_, action) = receive_parts(&mut rest.as_slice(), first, n).await.unwrap();
        let Dispatch::CopyWithProgress { id, params } = action else {
            panic!("Expected copy")
        };
        assert_eq!(id, Some(7.into()));
        assert_eq!(params.operation_id.as_deref(), Some("retry"));
        assert_eq!(params.saved_scan.as_deref(), Some("use"));
        let items = params.items.unwrap();
        assert_eq!(items.len(), 2);
        assert_eq!(items[0].source, "first");
        assert_eq!(items[1].action, "skip");
    }

    #[tokio::test]
    async fn discarded_uploads_never_dispatch() {
        let first = part(100, 0, b"first");
        assert!(receive_parts(&mut tokio::io::empty(), first.clone(), 99)
            .await
            .is_err());
        assert!(receive_parts(&mut tokio::io::empty(), first.clone(), 100)
            .await
            .is_err());
        for invalid in [
            part(100, 3, b"x"),
            part(100, 8, b"x"),
            part(99, 5, b"x"),
            part(100, 5, &[0; 96]),
        ] {
            let rest = simplefile_ipc::frame::encode_frame(&invalid).unwrap();
            assert!(receive_parts(&mut rest.as_slice(), first.clone(), 100)
                .await
                .is_err());
        }
    }
}
