using System.Diagnostics;
using SimpleFile.Core;
using SimpleFile.Core.Storage;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    // Exercise both target processes on the real stopped engine's move,
    // archived original, Undo/Redo, acknowledgement and desktop projection.
    private static async Task VerifyStoppedMoveAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var ct = timeout.Token;
        using var mode = WriterModeGate.EnterOrdinary();
        var data = SumaFilePaths.DataDirectory;
        var metadata = Path.Combine(data, "metadata.db");
        if (!File.Exists(metadata))
        {
            using var db = new LocalDatabase(metadata);
            db.Execute("CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT)");
        }
        var settings = UpdateSettingsCheckpoint.Digest(metadata, ct);
        var profile = BackgroundTransfers.Profile;
        var history = Path.Combine(profile, "copy-history.db");
        var before = await UpdateInstallGuard.VerifySavedTransfersAsync(ct);
        Assert.Equal(before, Inventory());
        await CheckReadersAsync(before, 42);
        Assert.Equal(before, Inventory());

        // The service can confirm the exact bytes even when they represent
        // an impossible history. The new desktop must refuse to start it.
        var original = File.ReadAllBytes(history);
        try
        {
            using (var db = new LocalDatabase(history))
            {
                Assert.True(db.Scalar("SELECT count(*) FROM copy_history") > 0);
                db.Execute("DELETE FROM copy_history");
            }
            var damaged = Inventory();
            Assert.NotEqual(before, damaged);
            await CheckReadersAsync(damaged, 6);
            Assert.Equal(damaged, Inventory());
        }
        finally { File.WriteAllBytes(history, original); }
        Assert.Equal(before, await UpdateInstallGuard.VerifySavedTransfersAsync(ct));

        string Inventory()
        {
            var inventory = new UpdateTransferInventory(data);
            inventory.IncludeOwner(profile);
            inventory.Pin(history).Dispose();
            inventory.Pin(Assert.Single(Directory.EnumerateFiles(profile, "legacy-*.saved"))).Dispose();
            foreach (var directory in new[] { data, profile })
                foreach (var path in Directory.EnumerateFiles(Path.Combine(directory, "transfer-queue")))
                    inventory.Pin(path).Dispose();
            return inventory.Digest();
        }

        async Task CheckReadersAsync(string digest, int result)
        {
            var token = settings + digest;
            var saved = Fingerprint(metadata);
            await ReadAsync("simplefile-service.exe", "--verify-setup-checkpoint", 0);
            await ReadAsync("SumaFile.exe", "--verify-setup-readers", result);
            Assert.Equal(saved, Fingerprint(metadata));

            async Task ReadAsync(string name, string command, int expected)
            {
                var app = BackgroundTransfers.Install;
                var start = new ProcessStartInfo(Path.Combine(app, name))
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = app,
                    ArgumentList = { command, token },
                };
                using var child = Process.Start(start)!;
                try { await child.WaitForExitAsync(ct); }
                finally { if (!child.HasExited) child.Kill(); }
                Assert.Equal(expected, child.ExitCode);
            }
        }
    }
}
