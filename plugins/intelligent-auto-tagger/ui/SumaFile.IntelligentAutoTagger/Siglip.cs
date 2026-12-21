using System.Runtime.InteropServices;
using Windows.AI.MachineLearning;

namespace SumaFile.IntelligentAutoTagger;

internal sealed record Batch(string Model, ImageResult[] Images)
{
    internal string Device { get; init; } = "cpu";
}

internal static class Siglip
{
    internal static async Task<Batch> AnalyzeAsync(Options options, string[] paths, Action<int> progress, CancellationToken ct)
    {
        await using var engine = new SiglipEngine();
        return await engine.AnalyzeAsync(options, paths, progress, ct);
    }
}

// One serialized Windows ML session per active plugin. A timer can release an idle
// session only when it owns the same gate used for loading, scoring and unloading.
internal sealed class SiglipEngine : IAsyncDisposable
{
    private const int Width = SiglipTokenizer.ContextLength;
    private const int BatchSize = 4;
    private const int IdleMs = 5 * 60 * 1000;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Timer _timer;
    private long _lastUse;
    private Runtime? _runtime;
    private bool _disposed;
    internal int LoadCount { get; private set; }

    internal SiglipEngine() => _timer = new Timer(_ => Expire(), null, Timeout.Infinite, Timeout.Infinite);

    private void Expire()
    {
        if (!_gate.Wait(0)) return; // AnalyzeAsync rearms the timer before releasing the gate.
        try
        {
            if (!_disposed && Environment.TickCount64 - _lastUse >= IdleMs) Release();
        }
        finally { _gate.Release(); }
    }

    private void Release()
    {
        var runtime = _runtime;
        _runtime = null;
        runtime?.Dispose();
    }

