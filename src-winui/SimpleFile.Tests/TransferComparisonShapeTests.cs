using Xunit;
using static SimpleFile.Tests.UiAuditSprint3Tests;

namespace SimpleFile.Tests;

/// <summary>
/// "Compare with other pane…" in the window. WinUI code cannot run in a test, so these read it.
/// </summary>
public class TransferComparisonShapeTests
{
    private static string Window() => Read("MainWindow.TransferComparison.cs").ReplaceLineEndings("\n");

    /// <summary>
    /// The command compares the selection with the other pane's folder as a task in the Transfers window, a
    /// row of its own that the file service can pause, and says why when there is nothing to compare with.
    /// </summary>
    [Fact]
    public void TheCommandRunsAComparisonAsATaskInTheTransfersWindow()
    {
        var command = Slice(Window(), "private async Task CompareWithOtherPaneAsync()", "\n    }\n");

        Assert.Contains("workspace.OtherPanePath()", command);
        Assert.Contains("SetStatusText(\"Turn on dual pane to compare with the other pane.\");", command);
        Assert.Contains("PathRules.AllLieDirectlyIn(paths, destination)", command);
        Assert.Contains("_transfer.EnqueueComparison(", command);
        Assert.Contains("TransferComparisonText.RowTitle(paths.Length, destination)", command);
        Assert.Contains("fileOps.CompareAsync(", command);
        Assert.Contains("row.SetOperationId(operationId)", command);
        Assert.Contains("new Progress<ProgressUpdate>(row.ApplyProgress)", command);
        Assert.Contains("new Progress<TuningUpdate>(row.ApplyTuning)", command);
        Assert.Contains("ShowTransferProgressWindow(activate: false);", command);
        // The result is shown only for a comparison that ran to its end, in the window it was started in.
        Assert.Contains("await operation.CompletionTask", command);
        Assert.Contains("status != TransferOperationStatus.Completed", command);
        Assert.Contains("ReferenceEquals(_workspace, workspace)", command);
    }

    /// <summary>
    /// The result: what was read, a row for each class, the rule the classes go by, and three buttons of which
    /// Close is the default. A copy button is there only when it has something to copy.
    /// </summary>
    [Fact]
    public void TheDialogShowsTheClassesAndClosesByDefault()
    {
        var show = Slice(Window(), "private async Task<string?> ShowComparisonAsync(", "\n    }\n");
        Assert.Contains("_transferPromptGate.WaitAsync(cancellationToken)", show);
        Assert.Contains("new TransferComparisonDialog(RootGrid, pickFolder ?? PickFolderAsync)", show);
        Assert.Contains("return await dialog.ShowAsync(found, destination, cancellationToken);", show);
        Assert.Contains("_transferPromptGate.Release();", show);
        var presenter = Read("TransferComparisonDialog.cs").ReplaceLineEndings("\n");
        var dialog = Slice(presenter, "internal async Task<string?> ShowAsync(", "\n    }\n");
        Assert.Contains("XamlRoot = owner.XamlRoot", dialog);
        Assert.Contains("TransferComparisonText.DialogTitle(destination)", dialog);
        Assert.Contains("TransferComparisonText.Read(found)", dialog);
        Assert.Contains("TransferComparisonText.Rows(found.Total)", dialog);
        Assert.Contains("TransferComparisonText.Rule", dialog);
        Assert.Contains("TransferComparisonText.TimesNote(found.Total)", dialog);
        Assert.Contains("TransferComparisonText.NothingToCopy(found.Total)", dialog);
        Assert.Contains("CloseButtonText = TransferComparisonText.Close", dialog);
        Assert.Contains("DefaultButton = ContentDialogButton.Close", dialog);
        Assert.Contains("TransferComparisonText.CanCopyMissing(found.Total)", dialog);
        Assert.Contains("TransferComparisonText.CanCopyDifferent(found.Total)", dialog);
        Assert.Contains("PrimaryButtonText = TransferComparisonText.CopyMissing", dialog);
        Assert.Contains("SecondaryButtonText = TransferComparisonText.CopyMissingAndDifferent", dialog);
        // Three buttons need a wider dialog than the usual one, which cuts the longest label off.
        Assert.Contains("TransferComparisonText.ContentWidth(", dialog);
        Assert.Contains("MinWidth = width", dialog);
        Assert.Contains("dialog.Resources[\"ContentDialogMaxWidth\"] = ", dialog);
        Assert.Contains("DialogHost.ShowAsync(dialog, cancellationToken, hideOnCancellation: true)", dialog);
        Assert.Contains("ContentDialogResult.Primary => TransferComparisonText.ActionForMissing", dialog);
        Assert.Contains("ContentDialogResult.Secondary => TransferComparisonText.ActionForMissingAndDifferent", dialog);
        // Each selected item has its own rows when more than one was compared.
        Assert.Contains("found.Items.Length > 1", dialog);
        // The examples of a class, and how many more there are.
        Assert.Contains("row.More is { } more", presenter);
    }

    /// <summary>
    /// A copy button starts the copy of the same selection to the same folder with its answer already given:
    /// nothing is asked again, and the check before a transfer, which counts every selected byte as needed, is
    /// left out as it is for a transfer that is continued.
    /// </summary>
    [Fact]
    public void ACopyFromTheDialogStartsWithItsAnswer()
    {
        var command = Slice(Window(), "private async Task CompareWithOtherPaneAsync()", "\n    }\n");
        Assert.Contains("await TransferWithConflictAsync(paths, destination, move: false, decidedAction: answer);", command);
    }
}
