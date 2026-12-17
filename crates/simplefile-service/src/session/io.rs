use serde::Serialize;
use serde_json::Value;
use simplefile_ipc::frame::{decode_length, FrameError};
use simplefile_ipc::rpc::JsonRpcResponse;
use simplefile_ipc::{MAX_FRAME_BYTES, PREFIX_RESULT_TOO_LARGE};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};
use tokio::sync::{mpsc, oneshot};

pub(super) const OUTBOUND_QUEUE_CAPACITY: usize = 1024;
pub(super) const WRITE_BATCH_LIMIT: usize = 64;
pub(super) const WRITE_BATCH_BYTES: usize = 1024 * 1024;

#[derive(Clone)]
pub(super) struct OutboundSink {
    pub(super) sender: mpsc::Sender<OutboundFrame>,
    writer_task: tokio::task::AbortHandle,
}

pub(super) struct OutboundFrame {
    pub(super) payload: Vec<u8>,
    pub(super) ack: Option<oneshot::Sender<Result<(), String>>>,
}

impl OutboundSink {
    pub(super) fn close(&self) {
        self.writer_task.abort();
    }

    pub(super) async fn enqueue_payload(&self, payload: Vec<u8>) -> Result<(), String> {
        self.sender
            .send(OutboundFrame { payload, ack: None })
            .await
            .map_err(|_| "IPC writer is closed".to_string())
    }

    pub(super) async fn write_payload(&self, payload: Vec<u8>) -> Result<(), String> {
        let (ack, done) = oneshot::channel();
        self.sender
            .send(OutboundFrame {
                payload,
                ack: Some(ack),
            })
            .await
            .map_err(|_| "IPC writer is closed".to_string())?;
        done.await
            .map_err(|_| "IPC writer closed before confirming write".to_string())?
    }

    pub(super) fn send_payload_blocking(&self, payload: Vec<u8>) -> Result<(), String> {
        self.sender
            .blocking_send(OutboundFrame { payload, ack: None })
            .map_err(|_| "IPC writer is closed".to_string())
    }
}

#[cfg(test)]
pub(super) async fn read_frame<R: AsyncRead + Unpin>(
    reader: &mut R,
) -> Result<Vec<u8>, FrameError> {
    read_frame_with_limit(reader, MAX_FRAME_BYTES).await
}

/// Read one frame, refusing lengths above `limit` before allocating for them.
/// The session uses a small limit until the client has authenticated.
pub(super) async fn read_frame_with_limit<R: AsyncRead + Unpin>(
    reader: &mut R,
    limit: u32,
) -> Result<Vec<u8>, FrameError> {
    let mut header = [0u8; 4];
    if let Err(error) = reader.read_exact(&mut header).await {
        if error.kind() == std::io::ErrorKind::UnexpectedEof {
            return Err(FrameError::UnexpectedEof);
        }
        return Err(FrameError::Io(error.to_string()));
    }
    let length = decode_length(header)?;
    if length > limit {
        return Err(FrameError::Oversize { length });
    }
    let mut payload = vec![0u8; length as usize];
    reader
        .read_exact(&mut payload)
        .await
        .map_err(|error| FrameError::Io(error.to_string()))?;
    Ok(payload)
}

pub(super) fn spawn_writer<W>(writer: W) -> OutboundSink
where
    W: AsyncWrite + Unpin + Send + 'static,
{
    let (sender, receiver) = mpsc::channel(OUTBOUND_QUEUE_CAPACITY);
    let task = tokio::spawn(async move {
        let _ = writer_loop(writer, receiver).await;
    });
    OutboundSink {
        sender,
        writer_task: task.abort_handle(),
    }
}

pub(super) async fn writer_loop<W>(
    mut writer: W,
    mut receiver: mpsc::Receiver<OutboundFrame>,
) -> Result<(), String>
where
    W: AsyncWrite + Unpin,
{
    // A frame taken from the queue that did not belong in the batch being
    // gathered: it opens the next one.
    let mut held: Option<OutboundFrame> = None;
    loop {
        let first = match held.take() {
            Some(frame) => frame,
            None => match receiver.recv().await {
                Some(frame) => frame,
                None => break,
            },
        };
        let mut queued_bytes = first.payload.len() + 4;
        let mut frames = Vec::with_capacity(WRITE_BATCH_LIMIT);
        frames.push(first);

        // Small frames that are ready go out in one write. The size is
        // looked at before a frame is added, and a frame that is large by
        // itself is never joined to others: joining copies it.
        while frames.len() < WRITE_BATCH_LIMIT && queued_bytes < WRITE_BATCH_BYTES {
            match receiver.try_recv() {
                Ok(frame) if frame.payload.len() + 4 >= WRITE_BATCH_BYTES => {
                    held = Some(frame);
                    break;
                }
                Ok(frame) => {
                    queued_bytes += frame.payload.len() + 4;
                    frames.push(frame);
                }
                Err(mpsc::error::TryRecvError::Empty) => break,
                Err(mpsc::error::TryRecvError::Disconnected) => break,
            }
        }

        let result = write_frame_batch(&mut writer, &frames).await;
        for frame in frames {
            if let Some(ack) = frame.ack {
                let _ = ack.send(result.clone());
            }
        }

        result?;
    }

    Ok(())
}

