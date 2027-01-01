using System.Security.Cryptography;
using System.Text.Json;

namespace SimpleFile.Core;

// Only the NSIS rehearsal consumes this statement. It covers the complete
// extracted package, before applying the five original setup choices.
internal sealed record PilotLegacyFile(string Path, long Bytes, string Sha256);
internal sealed record PilotLegacyInventory(string Scope, string Version, string SetupSha256, PilotLegacyFile[] Files)
{
    internal const string Domain = "sumafile/test-nsis-files/v1";
    internal const string Name = "legacy-inventory.json";
    internal const int MaxBytes = 512 * 1024;

    internal static PilotLegacyInventory Verify(FileStream file, PilotLegacyRegistration source, byte[] publisher)
    {
        if (file.Length is <= 0 or > MaxBytes || source.InventorySignature is not { Length: 128 } signature ||
            !signature.All(char.IsAsciiHexDigit)) throw Invalid();
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(publisher, out var read);
        var bytes = new byte[(int)file.Length];
        file.Position = 0;
        file.ReadExactly(bytes);
        if (read != publisher.Length || !verifier.VerifyData(bytes, Convert.FromHexString(signature),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) throw Invalid();
        return Parse(bytes, source.DisplayVersion);
    }

    internal static PilotLegacyInventory Parse(byte[] bytes, string version)
    {
        if (bytes.Length is 0 or > MaxBytes) throw Invalid();
        var inventory = JsonSerializer.Deserialize<PilotLegacyInventory>(bytes, PilotInstallation.Strict);
        if (inventory is not { Scope: Domain, Files.Length: > 0 and <= 2048 } ||
            inventory.Version != version || version is not ("0.8.0" or "0.8.2" or "0.8.5") ||
            !Digest(inventory.SetupSha256)) throw Invalid();

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? prior = null;
        long total = 0;
        foreach (var file in inventory.Files)
        {
            if (file is not { Path.Length: > 0 and <= 240, Bytes: > 0 and <= PilotInventory.MaxFile } ||
                !Digest(file.Sha256) || (total += file.Bytes) > 512L << 20 ||
                string.CompareOrdinal(prior, file.Path) >= 0 || !names.Add(file.Path)) throw Invalid();
            prior = file.Path;
            var parts = file.Path.Split('/');
            if (parts.Length > 8 || parts.Any(part => !SyncPaths.ValidPart(part) ||
                !part.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))) throw Invalid();
            for (var i = 1; i < parts.Length; i++)
            {
                var path = string.Join('/', parts, 0, i);
                if (!directories.TryAdd(path, path) && directories[path] != path) throw Invalid();
            }
            if (parts[0].Equals("plugins", StringComparison.OrdinalIgnoreCase))
            {
                if (file.Path is not ("plugins/bundled.json" or "plugins/.sumafile-setup/bundled.json") &&
                    PluginRoot(file.Path) is null) throw Invalid();
            }
            else if (parts[0].ToLowerInvariant() is "plugins-data" or "plugins.log" or "plugin-approvals.json")
                throw Invalid();
        }
        if (names.Overlaps(directories.Keys)) throw Invalid();
        var exact = inventory.Files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
        string[] required = ["SumaFile.exe", "SumaFile.dll", "SimpleFile.Core.dll", "SimpleFile.Ipc.dll",
            "simplefile-service.exe", "uninstall.exe", "plugins/bundled.json", "plugins/.sumafile-setup/bundled.json"];
        if (!required.All(exact.Contains) || !PilotSetupChoices.Roots.All(root => exact.Contains(root + "plugin.json")))
            throw Invalid();
        return inventory;
    }

    internal IEnumerable<PilotLegacyFile> Select(PilotSetupChoices choices)
    {
        var selected = choices.SelectedRoots();
        return Files.Where(file => PluginRoot(file.Path) is not { } root || selected.Contains(root));
    }

    private static string? PluginRoot(string path) =>
        PilotSetupChoices.Roots.FirstOrDefault(root => path.StartsWith(root, StringComparison.Ordinal));

    private static bool Digest(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    private static InvalidDataException Invalid() => new("Invalid signed legacy installer inventory.");
}
