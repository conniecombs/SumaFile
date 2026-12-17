//! The listing views a session holds: one sorted, filtered folder per pane.
//!
//! The registry is shared between the session loop (which opens, pages and
//! closes views) and the watcher thread (which applies file changes to them).

use crate::session_cache::SessionCache;
use simplefile_core::listing_view::{ListingView, ListingViewOptions, RevisionClock};
use simplefile_core::models::{DirectoryListing, FileEntry, ListingViewDelta, ListingViewPage};
use std::collections::HashMap;
use std::path::Path;
use std::sync::{Arc, Mutex, MutexGuard};

/// The most rows one page request returns.
pub const MAX_PAGE_ROWS: u32 = 8_192;
/// The first page when the host names no size.
pub const DEFAULT_PAGE_ROWS: u32 = 512;

/// What a file change did to the open views.
#[derive(Debug, Default)]
pub struct ViewChanges {
    /// Deltas to send, one per view whose rows changed.
    pub deltas: Vec<ListingViewDelta>,
    /// Views whose folder changed as a whole and must be enumerated again.
    pub refresh: Vec<String>,
}

#[derive(Default)]
struct Registry {
    views: HashMap<String, ListingView>,
    /// The newest open that is enumerating a folder for each view id.
    opening: HashMap<String, u64>,
    last_ticket: u64,
    /// The views whose folder the watcher reported as gone. Their rows are
    /// of a folder that is no longer there, or of one that has since been
    /// made anew under the same path: they are neither shown again without
    /// an enumeration nor handed to the cache.
    gone: std::collections::HashSet<String>,
    /// How often each view's rows were set from the disk: by an open, a
    /// refresh, or a change the watcher reported. A folder read for a
    /// refresh is applied only while this still is what it was when the
    /// read began; a view never opened counts from nothing.
    edits: HashMap<String, u64>,
    last_edit: u64,
}

impl Registry {
    fn edited(&mut self, view_id: &str) {
        // A closed id can reopen on the same path while its previous read is still pending.
        self.last_edit += 1;
        self.edits.insert(view_id.to_string(), self.last_edit);
    }
}

/// Where a view stood when its folder began to be read for a refresh.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RefreshPoint {
    /// The folder the view showed.
    pub path: String,
    edits: u64,
}

/// What became of a folder read for a refresh.
#[derive(Debug)]
pub enum Refreshed {
    /// The view took the rows; this is what changed.
    Applied(ListingViewDelta),
    /// The view's rows were set from the disk after the read began, so the
    /// read is the older of the two and was dropped. Read the folder again.
    Changed,
    /// The view is closed or shows another folder.
    Gone,
}

/// Marks one open of a view. A pane that navigates twice in quick succession
/// has two enumerations under way for one view id, and the slower folder may
/// finish last; only the open that was started last may become the view.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct OpenTicket(u64);

#[derive(Clone, Default)]
pub struct ListingViews {
    inner: Arc<Mutex<Registry>>,
    /// One clock for the session: no two views, and no two views of one id,
    /// ever report the same revision.
    clock: RevisionClock,
}

