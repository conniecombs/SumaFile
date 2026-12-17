//! Which attempt is made, and what a thumbnail reports about who decoded it.
//!
//! A thumbnail is tried with the graphics device first, when the request
//! allows it and a device exists, and without it second. "Hardware" means
//! one thing only: the decoded frame arrived as a texture on the graphics
//! card. Windows decodes on the processor without any error when it has no
//! hardware decoder for a file, so the attempt alone says nothing.

use std::sync::{Mutex, MutexGuard, PoisonError};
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
/// and then it is tried again. Without this every thumbnail of such a
/// folder would pay for two attempts.
///
/// A failure counts only when the attempt without the device then worked:
/// a video nothing can decode says nothing about the device. Only a frame
/// that arrived on the card clears the failures: a frame Windows decoded on
/// the processor, device or no device, says nothing about it either.
#[derive(Debug, Default, PartialEq, Eq)]
pub struct Trust {
    /// Failures since the last frame from the card.
    failures: u32,
    /// Requests still to be answered without the device.
    resting: u32,
    /// How long the last rest was; none yet when zero.
    last_rest: u32,
    /// How many rests have begun. An attempt carries the number it started
    /// under, see [`Ticket`].
    rests: u32,
}

/// Leave to try the device, and when it was given. Videos are decoded
/// several at once: an attempt that fails after a rest has begun started
/// before it, among the failures that rest already answers.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Ticket(u32);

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
            rests: 0,
        }
    }

    /// Whether this request may try the device. A request told no is one of
    /// the rest.
    pub fn may_try(&mut self) -> Option<Ticket> {
        if self.resting == 0 {
            return Some(Ticket(self.rests));
        }
        self.resting -= 1;
        None
    }

    /// An attempt with the device made a frame on the card. This also ends
    /// a rest: the attempt began before it, and the device works.
    pub fn worked(&mut self) {
        self.failures = 0;
        self.resting = 0;
        self.last_rest = 0;
    }

    /// An attempt with the device failed, and the one without it worked.
    pub fn failed(&mut self, ticket: Ticket) {
        if ticket.0 != self.rests {
            return;
        }
        self.failures = self.failures.saturating_add(1);
        if self.failures >= Self::FAILURES_BEFORE_A_REST {
            self.last_rest = match self.last_rest {
                0 => Self::FIRST_REST,
                last => last.saturating_mul(2).min(Self::LONGEST_REST),
            };
            self.resting = self.last_rest;
            self.rests = self.rests.wrapping_add(1);
        }
    }
}

/// What the attempts for one thumbnail came to.
#[derive(Debug, PartialEq, Eq)]
pub struct Outcome<F> {
    pub frame: F,
    /// The attempt that made the frame.
    pub step: Step,
    /// An attempt with the device failed for this video, or the device is
    /// rested after failing on several videos in a row.
    pub device_failed: bool,
}

