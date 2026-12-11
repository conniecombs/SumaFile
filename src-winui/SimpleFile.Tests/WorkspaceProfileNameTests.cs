using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// The name a duplicated or new profile gets. A name is at most 80 characters, and a profile whose name is
/// taken is left out when the profiles are saved: the name that is handed out has to be free as it is stored.
/// </summary>
public sealed class WorkspaceProfileNameTests
{
    private static WorkspaceProfile Named(string name) => new() { Id = WorkspaceProfilesDocument.NewId(), Name = name };

    [Fact]
    public void AFreeNameIsKept_AndATakenOneGetsANumber()
    {
        WorkspaceProfile[] profiles = [Named("Work"), Named("Work 2")];

        Assert.Equal("Home", WorkspaceProfileService.UniqueName("  Home ", profiles));
        Assert.Equal("work 3", WorkspaceProfileService.UniqueName("work", profiles));
        Assert.Equal("Profile", WorkspaceProfileService.UniqueName(" ", profiles));
    }

    /// <summary>
    /// The copy of a profile whose name is as long as a name may be: "name copy" is cut back to the name
    /// itself, and "name 2" was cut back to it again when it was stored, so the copy was dropped on save
    /// while the app said it had been made.
    /// </summary>
    [Fact]
    public void ANameAtTheLimitStillGetsANameThatIsFreeAsItIsStored()
    {
        var longest = new string('n', 80);
        WorkspaceProfile[] profiles = [Named(longest)];

        var copy = WorkspaceProfileService.UniqueName(longest + " copy", profiles);

        Assert.Equal(copy, WorkspaceProfilesDocument.NormalizeName(copy));
        Assert.True(copy.Length <= 80);
        Assert.NotEqual(longest, copy, StringComparer.OrdinalIgnoreCase);
        Assert.EndsWith(" 2", copy, StringComparison.Ordinal);

        // And the next copy does not land on the first one.
        var next = WorkspaceProfileService.UniqueName(longest + " copy", [.. profiles, Named(copy)]);
        Assert.NotEqual(copy, next, StringComparer.OrdinalIgnoreCase);
        Assert.EndsWith(" 3", next, StringComparison.Ordinal);
    }
}
