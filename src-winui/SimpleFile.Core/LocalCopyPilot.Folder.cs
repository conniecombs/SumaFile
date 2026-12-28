using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal static partial class LocalCopyPilot
{
    // Directory creation accepts no children and never authorizes file Undo.
    internal static Guid ReserveFolder(string profile, string source, string destination, string sourceRevision)
    {
        RequireProfile(profile);
        using var registration = PilotInstallation.Enter(profile, minimum: PilotSelection.FolderCreation);
        RequireFolderPair(profile, source, destination);
        using var held = LocalCopyScope.Hold(profile, Path.GetDirectoryName(source)!, Path.GetDirectoryName(destination)!);
        using var selected = FileRevision.HoldCopyFolder(source, exactLeaf: true);
        if (!FolderRevision(sourceRevision) || sourceRevision != FileRevision.Read(source) || !LocalCopyScope.Vacant(destination))
            throw new IOException("The selected folder changed or the destination is occupied.");
        var parents = TransferParents.Read(source, destination);
        parents.RequireFolderDrives(source, destination);
        if (parents.CrossVolume && (!BackgroundTransfers.IsProfile(profile) ||
            !CrossFolderParents(parents.Source, parents.Destination, sourceRevision)))
            throw new InvalidDataException("Creating a folder across volumes requires a background workspace and two verified parents.");
        var kind = parents.CrossVolume ? ActionKind.CrossFolder : ActionKind.CreateFolder;
        return WriteTicket(profile, source, destination, shared: true, nested: true, skip: null,
            action: new(sourceRevision, kind, parents), reviewed: null);
    }

    internal static async Task<LocalCopyReceipt> SubmitFolderAsync(NamedPipeJsonClient client, string profile,
        Guid id, string epoch, CancellationToken ct = default)
    {
        var proposal = ReadIntent(profile, id, ct);
        if (!proposal.Folder || proposal.Revision is null)
            throw new InvalidDataException("Expected a folder creation ticket.");
        using var registration = PilotInstallation.Enter(profile, minimum: PilotSelection.FolderCreation);
        using var owner = OpenSharedProfile(profile);
        var receipt = await client.SubmitLocalFolderAsync(epoch, id.ToString("N"), proposal.Source, proposal.Destination,
            proposal.Revision, ct).ConfigureAwait(false);
        return await ProjectAndAcknowledgeAsync(client, profile, id, receipt, ct).ConfigureAwait(false);
    }

    internal static void RequireFolderPair(string profile, string source, string destination)
    {
        var workspace = Path.GetDirectoryName(profile)!;
        if (BackgroundTransfers.IsWorkspace(workspace))
        {
            BackgroundTransfers.CheckPair(workspace, source, destination, directory: true);
            return;
        }
        static bool Valid(string root, string path) =>
            path != root && LocalCopyScope.IsFolder(root, path) &&
            !path[(root.Length + 1)..].Split('\\').Any(LocalCopyScope.IsPrivateFile);
        if (!Valid(Path.Combine(workspace, "input"), source) || !Valid(Path.Combine(workspace, "output"), destination)
            || source.TrimEnd() != source || Path.GetFileName(source) != Path.GetFileName(destination))
            throw new InvalidDataException("Choose matching folders within the input and output trees.");
    }

    private static bool FolderRevision(string revision, bool parent = false)
    {
        var fields = revision.Split('.');
        return fields.Length == (parent ? 4 : 6) && fields[1] != "0" && fields[2] == "0" && fields[3] != "0" &&
            (parent || fields[5] != "0") && fields.Index().All(field => field.Item.Length > 0 &&
                field.Item.Length <= (field.Index == 1 ? 32 : 16) &&
                (field.Item == "0" || field.Item[0] != '0') && field.Item.All(char.IsAsciiHexDigitLower));
    }

    internal static bool FolderPublication(string source, string? created)
    {
        if (created is null || !FolderRevision(source) || !FolderRevision(created)) return false;
        var input = source.Split('.');
        var output = created.Split('.');
        return input[0] == output[0] && input[1] != output[1];
    }

    private static bool CrossFolderParents(string from, string to, string source) =>
        FolderRevision(from, parent: true) && FolderRevision(to, parent: true) &&
        from.Split('.')[0] == source.Split('.')[0] && to.Split('.')[0] != source.Split('.')[0];

    private static bool CrossFolderPublication(string source, string? created) =>
        created is not null && FolderRevision(source) && FolderRevision(created) &&
        source.Split('.')[0] != created.Split('.')[0];

    // A file index alone is not unique across volumes. Bind the created
    // object to the intended output volume and exclude the parent itself.
    internal static bool MatchesFolderReceipt(Intent proposal, string? created)
    {
        if (proposal.Revision is not { } source) return false;
        if (proposal.Layout == 11) return FolderPublication(source, created);
        if (proposal.Layout != 12 || proposal.SourceParent is not { } from || proposal.DestinationParent is not { } to ||
            !CrossFolderParents(from, to, source) || !CrossFolderPublication(source, created)) return false;
        var parent = to.Split('.');
        var output = created!.Split('.');
        return parent[0] == output[0] && parent[1] != output[1];
    }
}
