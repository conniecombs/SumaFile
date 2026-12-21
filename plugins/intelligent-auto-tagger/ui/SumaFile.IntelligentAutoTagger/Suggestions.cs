using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SimpleFile.PluginSdk;

[assembly: InternalsVisibleTo("IntelligentAutoTagger.Tests")]

namespace SumaFile.IntelligentAutoTagger;

internal sealed record Candidate(string Name, string Term, long? Id = null);
internal sealed record Match(Candidate Label, double Similarity);
internal sealed record ImageResult(string Path, Match[] Matches, byte[]? Pixels, byte[]? Digest, string? Error);
internal sealed record Selection(ImageResult Image, Match Match);

internal sealed record Options(string Folder, Candidate[] Labels, int Floor, int Limit)
{
    internal const int MaxFiles = 32;
    internal const int MaxLabels = 40;

    internal static Stream Resource(string name) =>
        typeof(Options).Assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException("Missing " + name);

    internal static async Task<Options> ReadAsync(IPluginSettings settings, CancellationToken ct)
    {
        using var stream = Resource("plugin.json");
        using var manifest = JsonDocument.Parse(stream);
        var defaults = manifest.RootElement.GetProperty("settings").EnumerateArray()
            .Where(item => item.TryGetProperty("default", out _))
            .ToDictionary(item => item.GetProperty("key").GetString()!, item => item.GetProperty("default").ToString());
        async Task<string> Get(string key) => await settings.GetAsync(key, ct) ?? defaults.GetValueOrDefault(key, "");
        var folder = (await Get("model")).Trim();
        if (folder.Length == 0)
            throw new InvalidDataException("Choose a SigLIP 2 folder in Settings → Plugins → Intelligent Auto-Tagger.");
        return new Options(folder, ParseLabels(await Get("labels")), Range(await Get("floor"), 0, 1000, "Minimum match score"),
            Range(await Get("limit"), 1, 5, "Suggestions per image"));
    }

    private static int Range(string value, int min, int max, string field) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= min && n <= max
            ? n : throw new InvalidDataException($"{field} must be between {min} and {max}.");

    internal static Candidate[] ParseLabels(string text)
    {
        if (text.Length > 6000) throw new InvalidDataException("Shorten the photo label list.");
        var result = new List<Candidate>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = entry.Split('=', StringSplitOptions.TrimEntries);
            if (parts.Length > 2 || parts.Any(s => s.Length is < 1 or > 72 || s.Any(char.IsControl)
                || s.Contains('<') || s.Contains('>')))
                throw new InvalidDataException("Use Label or Label=search term with up to 72 characters per field.");
            if (!names.Add(parts[0])) throw new InvalidDataException("Each photo label must have a unique name.");
            result.Add(new Candidate(parts[0], parts[^1]));
        }
        if (result.Count is < 1 or > MaxLabels) throw new InvalidDataException($"Choose 1 to {MaxLabels} photo labels.");
        return [.. result];
    }

    // Exact spelling from the host must travel back with its ID. Ambiguous pairs stay preview-only.
    internal Options Bind(IEnumerable<(long Id, string Name)> catalog)
    {
        var byName = catalog.ToLookup(pair => pair.Name, StringComparer.OrdinalIgnoreCase);
        return this with
        {
            Labels = Labels.Select(label =>
            {
                var matches = byName[label.Name].Take(2).ToArray();
                return matches.Length == 1 ? label with { Id = matches[0].Id, Name = matches[0].Name }
                    : label with { Id = null };
            }).ToArray()
        };
    }

    internal Match[] Rank(ReadOnlySpan<float> logits)
    {
        if (logits.Length != Labels.Length) throw new InvalidDataException("Unexpected SigLIP 2 output size.");
        var scores = new List<Match>();
        for (int i = 0; i < Labels.Length; ++i)
        {
            if (!float.IsFinite(logits[i])) continue;
            // The graph has already applied the learned scale and bias. Each label scores independently.
            double score = 1d / (1d + Math.Exp(-logits[i]));
            if (score >= Floor / 1000d) scores.Add(new Match(Labels[i], score));
        }
        return scores.OrderByDescending(m => m.Similarity).ThenBy(m => m.Label.Name, StringComparer.Ordinal)
            .Take(Limit).ToArray();
    }
}
