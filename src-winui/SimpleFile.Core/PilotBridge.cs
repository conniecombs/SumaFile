using System.Security.Cryptography;
using System.Text.Json;

namespace SimpleFile.Core;

// The fixture models the six setup DWORDs. No registry or shell APIs are used.
internal sealed record PilotSetupChoices(int PluginSevenZip, int PluginRemote, int PluginGit,
    int PluginTextInspector, int PluginFileMix, int PluginIntelligentAutoTagger)
{
    internal int[] Flags() => [PluginSevenZip, PluginRemote, PluginGit, PluginTextInspector,
        PluginFileMix, PluginIntelligentAutoTagger];
}

internal sealed record PilotLegacyRegistration(string InstallLocation, string DisplayVersion, string DisplayIcon,
    string UninstallString, string? MsiInstallDir, PilotSetupChoices Choices, bool HasUserPluginData = false);

internal sealed record PilotShortcut(string Application, string Command, string Install);
internal sealed record PilotManagedRegistration(PilotLegacyRegistration Original,
    PilotShortcut DesktopShortcut, PilotShortcut StartMenuShortcut);

// Bind the legacy tree, registration, setup executable, supervisor and managed
// destination together. Only a disposable test signer can prepare this handoff.
internal sealed class PilotBridge : IDisposable
{
    internal const string Executable = "SumaFile.PilotBridge.exe";
    internal const string Registration = "legacy-registration.json";
    internal const string Request = "bridge-request.json";
    private readonly Stack<IDisposable> _pins = [];
    private readonly Dictionary<string, string[]> _directories = new(StringComparer.Ordinal);
    internal byte[] Statement { get; }
    internal PilotManagedRegistration Projection { get; }

    internal static string LegacyRoot(string install)
    {
        var parent = Directory.GetParent(install);
        if (parent?.Parent is null || parent.Parent.FullName != Path.TrimEndingDirectorySeparator(Path.GetTempPath()) ||
            !parent.Name.StartsWith("sf-managed-", StringComparison.Ordinal) || parent.Name.Length == "sf-managed-".Length ||
            Path.Combine(parent.FullName, "pilot-install") != install)
            throw Invalid();
        return Path.Combine(parent.FullName, "Custom SumaFile");
    }

    internal static IEnumerable<string> Files(PilotLegacyRegistration registration)
    {
        yield return "SumaFile.exe";
        yield return "simplefile-service.exe";
        yield return "uninstall.exe";
        yield return "plugins/bundled.json";
        yield return "plugins/.sumafile-setup/bundled.json";
        // The fixture can cover a known user package and its external state.
        // Unknown files still block migration. No plugin code is loaded.
        if (registration.HasUserPluginData)
        {
            yield return "plugins/user.fixture/plugin.json";
            yield return "plugins-data/user.fixture/notes.txt";
            yield return "plugin-approvals.json";
            yield return "plugins.log";
        }
        string[] plugins = ["sevenzip", "remote", "git", "textinspector", "filemix", "intelligentautotagger"];
        var flags = registration.Choices.Flags();
        for (var i = 0; i < plugins.Length; i++)
        {
            if (flags[i] is not (0 or 1)) throw Invalid();
            if (flags[i] == 1)
                yield return (i < 3 ? "plugins/" : "plugins/.sumafile-setup/") +
                    "com.sumafile." + plugins[i] + "/plugin.json";
        }
    }

