// Ported from Oculante (https://github.com/woelper/oculante), Copyright (c) Johann Woelper, MIT licence. See LICENSE-oculante.txt.

//! TIFF, through the `tiff` library, for sample types the `image` library
//! does not take: 16 and 32 bits, floats, CMYK.

use super::{open, whole, Decoded};
use crate::limits::{check_budget, PIXEL_BUDGET_BYTES};
use crate::render::RenderError;
use image::metadata::Orientation;
use image::{DynamicImage, GrayAlphaImage, GrayImage, RgbImage, RgbaImage};
use std::path::Path;
use tiff::decoder::{Decoder, DecodingResult, Limits};
use tiff::tags::Tag;
use tiff::ColorType;

pub(super) fn decode(path: &Path) -> Result<Decoded, RenderError> {
    let budget = usize::try_from(PIXEL_BUDGET_BYTES).unwrap_or(usize::MAX);
    let mut limits = Limits::default();
    limits.decoding_buffer_size = budget;
    limits.intermediate_buffer_size = budget;
    let mut decoder = Decoder::new(open(path)?)
        .map_err(tiff_error)?
        .with_limits(limits);

    let (width, height) = decoder.dimensions().map_err(tiff_error)?;
    let colour = decoder.colortype().map_err(tiff_error)?;
    let (channels, bits) = match colour {
        ColorType::Gray(bits) => (1, bits),
        ColorType::GrayA(bits) => (2, bits),
        ColorType::RGB(bits) => (3, bits),
        ColorType::RGBA(bits) | ColorType::CMYK(bits) => (4, bits),
        other => {
            return Err(RenderError::Decode(format!(
                "This kind of TIFF ({other:?}) is not supported."
            )))
        }
    };
    // Samples of 1, 2 or 4 bits come packed several to a byte, and are not
    // unpacked here. Read as bytes they would be too few for the picture.
    if bits < 8 {
        return Err(RenderError::Decode(format!(
            "TIFF files with {bits}-bit samples are not supported."
        )));
    }
    // Samples that are not 8 or 16 bits pass through 32-bit floats.
    let sample_bytes = if bits <= 16 {
        bits.div_ceil(8).max(1)
    } else {
        4
    };
    check_budget(width, height, channels, sample_bytes)?;
    let orientation = decoder
        .get_tag_u32(Tag::Orientation)
        .ok()
        .and_then(|value| u8::try_from(value).ok())
        .and_then(Orientation::from_exif);

    let channels = usize::from(channels);
    let has_alpha = matches!(colour, ColorType::GrayA(_) | ColorType::RGBA(_));
    // What "fully opaque" is, for samples of fractions and of whole numbers.
    let floats = |samples: &mut dyn Iterator<Item = f32>, alpha_full: f32| {
        autoscale(
            &samples.collect::<Vec<_>>(),
            channels,
            has_alpha.then_some(alpha_full),
        )
    };
    let samples: Vec<u8> = match decoder.read_image().map_err(tiff_error)? {
        DecodingResult::U8(samples) => samples,
        // The photo as it is: each sample's high byte. Oculante spreads these
        // from the darkest to the brightest sample, which changes the picture.
        DecodingResult::U16(samples) => samples.iter().map(|sample| (sample >> 8) as u8).collect(),
        DecodingResult::F16(samples) => {
            floats(&mut samples.iter().map(|sample| f32::from(*sample)), 1.0)
        }
        DecodingResult::F32(samples) => floats(&mut samples.iter().copied(), 1.0),
        DecodingResult::F64(samples) => {
            floats(&mut samples.iter().map(|sample| *sample as f32), 1.0)
        }
        DecodingResult::U32(samples) => floats(
            &mut samples.iter().map(|sample| *sample as f32),
            u32::MAX as f32,
        ),
        DecodingResult::U64(samples) => floats(
            &mut samples.iter().map(|sample| *sample as f32),
            u64::MAX as f32,
        ),
        DecodingResult::I8(samples) => floats(
            &mut samples.iter().map(|sample| f32::from(*sample)),
            f32::from(i8::MAX),
        ),
        DecodingResult::I16(samples) => floats(
            &mut samples.iter().map(|sample| f32::from(*sample)),
            f32::from(i16::MAX),
        ),
        DecodingResult::I32(samples) => floats(
            &mut samples.iter().map(|sample| *sample as f32),
            i32::MAX as f32,
        ),
        DecodingResult::I64(samples) => floats(
            &mut samples.iter().map(|sample| *sample as f32),
            i64::MAX as f32,
        ),
    };

    let image = match colour {
        ColorType::Gray(_) => {
            GrayImage::from_raw(width, height, samples).map(DynamicImage::ImageLuma8)
        }
        ColorType::GrayA(_) => {
            GrayAlphaImage::from_raw(width, height, samples).map(DynamicImage::ImageLumaA8)
        }
        ColorType::RGB(_) => {
            RgbImage::from_raw(width, height, samples).map(DynamicImage::ImageRgb8)
        }
        ColorType::RGBA(_) => {
            RgbaImage::from_raw(width, height, samples).map(DynamicImage::ImageRgba8)
        }
        _ => RgbImage::from_raw(width, height, cmyk_to_rgb(&samples)).map(DynamicImage::ImageRgb8),
    };
    let mut image = image.ok_or_else(|| {
        RenderError::Decode("The TIFF file holds fewer pixels than its size says.".to_string())
    })?;
    if let Some(orientation) = orientation {
        image.apply_orientation(orientation);
    }
    Ok(whole(image))
}

