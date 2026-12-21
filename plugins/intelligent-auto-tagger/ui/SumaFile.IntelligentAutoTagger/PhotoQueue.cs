using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SimpleFile.PluginSdk;

namespace SumaFile.IntelligentAutoTagger;

internal sealed record PhotoQueue(string[] Paths, string Signature)
{
    // Include deterministic order, file identities and label definitions. No image or path list is persisted.
    public static PhotoQueue Scan(string root, Options options, bool automatic, CancellationToken ct, string? modelDigest = null)
    {
        ct.ThrowIfCancellationRequested();
        LocalImage.RequireLocal(root);
        var files = new List<FileInfo>();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        const FileAttributes skip = FileAttributes.Offline | FileAttributes.ReparsePoint | (FileAttributes)0x440000;
        while (pending.TryPop(out var folder))
        {
            ct.ThrowIfCancellationRequested();
            LocalImage.RequireLocal(folder.FullName);
            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if ((entry.Attributes & skip) != 0) continue;
                if (options.Recursive && entry is DirectoryInfo child) pending.Push(child);
                if (entry is FileInfo file && file.Extension.ToLowerInvariant() is
                    ".jpg" or ".jpeg" or ".png" or ".bmp" or ".tif" or ".tiff") files.Add(file);
            }
        }
        files.Sort((a, b) => string.CompareOrdinal(a.FullName, b.FullName));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Serialize the policy explicitly. Internal option properties would be omitted by default JSON reflection.
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 2, root, automatic, modelDigest, options.Folder, options.Labels, options.Floor, options.Limit,
            options.Vocabulary, options.Recursive, options.AllowAutomatic, options.AutoFloor, options.Margin, options.Device
        }));
        var paths = new string[files.Count];
        for (int i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var file = files[i];
            paths[i] = file.FullName;
            hash.AppendData(Encoding.UTF8.GetBytes(file.FullName));
            hash.AppendData(new byte[] { 0 });
            hash.AppendData(BitConverter.GetBytes(file.Length));
            hash.AppendData(BitConverter.GetBytes(file.LastWriteTimeUtc.Ticks));
        }
        return new PhotoQueue(paths, Convert.ToHexString(hash.GetHashAndReset()));
    }
}

internal sealed record RunBookmark(string Signature, int Next, bool Automatic, int Updated, int Errors)
{
    internal static string Key(string folder) =>
        "run-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder)))[..40];

    internal static async Task<RunBookmark?> ReadAsync(IPluginSettings settings, string key, CancellationToken ct)
    {
        var json = await settings.GetAsync(key, ct);
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<RunBookmark>(json); }
        catch (JsonException) { throw new InvalidDataException("Unreadable checkpoint. Start a new folder run."); }
    }

    internal void Check(PhotoQueue queue)
    {
        if (Signature != queue.Signature || Next < 0 || Next > queue.Paths.Length ||
            Updated < 0 || Updated > Next || Errors < 0 || Errors > Next)
            throw new InvalidDataException("The folder, labels, settings or checkpoint changed. Start a new folder run.");
    }

    // Never advance past a group whose edit has an unknown outcome. A retry is additive and idempotent.
    internal Task SaveAsync(IPluginSettings settings, string key, bool finished) =>
        settings.SetAsync(key, finished ? "" : JsonSerializer.Serialize(this), CancellationToken.None);
}

internal static class AutomaticLabels
{
    public static Options Scoring(Options options)
    {
        if (!options.AllowAutomatic) throw new InvalidDataException("Enable automatic tagging commands in plugin settings first.");
        if (!options.Labels.Any(label => label.Id.HasValue))
            throw new InvalidDataException("Create a matching label in Manage labels before automatic tagging.");
        // Compute the runner-up even when review shows only one label or hides low scores.
        return options with { Floor = 0, Limit = 2 };
    }

    public static Selection[] Select(Options options, Batch batch)
    {
        if (!options.AllowAutomatic) throw new InvalidOperationException("Automatic tagging is off.");
        var result = new List<Selection>();
        foreach (var photo in batch.Images)
        {
            if (photo.Error != null || photo.Matches.Length == 0) continue;
            var first = photo.Matches[0];
            if (!first.Label.Id.HasValue || !double.IsFinite(first.Similarity) || first.Similarity < options.AutoFloor / 1000d)
                continue;
            double next = photo.Matches.Length > 1 ? photo.Matches[1].Similarity : 0;
            if (double.IsFinite(next) && first.Similarity > next && first.Similarity - next >= options.Margin / 1000d)
                result.Add(new Selection(photo, first));
        }
        return [.. result];
    }
}
