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
    internal string Vocabulary { get; init; } = "configured";
    internal bool Recursive { get; init; }
    internal bool AllowAutomatic { get; init; }
    internal int AutoFloor { get; init; } = 100;
    internal int Margin { get; init; } = 10;
    internal string Device { get; init; } = "cpu";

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
        var vocabulary = await Get("vocabulary");
        if (vocabulary is not ("configured" or "library" or "both"))
            throw new InvalidDataException("Choose configured, library or both for the label source.");
        return new Options(folder, vocabulary == "library" ? [] : ParseLabels(await Get("labels")),
            Range(await Get("floor"), 0, 1000, "Minimum match score"),
            Range(await Get("limit"), 1, 5, "Suggestions per image"))
        {
            Vocabulary = vocabulary,
            Recursive = await Get("recursive") == "true",
            AllowAutomatic = await Get("automatic") == "true",
            AutoFloor = Range(await Get("autoFloor"), 1, 1000, "Automatic score"),
            Margin = Range(await Get("margin"), 0, 1000, "Minimum lead"),
            Device = await Get("device") == "directx" ? "directx" : "cpu"
        };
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
            if (parts.Length > 2 || !Valid(parts[0]) || parts[0].Contains('|'))
                throw new InvalidDataException("Use Label or Label=term|synonym. Label names must be 1–72 characters.");
            var terms = parts[^1].Split('|', StringSplitOptions.TrimEntries);
            if (terms.Length > 5 || terms.Any(term => !Valid(term)))
                throw new InvalidDataException("Supply 1–5 non-empty search terms per label, up to 72 characters each.");
            if (!names.Add(parts[0])) throw new InvalidDataException("Each photo label must have a unique name.");
            foreach (var term in terms.Distinct(StringComparer.OrdinalIgnoreCase)) result.Add(new Candidate(parts[0], term));
        }
        if (names.Count is < 1 or > MaxLabels || result.Count > 80)
            throw new InvalidDataException("Choose 1–40 photo labels with up to 80 search terms overall.");
        return [.. result];
    }

    private static bool Valid(string text) =>
        text.Length is > 0 and <= 72 && !text.Any(char.IsControl) && !text.Contains('<') && !text.Contains('>');

    // Exact spelling from the host must travel back with its ID. Ambiguous pairs stay preview-only.
    internal Options Bind(IEnumerable<(long Id, string Name)> catalog)
    {
        var byName = catalog.ToLookup(pair => pair.Name, StringComparer.OrdinalIgnoreCase);
        List<Candidate> candidates = [.. Labels];
        if (Vocabulary is "both" or "library")
        {
            var names = Labels.Select(label => label.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var group in byName.OrderBy(group => group.Key, StringComparer.Ordinal))
            {
                if (group.Count() != 1 || !Valid(group.Key) || !names.Add(group.Key)) continue;
                candidates.Add(new Candidate(group.Key, group.Key));
            }
            if (names.Count > MaxLabels || candidates.Count > 80)
                throw new InvalidDataException("Too many library labels. Choose configured and list up to 40 categories or 80 terms.");
            if (names.Count == 0) throw new InvalidDataException("Create labels in Manage labels before using library mode.");
        }
        return this with
        {
            Labels = candidates.Select(label =>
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
        // Synonyms vote for one category. Their count never inflates the score.
        return scores.GroupBy(m => m.Label.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.MaxBy(match => match.Similarity)!)
            .OrderByDescending(m => m.Similarity).ThenBy(m => m.Label.Name, StringComparer.Ordinal)
            .Take(Limit).ToArray();
    }
}