/// Makes the attempts for one thumbnail: with the device when the request
/// allows it, a device exists and it is not resting, and without it when
/// that attempt is not made or fails. `trust` is told how the device did,
/// and is never held while an attempt runs. The error is the second
/// attempt's. The decoder callback returns None for raw frames. A reader may
/// reject the device for these even though no decoder was involved.
pub fn run<F, E>(
    hardware: bool,
    device: Device,
    trust: &Mutex<Trust>,
    with_device: impl FnOnce() -> Result<F, E>,
    without_device: impl FnOnce() -> Result<F, E>,
    decoder: impl Fn(&F) -> Option<Decoder>,
) -> Result<Outcome<F>, E> {
    fn locked(trust: &Mutex<Trust>) -> MutexGuard<'_, Trust> {
        trust.lock().unwrap_or_else(PoisonError::into_inner)
    }

    let mut failed_under = None;
    let mut device_failed = false;
    if first_step(hardware, device) == Step::WithDevice {
        let ticket = locked(trust).may_try();
        device_failed = true;
        if let Some(ticket) = ticket {
            if let Ok(frame) = with_device() {
                if decoder(&frame) == Some(Decoder::Hardware) {
                    locked(trust).worked();
                }
                return Ok(Outcome {
                    frame,
                    step: Step::WithDevice,
                    device_failed: false,
                });
            }
            failed_under = Some(ticket);
        }
    }
    let frame = without_device()?;
    if decoder(&frame).is_none() {
        // A raw stream cannot establish that a hardware decoder failed.
        device_failed = false;
    } else if let Some(ticket) = failed_under {
        // The video decodes without the device, so the device was at fault.
        locked(trust).failed(ticket);
    }
    Ok(Outcome {
        frame,
        step: Step::WithoutDevice,
        device_failed,
    })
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
    use std::sync::Mutex;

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
            let ticket = trust.may_try().expect("the device may be tried");
            trust.failed(ticket);
        }
    }

    /// Answers requests until one may try the device, and says how many
    /// were told no.
    fn rest(trust: &mut Trust) -> (u32, Ticket) {
        let mut rested = 0;
        loop {
            if let Some(ticket) = trust.may_try() {
                return (rested, ticket);
            }
            rested += 1;
            assert!(rested <= Trust::LONGEST_REST, "the rest never ends");
        }
    }

    /// A device whose driver fails on every video would cost every
    /// thumbnail two attempts.
    #[test]
    fn a_device_that_keeps_failing_is_rested_and_then_tried_again() {
        let mut trust = Trust::new();

        fail(&mut trust, Trust::FAILURES_BEFORE_A_REST);

        assert_eq!(rest(&mut trust).0, Trust::FIRST_REST);
    }

    #[test]
    fn fewer_failures_in_a_row_do_not_rest_the_device() {
        let mut trust = Trust::new();

        fail(&mut trust, Trust::FAILURES_BEFORE_A_REST - 1);

        assert!(trust.may_try().is_some());
    }

    #[test]
    fn a_success_forgets_the_failures() {
        let mut trust = Trust::new();
        fail(&mut trust, Trust::FAILURES_BEFORE_A_REST - 1);

        trust.worked();
        fail(&mut trust, Trust::FAILURES_BEFORE_A_REST - 1);

        assert!(trust.may_try().is_some(), "the failures were not in a row");
    }

    #[test]
    fn a_failure_after_a_rest_makes_the_next_rest_twice_as_long_up_to_a_limit() {
        let mut trust = Trust::new();
        fail(&mut trust, Trust::FAILURES_BEFORE_A_REST);
        let mut expected = Trust::FIRST_REST;

        for _ in 0..8 {
            let (rested, ticket) = rest(&mut trust);
            assert_eq!(rested, expected);
            // The attempt after the rest fails too.
            trust.failed(ticket);
            expected = (expected * 2).min(Trust::LONGEST_REST);
        }
        assert_eq!(expected, Trust::LONGEST_REST);
    }

    #[test]
    fn a_success_after_a_rest_starts_over() {
        let mut trust = Trust::new();
        fail(&mut trust, Trust::FAILURES_BEFORE_A_REST);
        let (_, ticket) = rest(&mut trust);
        trust.failed(ticket);
        rest(&mut trust);

        trust.worked();
        fail(&mut trust, Trust::FAILURES_BEFORE_A_REST);

        assert_eq!(rest(&mut trust).0, Trust::FIRST_REST);
    }

    /// Several videos are decoded at once, so more attempts than the limit
    /// can fail before any of them is counted.
    #[test]
    fn failures_that_come_in_together_count_as_one_run() {
        let mut trust = Trust::new();
        let tickets: Vec<Ticket> = (0..Trust::FAILURES_BEFORE_A_REST + 2)
            .map(|_| trust.may_try().expect("nothing has failed yet"))
            .collect();

        for ticket in tickets {
            trust.failed(ticket);
        }

        assert_eq!(rest(&mut trust).0, Trust::FIRST_REST);
    }

    /// A slow attempt can report after the rest its fellows caused is over.
    /// It began before that rest, and is not a reason for another.
    #[test]
    fn a_failure_that_began_before_a_rest_does_not_start_another() {
        let mut trust = Trust::new();
        let slow = trust.may_try().expect("nothing has failed yet");
        fail(&mut trust, Trust::FAILURES_BEFORE_A_REST);
        let (rested, _) = rest(&mut trust);
        assert_eq!(rested, Trust::FIRST_REST);

        trust.failed(slow);

        assert!(trust.may_try().is_some(), "no second rest");
    }

    /// An attempt that began before the rest and came back with a frame
    /// from the card shows the device works.
    #[test]
    fn a_success_that_arrives_during_a_rest_ends_it() {
        let mut trust = Trust::new();
        fail(&mut trust, Trust::FAILURES_BEFORE_A_REST);
        assert!(trust.may_try().is_none(), "resting");

        trust.worked();

        assert!(trust.may_try().is_some());
    }

    /// A frame for the tests of [`run`]: which attempt made it, and whether
    /// it is on the card.
    #[derive(Debug, Clone, Copy, PartialEq, Eq)]
    struct Made {
        step: Step,
        on_card: bool,
    }

    const FROM_THE_CARD: Made = Made {
        step: Step::WithDevice,
        on_card: true,
    };
    const BY_THE_PROCESSOR_WITH_THE_DEVICE: Made = Made {
        step: Step::WithDevice,
        on_card: false,
    };
    const WITHOUT_THE_DEVICE: Made = Made {
        step: Step::WithoutDevice,
        on_card: false,
    };

    fn decoder(made: &Made) -> Option<Decoder> {
        Some(if made.on_card {
            Decoder::Hardware
        } else {
            Decoder::Software
        })
    }

    #[test]
    fn raw_streams_neither_penalize_the_device_nor_claim_it_failed() {
        let trust = Mutex::new(Trust::new());
        for _ in 0..=Trust::FAILURES_BEFORE_A_REST {
            let result = run(true, Device::Ready, &trust, || Err(()), || Ok(()), |_| None).unwrap();
            assert!(!result.device_failed);
        }
        assert_eq!(*trust.lock().unwrap(), Trust::new());
        for _ in 0..Trust::FAILURES_BEFORE_A_REST {
            the_device_fails(&trust);
        }
        let result = run(
            true,
            Device::Ready,
            &trust,
            || panic!("resting"),
            || Ok::<_, ()>(()),
            |_| None,
        )
        .unwrap();
        assert!(!result.device_failed);
    }

    fn go(
        hardware: bool,
        device: Device,
        trust: &Mutex<Trust>,
        with_device: Result<Made, ()>,
        without_device: Result<Made, ()>,
    ) -> (Result<Outcome<Made>, ()>, bool) {
        let mut device_tried = false;
        let outcome = run(
            hardware,
            device,
            trust,
            || {
                device_tried = true;
                with_device
            },
            || without_device,
            decoder,
        );
        (outcome, device_tried)
    }

    /// The device fails on a video that decodes without it.
    fn the_device_fails(trust: &Mutex<Trust>) -> Outcome<Made> {
        let (outcome, tried) = go(true, Device::Ready, trust, Err(()), Ok(WITHOUT_THE_DEVICE));
        assert!(tried);
        outcome.expect("the second attempt worked")
    }

    #[test]
    fn a_frame_from_the_device_is_the_answer_and_no_second_attempt_is_made() {
        let trust = Mutex::new(Trust::new());

        let outcome = run(
            true,
            Device::Ready,
            &trust,
            || Ok::<_, ()>(FROM_THE_CARD),
            || panic!("the first attempt worked"),
            decoder,
        )
        .expect("a frame");

        assert_eq!(outcome.frame, FROM_THE_CARD);
        assert_eq!(outcome.step, Step::WithDevice);
        assert!(!outcome.device_failed);
    }

    #[test]
    fn when_the_device_fails_the_attempt_without_it_answers_and_says_so() {
        let trust = Mutex::new(Trust::new());

        let outcome = the_device_fails(&trust);

        assert_eq!(outcome.frame, WITHOUT_THE_DEVICE);
        assert_eq!(outcome.step, Step::WithoutDevice);
        assert!(outcome.device_failed);
    }

    #[test]
    fn with_the_switch_off_or_no_device_the_device_is_neither_tried_nor_judged() {
        for (hardware, device) in [
            (false, Device::Ready),
            (false, Device::Missing),
            (true, Device::Missing),
        ] {
            let trust = Mutex::new(Trust::new());
            for _ in 0..Trust::FAILURES_BEFORE_A_REST + 1 {
                let (outcome, tried) =
                    go(hardware, device, &trust, Err(()), Ok(WITHOUT_THE_DEVICE));
                let outcome = outcome.expect("a frame");

                assert!(!tried, "{hardware} {device:?}");
                assert_eq!(outcome.step, Step::WithoutDevice);
                assert!(!outcome.device_failed, "{hardware} {device:?}");
            }
            assert_eq!(
                *trust.lock().unwrap(),
                Trust::new(),
                "{hardware} {device:?}"
            );
        }
    }

    /// The whole point: after enough failures the device is left out, and
    /// the thumbnail says the hardware failed, as one whose own attempt
    /// failed does.
    #[test]
    fn a_rested_device_is_not_tried_and_the_thumbnail_reports_that_hardware_failed() {
        let trust = Mutex::new(Trust::new());
        for _ in 0..Trust::FAILURES_BEFORE_A_REST {
            the_device_fails(&trust);
        }

        let (outcome, tried) = go(
            true,
            Device::Ready,
            &trust,
            Ok(FROM_THE_CARD),
            Ok(WITHOUT_THE_DEVICE),
        );
        let outcome = outcome.expect("a frame");

        assert!(!tried, "the device is resting");
        assert_eq!(outcome.frame, WITHOUT_THE_DEVICE);
        assert_eq!(
            report(
                true,
                Device::Ready,
                outcome.step,
                outcome.device_failed,
                outcome.frame.on_card
            ),
            (Decoder::Software, Some(SoftwareReason::HardwareFailed))
        );
    }

    #[test]
    fn a_video_nothing_can_decode_does_not_count_against_the_device() {
        let trust = Mutex::new(Trust::new());

        for _ in 0..Trust::FAILURES_BEFORE_A_REST + 1 {
            let (outcome, tried) = go(true, Device::Ready, &trust, Err(()), Err(()));

            assert!(tried);
            assert_eq!(outcome, Err(()));
        }
        assert_eq!(*trust.lock().unwrap(), Trust::new());
    }

    /// Given a device, Windows decodes on the processor when it has no
    /// hardware decoder for a file. The device did nothing then: such a
    /// frame neither clears its failures nor adds one. A folder that mixes
    /// videos the device fails on with videos of that kind still rests it.
    #[test]
    fn a_frame_the_processor_decoded_says_nothing_about_the_device() {
        let trust = Mutex::new(Trust::new());

        for _ in 0..Trust::FAILURES_BEFORE_A_REST {
            the_device_fails(&trust);
            let before = format!("{:?}", trust.lock().unwrap());
            let (outcome, _) = go(
                true,
                Device::Ready,
                &trust,
                Ok(BY_THE_PROCESSOR_WITH_THE_DEVICE),
                Ok(WITHOUT_THE_DEVICE),
            );
            // While the device is not resting, its attempt is the answer.
            if let Ok(outcome) = outcome {
                if outcome.step == Step::WithDevice {
                    assert_eq!(format!("{:?}", trust.lock().unwrap()), before);
                }
            }
        }

        let (_, tried) = go(
            true,
            Device::Ready,
            &trust,
            Ok(FROM_THE_CARD),
            Ok(WITHOUT_THE_DEVICE),
        );
        assert!(
            !tried,
            "three failures in a row, with other videos between them"
        );
    }

    #[test]
    fn a_frame_from_the_card_forgets_the_failures() {
        let trust = Mutex::new(Trust::new());
        for _ in 0..Trust::FAILURES_BEFORE_A_REST - 1 {
            the_device_fails(&trust);
        }

        let (_, tried) = go(
            true,
            Device::Ready,
            &trust,
            Ok(FROM_THE_CARD),
            Ok(WITHOUT_THE_DEVICE),
        );
        assert!(tried);
        for _ in 0..Trust::FAILURES_BEFORE_A_REST - 1 {
            the_device_fails(&trust);
        }

        let (_, tried) = go(
            true,
            Device::Ready,
            &trust,
            Ok(FROM_THE_CARD),
            Ok(WITHOUT_THE_DEVICE),
        );
        assert!(tried, "the failures were not in a row");
    }

    /// Videos are decoded several at once. A decode takes long, and the
    /// others must not wait for it to ask about the device.
    #[test]
    fn the_record_is_not_held_while_a_video_is_decoded() {
        let trust = Mutex::new(Trust::new());

        let outcome = run(
            true,
            Device::Ready,
            &trust,
            || {
                assert!(trust.try_lock().is_ok(), "held during the first attempt");
                Err::<Made, ()>(())
            },
            || {
                assert!(trust.try_lock().is_ok(), "held during the second attempt");
                Ok(WITHOUT_THE_DEVICE)
            },
            decoder,
        );

        assert!(outcome.is_ok());
    }

    /// Without the device no frame is on the card. Should one claim to be,
    /// the report still says software.
    #[test]
    fn only_an_attempt_with_the_device_can_report_hardware() {
        let (decoder, _) = report(true, Device::Ready, Step::WithoutDevice, true, true);

        assert_eq!(decoder, Decoder::Software);
    }
}
