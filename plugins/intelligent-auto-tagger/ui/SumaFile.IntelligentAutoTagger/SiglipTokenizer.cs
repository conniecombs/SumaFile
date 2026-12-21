using System.Text;
using System.Text.Json;

namespace SumaFile.IntelligentAutoTagger;

/// <summary>Gemma BPE with SigLIP 2 normalization for the verified tokenizer.json.</summary>
internal sealed class SiglipTokenizer
{
    internal const int ContextLength = 64;
    private const int End = 1;
    private readonly Dictionary<Rune, int> _symbols = new();
    private readonly int[] _bytes = new int[256];
    private readonly ILookup<char, (string Text, int Id)> _added;
    private readonly Dictionary<(int Left, int Right), (int Rank, int Id)> _rules;
    private readonly int _maxTokenLength;

    internal SiglipTokenizer(byte[] tokenizerJson)
    {
        // The pinned file puts the vocabulary before the 580k merge pairs. Stream
        // those pairs so the entire JSON tree never has to coexist with the model.
        var reader = new Utf8JsonReader(tokenizerJson);
        Seek(ref reader, "added_tokens"u8, 1);
        using var added = JsonDocument.ParseValue(ref reader);
        _added = added.RootElement.EnumerateArray()
            .Select(token => (Text: token.GetProperty("content").GetString()!, Id: token.GetProperty("id").GetInt32()))
            .OrderByDescending(token => token.Text.Length)
            .ToLookup(token => token.Text[0]);

        Seek(ref reader, "model"u8, 1);
        Seek(ref reader, "vocab"u8, 2);
        var vocab = JsonSerializer.Deserialize<Dictionary<string, int>>(ref reader)
            ?? throw new InvalidDataException("Missing SigLIP 2 vocabulary.");
        if (vocab.GetValueOrDefault("<pad>", -1) != 0 || vocab.GetValueOrDefault("<eos>", -1) != End)
            throw new InvalidDataException("Unexpected SigLIP 2 special tokens.");
        foreach (var (text, id) in vocab)
        {
            _maxTokenLength = Math.Max(_maxTokenLength, text.Length);
            if (Rune.TryGetRuneAt(text, 0, out var rune) && text.Length == rune.Utf16SequenceLength)
                _symbols.Add(rune, id);
        }
        // The byte slot for a horizontal tab is stored as a literal tab.
        for (int i = 0; i < _bytes.Length; i++)
            _bytes[i] = vocab[i == '\t' ? "\t" : $"<0x{i:X2}>"];

        Seek(ref reader, "merges"u8, 2);
        _rules = new(580_604);
        var ids = vocab.GetAlternateLookup<ReadOnlySpan<char>>();
        Span<char> pair = stackalloc char[_maxTokenLength];
        while (reader.Read() && reader.TokenType == JsonTokenType.StartArray)
        {
            reader.Read();
            int split = reader.CopyString(pair);
            reader.Read();
            int length = split + reader.CopyString(pair[split..]);
            int left = ids[pair[..split]], right = ids[pair[split..length]];
            _rules.Add((left, right), (_rules.Count, ids[pair[..length]]));
            if (!reader.Read() || reader.TokenType != JsonTokenType.EndArray)
                throw new InvalidDataException("Invalid SigLIP 2 merge pair.");
        }
        if (_rules.Count == 0 || reader.TokenType != JsonTokenType.EndArray)
            throw new InvalidDataException("Invalid SigLIP 2 merge table.");
    }

    private static void Seek(ref Utf8JsonReader reader, ReadOnlySpan<byte> key, int depth)
    {
        while (reader.Read())
            if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == depth
                && reader.ValueTextEquals(key) && reader.Read()) return;
        throw new InvalidDataException("Missing SigLIP 2 tokenizer field " + Encoding.UTF8.GetString(key) + ".");
    }

    /// <summary>Emits one EOS and no BOS. The batch pads on the right to 64 positions.</summary>
    internal long[] Encode(string text)
    {
        if (text.Length > (ContextLength - 1) * _maxTokenLength) throw TooLong();
        var output = new List<long>(ContextLength);
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            // Added tokens match the original text, longest first, before normalization.
            foreach (var token in _added[text[i]])
            {
                if (!text.AsSpan(i).StartsWith(token.Text, StringComparison.Ordinal)) continue;
                Append(text.AsSpan(start, i - start), output);
                output.Add(token.Id);
                start = i + token.Text.Length;
                i = start - 1;
                break;
            }
        }
        Append(text.AsSpan(start), output);
        if (output.Count >= ContextLength) throw TooLong();
        output.Add(End);
        return output.ToArray();
    }

    private static InvalidDataException TooLong() => new("A SigLIP 2 prompt exceeds 64 tokens including the end token.");

    private void Append(ReadOnlySpan<char> text, List<long> output)
    {
        if (text.IsEmpty) return;
        // SigLIP 2 lowercases and marks spaces, preserving punctuation and
        // repeated whitespace. U+0130 expands to a lowercase i and combining dot.
        var ids = new List<int>(text.Length);
        Span<byte> bytes = stackalloc byte[4];
        foreach (var original in text.EnumerateRunes())
        {
            var rune = original.Value switch
            {
                ' ' => new Rune('▁'),
                '\u0130' => new Rune('i'),
                _ => Rune.ToLowerInvariant(original)
            };
            if (_symbols.TryGetValue(rune, out int id)) ids.Add(id);
            else
            {
                int length = rune.EncodeToUtf8(bytes);
                foreach (byte b in bytes[..length]) ids.Add(_bytes[b]);
            }
            if (original.Value == '\u0130') ids.Add(_symbols[new Rune('\u0307')]);
        }

        // Photo prompts are short. Resolve the lowest-ranked pair, leftmost on ties.
        while (ids.Count > 1)
        {
            int index = -1, rank = int.MaxValue, merged = 0;
            for (int i = 0; i < ids.Count - 1; i++)
            {
                if (_rules.TryGetValue((ids[i], ids[i + 1]), out var rule) && rule.Rank < rank)
                    (index, rank, merged) = (i, rule.Rank, rule.Id);
            }
            if (index < 0) break;
            ids[index] = merged;
            ids.RemoveAt(index + 1);
        }
        foreach (int id in ids) output.Add(id);
    }
}
