using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using WinOTP.Services;

namespace WinOTP.Controls;

public sealed class MotionMenuFlyout : MenuFlyout
{
    private readonly Style _presenterStyle;
    private TaskCompletionSource? _dismissed;

    public MotionMenuFlyout()
    {
        PersistentMicaBackdrop.ApplyTo(this);
        _presenterStyle = MenuFlyoutPresenterStyle ?? (Style)Application.Current.Resources["MenuStyle"];
        // Let WinUI dismiss and route the click together, including clicks on adjacent controls.
        Opening += (_, _) => AreOpenCloseAnimationsEnabled = UiMotion.OverlaysEnabled;
        Closed += (_, _) =>
        {
            _dismissed?.TrySetResult();
            _dismissed = null;
        };
    }

    internal void FitToAnchor(FrameworkElement anchor, double titleBarHeight, bool alignRight)
    {
        if (anchor.XamlRoot is not { } root) return;

        var transform = anchor.TransformToVisual(null);
        var top = transform.TransformPoint(new Point()).Y;
        var bottom = transform.TransformPoint(new Point(0, anchor.ActualHeight)).Y;
        const double edge = 8;
        var above = top - titleBarHeight - edge;
        var below = root.Size.Height - bottom - edge;
        var openAbove = below < Items.Count * 40 + 12 && above > below;
        Placement = openAbove
            ? alignRight ? FlyoutPlacementMode.TopEdgeAlignedRight : FlyoutPlacementMode.TopEdgeAlignedLeft
            : alignRight ? FlyoutPlacementMode.BottomEdgeAlignedRight : FlyoutPlacementMode.BottomEdgeAlignedLeft;

        var style = new Style(typeof(MenuFlyoutPresenter)) { BasedOn = _presenterStyle };
        style.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty, Math.Max(52, openAbove ? above : below)));
        MenuFlyoutPresenterStyle = style;
    }

    internal void AddAction(string label, string glyph, Func<Task> command)
    {
        var item = new MenuFlyoutItem
        {
            Text = label,
            Icon = new FontIcon { Glyph = glyph, Foreground = (Brush)Application.Current.Resources["WinOTPAccentBrush"] }
        };
        item.Click += async (_, _) =>
        {
            await DismissAsync();
            await command();
        };
        Items.Add(item);
    }

    private Task DismissAsync()
    {
        if (!IsOpen) return Task.CompletedTask;
        var closed = _dismissed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Hide();
        return closed.Task;
    }
}