impl ListingViews {
    fn lock(&self) -> MutexGuard<'_, Registry> {
        // A panic while a view was being edited leaves a view that is still
        // a valid (if stale) list; the next refresh corrects it.
        self.inner
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
    }

    /// Starts a navigation of `view_id`. Every open of the id that began
    /// earlier and has not finished is superseded, whether this one goes on
    /// to enumerate a folder or finds that the view already shows it.
    pub fn begin_open(&self, view_id: &str) -> OpenTicket {
        let mut registry = self.lock();
        registry.last_ticket += 1;
        let ticket = registry.last_ticket;
        registry.opening.insert(view_id.to_string(), ticket);
        OpenTicket(ticket)
    }

    /// Cheap enough to check at each directory chunk. The final install
    /// checks under the same lock as the swap, even if an earlier check passed.
    pub fn is_current_open(&self, view_id: &str, ticket: OpenTicket) -> bool {
        self.lock().opening.get(view_id) == Some(&ticket.0)
    }

    /// Stores the view `view_id` over an enumeration of a folder, replacing
    /// the view that had the id, and returns its first page. When the
    /// replaced view showed another, cacheable folder, its entries come back
    /// too: the pane navigated away and the cache may keep them. `None` when
    /// a later open of the id superseded `ticket`: nothing is stored.
    pub fn open(
        &self,
        view_id: &str,
        ticket: OpenTicket,
        listing: DirectoryListing,
        paths_follow_names: bool,
        options: ListingViewOptions,
        page_rows: u32,
    ) -> Option<(ListingViewPage, Option<DirectoryListing>)> {
        if !self.is_current_open(view_id, ticket) {
            return None;
        }
        let view = ListingView::new(view_id, listing, paths_follow_names, options);
        self.install_view(view_id, ticket, view, page_rows)
            .map(|(page, old)| (page, old.map(ListingView::into_raw_listing)))
    }

    /// Install a newly prepared or cached view. Even a cached view receives a new
    /// revision. Its former id, pages and asynchronous refreshes are no longer valid.
    pub(crate) fn install_view(
        &self,
        view_id: &str,
        ticket: OpenTicket,
        mut view: ListingView,
        page_rows: u32,
    ) -> Option<(ListingViewPage, Option<ListingView>)> {
        view.reattach(view_id, self.clock.clone());
        let page = view.page(0, clamp_page_rows(page_rows));
        let mut registry = self.lock();
        if registry.opening.get(view_id) != Some(&ticket.0) {
            return None;
        }
        registry.opening.remove(view_id);
        registry.edited(view_id);
        let was_gone = registry.gone.remove(view_id);
        let replaced = registry.views.insert(view_id.to_string(), view);
        drop(registry);
        let left_behind = replaced
            .filter(|old| !was_gone && old.is_cacheable() && !same_folder(old.path(), &page.path));
        Some((page, left_behind))
    }

    /// Ends a navigation that needed no enumeration (the view already showed
    /// the folder). Opens it superseded stay superseded.
    pub fn finish_open(&self, view_id: &str, ticket: OpenTicket) {
        let mut registry = self.lock();
        if registry.opening.get(view_id) == Some(&ticket.0) {
            registry.opening.remove(view_id);
        }
    }

    /// Re-sorts and re-filters the view `view_id` when it already shows
    /// `path`, and returns its first page. `None` when there is no such view
    /// of that folder. This alone supersedes nothing: a pane that only asks
    /// for another order must not cancel the navigation it started since.
    pub fn reconfigure(
        &self,
        view_id: &str,
        path: &str,
        options: ListingViewOptions,
        page_rows: u32,
    ) -> Option<ListingViewPage> {
        self.reuse_rows(view_id, path, options, page_rows, false)
    }

    /// Reordering an existing snapshot remains possible offline. An explicit
    /// navigation must try the provider again if that snapshot is out of date.
    pub fn reuse_rows(
        &self,
        view_id: &str,
        path: &str,
        options: ListingViewOptions,
        page_rows: u32,
        navigating: bool,
    ) -> Option<ListingViewPage> {
        let mut registry = self.lock();
        if registry.gone.contains(view_id) {
            // Its folder went away: only an enumeration says what is there now.
            return None;
        }
        let view = registry.views.get_mut(view_id)?;
        if !same_folder(view.path(), path) || view.needs_refresh() && navigating {
            return None;
        }
        view.set_options(options);
        Some(view.page(0, clamp_page_rows(page_rows)))
    }

    /// The watcher reported the folder at `path` as gone. Its views keep
    /// their rows for the pane that still shows them, but the next open of
    /// each enumerates, also of the same path: the folder may be there
    /// again, as another folder.
    pub fn mark_folder_gone(&self, path: &str) {
        let mut registry = self.lock();
        let views: Vec<String> = registry
            .views
            .iter()
            .filter(|(_, view)| same_folder(view.path(), path))
            .map(|(view_id, _)| view_id.clone())
            .collect();
        registry.gone.extend(views);
    }

    pub fn range(&self, view_id: &str, offset: u32, count: u32) -> Result<ListingViewPage, String> {
        self.lock()
            .views
            .get(view_id)
            .map(|view| view.page(offset, clamp_page_rows(count)))
            .ok_or_else(|| unknown_view(view_id))
    }

    pub fn positions(
        &self,
        view_id: &str,
        names: &[String],
    ) -> Result<simplefile_core::models::ListingPositions, String> {
        if names.len() > 4096 {
            return Err("Request at most 4096 listing positions at a time.".into());
        }
        self.lock()
            .views
            .get(view_id)
            .map(|view| view.positions(names))
            .ok_or_else(|| unknown_view(view_id))
    }

    pub fn locate(
        &self,
        view_id: &str,
        name: &str,
        prefix: bool,
    ) -> Result<ListingViewPage, String> {
        self.lock()
            .views
            .get(view_id)
            .map(|view| view.locate(name, prefix))
            .ok_or_else(|| unknown_view(view_id))
    }

    /// The folder the view shows.
    pub fn path_of(&self, view_id: &str) -> Option<String> {
        self.lock()
            .views
            .get(view_id)
            .map(|view| view.path().to_string())
    }

    /// Where the view stands now. Taken before its folder is read for a
    /// refresh and handed back to [`Self::refresh`] with what was read.
    pub fn refresh_point(&self, view_id: &str) -> Option<RefreshPoint> {
        let registry = self.lock();
        let view = registry.views.get(view_id)?;
        Some(RefreshPoint {
            path: view.path().to_string(),
            edits: registry.edits.get(view_id).copied().unwrap_or(0),
        })
    }

    /// A failed refresh must not mark another folder or a more recent read
    /// stale. A successful enumeration started at the same point can still win.
    pub fn refresh_failed(&self, view_id: &str, read: &RefreshPoint, message: String) -> Refreshed {
        let mut registry = self.lock();
        let now = registry.edits.get(view_id).copied().unwrap_or(0);
        let Some(view) = registry.views.get_mut(view_id) else {
            return Refreshed::Gone;
        };
        if !same_folder(view.path(), &read.path) {
            return Refreshed::Gone;
        }
        if now != read.edits {
            return Refreshed::Changed;
        }
        Refreshed::Applied(view.refresh_failed(message))
    }

    /// Replaces the view's entries with an enumeration of its folder that
    /// began at `read`, and returns what changed. The folder is read with
    /// the views free, so the view may have moved on meanwhile: see
    /// [`Refreshed`].
    pub fn refresh(
        &self,
        view_id: &str,
        read: &RefreshPoint,
        entries: Vec<FileEntry>,
    ) -> Refreshed {
        let mut registry = self.lock();
        let now = registry.edits.get(view_id).copied().unwrap_or(0);
        let Some(view) = registry.views.get_mut(view_id) else {
            return Refreshed::Gone;
        };
        if !same_folder(view.path(), &read.path) {
            return Refreshed::Gone;
        }
        if now != read.edits {
            return Refreshed::Changed;
        }
        let delta = view.replace_entries(entries);
        registry.edited(view_id);
        // Enumerated again: the rows are those of the folder that is there now.
        registry.gone.remove(view_id);
        Refreshed::Applied(delta)
    }

    /// Closes the view. The entries it held come back when the cache may
    /// keep them (an ordinary local folder).
    pub fn close(&self, view_id: &str) -> Option<DirectoryListing> {
        self.detach(view_id).map(ListingView::into_raw_listing)
    }

    pub(crate) fn detach(&self, view_id: &str) -> Option<ListingView> {
        let mut registry = self.lock();
        // An open still reading its folder is revoked: it would open the
        // view again after the pane closed it.
        registry.opening.remove(view_id);
        registry.edits.remove(view_id);
        let was_gone = registry.gone.remove(view_id);
        registry
            .views
            .remove(view_id)
            .filter(|view| !was_gone && view.is_cacheable())
    }

    /// Closes every view (the session ended).
    pub fn clear(&self) {
        let mut registry = self.lock();
        registry.views.clear();
        registry.opening.clear();
        registry.gone.clear();
        registry.edits.clear();
    }

    /// Applies a change of `path` to the views of its folder. `lookup` reads
    /// what the path is now: `Some` entry, or `None` when it no longer exists.
    /// A change of a viewed folder itself (the watcher reports a storm of
    /// changes that way) asks for those views to be refreshed instead.
    pub fn apply_path_change(
        &self,
        path: &str,
        lookup: impl Fn(&str) -> Option<FileEntry>,
    ) -> ViewChanges {
        let mut changes = ViewChanges::default();
        let target = Path::new(path);
        let parent_and_name = target
            .parent()
            .zip(target.file_name())
            .map(|(parent, name)| (parent.to_string_lossy(), name.to_string_lossy()));

        // Looked up once, only when some view shows the folder by its names,
        // and with the views free: the disk may be a share slow to answer,
        // and a page or a close of any view would wait for it.
        let wanted = parent_and_name.as_ref().is_some_and(|(folder, _)| {
            self.lock().views.values().any(|view| {
                !same_folder(view.path(), path)
                    && same_folder(view.path(), folder)
                    && view.follows_names()
            })
        });
        let current: Option<Option<FileEntry>> = wanted.then(|| lookup(path));
        let mut registry = self.lock();
        let mut edited = Vec::new();
        for (view_id, view) in registry.views.iter_mut() {
            if same_folder(view.path(), path) {
                changes.refresh.push(view_id.clone());
            } else if let Some((ref folder, ref name)) = parent_and_name {
                if same_folder(view.path(), folder) {
                    if !view.follows_names() {
                        // Names may repeat there: only a fresh enumeration can
                        // say which entry changed.
                        changes.refresh.push(view_id.clone());
                        continue;
                    }
                    // A view opened while the path was read: it reads the
                    // folder again.
                    let Some(entry) = current.clone() else {
                        changes.refresh.push(view_id.clone());
                        continue;
                    };
                    let delta = view.apply_entry(name, entry);
                    edited.push(view_id.clone());
                    if !delta.changes.is_empty() || delta.reset {
                        changes.deltas.push(delta);
                    }
                }
            }
        }
        for view_id in edited {
            registry.edited(&view_id);
        }
        changes
    }

    /// Applies the rename of `from` to `to`, two names of one folder, to the
    /// views of that folder: one delta each, whose arriving row says which
    /// name it had. `lookup` reads what `to` is now. A view of either path
    /// itself (a renamed folder that is open) is asked to refresh.
    pub fn apply_path_rename(
        &self,
        from: &str,
        to: &str,
        lookup: impl Fn(&str) -> Option<FileEntry>,
    ) -> ViewChanges {
        let folder_and_name = |path: &str| {
            let path = Path::new(path);
            path.parent().zip(path.file_name()).map(|(folder, name)| {
                (
                    folder.to_string_lossy().to_string(),
                    name.to_string_lossy().to_string(),
                )
            })
        };
        let (Some((from_folder, from_name)), Some((to_folder, to_name))) =
            (folder_and_name(from), folder_and_name(to))
        else {
            return self.apply_path_change(to, lookup);
        };
        if !same_folder(&from_folder, &to_folder) {
            // A move between folders is a removal there and an arrival here.
            return self.apply_path_change(to, lookup);
        }

        let mut changes = ViewChanges::default();
        // Read with the views free, as in `apply_path_change`.
        let wanted = self.lock().views.values().any(|view| {
            !(same_folder(view.path(), to) || same_folder(view.path(), from))
                && same_folder(view.path(), &to_folder)
                && view.follows_names()
        });
        let current: Option<Option<FileEntry>> = wanted.then(|| lookup(to));
        let mut registry = self.lock();
        let mut edited = Vec::new();
        for (view_id, view) in registry.views.iter_mut() {
            if same_folder(view.path(), to) || same_folder(view.path(), from) {
                changes.refresh.push(view_id.clone());
            } else if same_folder(view.path(), &to_folder) {
                if !view.follows_names() {
                    changes.refresh.push(view_id.clone());
                    continue;
                }
                let Some(entry) = current.clone() else {
                    changes.refresh.push(view_id.clone());
                    continue;
                };
                let delta = view.apply_rename(&from_name, &to_name, entry);
                edited.push(view_id.clone());
                if !delta.changes.is_empty() || delta.reset {
                    changes.deltas.push(delta);
                }
            }
        }
        for view_id in edited {
            registry.edited(&view_id);
        }
        changes
    }
}

