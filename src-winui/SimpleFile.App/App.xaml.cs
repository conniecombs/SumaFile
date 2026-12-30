using Microsoft.UI.Xaml;
using SimpleFile.Core;

namespace SimpleFile.App;

public partial class App : Application
{
    private Window? _window;
    private string? _writerError;
    private readonly bool _background;
    private readonly bool _setupTrial;
    private readonly UpdateActivation? _activation;

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true,
        CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);

    public App()
    {
        // Select the mode before logging, shell verbs, plugins, recovery
        // or the ordinary service can touch the user's settings or files.
        var arguments = Environment.GetCommandLineArgs();
        try { _activation = UpdateActivation.Take(arguments); }
        catch (InvalidDataException error) { _writerError = error.Message; return; }
        if (arguments.Contains("--verify-setup-readers"))
        {
            // Never fall back to a normal launch, even for malformed arguments
            // or a failed XAML load. No window, service, log or plugin starts.
            _setupTrial = true;
            Environment.ExitCode = 6;
            try
            {
                WriterModeGate.ProtectProcess(engine: false);
                InitializeComponent();
            }
            catch (Exception error) { _writerError = error.Message; }
            return;
        }
        var engine = arguments.Contains("--engine-explorer") || arguments.Contains("--copy-pilot") ||
            Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_EXPLORER_SESSION") is not null;
#if DEBUG || SUMAFILE_PILOT_DESKTOP
        _activation?.Failed();
#endif
        try
        {
            if (_activation is null) _background = BackgroundActivation.Select(arguments, engine);
            else
            {
                // Setup must not fall back to reattaching a background engine.
                // Acquire the ordinary writer mode and installation lease before
                // checking the stopped state again, before logging or migration.
                if (engine) throw new InvalidOperationException("Cannot activate Setup in engine mode.");
                WriterModeGate.ProtectProcess(engine: false);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                _activation.VerifyBeforeStartup(Environment.GetEnvironmentVariable("SIMPLEFILE_METADATA_DB"), timeout.Token);
            }
        }
        catch (Exception error)
        {
            _activation?.Failed();
            _writerError = error.Message;
            return;
        }
        if (_background || engine) _activation?.Failed();
        UnhandledException += OnUnhandledException;
        try
        {
            InitializeComponent();
        }
        catch (Exception exception)
        {
            _activation?.Failed();
            LogCrash("App.InitializeComponent", exception);
            throw;
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (_setupTrial)
        {
            try
            {
                if (_writerError is null && Environment.GetCommandLineArgs() is [_, "--verify-setup-readers", var checkpoint]
                    && Environment.GetEnvironmentVariable("SIMPLEFILE_METADATA_DB") is { Length: > 0 } database)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                    UpdateInstallGuard.VerifyStoppedProfile(database, checkpoint, timeout.Token);
                    Environment.ExitCode = 42; // A normal application exit is not proof of readiness.
                }
            }
            catch (Exception) { Environment.ExitCode = 6; }
            Exit();
            return;
        }
        if (_writerError is not null)
        {
            System.Diagnostics.Debug.WriteLine(_writerError);
            Environment.ExitCode = 3;
#if SUMAFILE_PILOT_DESKTOP
            if (Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_DESKTOP_SMOKE") != "1")
#elif DEBUG
            // The unattended UI harness reports exit code 3. A modal warning would block it until timeout.
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SIMPLEFILE_UI_SMOKE_ROOT")))
#endif
                _ = MessageBoxW(IntPtr.Zero, _writerError, "SumaFile", 0x30);
            Exit();
            return;
        }
        // A selected engine session must never silently open an ordinary
        // writer, including through a child window inheriting this profile.
        if (_background)
        {
            _window = new BackgroundTransferWindow();
            _window.Activate();
            return;
        }
        var arguments = Environment.GetCommandLineArgs();
        if (arguments.Contains("--engine-explorer") ||
            Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_EXPLORER_SESSION") is not null)
        {
#if SUMAFILE_PILOT_DESKTOP
            if (arguments is [_, "--engine-explorer", "--no-plugins", var fixture] &&
                Guid.TryParseExact(fixture, "N", out var probe))
            {
                var window = MainWindow.OpenEngineExplorer(probe);
                _window = window;
                window.RunEngineExplorerSmoke();
                return;
            }
#endif
            if (arguments is [_, "--engine-explorer", "--no-plugins"])
            {
                try
                {
                    _window = MainWindow.OpenEngineExplorer();
                    _window.Activate();
                    return;
                }
                catch (Exception error) { System.Diagnostics.Debug.WriteLine(error.Message); }
            }
            Exit();
            return;
        }
        try
        {
#if SUMAFILE_PILOT_DESKTOP
            if (Environment.GetCommandLineArgs() is [_, "--classic-menu-smoke"] &&
                Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_DESKTOP_SMOKE") == "1")
            {
                var window = new MainWindow();
                _window = window;
                window.RunClassicMenuSmoke();
                return;
            }
#endif
            if (Environment.GetCommandLineArgs().Contains("--copy-pilot"))
            {
#if SUMAFILE_PILOT_DESKTOP
                _window = arguments is [_, "--copy-pilot", "--update-settings"]
                    ? PilotUpdateWindow.Open() : PilotActivation.Open();
                _window.Activate();
#else
                Exit();
#endif
                return;
            }
#if SUMAFILE_PILOT_DESKTOP
            // A bare staged executable or an unexpected shell verb must
            // never create an unrestricted window beside the engine.
            Exit();
#else
            if (ShellMenuHost.TryRun())
            {
                Exit();
                return;
            }
            LogCrash("OnLaunched", null);
            _window = new MainWindow { SetupActivation = _activation };
            _window.Activate();
#endif
        }
        catch (Exception exception)
        {
            _activation?.Failed();
            LogCrash("OnLaunched", exception);
            throw;
        }
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        LogCrash("UnhandledException", e.Exception);

        // Only swallow exceptions that are known to be recoverable.
        // Cancellation exceptions are benign (user navigated away, etc.).
        // All other exceptions may leave internal state inconsistent, so
        // let the runtime terminate the process after logging.
        if (e.Exception is OperationCanceledException or TaskCanceledException)
        {
            e.Handled = true;
            return;
        }

        // For genuinely unhandled exceptions, allow the process to terminate.
        // The diagnostic report has already been written to startup.log above.
        e.Handled = false;
    }

    internal static void LogCrash(string stage, Exception? exception) =>
        SimpleFile.Core.StartupLog.Record(stage, exception);
}
