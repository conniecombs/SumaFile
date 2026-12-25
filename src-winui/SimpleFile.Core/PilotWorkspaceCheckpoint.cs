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
        var document = new Document(1, layout.ActivePane, Capture(root, layout.Primary),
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

    private static PilotWorkspaceCheckpoint? Read(string root, string path, byte[] key, bool backup, out byte[] data)
    {
        data = [];
        try
        {
            using var file = FileRevision.OpenForViewing(path);
            if (file.Length is <= 0 or > MaxBytes) return null;
            data = new byte[(int)file.Length];
            file.ReadExactly(data);
            var json = ProtectedData.Unprotect(data, key, DataProtectionScope.CurrentUser);
            return Restore(root, JsonSerializer.Deserialize<Document>(json, Format) ?? throw Invalid(), backup);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
            or CryptographicException or JsonException) { return null; }
    }

    // Only the two fixture locations are representable. Titles, history,
    // provider data, tab labels and transient IDs never enter the document.
    private static Pane Capture(string root, WorkspacePaneLayout pane)
    {
        string Folder(string path) => path == Path.Combine(root, "input") ? "input" :
            path == Path.Combine(root, "output") ? "output" : throw Invalid();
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
        if (document.Version != 1 || document.Active is not (PaneId.Primary or PaneId.Secondary)
            || document.Active == PaneId.Secondary && document.Secondary is null
            || document.Operations is not { Length: <= MaxOperations } ids
            || ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length) throw Invalid();
        return new(new WorkspaceLayout
        {
            DualPaneEnabled = document.Secondary is not null, ActivePane = document.Active,
            Primary = Expand(document.Primary, PaneId.Primary),
            Secondary = document.Secondary is null ? new() : Expand(document.Secondary, PaneId.Secondary),
        }, ids, backup);

        WorkspacePaneLayout Expand(Pane pane, PaneId side)
        {
            if (pane?.Tabs is not { Length: > 0 and <= MaxTabs } tabs
                || (uint)pane.Active >= tabs.Length || pane.View != UiSettings.NormalizeDefaultView(pane.View))
                throw Invalid();
            var result = new WorkspacePaneLayout { View = pane.View };
            foreach (var tab in tabs)
            {
                if (tab?.Folder is not ("input" or "output")) throw Invalid();
                result.Tabs.Add(new WorkspaceTabLayout
                {
                    Id = $"pilot-{side}-{result.Tabs.Count}", Path = Path.Combine(root, tab.Folder), Pinned = tab.Pinned,
                });
            }
            result.Path = result.Tabs[pane.Active].Path;
            result.ActiveTabId = result.Tabs[pane.Active].Id;
            return result;
        }
    }

    private static InvalidDataException Invalid() => new("Invalid pilot workspace checkpoint.");
}
