using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Fact]
    public async Task WriterModeSimultaneousLaunchesChooseOneGroupUntilItsLastHandleCloses()
    {
        for (int round = 0; round < 12; round++)
        {
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var contenders = Enumerable.Range(0, 16).Select(async index =>
            {
                bool engine = index % 2 == 0;
                await start.Task;
                try { return (engine, lease: engine ? WriterModeGate.EnterEngine() : WriterModeGate.EnterOrdinary()); }
                catch (IOException) { return (engine, lease: (SafeWaitHandle?)null); }
            }).ToArray();
            start.SetResult();
            var claims = await Task.WhenAll(contenders);
            try
            {
                var winners = claims.Where(x => x.lease is not null).ToArray();
                Assert.Equal(8, winners.Length);
                var engine = Assert.Single(winners.Select(x => x.engine).Distinct());
                foreach (var winner in winners.Skip(1)) winner.lease!.Dispose();
                if (engine) Assert.Throws<IOException>(() => WriterModeGate.EnterOrdinary());
                else Assert.Throws<IOException>(() => WriterModeGate.EnterEngine());
            }
            finally { foreach (var claim in claims) claim.lease?.Dispose(); }
            using (WriterModeGate.EnterOrdinary()) { }
            using (WriterModeGate.EnterEngine()) { }
        }
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriterModeOrdinaryServiceExcludesOtherProfilesThroughExit(bool crash)
    {
        var f = new ProfileFixture();
        await WithOrdinaryServiceAsync(f, async (_, ct) =>
        {
            using (WriterModeGate.EnterOrdinary()) { }
            Assert.Throws<IOException>(() => WriterModeGate.EnterEngine());
            await AssertLaunchRefusedAsync(f.Profile, "Cannot join SumaFile writer mode", ct);
            Assert.Empty(Directory.EnumerateFiles(f.Profile, "metadata.db*"));
        }, crash);
    }

    private static async Task WithOrdinaryServiceAsync(ProfileFixture f,
        Func<NamedPipeJsonClient, CancellationToken, Task> exercise, bool crash = false)
    {
        var ordinary = Directory.CreateDirectory(Path.Combine(f.Root, "independent")).FullName;
        var id = Guid.NewGuid();
        var pipe = $"SumaFile.Independent.{id:N}";
        var start = StartInfo(ordinary, id, null, pipe);
        start.Environment.Remove("SUMAFILE_COPY_PILOT_ID");
        start.Environment.Remove("SUMAFILE_COPY_TEST_TRACE");
        // Never let an updater test fall through to the public feed.
        start.Environment.Remove("SIMPLEFILE_UPDATE_MANIFEST_JSON");
        start.Environment["SIMPLEFILE_UPDATE_MANIFEST_PATH"] = Path.Combine(f.Root, "local-update.json");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        using var job = JobObject.CreateKillOnCloseOnly();
        using var service = Process.Start(start)!;
        try
        {
            job.Assign(service);
            var stderr = service.StandardError.ReadToEndAsync(ct);
            var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await service.StandardInput.WriteLineAsync(secret);
            service.StandardInput.Close();
            await using var client = await NamedPipeJsonClient.ConnectAsync(pipe, TimeSpan.FromSeconds(10),
                PipeOptions.CurrentUserOnly, stream => BackendSession.RequireServer(
                    BackendSession.ServerProcessId(stream), service.Id), ct);
            Assert.Equal(Protocol.DomainMethodCount, (await client.HandshakeAsync(secret, ct)).MethodCount);
            await exercise(client, ct);
            if (crash) service.Kill();
            else await client.ShutdownAsync(ct);
            await service.WaitForExitAsync(ct);
            Assert.True(crash || service.ExitCode == 0, await stderr);
        }
        finally { await ReapCopyFixtureAsync(service); }
        await RequireAvailableAfterExitAsync(WriterModeGate.EnterEngine, ct);
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriterModeEngineBlocksUnrelatedOrdinaryServiceBeforeMetadataOrPipe(bool shared)
    {
        var f = new ProfileFixture(shared);
        var ordinary = Directory.CreateDirectory(Path.Combine(f.Root, "different-profile")).FullName;
        const string name = "original.txt";
        File.WriteAllText(f.Input(name), "original contents");
        var id = shared ? f.Reserve(name) : LocalCopyPilot.Reserve(f.Profile, f.Input(name), f.Output(name));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var published = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            using (WriterModeGate.EnterEngine()) { }
            Assert.Throws<IOException>(() => WriterModeGate.EnterOrdinary());
            await AssertLaunchRefusedAsync(ordinary, "Cannot join SumaFile writer mode", ct, legacy: true);
            Assert.Empty(Directory.EnumerateFileSystemEntries(ordinary));
            Assert.Equal("completed", (await f.Submit(client, id, name, ct)).Status);
        }, ct, shared);
        Assert.Equal(1, published);
        await RequireAvailableAfterExitAsync(WriterModeGate.EnterOrdinary, ct);
        Assert.Equal(Hash(f.Input(name)), Hash(f.Output(name)));
        Directory.Delete(f.Root, recursive: true);
    }

    private static async Task RequireAvailableAfterExitAsync(Func<SafeWaitHandle> enter, CancellationToken token)
    {
        // A signalled process handle can precede final handle cleanup.
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            try { using var gate = enter(); return; }
            catch (IOException) when (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(2))
            {
                await Task.Delay(20, token);
            }
        }
    }

    [LocalEngineTheory]
    [InlineData("SumaFile.PilotClient.exe", 1)]
    [InlineData("SumaFile.PilotSupervisor.exe", 3)]
    [InlineData("sumafile-engine.exe", 1)]
    public async Task WriterModeDirectActorRefusesBeforeReadingLaunchInput(string file, int expected)
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var start = new ProcessStartInfo(Path.Combine(root, file))
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardError = true,
        };
        using var ordinary = WriterModeGate.EnterOrdinary();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var child = Process.Start(start)!;
        try
        {
            // Keep stdin open. A launch reader would block here.
            await child.WaitForExitAsync(deadline.Token);
            Assert.Equal(expected, child.ExitCode);
            Assert.Contains("Cannot join SumaFile writer mode", await child.StandardError.ReadToEndAsync(deadline.Token));
        }
        finally { await ReapCopyFixtureAsync(child); }
    }
}
