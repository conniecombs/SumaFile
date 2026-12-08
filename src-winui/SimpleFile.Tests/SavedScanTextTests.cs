using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;
using static SimpleFile.Tests.UiAuditSprint3Tests;

namespace SimpleFile.Tests;

/// <summary>
/// The question before a copy whose folders an earlier copy finished: whether to go by what that copy saved, or
/// to read everything again.
/// </summary>
public class SavedScanTextTests
{
    // 7 December 2026, noon UTC.
    private const ulong Written = 1_796_644_800;

    private static SavedScans Saved(ulong selected, ulong whole, ulong folders) =>
        new() { Selected = selected, Whole = whole, Folders = folders, Written = Written };

    /// <summary>The app asks only when an earlier copy saved something for this one.</summary>
    [Fact]
    public void TheQuestionIsAskedOnlyWhenSomethingWasSaved()
    {
        Assert.False(SavedScanText.Asks(null));
        Assert.False(SavedScanText.Asks(new TransferPreflight()));
        Assert.False(SavedScanText.Asks(new TransferPreflight { SavedScan = Saved(1, 0, 0) }));
        Assert.True(SavedScanText.Asks(new TransferPreflight { SavedScan = Saved(1, 0, 3) }));
        Assert.True(SavedScanText.Asks(new TransferPreflight { SavedScan = Saved(300, 212, 9000) }));
    }

    /// <summary>
    /// The question says how much was finished and when, and what "not looked at" costs: a change made since
    /// is not noticed.
    /// </summary>
    [Fact]
    public void TheQuestionSaysHowMuchWasFinishedAndWhatSkippingCosts()
    {
        const string cost =
            "Folders that were finished are not looked at: files added to them at the source since, or removed at the destination, are not noticed.";

        Assert.Equal(
            "212 of the 300 selected folders were finished on 7 December. " + cost,
            SavedScanText.Question(Saved(300, 212, 9000), 300, TimeZoneInfo.Utc));
        Assert.Equal(
            "The selected folder was finished on 7 December. " + cost,
            SavedScanText.Question(Saved(1, 1, 40), 1, TimeZoneInfo.Utc));
        // None of the selected folders is whole, but folders below them are finished.
        Assert.Equal(
            "An earlier copy finished 1,250 folders of this selection on 7 December. " + cost,
            SavedScanText.Question(Saved(3, 0, 1250), 3, TimeZoneInfo.Utc));
        Assert.Equal(
            "An earlier copy finished 1 folder of this selection on 7 December. " + cost,
            SavedScanText.Question(Saved(1, 0, 1), 1, TimeZoneInfo.Utc));
    }

    /// <summary>Reading everything is the default: it never misses a change.</summary>
    [Fact]
    public void ReadEverythingIsTheDefaultAnswer()
    {
        Assert.Equal("Read everything", SavedScanText.ReadEverything);
        Assert.Equal("Skip finished folders", SavedScanText.SkipFinished);
        Assert.Equal("Cancel", SavedScanText.Cancel);
        Assert.Equal("An earlier copy finished part of this", SavedScanText.Title);

        var ask = Slice(
            Read("MainWindow.Transfer.cs").ReplaceLineEndings("\n"),
            "private async Task<bool?> AskAboutSavedScanAsync(",
            "\n    }\n");
        Assert.Contains("SavedScanText.Question(saved, selected)", ask);
        Assert.Contains("PrimaryButtonText = SavedScanText.ReadEverything", ask);
        Assert.Contains("SecondaryButtonText = SavedScanText.SkipFinished", ask);
        Assert.Contains("CloseButtonText = SavedScanText.Cancel", ask);
        Assert.Contains("DefaultButton = ContentDialogButton.Primary", ask);
        Assert.Contains("_transferPromptGate.WaitAsync(", ask);
        Assert.Contains("ContentDialogResult.Primary => false", ask);
        Assert.Contains("ContentDialogResult.Secondary => true", ask);
        Assert.Contains("_ => null", ask);
    }

    /// <summary>
    /// A copy the user starts is asked. The same job going on is not, and goes by the saved scan: a transfer
    /// that is continued, a copy from a comparison's result, and every pass after the first (Retry). A move is
    /// never asked and never goes by one.
    /// </summary>
    [Fact]
    public void ACopyTheUserStartsIsAskedAndTheSameJobGoingOnIsNot()
    {
        var run = Slice(
            Read("MainWindow.Transfer.cs").ReplaceLineEndings("\n"),
            "private async Task<TransferOperationStatus> RunTransferOperationAsync(",
            "\n    }\n");

        Assert.Contains("var useSavedScan = !move && (startItems is not null || decidedAction is not null);", run);
        Assert.Contains("if (!move && !useSavedScan && SavedScanText.Asks(preflight))", run);
        Assert.Contains("await AskAboutSavedScanAsync(preflight!.SavedScan, sources.Length, cancellationToken)", run);
        // The first pass by the answer, a pass of exact items (Retry, Continue) always.
        Assert.Contains("cancellationToken, tuning, operation.PolicyOverride, useSavedScan: true);", run);
        Assert.Contains("cancellationToken, tuning, operation.PolicyOverride, useSavedScan);", run);
        // The question comes before the one about conflicts, and Cancel ends the task.
        var asked = run.IndexOf("AskAboutSavedScanAsync(", StringComparison.Ordinal);
        var conflicts = run.IndexOf("ChooseConflictActionAsync(", StringComparison.Ordinal);
        Assert.True(asked > 0 && asked < conflicts);
        Assert.Contains("return TransferOperationStatus.Cancelled;", run[asked..conflicts]);
    }

