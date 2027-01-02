using System.Runtime.InteropServices;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;
using WinOTP.Services;
using WinRT.Interop;

namespace WinOTP.Controls;

public sealed partial class TrayMenuWindow : Window
{
    private const int MenuWidth = 120;
    private const int MenuHeight = 68;
    private readonly nint _handle;
    private readonly Action _open;
    private readonly Action _exit;
    private readonly Action _returnFocus;
    private int _presentation;
    private bool _dismissing;

    public TrayMenuWindow(Action open, Action exit, Action returnFocus)
    {
        InitializeComponent();
        _open = open;
        _exit = exit;
        _returnFocus = returnFocus;
        _handle = WindowNative.GetWindowHandle(this);
        AppWindow.IsShownInSwitchers = false;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }
        // A borderless presenter can retain the Win32 dialog frame.
        const int windowStyle = -16;
        const int caption = 0x00C00000;
        const uint refreshFrame = 0x0027;
        var style = GetWindowLongW(_handle, windowStyle);
        SetWindowLongW(_handle, windowStyle, style & ~caption);
        SetWindowPos(_handle, 0, 0, 0, 0, 0, refreshFrame);
        if (MicaController.IsSupported())
        {
            MenuSurface.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            SystemBackdrop = new PersistentMicaBackdrop();
        }
        const uint windowCornerPreference = 33;
        const uint windowBorderColor = 34;
        const int rounded = 2;
        const int noBorder = unchecked((int)0xFFFFFFFE);
        DwmSetWindowAttribute(_handle, windowCornerPreference, rounded, sizeof(int));
        DwmSetWindowAttribute(_handle, windowBorderColor, noBorder, sizeof(int));
        AppWindow.Closing += OnClosing;
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated && AppWindow.IsVisible)
                Dismiss();
        };
        MenuSurface.Loaded += (_, _) => OpenButton.Focus(FocusState.Programmatic);
    }

    public void ShowAt(int x, int y)
    {
        var wasVisible = AppWindow.IsVisible;
        ++_presentation;
        _dismissing = false;
        var anchor = new PointInt32(x, y);
        var display = DisplayArea.GetFromPoint(anchor, DisplayAreaFallback.Nearest);
        var work = display.WorkArea;
        var bounds = display.OuterBounds;
        var workLeft = bounds.X + work.X;
        var workTop = bounds.Y + work.Y;
        // Move to the tray monitor before reading the window's DPI.
        AppWindow.MoveAndResize(new RectInt32(workLeft, workTop, MenuWidth, MenuHeight));
        var dpi = GetDpiForWindow(_handle);
        var scale = dpi == 0 ? 1 : dpi / 96d;
        var width = (int)Math.Round(MenuWidth * scale);
        var height = (int)Math.Round(MenuHeight * scale);
        var gap = (int)Math.Round(6 * scale);
        var left = Math.Clamp(x - width / 2, workLeft, Math.Max(workLeft, workLeft + work.Width - width));
        var top = y - height - gap >= workTop ? y - height - gap : y + gap;
        top = Math.Clamp(top, workTop, Math.Max(workTop, workTop + work.Height - height));
        AppWindow.MoveAndResize(new RectInt32(left, top, width, height));
        if (!wasVisible && UiMotion.OverlaysEnabled)
        {
            var origin = new Windows.Foundation.Point(Math.Clamp((x - left) / (double)width, 0, 1), top < y ? 1 : 0);
            UiMotion.PreparePopup(MenuSurface, origin, .90);
        }
        Activate();
        SetForegroundWindow(_handle);
        OpenButton.Focus(FocusState.Programmatic);
        _ = UiMotion.AnimatePopup(MenuSurface, 1, 1, 190);
    }

    internal void ClosePermanently()
    {
        ++_presentation;
        AppWindow.Closing -= OnClosing;
        Close();
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        Dismiss();
    }

    private void Menu_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        switch (args.Key)
        {
            case VirtualKey.Escape:
                Dismiss(_returnFocus);
                break;
            case VirtualKey.Up:
            case VirtualKey.Down:
                (OpenButton.FocusState == FocusState.Unfocused ? OpenButton : ExitButton).Focus(FocusState.Keyboard);
                break;
            default:
                return;
        }
        args.Handled = true;
    }

    private void Open_Click(object sender, RoutedEventArgs args) => Dismiss(_open);

    private void Exit_Click(object sender, RoutedEventArgs args) => Dismiss(_exit);

    private async void Dismiss(Action? after = null)
    {
        if (_dismissing || !AppWindow.IsVisible) return;
        _dismissing = true;
        var presentation = _presentation;
        await UiMotion.AnimatePopup(MenuSurface, 0, .94, 120);
        if (presentation != _presentation) return;
        AppWindow.Hide();
        UiMotion.ResetPopup(MenuSurface);
        _dismissing = false;
        after?.Invoke();
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int SetWindowLongW(nint hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, uint attribute, in int value, uint size);
}
