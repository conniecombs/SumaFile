using System.IO.Compression;
using System.Text;
using SimpleFile.PluginHost;
using SimpleFile.PluginHost.Discovery;
using SimpleFile.PluginHost.Install;
using SimpleFile.PluginHost.Trust;
using Xunit;
using TextReport = SumaFile.TextInspector.Report;
using TypeReport = SumaFile.FileMix.Report;

namespace SimpleFile.Tests;

public sealed class PluginMarketplaceTests : IDisposable
{
    private const string Id = "com.example.report";
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sumafile-tests", Guid.NewGuid().ToString("N"))).FullName;
    private string Root => Path.Combine(_folder, "plugins");
    private string Package => Path.Combine(_folder, "Report.sfplugin");

    private void WritePackage(string version = "1.0.0", string entry = "Report.dll", bool duplicate = false,
        string dll = "v1", string sdk = "1.1.0")
    {
        using var output = File.Create(Package);
        using var archive = new ZipArchive(output, ZipArchiveMode.Create);
        void Add(string name, string contents)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(contents);
        }
        Add("plugin.json", $$"""
            {
              "id":"{{Id}}", "name":"Report", "description":"Read a text file", "version":"{{version}}",
              "publisher":{"name":"Author"}, "sdkVersion":"{{sdk}}",
              "ui":{"assembly":"Report.dll", "entryType":"Report.Plugin"},
              "contributions":{"commands":[{"id":"inspect","label":"Analyze encoding","group":"Report"}]}
            }
            """);
        Add(entry, dll);
        if (duplicate) Add("report.DLL", "other");
    }

    private CatalogPackage Scan() => Assert.Single(PluginMarketplace.Scan(_folder).Packages);
    private string Install(CatalogPackage package, string? previous = null) =>
        PluginMarketplace.Install(package, Root, previous, _ => null, CancellationToken.None);

    [Fact]
    public void BrowsingDoesNotExtractLoadOrCreateAnyPluginFolder()
    {
        WritePackage();
        var scan = PluginMarketplace.Scan(_folder);
        var entry = Assert.Single(MarketplaceItem.Combine(scan, []));
        Assert.Equal("Read a text file", entry.Details);
        Assert.Equal(64, entry.Package!.Sha256.Length);
        Assert.True(entry.Matches("encoding", 1));
        Assert.True(entry.Matches("AUTHOR", 0));
        Assert.False(entry.Matches("encoding", 2));
        Assert.False(Directory.Exists(Root));
        Assert.Empty(scan.Errors);
    }

    [Theory]
    [InlineData("ReportX.dll", false, "1.1.0")]
    [InlineData("Report.dll", true, "1.1.0")]
    [InlineData("../Report.dll", false, "1.1.0")]
    [InlineData("Report.dll", false, "2.0.0")]
    [InlineData("Report.dll", false, "1.99.0")]
    public void IncompatibleOrUnsafeEntriesExplainWhatWentWrong(string entry, bool duplicate, string sdk)
    {
        WritePackage(entry: entry, duplicate: duplicate, sdk: sdk);
        var scan = PluginMarketplace.Scan(_folder);
        Assert.Empty(scan.Packages);
        Assert.NotEmpty(Assert.Single(scan.Errors).Reason);
        Assert.True(Assert.Single(MarketplaceItem.Combine(scan, [])).Matches("", 4));
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void InvalidPackageDoesNotHideValidResultsOrTriggerRecursion()
    {
        WritePackage();
        File.WriteAllText(Path.Combine(_folder, "Invalid.sfplugin"), "invalid");
        var nested = Directory.CreateDirectory(Path.Combine(_folder, "sub"));
        File.Copy(Package, Path.Combine(nested.FullName, "Nested.sfplugin"));
        var scan = PluginMarketplace.Scan(_folder);
        Assert.Single(scan.Packages);
        Assert.Single(scan.Errors);
        Assert.Throws<OperationCanceledException>(() => PluginMarketplace.Scan(_folder, new CancellationToken(true)));
    }

    [Fact]
    public void ChangedDllWithSameManifestCannotReplaceReviewedArchive()
    {
        WritePackage();
        var before = Scan();
        WritePackage(dll: "v2");
        Assert.Throws<PluginInstallException>(() => Install(before));
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void ExistingFolderNeedsExplicitReplacementAndAnUnchangedInstalledManifest()
    {
        WritePackage();
        var installed = Install(Scan());
        var hash = PluginPackageHash.ComputeManifestHash(installed);
        WritePackage(version: "1.1.0", dll: "v2");
        var updated = Scan();
        Assert.Throws<PluginInstallException>(() => Install(updated));
        Assert.Throws<PluginInstallException>(() => Install(updated, "old"));
        Assert.Equal("v1", File.ReadAllText(Path.Combine(installed, "Report.dll")));
        Assert.Equal(installed, Install(updated, hash));
        Assert.Equal("v2", File.ReadAllText(Path.Combine(installed, "Report.dll")));
        Assert.Empty(Directory.GetDirectories(Root, ".*"));
    }

    [Fact]
    public void VersionFiltersNeverSubstituteThePublisherOfAnInstalledOrBundledPlugin()
    {
        WritePackage();
        var first = Scan();
        var installed = new PluginRecord(new DiscoveredPlugin(Id, Path.Combine(Root, Id), Root, DiscoveryState.Valid,
            first.Manifest, [], null), PluginState.Disabled, new(SignatureStatus.Unsigned, null, null), null, "hash");
        var equal = Assert.Single(MarketplaceItem.Combine(PluginMarketplace.Scan(_folder), [installed]));
        Assert.Null(equal.Package);
        Assert.False(equal.HasUpdate);
        WritePackage(version: "1.1.0");
        var next = Assert.Single(MarketplaceItem.Combine(PluginMarketplace.Scan(_folder), [installed]));
        Assert.True(next.Matches("report", 3));
        Assert.True(next.CanInstall);
        installed.IsBundledId = true;
        var bundled = MarketplaceItem.Combine(PluginMarketplace.Scan(_folder), [installed]);
        Assert.Contains(bundled, item => item.Unavailable);
        Assert.Contains(bundled, item => item.IsBundled);
        Assert.DoesNotContain(bundled, item => item.CanInstall);
    }

    [Fact]
    public void TextInspectorDistinguishesBomCrLfLfCrTrailingSpaceAndUnterminatedLastLine()
    {
        var data = Encoding.BigEndianUnicode.GetPreamble().Concat(Encoding.BigEndianUnicode.GetBytes("a \r\nb\nc\rd\t")).ToArray();
        var report = TextReport.Analyze(data);
        Assert.Equal("UTF-16BE with BOM", report.Format);
        Assert.Equal((4, 1, 1, 1, 2, false), (report.Lines, report.Windows, report.Unix, report.Classic, report.Trailing, report.FinalNewline));
        Assert.Equal(0, TextReport.Analyze([]).Lines);
        Assert.Equal(1, TextReport.Analyze("abc\n"u8.ToArray()).Lines);
        Assert.True(TextReport.Analyze("abc\n"u8.ToArray()).FinalNewline);
        Assert.Throws<InvalidDataException>(() => TextReport.Analyze([0xff]));
        Assert.Throws<InvalidDataException>(() => TextReport.Analyze([0, 0, 0]));
        Assert.Throws<OperationCanceledException>(() => TextReport.Analyze([], new CancellationToken(true)));
    }

    [Fact]
    public void FileMixGroupsByExtensionWithoutFollowingSubfolders()
    {
        var one = Path.Combine(_folder, "file.TxT");
        File.WriteAllText(one, "abc");
        File.WriteAllText(Path.Combine(_folder, "other.txt"), "hello");
        var sub = Directory.CreateDirectory(Path.Combine(_folder, "nested")).FullName;
        File.WriteAllText(Path.Combine(sub, "nested.txt"), "abc");
        Assert.Contains(".txt   ·   2   ·   8 bytes", TypeReport.Describe(_folder, [], default));
        Assert.Contains(".txt   ·   1   ·   3 bytes", TypeReport.Describe(null, [one, sub], default));
        Assert.Throws<OperationCanceledException>(() => TypeReport.Describe(_folder, [], new CancellationToken(true)));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
