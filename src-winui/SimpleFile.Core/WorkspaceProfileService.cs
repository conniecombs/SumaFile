namespace SimpleFile.Core;

internal sealed class WorkspaceProfileService
{
    private readonly Func<ISettingsBackend?> _fileOps;
    private readonly Func<string> _homePath;
    private readonly Func<WorkspaceLayout> _captureLayout;
    private readonly Func<WorkspaceChromeLayout> _captureChromeLayout;
    private readonly Action<string> _setActiveProfileId;

    public WorkspaceProfileService(
        Func<ISettingsBackend?> fileOps,
        Func<string> homePath,
        Func<WorkspaceLayout> captureLayout,
        Func<WorkspaceChromeLayout> captureChromeLayout,
        Action<string> setActiveProfileId)
    {
        _fileOps = fileOps;
        _homePath = homePath;
        _captureLayout = captureLayout;
        _captureChromeLayout = captureChromeLayout;
        _setActiveProfileId = setActiveProfileId;
    }

    public async Task<IReadOnlyList<WorkspaceProfile>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        var document = await LoadDocumentAsync(cancellationToken).ConfigureAwait(false);
        _setActiveProfileId(document.ActiveProfileId);
        var builtIns = WorkspaceProfileTemplates.All(_homePath()).Select(profile => profile.Clone()).ToList();
        var custom = document.Profiles
            .OrderBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase)
            .Select(profile => profile.Clone())
            .ToList();
        return [.. builtIns, .. custom];
    }

    public async Task<WorkspaceProfile> SaveAsync(
        string name,
        bool overwrite = false,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = WorkspaceProfilesDocument.NormalizeName(name);
        if (string.IsNullOrWhiteSpace(normalizedName))
        {
            throw new ArgumentException("Profile name cannot be empty.", nameof(name));
        }

        using var lease = await SettingsWriteLease.AcquireAsync(WorkspaceProfilesDocument.SettingsKey, cancellationToken).ConfigureAwait(false);
        var document = await LoadDocumentAsync(cancellationToken, writing: true).ConfigureAwait(false);
        var builtIn = WorkspaceProfileTemplates.All(_homePath()).FirstOrDefault(profile =>
            string.Equals(profile.Name, normalizedName, StringComparison.OrdinalIgnoreCase));
        if (builtIn is not null)
        {
            throw new InvalidOperationException($"A built-in profile named \"{normalizedName}\" already exists.");
        }

        var existing = document.FindByName(normalizedName);
        if (existing is not null && !overwrite)
        {
            throw new InvalidOperationException($"A profile named \"{normalizedName}\" already exists.");
        }

        var now = DateTimeOffset.UtcNow;
        var saved = existing ?? new WorkspaceProfile
        {
            Id = WorkspaceProfilesDocument.NewId(),
            CreatedAt = now,
        };

        saved.Name = normalizedName;
        saved.UpdatedAt = now;
        saved.Layout = _captureLayout();
        saved.Chrome = _captureChromeLayout();
        if (existing is null)
        {
            document.Profiles.Add(saved);
        }

        document.ActiveProfileId = saved.Id;
        await SaveDocumentAsync(document, cancellationToken).ConfigureAwait(false);
        _setActiveProfileId(saved.Id);
        return saved.Clone();
    }

    public async Task<WorkspaceProfile> OverwriteAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        using var lease = await SettingsWriteLease.AcquireAsync(WorkspaceProfilesDocument.SettingsKey, cancellationToken).ConfigureAwait(false);
        var document = await LoadDocumentAsync(cancellationToken, writing: true).ConfigureAwait(false);
        var saved = document.FindById(id)
            ?? throw new KeyNotFoundException("Profile was not found.");
        saved.UpdatedAt = DateTimeOffset.UtcNow;
        saved.Layout = _captureLayout();
        saved.Chrome = _captureChromeLayout();
        document.ActiveProfileId = saved.Id;
        await SaveDocumentAsync(document, cancellationToken).ConfigureAwait(false);
        _setActiveProfileId(saved.Id);
        return saved.Clone();
    }

    public async Task<WorkspaceProfile> DuplicateAsync(
        string id,
        string? name = null,
        CancellationToken cancellationToken = default)
    {
        using var lease = await SettingsWriteLease.AcquireAsync(WorkspaceProfilesDocument.SettingsKey, cancellationToken).ConfigureAwait(false);
        var document = await LoadDocumentAsync(cancellationToken, writing: true).ConfigureAwait(false);
        WorkspaceProfile[] profiles = [.. WorkspaceProfileTemplates.All(_homePath()), .. document.Profiles];
        var source = profiles.FirstOrDefault(profile =>
            string.Equals(profile.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException("Profile was not found.");

        var cloneName = UniqueName(
            string.IsNullOrWhiteSpace(name) ? $"{source.Name} copy" : name,
            profiles);
        var clone = source.CloneAsUser(cloneName);
        if (!source.IsBuiltIn && string.IsNullOrWhiteSpace(clone.SourceProfileId))
        {
            clone.SourceProfileId = source.Id;
        }

        document.Profiles.Add(clone);
        document.ActiveProfileId = clone.Id;
        await SaveDocumentAsync(document, cancellationToken).ConfigureAwait(false);
        _setActiveProfileId(clone.Id);
        return clone.Clone();
    }

    public async Task<WorkspaceProfile> RenameAsync(
        string id,
        string name,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = WorkspaceProfilesDocument.NormalizeName(name);
        if (string.IsNullOrWhiteSpace(normalizedName))
        {
            throw new ArgumentException("Profile name cannot be empty.", nameof(name));
        }

        if (WorkspaceProfileTemplates.IsBuiltInId(id))
        {
            throw new InvalidOperationException("Built-in profiles cannot be renamed. Duplicate it first.");
        }

        using var lease = await SettingsWriteLease.AcquireAsync(WorkspaceProfilesDocument.SettingsKey, cancellationToken).ConfigureAwait(false);
        var document = await LoadDocumentAsync(cancellationToken, writing: true).ConfigureAwait(false);
        var saved = document.FindById(id)
            ?? throw new KeyNotFoundException("Profile was not found.");
        var profiles = WorkspaceProfileTemplates.All(_homePath()).Concat(document.Profiles);
        if (profiles.Any(profile =>
                !string.Equals(profile.Id, id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(profile.Name, normalizedName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"A profile named \"{normalizedName}\" already exists.");
        }

        saved.Name = normalizedName;
        saved.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveDocumentAsync(document, cancellationToken).ConfigureAwait(false);
        return saved.Clone();
    }

    public async Task<WorkspaceProfile> ResetAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        if (WorkspaceProfileTemplates.Find(id, _homePath()) is { } builtIn)
        {
            return builtIn.Clone();
        }

        using var lease = await SettingsWriteLease.AcquireAsync(WorkspaceProfilesDocument.SettingsKey, cancellationToken).ConfigureAwait(false);
        var document = await LoadDocumentAsync(cancellationToken, writing: true).ConfigureAwait(false);
        var saved = document.FindById(id)
            ?? throw new KeyNotFoundException("Profile was not found.");
        if (string.IsNullOrWhiteSpace(saved.SourceProfileId))
        {
            throw new InvalidOperationException("This profile does not have a reset source.");
        }

        var source = WorkspaceProfileTemplates.Find(saved.SourceProfileId, _homePath()) ?? document.FindById(saved.SourceProfileId)
            ?? throw new KeyNotFoundException("The reset source profile was not found.");
        var sourceClone = source.Clone();
        saved.Layout = sourceClone.Layout;
        saved.Chrome = sourceClone.Chrome;
        saved.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveDocumentAsync(document, cancellationToken).ConfigureAwait(false);
        return saved.Clone();
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        if (WorkspaceProfileTemplates.IsBuiltInId(id))
        {
            throw new InvalidOperationException("Built-in profiles cannot be deleted.");
        }

        using var lease = await SettingsWriteLease.AcquireAsync(WorkspaceProfilesDocument.SettingsKey, cancellationToken).ConfigureAwait(false);
        var document = await LoadDocumentAsync(cancellationToken, writing: true).ConfigureAwait(false);
        var saved = document.FindById(id)
            ?? throw new KeyNotFoundException("Profile was not found.");
        document.Profiles.Remove(saved);
        if (string.Equals(document.ActiveProfileId, saved.Id, StringComparison.OrdinalIgnoreCase))
        {
            document.ActiveProfileId = "";
        }

        await SaveDocumentAsync(document, cancellationToken).ConfigureAwait(false);
        _setActiveProfileId(document.ActiveProfileId);
    }

    public async Task<WorkspaceProfile?> FindAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        if (WorkspaceProfileTemplates.Find(id, _homePath()) is { } builtIn)
        {
            return builtIn;
        }

        var document = await LoadDocumentAsync(cancellationToken).ConfigureAwait(false);
        return document.FindById(id);
    }

    public async Task SetActiveAsync(string id, CancellationToken cancellationToken = default)
    {
        _setActiveProfileId(id);
        if (_fileOps() is not { } fileOps)
        {
            return;
        }

        using var lease = await SettingsWriteLease.AcquireAsync(WorkspaceProfilesDocument.SettingsKey, cancellationToken).ConfigureAwait(false);
        var document = await LoadDocumentAsync(cancellationToken, writing: true).ConfigureAwait(false);
        document.ActiveProfileId = id;
        await SaveDocumentAsync(fileOps, document, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorkspaceProfile> ImportAsync(WorkspaceProfile source, bool includeLocations, CancellationToken cancellationToken)
    {
        var copy = ProfileTransfer.Prepare(source, includeLocations);
        using var lease = await SettingsWriteLease.AcquireAsync(WorkspaceProfilesDocument.SettingsKey, cancellationToken).ConfigureAwait(false);
        var document = await LoadDocumentAsync(cancellationToken, writing: true).ConfigureAwait(false);
        copy.Name = UniqueName(copy.Name, [.. WorkspaceProfileTemplates.All(_homePath()), .. document.Profiles]);
        document.Profiles.Add(copy);
        // Import never navigates or silently changes the workspace used on restart.
        await SaveDocumentAsync(document, cancellationToken).ConfigureAwait(false);
        return copy.Clone();
    }

    public async Task<string> ExportAsync(string id, CancellationToken cancellationToken = default)
    {
        var profile = await FindAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("Profile was not found.");
        return WorkspaceProfileExportDocument.ToJson(profile);
    }

    private async Task<WorkspaceProfilesDocument> LoadDocumentAsync(
        CancellationToken cancellationToken, bool writing = false)
    {
        if (_fileOps() is not { } fileOps)
        {
            return new WorkspaceProfilesDocument();
        }

        var json = await fileOps.GetSettingAsync(
            WorkspaceProfilesDocument.SettingsKey,
            cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(json))
        {
            return writing ? WorkspaceProfilesDocument.ForUpdate(json) : WorkspaceProfilesDocument.FromJson(json);
        }

        var legacyJson = await fileOps.GetSettingAsync(
            SavedWorkspaceLayoutsDocument.SettingsKey,
            cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(legacyJson))
        {
            return new WorkspaceProfilesDocument();
        }

        if (!writing)
        {
            // A different window could have migrated or saved a profile while we waited.
            using var lease = await SettingsWriteLease.AcquireAsync(WorkspaceProfilesDocument.SettingsKey, cancellationToken).ConfigureAwait(false);
            return await LoadDocumentAsync(cancellationToken, writing: true).ConfigureAwait(false);
        }
        var migrated = WorkspaceProfilesDocument.FromLegacyLayouts(
            SavedWorkspaceLayoutsDocument.FromJson(legacyJson));
        await SaveDocumentAsync(fileOps, migrated, cancellationToken).ConfigureAwait(false);
        return migrated;
    }

    private async Task SaveDocumentAsync(
        WorkspaceProfilesDocument document,
        CancellationToken cancellationToken)
    {
        if (_fileOps() is not { } fileOps)
        {
            throw new InvalidOperationException("Settings service is required for workspace profiles.");
        }

        await SaveDocumentAsync(fileOps, document, cancellationToken).ConfigureAwait(false);
    }

    private static async Task SaveDocumentAsync(
        ISettingsBackend fileOps,
        WorkspaceProfilesDocument document,
        CancellationToken cancellationToken)
    {
        await fileOps.SetSettingAsync(
            WorkspaceProfilesDocument.SettingsKey,
            document.ToJson(),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A name for a new profile that no profile has, as names are stored: at most 80 characters, compared
    /// without regard to case. A taken name gets a number, for which room is made in a name at the limit.
    /// A profile whose name is taken is left out when the profiles are saved, so the name must be free.
    /// </summary>
    internal static string UniqueName(
        string? requested,
        IReadOnlyList<WorkspaceProfile> profiles)
    {
        const int Longest = 80;
        var baseName = WorkspaceProfilesDocument.NormalizeName(requested);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "Profile";
        }

        var used = profiles
            .Select(profile => WorkspaceProfilesDocument.NormalizeName(profile.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!used.Contains(baseName))
        {
            return baseName;
        }

        for (var index = 2; index < 10_000; index++)
        {
            var suffix = $" {index}";
            var room = Longest - suffix.Length;
            var head = baseName.Length <= room ? baseName : baseName[..room].TrimEnd();
            var candidate = WorkspaceProfilesDocument.NormalizeName(head + suffix);
            if (!used.Contains(candidate))
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("No free name was found for the profile. Give it another name.");
    }
}