    internal PilotBridge(PilotGeneration build, string install, string target)
    {
        var legacy = LegacyRoot(install);
        var parent = Path.GetDirectoryName(legacy)!;
        var identity = PilotInventory.InstallIdentity(install);
        try
        {
            PinDirectory(parent);
            PinDirectory(legacy);
            var revision = FileRevision.Read(legacy).Split('.');
            if (revision.Length != 6) throw Invalid();
            var registry = PinFile(Path.Combine(parent, Registration), 8192);
            var source = JsonSerializer.Deserialize<PilotLegacyRegistration>(registry, PilotInstallation.Strict);
            if (source is null || source.InstallLocation != legacy || source.MsiInstallDir is not null ||
                source.DisplayVersion is not ("0.8.0" or "0.8.5") ||
                source.DisplayIcon != Path.Combine(legacy, "SumaFile.exe") ||
                source.UninstallString != "\"" + Path.Combine(legacy, "uninstall.exe") + "\"")
                throw Invalid();

            var shortcut = Shortcut(build, install);
            Projection = new(source, shortcut, shortcut);
            var setup = PinFile(Path.Combine(build.Root, Executable), 16 << 20, exclusive: false);
            var entries = new List<PilotInventoryEntry>();
            Visit(legacy, "", Files(source).ToArray(), entries);
            Revalidate();
            Statement = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Scope = "sumafile/test-nsis/v1", Install = identity, Target = target,
                Runtime = build.Digest, Setup = Hash(setup), Folder = revision[0] + "." + revision[1],
                Projection, Files = entries,
            }, PilotInstallation.Strict);
        }
        catch { Dispose(); throw; }
    }

    // Only constant, reviewed paths are ever opened. Even a valid signature
    // cannot opt an unknown plugin, foreign file or nested junction into scope.
    private void Visit(string path, string prefix, string[] expected, List<PilotInventoryEntry> entries)
    {
        var groups = expected.GroupBy(s => s.Split('/')[0], StringComparer.Ordinal).OrderBy(g => g.Key,
            StringComparer.Ordinal).ToArray();
        _directories.Add(path, groups.Select(g => g.Key).ToArray());
        CheckNames(path, _directories[path]);
        foreach (var group in groups)
        {
            var child = Path.Combine(path, group.Key);
            if (group.First() == group.Key)
            {
                var file = PinFile(child, 64 << 20);
                entries.Add(new("legacy", prefix + group.Key, file.Length, Hash(file)));
            }
            else
            {
                PinDirectory(child);
                Visit(child, prefix + group.Key + "/", group.Select(s => s[(group.Key.Length + 1)..]).ToArray(), entries);
            }
        }
    }

    private void PinDirectory(string path) =>
        _pins.Push(FileRevision.HoldFolder(path, FileRevision.Read(path)) ?? throw Invalid());

    private FileStream PinFile(string path, long max, bool exclusive = true)
    {
        var file = exclusive ? FileRevision.OpenExclusivePilotFile(path) : FileRevision.OpenOrdinaryFile(path);
        _pins.Push(file);
        if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle) || file.Length <= 0 || file.Length > max)
            throw Invalid();
        return file;
    }

    private static string Hash(FileStream file) => Convert.ToHexStringLower(SHA256.HashData(file));

    internal static PilotShortcut Shortcut(PilotGeneration build, string install) =>
        new(Path.Combine(build.Root, PilotGeneration.Launcher), "--resolve-bridge", install);

    // The invoking client verifies the detached fixture signature before it
    // runs NSIS. Keep the file pinned until the setup process has exited.
    internal static FileStream PinAdapter(PilotGeneration build, byte[] signature, byte[] publisher)
    {
        var file = FileRevision.OpenOrdinaryFile(Path.Combine(build.Root, Executable));
        try
        {
            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(publisher, out var read);
            if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle) || file.Length is <= 0 or > 16777216 ||
                read != publisher.Length || signature.Length != 64 ||
                !verifier.VerifyData(file, signature, HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) throw Invalid();
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    private static void CheckNames(string path, string[] expected)
    {
        if (!Directory.EnumerateFileSystemEntries(path).Take(expected.Length + 1)
            .Select(Path.GetFileName).Order(StringComparer.Ordinal).SequenceEqual(expected, StringComparer.Ordinal))
            throw Invalid();
    }

    internal void Revalidate()
    {
        foreach (var (path, names) in _directories) CheckNames(path, names);
    }

    internal static PilotBridge? Verify(PilotGeneration build, string install, PilotConsent consent, byte[] key)
    {
        if (consent.BridgeSignature is not { } signature) return null;
        if (signature.Length != 128 || !signature.All(char.IsAsciiHexDigit)) throw Invalid();
        var bridge = new PilotBridge(build, install, consent.Target);
        try
        {
            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(key, out var read);
            if (read != key.Length || !verifier.VerifyData(bridge.Statement, Convert.FromHexString(signature),
                HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) throw Invalid();
            return bridge;
        }
        catch { bridge.Dispose(); throw; }
    }

    public void Dispose()
    {
        while (_pins.TryPop(out var handle)) handle.Dispose();
    }

    private static InvalidDataException Invalid() => new("Legacy installation ownership could not be established.");
}

internal static partial class FileRevision
{
    internal static FileStream OpenExclusivePilotFile(string path) => OpenOrdinaryFile(path, FileShare.None);
}
