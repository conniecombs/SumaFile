using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SimpleFile.App;

/// <summary>One Windows shell menu per process. Called only from App.OnLaunched on its STA.</summary>
internal static partial class ShellMenuHost
{
    internal const int MaxBytes = 16 * 1024 * 1024;
    internal const string Argument = "--shell-menu";
    internal static string PipeName(Guid id) => $"SumaFile.Menu.{id:N}";

    internal static bool TryRun()
    {
        var args = Environment.GetCommandLineArgs();
        if (args.Length != 3 || args[1] != Argument || !Guid.TryParseExact(args[2], "N", out var id)) return false;
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName(id), PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(5000);
            var length = new byte[4];
            pipe.ReadExactly(length);
            var size = BitConverter.ToInt32(length);
            if (size is <= 0 or > MaxBytes) throw new InvalidDataException();
            var bytes = new byte[size];
            pipe.ReadExactly(bytes);
            var request = JsonSerializer.Deserialize<ShellMenuRequest>(bytes) ?? throw new InvalidDataException();
            if (!ShellMenuRequest.Supported(request.Folder, request.Paths)) throw new InvalidDataException();
            Marshal.ThrowExceptionForHR(OleInitialize(0));
            try { Show(request, count => pipe.Write(BitConverter.GetBytes(count))); }
            finally { OleUninitialize(); }
        }
        catch (Exception e)
        {
            Environment.ExitCode = 1;
            App.LogCrash("Windows context menu", e);
        }
        return true;
    }

    private static void Show(ShellMenuRequest request, Action<int> ready)
    {
        var owner = CreateWindowExW(0x80, "STATIC", "SumaFile shell menu", 0x80000000, request.X, request.Y,
            1, 1, 0, 0, 0, 0);
        if (owner == 0) throw new Win32Exception();
        var menu = CreatePopupMenu();
        var pidls = new List<nint>();
        IShellFolder? folder = null;
        IContextMenu? context = null;
        nint previous = 0;
        WindowProc? procedure = null;
        try
        {
            if (menu == 0) throw new Win32Exception();
            nint Parse(string path)
            {
                Marshal.ThrowExceptionForHR(SHParseDisplayName(path, 0, out var pidl, 0, out _));
                pidls.Add(pidl);
                return pidl;
            }

            var iidFolder = typeof(IShellFolder).GUID;
            var iidMenu = typeof(IContextMenu).GUID;
            if (request.Paths.Length == 0)
            {
                Marshal.ThrowExceptionForHR(SHBindToObject(null, Parse(request.Folder), 0, ref iidFolder, out folder));
                folder.CreateViewObject(owner, ref iidMenu, out context);
            }
            else
            {
                var ids = request.Paths.Select(Parse).ToArray();
                Marshal.ThrowExceptionForHR(SHBindToParent(ids[0], ref iidFolder, out folder, out _));
                // Child PIDLs alias the absolute PIDLs until the menu has closed.
                var children = ids.Select(ILFindLastID).ToArray();
                if (children.Any(id => id == 0)) throw new InvalidDataException("Invalid shell item.");
                folder.GetUIObjectOf(owner, (uint)children.Length, children, ref iidMenu, 0, out context);
            }

            var menu3 = context as IContextMenu3;
            var menu2 = context as IContextMenu2;
            procedure = (hwnd, message, w, l) =>
            {
                // Owner-draw, cascade initialization and mnemonic handling.
                if (message is 0x002b or 0x002c or 0x0117 or 0x0120)
                {
                    if (menu3 is not null && menu3.HandleMenuMsg2(message, w, l, out var result) == 0) return result;
                    if (menu3 is null && menu2 is not null && menu2.HandleMenuMsg(message, w, l) == 0) return 0;
                }
                return CallWindowProcW(previous, hwnd, message, w, l);
            };
            previous = SetWindowLongPtrW(owner, -4, Marshal.GetFunctionPointerForDelegate(procedure));
            if (previous == 0) throw new Win32Exception();
            Marshal.ThrowExceptionForHR(context.QueryContextMenu(menu, 0, 1, 0x7fff, request.Extended ? 0x100u : 0));
            var count = GetMenuItemCount(menu);
            ready(count);
            if (count <= 0 || request.InspectOnly) return;

            SetForegroundWindow(owner);
            var selected = TrackPopupMenuEx(menu, 0x0102, request.X, request.Y, owner, 0);
            if (selected is 0 or > 0x7fff) return;
            var info = new InvokeInfo
            {
                Size = (uint)Marshal.SizeOf<InvokeInfo>(),
                Mask = 0x20000000 | 0x4000 | 0x100, // point, Unicode, synchronous
                Owner = owner, Verb = (nint)(selected - 1), VerbW = (nint)(selected - 1),
                Show = 1, X = request.X, Y = request.Y,
            };
            Marshal.ThrowExceptionForHR(context.InvokeCommand(ref info));
        }
        finally
        {
            if (previous != 0) SetWindowLongPtrW(owner, -4, previous);
            GC.KeepAlive(procedure);
            if (menu != 0) DestroyMenu(menu);
            if (context is not null) Marshal.FinalReleaseComObject(context);
            if (folder is not null) Marshal.FinalReleaseComObject(folder);
            foreach (var pidl in pidls) Marshal.FreeCoTaskMem(pidl);
            DestroyWindow(owner);
        }
    }
}
