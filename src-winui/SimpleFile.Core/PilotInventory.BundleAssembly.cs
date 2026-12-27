using System.Buffers;
using System.IO.Compression;

namespace SimpleFile.Core;

internal sealed partial class PilotInventory
{
    // Authenticate the exact change set before opening or fetching any body.
    private static Dictionary<PilotInventoryEntry, FileStream> CheckEntries(
        PilotBundle plan, PilotInventoryEntry[] selected, PilotInventory? prior)
    {
        var reused = ReusableFiles(plan.Base is null ? null : prior, selected);
        var changed = selected.Where(e => !reused.ContainsKey(e)).Select(e => e.Path).Order(StringComparer.Ordinal);
        if (!changed.SequenceEqual(plan.Entries.Select(e => e.Path))) throw Invalid();
        return reused;
    }

    // Both local and feed delivery use the same bounded, verified decoder.
    // Only the caller may publish, after its source-specific freshness checks.
    private static void Assemble(PendingGeneration pending, PilotBundle plan, BundleRequest request, Stream? body,
        PilotInventoryEntry[] selected, PilotInventory? prior, Dictionary<PilotInventoryEntry, FileStream> reused)
    {
        Stream Reconstruct(PilotInventoryEntry file)
        {
            var index = Array.FindIndex(plan.Entries, e => e.Path == file.Path);
            var part = plan.Entries[index];
            request.Token.ThrowIfCancellationRequested();
            var compressed = new byte[part.Length];
            body!.Position = plan.Entries.Take(index).Sum(p => (long)p.Length);
            body.ReadExactly(compressed);
            if (Hash(compressed) != part.Sha256) throw new BundleUnavailable();
            byte[] output;
            if (part.Codec == "br-v1")
            {
                output = new byte[(int)file.Length];
                using var decoder = new BrotliDecoder();
                if (decoder.Decompress(compressed, output, out var consumed, out var written) != OperationStatus.Done ||
                    consumed != compressed.Length || written != output.Length) throw new BundleUnavailable();
            }
            else
            {
                var basis = prior!._files.SingleOrDefault(f => f.Entry.Path == file.Path);
                if (basis.File is null || basis.Entry.Length != part.BaseLength ||
                    basis.Entry.Sha256 != part.BaseSha256) throw new BundleUnavailable();
                var bytes = new byte[(int)part.BaseLength];
                basis.File.Position = 0;
                basis.File.ReadExactly(bytes);
                if (Hash(bytes) != part.BaseSha256) throw new BundleUnavailable();
                try
                {
                    output = PilotInstallation.DecodeForInstall(request.Install, request.Build, bytes, compressed, (int)file.Length,
                        request.Token, request.DecoderRuns.Add);
                }
                catch (Exception e) when (e is InvalidDataException or TimeoutException or IOException)
                {
                    request.Token.ThrowIfCancellationRequested();
                    throw new BundleUnavailable(e);
                }
            }
            if (output.LongLength != file.Length || Hash(output) != file.Sha256) throw new BundleUnavailable();
            return new MemoryStream(output, writable: false);
        }
        WriteFiles(pending, selected, [], reused, Reconstruct, request);
    }
}
