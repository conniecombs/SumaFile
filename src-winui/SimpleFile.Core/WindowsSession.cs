using System.Runtime.InteropServices;

namespace SimpleFile.Core;

// Windows can end the session at any point, without a final callback.
// Check again immediately before launch, including after a retry delay.
internal static class WindowsSession
{
    private const int SmShuttingDown = 0x2000;
    internal static bool Ending => GetSystemMetrics(SmShuttingDown) != 0;

    internal static void RequireLaunch()
    {
        if (Ending) throw new IOException("Windows is ending this session. Reopen SumaFile after signing in.");
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetrics(int index);
}