/// Samples spread from the lowest (0) to the highest (255), `channels` to a
/// pixel. `alpha_full`: the last of them is opacity, and this value is fully
/// opaque; opacity keeps its own scale. Spread with the colours of a picture
/// brighter than white, an opaque picture came out nearly see-through.
fn autoscale(values: &[f32], channels: usize, alpha_full: Option<f32>) -> Vec<u8> {
    let channels = channels.max(1);
    let is_alpha = |index: usize| alpha_full.is_some() && index % channels == channels - 1;
    // Only real numbers say how dark and how bright the picture is: one
    // sample beyond every number made the range endless and the rest black.
    let mut lowest = f32::MAX;
    let mut highest = f32::MIN;
    for (index, value) in values.iter().enumerate() {
        if value.is_finite() && !is_alpha(index) {
            lowest = lowest.min(*value);
            highest = highest.max(*value);
        }
    }
    let range = highest - lowest;
    let unit = |value: f32| (value.clamp(0.0, 1.0) * 255.0) as u8;
    values
        .iter()
        .enumerate()
        .map(|(index, value)| {
            if is_alpha(index) {
                return unit(value / alpha_full.unwrap_or(1.0));
            }
            if !value.is_finite() {
                // Brighter than everything, darker than everything, or no
                // number at all.
                return if *value == f32::INFINITY { 255 } else { 0 };
            }
            if range > 0.0 {
                unit((value - lowest) / range)
            } else {
                // One value everywhere: shown as it is. Divided by a range
                // of zero it was no number, and the picture black.
                unit(*value)
            }
        })
        .collect()
}

/// Ink on paper to light on a screen, without a colour profile.
fn cmyk_to_rgb(inks: &[u8]) -> Vec<u8> {
    let mut colour = Vec::with_capacity(inks.len() / 4 * 3);
    for ink in inks.as_chunks::<4>().0 {
        let black = 255 - u32::from(ink[3]);
        for channel in &ink[..3] {
            colour.push(((255 - u32::from(*channel)) * black / 255) as u8);
        }
    }
    colour
}

fn tiff_error(error: tiff::TiffError) -> RenderError {
    match error {
        tiff::TiffError::LimitsExceeded => RenderError::TooLarge,
        other => RenderError::Decode(format!("The TIFF file could not be decoded: {other}")),
    }
}

#[cfg(test)]
mod tests {
    use crate::decoders::decode;
    use crate::render::{Purpose, RenderError};
    use crate::testing::Folder;
    use std::fs::File;
    use tiff::encoder::{colortype, TiffEncoder};
    use tiff::tags::Tag;

    const PREVIEW: Purpose = Purpose::Preview {
        max_dimension: 2560,
    };

