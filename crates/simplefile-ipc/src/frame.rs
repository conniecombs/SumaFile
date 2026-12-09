//! Length-prefixed JSON-RPC frames: `uint32 LE | UTF-8 JSON`.

use crate::MAX_FRAME_BYTES;

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum FrameError {
    Oversize { length: u32 },
    UnexpectedEof,
    Io(String),
}

impl std::fmt::Display for FrameError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Oversize { length } => {
                write!(f, "frame length {length} exceeds {MAX_FRAME_BYTES}")
            }
            Self::UnexpectedEof => write!(f, "unexpected end of stream"),
            Self::Io(message) => write!(f, "{message}"),
        }
    }
}

impl std::error::Error for FrameError {}

pub fn decode_length(header: [u8; 4]) -> Result<u32, FrameError> {
    let length = u32::from_le_bytes(header);
    if length > MAX_FRAME_BYTES {
        return Err(FrameError::Oversize { length });
    }
    Ok(length)
}

pub fn encode_frame(payload: &[u8]) -> Result<Vec<u8>, FrameError> {
    let length =
        u32::try_from(payload.len()).map_err(|_| FrameError::Oversize { length: u32::MAX })?;
    if length > MAX_FRAME_BYTES {
        return Err(FrameError::Oversize { length });
    }
    let mut frame = Vec::with_capacity(4 + payload.len());
    frame.extend_from_slice(&length.to_le_bytes());
    frame.extend_from_slice(payload);
    Ok(frame)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn encodes_and_decodes_small_payload() {
        let payload = br#"{"jsonrpc":"2.0"}"#;
        let frame = encode_frame(payload).unwrap();
        assert_eq!(&frame[..4], &(payload.len() as u32).to_le_bytes());
        assert_eq!(
            decode_length(frame[..4].try_into().unwrap()).unwrap(),
            payload.len() as u32
        );
        assert_eq!(&frame[4..], payload);
    }

    /// Whatever four bytes begin a frame, they are a length within the
    /// limit or they are refused: a peer that sends anything at all cannot
    /// make the reader allocate more than a frame may hold. Every header
    /// with one byte set, every header around the limit, and some hundred
    /// thousand others, the same on every run.
    #[test]
    fn any_four_bytes_are_a_length_within_the_limit_or_refused() {
        let mut headers: Vec<[u8; 4]> = Vec::new();
        for byte in 0..4 {
            for value in 0..=255u8 {
                let mut header = [0u8; 4];
                header[byte] = value;
                headers.push(header);
            }
        }
        for near in MAX_FRAME_BYTES.saturating_sub(3)..=MAX_FRAME_BYTES.saturating_add(3) {
            headers.push(near.to_le_bytes());
        }
        // SUMAFILE_FUZZ_CASES: how many times the usual number, when a run of
        // CI asks for a deeper test; anything but a number from 1 to 1000 is once.
        let times = std::env::var("SUMAFILE_FUZZ_CASES")
            .ok()
            .and_then(|value| value.trim().parse::<u32>().ok())
            .filter(|times| (1..=1000).contains(times))
            .unwrap_or(1);
        let mut state = 0x9e37_79b9_u32;
        for _ in 0..100_000 * times {
            // A xorshift: the numbers of a run are those of every run.
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            headers.push(state.to_le_bytes());
        }
        let (mut taken, mut refused) = (0, 0);
        for header in headers {
            let said = u32::from_le_bytes(header);
            match decode_length(header) {
                Ok(length) => {
                    assert_eq!(length, said);
                    assert!(length <= MAX_FRAME_BYTES, "{length} was taken");
                    taken += 1;
                }
                Err(FrameError::Oversize { length }) => {
                    assert_eq!(length, said);
                    assert!(length > MAX_FRAME_BYTES, "{length} was refused");
                    refused += 1;
                }
                Err(other) => panic!("{said}: {other}"),
            }
        }
        assert!(
            taken > 100 && refused > 100,
            "{taken} taken, {refused} refused"
        );
    }

    /// What is put in a frame is what its length says and what follows it,
    /// for payloads of every small size and of some large ones.
    #[test]
    fn a_frame_is_its_payloads_length_and_its_payload() {
        let sizes = (0..=300usize).chain([4095, 4096, 4097, 65_535, 65_536, 1 << 20]);
        for size in sizes {
            let payload: Vec<u8> = (0..size).map(|index| (index * 31 + size) as u8).collect();
            let frame = encode_frame(&payload).unwrap();
            assert_eq!(frame.len(), 4 + size);
            let length = decode_length(frame[..4].try_into().unwrap()).unwrap();
            assert_eq!(length as usize, size);
            assert_eq!(&frame[4..], payload.as_slice(), "a payload of {size} bytes");
        }
    }

    #[test]
    fn rejects_oversize_length_prefix() {
        let header = (MAX_FRAME_BYTES + 1).to_le_bytes();
        assert!(matches!(
            decode_length(header),
            Err(FrameError::Oversize { .. })
        ));
    }
}
