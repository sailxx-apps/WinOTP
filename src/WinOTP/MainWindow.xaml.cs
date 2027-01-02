using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI.ViewManagement;
using WinRT.Interop;
using Microsoft.UI.Windowing;
using Windows.Graphics;
using ZXing;
using ZXing.Common;
using FormatException = System.FormatException;
using WinOTP.Models;
using WinOTP.Services;
using WinOTP.Controls;

namespace WinOTP;

public sealed partial class MainWindow : Window
{
    internal const double TitleBarHeight = 32;
    private readonly Vault _vault = new();
    private UserSettings _settings = UserSettings.Load();
    private List<Account> _accounts = [];
    private List<Account>? _orderedAccounts;
    private readonly DispatcherTimer _timer = new();
    private readonly Dictionary<ContentPresenter, AccountCard> _visibleCards = [];
    private int _visibleCountdowns;
    private CancellationTokenSource? _clipboardClear;
    private long _lastActivity = Environment.TickCount64;
    private long _lastTickSecond = long.MinValue;
    private ContentDialog? _activeDialog;
    private TaskCompletionSource? _dialogClosed;
    private bool _dialogIsShowing;
    private bool _closed;
    private bool _locked;
    private int _lockRevision;
    private bool _transferInProgress;
    private bool _loadFailed;
    private Guid? _animateCard;
    private readonly MainWindowMotion _windowMotion;

    private sealed class AccountCard(Account account, TextBlock code, TextBlock time, bool isHotp, Visual? fill, long step)
    {
        public readonly Account Account = account;
        public readonly TextBlock Code = code;
        public readonly TextBlock Time = time;
        public readonly bool IsHotp = isHotp;
        public readonly Visual? Fill = fill;
        public long Step = step;
    }

