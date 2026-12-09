//! Case-insensitive, locale-aware sort keys for file names.
//!
//! The WinUI host orders names with `StringComparer.CurrentCultureIgnoreCase`,
//! which on Windows is ICU collation at secondary strength for the user's
//! culture. A listing view that sorts in the service must put names in the
//! same order, or a folder would reorder itself when its sort moved here:
//! `résumé` sorts beside `resume`, not after `z`.
//!
//! [`Collator::for_locale`] asks the ICU that ships with Windows (`icu.dll`,
//! Windows 10 1903 and later) for sort keys. Two keys compare bytewise the
//! way ICU compares the strings. Where ICU is not available (older Windows,
//! or a non-Windows test build) the collator falls back to the case-folded
//! ordinal order the service already used.

/// Produces sort keys whose bytewise order is the name order.
pub struct Collator {
    imp: Imp,
    numeric: bool,
}

enum Imp {
    #[cfg(windows)]
    Icu(icu::IcuCollator),
    Fold,
}

impl Collator {
    /// A collator for `locale` (a culture name such as `en-US`; `None` or an
    /// empty name is ICU's default locale), or the fallback when ICU is not
    /// available or does not know the locale.
    ///
    /// With `numeric`, a run of digits in a name is ordered by its value, as
    /// Windows Explorer orders names: `file2` before `file10`. Where ICU
    /// cannot be told to do that, the fallback does it.
    pub fn for_locale(locale: Option<&str>, numeric: bool) -> Self {
        #[cfg(windows)]
        {
            if let Some(collator) = icu::IcuCollator::open(locale.unwrap_or(""), numeric) {
                return Self {
                    imp: Imp::Icu(collator),
                    numeric,
                };
            }
        }
        let _ = locale;
        Self {
            imp: Imp::Fold,
            numeric,
        }
    }

    /// The fallback: lowercase, then ordinal.
    pub fn fold() -> Self {
        Self {
            imp: Imp::Fold,
            numeric: false,
        }
    }

    /// The fallback with digits by value: lowercase, then ordinal, with each
    /// run of ASCII digits ordered as the number it writes.
    pub fn fold_numeric() -> Self {
        Self {
            imp: Imp::Fold,
            numeric: true,
        }
    }

    /// True when keys come from ICU rather than the ordinal fallback.
    pub fn is_linguistic(&self) -> bool {
        match self.imp {
            #[cfg(windows)]
            Imp::Icu(_) => true,
            Imp::Fold => false,
        }
    }

    /// True when digits in names are ordered by their value.
    pub fn is_numeric(&self) -> bool {
        self.numeric
    }

    /// The sort key of `text`. Keys from different collators do not compare.
    pub fn sort_key(&self, text: &str) -> Box<[u8]> {
        match &self.imp {
            #[cfg(windows)]
            Imp::Icu(collator) => collator
                .sort_key(text)
                .unwrap_or_else(|| self.fallback_key(text)),
            Imp::Fold => self.fallback_key(text),
        }
    }

    fn fallback_key(&self, text: &str) -> Box<[u8]> {
        if self.numeric {
            numeric_fold_key(text)
        } else {
            fold_key(text)
        }
    }
}

/// The marker a run of digits starts with in a numeric key. It is the digit
/// zero, so a number still sorts where digits sort: after a space or a dot,
/// before every letter.
const DIGITS: u8 = b'0';

/// The case-folded key with each run of ASCII digits written as the marker,
/// the count of its digits without leading zeros (two bytes, big end first),
/// and those digits. A longer number is a greater number, and two numbers of
/// one length compare digit by digit, so the bytes order by value. A run of
/// more digits than the count can hold is cut to that many: such names differ
/// long before, and the key must not grow a third byte for them.
fn numeric_fold_key(text: &str) -> Box<[u8]> {
    let folded = crate::native_accel::case_fold_for_sort(text);
    let bytes = folded.as_bytes();
    if !bytes.iter().any(u8::is_ascii_digit) {
        return folded.into_bytes().into_boxed_slice();
    }

    let mut key = Vec::with_capacity(bytes.len() + 8);
    let mut index = 0;
    while index < bytes.len() {
        if !bytes[index].is_ascii_digit() {
            key.push(bytes[index]);
            index += 1;
            continue;
        }

        let start = index;
        while index < bytes.len() && bytes[index].is_ascii_digit() {
            index += 1;
        }
        let run = &bytes[start..index];
        let zeros = run.iter().take_while(|digit| **digit == b'0').count();
        let significant = &run[zeros..];
        let count = significant.len().min(usize::from(u16::MAX));
        key.push(DIGITS);
        key.extend_from_slice(&(count as u16).to_be_bytes());
        key.extend_from_slice(&significant[..count]);
    }
    key.into_boxed_slice()
}

