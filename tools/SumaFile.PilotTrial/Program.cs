using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

// Standalone fixture probe. No application startup, profile discovery, database
// connections or plugin loading. The parent owns inventory verification and exit proof.
internal static class Program
{
    private const string App = "SumaFile.PilotTrial";
    private const string Host = App + ".exe";
    private const int MaxRequest = 8192;
    private const int MaxSnapshot = 16384;
    private static readonly JsonSerializerOptions Strict = new()
    {
        MaxDepth = 2, AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private sealed record Request(int Version, string Transaction, string Nonce, string Generation,
        string Root, string Snapshot, string ProfileDigest, string ExecutableDigest, string Mode);

    private sealed record Snapshot(int Version, string ProfileId, int MinTicketVersion, int MaxTicketVersion, int CatalogVersion,
        int WorkspaceVersion, int CommandLayoutVersion, long CatalogWatermark, long ReceiptWatermark,
        string StateDigest, string AcceptedSet)
    {
        // The parent checks every ticket individually, including any mixed
        // layouts between these bounds. A pending v6 choice is never eligible.
        private bool KnownTickets => (Version, MaxTicketVersion) switch
        {
            (2, 0) => MinTicketVersion == 0 && CatalogVersion == 1 && CatalogWatermark == 0,
            (2, 4 or 5) => MinTicketVersion is 4 or 5 && MinTicketVersion <= MaxTicketVersion && ReceiptWatermark > 0,
            // Every job in these profiles has acceptance, receipt and ACK.
            (3, 7 or 8) or (4, 9) or (5, 10) or (6, 11) =>
                MinTicketVersion is 4 or 5 or >= 7 && Settled,
            // A preservation ledger requires at least one plain copy.
            (7, 4 or 5 or >= 7 and <= 11) => MinTicketVersion is 4 or 5 && Settled,
            _ => false,
        };

        private bool Settled => MinTicketVersion <= MaxTicketVersion && ReceiptWatermark >= 2 &&
            ReceiptWatermark < CatalogWatermark && CatalogWatermark % 3 == 0;

        internal bool Compatible => KnownTickets &&
            (Version == 7 ? CatalogVersion is >= 5 and <= 8 : CatalogVersion is >= 1 and <= 4)
            && WorkspaceVersion == 1 && CommandLayoutVersion == 2
            && CatalogWatermark >= ReceiptWatermark && ReceiptWatermark >= 0
            && StateDigest.Length == 64 && StateDigest.All(char.IsAsciiHexDigitLower)
            && AcceptedSet.Length == 64 && AcceptedSet.All(char.IsAsciiHexDigitLower)
            && ProfileId.Length is > 0 and <= 128 && char.IsAsciiLetterOrDigit(ProfileId[0])
            && ProfileId.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
    }

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length != 0 || !Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
            using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            const int tokenElevation = 20;
            if (!GetTokenInformation(identity.AccessToken, tokenElevation, out var elevated, sizeof(uint),
                out var size) || size != sizeof(uint) || elevated != 0) return 2;

            var request = ReadRequest();
            using var files = new TrialFiles();
            var shadowPath = files.PinDirectories(request);
            using var host = files.OpenCandidate(request.Root);
            var executableDigest = Convert.ToHexStringLower(SHA256.HashData(host));
            if (executableDigest != request.ExecutableDigest) return 2;

            using var shadow = files.OpenFile(shadowPath);
            if (shadow.Length is <= 0 or > MaxSnapshot) return 2;
            var bytes = new byte[(int)shadow.Length];
            shadow.ReadExactly(bytes);
            var profileDigest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (profileDigest != request.ProfileDigest) return 2;
            var snapshot = JsonSerializer.Deserialize<Snapshot>(bytes, Strict) ?? throw new InvalidDataException();
            if (request.Mode == "timeout")
            {
                // The parent normally ends this test child at its much shorter deadline.
                Thread.Sleep(TimeSpan.FromSeconds(30));
                return 1;
            }

            using var process = Process.GetCurrentProcess();
            var healthy = snapshot.Compatible && request.Mode == "normal";
            var report = JsonSerializer.SerializeToUtf8Bytes(new
            {
                request.Version, request.Transaction, request.Nonce, request.Generation,
                ProfileDigest = profileDigest, ExecutableDigest = executableDigest,
                Pid = process.Id, Created = process.StartTime.ToFileTimeUtc(),
                ReadOnly = true, snapshot.Compatible, Healthy = healthy,
            });
            using var output = Console.OpenStandardOutput();
            output.Write(report);
            output.WriteByte((byte)'\n');
            return healthy ? 0 : 1;
        }
        catch (Exception)
        {
            // A malformed, untrusted or interrupted probe produces no valid health report.
            return 2;
        }
    }

    private static Request ReadRequest()
    {
        // Exactly one UTF-8 line followed by EOF. Bound allocation before reading any JSON.
        using var input = Console.OpenStandardInput();
        var buffer = new byte[MaxRequest + 1];
        var length = input.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        if (length is < 2 or > MaxRequest || buffer[length - 1] != '\n') throw new InvalidDataException();
        var line = buffer.AsSpan(0, length - (buffer[length - 2] == '\r' ? 2 : 1));
        if (line.ContainsAny((byte)'\r', (byte)'\n')) throw new InvalidDataException();
        var request = JsonSerializer.Deserialize<Request>(line, Strict) ?? throw new InvalidDataException();
        if (request.Version != 1 || request.Mode is not ("normal" or "fail" or "timeout")
            || !Guid.TryParseExact(request.Transaction, "N", out var id) || id == Guid.Empty
            || request.Transaction != id.ToString("N") || !Digest(request.Nonce) || !Digest(request.Generation)
            || !Digest(request.ProfileDigest) || !Digest(request.ExecutableDigest)) throw new InvalidDataException();
        return request;

        static bool Digest(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitLower);
    }

    // Hold the candidate, shadow and their ancestors through reporting. Open existing
    // entries directly and check their names and attributes on those same handles.
    private sealed class TrialFiles : IDisposable
    {
        private readonly List<SafeFileHandle> _pins = [];

        internal string PinDirectories(Request request)
        {
            var root = request.Root;
            if (root.Length < 3 || !char.IsAsciiLetter(root[0]) || root[1..3] != @":\"
                || root != Path.GetFullPath(root) || new DriveInfo(root[..3]).DriveType != DriveType.Fixed
                || !Same(root, Environment.CurrentDirectory)
                || !Same(root, Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))
                || !Same(Path.Combine(root, Host), Environment.ProcessPath)
                || !Same(Path.Combine(root, App + ".dll"), typeof(Program).Assembly.Location))
                throw new InvalidDataException();

            var install = Directory.GetParent(root)?.Parent ?? throw new InvalidDataException();
            var shadows = Path.Combine(install.FullName, "shadows");
            var snapshot = Path.Combine(shadows, request.Transaction + ".json");
            if (install.Name != "pilot-install"
                || !Same(root, Path.Combine(install.FullName, "generations", request.Generation))
                || !Same(request.Snapshot, snapshot))
                throw new InvalidDataException();

            var path = root[..3];
            foreach (var name in root[3..].Split('\\'))
            {
                if (name.Length == 0 || name.EndsWith('.') || name.EndsWith(' ')
                    || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new InvalidDataException();
                path = Path.Combine(path, name);
                Pin(path, directory: true);
            }
            Pin(shadows, directory: true);
            return snapshot;
        }

        internal FileStream OpenCandidate(string root)
        {
            var required = new HashSet<string>(StringComparer.Ordinal)
            {
                Host, App + ".dll", App + ".deps.json", App + ".runtimeconfig.json",
            };
            foreach (var path in Directory.EnumerateFileSystemEntries(root))
            {
                var name = Path.GetFileName(path);
                if (name != "trial-data.bin" && !required.Remove(name)) throw new InvalidDataException();
                if (name != Host) Pin(path, directory: false);
            }
            if (required.Count != 0) throw new InvalidDataException();
            return OpenFile(Path.Combine(root, Host));
        }

        internal FileStream OpenFile(string path) => new(Pin(path, directory: false), FileAccess.Read);

        private SafeFileHandle Pin(string path, bool directory)
        {
            const uint readAttributes = 0x80, read = 0x80000000, openExisting = 3;
            const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
            var native = @"\\?\" + path;
            var handle = CreateFileW(native, directory ? readAttributes : read,
                (uint)(directory ? FileShare.ReadWrite : FileShare.Read), IntPtr.Zero, openExisting,
                openReparsePoint | (directory ? backupSemantics : 0), IntPtr.Zero);
            _pins.Add(handle);
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)
                || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline)) != 0
                || ((info.Attributes & FileAttributes.Directory) != 0) != directory
                || (!directory && info.Links != 1)) throw new IOException();
            var name = new char[native.Length + 1];
            if (GetFinalPathNameByHandleW(handle, name, (uint)name.Length, 0) != native.Length
                || !Same(native, new string(name, 0, native.Length))) throw new IOException();
            return handle;
        }

        public void Dispose()
        {
            foreach (var handle in _pins) handle.Dispose();
        }

        private static bool Same(string expected, string? actual) =>
            string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct HandleInfo
    {
        public FileAttributes Attributes;
        public ulong Created, Accessed, Modified;
        public uint VolumeSerial, LengthHigh, LengthLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out uint value,
        uint length, out uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, uint size, uint flags);
}
