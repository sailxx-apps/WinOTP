using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using WinRT.Interop;

namespace WinOTP.Controls;

internal sealed class MainWindowMotion
{
    private const uint SystemCommand = 0x0112;
    private const uint Size = 0x0005;
    private const uint MinimizeCommand = 0xF020;
    private const int ExtendedStyle = -20;
    private const int Layered = 0x80000;
    private const double RestingScale = .956;
    private readonly Window _window;
    private readonly nint _handle;
    private readonly ScaleTransform _scale = new();
    private readonly DispatcherQueueTimer _timer;
    private readonly SubclassProcedure _procedure;
    private readonly bool _subclassed;
    private bool _minimized;
    private bool _closing;
    private bool _closed;
    private bool _addedLayering;
    private int _alpha = 255;
    private int _from;
    private int _target;
    private int _duration;
    private long _start;
    private double _fromScale;
    private double _targetScale;
    private Action? _afterFade;

    public bool IsMinimized => _minimized;
    public event Action? MinimizedChanged;

    public MainWindowMotion(Window window, FrameworkElement surface)
    {
        _window = window;
        _handle = WindowNative.GetWindowHandle(window);
        surface.RenderTransformOrigin = new Point(.5, .5);
        surface.RenderTransform = _scale;
        _timer = window.DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(15);
        _timer.Tick += (_, _) => AdvanceFade();
        _procedure = HandleMessage;
        _subclassed = SetWindowSubclass(_handle, _procedure, 2, 0);
        window.AppWindow.Closing += OnClosing;
        window.Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            if (_subclassed) RemoveWindowSubclass(_handle, _procedure, 2);
        };
    }

    public void Show()
    {
        if (_closed || _closing) return;
        var entering = !_window.AppWindow.IsVisible || _minimized;
        if (entering) PrepareEntrance();
        if (_window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        _window.Activate();
        if (entering || _afterFade is not null) AnimateTo(255, 1, 230);
    }

    public void Close()
    {
        if (_closed || _closing) return;
        _closing = true;
        if (_minimized || !_window.AppWindow.IsVisible) _window.Close();
        else AnimateTo(1, RestingScale, 145, _window.Close);
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closing && !_timer.IsRunning) return;
        if (!UiMotion.OverlaysEnabled && !_closing) return;
        args.Cancel = true;
        if (!_closing) _window.DispatcherQueue.TryEnqueue(Close);
    }

    private nint HandleMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint subclassId, nuint referenceData)
    {
        if (message == SystemCommand && (wParam & 0xFFF0) == MinimizeCommand &&
            UiMotion.OverlaysEnabled && !_minimized && !_closed)
        {
            if (!_closing && _afterFade is null)
                _window.DispatcherQueue.TryEnqueue(Minimize);
            return 0;
        }

        if (message == Size)
        {
            var wasMinimized = _minimized;
            _minimized = wParam == 1;
            if (wasMinimized && !_minimized && !_closing)
            {
                if (_alpha == 255) PrepareEntrance();
                AnimateTo(255, 1, 230);
            }
            if (wasMinimized != _minimized)
                _window.DispatcherQueue.TryEnqueue(() => MinimizedChanged?.Invoke());
        }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    private void Minimize()
    {
        if (_closed || _closing || _minimized || _afterFade is not null) return;
        if (_window.AppWindow.Presenter is not OverlappedPresenter presenter) return;
        AnimateTo(1, RestingScale, 145, () =>
        {
            presenter.Minimize();
            RestoreOpacity();
        });
    }

    private void PrepareEntrance()
    {
        if (UiMotion.OverlaysEnabled && SetAlpha(1)) _scale.ScaleX = _scale.ScaleY = RestingScale;
    }

    private void AnimateTo(int target, double scale, int duration, Action? after = null)
    {
        _timer.Stop();
        _afterFade = after;
        if (!UiMotion.OverlaysEnabled || _alpha == target || !SetAlpha(_alpha))
        {
            FinishFade();
            return;
        }
        _from = _alpha;
        _target = target;
        _fromScale = _scale.ScaleX;
        _targetScale = scale;
        _duration = duration;
        _start = Environment.TickCount64;
        _timer.Start();
    }

    private void AdvanceFade()
    {
        var progress = Math.Clamp((Environment.TickCount64 - _start) / (double)_duration, 0, 1);
        var eased = _target > _from ? 1 - Math.Pow(1 - progress, 3) : progress * progress * (3 - 2 * progress);
        var alpha = (int)Math.Round(_from + (_target - _from) * eased);
        _scale.ScaleX = _scale.ScaleY = _fromScale + (_targetScale - _fromScale) * eased;
        if (!SetAlpha(alpha) || progress >= 1) FinishFade();
    }

    private void FinishFade()
    {
        _timer.Stop();
        var after = _afterFade;
        _afterFade = null;
        if (after is null) RestoreOpacity();
        else after();
    }

    private bool SetAlpha(int alpha)
    {
        if (!_addedLayering)
        {
            var style = GetWindowLongW(_handle, ExtendedStyle);
            if ((style & Layered) != 0) return false;
            SetWindowLongW(_handle, ExtendedStyle, style | Layered);
            _addedLayering = true;
        }
        // A nonzero alpha preserves pointer input during the whole transition.
        if (!SetLayeredWindowAttributes(_handle, 0, (byte)alpha, 2))
        {
            RestoreOpacity();
            return false;
        }
        _alpha = alpha;
        return true;
    }

    private void RestoreOpacity()
    {
        _scale.ScaleX = _scale.ScaleY = 1;
        if (!_addedLayering) return;
        SetLayeredWindowAttributes(_handle, 0, 255, 2);
        var style = GetWindowLongW(_handle, ExtendedStyle);
        SetWindowLongW(_handle, ExtendedStyle, style & ~Layered);
        _addedLayering = false;
        _alpha = 255;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProcedure(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProcedure procedure, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProcedure procedure, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int SetWindowLongW(nint hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint hwnd, uint colorKey, byte alpha, uint flags);
}