fn fold_key(text: &str) -> Box<[u8]> {
    crate::native_accel::case_fold_for_sort(text)
        .into_bytes()
        .into_boxed_slice()
}

#[cfg(windows)]
mod icu {
    use std::ffi::{c_char, c_void, CString};
    use std::sync::OnceLock;
    use windows_sys::Win32::Foundation::HMODULE;
    use windows_sys::Win32::System::LibraryLoader::{
        GetProcAddress, LoadLibraryExW, LOAD_LIBRARY_SEARCH_SYSTEM32,
    };

    /// `UCOL_SECONDARY`: accents distinguish, case does not. .NET maps
    /// `CompareOptions.IgnoreCase` to this strength.
    const UCOL_SECONDARY: i32 = 1;

    type UcolOpen = unsafe extern "C" fn(*const c_char, *mut i32) -> *mut c_void;
    type UcolSetStrength = unsafe extern "C" fn(*mut c_void, i32);
    type UcolSetAttribute = unsafe extern "C" fn(*mut c_void, i32, i32, *mut i32);

    /// `UCOL_NUMERIC_COLLATION`: a run of digits compares as its value.
    const UCOL_NUMERIC_COLLATION: i32 = 7;
    /// `UCOL_ON`, the value that turns an attribute on.
    const UCOL_ON: i32 = 17;
    type UcolGetSortKey = unsafe extern "C" fn(*const c_void, *const u16, i32, *mut u8, i32) -> i32;
    type UcolClose = unsafe extern "C" fn(*mut c_void);

    struct Api {
        open: UcolOpen,
        set_strength: UcolSetStrength,
        /// Absent in an ICU that does not export it: a numeric collator then
        /// is not opened, and the fallback orders the digits.
        set_attribute: Option<UcolSetAttribute>,
        get_sort_key: UcolGetSortKey,
        close: UcolClose,
    }