    #[test]
    fn decodes_8_bit_rgb() {
        let folder = Folder::new("tiff-8");
        let path = folder.path("photo.tif");
        let pixels: Vec<u8> = (0..4 * 3 * 3).map(|value| (value * 7) as u8).collect();
        TiffEncoder::new(File::create(&path).unwrap())
            .unwrap()
            .write_image::<colortype::RGB8>(4, 3, &pixels)
            .unwrap();

        let decoded = decode(&path, "tif", PREVIEW).unwrap();

        assert_eq!(decoded.full_size, (4, 3));
        assert_eq!(decoded.image.to_rgb8().into_raw(), pixels);
    }

    /// A 16-bit photo must look like the photo: each sample's high byte, not
    /// a stretch to the darkest and brightest sample.
    #[test]
    fn decodes_16_bit_by_its_high_byte() {
        let folder = Folder::new("tiff-16");
        let path = folder.path("deep.tiff");
        let pixels: [u16; 6] = [0, 0x8000, 0xFFFF, 0x0100, 0x4000, 0xC000];
        TiffEncoder::new(File::create(&path).unwrap())
            .unwrap()
            .write_image::<colortype::RGB16>(2, 1, &pixels)
            .unwrap();

        let decoded = decode(&path, "tiff", PREVIEW).unwrap().image.to_rgb8();

        assert_eq!(decoded.into_raw(), [0, 0x80, 0xFF, 0x01, 0x40, 0xC0]);
    }

    /// Float samples have no fixed range; they are spread from the lowest to
    /// the highest, as Oculante shows them.
    #[test]
    fn decodes_float_samples_spread_over_their_range() {
        let folder = Folder::new("tiff-float");
        let path = folder.path("field.tif");
        let samples: [f32; 4] = [-1.0, 0.0, 1.0, 3.0];
        TiffEncoder::new(File::create(&path).unwrap())
            .unwrap()
            .write_image::<colortype::Gray32Float>(2, 2, &samples)
            .unwrap();

        let decoded = decode(&path, "tif", PREVIEW).unwrap().image.to_luma8();

        assert_eq!(decoded.into_raw(), [0, 63, 127, 255]);
    }

    #[test]
    fn decodes_cmyk_as_colour() {
        let folder = Folder::new("tiff-cmyk");
        let path = folder.path("print.tif");
        // Magenta and yellow ink: red. No ink: white. Black ink: black.
        let inks: [u8; 12] = [0, 255, 255, 0, 0, 0, 0, 0, 0, 0, 0, 255];
        TiffEncoder::new(File::create(&path).unwrap())
            .unwrap()
            .write_image::<colortype::CMYK8>(3, 1, &inks)
            .unwrap();

        let decoded = decode(&path, "tif", PREVIEW).unwrap().image.to_rgb8();

        assert_eq!(decoded.into_raw(), [255, 0, 0, 255, 255, 255, 0, 0, 0]);
    }

    #[test]
    fn a_tiff_is_turned_by_its_orientation() {
        let folder = Folder::new("tiff-turned");
        let path = folder.path("portrait.tif");
        let mut encoder = TiffEncoder::new(File::create(&path).unwrap()).unwrap();
        let mut image = encoder.new_image::<colortype::RGB8>(2, 1).unwrap();
        // 6: the picture's top is the file's right-hand side.
        image.encoder().write_tag(Tag::Orientation, 6u16).unwrap();
        image.write_data(&[255, 0, 0, 0, 0, 255]).unwrap();

        let decoded = decode(&path, "tif", PREVIEW).unwrap();

        assert_eq!(decoded.full_size, (1, 2));
        let pixels = decoded.image.to_rgb8();
        assert_eq!(pixels.get_pixel(0, 0).0, [255, 0, 0]);
        assert_eq!(pixels.get_pixel(0, 1).0, [0, 0, 255]);
    }

