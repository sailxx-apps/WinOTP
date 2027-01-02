using System.Runtime.InteropServices;
using WinOTP.Controls;

namespace WinOTP.Services;

// The notification icon remains usable while the main window is minimized.
internal sealed class TrayIcon : IDisposable
{
    private const uint Callback = 0x8000 + 71;
    private const uint NotifySelect = 0x400;
    private const uint NotifyKeySelect = 0x401;
    private const uint LeftButtonUp = 0x202;
    private const uint LeftButtonDoubleClick = 0x203;
    private const uint RightButtonUp = 0x205;
    private const uint ContextMenu = 0x7B;
    private readonly nint _window;
    private readonly SubclassProcedure _procedure;
    private readonly Action _restore;
    private readonly Action _exit;
    private readonly bool _subclassed;
    private readonly uint _taskbarCreated;
    private NotifyIconData _data;
    private bool _version4;
    private bool _disposed;
    private TrayMenuWindow? _menu;

    public TrayIcon(nint window, string iconPath, Action restore, Action exit)
    {
        _window = window;
        _restore = restore;
        _exit = exit;
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        _procedure = HandleMessage;
        _data = new NotifyIconData
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(), Window = window, Id = 1,
            Flags = 1 | 2 | 4 | 0x80, Message = Callback,
            Icon = LoadImageW(0, iconPath, 1, 32, 32, 0x10), Tip = "WinOTP",
            Info = "", InfoTitle = ""
        };
        _subclassed = SetWindowSubclass(window, _procedure, 1, 0);
        AddIcon();
    }
    private void AddIcon()
    {
        if (!_subclassed || _disposed || _data.Icon == 0 || !Shell_NotifyIconW(0, ref _data)) return;
        // Explorer resets the notification protocol whenever the icon is added.
        _data.Version = 4;
        _version4 = Shell_NotifyIconW(4, ref _data);
    }
    private nint HandleMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint subclassId, nuint referenceData)
    {
        if (_taskbarCreated != 0 && message == _taskbarCreated) AddIcon();
        if (!_disposed && message == Callback)
        {
            var packed = unchecked((uint)lParam);
            var iconId = _version4 ? packed >> 16 : wParam;
            var notification = _version4 ? packed & 0xFFFF : packed;
            if (iconId != _data.Id) return 0;

            if (notification == (_version4 ? ContextMenu : RightButtonUp))
            {
                ShowMenu(wParam);
            }
            else if (notification is NotifySelect or NotifyKeySelect or LeftButtonUp or LeftButtonDoubleClick)
            {
                RestoreWindow();
            }
            return 0;
        }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    private void RestoreWindow()
    {
        _restore();
        _ = SetForegroundWindow(_window);
    }

    private void ShowMenu(nuint position)
    {
        Point anchor;
        if (_version4)
        {
            anchor = new Point { X = unchecked((short)position), Y = unchecked((short)(position >> 16)) };
        }
        else if (!GetCursorPos(out anchor)) return;

        _menu ??= new TrayMenuWindow(RestoreWindow, _exit, () => Shell_NotifyIconW(3, ref _data));
        _menu.ShowAt(anchor.X, anchor.Y);
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_subclassed)
        {
            Shell_NotifyIconW(2, ref _data);
            RemoveWindowSubclass(_window, _procedure, 1);
        }
        _menu?.ClosePermanently();
        if (_data.Icon != 0) DestroyIcon(_data.Icon);
        GC.KeepAlive(_procedure);
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Message;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X, Y;
    }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProcedure(nint hwnd, uint message, nuint wParam, nint lParam, nuint subclassId, nuint referenceData);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProcedure procedure, nuint id, nuint referenceData);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProcedure procedure, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint LoadImageW(nint instance, string path, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string message);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(uint action, ref NotifyIconData data);
}
