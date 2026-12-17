using System.Diagnostics;

namespace SimpleFile.Core;

/// <summary>Serialize read-modify-write settings across independent windows without holding a thread lock over await.</summary>
internal static class SettingsWriteLease
{
    public static async Task<FileStream> AcquireAsync(string key, CancellationToken token)
    {
        var root = Path.Combine(SumaFilePaths.DataDirectory, "locks");
        var watch = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await Task.Run(() =>
                {
                    Directory.CreateDirectory(root);
                    // The exclusive handle owns the lease. Leave the empty file in place.
                    // DeleteOnClose has a window where a concurrent open fails with ACCESS_DENIED
                    // while the old name is pending deletion, bypassing the sharing-violation retry.
                    return new FileStream(Path.Combine(root, key + ".lock"), FileMode.OpenOrCreate,
                        FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
                }, token).ConfigureAwait(false);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && watch.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(35, token).ConfigureAwait(false);
            }
        }
    }
}
