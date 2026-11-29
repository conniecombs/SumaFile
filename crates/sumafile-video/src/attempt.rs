//! Which attempt is made, and what a thumbnail reports about who decoded it.
//!
//! A thumbnail is tried with the graphics device first, when the request
//! allows it and a device exists, and without it second. "Hardware" means
//! one thing only: the decoded frame arrived as a texture on the graphics
//! card. Windows decodes on the processor without any error when it has no
//! hardware decoder for a file, so the attempt alone says nothing.

use sumafile_media_client::protocol::{Decoder, SoftwareReason};

/// Whether Windows has a graphics device that can decode video.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Device {
    Ready,
    Missing,
}

/// One attempt at a thumbnail.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Step {
    WithDevice,
    WithoutDevice,
}

/// Microsoft's vendor number, which Windows' own adapters carry: the
/// software renderer (the Basic Render Driver), the Basic Display Adapter,
/// and the adapters of virtual machines and remote sessions.
pub const MICROSOFT_VENDOR: u32 = 0x1414;

/// Whether an adapter can decode video in hardware, from its vendor number
/// and whether Windows flags it as software. Windows' own adapters never
/// can, flagged or not: on a PC whose display driver is missing or off, and
/// on a virtual machine without a graphics card, the software renderer is
/// the main adapter and carries no software flag. A device made on it would
/// only pretend, and every attempt with it would fail or decode on the
/// processor all the same.
pub fn decodes_video(vendor: u32, flagged_software: bool) -> bool {
    !flagged_software && vendor != MICROSOFT_VENDOR
}

/// The attempt to make first. `hardware`: the request allows the graphics
/// card. When an attempt with the device fails, the one without it follows.
pub fn first_step(hardware: bool, device: Device) -> Step {
    if hardware && device == Device::Ready {
        Step::WithDevice
    } else {
        Step::WithoutDevice
    }
}

/// How attempts with the device have gone lately. A device that fails on
/// one video after another (a broken driver, a decoder that takes no file
/// of the folder's kind) is rested: the next videos are decoded without it,
/// and then it is tried once more. Without this every thumbnail of such a
/// folder would pay for two attempts.
///
/// A failure counts only when the attempt without the device then worked:
/// a video nothing can decode says nothing about the device.
#[derive(Debug, Default)]
pub struct Trust {
    /// Failures since the last attempt that worked.
    failures: u32,
    /// Requests still to be answered without the device.
    resting: u32,
    /// How long the last rest was; none yet when zero.
    last_rest: u32,
}

impl Trust {
    /// This many failures in a row rest the device.
    pub const FAILURES_BEFORE_A_REST: u32 = 3;
    /// The first rest, in requests.
    pub const FIRST_REST: u32 = 16;
    /// Each failure after a rest doubles the next one, up to this.
    pub const LONGEST_REST: u32 = 256;

    pub const fn new() -> Self {
        Self {
            failures: 0,
            resting: 0,
            last_rest: 0,
        }
    }

    /// Whether this request may try the device. A request told no is one of
    /// the rest.
    pub fn may_try(&mut self) -> bool {
        if self.resting == 0 {
            return true;
        }
        self.resting -= 1;
        false
    }

    /// An attempt with the device made a frame.
    pub fn worked(&mut self) {
        *self = Self::new();
    }

    /// An attempt with the device failed, and the one without it worked.
    pub fn failed(&mut self) {
        self.failures = self.failures.saturating_add(1);
        // Videos are decoded several at once: failures that arrive during a
        // rest began before it, and do not make it longer.
        if self.failures >= Self::FAILURES_BEFORE_A_REST && self.resting == 0 {
            self.last_rest = match self.last_rest {
                0 => Self::FIRST_REST,
                last => last.saturating_mul(2).min(Self::LONGEST_REST),
            };
            self.resting = self.last_rest;
        }
    }
}

