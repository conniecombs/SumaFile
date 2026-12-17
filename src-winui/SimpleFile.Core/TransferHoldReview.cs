using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>A lost reply is not permission to repeat the last write or delete its recovery data.</summary>
internal static class TransferHoldReview
{
    private const string Marker = "UNCERTAIN_DESTINATION:";

    internal static bool Required(string message, TransferBatchOutcome? outcome = null) =>
        message.Contains(Marker, StringComparison.Ordinal) ||
        outcome?.Failed.Any(f => f.Kind == "uncertain" || f.Error.Contains(Marker, StringComparison.Ordinal)) == true;

    internal static bool LostReply(Exception error) =>
        error is IpcException { Kind: IpcErrorKind.Transport or IpcErrorKind.Parse or IpcErrorKind.Internal } or
            IpcException { IsResultTooLarge: true } or System.Text.Json.JsonException or
            IOException or ObjectDisposedException or TimeoutException ||
        // A well-formed batch has already become a TransferOperationException.
        // A malformed one cannot be treated as a simple conflict rejection.
        error is IpcException { ErrorData: { ValueKind: System.Text.Json.JsonValueKind.Object } data }
            && data.TryGetProperty("operation_id", out _);

    internal static async Task RequireClearAsync(string destination,
        Func<string, string, CancellationToken, Task<string>> review, TransferTicket? ticket = null)
    {
        // A crash can leave the service's marker durable before WinUI
        // finished updating its queue. Check before replaying any selection.
        if (ticket?.Header.RequiresReview != true)
        {
            if ((await CheckAsync(review, destination, "", default)).Length == 0) return;
            if (ticket is not null)
                await Task.Run(() => ticket.Mark(SavedTransferState.Review, ticket.Header.Policy));
        }
        throw new IOException("Check both folders and review this destination in Unfinished transfers before continuing.");
    }

    /// <summary>
    /// A release is a separate action from starting a transfer. Recheck even a missing
    /// generation after confirmation in case a second window hit a problem during review.
    /// </summary>
    internal static async Task<bool> ConfirmAsync(string destination,
        Func<string, string, CancellationToken, Task<string>> review,
        Func<Task<bool>> confirm, CancellationToken token = default, TransferQueueStore? unlisted = null)
    {
        // A folder picker is for a remote download or a lost queue entry.
        // Never let it bypass review of a saved selection in another window.
        async Task CheckQueueAsync()
        {
            if (unlisted is not null && await Task.Run(() => unlisted.HasPendingReview(destination, null, exact: true), token))
                throw new IOException("Review the saved job in Unfinished transfers first.");
        }
        await CheckQueueAsync();
        var expected = await CheckAsync(review, destination, "", token);
        if (unlisted is not null && expected.Length == 0)
            throw new IOException("No review hold was found for this destination. Check the exact folder and drive.");
        if (!await confirm()) return false;
        token.ThrowIfCancellationRequested();
        await CheckQueueAsync();
        if ((await CheckAsync(review, destination, expected, token)).Length != 0)
            throw new IOException("Another transfer needs review at this destination. Check both folders again.");
        return true;
    }

    internal static async Task<string> CheckAsync(Func<string, string, CancellationToken, Task<string>> review,
        string destination, string generation, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            return await review(destination, generation, deadline.Token).WaitAsync(deadline.Token)
                ?? throw new IOException("The service could not confirm the destination status.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("The service did not confirm the destination status. Review the transfer again.");
        }
    }
}
