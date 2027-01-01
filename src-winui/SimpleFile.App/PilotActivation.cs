using Microsoft.UI.Xaml;
using SimpleFile.Core;

namespace SimpleFile.App;

// Only compiled in the standalone development desktop. Never start a normal
// workspace or load extensions in response to a pilot activation.
internal static class PilotActivation
{
    internal static Window Open()
    {
        var folder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var root = Path.GetDirectoryName(folder) ?? throw new InvalidDataException();
        var profile = Environment.GetEnvironmentVariable("SIMPLEFILE_APP_DATA_DIR") ?? "";
        var nonce = Environment.GetEnvironmentVariable("SUMAFILE_PILOT_READY");
        if (!Guid.TryParseExact(nonce, "N", out _) || Path.GetFileName(folder) != "desktop" ||
            Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT") != root ||
            !string.Equals(Path.GetDirectoryName(Path.GetDirectoryName(profile)), root, StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(profile) != "profile")
            throw new InvalidDataException("Missing pilot desktop launch context.");

        var pulse = EventWaitHandle.OpenExisting(@"Local\SumaFile.PilotReady." + nonce);
        var mode = Environment.GetEnvironmentVariable("SUMAFILE_PILOT_SAFE");
        var window = new PilotWindow(root, profile, safeMode: mode != "0", offline: mode == "offline");
        var timer = window.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(2);
        var probe = Environment.GetEnvironmentVariable("SUMAFILE_PILOT_SMOKE");
        var smoke = probe is "1" or "parked" or "completed";
        var operation = Environment.GetEnvironmentVariable("SUMAFILE_PILOT_SMOKE_ID");
        var remaining = 10;
        timer.Tick += (_, _) =>
        {
            if (smoke && (!window.ReadyForSmoke || (probe != "1" &&
                (!Guid.TryParseExact(operation, "N", out var id) || !window.ShowsSmokeCopy(id, probe == "parked")))))
            {
                if (--remaining == 0) window.Close();
                return;
            }
            pulse.Set();
            if (smoke && probe != "parked") window.Close();
        };
        window.Closed += (_, _) =>
        {
            timer.Stop();
            pulse.Dispose();
        };
        timer.Start();
        if (smoke) window.AppWindow.Move(new Windows.Graphics.PointInt32(-30000, -30000));
        return window;
    }
}