    public MainWindow()
    {
        AccentPalette.Apply(Application.Current.Resources, AccentPalette.Resolve(_settings.AccentColor));
        UiMotion.OverlayAnimations = _settings.OverlayAnimations;
        InitializeComponent();
        TitleBarRow.Height = new GridLength(TitleBarHeight);
        ConfigureInput(SearchBox);
        RootGrid.SizeChanged += (_, args) =>
        {
            var gutter = args.NewSize.Width < 480 ? 16 : 24;
            if (Commands.Margin.Left == gutter) return;
            WindowTitleBar.Margin = new Thickness(gutter, 0, 0, 0);
            Commands.Margin = new Thickness(gutter, 10, gutter, 12);
            AccountViewport.Padding = new Thickness(gutter, 0, gutter, 20);
        };
        ApplyBackdrop();
        var windowHandle = WindowNative.GetWindowHandle(this);
        var appWindow = AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(windowHandle));
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(WindowTitleBar);
        if (AppWindowTitleBar.IsCustomizationSupported())
            appWindow.TitleBar.IconShowOptions = IconShowOptions.HideIconAndSystemMenu;
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "WinOTP.ico");
        if (File.Exists(iconPath)) appWindow.SetIcon(iconPath);
        RootGrid.ActualThemeChanged += (_, _) => { ApplyTitleBarTheme(); RenderAccounts(refresh: true); };
        ApplyTitleBarTheme();
        double scale = GetDpiForWindow(windowHandle) / 96d;
        if (scale == 0) scale = 1;
        appWindow.Resize(new SizeInt32((int)Math.Round(432 * scale), (int)Math.Round(528 * scale)));
        if (appWindow.Presenter is OverlappedPresenter presenter)
        {
            SetMinimumSize(scale);
            RootGrid.Loaded += (_, _) => RootGrid.XamlRoot.Changed += (_, _) =>
            {
                var currentScale = RootGrid.XamlRoot.RasterizationScale;
                if (currentScale == scale) return;
                scale = currentScale;
                SetMinimumSize(scale);
            };

            void SetMinimumSize(double factor)
            {
                presenter.PreferredMinimumWidth = (int)Math.Round(400 * factor);
                presenter.PreferredMinimumHeight = (int)Math.Round(384 * factor);
            }
        }
        _windowMotion = new MainWindowMotion(this, RootGrid);
        _windowMotion.MinimizedChanged += () =>
        {
            if (!_closed && !_loadFailed && !_locked && !_windowMotion.IsMinimized) UpdateCodes();
            ScheduleCodeTick();
        };
        _tray = new TrayIcon(windowHandle, iconPath, () =>
        {
            try { ShowWindow(); }
            catch (Exception ex) { LogStartup($"Tray restore failed: {ex.GetType().Name}"); }
        }, () => DispatcherQueue.TryEnqueue(_windowMotion.Close));
        Closed += (_, _) => { _closed = true; _timer.Stop(); _clipboardClear?.Cancel(); _tray.Dispose(); };
        UpdateVisibilityButton();
        RootGrid.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => Touch()), true);
        RootGrid.AddHandler(UIElement.KeyDownEvent, new Microsoft.UI.Xaml.Input.KeyEventHandler((_, _) => Touch()), true);
        _timer.Tick += async (_, _) =>
        {
            _timer.Stop();
            try
            {
                if (!_locked && _settings.HasPassword && _settings.AutoLockMinutes > 0 && InactivityRemaining <= TimeSpan.Zero) await LockAndUnlock();
                else if (!_windowMotion.IsMinimized && _visibleCountdowns > 0) UpdateCodes();
            }
            catch (Exception ex) { LogStartup($"Timer action failed: {ex.GetType().Name}"); }
            finally { ScheduleCodeTick(); }
        };
        ((FrameworkElement)Content).Loaded += async (_, _) =>
        {
            try
            {
                if (_settings.HasPassword)
                {
                    _locked = true;
                    if (!await Unlock()) return;
                    _locked = false;
                    if (_closed) return;
                    Touch();
                }
                else _accounts = _vault.Load();
                RenderAccounts(refresh: true);
                UiMotion.Enter(Commands);
                if (EmptyState.Visibility != Visibility.Visible) UiMotion.Enter(AccountList);
                LogStartup("Initial account list rendered");
            }
            catch (Exception ex)
            {
                _loadFailed = true;
                LogStartup($"Initial screen failed: {ex.GetType().Name}");
                _timer.Stop();
                Commands.Visibility = Visibility.Collapsed;
                EmptyState.Visibility = Visibility.Collapsed;
                AccountList.ItemsSource = null;
                LoadError.Visibility = Visibility.Visible;
            }
        };
    }

    internal void ShowWindow() => _windowMotion.Show();

    private static void LogStartup(string message)
    {
        try
        {
            var directory = DataPaths.Root;
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "startup.log"), $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch { }
    }

    private void ApplyBackdrop()
    {
        SystemBackdrop = _settings.UseAcrylicBackdrop
            ? new DesktopAcrylicBackdrop()
            : MicaController.IsSupported()
                ? new PersistentMicaBackdrop()
                : new MicaBackdrop { Kind = MicaKind.BaseAlt };
    }

    private void ScheduleCodeTick()
    {
        _timer.Stop();
        if (_closed || _loadFailed || _locked) return;
        var due = _windowMotion?.IsMinimized != true && _visibleCountdowns > 0
            ? TimeSpan.FromMilliseconds(1012 - DateTimeOffset.UtcNow.Millisecond)
            : TimeSpan.MaxValue;
        if (_settings.HasPassword && _settings.AutoLockMinutes > 0)
        {
            var lockIn = InactivityRemaining;
            if (lockIn < due) due = lockIn;
        }
        if (due == TimeSpan.MaxValue) return;
        _timer.Interval = due > TimeSpan.Zero ? due : TimeSpan.FromMilliseconds(1);
        _timer.Start();
    }

    private void RenderAccounts(bool refresh = false, Guid? addedAccountId = null)
    {
        if (_closed || _loadFailed) return;
        if (refresh) _orderedAccounts = null;
        var ordered = _orderedAccounts ??= _accounts.OrderByDescending(a => a.Favorite)
            .ThenBy(a => a.Issuer).ThenBy(a => a.Name).ToList();
        var q = SearchBox.Text.Trim();
        var visible = q.Length == 0 ? ordered : ordered.FindAll(account =>
            account.Issuer.Contains(q, StringComparison.OrdinalIgnoreCase) || account.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
        var sourceChanged = refresh || AccountList.ItemsSource is not List<Account> previous || !visible.SequenceEqual(previous);
        if (sourceChanged)
        {
            _animateCard = addedAccountId;
            AccountList.ItemsSource = visible;
        }
        var wasEmpty = EmptyState.Visibility == Visibility.Visible;
        var showEmpty = visible.Count == 0 && !_locked;
        EmptyState.Visibility = showEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (showEmpty)
        {
            var isEmpty = _accounts.Count == 0;
            EmptyIcon.Glyph = isEmpty ? "\uEA18" : "\uE721";
            EmptyTitle.Text = isEmpty ? "No accounts yet" : "No matching accounts";
            EmptyDescription.Text = isEmpty ? "Add an account to generate verification codes." : "Try a different service or account name.";
            EmptyImportButton.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
            if (!wasEmpty) UiMotion.Enter(EmptyState);
        }
        else if (wasEmpty && visible.Count > 0) UiMotion.Enter(AccountList);
        if (sourceChanged) ScheduleCodeTick();
    }

    private void PrepareAccountCard(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not ContentPresenter host || sender.ItemsSource is not List<Account> accounts) return;
        var account = accounts[args.Index];
        var card = BuildCard(account, DateTimeOffset.UtcNow, out var state);
        host.Content = card;
        if (_animateCard == account.Id)
        {
            UiMotion.Enter(card, 6);
            _animateCard = null;
        }
        if (state is null) return;
        _visibleCards.Add(host, state);
        if (state.Fill is not null && ++_visibleCountdowns == 1) ScheduleCodeTick();
    }

    private void ClearAccountCard(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is not ContentPresenter host) return;
        if (_visibleCards.Remove(host, out var state) && state.Fill is { } fill)
        {
            --_visibleCountdowns;
            fill.StopAnimation("Scale.X");
        }
        host.Content = null;
    }

    private Border BuildCard(Account a, DateTimeOffset now, out AccountCard? state)
    {
        var seconds = now.ToUnixTimeSeconds();
        var code = HiddenCode(a);
        var error = "";
        try
        {
            if (_settings.HideCodes) Otp.Validate(a);
            else code = Otp.Generate(a, seconds);
        }
        catch (Exception) { error = "Invalid account parameters"; }
        var isHotp = string.Equals(a.Type, "HOTP", StringComparison.OrdinalIgnoreCase);
        var hasIssuer = !string.IsNullOrWhiteSpace(a.Issuer);
        var displayName = hasIssuer ? a.Issuer : string.IsNullOrWhiteSpace(a.Name) ? "Unnamed account" : a.Name;
        var title = new TextBlock { Text = displayName, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var name = new TextBlock { Text = a.Name, FontSize = 12, Foreground = Brush("TextFillColorSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis };
        var codeBlock = new TextBlock
        {
            Text = code,
            FontFamily = CodeFont,
            FontSize = 28,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            CharacterSpacing = 45,
            Foreground = Brush(error.Length == 0 ? "WinOTPAccentBrush" : "TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var metadata = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        metadata.Children.Add(title);
        if (hasIssuer && !string.IsNullOrWhiteSpace(a.Name) && !string.Equals(a.Name, a.Issuer, StringComparison.Ordinal))
            metadata.Children.Add(name);
        var timeBlock = new TextBlock
        {
            FontSize = 12,
            Foreground = Brush("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (error.Length > 0 || isHotp)
        {
            var detail = error.Length > 0 ? error : "Updates on copy";
            timeBlock.Text = error.Length > 0 ? "Invalid" : "HOTP";
            AutomationProperties.SetName(timeBlock, $"{timeBlock.Text}. {detail}");
            ToolTipService.SetToolTip(timeBlock, detail);
        }
        else SetTimeRemaining(timeBlock, a.Period - seconds % a.Period);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var copy = new Button { Content = "Copy code", MinWidth = 94, MinHeight = 34, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 4, 8, 4), IsEnabled = error.Length == 0 };
        if (copy.IsEnabled) ApplyAccentForeground(copy);
        AutomationProperties.SetName(copy, $"Copy code for {displayName}");
        var copyRevision = 0;
        copy.Click += async (_, _) =>
        {
            if (_activeDialog is not null || _locked) return;
            Touch();
            try
            {
                var current = Otp.Generate(a);
                if (isHotp)
                {
                    if (a.Counter == long.MaxValue) throw new InvalidOperationException("HOTP counter has reached its maximum value.");
                    a.Counter++;
                    try { Save(); } catch { a.Counter--; throw; }
                    UpdateCodes(force: true);
                }
                var copyId = CodeClipboard.Copy(current);
                _clipboardClear?.Cancel();
                if (_settings.ClipboardClearSeconds > 0)
                    _ = ClearClipboardAfter(copyId, _settings.ClipboardClearSeconds);
                var revision = ++copyRevision;
                copy.Content = "Copied";
                await Task.Delay(1100);
                if (!_closed && revision == copyRevision) copy.Content = "Copy code";
            }
            catch (Exception) { await ShowError("Code not copied", "Check the account and vault access, then try again. A HOTP counter may have advanced if the clipboard was busy."); }
        };
        var pin = CardButton(a.Favorite ? "\uE735" : "\uE734", a.Favorite ? "Remove from favorites" : "Add to favorites");
        if (a.Favorite && pin.Content is FontIcon pinnedIcon) pinnedIcon.Foreground = Brush("WinOTPAccentBrush");
        pin.Click += async (_, _) =>
        {
            if (_activeDialog is not null || _locked) return;
            a.Favorite = !a.Favorite;
            try { Save(); }
            catch (Exception)
            {
                a.Favorite = !a.Favorite;
                await ShowError("Favorite not saved", "Check that the vault is writable.");
                return;
            }
            RenderAccounts(refresh: true);
        };
        var edit = CardButton("\uE712", "Account actions");
        edit.Click += (_, _) =>
        {
            if (_activeDialog is not null || _locked) return;
            var menu = new MotionMenuFlyout { OverlayInputPassThroughElement = RootGrid };
            menu.AddAction("Edit", "\uE70F", () => EditAccount(a));
            menu.AddAction("Delete", "\uE74D", () => DeleteAccount(a));
            menu.FitToAnchor(edit, WindowTitleBar.ActualHeight, alignRight: true);
            menu.ShowAt(edit);
        };
        actions.Children.Add(pin); actions.Children.Add(edit);
        var top = new Grid { ColumnSpacing = 10 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.Children.Add(metadata);
        Grid.SetColumn(actions, 1); top.Children.Add(actions);
        var body = new StackPanel { Spacing = 4 };
        body.Children.Add(top);
        var codeRow = new Grid { ColumnSpacing = 8 };
        codeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        codeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        codeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        codeRow.Children.Add(codeBlock);
        Grid.SetColumn(timeBlock, 1); codeRow.Children.Add(timeBlock);
        Grid.SetColumn(copy, 2); codeRow.Children.Add(copy);
        body.Children.Add(codeRow);
        Visual? countdown = null;
        if (!isHotp && a.Period > 0 && error.Length == 0)
        {
            var fill = new Border { Style = (Style)RootGrid.Resources["CountdownFillStyle"] };
            var track = new Border
            {
                Style = (Style)RootGrid.Resources["CountdownTrackStyle"],
                Child = fill,
                IsHitTestVisible = false
            };
            AutomationProperties.SetAccessibilityView(track, AccessibilityView.Raw);
            body.Children.Add(track);
            countdown = ElementCompositionPreview.GetElementVisual(fill);
            UpdateCountdown(a, countdown, now, UiMotion.Enabled);
        }
        state = error.Length == 0
            ? new AccountCard(a, codeBlock, timeBlock, isHotp, countdown, isHotp ? a.Counter : seconds / a.Period)
            : null;
        return new Border { Style = (Style)RootGrid.Resources["AccountCardStyle"], Child = body };
    }

    private static readonly FontFamily CodeFont = new("ms-appx:///Assets/Fonts/CascadiaCode.ttf#Cascadia Code");

    private static void SetTimeRemaining(TextBlock label, long seconds)
    {
        label.Text = $"{seconds}s";
        AutomationProperties.SetName(label, $"Refreshes in {seconds} seconds");
    }

    private static Button CardButton(string glyph, string label)
    {
        var icon = new FontIcon { Glyph = glyph, FontSize = 14 };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        var button = new Button
        {
            Content = icon,
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Width = 34,
            MinHeight = 34,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8)
        };
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        return button;
    }

    private async Task DeleteAccount(Account account)
    {
        var dialog = new MotionDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "Delete account?",
            Content = $"{account.Issuer} · {account.Name}",
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };
        if (await ShowDialog(dialog) != ContentDialogResult.Primary || _locked || _loadFailed) return;
        var updated = _accounts.Where(existing => existing != account).ToList();
        try { _vault.Save(updated); }
        catch (Exception) { await ShowError("Account not deleted", "Check that the vault is writable."); return; }
        _accounts = updated;
        RenderAccounts(refresh: true);
    }

    private static void UpdateCountdown(Account account, Visual fill, DateTimeOffset now, bool animate)
    {
        var seconds = now.ToUnixTimeSeconds();
        var remaining = account.Period - seconds % account.Period;
        fill.StopAnimation("Scale.X");
        var duration = TimeSpan.FromSeconds(remaining) - TimeSpan.FromTicks(now.Ticks % TimeSpan.TicksPerSecond);
        var fraction = (float)(duration.TotalSeconds / account.Period);
        fill.Scale = new Vector3(fraction, 1, 1);
        if (!animate) return;
        var compositor = fill.Compositor;
        using var animation = compositor.CreateScalarKeyFrameAnimation();
        using var linear = compositor.CreateLinearEasingFunction();
        animation.Duration = duration < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : duration;
        animation.InsertKeyFrame(0, fraction);
        animation.InsertKeyFrame(1, 0, linear);
        fill.StartAnimation("Scale.X", animation);
    }

    private async Task EditAccount(Account? edit = null)
    {
        if (_loadFailed || _locked) return;
        var issuer = Input("Service", edit?.Issuer ?? ""); var name = Input("Account / email", edit?.Name ?? "");
        var secret = PasswordInput("Secret key (Base32)", 0); secret.Password = edit?.Secret ?? "";
        string[] algorithms = ["SHA1", "SHA256", "SHA512"];
        var algo = new MenuChoice("Algorithm", algorithms,
            Array.FindIndex(algorithms, value => string.Equals(value, edit?.Algorithm, StringComparison.OrdinalIgnoreCase)));
        var digits = new MenuChoice("Digits", ["6", "8"], edit?.Digits == 8 ? 1 : 0);
        var period = Input("Period (seconds)", (edit?.Period ?? 30).ToString());
        var type = new MenuChoice("Type", ["TOTP", "HOTP"],
            string.Equals(edit?.Type, "HOTP", StringComparison.OrdinalIgnoreCase) ? 1 : 0);
        var form = new StackPanel { Spacing = 8 };
        var error = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, Visibility = Visibility.Collapsed };
        form.Children.Add(error);
        form.Children.Add(issuer);
        form.Children.Add(name);
        form.Children.Add(secret);
        form.Children.Add(FieldPair(algo, digits));
        form.Children.Add(FieldPair(type, period));
        var dialog = new MotionDialog { XamlRoot = Content.XamlRoot, Title = edit == null ? "Add account" : "Edit account", Content = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden }, PrimaryButtonText = "Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };
        Guid? addedAccountId = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            if (_closed || _locked || _loadFailed) return;
            if (!int.TryParse(period.Text, out var periodSeconds))
            {
                ShowFormError("Enter a period in whole seconds.");
                return;
            }
            var account = new Account
            {
                Id = edit?.Id ?? Guid.NewGuid(), Counter = edit?.Counter ?? 0, Favorite = edit?.Favorite ?? false,
                Issuer = issuer.Text.Trim(), Name = name.Text.Trim(), Secret = secret.Password.Trim(), Algorithm = algorithms[algo.SelectedIndex],
                Digits = digits.SelectedIndex == 1 ? 8 : 6, Period = periodSeconds, Type = type.SelectedIndex == 1 ? "HOTP" : "TOTP"
            };
            if (edit is null && account.Issuer.Length == 0 && account.Name.Length == 0)
            {
                ShowFormError("Enter a service or account name.");
                return;
            }
            try { Otp.Validate(account); }
            catch (FormatException)
            {
                ShowFormError("Check the Base32 secret and code period.");
                return;
            }
            if (edit is null && _accounts.Any(existing => existing.Issuer == account.Issuer &&
                existing.Name == account.Name && SameSecret(existing, account)))
            {
                ShowFormError("This account already exists.");
                return;
            }
            var updated = _accounts.ToList();
            if (edit is null) updated.Add(account);
            else
            {
                var index = updated.FindIndex(existing => existing.Id == edit.Id);
                if (index < 0)
                {
                    ShowFormError("This account is no longer available.");
                    return;
                }
                updated[index] = account;
            }
            try { _vault.Save(updated); }
            catch (Exception)
            {
                ShowFormError("Unable to save. Check that the vault is writable.");
                return;
            }
            _accounts = updated;
            addedAccountId = edit is null ? account.Id : null;
            args.Cancel = false;
        };
        try
        {
            if (await ShowDialog(dialog) == ContentDialogResult.Primary)
                RenderAccounts(refresh: true, addedAccountId: addedAccountId);
        }
        finally { secret.Password = ""; }

        void ShowFormError(string message)
        {
            error.Message = message;
            if (!error.IsOpen)
            {
                error.IsOpen = true;
                error.Visibility = Visibility.Visible;
                UiMotion.Enter(error);
            }
            ((ScrollViewer)dialog.Content).ChangeView(null, 0, null);
        }
    }

    private async void Add_Click(object sender, RoutedEventArgs e) => await EditAccount();
    private async void Import_Click(object sender, RoutedEventArgs e) => await ImportAccounts();

    private void OpenCommandsMenu(object sender, RoutedEventArgs e)
    {
        if (_activeDialog is not null || _locked) return;
        // A fresh popup avoids stale pointer targets after WinUI reopens a flyout.
        var menu = new MotionMenuFlyout { OverlayInputPassThroughElement = RootGrid };
        menu.AddAction("Import", "\uE8B5", ImportAccounts);
        menu.AddAction("Backup", "\uE74E", BackupAccounts);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.AddAction("Settings", "\uE713", ShowSettings);
        if (_settings.HasPassword) menu.AddAction("Lock now", "\uE72E", LockAndUnlock);
        var anchor = (Button)sender;
        menu.FitToAnchor(anchor, WindowTitleBar.ActualHeight, alignRight: true);
        menu.ShowAt(anchor);
    }

    private Task ImportAccounts() => RunTransfer(ImportAccounts);
    private Task BackupAccounts() => RunTransfer(BackupAccounts);

    private async Task RunTransfer(Func<int, Task> operation)
    {
        if (_closed || _loadFailed || _locked || _transferInProgress) return;
        _transferInProgress = true;
        try { await operation(_lockRevision); }
        finally { _transferInProgress = false; }
    }

    private bool CanContinueTransfer(int revision) => !_closed && !_locked && revision == _lockRevision;

    private async Task ImportAccounts(int revision)
    {
        var text = ConfigureInput(new TextBox { PlaceholderText = "otpauth:// or otpauth-migration:// URI", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 86 });
        var choose = new Button { Content = "Open QR image…", HorizontalAlignment = HorizontalAlignment.Stretch };
        var pasteImage = new Button { Content = "Paste QR image", HorizontalAlignment = HorizontalAlignment.Stretch };
        var backupFile = new Button { Content = "Open backup file…", HorizontalAlignment = HorizontalAlignment.Stretch };
        var status = new TextBlock { Text = "Choose an image or backup, or paste an otpauth URI.", TextWrapping = TextWrapping.Wrap };
        var content = new StackPanel { Spacing = 8 }; content.Children.Add(status); content.Children.Add(choose); content.Children.Add(pasteImage); content.Children.Add(backupFile); content.Children.Add(text);
        var dlg = new MotionDialog { XamlRoot = Content.XamlRoot, Title = "Import accounts", Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden }, PrimaryButtonText = "Continue", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };
        choose.Click += async (_, _) => await LoadInput(ScanFile, "QR image processed.", "Cannot read the QR image. Choose a clear image under 25 MB and 16 megapixels.");
        pasteImage.Click += async (_, _) => await LoadInput(ScanClipboardImage, "Clipboard image processed.", "Cannot read a QR image from the clipboard.");
        backupFile.Click += async (_, _) => await LoadInput(ReadBackupFile, "File selected.", "Cannot open the backup. Check access and the 20 MB size limit.");
        var result = await ShowDialog(dlg);
        var input = text.Text.Trim();
        text.Text = "";
        if (result != ContentDialogResult.Primary || !CanContinueTransfer(revision)) return;
        try
        {
            if (input.Length > 20_000_000) throw new FormatException("Import exceeds the 20 MB limit.");
            Touch();
            List<Account> imported;
            if (input.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase)) imported = [OtpUriParser.Parse(input)];
            else if (input.StartsWith("otpauth-migration://", StringComparison.OrdinalIgnoreCase)) imported = MigrationParser.ParseUri(input);
            else if (input.StartsWith("NOIRPASS1:", StringComparison.Ordinal))
            {
                var password = await AskPassword("Backup password");
                if (password is null || !CanContinueTransfer(revision)) return;
                imported = await Task.Run(() => ReadWinOtpBackup(input, password));
            }
            else if (input.StartsWith("NOIRAUTH1:", StringComparison.Ordinal))
                imported = await Task.Run(() => ReadWinOtpBackup(input, null));
            else if (input.StartsWith('{'))
            {
                string? password = null;
                if (await Task.Run(() => AegisImporter.RequiresPassword(input)))
                {
                    if (!CanContinueTransfer(revision)) return;
                    password = await AskPassword("Aegis backup password");
                    if (password is null || !CanContinueTransfer(revision)) return;
                }
                if (!CanContinueTransfer(revision)) return;
                imported = await Task.Run(() => AegisImporter.Parse(input, password));
            }
            else throw new FormatException("Choose a supported backup or paste an OTP URI.");
            if (CanContinueTransfer(revision)) await PreviewImport(imported);
        }
        catch (Exception)
        {
            if (CanContinueTransfer(revision))
                await ShowError("Import failed", "Check the file format, account parameters and password. Import supports up to 500 accounts and 8 Aegis key slots.");
        }

        async Task LoadInput(Func<Task<string?>> read, string success, string failure)
        {
            if (!dlg.IsPrimaryButtonEnabled) return;
            dlg.IsPrimaryButtonEnabled = choose.IsEnabled = pasteImage.IsEnabled = backupFile.IsEnabled = false;
            try
            {
                var loaded = await read();
                if (loaded is not null && _activeDialog == dlg && CanContinueTransfer(revision))
                {
                    text.Text = loaded;
                    status.Text = success;
                }
            }
            catch (Exception)
            {
                if (_activeDialog == dlg && CanContinueTransfer(revision)) status.Text = failure;
            }
            finally { dlg.IsPrimaryButtonEnabled = choose.IsEnabled = pasteImage.IsEnabled = backupFile.IsEnabled = true; }
        }
    }
    private async Task<string?> ScanFile()
    {
        var picker = new FileOpenPicker(); foreach (var extension in new[] { ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff" }) picker.FileTypeFilter.Add(extension);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var file = await picker.PickSingleFileAsync(); if (file == null) return null;
        if ((await file.GetBasicPropertiesAsync()).Size > 25 * 1024 * 1024) throw new FormatException("Изображение больше допустимого размера 25 МБ.");
        using var stream = await file.OpenAsync(Windows.Storage.FileAccessMode.Read); return await DecodeImage(stream);
    }
    private async Task<string?> ReadBackupFile()
    {
        var picker = new FileOpenPicker(); picker.FileTypeFilter.Add(".json"); picker.FileTypeFilter.Add(".txt"); picker.FileTypeFilter.Add(".winotp");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        var file = await picker.PickSingleFileAsync();
        if (file is null) return null;
        if ((await file.GetBasicPropertiesAsync()).Size > 20 * 1024 * 1024) throw new FormatException("Файл импорта больше допустимого размера 20 МБ.");
        return await Windows.Storage.FileIO.ReadTextAsync(file);
    }
    private static async Task<string?> ScanClipboardImage()
    {
        var view = Clipboard.GetContent(); if (!view.Contains(StandardDataFormats.Bitmap)) throw new FormatException("В буфере нет изображения.");
        var reference = await view.GetBitmapAsync(); using var stream = await reference.OpenReadAsync(); return await DecodeImage(stream);
    }
    private static async Task<string?> DecodeImage(IRandomAccessStream stream)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream);
        if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 || (ulong)decoder.PixelWidth * decoder.PixelHeight > 16_000_000)
            throw new FormatException("Изображение QR слишком большое для безопасной обработки (максимум 16 мегапикселей).");
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        var bytes = pixels.DetachPixelData();
        var width = (int)decoder.OrientedPixelWidth;
        var height = (int)decoder.OrientedPixelHeight;
        try
        {
            return await Task.Run(() =>
            {
                var reader = new BarcodeReaderGeneric { AutoRotate = true, Options = new DecodingOptions { TryHarder = true, PossibleFormats = [BarcodeFormat.QR_CODE] } };
                var result = reader.Decode(bytes, width, height, RGBLuminanceSource.BitmapFormat.BGRA32)
                    ?? throw new FormatException("На изображении не найден QR-код. Попробуйте выбрать более чёткую картинку.");
                return result.Text;
            });
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
    }
    private async Task PreviewImport(List<Account> imported)
    {
        if (imported.Count == 0) throw new FormatException("Формат не содержит аккаунтов.");
        if (imported.Count > 500) throw new FormatException("В одном импорте можно добавить не более 500 аккаунтов.");
        foreach (var account in imported)
        {
            if (account is null) throw new FormatException("Импорт содержит пустую запись аккаунта.");
            account.Issuer ??= "";
            account.Name ??= "";
            Otp.Validate(account);
            account.Id = Guid.NewGuid();
        }
        var rows = new StackPanel { Spacing = 6 };
        var choices = new List<(Account Account, CheckBox Check)>();
        var known = _accounts.ToLookup(account => (account.Issuer, account.Name))
            .ToDictionary(group => group.Key, group => group.ToList());
        foreach (var account in imported)
        {
            var key = (account.Issuer, account.Name);
            if (!known.TryGetValue(key, out var matches)) known.Add(key, matches = []);
            var duplicate = matches.Count > 0 && matches.Any(existing => SameSecret(existing, account));
            if (!duplicate) matches.Add(account);
            var label = string.Join(" · ", new[] { account.Issuer, account.Name }.Where(value => !string.IsNullOrWhiteSpace(value)));
            if (label.Length == 0) label = "Unnamed account";
            if (duplicate) label += " (duplicate)";
            var check = new CheckBox
            {
                IsChecked = !duplicate,
                IsEnabled = !duplicate,
                Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis }
            };
            AutomationProperties.SetName(check, label);
            ToolTipService.SetToolTip(check, label);
            choices.Add((account, check)); rows.Children.Add(check);
        }
        var dlg = new MotionDialog { XamlRoot = Content.XamlRoot, Title = $"Review import · {imported.Count} accounts", Content = new ScrollViewer { Content = rows, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden }, PrimaryButtonText = "Add selected", CloseButtonText = "Cancel" };
        if (await ShowDialog(dlg) != ContentDialogResult.Primary || _locked) return;
        var selected = choices.Where(choice => choice.Check.IsChecked == true).Select(choice => choice.Account).ToList();
        if (selected.Count == 0) return;
        var updated = _accounts.Concat(selected).ToList();
        _vault.Save(updated); _accounts = updated; RenderAccounts(refresh: true);
    }
    private static bool SameSecret(Account first, Account second)
    {
        if (first.Secret == second.Secret) return true;
        var firstKey = Otp.DecodeBase32(first.Secret);
        var secondKey = Otp.DecodeBase32(second.Secret);
        try { return firstKey.AsSpan().SequenceEqual(secondKey); }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(firstKey);
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(secondKey);
        }
    }
    private static List<Account> ReadWinOtpBackup(string input, string? password)
    {
        var encrypted = Convert.FromBase64String(input[10..]);
        try
        {
            var plain = password is null ? ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser)
                : DecryptBackup(encrypted, password);
            try { return JsonSerializer.Deserialize<List<Account>>(plain) ?? []; }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { CryptographicOperations.ZeroMemory(encrypted); }
    }
    private async Task BackupAccounts(int revision)
    {
        try
        {
            var password = await AskPassword("Backup password");
            if (password is null || !CanContinueTransfer(revision)) return;
            if (password.Length < 8) { await ShowError("Password too short", "Use at least 8 characters."); return; }
            var picker = new FileSavePicker { SuggestedFileName = $"WinOTP-backup-{DateTime.Now:yyyy-MM-dd}" };
            picker.FileTypeChoices.Add("Encrypted WinOTP backup", new List<string> { ".winotp" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSaveFileAsync();
            if (file is null || !CanContinueTransfer(revision)) return;
            var raw = JsonSerializer.SerializeToUtf8Bytes(_accounts);
            try
            {
                var data = await Task.Run(() => "NOIRPASS1:" + Convert.ToBase64String(EncryptBackup(raw, password)));
                if (!CanContinueTransfer(revision)) return;
                await Windows.Storage.FileIO.WriteTextAsync(file, data);
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
            if (CanContinueTransfer(revision)) await ShowError("Backup saved", "Keep the encrypted file and its password in separate safe places.");
        }
        catch (Exception)
        {
            if (CanContinueTransfer(revision)) await ShowError("Backup not saved", "Check access to the destination and try again.");
        }
    }
    private async Task<string?> AskPassword(string title)
    {
        var box = PasswordInput("Password", 300); var dlg = new MotionDialog { XamlRoot = Content.XamlRoot, Title = title, Content = box, PrimaryButtonText = "Continue", CloseButtonText = "Cancel" };
        var result = await ShowDialog(dlg);
        var password = result == ContentDialogResult.Primary ? box.Password : null;
        box.Password = "";
        return password;
    }
    private static byte[] EncryptBackup(byte[] plain, string password)
    {
        var salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16); var nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12); var tag = new byte[16]; var ciphertext = new byte[plain.Length]; var key = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, System.Security.Cryptography.HashAlgorithmName.SHA256, 32);
        try { using var aes = new System.Security.Cryptography.AesGcm(key, 16); aes.Encrypt(nonce, plain, ciphertext, tag); return [.. salt, .. nonce, .. tag, .. ciphertext]; }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(key); }
    }
    private static byte[] DecryptBackup(byte[] blob, string password)
    {
        if (blob.Length < 44) throw new FormatException("Файл резервной копии повреждён.");
        var salt = blob.AsSpan(0, 16); var nonce = blob.AsSpan(16, 12); var tag = blob.AsSpan(28, 16); var ciphertext = blob.AsSpan(44); var plain = new byte[ciphertext.Length]; var key = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, System.Security.Cryptography.HashAlgorithmName.SHA256, 32);
        try { using var aes = new System.Security.Cryptography.AesGcm(key, 16); aes.Decrypt(nonce, ciphertext, tag, plain); return plain; }
        catch (System.Security.Cryptography.CryptographicException) { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain); throw new FormatException("Пароль неверен или резервная копия повреждена."); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(key); System.Security.Cryptography.CryptographicOperations.ZeroMemory(blob); }
    }
    private static string HiddenCode(Account account) => account.Digits == 8 ? "••••••••" : "••••••";

    private void Search_Changed(object sender, TextChangedEventArgs e) => RenderAccounts();
    private void FocusSearch(Microsoft.UI.Xaml.Input.KeyboardAccelerator sender, Microsoft.UI.Xaml.Input.KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_locked || _loadFailed || _activeDialog is not null) return;
        args.Handled = SearchBox.Focus(FocusState.Keyboard);
        if (args.Handled) SearchBox.SelectAll();
    }

    private void UpdateCodes(bool force = false)
    {
        var now = DateTimeOffset.UtcNow;
        var seconds = now.ToUnixTimeSeconds();
        var secondChanged = seconds != _lastTickSecond;
        if (!force && !secondChanged) return;
        _lastTickSecond = seconds;
        var animateCountdowns = _visibleCountdowns > 0 && UiMotion.Enabled;
        foreach (var card in _visibleCards.Values)
        {
            var account = card.Account;
            var step = card.IsHotp ? account.Counter : seconds / account.Period;
            var stepChanged = step != card.Step;
            if (force || (stepChanged && !_settings.HideCodes))
            {
                var text = _settings.HideCodes ? HiddenCode(account) : Otp.Generate(account, seconds);
                if (card.Code.Text != text) card.Code.Text = text;
            }
            if (!card.IsHotp && secondChanged)
                SetTimeRemaining(card.Time, account.Period - seconds % account.Period);
            if (card.Fill is { } fill && (stepChanged || (secondChanged && !animateCountdowns)))
                UpdateCountdown(account, fill, now, animateCountdowns);
            card.Step = step;
        }
    }

    private void UpdateVisibilityButton()
    {
        var label = _settings.HideCodes ? "Show codes" : "Hide codes";
        ShowCodesIcon.Glyph = _settings.HideCodes ? "\uE890" : "\uED1A";
        AutomationProperties.SetName(ShowCodesButton, label);
        ToolTipService.SetToolTip(ShowCodesButton, label);
    }

    private async void ShowCodes_Click(object sender, RoutedEventArgs e)
    {
        if (_activeDialog is not null || _locked) return;
        Touch();
        _settings.HideCodes = !_settings.HideCodes;
        try { _settings.Save(); }
        catch (Exception)
        {
            _settings.HideCodes = !_settings.HideCodes;
            await ShowError("Preference not saved", "Check that the settings file is writable.");
            return;
        }
        UpdateVisibilityButton();
        UpdateCodes(force: true);
    }
    private async Task ShowSettings()
    {
        if (_loadFailed || _locked) return;
        Touch();
        var hide = new CheckBox { Content = "Hide OTP codes", IsChecked = _settings.HideCodes, MinHeight = 36, VerticalAlignment = VerticalAlignment.Bottom };
        var backdrop = new MenuChoice("Window background", ["Mica Alt", "Acrylic"], _settings.UseAcrylicBackdrop ? 1 : 0);
        var currentAccent = AccentPalette.Resolve(_settings.AccentColor);
        var accent = new MenuChoice("Accent color", AccentPalette.Options.Select(option => option.Name).ToArray(),
            Array.IndexOf(AccentPalette.Options, currentAccent), AccentPalette.Options.Select(option => option.Color).ToArray());
        var motion = new MenuChoice("Animations", ["Follow Windows", "On", "Off"],
            _settings.OverlayAnimations switch { true => 1, false => 2, null => 0 });
        var clear = new MenuChoice("Clear clipboard after", ["Never", "15 seconds", "30 seconds", "60 seconds"],
            _settings.ClipboardClearSeconds switch { 15 => 1, 30 => 2, 60 => 3, _ => 0 });
        var idle = new MenuChoice("Lock after inactivity", ["Never", "1 minute", "5 minutes", "10 minutes", "15 minutes"],
            _settings.AutoLockMinutes switch { 1 => 1, 5 => 2, 10 => 3, 15 => 4, _ => 0 });
        var hadPassword = _settings.HasPassword;
        var protect = new CheckBox { Content = "Require master password", IsChecked = hadPassword };
        var pass = PasswordInput(hadPassword ? "New password (leave blank to keep)" : "Master password", 0);
        var passwordHelp = Label("Locks the app when it starts or after inactivity.");
        var passwordError = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, Visibility = Visibility.Collapsed };
        protect.Checked += (_, _) => UpdatePasswordFields();
        protect.Unchecked += (_, _) => UpdatePasswordFields();
        UpdatePasswordFields();
        var form = new StackPanel { Spacing = 8 };
        form.Children.Add(FieldPair(backdrop, accent));
        form.Children.Add(FieldPair(motion, hide));
        form.Children.Add(FieldPair(clear, idle));
        form.Children.Add(protect);
        form.Children.Add(pass);
        form.Children.Add(passwordHelp);
        form.Children.Add(passwordError);
        var version = typeof(App).Assembly.GetName().Version;
        form.Children.Add(new Border { Height = 1, Background = Brush("ControlStrokeColorDefaultBrush"), Margin = new Thickness(0, 8, 0, 0) });
        form.Children.Add(new TextBlock { Text = version is null ? "Version unavailable" : $"Version {version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}", FontSize = 12, Foreground = Brush("TextFillColorSecondaryBrush"), Margin = new Thickness(0, 4, 0, 0) });
        var dlg = new MotionDialog { XamlRoot = Content.XamlRoot, Title = "Settings", Content = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden }, PrimaryButtonText = "Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };
        dlg.PrimaryButtonClick += (_, args) =>
        {
            if (protect.IsChecked != true || (hadPassword && pass.Password.Length == 0)) return;
            if (!string.IsNullOrWhiteSpace(pass.Password) && pass.Password.Length >= 8) return;
            args.Cancel = true;
            passwordError.Message = "Use at least 8 characters for the master password.";
            passwordError.Visibility = Visibility.Visible;
            passwordError.IsOpen = true;
            pass.Focus(FocusState.Programmatic);
            passwordError.StartBringIntoView();
        };
        var result = await ShowDialog(dlg);
        var newPassword = pass.Password;
        pass.Password = "";
        if (result != ContentDialogResult.Primary) return;
        var updated = _settings.Copy();
        var selectedAccent = AccentPalette.Options[accent.SelectedIndex];
        updated.AccentColor = selectedAccent.Id;
        updated.OverlayAnimations = motion.SelectedIndex switch { 1 => true, 2 => false, _ => null };
        updated.UseAcrylicBackdrop = backdrop.SelectedIndex == 1;
        updated.HideCodes = hide.IsChecked == true;
        updated.ClipboardClearSeconds = clear.SelectedIndex switch { 1 => 15, 2 => 30, 3 => 60, _ => 0 };
        updated.AutoLockMinutes = idle.SelectedIndex switch { 1 => 1, 2 => 5, 3 => 10, 4 => 15, _ => 0 };
        try
        {
            if (protect.IsChecked != true) { updated.PasswordSalt = null; updated.PasswordHash = null; }
            if (protect.IsChecked == true && newPassword.Length > 0) updated.SetPassword(newPassword);
            else updated.Save();
        }
        catch (Exception) { await ShowError("Settings not saved", "Check that the settings file is writable."); return; }
        var backdropChanged = updated.UseAcrylicBackdrop != _settings.UseAcrylicBackdrop;
        var codeVisibilityChanged = updated.HideCodes != _settings.HideCodes;
        _settings = updated;
        UiMotion.OverlayAnimations = updated.OverlayAnimations;
        if (backdropChanged) ApplyBackdrop();
        if (selectedAccent != currentAccent) AccentPalette.Apply(Application.Current.Resources, selectedAccent);
        Touch();
        if (codeVisibilityChanged)
        {
            UpdateVisibilityButton();
            UpdateCodes(force: true);
        }
        ScheduleCodeTick();

        void UpdatePasswordFields()
        {
            var enabled = protect.IsChecked == true;
            idle.Visibility = pass.Visibility = passwordHelp.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            if (enabled) return;
            pass.Password = "";
            passwordError.IsOpen = false;
            passwordError.Visibility = Visibility.Collapsed;
        }
    }
    private void Touch() => _lastActivity = Environment.TickCount64;
    private TimeSpan InactivityRemaining => TimeSpan.FromMinutes(_settings.AutoLockMinutes)
        - TimeSpan.FromMilliseconds(Environment.TickCount64 - _lastActivity);
    private async Task<ContentDialogResult> ShowDialog(MotionDialog dialog)
    {
        if (_closed || _activeDialog is not null) return ContentDialogResult.None;
        var showMica = false;
        if (!new AccessibilitySettings().HighContrast)
        {
            var accent = Brush("WinOTPAccentBrush");
            dialog.Resources["AccentButtonBackground"] = accent;
            dialog.Resources["AccentButtonBackgroundPointerOver"] = accent;
            dialog.Resources["AccentButtonBackgroundPressed"] = accent;
            dialog.Resources["AccentButtonBorderBrushPointerOver"] = Brush("AccentButtonBorderBrushPointerOver");
            dialog.Resources["AccentButtonBorderBrushPressed"] = Brush("AccentButtonBorderBrushPressed");
            dialog.BorderBrush = Brush("WinOTPDialogStrokeBrush");
            showMica = MicaController.IsSupported();
        }
        var windowBackdrop = SystemBackdrop;
        var restoreBackdrop = showMica && windowBackdrop is not PersistentMicaBackdrop;
        if (showMica)
        {
            var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            dialog.Background = transparent;
            dialog.Resources["ContentDialogSmokeFill"] = transparent;
            // WinUI can create the smoke popup before applying the dialog template.
            dialog.Resources["SystemControlPageBackgroundMediumAltMediumBrush"] = transparent;
        }
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wasLocked = _locked;
        _dialogClosed = closed;
        _activeDialog = dialog;
        dialog.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => Touch()), true);
        dialog.AddHandler(UIElement.KeyDownEvent, new Microsoft.UI.Xaml.Input.KeyEventHandler((_, _) => Touch()), true);
        var root = dialog.XamlRoot;
        var entranceStarted = false;
        dialog.Opened += (_, _) => EnterPanel();
        if (dialog.Content is FrameworkElement content) content.Loaded += (_, _) => EnterPanel();
        dialog.Closing += async (_, args) =>
        {
            if (_closed || _locked != wasLocked || !UiMotion.OverlaysEnabled || dialog.Panel is not { } panel) return;
            var deferral = args.GetDeferral();
            try { await UiMotion.AnimatePopup(panel, 0, .96, 135); }
            finally { deferral.Complete(); }
        };
        root.Changed += FitDialog;
        try
        {
            if (showMica)
            {
                // Hide account data before drawing the transparent dialog on the same frame.
                UiMotion.SetOpacity(Commands, 0);
                UiMotion.SetOpacity(AccountViewport, 0);
                if (restoreBackdrop) SystemBackdrop = new PersistentMicaBackdrop();
            }
            _dialogIsShowing = true;
            var result = await dialog.ShowAsync();
            return _closed || _locked != wasLocked ? ContentDialogResult.None : result;
        }
        finally
        {
            root.Changed -= FitDialog;
            if (showMica && !_closed)
            {
                if (restoreBackdrop) SystemBackdrop = windowBackdrop;
                _ = UiMotion.FadeTo(1, 120, Commands, AccountViewport);
            }
            _dialogIsShowing = false;
            _activeDialog = null;
            _dialogClosed = null;
            closed.SetResult();
            if (!_locked) { Touch(); ScheduleCodeTick(); }
        }

        void FitDialog(XamlRoot sender, XamlRootChangedEventArgs? args)
        {
            dialog.FitToWindow(sender.Size.Width, sender.Size.Height, WindowTitleBar.ActualHeight);
        }

        void EnterPanel()
        {
            FitDialog(root, null);
            if (entranceStarted || !UiMotion.OverlaysEnabled || dialog.Panel is not { IsLoaded: true } panel) return;
            entranceStarted = true;
            UiMotion.PreparePopup(panel, new Windows.Foundation.Point(.5, .5), .92);
            _ = UiMotion.AnimatePopup(panel, 1, 1, 235);
        }
    }
    private async Task ClearClipboardAfter(string copyId, int seconds)
    {
        using var clear = new CancellationTokenSource();
        _clipboardClear = clear;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), clear.Token);
            await CodeClipboard.ClearIfCurrentAsync(copyId, clear.Token);
        }
        catch (OperationCanceledException) when (clear.IsCancellationRequested) { }
        catch (Exception ex) { LogStartup($"Clipboard clear failed: {ex.GetType().Name}"); }
        finally
        {
            if (ReferenceEquals(_clipboardClear, clear)) _clipboardClear = null;
        }
    }
    private async Task LockAndUnlock()
    {
        if (_closed || _locked || _loadFailed || !_settings.HasPassword) return;
        _locked = true;
        _lockRevision++;
        _accounts = [];
        RenderAccounts(refresh: true);
        var closing = _dialogClosed?.Task;
        if (_dialogIsShowing) _activeDialog?.Hide();
        if (closing is not null) await closing;
        if (_closed) return;
        try
        {
            if (!await Unlock()) return;
        }
        catch (Exception ex)
        {
            LogStartup($"Vault reload failed: {ex.GetType().Name}");
            await ShowError("Vault unavailable", "WinOTP could not reopen the vault. The stored data was left intact.");
            _windowMotion.Close();
            return;
        }
        _locked = false;
        Touch();
        RenderAccounts(refresh: true);
        UiMotion.Enter(AccountList);
    }
    private async Task<bool> Unlock()
    {
        while (true)
        {
            var pass = PasswordInput("Master password", 280);
            var dlg = new MotionDialog { XamlRoot = Content.XamlRoot, Title = "Vault locked", Content = pass, PrimaryButtonText = "Unlock", DefaultButton = ContentDialogButton.Primary };
            var result = await ShowDialog(dlg);
            var password = pass.Password;
            pass.Password = "";
            if (result != ContentDialogResult.Primary) { _windowMotion.Close(); return false; }
            var settings = _settings;
            var accounts = await Task.Run(() => settings.VerifyPassword(password) ? _vault.Load() : null);
            if (_closed) return false;
            if (accounts is not null) { _accounts = accounts; return true; }
            await ShowError("Incorrect password", "Please try again.");
        }
    }
    private void Save()
    {
        if (_loadFailed || _locked) throw new InvalidOperationException("Vault is unavailable.");
        _vault.Save(_accounts);
    }
    private readonly TrayIcon _tray;
    private void ApplyTitleBarTheme()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        var bar = AppWindow.TitleBar;
        var background = Microsoft.UI.Colors.Transparent;
        bar.BackgroundColor = background;
        bar.InactiveBackgroundColor = background;
        bar.ButtonBackgroundColor = background;
        bar.ButtonInactiveBackgroundColor = background;
        bar.ForegroundColor = Microsoft.UI.Colors.White;
        bar.InactiveForegroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 160, 160, 160);
        bar.ButtonForegroundColor = Microsoft.UI.Colors.White;
        bar.ButtonInactiveForegroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 160, 160, 160);
        bar.ButtonHoverBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 40, 40, 40);
        bar.ButtonHoverForegroundColor = Microsoft.UI.Colors.White;
        bar.ButtonPressedBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 55, 55, 55);
        bar.ButtonPressedForegroundColor = Microsoft.UI.Colors.White;
        var handle = WindowNative.GetWindowHandle(this);
        int darkMode = 1;
        _ = DwmSetWindowAttribute(handle, 20, ref darkMode, sizeof(int));
        // DWMWA_WINDOW_CORNER_PREFERENCE: let Windows 11 round the native frame.
        int roundedCorners = 2;
        _ = DwmSetWindowAttribute(handle, 33, ref roundedCorners, sizeof(int));
    }
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    private static Brush Brush(string resourceKey) => (Brush)Application.Current.Resources[resourceKey];
    private static void ApplyAccentForeground(Button button)
    {
        var accent = Brush("WinOTPAccentBrush");
        button.Foreground = accent;
        button.Resources.ThemeDictionaries["Dark"] = new ResourceDictionary
        {
            ["ButtonForegroundPointerOver"] = accent,
            ["ButtonForegroundPressed"] = accent
        };
    }

    private static T ConfigureInput<T>(T field) where T : Control
    {
        var dark = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries["Dark"];
        field.Resources.ThemeDictionaries["Dark"] = new ResourceDictionary
        {
            ["TextControlBorderBrush"] = dark["WinOTPInputStrokeBrush"],
            ["TextControlBorderBrushPointerOver"] = dark["WinOTPInputStrokeHoverBrush"],
            ["TextControlBorderBrushFocused"] = dark["TextControlBorderBrushFocused"],
            ["TextControlBorderThemeThickness"] = dark["TextControlBorderThemeThickness"],
            ["TextControlBorderThemeThicknessFocused"] = dark["TextControlBorderThemeThicknessFocused"],
            ["TextControlSelectionHighlightColor"] = dark["TextControlSelectionHighlightColor"]
        };
        return field;
    }

    private static TextBox Input(string placeholder, string value) =>
        ConfigureInput(new TextBox { Header = placeholder, Text = value });

    private static PasswordBox PasswordInput(string placeholder, double minWidth) =>
        ConfigureInput(new PasswordBox { Header = placeholder, MinWidth = minWidth });
    private static TextBlock Label(string text) => new() { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = Brush("TextFillColorSecondaryBrush") };
    private static Grid FieldPair(FrameworkElement left, FrameworkElement right)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumn(right, 1);
        left.VerticalAlignment = right.VerticalAlignment = VerticalAlignment.Bottom;
        row.Children.Add(left);
        row.Children.Add(right);
        var minimumPairWidth = 300 * new UISettings().TextScaleFactor;
        row.SizeChanged += (_, args) =>
        {
            var stack = args.NewSize.Width < minimumPairWidth;
            if (stack == (Grid.GetRow(right) == 1)) return;
            Grid.SetRow(right, stack ? 1 : 0);
            Grid.SetColumn(right, stack ? 0 : 1);
            Grid.SetColumnSpan(left, stack ? 2 : 1);
            Grid.SetColumnSpan(right, stack ? 2 : 1);
            row.RowSpacing = stack ? 8 : 0;
        };
        return row;
    }
    private async Task ShowError(string title, string message) { await ShowDialog(new MotionDialog { XamlRoot = Content.XamlRoot, Title = title, Content = message, CloseButtonText = "OK" }); }
}
