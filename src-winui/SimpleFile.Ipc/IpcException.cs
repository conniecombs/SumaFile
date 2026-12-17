using System.Text.Json;

namespace SimpleFile.Ipc;

public enum IpcErrorKind
{
    Unknown = 0,
    Transport,
    Parse,
    InvalidRequest,
    MethodNotFound,
    InvalidParams,
    Internal,
    Application,
    HostOwned,
    Handshake,
}

public sealed class IpcException : Exception
{
    public int Code { get; }

    public IpcErrorKind Kind { get; }

    public JsonElement? ErrorData { get; }

    /// <summary>Per-path receipts when a batch returned results alongside failures.</summary>
    public IReadOnlyList<PathOutcome>? PathOutcomes { get; init; }

    public IpcException(int code, string message)
        : this(code, message, inner: null, KindFromCode(code), errorData: null)
    {
    }

    public IpcException(int code, string message, Exception? inner)
        : this(code, message, inner, KindFromCode(code), errorData: null)
    {
    }

    public IpcException(int code, string message, JsonElement? errorData)
        : this(code, message, inner: null, KindFromCode(code), errorData)
    {
    }

    private IpcException(
        int code,
        string message,
        Exception? inner,
        IpcErrorKind kind,
        JsonElement? errorData)
        : base(message, inner)
    {
        Code = code;
        Kind = kind;
        ErrorData = errorData;
    }

    public bool IsConflict => HasPrefix(Protocol.PrefixConflict);

    public bool IsTrashUnavailable => HasPrefix(Protocol.PrefixTrashUnavailable);

    public bool IsResultTooLarge => HasPrefix(Protocol.PrefixResultTooLarge);

    /// <summary>A symbolic link could not be made for want of the right (Developer Mode off, not elevated).</summary>
    public bool IsNeedsElevation => HasPrefix(Protocol.PrefixNeedsElevation);

    public bool IsHostOwned =>
        Code == Protocol.ErrHostOwned || HasPrefix(Protocol.PrefixHostOwned);

    public static IpcException Transport(string message, Exception? inner = null)
    {
        return new IpcException(0, message, inner, IpcErrorKind.Transport, errorData: null);
    }

    public static IpcErrorKind KindFromCode(int code)
    {
        return code switch
        {
            Protocol.ErrParse => IpcErrorKind.Parse,
            Protocol.ErrInvalidRequest => IpcErrorKind.InvalidRequest,
            Protocol.ErrMethodNotFound => IpcErrorKind.MethodNotFound,
            Protocol.ErrInvalidParams => IpcErrorKind.InvalidParams,
            Protocol.ErrInternal => IpcErrorKind.Internal,
            Protocol.ErrApplication => IpcErrorKind.Application,
            Protocol.ErrHostOwned => IpcErrorKind.HostOwned,
            Protocol.ErrHandshake => IpcErrorKind.Handshake,
            _ => IpcErrorKind.Unknown,
        };
    }

    private bool HasPrefix(string prefix)
    {
        return Message.StartsWith(prefix, StringComparison.Ordinal);
    }
}
