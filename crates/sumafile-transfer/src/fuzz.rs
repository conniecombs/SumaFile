//! Random input for tests, from a seed.
//!
//! What SumaFile reads back was not always written by a SumaFile that
//! finished writing: a saved scan, a list of running transfers and an
//! ownership record are read after a crash, a power loss or a drive pulled
//! out. Tests that give such a reader many inputs nobody thought of use
//! this module. Every run makes the same inputs, since they come from the
//! case's number: a failure names its case and happens again when the test
//! is run again. Nothing here is built into SumaFile.

/// A source of numbers that is the same for the same seed (SplitMix64).
pub(crate) struct Random(u64);

impl Random {
    pub(crate) fn new(seed: u64) -> Self {
        Self(seed.wrapping_mul(0x9e37_79b9_7f4a_7c15) ^ 0xd1b5_4a32_d192_ed03)
    }

    pub(crate) fn next(&mut self) -> u64 {
        self.0 = self.0.wrapping_add(0x9e37_79b9_7f4a_7c15);
        let mut mixed = self.0;
        mixed = (mixed ^ (mixed >> 30)).wrapping_mul(0xbf58_476d_1ce4_e5b9);
        mixed = (mixed ^ (mixed >> 27)).wrapping_mul(0x94d0_49bb_1331_11eb);
        mixed ^ (mixed >> 31)
    }

    /// A number from 0 up to, not including, `end`; 0 when `end` is 0.
    pub(crate) fn below(&mut self, end: usize) -> usize {
        if end == 0 {
            0
        } else {
            (self.next() % end as u64) as usize
        }
    }

    /// True once in `one_in` times.
    pub(crate) fn chance(&mut self, one_in: usize) -> bool {
        self.below(one_in) == 0
    }

    pub(crate) fn pick<'a, T>(&mut self, items: &'a [T]) -> &'a T {
        &items[self.below(items.len())]
    }

    pub(crate) fn bytes(&mut self, length: usize) -> Vec<u8> {
        (0..length).map(|_| self.next() as u8).collect()
    }
}

/// `bytes` with one to four changes of the kinds a file suffers: an end cut
/// off, a byte changed, a run of bytes removed, inserted or written twice,
/// and bytes that were never the writer's.
pub(crate) fn mutate(random: &mut Random, bytes: &[u8]) -> Vec<u8> {
    let mut changed = bytes.to_vec();
    for _ in 0..=random.below(4) {
        let at = random.below(changed.len() + 1);
        let run = 1 + random.below(24);
        match random.below(6) {
            0 => changed.truncate(at),
            1 => {
                if let Some(byte) = changed.get_mut(at) {
                    *byte ^= 1 << random.below(8);
                }
            }
            2 => {
                let end = (at + run).min(changed.len());
                changed.drain(at..end);
            }
            3 => {
                let inserted = random.bytes(run);
                changed.splice(at..at, inserted);
            }
            4 => {
                let end = (at + run).min(changed.len());
                let twice = changed[at..end].to_vec();
                changed.splice(at..at, twice);
            }
            _ => {
                let end = (at + run).min(changed.len());
                for byte in &mut changed[at..end] {
                    *byte = *random.pick(b"{}[]\":,\n\\ 0aZ\xff\x00");
                }
            }
        }
    }
    changed
}

/// Says which case failed when a test panics in it.
struct Told(u64);

impl Drop for Told {
    fn drop(&mut self) {
        if std::thread::panicking() {
            eprintln!("the case that failed is number {}", self.0);
        }
    }
}

/// The environment variable that says how many times their usual number of
/// cases the tests with made-up input make. CI sets it for a run started by
/// hand that asks for a deeper test (`.github/workflows/ci.yml`, the option
/// "Tests with made-up input").
pub(crate) const CASES_VARIABLE: &str = "SUMAFILE_FUZZ_CASES";

