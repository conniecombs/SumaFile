using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>A lost reply is not permission to repeat the last write or delete its recovery data.</summary>
internal static class TransferHoldReview
{
    private const string Marker = "UNCERTAIN_DESTINATION:";

    internal static bool Required(string message, TransferBatchOutcome? outcome = null) =>
        message.Contains(Marker, StringComparison.Ordinal) ||
        outcome?.Failed.Any(Unconfirmed) == true;

    internal static bool Unconfirmed(TransferFailure failure) =>
        failure.Kind == "uncertain" || failure.Error.Contains(Marker, StringComparison.Ordinal);

    internal static bool LostReply(Exception error) =>
        error is IpcException { Kind: IpcErrorKind.Transport or IpcErrorKind.Parse or IpcErrorKind.Internal } or
            IpcException { IsResultTooLarge: true } or System.Text.Json.JsonException or
            IOException or ObjectDisposedException or TimeoutException ||
        // A well-formed batch has already become a TransferOperationException.
        // A malformed one cannot be treated as a simple conflict rejection.
        error is IpcException { ErrorData: { ValueKind: System.Text.Json.JsonValueKind.Object } data }
            && (data.TryGetProperty("operation_id", out _) || data.TryGetProperty("stream_counts", out _)
                || data.TryGetProperty("committed", out _) || data.TryGetProperty("failed", out _)
                || data.TryGetProperty("pending", out _) || data.TryGetProperty("skipped", out _)
                || data.TryGetProperty("kept_files", out _));
}