    /// <summary>
    /// The file service asks for the saved scan through the pipe when it is told to, for a selection and for
    /// exact items, and never for a move.
    /// </summary>
    [Fact]
    public async Task ACopyAsksForTheSavedScanWhenToldTo()
    {
        var asked = new List<string>();
        var ipc = new ConfigurableIpc
        {
            CopyWithProgressHandler = (_, _, _, action, _) => { asked.Add($"plain {action}"); return Task.FromResult(Array.Empty<TransferResult>()); },
            CopyWithSavedScanHandler = (_, _, _, action, _) => { asked.Add($"saved {action}"); return Task.FromResult(Array.Empty<TransferResult>()); },
            CopyItemsWithProgressHandler = (_, _, _, _) => { asked.Add("plain items"); return Task.FromResult(Array.Empty<TransferResult>()); },
            CopyItemsWithSavedScanHandler = (_, _, _, _) => { asked.Add("saved items"); return Task.FromResult(Array.Empty<TransferResult>()); },
        };
        var service = new FileOperationService(ipc);
        TransferItemRequest[] items = [new() { Source = @"D:\a", Destination = @"E:\a", Action = "error" }];

        await service.CopyAsync([@"D:\a"], @"E:\", "skip");
        await service.CopyAsync([@"D:\a"], @"E:\", "skip", useSavedScan: true);
        await service.CopyItemsAsync(items, @"E:\");
        await service.CopyItemsAsync(items, @"E:\", useSavedScan: true);

        Assert.Equal(["plain skip", "saved skip", "plain items", "saved items"], asked);
    }

    /// <summary>What the pipe carries: the request's field, and the check's answer.</summary>
    [Fact]
    public async Task TheRequestAndTheChecksAnswerTravelThePipe()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var copy = client.CopyWithSavedScanAsync([@"D:\a"], @"E:\", "copy-1", "skip");
        var request = await server.ReadRequestAsync();
        await server.SendResultAsync(request.Id, Array.Empty<object>());
        await copy;
        Assert.Equal("copy_with_progress", request.Method);
        var parameters = Assert.IsType<System.Text.Json.JsonElement>(request.Params);
        Assert.Equal("use", parameters.GetProperty("savedScan").GetString());
        Assert.Equal("skip", parameters.GetProperty("conflictAction").GetString());

        var check = client.PreflightTransferAsync([@"D:\a"], @"E:\", "copy");
        request = await server.ReadRequestAsync();
        await server.SendResultAsync(
            request.Id,
            new
            {
                files = 1, bytes = 1, complete = true, neededBytes = 1, freeBytes = (ulong?)null, fileSystem = "",
                maxFileBytes = (ulong?)null, findings = Array.Empty<object>(),
                savedScan = new { selected = 300, whole = 212, folders = 9000, written = Written },
            });
        var saved = (await check).SavedScan;
        Assert.Equal((300UL, 212UL, 9000UL, Written), (saved.Selected, saved.Whole, saved.Folders, saved.Written));
    }

    /// <summary>The row's tuning line says how many folders are not read because an earlier copy finished them.</summary>
    [Fact]
    public void TheRowSaysHowManyFoldersAreNotRead()
    {
        var operation = new TransferOperationViewModel(false, [@"C:\source"], @"D:\destination", (_, _) => Task.FromResult(TransferOperationStatus.Completed));
        operation.SetOperationId("job");
        var update = System.Text.Json.JsonSerializer.Deserialize<TuningUpdate>(
            """{"operation_id":"job","mode":"automatic","concurrency":16,"explanation":"Measuring files per second","active_files":[],"scan_source":4,"scan_destination":12,"scan_skipped":212}""")!;
        operation.ApplyTuning(update);
        Assert.Equal(
            "Automatic · up to 16 files · Measuring files per second · Reading folders: 4 at the source, 12 at the destination · 212 folders finished earlier are not read",
            operation.TuningText);

        operation.ApplyTuning(new TuningUpdate { OperationId = "job", Concurrency = 16, Explanation = "Measuring files per second", ScanSkipped = 1 });
        Assert.Equal("Automatic · up to 16 files · Measuring files per second · 1 folder finished earlier is not read", operation.TuningText);
    }
}
