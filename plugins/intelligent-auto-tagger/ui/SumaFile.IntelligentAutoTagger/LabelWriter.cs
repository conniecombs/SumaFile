using System.Security.Cryptography;
using SimpleFile.PluginSdk;

namespace SumaFile.IntelligentAutoTagger;

internal static class LabelWriter
{
    internal static async Task<int> AddAsync(IPluginLabels host, Selection[] selected, CancellationToken ct)
    {
        if (selected.Length == 0) return 0;
        var held = new List<FileStream>();
        try
        {
            var changes = new List<PluginLabelAddition>();
            foreach (var group in selected.GroupBy(s => s.Image.Path, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var image = group.First().Image;
                if (image.Digest == null || group.Any(s => s.Image != image || !image.Matches.Contains(s.Match)
                    || !s.Match.Label.Id.HasValue))
                    throw new InvalidDataException("Review expired. Run the command again.");
                // Keep a read handle until the host finishes to prevent writes, moves or substitution after rechecking.
                var file = LocalImage.Open(image.Path, LocalImage.MaxBytes);
                held.Add(file);
                var current = await SHA256.HashDataAsync(file, ct);
                if (!image.Digest.SequenceEqual(current))
                    throw new InvalidDataException("A selected image changed. Review the selection again.");
                var labels = group.Select(s => new PluginLabel(s.Match.Label.Id!.Value, s.Match.Label.Name))
                    .Distinct().ToArray();
                changes.Add(new PluginLabelAddition(image.Path, labels));
            }
            ct.ThrowIfCancellationRequested();
            return await host.AddLabelsAsync([.. changes], ct);
        }
        finally { foreach (var file in held) file.Dispose(); }
    }
}
