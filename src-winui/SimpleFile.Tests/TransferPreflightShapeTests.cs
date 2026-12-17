using Xunit;
using static SimpleFile.Tests.UiAuditSprint3Tests;

namespace SimpleFile.Tests;

/// <summary>
/// The check before a transfer starts, in the window. WinUI code cannot run in a test, so these read it.
/// </summary>
public class TransferPreflightShapeTests
{
    [Fact]
    public void TheDialogDefaultsToCancelAndClosesOnCancellation()
    {
        var ask = Slice(Read("WinUiTransferPrompts.cs").ReplaceLineEndings("\n"), "public async Task<bool> AskAboutPreflightAsync(", "\n    }\n");
        Assert.Contains("TransferPreflightText.Title(move)", ask);
        Assert.Contains("PrimaryButtonText = \"Continue anyway\"", ask);
        Assert.Contains("CloseButtonText = \"Cancel\"", ask);
        Assert.Contains("DefaultButton = ContentDialogButton.Close", ask);
        Assert.Contains("WaitAsync(cancellationToken)", ask);
        Assert.Contains("DialogHost.ShowAsync(dialog, cancellationToken, hideOnCancellation: true)", ask);
        Assert.Contains("return answer == ContentDialogResult.Primary;", ask);
    }

    /// <summary>The check and its dialog run in the UI smoke, against the real file service.</summary>
    [Fact]
    public void TheUiSmokeAsksTheServiceAndOpensTheDialog()
    {
        var smoke = Read("UiSmoke/UiSmokeDriver.TransferPreflight.cs").ReplaceLineEndings("\n");
        Assert.Contains("PreflightTransferAsync(", smoke);
        Assert.Contains("AskAboutPreflightAsync(", smoke);
        Assert.Contains("SmokeOpenDialogAsync(", smoke);
        Assert.Contains("scenario = \"transfer-preflight\"", smoke);
        var stages = Read("UiSmoke/UiSmokeDriver.cs").ReplaceLineEndings("\n");
        Assert.Contains("await CheckpointAsync(\"transfer-preflight\");", stages);
        Assert.Contains("await SmokeTransferPreflightAsync(", stages);
    }
}
