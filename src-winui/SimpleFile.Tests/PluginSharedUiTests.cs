using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using SimpleFile.Tests.Git;
using SimpleFile.Tests.Remote;
using Xunit;

namespace SimpleFile.Tests;

public class PluginSharedUiTests
{
    /// <summary>
    /// A plugin's version is in its manifest, and its assemblies are built with that version, not with the app's.
    /// </summary>
    [Fact]
    public void ABundledPluginsAssemblies_CarryTheVersionOfItsManifest()
    {
        Assert.True(GitBackendHarness.IsStaged, GitBackendHarness.NotStagedMessage);
        (string Folder, string[] Assemblies)[] staged =
        [
            (GitBackendHarness.PluginFolder, ["SumaFile.Git.dll", "SumaFile.Git.Model.dll"]),
            (RemoteBackendHarness.PluginFolder, ["SumaFile.Remote.dll", "SumaFile.Remote.Model.dll"]),
        ];
        foreach (var (folder, assemblies) in staged)
        {
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "plugin.json")));
            var version = Version.Parse(manifest.RootElement.GetProperty("version").GetString()!);
            foreach (var assembly in assemblies)
            {
                var built = AssemblyName.GetAssemblyName(Path.Combine(folder, assembly)).Version!;
                Assert.Equal(
                    new Version(version.Major, version.Minor, Math.Max(version.Build, 0)),
                    new Version(built.Major, built.Minor, built.Build));
            }
        }
    }
}
