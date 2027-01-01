using System.Security.Cryptography;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Theory]
    [InlineData("fresh")]
    [InlineData("copied")]
    [InlineData("reparented")]
    public async Task ManagedTransactionPortableRejectsReusedPathWithoutCreatingLocks(string replacement)
    {
        var location = PortableLocation();
        using var setup = new ManagedSetup(Path.Combine(location, "pilot-install"));
        await setup.StartPortableAsync();
        var profile = Assert.Single(setup.Profiles);
        await setup.SubmitAsync(profile);
        var consent = setup.Request();
        await InterruptAsync(setup, consent, "Ready");
        var install = setup.Install;
        var member = Assert.Single(install.Read().Members);
        var original = setup.SelectionBytes();

        // Simulate loss of the original path after the engines have exited.
        // The replacement occupies the same name in the temporary workspace.
        var offline = location + "-offline";
        var saved = Path.Combine(offline, "pilot-install");
        Directory.Move(location, offline);
        Directory.CreateDirectory(location);
        switch (replacement)
        {
            case "fresh":
                Directory.CreateDirectory(setup.Root);
                File.WriteAllText(Path.Combine(setup.Root, "other.txt"), "foreign volume");
                break;
            case "copied": CopyPortableFixture(saved, setup.Root); break;
            case "reparented": Directory.Move(saved, setup.Root); break;
        }

        var contents = SnapshotPortableFiles(setup.Root);
        var recovery = await Record.ExceptionAsync(() => install.RecoverAsync(setup.Build));
        Assert.True(recovery is IOException or InvalidDataException or CryptographicException, recovery?.ToString());
        var control = await Record.ExceptionAsync(() => install.ControlAsync(setup.Build, consent, member.Identity,
            Guid.NewGuid(), PilotDrainAction.Status, Guid.Empty, 0, setup.Ct));
        Assert.True(control is IOException or InvalidDataException or CryptographicException, control?.ToString());
        Assert.Equal(contents, SnapshotPortableFiles(setup.Root));
        if (replacement == "fresh")
            Assert.Equal("foreign volume", File.ReadAllText(Path.Combine(setup.Root, "other.txt")));
        if (replacement == "reparented") Directory.Move(setup.Root, saved);
        Directory.Move(location, location + "-replacement");
        Directory.Move(offline, location);

        Assert.Equal(original, setup.SelectionBytes());
        var recovered = await install.RecoverAsync(setup.Build);
        Assert.True(recovered.Phase == PilotPhase.RolledBack, recovered.Result);
        Assert.Equal(setup.Baseline.Digest, recovered.Selected.Digest);
        Assert.Equal(Hash(profile.Input("example.txt")), Hash(profile.Output("example.txt")));
        AssertPortableNeighbors(location);
    }

    private static void CopyPortableFixture(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            Assert.False(entry.Attributes.HasFlag(FileAttributes.ReparsePoint));
            var path = Path.Combine(destination, entry.Name);
            if (entry is DirectoryInfo) CopyPortableFixture(entry.FullName, path);
            else File.Copy(entry.FullName, path);
        }
    }

    private static string[] SnapshotPortableFiles(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(root, path) + " " + Hash(path)).ToArray();

    [Theory]
    [InlineData("launch.lock", true)]
    [InlineData("selection.lock", true)]
    [InlineData("launch.lock", false)]
    [InlineData("selection.lock", false)]
    [InlineData("drain.lock", false)]
    public async Task ManagedTransactionPortableRequiresEmptyEnrollmentLocks(string name, bool missing)
    {
        var location = PortableLocation();
        using var setup = new ManagedSetup(Path.Combine(location, "pilot-install"));
        await setup.StartPortableAsync(launch: false);
        var before = setup.SelectionBytes();
        var path = Path.Combine(setup.Root, name);
        if (missing) File.Move(path, Path.Combine(location, "saved.lock"));
        else File.WriteAllText(path, "unrelated");
        Assert.Throws<InvalidDataException>(() => setup.Install.Read());
        Assert.Throws<IOException>(() => FileRevision.AcquirePilotTransitionLock(setup.Root, name));
        Assert.Equal(!missing, File.Exists(path));
        if (!missing) Assert.Equal("unrelated", File.ReadAllText(path));
        Assert.Equal(before, setup.SelectionBytes());
        AssertPortableNeighbors(location);
    }

    [Theory]
    [InlineData("member")]
    [InlineData("profile")]
    public async Task ManagedTransactionPortableRefusesForeignProfileOwnership(string change)
    {
        var first = PortableLocation();
        var second = PortableLocation();
        using var owner = new ManagedSetup(Path.Combine(first, "pilot-install"));
        using var rival = new ManagedSetup(Path.Combine(second, "pilot-install"));
        await owner.StartPortableAsync(launch: false);
        await rival.StartPortableAsync(launch: false);
        var a = Assert.Single(owner.Profiles);
        var b = Assert.Single(rival.Profiles);
        var before = rival.SelectionBytes();
        var source = change == "profile" ? a.Profile : Path.Combine(a.Profile, "pilot-member.bin");
        var target = change == "profile" ? b.Profile : Path.Combine(b.Profile, "pilot-member.bin");
        var saved = Path.Combine(second, "saved");
        void Move(string from, string to)
        {
            if (change == "profile") Directory.Move(from, to);
            else File.Move(from, to);
        }
        Move(target, saved);
        Move(source, target);
        var rejected = Record.Exception(() => { using var entry = PilotInstallation.Enter(b.Profile); });
        Assert.True(rejected is IOException or InvalidDataException, rejected?.ToString());
        Assert.Equal(before, rival.SelectionBytes());
        Move(target, source);
        Move(saved, target);

        await owner.LaunchAsync(a);
        await owner.SubmitAsync(a);
        Assert.Equal(Hash(a.Input("example.txt")), Hash(a.Output("example.txt")));
        Assert.False(File.Exists(b.Output("example.txt")));
        using var restored = PilotInstallation.Enter(b.Profile);
        Assert.NotNull(restored);
        AssertPortableNeighbors(first);
        AssertPortableNeighbors(second);
    }

    [Theory]
    [InlineData("selection.lock")]
    [InlineData(PilotPortable.Marker)]
    public async Task ManagedTransactionPortableRechecksOwnershipBeforeFeedPublication(string name)
    {
        var location = PortableLocation();
        using var setup = new ManagedSetup(Path.Combine(location, "pilot-install"));
        await setup.StartPortableAsync(launch: false);
        var generations = setup.GenerationNames();
        var selection = setup.SelectionWithoutFeed();
        var path = Path.Combine(setup.Root, name);
        var saved = Path.Combine(location, "saved");
        var handler = setup.OfferUpdate();
        handler.OnSecondObject = bytes =>
        {
            File.Move(path, saved);
            return Task.FromResult(bytes);
        };
        using var feed = handler.Open();
        Task<PilotRelease> Stage() => setup.Install.StageFeedAsync(setup.Build, feed, true, setup.Ct);
        var error = await Record.ExceptionAsync(Stage);
        Assert.True(error is IOException or InvalidDataException, error?.ToString());
        Assert.False(File.Exists(path));
        Assert.Equal(generations, setup.GenerationNames());
        File.Move(saved, path);
        Assert.Equal(selection, setup.SelectionWithoutFeed());

        handler.OnSecondObject = null;
        var staged = await Stage();
        using var verified = staged.Verify(setup.Root, setup.Publisher, setup.Baseline.Sequence);
        Assert.Equal(selection, setup.SelectionWithoutFeed());
        AssertPortableNeighbors(location);
    }
}
