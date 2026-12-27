using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class LocalCopyInventoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sumafile-inventory-").FullName;
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private string Install => Path.Combine(_root, "pilot-install");
    private string Source => Path.Combine(_root, "payload");
    private string Generations => Path.Combine(Install, "generations");
    private byte[] Pin => _key.ExportSubjectPublicKeyInfo();

    public LocalCopyInventoryTests()
    {
        Directory.CreateDirectory(Install);
        Directory.CreateDirectory(Source);
        foreach (var name in new[] { "SumaFile.PilotTrial.exe", "SumaFile.PilotTrial.dll",
            "SumaFile.PilotTrial.deps.json", "SumaFile.PilotTrial.runtimeconfig.json", "trial-data.bin" })
            File.WriteAllText(Path.Combine(Source, name), "disposable fixture · " + name);
    }

    public void Dispose()
    {
        _key.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private PilotInventoryManifest Describe() =>
        PilotInventory.Describe(Install, Source, 6, DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
    private byte[] Sign(byte[] bytes) => _key.SignData(bytes, HashAlgorithmName.SHA256);
    private PilotInventory Stage(PilotInventoryManifest manifest, bool includeData = false)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        return PilotInventory.Stage(Install, Source, bytes, Sign(bytes), Pin, 5, includeData);
    }

    private PilotRelease Predecessor(bool includeData = false)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Describe() with { Sequence = 5 });
        var signature = Sign(bytes);
        using var prior = PilotInventory.Stage(Install, Source, bytes, signature, Pin, 4, includeData);
        return new(bytes, signature, includeData, prior.Digest, prior.Sequence);
    }

    private PilotInventory Incremental(PilotRelease prior, PilotInventoryManifest manifest, string changes, bool includeData = true)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        return PilotInventory.StageIncremental(Install, changes, bytes, Sign(bytes), Pin, 5, includeData, prior, Source);
    }

    [Fact]
    public void ChangedOnlyDeliveryPublishesIndependentFilesIncludingNewlySelectedData()
    {
        var prior = Predecessor();
        var exe = Path.Combine(Source, PilotInventory.Executable);
        var changed = File.ReadAllBytes(exe);
        changed[0] ^= 1; // Same length as the old file.
        File.WriteAllBytes(exe, changed);
        var manifest = Describe();
        var changes = Directory.CreateDirectory(Path.Combine(_root, "changes")).FullName;
        foreach (var name in new[] { PilotInventory.Executable, PilotInventory.DataFile })
            File.Copy(Path.Combine(Source, name), Path.Combine(changes, name));
        Directory.Delete(Source, recursive: true);
        using var target = Incremental(prior, manifest, changes);
        Assert.False(target.FellBack);
        Assert.Equal(manifest.Files.Where(f => f.Path == PilotInventory.Executable || f.Component == "data")
            .Sum(f => f.Length), target.PayloadBytes);
        Assert.Equal(manifest.Files.Sum(f => f.Length), target.PayloadBytes + target.ReusedBytes);
        Assert.Equal(changed, File.ReadAllBytes(Path.Combine(target.Root, PilotInventory.Executable)));
        Assert.True(File.Exists(Path.Combine(target.Root, PilotInventory.DataFile)));
        File.WriteAllText(Path.Combine(Generations, prior.Digest, "SumaFile.PilotTrial.dll"), "changed later");
        target.Revalidate();
    }

    [Fact]
    public void SignedDirectBasePolicyAlsoControlsLocalWholeFileReuse()
    {
        var prior = Predecessor(includeData: true);
        var target = Describe() with { Version = 2, DirectBases = [prior.ManifestHash()] };
        using var direct = Incremental(prior, target, Source);
        Assert.Equal(target.Files.Sum(f => f.Length), direct.ReusedBytes);
        Assert.Equal(0, direct.PayloadBytes);

        var unlisted = target with { DirectBases = [new('0', 64)] };
        using var full = Incremental(prior, unlisted, Source);
        Assert.True(full.FellBack);
        Assert.Equal(0, full.ReusedBytes);
        Assert.Equal(target.Files.Sum(f => f.Length), full.PayloadBytes);
    }

    [Fact]
    public void FullDirectoryCanSupplyAnIncrementalWithoutReadingUnchangedFiles()
    {
        var prior = Predecessor(includeData: true);
        var manifest = Describe();
        using var locked = File.Open(Path.Combine(Source, PilotInventory.Executable), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var target = Incremental(prior, manifest, Source, includeData: false);
        Assert.Equal(0, target.PayloadBytes);
        Assert.Equal(manifest.Files.Where(f => f.Component == "app").Sum(f => f.Length), target.ReusedBytes);
        Assert.False(File.Exists(Path.Combine(target.Root, PilotInventory.DataFile)));
        using var retry = Incremental(prior, manifest, Source, includeData: false);
        Assert.Equal(target.Digest, retry.Digest);
        Assert.Equal(0, retry.PayloadBytes + retry.ReusedBytes);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("damaged")]
    [InlineData("signature")]
    public void UnverifiableBaseRequiresACompleteVerifiedPayload(string fault)
    {
        var prior = Predecessor(includeData: true);
        var old = Path.Combine(Generations, prior.Digest, PilotInventory.Executable);
        if (fault == "missing") File.Delete(old);
        if (fault == "damaged") File.WriteAllText(old, "wrong");
        if (fault == "signature") prior.Signature[0] ^= 1;
        var manifest = Describe();
        var changes = Directory.CreateDirectory(Path.Combine(_root, "changes")).FullName;
        var source = Path.Combine(Source, PilotInventory.Executable);
        var bytes = File.ReadAllBytes(source);
        File.WriteAllBytes(source, [0]);
        Assert.Throws<InvalidDataException>(() => Incremental(prior, manifest, changes));
        Assert.Single(Directory.EnumerateDirectories(Generations));
        File.WriteAllBytes(source, bytes);
        using var target = Incremental(prior, manifest, changes);
        Assert.True(target.FellBack);
        Assert.Equal(0, target.ReusedBytes);
        Assert.Equal(manifest.Files.Sum(f => f.Length), target.PayloadBytes);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(target.Root, PilotInventory.Executable)));
        if (fault == "missing") Assert.False(File.Exists(old));
        if (fault == "damaged") Assert.Equal("wrong", File.ReadAllText(old));
    }

    [Theory]
    [InlineData("extra")]
    [InlineData("missing")]
    [InlineData("corrupt")]
    public void InvalidChangesAreRejectedEvenWithAnAvailableFullSource(string fault)
    {
        var prior = Predecessor();
        var manifest = Describe();
        var changes = Directory.CreateDirectory(Path.Combine(_root, "changes")).FullName;
        var data = Path.Combine(changes, PilotInventory.DataFile);
        if (fault != "missing") File.Copy(Path.Combine(Source, PilotInventory.DataFile), data);
        if (fault == "extra") File.WriteAllText(Path.Combine(changes, "foreign"), "extra");
        if (fault == "corrupt") File.WriteAllBytes(data, new byte[File.ReadAllBytes(data).Length]);
        Assert.Throws<InvalidDataException>(() => Incremental(prior, manifest, changes));
        Assert.Single(Directory.EnumerateDirectories(Generations));
    }

    [Fact]
    public void CompleteGenerationIsSelectedPinnedAndReopenedWithoutThePayload()
    {
        var manifest = Describe();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        var signature = Sign(bytes);
        var interrupted = Directory.CreateDirectory(Path.Combine(Generations, ".preparing-interrupted")).FullName;
        File.WriteAllText(Path.Combine(interrupted, "foreign"), "leave in place");
        using var app = Stage(manifest);
        using var complete = Stage(manifest, includeData: true);
        Assert.Equal(PilotInventory.InstallIdentity(Install), app.InstallId);
        Assert.Equal(6, app.Sequence);
        Assert.NotEqual(app.Digest, complete.Digest);
        Assert.False(app.IncludeData);
        Assert.True(complete.IncludeData);
        Assert.False(File.Exists(Path.Combine(app.Root, PilotInventory.DataFile)));
        Assert.Equal(Path.Combine(Generations, complete.Digest), complete.Root);
        Assert.Equal(manifest.Files.Select(f => f.Path).Order(), Directory.EnumerateFiles(complete.Root)
            .Select(path => Path.GetFileName(path)!).Order());
        foreach (var file in manifest.Files)
        {
            var path = Path.Combine(complete.Root, file.Path);
            Assert.Equal(File.ReadAllBytes(Path.Combine(Source, file.Path)), File.ReadAllBytes(path));
            Assert.Throws<IOException>(() => File.WriteAllText(path, "replacement"));
        }
        Assert.Equal(manifest.Files.Single(f => f.Path == PilotInventory.Executable).Sha256, complete.ExecutableDigest);
        Assert.Equal("leave in place", File.ReadAllText(Path.Combine(interrupted, "foreign")));
        using var repeated = Stage(manifest);
        Assert.Equal(app.Root, repeated.Root);
        Directory.Delete(Source, recursive: true);
        using var reopened = PilotInventory.Open(Install, bytes, signature, Pin, 5, includeData: true);
        reopened.Revalidate();
        Assert.Equal(complete.Root, reopened.Root);
        Assert.Throws<InvalidDataException>(() => PilotInventory.Open(Install, bytes, signature, Pin, 6, true));
        File.WriteAllText(Path.Combine(reopened.Root, "extra.dll"), "extra");
        Assert.Throws<InvalidDataException>(reopened.Revalidate);
        Assert.Throws<InvalidDataException>(() => PilotInventory.Open(Install, bytes, signature, Pin, 5, true));
        app.Revalidate();
    }

    [Fact]
    public void FourFileTrialRequiresReadableSourcesAndHoldsFilesUntilDisposed()
    {
        File.Delete(Path.Combine(Source, PilotInventory.DataFile));
        var manifest = Describe();
        Assert.Equal(4, manifest.Files.Length);
        Assert.Throws<InvalidDataException>(() => Stage(manifest, includeData: true));
        using (File.Open(Path.Combine(Source, PilotInventory.Executable), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => Stage(manifest));
        using var staged = Stage(manifest);
        var path = Path.Combine(staged.Root, PilotInventory.Executable);
        Assert.Throws<IOException>(() => File.Delete(path));
        staged.Revalidate();
        staged.Dispose();
        Assert.Throws<ObjectDisposedException>(staged.Revalidate);
        File.Delete(path);
    }

    [Fact]
    public void TrustIsPinnedAndAppliesToTheExactBoundedMetadataBytes()
    {
        var manifest = Describe();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        var signature = Sign(bytes);
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Throws<InvalidDataException>(() => PilotInventory.Stage(Install, Source, bytes, signature,
            stranger.ExportSubjectPublicKeyInfo(), 5, false));
        Assert.Throws<InvalidDataException>(() => PilotInventory.Stage(Install, Source, [.. bytes, 32], signature, Pin, 5, false));
        Assert.Throws<InvalidDataException>(() => PilotInventory.Stage(Install, Source, bytes, signature[..63], Pin, 5, false));
        foreach (var raw in new[] { new byte[16385], Encoding.UTF8.GetBytes("{\"Version\":1," + Encoding.UTF8.GetString(bytes)[1..]),
            Encoding.UTF8.GetBytes("{\"Unknown\":1," + Encoding.UTF8.GetString(bytes)[1..]) })
            Assert.Throws<InvalidDataException>(() => PilotInventory.Stage(Install, Source, raw, Sign(raw), Pin, 5, false));
        Assert.False(Directory.Exists(Generations));
    }

    [Fact]
    public void EvenSignedMetadataMustMatchTheInstallSequencePolicyAndExactFileSet()
    {
        var manifest = Describe();
        var other = Directory.CreateDirectory(Path.Combine(_root, "other", "pilot-install")).FullName;
        var optional = manifest.Files.Single(f => f.Component == "data");
        var app = manifest.Files.Where(f => f.Component == "app").ToArray();
        foreach (var invalid in new[]
        {
            manifest with { Version = 2 }, manifest with { Held = true }, manifest with { Target = "production" },
            manifest with { InstallId = PilotInventory.InstallIdentity(other) }, manifest with { Sequence = 5 },
            manifest with { Expires = DateTimeOffset.UtcNow.ToUnixTimeSeconds() },
            manifest with { Files = [.. app, app[0]] }, manifest with { Files = [.. app[1..], optional] },
            manifest with { Files = [.. app, optional with { Component = "app" }] },
            manifest with { Files = [.. app, optional with { Length = long.MaxValue }] },
            manifest with { Files = [.. app, optional with { Sha256 = "bad" }] },
        }) Assert.Throws<InvalidDataException>(() => Stage(invalid));
        foreach (var name in new[] { @"..\escape", "aux.dll", "trial-data.bin:payload", "TRIAL-DATA.BIN", @"C:\outside" })
            Assert.Throws<InvalidDataException>(() => Stage(manifest with { Files = [.. app, optional with { Path = name }] }));
        Assert.Throws<InvalidDataException>(() => Stage(manifest with { Files = app }, includeData: true));
        Assert.Throws<InvalidDataException>(() => PilotInventory.InstallIdentity(Source));
        Assert.False(Directory.Exists(Generations));
        Assert.Throws<IOException>(() => PilotInventory.RequireSpace(1024, 1024));
        Assert.Throws<IOException>(() => PilotInventory.RequireSpace(long.MaxValue, long.MaxValue));
    }

    [Theory]
    [InlineData("extra")]
    [InlineData("directory")]
    [InlineData("missing")]
    [InlineData("truncated")]
    [InlineData("changed")]
    [InlineData("hard-link")]
    [InlineData("alternate-stream")]
    public void InvalidPayloadCannotPublishEvenWhenTheDamagedComponentIsUnselected(string fault)
    {
        var manifest = Describe();
        var path = Path.Combine(Source, PilotInventory.DataFile);
        switch (fault)
        {
            case "extra": File.WriteAllText(Path.Combine(Source, "unknown.dll"), "extra"); break;
            case "directory": Directory.CreateDirectory(Path.Combine(Source, "plugins")); break;
            case "missing": File.Delete(path); break;
            case "truncated": File.WriteAllBytes(path, [1]); break;
            case "changed": File.WriteAllBytes(path, new byte[File.ReadAllBytes(path).Length]); break;
            case "hard-link": Assert.True(CreateHardLinkW(Path.Combine(_root, "alias"), path, IntPtr.Zero)); break;
            case "alternate-stream": File.WriteAllText(path + ":hidden", "unexpected"); break;
        }
        Assert.Throws<InvalidDataException>(() => Stage(manifest));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Generations));
    }

    [Fact]
    public void DamagedExistingGenerationIsNeverOverwrittenOrAccepted()
    {
        var manifest = Describe();
        string target;
        using (var staged = Stage(manifest)) target = Path.Combine(staged.Root, PilotInventory.Executable);
        File.WriteAllText(target, "changed");
        Assert.Throws<InvalidDataException>(() => Stage(manifest));
        Assert.Equal("changed", File.ReadAllText(target));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateHardLinkW(string path, string existing, IntPtr security);
}
