//! Sends `log` records to the error stream.
//!
//! The app writes every line of the service's error stream to `service.log`,
//! with the time. Without a logger installed, the warnings of the transfer
//! engine (a retried attempt, a record recovery kept, a file whose times
//! could not be set) were dropped before they got there.

use std::sync::atomic::{AtomicUsize, Ordering};

use log::{Level, LevelFilter, Log, Metadata, Record};

struct ErrorStream {
    /// The most detailed level written, as `LevelFilter as usize`.
    level: AtomicUsize,
}

impl ErrorStream {
    const fn at(level: LevelFilter) -> Self {
        Self {
            level: AtomicUsize::new(level as usize),
        }
    }

    fn level(&self) -> LevelFilter {
        match self.level.load(Ordering::Relaxed) {
            0 => LevelFilter::Off,
            1 => LevelFilter::Error,
            2 => LevelFilter::Warn,
            3 => LevelFilter::Info,
            4 => LevelFilter::Debug,
            _ => LevelFilter::Trace,
        }
    }

    fn set_level(&self, level: LevelFilter) {
        self.level.store(level as usize, Ordering::Relaxed);
    }
}

static LOGGER: ErrorStream = ErrorStream::at(DEFAULT_LEVEL);

/// Warnings and errors. A retried attempt is a warning; the debug records
/// are one per file and would fill the log, so they are written only when
/// the user asks for them under Settings, Diagnostics.
const DEFAULT_LEVEL: LevelFilter = LevelFilter::Warn;

/// The setting that says how much is written: `warn`, `info` or `debug`.
/// The app writes it; the service reads it when it starts and when it is
/// written.
pub const LEVEL_SETTING_KEY: &str = "diagnostics.logLevel";

/// The level a stored setting asks for. Anything else, and nothing, is the
/// default: a setting nobody can read must not silence the log or flood it.
pub fn level_for(setting: Option<&str>) -> LevelFilter {
    match setting.map(str::trim) {
        Some("info") => LevelFilter::Info,
        Some("debug") => LevelFilter::Debug,
        _ => DEFAULT_LEVEL,
    }
}

/// Writes records up to the level the setting asks for, from now on.
pub fn apply_setting(setting: Option<&str>) {
    let level = level_for(setting);
    let before = LOGGER.level();
    LOGGER.set_level(level);
    log::set_max_level(level);
    if level != before {
        note(&format!(
            "log detail: {}",
            match level {
                LevelFilter::Info => "problems and what was done",
                LevelFilter::Debug => "everything",
                _ => "problems only",
            }
        ));
    }
}

impl Log for ErrorStream {
    fn enabled(&self, metadata: &Metadata<'_>) -> bool {
        metadata.level() <= self.level()
    }

    fn log(&self, record: &Record<'_>) {
        if self.enabled(record.metadata()) {
            eprintln!("{}", line(record.level(), &record.args().to_string()));
        }
    }

    fn flush(&self) {}
}

/// One record as it is written: on one line, so that the time the app puts
/// before each line of the stream stands before the whole record.
fn line(level: Level, message: &str) -> String {
    let label = match level {
        Level::Error => "error",
        Level::Warn => "warning",
        Level::Info => "info",
        Level::Debug => "debug",
        Level::Trace => "trace",
    };
    let message = message.replace(['\r', '\n'], " ");
    format!("simplefile-service {label}: {message}")
}

/// A line for the log that is neither a warning nor an error: who decodes
/// video thumbnails, say. It is written whatever the level is, so it is
/// only for what happens a few times in the life of the service, never once
/// a file.
pub fn note(message: &str) {
    #[cfg(test)]
    NOTED.with(|noted| noted.borrow_mut().push(message.to_string()));
    eprintln!("{}", line(Level::Info, message));
}

#[cfg(test)]
thread_local! {
    static NOTED: std::cell::RefCell<Vec<String>> = const { std::cell::RefCell::new(Vec::new()) };
}

/// The notes this thread has written since the last call, for tests.
#[cfg(test)]
pub(crate) fn take_noted() -> Vec<String> {
    NOTED.with(|noted| std::mem::take(&mut *noted.borrow_mut()))
}

/// Installs the logger. Called once when the service starts; a second call
/// changes nothing.
pub fn install() {
    if log::set_logger(&LOGGER).is_ok() {
        log::set_max_level(LOGGER.level());
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_record_is_one_line_that_names_the_service_and_the_level() {
        assert_eq!(
            line(
                Level::Warn,
                "Transfer attempt 2: Read source [a.bin]: timed out"
            ),
            "simplefile-service warning: Transfer attempt 2: Read source [a.bin]: timed out"
        );
        assert_eq!(
            line(Level::Error, "first\r\nsecond"),
            "simplefile-service error: first  second"
        );
    }

    #[test]
    fn warnings_and_errors_are_written_and_the_per_file_records_are_not() {
        let stream = ErrorStream::at(DEFAULT_LEVEL);
        let enabled = |level| stream.enabled(&Metadata::builder().level(level).build());
        assert!(enabled(Level::Error));
        assert!(enabled(Level::Warn));
        assert!(!enabled(Level::Info));
        assert!(!enabled(Level::Debug));
    }

    #[test]
    fn the_level_follows_the_setting_and_falls_back_to_problems_only() {
        assert_eq!(level_for(None), LevelFilter::Warn);
        assert_eq!(level_for(Some("warn")), LevelFilter::Warn);
        assert_eq!(level_for(Some("info")), LevelFilter::Info);
        assert_eq!(level_for(Some(" debug\n")), LevelFilter::Debug);
        for unreadable in ["", "trace", "off", "DEBUG", "everything", "0"] {
            assert_eq!(
                level_for(Some(unreadable)),
                LevelFilter::Warn,
                "{unreadable:?}"
            );
        }
    }

    #[test]
    fn a_stream_set_to_a_level_writes_up_to_that_level() {
        let stream = ErrorStream::at(DEFAULT_LEVEL);
        let enabled = |level| stream.enabled(&Metadata::builder().level(level).build());

        stream.set_level(level_for(Some("info")));
        assert!(enabled(Level::Info));
        assert!(!enabled(Level::Debug));

        stream.set_level(level_for(Some("debug")));
        assert!(enabled(Level::Debug));
        assert!(!enabled(Level::Trace));

        stream.set_level(level_for(Some("nonsense")));
        assert!(enabled(Level::Warn));
        assert!(!enabled(Level::Info));
    }

    #[test]
    fn a_note_is_an_info_line_and_is_written_although_info_records_are_not() {
        let stream = ErrorStream::at(DEFAULT_LEVEL);
        assert!(!stream.enabled(&Metadata::builder().level(Level::Info).build()));
        take_noted();

        note("video thumbnails: the graphics card is decoding");

        assert_eq!(
            take_noted(),
            ["video thumbnails: the graphics card is decoding"]
        );
        assert_eq!(
            line(
                Level::Info,
                "video thumbnails: the graphics card is decoding"
            ),
            "simplefile-service info: video thumbnails: the graphics card is decoding"
        );
    }

    #[test]
    fn installing_twice_is_harmless() {
        install();
        install();
        assert_eq!(log::max_level(), LOGGER.level());
    }
}
