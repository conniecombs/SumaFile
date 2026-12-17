using SimpleFile.Core;
using SimpleFile.PluginHost.Discovery;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>The Diagnostics page: the report a user can send, how much is logged, and starting without plugins.</summary>
public class DiagnosticsTests
{
    private static DiagnosticReportInput Input() => new()
    {
        When = new DateTimeOffset(2026, 12, 9, 10, 30, 0, TimeSpan.Zero),
        AppVersion = "1.2.0",
        OperatingSystem = "Microsoft Windows 10.0.26100",
        Runtime = ".NET 10.0.1",
        Culture = "en-US",
        StartedWithoutPlugins = false,
        UserProfile = @"C:\Users\Connie",
        UserName = "Connie",
        Plugins = [new DiagnosticPlugin("com.sumafile.git", "1.0.0", "Running"), new DiagnosticPlugin("com.example.x", "0.3", "Disabled")],
        Settings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["theme"] = "dark",
            ["confirmDelete"] = "false",
            ["customPath"] = @"D:\Secret project",
            ["thumbnailCachePath"] = "",
            ["places.bookmarks"] = """[{"Name":"Tax","Path":"D:\\Tax 2026"}]""",
            ["transfer.policy"] = """{"mode":"manual","manualConcurrency":3}""",
            ["plugin.com.example.x.token"] = "hunter2",
            ["diagnostics.logLevel"] = "debug",
        },
        Logs =
        [
            new DiagnosticLog("service.log", "[2026-12-09] simplefile-service warning: Read source [C:\\Users\\Connie\\Pictures\\a.jpg]: timed out\n[2026-12-09] second line"),
            new DiagnosticLog("startup.log", ""),
        ],
    };

    [Fact]
    public void TheReportSaysWhatRanAndHowItIsSet()
    {
        var report = DiagnosticReport.Build(Input());

        Assert.StartsWith("SumaFile diagnostic report", report);
        Assert.Contains("SumaFile 1.2.0", report);
        Assert.Contains("Microsoft Windows 10.0.26100", report);
        Assert.Contains(".NET 10.0.1", report);
        Assert.Contains("2026-12-09 10:30 UTC", report);
        Assert.Contains("theme = dark", report);
        Assert.Contains("confirmDelete = false", report);
        Assert.Contains("""transfer.policy = {"mode":"manual","manualConcurrency":3}""", report);
        Assert.Contains("diagnostics.logLevel = debug", report);
        Assert.Contains("com.sumafile.git 1.0.0: Running", report);
        Assert.Contains("com.example.x 0.3: Disabled", report);
        Assert.Contains("second line", report);
    }

    [Fact]
    public void TheReportHoldsNoFolderOfTheUsersAndNoSettingOfAPlugin()
    {
        var report = DiagnosticReport.Build(Input());

        Assert.DoesNotContain("Secret project", report);
        Assert.DoesNotContain("Tax", report);
        Assert.DoesNotContain("hunter2", report);
        Assert.DoesNotContain("plugin.com.example.x.token", report);
        Assert.Contains("customPath = (set, not shown)", report);
        Assert.Contains("thumbnailCachePath = (not set)", report);
        Assert.Contains("places.bookmarks = (set, not shown)", report);
    }

    [Fact]
    public void TransferSettingsHideMountedCloudPathsEvenIfTheStoredPolicyIsDamaged()
    {
        static string Report(string policy) => DiagnosticReport.Build(Input() with
        {
            Settings = new Dictionary<string, string?> { [TransferPolicyStore.DefaultKey] = policy },
        });
        const string json = """{"mode":"manual","mountedCloudFolders":"X:\\Private\n\\\\PrivateNas\\Archive"}""";
        var report = Report(json);
        Assert.Contains("""transfer.policy = {"mode":"manual"}""", report);
        Assert.DoesNotContain("Private", report);
        Assert.DoesNotContain("Private", Report(json[..^1]));
    }

    [Fact]
    public void TheUsersNameAndProfileFolderAreTakenOutOfTheLogs()
    {
        var report = DiagnosticReport.Build(Input());

        Assert.DoesNotContain("Connie", report);
        Assert.Contains(@"Read source [%USERPROFILE%\Pictures\a.jpg]: timed out", report);
    }

    [Fact]
    public void ANameInAnotherCaseOrUnderAnotherProfileFolderIsTakenOutToo()
    {
        var input = Input();
        input = input with
        {
            Logs = [new DiagnosticLog("plugins.log", @"opened c:\users\connie\x.txt and D:\Users\CONNIE\y.txt for connie")],
        };

        var report = DiagnosticReport.Build(input);

        Assert.DoesNotContain("connie", report, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"%USERPROFILE%\x.txt", report);
    }

    [Fact]
    public void PluginFailuresHaveTheSameRedactionAsLogsAndFreeformSettingsAreOmitted()
    {
        var report = DiagnosticReport.Build(Input() with
        {
            Plugins = [new DiagnosticPlugin("example", "1.2.3", "Failed\r\nC:\\Users\\Connie\\Desktop\\test")],
            Settings = new Dictionary<string, string?>
            {
                [RenamePreset.SettingKey] = "private template",
                [SelectionPresets.SettingKey] = "personal selection",
                [DisplayRules.SettingsKey] = "sensitive formula",
                [CommandSurfaceLayout.SettingsKey] = "client workflow name",
                [DestinationLists.SettingKey] = "archive location",
            }
        });
        Assert.DoesNotContain("Connie", report);
        Assert.Contains("%USERPROFILE%", report);
        Assert.DoesNotContain("private template", report);
        Assert.DoesNotContain("personal selection", report);
        Assert.DoesNotContain("sensitive formula", report);
        Assert.DoesNotContain("client workflow name", report);
        Assert.DoesNotContain("archive location", report);
    }

    [Theory]
    [InlineData("HTTP Authorization: Bearer private details")]
    [InlineData("https://example.org/files?access_token=private")]
    [InlineData("{\"password\":\"private\"}")]
    [InlineData("apiKey = 'private data'")]
    [InlineData("GET https://example.org/share?sig=private")]
    [InlineData("sftp://user:private@host/folder")]
    [InlineData("FTP://private@remote")]
    public void ReportOmitsSensitiveAssignmentsAndEmbeddedLogins(string line)
    {
        var report = DiagnosticReport.Build(Input() with
        {
            Logs = [new DiagnosticLog("plugins.log", line + "\nnext line")],
            Plugins = [new DiagnosticPlugin("example", "1.0", line)],
        });
        Assert.DoesNotContain("private", report);
        Assert.Contains("next line", report);
    }

    [Fact]
    public void OnlyTheEndOfALongLogIsTaken()
    {
        var lines = Enumerable.Range(1, 1000).Select(number => $"line {number} " + new string('x', number == 1000 ? 5000 : 3));
        var input = Input() with { Logs = [new DiagnosticLog("service.log", string.Join("\r\n", lines))] };

        var report = DiagnosticReport.Build(input);

        Assert.DoesNotContain("line 1 xxx", report);
        Assert.DoesNotContain($"line {1000 - DiagnosticReport.LogLines} xxx", report);
        Assert.Contains($"line {1000 - DiagnosticReport.LogLines + 1} xxx", report);
        Assert.Contains("line 1000 ", report);
        Assert.True(report.Split('\n').All(line => line.Length <= DiagnosticReport.LogLineLength + 8));
        Assert.Contains($"last {DiagnosticReport.LogLines} lines", report);
    }

    [Fact]
    public void AReportWithNothingToSayIsStillAReport()
    {
        var report = DiagnosticReport.Build(new DiagnosticReportInput());

        Assert.StartsWith("SumaFile diagnostic report", report);
        Assert.Contains("Plugins: none", report);
        Assert.Contains("Settings: none are set", report);
    }

    [Fact]
    public void AReportSaysWhenPluginsWereLeftOut()
    {
        var report = DiagnosticReport.Build(Input() with { StartedWithoutPlugins = true, Plugins = [] });

        Assert.Contains("Plugins: SumaFile was started without plugins", report);
    }

    [Fact]
    public void AShortUserNameIsNotTakenOutOfEveryWordThatHoldsIt()
    {
        var input = Input() with
        {
            UserName = "al",
            UserProfile = @"C:\Users\al",
            Logs = [new DiagnosticLog("service.log", @"total files copied from C:\Users\al\a normally")],
        };

        var report = DiagnosticReport.Build(input);

        Assert.Contains(@"total files copied from %USERPROFILE%\a normally", report);
    }

    [Theory]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "SumaFile.exe" }, false)]
    [InlineData(new[] { "SumaFile.exe", "--no-plugins" }, true)]
    [InlineData(new[] { "SumaFile.exe", @"C:\Folder", "--NO-PLUGINS" }, true)]
    [InlineData(new[] { "SumaFile.exe", "--no-pluginsx" }, false)]
    [InlineData(new[] { "SumaFile.exe", @"C:\--no-plugins" }, false)]
    public void TheCommandLineSaysWhetherToStartWithoutPlugins(string[] arguments, bool without)
    {
        Assert.Equal(without, PluginDiscovery.StartsWithoutPlugins(arguments));
        Assert.Equal(without, PluginDiscovery.RootsFor(arguments).Count == 0);
    }

    [Fact]
    public void WithoutPlugins_NoFolderIsScannedAndNothingIsFound()
    {
        Assert.Empty(PluginDiscovery.Scan(PluginDiscovery.RootsFor(["SumaFile.exe", PluginDiscovery.NoPluginsArgument])));
        Assert.Equal(PluginDiscovery.DefaultRoots(), PluginDiscovery.RootsFor(["SumaFile.exe"]));
    }

    [Theory]
    [InlineData(null, "warn")]
    [InlineData("", "warn")]
    [InlineData("warn", "warn")]
    [InlineData("INFO", "info")]
    [InlineData(" debug ", "debug")]
    [InlineData("trace", "warn")]
    public void TheLogDetailIsOneOfThreeAndProblemsOnlyOtherwise(string? stored, string expected)
    {
        Assert.Equal(expected, DiagnosticSettings.NormalizeLogLevel(stored));
    }
}
