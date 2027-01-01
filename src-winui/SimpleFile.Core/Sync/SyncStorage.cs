namespace SimpleFile.Core;

// A mirror must never inventory another pair's database or the engine's
// retained files. Check the configured paths before creating the pair, then
// the resolved paths when a side is actually used. History can be read offline.
internal sealed class SyncStorage
{
    private const string Databases = "sync";
    private readonly string _resolvedProfile;
    internal SyncPair Pair { get; }
    internal string PairDirectory { get; }

    internal SyncStorage(SyncPair pair, string profile)
    {
        Pair = pair;
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile));
        RequireOutside(data, pair.Left);
        RequireOutside(data, pair.Right);

        Directory.CreateDirectory(data);
        _resolvedProfile = SyncPaths.VerifyRoot(data);
        var databases = Path.Combine(data, Databases);
        Directory.CreateDirectory(databases);
        SyncPaths.RequireDirectory(databases);
        PairDirectory = Path.Combine(databases, pair.Id.ToString("N"));
        Directory.CreateDirectory(PairDirectory);
        SyncPaths.RequireDirectory(PairDirectory);
    }

    private static void RequireOutside(string profile, string side)
    {
        if (SyncPaths.Under(profile, side)
            || SyncPaths.Under(side, Path.Combine(profile, Databases))
            || SyncPaths.Under(side, Path.Combine(profile, BackgroundTransfers.Workspace)))
            throw new InvalidDataException("Choose folders outside SumaFile's sync databases and background transfer workspace.");
    }

    internal string VerifyRoot(string side)
    {
        var resolved = SyncPaths.VerifyRoot(side);
        RequireOutside(_resolvedProfile, resolved);
        return resolved;
    }
}