pub(super) async fn write_json<T>(writer: &OutboundSink, value: &T) -> Result<(), String>
where
    T: Serialize,
{
    let payload = encode_json_payload(value)?;
    writer.write_payload(payload).await
}

pub(super) fn encode_json_payload<T>(value: &T) -> Result<Vec<u8>, String>
where
    T: Serialize + ?Sized,
{
    encode_json_payload_with_limit(value, MAX_FRAME_BYTES as usize)
}

pub(super) fn encode_json_payload_with_limit<T>(
    value: &T,
    max_frame_bytes: usize,
) -> Result<Vec<u8>, String>
where
    T: Serialize + ?Sized,
{
    let payload =
        serde_json::to_vec(value).map_err(|error| format!("failed to encode JSON: {error}"))?;
    if payload.len() > max_frame_bytes {
        let error = JsonRpcResponse::application_error(
            oversize_response_id(&payload),
            format!("{PREFIX_RESULT_TOO_LARGE} result exceeds 80 MiB; use streamed chunks"),
        );
        serde_json::to_vec(&error).map_err(|err| format!("failed to encode oversize error: {err}"))
    } else {
        Ok(payload)
    }
}

fn oversize_response_id(payload: &[u8]) -> Option<Value> {
    let value: Value = serde_json::from_slice(payload).ok()?;
    match value.get("id") {
        Some(Value::Null) | None => None,
        Some(id) => Some(id.clone()),
    }
}

pub(super) fn binary_response_id(
    binary_hot_frames: &Arc<AtomicBool>,
    id: &Option<Value>,
) -> Option<i32> {
    if binary_hot_frames.load(Ordering::Relaxed) {
        crate::binary::request_id_i32(id)
    } else {
        None
    }
}

pub(super) async fn write_binary_response(
    writer: &OutboundSink,
    id: Option<Value>,
    payload: Vec<u8>,
) -> Result<(), String> {
    if payload.len() > MAX_FRAME_BYTES as usize {
        let error = JsonRpcResponse::application_error(
            id,
            format!("{PREFIX_RESULT_TOO_LARGE} binary result exceeds 80 MiB; use streamed chunks"),
        );
        write_json(writer, &error).await
    } else {
        writer.write_payload(payload).await
    }
}

pub(super) async fn queue_payload(writer: &OutboundSink, payload: Vec<u8>) -> Result<(), String> {
    if payload.len() > MAX_FRAME_BYTES as usize {
        return Err(format!(
            "{PREFIX_RESULT_TOO_LARGE} binary frame exceeds 80 MiB"
        ));
    }
    writer.enqueue_payload(payload).await
}

pub(super) async fn write_frame_batch<W>(
    writer: &mut W,
    frames: &[OutboundFrame],
) -> Result<(), String>
where
    W: AsyncWrite + Unpin,
{
    // One frame needs no joining: its length, then its own bytes.
    if let [frame] = frames {
        validate_payload_length(&frame.payload)?;
        let length = u32::try_from(frame.payload.len()).map_err(|_| {
            format!("{PREFIX_RESULT_TOO_LARGE} frame length exceeds supported u32 range")
        })?;
        writer
            .write_all(&length.to_le_bytes())
            .await
            .map_err(|error| format!("failed to write frame: {error}"))?;
        return writer
            .write_all(&frame.payload)
            .await
            .map_err(|error| format!("failed to write frame: {error}"));
    }
    let total_bytes = frames.iter().try_fold(0usize, |acc, frame| {
        validate_payload_length(&frame.payload)?;
        Ok::<usize, String>(acc.saturating_add(frame.payload.len()).saturating_add(4))
    })?;
    let mut batch = Vec::with_capacity(total_bytes);
    for frame in frames {
        append_frame(&mut batch, &frame.payload)?;
    }

    writer
        .write_all(&batch)
        .await
        .map_err(|error| format!("failed to write frame: {error}"))
}

