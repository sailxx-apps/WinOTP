using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace WinOTP.Controls;

internal sealed class MotionDialog : ContentDialog
{
    public MotionDialog()
    {
        Style = (Style)Application.Current.Resources["DialogStyle"];
    }

    public void FitToWindow(double width, double height, double titleBarHeight)
    {
        if (Panel is not { } panel || width <= 0 || height <= titleBarHeight) return;

        const double edge = 12;
        // ContentDialog uses the full client area, including the extended title bar.
        panel.Margin = new Thickness(edge, titleBarHeight + edge, edge, edge);
        panel.MaxHeight = Math.Max(0, height - titleBarHeight - 2 * edge);
        panel.MaxWidth = Math.Min(368, Math.Max(0, width - 2 * edge));
        if (Content is ScrollViewer) panel.Width = panel.MaxWidth;
    }

    public FrameworkElement? Panel
    {
        get
        {
            // A popup can reparent LayoutRoot, so start at the content in the live tree.
            return FindPanel(Content as DependencyObject) ?? GetTemplateChild("BackgroundElement") as FrameworkElement;
        }
    }

    internal static Border? FindPanel(DependencyObject? element)
    {
        for (; element is not null; element = VisualTreeHelper.GetParent(element))
            if (element is Border { Name: "BackgroundElement" }) return (Border)element;
        return null;
    }
}
