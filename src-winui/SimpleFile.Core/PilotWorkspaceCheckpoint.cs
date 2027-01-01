using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFile.Core;

// A passive shell snapshot. The only durable transfer references are IDs to
// look up in the engine. A checkpoint cannot authorize a submit or an Undo.
internal sealed record PilotWorkspaceCheckpoint(WorkspaceLayout? Layout, Guid[] OperationIds, bool FromBackup)
{
    internal const string FileName = "pilot-workspace.bin";
    internal const string BackupFileName = FileName + ".bak";
    internal const int PilotVersion = 1;
    private const int BackgroundVersion = 2;
    private const int MaxBytes = 32 * 1024;
    private const int MaxTabs = 32;
    private const int MaxOperations = 64;
    private sealed record Document(int Version, PaneId Active, Pane Primary, Pane? Secondary, Guid[] Operations);
    private sealed record Pane(int Active, string View, Tab[] Tabs);
    private sealed record Tab(string Folder, bool Pinned);
    private static readonly JsonSerializerOptions Format = new()
    {
        MaxDepth = 8, RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    internal static void Save(string profile, WorkspaceLayout layout, IReadOnlyList<Guid> operationIds)
    {
        LocalCopyPilot.RequireProfile(profile);
        using var pin = FileRevision.HoldFolder(profile, FileRevision.Read(profile));
        if (layout.Version != 2 || operationIds.Count > MaxOperations) throw Invalid();
        var root = Path.GetDirectoryName(profile)!;
        var document = new Document(VersionFor(root), layout.ActivePane, Capture(root, layout.Primary),
            layout.DualPaneEnabled ? Capture(root, layout.Secondary) : null, [.. operationIds]);
        _ = Restore(root, document, false);
        var identity = PilotEndpoint.Identity(profile);
        var key = Entropy(identity);
        var data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(document, Format), key,
            DataProtectionScope.CurrentUser);
        if (data.Length > MaxBytes) throw Invalid();

        // Serialize writers across shell processes. An interrupted writer can
        // leave either published file in place, so validate it before rotation.
        using var writer = new Mutex(false, @"Local\SumaFile.PilotWorkspace." + identity);
        try
        {
            if (!writer.WaitOne(TimeSpan.FromSeconds(2))) throw new IOException("Workspace checkpoint is busy.");
        }
        catch (AbandonedMutexException) { }
        try
        {
            var current = Path.Combine(profile, FileName);
            if (Read(root, current, key, false, out var previous) is not null)
                FileRevision.PublishPilotRecord(current + ".bak", previous);
            FileRevision.PublishPilotRecord(current, data);
        }
        finally { writer.ReleaseMutex(); }
    }

    internal static PilotWorkspaceCheckpoint Load(string profile)
    {
        LocalCopyPilot.RequireProfile(profile);
        using var pin = FileRevision.HoldFolder(profile, FileRevision.Read(profile));
        var root = Path.GetDirectoryName(profile)!;
        var current = Path.Combine(profile, FileName);
        var key = Entropy(PilotEndpoint.Identity(profile));
        return Read(root, current, key, false, out _) ?? Read(root, current + ".bak", key, true, out _)
            ?? new(null, [], false);
    }

    private static byte[] Entropy(string identity) => Encoding.UTF8.GetBytes("SumaFile.workspace.v1\0" + identity);

    private static int VersionFor(string root) => BackgroundTransfers.IsWorkspace(root) ? BackgroundVersion : PilotVersion;

    private static PilotWorkspaceCheckpoint? Read(string root, string path, byte[] key, bool backup, out byte[] data)
    {
        data = [];
        try
        {
            using var file = FileRevision.OpenForViewing(path);
            return Decode(file, root, key, backup, out data);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
            or CryptographicException or JsonException) { return null; }
    }

    // Use the same handle for validation and the maintenance digest. A torn
    // record can fall back to the other copy. An authenticated but unsupported
    // document must block the trial even when an older copy is readable.
    internal static bool CanReadForTrial(string profile, FileStream file, bool backup)
    {
        var root = Path.GetDirectoryName(profile)!;
        if (VersionFor(root) != PilotVersion) throw Invalid();
        try
        {
            return Decode(file, root, Entropy(PilotEndpoint.Identity(profile)), backup, out _) is not null;
        }
        catch (CryptographicException) { return false; }
        catch (JsonException) { throw Invalid(); }
        finally { file.Position = 0; }
    }

