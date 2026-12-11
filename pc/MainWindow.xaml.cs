using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PhoneBridgePc.Models;
using PhoneBridgePc.Services;
using PhoneBridgePc.UI;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace PhoneBridgePc;

public partial class MainWindow : FluentWindow
{
    private readonly SettingsService _settings;
    private readonly AdbService _adb;
    private readonly LanDiscoveryService _lanDiscovery;
    private readonly AudioOutputEngine _audio;
    private readonly AudioOutputEngine _speakerAudio;
    private readonly ScrcpyAudioService _scrcpyAudio;
    private readonly BridgeClient _micClient;
    private readonly BridgeClient _playbackClient;
    private readonly TrayManager _tray;
    private readonly DispatcherTimer _meterTimer;
    private readonly DispatcherTimer _btPreviewTimer;

    private bool _initializing = true;
    private bool _allowClose;
    private bool _pcMuted;
    private bool _speakerMuted;
    private bool _systemThemeWatching;
    private int _scrcpyMeterTick;
    private float _scrcpyPeakLevel;

    private List<AudioDeviceInfo> _audioDevices = new();
    private List<AudioDeviceInfo> _physicalSpeakers = new();
    private List<BluetoothDeviceItem> _bluetoothDevices = new();
    private DateTime _lastBluetoothRefreshUtc = DateTime.MinValue;
    private BluetoothLinkPreview? _btLinkPreview;
    private BluetoothProbeResult? _btProbeResult;
    private bool _btPreviewBusy;
    private bool _btProbingNow;
    private bool _btKeepConnected;
    private CancellationTokenSource? _btProbeCts;
    private int _connectingTickCounter;
    private bool _assistingBtPair;
    private bool _defaultSpeakerIsVirtual;
    private bool _hasReadyVbCable;
    private bool _installingVbCable;
    private CancellationTokenSource? _vbCableInstallCts;
    private UpdateCheckResult? _latestUpdateResult;

    private string _quickMicKeyLabel = "Ctrl+Alt+Q";
    private string _playbackKeyLabel = "Ctrl+Alt+S";
    private string _windowKeyLabel = "Ctrl+Alt+P";

    private BridgeClient[] AllClients => new[] { _micClient, _playbackClient };

    public MainWindow(
        SettingsService settings,
        AdbService adb,
        LanDiscoveryService lanDiscovery,
        AudioOutputEngine audio,
        AudioOutputEngine speakerAudio,
        ScrcpyAudioService scrcpyAudio,
        BridgeClient micClient,
        BridgeClient playbackClient,
        TrayManager tray)
    {
        InitializeComponent();

        _settings = settings;
        _adb = adb;
        _lanDiscovery = lanDiscovery;
        _audio = audio;
        _speakerAudio = speakerAudio;
        _scrcpyAudio = scrcpyAudio;
        _micClient = micClient;
        _playbackClient = playbackClient;
        _tray = tray;

        Loaded += (_, _) => ApplyThemeMode(_settings.Current.ThemeMode);

        _adb.StateChanged += snap => Dispatcher.BeginInvoke(() => ApplyAdbSnapshot(snap));
        _lanDiscovery.PhonesChanged += phones => Dispatcher.BeginInvoke(() => ApplyDiscoveredPhones(phones));

        _micClient.StatsUpdated += _ => Dispatcher.BeginInvoke(RefreshAllStatusUi);
        _micClient.LogMessage += msg => Dispatcher.BeginInvoke(() => SetFooterLog(msg));
        _playbackClient.StatsUpdated += _ => Dispatcher.BeginInvoke(RefreshAllStatusUi);
        _playbackClient.LogMessage += msg => Dispatcher.BeginInvoke(() => SetFooterLog(msg));

        _scrcpyAudio.StateChanged += (running, statusText) =>
        {
            if (!running)
            {
                // If USB was unplugged, ADB broadcast cannot reach the phone — also notify over any live wireless channel!
                foreach (var c in AllClients)
                {
                    if (c.State is ConnectionState.Connected or ConnectionState.Streaming)
                    {
                        _ = c.SendClearUsbExclusiveAsync();
                    }
                }
            }
            Dispatcher.BeginInvoke(RefreshAllStatusUi);
        };
        _scrcpyAudio.LogMessage += msg => Dispatcher.BeginInvoke(() => SetFooterLog(msg));

        LoadSettingsIntoUi();
        RefreshAudioDevices(preferVirtualUpgrade: true);
        _ = RefreshBluetoothDevicesAsync(force: true);
        ApplyAdbSnapshot(_adb.Snapshot);
        ApplyDiscoveredPhones(_lanDiscovery.Phones);
        RefreshAllStatusUi();

        _initializing = false;

        _meterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _meterTimer.Tick += MeterTimer_Tick;
        _meterTimer.Start();

        _btPreviewTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _btPreviewTimer.Tick += (_, _) =>
        {
            if (IsVisible && FindActiveClientByTransport("bluetooth") is null)
            {
                _ = RefreshBluetoothPreviewAsync();
            }
        };
        _btPreviewTimer.Start();
        CheckUpdateButton.Content = $"检查更新 (v{UpdateCheckService.CurrentVersion})";
        _ = CheckForUpdatesSilentlyAsync();
    }

