using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using SimpleFile.Core;

namespace SimpleFile.PluginHost.Backend;

public interface IPluginProcess : IDisposable
{
    int Id { get; }
    bool HasExited { get; }
    event EventHandler? Exited;
    void Kill();
}

public interface IPluginProcessLauncher
{
    /// <summary>
    /// Starts a backend. Each <paramref name="environment"/> entry is set on top of the environment SumaFile's own
    /// process passes on (the host sets <c>TMP</c> and <c>TEMP</c> to the plugin's data folder).
    /// </summary>
    IPluginProcess Launch(
        string executable,
        IReadOnlyList<string> args,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        Action<string> onStderrLine);

    /// <summary>
    /// Starts a backend and gives it <paramref name="launchToken"/>: the variable
    /// <see cref="ProcessLauncher.AuthStdinVariable"/> is set to <c>1</c> in its environment and the token is the
    /// first line of its standard input. A backend that reads it answers only a <c>plugin.handshake</c> that carries
    /// the token. With no token, or in a launcher that cannot pass one, the backend starts as it always did and
    /// answers every handshake.
    /// </summary>
    IPluginProcess Launch(
        string executable,
        IReadOnlyList<string> args,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        Action<string> onStderrLine,
        string? launchToken) =>
        Launch(executable, args, workingDirectory, environment, onStderrLine);
}

public sealed class ProcessLauncher : IPluginProcessLauncher
{
    /// <summary>Set to <c>1</c> in a backend's environment when its launch token is on its standard input.</summary>
    public const string AuthStdinVariable = "SUMAFILE_PLUGIN_AUTH_STDIN";

    public IPluginProcess Launch(
        string executable,
        IReadOnlyList<string> args,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        Action<string> onStderrLine) =>
        Launch(executable, args, workingDirectory, environment, onStderrLine, launchToken: null);

    public IPluginProcess Launch(
        string executable,
        IReadOnlyList<string> args,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        Action<string> onStderrLine,
        string? launchToken)
    {
        var start = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        // ProcessStartInfo.Environment starts as a copy of this process's environment, so only these entries change.
        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        // Never inherited from SumaFile's own environment: it says what is on this backend's standard input.
        if (launchToken is not null)
        {
            start.Environment[AuthStdinVariable] = "1";
        }
        else
        {
            start.Environment.Remove(AuthStdinVariable);
        }

        // Windows creates the backend inside its job. The launch token
        // travels over a pipe only after successful creation.
        using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
        var job = CreateJob();
        AnonymousPipeServerStream? error = null;
        WriterChild? process = null;
        try
        {
            error = new(PipeDirection.In, HandleInheritability.None);
            process = WriterChild.Start(start, job, input.ClientSafePipeHandle, error.ClientSafePipeHandle);
            input.DisposeLocalCopyOfClientHandle();
            error.DisposeLocalCopyOfClientHandle();
            _ = RelayErrorsAsync(error, onStderrLine);
            if (launchToken is not null)
            {
                // No byte-order mark. A backend that already exited will
                // be reported by the following authenticated connection.
                try { input.Write(Encoding.UTF8.GetBytes(launchToken + "\r\n")); }
                catch (IOException) { }
            }
            return new SystemPluginProcess(process, job);
        }
        catch
        {
            job.Dispose();
            process?.Dispose();
            error?.Dispose();
            throw;
        }
    }

    private static async Task RelayErrorsAsync(Stream stream, Action<string> onLine)
    {
        try
        {
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                try { onLine(line); } catch { }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    // No breakaway. Backend descendants also die on host failure.
    internal static JobObject CreateJob() => JobObject.CreateKillOnCloseOnly();

    private sealed class SystemPluginProcess : IPluginProcess
    {
        private readonly WriterChild _process;
        private readonly JobObject _job;
        private readonly CancellationTokenSource _closed = new();
        private int _disposed;

        public SystemPluginProcess(WriterChild process, JobObject job)
        {
            _process = process;
            _job = job;
            _ = ObserveExitAsync(_closed.Token);
        }

        public int Id => _process.Id;
        public bool HasExited
        {
            get
            {
                try { return _process.HasExited; }
                catch (ObjectDisposedException) { return true; }
            }
        }
        public event EventHandler? Exited;

        private async Task ObserveExitAsync(CancellationToken token)
        {
            try
            {
                await _process.WaitForExitAsync(token).ConfigureAwait(false);
                Exited?.Invoke(this, EventArgs.Empty);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        public void Kill()
        {
            lock (_job) _job.Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _closed.Cancel();
            Kill();
            _process.Dispose();
            _closed.Dispose();
        }
    }
}
