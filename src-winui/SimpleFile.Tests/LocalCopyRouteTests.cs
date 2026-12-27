using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class LocalCopyRouteTests
{
    [Fact]
    public void ExplorerBrowserRefusesAllOrdinaryWritersExceptItsOwnEntryFactsCache()
    {
        string[] metadata = ["get_entry_facts", "put_entry_facts"];
        foreach (var route in PilotRoutes.Inventory)
        {
            if (route.Surface is PilotRouteSurface.Engine or PilotRouteSurface.NonRpc)
                Assert.False(PilotRoutes.AllowsExplorerBrowser(route.Name), route.Name);
            if (route.Surface == PilotRouteSurface.Ordinary && route.Effect is
                PilotRouteEffect.Write or PilotRouteEffect.Launch or PilotRouteEffect.Recover or PilotRouteEffect.Admission)
                Assert.Equal(metadata.Contains(route.Name), PilotRoutes.AllowsExplorerBrowser(route.Name));
        }

        foreach (var read in new[] { "ipc.handshake", "ipc.health", "ipc.shutdown", "list_directory", "transfer_drives",
            "get_entry_info", "get_db_settings", "open_listing_view", "close_listing_view", "watch_directory" })
            Assert.True(PilotRoutes.AllowsExplorerBrowser(read), read);
        foreach (var denied in new string?[] { null, "", "new_write", "LIST_DIRECTORY", "list_directory ",
            "get_home_dir", "list_drives", "generate_thumbnail", "read_file_preview", "list_archive", "search_files", "preflight_transfer",
            "cancel_operation", "pause_operation", "register_archive_engine", "check_for_update" })
            Assert.False(PilotRoutes.AllowsExplorerBrowser(denied), denied);
    }

    [Fact]
    public void EveryReviewedEntryHasAnOwnerAndAStopCondition()
    {
        Assert.Equal(112, Protocol.DomainMethodCount);
        Assert.Equal(21, Protocol.PilotDomainMethodCount);
        Assert.True(PilotRoutes.MatchesProtocol(Protocol.DomainMethods, Protocol.PilotDomainMethods));
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var route in PilotRoutes.Inventory)
        {
            Assert.True(names.Add(route.Name), route.Name);
            Assert.Same(route, PilotRoutes.Find(route.Name));
            var scope = route.Scope;
            foreach (var field in new[] { scope.Owner, scope.Claim, scope.Aliases, scope.Recovery, scope.StopEvidence })
                Assert.False(string.IsNullOrWhiteSpace(field), route.Name);
        }

        static IEnumerable<string> Names(PilotRouteSurface surface) =>
            PilotRoutes.Inventory.Where(r => r.Surface == surface).Select(r => r.Name).Order(StringComparer.Ordinal);
        Assert.Equal(Protocol.DomainMethods.Order(StringComparer.Ordinal), Names(PilotRouteSurface.Ordinary));
        Assert.Equal(Protocol.PilotDomainMethods.Order(StringComparer.Ordinal), Names(PilotRouteSurface.Engine));
        Assert.Equal(["ipc.handshake", "ipc.health", "ipc.shutdown"], Names(PilotRouteSurface.Transport));
    }

    [Fact]
    public void ANewRenamedOrReassignedMethodRequiresAnotherReview()
    {
        var ordinary = Protocol.DomainMethods;
        var engine = Protocol.PilotDomainMethods;
        Assert.False(PilotRoutes.MatchesProtocol(ordinary.Append("new_write"), engine));
        Assert.False(PilotRoutes.MatchesProtocol(ordinary.Skip(1).Append("get_unreviewed"), engine));
        Assert.False(PilotRoutes.MatchesProtocol(ordinary, engine.Skip(1).Append("submit_local_copy_v2")));
        Assert.False(PilotRoutes.MatchesProtocol(ordinary.Skip(1).Append(engine[0]), engine.Skip(1).Append(ordinary[0])));
        Assert.False(PilotRoutes.MatchesProtocol(ordinary.Skip(1).Append(ordinary[1]), engine));
    }

    [Fact]
    public void MaintenanceRequiresTheCompleteIsolatedRouteSet()
    {
        var engine = Protocol.PilotDomainMethods;
        Assert.True(PilotRoutes.CoversEngineScope(engine.Reverse()));
        Assert.False(PilotRoutes.CoversEngineScope(null));
        Assert.False(PilotRoutes.CoversEngineScope([]));
        Assert.False(PilotRoutes.CoversEngineScope(engine.Skip(1)));
        Assert.False(PilotRoutes.CoversEngineScope(engine.Append(engine[0])));
        Assert.False(PilotRoutes.CoversEngineScope(engine.Skip(1).Append(engine[1])));
        foreach (var route in PilotRoutes.Inventory.Where(r => r.Surface != PilotRouteSurface.Engine))
        {
            Assert.False(PilotRoutes.CoversEngineScope(engine.Append(route.Name)), route.Name);
            Assert.False(PilotRoutes.AllowsDuringDrain(route.Name, capturedOperation: true), route.Name);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("SUBMIT_LOCAL_COPY")]
    [InlineData("submit_local_copy ")]
    [InlineData("get_local_copy_snapshot\0")]
    [InlineData("plugin:unreviewed")]
    [InlineData("provider:unreviewed")]
    public void UnrecognizedNamesNeverInheritCapabilities(string? name)
    {
        Assert.Null(PilotRoutes.Find(name));
        Assert.False(PilotRoutes.CoversEngineScope(Protocol.PilotDomainMethods.Skip(1).Append(name!)));
        Assert.False(PilotRoutes.AllowsDuringDrain(name, capturedOperation: true));
    }

    [Fact]
    public void DrainAllowsObservationAndOnlyCapturedSettlement()
    {
        string[] observation =
        [
            "get_local_copy_admission", "get_local_copy_snapshot", "get_local_copy_page",
            "wait_local_copy_change", "get_local_copy_progress", "get_local_copy_pause", "get_local_copy_history",
            "get_local_copy_reviews",
        ];
        string[] settlement =
        [
            "get_local_copy_receipt", "cancel_local_copy", "set_local_copy_pause", "acknowledge_local_copy",
        ];
        foreach (var method in Protocol.PilotDomainMethods)
        {
            var status = observation.Contains(method);
            Assert.Equal(status, PilotRoutes.AllowsDuringDrain(method, capturedOperation: false));
            Assert.Equal(status || settlement.Contains(method), PilotRoutes.AllowsDuringDrain(method, capturedOperation: true));
        }
        // Skip applies to a proposal and creates an acceptance. A receipt lookup can settle an abandoned job.
        Assert.Equal(PilotRouteEffect.Write, PilotRoutes.Find("resolve_local_copy_conflict")!.Effect);
        Assert.Equal(PilotRouteEffect.Write, PilotRoutes.Find("submit_local_move")!.Effect);
        Assert.False(PilotRoutes.AllowsDuringDrain("submit_local_move", true));
        Assert.Equal(PilotRouteEffect.Write, PilotRoutes.Find("submit_local_folder")!.Effect);
        Assert.False(PilotRoutes.AllowsDuringDrain("submit_local_folder", true));
        Assert.Equal(PilotRouteEffect.Write, PilotRoutes.Find("submit_local_replace")!.Effect);
        Assert.False(PilotRoutes.AllowsDuringDrain("submit_local_replace", true));
        Assert.Equal(PilotRouteEffect.Observe, PilotRoutes.Find("get_local_copy_history")!.Effect);
        Assert.Equal(PilotRouteEffect.Write, PilotRoutes.Find("apply_local_copy_history")!.Effect);
        Assert.Equal(PilotRouteEffect.Recover, PilotRoutes.Find("get_local_copy_receipt")!.Effect);
    }

    [Theory]
    [InlineData("get_entry_facts", "put_entry_facts")]
    [InlineData("copy_with_progress", "frame:SFT1.copy")]
    [InlineData("move_with_progress", "frame:SFT1.move")]
    [InlineData("sync:apply", "sync:delete")]
    [InlineData("history:undo", "history:repeat")]
    [InlineData("create_archive", "archive:backend-write")]
    [InlineData("provider:upload", "provider:retry")]
    [InlineData("plugin:host-callback", "plugin:helper")]
    [InlineData("pilot:proposal", "pilot:history-projection")]
    [InlineData("updater:stage", "pilot:selection")]
    public void BypassAndBackgroundWritesRemainOutsideTheEngine(string entry, string alternate)
    {
        foreach (var name in new[] { entry, alternate })
        {
            var route = Assert.IsType<PilotRoute>(PilotRoutes.Find(name));
            Assert.Equal(PilotRouteEffect.Write, route.Effect);
            Assert.NotEqual(PilotRouteSurface.Engine, route.Surface);
        }
    }
}
