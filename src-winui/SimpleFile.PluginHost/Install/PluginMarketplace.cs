using System.IO.Compression;
using System.Security.Cryptography;
using SimpleFile.PluginHost.Manifest;

namespace SimpleFile.PluginHost.Install;

/// <summary>A reviewed archive, with the digest of its exact bytes. Metadata does not grant trust.</summary>
public sealed record CatalogPackage(string Path, PluginManifest Manifest, long Bytes, string Sha256);
public sealed record UnavailablePackage(string Path, string Reason);
public sealed record CatalogScan(IReadOnlyList<CatalogPackage> Packages, IReadOnlyList<UnavailablePackage> Errors);

/// <summary>
/// A local marketplace. Look only in the chosen directory. No activation, extraction, network feed,
/// shell handler or dependency resolution happens as a side effect of browsing.
/// </summary>
public static class PluginMarketplace
{
    public static string DefaultDirectory => Path.Combine(AppContext.BaseDirectory, "marketplace");
    private const int MaxResults = 256;
    private const long MaxRead = 1024L * 1024 * 1024;

    public static CatalogScan Scan(string directory, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var folder = Path.GetFullPath(directory);
        if (folder == DefaultDirectory && !Directory.Exists(folder)) return new([], []);
        var packages = new List<CatalogPackage>();
        var errors = new List<UnavailablePackage>();
        var available = MaxRead;
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Hidden,
        };
        foreach (var file in Directory.EnumerateFiles(folder, "*.sfplugin", options))
        {
            token.ThrowIfCancellationRequested();
            if (packages.Count + errors.Count >= MaxResults)
            {
                errors.Add(new(folder, $"Showing the first {MaxResults} packages. Choose a smaller collection for the rest."));
                break;
            }
            try
            {
                using var source = Open(file);
                if (source.Length > available)
                {
                    errors.Add(new(folder, "The catalog exceeds 1 GiB. Choose a smaller collection to scan the rest."));
                    break;
                }
                available -= source.Length;
                var manifest = PluginPackageInstaller.Inspect(source, folder, token);
                source.Position = 0;
                packages.Add(new(file, manifest, source.Length, Digest(source, token)));
            }
            catch (Exception e) when (e is IOException or PluginInstallException or InvalidDataException or UnauthorizedAccessException
                or NotSupportedException or ArgumentException or OverflowException)
            {
                errors.Add(new(file, e.Message));
            }
        }
        return new(packages.OrderBy(p => p.Manifest.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(p => p.Path, StringComparer.OrdinalIgnoreCase).ToArray(), errors);
    }

    internal static string Install(CatalogPackage reviewed, string pluginsRoot, string? replaceManifestHash,
        Func<string, Action?> beforeMove, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var source = Open(reviewed.Path);
        if (source.Length != reviewed.Bytes || !string.Equals(reviewed.Sha256, Digest(source, token), StringComparison.Ordinal))
            throw new PluginInstallException("The package changed after review. Refresh the marketplace and review it again.");
        source.Position = 0;
        // Keep the same, read-locked handle open from hash verification through extraction.
        return PluginPackageInstaller.InstallReviewed(reviewed.Path, pluginsRoot, id =>
        {
            token.ThrowIfCancellationRequested();
            if (id != reviewed.Manifest.Id) throw new PluginInstallException("The package id changed.");
            var destination = Path.Combine(pluginsRoot, id);
            if (replaceManifestHash is null)
            {
                if (Path.Exists(destination)) throw new PluginInstallException("There is already a plugin at this location. Rescan installed plugins first.");
            }
            else
            {
                var previous = Path.Combine(destination, "plugin.json");
                if ((File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0 ||
                    (File.GetAttributes(previous) & FileAttributes.ReparsePoint) != 0)
                    throw new PluginInstallException("Cannot replace a linked plugin.");
                using var current = File.OpenRead(previous);
                if (!PluginManifestReader.TryReadManifestBytes(current, out var bytes) ||
                    !Convert.ToHexString(SHA256.HashData(bytes)).Equals(replaceManifestHash, StringComparison.OrdinalIgnoreCase))
                    throw new PluginInstallException("The installed plugin changed. Rescan installed plugins first.");
            }
            return beforeMove(id);
        }, source);
    }

    private static FileStream Open(string path)
    {
        if (!Path.GetExtension(path).Equals(".sfplugin", StringComparison.OrdinalIgnoreCase)
            || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new PluginInstallException("Choose a .sfplugin archive directly.");
        var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (input.Length > PluginPackageInstaller.MaxUncompressedBytes + 8L * 1024 * 1024)
                throw new PluginInstallException("The archive is too large for the marketplace.");
            return input;
        }
        catch
        {
            input.Dispose();
            throw;
        }
    }

    private static string Digest(Stream source, CancellationToken token)
    {
        var buffer = new byte[64 * 1024];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int count;
        while ((count = source.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, count);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}

public static partial class PluginPackageInstaller
{
    internal static PluginManifest Inspect(Stream file, string directory, CancellationToken token)
    {
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        CheckLimits(zip, PackageLimits.Default);
        var manifest = ReadManifest(zip);
        var target = Path.Combine(directory, manifest.Id);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            var path = SafeRelativePath(entry.FullName, target);
            if (path.Length > 0 && !IsDirectoryEntry(entry) && !files.Add(path))
                throw new PluginInstallException($"The package has more than one file named {path}.");
        }
        if (manifest.Ui is { } ui && !files.Contains(SafeRelativePath(ui.Assembly, target)))
            throw new PluginInstallException($"The package is missing {ui.Assembly}.");
        if (manifest.Backend is { } server && !files.Contains(SafeRelativePath(server.Executable, target)))
            throw new PluginInstallException($"The package is missing {server.Executable}.");
        return manifest;
    }
}
