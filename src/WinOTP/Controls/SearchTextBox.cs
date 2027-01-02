using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WinOTP.Controls;

public sealed class SearchTextBox : TextBox
{
    protected override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("ContentElement") is FrameworkElement text)
            text.VerticalAlignment = VerticalAlignment.Center;
        if (GetTemplateChild("PlaceholderTextContentPresenter") is FrameworkElement placeholder)
            placeholder.VerticalAlignment = VerticalAlignment.Center;
    }
}