fn clamp_page_rows(rows: u32) -> u32 {
    if rows == 0 {
        DEFAULT_PAGE_ROWS
    } else {
        rows.min(MAX_PAGE_ROWS)
    }
}

fn same_folder(left: &str, right: &str) -> bool {
    SessionCache::normalize_key(left) == SessionCache::normalize_key(right)
}

fn unknown_view(view_id: &str) -> String {
    format!("Listing view is not open: {view_id}")
}

#[cfg(test)]
mod tests {
    use super::*;

    fn entry(name: &str, size: u64) -> FileEntry {
        FileEntry {
            name: name.to_string(),
            path: format!(r"C:\work\{name}"),
            is_dir: false,
            is_symlink: false,
            is_hidden: false,
            is_system: false,
            size,
            modified: "2026-11-01 10:00".to_string(),
            extension: "txt".to_string(),
            permissions: None,
            symlink_target: None,
            git_status: None,
            created: String::new(),
            accessed: String::new(),
            attributes: String::new(),
            link_kind: None,
            link_state: None,
        }
    }

    fn listing(path: &str, names: &[&str]) -> DirectoryListing {
        DirectoryListing {
            path: path.to_string(),
            parent: None,
            entries: names.iter().map(|name| entry(name, 1)).collect(),
            is_network: false,
        }
    }

