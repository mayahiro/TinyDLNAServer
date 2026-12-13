using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TinyDLNAServer;

[SupportedOSPlatform("windows")]
internal sealed unsafe partial class Tray
{
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowClass
    {
        internal uint Size, Style;
        internal delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint> Procedure;
        internal int ClassExtra, WindowExtra;
        internal nint Instance, Icon, Cursor, Background, MenuName;
        internal char* ClassName;
        internal nint SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconData
    {
        internal uint Size;
        internal nint Window;
        internal uint Id, Flags, Callback;
        internal nint Icon;
        internal fixed char Tip[128];
        internal uint State, StateMask;
        internal fixed char Info[256];
        internal uint Timeout;
        internal fixed char Title[64];
        internal uint InfoFlags;
        internal Guid Guid;
        internal nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { internal int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        internal nint Window;
        internal uint Id;
        internal nuint WParam;
        internal nint LParam;
        internal uint Time;
        internal Point Point;
        internal uint Private;
    }

    private const string User = "user32.dll", Kernel = "kernel32.dll", Shell = "shell32.dll";
    [LibraryImport(Kernel)] internal static partial int AllocConsole();
    [LibraryImport(Kernel)] private static partial nint GetModuleHandleW(nint name);
    [LibraryImport(User)] private static partial ushort RegisterClassExW(WindowClass* window);
    [LibraryImport(User)]
    private static partial nint CreateWindowExW(uint ex, char* name, char* title,
        uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [LibraryImport(User)] private static partial int DestroyWindow(nint window);
    [LibraryImport(User)] private static partial nint DefWindowProcW(nint window, uint msg, nuint w, nint l);
    [LibraryImport(User)] private static partial int GetMessageW(Message* message, nint window, uint min, uint max);
    [LibraryImport(User)] private static partial int TranslateMessage(Message* message);
    [LibraryImport(User)] private static partial nint DispatchMessageW(Message* message);
    [LibraryImport(User)] private static partial void PostQuitMessage(int code);
    [LibraryImport(User)] private static partial int PostMessageW(nint window, uint msg, nuint w, nint l);
    [LibraryImport(User)] private static partial nint LoadImageW(nint instance, nint id, uint type, int w, int h, uint flags);
    [LibraryImport(User)] private static partial int GetCursorPos(out Point point);
    [LibraryImport(User)] private static partial nint CreatePopupMenu();
    [LibraryImport(User)] private static partial int DestroyMenu(nint menu);
    [LibraryImport(User)] private static partial int SetForegroundWindow(nint window);
    [LibraryImport(User)]
    private static partial uint TrackPopupMenuEx(nint menu, uint flags, int x, int y,
        nint window, nint parameters);
    [LibraryImport(User, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int AppendMenuW(nint menu, uint flags, nuint command, string? text);
    [LibraryImport(User, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string text);
    [LibraryImport(User, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBoxW(nint window, string text, string title, uint type);
    [LibraryImport(Shell)] private static partial int Shell_NotifyIconW(uint command, IconData* icon);
    [LibraryImport(Shell, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint ShellExecuteW(nint window, string action, string file, string? args, nint cwd, int show);
}