/// What the thumbnail an attempt made reports. `step` is the attempt that
/// made it; `device_failed`: an attempt with the device came before and
/// failed, or the device is rested after failing on several videos in a
/// row; `frame_on_graphics_card`: the decoded frame arrived as a texture.
pub fn report(
    hardware: bool,
    device: Device,
    step: Step,
    device_failed: bool,
    frame_on_graphics_card: bool,
) -> (Decoder, Option<SoftwareReason>) {
    if step == Step::WithDevice && frame_on_graphics_card {
        return (Decoder::Hardware, None);
    }
    let reason = if !hardware {
        SoftwareReason::TurnedOff
    } else if device == Device::Missing {
        SoftwareReason::NoDevice
    } else if device_failed {
        SoftwareReason::HardwareFailed
    } else {
        SoftwareReason::NoHardwareDecoder
    };
    (Decoder::Software, Some(reason))
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Windows' own adapters render in software, or pass a virtual machine's
    /// or a remote session's picture on: none of them decodes video. A
    /// virtual machine without a graphics card shows its software renderer
    /// as the main adapter, and then without the software flag.
    #[test]
    fn only_a_graphics_cards_own_adapter_decodes_video() {
        const NVIDIA: u32 = 0x10DE;
        const AMD: u32 = 0x1002;
        const INTEL: u32 = 0x8086;
        const QUALCOMM: u32 = 0x4D4F_4351;

        for vendor in [NVIDIA, AMD, INTEL, QUALCOMM] {
            assert!(decodes_video(vendor, false), "{vendor:#x}");
            assert!(
                !decodes_video(vendor, true),
                "{vendor:#x} flagged as software"
            );
        }
        assert!(
            !decodes_video(MICROSOFT_VENDOR, true),
            "the software renderer"
        );
        assert!(
            !decodes_video(MICROSOFT_VENDOR, false),
            "the software renderer as the main adapter, a virtual machine's or a remote session's"
        );
    }

    #[test]
    fn the_first_attempt_uses_the_device_when_it_may_and_can() {
        assert_eq!(first_step(true, Device::Ready), Step::WithDevice);
        assert_eq!(first_step(true, Device::Missing), Step::WithoutDevice);
        assert_eq!(first_step(false, Device::Ready), Step::WithoutDevice);
        assert_eq!(first_step(false, Device::Missing), Step::WithoutDevice);
    }

    #[test]
    fn the_table() {
        // The graphics card decoded the frame.
        assert_eq!(
            report(true, Device::Ready, Step::WithDevice, false, true),
            (Decoder::Hardware, None)
        );
        // A device was given, and Windows decoded on the processor all the same.
        assert_eq!(
            report(true, Device::Ready, Step::WithDevice, false, false),
            (Decoder::Software, Some(SoftwareReason::NoHardwareDecoder))
        );
        // The attempt with the device failed; the one without it worked.
        assert_eq!(
            report(true, Device::Ready, Step::WithoutDevice, true, false),
            (Decoder::Software, Some(SoftwareReason::HardwareFailed))
        );
        // Windows has no graphics device that can decode video.
        assert_eq!(
            report(true, Device::Missing, Step::WithoutDevice, false, false),
            (Decoder::Software, Some(SoftwareReason::NoDevice))
        );
        // The switch is off, whatever the PC has.
        assert_eq!(
            report(false, Device::Ready, Step::WithoutDevice, false, false),
            (Decoder::Software, Some(SoftwareReason::TurnedOff))
        );
        assert_eq!(
            report(false, Device::Missing, Step::WithoutDevice, false, false),
            (Decoder::Software, Some(SoftwareReason::TurnedOff))
        );
    }

    #[test]
    fn a_frame_in_ordinary_memory_never_reports_hardware() {
        for hardware in [false, true] {
            for device in [Device::Ready, Device::Missing] {
                for step in [Step::WithDevice, Step::WithoutDevice] {
                    for first_step_failed in [false, true] {
                        let (decoder, reason) =
                            report(hardware, device, step, first_step_failed, false);

                        assert_eq!(decoder, Decoder::Software);
                        assert!(reason.is_some());
                    }
                }
            }
        }
    }

    fn fail(trust: &mut Trust, times: u32) {
        for _ in 0..times {
            assert!(trust.may_try());
            trust.failed();
        }
    }

    fn rest(trust: &mut Trust) -> u32 {
        let mut rested = 0;
        while !trust.may_try() {
            rested += 1;
            assert!(rested <= Trust::LONGEST_REST, "the rest never ends");
        }
        rested
    }

    /// A device whose driver fails on every video would cost every
    /// thumbnail two attempts.
    #[test]
    fn a_device_that_keeps_failing_is_rested_and_then_tried_again() {
        let mut trust = Trust::new();

        fail(&mut trust, Trust::FAILURES_BEFORE_A_REST);

        assert_eq!(rest(&mut trust), Trust::FIRST_REST);
        // `rest` ended on the request that may try it again.
    }

    #[test]
    fn fewer_failures_in_a_row_do_not_rest_the_device() {
        let mut trust = Trust::new();

        fail(&mut trust, Trust::FAILURES_BEFORE_A_REST - 1);

        assert!(trust.may_try());
    }

    #[test]
    fn a_success_forgets_the_failures() {
        let mut trust = Trust::new();
        fail(&mut trust, Trust::FAILURES_BEFORE_A_REST - 1);

        trust.worked();
        fail(&mut trust, Trust::FAILURES_BEFORE_A_REST - 1);

        assert!(trust.may_try(), "the failures were not in a row");
    }

    #[test]
    fn a_failure_after_a_rest_makes_the_next_rest_twice_as_long_up_to_a_limit() {
        let mut trust = Trust::new();
        fail(&mut trust, Trust::FAILURES_BEFORE_A_REST);
        let mut expected = Trust::FIRST_REST;

        for _ in 0..8 {
            assert_eq!(rest(&mut trust), expected);
            // The one attempt after the rest fails too.
            trust.failed();
            expected = (expected * 2).min(Trust::LONGEST_REST);
        }
        assert_eq!(expected, Trust::LONGEST_REST);
    }

    #[test]
    fn a_success_after_a_rest_starts_over() {
        let mut trust = Trust::new();
        fail(&mut trust, Trust::FAILURES_BEFORE_A_REST);
        rest(&mut trust);
        trust.failed();
        rest(&mut trust);

        trust.worked();
        fail(&mut trust, Trust::FAILURES_BEFORE_A_REST);

        assert_eq!(rest(&mut trust), Trust::FIRST_REST);
    }

    /// Several videos are decoded at once, so more attempts than the limit
    /// can fail before any of them is counted: the rest is not made longer
    /// by failures that began before it.
    #[test]
    fn failures_that_come_in_together_count_as_one_run() {
        let mut trust = Trust::new();
        for _ in 0..Trust::FAILURES_BEFORE_A_REST + 2 {
            assert!(trust.may_try());
        }

        for _ in 0..Trust::FAILURES_BEFORE_A_REST + 2 {
            trust.failed();
        }

        assert_eq!(rest(&mut trust), Trust::FIRST_REST);
    }

    /// A rested device is why the processor decoded, as a failed attempt is.
    #[test]
    fn a_rested_device_reports_that_hardware_failed() {
        assert_eq!(
            report(true, Device::Ready, Step::WithoutDevice, true, false),
            (Decoder::Software, Some(SoftwareReason::HardwareFailed))
        );
    }

    /// Without the device no frame is on the card. Should one claim to be,
    /// the report still says software.
    #[test]
    fn only_an_attempt_with_the_device_can_report_hardware() {
        let (decoder, _) = report(true, Device::Ready, Step::WithoutDevice, true, true);

        assert_eq!(decoder, Decoder::Software);
    }
}
