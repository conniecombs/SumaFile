using System.Collections.Frozen;
using SimpleFile.Ipc;
using static SimpleFile.Core.PilotRouteEffect;
using static SimpleFile.Core.PilotRouteSurface;

namespace SimpleFile.Core;

internal enum PilotRouteSurface { Ordinary, Engine, Transport, NonRpc }

// Classify by the strongest effect of the entry point. A command that can
// create a new job remains a write even if an exact retry is a lookup.
internal enum PilotRouteEffect { Observe, Inspect, Session, Write, Launch, Settle, Recover, Admission }

internal sealed record PilotRouteScope(
    string Owner, string Claim, string Aliases, string Recovery, string StopEvidence);

internal sealed record PilotRoute(
    string Name, PilotRouteSurface Surface, PilotRouteEffect Effect, PilotRouteScope Scope);

// A reviewed inventory, deliberately independent of the generated method lists.
// This describes the boundary of the pilot. It does not discover processes,
// acquire leases, confer access to paths or certify that a participant stopped.
internal static class PilotRoutes
{
    private static readonly FrozenDictionary<string, PilotRoute> Reviewed = Build();

    internal static IEnumerable<PilotRoute> Inventory => Reviewed.Values;

    internal static PilotRoute? Find(string? name) =>
        name is not null && Reviewed.TryGetValue(name, out var route) ? route : null;

    // Only used on the Explorer's *ordinary* service pipe. Its database
    // belongs to the fresh shell profile. No filesystem writer, transfer
    // control, shell launch or recovery command belongs to this observer.
    internal static bool AllowsExplorerBrowser(string? method) => Find(method) switch
    {
        { Surface: Transport } => method is "ipc.handshake" or "ipc.health" or "ipc.shutdown",
        { Surface: Ordinary, Effect: Observe or Inspect } => method is
            "get_app_version" or "list_directory" or "list_subdirectories"
            or "get_entry_info" or "get_listing_positions" or "get_listing_view_range"
            or "file_identity" or "get_db_setting" or "get_db_settings"
            or "get_file_annotations" or "get_tags_for_path" or "transfer_drives",
        { Surface: Ordinary, Effect: Session } => method is "open_listing_view" or "refresh_listing_view"
            or "watch_directory" or "session_cache",
        { Surface: Ordinary, Effect: Settle } => method is "close_listing_view" or "unwatch_directory"
            or "cancel_entry_facts",
        { Surface: Ordinary, Effect: Write } => method is "get_entry_facts" or "put_entry_facts",
        _ => false,
    };

    internal static bool MatchesProtocol(IEnumerable<string>? ordinary, IEnumerable<string>? engine) =>
        Exact(ordinary, Ordinary, Protocol.DomainMethodCount) &&
        Exact(engine, Engine, Protocol.PilotDomainMethodCount) &&
        Exact([Protocol.HandshakeMethod, Protocol.HealthMethod, Protocol.ShutdownMethod], Transport, 3);

    // Even an unchanged engine surface is insufficient if an ordinary route
    // was added or moved across the boundary without an ownership review.
    internal static bool CoversEngineScope(IEnumerable<string>? routes) =>
        MatchesProtocol(Protocol.DomainMethods, Protocol.PilotDomainMethods) &&
        Exact(routes, Engine, Protocol.PilotDomainMethodCount);

    private static bool Exact(IEnumerable<string>? names, PilotRouteSurface surface, int count)
    {
        if (names is null || count == 0 || Reviewed.Values.Count(r => r.Surface == surface) != count)
            return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
            if (Find(name)?.Surface != surface || !seen.Add(name)) return false;
        return seen.Count == count;
    }

    // An upper bound for the status client during drain. The caller must
    // independently bind the epoch, captured operation, command and version.
    // The maintenance coordinator alone can change admission and request exit.
    internal static bool AllowsDuringDrain(string? method, bool capturedOperation) =>
        MatchesProtocol(Protocol.DomainMethods, Protocol.PilotDomainMethods) &&
        Find(method) is { Surface: Engine } route && (route.Effect switch
        {
            Observe => true,
            Settle or Recover => capturedOperation,
            _ => false,
        });

    private delegate void Register(PilotRouteSurface surface, PilotRouteEffect effect, PilotRouteScope scope, params string[] names);

