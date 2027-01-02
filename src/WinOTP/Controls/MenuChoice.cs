using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace WinOTP.Controls;

internal sealed class MenuChoice : StackPanel
{
    public int SelectedIndex { get; private set; }

    public MenuChoice(string label, IReadOnlyList<string> choices, int selected, IReadOnlyList<Color>? samples = null)
    {
        SelectedIndex = selected >= 0 && selected < choices.Count ? selected : 0;
        Spacing = 8;

        var button = new DropDownButton
        {
            Content = choices[SelectedIndex],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            MinHeight = 36
        };
        AutomationProperties.SetName(button, label);
        AutomationProperties.SetItemStatus(button, choices[SelectedIndex]);

        button.Flyout = CreateMenu();
        Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap });
        Children.Add(button);

        MotionMenuFlyout CreateMenu()
        {
            var menu = new MotionMenuFlyout();
            menu.Opening += (_, _) =>
            {
                menu.OverlayInputPassThroughElement = MotionDialog.FindPanel(button);
                menu.FitToAnchor(button, MainWindow.TitleBarHeight, alignRight: false);
            };
            for (var index = 0; index < choices.Count; index++)
            {
                var choiceIndex = index;
                var item = new RadioMenuFlyoutItem
                {
                    Text = choices[index],
                    GroupName = label,
                    IsChecked = index == SelectedIndex
                };
                if (samples is not null)
                    item.Icon = new FontIcon { Glyph = "\uEA3B", FontSize = 12, Foreground = new SolidColorBrush(samples[index]) };
                item.Click += (_, _) =>
                {
                    SelectedIndex = choiceIndex;
                    button.Content = item.Text;
                    AutomationProperties.SetItemStatus(button, item.Text);
                };
                menu.Items.Add(item);
            }
            menu.Closed += (_, _) =>
            {
                button.DispatcherQueue.TryEnqueue(() =>
                {
                    if (button.IsLoaded && ReferenceEquals(button.Flyout, menu)) button.Flyout = CreateMenu();
                });
            };
            return menu;
        }
    }
}
