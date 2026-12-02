using System.Runtime.InteropServices;

namespace Fantec.Tray;

internal static unsafe partial class Native
{
    internal const uint WM_DESTROY = 0x0002, WM_COMMAND = 0x0111, WM_APP = 0x8000, WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205, WM_CONTEXTMENU = 0x007B;
    internal const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    internal const uint MF_STRING = 0, MF_GRAYED = 1, MF_CHECKED = 8, MF_SEPARATOR = 0x800;
    internal const uint TPM_RIGHTBUTTON = 2, TPM_RETURNCMD = 0x100;
    internal const uint MB_OKCANCEL = 1, MB_YESNOCANCEL = 3, MB_ICONWARNING = 0x30, MB_SETFOREGROUND = 0x10000, MB_TOPMOST = 0x40000;
    internal const int IDOK = 1, IDCANCEL = 2, IDYES = 6;

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MSG { public nint Hwnd; public uint Message; public nint W, L; public uint Time; public POINT Pt; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WNDCLASSEX
    {
        public uint Size, Style;
        public delegate* unmanaged<nint, uint, nint, nint, nint> WndProc;
        public int ClsExtra, WndExtra;
        public nint Instance, Icon, Cursor, Background;
        public char* MenuName, ClassName;
        public nint IconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NOTIFYICONDATA
    {
        public uint Size;
        public nint Hwnd;
        public uint Id, Flags, CallbackMessage;
        public nint Icon;
        public fixed char Tip[128];
        public uint State, StateMask;
        public fixed char Info[256];
        public uint Version;
        public fixed char InfoTitle[64];
        public uint InfoFlags;
        public Guid Item;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BITMAPINFOHEADER
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, SizeImage;
        public int XPels, YPels;
        public uint ClrUsed, ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ICONINFO { public int IsIcon; public uint X, Y; public nint Mask, Color; }

    [LibraryImport("user32.dll", EntryPoint = "RegisterClassExW")] internal static partial ushort RegisterClassEx(WNDCLASSEX* c);
    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")] internal static partial nint DefWindowProc(nint h, uint m, nint w, nint l);
    [LibraryImport("user32.dll", EntryPoint = "GetMessageW")] internal static partial int GetMessage(out MSG m, nint h, uint min, uint max);
    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")] internal static partial nint DispatchMessage(in MSG m);
    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool PostMessage(nint h, uint m, nint w, nint l);
    [LibraryImport("user32.dll")] internal static partial void PostQuitMessage(int code);
    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16)] internal static partial uint RegisterWindowMessage(string s);
    [LibraryImport("user32.dll")] internal static partial nint CreatePopupMenu();
    [LibraryImport("user32.dll", EntryPoint = "AppendMenuW", StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool AppendMenu(nint menu, uint flags, nuint id, string? text);
    [LibraryImport("user32.dll")] internal static partial int TrackPopupMenu(nint menu, uint flags, int x, int y, int r, nint hwnd, nint rect);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool DestroyMenu(nint menu);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool SetForegroundWindow(nint h);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool GetCursorPos(out POINT p);
    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)] internal static partial int MessageBox(nint h, string text, string caption, uint type);
    [LibraryImport("user32.dll")] internal static partial int GetSystemMetrics(int i);
    [LibraryImport("user32.dll", EntryPoint = "LoadImageW")] internal static partial nint LoadImage(nint instance, nint name, uint type, int cx, int cy, uint flags);
    [LibraryImport("user32.dll")] internal static partial nint CreateIconIndirect(in ICONINFO i);
    [LibraryImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool DestroyIcon(nint h);
    [LibraryImport("user32.dll", EntryPoint = "DrawTextW", StringMarshalling = StringMarshalling.Utf16)] internal static partial int DrawText(nint dc, string text, int n, ref RECT r, uint format);
    [LibraryImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool ShellNotifyIcon(uint message, NOTIFYICONDATA* data);
    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW")] internal static partial nint GetModuleHandle(nint name);
    [LibraryImport("gdi32.dll")] internal static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool DeleteDC(nint dc);
    [LibraryImport("gdi32.dll")] internal static partial nint CreateDIBSection(nint dc, in BITMAPINFOHEADER info, uint usage, out uint* bits, nint section, uint offset);
    [LibraryImport("gdi32.dll")] internal static partial nint CreateBitmap(int w, int h, uint planes, uint bits, nint data);
    [LibraryImport("gdi32.dll")] internal static partial nint SelectObject(nint dc, nint o);
    [LibraryImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static partial bool DeleteObject(nint o);
    [LibraryImport("gdi32.dll")] internal static partial uint SetTextColor(nint dc, uint color);
    [LibraryImport("gdi32.dll")] internal static partial int SetBkMode(nint dc, int mode);
    [LibraryImport("gdi32.dll", EntryPoint = "CreateFontW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial nint CreateFont(int h, int w, int e, int o, int weight, uint i, uint u, uint s, uint charset, uint op, uint cp, uint quality, uint pitch, string face);

    /// <summary>Renders a short text as a tray icon. Coverage is taken from a white-on-black rendering so the edges blend.</summary>
    internal static nint TextIcon(string text, uint rgb)
    {
        var size = Math.Max(16, GetSystemMetrics(49));
        var dc = CreateCompatibleDC(0);
        var info = new BITMAPINFOHEADER { Size = (uint)sizeof(BITMAPINFOHEADER), Width = size, Height = -size, Planes = 1, BitCount = 32 };
        var bitmap = CreateDIBSection(dc, info, 0, out var bits, 0, 0);
        var oldBitmap = SelectObject(dc, bitmap);
        var height = text.Length >= 3 ? size * 11 / 16 : size * 15 / 16;
        var font = CreateFont(-height, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 4, 0, text.Length >= 3 ? "Segoe UI Semibold" : "Segoe UI");
        var oldFont = SelectObject(dc, font);
        SetTextColor(dc, 0xFFFFFF);
        SetBkMode(dc, 1);
        var rect = new RECT { Left = -4, Top = 0, Right = size + 4, Bottom = size };
        DrawText(dc, text, text.Length, ref rect, 0x1 | 0x4 | 0x20 | 0x100);
        for (var i = 0; i < size * size; i++)
        {
            var a = bits[i] & 0xFF;
            bits[i] = a << 24 | ((rgb >> 16 & 0xFF) * a / 255) << 16 | ((rgb >> 8 & 0xFF) * a / 255) << 8 | (rgb & 0xFF) * a / 255;
        }
        SelectObject(dc, oldFont);
        SelectObject(dc, oldBitmap);
        var mask = CreateBitmap(size, size, 1, 1, 0);
        var icon = CreateIconIndirect(new ICONINFO { IsIcon = 1, Mask = mask, Color = bitmap });
        DeleteObject(mask);
        DeleteObject(bitmap);
        DeleteObject(font);
        DeleteDC(dc);
        return icon;
    }
}