    private static FrozenDictionary<string, PilotRoute> Build()
    {
        var rows = new Dictionary<string, PilotRoute>(StringComparer.Ordinal);
        void Add(PilotRouteSurface surface, PilotRouteEffect effect, PilotRouteScope scope, params string[] names)
        {
            foreach (var name in names) rows.Add(name, new(name, surface, effect, scope));
        }

        RegisterPilot(Add);
        RegisterFileOperations(Add);
        RegisterExtensions(Add);
        RegisterDesktop(Add);
        RegisterMaintenance(Add);
        return rows.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static void RegisterPilot(Register add)
    {
        var engine = new PilotRouteScope(
            "Isolated engine leased to one profile and generation, independent of UI connections",
            "Accepted ticket, shared source read, exclusive destination name and stage, attached index",
            "Fixed NTFS root, volume and file IDs, parent and case aliases, reject reparse or uncertain scope",
            "Retain terminal receipts and reconcile abandoned attempts under lease, never resubmit on reconnect",
            "Frozen and drained, no pending claims, retained watermark, clean verified exit and launch lock");
        add(Engine, Observe, engine, "get_local_copy_snapshot", "get_local_copy_page", "wait_local_copy_change",
            "get_local_copy_progress", "get_local_copy_pause", "get_local_copy_history", "get_local_copy_admission",
            "get_local_copy_reviews");
        add(Engine, Inspect, engine, "get_local_copy_conflict");
        add(Engine, Write, engine, "submit_local_copy", "submit_local_move", "submit_local_replace", "submit_local_folder",
            "resolve_local_copy_conflict", "apply_local_copy_history", "preserve_local_copy_review");
        add(Engine, Settle, engine, "set_local_copy_pause", "cancel_local_copy", "acknowledge_local_copy");
        add(Engine, Recover, engine, "get_local_copy_receipt");
        add(Engine, Admission, engine, "set_local_copy_admission");

        var pilotClient = new PilotRouteScope(
            "Pilot desktop or test submitter, separate from the accepted job owner",
            "New proposal under the ticket lease, encrypted workspace and local receipt projection",
            "Registered profile identity, transfer queue, checkpoint backup, history database and sidecars",
            "Load passive state, replay committed receipts by ID and withhold ACK until projection commits",
            "Fence client launches and verify checkpoint, queue and history handles are closed");
        add(NonRpc, Write, pilotClient, "pilot:proposal", "pilot:workspace", "pilot:history-projection");

        var launcher = new PilotRouteScope(
            "Pilot supervisor, desktop launcher or legacy single-connection adapter",
            "Runtime registration, profile binding, restart records and launch ownership",
            "Profile and generation digest, Windows session, process creation time and verified executable",
            "Adopt a verified owner or defer, never spawn another writer on loss of a reply",
            "Hold the launch fence, verify owner retirement and exclude the adapter and relaunch paths");
        add(NonRpc, Launch, launcher, "pilot:supervisor", "pilot:relaunch", "pilot:adapter");
        add(NonRpc, Write, launcher, "pilot:ui-lifetime", "pilot:binding-migration");

        var transport = new PilotRouteScope(
            "Authenticated endpoint for the lifetime of one connection",
            "Peer identity and current process generation", "Pipe name, session, PID and creation time",
            "Reconnect to a verified endpoint after loss of transport",
            "Verify actual process exit separately from shutdown replies");
        add(Transport, Session, transport, "ipc.handshake");
        add(Transport, Observe, transport, "ipc.health");
        add(Transport, Admission, transport, "ipc.shutdown");
    }

    private static void RegisterFileOperations(Register add)
    {
        var service = new PilotRouteScope(
            "Ordinary service and its window-owned session",
            "Readers, scans, watchers, listing views and caches",
            "Directory ancestors, case, links, archive members and mapped paths",
            "Drop stale views and enumerate again, never promote scan results to write authority",
            "Close watchers and reads, drain cache activity and verify service exit");
        add(Ordinary, Observe, service, "get_app_version", "get_app_about_info", "get_home_dir");
        add(Ordinary, Inspect, service, "list_drives", "list_directory", "list_subdirectories", "get_entry_info",
            "get_listing_positions", "get_listing_view_range", "calculate_folder_size",
            "count_folder_items", "get_folder_metrics", "compare_with_progress", "compare_files", "validate_search",
            "search_files", "disk_cleanup", "duplicate_check", "duplicate_verify", "file_identity", "get_link_info",
            "compute_checksum", "get_file_metadata");
        add(Ordinary, Session, service, "open_listing_view", "refresh_listing_view", "session_cache", "watch_directory");
        add(Ordinary, Settle, service, "close_listing_view", "unwatch_directory", "cancel_entry_facts",
            "cancel_folder_size", "cancel_folder_item_count", "cancel_count_items", "cancel_folder_metrics",
            "cancel_search", "cancel_disk_cleanup", "cancel_duplicate_check");
        add(NonRpc, Write, service, "background:open-with-sweep");

        var native = new PilotRouteScope(
            "Window dispatcher and ordinary service, including direct core handlers",
            "Exclusive old and new names, affected subtrees, link targets, metadata and recycle entries",
            "Volume and file IDs, hard links, reparse points, parent names, recycle identities and case",
            "Recheck revisions and each item outcome before any new action",
            "Settle item outcomes, close shell handles and verify each writing owner exited");
        add(Ordinary, Write, native, "create_directory", "create_file", "create_shortcut", "create_link",
            "delete_entry", "move_to_trash", "move_to_trash_each", "restore_recycle_bin",
            "restore_recycle_bin_each", "empty_recycle_bin", "rename_entry", "batch_rename",
            "remove_cleanup_file", "duplicate_remove", "duplicate_hard_link");
        add(NonRpc, Write, native, "desktop:metadata-edit", "desktop:unpack-folder",
            "history:undo", "history:redo", "history:repeat", "history:rollback", "desktop:report-export");

        var transfer = new PilotRouteScope(
            "Window queue and ordinary service transfer workers",
            "Read sources, exclusive move sources, targets, kept stages, destination journals and queue tickets",
            "Mapped drives and UNC, hard links, volume aliases, overlapping trees and generated names",
            "Respect existing ticket and recovery evidence, require a fresh decision for retry or replacement",
            "Durably settle queue and journals, release every reservation and verify service and queue owner exit");
        add(Ordinary, Inspect, transfer, "preflight_retry", "preflight_transfer", "transfer_drives", "review_transfer_hold");
        add(Ordinary, Write, transfer, "copy_entry", "move_entry", "copy_entry_resolved", "move_entry_resolved",
            "copy_with_progress", "move_with_progress");
        add(Ordinary, Recover, transfer, "recover_interrupted_transfers", "discard_kept_files");
        add(Ordinary, Settle, transfer, "cancel_operation", "pause_operation", "resume_operation");
        add(NonRpc, Write, transfer, "frame:SFT1.copy", "frame:SFT1.move", "queue:reserve", "queue:resume",
            "queue:retry", "queue:forget", "transfer:mounted-share", "transfer:cloud-placeholder");
        add(NonRpc, Recover, transfer, "background:destination-journal", "background:kept-stage-cleanup");

        var sync = new PilotRouteScope(
            "Desktop sync execution and service transport for the run",
            "Both roots, stage names, version directories, deletes and persisted sync review",
            "Root overlap, renamed ancestors, case, hard links and provider aliases",
            "Revalidate both trees and recorded outcomes before promotion, delete or resumed review",
            "Close both roots and transport, persist outcomes, release stages and verify both owners exited");
        add(NonRpc, Inspect, sync, "sync:compare", "sync:review");
        add(NonRpc, Write, sync, "sync:apply", "sync:publish", "sync:delete", "sync:resume", "comparison:copy");
    }

    private static void RegisterExtensions(Register add)
    {
        var archive = new PilotRouteScope(
            "Service archive dispatcher, registered engine, plugin backend and its children",
            "Container, selected members, output tree, temporary extraction and engine registrations",
            "Archive virtual paths, normalized entry names, extracted descendants and physical container identity",
            "Reconcile the container and every output before retrying a partial operation",
            "Settle archive work, unregister engines and verify backend, helper and service exit");
        add(Ordinary, Inspect, archive, "list_archive", "get_archive_capabilities");
        add(Ordinary, Session, archive, "register_archive_engine");
        add(Ordinary, Settle, archive, "unregister_archive_engine");
        add(Ordinary, Write, archive, "delete_archive_members", "extract_archive", "create_archive");
        add(NonRpc, Write, archive, "archive:member-transfer", "archive:backend-write", "archive:helper");

        var provider = new PilotRouteScope(
            "Host-owned provider session, plugin backend and remote service",
            "Provider namespace, credentials in the plugin, local transfer endpoints and remote effects",
            "Actual protocol, account and server root, case-sensitive provider names and mapped local aliases",
            "Re-list and reconcile uncertain remote outcomes before retry, especially rename and delete",
            "Provider confirms settlement, session disposed and backend and descendant exits verified");
        add(NonRpc, Inspect, provider, "provider:list");
        add(NonRpc, Write, provider, "provider:mkdir", "provider:rename", "provider:delete",
            "provider:upload", "provider:download", "provider:retry");
        add(NonRpc, Settle, provider, "provider:cancel", "provider:disconnect");

        var plugin = new PilotRouteScope(
            "Managed contribution in the UI, native backend and nested helpers in a host-owned job",
            "Declared package roots, profile and host callbacks, opaque effects excluded",
            "Package ID and build, overridden roots, provider names, archive registrations and file aliases",
            "Verify package and approval state, require owner reconciliation for callback effects",
            "Disable new callbacks, finish outstanding calls, close managed host and verify the entire job exited");
        add(NonRpc, Write, plugin, "plugin:action", "plugin:labels", "plugin:row-callback", "plugin:settings",
            "plugin:host-callback", "plugin:backend", "plugin:helper", "plugin:install", "plugin:upgrade", "plugin:remove");
    }

    private static void RegisterDesktop(Register add)
    {
        var settings = new PilotRouteScope(
            "Service database writers and desktop profile stores",
            "Settings, tags, annotations, smart folders, workspace, history and SQLite sidecars",
            "Canonical profile roots, metadata overrides, database identities and normalized file keys",
            "Use the owning schema and transaction journal, preserve the newest committed state",
            "Finish commits and checkpoint writers, close databases and verify each profile owner exited");
        add(Ordinary, Inspect, settings, "get_db_setting", "get_db_settings", "load_smart_folders", "get_all_tags",
            "get_label_page", "get_file_annotations", "get_tags_for_path", "get_all_file_tags", "get_files_with_tag");
        add(Ordinary, Write, settings, "update_db_settings", "set_db_setting", "save_smart_folder",
            "delete_smart_folder", "create_tag", "update_tag", "delete_tag", "set_tags_for_path",
            "set_tags_for_paths", "apply_label_changes", "set_file_annotations");
        // Even a get can populate the persistent fact cache in session/fact_jobs.rs.
        add(Ordinary, Write, settings, "get_entry_facts", "put_entry_facts");
        add(NonRpc, Write, settings, "desktop:autosave", "desktop:settings-import", "desktop:catalog", "background:cache");

        var media = new PilotRouteScope(
            "Service media client and lazily started image and video helpers",
            "Preview sources, thumbnails, decoder handles and caches",
            "Source identity, alternate names and archive materializations",
            "Discard stale cache entries and reopen validated inputs",
            "Drain readers and prove media and video process exit and released handles");
        add(Ordinary, Inspect, media, "get_media_status", "read_file_preview", "generate_thumbnail",
            "generate_thumbnails", "render_image_preview", "get_image_metadata");
        add(NonRpc, Launch, media, "media:decoder", "media:video");

        var shell = new PilotRouteScope(
            "Desktop, service, shell and external programs that may outlive the host job",
            "Window activation, selected paths, workflow outputs and potentially unrestricted external effects",
            "Shell objects, shortcuts, elevated tools, external programs and temporary materializations",
            "Reconcile effects with the actual writer, never replay opaque launches automatically",
            "Stop triggers and prove each external writer settled and exited, otherwise defer");
        add(Ordinary, Session, shell, "select_directory", "show_main_window");
        add(Ordinary, Launch, shell, "open_file", "open_file_with", "reveal_in_folder", "open_external_url",
            "open_terminal", "open_powershell_admin");
        add(NonRpc, Launch, shell, "workflow:run-program", "shell:external-tool", "desktop:activation");
        add(NonRpc, Write, shell, "workflow:run", "workflow:watch", "workflow:schedule", "shell:drop");
    }

    private static void RegisterMaintenance(Register add)
    {
        var maintenance = new PilotRouteScope(
            "Launcher, supervisor, update worker and registered installer, each with a separate lifetime",
            "Selected generation, owned staging, installer registration, update assets and cleanup roots",
            "Canonical install ID, profile registrations, package scope and component inventory",
            "Retain predecessor and newest compatible state, defer ambiguous selection or rollback",
            "Durable launch fence, verified participants and exits, compatible inventory and recovery evidence");
        add(Ordinary, Inspect, maintenance, "check_for_update");
        add(Ordinary, Launch, maintenance, "install_checked_update");
        add(NonRpc, Launch, maintenance, "installer:setup", "installer:uninstall", "pilot:trial");
        add(NonRpc, Write, maintenance, "updater:stage", "updater:cleanup", "installer:repair",
            "installer:rollback", "pilot:inventory-stage", "pilot:selection");
    }
}