pub(super) fn append_frame(batch: &mut Vec<u8>, payload: &[u8]) -> Result<(), String> {
    validate_payload_length(payload)?;
    let length = u32::try_from(payload.len()).map_err(|_| {
        format!("{PREFIX_RESULT_TOO_LARGE} frame length exceeds supported u32 range")
    })?;
    batch.extend_from_slice(&length.to_le_bytes());
    batch.extend_from_slice(payload);
    Ok(())
}

pub(super) fn validate_payload_length(payload: &[u8]) -> Result<(), String> {
    if payload.len() > MAX_FRAME_BYTES as usize {
        return Err(format!("{PREFIX_RESULT_TOO_LARGE} frame exceeds 80 MiB"));
    }
    Ok(())
}

#[cfg(test)]
mod writer_tests {
    use super::{writer_loop, OutboundFrame, WRITE_BATCH_BYTES};
    use std::pin::Pin;
    use std::sync::{Arc, Mutex};
    use std::task::{Context, Poll};
    use tokio::io::AsyncWrite;
    use tokio::sync::mpsc;

    /// Takes everything it is given and notes the size of each write.
    #[derive(Clone, Default)]
    struct Recorder {
        writes: Arc<Mutex<Vec<usize>>>,
        bytes: Arc<Mutex<Vec<u8>>>,
    }

    impl AsyncWrite for Recorder {
        fn poll_write(
            self: Pin<&mut Self>,
            _: &mut Context<'_>,
            buffer: &[u8],
        ) -> Poll<std::io::Result<usize>> {
            self.writes.lock().unwrap().push(buffer.len());
            self.bytes.lock().unwrap().extend_from_slice(buffer);
            Poll::Ready(Ok(buffer.len()))
        }
        fn poll_flush(self: Pin<&mut Self>, _: &mut Context<'_>) -> Poll<std::io::Result<()>> {
            Poll::Ready(Ok(()))
        }
        fn poll_shutdown(self: Pin<&mut Self>, _: &mut Context<'_>) -> Poll<std::io::Result<()>> {
            Poll::Ready(Ok(()))
        }
    }

    async fn written(payloads: Vec<Vec<u8>>) -> (Vec<usize>, Vec<u8>) {
        let (sender, receiver) = mpsc::channel(64);
        for payload in payloads {
            sender
                .send(OutboundFrame { payload, ack: None })
                .await
                .unwrap();
        }
        drop(sender);
        let recorder = Recorder::default();
        writer_loop(recorder.clone(), receiver).await.unwrap();
        let writes = recorder.writes.lock().unwrap().clone();
        let bytes = recorder.bytes.lock().unwrap().clone();
        (writes, bytes)
    }

    fn framed(payloads: &[Vec<u8>]) -> Vec<u8> {
        let mut bytes = Vec::new();
        for payload in payloads {
            bytes.extend_from_slice(&(payload.len() as u32).to_le_bytes());
            bytes.extend_from_slice(payload);
        }
        bytes
    }

    /// Small frames are joined so they go out in one write. A large frame
    /// joined with them was copied whole into the batch, a second copy of
    /// tens of megabytes for a big preview: it goes out by itself, its
    /// length and then its own bytes, and the order of the frames stays.
    #[tokio::test]
    async fn a_large_frame_is_written_by_itself_and_small_ones_are_joined() {
        let large = vec![7u8; 2 * WRITE_BATCH_BYTES];
        let payloads = vec![vec![1u8; 10], vec![2u8; 20], large.clone(), vec![3u8; 30]];

        let (writes, bytes) = written(payloads.clone()).await;

        // A frame that goes out alone is its length and then its bytes.
        assert_eq!(writes, [14 + 24, 4, large.len(), 4, 30]);
        assert_eq!(bytes, framed(&payloads));
    }

    /// The limit of a batch is looked at before a frame is added to it, not
    /// after: a batch that is already full takes nothing more.
    #[tokio::test]
    async fn a_full_batch_takes_no_further_frame() {
        let half = vec![5u8; WRITE_BATCH_BYTES / 2];
        let payloads = vec![half.clone(), half.clone(), half.clone()];

        let (writes, bytes) = written(payloads.clone()).await;

        assert_eq!(writes, [2 * (half.len() + 4), 4, half.len()]);
        assert_eq!(bytes, framed(&payloads));
    }
}
