namespace SimpleFile.Tests;

internal static class PowerShellTestHost
{
    // Resolve before starting a probe in the disposable application directory.
    // Never search the test's current directory for an executable.
    internal static string Executable { get; } = FindExecutable();

    private static string FindExecutable()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var folder = directory.Trim('"');
            if (!Path.IsPathFullyQualified(folder)) continue;
            var candidate = Path.Combine(folder, "pwsh.exe");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("Desktop tests require PowerShell 7 (pwsh.exe) on PATH.");
    }
}
