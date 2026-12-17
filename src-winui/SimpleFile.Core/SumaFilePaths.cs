namespace SimpleFile.Core;

/// <summary>Uses the same explicit, absolute profile override as the file service.</summary>
public static class SumaFilePaths
{
    public static string DataDirectory
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("SIMPLEFILE_APP_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathFullyQualified(configured))
                return Path.GetFullPath(configured);
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(string.IsNullOrWhiteSpace(root) ? Path.GetTempPath() : root, "SumaFile");
        }
    }

    // The project launcher keeps WebView data, optional packages and
    // temporary files next to its profile. Leave the whole private area out
    // when the containing project or drive is selected for indexing.
    internal static string IndexExclusion => PrivateArea(DataDirectory);

    internal static string PrivateArea(string data)
    {
        var path = Path.TrimEndingDirectorySeparator(data);
        var parent = Path.GetDirectoryName(path);
        return parent is not null && Path.GetFileName(path).Equals("profile", StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(parent).Equals(".sumafile-local", StringComparison.OrdinalIgnoreCase) ? parent : path;
    }
}
