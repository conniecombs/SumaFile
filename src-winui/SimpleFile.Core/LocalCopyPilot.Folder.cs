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
        return WriteTicket(profile, source, destination, shared: true, nested: true, skip: null,
            action: new(sourceRevision, ActionKind.CreateFolder), reviewed: null);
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

    private static bool FolderRevision(string revision)
    {
        var fields = revision.Split('.');
        return fields.Length == 6 && fields[1] != "0" && fields[2] == "0" && fields[3] != "0" &&
            fields[5] != "0" && fields.Index().All(field => field.Item.Length > 0 &&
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
}
