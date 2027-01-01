//! Offline pilot only. The parent authenticates both inputs and the expected
//! target independently. This worker accepts one request and no file paths.
#![forbid(unsafe_code)]

use std::io::{self, Read, Write};
use std::process::ExitCode;
use zstd::zstd_safe::{self as z, CParameter, FrameHeaderStatus, FrameType};

const WINDOW_LOG: u32 = 23;
const LIMIT: usize = 1 << WINDOW_LOG;

enum Mode {
    Encode,
    Decode,
}

fn invalid() -> io::Error {
    io::ErrorKind::InvalidData.into()
}

fn buffer(size: usize) -> io::Result<Vec<u8>> {
    let mut bytes = Vec::new();
    bytes
        .try_reserve_exact(size)
        .map_err(|_| io::ErrorKind::OutOfMemory)?;
    bytes.resize(size, 0);
    Ok(bytes)
}

fn check_frame(patch: &[u8], expected: usize) -> io::Result<()> {
    let Ok(FrameHeaderStatus::Complete(header)) = z::get_frame_header(patch) else {
        return Err(invalid());
    };
    // Reject skippable, unbounded and concatenated frames. In particular,
    // never allocate from a size supplied by the compression format.
    if !matches!(header.frameType, FrameType::ZSTD_frame)
        || header.frameContentSize != expected as u64
        || !(1..=LIMIT as u64).contains(&header.windowSize)
        || header.checksumFlag != 1
        || header.dictID != 0
        || z::find_frame_compressed_size(patch) != Ok(patch.len())
    {
        return Err(invalid());
    }
    Ok(())
}

fn encode(base: &[u8], target: &[u8]) -> io::Result<Vec<u8>> {
    let mut encoder = z::CCtx::try_create().ok_or(io::ErrorKind::OutOfMemory)?;
    for parameter in [
        CParameter::CompressionLevel(3),
        CParameter::WindowLog(WINDOW_LOG),
        CParameter::ContentSizeFlag(true),
        CParameter::ChecksumFlag(true),
    ] {
        encoder.set_parameter(parameter).map_err(|_| invalid())?;
    }
    let mut patch = buffer(z::compress_bound(target.len()).min(LIMIT))?;
    // A raw prefix treats even a file beginning with dictionary magic as data.
    let written = encoder
        .compress_with_prefix(&mut patch[..], target, base)
        .map_err(|_| invalid())?;
    patch.truncate(written);
    check_frame(&patch, target.len())?;
    Ok(patch)
}

fn decode(base: &[u8], patch: &[u8], expected: usize) -> io::Result<Vec<u8>> {
    check_frame(patch, expected)?;
    let mut decoder = z::DCtx::try_create().ok_or(io::ErrorKind::OutOfMemory)?;
    decoder.ref_prefix(base).map_err(|_| invalid())?;
    let mut target = buffer(expected)?;
    let written = decoder
        .decompress(&mut target[..], patch)
        .map_err(|_| invalid())?;
    if written != expected {
        return Err(invalid());
    }
    Ok(target)
}

fn length(input: &mut impl Read) -> io::Result<usize> {
    let mut bytes = [0; 4];
    input.read_exact(&mut bytes)?;
    let size = u32::from_le_bytes(bytes) as usize;
    if !(1..=LIMIT).contains(&size) {
        return Err(invalid());
    }
    Ok(size)
}

fn run(mode: Mode, mut input: impl Read, mut output: impl Write) -> io::Result<()> {
    let mut magic = [0; 4];
    input.read_exact(&mut magic)?;
    if &magic != b"SFD1" {
        return Err(invalid());
    }
    let base_len = length(&mut input)?;
    let payload_len = length(&mut input)?;
    let expected = length(&mut input)?;
    if matches!(mode, Mode::Encode) && payload_len != expected {
        return Err(invalid());
    }
    let mut base = buffer(base_len)?;
    let mut payload = buffer(payload_len)?;
    input.read_exact(&mut base)?;
    input.read_exact(&mut payload)?;
    if input.read(&mut [0])? != 0 {
        return Err(invalid());
    }
    let result = match mode {
        Mode::Encode => encode(&base, &payload)?,
        Mode::Decode => decode(&base, &payload, expected)?,
    };
    output.write_all(&result)?;
    output.flush()
}

fn main() -> ExitCode {
    let mut args = std::env::args_os().skip(1);
    let mode = match (args.next().as_deref().and_then(|s| s.to_str()), args.next()) {
        (Some("encode"), None) => Mode::Encode,
        (Some("decode"), None) => Mode::Decode,
        _ => return ExitCode::from(2),
    };
    match run(mode, io::stdin().lock(), io::stdout().lock()) {
        Ok(()) => ExitCode::SUCCESS,
        Err(_) => ExitCode::from(3),
    }
}

#[cfg(test)]
mod tests;
