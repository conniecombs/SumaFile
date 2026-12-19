using System.ComponentModel;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>The diagnostic can be shared without revealing paths, pipe names or service output.</summary>
internal sealed record StartupFailure(string Title, string Advice, string Details)
{
    private const string Repair = "Run the same SumaFile installer again (Setup or MSI). For the portable version, extract the entire ZIP into a new folder.";

    internal static StartupFailure Describe(Exception error, bool serviceStarted)
    {
        var stage = serviceStarted ? "Open workspace" : "Start file service";
        var detail = error switch
        {
            Win32Exception win32 => $"Windows error {win32.NativeErrorCode}",
            IpcException ipc => $"IPC {ipc.Kind} ({ipc.Code})",
            _ => $"{error.GetType().Name} (0x{error.HResult:X8})",
        };
        var details = $"SumaFile {Protocol.HostVersion} · {stage} · {detail}";

        // A missing file or a timeout after startup might belong to a folder or plugin.
        if (serviceStarted)
            return new("SumaFile couldn’t open your workspace",
                "Close this window and reopen SumaFile. If it happens again, include the technical details in a bug report.", details);

        return error switch
        {
            FileNotFoundException { FileName: ServiceLocator.ExecutableName } or Win32Exception { NativeErrorCode: 2 or 3 } =>
                new("SumaFile couldn’t find its file service", Repair, details),
            BackendSession.ServiceIdentityException or IpcException { Kind: IpcErrorKind.Handshake } =>
                new("SumaFile couldn’t verify its file service", Repair, details),
            UnauthorizedAccessException or Win32Exception { NativeErrorCode: 5 or 1260 } =>
                new("Windows blocked access to the file service",
                    "Check that your account can run SumaFile and its file service. On a managed PC, ask your administrator for help.", details),
            TimeoutException or IpcException { InnerException: TimeoutException } =>
                new("The file service didn’t respond in time",
                    "Close this window and reopen SumaFile. If it still takes too long, include the technical details in a bug report.", details),
            _ => new("SumaFile couldn’t start its file service",
                "Close this window and reopen SumaFile. If it happens again, run the same installer or extract a fresh portable ZIP.", details),
        };
    }
}
