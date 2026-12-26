using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateHardLinkW(string path, string existing, IntPtr security);

    [LocalCopyServiceTheory]
    [InlineData("browser")]
    [InlineData("missing-switch")]
    [InlineData("missing-marker")]
    [InlineData("foreign-metadata")]
    [InlineData("swapped-db")]
    [InlineData("swapped-shell")]
    [InlineData("linked-db")]
    [InlineData("linked-wal")]
    [InlineData("mixed-role")]
    public async Task ExplorerBrowserServiceEnforcesItsRoleEvenWithAnUnfilteredClient(string mode)
    {
        var root = Directory.CreateTempSubdirectory("sumafile-browser-").FullName;
        var id = Guid.NewGuid();
        var profile = Directory.CreateDirectory(Path.Combine(root, $"explorer-{id:N}")).FullName;
        var pipe = $"SumaFile.BrowserTest.{id:N}";
        var start = StartInfo(profile, id, null, pipe);
        var db = Path.Combine(profile, "metadata.db");
        using (var file = File.Open(db, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite))
            start.Environment["SUMAFILE_ENGINE_EXPLORER_BINDING"] =
                LocalCopyScope.Identity(db) + ":" + FileRevision.ReadIdentity(file);
        var sentinel = Path.Combine(root, "sentinel");
        if (mode == "swapped-db")
        {
            File.Move(db, Path.Combine(root, "original"));
            File.WriteAllText(db, "replaced");
        }
        if (mode == "swapped-shell")
        {
            var previous = Path.Combine(root, "previous");
            Directory.Move(profile, previous);
            Directory.CreateDirectory(profile);
            File.Move(Path.Combine(previous, "metadata.db"), db);
        }
        if (mode == "linked-wal") File.WriteAllText(db + "-wal", "original");
        if (mode is "linked-db" or "linked-wal")
            Assert.True(CreateHardLinkW(sentinel, mode == "linked-db" ? db : db + "-wal", IntPtr.Zero));
        if (mode != "mixed-role") start.Environment.Remove("SUMAFILE_COPY_PILOT_ID");
        if (mode != "missing-switch") start.ArgumentList.Add("--explorer-browser");
        if (mode == "missing-marker") start.Environment.Remove("SUMAFILE_ENGINE_EXPLORER_SESSION");
        else start.Environment["SUMAFILE_ENGINE_EXPLORER_SESSION"] = id.ToString("N");
        var foreign = Path.Combine(root, "other.db");
        if (mode == "foreign-metadata") start.Environment["SIMPLEFILE_METADATA_DB"] = foreign;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = timeout.Token;
        using var job = JobObject.CreateKillOnCloseOnly();
        using var process = Process.Start(start)!;
        try
        {
            job.Assign(process);
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            if (mode == "browser") await process.StandardInput.WriteLineAsync(token);
            process.StandardInput.Close();
            if (mode == "browser")
            {
                // Bypass the host method filter to exercise the service guard.
                await using var client = await NamedPipeJsonClient.ConnectAsync(pipe, TimeSpan.FromSeconds(10),
                    PipeOptions.CurrentUserOnly, stream => BackendSession.RequireServer(
                        BackendSession.ServerProcessId(stream), process.Id), ct);
                var handshake = await client.HandshakeAsync(token, ct);
                Assert.Throws<IOException>(() => Directory.Move(profile, profile + "-moved"));
                Assert.Throws<IOException>(() => File.Move(db, db + "-moved"));
                await using var browser = new BackendSession { EngineExplorer = true };
                browser.RequireCompatibleService(handshake);
                await using var ordinary = new BackendSession();
                Assert.Throws<IpcException>(() => ordinary.RequireCompatibleService(handshake));
                Assert.False(handshake.TransferRequestFrames);
                var names = Assert.IsType<string[]>(handshake.ExplorerBrowserMethods);
                Assert.Equal(Protocol.DomainMethods.Where(PilotRoutes.AllowsExplorerBrowser).Order(StringComparer.Ordinal),
                    names.Order(StringComparer.Ordinal));
                var attempted = Path.Combine(root, "not-created.txt");
                foreach (var method in new[] { "create_file", "copy_with_progress", "move_entry",
                    "list_archive", "generate_thumbnail", "preflight_transfer", "update_db_settings",
                    "register_archive_engine", "submit_local_copy", "plugin:action" })
                {
                    var error = await Assert.ThrowsAsync<IpcException>(() =>
                        client.InvokeAsync(method, new { path = attempted }, ct));
                    Assert.Equal(IpcErrorKind.MethodNotFound, error.Kind);
                }
                Assert.False(File.Exists(attempted));
                Assert.Equal(Protocol.HostVersion, await client.GetAppVersionAsync(ct));
                await client.ShutdownAsync(ct);
            }
            await process.WaitForExitAsync(ct);
            Assert.True(process.ExitCode == (mode == "browser" ? 0 : 1), await stderr);
            if (mode != "browser") Assert.Contains("Explorer browser", await stderr);
            _ = await stdout;
            Assert.False(File.Exists(foreign));
            if (mode is "linked-db" or "linked-wal")
                Assert.Equal(mode == "linked-db" ? "" : "original", File.ReadAllText(sentinel));
        }
        finally
        {
            await ReapCopyFixtureAsync(process);
        }
        Directory.Delete(root, recursive: true);
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("extra")]
    [InlineData("duplicate")]
    [InlineData("missing")]
    [InlineData("framed")]
    public async Task ExplorerBrowserRejectsDowngradedOrChangedServiceScope(string mismatch)
    {
        await using var session = new BackendSession { EngineExplorer = true };
        var methods = Protocol.DomainMethods.Where(PilotRoutes.AllowsExplorerBrowser).ToArray();
        var handshake = new HandshakeResult
        {
            Identifier = Protocol.Identifier,
            AppVersion = Protocol.HostVersion,
            ProtocolVersion = Protocol.Version,
            MethodCount = methods.Length,
            ExplorerBrowserMethods = methods,
        };
        session.RequireCompatibleService(handshake);
        handshake.ExplorerBrowserMethods = mismatch switch
        {
            "ordinary" => null,
            "extra" => [.. methods, "copy_with_progress"],
            "duplicate" => [.. methods.Skip(1), methods[^1]],
            "missing" => methods[..^1],
            _ => methods,
        };
        handshake.TransferRequestFrames = mismatch == "framed";
        handshake.MethodCount = handshake.ExplorerBrowserMethods?.Length ?? Protocol.DomainMethodCount;
        var error = Assert.Throws<IpcException>(() => session.RequireCompatibleService(handshake));
        Assert.Equal(IpcErrorKind.Handshake, error.Kind);
    }
}
