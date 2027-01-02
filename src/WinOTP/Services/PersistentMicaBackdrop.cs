using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace WinOTP.Services;

internal sealed class PersistentMicaBackdrop : SystemBackdrop
{
    private readonly SystemBackdropConfiguration _configuration = new() { IsInputActive = true };
    private MicaController? _controller;

    public static void ApplyTo(MenuFlyout menu)
    {
        if (!MicaController.IsSupported()) return;
        menu.MenuFlyoutPresenterStyle = (Style)Application.Current.Resources["MicaMenuStyle"];
        menu.SystemBackdrop = new PersistentMicaBackdrop();
    }

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot root)
    {
        base.OnTargetConnected(target, root);
        OnDefaultSystemBackdropConfigurationChanged(target, root);
        _controller = new MicaController { Kind = MicaKind.BaseAlt };
        _controller.SetSystemBackdropConfiguration(_configuration);
        _controller.AddSystemBackdropTarget(target);
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(ICompositionSupportsSystemBackdrop target, XamlRoot root)
    {
        // Follow the system theme and accessibility settings while keeping Mica visible on deactivation.
        var configuration = GetDefaultSystemBackdropConfiguration(target, root);
        _configuration.Theme = configuration.Theme;
        _configuration.IsHighContrast = configuration.IsHighContrast;
        _configuration.HighContrastBackgroundColor = configuration.HighContrastBackgroundColor;
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        _controller?.Dispose();
        _controller = null;
        base.OnTargetDisconnected(target);
    }
}
