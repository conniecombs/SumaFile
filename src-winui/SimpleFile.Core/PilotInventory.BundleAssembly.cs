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
            byte[] Decode(byte[] priorBytes, byte[] patch, int length, CancellationToken token) =>
                PilotInstallation.DecodeForInstall(request.Install, request.Build, priorBytes, patch,
                    length, token, request.DecoderRuns.Add);

            try
            {
                FileStream? input = null;
                if (part.Codec != "br-v1")
                {
                    var basis = prior!._files.SingleOrDefault(f => f.Entry.Path == file.Path);
                    if (basis.File is null || basis.Entry.Length != part.BaseLength ||
                        basis.Entry.Sha256 != part.BaseSha256) throw Invalid();
                    input = basis.File;
                }
                var output = DecodeEntry(file, part, compressed, input, Decode, request.Token);
                return new MemoryStream(output, writable: false);
            }
            catch (Exception e) when (e is InvalidDataException or TimeoutException or IOException)
            {
                request.Token.ThrowIfCancellationRequested();
                throw new BundleUnavailable(e);
            }
        }
        WriteFiles(pending, selected, [], reused, Reconstruct, request);
    }

    // Decode one authenticated entry. Both the pilot and the offline
    // distribution rehearsal verify their own signed index and change set.
    internal static byte[] DecodeEntry(PilotInventoryEntry file, PilotChunk part, byte[] compressed,
        Stream? basis, PilotPatchSegments.Decoder decode, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (part.Path != file.Path || part.Length != compressed.Length || Hash(compressed) != part.Sha256 ||
            file.Length is <= 0 or > PilotPatchSegments.MaxFile) throw Invalid();
        int length = (int)file.Length;
        byte[] output;
        if (part.Codec == "br-v1")
        {
            if (part.BaseSha256 is not null || part.BaseLength != 0) throw Invalid();
            output = new byte[length];
            PilotPatchSegments.Expand(compressed, output);
        }
        else
        {
            if (basis is null || basis.Length != part.BaseLength || part.BaseSha256 is null) throw Invalid();
            if (part.Codec == PilotPatchSegments.Codec)
                output = PilotPatchSegments.Decode(basis, part.BaseSha256, compressed, length, decode, ct);
            else
            {
                if (part.Codec != "zstd-dict-v1" || part.BaseLength is <= 0 or > MaxInput ||
                    length > MaxInput || part.Length > MaxInput) throw Invalid();
                var bytes = new byte[(int)part.BaseLength];
                basis.Position = 0;
                basis.ReadExactly(bytes);
                if (Hash(bytes) != part.BaseSha256) throw Invalid();
                output = decode(bytes, compressed, length, ct);
            }
        }
        if (output.Length != length || Hash(output) != file.Sha256) throw Invalid();
        return output;
    }
}
