using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SimpleFile.Core;

namespace SimpleFile.Tests;

// Create each output directory once and hold it against rename. Never
// accept an existing directory, replace a file or follow a reparse point.
internal sealed class ReconstructionTree : IDisposable
{
    private readonly Dictionary<string, IDisposable> _folders = new(StringComparer.Ordinal);
    private readonly string _root;

    internal ReconstructionTree(string run, int number)
    {
        _root = Path.Combine(run, $"tree-{number}");
        Create(_root);
    }

    internal void Write(ReleaseDeltaMeasurements.Entry file, byte[] bytes)
    {
        if (file.Bytes != bytes.LongLength || Convert.ToHexStringLower(SHA256.HashData(bytes)) != file.Sha256)
            throw new InvalidDataException("Reconstructed content differs from the candidate.");
        var parts = file.Path.Split('/');
        if (parts.Any(p => !AdvancedRename.IsValidFileName(p)))
            throw new InvalidDataException("Unsafe output path.");
        var folder = _root;
        foreach (var part in parts[..^1])
        {
            folder = Path.Combine(folder, part);
            if (!_folders.ContainsKey(folder)) Create(folder);
        }
        using var output = FileRevision.CreateReport(Path.Combine(folder, parts[^1]));
        output.Write(bytes);
        output.Flush(flushToDisk: true);
    }

    private void Create(string folder)
    {
        if (!CreateDirectoryW(NativePath.VerbatimForm(folder), 0))
            throw new IOException("Cannot create a fresh reconstruction folder.");
        _folders.Add(folder, PilotInventory.PinFolder(folder));
    }

    public void Dispose()
    {
        foreach (var handle in _folders.Values) handle.Dispose();
        _folders.Clear();
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr attributes);
}
