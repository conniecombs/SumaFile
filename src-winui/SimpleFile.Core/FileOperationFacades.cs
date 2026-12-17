namespace SimpleFile.Core;

public interface ISettingsBackend
{
    Task<string?> GetSettingAsync(string key, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, string?>> GetSettingsAsync(IReadOnlyList<string> keys, CancellationToken ct = default);
    Task SetSettingAsync(string key, string value, CancellationToken ct = default);
}

internal interface IAtomicSettingsBackend : ISettingsBackend
{
    /// <summary>Apply the whole batch if the optional snapshot still matches. Null removes a key.</summary>
    Task<bool> TryUpdateSettingsAsync(IReadOnlyDictionary<string, string?> expected,
        IReadOnlyDictionary<string, string?> changes, CancellationToken ct);
}
