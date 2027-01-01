using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private sealed partial class ManagedSetup
    {
        internal string InventoryPath => Path.Combine(Path.GetDirectoryName(Legacy)!, PilotLegacyInventory.Name);

        internal PilotLegacyRegistration PrepareInventory(string version, PilotSetupChoices choices, bool extracted)
        {
            var directory = Path.Combine(Build.Root, "bridge-sources");
            var bytes = extracted ? ReadCatalog(directory, version) :
                JsonSerializer.SerializeToUtf8Bytes(SyntheticCatalog(version));
            var inventory = PilotLegacyInventory.Parse(bytes, version);
            var signature = Convert.ToHexString(_key.SignData(bytes, HashAlgorithmName.SHA256));
            var registration = new PilotLegacyRegistration(Legacy, version, Path.Combine(Legacy, "SumaFile.exe"),
                "\"" + Path.Combine(Legacy, "uninstall.exe") + "\"", null, choices, InventorySignature: signature);
            File.WriteAllBytes(InventoryPath, bytes);
            foreach (var file in inventory.Select(choices))
            {
                var target = Path.Combine(Legacy, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var output = File.Open(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                if (extracted)
                {
                    var source = Path.Combine(directory, version, file.Path);
                    SyncPaths.VerifyRoot(Path.GetDirectoryName(source)!);
                    using var input = FileRevision.OpenOrdinaryFile(source);
                    if (input.Length != file.Bytes || PilotInventory.Fingerprint(input) != file.Sha256)
                        throw new InvalidDataException("The extracted predecessor changed.");
                    input.Position = 0;
                    input.CopyTo(output);
                }
                else output.Write(SyntheticContent(file.Path));
            }
            RegisterSource(registration);
            return registration;
        }

        private static byte[] ReadCatalog(string directory, string version)
        {
            SyncPaths.VerifyRoot(directory);
            using var file = FileRevision.OpenOrdinaryFile(Path.Combine(directory, version + ".json"));
            if (file.Length is <= 0 or > PilotLegacyInventory.MaxBytes) throw new InvalidDataException();
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            return bytes;
        }
    }

    private static byte[] SyntheticContent(string name) => System.Text.Encoding.UTF8.GetBytes("inert/" + name);

    private static PilotLegacyInventory SyntheticCatalog(string version)
    {
        string[] core = ["SumaFile.exe", "SumaFile.dll", "SimpleFile.Core.dll", "SimpleFile.Ipc.dll",
            "simplefile-service.exe", "uninstall.exe", "plugins/bundled.json", "plugins/.sumafile-setup/bundled.json"];
        var names = core.Concat(PilotSetupChoices.Roots.SelectMany(root =>
            new[] { root + "plugin.json", root + "backend.dll" }));
        return new(PilotLegacyInventory.Domain, version, new string('a', 64),
            names.Order(StringComparer.Ordinal).Select(name =>
            {
                var bytes = SyntheticContent(name);
                return new PilotLegacyFile(name, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            }).ToArray());
    }

    [Theory]
    [InlineData("../outside.dll")]
    [InlineData("C:/unexpected.exe")]
    [InlineData("SumaFile.exe:payload")]
    [InlineData("aux.dll")]
    [InlineData("bin./file.dll")]
    [InlineData("SumaFile.exe/extra.dll")]
    [InlineData("sumafile.exe")]
    [InlineData("plugins/foreign/plugin.json")]
    [InlineData("plugins-data/notes.txt")]
    [InlineData("plugin-approvals.json")]
    [InlineData("plugins.log")]
    public void ManagedTransactionBridgeBlocksAmbiguousOrUnownedInventoryNames(string name)
    {
        var inventory = SyntheticCatalog("0.8.0");
        var files = inventory.Files.Append(inventory.Files[0] with { Path = name })
            .OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(inventory with { Files = files });
        Assert.Throws<InvalidDataException>(() => PilotLegacyInventory.Parse(bytes, inventory.Version));
    }

    [BridgeTheory]
    [InlineData("0.8.0", 0)]
    [InlineData("0.8.2", 7)]
    [InlineData("0.8.5", 31)]
    public async Task ManagedTransactionBridgeChecksTheCompleteSelectedInventory(string version, int bits)
    {
        using var setup = new ManagedSetup();
        var extracted = Environment.GetEnvironmentVariable("SUMAFILE_BRIDGE_PACKAGES") == "1";
        if (extracted) setup.Deadline.CancelAfter(TimeSpan.FromMinutes(3));
        await setup.StartAsync();
        var choices = Selection(bits);
        var source = setup.PrepareInventory(version, choices, extracted);
        var catalog = PilotLegacyInventory.Parse(File.ReadAllBytes(setup.InventoryPath), version);
        var all = catalog.Files;
        if (extracted) Assert.True(all.Length > 600);
        var selections = new List<object>();
        foreach (var mask in Enumerable.Range(0, 32))
        {
            var selected = catalog.Select(Selection(mask)).ToArray();
            var rows = string.Concat(selected.Select(file =>
                FormattableString.Invariant($"{file.Path}\0{file.Bytes}\0{file.Sha256}\n")));
            selections.Add(new
            {
                Mask = mask, Files = selected.Length, Bytes = selected.Sum(file => file.Bytes),
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(rows))),
            });
            Assert.Equal(all.Count(item => !item.Path.StartsWith("plugins/", StringComparison.Ordinal)) + 2,
                selected.Count(item => !item.Path.StartsWith("plugins/", StringComparison.Ordinal) ||
                    item.Path.EndsWith("/bundled.json", StringComparison.Ordinal)));
            for (var i = 0; i < 5; i++)
            {
                bool Owned(PilotLegacyFile file) => file.Path.StartsWith(PilotSetupChoices.Roots[i], StringComparison.Ordinal);
                Assert.Equal((mask & (1 << i)) == 0 ? 0 : all.Count(Owned), selected.Count(Owned));
            }
            Assert.Equal(0, Selection(mask).PluginIntelligentAutoTagger);
        }

        var approval = setup.ApproveBridge();
        Assert.Equal(0, await setup.LaunchBridgeAsync(approval));
        var state = setup.Install.Read();
        Assert.Equal(source, state.Registration!.Original);
        Assert.Equal(setup.Candidate.Digest, await setup.ResolveAsync(state.Registration.DesktopShortcut));
        Assert.Equal(0, await setup.LaunchBridgeAsync(approval));
        Assert.Equal(state.Revision, setup.Install.Read().Revision);
        var expected = catalog.Select(choices).ToArray();
        Assert.Equal(expected.Length, Directory.EnumerateFiles(setup.Legacy, "*", SearchOption.AllDirectories).Count());
        foreach (var file in expected)
        {
            using var preserved = FileRevision.OpenOrdinaryFile(Path.Combine(setup.Legacy, file.Path));
            Assert.Equal(file.Bytes, preserved.Length);
            Assert.Equal(file.Sha256, PilotInventory.Fingerprint(preserved));
        }
        if (extracted)
        {
            using var report = File.Open(Path.Combine(setup.Build.Root, $"bridge-{version}.json"), FileMode.CreateNew);
            JsonSerializer.Serialize(report, new { catalog.Version, catalog.SetupSha256, Applied = bits, Selections = selections });
        }

        static PilotSetupChoices Selection(int mask) =>
            new(mask & 1, mask >> 1 & 1, mask >> 2 & 1, mask >> 3 & 1, mask >> 4 & 1);
    }

    [BridgeTheory]
    [InlineData("signature")]
    [InlineData("inventory")]
    [InlineData("version")]
    [InlineData("future-choice")]
    [InlineData("host")]
    [InlineData("plugin")]
    [InlineData("extra")]
    public async Task ManagedTransactionBridgeRequiresAuthenticatedPredecessorBeforeConsent(string fault)
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync(1, false, false);
        var original = setup.SelectionBytes();
        var source = setup.PrepareInventory("0.8.2", new(1, 0, 1, 0, 0), extracted: false);
        switch (fault)
        {
            case "signature": Rewrite(source with { InventorySignature = new string('0', 128) }); break;
            case "inventory": File.AppendAllText(setup.InventoryPath, " "); break;
            case "version": Rewrite(source with { DisplayVersion = "0.8.5" }); break;
            case "future-choice": Rewrite(source with { Choices = source.Choices with { PluginIntelligentAutoTagger = 1 } }); break;
            case "host": File.AppendAllText(Path.Combine(setup.Legacy, "SumaFile.dll"), "drift"); break;
            case "plugin": File.WriteAllBytes(Path.Combine(setup.Legacy, "plugins/com.sumafile.git/backend.dll"),
                new byte[SyntheticContent("plugins/com.sumafile.git/backend.dll").Length]); break;
            case "extra": File.WriteAllText(Path.Combine(setup.Legacy, "foreign.txt"), "keep me"); break;
            default: throw new ArgumentException(nameof(fault));
        }
        Assert.Throws<InvalidDataException>(() => setup.ApproveBridge());
        Assert.Equal(original, setup.SelectionBytes());
        Assert.True(setup.Install.Read().AllowsLaunch);

        void Rewrite(PilotLegacyRegistration change) =>
            File.WriteAllBytes(setup.Registry, JsonSerializer.SerializeToUtf8Bytes(change));
    }
}
