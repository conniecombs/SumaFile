using System.Runtime.InteropServices;

namespace SimpleFile.Core;

// Inspect authenticated pilot packages with the Windows Installer database API.
// No installation session, UI, action, registration or transform is run here.
internal static class PilotMsiDatabase
{
    private const string RegistryKey = @"Software\SumaFile\WinUI-LifecycleSmoke";
    private const uint NoMoreItems = 259;

    internal static PilotMsiPackage Read(string path)
    {
        using var pinned = FileRevision.OpenOrdinaryFile(path);
        if (!FileRevision.IsPlainInventoryFile(pinned.SafeFileHandle) ||
            !Path.IsPathFullyQualified(path) || !path.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
            throw Invalid();
        Check(MsiOpenDatabaseW(path, 0, out var db)); // MSIDBOPEN_READONLY
        try
        {
            var properties = Rows(db, "SELECT `Property`,`Value` FROM `Property`", 2, 128);
            string Property(string name) => Unique(properties, name, 0)[1];
            var version = Property("ProductVersion");
            var upgrade = Property("UpgradeCode");
            var rules = Rows(db, "SELECT `UpgradeCode`,`VersionMin`,`VersionMax`,`Attributes`,`ActionProperty` FROM `Upgrade`", 5, 2);
            var conditions = Rows(db, "SELECT `Condition` FROM `LaunchCondition`", 1, 8);
            var actions = Rows(db, "SELECT `Action`,`Sequence`,`Condition` FROM `InstallExecuteSequence`", 3, 160);
            int Sequence(string action)
            {
                var row = Unique(actions, action, 0);
                return row[2] == "" && int.TryParse(row[1], out var order) && order > 0 ? order : throw Invalid();
            }
            // Test databases always contain a blocking launch condition. Require
            // it in addition to the real WiX upgrade and downgrade policies.
            if (!conditions.Any(r => r[0] == "0") || Sequence("LaunchConditions") >= Sequence("InstallInitialize") ||
                !conditions.Any(r => r[0] == "NOT WIX_DOWNGRADE_DETECTED") ||
                !rules.Any(r => r.SequenceEqual([upgrade, "", version, "1", "WIX_UPGRADE_DETECTED"])) ||
                !rules.Any(r => r.SequenceEqual([upgrade, version, "", "2", "WIX_DOWNGRADE_DETECTED"])) ||
                Sequence("AppSearch") >= Sequence("LaunchConditions") ||
                Sequence("FindRelatedProducts") >= Sequence("LaunchConditions") ||
                Sequence("LaunchConditions") >= Sequence("MigrateFeatureStates") ||
                Sequence("MigrateFeatureStates") >= Sequence("RemoveExistingProducts") ||
                properties.Any(p => p[0] is "ALLUSERS" or "MSIINSTALLPERUSER") ||
                Property("INSTALLLEVEL") != "1" || Property("ARPNOREPAIR") != "1") throw Invalid();

            var registry = Rows(db, "SELECT `Root`,`Key`,`Name`,`Value`,`Component_` FROM `Registry`", 5, 16);
            var locator = Rows(db, "SELECT `Signature_`,`Root`,`Key`,`Name`,`Type` FROM `RegLocator`", 5, 8);
            var search = Rows(db, "SELECT `Property`,`Signature_` FROM `AppSearch`", 2, 8);
            if (!registry.Any(r => r.SequenceEqual(["1", RegistryKey, "InstallDir", "[INSTALLDIR]", "InstallDirMemory"])) ||
                !registry.Any(r => r.SequenceEqual(["1", RegistryKey, "StartMenuShortcut", "#1", "ApplicationShortcut"])) ||
                !locator.Any(r => r.SequenceEqual(["RememberedInstallDir", "1", RegistryKey, "InstallDir", "2"])) ||
                !search.Any(r => r.SequenceEqual(["INSTALLDIR", "RememberedInstallDir"]))) throw Invalid();

            var components = Rows(db, "SELECT `Component`,`ComponentId` FROM `Component`", 2, 32);
            var features = Rows(db, "SELECT `Feature`,`Feature_Parent`,`Level`,`Attributes` FROM `Feature`", 4, 7);
            var links = Rows(db, "SELECT `Feature_`,`Component_` FROM `FeatureComponents`", 2, 10);
            if (features.Count != 7 || components.Count != 10 || links.Count != 10) throw Invalid();
            foreach (var row in features)
            {
                var main = row[0] == "MainFeature";
                var optional = row[0] is "TextInspector" or "FileMix" or "IntelligentAutoTagger";
                if (row[1] != (main ? "" : "MainFeature") || row[2] != (optional ? "2" : "1") ||
                    row[3] != (main ? "24" : "8")) throw Invalid();
                string[] expected = main
                    ? ["ApplicationShortcut", "InstallDirMemory", "Fixture_SimpleFileWinUIFiles", "Fixture_SetupPluginFiles"]
                    : [$"Fixture_{row[0]}PluginFiles"];
                foreach (var component in expected)
                    if (Unique(links, component, 1)[0] != row[0]) throw Invalid();
            }
            return new(Id(Property("ProductCode")), Id(upgrade), version, Property("ProductName"),
                Property("Manufacturer"), true, true, features.Select(r => r[0]).ToArray(),
                Id(Unique(components, "InstallDirMemory", 0)[1]), Id(Unique(components, "ApplicationShortcut", 0)[1]));
        }
        finally { MsiCloseHandle(db); }
    }

    private static Guid Id(string value) => Guid.TryParseExact(value, "B", out var id) && id != Guid.Empty
        ? id : throw Invalid();

    private static string[] Unique(List<string[]> rows, string value, int index) =>
        rows.Where(row => row[index] == value).Take(2).ToArray() is [var match] ? match : throw Invalid();

    private static List<string[]> Rows(uint db, string sql, int fields, int limit)
    {
        Check(MsiDatabaseOpenViewW(db, sql, out var view));
        try
        {
            Check(MsiViewExecute(view, 0));
            var rows = new List<string[]>();
            var buffer = new char[2048];
            while (true)
            {
                var status = MsiViewFetch(view, out var record);
                if (status == NoMoreItems) return rows;
                Check(status);
                try
                {
                    if (rows.Count == limit) throw Invalid();
                    var row = new string[fields];
                    for (var i = 0; i < fields; i++)
                    {
                        var length = (uint)buffer.Length;
                        Check(MsiRecordGetStringW(record, (uint)i + 1, buffer, ref length));
                        row[i] = new string(buffer, 0, checked((int)length));
                    }
                    rows.Add(row);
                }
                finally { MsiCloseHandle(record); }
            }
        }
        finally { MsiCloseHandle(view); }
    }

    private static InvalidDataException Invalid() => new("Unexpected Windows Installer pilot database.");
    private static void Check(uint status)
    {
        if (status != 0) throw new InvalidDataException($"Windows Installer database read failed ({status}).");
    }

    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint MsiOpenDatabaseW(string path, nint persist, out uint database);
    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint MsiDatabaseOpenViewW(uint database, string query, out uint view);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiViewExecute(uint view, uint parameters);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiViewFetch(uint view, out uint record);
    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint MsiRecordGetStringW(uint record, uint field, [Out] char[] buffer, ref uint length);
    [DllImport("msi.dll", ExactSpelling = true)]
    private static extern uint MsiCloseHandle(uint handle);
}