    /// A grey TIFF of `bits` bits a sample, its rows packed into bytes, as
    /// scans and faxes are stored. The encoder writes whole bytes only.
    fn packed_grey(width: u16, height: u16, bits: u16) -> Vec<u8> {
        let row_bytes = (usize::from(width) * usize::from(bits)).div_ceil(8);
        let data = vec![0xAA; row_bytes * usize::from(height)];
        let entries: [(u16, u16, u32); 9] = [
            (256, 3, u32::from(width)),
            (257, 3, u32::from(height)),
            (258, 3, u32::from(bits)),
            (259, 3, 1),   // not compressed
            (262, 3, 1),   // zero is black
            (273, 4, 122), // the data follows this directory
            (277, 3, 1),   // one sample a pixel
            (278, 3, u32::from(height)),
            (279, 4, data.len() as u32),
        ];
        let mut file = b"II\x2a\x00\x08\x00\x00\x00".to_vec();
        file.extend_from_slice(&(entries.len() as u16).to_le_bytes());
        for (tag, kind, value) in entries {
            file.extend_from_slice(&tag.to_le_bytes());
            file.extend_from_slice(&kind.to_le_bytes());
            file.extend_from_slice(&1u32.to_le_bytes());
            file.extend_from_slice(&value.to_le_bytes());
        }
        file.extend_from_slice(&0u32.to_le_bytes());
        assert_eq!(file.len(), 122);
        file.extend_from_slice(&data);
        file
    }

    /// Such a file is sound. This decoder does not unpack it, and says so.
    #[test]
    fn a_tiff_of_less_than_8_bits_a_sample_says_what_is_unsupported() {
        let folder = Folder::new("tiff-bits");
        for bits in [1, 2, 4] {
            let path = folder.write("scan.tif", &packed_grey(16, 2, bits));

            let error = decode(&path, "tif", PREVIEW).err();

            let Some(RenderError::Decode(message)) = &error else {
                panic!("{bits} bits: {error:?}");
            };
            assert!(
                message.contains(&format!("{bits}-bit samples")),
                "{bits} bits: {message}"
            );
        }
    }

    #[test]
    fn a_truncated_tiff_answers_decode() {
        let folder = Folder::new("tiff-cut");
        let path = folder.path("photo.tif");
        TiffEncoder::new(File::create(&path).unwrap())
            .unwrap()
            .write_image::<colortype::RGB8>(64, 64, &vec![9u8; 64 * 64 * 3])
            .unwrap();
        let whole = std::fs::read(&path).unwrap();
        let cut = folder.write("cut.tif", &whole[..200]);
        let text = folder.write("text.tif", b"no TIFF here");

        let cut = decode(&cut, "tif", PREVIEW).err();
        let text = decode(&text, "tif", PREVIEW).err();

        assert!(matches!(cut, Some(RenderError::Decode(_))), "{cut:?}");
        assert!(matches!(text, Some(RenderError::Decode(_))), "{text:?}");
    }

    /// One value everywhere has no darkest and brightest to spread between:
    /// it is shown as it is, not as black (the division by a range of zero
    /// gave no number at all).
    #[test]
    fn a_picture_of_one_value_is_not_black() {
        assert_eq!(super::autoscale(&[0.5; 4], 1, None), [127; 4]);
        assert_eq!(super::autoscale(&[7.0; 3], 3, None), [255; 3]);
    }

    /// A sample that is no number, or beyond every number, does not take the
    /// rest of the picture with it.
    #[test]
    fn samples_beyond_every_number_leave_the_others_as_they_are() {
        assert_eq!(
            super::autoscale(
                &[0.0, 1.0, f32::INFINITY, f32::NEG_INFINITY, f32::NAN],
                1,
                None
            ),
            [0, 255, 255, 0, 0]
        );
    }

    /// Opacity is not light: it keeps its own scale. Spread with the colours
    /// of a picture brighter than white, an opaque picture came out nearly
    /// see-through.
    #[test]
    fn opacity_is_not_spread_with_the_colours() {
        let bright_and_opaque = [0.0, 0.0, 0.0, 1.0, 4.0, 4.0, 4.0, 1.0];

        assert_eq!(
            super::autoscale(&bright_and_opaque, 4, Some(1.0)),
            [0, 0, 0, 255, 255, 255, 255, 255]
        );
        // Whole numbers have their own "fully opaque".
        assert_eq!(
            super::autoscale(&[10.0, 65535.0, 20.0, 65535.0], 2, Some(65535.0)),
            [0, 255, 255, 255]
        );
    }
}
