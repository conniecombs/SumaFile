namespace SimpleFile.Core;

public sealed class TransferConflictSession
{
    public string? StickyAction { get; private set; }

    internal async Task<string?> ChooseAsync(ITransferPrompts prompts, TransferConflictRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var allowReplace = request.AllowReplace && !request.Links;
        if (TryGetSticky(out var sticky) && (allowReplace || !TransferConflictActions.MayReplace(sticky)))
            return sticky;

        var answer = await prompts.ChooseConflictActionAsync(request, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (answer is null) return null;

        // A presenter cannot grant permission to replace a file that the caller protected.
        if (answer.Action is not (TransferConflictActions.KeepBoth or TransferConflictActions.Skip)
            && !(allowReplace && TransferConflictActions.MayReplace(answer.Action)))
            throw new InvalidOperationException("The selected action is not allowed for this conflict.");

        Remember(answer.Action, answer.ApplyToAll);
        return answer.Action;
    }

    public bool TryGetSticky(out string action)
    {
        if (!string.IsNullOrEmpty(StickyAction))
        {
            action = StickyAction;
            return true;
        }

        action = "";
        return false;
    }

    public void Remember(string action, bool applyToAll)
    {
        if (applyToAll && !string.IsNullOrWhiteSpace(action))
        {
            StickyAction = action;
        }
    }
}