    internal async Task UnloadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { Release(); }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Dispose();
            Release();
        }
        finally { _gate.Release(); }
    }

    // Call off the UI thread. Cached native objects are never shared across parallel evaluations.
    internal async Task<Batch> AnalyzeAsync(Options options, string[] paths, Action<int> progress,
        CancellationToken ct, string? device = null)
    {
        ct.ThrowIfCancellationRequested();
        if (paths.Length is < 1 or > Options.MaxFiles)
            throw new InvalidDataException($"Select 1 to {Options.MaxFiles} images at a time.");
        bool directX = string.Equals(device, "directx", StringComparison.OrdinalIgnoreCase);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_runtime == null || !_runtime.Matches(options.Folder, directX))
            {
                Release();
                _runtime = await Runtime.LoadAsync(options.Folder, directX, ct);
                LoadCount++;
            }
            var runtime = _runtime;
            var tokens = Prompts(options, runtime.Tokenizer, ct);
            var results = new ImageResult[paths.Length];
            for (int start = 0; start < paths.Length; start += BatchSize)
            {
                var decoded = new List<(int Index, LocalImage Image)>();
                int end = Math.Min(paths.Length, start + BatchSize);
                for (int index = start; index < end; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    try { decoded.Add((index, await LocalImage.ReadAsync(paths[index], runtime.Pack.Side, ct))); }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        results[index] = new ImageResult(paths[index], [], null, null,
                            ex is InvalidDataException ? ex.Message : "Could not open or decode this image.");
                    }
                }
                if (decoded.Count > 0)
                {
                    var scores = runtime.Evaluate(tokens, options.Labels.Length, decoded, ct);
                    for (int i = 0; i < decoded.Count; i++)
                    {
                        var (index, image) = decoded[i];
                        var matches = options.Rank(scores.AsSpan(i * options.Labels.Length, options.Labels.Length));
                        results[index] = new ImageResult(paths[index], matches, image.Pixels, image.Digest, null);
                    }
                }
                progress(end);
            }
            string display = runtime.Device switch
            {
                "directx" => "DirectX session",
                "cpu-fallback" => "CPU fallback",
                _ => "CPU"
            };
            return new Batch($"{display} · {runtime.Pack.Name}", results) { Device = runtime.Device };
        }
        finally
        {
            if (!_disposed && _runtime != null)
            {
                _lastUse = Environment.TickCount64;
                _timer.Change(IdleMs, Timeout.Infinite);
            }
            _gate.Release();
        }
    }

    private static long[] Prompts(Options options, SiglipTokenizer tokenizer, CancellationToken ct)
    {
        // The pinned FixRes export uses right padding with zero through position 64 and no attention_mask.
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

    private sealed class Runtime : IDisposable
    {
        private readonly string _folder;
        private readonly bool _requestedDirectX;
        private readonly LearningModel _model;
        private LearningModelSession _session;
        private readonly long _graphTime;
        private readonly long _tokenizerTime;
        internal ModelPack Pack { get; }
        internal SiglipTokenizer Tokenizer { get; }
        internal string Device { get; private set; }

        private Runtime(string folder, ModelPack pack, SiglipTokenizer tokenizer, LearningModel model,
            bool directX, CancellationToken ct)
        {
            _folder = folder;
            _requestedDirectX = directX;
            Pack = pack;
            Tokenizer = tokenizer;
            _model = model;
            _graphTime = Timestamp(pack.Graph);
            _tokenizerTime = Timestamp(pack.Tokenizer);
            Device = directX ? "directx" : "cpu";
            try { _session = Create(directX); }
            catch (Exception ex) when (CanRetry(ex, ct))
            {
                Device = "cpu-fallback";
                _session = Create(false);
            }
        }

        private LearningModelSession Create(bool directX) => new(_model, new LearningModelDevice(directX
            ? LearningModelDeviceKind.DirectXHighPerformance : LearningModelDeviceKind.Cpu));

        // Windows ML may partition a DirectX session across devices. Do not promise that all
        // operators ran on the GPU. Retry unsupported sessions once on CPU, never cancellation.
        private bool CanRetry(Exception ex, CancellationToken ct) => Device == "directx" && !ct.IsCancellationRequested
            && ex is COMException or InvalidOperationException or ArgumentException or NotSupportedException or InvalidDataException;

        private long Timestamp(ModelAsset asset)
        {
            string path = Path.Combine(_folder, asset.FileName);
            LocalImage.RequireLocal(path);
            var file = new FileInfo(path);
            if (file.Length != asset.Size) throw new InvalidDataException($"Unexpected length for {asset.FileName}.");
            return file.LastWriteTimeUtc.Ticks;
        }

        // Reuse only already-verified in-memory data. Any fresh load always checks both hashes,
        // including when settings were changed outside the model manager.
        internal bool Matches(string folder, bool directX) =>
            directX == _requestedDirectX && string.Equals(_folder, folder, StringComparison.Ordinal)
            && _graphTime == Timestamp(Pack.Graph) && _tokenizerTime == Timestamp(Pack.Tokenizer);

        internal static async Task<Runtime> LoadAsync(string folder, bool directX, CancellationToken ct)
        {
            var pack = ModelPacks.Identify(folder);
            using var graph = await ModelPacks.OpenVerifiedAsync(folder, pack.Graph, ct);
            using var stream = await ModelPacks.OpenVerifiedAsync(folder, pack.Tokenizer, ct);
            var bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, ct);
            var tokenizer = new SiglipTokenizer(bytes);
            ct.ThrowIfCancellationRequested();
            // Keep both verified file handles open through native load and stamp capture.
            var model = LearningModel.LoadFromFilePath(graph.Name);
            try { return new Runtime(folder, pack, tokenizer, model, directX, ct); }
            catch { model.Dispose(); throw; }
        }

        internal float[] Evaluate(long[] tokens, int count, List<(int Index, LocalImage Image)> decoded, CancellationToken ct)
        {
            int side = Pack.Side;
            int stride = 3 * side * side;
            var input = new float[decoded.Count * stride];
            for (int i = 0; i < decoded.Count; i++) decoded[i].Image.WriteTensor(input.AsSpan(i * stride, stride));
            try { return Run(); }
            catch (Exception ex) when (CanRetry(ex, ct))
            {
                ct.ThrowIfCancellationRequested();
                var cpu = Create(false);
                _session.Dispose();
                _session = cpu;
                Device = "cpu-fallback";
                return Run();
            }

            float[] Run()
            {
                ct.ThrowIfCancellationRequested();
                var binding = new LearningModelBinding(_session);
                using var ids = TensorInt64Bit.CreateFromArray(new long[] { count, Width }, tokens);
                using var pixels = TensorFloat.CreateFromArray(new long[] { decoded.Count, 3, side, side }, input);
                binding.Bind("input_ids", ids);
                binding.Bind("pixel_values", pixels);
                var result = _session.Evaluate(binding, "");
                ct.ThrowIfCancellationRequested();
                if (!result.Succeeded) throw new InvalidDataException($"Windows ML evaluation failed ({result.ErrorStatus}).");
                using var tensor = (TensorFloat)result.Outputs["logits_per_image"];
                if (tensor.Shape.Count != 2 || tensor.Shape[0] != decoded.Count || tensor.Shape[1] != count)
                    throw new InvalidDataException("Unexpected SigLIP 2 output shape.");
                var scores = tensor.GetAsVectorView().ToArray();
                if (scores.Any(value => !float.IsFinite(value))) throw new InvalidDataException("Invalid Windows ML scores.");
                return scores;
            }
        }

        public void Dispose()
        {
            _session.Dispose();
            _model.Dispose();
        }
    }
}