    /// An open with nothing else under way for the view.
    fn open_now(
        views: &ListingViews,
        view_id: &str,
        listing: DirectoryListing,
        paths_follow_names: bool,
        options: ListingViewOptions,
        page_rows: u32,
    ) -> (ListingViewPage, Option<DirectoryListing>) {
        let ticket = views.begin_open(view_id);
        views
            .open(
                view_id,
                ticket,
                listing,
                paths_follow_names,
                options,
                page_rows,
            )
            .expect("no later open superseded this one")
    }

    #[test]
    fn reattaching_an_ordered_view_advances_revision_and_honors_the_open_ticket() {
        let views = ListingViews::default();
        let make = || {
            ListingView::new(
                "one",
                DirectoryListing {
                    path: r"R:\albums".into(),
                    parent: None,
                    is_network: false,
                    entries: vec![],
                },
                true,
                ListingViewOptions::default(),
            )
        };
        let first = views.begin_open("one");
        let page = views.install_view("one", first, make(), 512).unwrap().0;
        let saved = views.detach("one").unwrap();
        let old = views.begin_open("two");
        let current = views.begin_open("two");
        assert!(views.install_view("two", old, make(), 512).is_none());
        let next = views.install_view("two", current, saved, 512).unwrap().0;
        assert!(next.revision > page.revision);
        assert_eq!(next.view_id, "two");
        assert!(views.range("one", 0, 1).is_err());
    }