/// How many times the usual number of cases, by what [`CASES_VARIABLE`]
/// holds: a whole number from 1 to 1000. Anything else, and nothing, is
/// once: a setting nobody can read must not make the tests make no cases.
pub(crate) fn times(setting: Option<&str>) -> u64 {
    setting
        .and_then(|value| value.trim().parse::<u64>().ok())
        .filter(|times| (1..=1000).contains(times))
        .unwrap_or(1)
}

/// Runs `case` with the numbers 0 to `cases`, each with its own source of
/// random numbers; with [`CASES_VARIABLE`] set, with that many times as many
/// numbers. The first `cases` of them are the same either way. Returns how
/// many cases it ran, for a test that counts what happened in them: a share
/// of the cases holds for any number of them, and a count of them does not.
pub(crate) fn cases(cases: u64, case: impl FnMut(u64, &mut Random)) -> u64 {
    let setting = std::env::var(CASES_VARIABLE).ok();
    cases_times(cases, times(setting.as_deref()), case)
}

fn cases_times(cases: u64, times: u64, mut case: impl FnMut(u64, &mut Random)) -> u64 {
    let ran = cases.saturating_mul(times);
    for number in 0..ran {
        let told = Told(number);
        case(number, &mut Random::new(number));
        drop(told);
    }
    ran
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_number_of_cases_is_the_usual_one_times_what_was_asked_for() {
        for (setting, expected) in [
            (None, 1),
            (Some("1"), 1),
            (Some("20"), 20),
            (Some(" 100\n"), 100),
            (Some("1000"), 1000),
            // Not a number of times anyone asked for: once.
            (Some(""), 1),
            (Some("0"), 1),
            (Some("-3"), 1),
            (Some("1001"), 1),
            (Some("2.5"), 1),
            (Some("many"), 1),
        ] {
            assert_eq!(times(setting), expected, "{setting:?}");
        }

        let mut seen = Vec::new();
        let ran = cases_times(5, 3, |number, random| seen.push((number, random.next())));
        assert_eq!(ran, 15);
        assert_eq!(seen.len(), 15);
        assert_eq!(
            seen.iter().map(|(number, _)| *number).collect::<Vec<_>>(),
            (0..15).collect::<Vec<_>>()
        );
        // The first cases are the usual ones, and no two cases are the same.
        let mut usual = Vec::new();
        cases_times(5, 1, |number, random| usual.push((number, random.next())));
        assert_eq!(seen[..5], usual[..]);
        let mut numbers: Vec<u64> = seen.iter().map(|(_, first)| *first).collect();
        numbers.sort_unstable();
        numbers.dedup();
        assert_eq!(numbers.len(), 15);
    }

    #[test]
    fn a_seed_gives_the_same_numbers_each_time() {
        let numbers = |seed| {
            let mut random = Random::new(seed);
            (0..8).map(|_| random.next()).collect::<Vec<_>>()
        };
        assert_eq!(numbers(7), numbers(7));
        assert_ne!(numbers(7), numbers(8));
        let mut random = Random::new(1);
        assert!((0..1000).all(|_| random.below(10) < 10));
        assert_eq!(random.below(0), 0);
    }

    #[test]
    fn a_mutation_changes_what_it_is_given_and_is_the_same_each_time() {
        let text = b"{\"w\":\"a folder\"}\n{\"f\":\"another\"}\n";
        let changed: Vec<Vec<u8>> = (0..200)
            .map(|seed| mutate(&mut Random::new(seed), text))
            .collect();
        assert!(
            changed
                .iter()
                .filter(|bytes| bytes.as_slice() != text)
                .count()
                > 150
        );
        assert_eq!(changed[17], mutate(&mut Random::new(17), text));
        // An end that is cut off is among them: that is what a crash leaves.
        assert!(changed
            .iter()
            .any(|bytes| bytes.len() < text.len() && text.starts_with(bytes)));
    }
}
