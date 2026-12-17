using SimpleFile.PluginHost.Manifest;

namespace SimpleFile.PluginHost.Install;

public sealed record MarketplaceItem(CatalogPackage? Package, PluginRecord? Installed, UnavailablePackage? Error)
{
    public PluginManifest? Manifest => Package?.Manifest ?? Installed?.Discovered.Manifest;
    public string Name => Manifest?.Name ?? Installed?.Id ?? Path.GetFileName(Error?.Path) ?? "Unknown";
    public string Location => Package?.Path ?? Installed?.Discovered.Folder ?? Error?.Path ?? "";
    public string? ReplaceHash => Installed?.ManifestHash;
    public bool IsBundled => Installed?.IsBundledId == true;
    public bool HasUpdate => Package is not null && !IsBundled && Installed?.Discovered.Manifest is { } old
        && Version.TryParse(old.Version, out var previous) && Version.TryParse(Package.Manifest.Version, out var next) && next > previous;
    public bool Unavailable => Error != null || Installed?.State is PluginState.InvalidManifest or PluginState.IncompatibleSdk or PluginState.Shadowed;
    public bool CanInstall => !Unavailable && !IsBundled && Package != null && (Installed == null || HasUpdate);
    public string Badge => Unavailable ? "Unavailable" : HasUpdate ? "Update available" : Installed == null ? "Available" :
        (IsBundled ? "Included  ·  " : "Installed  ·  ") + (Installed.State switch
        {
            PluginState.NeedsConsent => "Review needed",
            PluginState.LoadFailed => "Load failed",
            _ => Installed.State.ToString(),
        });
    public string Byline => Manifest is { } manifest ? $"{manifest.Publisher.Name}  ·  {manifest.Version}" : Badge;
    public string Details => Error?.Reason ?? Manifest?.Description ?? Installed?.Error ??
        Manifest?.Id switch
        {
            "com.sumafile.sevenzip" => "Browse, create, test and extract archives from the file list.",
            "com.sumafile.remote" => "Connect to FTP and SFTP servers, open a remote pane and move files between devices.",
            "com.sumafile.git" => "Inspect changes, stage files and manage commits in a Git repository.",
            _ => "Select a command from the palette after enabling this plugin.",
        };

    public bool Matches(string query, int filter)
    {
        if (filter == 1 && !CanInstall || filter == 2 && Installed == null || filter == 3 && !HasUpdate || filter == 4 && !Unavailable) return false;
        var key = query.Trim();
        bool Match(string? text) => text?.Contains(key, StringComparison.CurrentCultureIgnoreCase) == true;
        return key.Length == 0 || Match(Name) || Match(Byline) || Match(Details) || Match(Manifest?.Id)
            || Manifest?.Contributions.Commands.Any(command => Match(command.Label)) == true;
    }

    public static IReadOnlyList<MarketplaceItem> Combine(CatalogScan scan, IReadOnlyList<PluginRecord> installed)
    {
        var results = new List<MarketplaceItem>();
        var byId = installed.Where(record => record.State != PluginState.Shadowed)
            .GroupBy(plugin => plugin.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in scan.Packages)
        {
            var manifest = package.Manifest;
            var current = byId.GetValueOrDefault(manifest.Id);
            if (current?.IsBundledId == true)
            {
                results.Add(new(null, null, new(package.Path, $"{manifest.Id} ships with SumaFile and cannot be replaced by a package.")));
                continue;
            }
            // An installed entry always describes the actual installed plugin. Only an explicitly
            // newer version can be offered alongside it as an upgrade.
            var item = new MarketplaceItem(package, current, null);
            if (current != null && !item.HasUpdate)
            {
                if (shown.Add(current.Id)) results.Add(new(null, current, null));
                continue;
            }
            results.Add(item);
            shown.Add(manifest.Id);
        }
        foreach (var record in installed)
            if (record.State == PluginState.Shadowed || !shown.Contains(record.Id)) results.Add(new(null, record, null));
        results.AddRange(scan.Errors.Select(error => new MarketplaceItem(null, null, error)));
        return results.OrderBy(item => item.Unavailable ? 3 : item.HasUpdate ? 0 : item.CanInstall ? 1 : 2)
            .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
}
