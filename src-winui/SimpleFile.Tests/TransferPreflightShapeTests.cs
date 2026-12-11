using Xunit;
using static SimpleFile.Tests.UiAuditSprint3Tests;

namespace SimpleFile.Tests;

/// <summary>
/// The check before a transfer starts, in the window. WinUI code cannot run in a test, so these read it.
/// </summary>
public class TransferPreflightShapeTests
{
    private static string Window() => Read("MainWindow.Transfer.cs").ReplaceLineEndings("\n");

    [Fact]
    public void ATaskAsksBeforeItsFirstConflictQuestion()
    {
        var run = Slice(Window(), "private async Task<TransferOperationStatus> RunTransferOperationAsync(", "\n    }\n");

        var asked = run.IndexOf("ConfirmPreflightAsync(", StringComparison.Ordinal);
        var conflicts = run.IndexOf("ChooseConflictActionAsync(", StringComparison.Ordinal);
        Assert.True(asked >= 0 && asked < conflicts, "the check comes first");
        Assert.Contains("return TransferOperationStatus.Cancelled;", run[asked..conflicts]);
    }

    [Fact]
    public void TheDialogIsShownOnlyForFindingsAndCancelIsItsDefault()
    {
        var confirm = Slice(Window(), "private async Task<bool> ConfirmPreflightAsync(", "\n    }\n");
        Assert.Contains("PreflightTransferAsync(", confirm);
        Assert.Contains("TransferPreflightText.Lines(", confirm);
        // Nothing found: no dialog.
        Assert.Contains("return lines.Count == 0 || await AskAboutPreflightAsync(", confirm);

        var ask = Slice(Window(), "private async Task<bool> AskAboutPreflightAsync(", "\n    }\n");
        Assert.Contains("TransferPreflightText.Title(move)", ask);
        Assert.Contains("PrimaryButtonText = \"Continue anyway\"", ask);
        Assert.Contains("CloseButtonText = \"Cancel\"", ask);
        Assert.Contains("DefaultButton = ContentDialogButton.Close", ask);
        Assert.Contains("_transferPromptGate.WaitAsync(", ask);
        Assert.Contains("DialogHost.ShowAsync(dialog)", ask);
        Assert.Contains("return answer == ContentDialogResult.Primary;", ask);
    }

    /// <summary>The check and its dialog run in the UI smoke, against the real file service.</summary>
    [Fact]
    public void TheUiSmokeAsksTheServiceAndOpensTheDialog()
    {
        var smoke = Read("MainWindow.UiSmoke.TransferPreflight.cs").ReplaceLineEndings("\n");
        Assert.Contains("PreflightTransferAsync(", smoke);
        Assert.Contains("AskAboutPreflightAsync(", smoke);
        Assert.Contains("SmokeOpenDialogAsync(", smoke);
        Assert.Contains("scenario = \"transfer-preflight\"", smoke);
        var stages = Read("MainWindow.UiSmoke.cs").ReplaceLineEndings("\n");
        Assert.Contains("await CheckpointAsync(\"transfer-preflight\");", stages);
        Assert.Contains("await SmokeTransferPreflightAsync(", stages);
    }

    /// <summary>A file service that cannot be asked does not stop a transfer: the engine has its own checks.</summary>
    [Fact]
    public void AServiceThatCannotBeAskedDoesNotStopTheTransfer()
    {
        var confirm = Slice(Window(), "private async Task<bool> ConfirmPreflightAsync(", "\n    }\n");

        var caught = confirm.IndexOf("catch (Exception", StringComparison.Ordinal);
        Assert.True(caught >= 0);
        Assert.Contains("return true;", confirm[caught..]);
        Assert.Contains("catch (OperationCanceledException)", confirm[..caught]);
    }
}
