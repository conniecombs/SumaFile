using System.Diagnostics;
using System.IO.Pipes;
using SimpleFile.Core;
using SimpleFile.PluginHost.Backend;
using Xunit;

namespace SimpleFile.Tests;

[Collection("Writer mode")]
public sealed class WriterChildTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChildRetainsOrdinaryModeUntilExit(bool crash)
    {
        // Keep the child blocked on input. No shell commands are sent.
        using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
        using var error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        using var job = JobObject.CreateKillOnCloseOnly();
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            ArgumentList = { "/d", "/q" }, UseShellExecute = false, CreateNoWindow = true,
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var child = WriterChild.Start(start, job, input.ClientSafePipeHandle, error.ClientSafePipeHandle);
        input.DisposeLocalCopyOfClientHandle();
        error.DisposeLocalCopyOfClientHandle();
        Assert.False(child.HasExited);
        using (WriterModeGate.EnterOrdinary()) { }
        Assert.Throws<IOException>(() => WriterModeGate.EnterEngine());
        if (crash) job.Dispose();
        else input.Close();
        await child.WaitForExitAsync(deadline.Token);
        if (!crash) Assert.Equal(0, child.ExitCode);
        // A forced exit can signal the process before Windows releases
        // the last handle to the named gate. Keep production admission strict.
        var sinceExit = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                using var engine = WriterModeGate.EnterEngine();
                return;
            }
            catch (IOException) when (Stopwatch.GetElapsedTime(sinceExit) < TimeSpan.FromSeconds(3))
            {
                await Task.Delay(25, deadline.Token);
            }
        }
    }

    [Fact]
    public async Task EngineExcludesBothDirectLaunchersBeforeAnyProcessStarts()
    {
        var root = Directory.CreateTempSubdirectory("sumafile-writer-").FullName;
        try
        {
            var file = Path.Combine(root, "input.txt");
            var program = Path.Combine(root, "test.exe");
            File.WriteAllText(file, "source");
            // If Windows attempts to start this file, it will raise a format error.
            File.WriteAllText(program, "invalid executable");
            var plan = WorkflowPlan.Build(new Workflow
            {
                Name = "Writer test", Steps = [new(WorkflowAction.RunProgram, program, "{paths}")],
            }, new WorkflowContext(root, null, [file]));
            using var engine = WriterModeGate.EnterEngine();
            var denial = Assert.Throws<IOException>(() => WriterModeGate.EnterOrdinary());
            var backend = Assert.Throws<IOException>(() => new ProcessLauncher().Launch(program,
                [], root, new Dictionary<string, string>(), _ => { }));
            var workflow = await Assert.ThrowsAsync<IOException>(() => plan.RunAsync(
                new(new ConfigurableIpc()), new(), true, (_, _) => Task.CompletedTask));
            Assert.Equal(denial.Message, backend.Message);
            Assert.Equal(denial.Message, workflow.Message);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