    fn api() -> Option<&'static Api> {
        static API: OnceLock<Option<Api>> = OnceLock::new();
        API.get_or_init(load).as_ref()
    }

    fn load() -> Option<Api> {
        let name: Vec<u16> = "icu.dll".encode_utf16().chain(std::iter::once(0)).collect();
        // SAFETY: `name` is a NUL-terminated UTF-16 string that outlives the
        // call. System32 only: never a DLL beside the executable or on PATH.
        let module = unsafe {
            LoadLibraryExW(
                name.as_ptr(),
                std::ptr::null_mut(),
                LOAD_LIBRARY_SEARCH_SYSTEM32,
            )
        };
        if module.is_null() {
            return None;
        }

        // SAFETY: each symbol is looked up by its documented ICU C name and
        // transmuted to that function's documented C signature. The module
        // is never freed, so the pointers stay valid for the process.
        unsafe {
            Some(Api {
                open: std::mem::transmute::<*const c_void, UcolOpen>(symbol(
                    module,
                    b"ucol_open\0",
                )?),
                set_strength: std::mem::transmute::<*const c_void, UcolSetStrength>(symbol(
                    module,
                    b"ucol_setStrength\0",
                )?),
                set_attribute: symbol(module, b"ucol_setAttribute\0")
                    .map(|address| std::mem::transmute::<*const c_void, UcolSetAttribute>(address)),
                get_sort_key: std::mem::transmute::<*const c_void, UcolGetSortKey>(symbol(
                    module,
                    b"ucol_getSortKey\0",
                )?),
                close: std::mem::transmute::<*const c_void, UcolClose>(symbol(
                    module,
                    b"ucol_close\0",
                )?),
            })
        }
    }

    /// # Safety
    /// `name` must be NUL-terminated and `module` a loaded module handle.
    unsafe fn symbol(module: HMODULE, name: &[u8]) -> Option<*const c_void> {
        GetProcAddress(module, name.as_ptr()).map(|address| address as *const c_void)
    }

    pub(super) struct IcuCollator {
        api: &'static Api,
        handle: *mut c_void,
    }

    // SAFETY: after `open` configured it, the collator is only read
    // (`ucol_getSortKey` takes a const collator), which ICU documents as safe
    // from several threads at once. `ucol_close` runs once, in `drop`.
    unsafe impl Send for IcuCollator {}
    unsafe impl Sync for IcuCollator {}

    impl IcuCollator {
        pub(super) fn open(locale: &str, numeric: bool) -> Option<Self> {
            let api = api()?;
            if numeric && api.set_attribute.is_none() {
                return None;
            }
            // ICU locale ids separate with underscores; culture names with hyphens.
            let locale = CString::new(locale.trim().replace('-', "_")).ok()?;
            let mut status = 0i32;
            // SAFETY: `locale` is NUL-terminated and `status` is a valid
            // out-pointer for the call.
            let handle = unsafe { (api.open)(locale.as_ptr(), &mut status) };
            // A positive UErrorCode is a failure; zero and negatives (such as
            // "fell back to the root locale") are success.
            if handle.is_null() || status > 0 {
                if !handle.is_null() {
                    // SAFETY: `handle` came from `ucol_open` and is closed once.
                    unsafe { (api.close)(handle) };
                }
                return None;
            }
            // SAFETY: `handle` is the open collator.
            unsafe { (api.set_strength)(handle, UCOL_SECONDARY) };
            let collator = Self { api, handle };
            if numeric {
                let set_attribute = api.set_attribute?;
                let mut status = 0i32;
                // SAFETY: `handle` is the open collator, the attribute and its
                // value are ICU's documented constants, and `status` is a valid
                // out-pointer for the call.
                unsafe { set_attribute(handle, UCOL_NUMERIC_COLLATION, UCOL_ON, &mut status) };
                if status > 0 {
                    // Dropping `collator` closes the handle.
                    return None;
                }
            }
            Some(collator)
        }

        pub(super) fn sort_key(&self, text: &str) -> Option<Box<[u8]>> {
            let utf16: Vec<u16> = text.encode_utf16().collect();
            let length = i32::try_from(utf16.len()).ok()?;
            let mut key = vec![0u8; utf16.len() * 3 + 8];
            loop {
                let capacity = i32::try_from(key.len()).ok()?;
                // SAFETY: the source and result pointers are valid for the
                // lengths passed, and the collator is open.
                let needed = unsafe {
                    (self.api.get_sort_key)(
                        self.handle,
                        utf16.as_ptr(),
                        length,
                        key.as_mut_ptr(),
                        capacity,
                    )
                };
                let needed = usize::try_from(needed).ok().filter(|needed| *needed > 0)?;
                if needed <= key.len() {
                    // The count includes the terminating zero byte.
                    key.truncate(needed - 1);
                    return Some(key.into_boxed_slice());
                }
                key.resize(needed, 0);
            }
        }
    }

    impl Drop for IcuCollator {
        fn drop(&mut self) {
            // SAFETY: `handle` came from `ucol_open` and is closed once.
            unsafe { (self.api.close)(self.handle) };
        }
    }
}

#[cfg(test)]
mod tests {
    use super::Collator;

    fn sorted(collator: &Collator, names: &[&str]) -> Vec<String> {
        let mut keyed: Vec<(Box<[u8]>, &str)> = names
            .iter()
            .map(|name| (collator.sort_key(name), *name))
            .collect();
        keyed.sort();
        keyed
            .into_iter()
            .map(|(_, name)| name.to_string())
            .collect()
    }

