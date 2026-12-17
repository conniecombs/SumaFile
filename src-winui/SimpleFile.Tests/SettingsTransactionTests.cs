using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class SettingsTransactionTests
{
    private const string Import = """
        {"format":"sumafile-settings","version":1,"settings":{
            "theme":"dark","confirmDelete":"false","showHidden":"true",
            "defaultIconSize":"broken","lastPath":"private"}}
        """;

    [Fact]
    public async Task ReviewChangesNothingAndCommitAndUndoEachUseOneBatch()
    {
        var ipc = new ConfigurableIpc();
        ipc.Settings["theme"] = "light";
        ipc.Settings["showHidden"] = "true";
        var ops = new FileOperationService(ipc);
        var review = await SettingsArchive.ReviewAsync(ops, Import);
        Assert.Null(review.Error);
        Assert.Equal(1, review.Unchanged);
        Assert.Single(review.Skipped);
        Assert.Equal(1, review.Unknown);
        Assert.Equal(["confirmDelete", "theme"], review.Changes.Select(item => item.Key));
        Assert.Null(review.Changes[0].Before);
        Assert.Equal("light", review.Changes[1].Before);
        Assert.Equal("dark", review.Changes[1].After);
        Assert.Equal(0, ipc.UpdateDbSettingsCalls);
        Assert.Equal("light", ipc.Settings["theme"]);
        Assert.False(await SettingsArchive.CanUndoImportAsync(ops));

        var result = await SettingsArchive.ApplyReviewedAsync(ops, review, ["confirmDelete"], "3.0", DateTimeOffset.Now);
        Assert.Null(result.Error);
        Assert.Equal(1, result.Applied);
        Assert.Single(result.Skipped);
        Assert.Equal(1, result.Unknown);
        Assert.Equal(1, ipc.UpdateDbSettingsCalls);
        Assert.Equal("false", ipc.Settings["confirmDelete"]);
        Assert.Equal("light", ipc.Settings["theme"]);
        Assert.DoesNotContain("lastPath", ipc.Settings.Keys);
        Assert.True(await SettingsArchive.CanUndoImportAsync(ops));

        ipc.Settings["theme"] = "system";
        ipc.Settings["showHidden"] = "false";
        Assert.True(await SettingsArchive.UndoImportAsync(new FileOperationService(ipc)));
        Assert.Equal(2, ipc.UpdateDbSettingsCalls);
        Assert.Equal("system", ipc.Settings["theme"]);
        Assert.Equal("false", ipc.Settings["showHidden"]);
        Assert.DoesNotContain("confirmDelete", ipc.Settings.Keys);
        Assert.DoesNotContain(SettingsArchive.BackupKey, ipc.Settings.Keys);
        Assert.DoesNotContain(SettingsArchive.UnfinishedKey, ipc.Settings.Keys);
        Assert.False(await SettingsArchive.UndoImportAsync(ops));
    }

    [Fact]
    public async Task ReviewCanKeepALaterEditAndUndoTheRestAcrossRestarts()
    {
        var ipc = new ConfigurableIpc();
        ipc.Settings["theme"] = "light";
        var ops = new FileOperationService(ipc);
        Assert.Null(await SettingsArchive.ReviewUndoAsync(ops));
        Assert.Equal(3, (await SettingsArchive.ImportAsync(ops, Import, "3", DateTimeOffset.Now)).Applied);
        ipc.Settings["theme"] = "system";
        var first = (await SettingsArchive.ReviewUndoAsync(ops))!;
        Assert.Equal(3, first.Changes.Count);
        var theme = first.Changes.Single(item => item.Key == "theme");
        Assert.False(theme.MatchesImport);
        Assert.Equal("system", theme.Before);
        Assert.Equal("light", theme.After);
        var automatic = first.Changes.Where(item => item.MatchesImport == true).Select(item => item.Key);
        Assert.Equal(1, await SettingsArchive.RestoreReviewedAsync(ops, first, automatic));
        Assert.DoesNotContain("showHidden", ipc.Settings.Keys);
        Assert.DoesNotContain("confirmDelete", ipc.Settings.Keys);
        Assert.Equal("system", ipc.Settings["theme"]);
        Assert.Equal(2, ipc.UpdateDbSettingsCalls);

        ops = new FileOperationService(ipc);
        var next = (await SettingsArchive.ReviewUndoAsync(ops))!;
        Assert.Equal(theme, Assert.Single(next.Changes));
        Assert.Equal(0, await SettingsArchive.RestoreReviewedAsync(ops, next, ["theme"]));
        Assert.Equal("light", ipc.Settings["theme"]);
        Assert.Null(await SettingsArchive.ReviewUndoAsync(ops));
        Assert.Equal(3, ipc.UpdateDbSettingsCalls);
    }

    [Fact]
    public async Task RestoreNeverAcceptsUnreviewedKeysOrAChangedSnapshot()
    {
        var ipc = new ConfigurableIpc();
        var ops = new FileOperationService(ipc);
        await SettingsArchive.ImportAsync(ops, Import, "3", DateTimeOffset.Now);
        var backup = ipc.Settings[SettingsArchive.BackupKey];
        var review = (await SettingsArchive.ReviewUndoAsync(ops))!;
        await Assert.ThrowsAsync<InvalidDataException>(() => SettingsArchive.RestoreReviewedAsync(ops, review, []));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            SettingsArchive.RestoreReviewedAsync(ops, review, ["lastPath", "theme"]));
        Assert.Equal(1, ipc.UpdateDbSettingsCalls);
        ipc.Settings["theme"] = "light";
        await Assert.ThrowsAsync<IOException>(() => SettingsArchive.RestoreReviewedAsync(ops, review, ["showHidden"]));
        Assert.Equal("light", ipc.Settings["theme"]);
        Assert.Equal("true", ipc.Settings["showHidden"]);
        Assert.Equal(backup, ipc.Settings[SettingsArchive.BackupKey]);
    }

    [Fact]
    public async Task TheReviewNeverMarksLegacyValuesAsSafeToOverwrite()
    {
        var ipc = new ConfigurableIpc();
        var ops = new FileOperationService(ipc);
        ipc.Settings[SettingsArchive.BackupKey] = """
            {"format":"sumafile-settings","version":1,"settings":{"theme":"dark"},"undoKeys":["theme"]}
            """;
        ipc.Settings["theme"] = "light";
        var review = (await SettingsArchive.ReviewUndoAsync(ops))!;
        Assert.Null(Assert.Single(review.Changes).MatchesImport);
        Assert.Equal(0, await SettingsArchive.RestoreReviewedAsync(ops, review, ["theme"]));
        Assert.Equal("dark", ipc.Settings["theme"]);
        Assert.False(await SettingsArchive.CanUndoImportAsync(ops));
    }

    [Fact]
    public async Task AlreadyRestoredSettingsCanBeAcknowledgedWithoutChangingTheirValues()
    {
        var ipc = new ConfigurableIpc();
        var ops = new FileOperationService(ipc);
        await SettingsArchive.ImportAsync(ops, Import, "3", DateTimeOffset.Now);
        foreach (var key in new[] { "theme", "showHidden", "confirmDelete" }) ipc.Settings.Remove(key);
        var review = (await SettingsArchive.ReviewUndoAsync(ops))!;
        Assert.Empty(review.Changes);
        Assert.Equal(3, review.Unchanged);
        Assert.Equal(0, await SettingsArchive.RestoreReviewedAsync(ops, review, []));
        Assert.Empty(ipc.Settings);
    }

    [Fact]
    public async Task ACompetingEditDuringReviewPreservesBothTheEditAndThePreviousUndo()
    {
        var ipc = new ConfigurableIpc();
        ipc.Settings[SettingsArchive.BackupKey] = Import;
        var ops = new FileOperationService(ipc);
        var review = await SettingsArchive.ReviewAsync(ops, Import);
        ipc.Settings["theme"] = "system";
        var result = await SettingsArchive.ApplyReviewedAsync(ops, review, ["theme", "confirmDelete"], "3", DateTimeOffset.Now);
        Assert.Equal(0, result.Applied);
        Assert.Contains("another window", result.Error);
        Assert.Equal("system", ipc.Settings["theme"]);
        Assert.Equal(Import, ipc.Settings[SettingsArchive.BackupKey]);
        Assert.DoesNotContain("confirmDelete", ipc.Settings.Keys);
    }

    [Fact]
    public async Task AConcurrentImportOrUndoCannotOverwriteAnotherWindowsRecoveryCopy()
    {
        var ipc = new ConfigurableIpc();
        var ops = new FileOperationService(ipc);
        ipc.BeforeSettingsUpdate = _ => ipc.Settings[SettingsArchive.BackupKey] = "changed";
        var result = await SettingsArchive.ImportAsync(ops, Import, "3", DateTimeOffset.Now);
        Assert.Contains("another window", result.Error);
        Assert.Equal(0, result.Applied);
        Assert.Single(ipc.Settings);
        ipc.BeforeSettingsUpdate = null;
        Assert.Equal(3, (await SettingsArchive.ImportAsync(ops, Import, "3", DateTimeOffset.Now)).Applied);
        ipc.BeforeSettingsUpdate = _ => ipc.Settings[SettingsArchive.BackupKey] = "changed again";
        await Assert.ThrowsAsync<IOException>(() => SettingsArchive.UndoImportAsync(ops));
        Assert.Equal("changed again", ipc.Settings[SettingsArchive.BackupKey]);
        Assert.Equal("dark", ipc.Settings["theme"]);
        Assert.Equal("true", ipc.Settings["showHidden"]);
    }

    [Theory]
    [InlineData("lastPath")]
    [InlineData("defaultIconSize")]
    [InlineData("settings.backup.beforeImport")]
    [InlineData("Theme")]
    [InlineData("")]
    public async Task TheReviewDoesNotPermitAdditionalKeys(string key)
    {
        var ipc = new ConfigurableIpc();
        var ops = new FileOperationService(ipc);
        var review = await SettingsArchive.ReviewAsync(ops, Import);
        var result = await SettingsArchive.ApplyReviewedAsync(ops, review, ["theme", key], "3", DateTimeOffset.Now);
        Assert.Equal(0, result.Applied);
        Assert.NotNull(result.Error);
        Assert.Empty(ipc.Settings);
        Assert.Equal(0, ipc.UpdateDbSettingsCalls);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[null]")]
    [InlineData("[\"theme\",\"theme\"]")]
    [InlineData("[\"lastPath\"]")]
    [InlineData("[\"confirmDelete\"]")]
    [InlineData("false")]
    public async Task MalformedUndoScopesCannotDeleteOtherSettings(string keys)
    {
        var ipc = new ConfigurableIpc();
        ipc.Settings["theme"] = "light";
        ipc.Settings[SettingsArchive.BackupKey] = """
            {"format":"sumafile-settings","version":1,"settings":{"theme":"dark"},"undoKeys":
            """ + keys + "}";
        var ops = new FileOperationService(ipc);
        Assert.False(await SettingsArchive.CanUndoImportAsync(ops));
        Assert.False(await SettingsArchive.UndoImportAsync(ops));
        Assert.Equal(0, ipc.UpdateDbSettingsCalls);
        Assert.Equal("light", ipc.Settings["theme"]);
    }

    [Theory]
    [InlineData("automation.workflows.v1", "[{}]")]
    [InlineData("automation.workflows.v1", "null")]
    [InlineData("sync.pairs.v1", "[null]")]
    [InlineData("sync.pairs.v1", "[{\"Id\":\"d99e196b-8d14-42d1-9fe9-8523f1c6d37c\",\"Name\":\"Same\",\"Left\":\"C:\\\\Test\",\"Right\":\"C:\\\\Test\"}]")]
    [InlineData("transfer.policy", "{\"manualConcurrency\":false}")]
    [InlineData("shortcutOverrides", "{\"file.rename\":[\"Ctrl+1\"]}")]
    public void BadLibrariesAreSkippedWithoutRejectingTheOtherSettings(string key, string value)
    {
        var text = SettingsArchive.Write(new Dictionary<string, string?> { [key] = value, ["theme"] = "light" },
            "3", DateTimeOffset.Now);
        var result = SettingsArchive.Read(text);
        Assert.Null(result.Error);
        Assert.Equal("theme", Assert.Single(result.Accepted).Key);
        Assert.Equal(key, Assert.Single(result.Skipped).Key);
    }

    [Fact]
    public async Task WorkflowAndShortcutConflictsAreCheckedAgainstOnlyTheSelection()
    {
        var ipc = new ConfigurableIpc();
        var ops = new FileOperationService(ipc);
        var workflow = new Workflow
        {
            Name = "Collect paths", Shortcut = "Ctrl+Alt+Y", Steps = [new(WorkflowAction.Clipboard, "{path}")],
        };
        var text = SettingsArchive.Write(new Dictionary<string, string?>
        {
            [Workflow.SettingKey] = System.Text.Json.JsonSerializer.Serialize(new[] { workflow }),
            [KeyboardShortcutMap.SettingsKey] = """{"command.file-parts":["Ctrl+Alt+Y"]}""",
        }, "3", DateTimeOffset.Now);
        var review = await SettingsArchive.ReviewAsync(ops, text);
        Assert.Equal(2, review.Changes.Count);
        var both = await SettingsArchive.ApplyReviewedAsync(ops, review,
            [Workflow.SettingKey, KeyboardShortcutMap.SettingsKey], "3", DateTimeOffset.Now);
        Assert.Contains("conflict", both.Error);
        Assert.Empty(ipc.Settings);
        var one = await SettingsArchive.ApplyReviewedAsync(ops, review, [Workflow.SettingKey], "3", DateTimeOffset.Now);
        Assert.Equal(1, one.Applied);
        Assert.Equal(workflow.Id, Assert.Single(await Workflow.LoadAsync(ops)).Id);
        Assert.True(await SettingsArchive.UndoImportAsync(ops));
        Assert.Empty(ipc.Settings);
    }

    [Fact]
    public void CorruptUnicodeIsReportedWithoutThrowing()
    {
        var broken = """{"format":"sumafile-settings","version":1,"settings":{"customPath":"\uD800"}}""";
        Assert.NotNull(SettingsArchive.Read(broken).Error);
    }

    [Fact]
    public async Task AFailedWriteDoesNotLeaveADirtySettingMarkedAsSaved()
    {
        var ipc = new ConfigurableIpc();
        var ops = new FileOperationService(ipc);
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), ops);
        await workspace.InitializeAsync();
        ipc.BeforeSettingsUpdate = _ => throw new IOException("Interrupted");
        await Assert.ThrowsAsync<IOException>(() => workspace.SaveUiSettingsAsync());
        ipc.BeforeSettingsUpdate = null;
        await workspace.SaveUiSettingsAsync();
        Assert.Equal("system", ipc.Settings["theme"]);
        Assert.Equal("false", ipc.Settings["showHidden"]);
        Assert.Equal(2, ipc.UpdateDbSettingsCalls);
        await workspace.SaveUiSettingsAsync();
        Assert.Equal(2, ipc.UpdateDbSettingsCalls);
    }
}
