using System.Security.Cryptography;
using System.Text.Json;

namespace SumaFile.IntelligentAutoTagger;

internal sealed record ModelAsset(string FileName, long Size, string Digest, Uri Url);

internal sealed record ModelPack(string Name, int Side, ModelAsset Graph, ModelAsset Tokenizer)
{
    internal long TotalBytes => Graph.Size + Tokenizer.Size;
    internal string FolderName => $"SigLIP2-{Side}";
}

// The assembly's pinned registry is the only source of URLs, file names and expected hashes.
// Network requests are isolated from all inference and offline verification code.
internal static class ModelPacks
{
    internal static readonly IReadOnlyList<ModelPack> Available = ReadPins();

    private static ModelPack[] ReadPins()
    {
        using var stream = Options.Resource("models.json");
        using var document = JsonDocument.Parse(stream);
        var tokenizer = document.RootElement.GetProperty("tokenizer");
        return document.RootElement.GetProperty("models").EnumerateArray().Select(model =>
        {
            var repo = model.GetProperty("repository").GetString();
            var revision = model.GetProperty("revision").GetString();
            ModelAsset Asset(JsonElement element, string path)
            {
                var name = element.GetProperty("file").GetString()!;
                return new ModelAsset(name, element.GetProperty("size").GetInt64(),
                    element.GetProperty("sha256").GetString()!,
                    new Uri($"https://huggingface.co/{repo}/resolve/{revision}/{path}{name}"));
            }

            return new ModelPack(model.GetProperty("name").GetString()!, model.GetProperty("side").GetInt32(),
                Asset(model, "onnx/"), Asset(tokenizer, ""));
        }).ToArray();
    }

    internal static ModelPack Identify(string folder)
    {
        LocalImage.RequireLocal(folder);
        string graph = Path.Combine(folder, Available[0].Graph.FileName);
        LocalImage.RequireLocal(graph);
        long size = new FileInfo(graph).Length;
        return Available.SingleOrDefault(model => model.Graph.Size == size)
            ?? throw new InvalidDataException("Unknown SigLIP 2 model size.");
    }

    internal static async Task<FileStream> OpenVerifiedAsync(string folder, ModelAsset asset, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var stream = LocalImage.Open(Path.Combine(folder, asset.FileName), asset.Size);
        try
        {
            if (stream.Length != asset.Size || Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)) != asset.Digest)
                throw new InvalidDataException($"The local {asset.FileName} does not match the pinned SigLIP 2 pack.");
            stream.Position = 0;
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    internal static async Task VerifyAsync(string folder, ModelPack pack, CancellationToken ct)
    {
        using var graph = await OpenVerifiedAsync(folder, pack.Graph, ct);
        using var tokenizer = await OpenVerifiedAsync(folder, pack.Tokenizer, ct);
    }

    // Stage both files beside the final destination. Never overwrite a folder chosen by the user.
    internal static async Task<string> InstallAsync(HttpClient http, ModelPack pack, string parent,
        Action<long, long, string> report, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        LocalImage.RequireLocal(parent);
        var folder = Path.Combine(parent, pack.FolderName);
        if (Directory.Exists(folder))
        {
            report(0, pack.TotalBytes, "Verifying the existing pack");
            await VerifyAsync(folder, pack, ct);
            return folder;
        }
        if (File.Exists(folder)) throw new InvalidDataException("Choose a folder without a conflicting model file.");
        if (new DriveInfo(parent[..3]).AvailableFreeSpace < pack.TotalBytes)
            throw new InvalidDataException("There is insufficient free space for this model. Choose another local drive.");

        var stage = Path.Combine(parent, $".{pack.FolderName}-{Guid.NewGuid():N}.partial");
        Directory.CreateDirectory(stage);
        var created = new List<string>();
        try
        {
            long written = 0;
            var buffer = new byte[128 * 1024];
            foreach (var asset in new[] { pack.Tokenizer, pack.Graph })
            {
                ct.ThrowIfCancellationRequested();
                LocalImage.RequireLocal(stage);
                var path = Path.Combine(stage, asset.FileName);
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    64 * 1024, FileOptions.Asynchronous);
                created.Add(path);
                report(written, pack.TotalBytes, asset.FileName);
                using var response = await http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is long length && length != asset.Size)
                    throw new InvalidDataException($"Unexpected download size for {asset.FileName}.");
                await using var input = await response.Content.ReadAsStreamAsync(ct);
                long remaining = asset.Size;
                long lastReport = written;
                while (true)
                {
                    int count = await input.ReadAsync(buffer, ct);
                    if (count == 0) break;
                    if (count > remaining) throw new InvalidDataException($"Oversized download for {asset.FileName}.");
                    await output.WriteAsync(buffer.AsMemory(0, count), ct);
                    remaining -= count;
                    written += count;
                    if (written - lastReport >= 1024 * 1024 || remaining == 0)
                    {
                        report(written, pack.TotalBytes, asset.FileName);
                        lastReport = written;
                    }
                }
                if (remaining != 0) throw new InvalidDataException($"Incomplete download for {asset.FileName}.");
            }
            report(written, pack.TotalBytes, "Checking both SHA-256 hashes");
            await VerifyAsync(stage, pack, ct);
            ct.ThrowIfCancellationRequested();
            Directory.Move(stage, folder);
            return folder;
        }
        catch
        {
            // Only remove files created by this operation. A locked partial folder is never considered installed.
            try
            {
                LocalImage.RequireLocal(stage);
                foreach (var file in created) File.Delete(file);
                Directory.Delete(stage);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
            throw;
        }
    }
}
