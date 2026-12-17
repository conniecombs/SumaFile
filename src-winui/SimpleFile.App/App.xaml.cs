using Microsoft.UI.Xaml;

namespace SimpleFile.App;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        UnhandledException += OnUnhandledException;
        try
        {
            InitializeComponent();
        }
        catch (Exception exception)
        {
            LogCrash("App.InitializeComponent", exception);
            throw;
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            if (ShellMenuHost.TryRun())
            {
                Exit();
                return;
            }
            LogCrash("OnLaunched", null);
            _window = new MainWindow();
            _window.Activate();
        }
        catch (Exception exception)
        {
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