    private static PilotWorkspaceCheckpoint? Decode(FileStream file, string root, byte[] key, bool backup, out byte[] data)
    {
        if (file.Length > MaxBytes) throw Invalid();
        data = new byte[(int)file.Length];
        if (data.Length == 0) return null;
        file.ReadExactly(data);
        var json = ProtectedData.Unprotect(data, key, DataProtectionScope.CurrentUser);
        return Restore(root, JsonSerializer.Deserialize<Document>(json, Format) ?? throw Invalid(), backup);
    }

    // The fixture stores only symbolic locations. The background Explorer
    // stores two lexical folder names in a different version of the protected
    // record. Neither format persists a submission or an external action.
    private static string Location(string root, string path, bool reading)
    {
        if (string.IsNullOrEmpty(path)) throw Invalid();
        if (BackgroundTransfers.IsWorkspace(root))
        {
            BackgroundTransfers.CheckPath(root, path, folder: true);
            return path;
        }
        foreach (var slot in new[] { "input", "output" })
        {
            var full = Path.Combine(root, slot);
            if (path == (reading ? slot : full)) return reading ? full : slot;
        }
        throw Invalid();
    }

    private static Pane Capture(string root, WorkspacePaneLayout pane)
    {
        string Folder(string path) => Location(root, path, reading: false);
        if (pane?.Tabs is not { Count: <= MaxTabs }) throw Invalid();
        var view = UiSettings.NormalizeDefaultView(pane.View);
        if (pane.Tabs.Count == 0 && pane.ActiveTabId is null)
            return new(0, view, [new(Folder(pane.Path), false)]);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var tabs = new Tab[pane.Tabs.Count];
        var active = -1;
        for (var i = 0; i < tabs.Length; i++)
        {
            var tab = pane.Tabs[i];
            if (tab?.Id is not { Length: > 0 and <= 128 } || !ids.Add(tab.Id)) throw Invalid();
            if (tab.Id == pane.ActiveTabId && tab.Path == pane.Path) active = i;
            tabs[i] = new(Folder(tab.Path), tab.Pinned);
        }
        return new(active, view, tabs);
    }

    private static PilotWorkspaceCheckpoint Restore(string root, Document document, bool backup)
    {
        var background = BackgroundTransfers.IsWorkspace(root);
        if (document.Version != VersionFor(root) || document.Active is not (PaneId.Primary or PaneId.Secondary)
            || document.Active == PaneId.Secondary && document.Secondary is null
            || document.Operations is not { Length: <= MaxOperations } ids
            || ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length) throw Invalid();
        var layout = new WorkspaceLayout
        {
            DualPaneEnabled = document.Secondary is not null, ActivePane = document.Active,
            Primary = Expand(document.Primary, PaneId.Primary),
            Secondary = document.Secondary is null ? new() : Expand(document.Secondary, PaneId.Secondary),
        };
        if (background)
        {
            if (!layout.DualPaneEnabled || ids.Length != 0 || layout.Primary.Tabs.Count != 1
                || layout.Secondary.Tabs.Count != 1) throw Invalid();
            BackgroundTransfers.RequireSeparateFolders(layout.Primary.Path, layout.Secondary.Path);
        }
        return new(layout, ids, backup);

        WorkspacePaneLayout Expand(Pane pane, PaneId side)
        {
            if (pane?.Tabs is not { Length: > 0 and <= MaxTabs } tabs
                || (uint)pane.Active >= tabs.Length || pane.View != UiSettings.NormalizeDefaultView(pane.View))
                throw Invalid();
            var result = new WorkspacePaneLayout { View = pane.View };
            foreach (var tab in tabs)
            {
                if (tab is null) throw Invalid();
                result.Tabs.Add(new WorkspaceTabLayout
                {
                    Id = $"pilot-{side}-{result.Tabs.Count}", Path = Location(root, tab.Folder, reading: true), Pinned = tab.Pinned,
                });
            }
            result.Path = result.Tabs[pane.Active].Path;
            result.ActiveTabId = result.Tabs[pane.Active].Id;
            return result;
        }
    }

    private static InvalidDataException Invalid() => new("Invalid pilot workspace checkpoint.");
}
