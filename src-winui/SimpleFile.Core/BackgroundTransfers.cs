namespace SimpleFile.Core;

// A dedicated owner binding distinguishes the product queue from a service
// fixture or an ordinary window's legacy queue. No user-supplied queue path
// is accepted on a supervisor command line.
internal static class BackgroundTransfers
{
    internal const string Workspace = "background-v1";
    internal const string Supervisor = "SumaFile.Supervisor.exe";
    internal static string Profile => Path.Combine(SumaFilePaths.DataDirectory, Workspace, "profile");
    internal static string Install => Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    // Packaging reads the same list from source. Never take generation
    // membership from a replaceable file beside the installed executable.
    internal static IReadOnlyList<string> RuntimeFiles { get; } = ReadRuntimeFiles();

    private static IReadOnlyList<string> ReadRuntimeFiles()
    {
        using var input = typeof(BackgroundTransfers).Assembly
            .GetManifestResourceStream("SimpleFile.Core.BackgroundRuntime.files")
            ?? throw new InvalidDataException("Missing transfer runtime inventory.");
        using var reader = new StreamReader(input);
        var files = new List<string>();
        while (reader.ReadLine() is { } name) files.Add(name);
        return files.AsReadOnly();
    }

    internal static bool IsWorkspace(string root) =>
        Path.GetFileName(root).Equals(Workspace, StringComparison.OrdinalIgnoreCase);

    internal static bool IsProfile(string profile) =>
        Path.GetDirectoryName(profile) is { } root && IsWorkspace(root) && Path.GetFileName(profile) == "profile";

    internal static string Marker(string profile) => $"{Workspace}:{PilotEndpoint.Identity(profile)}";

    internal static void RequireProfile(string profile)
    {
        if (!string.Equals(profile, Profile, StringComparison.Ordinal))
            throw new InvalidDataException("The selected queue does not belong to this application profile.");
        using var owner = LocalCopyPilot.OpenSharedProfile(profile);
    }

    internal static string OpenOrCreate()
    {
        var data = Path.TrimEndingDirectorySeparator(SumaFilePaths.DataDirectory);
        RequireVolume(data);
        Directory.CreateDirectory(data);
        SyncPaths.VerifyRoot(data);
        using var pin = FileRevision.HoldCopyFolder(data);
        using var setup = FileRevision.AcquirePilotTransitionLock(data, "background-initialize.lock");
        var root = Path.Combine(data, Workspace);
        if (LocalCopyScope.Vacant(root))
        {
            // Publish the complete directory in one rename. A crash before
            // this rename can leave only an unused, never-admitted profile.
            var staged = Path.Combine(data, $".background-{Guid.NewGuid():N}");
            var profile = Directory.CreateDirectory(Path.Combine(staged, "profile")).FullName;
            LocalCopyPilot.CreateInitialProfile(profile, Marker(profile));
            Directory.Move(staged, root);
        }
        // Never rebuild a missing index or overwrite a damaged binding.
        RequireProfile(Profile);
        return Profile;
    }

    internal static void RequireVolume(string path, bool selectedData = false)
    {
        if (!DrivePath(path)) throw new InvalidDataException("Choose a local drive.");
        var drive = new DriveInfo(path[..3]);
        var kind = drive.DriveType;
        if ((kind != DriveType.Fixed && !(selectedData && kind == DriveType.Removable)) || drive.DriveFormat != "NTFS")
            throw new InvalidDataException(selectedData ? "Choose a local NTFS drive." :
                "The background queue must be on a fixed NTFS drive.");
    }

    internal static void RequireSeparateFolders(string input, string output)
    {
        if (input.Equals(output, StringComparison.OrdinalIgnoreCase) ||
            input.StartsWith(output + "\\", StringComparison.OrdinalIgnoreCase) ||
            output.StartsWith(input + "\\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose separate folders. Neither can contain the other.");
    }

    private static bool DrivePath(string path) =>
        path.Length > 3 && char.IsAsciiLetterUpper(path[0]) && path[1] == ':' && path[2] == '\\';

    // Purely lexical, also used when inspecting a ticket on a disconnected
    // volume. The live scope pins every folder and checks its resolved name.
    internal static void CheckPath(string workspace, string path, bool folder = false)
    {
        static bool Within(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
        static bool Overlaps(string path, string root) => Within(path, root) || Within(root, path);
        if (!DrivePath(path) || path.Contains('/') || Path.GetDirectoryName(workspace) is not { } state ||
            Overlaps(path, state) || Overlaps(path, Install))
            throw new InvalidDataException("Choose an ordinary local path outside SumaFile's files and settings.");
        var parts = path[3..].Split('\\');
        if (parts.Length < (folder ? 1 : 2) || parts.Length > (folder ? 32 : 33) ||
            parts.Any(part => !LocalCopyScope.ValidPart(part) || LocalCopyScope.IsPrivateFile(part)))
            throw new InvalidDataException("Unsupported transfer name or folder depth.");
    }

    internal static void CheckPair(string workspace, string source, string destination, bool alternate = false,
        bool directory = false)
    {
        CheckPath(workspace, source);
        CheckPath(workspace, destination);
        if (directory)
        {
            CheckPath(workspace, source, folder: true);
            CheckPath(workspace, destination, folder: true);
        }
        var original = Path.GetFileName(source);
        var target = Path.GetFileName(destination);
        if (source.Equals(destination, StringComparison.OrdinalIgnoreCase) ||
            (alternate ? original.Equals(target, StringComparison.OrdinalIgnoreCase) : original != target))
            throw new InvalidDataException("Choose distinct source and destination entries with the reviewed names.");
    }
}
