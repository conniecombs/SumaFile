using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class LocalCopyWorkspaceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sumafile-workspace-").FullName;
    private string Profile => Path.Combine(_root, "profile");
    private string Current => Path.Combine(Profile, PilotWorkspaceCheckpoint.FileName);
    private string Input => Path.Combine(_root, "input");
    private string Output => Path.Combine(_root, "output");
    private WorkspaceLayout Layout => new() { Primary = new() { Path = Input } };
    private byte[] Key => Encoding.UTF8.GetBytes("SumaFile.workspace.v1\0" + PilotEndpoint.Identity(Profile));

    public LocalCopyWorkspaceTests() => Directory.CreateDirectory(Profile);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void CapturedTabsAndOperationIdsArePassiveEvenWithMissingFolders()
    {
        var primary = new ExplorerPane(PaneId.Primary) { Path = Input, View = "tiles" };
        var secondary = new ExplorerPane(PaneId.Secondary) { Path = Output };
        primary.EnsureActiveTab();
        secondary.EnsureActiveTab();
        const string credential = "sftp://user:secret@example.invalid";
        var other = ExplorerPane.CreateTab(Output);
        other.Pinned = true;
        other.History.Add(credential);
        other.Title = credential;
        other.Id = credential;
        primary.Tabs.Insert(0, other);
        var layout = new WorkspaceLayoutController().CaptureLayout(true, PaneId.Secondary, "name", true, primary, secondary);
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid()];
        PilotWorkspaceCheckpoint.Save(Profile, layout, ids);

        var bytes = File.ReadAllBytes(Current);
        var json = ProtectedData.Unprotect(bytes, Key, DataProtectionScope.CurrentUser);
        Assert.DoesNotContain("secret", Encoding.UTF8.GetString(json));
        var result = PilotWorkspaceCheckpoint.Load(Profile);
        var restored = Assert.IsType<WorkspaceLayout>(result.Layout);
        Assert.Equal(ids, result.OperationIds);
        Assert.False(result.FromBackup);
        Assert.True(restored.DualPaneEnabled);
        Assert.Equal(PaneId.Secondary, restored.ActivePane);
        Assert.Equal(Output, restored.Secondary.Path);
        Assert.Equal(Input, restored.Primary.Path);
        Assert.Equal("tiles", restored.Primary.View);
        Assert.Equal([Output, Input], restored.Primary.Tabs.Select(tab => tab.Path));
        Assert.True(restored.Primary.Tabs[0].Pinned);
        Assert.Equal(restored.Primary.Tabs[1].Id, restored.Primary.ActiveTabId);
        Assert.All(restored.Primary.Tabs, tab => Assert.Empty(tab.History));
        Assert.False(Directory.Exists(Input));
        Assert.False(Directory.Exists(Output));
        Assert.Equal(bytes, File.ReadAllBytes(Current));
        Assert.Equal(Current, Assert.Single(Directory.EnumerateFileSystemEntries(Profile)));
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("oversized")]
    [InlineData("unknown-version")]
    [InlineData("invalid-tab")]
    [InlineData("escaped-folder")]
    public void OnlyACompleteValidGenerationCanReplaceTheBackup(string fault)
    {
        var first = Guid.NewGuid();
        PilotWorkspaceCheckpoint.Save(Profile, Layout, [first]);
        var later = new WorkspaceLayout { Primary = new() { Path = Output } };
        PilotWorkspaceCheckpoint.Save(Profile, later, [Guid.NewGuid()]);
        var backup = File.ReadAllBytes(Current + ".bak");
        var json = JsonNode.Parse(ProtectedData.Unprotect(File.ReadAllBytes(Current), Key,
            DataProtectionScope.CurrentUser))!;
        if (fault == "unknown-version") json["Version"] = 123;
        if (fault == "invalid-tab") json["Primary"]!["Active"] = -1;
        if (fault == "escaped-folder") json["Primary"]!["Tabs"]![0]!["Folder"] = @"..\other";
        File.WriteAllBytes(Current, fault switch
        {
            "corrupt" => new byte[] { 1, 2, 3 },
            "oversized" => new byte[32769],
            _ => ProtectedData.Protect(Encoding.UTF8.GetBytes(json.ToJsonString()), Key, DataProtectionScope.CurrentUser),
        });
        var restored = PilotWorkspaceCheckpoint.Load(Profile);
        Assert.True(restored.FromBackup);
        Assert.Equal(first, Assert.Single(restored.OperationIds));
        Assert.Equal(Input, restored.Layout!.Primary.Path);
        var invalid = File.ReadAllBytes(Current);
        var latest = Guid.NewGuid();
        PilotWorkspaceCheckpoint.Save(Profile, later, [latest]);
        Assert.Equal(backup, File.ReadAllBytes(Current + ".bak"));
        Assert.Equal(latest, Assert.Single(PilotWorkspaceCheckpoint.Load(Profile).OperationIds));
        File.WriteAllBytes(Current, []);
        File.WriteAllBytes(Current + ".bak", invalid);
        var empty = PilotWorkspaceCheckpoint.Load(Profile);
        Assert.Null(empty.Layout);
        Assert.Empty(empty.OperationIds);
        Assert.False(empty.FromBackup);
    }

    [Fact]
    public void FailedBackupPublicationLeavesTheCurrentSnapshotIntact()
    {
        var id = Guid.NewGuid();
        PilotWorkspaceCheckpoint.Save(Profile, Layout, [id]);
        var original = File.ReadAllBytes(Current);
        Directory.CreateDirectory(Current + ".bak");
        Assert.Throws<IOException>(() => PilotWorkspaceCheckpoint.Save(Profile, Layout, [Guid.NewGuid()]));
        Assert.Equal(original, File.ReadAllBytes(Current));
        Assert.Equal(id, Assert.Single(PilotWorkspaceCheckpoint.Load(Profile).OperationIds));
        Assert.Equal(Current, Assert.Single(Directory.EnumerateFiles(Profile)));
    }

    [Fact]
    public void InvalidCaptureAndRecordsCopiedAcrossProfilesNeverSupplyAnOperation()
    {
        var id = Guid.NewGuid();
        PilotWorkspaceCheckpoint.Save(Profile, Layout, [id]);
        var valid = File.ReadAllBytes(Current);
        foreach (var path in new[] { @"\\server\share", "sftp://user:secret@example.invalid", Input + @"\..\other", Profile })
            Assert.Throws<InvalidDataException>(() => PilotWorkspaceCheckpoint.Save(Profile,
                new() { Primary = new() { Path = path } }, [id]));
        Assert.Throws<InvalidDataException>(() => PilotWorkspaceCheckpoint.Save(Profile, Layout, [Guid.Empty]));
        Assert.Throws<InvalidDataException>(() => PilotWorkspaceCheckpoint.Save(Profile, Layout, [id, id]));
        Assert.Throws<InvalidDataException>(() => PilotWorkspaceCheckpoint.Save(Profile, Layout,
            Enumerable.Range(0, 65).Select(_ => Guid.NewGuid()).ToArray()));
        var inconsistent = Layout;
        inconsistent.Primary.ActiveTabId = "a";
        inconsistent.Primary.Tabs.Add(new() { Id = "a", Path = Output });
        Assert.Throws<InvalidDataException>(() => PilotWorkspaceCheckpoint.Save(Profile, inconsistent, [id]));
        Assert.Equal(valid, File.ReadAllBytes(Current));
        Assert.False(File.Exists(Current + ".bak"));

        var other = Directory.CreateDirectory(Path.Combine(_root, "other", "profile")).FullName;
        File.Copy(Current, Path.Combine(other, PilotWorkspaceCheckpoint.FileName));
        var result = PilotWorkspaceCheckpoint.Load(other);
        Assert.Null(result.Layout);
        Assert.Empty(result.OperationIds);
    }
}
