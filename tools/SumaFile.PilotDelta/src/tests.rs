use super::*;

fn request(base: &[u8], payload: &[u8], expected: usize) -> Vec<u8> {
    let mut message = b"SFD1".to_vec();
    for value in [base.len(), payload.len(), expected] {
        message.extend((value as u32).to_le_bytes());
    }
    message.extend(base);
    message.extend(payload);
    message
}

fn accepted(mode: Mode, message: &[u8]) -> Vec<u8> {
    let mut output = Vec::new();
    run(mode, message, &mut output).unwrap();
    output
}

fn refused(mode: Mode, message: &[u8]) {
    let mut output = Vec::new();
    assert!(run(mode, message, &mut output).is_err());
    assert!(output.is_empty());
}

fn noise(size: usize) -> Vec<u8> {
    let mut seed = 17u32;
    (0..size)
        .map(|_| {
            seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
            (seed >> 24) as u8
        })
        .collect()
}

#[test]
fn roundtrip_uses_the_raw_base_and_detects_wrong_content() {
    let mut base = noise(64 * 1024);
    base[..4].copy_from_slice(&[0x37, 0xa4, 0x30, 0xec]); // Trained dictionary magic.
    let mut target = base.clone();
    target.splice(512..515, *b"new build");
    let message = request(&base, &target, target.len());
    let patch = accepted(Mode::Encode, &message);
    assert_eq!(patch, accepted(Mode::Encode, &message));
    assert!(patch.len() < target.len() / 10);
    let restore = request(&base, &patch, target.len());
    assert_eq!(accepted(Mode::Decode, &restore), target);
    base.fill(0);
    refused(Mode::Decode, &request(&base, &patch, target.len()));
}

#[test]
fn accepts_boundaries_and_refuses_an_incompressible_oversize_frame() {
    for size in [1, 255, 256, 1024, LIMIT] {
        let target = vec![42; size];
        let patch = accepted(Mode::Encode, &request(b"x", &target, size));
        assert_eq!(accepted(Mode::Decode, &request(b"x", &patch, size)), target);
    }
    refused(Mode::Encode, &request(b"x", &noise(LIMIT), LIMIT));
}

#[test]
fn rejects_zero_and_excessive_lengths_in_each_field_before_reading() {
    for offset in [4, 8, 12] {
        for value in [0, LIMIT as u32 + 1, u32::MAX] {
            let mut msg = request(b"x", b"y", 1);
            msg[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
            for mode in [Mode::Encode, Mode::Decode] {
                let mut input = msg.as_slice();
                let mut output = Vec::new();
                let err = run(mode, &mut input, &mut output).unwrap_err();
                assert_eq!(err.kind(), io::ErrorKind::InvalidData);
                assert_eq!(input, &msg[offset + 4..]);
                assert!(output.is_empty());
            }
        }
    }
}

#[test]
fn accepts_only_one_complete_request() {
    let mut message = request(b"base", b"next", 4);
    for end in 0..message.len() {
        refused(Mode::Encode, &message[..end]);
    }
    refused(Mode::Encode, &request(b"base", b"next", 3));
    message[3] = b'2';
    refused(Mode::Encode, &message);
    message[3] = b'1';
    message.push(0);
    refused(Mode::Encode, &message);
}

#[test]
fn rejects_missing_content_size_or_checksum_and_oversized_window() {
    let target = vec![7; 1024];
    for (size, checksum) in [(false, true), (true, false)] {
        let mut encoder = z::CCtx::try_create().unwrap();
        encoder
            .set_parameter(CParameter::ContentSizeFlag(size))
            .unwrap();
        encoder
            .set_parameter(CParameter::ChecksumFlag(checksum))
            .unwrap();
        let mut patch = vec![0; z::compress_bound(target.len())];
        let written = encoder
            .compress_with_prefix(&mut patch[..], &target, b"base")
            .unwrap();
        patch.truncate(written);
        refused(Mode::Decode, &request(b"base", &patch, target.len()));
    }

    // Change the 1 KiB single-segment frame to an explicit 16 MiB window.
    // Its output length and data checksum are still accurate.
    let mut patch = encode(b"base", &target).unwrap();
    assert_eq!(patch[4], 0x64);
    patch[4] &= !0x20;
    patch.insert(5, (24 - 10) << 3);
    let Ok(FrameHeaderStatus::Complete(header)) = z::get_frame_header(&patch) else {
        panic!("test must contain a well-formed header");
    };
    assert_eq!(header.windowSize, 16 << 20);
    assert_eq!(header.frameContentSize, 1024);
    refused(Mode::Decode, &request(b"base", &patch, target.len()));
}

#[test]
fn rejects_concatenation_skippable_truncation_and_output_size_mismatches() {
    let patch = encode(b"base", b"target").unwrap();
    for end in 0..patch.len() {
        refused(Mode::Decode, &request(b"base", &patch[..end], 6));
    }
    for size in [1, 5, 7, 256, 65536, LIMIT - 1, LIMIT] {
        refused(Mode::Decode, &request(b"base", &patch, size));
    }
    let mut padded = patch.clone();
    padded.push(0);
    refused(Mode::Decode, &request(b"base", &padded, 6));
    refused(Mode::Decode, &request(b"base", &patch.repeat(2), 6));
    refused(
        Mode::Decode,
        &request(b"base", b"\x50\x2a\x4d\x18\x06\0\0\0target", 6),
    );
}

#[test]
fn every_single_bit_mutation_fails_closed_or_preserves_exact_bytes() {
    let target = noise(256);
    let mut patch = encode(b"base", &target).unwrap();
    for index in 0..patch.len() {
        for bit in 0..8 {
            patch[index] ^= 1 << bit;
            let message = request(b"base", &patch, target.len());
            let mut output = Vec::new();
            match run(Mode::Decode, &message[..], &mut output) {
                Ok(()) => assert_eq!(output, target),
                Err(_) => assert!(output.is_empty()),
            }
            patch[index] ^= 1 << bit;
        }
    }
}
