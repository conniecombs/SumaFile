using System.Security.Cryptography;
using System.Text.Json;
using Windows.AI.MachineLearning;

namespace SumaFile.IntelligentAutoTagger;

internal sealed record Batch(string Model, ImageResult[] Images);

internal static class Siglip
{
    private const int Width = 64;
    private const int BatchSize = 4;

    private static async Task<FileStream> VerifiedAsync(string folder, JsonElement spec, CancellationToken ct)
    {
        var file = spec.GetProperty("file").GetString()!;
        long size = spec.GetProperty("size").GetInt64();
        var stream = LocalImage.Open(Path.Combine(folder, file), size);
        try
        {
            if (stream.Length != size ||
                Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)) != spec.GetProperty("sha256").GetString())
                throw new InvalidDataException($"The local {file} does not match the pinned SigLIP 2 pack.");
            stream.Position = 0;
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static async Task<long[]> PromptsAsync(Options options, JsonElement spec, CancellationToken ct)
    {
        using var stream = await VerifiedAsync(options.Folder, spec, ct);
        var bytes = new byte[stream.Length];
        await stream.ReadExactlyAsync(bytes, ct);
        var tokenizer = new SiglipTokenizer(bytes);
        // This FixRes export uses right padding with zero through position 64. It has no attention_mask input.
        var tokens = new long[options.Labels.Length * Width];
        for (int i = 0; i < options.Labels.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var row = tokenizer.Encode($"This is a photo of {options.Labels[i].Term}.");
            if (row.Length is < 1 or > Width || row[^1] != 1) throw new InvalidDataException("Invalid SigLIP 2 prompt.");
            row.CopyTo(tokens, i * Width);
        }
        return tokens;
    }

    // Run off the UI thread. The combined graph encodes all prompts once per small group of images.
    internal static async Task<Batch> AnalyzeAsync(Options options, string[] paths, Action<int> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (paths.Length is < 1 or > Options.MaxFiles)
            throw new InvalidDataException($"Select 1 to {Options.MaxFiles} images at a time.");
        using var pins = Options.Resource("models.json");
        using var doc = JsonDocument.Parse(pins);
        var pack = doc.RootElement;
        LocalImage.RequireLocal(options.Folder);
        var graph = Path.Combine(options.Folder, "model_quantized.onnx");
        LocalImage.RequireLocal(graph);
        long size = new FileInfo(graph).Length;
        var spec = pack.GetProperty("models").EnumerateArray().SingleOrDefault(m => m.GetProperty("size").GetInt64() == size);
        if (spec.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Unknown SigLIP 2 model size.");
        int side = spec.GetProperty("side").GetInt32();
        using var modelStream = await VerifiedAsync(options.Folder, spec, ct);
        var tokens = await PromptsAsync(options, pack.GetProperty("tokenizer"), ct);
        ct.ThrowIfCancellationRequested();
        // Keep a read handle open over the verified file during the native model load.
        using var model = LearningModel.LoadFromFilePath(modelStream.Name);
        using var session = new LearningModelSession(model, new LearningModelDevice(LearningModelDeviceKind.Cpu));
        using var ids = TensorInt64Bit.CreateFromArray([options.Labels.Length, Width], tokens);
        var results = new ImageResult[paths.Length];
        for (int start = 0; start < paths.Length; start += BatchSize)
        {
            var decoded = new List<(int Index, LocalImage Image)>();
            int end = Math.Min(paths.Length, start + BatchSize);
            for (int index = start; index < end; index++)
            {
                ct.ThrowIfCancellationRequested();
                try { decoded.Add((index, await LocalImage.ReadAsync(paths[index], side, ct))); }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    results[index] = new ImageResult(paths[index], [], null, null,
                        ex is InvalidDataException ? ex.Message : "Could not open or decode this image.");
                }
            }
            if (decoded.Count > 0) Score(options, paths, session, ids, side, decoded, results, ct);
            progress(end);
        }
        return new Batch(spec.GetProperty("name").GetString()!, results);
    }

    private static void Score(Options options, string[] paths, LearningModelSession session, TensorInt64Bit ids, int side,
        List<(int Index, LocalImage Image)> decoded, ImageResult[] results, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var binding = new LearningModelBinding(session);
        int n = decoded.Count;
        int stride = 3 * side * side;
        var input = new float[n * stride];
        for (int i = 0; i < n; i++) decoded[i].Image.WriteTensor(input.AsSpan(i * stride, stride));
        using var pixels = TensorFloat.CreateFromArray([n, 3, side, side], input);
        binding.Bind("input_ids", ids);
        binding.Bind("pixel_values", pixels);
        var result = session.Evaluate(binding, "");
        ct.ThrowIfCancellationRequested();
        if (!result.Succeeded) throw new InvalidDataException($"Windows ML evaluation failed ({result.ErrorStatus}).");
        using var tensor = (TensorFloat)result.Outputs["logits_per_image"];
        int count = options.Labels.Length;
        if (tensor.Shape.Count != 2 || tensor.Shape[0] != n || tensor.Shape[1] != count)
            throw new InvalidDataException("Unexpected SigLIP 2 output shape.");
        var scores = tensor.GetAsVectorView().ToArray();
        for (int i = 0; i < n; i++)
        {
            var (index, image) = decoded[i];
            var matches = options.Rank(scores.AsSpan(i * count, count));
            results[index] = new ImageResult(paths[index], matches, image.Pixels, image.Digest, null);
        }
    }
}
