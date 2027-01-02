using Microsoft.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppLifecycle;
using System.Runtime.InteropServices;
using WinOTP.Services;

namespace WinOTP;

public partial class App : Application
{
    private Window? _window;
    private AppInstance? _instance;
    private static readonly string LogPath = Path.Combine(DataPaths.Root, "startup.log");
    private static bool _canLog;

    public App()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "Unknown AppDomain exception"));
        UnhandledException += (_, e) =>
        {
            Report(e.Exception);
            ShowError(e.Exception);
            // Do not continue after an unknown exception with potentially inconsistent vault state.
        };
        try
        {
            InitializeComponent();
            DebugSettings.XamlResourceReferenceFailed += (_, e) => Log($"XAML resource reference failed: {e.Message}");
        }
        catch (Exception e)
        {
            Report(e);
            ShowError(e);
            throw;
        }
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            if (!DataPaths.IsPreview)
            {
                _instance = AppInstance.FindOrRegisterForKey("sailxx.WinOTP.vault");
                if (!_instance.IsCurrent)
                {
                    try
                    {
                        AllowSetForegroundWindow(_instance.ProcessId);
                        await _instance.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
                    }
                    catch (Exception e) { ShowError(e); }
                    finally { Exit(); }
                    return;
                }
                var dispatcher = DispatcherQueue.GetForCurrentThread();
                _instance.Activated += (_, _) => dispatcher.TryEnqueue(() => (_window as MainWindow)?.ShowWindow());
            }
            _ = DataPaths.File("vault.bin"); // Finish migration before startup logging creates the destination.
            _canLog = true;
            Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID("sailxx.WinOTP"));
            var main = new MainWindow();
            _window = main;
            Log("MainWindow constructed");
            main.ShowWindow();
            Log("MainWindow activated");
        }
        catch (Exception e)
        {
            Report(e);
            ShowError(e);
            throw;
        }
    }

    private static void Log(string text)
    {
        if (!_canLog && !DataPaths.IsPreview) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTimeOffset.Now:O} {text}{Environment.NewLine}");
        }
        catch { }
    }

    // Exception messages may contain imported secrets or personal paths.
    private static void Report(Exception exception)
    {
        Log($"STARTUP ERROR: {exception.GetType().Name} 0x{exception.HResult:X8}");
        if (DataPaths.IsPreview) Log(exception.ToString());
    }

    private static void ShowError(Exception exception)
    {
        try { MessageBoxW(IntPtr.Zero, $"WinOTP could not continue safely. Your vault files have not been reset. Error: {exception.GetType().Name} (0x{exception.HResult:X8}).", "WinOTP: error", 0x10); }
        catch { }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr window, string text, string caption, uint type);
}
