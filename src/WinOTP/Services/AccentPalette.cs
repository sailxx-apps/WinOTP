using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace WinOTP.Services;

internal sealed record AccentOption(string Id, string Name, uint Rgb)
{
    public Color Color => ColorHelper.FromArgb(255, (byte)(Rgb >> 16), (byte)(Rgb >> 8), (byte)Rgb);
}

internal static class AccentPalette
{
    public static readonly AccentOption[] Options =
    [
        new("light-blue", "Light blue", 0x8ACBFF),
        new("blue", "Blue", 0x63A8FF),
        new("teal", "Teal", 0x55E6C7),
        new("green", "Green", 0x99D986),
        new("indigo", "Indigo", 0xA3A6FF),
        new("violet", "Violet", 0xC2A0FF),
        new("pink", "Pink", 0xF5A4CB),
        new("red", "Red", 0xFF737B),
        new("orange", "Orange", 0xFFA466),
        new("amber", "Amber", 0xFFC978)
    ];

    public static AccentOption Resolve(string? id) =>
        Array.Find(Options, option => option.Id == id) ?? Options[0];

    public static void Apply(ResourceDictionary resources, AccentOption option)
    {
        var dark = (ResourceDictionary)resources.ThemeDictionaries["Dark"];
        var color = option.Color;
        var focus = ColorHelper.FromArgb(255, Pale(color.R), Pale(color.G), Pale(color.B));
        ((SolidColorBrush)dark["WinOTPAccentBrush"]).Color = color;
        ((SolidColorBrush)dark["WinOTPTileBrush"]).Color = color;
        ((SolidColorBrush)dark["WinOTPDialogStrokeBrush"]).Color = color;
        ((SolidColorBrush)dark["TextControlBorderBrushFocused"]).Color = color;
        ((SolidColorBrush)dark["FocusStrokeColorOuterBrush"]).Color = focus;
        ((SolidColorBrush)dark["MenuFlyoutItemBackgroundPressed"]).Color = color;
        ((SolidColorBrush)dark["TextControlSelectionHighlightColor"]).Color = color;
    }

    private static byte Pale(byte channel) => (byte)(channel + (255 - channel) * 0.4);
}
