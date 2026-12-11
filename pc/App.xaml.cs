using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using PhoneBridgePc.Services;
using PhoneBridgePc.UI;

namespace PhoneBridgePc;

public partial class App : System.Windows.Application
{
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    private const int SwRestore = 9;
    private const int SwShow = 5;

    private const string MutexName = "Global\\PhoneBridgePc_SingleInstance_28860";
    private const string WakeEventName = "Global\\PhoneBridgePc_WakeEvent_28860";
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _wakeEvent;
    private CancellationTokenSource? _wakeCts;

    private SettingsService? _settings;
    private AdbService? _adb;
    private LanDiscoveryService? _lanDiscovery;
    private AudioOutputEngine? _audio;
    private AudioOutputEngine? _speakerAudio;
    private PcAudioMixerService? _pcMixer;
    private ScrcpyAudioService? _scrcpyAudio;
    private BridgeClient? _micClient;
    private BridgeClient? _playbackClient;
    private TrayManager? _tray;
    private GlobalHotkeyService? _hotkeys;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, exArgs) =>
            LogCrash("AppDomain", exArgs.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, exArgs) =>
        {
            LogCrash("TaskScheduler", exArgs.Exception);
            exArgs.SetObserved();
        };

        _singleInstanceMutex = new Mutex(true, MutexName, out var createdNew);
        if (!createdNew)
        {
            // Silently wake the existing background instance instead of showing an error dialog
            try
            {
                using var existingWake = EventWaitHandle.OpenExisting(WakeEventName);
                existingWake.Set();
            }
            catch
            {
                // Ignore if existing instance is still initializing
            }
            Shutdown();
            return;
        }

        StartWakeListener();

        _settings = new SettingsService();
        _adb = new AdbService(_settings);
        _lanDiscovery = new LanDiscoveryService();
        _audio = new AudioOutputEngine();
        _speakerAudio = new AudioOutputEngine();
        _pcMixer = new PcAudioMixerService();
        _scrcpyAudio = new ScrcpyAudioService(_adb, _pcMixer, _settings);
        _micClient = new BridgeClient(_adb, _audio, _speakerAudio, _pcMixer, _settings);
        _playbackClient = new BridgeClient(_adb, _audio, _speakerAudio, _pcMixer, _settings);
        _tray = new TrayManager();
        _hotkeys = new GlobalHotkeyService();

        _adb.Start();
        _lanDiscovery.Start();

        _mainWindow = new MainWindow(_settings, _adb, _lanDiscovery, _audio, _speakerAudio, _scrcpyAudio, _micClient, _playbackClient, _tray);
        MainWindow = _mainWindow;
        _mainWindow.SetHotkeyInfo(
            _hotkeys.SummaryText,
            _hotkeys.QuickMicHotkeyLabel ?? "Ctrl+Alt+Q",
            _hotkeys.TogglePlaybackHotkeyLabel ?? "Ctrl+Alt+S",
            _hotkeys.ToggleWindowHotkeyLabel ?? "Ctrl+Alt+P");
        _tray.SetHotkeyLabels(
            _hotkeys.QuickMicHotkeyLabel,
            _hotkeys.ToggleWindowHotkeyLabel,
            _hotkeys.TogglePlaybackHotkeyLabel);

        _tray.OpenWindowRequested += () => Dispatcher.Invoke(ShowMainWindow);
        _tray.QuickMicRequested += () => Dispatcher.Invoke(() => _ = _mainWindow.QuickToggleMicFromHotkeyAsync());
        _tray.ToggleMuteRequested += () => Dispatcher.Invoke(() => _mainWindow.ToggleMuteFromOutside());
        _tray.TogglePlaybackRequested += () => Dispatcher.Invoke(() => _ = _mainWindow.TogglePlaybackFromOutsideAsync());
        _tray.AutoStartToggled += enabled => Dispatcher.Invoke(() => _mainWindow.SetAutoStartFromOutside(enabled));
        _tray.CheckUpdateRequested += () => Dispatcher.Invoke(() =>
        {
            ShowMainWindow();
            _mainWindow.OpenUpdateDialog();
        });
        _tray.ExitRequested += () => Dispatcher.Invoke(ExitCompletely);

        _hotkeys.QuickMicPressed += () => Dispatcher.Invoke(() => _ = _mainWindow.QuickToggleMicFromHotkeyAsync());
        _hotkeys.ToggleWindowPressed += () => Dispatcher.Invoke(ToggleMainWindow);
        _hotkeys.TogglePlaybackPressed += () => Dispatcher.Invoke(() => _ = _mainWindow.TogglePlaybackFromOutsideAsync());

        var startHiddenInTray = e.Args.Any(a =>
            string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

        if (startHiddenInTray)
        {
            var micKey = _hotkeys.QuickMicHotkeyLabel ?? "Ctrl+Alt+Q";
            var spkKey = _hotkeys.TogglePlaybackHotkeyLabel ?? "Ctrl+Alt+S";
            var winKey = _hotkeys.ToggleWindowHotkeyLabel ?? "Ctrl+Alt+P";
            _tray.ShowBalloon("手机互联 · OpenPhoneLink 已后台待命", $"快捷键：{micKey} 手机麦 · {spkKey} 手机声 · {winKey} 主窗口");
        }
        else
        {
            _mainWindow.Show();
        }
    }

    private void StartWakeListener()
    {
        try
        {
            _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeEventName);
            _wakeCts = new CancellationTokenSource();
            var token = _wakeCts.Token;
            _ = Task.Run(() =>
            {
                var handles = new WaitHandle[] { _wakeEvent, token.WaitHandle };
                while (!token.IsCancellationRequested)
                {
                    if (WaitHandle.WaitAny(handles) == 0)
                    {
                        Dispatcher.BeginInvoke(ShowMainWindow);
                    }
                }
            }, token);
        }
        catch
        {
            // Non-fatal
        }
    }

    private void ToggleMainWindow()
    {
        if (_mainWindow is null) return;
        if (_mainWindow.IsVisible && _mainWindow.WindowState != WindowState.Minimized && _mainWindow.IsActive)
        {
            _mainWindow.Hide();
            return;
        }
        ShowMainWindow();
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null) return;
        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        // Reliably bring WPF window above other apps on Windows 11 (bypasses taskbar flash restriction)
        var hwnd = new WindowInteropHelper(_mainWindow).Handle;
        if (hwnd != IntPtr.Zero)
        {
            var fgHwnd = GetForegroundWindow();
            var fgThread = fgHwnd != IntPtr.Zero ? GetWindowThreadProcessId(fgHwnd, out _) : 0;
            var curThread = GetCurrentThreadId();
            var attached = false;
            try
            {
                if (fgThread != 0 && fgThread != curThread)
                {
                    attached = AttachThreadInput(fgThread, curThread, true);
                }
                ShowWindow(hwnd, _mainWindow.WindowState == WindowState.Minimized ? SwRestore : SwShow);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached)
                {
                    AttachThreadInput(fgThread, curThread, false);
                }
            }
        }

        _mainWindow.Topmost = true;
        _mainWindow.Activate();
        _mainWindow.Topmost = false;
        _mainWindow.Focus();
    }

    public void ExitCompletely()
    {
        _wakeCts?.Cancel();
        _wakeEvent?.Dispose();
        _hotkeys?.Dispose();

        _mainWindow?.AllowClose();
        _mainWindow?.Close();

        _tray?.Dispose();
        _scrcpyAudio?.Dispose();
        _playbackClient?.Dispose();
        _micClient?.Dispose();
        _pcMixer?.Dispose();
        _speakerAudio?.Dispose();
        _audio?.Dispose();
        _lanDiscovery?.Dispose();
        _adb?.Dispose();
        _singleInstanceMutex?.Dispose();

        Shutdown();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash("Dispatcher", e.Exception);
        e.Handled = true;
    }

    private static void LogCrash(string source, Exception? ex)
    {
        if (ex is null) return;
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PhoneBridgePc");
            Directory.CreateDirectory(dir);
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex}{Environment.NewLine}{Environment.NewLine}";
            File.AppendAllText(Path.Combine(dir, "crash.log"), line);
        }
        catch { }
    }
}
