using System.Reflection;

namespace SimpleFile.Ipc;

public static partial class Protocol
{
    // MSBuild appends a source revision after '+' in a Git checkout.
    // Both clients give plugins the same display version as the service.
    public static string HostVersion { get; } = typeof(Protocol).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(Protocol).Assembly.GetName().Version!.ToString(3);

    public const int Version = 1;
    public const string JsonRpc = "2.0";
    public const uint MaxFrameBytes = 80 * 1024 * 1024;
    public const byte BinaryFrameVersion = 4;

    public const int ErrParse = -32700;
    public const int ErrInvalidRequest = -32600;
    public const int ErrMethodNotFound = -32601;
    public const int ErrInvalidParams = -32602;
    public const int ErrInternal = -32603;
    public const int ErrApplication = -32000;
    public const int ErrHostOwned = -32001;
    public const int ErrHandshake = -32002;

    public const string PrefixConflict = "CONFLICT:";
    public const string PrefixTrashUnavailable = "TRASH_UNAVAILABLE:";
    public const string PrefixResultTooLarge = "RESULT_TOO_LARGE:";
    public const string PrefixHostOwned = "HOST_OWNED:";

    /// <summary>A symbolic link could not be made for want of the right; the app can offer the admin prompt.</summary>
    public const string PrefixNeedsElevation = "NEEDS_ELEVATION:";

    public const string ClientName = "SumaFile.App";
    public const string Identifier = "com.simplefile.desktop";

    public static TimeSpan ConnectTimeout { get; } =
#if DEBUG
        TimeSpan.FromSeconds(5);
#else
        TimeSpan.FromSeconds(2);
#endif
}
