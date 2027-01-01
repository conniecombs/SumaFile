using System.Text.Json;

namespace SimpleFile.Tests;

/// <summary>Only source checks need the plugin checkout. Integration tests consume the staged outputs.</summary>
internal static class PluginTestInputs
{
    public static string HostRoot => Path.GetDirectoryName(UiAuditSprint3Tests.FindRepoRoot())!;

    private static JsonDocument ReadPin() =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(HostRoot, "plugins.lock.json")));

    public static string PinnedVersion(string pluginId)
    {
        using var pin = ReadPin();
        return pin.RootElement.GetProperty("versions").GetProperty(pluginId).GetString()
            ?? throw new InvalidDataException($"Missing version for {pluginId} in plugins.lock.json.");
    }

    public static string SourceRoot
    {
        get
        {
            using var pin = ReadPin();
            var commit = pin.RootElement.GetProperty("commit").GetString()!;
            // Direct local dotnet test runs use the default checkout without the Node launcher.
            var path = Environment.GetEnvironmentVariable("SUMAFILE_TEST_PLUGIN_SOURCE")
                ?? Path.Combine(HostRoot, "target", "plugin-source", commit[..12]);
            if (!Path.IsPathFullyQualified(path) || Path.GetFileName(path) != commit[..12])
            {
                throw new InvalidDataException($"Expected the pinned plugin checkout for {commit}.");
            }

            if (!File.Exists(Path.Combine(path, "sdk.lock.json")))
            {
                throw new DirectoryNotFoundException($"Run node scripts/prepare-plugins.mjs --checkout-only to prepare {path}.");
            }

            return path;
        }
    }
}
