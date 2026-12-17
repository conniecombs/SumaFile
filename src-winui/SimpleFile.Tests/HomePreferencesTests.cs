using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class HomePreferencesTests
{
    [Fact]
    public void HomePreservesOrderOnceAndAppendsNewSections()
    {
        var result = new HomePreferences
        {
            Order = [HomeSection.Pairs, HomeSection.Pairs, (HomeSection)999, HomeSection.Recent],
            Hidden = [HomeSection.Activity, HomeSection.Activity], Rows = -5,
        }.Normalize();
        Assert.Equal(HomeSection.Pairs, result.Order[0]);
        Assert.Equal(HomeSection.Recent, result.Order[1]);
        Assert.Equal(Enum.GetValues<HomeSection>().Length, result.Order.Length);
        Assert.Equal(HomeSection.Activity, Assert.Single(result.Hidden));
        Assert.Equal(1, result.Rows);
        Assert.False(result.ShowAtStartup);
    }

    [Fact]
    public void HomePrefersRecentlySavedWorkspacesAndDescribesTemplates()
    {
        var templates = WorkspaceProfileTemplates.All(@"C:\Users\Owner");
        var newer = new WorkspaceProfile { Name = "Current", UpdatedAt = DateTimeOffset.UnixEpoch.AddDays(2) };
        var older = new WorkspaceProfile { Name = "Earlier", UpdatedAt = DateTimeOffset.UnixEpoch.AddDays(1) };
        var visible = new HomePreferences { Rows = 3 }.Workspaces([.. templates, older, newer]).ToList();
        Assert.Equal(["Current", "Earlier", "Standard"], visible.Select(p => p.Name));
        foreach (var profile in templates)
        {
            Assert.DoesNotContain("Owner", HomePreferences.WorkspaceDetail(profile));
            Assert.NotEmpty(HomePreferences.WorkspaceDetail(profile));
        }
        newer.Layout.DualPaneEnabled = true;
        newer.Layout.Primary.Path = @"D:\Studio";
        newer.Layout.Secondary.Path = @"E:\Prints";
        Assert.Equal(@"D:\Studio  ↔  E:\Prints", HomePreferences.WorkspaceDetail(newer));
    }

    [Fact]
    public void OnlyGeneratedSyncFoldersHaveFriendlyRunNames()
    {
        const string run = "2026-12-15 085902Z-18815df9ac094482b5ef296d5cd55235";
        const string parent = @"Z:\Photos\.sumafile-versions";
        var path = Path.Combine(parent, run);
        var (name, caption) = HomePreferences.Folder(path + "\\");
        var instant = new DateTime(2026, 12, 15, 8, 59, 2, DateTimeKind.Utc);
        Assert.Equal($"Sync versions · {instant.ToLocalTime():g}", name);
        Assert.Equal(parent, caption);
        Assert.Equal(("Favorite", path), HomePreferences.Folder(path, "Favorite"));
        Assert.Equal(run, HomePreferences.Folder(Path.Combine(@"Z:\Days", run)).Name);
        var malformed = run.Replace("Z-", "Z_");
        Assert.Equal(malformed, HomePreferences.Folder(Path.Combine(parent, malformed)).Name);
        Assert.Equal(@"Z:\", HomePreferences.Folder(@"Z:\").Caption);
    }
}