    private async Task CheckForUpdatesSilentlyAsync()
    {
        try
        {
            await Task.Delay(3500).ConfigureAwait(false);
            var res = await UpdateCheckService.CheckForUpdatesAsync().ConfigureAwait(false);
            if (!res.Success) return;

            _latestUpdateResult = res;
            if (res.HasUpdate)
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    UpdateAvailableButton.Content = $"更新 v{res.LatestVersion}";
                    UpdateAvailableButton.Visibility = Visibility.Visible;
                    CheckUpdateButton.Content = $"发现新版本 v{res.LatestVersion}（点击升级）";
                    CheckUpdateButton.Appearance = ControlAppearance.Primary;
                    SetFooterLog($"发现新版本 v{res.LatestVersion}（当前 v{res.CurrentVersion}），点击右上角「更新」可一键升级。");
                });
            }
        }
        catch
        {
            // Silent check never interrupts user when offline
        }
    }

    public void OpenUpdateDialog()
    {
        var initial = _latestUpdateResult is { Success: true, HasUpdate: true } ? _latestUpdateResult : null;
        var dlg = new UpdateDialog(initial) { Owner = this };
        dlg.ShowDialog();
        if (dlg.LatestResult is { Success: true } updated)
        {
            _latestUpdateResult = updated;
            if (updated.HasUpdate)
            {
                UpdateAvailableButton.Content = $"更新 v{updated.LatestVersion}";
                UpdateAvailableButton.Visibility = Visibility.Visible;
                CheckUpdateButton.Content = $"发现新版本 v{updated.LatestVersion}（点击升级）";
                CheckUpdateButton.Appearance = ControlAppearance.Primary;
            }
            else
            {
                UpdateAvailableButton.Visibility = Visibility.Collapsed;
                CheckUpdateButton.Content = $"检查更新 (v{updated.CurrentVersion})";
                CheckUpdateButton.Appearance = ControlAppearance.Secondary;
            }
        }
    }

    private void CheckUpdateButton_Click(object sender, RoutedEventArgs e) => OpenUpdateDialog();

    public void AllowClose() => _allowClose = true;

    private void SetFooterLog(string msg)
    {
        FooterLogText.Text = $"[{DateTime.Now:HH:mm:ss}] {msg}";
    }

    #region Theme & Top Navigation & Utility Dialogs

    private void ApplyThemeMode(string? mode)
    {
        var normalized = (mode ?? "system").ToLowerInvariant();
        switch (normalized)
        {
            case "dark":
                if (_systemThemeWatching)
                {
                    SystemThemeWatcher.UnWatch(this);
                    _systemThemeWatching = false;
                }
                ApplicationThemeManager.Apply(ApplicationTheme.Dark, WindowBackdropType.Mica, updateAccent: true);
                ThemeToggleIcon.Symbol = SymbolRegular.WeatherMoon20;
                ThemeToggleText.Text = "深色";
                break;

            case "light":
                if (_systemThemeWatching)
                {
                    SystemThemeWatcher.UnWatch(this);
                    _systemThemeWatching = false;
                }
                ApplicationThemeManager.Apply(ApplicationTheme.Light, WindowBackdropType.Mica, updateAccent: true);
                ThemeToggleIcon.Symbol = SymbolRegular.WeatherSunny20;
                ThemeToggleText.Text = "浅色";
                break;

            default:
                ApplicationThemeManager.ApplySystemTheme(updateAccent: true);
                if (!_systemThemeWatching)
                {
                    SystemThemeWatcher.Watch(this, WindowBackdropType.Mica, updateAccents: true);
                    _systemThemeWatching = true;
                }
                ThemeToggleIcon.Symbol = SymbolRegular.DarkTheme20;
                ThemeToggleText.Text = "跟随系统";
                break;
        }
    }

    private void ThemeToggleButton_Click(object sender, RoutedEventArgs e)
    {
        var next = _settings.Current.ThemeMode.ToLowerInvariant() switch
        {
            "system" => "dark",
            "dark" => "light",
            _ => "system"
        };
        _settings.Current.ThemeMode = next;
        _settings.Save();
        ApplyThemeMode(next);
    }

    private void MainNav_Changed(object sender, RoutedEventArgs e)
    {
        if (TabDashboardView is null || TabDevicesView is null || TabAudioView is null) return;
        TabDashboardView.Visibility = NavDashboardRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TabDevicesView.Visibility = NavDevicesRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TabAudioView.Visibility = NavAudioRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NavigateToTab(int tabIndex, FrameworkElement? scrollTarget = null)
    {
        switch (tabIndex)
        {
            case 1:
                NavDevicesRadio.IsChecked = true;
                break;
            case 2:
                NavAudioRadio.IsChecked = true;
                break;
            default:
                NavDashboardRadio.IsChecked = true;
                break;
        }

        if (scrollTarget is not null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => scrollTarget.BringIntoView());
        }
    }

    private void OverviewUsbCard_Click(object sender, MouseButtonEventArgs e) => NavigateToTab(1, DeviceCardUsb);
    private void OverviewBtCard_Click(object sender, MouseButtonEventArgs e) => NavigateToTab(1, DeviceCardBt);
    private void OverviewWifiCard_Click(object sender, MouseButtonEventArgs e) => NavigateToTab(1, DeviceCardWifi);
    private void GoToAudioTab_Click(object sender, RoutedEventArgs e) => NavigateToTab(2, AudioCardSpeaker);

    private void ToolsMicTest_Click(object sender, RoutedEventArgs e)
    {
        var selectedMicTarget = OutputDeviceCombo.SelectedItem as AudioDeviceInfo;
        var virtualMicName = selectedMicTarget?.PairedCaptureName ?? selectedMicTarget?.FriendlyName ?? "";
        var dlg = new MicTestDialog(
            _settings,
            _physicalSpeakers,
            virtualMicName,
            EnsureMicStreamingForTestAsync,
            onSpeakerChanged: newSpeakerId =>
            {
                var match = _physicalSpeakers.FirstOrDefault(d => d.Id == newSpeakerId);
                if (match is not null && !Equals(SpeakerDeviceCombo.SelectedItem, match))
                {
                    var prev = _initializing;
                    _initializing = true;
                    SpeakerDeviceCombo.SelectedItem = match;
                    _initializing = prev;
                    GetClientOwningPlayback()?.ReconfigureSpeakerDevice();
                    RefreshAllStatusUi();
                }
            })
        {
            Owner = this
        };
        dlg.ShowDialog();
    }

    private async Task<(bool Ok, string Message, bool AutoStarted)> EnsureMicStreamingForTestAsync()
    {
        // Auto-unmute PC-side mic so test doesn't record silence
        if (_pcMuted)
        {
            _pcMuted = false;
            SyncDspParameters();
            UpdateMuteUi();
        }

        var existingOwner = GetClientOwningMic();
        if (existingOwner is not null && existingOwner.CurrentStats.MicStreaming)
        {
            return (true, "手机麦运行中", false);
        }

        var (ok, msg) = await StartMicOnSelectedChannelAsync(autoLaunchUsbApp: true);
        if (!ok)
        {
            return (false, msg, true);
        }

        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            var owner = GetClientOwningMic();
            if (owner is not null && owner.CurrentStats.MicStreaming)
            {
                await Task.Delay(260);
                return (true, "已自动开启手机麦", true);
            }
            if (owner is null || (owner.State == ConnectionState.Disconnected && DateTime.UtcNow > deadline.AddSeconds(-6.5)))
            {
                break;
            }
            await Task.Delay(150);
        }

        var latestDetail = GetClientOwningMic()?.CurrentStats.StatusDetail;
        var failMsg = string.IsNullOrWhiteSpace(latestDetail)
            ? "未能自动开启手机麦，请确认手机端「手机互联」服务已启动"
            : $"未能自动开启手机麦：{latestDetail}";
        return (false, failMsg, true);
    }

    private void ToolsHotkeys_Click(object sender, RoutedEventArgs e)
    {
        var text =
            $"当前生效的全局快捷键（后台驻留托盘时同样可用）：\n\n" +
            $"•  {_quickMicKeyLabel}  ——  一键开关手机麦（按当前手机麦连接方式）\n" +
            $"•  {_playbackKeyLabel}  ——  一键开关手机声（按当前手机声连接方式）\n" +
            $"•  {_windowKeyLabel}  ——  置顶显示 / 隐藏主窗口\n\n" +
            $"提示：右键右下角系统托盘图标也可随时一键开关手机麦、静音、手机声或退出程序。";
        System.Windows.MessageBox.Show(
            this,
            text,
            "全局快捷键 · OpenPhoneLink v2.0",
            System.Windows.MessageBoxButton.OK,
            System.Windows.MessageBoxImage.Information);
    }

    private void InstallPhoneButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new InstallPhoneDialog(_adb) { Owner = this };
        dlg.ShowDialog();
    }

    #endregion

    #region Initialization & Settings

    private void LoadSettingsIntoUi()
    {
        var s = _settings.Current;

        SelectComboByTag(MicTransportCombo, s.MicTransportMode, fallbackIndex: 0);
        SelectComboByTag(PlaybackTransportCombo, s.PlaybackTransportMode, fallbackIndex: 0);
        SelectComboByTag(
            AdvancedUsbPlaybackModeCombo,
            string.Equals(s.PlaybackTransportMode, "usb_app", StringComparison.OrdinalIgnoreCase) ? "usb_app" : "usb_scrcpy",
            fallbackIndex: 0);

        WifiHostBox.Text = s.WifiHost;
        WifiPortBox.Text = (s.WifiPort > 0 ? s.WifiPort : BridgeConstants.DefaultTcpPort).ToString();
        AutoReconnectCheck.IsChecked = s.AutoReconnect;
        AutoStartCheck.IsChecked = AutoStartService.IsEnabled();

        SelectComboByTag(SampleRateCombo, s.SampleRate.ToString(), fallbackIndex: 0);
        SelectComboByTag(AudioSourceCombo, s.AudioSource, fallbackIndex: 0);
        SelectComboByTag(LatencyProfileCombo, s.LatencyProfile, fallbackIndex: 1);

        BypassPhoneEffectsCheck.IsChecked = s.PhoneBypassEffects;
        DashboardBypassCheck.IsChecked = s.PhoneBypassEffects;

        switch ((s.SpeakerMixMode ?? "duck").ToLowerInvariant())
        {
            case "mix":
                MixModeMixRadio.IsChecked = true;
                break;
            case "solo":
                MixModeSoloRadio.IsChecked = true;
                break;
            default:
                MixModeDuckRadio.IsChecked = true;
                break;
        }

        GainSlider.Value = Math.Clamp(Math.Round(s.Gain * 100), 0, 300);
        NoiseGateSlider.Value = Math.Clamp(s.NoiseGateDb, -60, -20);
        LatencySlider.Value = Math.Clamp(s.TargetLatencyMs, 15, 160);
        SpeakerVolumeSlider.Value = Math.Clamp(Math.Round(s.SpeakerVolume * 100), 0, 200);

        SyncDspParameters();
        SyncSpeakerParameters();
        UpdateMuteUi();
    }

    private static void SelectComboByTag(System.Windows.Controls.ComboBox combo, string tag, int fallbackIndex)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.SelectedIndex = fallbackIndex;
    }

    #endregion

    #region Dual-Channel Coordinator

    private string SelectedMicTransportMode =>
        (MicTransportCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString()
        ?? _settings.Current.MicTransportMode
        ?? "usb";

    private string SelectedPlaybackTransportMode =>
        (PlaybackTransportCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString()
        ?? _settings.Current.PlaybackTransportMode
        ?? "usb_scrcpy";

    private BridgeClient? GetClientOwningMic() =>
        AllClients.FirstOrDefault(c => c.IsMicWanted || c.CurrentStats.MicStreaming);

    private BridgeClient? GetClientOwningPlayback() =>
        AllClients.FirstOrDefault(c => c.IsPlaybackWanted || c.CurrentStats.PlaybackStreaming);

    private BridgeClient? FindActiveClientByEndpoint(string endpointKey) =>
        AllClients.FirstOrDefault(c =>
            c.State != ConnectionState.Disconnected &&
            string.Equals(c.EndpointKey, endpointKey, StringComparison.OrdinalIgnoreCase));

    private BridgeClient? FindActiveClientByTransport(string transportMode) =>
        AllClients.FirstOrDefault(c =>
            c.State != ConnectionState.Disconnected &&
            string.Equals(c.TransportMode, transportMode, StringComparison.OrdinalIgnoreCase));

    private (bool Ok, string RawMode, string Host, int Port, string BtId, string EndpointKey, string ErrorMessage)
        ResolveTransportTarget(string featureMode)
    {
        var rawMode = featureMode.ToLowerInvariant() switch
        {
            "usb_app" or "usb" => "usb",
            "wifi" => "wifi",
            "bluetooth" => "bluetooth",
            _ => "usb"
        };

        var host = WifiHostBox.Text.Trim();
        var port = int.TryParse(WifiPortBox.Text.Trim(), out var parsedPort) && parsedPort > 0
            ? parsedPort
            : BridgeConstants.DefaultTcpPort;
        var btId = (BluetoothDeviceCombo.SelectedItem as BluetoothDeviceItem)?.DeviceId
            ?? _settings.Current.BluetoothDeviceId
            ?? "";
        var usbSerial = _adb.Snapshot.ActiveSerial ?? "";

        if (rawMode == "wifi")
        {
            if (string.IsNullOrWhiteSpace(host) || Uri.CheckHostName(host) == UriHostNameType.Unknown)
            {
                return (false, rawMode, host, port, btId, "", "请先在「设备与连接 → 局域网 WiFi」选择在线手机或输入有效的手机 IP");
            }
        }
        else if (rawMode == "bluetooth")
        {
            if (string.IsNullOrWhiteSpace(btId))
            {
                return (false, rawMode, host, port, btId, "", "请先在「设备与连接 → 蓝牙无线」选择已配对手机或扫描配对");
            }
        }

        var endpointKey = BridgeClient.BuildEndpointKey(rawMode, host, port, btId, usbSerial);
        return (true, rawMode, host, port, btId, endpointKey, "");
    }

    private BridgeClient PickSlotForMic()
    {
        if (_micClient.State == ConnectionState.Disconnected) return _micClient;
        if (_playbackClient.State == ConnectionState.Disconnected) return _playbackClient;
        return (!_micClient.IsPlaybackWanted && !_micClient.CurrentStats.PlaybackStreaming)
            ? _micClient
            : _playbackClient;
    }

    private BridgeClient PickSlotForPlayback()
    {
        if (_playbackClient.State == ConnectionState.Disconnected) return _playbackClient;
        if (_micClient.State == ConnectionState.Disconnected) return _micClient;
        return (!_playbackClient.IsMicWanted && !_playbackClient.CurrentStats.MicStreaming)
            ? _playbackClient
            : _micClient;
    }

    private async Task<(bool Ok, string Message)> StartMicOnSelectedChannelAsync(bool autoLaunchUsbApp = false)
    {
        var mode = SelectedMicTransportMode;
        var target = ResolveTransportTarget(mode);
        if (!target.Ok)
        {
            SetFooterLog(target.ErrorMessage);
            return (false, target.ErrorMessage);
        }

        // Persist target endpoints quietly
        _settings.Current.WifiHost = target.Host;
        _settings.Current.WifiPort = target.Port;
        _settings.Current.BluetoothDeviceId = target.BtId;
        _settings.Save();

        // If mic is already active on a DIFFERENT endpoint, disable it cleanly without disrupting playback
        var currentOwner = GetClientOwningMic();
        if (currentOwner is not null && !string.Equals(currentOwner.EndpointKey, target.EndpointKey, StringComparison.OrdinalIgnoreCase))
        {
            await currentOwner.SetMicEnabledAsync(false);
            if (!currentOwner.IsPlaybackWanted && !currentOwner.CurrentStats.PlaybackStreaming)
            {
                currentOwner.StopSession();
            }
        }

        if (autoLaunchUsbApp && target.RawMode == "usb")
        {
            try
            {
                await _adb.LaunchPhoneAppAsync();
                await Task.Delay(350);
            }
            catch { }
        }

        // Smart session sharing: if Playback is already connected to the exact same endpoint, share that session!
        var shared = FindActiveClientByEndpoint(target.EndpointKey);
        if (shared is not null)
        {
            await shared.SetMicEnabledAsync(true);
            RefreshAllStatusUi();
            return (true, $"手机麦已复用「{FormatTransportShort(target.RawMode)}」通道开启");
        }

        var slot = PickSlotForMic();
        var btName = (BluetoothDeviceCombo.SelectedItem as BluetoothDeviceItem)?.Name;
        slot.StartSession(
            target.RawMode,
            target.Host,
            target.Port,
            bluetoothDeviceId: target.BtId,
            startMic: true,
            startPlayback: false,
            endpointKey: target.EndpointKey,
            bluetoothDeviceName: btName);
        RefreshAllStatusUi();
        return (true, $"正在通过「{FormatTransportShort(target.RawMode)}」开启手机麦…");
    }

    private async Task StopMicAsync()
    {
        var owner = GetClientOwningMic();
        if (owner is null) return;

        await owner.SetMicEnabledAsync(false);
        var keepBtStandby = _btKeepConnected && string.Equals(owner.TransportMode, "bluetooth", StringComparison.OrdinalIgnoreCase);
        if (!owner.IsPlaybackWanted && !owner.CurrentStats.PlaybackStreaming && !keepBtStandby)
        {
            owner.StopSession();
        }
        RefreshAllStatusUi();
    }

    private async Task<(bool Ok, string Message)> StartPlaybackOnSelectedChannelAsync()
    {
        var pbMode = SelectedPlaybackTransportMode;
        if (string.Equals(pbMode, "usb_scrcpy", StringComparison.OrdinalIgnoreCase))
        {
            // Stop any BridgeClient playback cleanly without touching Mic
            var oldPbOwner = GetClientOwningPlayback();
            if (oldPbOwner is not null)
            {
                await oldPbOwner.SetPlaybackEnabledAsync(false);
                if (!oldPbOwner.IsMicWanted && !oldPbOwner.CurrentStats.MicStreaming)
                {
                    oldPbOwner.StopSession();
                }
            }

            var (ok, msg) = await _scrcpyAudio.StartAsync();
            SetFooterLog(msg);
            RefreshAllStatusUi();
            return (ok, msg);
        }

        // Non-scrcpy playback (usb_app / wifi / bluetooth)
        if (_scrcpyAudio.IsRunning)
        {
            _scrcpyAudio.Stop();
        }

        var target = ResolveTransportTarget(pbMode);
        if (!target.Ok)
        {
            SetFooterLog(target.ErrorMessage);
            RefreshAllStatusUi();
            return (false, target.ErrorMessage);
        }

        _settings.Current.WifiHost = target.Host;
        _settings.Current.WifiPort = target.Port;
        _settings.Current.BluetoothDeviceId = target.BtId;
        _settings.Save();

        var currentOwner = GetClientOwningPlayback();
        if (currentOwner is not null && !string.Equals(currentOwner.EndpointKey, target.EndpointKey, StringComparison.OrdinalIgnoreCase))
        {
            await currentOwner.SetPlaybackEnabledAsync(false);
            if (!currentOwner.IsMicWanted && !currentOwner.CurrentStats.MicStreaming)
            {
                currentOwner.StopSession();
            }
        }

        // Smart session sharing: if Mic is already connected to the exact same endpoint, share that session!
        var shared = FindActiveClientByEndpoint(target.EndpointKey);
        if (shared is not null)
        {
            await shared.SetPlaybackEnabledAsync(true);
            RefreshAllStatusUi();
            return (true, $"手机声已复用「{FormatPlaybackModeShort(pbMode)}」通道开启");
        }

        var slot = PickSlotForPlayback();
        var btName = (BluetoothDeviceCombo.SelectedItem as BluetoothDeviceItem)?.Name;
        slot.StartSession(
            target.RawMode,
            target.Host,
            target.Port,
            bluetoothDeviceId: target.BtId,
            startMic: false,
            startPlayback: true,
            endpointKey: target.EndpointKey,
            bluetoothDeviceName: btName);
        RefreshAllStatusUi();
        return (true, $"正在通过「{FormatPlaybackModeShort(pbMode)}」开启手机声…");
    }

    private async Task StopPlaybackAsync()
    {
        if (_scrcpyAudio.IsRunning)
        {
            _scrcpyAudio.Stop();
        }

        var owner = GetClientOwningPlayback();
        if (owner is not null)
        {
            await owner.SetPlaybackEnabledAsync(false);
            var keepBtStandby = _btKeepConnected && string.Equals(owner.TransportMode, "bluetooth", StringComparison.OrdinalIgnoreCase);
            if (!owner.IsMicWanted && !owner.CurrentStats.MicStreaming && !keepBtStandby)
            {
                owner.StopSession();
            }
        }
        RefreshAllStatusUi();
    }

    #endregion

    #region Tab 1 Dashboard Events

    private async void MicTransportCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        await SwitchMicChannelAsync(SelectedMicTransportMode, fromCombo: true);
    }

    private async void PlaybackTransportCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        await SwitchPlaybackChannelAsync(SelectedPlaybackTransportMode, fromCombo: true);
    }

    private void SyncMicTransportCombosQuietly(string mode)
    {
        var prev = _initializing;
        _initializing = true;
        try
        {
            SelectComboByTag(MicTransportCombo, mode, fallbackIndex: 0);
        }
        finally
        {
            _initializing = prev;
        }
    }

    private void SyncPlaybackTransportCombosQuietly(string pbMode)
    {
        var prev = _initializing;
        _initializing = true;
        try
        {
            SelectComboByTag(PlaybackTransportCombo, pbMode, fallbackIndex: 0);
            if (string.Equals(pbMode, "usb_scrcpy", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pbMode, "usb_app", StringComparison.OrdinalIgnoreCase))
            {
                SelectComboByTag(AdvancedUsbPlaybackModeCombo, pbMode, fallbackIndex: 0);
            }
        }
        finally
        {
            _initializing = prev;
        }
    }

    private async Task SwitchMicChannelAsync(string targetMode, bool fromCombo = false)
    {
        var normalized = targetMode.ToLowerInvariant() switch
        {
            "bluetooth" => "bluetooth",
            "wifi" => "wifi",
            _ => "usb"
        };

        var micOwner = GetClientOwningMic();
        if (!fromCombo && string.Equals(SelectedMicTransportMode, normalized, StringComparison.OrdinalIgnoreCase))
        {
            if (micOwner is null || string.Equals(micOwner.TransportMode, normalized, StringComparison.OrdinalIgnoreCase))
            {
                SetFooterLog($"手机麦当前已使用「{FormatTransportLong(normalized)}」通道。");
                RefreshAllStatusUi();
                return;
            }
        }

        if (!fromCombo)
        {
            SyncMicTransportCombosQuietly(normalized);
        }

        _settings.Current.MicTransportMode = normalized;
        _settings.Current.TransportMode = normalized;
        _settings.Save();
        UpdateMicParamSummary();

        // Only switch the Mic session if Mic is currently active; never touch Playback!
        if (micOwner is not null)
        {
            var prevActiveMode = micOwner.TransportMode;
            var (ok, msg) = await StartMicOnSelectedChannelAsync();
            if (!ok)
            {
                // Preserve running mic transport in UI if hot-switch couldn't even begin
                var currentAfter = GetClientOwningMic();
                if (currentAfter is not null && string.Equals(currentAfter.TransportMode, prevActiveMode, StringComparison.OrdinalIgnoreCase))
                {
                    SyncMicTransportCombosQuietly(prevActiveMode);
                    _settings.Current.MicTransportMode = prevActiveMode;
                    _settings.Current.TransportMode = prevActiveMode;
                    _settings.Save();
                    UpdateMicParamSummary();
                }

                if (normalized is "bluetooth" or "wifi")
                {
                    ExpandAdvancedOptionsForChannel(normalized);
                }
                SetFooterLog(msg);
                RefreshAllStatusUi();
                return;
            }

            SetFooterLog($"手机麦已切换至「{FormatTransportLong(normalized)}」（手机声不受影响）");
            RefreshAllStatusUi();
        }
        else
        {
            var target = ResolveTransportTarget(normalized);
            var hint = target.Ok
                ? $"手机麦已设为「{FormatTransportLong(normalized)}」（点「开启手机麦」或按 {_quickMicKeyLabel} 生效）"
                : $"手机麦已设为「{FormatTransportLong(normalized)}」；{target.ErrorMessage}";
            SetFooterLog(hint);
            RefreshAllStatusUi();
        }
    }

    private async Task SwitchPlaybackChannelAsync(string targetPbMode, bool fromCombo = false)
    {
        var normalized = targetPbMode.ToLowerInvariant() switch
        {
            "usb_app" => "usb_app",
            "wifi" => "wifi",
            "bluetooth" => "bluetooth",
            _ => "usb_scrcpy"
        };

        var scrcpyRunning = _scrcpyAudio.IsRunning;
        var pbOwner = GetClientOwningPlayback();
        var pbActive = scrcpyRunning || pbOwner is not null;
        var prevActivePbMode = scrcpyRunning
            ? "usb_scrcpy"
            : (pbOwner is not null ? (pbOwner.TransportMode == "usb" ? "usb_app" : pbOwner.TransportMode) : SelectedPlaybackTransportMode);

        if (!fromCombo && string.Equals(SelectedPlaybackTransportMode, normalized, StringComparison.OrdinalIgnoreCase))
        {
            if (!pbActive || string.Equals(prevActivePbMode, normalized, StringComparison.OrdinalIgnoreCase))
            {
                SetFooterLog($"手机声当前已使用「{FormatPlaybackModeLong(normalized)}」通道。");
                RefreshAllStatusUi();
                return;
            }
        }

        if (!fromCombo)
        {
            SyncPlaybackTransportCombosQuietly(normalized);
        }
        else if (normalized is "usb_scrcpy" or "usb_app")
        {
            var prev = _initializing;
            _initializing = true;
            SelectComboByTag(AdvancedUsbPlaybackModeCombo, normalized, fallbackIndex: 0);
            _initializing = prev;
        }

        _settings.Current.PlaybackTransportMode = normalized;
        _settings.Current.PlaybackEngine = normalized == "usb_scrcpy" ? "scrcpy" : "app";
        _settings.Save();
        SyncSpeakerParameters();

        // Only switch Playback if Playback is currently active; never touch Mic!
        if (pbActive)
        {
            var (ok, msg) = await StartPlaybackOnSelectedChannelAsync();
            if (!ok)
            {
                var stillRunning = _scrcpyAudio.IsRunning || GetClientOwningPlayback() is not null;
                if (stillRunning)
                {
                    var actualMode = _scrcpyAudio.IsRunning
                        ? "usb_scrcpy"
                        : (GetClientOwningPlayback()!.TransportMode == "usb" ? "usb_app" : GetClientOwningPlayback()!.TransportMode);
                    SyncPlaybackTransportCombosQuietly(actualMode);
                    _settings.Current.PlaybackTransportMode = actualMode;
                    _settings.Current.PlaybackEngine = actualMode == "usb_scrcpy" ? "scrcpy" : "app";
                    _settings.Save();
                    SyncSpeakerParameters();
                }

                if (normalized is "bluetooth" or "wifi")
                {
                    ExpandAdvancedOptionsForChannel(normalized);
                }
                SetFooterLog(msg);
                RefreshAllStatusUi();
                return;
            }

            SetFooterLog($"手机声已切换至「{FormatPlaybackModeLong(normalized)}」（手机麦不受影响）");
            RefreshAllStatusUi();
        }
        else
        {
            if (normalized is "bluetooth" or "wifi")
            {
                var target = ResolveTransportTarget(normalized);
                var hint = target.Ok
                    ? $"手机声已设为「{FormatPlaybackModeLong(normalized)}」（点「开启手机声」或按 {_playbackKeyLabel} 生效）"
                    : $"手机声已设为「{FormatPlaybackModeLong(normalized)}」；{target.ErrorMessage}";
                SetFooterLog(hint);
            }
            else
            {
                SetFooterLog($"手机声已设为「{FormatPlaybackModeLong(normalized)}」（点「开启手机声」或按 {_playbackKeyLabel} 生效）");
            }
            RefreshAllStatusUi();
        }
    }

    private void ExpandAdvancedOptionsForChannel(string channel)
    {
        if (AdvancedOptionsExpander is null) return;
        AdvancedOptionsExpander.IsExpanded = true;
        FrameworkElement? section = channel switch
        {
            "bluetooth" => AdvancedBtSection,
            "wifi" => AdvancedWifiSection,
            _ => AdvancedUsbSection
        };
        if (section is not null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => section.BringIntoView());
        }
    }

    private async void ToggleMicButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (GetClientOwningMic() is not null)
            {
                await StopMicAsync();
                SetFooterLog("已关闭手机麦。");
                return;
            }

            var (ok, msg) = await StartMicOnSelectedChannelAsync();
            SetFooterLog(msg);
            if (!ok)
            {
                System.Windows.MessageBox.Show(this, msg, "开启手机麦", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            SetFooterLog($"切换手机麦异常：{ex.Message}");
        }
    }

    private async void TogglePlaybackButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_scrcpyAudio.IsRunning || GetClientOwningPlayback() is not null)
            {
                await StopPlaybackAsync();
                SetFooterLog("已关闭手机声。");
                return;
            }

            TogglePlaybackButton.IsEnabled = false;
            try
            {
                var (ok, msg) = await StartPlaybackOnSelectedChannelAsync();
                SetFooterLog(msg);
                if (!ok)
                {
                    System.Windows.MessageBox.Show(this, msg, "开启手机声", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                }
            }
            finally
            {
                TogglePlaybackButton.IsEnabled = true;
            }
        }
        catch (Exception ex)
        {
            SetFooterLog($"切换手机声异常：{ex.Message}");
        }
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e) => ToggleMuteFromOutside();

    private void SpeakerMuteButton_Click(object sender, RoutedEventArgs e)
    {
        _speakerMuted = !_speakerMuted;
        SyncSpeakerParameters();
    }

    private void SpeakerVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SpeakerVolumeText is null) return;
        SyncSpeakerParameters();
    }

    private void MixModeRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var mixMode = MixModeMixRadio.IsChecked == true ? "mix"
            : MixModeSoloRadio.IsChecked == true ? "solo"
            : "duck";

        _settings.Current.SpeakerMixMode = mixMode;
        _settings.Save();
        foreach (var c in AllClients) c.ApplyPcMixMode();
        _scrcpyAudio.ApplyPcMixMode();

        SetFooterLog(mixMode switch
        {
            "duck" => "混音模式：闪避（播手机声时电脑背景音降至 30%）。",
            "solo" => "混音模式：独享（播手机声时静音电脑其他软件）。",
            _ => "混音模式：混音（手机声与电脑声音 100% 同步播放）。"
        });
    }

    private async void DashboardBypassCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var enabled = DashboardBypassCheck.IsChecked == true;
        _initializing = true;
        BypassPhoneEffectsCheck.IsChecked = enabled;
        _initializing = false;
        await ApplyBypassPhoneEffectsAsync(enabled);
    }

    private void DashboardFixMicButton_Click(object sender, RoutedEventArgs e)
    {
        if (_defaultSpeakerIsVirtual)
        {
            FixDefaultSpeaker_Click(sender, e);
            return;
        }
        NavigateToTab(2, AudioCardVirtualMic);
    }

    #endregion

    #region Tab 2 Devices & Connections (Strictly Non-Disruptive!)

    private async void UsbUseMicButton_Click(object sender, RoutedEventArgs e) =>
        await SwitchMicChannelAsync("usb");

    private async void UsbUsePlaybackButton_Click(object sender, RoutedEventArgs e)
    {
        var current = SelectedPlaybackTransportMode;
        if (string.Equals(current, "usb_scrcpy", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(current, "usb_app", StringComparison.OrdinalIgnoreCase))
        {
            await SwitchPlaybackChannelAsync(current);
            return;
        }
        await SwitchPlaybackChannelAsync("usb_scrcpy");
    }

    private async void BtUseMicButton_Click(object sender, RoutedEventArgs e)
    {
        await SwitchMicChannelAsync("bluetooth");
        if (FindActiveClientByTransport("bluetooth") is null)
        {
            _ = ProbeSelectedBluetoothDeviceAsync(userInitiated: false);
        }
    }

    private async void BtUsePlaybackButton_Click(object sender, RoutedEventArgs e)
    {
        await SwitchPlaybackChannelAsync("bluetooth");
        if (FindActiveClientByTransport("bluetooth") is null)
        {
            _ = ProbeSelectedBluetoothDeviceAsync(userInitiated: false);
        }
    }

    private async void WifiUseMicButton_Click(object sender, RoutedEventArgs e) =>
        await SwitchMicChannelAsync("wifi");

    private async void WifiUsePlaybackButton_Click(object sender, RoutedEventArgs e) =>
        await SwitchPlaybackChannelAsync("wifi");

    private async void AdvancedUsbPlaybackModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (AdvancedUsbPlaybackModeCombo.SelectedItem is ComboBoxItem item &&
            item.Tag?.ToString() is string usbPbMode)
        {
            await SwitchPlaybackChannelAsync(usbPbMode);
        }
    }

    private void BtQuickPairButton_Click(object sender, RoutedEventArgs e)
    {
        ExpandAdvancedOptionsForChannel("bluetooth");
        ScanPairPhone_Click(sender, e);
    }

    private void ApplyAdbSnapshot(AdbStateSnapshot snap)
    {
        AdbStatusText.Text = snap.StatusMessage;
        AdbStatusText.SetResourceReference(
            System.Windows.Controls.TextBlock.ForegroundProperty,
            snap.StatusCode == "ready" ? "SystemFillColorSuccessBrush" : "TextFillColorSecondaryBrush");

        var prev = _initializing;
        _initializing = true;
        try
        {
            AdbDeviceCombo.ItemsSource = snap.Devices;
            var hasDevices = snap.Devices.Count > 0;
            AdbDeviceCombo.IsEnabled = hasDevices;
            AdbDevicePlaceholder.Visibility = hasDevices ? Visibility.Collapsed : Visibility.Visible;
            var active = snap.Devices.FirstOrDefault(d => d.Serial == snap.ActiveSerial) ?? snap.Devices.FirstOrDefault();
            if (active is not null)
            {
                AdbDeviceCombo.SelectedItem = active;
            }
            UsbAssistPairBtButton.IsEnabled = snap.StatusCode == "ready" && !string.IsNullOrEmpty(snap.ActiveSerial) && !_assistingBtPair;
        }
        finally
        {
            _initializing = prev;
        }

        RefreshAllStatusUi();
    }

    private async void AdbDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (AdbDeviceCombo.SelectedItem is AdbDeviceInfo dev)
        {
            await _adb.SelectDeviceAsync(dev.Serial);
            SetFooterLog($"已选中 USB 目标设备：{dev.DisplayName}（不影响当前已运行音频）");
        }
    }

    private async void RefreshAdb_Click(object sender, RoutedEventArgs e)
    {
        SetFooterLog("正在重新扫描 USB / ADB 设备…");
        var snap = await _adb.RefreshNowAsync(forceReforward: false);
        ApplyAdbSnapshot(snap);
    }

    private async void LaunchPhoneApp_Click(object sender, RoutedEventArgs e)
    {
        SetFooterLog("正在通过 ADB 拉起手机端「手机互联」…");
        var (ok, msg) = await _adb.LaunchPhoneAppAsync();
        SetFooterLog(msg);
        if (!ok)
        {
            System.Windows.MessageBox.Show(this, msg, "拉起手机端", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
    }

    private async void UsbAssistPairBtButton_Click(object sender, RoutedEventArgs e)
    {
        if (_assistingBtPair) return;
        _assistingBtPair = true;
        UsbAssistPairBtButton.IsEnabled = false;
        UsbAssistPairBtButton.Content = "读取手机蓝牙…";
        SetFooterLog("有线辅助配对蓝牙：正在读取手机蓝牙信息并配对（不会中断当前运行的音频）…");

        try
        {
            var (prepOk, phoneBt, prepMsg) = await _adb.PreparePhoneForBluetoothAsync();
            if (!prepOk || phoneBt is null)
            {
                SetFooterLog(prepMsg);
                System.Windows.MessageBox.Show(this, prepMsg, "有线辅助配对蓝牙", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }

            UsbAssistPairBtButton.Content = "匹配/配对中…";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var (btItem, pairedNow, matchMsg) = await BluetoothService.FindOrPairPhoneAsync(
                phoneBt.BluetoothMac,
                phoneBt.BluetoothName,
                phoneBt.ModelName,
                cts.Token,
                savedDeviceId: _settings.Current.BluetoothDeviceId);

            if (btItem is null)
            {
                SetFooterLog(matchMsg);
                await _adb.RequestPhoneBluetoothDiscoverableAsync();
                try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); } catch { }
                System.Windows.MessageBox.Show(
                    this,
                    $"{matchMsg}\n\n已帮你打开 Windows 蓝牙设置，在系统里完成一次配对后刷新列表即可。",
                    "有线辅助配对蓝牙",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Information);
                return;
            }

            await RefreshBluetoothDevicesAsync(force: true);
            SelectBluetoothDeviceQuietly(btItem);
            await RefreshBluetoothPreviewAsync();

            var note = $"✓ 已{(pairedNow ? "完成配对并" : "")}将「{btItem.Name}」设为蓝牙目标（当前运行的音频未受影响；可在主控台按需选蓝牙）。";
            BtStatusText.Text = note;
            SetFooterLog(note);
        }
        catch (Exception ex)
        {
            SetFooterLog($"有线辅助配对蓝牙失败：{ex.Message}");
        }
        finally
        {
            _assistingBtPair = false;
            UsbAssistPairBtButton.Content = "有线一键辅助配对蓝牙";
            UsbAssistPairBtButton.IsEnabled = _adb.Snapshot.StatusCode == "ready" && !string.IsNullOrEmpty(_adb.Snapshot.ActiveSerial);
        }
    }

    private void SelectBluetoothDeviceQuietly(BluetoothDeviceItem btItem)
    {
        var comboItem = _bluetoothDevices.FirstOrDefault(d => string.Equals(d.DeviceId, btItem.DeviceId, StringComparison.OrdinalIgnoreCase))
            ?? btItem;
        if (!_bluetoothDevices.Any(d => string.Equals(d.DeviceId, comboItem.DeviceId, StringComparison.OrdinalIgnoreCase)))
        {
            _bluetoothDevices.Insert(0, comboItem);
            BluetoothDeviceCombo.ItemsSource = null;
            BluetoothDeviceCombo.ItemsSource = _bluetoothDevices;
        }

        var prev = _initializing;
        _initializing = true;
        BluetoothDeviceCombo.SelectedItem = comboItem;
        _initializing = prev;

        _settings.Current.BluetoothDeviceId = comboItem.DeviceId;
        _settings.Save();
        RefreshAllStatusUi();
    }

    private async Task RefreshBluetoothDevicesAsync(bool force = false)
    {
        var now = DateTime.UtcNow;
        if (!force && (now - _lastBluetoothRefreshUtc) < TimeSpan.FromSeconds(2))
        {
            return;
        }
        _lastBluetoothRefreshUtc = now;

        var latest = await BluetoothService.ListPairedDevicesAsync();
        Dispatcher.Invoke(() =>
        {
            if (BluetoothDeviceCombo.IsDropDownOpen) return;

            var listChanged = latest.Count != _bluetoothDevices.Count
                || !latest.Select(d => $"{d.DeviceId}|{d.Name}|{d.IsLikelyAccessory}")
                    .SequenceEqual(_bluetoothDevices.Select(d => $"{d.DeviceId}|{d.Name}|{d.IsLikelyAccessory}"), StringComparer.OrdinalIgnoreCase);

            var currentSelectedId = (BluetoothDeviceCombo.SelectedItem as BluetoothDeviceItem)?.DeviceId
                ?? _settings.Current.BluetoothDeviceId;

            _bluetoothDevices = latest;
            var prevInit = _initializing;
            _initializing = true;
            try
            {
                if (listChanged || BluetoothDeviceCombo.ItemsSource is null)
                {
                    BluetoothDeviceCombo.ItemsSource = _bluetoothDevices;
                }

                var target = _bluetoothDevices.FirstOrDefault(d => string.Equals(d.DeviceId, currentSelectedId, StringComparison.OrdinalIgnoreCase))
                    ?? _bluetoothDevices.FirstOrDefault(d => string.Equals(d.DeviceId, _settings.Current.BluetoothDeviceId, StringComparison.OrdinalIgnoreCase))
                    ?? _bluetoothDevices.FirstOrDefault(d => !d.IsLikelyAccessory)
                    ?? _bluetoothDevices.FirstOrDefault();
                if (target is not null)
                {
                    BluetoothDeviceCombo.SelectedItem = target;
                    _settings.Current.BluetoothDeviceId = target.DeviceId;
                }

                var phoneCount = _bluetoothDevices.Count(d => !d.IsLikelyAccessory);
                var accCount = _bluetoothDevices.Count - phoneCount;
                BtDevicePlaceholder.Visibility = _bluetoothDevices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                BtQuickPairButton.Visibility = phoneCount == 0 ? Visibility.Visible : Visibility.Collapsed;
                if (phoneCount > 0)
                {
                    var accSuffix = accCount > 0 ? $"（另有 {accCount} 台耳机/外设已自动沉底）" : "";
                    BtStatusText.Text = $"已识别 {phoneCount} 台已配对手机{accSuffix}。点击上方卡片「用于手机麦 / 用于手机声」即可切换。";
                    BtGuideBanner.Visibility = Visibility.Collapsed;
                }
                else if (_bluetoothDevices.Count > 0)
                {
                    BtStatusText.Text = $"仅检测到 {accCount} 台蓝牙外设，尚未配对手机：点「扫描附近手机并配对」即可免数据线配对。";
                    BtGuideBanner.Visibility = Visibility.Visible;
                }
                else
                {
                    BtStatusText.Text = "未发现已配对手机：请点「扫描附近手机并配对」完成无线配对。";
                    BtGuideBanner.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                _initializing = prevInit;
            }
        });

        await RefreshBluetoothPreviewAsync();
    }

    private async Task RefreshBluetoothPreviewAsync()
    {
        if (_btPreviewBusy || _btProbingNow || FindActiveClientByTransport("bluetooth") is not null) return;
        _btPreviewBusy = true;
        try
        {
            var btId = Dispatcher.Invoke(() =>
                (BluetoothDeviceCombo.SelectedItem as BluetoothDeviceItem)?.DeviceId
                ?? _settings.Current.BluetoothDeviceId);
            var preview = await BluetoothService.GetDeviceLinkPreviewAsync(btId);
            _btLinkPreview = preview;
            _ = Dispatcher.BeginInvoke(RefreshAllStatusUi);
        }
        catch { }
        finally
        {
            _btPreviewBusy = false;
        }
    }

    private async Task ProbeSelectedBluetoothDeviceAsync(bool userInitiated)
    {
        if (FindActiveClientByTransport("bluetooth") is not null) return;

        var selected = BluetoothDeviceCombo.SelectedItem as BluetoothDeviceItem;
        var btId = selected?.DeviceId ?? _settings.Current.BluetoothDeviceId;
        var btName = selected?.Name ?? _btLinkPreview?.DeviceName ?? "蓝牙手机";
        if (string.IsNullOrWhiteSpace(btId))
        {
            if (userInitiated)
            {
                SetFooterLog("请先配对并选择一台蓝牙手机后再检测。");
            }
            return;
        }

        try { _btProbeCts?.Cancel(); } catch { }
        try { _btProbeCts?.Dispose(); } catch { }
        var cts = new CancellationTokenSource();
        _btProbeCts = cts;

        _btProbingNow = true;
        BtProbeNowButton.IsEnabled = false;
        RefreshAllStatusUi();
        if (userInitiated)
        {
            SetFooterLog($"正在扫描「{btName}」实时蓝牙通道（刷新 SDP）…");
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            timeoutCts.CancelAfter(6000);
            var res = await BluetoothService.ProbeDeviceReadinessAsync(btId, btName, timeoutCts.Token);
            if (cts.IsCancellationRequested) return;

            _btProbeResult = res;
            if (userInitiated || !res.ServiceOnline)
            {
                SetFooterLog(res.Message);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer probe or active session
        }
        catch (Exception ex)
        {
            if (userInitiated)
            {
                SetFooterLog($"蓝牙服务检测失败：{ex.Message}");
            }
        }
        finally
        {
            if (ReferenceEquals(_btProbeCts, cts))
            {
                _btProbingNow = false;
                BtProbeNowButton.IsEnabled = true;
                RefreshAllStatusUi();
            }
        }
    }

    private async void BtProbeNowButton_Click(object sender, RoutedEventArgs e)
    {
        await ProbeSelectedBluetoothDeviceAsync(userInitiated: true);
    }

    private void BtConnectToggleButton_Click(object sender, RoutedEventArgs e)
    {
        var existingBt = FindActiveClientByTransport("bluetooth");
        if (existingBt is not null)
        {
            var wasConnecting = existingBt.State == ConnectionState.Connecting;
            _btKeepConnected = false;
            existingBt.StopSession();
            SetFooterLog(wasConnecting ? "已取消蓝牙连接。" : "已主动断开蓝牙连接。");
            RefreshAllStatusUi();
            return;
        }

        var selectedBt = BluetoothDeviceCombo.SelectedItem as BluetoothDeviceItem;
        var btId = selectedBt?.DeviceId ?? _settings.Current.BluetoothDeviceId ?? "";
        var btName = selectedBt?.Name ?? _btLinkPreview?.DeviceName ?? "蓝牙手机";
        if (string.IsNullOrWhiteSpace(btId))
        {
            NavigateToTab(1, DeviceCardBt);
            ExpandAdvancedOptionsForChannel("bluetooth");
            SetFooterLog("请先配对并选择一台蓝牙手机后再点击「连接蓝牙」。");
            return;
        }

        var idleSlot = AllClients.FirstOrDefault(c => c.State == ConnectionState.Disconnected);
        if (idleSlot is null)
        {
            SetFooterLog("当前已有两条独立非蓝牙音频通道运行中，请先停止其中一路后再主动连接蓝牙。");
            return;
        }

        try { _btProbeCts?.Cancel(); } catch { }
        _btProbingNow = false;
        BtProbeNowButton.IsEnabled = true;

        _btKeepConnected = true;
        _settings.Current.BluetoothDeviceId = btId;
        _settings.Save();

        var endpointKey = BridgeClient.BuildEndpointKey("bluetooth", "", 0, btId);
        idleSlot.StartSession(
            "bluetooth",
            "",
            0,
            bluetoothDeviceId: btId,
            startMic: false,
            startPlayback: false,
            endpointKey: endpointKey,
            bluetoothDeviceName: btName);
        SetFooterLog($"正在主动连接蓝牙手机「{btName}」…");
        RefreshAllStatusUi();
    }

    private void BluetoothDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (BluetoothDeviceCombo.SelectedItem is BluetoothDeviceItem item)
        {
            _settings.Current.BluetoothDeviceId = item.DeviceId;
            _settings.Save();
            _btProbeResult = null;
            var standbyBt = FindActiveClientByTransport("bluetooth");
            if (standbyBt is not null && !standbyBt.IsMicWanted && !standbyBt.IsPlaybackWanted)
            {
                _btKeepConnected = false;
                standbyBt.StopSession();
            }
            SetFooterLog($"已将蓝牙目标设为「{item.Name}」，正在核验手机互联蓝牙服务…");
            _ = RefreshBluetoothPreviewAsync();
            _ = ProbeSelectedBluetoothDeviceAsync(userInitiated: false);
            RefreshAllStatusUi();
        }
    }

    private async void RefreshBluetooth_Click(object sender, RoutedEventArgs e)
    {
        SetFooterLog("正在刷新已配对蓝牙设备列表与连接状态…");
        await RefreshBluetoothDevicesAsync(force: true);
    }

    private async void FindOnlinePhone_Click(object sender, RoutedEventArgs e)
    {
        FindOnlinePhoneButton.IsEnabled = false;
        FindOnlinePhoneButton.Content = "探测在线手机…";
        SetFooterLog("正在免 ADB 并行探测已配对手机的手机互联蓝牙服务…");

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var (onlinePhone, _, msg) = await BluetoothService.FindOnlinePhoneAsync(
                cts.Token,
                onProgress: p => Dispatcher.BeginInvoke(() =>
                {
                    BtStatusText.Text = p;
                    SetFooterLog(p);
                }));

            if (onlinePhone is null)
            {
                BtStatusText.Text = msg;
                SetFooterLog(msg);
                BtGuideBanner.Visibility = Visibility.Visible;
                return;
            }

            await RefreshBluetoothDevicesAsync(force: true);
            SelectBluetoothDeviceQuietly(onlinePhone);
            await RefreshBluetoothPreviewAsync();

            BtGuideBanner.Visibility = Visibility.Collapsed;
            var okNote = $"{msg} · 已设为蓝牙目标（当前音频不受影响，回「主控台」即可开启蓝牙通道）";
            BtStatusText.Text = okNote;
            SetFooterLog(okNote);
        }
        catch (Exception ex)
        {
            SetFooterLog($"自动寻找在线手机失败：{ex.Message}");
        }
        finally
        {
            FindOnlinePhoneButton.Content = "自动寻找在线手机";
            FindOnlinePhoneButton.IsEnabled = true;
        }
    }

    private async void ScanPairPhone_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new BluetoothPairDialog { Owner = this };
        if (dlg.ShowDialog() == true && dlg.PairedDevice is not null)
        {
            var paired = dlg.PairedDevice;
            await RefreshBluetoothDevicesAsync(force: true);
            SelectBluetoothDeviceQuietly(paired);
            await RefreshBluetoothPreviewAsync();

            BtGuideBanner.Visibility = Visibility.Collapsed;
            var msg = $"✓ 已配对「{paired.Name}」并设为蓝牙目标（当前音频不受影响；可在主控台按需开启蓝牙通道）";
            BtStatusText.Text = msg;
            SetFooterLog(msg);
        }
    }

    private void OpenBluetoothSettings_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); } catch { }
    }

    private void ApplyDiscoveredPhones(IReadOnlyList<DiscoveredPhone> phones)
    {
        var prev = _initializing;
        _initializing = true;
        try
        {
            DiscoveredPhonesCombo.ItemsSource = phones;
            var hasPhones = phones.Count > 0;
            DiscoveredPhonesCombo.IsEnabled = hasPhones;
            DiscoveredPhonesPlaceholder.Visibility = hasPhones ? Visibility.Collapsed : Visibility.Visible;
            DiscoveryCountText.Text = $"{phones.Count} 台在线";

            if (hasPhones)
            {
                var currentHost = WifiHostBox.Text.Trim();
                var matched = string.IsNullOrWhiteSpace(currentHost)
                    ? phones[0]
                    : phones.FirstOrDefault(p => string.Equals(p.IpAddress, currentHost, StringComparison.OrdinalIgnoreCase));
                if (matched is not null)
                {
                    DiscoveredPhonesCombo.SelectedItem = matched;
                    if (string.IsNullOrWhiteSpace(currentHost))
                    {
                        WifiHostBox.Text = matched.IpAddress;
                        WifiPortBox.Text = matched.Port.ToString();
                        _settings.Current.WifiHost = matched.IpAddress;
                        _settings.Current.WifiPort = matched.Port;
                        _settings.Save();
                    }
                }
            }
        }
        finally
        {
            _initializing = prev;
        }

        RefreshAllStatusUi();
    }

    private void DiscoveredPhonesCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (DiscoveredPhonesCombo.SelectedItem is DiscoveredPhone phone)
        {
            WifiHostBox.Text = phone.IpAddress;
            WifiPortBox.Text = phone.Port.ToString();
            _settings.Current.WifiHost = phone.IpAddress;
            _settings.Current.WifiPort = phone.Port;
            _settings.Save();
            SetFooterLog($"已将局域网目标设为 {phone.DeviceName} ({phone.IpAddress}:{phone.Port})");
            RefreshAllStatusUi();
        }
    }

    private void WifiInput_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var host = WifiHostBox.Text.Trim();
        var port = int.TryParse(WifiPortBox.Text.Trim(), out var p) && p > 0 ? p : BridgeConstants.DefaultTcpPort;
        _settings.Current.WifiHost = host;
        _settings.Current.WifiPort = port;
        _settings.Save();
        RefreshAllStatusUi();
    }

    private async void ProbeLanButton_Click(object sender, RoutedEventArgs e)
    {
        var host = WifiHostBox.Text.Trim();
        var port = int.TryParse(WifiPortBox.Text.Trim(), out var p) && p > 0 ? p : BridgeConstants.DefaultTcpPort;
        if (string.IsNullOrWhiteSpace(host))
        {
            LanProbeResultText.Text = "请先输入手机局域网 IP 或等待上方自动发现。";
            LanProbeResultText.Visibility = Visibility.Visible;
            return;
        }

        _settings.Current.WifiHost = host;
        _settings.Current.WifiPort = port;
        _settings.Save();

        ProbeLanButton.IsEnabled = false;
        ProbeLanButton.Content = "探测中…";
        LanProbeResultText.Visibility = Visibility.Visible;
        LanProbeResultText.Text = $"正在探测局域网直连 {host}:{port}…";
        LanProbeResultText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");

        try
        {
            var (ok, msg) = await BridgeClient.ProbeLanAsync(host, port);
            LanProbeResultText.Text = ok ? $"✓ {msg}" : $"⚠ {msg}";
            LanProbeResultText.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                ok ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush");
            SetFooterLog(msg);
            RefreshAllStatusUi();
        }
        finally
        {
            ProbeLanButton.Content = "探测局域网连通";
            ProbeLanButton.IsEnabled = true;
        }
    }

    private void AutoReconnect_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settings.Current.AutoReconnect = AutoReconnectCheck.IsChecked == true;
        _settings.Save();
    }

    private void AutoStart_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        SetAutoStartFromOutside(AutoStartCheck.IsChecked == true);
    }

    private void DisconnectAllButton_Click(object sender, RoutedEventArgs e)
    {
        _btKeepConnected = false;
        _scrcpyAudio.Stop();
        _micClient.StopSession();
        _playbackClient.StopSession();
        SetFooterLog("已断开全部通道连接。");
        RefreshAllStatusUi();
    }

    #endregion

    #region Tab 3 Audio DSP & Sound Card Routing

    private void RefreshAudioDevices(bool preferVirtualUpgrade = false)
    {
        _audioDevices = AudioOutputEngine.EnumerateOutputDevices();

        var allVirtuals = _audioDevices.Where(d => d.IsVirtualCable).ToList();
        var cleanVirtuals = allVirtuals
            .Where(d => AudioOutputEngine.CheckVirtualCableFormatMismatch(d.Id) is null)
            .ToList();
        _hasReadyVbCable = cleanVirtuals.Any(d =>
            d.FriendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(d.PairedCaptureName));
        var micTargetList = cleanVirtuals.Count > 0
            ? cleanVirtuals
            : allVirtuals.Count > 0
                ? allVirtuals
                : _audioDevices;

        var prev = _initializing;
        _initializing = true;
        try
        {
            OutputDeviceCombo.ItemsSource = micTargetList;

            var savedId = _settings.Current.OutputDeviceId;
            var savedDevice = micTargetList.FirstOrDefault(d => d.Id == savedId);
            var bestVirtual = micTargetList.FirstOrDefault(d => d.IsVirtualCable);
            var savedMismatch = savedDevice is not null && savedDevice.IsVirtualCable
                && AudioOutputEngine.CheckVirtualCableFormatMismatch(savedDevice.Id) is not null;

            var selected = (preferVirtualUpgrade && bestVirtual is not null && (savedDevice is null || !savedDevice.IsVirtualCable || savedMismatch))
                ? bestVirtual
                : savedDevice ?? bestVirtual ?? micTargetList.FirstOrDefault();

            if (selected is not null)
            {
                OutputDeviceCombo.SelectedItem = selected;
                _settings.Current.OutputDeviceId = selected.Id;
                _settings.Save();
            }

            var physicalSpeakers = _audioDevices
                .Where(d => !AudioOutputEngine.IsVirtualOrAuxRenderDevice(d.FriendlyName))
                .OrderBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _physicalSpeakers = physicalSpeakers.Count > 0
                ? physicalSpeakers
                : _audioDevices.OrderBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase).ToList();

            SpeakerDeviceCombo.ItemsSource = _physicalSpeakers;

            var defaultRenderId = AudioOutputEngine.GetDefaultRenderDeviceId();
            var savedSpeaker = _physicalSpeakers.FirstOrDefault(d => d.Id == _settings.Current.SpeakerDeviceId);
            var selectedSpeaker = (savedSpeaker is not null && !AudioOutputEngine.IsVirtualOrAuxRenderDevice(savedSpeaker.FriendlyName))
                ? savedSpeaker
                : _physicalSpeakers.FirstOrDefault(d => d.Id == defaultRenderId && !AudioOutputEngine.IsVirtualOrAuxRenderDevice(d.FriendlyName))
                    ?? _physicalSpeakers.FirstOrDefault(d => !AudioOutputEngine.IsVirtualOrAuxRenderDevice(d.FriendlyName))
                    ?? _physicalSpeakers.FirstOrDefault();

            if (selectedSpeaker is not null)
            {
                SpeakerDeviceCombo.SelectedItem = selectedSpeaker;
                _settings.Current.SpeakerDeviceId = selectedSpeaker.Id;
                _settings.Save();
            }

            UpdateVirtualMicCallout(selected);
        }
        finally
        {
            _initializing = prev;
        }

        RefreshAllStatusUi();
    }

    private void UpdateVirtualMicCallout(AudioDeviceInfo? selected)
    {
        if (_installingVbCable)
        {
            return;
        }

        var anyVirtual = _audioDevices.Any(d => d.IsVirtualCable);
        var hasVbCable = _hasReadyVbCable;
        var preferredPhysical = (SpeakerDeviceCombo.SelectedItem as AudioDeviceInfo)
            ?? _physicalSpeakers.FirstOrDefault();
        _defaultSpeakerIsVirtual = false;

        if (selected is not null && selected.IsVirtualCable && !string.IsNullOrWhiteSpace(selected.PairedCaptureName))
        {
            var defaultRenderId = AudioOutputEngine.GetDefaultRenderDeviceId();
            var defaultIsVirtual = string.Equals(defaultRenderId, selected.Id, StringComparison.OrdinalIgnoreCase);
            var formatMismatch = AudioOutputEngine.CheckVirtualCableFormatMismatch(selected.Id);

            if (defaultIsVirtual)
            {
                _defaultSpeakerIsVirtual = true;
                VirtualCableStatusText.Text = "⚠ 系统默认扬声器误选了虚拟声卡";
                VirtualCableStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
                PairedMicCard.Visibility = Visibility.Visible;
                PairedMicNameText.Text = selected.PairedCaptureName;
                NonVirtualHintBanner.Visibility = Visibility.Visible;
                var targetName = preferredPhysical?.FriendlyName ?? "你的物理耳机/音箱";
                NonVirtualHintText.Text = $"警告：VB-CABLE 安装后把 Windows 默认播放设备改成了「{selected.FriendlyName}」！点下方按钮即可一键切回「{targetName}」。"
                    + (formatMismatch is not null ? $"\n\n{formatMismatch}" : "");
                FixDefaultSpeakerButton.Content = preferredPhysical is not null
                    ? $"一键切回默认扬声器：{preferredPhysical.FriendlyName}"
                    : "打开 Windows 声音设置";
                FixDefaultSpeakerButton.Visibility = Visibility.Visible;
                InstallVbCableButton.Visibility = formatMismatch is not null && !hasVbCable ? Visibility.Visible : Visibility.Collapsed;
                AudioTabManageVbCableButton.Visibility = hasVbCable ? Visibility.Visible : Visibility.Collapsed;

                // Dashboard status bar
                DashboardVirtualMicBar.SetResourceReference(Border.BackgroundProperty, "SystemFillColorCautionBackgroundBrush");
                DashboardVirtualMicBar.SetResourceReference(Border.BorderBrushProperty, "SystemFillColorCautionBrush");
                DashboardVirtualMicText.Text = "⚠ 默认扬声器误设为 CABLE Input";
                DashboardInstallVbCableButton.Visibility = Visibility.Collapsed;
                DashboardFixMicButton.Content = "一键切回";
                DashboardFixMicButton.Visibility = Visibility.Visible;
                DashboardCopyMicButton.Visibility = Visibility.Collapsed;
            }
            else if (formatMismatch is not null)
            {
                VirtualCableStatusText.Text = "⚠ 虚拟麦格式不兼容";
                VirtualCableStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
                PairedMicCard.Visibility = Visibility.Visible;
                PairedMicNameText.Text = selected.PairedCaptureName;
                NonVirtualHintBanner.Visibility = Visibility.Visible;
                NonVirtualHintText.Text = formatMismatch;
                FixDefaultSpeakerButton.Visibility = Visibility.Collapsed;
                InstallVbCableButton.Visibility = !hasVbCable ? Visibility.Visible : Visibility.Collapsed;
                AudioTabManageVbCableButton.Visibility = hasVbCable ? Visibility.Visible : Visibility.Collapsed;

                DashboardVirtualMicBar.SetResourceReference(Border.BackgroundProperty, "SystemFillColorCautionBackgroundBrush");
                DashboardVirtualMicBar.SetResourceReference(Border.BorderBrushProperty, "SystemFillColorCautionBrush");
                if (!hasVbCable)
                {
                    DashboardVirtualMicText.Text = "⚠ Steam 虚拟麦不兼容，建议装 VB-CABLE";
                    DashboardInstallVbCableButton.Visibility = Visibility.Visible;
                    DashboardFixMicButton.Visibility = Visibility.Collapsed;
                }
                else
                {
                    DashboardVirtualMicText.Text = "⚠ Steam 虚拟麦不兼容，请切回 CABLE Input";
                    DashboardInstallVbCableButton.Visibility = Visibility.Collapsed;
                    DashboardFixMicButton.Content = "去切换";
                    DashboardFixMicButton.Visibility = Visibility.Visible;
                }
                DashboardCopyMicButton.Visibility = Visibility.Collapsed;
            }
            else
            {
                VirtualCableStatusText.Text = "✓ 虚拟麦回路就绪";
                VirtualCableStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SystemFillColorSuccessBrush");
                PairedMicCard.Visibility = Visibility.Visible;
                PairedMicNameText.Text = selected.PairedCaptureName;
                NonVirtualHintBanner.Visibility = Visibility.Collapsed;
                FixDefaultSpeakerButton.Visibility = Visibility.Collapsed;
                InstallVbCableButton.Visibility = Visibility.Collapsed;
                AudioTabManageVbCableButton.Visibility = Visibility.Visible;

                DashboardVirtualMicBar.SetResourceReference(Border.BackgroundProperty, "SystemFillColorSuccessBackgroundBrush");
                DashboardVirtualMicBar.SetResourceReference(Border.BorderBrushProperty, "SystemFillColorSuccessBrush");
                var shortMicName = selected.PairedCaptureName.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase)
                    ? "CABLE Output"
                    : selected.PairedCaptureName;
                DashboardVirtualMicText.Text = $"✓ 虚拟麦 {shortMicName} 就绪";
                DashboardInstallVbCableButton.Visibility = Visibility.Collapsed;
                DashboardFixMicButton.Visibility = Visibility.Collapsed;
                DashboardCopyMicButton.Visibility = Visibility.Visible;
            }
        }
        else if (anyVirtual)
        {
            VirtualCableStatusText.Text = "⚠ 未指向虚拟声卡";
            VirtualCableStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
            PairedMicCard.Visibility = Visibility.Collapsed;
            NonVirtualHintBanner.Visibility = Visibility.Visible;
            NonVirtualHintText.Text = "当前输出目标是普通播放设备，腾讯会议/微信不会把它当成麦克风。请在上方下拉框改选带 ★ 的虚拟声卡。";
            FixDefaultSpeakerButton.Visibility = Visibility.Collapsed;
            InstallVbCableButton.Visibility = !hasVbCable ? Visibility.Visible : Visibility.Collapsed;
            AudioTabManageVbCableButton.Visibility = hasVbCable ? Visibility.Visible : Visibility.Collapsed;

            DashboardVirtualMicBar.SetResourceReference(Border.BackgroundProperty, "SystemFillColorCautionBackgroundBrush");
            DashboardVirtualMicBar.SetResourceReference(Border.BorderBrushProperty, "SystemFillColorCautionBrush");
            DashboardVirtualMicText.Text = "⚠ 手机麦未指向虚拟声卡";
            DashboardInstallVbCableButton.Visibility = !hasVbCable ? Visibility.Visible : Visibility.Collapsed;
            DashboardFixMicButton.Content = "去配置";
            DashboardFixMicButton.Visibility = Visibility.Visible;
            DashboardCopyMicButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            VirtualCableStatusText.Text = "⚠ 未检测到虚拟声卡";
            VirtualCableStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
            PairedMicCard.Visibility = Visibility.Collapsed;
            NonVirtualHintBanner.Visibility = Visibility.Visible;
            NonVirtualHintText.Text = "当前系统未检测到可用的虚拟声卡回路。点击下方按钮可通过 Windows 官方源一键安装免费 VB-CABLE（安装前后自动保护原扬声器，装完自动选中 ★ CABLE Input）。";
            FixDefaultSpeakerButton.Visibility = Visibility.Collapsed;
            InstallVbCableButton.Visibility = Visibility.Visible;
            AudioTabManageVbCableButton.Visibility = Visibility.Collapsed;

            DashboardVirtualMicBar.SetResourceReference(Border.BackgroundProperty, "SystemFillColorCautionBackgroundBrush");
            DashboardVirtualMicBar.SetResourceReference(Border.BorderBrushProperty, "SystemFillColorCautionBrush");
            DashboardVirtualMicText.Text = "⚠ 未安装 VB-CABLE 虚拟声卡";
            DashboardInstallVbCableButton.Visibility = Visibility.Visible;
            DashboardFixMicButton.Visibility = Visibility.Collapsed;
            DashboardCopyMicButton.Visibility = Visibility.Collapsed;
        }
    }

    private async void OutputDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OutputDeviceCombo.SelectedItem is AudioDeviceInfo dev)
        {
            UpdateVirtualMicCallout(dev);
            if (!_initializing)
            {
                _settings.Current.OutputDeviceId = dev.Id;
                _settings.Save();
                var micOwner = GetClientOwningMic();
                if (micOwner is not null)
                {
                    await micOwner.ReconfigureMicAsync(includePlayback: false);
                }
            }
        }
    }

    private void SpeakerDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (SpeakerDeviceCombo.SelectedItem is AudioDeviceInfo dev)
        {
            _settings.Current.SpeakerDeviceId = dev.Id;
            _settings.Save();
            GetClientOwningPlayback()?.ReconfigureSpeakerDevice();
            UpdateVirtualMicCallout(OutputDeviceCombo.SelectedItem as AudioDeviceInfo);
            RefreshAllStatusUi();
        }
    }

    private void RefreshAudioDevices_Click(object sender, RoutedEventArgs e)
    {
        RefreshAudioDevices(preferVirtualUpgrade: false);
        SetFooterLog("已刷新 Windows 声卡与虚拟麦克风列表。");
    }

    private void CopyMicName_Click(object sender, RoutedEventArgs e)
    {
        var name = PairedMicNameText.Text;
        if (!string.IsNullOrWhiteSpace(name))
        {
            try
            {
                System.Windows.Clipboard.SetText(name);
                SetFooterLog($"已复制麦克风名称：{name}（在腾讯会议/微信音频设置中选此项）");
            }
            catch { }
        }
    }

    private void FixDefaultSpeaker_Click(object sender, RoutedEventArgs e)
    {
        var target = (SpeakerDeviceCombo.SelectedItem as AudioDeviceInfo)
            ?? _physicalSpeakers.FirstOrDefault();

        if (target is not null && AudioOutputEngine.SetDefaultRenderDevice(target.Id))
        {
            UpdateVirtualMicCallout(OutputDeviceCombo.SelectedItem as AudioDeviceInfo);
            SetFooterLog($"已将 Windows 默认播放设备切回：{target.FriendlyName}");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:sound") { UseShellExecute = true });
            SetFooterLog("已打开 Windows 声音设置，请把默认输出设备改为你的耳机/音箱后刷新。");
        }
        catch { }
    }

    private void OpenRecordingsButton_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", AudioOutputEngine.RecordingsDirectory) { UseShellExecute = true }); } catch { }
    }

    private async void OpenVbCablePage_Click(object sender, RoutedEventArgs e)
    {
        if (_installingVbCable)
        {
            return;
        }

        // If VB-CABLE is already installed and ready, ask before reinstalling/repairing
        var existing = VbCableInstallerService.FindReadyVbCableDevice();
        if (existing is not null)
        {
            var confirm = System.Windows.MessageBox.Show(
                this,
                $"检测到本机 VB-CABLE 虚拟声卡已就绪：\n" +
                $"• 写入目标：{existing.FriendlyName}\n" +
                $"• 会议麦克风：{existing.PairedCaptureName}\n\n" +
                $"无需重复安装。是否仍要重新执行一键安装 / 修复流程？\n" +
                $"（点「否」将直接刷新并选中 ★ CABLE Input；点「是」将执行安装/修复并自动保护当前默认扬声器）",
                "VB-CABLE 虚拟声卡已就绪",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Information);

            if (confirm != System.Windows.MessageBoxResult.Yes)
            {
                RefreshAudioDevices(preferVirtualUpgrade: true);
                SetFooterLog($"VB-CABLE 虚拟声卡已就绪，已选中 ★ {existing.FriendlyName}。");
                return;
            }
        }

        await RunVbCableInstallFlowAsync();
    }

    private async Task RunVbCableInstallFlowAsync()
    {
        if (_installingVbCable) return;
        _installingVbCable = true;

        _vbCableInstallCts?.Cancel();
        _vbCableInstallCts?.Dispose();
        _vbCableInstallCts = new CancellationTokenSource();

        SetVbCableInstallUiState(installing: true, progressText: "正在准备一键安装 VB-CABLE 虚拟声卡（将自动保护当前默认扬声器）…");

        VbCableInstallResult? result = null;
        try
        {
            result = await VbCableInstallerService.InstallAsync(
                onProgress: msg => Dispatcher.BeginInvoke(() => ReportVbCableInstallProgress(msg)),
                ct: _vbCableInstallCts.Token);
        }
        catch (OperationCanceledException)
        {
            result = new VbCableInstallResult(
                IsReady: false,
                NeedsReboot: false,
                RestoredDefaultSpeaker: false,
                RestoredSpeakerName: null,
                MethodUsed: "cancelled",
                Message: "已取消 VB-CABLE 安装。");
        }
        catch (Exception ex)
        {
            result = new VbCableInstallResult(
                IsReady: false,
                NeedsReboot: false,
                RestoredDefaultSpeaker: false,
                RestoredSpeakerName: null,
                MethodUsed: "failed",
                Message: $"安装 VB-CABLE 时出现异常：{ex.Message}");
        }
        finally
        {
            _installingVbCable = false;
            RefreshAudioDevices(preferVirtualUpgrade: true);
            SetVbCableInstallUiState(installing: false, progressText: null);
        }

        if (result is null) return;

        SetFooterLog(result.Message);

        if (result.IsReady)
        {
            var micOwner = GetClientOwningMic();
            if (micOwner is not null)
            {
                try { await micOwner.ReconfigureMicAsync(includePlayback: false); } catch { }
            }

            System.Windows.MessageBox.Show(
                this,
                result.Message,
                "VB-CABLE 安装完成",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
        }
        else if (result.NeedsReboot)
        {
            DashboardVirtualMicText.Text = "⚠ VB-CABLE 已安装，请重启电脑生效";
            NonVirtualHintBanner.Visibility = Visibility.Visible;
            NonVirtualHintText.Text = result.Message;

            System.Windows.MessageBox.Show(
                this,
                result.Message,
                "VB-CABLE 安装完成 · 需重启生效",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
        }
        else if (result.MethodUsed == "website")
        {
            System.Windows.MessageBox.Show(
                this,
                result.Message,
                "安装 VB-CABLE 虚拟声卡",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
        }
        else if (result.MethodUsed != "cancelled")
        {
            System.Windows.MessageBox.Show(
                this,
                result.Message,
                "安装 VB-CABLE 虚拟声卡",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
        }
    }

    private void SetVbCableInstallUiState(bool installing, string? progressText)
    {
        InstallVbCableButton.IsEnabled = !installing;
        InstallVbCableButton.Content = installing
            ? "正在安装 VB-CABLE…"
            : "一键安装 VB-CABLE（免费 1:1 虚拟声卡）";

        AudioTabManageVbCableButton.IsEnabled = !installing;
        AudioTabManageVbCableButton.Content = installing ? "安装中…" : "修复 VB-CABLE";

        DashboardInstallVbCableButton.IsEnabled = !installing;
        DashboardInstallVbCableButton.Content = installing ? "安装中…" : "一键装虚拟麦";

        if (installing && !string.IsNullOrWhiteSpace(progressText))
        {
            NonVirtualHintBanner.Visibility = Visibility.Visible;
            DashboardVirtualMicBar.SetResourceReference(Border.BackgroundProperty, "SystemFillColorCautionBackgroundBrush");
            DashboardVirtualMicBar.SetResourceReference(Border.BorderBrushProperty, "SystemFillColorCautionBrush");
            ReportVbCableInstallProgress(progressText);
        }
    }

    private void ReportVbCableInstallProgress(string progress)
    {
        SetFooterLog(progress);
        if (!_installingVbCable) return;

        VirtualCableStatusText.Text = "⏳ 正在安装 VB-CABLE…";
        VirtualCableStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
        NonVirtualHintText.Text = progress;
        DashboardVirtualMicText.Text = $"⏳ {progress}";
    }

    private void MonitorCheck_Changed(object sender, RoutedEventArgs e)
    {
        _audio.SetMonitorEnabled(MonitorCheck.IsChecked == true);
    }

    private async void MicFormat_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;

        if (SampleRateCombo.SelectedItem is ComboBoxItem srItem &&
            int.TryParse(srItem.Tag?.ToString(), out var sr))
        {
            _settings.Current.SampleRate = sr;
        }

        if (AudioSourceCombo.SelectedItem is ComboBoxItem srcItem &&
            srcItem.Tag?.ToString() is string src)
        {
            _settings.Current.AudioSource = src;
        }

        _settings.Save();
        UpdateMicParamSummary();
        var micOwner = GetClientOwningMic();
        if (micOwner is not null)
        {
            await micOwner.ReconfigureMicAsync(includePlayback: false);
        }
    }

    private async void BypassPhoneEffects_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var enabled = BypassPhoneEffectsCheck.IsChecked == true;
        _initializing = true;
        DashboardBypassCheck.IsChecked = enabled;
        _initializing = false;
        await ApplyBypassPhoneEffectsAsync(enabled);
    }

    private async Task ApplyBypassPhoneEffectsAsync(bool enabled)
    {
        _settings.Current.PhoneBypassEffects = enabled;
        _settings.Save();
        var micOwner = GetClientOwningMic();
        if (micOwner is not null)
        {
            await micOwner.ReconfigureMicAsync(includePlayback: false);
        }
        SetFooterLog(enabled
            ? "已开启「会议直通」：关闭手机端降噪/AEC，交由腾讯会议统一降噪。"
            : "已恢复手机端硬件降噪（适合无降噪的录音/聊天软件）。");
    }

    private async void LatencyProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (LatencyProfileCombo.SelectedItem is ComboBoxItem item && item.Tag?.ToString() is string profile)
        {
            _settings.Current.LatencyProfile = profile;
            var presetMs = profile switch
            {
                "ultra" => 30,
                "stable" => 80,
                _ => 45
            };
            _settings.Current.TargetLatencyMs = presetMs;
            LatencySlider.Value = presetMs;
            _settings.Save();
            SyncDspParameters();
            SyncSpeakerParameters();

            foreach (var c in AllClients)
            {
                if (c.State is ConnectionState.Connected or ConnectionState.Streaming)
                {
                    await c.ReconfigureMicAsync(includePlayback: true);
                }
            }
            if (_scrcpyAudio.IsRunning)
            {
                await _scrcpyAudio.StartAsync();
            }
        }
    }

    private void DspSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (GainValueText is null || NoiseGateValueText is null || LatencyValueText is null) return;
        SyncDspParameters();
        SyncSpeakerParameters();
    }

    private void SyncDspParameters()
    {
        var gain = (float)(GainSlider.Value / 100.0);
        var gateDb = (float)NoiseGateSlider.Value;
        var latencyMs = (int)LatencySlider.Value;

        GainValueText.Text = $"{GainSlider.Value:F0}%";
        NoiseGateValueText.Text = gateDb <= -59.5f ? "关闭" : $"{gateDb:F0} dB";
        LatencyValueText.Text = $"{latencyMs} ms";

        _audio.ConfigureParameters(_pcMuted, gain, gateDb, latencyMs);

        if (!_initializing)
        {
            _settings.Current.Gain = gain;
            _settings.Current.NoiseGateDb = gateDb;
            _settings.Current.TargetLatencyMs = latencyMs;
            _settings.Save();
        }
        UpdateMicParamSummary();
    }

    private void SyncSpeakerParameters()
    {
        var vol = (float)(SpeakerVolumeSlider.Value / 100.0);
        SpeakerVolumeText.Text = $"{SpeakerVolumeSlider.Value:F0}%";
        var pbTransportRaw = SelectedPlaybackTransportMode switch
        {
            "bluetooth" => "bluetooth",
            "wifi" => "wifi",
            _ => "usb"
        };
        var (_, _, _, _, _, playbackTargetBufMs, _) =
            BridgeClient.ResolvePlaybackAudioParamsForMode(pbTransportRaw, _settings.Current.LatencyProfile);
        var effectiveSpeakerBufMs = Math.Max(_settings.Current.TargetLatencyMs, playbackTargetBufMs);
        _speakerAudio.ConfigureParameters(_speakerMuted, vol, noiseGateDb: -60f, targetLatencyMs: effectiveSpeakerBufMs);
        _scrcpyAudio.SetVolumeAndMute(Math.Clamp(vol, 0f, 1f), _speakerMuted);
        SpeakerMuteButton.Icon = new SymbolIcon(_speakerMuted ? SymbolRegular.SpeakerMute20 : SymbolRegular.Speaker220);
        SpeakerMuteButton.Appearance = _speakerMuted ? ControlAppearance.Caution : ControlAppearance.Secondary;

        if (!_initializing)
        {
            _settings.Current.SpeakerVolume = vol;
            _settings.Save();
        }
    }

    private void UpdateMicParamSummary()
    {
        if (MicParamSummaryText is null) return;
        var micMode = SelectedMicTransportMode;
        var sr = _settings.Current.SampleRate > 0 ? _settings.Current.SampleRate : 48000;
        var effectiveSr = micMode == "bluetooth" ? Math.Min(sr, 16000) : sr;
        var (frameMs, _) = BridgeClient.ResolveLatencyTuningForMode(micMode, _settings.Current.LatencyProfile);
        var gainPct = Math.Round(_settings.Current.Gain * 100);
        MicParamSummaryText.Text = $"{effectiveSr / 1000.0:0.#}kHz · {frameMs}ms · 增益 {gainPct:0}%";
    }

    private void UpdateMuteUi()
    {
        MuteButton.Appearance = _pcMuted ? ControlAppearance.Caution : ControlAppearance.Secondary;
        MuteButton.Icon = new SymbolIcon(_pcMuted ? SymbolRegular.MicOff20 : SymbolRegular.Mic20);
        MuteButton.ToolTip = _pcMuted ? "当前已静音（点击恢复）" : "静音手机麦";
        RefreshAllStatusUi();
    }

    #endregion

    #region Unified Dual-Channel Status & Overview UI

    private static string FormatTransportShort(string mode) => mode.ToLowerInvariant() switch
    {
        "bluetooth" => "蓝牙",
        "wifi" => "WiFi",
        _ => "USB"
    };

    private static string FormatTransportLong(string mode) => mode.ToLowerInvariant() switch
    {
        "bluetooth" => "蓝牙无线",
        "wifi" => "局域网 WiFi",
        _ => "USB 有线"
    };

    private static string FormatPlaybackModeShort(string pbMode) => pbMode.ToLowerInvariant() switch
    {
        "usb_scrcpy" => "USB独占",
        "usb_app" => "USB内录",
        "wifi" => "WiFi",
        "bluetooth" => "蓝牙",
        _ => "USB"
    };

    private static string FormatPlaybackModeLong(string pbMode) => pbMode.ToLowerInvariant() switch
    {
        "usb_scrcpy" => "USB 独占",
        "usb_app" => "USB 内录",
        "wifi" => "局域网 WiFi",
        "bluetooth" => "蓝牙无线",
        _ => "USB 有线"
    };

    private static (string Text, System.Windows.Media.Color Color) FormatRttQuality(double rttMs, bool hasSample)
    {
        if (!hasSample) return ("测速中", System.Windows.Media.Color.FromRgb(56, 189, 248));
        if (rttMs < 45.0) return ($"{rttMs:F0}ms 极佳", System.Windows.Media.Color.FromRgb(16, 185, 129));
        if (rttMs <= 100.0) return ($"{rttMs:F0}ms 良好", System.Windows.Media.Color.FromRgb(56, 189, 248));
        return ($"{rttMs:F0}ms 偏高", System.Windows.Media.Color.FromRgb(245, 158, 11));
    }

    private static void StylePill(Border border, System.Windows.Controls.TextBlock text, string content, System.Windows.Media.Color color)
    {
        border.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, color.R, color.G, color.B));
        border.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(145, color.R, color.G, color.B));
        text.Text = content;
        text.Foreground = new SolidColorBrush(color);
    }

    private void RefreshAllStatusUi()
    {
        var micOwner = GetClientOwningMic();
        var pbOwner = GetClientOwningPlayback();
        var scrcpyRunning = _scrcpyAudio.IsRunning;

        // Auto-capture LAN IP reported by any USB-connected phone if WifiHostBox is empty
        foreach (var c in AllClients)
        {
            var s = c.CurrentStats;
            if (s.TransportMode == "usb" &&
                s.State is ConnectionState.Connected or ConnectionState.Streaming &&
                s.RemoteLanIps.Count > 0 &&
                string.IsNullOrWhiteSpace(WifiHostBox.Text))
            {
                WifiHostBox.Text = s.RemoteLanIps[0];
                _settings.Current.WifiHost = s.RemoteLanIps[0];
                _settings.Save();
            }
        }

        var micActive = micOwner is not null;
        var micStreaming = micOwner?.CurrentStats.MicStreaming == true;
        var phoneMuted = micOwner?.CurrentStats.PhoneMuted == true;
        var effectiveMicMuted = _pcMuted || phoneMuted;

        var pbActive = scrcpyRunning || pbOwner is not null;
        var pbStreaming = scrcpyRunning || pbOwner?.CurrentStats.PlaybackStreaming == true;
        var anyConnecting = AllClients.Any(c => c.State == ConnectionState.Connecting);

        var micTransportActive = micOwner?.TransportMode ?? SelectedMicTransportMode;
        var pbTransportActive = scrcpyRunning
            ? "usb_scrcpy"
            : (pbOwner is not null
                ? (pbOwner.TransportMode == "usb" ? "usb_app" : pbOwner.TransportMode)
                : SelectedPlaybackTransportMode);

        // 1. Top TitleBar Status Pill
        var green = System.Windows.Media.Color.FromRgb(16, 185, 129);
        var amber = System.Windows.Media.Color.FromRgb(245, 158, 11);
        var blue = System.Windows.Media.Color.FromRgb(56, 189, 248);
        var slate = System.Windows.Media.Color.FromRgb(148, 163, 184);

        string topSummary;
        if (micActive && pbActive)
        {
            var micShort = FormatTransportShort(micTransportActive);
            var pbShort = scrcpyRunning ? "USB" : FormatTransportShort(pbOwner!.TransportMode);
            var isDualDifferent = scrcpyRunning
                ? micTransportActive != "usb"
                : !string.Equals(micOwner!.EndpointKey, pbOwner!.EndpointKey, StringComparison.OrdinalIgnoreCase);

            if (effectiveMicMuted)
            {
                StatusDot.Fill = new SolidColorBrush(amber);
                topSummary = $"麦静音 · 声({pbShort})";
            }
            else if (isDualDifferent)
            {
                StatusDot.Fill = new SolidColorBrush(green);
                topSummary = $"双通道 · 麦({micShort}) + 声({pbShort})";
            }
            else
            {
                StatusDot.Fill = new SolidColorBrush(green);
                topSummary = $"麦 + 声 · {micShort}";
            }
        }
        else if (micActive)
        {
            var micShort = FormatTransportShort(micTransportActive);
            if (!micStreaming && micOwner!.State == ConnectionState.Connecting)
            {
                var elapsed = FormatConnectingElapsed(micOwner.CurrentStats);
                StatusDot.Fill = new SolidColorBrush(amber);
                topSummary = $"连接手机麦 ({micShort}{elapsed})…";
            }
            else if (effectiveMicMuted)
            {
                StatusDot.Fill = new SolidColorBrush(amber);
                topSummary = $"手机麦已静音 ({micShort})";
            }
            else
            {
                StatusDot.Fill = new SolidColorBrush(green);
                topSummary = $"手机麦运行中 ({micShort})";
            }
        }
        else if (pbActive)
        {
            var pbShort = FormatPlaybackModeShort(pbTransportActive);
            if (!pbStreaming && pbOwner?.State == ConnectionState.Connecting)
            {
                var elapsed = FormatConnectingElapsed(pbOwner.CurrentStats);
                StatusDot.Fill = new SolidColorBrush(amber);
                topSummary = $"连接手机声 ({pbShort}{elapsed})…";
            }
            else
            {
                StatusDot.Fill = new SolidColorBrush(green);
                topSummary = $"手机声运行中 ({pbShort})";
            }
        }
        else if (anyConnecting)
        {
            var connectingClient = AllClients.First(c => c.State == ConnectionState.Connecting);
            var elapsed = FormatConnectingElapsed(connectingClient.CurrentStats);
            StatusDot.Fill = new SolidColorBrush(amber);
            topSummary = $"连接{FormatTransportShort(connectingClient.TransportMode)}中{elapsed}…";
        }
        else if (AllClients.FirstOrDefault(c => c.State == ConnectionState.Connected) is BridgeClient standbyClient)
        {
            var ss = standbyClient.CurrentStats;
            var devName = !string.IsNullOrWhiteSpace(ss.RemoteDeviceName)
                ? ss.RemoteDeviceName
                : FormatTransportShort(standbyClient.TransportMode);
            StatusDot.Fill = new SolidColorBrush(green);
            topSummary = $"{FormatTransportShort(standbyClient.TransportMode)}已连接 · {devName}";
        }
        else
        {
            StatusDot.Fill = new SolidColorBrush(slate);
            topSummary = "待命";
        }
        StatusBadgeText.Text = topSummary;

        // 2. Area A: 3 Channel Overview Preview Cards
        UpdateChannelOverviewCards(micOwner, pbOwner, scrcpyRunning, green, amber, blue, slate);

        // 3. Area B Left Card: 手机麦
        if (micActive)
        {
            ToggleMicButton.Content = micStreaming ? "关闭手机麦" : "取消手机麦";
            ToggleMicButton.Appearance = ControlAppearance.Danger;
            ToggleMicButton.Icon = new SymbolIcon(SymbolRegular.Stop20);

            var ms = micOwner!.CurrentStats;
            var tLabel = FormatTransportShort(ms.TransportMode);
            var isMicConnecting = ms.State == ConnectionState.Connecting;
            MicConnectingBar.Visibility = isMicConnecting ? Visibility.Visible : Visibility.Collapsed;

            if (isMicConnecting)
            {
                var elapsed = FormatConnectingElapsed(ms);
                StylePill(MicLinkPill, MicLinkPillText, $"● {tLabel} 连接中{elapsed}", amber);
            }
            else if (effectiveMicMuted)
            {
                StylePill(MicLinkPill, MicLinkPillText, $"● {tLabel} 已静音", amber);
            }
            else
            {
                var (qText, qCol) = FormatRttQuality(ms.RttMs, ms.HasRttSample);
                StylePill(MicLinkPill, MicLinkPillText, $"● {tLabel} · {qText}", qCol);
            }

            var devPrefix = string.IsNullOrWhiteSpace(ms.RemoteDeviceName) || isMicConnecting ? "" : $"{ms.RemoteDeviceName} · ";
            var muteTag = ms.PhoneMuted ? " [手机端静音]" : "";
            var frameTag = ms.MicStreaming ? $" · 缓冲 {ms.BufferMs:F0}ms · 帧 {ms.FramesReceived}" : "";
            MicDetailText.Text = $"{devPrefix}{ms.StatusDetail}{frameTag}{muteTag}";
            if (isMicConnecting && !string.IsNullOrWhiteSpace(ms.LastError))
            {
                MicDetailText.Foreground = new SolidColorBrush(amber);
            }
            else
            {
                MicDetailText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            }
        }
        else
        {
            ToggleMicButton.Content = "开启手机麦";
            ToggleMicButton.Appearance = ControlAppearance.Primary;
            ToggleMicButton.Icon = new SymbolIcon(SymbolRegular.Mic20);
            StylePill(MicLinkPill, MicLinkPillText, "● 待命", slate);
            MicConnectingBar.Visibility = Visibility.Collapsed;
            MicDetailText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            MicDetailText.Text = $"当前选择：{FormatTransportShort(SelectedMicTransportMode)} · 点「开启手机麦」或按 {_quickMicKeyLabel}";
        }
        UpdateMicParamSummary();

        // 4. Area B Right Card: 手机声
        if (scrcpyRunning)
        {
            TogglePlaybackButton.Content = "关闭手机声";
            TogglePlaybackButton.Appearance = ControlAppearance.Danger;
            TogglePlaybackButton.Icon = new SymbolIcon(SymbolRegular.Stop20);
            StylePill(PlaybackLinkPill, PlaybackLinkPillText, "● USB 独占", green);
            PlaybackConnectingBar.Visibility = Visibility.Collapsed;
            PlaybackStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            PlaybackStatusText.Text = _scrcpyAudio.StatusText;
            PlaybackPermissionBanner.Visibility = Visibility.Collapsed;
        }
        else if (pbOwner is not null)
        {
            var ps = pbOwner.CurrentStats;
            TogglePlaybackButton.Content = ps.PlaybackStreaming ? "关闭手机声" : "取消手机声";
            TogglePlaybackButton.Appearance = ControlAppearance.Danger;
            TogglePlaybackButton.Icon = new SymbolIcon(SymbolRegular.Stop20);

            var tLabel = FormatTransportShort(ps.TransportMode);
            var isPbConnecting = ps.State == ConnectionState.Connecting;
            PlaybackConnectingBar.Visibility = isPbConnecting ? Visibility.Visible : Visibility.Collapsed;

            if (isPbConnecting)
            {
                var elapsed = FormatConnectingElapsed(ps);
                StylePill(PlaybackLinkPill, PlaybackLinkPillText, $"● {tLabel} 连接中{elapsed}", amber);
            }
            else
            {
                var (qText, qCol) = FormatRttQuality(ps.RttMs, ps.HasRttSample);
                StylePill(PlaybackLinkPill, PlaybackLinkPillText, $"● {tLabel} · {qText}", qCol);
            }

            PlaybackStatusText.Text = ps.PlaybackStreaming
                ? $"{ps.PlaybackStatus} · 缓冲 {ps.SpeakerBufferMs:F0} ms"
                : (isPbConnecting ? ps.StatusDetail : ps.PlaybackStatus);
            if (isPbConnecting && !string.IsNullOrWhiteSpace(ps.LastError))
            {
                PlaybackStatusText.Foreground = new SolidColorBrush(amber);
            }
            else
            {
                PlaybackStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            }
            PlaybackPermissionBanner.Visibility = ps.PlaybackNeedPermission ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            TogglePlaybackButton.Content = "开启手机声";
            TogglePlaybackButton.Appearance = ControlAppearance.Primary;
            TogglePlaybackButton.Icon = new SymbolIcon(SymbolRegular.Play20);
            StylePill(PlaybackLinkPill, PlaybackLinkPillText, "● 待命", slate);
            PlaybackConnectingBar.Visibility = Visibility.Collapsed;
            PlaybackPermissionBanner.Visibility = Visibility.Collapsed;
            PlaybackStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");

            PlaybackStatusText.Text = SelectedPlaybackTransportMode switch
            {
                "usb_scrcpy" => "USB 独占：自动静音手机外放、免授权弹窗，点「开启手机声」立即出声",
                "usb_app" => "USB 内录：48kHz 立体声，可自由指定电脑输出耳机/音箱",
                "wifi" => "局域网 WiFi：48kHz 无线立体声（与手机麦可同用或独立双通道）",
                "bluetooth" => "蓝牙无线：48kHz 高清压缩 (384kbps · 抗断流缓冲)",
                _ => "就绪"
            };
        }

        // Speaker device summary on Tab 1
        var selectedSpeaker = SpeakerDeviceCombo.SelectedItem as AudioDeviceInfo;
        DashboardSpeakerText.Text = SelectedPlaybackTransportMode == "usb_scrcpy"
            ? $"输出：系统默认耳机/音箱（试音/内录：{selectedSpeaker?.FriendlyName ?? "默认"}）"
            : $"输出：{selectedSpeaker?.FriendlyName ?? "系统默认耳机/音箱"}";

        // 5. Tab 2 Minimalist Summary Card, Channel Status Pills & Switch Buttons
        UpdateTabDevicesUi(
            micOwner,
            pbOwner,
            scrcpyRunning,
            effectiveMicMuted,
            micTransportActive,
            pbTransportActive,
            green,
            amber,
            blue,
            slate);

        // 6. System Tray sync
        _tray.UpdateDualState(
            micActive: micActive,
            micMuted: effectiveMicMuted,
            playbackActive: pbActive,
            isConnecting: anyConnecting,
            summaryLabel: topSummary);
    }

    private void UpdateTabDevicesUi(
        BridgeClient? micOwner,
        BridgeClient? pbOwner,
        bool scrcpyRunning,
        bool effectiveMicMuted,
        string micTransportEffective,
        string pbTransportEffective,
        System.Windows.Media.Color green,
        System.Windows.Media.Color amber,
        System.Windows.Media.Color blue,
        System.Windows.Media.Color slate)
    {
        var snap = _adb.Snapshot;
        var usbDevice = snap.Devices.FirstOrDefault(d => d.Serial == snap.ActiveSerial) ?? snap.Devices.FirstOrDefault();
        var usbDeviceName = usbDevice is null
            ? null
            : (string.IsNullOrWhiteSpace(usbDevice.Model) ? usbDevice.Serial : usbDevice.Model);

        var selectedBt = BluetoothDeviceCombo.SelectedItem as BluetoothDeviceItem;
        var btDeviceName = selectedBt?.Name
            ?? (!string.IsNullOrWhiteSpace(_btLinkPreview?.DeviceName) ? _btLinkPreview!.DeviceName : null);

        var wifiHost = WifiHostBox.Text.Trim();
        var discoveredPhones = _lanDiscovery.Phones;
        var selectedDiscovered = DiscoveredPhonesCombo.SelectedItem as DiscoveredPhone ?? discoveredPhones.FirstOrDefault();
        var wifiEffectiveIp = !string.IsNullOrWhiteSpace(wifiHost) ? wifiHost : selectedDiscovered?.IpAddress;

        var usbClient = FindActiveClientByTransport("usb");
        var btClient = FindActiveClientByTransport("bluetooth");
        var wifiClient = FindActiveClientByTransport("wifi");

        var hasAnyActive = scrcpyRunning || AllClients.Any(c => c.State != ConnectionState.Disconnected);
        DisconnectAllButton.Visibility = hasAnyActive ? Visibility.Visible : Visibility.Collapsed;
        DisconnectAllButton.IsEnabled = hasAnyActive;

        // Dual-channel parallel badge (shown when Mic & Playback use different transport channels)
        var micChannelGroup = micTransportEffective.ToLowerInvariant();
        var pbChannelGroup = pbTransportEffective.StartsWith("usb", StringComparison.OrdinalIgnoreCase)
            ? "usb"
            : pbTransportEffective.ToLowerInvariant();
        var isDualParallel = !string.Equals(micChannelGroup, pbChannelGroup, StringComparison.OrdinalIgnoreCase);
        if (isDualParallel)
        {
            var bothRunning = micOwner is not null && (scrcpyRunning || pbOwner is not null);
            StylePill(CurrentDualChannelBadge, CurrentDualChannelText, "双通道并行", bothRunning ? green : blue);
            CurrentDualChannelBadge.Visibility = Visibility.Visible;
        }
        else
        {
            CurrentDualChannelBadge.Visibility = Visibility.Collapsed;
        }

        // Top Summary Card - Mic slot
        if (micOwner is not null)
        {
            var ms = micOwner.CurrentStats;
            var channelName = FormatTransportLong(ms.TransportMode);
            var devName = !string.IsNullOrWhiteSpace(ms.RemoteDeviceName)
                ? ms.RemoteDeviceName
                : (ms.TransportMode == "bluetooth" ? btDeviceName : ms.TransportMode == "wifi" ? wifiEffectiveIp : usbDeviceName);
            var devPart = string.IsNullOrWhiteSpace(devName) ? "" : $" · {devName}";

            if (ms.State == ConnectionState.Connecting)
            {
                CurrentMicDot.Fill = new SolidColorBrush(amber);
                CurrentMicSummaryText.Text = $"{channelName}{devPart} · 连接中…";
            }
            else if (effectiveMicMuted)
            {
                CurrentMicDot.Fill = new SolidColorBrush(amber);
                CurrentMicSummaryText.Text = $"{channelName}{devPart} · 已静音";
            }
            else
            {
                var rttPart = ms.HasRttSample ? $" · {ms.RttMs:F0}ms" : " · 运行中";
                CurrentMicDot.Fill = new SolidColorBrush(green);
                CurrentMicSummaryText.Text = $"{channelName}{devPart}{rttPart}";
            }
        }
        else
        {
            CurrentMicDot.Fill = new SolidColorBrush(slate);
            CurrentMicSummaryText.Text = $"未开启 · 预设 {FormatTransportLong(SelectedMicTransportMode)}";
        }

        // Top Summary Card - Playback slot
        if (scrcpyRunning)
        {
            var devPart = string.IsNullOrWhiteSpace(usbDeviceName) ? "" : $" · {usbDeviceName}";
            CurrentPlaybackDot.Fill = new SolidColorBrush(green);
            CurrentPlaybackSummaryText.Text = $"USB 独占{devPart} · 播放中";
        }
        else if (pbOwner is not null)
        {
            var ps = pbOwner.CurrentStats;
            var pbModeLabel = ps.TransportMode == "usb" ? "USB 内录" : FormatTransportLong(ps.TransportMode);
            var devName = !string.IsNullOrWhiteSpace(ps.RemoteDeviceName)
                ? ps.RemoteDeviceName
                : (ps.TransportMode == "bluetooth" ? btDeviceName : ps.TransportMode == "wifi" ? wifiEffectiveIp : usbDeviceName);
            var devPart = string.IsNullOrWhiteSpace(devName) ? "" : $" · {devName}";

            if (ps.State == ConnectionState.Connecting)
            {
                CurrentPlaybackDot.Fill = new SolidColorBrush(amber);
                CurrentPlaybackSummaryText.Text = $"{pbModeLabel}{devPart} · 连接中…";
            }
            else
            {
                var statePart = ps.HasRttSample ? $" · {ps.RttMs:F0}ms" : (ps.PlaybackStreaming ? " · 播放中" : " · 已连接");
                CurrentPlaybackDot.Fill = new SolidColorBrush(green);
                CurrentPlaybackSummaryText.Text = $"{pbModeLabel}{devPart}{statePart}";
            }
        }
        else
        {
            CurrentPlaybackDot.Fill = new SolidColorBrush(slate);
            CurrentPlaybackSummaryText.Text = $"未开启 · 预设 {FormatPlaybackModeLong(SelectedPlaybackTransportMode)}";
        }

        // Card 1 Status Pill: USB
        if (usbClient is not null && usbClient.State is ConnectionState.Connected or ConnectionState.Streaming)
        {
            var dev = usbClient.CurrentStats.RemoteDeviceName ?? usbDeviceName ?? "USB 手机";
            StylePill(UsbStatusPill, UsbStatusPillText, $"● 已连接 · {dev}", green);
        }
        else if (scrcpyRunning)
        {
            var dev = usbDeviceName ?? "USB 手机";
            StylePill(UsbStatusPill, UsbStatusPillText, $"● 已连接 · {dev}", green);
        }
        else if (snap.StatusCode == "ready" && usbDevice is not null)
        {
            StylePill(UsbStatusPill, UsbStatusPillText, $"● 已就绪 · {usbDeviceName}", green);
        }
        else if (snap.StatusCode == "unauthorized")
        {
            StylePill(UsbStatusPill, UsbStatusPillText, "● 待授权 · 请在手机点允许", amber);
        }
        else
        {
            StylePill(UsbStatusPill, UsbStatusPillText, "未插线", slate);
        }

        // Card 2 Status Pill & Live Progress Strip: Bluetooth
        var btProbeMatchesSelected = selectedBt is not null
            && _btProbeResult is not null
            && string.Equals(_btProbeResult.DeviceId, selectedBt.DeviceId, StringComparison.OrdinalIgnoreCase);

        if (btClient is not null)
        {
            var bs = btClient.CurrentStats;
            var dev = bs.RemoteDeviceName ?? btDeviceName ?? "蓝牙手机";
            if (bs.State == ConnectionState.Connecting)
            {
                var elapsed = FormatConnectingElapsed(bs);
                StylePill(BtPreviewPill, BtPreviewPillText, $"● 连接中{elapsed}", amber);
                BtCardProgressBar.Visibility = Visibility.Visible;
                BtCardLiveStatusText.Text = bs.StatusDetail;
                if (!string.IsNullOrWhiteSpace(bs.LastError))
                {
                    BtCardLiveStatusText.Foreground = new SolidColorBrush(amber);
                }
                else
                {
                    BtCardLiveStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
                }
            }
            else
            {
                var rttSuffix = bs.HasRttSample ? $" · {bs.RttMs:F0}ms" : "";
                StylePill(BtPreviewPill, BtPreviewPillText, $"● 已连接 · {dev}{rttSuffix}", green);
                BtCardProgressBar.Visibility = Visibility.Collapsed;
                BtCardLiveStatusText.Foreground = new SolidColorBrush(green);
                BtCardLiveStatusText.Text = $"✓ 已连接「{dev}」{(bs.HasRttSample ? $" · 延迟 {bs.RttMs:F0}ms" : " · 蓝牙通道活跃")}";
            }
        }
        else if (_btProbingNow)
        {
            StylePill(BtPreviewPill, BtPreviewPillText, "● 检测服务中…", amber);
            BtCardProgressBar.Visibility = Visibility.Visible;
            BtCardLiveStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            BtCardLiveStatusText.Text = $"正在扫描「{btDeviceName ?? "所选手机"}」实时蓝牙通道（刷新 SDP）…";
        }
        else if (selectedBt is not null)
        {
            BtCardProgressBar.Visibility = Visibility.Collapsed;
            var preview = _btLinkPreview;
            if (btProbeMatchesSelected)
            {
                var pr = _btProbeResult!;
                if (pr.ServiceOnline)
                {
                    var chTag = pr.Channel > 0 ? $" #{pr.Channel}" : "";
                    StylePill(BtPreviewPill, BtPreviewPillText, $"● 服务在线{chTag}", green);
                    BtCardLiveStatusText.Foreground = new SolidColorBrush(green);
                    BtCardLiveStatusText.Text = pr.Message;
                }
                else
                {
                    StylePill(BtPreviewPill, BtPreviewPillText, pr.DeviceReachable ? "● 手机未启服务" : "● 蓝牙未连通", amber);
                    BtCardLiveStatusText.Foreground = new SolidColorBrush(amber);
                    BtCardLiveStatusText.Text = pr.Message;
                }
            }
            else if (preview is not null && string.Equals(preview.DeviceId, selectedBt.DeviceId, StringComparison.OrdinalIgnoreCase))
            {
                if (preview.IsConnected)
                {
                    StylePill(BtPreviewPill, BtPreviewPillText, $"● 已连接 · {selectedBt.Name}", blue);
                }
                else if (preview.IsPaired)
                {
                    StylePill(BtPreviewPill, BtPreviewPillText, "已配对 · 待命", slate);
                }
                else
                {
                    StylePill(BtPreviewPill, BtPreviewPillText, "未配对", amber);
                }
                BtCardLiveStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorTertiaryBrush");
                BtCardLiveStatusText.Text = $"已选中「{selectedBt.Name}」· 点右侧刷新键可立即核验手机蓝牙服务";
            }
            else
            {
                StylePill(BtPreviewPill, BtPreviewPillText, "已配对 · 待命", slate);
                BtCardLiveStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorTertiaryBrush");
                BtCardLiveStatusText.Text = $"已选中「{selectedBt.Name}」· 点右侧刷新键可立即核验手机蓝牙服务";
            }
        }
        else
        {
            StylePill(BtPreviewPill, BtPreviewPillText, "未配对", slate);
            BtCardProgressBar.Visibility = Visibility.Collapsed;
            BtCardLiveStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorTertiaryBrush");
            BtCardLiveStatusText.Text = "暂无已配对手机，点「配对手机」扫描附近手机";
        }

        // Active Bluetooth Connect / Cancel / Disconnect button state
        if (btClient is not null)
        {
            BtConnectToggleButton.IsEnabled = true;
            if (btClient.State == ConnectionState.Connecting)
            {
                BtConnectToggleButton.Appearance = ControlAppearance.Danger;
                BtConnectToggleButton.Icon = new SymbolIcon(SymbolRegular.Dismiss16);
                BtConnectToggleButton.Content = "取消连接";
            }
            else
            {
                BtConnectToggleButton.Appearance = ControlAppearance.Secondary;
                BtConnectToggleButton.Icon = new SymbolIcon(SymbolRegular.PlugDisconnected16);
                BtConnectToggleButton.Content = "断开蓝牙";
            }
        }
        else if (selectedBt is not null)
        {
            BtConnectToggleButton.IsEnabled = true;
            BtConnectToggleButton.Appearance = ControlAppearance.Primary;
            BtConnectToggleButton.Icon = new SymbolIcon(SymbolRegular.PlugConnected20);
            BtConnectToggleButton.Content = "连接蓝牙";
        }
        else
        {
            BtConnectToggleButton.IsEnabled = false;
            BtConnectToggleButton.Appearance = ControlAppearance.Secondary;
            BtConnectToggleButton.Icon = new SymbolIcon(SymbolRegular.Bluetooth20);
            BtConnectToggleButton.Content = "请先配对手机";
        }

        // Card 3 Status Pill & Placeholder: WiFi LAN
        if (wifiClient is not null)
        {
            var ws = wifiClient.CurrentStats;
            var label = !string.IsNullOrWhiteSpace(wifiEffectiveIp)
                ? wifiEffectiveIp
                : (!string.IsNullOrWhiteSpace(ws.RemoteDeviceName) ? ws.RemoteDeviceName : "局域网手机");
            if (ws.State == ConnectionState.Connecting)
            {
                StylePill(WifiStatusPill, WifiStatusPillText, $"● 连接中 · {label}", amber);
            }
            else
            {
                var rttSuffix = ws.HasRttSample ? $" · {ws.RttMs:F0}ms" : "";
                StylePill(WifiStatusPill, WifiStatusPillText, $"● 已连接 · {label}{rttSuffix}", green);
            }
        }
        else if (discoveredPhones.Count > 0)
        {
            var ipLabel = selectedDiscovered?.IpAddress ?? discoveredPhones[0].IpAddress;
            StylePill(WifiStatusPill, WifiStatusPillText, $"● 发现手机 · {ipLabel}", blue);
        }
        else if (!string.IsNullOrWhiteSpace(wifiHost))
        {
            StylePill(WifiStatusPill, WifiStatusPillText, $"● 已填 IP · {wifiHost}", slate);
        }
        else
        {
            StylePill(WifiStatusPill, WifiStatusPillText, "等待同网段手机", slate);
        }

        if (discoveredPhones.Count == 0)
        {
            DiscoveredPhonesPlaceholder.Text = !string.IsNullOrWhiteSpace(wifiHost)
                ? $"目标 IP：{wifiHost}"
                : "等待同网段手机自动发现";
        }

        // Switch Buttons State (directly highlights which card is assigned to Mic / Playback)
        static void StyleSwitchBtn(Wpf.Ui.Controls.Button btn, bool active, string activeLabel, string idleLabel, string tooltip)
        {
            btn.Appearance = active ? ControlAppearance.Primary : ControlAppearance.Secondary;
            btn.Content = active ? activeLabel : idleLabel;
            btn.ToolTip = tooltip;
        }

        var usbMicSelected = micChannelGroup == "usb";
        var btMicSelected = micChannelGroup == "bluetooth";
        var wifiMicSelected = micChannelGroup == "wifi";

        var usbPbSelected = pbChannelGroup == "usb";
        var btPbSelected = pbChannelGroup == "bluetooth";
        var wifiPbSelected = pbChannelGroup == "wifi";

        StyleSwitchBtn(
            UsbUseMicButton,
            usbMicSelected,
            "✓ 手机麦",
            "用于手机麦",
            usbMicSelected ? "手机麦当前已设为 USB 有线通道" : "仅将手机麦切换为 USB 有线（不影响手机声）");
        StyleSwitchBtn(
            UsbUsePlaybackButton,
            usbPbSelected,
            "✓ 手机声",
            "用于手机声",
            usbPbSelected
                ? $"手机声当前已设为 {FormatPlaybackModeLong(pbTransportEffective)}（高级选项可切换独占/内录）"
                : "仅将手机声切换为 USB 独占（不影响手机麦；如需 USB 内录可在主控台或高级选项改选）");

        StyleSwitchBtn(
            BtUseMicButton,
            btMicSelected,
            "✓ 手机麦",
            "用于手机麦",
            btMicSelected ? "手机麦当前已设为蓝牙无线通道" : "仅将手机麦切换为蓝牙无线（不影响手机声）");
        StyleSwitchBtn(
            BtUsePlaybackButton,
            btPbSelected,
            "✓ 手机声",
            "用于手机声",
            btPbSelected ? "手机声当前已设为蓝牙无线通道" : "仅将手机声切换为蓝牙无线（不影响手机麦）");

        StyleSwitchBtn(
            WifiUseMicButton,
            wifiMicSelected,
            "✓ 手机麦",
            "用于手机麦",
            wifiMicSelected ? "手机麦当前已设为局域网 WiFi 通道" : "仅将手机麦切换为局域网 WiFi（不影响手机声）");
        StyleSwitchBtn(
            WifiUsePlaybackButton,
            wifiPbSelected,
            "✓ 手机声",
            "用于手机声",
            wifiPbSelected ? "手机声当前已设为局域网 WiFi 通道" : "仅将手机声切换为局域网 WiFi（不影响手机麦）");
    }

    private void UpdateChannelOverviewCards(
        BridgeClient? micOwner,
        BridgeClient? pbOwner,
        bool scrcpyRunning,
        System.Windows.Media.Color green,
        System.Windows.Media.Color amber,
        System.Windows.Media.Color blue,
        System.Windows.Media.Color slate)
    {
        static string ResolveUsageTag(bool usesMic, bool usesPb) => (usesMic, usesPb) switch
        {
            (true, true) => "麦 + 声",
            (true, false) => "手机麦",
            (false, true) => "手机声",
            _ => "预览"
        };

        void ApplyUsageBadge(Border badge, System.Windows.Controls.TextBlock text, bool usesMic, bool usesPb)
        {
            var tag = ResolveUsageTag(usesMic, usesPb);
            if (usesMic || usesPb)
            {
                StylePill(badge, text, tag, usesMic && usesPb ? green : blue);
            }
            else
            {
                StylePill(badge, text, tag, slate);
            }
        }

        // --- USB Overview Card ---
        var usbMic = micOwner?.TransportMode == "usb";
        var usbPb = scrcpyRunning || pbOwner?.TransportMode == "usb";
        var usbClient = FindActiveClientByTransport("usb");
        var snap = _adb.Snapshot;
        var usbDevice = snap.Devices.FirstOrDefault(d => d.Serial == snap.ActiveSerial) ?? snap.Devices.FirstOrDefault();

        ApplyUsageBadge(OverviewUsbUsageBadge, OverviewUsbUsageText, usbMic, usbPb);
        if (usbClient is not null && usbClient.State is ConnectionState.Connected or ConnectionState.Streaming)
        {
            var us = usbClient.CurrentStats;
            var (qText, qCol) = FormatRttQuality(us.RttMs, us.HasRttSample);
            OverviewUsbDot.Fill = new SolidColorBrush(qCol);
            OverviewUsbTitleText.Text = us.RemoteDeviceName ?? usbDevice?.Model ?? "USB 手机已连接";
            OverviewUsbSubText.Text = scrcpyRunning ? $"已连接 · RTT {qText} · 独占活跃" : $"已连接 · RTT {qText}";
        }
        else if (scrcpyRunning)
        {
            OverviewUsbDot.Fill = new SolidColorBrush(green);
            OverviewUsbTitleText.Text = usbDevice is not null ? $"{usbDevice.Model} (USB 独占)" : "USB 独占活跃";
            OverviewUsbSubText.Text = "手机外放已静音 · Raw PCM 传输中";
        }
        else if (snap.StatusCode == "ready" && usbDevice is not null)
        {
            OverviewUsbDot.Fill = new SolidColorBrush(green);
            OverviewUsbTitleText.Text = $"{(string.IsNullOrWhiteSpace(usbDevice.Model) ? usbDevice.Serial : usbDevice.Model)} 已就绪";
            OverviewUsbSubText.Text = "支持 USB 独占手机声与低延迟手机麦";
        }
        else if (snap.StatusCode == "unauthorized")
        {
            OverviewUsbDot.Fill = new SolidColorBrush(amber);
            OverviewUsbTitleText.Text = "USB 未授权";
            OverviewUsbSubText.Text = "请在手机屏幕点「允许 USB 调试」";
        }
        else
        {
            OverviewUsbDot.Fill = new SolidColorBrush(slate);
            OverviewUsbTitleText.Text = "未插线";
            OverviewUsbSubText.Text = "插上 USB 数据线即可自动识别";
        }

        // --- Bluetooth Overview Card ---
        var btMic = micOwner?.TransportMode == "bluetooth";
        var btPb = pbOwner?.TransportMode == "bluetooth";
        var btClient = FindActiveClientByTransport("bluetooth");
        var selectedBt = BluetoothDeviceCombo.SelectedItem as BluetoothDeviceItem;
        var btDisplayName = selectedBt?.Name
            ?? (!string.IsNullOrWhiteSpace(_btLinkPreview?.DeviceName) ? _btLinkPreview!.DeviceName : null);
        var btProbeHit = selectedBt is not null
            && _btProbeResult is not null
            && string.Equals(_btProbeResult.DeviceId, selectedBt.DeviceId, StringComparison.OrdinalIgnoreCase)
            ? _btProbeResult
            : null;

        ApplyUsageBadge(OverviewBtUsageBadge, OverviewBtUsageText, btMic, btPb);
        if (btClient is not null)
        {
            var bs = btClient.CurrentStats;
            OverviewBtConnectButton.Visibility = Visibility.Visible;
            if (bs.State == ConnectionState.Connecting)
            {
                var elapsed = FormatConnectingElapsed(bs);
                OverviewBtDot.Fill = new SolidColorBrush(amber);
                OverviewBtTitleText.Text = $"{btDisplayName ?? "蓝牙手机"} · 连接中{elapsed}";
                OverviewBtSubText.Text = bs.StatusDetail;
                OverviewBtProgressBar.Visibility = Visibility.Visible;
                OverviewBtConnectButton.Appearance = ControlAppearance.Danger;
                OverviewBtConnectButton.Content = "取消";
            }
            else
            {
                var (qText, qCol) = FormatRttQuality(bs.RttMs, bs.HasRttSample);
                var streaming = bs.MicStreaming || bs.PlaybackStreaming;
                OverviewBtDot.Fill = new SolidColorBrush(qCol);
                OverviewBtTitleText.Text = bs.RemoteDeviceName ?? btDisplayName ?? "蓝牙手机";
                OverviewBtSubText.Text = streaming
                    ? $"已连接 · 音频活跃 · RTT {qText}"
                    : $"已连接 · 通道就绪 · RTT {qText}";
                OverviewBtProgressBar.Visibility = Visibility.Collapsed;
                OverviewBtConnectButton.Appearance = ControlAppearance.Secondary;
                OverviewBtConnectButton.Content = "断开";
            }
        }
        else if (_btProbingNow)
        {
            OverviewBtDot.Fill = new SolidColorBrush(amber);
            OverviewBtTitleText.Text = btDisplayName ?? "蓝牙手机";
            OverviewBtSubText.Text = "正在检测手机互联蓝牙服务…";
            OverviewBtProgressBar.Visibility = Visibility.Visible;
            OverviewBtConnectButton.Visibility = Visibility.Visible;
            OverviewBtConnectButton.Appearance = ControlAppearance.Primary;
            OverviewBtConnectButton.Content = "连接";
        }
        else if (selectedBt is not null)
        {
            OverviewBtProgressBar.Visibility = Visibility.Collapsed;
            OverviewBtTitleText.Text = selectedBt.Name;
            OverviewBtConnectButton.Visibility = Visibility.Visible;
            OverviewBtConnectButton.Appearance = ControlAppearance.Primary;
            OverviewBtConnectButton.Content = "连接";
            var preview = _btLinkPreview;
            if (btProbeHit is not null)
            {
                if (btProbeHit.ServiceOnline)
                {
                    var chTag = btProbeHit.Channel > 0 ? $" (通道 #{btProbeHit.Channel})" : "";
                    OverviewBtDot.Fill = new SolidColorBrush(green);
                    OverviewBtSubText.Text = $"蓝牙服务在线{chTag} · 可直接开启";
                }
                else if (btProbeHit.DeviceReachable)
                {
                    OverviewBtDot.Fill = new SolidColorBrush(amber);
                    OverviewBtSubText.Text = "手机在线 · 请打开手机 App 点「启动服务」";
                }
                else
                {
                    OverviewBtDot.Fill = new SolidColorBrush(amber);
                    OverviewBtSubText.Text = "蓝牙未连通 · 点击进入设备页核验或重配";
                }
            }
            else if (preview is not null && string.Equals(preview.DeviceId, selectedBt.DeviceId, StringComparison.OrdinalIgnoreCase))
            {
                if (preview.IsConnected)
                {
                    OverviewBtDot.Fill = new SolidColorBrush(blue);
                    OverviewBtSubText.Text = "已连接 · 待命（可随时在下方开启）";
                }
                else if (preview.IsPaired)
                {
                    OverviewBtDot.Fill = new SolidColorBrush(slate);
                    OverviewBtSubText.Text = "已配对 · 待命（点击管理/检测服务）";
                }
                else
                {
                    OverviewBtDot.Fill = new SolidColorBrush(amber);
                    OverviewBtSubText.Text = "未配对 · 点击扫描附近手机配对";
                }
            }
            else
            {
                OverviewBtDot.Fill = new SolidColorBrush(slate);
                OverviewBtSubText.Text = "已配对 · 检测链路状态…";
            }
        }
        else
        {
            OverviewBtProgressBar.Visibility = Visibility.Collapsed;
            OverviewBtConnectButton.Visibility = Visibility.Collapsed;
            OverviewBtDot.Fill = new SolidColorBrush(slate);
            OverviewBtTitleText.Text = "未配对蓝牙手机";
            OverviewBtSubText.Text = "点击进入「设备与连接」扫码配对";
        }

        // --- WiFi LAN Overview Card ---
        var wifiMic = micOwner?.TransportMode == "wifi";
        var wifiPb = pbOwner?.TransportMode == "wifi";
        var wifiClient = FindActiveClientByTransport("wifi");
        var wifiHost = WifiHostBox.Text.Trim();
        var discoveredCount = _lanDiscovery.Phones.Count;

        ApplyUsageBadge(OverviewWifiUsageBadge, OverviewWifiUsageText, wifiMic, wifiPb);
        if (wifiClient is not null)
        {
            var ws = wifiClient.CurrentStats;
            if (ws.State == ConnectionState.Connecting)
            {
                OverviewWifiDot.Fill = new SolidColorBrush(amber);
                OverviewWifiTitleText.Text = string.IsNullOrWhiteSpace(wifiHost) ? "局域网连接中…" : wifiHost;
                OverviewWifiSubText.Text = "正在连接局域网手机…";
            }
            else
            {
                var (qText, qCol) = FormatRttQuality(ws.RttMs, ws.HasRttSample);
                OverviewWifiDot.Fill = new SolidColorBrush(qCol);
                OverviewWifiTitleText.Text = !string.IsNullOrWhiteSpace(ws.RemoteDeviceName)
                    ? $"{ws.RemoteDeviceName} ({wifiHost})"
                    : (string.IsNullOrWhiteSpace(wifiHost) ? "局域网已连接" : wifiHost);
                OverviewWifiSubText.Text = $"已连接 · RTT {qText}";
            }
        }
        else if (discoveredCount > 0)
        {
            var first = _lanDiscovery.Phones[0];
            OverviewWifiDot.Fill = new SolidColorBrush(blue);
            OverviewWifiTitleText.Text = string.IsNullOrWhiteSpace(wifiHost) ? first.IpAddress : wifiHost;
            OverviewWifiSubText.Text = $"同网段发现 {discoveredCount} 台在线 ({first.DeviceName})";
        }
        else if (!string.IsNullOrWhiteSpace(wifiHost))
        {
            OverviewWifiDot.Fill = new SolidColorBrush(slate);
            OverviewWifiTitleText.Text = wifiHost;
            OverviewWifiSubText.Text = "已记住目标 IP · 点击可探测连通性";
        }
        else
        {
            OverviewWifiDot.Fill = new SolidColorBrush(slate);
            OverviewWifiTitleText.Text = "等待发现";
            OverviewWifiSubText.Text = "电脑与手机同网段将自动发现";
        }
    }

    #endregion

    #region Meters & External Callbacks (Hotkeys / Tray / Lifecycle)

    private static string FormatConnectingElapsed(BridgeStats stats)
    {
        if (stats.State != ConnectionState.Connecting || !stats.ConnectingSinceUtc.HasValue)
        {
            return "";
        }
        var secs = Math.Max(1, (int)(DateTime.UtcNow - stats.ConnectingSinceUtc.Value).TotalSeconds);
        return $" {secs}s";
    }

    private void MeterTimer_Tick(object? sender, EventArgs e)
    {
        var rmsDb = _audio.IsRunning ? _audio.CurrentRmsDb : -60f;
        var norm = Math.Clamp((rmsDb + 60f) / 60f, 0f, 1f);
        var maxWidth = Math.Max(0, MeterTrack.ActualWidth - 2);
        MeterFill.Width = maxWidth * norm;
        MeterDbText.Text = rmsDb <= -59.5f ? "-∞ dB" : $"{rmsDb:F1} dB";

        var spkMaxWidth = Math.Max(0, SpeakerMeterTrack.ActualWidth - 2);
        if (_scrcpyAudio.IsRunning)
        {
            if ((++_scrcpyMeterTick & 1) == 0)
            {
                _scrcpyPeakLevel = _scrcpyAudio.PollPeakLevelAndSyncVolume();
            }
            var visualNorm = Math.Clamp(MathF.Sqrt(_scrcpyPeakLevel), 0f, 1f);
            SpeakerMeterFill.Width = spkMaxWidth * visualNorm;
        }
        else
        {
            _scrcpyPeakLevel = 0f;
            var spkDb = _speakerAudio.IsRunning ? _speakerAudio.CurrentRmsDb : -60f;
            var spkNorm = Math.Clamp((spkDb + 60f) / 60f, 0f, 1f);
            SpeakerMeterFill.Width = spkMaxWidth * spkNorm;
        }

        // Tick elapsed connection timer every 1s (25 * 40ms) so users clearly see active Bluetooth connecting progress
        if (++_connectingTickCounter >= 25)
        {
            _connectingTickCounter = 0;
            if (AllClients.Any(c => c.State == ConnectionState.Connecting))
            {
                RefreshAllStatusUi();
            }
        }
    }

    public void ToggleMuteFromOutside()
    {
        _pcMuted = !_pcMuted;
        SyncDspParameters();
        UpdateMuteUi();
    }

    public void SetHotkeyInfo(string summary, string micKeyLabel, string playbackKeyLabel, string windowKeyLabel = "Ctrl+Alt+P")
    {
        _quickMicKeyLabel = micKeyLabel;
        _playbackKeyLabel = playbackKeyLabel;
        _windowKeyLabel = windowKeyLabel;
        HotkeyHintText.Text = $"{_quickMicKeyLabel} 麦 · {_playbackKeyLabel} 声 · {_windowKeyLabel} 窗口";
    }

    public void SetAutoStartFromOutside(bool enabled)
    {
        var ok = AutoStartService.SetEnabled(enabled);
        var actual = AutoStartService.IsEnabled();
        var prev = _initializing;
        _initializing = true;
        try
        {
            AutoStartCheck.IsChecked = actual;
        }
        finally
        {
            _initializing = prev;
        }
        _tray.SyncAutoStartChecked(actual);
        SetFooterLog(ok
            ? (actual ? $"已开启「开机静默驻留托盘」：开机后随时按 {_quickMicKeyLabel} 一键开麦。" : "已关闭开机自动启动。")
            : "修改开机自启设置失败。");
    }

    public async Task QuickToggleMicFromHotkeyAsync()
    {
        try
        {
            if (GetClientOwningMic() is not null)
            {
                await StopMicAsync();
                SetFooterLog($"快捷键 {_quickMicKeyLabel}：已关闭手机麦克风。");
                _tray.ShowBalloon("手机互联 · 手机麦已关闭", $"再次按 {_quickMicKeyLabel} 可一键重新开启。");
                return;
            }

            var mode = SelectedMicTransportMode;
            SetFooterLog($"快捷键 {_quickMicKeyLabel}：正在通过「{FormatTransportShort(mode)}」开启手机麦…");
            _tray.ShowBalloon("手机互联 · 一键开麦中", $"正在通过「{FormatTransportShort(mode)}」连接并开启虚拟麦克风…");

            var (ok, msg) = await StartMicOnSelectedChannelAsync(autoLaunchUsbApp: mode == "usb");
            SetFooterLog(msg);
            if (!ok)
            {
                _tray.ShowBalloon("手机互联 · 开启手机麦失败", msg, System.Windows.Forms.ToolTipIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            SetFooterLog($"快捷键切换手机麦异常：{ex.Message}");
        }
    }

    public async Task TogglePlaybackFromOutsideAsync()
    {
        try
        {
            if (_scrcpyAudio.IsRunning || GetClientOwningPlayback() is not null)
            {
                await StopPlaybackAsync();
                SetFooterLog($"快捷键 {_playbackKeyLabel}：已关闭手机声。");
                _tray.ShowBalloon("手机互联 · 手机声已关闭", "已停止将手机声音播到电脑。");
                return;
            }

            var pbMode = SelectedPlaybackTransportMode;
            var (ok, msg) = await StartPlaybackOnSelectedChannelAsync();
            SetFooterLog(msg);
            _tray.ShowBalloon(
                ok ? $"手机互联 · 手机声已开启 ({FormatPlaybackModeShort(pbMode)})" : "手机互联 · 开启手机声失败",
                msg,
                ok ? System.Windows.Forms.ToolTipIcon.Info : System.Windows.Forms.ToolTipIcon.Warning);
        }
        catch (Exception ex)
        {
            SetFooterLog($"快捷键切换手机声异常：{ex.Message}");
        }
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (!_initializing)
        {
            if (OutputDeviceCombo?.SelectedItem is AudioDeviceInfo selected)
            {
                UpdateVirtualMicCallout(selected);
            }
            if (FindActiveClientByTransport("bluetooth") is null)
            {
                _ = RefreshBluetoothPreviewAsync();
            }
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _meterTimer.Stop();
        _btPreviewTimer.Stop();
        try { _btProbeCts?.Cancel(); } catch { }
        _btProbeCts?.Dispose();
        try { _vbCableInstallCts?.Cancel(); } catch { }
        _vbCableInstallCts?.Dispose();
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e)
    {
        ((App)System.Windows.Application.Current).ExitCompletely();
    }

    #endregion
}
