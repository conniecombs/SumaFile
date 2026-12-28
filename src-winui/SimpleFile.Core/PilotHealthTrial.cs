using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace SimpleFile.Core;

internal sealed class PilotTrialExitUnverified() : IOException("Cannot prove the trial process exited.");

// The coordinator retains the installation fence and signed inventory. Each
// participant is probed separately, with the same consent and a fresh challenge.
internal static class PilotHealthTrial
{
    private sealed record Report(int Version, string Transaction, string Nonce, string Generation,
        string ProfileDigest, string ExecutableDigest, int Pid, long Created, bool ReadOnly,
        bool Compatible, bool Healthy);

    internal static async Task<string?> RunAsync(PilotInventory inventory, string transaction,
        PilotEvidence evidence, string mode, CancellationToken ct, Action shadowReady)
    {
        ct.ThrowIfCancellationRequested();
        if (!Guid.TryParseExact(transaction, "N", out var id) || id == Guid.Empty || transaction != id.ToString("N")
            || mode is not ("normal" or "fail" or "timeout") || !evidence.Exited
            || evidence.ProfileId is not { Length: > 0 and <= 128 }
            || evidence.ReceiptWatermark < 0 || evidence.CatalogWatermark < evidence.ReceiptWatermark)
            throw new InvalidDataException("The trial requires settled participant evidence.");

        inventory.Revalidate();
        var install = Directory.GetParent(inventory.Root)?.Parent ?? throw new InvalidDataException();
        var shadows = Path.Combine(install.FullName, "shadows");
        using var folder = FileRevision.HoldFolder(shadows, FileRevision.Read(shadows))
            ?? throw new IOException("Cannot pin the trial shadow directory.");
        // The v1 probe derives its shadow name from its transaction field.
        // Give each invocation a fresh ID so even rollback after a process
        // exit leaves the prior shadow alone. Bind the result to consent below.
        var probeId = Guid.NewGuid().ToString("N");
        var path = Path.Combine(shadows, probeId + ".json");
        var snapshot = JsonSerializer.SerializeToUtf8Bytes(new
        {
            // Earlier trials must reject the entire shadow if any ticket
            // uses a layout they cannot verify, including during rollback.
            Version = PilotSelection.ShadowVersion(evidence.MaxTicketVersion, evidence.CatalogVersion),
            evidence.ProfileId, evidence.MinTicketVersion, evidence.MaxTicketVersion, evidence.CatalogVersion,
            WorkspaceVersion = PilotWorkspaceCheckpoint.PilotVersion, CommandLayoutVersion = CommandSurfaceLayout.CurrentVersion,
            evidence.CatalogWatermark, evidence.ReceiptWatermark,
            evidence.StateDigest, evidence.AcceptedSet,
        });
        var digest = Convert.ToHexStringLower(SHA256.HashData(snapshot));
        var challenge = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1, Transaction = probeId, Nonce = challenge, Generation = inventory.Digest,
            inventory.Root, Snapshot = path, ProfileDigest = digest, inventory.ExecutableDigest, Mode = mode,
        });
        if (request.Length >= 8192) throw new InvalidDataException("Trial descriptor is too large.");

        // The child's read-only pin excludes open writers. Carry our file ID
        // across the close/reopen boundary and never overwrite a stale shadow.
        var identity = CreateShadow(path, snapshot);
        using var shadow = FileRevision.OpenOrdinaryFile(path);
        var revision = FileRevision.RequireHeldName(shadow.SafeFileHandle, path);
        if (!revision.StartsWith(identity, StringComparison.Ordinal))
            throw new IOException("The trial shadow was replaced.");
        VerifyShadow();
        var canRemove = true;
        try
        {
            shadowReady();
            var expected = new Report(1, probeId, challenge, inventory.Digest, digest,
                inventory.ExecutableDigest, 0, 0, true, true, true);
            var healthy = await ProbeAsync(inventory.Root, [.. request, (byte)'\n'], expected, mode, ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            VerifyShadow();
            inventory.Revalidate();
            ct.ThrowIfCancellationRequested();
            return healthy is null ? null : Convert.ToHexStringLower(
                SHA256.HashData(Encoding.ASCII.GetBytes($"pilot-health-v1:{transaction}:{healthy}")));
        }
        catch (PilotTrialExitUnverified)
        {
            // A sharing failure during cleanup must not hide an unverified
            // child exit. Keep the shadow and let the coordinator fence launch.
            canRemove = false;
            throw;
        }
        finally
        {
            shadow.Dispose();
            if (canRemove) FileRevision.DeleteConfirmed(path, revision);
        }

        void VerifyShadow()
        {
            FileRevision.RequireHeldName(shadow.SafeFileHandle, path, revision);
            shadow.Position = 0;
            if (shadow.Length != snapshot.Length || !FileRevision.IsPlainInventoryFile(shadow.SafeFileHandle)
                || Convert.ToHexStringLower(SHA256.HashData(shadow)) != digest)
                throw new IOException("The trial shadow changed.");
        }
    }

    private static string CreateShadow(string path, byte[] bytes)
    {
        using var file = FileRevision.CreateReport(path);
        try
        {
            var identity = FileRevision.ReadIdentity(file);
            if (identity.Length == 0) throw new IOException("Missing trial shadow identity.");
            file.Write(bytes);
            file.Flush(flushToDisk: true);
            return identity;
        }
        catch
        {
            FileRevision.DiscardReport(file.SafeFileHandle, path);
            throw;
        }
    }

    private static async Task<string?> ProbeAsync(string root, byte[] request, Report expected,
        string mode, CancellationToken ct)
    {
        var executable = Path.Combine(root, PilotInventory.Executable);
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        // Do not inherit startup hooks, profilers, runtime redirection or any
        // real profile paths. This fixture uses the installed .NET runtime.
        start.Environment.Clear();
        start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment["TEMP"] = start.Environment["TMP"] = Path.GetTempPath();
        start.Environment["DOTNET_EnableDiagnostics"] = "0";

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(mode == "timeout" ? 1 : 9));
        using var job = JobObject.CreateKillOnCloseOnly();
        ct.ThrowIfCancellationRequested();
        using var child = Process.Start(start) ?? throw new IOException("Cannot launch the trial probe.");
        var assigned = false;
        try
        {
            // No transaction, nonce or snapshot path reaches an uncontained child.
            job.Assign(child);
            assigned = true;
            if (child.HasExited) return null;
            var image = new char[executable.Length + 1];
            var length = (uint)image.Length;
            if (!QueryFullProcessImageNameW(child.SafeHandle, 0, image, ref length)
                || !executable.Equals(new string(image, 0, (int)length), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Cannot verify the running trial image.");
            expected = expected with { Pid = child.Id, Created = child.StartTime.ToFileTimeUtc() };
            var token = deadline.Token;
            // Closing the private job also unblocks synchronous anonymous pipes.
            using var stop = token.Register(job.Dispose);
            try
            {
                await child.StandardInput.BaseStream.WriteAsync(request, token).AsTask().WaitAsync(token)
                    .ConfigureAwait(false);
                child.StandardInput.Close();
                await child.WaitForExitAsync(token).ConfigureAwait(false);
                if (child.ExitCode != 0 || mode != "normal") return null;
                // A valid report fits comfortably in the pipe. Overproduction
                // either fails the byte limit or hits the process deadline.
                var buffer = new byte[1025];
                var count = await child.StandardOutput.BaseStream
                    .ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken: token)
                    .AsTask().WaitAsync(token).ConfigureAwait(false);
                if (count is < 2 or > 1024 || buffer[count - 1] != '\n'
                    || buffer.AsSpan(0, count - 1).ContainsAny((byte)'\r', (byte)'\n')
                    || await child.StandardError.BaseStream.ReadAsync(new byte[1], token).AsTask().WaitAsync(token)
                        .ConfigureAwait(false) != 0)
                    return null;
                var report = JsonSerializer.Deserialize<Report>(buffer.AsSpan(0, count - 1), PilotInstallation.Strict);
                return report == expected && !token.IsCancellationRequested
                    ? Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, count))) : null;
            }
            catch (JsonException) { return null; }
            catch (IOException) when (token.IsCancellationRequested || child.HasExited) { return null; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        }
        finally
        {
            job.Dispose();
            if (!assigned && !child.HasExited) child.Kill();
            if (!child.WaitForExit(1000)) throw new PilotTrialExitUnverified();
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags,
        [Out] char[] path, ref uint size);
}
