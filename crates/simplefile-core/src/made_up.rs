//! How many cases the tests with made-up input make.
//!
//! Such a test makes its inputs from a case's number, so every run makes the
//! same ones. A run of CI that asks for a deeper test sets
//! `SUMAFILE_FUZZ_CASES` to how many times the usual number it wants
//! (`.github/workflows/ci.yml`, the option "Tests with made-up input"); the
//! first cases are the usual ones either way. Nothing here is built into
//! SumaFile.

/// `usual` cases, times what `SUMAFILE_FUZZ_CASES` asks for.
pub(crate) fn cases(usual: u64) -> u64 {
    let setting = std::env::var("SUMAFILE_FUZZ_CASES").ok();
    usual.saturating_mul(times(setting.as_deref()))
}

/// A whole number from 1 to 1000; anything else, and nothing, is once: a
/// setting nobody can read must not make a test make no cases.
fn times(setting: Option<&str>) -> u64 {
    setting
        .and_then(|value| value.trim().parse::<u64>().ok())
        .filter(|times| (1..=1000).contains(times))
        .unwrap_or(1)
}

#[cfg(test)]
mod tests {
    #[test]
    fn the_number_of_cases_is_the_usual_one_times_what_was_asked_for() {
        for (setting, expected) in [
            (None, 1),
            (Some("1"), 1),
            (Some("20"), 20),
            (Some(" 100\n"), 100),
            (Some("1000"), 1000),
            (Some(""), 1),
            (Some("0"), 1),
            (Some("-3"), 1),
            (Some("1001"), 1),
            (Some("many"), 1),
        ] {
            assert_eq!(super::times(setting), expected, "{setting:?}");
        }
    }
}