    /// A pane on folder A starts opening slow folder B, then goes back to A
    /// before B finishes. A needs no enumeration, and B must still lose.
    #[test]
    fn going_back_to_the_folder_shown_supersedes_the_open_it_interrupted() {
        let views = ListingViews::default();
        open_now(
            &views,
            "primary",
            listing(r"C:\a", &["a.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );
        let slow = views.begin_open("primary");

        let back = views.begin_open("primary");
        let page = views
            .reconfigure("primary", r"C:\a", ListingViewOptions::default(), 0)
            .expect("the view still shows the folder");
        views.finish_open("primary", back);
        assert_eq!(r"C:\a", page.path);

        assert!(views
            .open(
                "primary",
                slow,
                listing(r"C:\b", &["b.txt"]),
                true,
                ListingViewOptions::default(),
                0
            )
            .is_none());
        assert_eq!(Some(r"C:\a".to_string()), views.path_of("primary"));
    }

    /// Asking the view for another order is not a navigation: it leaves an
    /// open that is under way alone.
    #[test]
    fn only_the_latest_navigation_can_keep_enumerating() {
        let views = ListingViews::default();
        let first = views.begin_open("primary");
        let other = views.begin_open("secondary");
        assert!(views.is_current_open("primary", first));
        let second = views.begin_open("primary");
        let latest = views.begin_open("primary");
        assert!(!views.is_current_open("primary", first));
        assert!(!views.is_current_open("primary", second));
        assert!(views.is_current_open("primary", latest));
        assert!(views.is_current_open("secondary", other));
        views.close("primary");
        assert!(!views.is_current_open("primary", latest));
    }

    #[test]
    fn a_reconfiguration_alone_supersedes_nothing() {
        let views = ListingViews::default();
        open_now(
            &views,
            "primary",
            listing(r"C:\a", &["a.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );
        let navigation = views.begin_open("primary");

        assert!(views
            .reconfigure("primary", r"C:\a", ListingViewOptions::default(), 0)
            .is_some());

        let (page, _) = views
            .open(
                "primary",
                navigation,
                listing(r"C:\b", &["b.txt"]),
                true,
                ListingViewOptions::default(),
                0,
            )
            .expect("the navigation was not superseded");
        assert_eq!(r"C:\b", page.path);
    }

    #[test]
    fn a_change_in_a_folder_whose_names_may_repeat_asks_for_a_refresh() {
        let views = ListingViews::default();
        open_now(
            &views,
            "primary",
            listing(r"C:\bin", &["notes.txt"]),
            false,
            ListingViewOptions::default(),
            0,
        );

        let changes =
            views.apply_path_change(r"C:\bin\notes.txt", |_| panic!("not looked up by name"));

        assert_eq!(vec!["primary".to_string()], changes.refresh);
        assert!(changes.deltas.is_empty());
    }

    fn work() -> (&'static str, &'static str) {
        if cfg!(windows) {
            (r"C:\work", r"C:\work\b.txt")
        } else {
            ("/work", "/work/b.txt")
        }
    }

    fn shown(views: &ListingViews, view_id: &str) -> Vec<String> {
        views
            .range(view_id, 0, 100)
            .unwrap()
            .entries
            .into_iter()
            .map(|entry| entry.name)
            .collect()
    }

    /// A folder is enumerated with the views free, and the watcher may add
    /// a row meanwhile. The enumeration is then older than the view: applied,
    /// it removed the row again and nothing brought it back.
    #[test]
    fn a_failed_refresh_keeps_rows_until_recovery_even_without_row_changes() {
        let views = ListingViews::default();
        let (folder, _) = work();
        let page = open_now(
            &views,
            "primary",
            listing(folder, &["a.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );
        let read = views.refresh_point("primary").unwrap();
        let Refreshed::Applied(failed) = views.refresh_failed("primary", &read, "offline".into())
        else {
            panic!()
        };
        assert_eq!(failed.base_revision, page.0.revision);
        assert!(failed.revision > failed.base_revision);
        assert_eq!(failed.refresh_error.as_deref(), Some("offline"));
        assert_eq!(shown(&views, "primary"), ["a.txt"]);
        assert!(views
            .reuse_rows("primary", folder, ListingViewOptions::default(), 0, true)
            .is_none());
        let Refreshed::Applied(restored) = views.refresh("primary", &read, vec![entry("a.txt", 1)])
        else {
            panic!()
        };
        assert_eq!(restored.base_revision, failed.revision);
        assert!(restored.revision > failed.revision);
        assert!(restored.changes.is_empty());
        assert_eq!(restored.refresh_error, None);
        assert!(matches!(
            views.refresh_failed("primary", &read, "late".into()),
            Refreshed::Changed
        ));
        assert!(views.close("primary").is_some());
    }

    #[test]
    fn stale_rows_are_not_cached_and_late_refresh_cannot_poison_a_reopened_id() {
        let views = ListingViews::default();
        let (folder, file) = work();
        let open = || {
            open_now(
                &views,
                "primary",
                listing(folder, &["a.txt"]),
                true,
                ListingViewOptions::default(),
                0,
            )
        };
        open();
        let read = views.refresh_point("primary").unwrap();
        views.refresh_failed("primary", &read, "offline".into());
        let changes = views.apply_path_change(file, |_| Some(entry("b.txt", 5)));
        assert_eq!(changes.deltas[0].refresh_error.as_deref(), Some("offline"));
        assert!(views.close("primary").is_none());
        open();
        assert!(matches!(
            views.refresh_failed("primary", &read, "late".into()),
            Refreshed::Changed
        ));
        assert!(views.close("primary").is_some());
    }

    #[test]
    fn a_folder_read_before_the_watcher_changed_the_view_does_not_replace_it() {
        let (folder, file) = work();
        let views = ListingViews::default();
        open_now(
            &views,
            "primary",
            listing(folder, &["a.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );

        let read = views.refresh_point("primary").unwrap();
        // The folder is read here and holds a.txt alone; then b.txt arrives.
        views.apply_path_change(file, |_| Some(entry("b.txt", 1)));

        assert!(matches!(
            views.refresh("primary", &read, vec![entry("a.txt", 1)]),
            Refreshed::Changed
        ));
        assert_eq!(shown(&views, "primary"), ["a.txt", "b.txt"]);

        // Read again after the change, it is applied.
        let read = views.refresh_point("primary").unwrap();
        let entries = vec![entry("a.txt", 1), entry("b.txt", 1), entry("c.txt", 1)];
        assert!(matches!(
            views.refresh("primary", &read, entries),
            Refreshed::Applied(_)
        ));
        assert_eq!(shown(&views, "primary"), ["a.txt", "b.txt", "c.txt"]);
    }

    /// Two refreshes of one view run at once: the folder read first must
    /// not replace the one read later.
    #[test]
    fn of_two_refreshes_the_folder_read_first_does_not_replace_the_one_read_later() {
        let (folder, _) = work();
        let views = ListingViews::default();
        open_now(
            &views,
            "primary",
            listing(folder, &["a.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );
        let first = views.refresh_point("primary").unwrap();
        let second = views.refresh_point("primary").unwrap();

        let later = vec![entry("a.txt", 1), entry("b.txt", 1)];
        assert!(matches!(
            views.refresh("primary", &second, later),
            Refreshed::Applied(_)
        ));
        assert!(matches!(
            views.refresh("primary", &first, vec![entry("a.txt", 1)]),
            Refreshed::Changed
        ));
        assert_eq!(shown(&views, "primary"), ["a.txt", "b.txt"]);
    }

    /// Another order or filter of the same rows is no change of the folder:
    /// a refresh read before it still applies.
    #[test]
    fn a_refresh_survives_a_change_of_order() {
        let (folder, _) = work();
        let views = ListingViews::default();
        open_now(
            &views,
            "primary",
            listing(folder, &["a.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );
        let read = views.refresh_point("primary").unwrap();
        let options = ListingViewOptions {
            sort_ascending: false,
            ..ListingViewOptions::default()
        };
        views.reconfigure("primary", folder, options, 0).unwrap();

        assert!(matches!(
            views.refresh("primary", &read, vec![entry("a.txt", 1)]),
            Refreshed::Applied(_)
        ));
    }

    #[test]
    fn a_refresh_of_a_view_that_is_closed_or_elsewhere_is_gone() {
        let (folder, _) = work();
        let views = ListingViews::default();
        open_now(
            &views,
            "primary",
            listing(folder, &["a.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );
        let read = views.refresh_point("primary").unwrap();
        views.close("primary");

        assert!(matches!(
            views.refresh("primary", &read, vec![]),
            Refreshed::Gone
        ));
        assert!(views.refresh_point("primary").is_none());
    }

    /// The pane closed the view while its folder was still being read. The
    /// read finishes afterwards and used to open the view again, with
    /// nobody left to close it.
    #[test]
    fn a_close_revokes_an_open_that_is_under_way() {
        let (folder, _) = work();
        let views = ListingViews::default();
        let ticket = views.begin_open("primary");

        views.close("primary");

        assert!(views
            .open(
                "primary",
                ticket,
                listing(folder, &["a.txt"]),
                true,
                ListingViewOptions::default(),
                0,
            )
            .is_none());
        assert!(views.range("primary", 0, 10).is_err());
    }

    #[test]
    fn the_open_started_last_becomes_the_view_whichever_finishes_last() {
        let views = ListingViews::default();
        // The pane navigates to a slow folder, then at once to a quick one.
        let slow = views.begin_open("primary");
        let quick = views.begin_open("primary");
        let other_pane = views.begin_open("secondary");

        let (page, _) = views
            .open(
                "primary",
                quick,
                listing(r"C:\quick", &["q.txt"]),
                true,
                ListingViewOptions::default(),
                0,
            )
            .expect("the newest open");
        assert_eq!(r"C:\quick", page.path);
        // The slow folder finishes afterwards and must not replace it.
        assert!(views
            .open(
                "primary",
                slow,
                listing(r"C:\slow", &["s.txt"]),
                true,
                ListingViewOptions::default(),
                0
            )
            .is_none());
        assert_eq!(Some(r"C:\quick".to_string()), views.path_of("primary"));
        // Opens of another view are not affected.
        assert!(views
            .open(
                "secondary",
                other_pane,
                listing(r"C:\slow", &["s.txt"]),
                true,
                ListingViewOptions::default(),
                0
            )
            .is_some());
    }

    fn names(page: &ListingViewPage) -> Vec<&str> {
        page.entries
            .iter()
            .map(|entry| entry.name.as_str())
            .collect()
    }

    #[test]
    fn open_returns_the_first_page_and_range_the_rest() {
        let views = ListingViews::default();
        let (first, left_behind) = open_now(
            &views,
            "primary",
            listing(r"C:\work", &["c.txt", "a.txt", "b.txt"]),
            true,
            ListingViewOptions::default(),
            2,
        );
        assert!(left_behind.is_none());
        assert_eq!((3, 0), (first.total, first.offset));
        assert_eq!(vec!["a.txt", "b.txt"], names(&first));

        let rest = views.range("primary", 2, 50).expect("the view is open");
        assert_eq!(vec!["c.txt"], names(&rest));
        assert_eq!(first.revision, rest.revision);
        assert!(views.range("secondary", 0, 1).is_err());
    }

    #[test]
    fn reconfigure_resorts_the_same_folder_and_refuses_another() {
        let views = ListingViews::default();
        open_now(
            &views,
            "primary",
            listing(r"C:\work", &["a.txt", "b.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );
        let descending = ListingViewOptions {
            sort_ascending: false,
            ..ListingViewOptions::default()
        };

        let page = views
            .reconfigure("primary", r"c:\WORK\", descending.clone(), 0)
            .expect("the same folder, spelled differently");
        assert_eq!(vec!["b.txt", "a.txt"], names(&page));
        assert!(views
            .reconfigure("primary", r"C:\other", descending.clone(), 0)
            .is_none());
        assert!(views
            .reconfigure("secondary", r"C:\work", descending, 0)
            .is_none());
    }

    /// What a changed path is now is read from the disk, which a share slow
    /// to answer can hold. It is read with the views free: under their lock,
    /// a page or a close of any view waited for it, on the session loop.
    #[test]
    fn a_changed_path_is_looked_up_with_the_views_free() {
        let (folder, file, renamed) = if cfg!(windows) {
            (r"C:\work", r"C:\work\b.txt", r"C:\work\c.txt")
        } else {
            ("/work", "/work/b.txt", "/work/c.txt")
        };
        let views = ListingViews::default();
        open_now(
            &views,
            "primary",
            listing(folder, &["a.txt", "b.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );
        let free = std::cell::Cell::new(None);
        let looked_up = |_: &str| {
            free.set(Some(views.inner.try_lock().is_ok()));
            Some(entry("b.txt", 9))
        };

        views.apply_path_change(file, looked_up);
        assert_eq!(free.take(), Some(true), "looked up under the views' lock");

        views.apply_path_rename(file, renamed, |_| {
            free.set(Some(views.inner.try_lock().is_ok()));
            Some(entry("c.txt", 9))
        });
        assert_eq!(free.take(), Some(true), "looked up under the views' lock");
    }

    #[test]
    fn a_file_change_reaches_every_view_of_its_folder_and_no_other() {
        let views = ListingViews::default();
        open_now(
            &views,
            "primary",
            listing(r"C:\work", &["a.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );
        open_now(
            &views,
            "secondary",
            listing(r"C:\WORK", &["a.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );
        open_now(
            &views,
            "tab",
            listing(r"C:\elsewhere", &["a.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );

        let added = views.apply_path_change(r"C:\work\b.txt", |_| Some(entry("b.txt", 9)));
        let mut touched: Vec<&str> = added
            .deltas
            .iter()
            .map(|delta| delta.view_id.as_str())
            .collect();
        touched.sort();
        assert_eq!(vec!["primary", "secondary"], touched);
        assert!(added.refresh.is_empty());
        assert_eq!(2, views.range("primary", 0, 10).unwrap().total);
        assert_eq!(1, views.range("tab", 0, 10).unwrap().total);

        let removed = views.apply_path_change(r"C:\work\a.txt", |_| None);
        assert_eq!(2, removed.deltas.len());
        assert_eq!(
            vec!["b.txt"],
            names(&views.range("secondary", 0, 10).unwrap())
        );

        let unseen = views.apply_path_change(r"C:\work\ghost.txt", |_| None);
        assert!(unseen.deltas.is_empty() && unseen.refresh.is_empty());
    }

    #[test]
    fn a_rename_reaches_the_views_of_its_folder_as_one_delta_each() {
        let views = ListingViews::default();
        for (view_id, folder) in [("primary", r"C:\work"), ("secondary", r"C:\WORK")] {
            open_now(
                &views,
                view_id,
                listing(folder, &["a.txt", "m.txt"]),
                true,
                ListingViewOptions::default(),
                0,
            );
        }
        // A view of the renamed folder itself, and one of somewhere else.
        open_now(
            &views,
            "inside",
            listing(r"C:\work\a.txt", &[]),
            true,
            ListingViewOptions::default(),
            0,
        );
        open_now(
            &views,
            "tab",
            listing(r"C:\elsewhere", &["a.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );

        let looked_up = std::cell::Cell::new(0);
        let renamed = views.apply_path_rename(r"C:\work\a.txt", r"C:\work\z.txt", |path| {
            looked_up.set(looked_up.get() + 1);
            assert_eq!(r"C:\work\z.txt", path);
            Some(entry("z.txt", 9))
        });
        // Read once, however many views show the folder.
        assert_eq!(1, looked_up.get());
        assert_eq!(vec!["inside".to_string()], renamed.refresh);
        let mut touched: Vec<&str> = renamed
            .deltas
            .iter()
            .map(|delta| delta.view_id.as_str())
            .collect();
        touched.sort();
        assert_eq!(vec!["primary", "secondary"], touched);
        for delta in &renamed.deltas {
            let arrival = delta
                .changes
                .iter()
                .find(|change| change.entry.is_some())
                .expect("the new name arrives");
            assert_eq!(Some("a.txt"), arrival.renamed_from.as_deref());
            assert_eq!(2, delta.changes.len());
        }
        assert_eq!(
            vec!["m.txt", "z.txt"],
            names(&views.range("primary", 0, 10).unwrap())
        );
        assert_eq!(1, views.range("tab", 0, 10).unwrap().total);

        // Two paths that are not names of one folder: the arrival alone.
        let moved = views.apply_path_rename(r"C:\elsewhere\x.txt", r"C:\work\x.txt", |_| {
            Some(entry("x.txt", 1))
        });
        assert!(moved
            .deltas
            .iter()
            .flat_map(|delta| &delta.changes)
            .all(|change| change.renamed_from.is_none()));
        assert_eq!(3, views.range("primary", 0, 10).unwrap().total);
    }

    #[test]
    fn the_views_of_a_folder_that_is_gone_are_not_shown_again_or_cached_without_an_enumeration() {
        let views = ListingViews::default();
        for view_id in ["primary", "secondary", "tab"] {
            open_now(
                &views,
                view_id,
                listing(r"C:\work\out", &["old.txt"]),
                true,
                ListingViewOptions::default(),
                0,
            );
        }
        open_now(
            &views,
            "elsewhere",
            listing(r"C:\other", &["a.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );
        views.mark_folder_gone(r"C:\WORK\out\");

        // The rows stay for the pane that still shows them.
        assert_eq!(1, views.range("primary", 0, 10).unwrap().total);
        // But the folder is not opened from them, under whatever order.
        assert!(views
            .reconfigure("primary", r"C:\work\out", ListingViewOptions::default(), 0)
            .is_none());
        assert!(views
            .reconfigure("elsewhere", r"C:\other", ListingViewOptions::default(), 0)
            .is_some());

        // Navigating away does not hand the rows to the cache; an enumeration
        // of the folder (it was made again) makes the view good again.
        let ticket = views.begin_open("primary");
        let (_, left_behind) = views
            .open(
                "primary",
                ticket,
                listing(r"C:\work", &["out"]),
                true,
                ListingViewOptions::default(),
                0,
            )
            .unwrap();
        assert!(left_behind.is_none());
        assert!(views
            .reconfigure("primary", r"C:\work", ListingViewOptions::default(), 0)
            .is_some());

        let read = views.refresh_point("secondary").unwrap();
        assert!(matches!(
            views.refresh("secondary", &read, vec![entry("new.txt", 1)]),
            Refreshed::Applied(_)
        ));
        let page = views
            .reconfigure(
                "secondary",
                r"C:\work\out",
                ListingViewOptions::default(),
                0,
            )
            .expect("an enumerated view shows its folder again");
        assert_eq!(vec!["new.txt"], names(&page));

        assert!(views.close("tab").is_none());
        assert!(views.close("elsewhere").is_some());
    }

    #[test]
    fn a_change_of_the_folder_itself_asks_for_a_refresh() {
        let views = ListingViews::default();
        open_now(
            &views,
            "primary",
            listing(r"C:\work", &["a.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );

        let storm = views.apply_path_change(r"C:\work", |_| panic!("the folder is not looked up"));
        assert_eq!(vec!["primary".to_string()], storm.refresh);
        assert!(storm.deltas.is_empty());

        let read = views.refresh_point("primary").unwrap();
        let Refreshed::Applied(delta) = views.refresh("primary", &read, vec![entry("z.txt", 1)])
        else {
            panic!("the view still shows the folder");
        };
        assert_eq!(1, delta.total);
        let elsewhere = RefreshPoint {
            path: r"C:\moved-on".to_string(),
            ..views.refresh_point("primary").unwrap()
        };
        assert!(matches!(
            views.refresh("primary", &elsewhere, Vec::new()),
            Refreshed::Gone
        ));
    }

    #[test]
    fn navigating_a_view_hands_back_the_folder_it_left_but_a_reload_does_not() {
        let views = ListingViews::default();
        open_now(
            &views,
            "primary",
            listing(r"C:\work", &["a.txt", "b.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );

        let (_, reloaded) = open_now(
            &views,
            "primary",
            listing(r"c:\WORK", &["a.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );
        assert!(reloaded.is_none());

        let (page, left) = open_now(
            &views,
            "primary",
            listing(r"C:\next", &["n.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );
        assert_eq!(r"C:\next", page.path);
        // The view it left is the reloaded one, with the reload's spelling of the folder and its one entry.
        let left = left.expect("the folder the pane left");
        assert_eq!((r"c:\WORK", 1), (left.path.as_str(), left.entries.len()));

        // An archive folder or the Recycle Bin is never handed to the cache.
        open_now(
            &views,
            "secondary",
            listing(r"C:\a.zip", &["x.txt"]),
            false,
            ListingViewOptions::default(),
            0,
        );
        let (_, uncached) = open_now(
            &views,
            "secondary",
            listing(r"C:\next", &["n.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );
        assert!(uncached.is_none());
        assert!(views.close("secondary").is_some());
    }

    #[test]
    fn close_hands_back_the_entries_and_forgets_the_view() {
        let views = ListingViews::default();
        open_now(
            &views,
            "primary",
            listing(r"C:\work", &["a.txt", "b.txt"]),
            true,
            ListingViewOptions::default(),
            0,
        );
        assert_eq!(Some(r"C:\work".to_string()), views.path_of("primary"));

        let raw = views.close("primary").expect("the view was open");
        assert_eq!(2, raw.entries.len());
        assert!(views.close("primary").is_none());
        assert!(views.path_of("primary").is_none());
    }
}