    #[test]
    fn fallback_orders_case_insensitively() {
        let collator = Collator::fold();
        assert!(!collator.is_linguistic());
        assert_eq!(
            vec!["alpha", "Beta", "gamma"],
            sorted(&collator, &["gamma", "Beta", "alpha"])
        );
        assert_eq!(collator.sort_key("README"), collator.sort_key("readme"));
    }

    #[test]
    fn every_collator_ignores_case_and_orders_plain_names() {
        for collator in [
            Collator::for_locale(Some("en-US"), false),
            Collator::for_locale(None, false),
        ] {
            assert_eq!(
                collator.sort_key("Report.TXT"),
                collator.sort_key("report.txt")
            );
            assert_eq!(
                vec!["a1", "B2", "c3"],
                sorted(&collator, &["c3", "B2", "a1"])
            );
        }
    }

    /// Numbers in names by their value, as Windows Explorer orders them. Every
    /// collator has to give this order, the fallback included: the app orders
    /// the same names itself for a folder the service did not sort.
    #[test]
    fn a_numeric_collator_orders_numbers_in_names_by_value() {
        for collator in [
            Collator::fold_numeric(),
            Collator::for_locale(Some("en-US"), true),
            Collator::for_locale(None, true),
        ] {
            assert!(collator.is_numeric());
            assert_eq!(
                vec!["file1.txt", "file2.txt", "file10.txt", "file100.txt"],
                sorted(
                    &collator,
                    &["file100.txt", "file10.txt", "file2.txt", "file1.txt"]
                )
            );
            assert_eq!(
                vec!["2 b", "10 a", "a2", "a10"],
                sorted(&collator, &["a10", "10 a", "a2", "2 b"])
            );
            assert_eq!(
                collator.sort_key("IMG_0042.JPG"),
                collator.sort_key("img_0042.jpg")
            );
        }
    }

    #[test]
    fn a_collator_that_is_not_numeric_orders_digits_as_characters() {
        for collator in [Collator::fold(), Collator::for_locale(Some("en-US"), false)] {
            assert!(!collator.is_numeric());
            assert_eq!(
                vec!["file10", "file2"],
                sorted(&collator, &["file2", "file10"])
            );
        }
    }

    #[test]
    fn the_numeric_fallback_keeps_digits_before_letters_and_takes_any_run() {
        let collator = Collator::fold_numeric();
        assert_eq!(
            vec!["1", "9z", "a", "a1", "ab"],
            sorted(&collator, &["ab", "a1", "a", "9z", "1"])
        );
        // Leading zeros do not change the value.
        assert!(collator.sort_key("a007") < collator.sort_key("a8"));
        // A run of digits longer than any number type holds: still in order of value.
        let long = "9".repeat(300);
        let longer = format!("1{}", "0".repeat(300));
        assert!(collator.sort_key(&long) < collator.sort_key(&longer));
        assert!(collator.sort_key("x") > collator.sort_key(&long));
        // A run longer than the count can hold is cut, not an overflow.
        let endless = "7".repeat(70_000);
        assert_eq!(collator.sort_key(&endless).len(), 3 + usize::from(u16::MAX));
        assert_eq!(collator.sort_key(""), Collator::fold().sort_key(""));
        // Digits that are not ASCII are characters, as before.
        assert!(collator.sort_key("٣") > collator.sort_key("10"));
    }

    #[test]
    fn an_unknown_locale_still_gives_a_working_collator() {
        let collator = Collator::for_locale(Some("zz-not-a-culture"), false);
        assert_eq!(vec!["a", "b"], sorted(&collator, &["b", "a"]));
    }

    /// The reason ICU is used at all: accented names sort beside their base
    /// letters, as the host's culture comparison does.
    #[test]
    fn the_linguistic_collator_sorts_accents_beside_their_base_letter() {
        let collator = Collator::for_locale(Some("en-US"), false);
        if !collator.is_linguistic() {
            // No system ICU (a non-Windows build, or Windows before 1903).
            return;
        }
        assert_eq!(
            vec!["resume", "résumé", "zebra"],
            sorted(&collator, &["zebra", "résumé", "resume"])
        );
        // Accents still distinguish: these are different names, in a fixed order.
        assert!(collator.sort_key("resume") < collator.sort_key("résumé"));
    }
}
