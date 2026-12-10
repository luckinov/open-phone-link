using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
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
    private readonly BridgeClient _client;
    private readonly TrayManager _tray;
    private readonly DispatcherTimer _meterTimer;

    private bool _initializing = true;
    private bool _allowClose;
    private bool _pcMuted;
    private bool _speakerMuted;
    private bool _systemThemeWatching;
    private int _scrcpyMeterTick;
    private float _scrcpyPeakLevel;
    private List<AudioDeviceInfo> _audioDevices = new();
    private List<BluetoothDeviceItem> _bluetoothDevices = new();
    private DateTime _lastBluetoothRefreshUtc = DateTime.MinValue;
    private string? _handoffPhoneIp;

    public MainWindow(
        SettingsService settings,
        AdbService adb,
        LanDiscoveryService lanDiscovery,
        AudioOutputEngine audio,
        AudioOutputEngine speakerAudio,
        ScrcpyAudioService scrcpyAudio,
        BridgeClient client,
        TrayManager tray)
    {
        InitializeComponent();

        _settings = settings;
        _adb = adb;
        _lanDiscovery = lanDiscovery;
        _audio = audio;
        _speakerAudio = speakerAudio;
        _scrcpyAudio = scrcpyAudio;
        _client = client;
        _tray = tray;

        Loaded += (_, _) => ApplyThemeMode(_settings.Current.ThemeMode);

        _adb.StateChanged += snap => Dispatcher.BeginInvoke(() => ApplyAdbSnapshot(snap));
        _lanDiscovery.PhonesChanged += phones => Dispatcher.BeginInvoke(() => ApplyDiscoveredPhones(phones));
        _client.StatsUpdated += stats => Dispatcher.BeginInvoke(() => ApplyBridgeStats(stats));
        _client.LogMessage += msg => Dispatcher.BeginInvoke(() => FooterLogText.Text = $"[{DateTime.Now:HH:mm:ss}] {msg}");
        _scrcpyAudio.StateChanged += (_, _) => Dispatcher.BeginInvoke(() => ApplyBridgeStats(_client.CurrentStats));
        _scrcpyAudio.LogMessage += msg => Dispatcher.BeginInvoke(() => FooterLogText.Text = $"[{DateTime.Now:HH:mm:ss}] {msg}");

        LoadSettingsIntoUi();
        RefreshAudioDevices(preferVirtualUpgrade: true);
        _ = RefreshBluetoothDevicesAsync();
        ApplyAdbSnapshot(_adb.Snapshot);
        ApplyDiscoveredPhones(_lanDiscovery.Phones);
        ApplyBridgeStats(_client.CurrentStats);

        _initializing = false;

        _meterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _meterTimer.Tick += MeterTimer_Tick;
        _meterTimer.Start();
    }

    public void AllowClose() => _allowClose = true;

    public void ToggleMuteFromOutside()
    {
        _pcMuted = !_pcMuted;
        SyncDspParameters();
        UpdateMuteUi();
    }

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

    private void LoadSettingsIntoUi()
    {
        var s = _settings.Current;

        if (string.Equals(s.TransportMode, "bluetooth", StringComparison.OrdinalIgnoreCase))
        {
            BtModeRadio.IsChecked = true;
            SetTransportPanels("bluetooth");
        }
        else if (string.Equals(s.TransportMode, "wifi", StringComparison.OrdinalIgnoreCase))
        {
            WifiModeRadio.IsChecked = true;
            SetTransportPanels("wifi");
        }
        else
        {
            UsbModeRadio.IsChecked = true;
            SetTransportPanels("usb");
        }

        WifiHostBox.Text = s.WifiHost;
        WifiPortBox.Text = (s.WifiPort > 0 ? s.WifiPort : BridgeConstants.DefaultTcpPort).ToString();
        AutoReconnectCheck.IsChecked = s.AutoReconnect;
        AutoStartCheck.IsChecked = AutoStartService.IsEnabled();

        SelectComboByTag(SampleRateCombo, s.SampleRate.ToString(), fallbackIndex: 0);
        SelectComboByTag(AudioSourceCombo, s.AudioSource, fallbackIndex: 0);
        SelectComboByTag(LatencyProfileCombo, s.LatencyProfile, fallbackIndex: 1);
        SelectComboByTag(SpeakerMixModeCombo, s.SpeakerMixMode, fallbackIndex: 0);
        // Auto-align playback engine with active transport mode so 手机声 always follows USB / WiFi / Bluetooth
        var effectiveEngine = string.Equals(s.TransportMode, "usb", StringComparison.OrdinalIgnoreCase)
            ? "scrcpy"
            : "app";
        s.PlaybackEngine = effectiveEngine;
        SelectComboByTag(PlaybackEngineCombo, effectiveEngine, fallbackIndex: 0);
        BypassPhoneEffectsCheck.IsChecked = s.PhoneBypassEffects;
        UpdatePlaybackEngineUi();

        GainSlider.Value = Math.Clamp(Math.Round(s.Gain * 100), 0, 300);
        NoiseGateSlider.Value = Math.Clamp(s.NoiseGateDb, -60, -20);
        LatencySlider.Value = Math.Clamp(s.TargetLatencyMs, 15, 160);
        SpeakerVolumeSlider.Value = Math.Clamp(Math.Round(s.SpeakerVolume * 100), 0, 200);

        SyncDspParameters();
        SyncSpeakerParameters();
        UpdateMuteUi();
    }

    private void SetTransportPanels(string mode)
    {
        if (UsbPanel is null || WifiPanel is null || BluetoothPanel is null) return;
        UsbPanel.Visibility = mode == "usb" ? Visibility.Visible : Visibility.Collapsed;
        WifiPanel.Visibility = mode == "wifi" ? Visibility.Visible : Visibility.Collapsed;
        BluetoothPanel.Visibility = mode == "bluetooth" ? Visibility.Visible : Visibility.Collapsed;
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
            // Never swap ItemsSource while the user has the dropdown open — that closes the menu and resets their click!
            if (BluetoothDeviceCombo.IsDropDownOpen) return;

            var listChanged = latest.Count != _bluetoothDevices.Count
                || !latest.Select(d => $"{d.DeviceId}|{d.Name}")
                    .SequenceEqual(_bluetoothDevices.Select(d => $"{d.DeviceId}|{d.Name}"), StringComparer.OrdinalIgnoreCase);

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
                    ?? _bluetoothDevices.FirstOrDefault();
                if (target is not null)
                {
                    BluetoothDeviceCombo.SelectedItem = target;
                    _settings.Current.BluetoothDeviceId = target.DeviceId;
                }
                BtStatusText.Text = _bluetoothDevices.Count > 0
                    ? $"已发现 {_bluetoothDevices.Count} 台已配对蓝牙设备。选择你的手机并点击连接（蓝牙模式推荐 16000Hz，省带宽低延迟）。"
                    : "未发现已配对蓝牙设备：请先点击「打开蓝牙配对设置」配对手机，再点刷新。";
            }
            finally
            {
                _initializing = prevInit;
            }
        });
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

    private void RefreshAudioDevices(bool preferVirtualUpgrade = false)
    {
        _audioDevices = AudioOutputEngine.EnumerateOutputDevices();

        // Filter virtual mic routing dropdown: when clean 1:1 virtual cables (e.g. VB-CABLE) exist,
        // show only usable virtual mic cables so the dropdown isn't cluttered with monitors / Steam / 16ch endpoints.
        var allVirtuals = _audioDevices.Where(d => d.IsVirtualCable).ToList();
        var cleanVirtuals = allVirtuals
            .Where(d => AudioOutputEngine.CheckVirtualCableFormatMismatch(d.Id) is null)
            .ToList();
        var micTargetList = cleanVirtuals.Count > 0
            ? cleanVirtuals
            : allVirtuals.Count > 0
                ? allVirtuals
                : _audioDevices;

        OutputDeviceCombo.ItemsSource = micTargetList;

        var savedId = _settings.Current.OutputDeviceId;
        var savedDevice = micTargetList.FirstOrDefault(d => d.Id == savedId);
        var bestVirtual = micTargetList.FirstOrDefault(d => d.IsVirtualCable);

        // If previously auto-saved a non-virtual speaker or lower-priority mismatched virtual cable, upgrade to best virtual cable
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

        // Populate physical speaker selectors (exclude ALL virtual & aux endpoints such as CABLE Input/16ch & Steam Speakers/Mic)
        var physicalSpeakers = _audioDevices
            .Where(d => !AudioOutputEngine.IsVirtualOrAuxRenderDevice(d.FriendlyName))
            .OrderBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var speakerList = physicalSpeakers.Count > 0
            ? physicalSpeakers
            : _audioDevices.OrderBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase).ToList();

        SpeakerDeviceCombo.ItemsSource = speakerList;
        TestPlaybackSpeakerCombo.ItemsSource = speakerList;

        var defaultRenderId = AudioOutputEngine.GetDefaultRenderDeviceId();
        var savedSpeaker = speakerList.FirstOrDefault(d => d.Id == _settings.Current.SpeakerDeviceId);
        var selectedSpeaker = (savedSpeaker is not null && !AudioOutputEngine.IsVirtualOrAuxRenderDevice(savedSpeaker.FriendlyName))
            ? savedSpeaker
            : speakerList.FirstOrDefault(d => d.Id == defaultRenderId && !AudioOutputEngine.IsVirtualOrAuxRenderDevice(d.FriendlyName))
                ?? speakerList.FirstOrDefault(d => !AudioOutputEngine.IsVirtualOrAuxRenderDevice(d.FriendlyName))
                ?? speakerList.FirstOrDefault();

        if (selectedSpeaker is not null)
        {
            SpeakerDeviceCombo.SelectedItem = selectedSpeaker;
            TestPlaybackSpeakerCombo.SelectedItem = selectedSpeaker;
            _settings.Current.SpeakerDeviceId = selectedSpeaker.Id;
            _settings.Save();
        }

        UpdateVirtualMicCallout(selected);
    }

    private void UpdateVirtualMicCallout(AudioDeviceInfo? selected)
    {
        var anyVirtual = _audioDevices.Any(d => d.IsVirtualCable);

        var preferredPhysical = (TestPlaybackSpeakerCombo.SelectedItem as AudioDeviceInfo)
            ?? _audioDevices.FirstOrDefault(d => !AudioOutputEngine.IsVirtualOrAuxRenderDevice(d.FriendlyName));

        if (selected is not null && selected.IsVirtualCable && !string.IsNullOrWhiteSpace(selected.PairedCaptureName))
        {
            var defaultRenderId = AudioOutputEngine.GetDefaultRenderDeviceId();
            var defaultIsVirtual = string.Equals(defaultRenderId, selected.Id, StringComparison.OrdinalIgnoreCase);
            var formatMismatch = AudioOutputEngine.CheckVirtualCableFormatMismatch(selected.Id);

            if (defaultIsVirtual)
            {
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
                InstallVbCableButton.Visibility = formatMismatch is not null ? Visibility.Visible : Visibility.Collapsed;
            }
            else if (formatMismatch is not null)
            {
                VirtualCableStatusText.Text = "⚠ Steam 虚拟麦慢速不兼容";
                VirtualCableStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
                PairedMicCard.Visibility = Visibility.Visible;
                PairedMicNameText.Text = selected.PairedCaptureName;
                NonVirtualHintBanner.Visibility = Visibility.Visible;
                NonVirtualHintText.Text = formatMismatch;
                FixDefaultSpeakerButton.Visibility = Visibility.Collapsed;
                InstallVbCableButton.Visibility = Visibility.Visible;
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
            InstallVbCableButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            VirtualCableStatusText.Text = "⚠ 未检测到虚拟声卡";
            VirtualCableStatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
            PairedMicCard.Visibility = Visibility.Collapsed;
            NonVirtualHintBanner.Visibility = Visibility.Visible;
            NonVirtualHintText.Text = "当前系统未检测到可用的虚拟声卡回路。请安装免费的 VB-CABLE（安装后上方选 CABLE Input，会议软件里选 CABLE Output）。";
            FixDefaultSpeakerButton.Visibility = Visibility.Collapsed;
            InstallVbCableButton.Visibility = Visibility.Visible;
        }
    }

    private void ApplyAdbSnapshot(AdbStateSnapshot snap)
    {
        AdbStatusText.Text = snap.StatusMessage;
        AdbStatusText.SetResourceReference(
            System.Windows.Controls.TextBlock.ForegroundProperty,
            snap.StatusCode == "ready" ? "SystemFillColorSuccessBrush" : "TextFillColorSecondaryBrush");

        AdbDeviceCombo.ItemsSource = snap.Devices;
        var active = snap.Devices.FirstOrDefault(d => d.Serial == snap.ActiveSerial) ?? snap.Devices.FirstOrDefault();
        if (active is not null)
        {
            AdbDeviceCombo.SelectedItem = active;
        }

        UpdateUsbHandoffBarVisibility();
    }

    private void UpdateUsbHandoffBarVisibility()
    {
        var usbReady = _adb.Snapshot.StatusCode == "ready";
        AutoLinkBtFromUsbButton.Visibility = usbReady ? Visibility.Visible : Visibility.Collapsed;

        var hasLanIp = !string.IsNullOrWhiteSpace(_handoffPhoneIp);
        SwitchToWifiButton.IsEnabled = hasLanIp;
        SwitchToBluetoothButton.IsEnabled = usbReady;

        if (usbReady || hasLanIp)
        {
            UsbToWirelessBar.Visibility = Visibility.Visible;
            if (hasLanIp)
            {
                HandoffSubtitleText.Text = "已连接有线，可一键切蓝牙或无线局域网";
                HandoffIpText.Text = $"局域网 {_handoffPhoneIp}:{BridgeConstants.DefaultTcpPort} · 支持一键转蓝牙";
            }
            else
            {
                HandoffSubtitleText.Text = "已检测到有线手机，可一键自动配对/连蓝牙";
                HandoffIpText.Text = "自动读取手机蓝牙并切换无线通道";
            }
        }
        else
        {
            UsbToWirelessBar.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyDiscoveredPhones(IReadOnlyList<DiscoveredPhone> phones)
    {
        DiscoveredPhonesCombo.ItemsSource = phones;
        DiscoveryCountText.Text = $"{phones.Count} 台在线";

        if (phones.Count > 0 && string.IsNullOrWhiteSpace(WifiHostBox.Text))
        {
            DiscoveredPhonesCombo.SelectedIndex = 0;
            WifiHostBox.Text = phones[0].IpAddress;
            WifiPortBox.Text = phones[0].Port.ToString();
        }
    }

    private string SelectedPlaybackEngine =>
        (PlaybackEngineCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString()
        ?? _settings.Current.PlaybackEngine
        ?? "scrcpy";

    /// <summary>
    /// USB exclusive scrcpy mode requires USB ADB. When in Bluetooth or WiFi wireless mode,
    /// automatically use wireless App audio capture so 「手机声」 always works wirelessly!
    /// </summary>
    private bool ShouldUseScrcpyForPlayback =>
        string.Equals(SelectedTransportMode, "usb", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(SelectedPlaybackEngine, "scrcpy", StringComparison.OrdinalIgnoreCase);

    private void UpdatePlaybackEngineUi()
    {
        if (SpeakerDeviceCombo is null || SpeakerDeviceCaption is null) return;
        var useScrcpy = ShouldUseScrcpyForPlayback;
        SpeakerDeviceCombo.IsEnabled = true;
        SpeakerDeviceCaption.Text = useScrcpy
            ? "电脑播放设备（试音可用；USB 独占走系统默认耳机）"
            : "电脑播放设备（无线手机声直接输出到此耳机/音箱）";
    }

    private void ApplyBridgeStats(BridgeStats stats)
    {
        var effectiveMuted = _pcMuted || stats.PhoneMuted;
        var scrcpyRunning = _scrcpyAudio.IsRunning;
        var anyPlaybackStreaming = stats.PlaybackStreaming || scrcpyRunning;

        switch (stats.State)
        {
            case ConnectionState.Streaming:
                StatusDot.Fill = (stats.MicStreaming && effectiveMuted)
                    ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11))
                    : new SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 185, 129));
                StatusBadgeText.Text = (stats.MicStreaming, anyPlaybackStreaming) switch
                {
                    (true, true) => effectiveMuted ? "麦静音 · 手机声" : "手机麦 + 手机声",
                    (true, false) => effectiveMuted ? "手机麦已静音" : "手机麦运行中",
                    (false, true) => "手机声运行中",
                    _ => "已连接"
                };
                ConnectButton.Content = "断开连接";
                ConnectButton.Appearance = ControlAppearance.Danger;
                ConnectButton.Icon = new SymbolIcon(SymbolRegular.PlugDisconnected20);
                break;

            case ConnectionState.Connected:
                StatusDot.Fill = anyPlaybackStreaming
                    ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 185, 129))
                    : new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));
                StatusBadgeText.Text = anyPlaybackStreaming ? "手机声运行中" : "已连接（待命）";
                ConnectButton.Content = "断开连接";
                ConnectButton.Appearance = ControlAppearance.Danger;
                ConnectButton.Icon = new SymbolIcon(SymbolRegular.PlugDisconnected20);
                break;

            case ConnectionState.Connecting:
                StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11));
                StatusBadgeText.Text = "连接中…";
                ConnectButton.Content = "取消连接";
                ConnectButton.Appearance = ControlAppearance.Secondary;
                ConnectButton.Icon = new SymbolIcon(SymbolRegular.Dismiss20);
                break;

            default:
                if (scrcpyRunning)
                {
                    StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 185, 129));
                    StatusBadgeText.Text = "手机声运行中 (USB)";
                }
                else
                {
                    StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(100, 116, 139));
                    StatusBadgeText.Text = "未连接";
                }
                ConnectButton.Content = "连接手机";
                ConnectButton.Appearance = ControlAppearance.Primary;
                ConnectButton.Icon = new SymbolIcon(SymbolRegular.PlugConnected20);
                break;
        }

        if (stats.MicStreaming || _client.IsMicWanted)
        {
            ToggleMicButton.Content = stats.MicStreaming ? "关闭手机麦" : "取消手机麦";
            ToggleMicButton.Appearance = ControlAppearance.Danger;
            ToggleMicButton.Icon = new SymbolIcon(SymbolRegular.Stop20);
        }
        else
        {
            ToggleMicButton.Content = "开启手机麦";
            ToggleMicButton.Appearance = ControlAppearance.Primary;
            ToggleMicButton.Icon = new SymbolIcon(SymbolRegular.Mic20);
        }

        var muteHint = stats.PhoneMuted ? "  [手机端已静音]" : "";
        var devPrefix = string.IsNullOrWhiteSpace(stats.RemoteDeviceName) ? "" : $"{stats.RemoteDeviceName} · ";
        StreamDetailText.Text = $"{devPrefix}{stats.TransportLabel} · {stats.StatusDetail}{muteHint}";

        TelemetryText.Text =
            $"RTT: {stats.RttMs:F0} ms   |   缓冲: {stats.BufferMs:F0} ms   |   码率: {stats.BitrateKbps:F0} kbps   |   帧: {stats.FramesReceived} (防滞后: {stats.FramesTrimmed})";

        // When connected over USB and phone reports a LAN IP, update handoff IP
        var firstLanIp = stats.RemoteLanIps.FirstOrDefault();
        if (stats.TransportMode == "usb" &&
            stats.State is ConnectionState.Connected or ConnectionState.Streaming &&
            !string.IsNullOrWhiteSpace(firstLanIp))
        {
            _handoffPhoneIp = firstLanIp;
            if (string.IsNullOrWhiteSpace(WifiHostBox.Text))
            {
                WifiHostBox.Text = firstLanIp;
            }
        }
        else if (stats.TransportMode != "usb")
        {
            _handoffPhoneIp = null;
        }
        UpdateUsbHandoffBarVisibility();

        // Phone media audio -> PC speaker UI state
        var useScrcpy = ShouldUseScrcpyForPlayback;
        if (scrcpyRunning)
        {
            PlaybackStatusText.Text = _scrcpyAudio.StatusText;
            PlaybackPermissionBanner.Visibility = Visibility.Collapsed;
            TogglePlaybackButton.Content = "关闭手机声";
            TogglePlaybackButton.Appearance = ControlAppearance.Danger;
            TogglePlaybackButton.Icon = new SymbolIcon(SymbolRegular.Stop20);
        }
        else if (stats.PlaybackStreaming || _client.IsPlaybackWanted)
        {
            PlaybackStatusText.Text = stats.PlaybackStreaming
                ? $"{stats.PlaybackStatus} · 缓冲 {stats.SpeakerBufferMs:F0} ms"
                : stats.PlaybackStatus;
            PlaybackPermissionBanner.Visibility = stats.PlaybackNeedPermission ? Visibility.Visible : Visibility.Collapsed;
            TogglePlaybackButton.Content = stats.PlaybackStreaming ? "关闭手机声" : "取消手机声";
            TogglePlaybackButton.Appearance = ControlAppearance.Danger;
            TogglePlaybackButton.Icon = new SymbolIcon(SymbolRegular.Stop20);
        }
        else
        {
            if (useScrcpy)
            {
                PlaybackStatusText.Text = _scrcpyAudio.StatusText;
            }
            else if (string.Equals(SelectedTransportMode, "bluetooth", StringComparison.OrdinalIgnoreCase))
            {
                PlaybackStatusText.Text = "跟随蓝牙连接：48kHz 高清立体声压缩 (384kbps · 抗断流缓冲)";
            }
            else if (string.Equals(SelectedTransportMode, "wifi", StringComparison.OrdinalIgnoreCase))
            {
                PlaybackStatusText.Text = "跟随局域网连接：48kHz 无线立体声";
            }
            else
            {
                PlaybackStatusText.Text = stats.PlaybackStatus;
            }
            PlaybackPermissionBanner.Visibility = (!useScrcpy && stats.PlaybackNeedPermission)
                ? Visibility.Visible
                : Visibility.Collapsed;
            TogglePlaybackButton.Content = "开启手机声";
            TogglePlaybackButton.Appearance = ControlAppearance.Primary;
            TogglePlaybackButton.Icon = new SymbolIcon(SymbolRegular.Play20);
        }

        var trayState = (stats.State == ConnectionState.Disconnected && scrcpyRunning)
            ? ConnectionState.Streaming
            : stats.State;
        _tray.UpdateState(trayState, effectiveMuted, stats.RemoteDeviceName);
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
    }

    private void SyncSpeakerParameters()
    {
        var vol = (float)(SpeakerVolumeSlider.Value / 100.0);
        SpeakerVolumeText.Text = $"{SpeakerVolumeSlider.Value:F0}%";
        var (_, _, _, _, _, playbackTargetBufMs, _) = _client.ResolvePlaybackAudioParams();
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
    }

    private void UpdateMuteUi()
    {
        MuteButton.Appearance = _pcMuted ? ControlAppearance.Caution : ControlAppearance.Secondary;
        MuteButton.Icon = new SymbolIcon(_pcMuted ? SymbolRegular.MicOff20 : SymbolRegular.Mic20);
        MuteButton.ToolTip = _pcMuted ? "当前已静音（点击恢复）" : "静音麦克风";
        ApplyBridgeStats(_client.CurrentStats);
    }

    private string SelectedTransportMode =>
        BtModeRadio.IsChecked == true ? "bluetooth" :
        WifiModeRadio.IsChecked == true ? "wifi" : "usb";

    private async void TransportMode_Changed(object sender, RoutedEventArgs e)
    {
        if (UsbPanel is null || WifiPanel is null || BluetoothPanel is null) return;
        var mode = SelectedTransportMode;
        SetTransportPanels(mode);

        if (!_initializing)
        {
            var prevPlaybackActive = _scrcpyAudio.IsRunning || _client.CurrentStats.PlaybackStreaming || _client.IsPlaybackWanted;
            var prevMicActive = _client.CurrentStats.MicStreaming || _client.IsMicWanted;

            _settings.Current.TransportMode = mode;
            if (mode == "bluetooth")
            {
                _settings.Current.PlaybackEngine = "app";
                _initializing = true;
                SelectComboByTag(PlaybackEngineCombo, "app", fallbackIndex: 1);
                if (_settings.Current.SampleRate > 16000)
                {
                    _settings.Current.SampleRate = 16000;
                    SelectComboByTag(SampleRateCombo, "16000", fallbackIndex: 2);
                }
                _settings.Current.LatencyProfile = "stable";
                _settings.Current.TargetLatencyMs = 80;
                SelectComboByTag(LatencyProfileCombo, "stable", fallbackIndex: 2);
                LatencySlider.Value = 80;
                _initializing = false;
                _ = RefreshBluetoothDevicesAsync(force: true);
                FooterLogText.Text = "已切至蓝牙模式：手机麦 (16kHz) 与手机声 (48kHz 高清压缩) 自动跟随蓝牙通道。";
            }
            else if (mode == "wifi")
            {
                _settings.Current.PlaybackEngine = "app";
                _initializing = true;
                SelectComboByTag(PlaybackEngineCombo, "app", fallbackIndex: 1);
                _initializing = false;
                FooterLogText.Text = "已切至局域网模式：手机麦与手机声自动跟随局域网无线通道。";
            }
            else if (mode == "usb")
            {
                _settings.Current.PlaybackEngine = "scrcpy";
                _initializing = true;
                SelectComboByTag(PlaybackEngineCombo, "scrcpy", fallbackIndex: 0);
                _settings.Current.LatencyProfile = "balanced";
                _settings.Current.TargetLatencyMs = 45;
                SelectComboByTag(LatencyProfileCombo, "balanced", fallbackIndex: 1);
                LatencySlider.Value = 45;
                _initializing = false;
                FooterLogText.Text = "已切至 USB 有线模式：手机声自动跟随 USB 独占高清模式（免授权、零断流）。";
            }
            _settings.Save();
            SyncSpeakerParameters();

            // Auto-follow live 手机声 when switching between USB / WiFi / Bluetooth!
            if (prevPlaybackActive)
            {
                try
                {
                    if (mode == "usb")
                    {
                        if (_client.CurrentStats.PlaybackStreaming || _client.IsPlaybackWanted)
                        {
                            await _client.SetPlaybackEnabledAsync(false);
                        }
                        if (!_scrcpyAudio.IsRunning)
                        {
                            var (_, msg) = _scrcpyAudio.Start();
                            FooterLogText.Text = $"手机声已自动切至 USB 独占：{msg}";
                        }
                    }
                    else
                    {
                        if (_scrcpyAudio.IsRunning)
                        {
                            _scrcpyAudio.Stop();
                        }
                        if (_client.State != ConnectionState.Disconnected &&
                            !string.Equals(_client.CurrentStats.TransportMode, mode, StringComparison.OrdinalIgnoreCase))
                        {
                            StartConnectionWithModules(startMic: prevMicActive, startPlayback: true);
                        }
                        else if (_client.State == ConnectionState.Disconnected)
                        {
                            StartConnectionWithModules(startMic: prevMicActive, startPlayback: true);
                        }
                        else
                        {
                            await _client.SetPlaybackEnabledAsync(true);
                        }
                    }
                }
                catch (Exception ex)
                {
                    FooterLogText.Text = $"自动切换手机声传输方式失败：{ex.Message}";
                }
            }
        }
        UpdatePlaybackEngineUi();
        ApplyBridgeStats(_client.CurrentStats);
    }

    private async void SwitchToWifiButton_Click(object sender, RoutedEventArgs e)
    {
        var ip = _handoffPhoneIp;
        if (string.IsNullOrWhiteSpace(ip)) return;

        SwitchToWifiButton.IsEnabled = false;
        SwitchToWifiButton.Content = "探测局域网…";
        FooterLogText.Text = $"正在探测无线直连 {ip}:{BridgeConstants.DefaultTcpPort}（验证是否跨网段/被代理拦截）…";

        try
        {
            var (ok, msg) = await BridgeClient.ProbeLanAsync(ip, BridgeConstants.DefaultTcpPort);
            FooterLogText.Text = msg;

            if (!ok)
            {
                System.Windows.MessageBox.Show(
                    msg + "\n\n提示：如果在公司网络下有线与 WiFi 相互隔离，建议切换到顶部的「蓝牙」模式实现纯无线传麦！",
                    "当前网络无法直连无线局域网",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Information);
                return;
            }

            WifiHostBox.Text = ip;
            WifiPortBox.Text = BridgeConstants.DefaultTcpPort.ToString();
            _settings.Current.WifiHost = ip;
            _settings.Current.WifiPort = BridgeConstants.DefaultTcpPort;
            _settings.Current.TransportMode = "wifi";
            _settings.Save();

            var keepMic = _client.IsMicWanted || _client.CurrentStats.MicStreaming;
            var keepPlayback = _client.IsPlaybackWanted || _client.CurrentStats.PlaybackStreaming;
            WifiModeRadio.IsChecked = true;
            SetTransportPanels("wifi");
            _client.StartSession("wifi", ip, BridgeConstants.DefaultTcpPort, startMic: keepMic, startPlayback: keepPlayback);
            FooterLogText.Text = $"✓ 已无缝切换至无线局域网 ({ip}:{BridgeConstants.DefaultTcpPort})，现在可以拔掉 USB 数据线！";
        }
        finally
        {
            SwitchToWifiButton.IsEnabled = !string.IsNullOrWhiteSpace(_handoffPhoneIp);
            SwitchToWifiButton.Content = "转局域网";
        }
    }

    private async void SwitchToBluetoothButton_Click(object sender, RoutedEventArgs e)
    {
        SwitchToBluetoothButton.IsEnabled = false;
        AutoLinkBtFromUsbButton.IsEnabled = false;
        SwitchToBluetoothButton.Content = "读取手机蓝牙…";
        AutoLinkBtFromUsbButton.Content = "正在通过有线自动配置蓝牙…";
        FooterLogText.Text = "1/3 正在通过有线读取手机蓝牙名称/MAC、开启手机蓝牙并拉起服务…";

        try
        {
            var (prepOk, phoneBt, prepMsg) = await _adb.PreparePhoneForBluetoothAsync();
            if (!prepOk || phoneBt is null)
            {
                FooterLogText.Text = prepMsg;
                System.Windows.MessageBox.Show(prepMsg, "有线一键转蓝牙", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                return;
            }

            SwitchToBluetoothButton.Content = "匹配/配对蓝牙…";
            FooterLogText.Text = $"2/3 {prepMsg}，正在电脑蓝牙中自动匹配/配对（若手机弹出配对确认请点允许）…";

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var (btItem, pairedNow, matchMsg) = await BluetoothService.FindOrPairPhoneAsync(
                phoneBt.BluetoothMac,
                phoneBt.BluetoothName,
                phoneBt.ModelName,
                cts.Token,
                savedDeviceId: _settings.Current.BluetoothDeviceId);

            if (btItem is null)
            {
                FooterLogText.Text = matchMsg;
                // Make phone discoverable and open Windows Bluetooth settings so user can pair in 5 seconds
                await _adb.RequestPhoneBluetoothDiscoverableAsync();
                try
                {
                    Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
                }
                catch { }

                System.Windows.MessageBox.Show(
                    $"{matchMsg}\n\n已帮你打开电脑蓝牙设置，并尝试让手机「{phoneBt.BluetoothName}」进入可被发现状态。\n在电脑蓝牙里添加「{phoneBt.BluetoothName}」完成配对后，再点一次「一键转蓝牙」即可自动连接！",
                    "首次使用需完成一次蓝牙配对",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Information);
                return;
            }

            // Refresh paired list and select the matched phone
            await RefreshBluetoothDevicesAsync(force: true);
            var comboItem = _bluetoothDevices.FirstOrDefault(d => d.DeviceId == btItem.DeviceId) ?? btItem;
            if (!_bluetoothDevices.Any(d => d.DeviceId == comboItem.DeviceId))
            {
                _bluetoothDevices.Insert(0, comboItem);
                BluetoothDeviceCombo.ItemsSource = null;
                BluetoothDeviceCombo.ItemsSource = _bluetoothDevices;
            }

            _initializing = true;
            BluetoothDeviceCombo.SelectedItem = comboItem;
            BtModeRadio.IsChecked = true;
            SetTransportPanels("bluetooth");
            SelectComboByTag(PlaybackEngineCombo, "app", fallbackIndex: 1);
            if (_settings.Current.SampleRate > 16000)
            {
                _settings.Current.SampleRate = 16000;
                SelectComboByTag(SampleRateCombo, "16000", fallbackIndex: 2);
            }
            _settings.Current.LatencyProfile = "stable";
            _settings.Current.TargetLatencyMs = 80;
            SelectComboByTag(LatencyProfileCombo, "stable", fallbackIndex: 2);
            LatencySlider.Value = 80;
            _initializing = false;

            _settings.Current.BluetoothDeviceId = comboItem.DeviceId;
            _settings.Current.TransportMode = "bluetooth";
            _settings.Current.PlaybackEngine = "app";
            _settings.Save();
            SyncSpeakerParameters();

            var keepMic = _client.IsMicWanted || _client.CurrentStats.MicStreaming;
            var scrcpyWasRunning = _scrcpyAudio.IsRunning;
            var keepPlayback = _client.IsPlaybackWanted || _client.CurrentStats.PlaybackStreaming || scrcpyWasRunning;

            // Stop USB-only scrcpy before switching to wireless Bluetooth playback
            if (scrcpyWasRunning)
            {
                _scrcpyAudio.Stop();
            }

            UpdatePlaybackEngineUi();
            FooterLogText.Text = $"3/3 {matchMsg}，正在建立蓝牙 RFCOMM 无线通道…";
            _client.StartSession(
                "bluetooth",
                WifiHostBox.Text.Trim(),
                BridgeConstants.DefaultTcpPort,
                bluetoothDeviceId: comboItem.DeviceId,
                startMic: keepMic,
                startPlayback: keepPlayback);

            var extraNote = keepPlayback
                ? "（已自动切为无线手机声；首次使用请在手机点一次「手机声」允许共享）"
                : "（连上后即可直接拔掉 USB 线，手机麦 / 手机声均支持蓝牙无线！）";
            FooterLogText.Text = $"✓ 已自动切至蓝牙：{comboItem.Name}{(pairedNow ? "（已自动完成配对）" : "")} {extraNote}";
            _tray.ShowBalloon("手机互联 · 已切换至蓝牙", $"正在无线连接「{comboItem.Name}」，连上后可拔掉 USB 线。");
        }
        catch (Exception ex)
        {
            FooterLogText.Text = $"一键转蓝牙异常：{ex.Message}";
        }
        finally
        {
            SwitchToBluetoothButton.Content = "一键转蓝牙";
            AutoLinkBtFromUsbButton.Content = "检测到有线手机 · 点此一键自动配对并连蓝牙";
            AutoLinkBtFromUsbButton.IsEnabled = true;
            UpdateUsbHandoffBarVisibility();
        }
    }

    private void BluetoothDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (BluetoothDeviceCombo.SelectedItem is BluetoothDeviceItem item)
        {
            var changed = !string.Equals(_settings.Current.BluetoothDeviceId, item.DeviceId, StringComparison.OrdinalIgnoreCase);
            _settings.Current.BluetoothDeviceId = item.DeviceId;
            _settings.Save();

            // If user switches to a different Bluetooth phone while already connecting/connected over Bluetooth,
            // reconnect immediately to the newly chosen phone instead of retrying the old device!
            if (changed && SelectedTransportMode == "bluetooth" && _client.State != ConnectionState.Disconnected)
            {
                var keepMic = _client.IsMicWanted || _client.CurrentStats.MicStreaming;
                var keepPlayback = _client.IsPlaybackWanted || _client.CurrentStats.PlaybackStreaming;
                FooterLogText.Text = $"已切换目标蓝牙手机为「{item.Name}」，正在重新连接…";
                _client.StartSession(
                    "bluetooth",
                    WifiHostBox.Text.Trim(),
                    BridgeConstants.DefaultTcpPort,
                    bluetoothDeviceId: item.DeviceId,
                    startMic: keepMic,
                    startPlayback: keepPlayback);
            }
        }
    }

    private async void RefreshBluetooth_Click(object sender, RoutedEventArgs e)
    {
        FooterLogText.Text = "正在刷新已配对蓝牙设备…";
        await RefreshBluetoothDevicesAsync(force: true);
    }

    private void OpenBluetoothSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
        }
        catch
        {
            // Ignore
        }
    }

    private async void AdbDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (AdbDeviceCombo.SelectedItem is AdbDeviceInfo dev)
        {
            await _adb.SelectDeviceAsync(dev.Serial);
        }
    }

    private async void RefreshAdb_Click(object sender, RoutedEventArgs e)
    {
        FooterLogText.Text = "正在重新扫描 USB / ADB 设备…";
        var snap = await _adb.RefreshNowAsync(forceReforward: true);
        ApplyAdbSnapshot(snap);
    }

    private async void LaunchPhoneApp_Click(object sender, RoutedEventArgs e)
    {
        FooterLogText.Text = "正在通过 ADB 拉起手机端「手机互联」…";
        var (ok, msg) = await _adb.LaunchPhoneAppAsync();
        FooterLogText.Text = msg;
        if (!ok)
        {
            System.Windows.MessageBox.Show(msg, "拉起手机端", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
    }

    private void DiscoveredPhonesCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DiscoveredPhonesCombo.SelectedItem is DiscoveredPhone phone)
        {
            WifiHostBox.Text = phone.IpAddress;
            WifiPortBox.Text = phone.Port.ToString();
        }
    }

    private void StartConnectionWithModules(bool startMic, bool startPlayback)
    {
        var mode = SelectedTransportMode;
        var host = WifiHostBox.Text.Trim();
        var port = int.TryParse(WifiPortBox.Text.Trim(), out var parsedPort) && parsedPort > 0
            ? parsedPort
            : BridgeConstants.DefaultTcpPort;
        var btId = (BluetoothDeviceCombo.SelectedItem as BluetoothDeviceItem)?.DeviceId
            ?? _settings.Current.BluetoothDeviceId;

        _settings.Current.TransportMode = mode;
        _settings.Current.WifiHost = host;
        _settings.Current.WifiPort = port;
        _settings.Current.BluetoothDeviceId = btId ?? "";
        _settings.Save();

        _client.StartSession(mode, host, port, btId, startMic: startMic, startPlayback: startPlayback);
    }

    private void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_client.State != ConnectionState.Disconnected)
        {
            _client.StopSession();
            return;
        }

        StartConnectionWithModules(startMic: false, startPlayback: false);
    }

    private void AutoReconnect_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settings.Current.AutoReconnect = AutoReconnectCheck.IsChecked == true;
        _settings.Save();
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
                await _client.ReconfigureMicAsync();
            }
        }
    }

    private void RefreshAudioDevices_Click(object sender, RoutedEventArgs e)
    {
        RefreshAudioDevices(preferVirtualUpgrade: false);
        FooterLogText.Text = "已刷新 Windows 声卡与虚拟麦克风列表。";
    }

    private void CopyMicName_Click(object sender, RoutedEventArgs e)
    {
        var name = PairedMicNameText.Text;
        if (!string.IsNullOrWhiteSpace(name))
        {
            try
            {
                System.Windows.Clipboard.SetText(name);
                FooterLogText.Text = $"已复制麦克风名称：{name}（请在腾讯会议「音频设置 → 麦克风」中选此项）";
            }
            catch
            {
                // Ignore clipboard lock
            }
        }
    }

    private async void VerifyMicButton_Click(object sender, RoutedEventArgs e)
    {
        VerifyMicButton.IsEnabled = false;
        VirtualMicTestResultText.SetResourceReference(
            System.Windows.Controls.TextBlock.ForegroundProperty,
            "TextFillColorPrimaryBrush");

        try
        {
            var autoStartedMic = false;

            // Auto-unmute PC-side mic so test doesn't accidentally record silence
            if (_pcMuted)
            {
                _pcMuted = false;
                SyncDspParameters();
                UpdateMuteUi();
            }

            // Auto-link & open 手机麦 if it isn't streaming yet
            if (!_client.CurrentStats.MicStreaming)
            {
                autoStartedMic = true;
                VerifyMicButton.Content = "开麦中…";
                VirtualMicTestResultText.Text = "● 正在自动联动开启手机麦…";
                FooterLogText.Text = "试音联动：正在自动开启手机麦…";

                if (_client.State == ConnectionState.Disconnected)
                {
                    if (string.Equals(SelectedTransportMode, "usb", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            await _adb.LaunchPhoneAppAsync();
                            await Task.Delay(350);
                        }
                        catch { }
                    }

                    StartConnectionWithModules(
                        startMic: true,
                        startPlayback: _client.IsPlaybackWanted || _client.CurrentStats.PlaybackStreaming);
                }
                else if (!_client.IsMicWanted)
                {
                    await _client.SetMicEnabledAsync(true);
                }

                // Wait up to 8 seconds for 手机麦 stream to come online
                var deadline = DateTime.UtcNow.AddSeconds(8);
                while (DateTime.UtcNow < deadline && !_client.CurrentStats.MicStreaming)
                {
                    await Task.Delay(150);
                    if (_client.State == ConnectionState.Disconnected && DateTime.UtcNow > deadline.AddSeconds(-6.5))
                    {
                        break;
                    }
                }

                if (!_client.CurrentStats.MicStreaming)
                {
                    var detail = string.IsNullOrWhiteSpace(_client.CurrentStats.StatusDetail)
                        ? "请确认手机端「手机互联」服务已启动"
                        : _client.CurrentStats.StatusDetail;
                    VirtualMicTestResultText.Text = $"未能自动开启手机麦：{detail}";
                    VirtualMicTestResultText.SetResourceReference(
                        System.Windows.Controls.TextBlock.ForegroundProperty,
                        "SystemFillColorCautionBrush");
                    FooterLogText.Text = VirtualMicTestResultText.Text;
                    return;
                }

                // Brief settle so the first audio packets enter the virtual mic cable before recording
                await Task.Delay(260);
            }

            VerifyMicButton.Content = "录音中…";
            VirtualMicTestResultText.Text = autoStartedMic
                ? "● 已自动开启手机麦，正在录制 3 秒说话声，请对着手机正常说话…"
                : "● 正在从虚拟麦录制 3 秒说话声，请对着手机正常说话…";

            var playbackSpkId = (TestPlaybackSpeakerCombo.SelectedItem as AudioDeviceInfo)?.Id
                ?? _settings.Current.SpeakerDeviceId;

            var (ok, summary, savedPath) = await AudioOutputEngine.RecordAndPlaybackVirtualMicAsync(
                virtualRenderDeviceId: _settings.Current.OutputDeviceId,
                speakerDeviceId: playbackSpkId,
                onProgress: msg => Dispatcher.BeginInvoke(() =>
                {
                    VirtualMicTestResultText.Text = msg;
                    if (msg.StartsWith("▶"))
                    {
                        VerifyMicButton.Content = "回放中…";
                    }
                }));

            VirtualMicTestResultText.Text = summary;
            VirtualMicTestResultText.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                ok ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush");
            FooterLogText.Text = savedPath is not null ? $"录音已保存至：{savedPath}" : summary;
        }
        catch (Exception ex)
        {
            VirtualMicTestResultText.Text = $"试音异常：{ex.Message}";
        }
        finally
        {
            VerifyMicButton.Content = "试音";
            VerifyMicButton.IsEnabled = true;
        }
    }

    private void TestPlaybackSpeakerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (TestPlaybackSpeakerCombo.SelectedItem is AudioDeviceInfo dev)
        {
            _settings.Current.SpeakerDeviceId = dev.Id;
            _settings.Save();
            if (SpeakerDeviceCombo.SelectedItem != dev)
            {
                SpeakerDeviceCombo.SelectedItem = dev;
            }
            UpdateVirtualMicCallout(OutputDeviceCombo.SelectedItem as AudioDeviceInfo);
        }
    }

    private void FixDefaultSpeaker_Click(object sender, RoutedEventArgs e)
    {
        var target = (TestPlaybackSpeakerCombo.SelectedItem as AudioDeviceInfo)
            ?? _audioDevices.FirstOrDefault(d => !d.IsVirtualCable);

        if (target is not null && AudioOutputEngine.SetDefaultRenderDevice(target.Id))
        {
            UpdateVirtualMicCallout(OutputDeviceCombo.SelectedItem as AudioDeviceInfo);
            FooterLogText.Text = $"已将 Windows 默认播放设备切回：{target.FriendlyName}";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:sound") { UseShellExecute = true });
            FooterLogText.Text = "已打开 Windows 声音设置，请把默认输出设备改为你的耳机/音箱后点击刷新。";
        }
        catch { }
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
            if (SelectedTransportMode == "bluetooth")
            {
                _ = RefreshBluetoothDevicesAsync();
            }
        }
    }

    private void OpenRecordingsButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", AudioOutputEngine.RecordingsDirectory) { UseShellExecute = true });
        }
        catch { }
    }

    private void MonitorCheck_Changed(object sender, RoutedEventArgs e)
    {
        _audio.SetMonitorEnabled(MonitorCheck.IsChecked == true);
    }

    private void OpenVbCablePage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var setupCandidates = new[]
            {
                System.IO.Path.Combine(AppContext.BaseDirectory, "tools", "vbcable", "VBCABLE_Setup_x64.exe"),
                System.IO.Path.GetFullPath(System.IO.Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "tools", "vbcable", "VBCABLE_Setup_x64.exe"))
            };
            var installer = setupCandidates.FirstOrDefault(System.IO.File.Exists);
            if (!string.IsNullOrWhiteSpace(installer))
            {
                Process.Start(new ProcessStartInfo(installer)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = System.IO.Path.GetDirectoryName(installer) ?? AppContext.BaseDirectory
                });
                FooterLogText.Text = "已拉起 VB-CABLE 安装器：点「Install Driver」，装完后点击刷新声卡，系统会自动选中 ★ CABLE Input！";
                return;
            }

            Process.Start(new ProcessStartInfo("https://vb-audio.com/Cable/") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            FooterLogText.Text = $"打开 VB-CABLE 安装器失败：{ex.Message}";
        }
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleMuteFromOutside();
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
        await _client.ReconfigureMicAsync();
    }

    private async void BypassPhoneEffects_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settings.Current.PhoneBypassEffects = BypassPhoneEffectsCheck.IsChecked == true;
        _settings.Save();
        await _client.ReconfigureMicAsync();
        FooterLogText.Text = _settings.Current.PhoneBypassEffects
            ? "已开启「会议直通」：关闭手机端降噪/AEC，交由腾讯会议统一降噪，避免人声被误杀。"
            : "已恢复手机端硬件降噪（适合在无降噪的录音/聊天软件中使用）。";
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
            await _client.ReconfigureMicAsync();
            if (_scrcpyAudio.IsRunning)
            {
                _scrcpyAudio.Start();
            }
        }
    }

    private async void PlaybackEngineCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        var engine = SelectedPlaybackEngine;
        _settings.Current.PlaybackEngine = engine;
        _settings.Save();
        UpdatePlaybackEngineUi();

        // Stop any active stream from the other engine to avoid double audio
        if (string.Equals(engine, "scrcpy", StringComparison.OrdinalIgnoreCase))
        {
            if (_client.CurrentStats.PlaybackStreaming || _client.IsPlaybackWanted)
            {
                await _client.SetPlaybackEnabledAsync(false);
            }
            FooterLogText.Text = "已切换为「USB 独占模式」：点「开启播放」即可自动静音手机外放，无需授权弹窗。";
        }
        else
        {
            if (_scrcpyAudio.IsRunning)
            {
                _scrcpyAudio.Stop();
            }
            FooterLogText.Text = "已切换为「App 内录模式」：支持局域网/蓝牙与自定义电脑输出声卡（首次需在手机点授权）。";
        }
        ApplyBridgeStats(_client.CurrentStats);
    }

    private void SpeakerMixModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (SpeakerMixModeCombo.SelectedItem is ComboBoxItem item && item.Tag?.ToString() is string mixMode)
        {
            _settings.Current.SpeakerMixMode = mixMode;
            _settings.Save();
            _client.ApplyPcMixMode();
            _scrcpyAudio.ApplyPcMixMode();
            FooterLogText.Text = mixMode switch
            {
                "duck" => "已切换为「闪避」：播手机声时电脑背景音自动降到 30%，停止后自动恢复。",
                "solo" => "已切换为「独享」：播手机声时静音电脑其他软件，停止后自动恢复。",
                _ => "已切换为「混音」：手机声与电脑声音 100% 同步播放。"
            };
        }
    }

    private void DspSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (GainValueText is null || NoiseGateValueText is null || LatencyValueText is null) return;
        SyncDspParameters();
        SyncSpeakerParameters();
    }

    private async void ToggleMicButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var wantEnable = !(_client.CurrentStats.MicStreaming || _client.IsMicWanted);
            if (wantEnable && _client.State == ConnectionState.Disconnected)
            {
                StartConnectionWithModules(startMic: true, startPlayback: false);
                return;
            }
            await _client.SetMicEnabledAsync(wantEnable);
        }
        catch (Exception ex)
        {
            FooterLogText.Text = $"切换麦克风异常：{ex.Message}";
        }
    }

    private async void TogglePlaybackButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // If either engine is currently running, stop it cleanly
            if (_scrcpyAudio.IsRunning)
            {
                _scrcpyAudio.Stop();
                ApplyBridgeStats(_client.CurrentStats);
                return;
            }
            if (_client.CurrentStats.PlaybackStreaming || _client.IsPlaybackWanted)
            {
                await _client.SetPlaybackEnabledAsync(false);
                return;
            }

            // Start selected playback engine (USB exclusive only when on USB; wireless modes auto-use wireless App capture!)
            if (ShouldUseScrcpyForPlayback)
            {
                var (ok, msg) = _scrcpyAudio.Start();
                FooterLogText.Text = msg;
                if (!ok)
                {
                    System.Windows.MessageBox.Show(msg, "手机声", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                }
                ApplyBridgeStats(_client.CurrentStats);
                return;
            }

            if (_client.State == ConnectionState.Disconnected)
            {
                // Auto-connect WITHOUT starting mic, so you can listen to phone audio wirelessly
                StartConnectionWithModules(startMic: false, startPlayback: true);
                return;
            }
            await _client.SetPlaybackEnabledAsync(true);
        }
        catch (Exception ex)
        {
            FooterLogText.Text = $"切换手机声音播放异常：{ex.Message}";
        }
    }

    private void SpeakerDeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (SpeakerDeviceCombo.SelectedItem is AudioDeviceInfo dev)
        {
            _settings.Current.SpeakerDeviceId = dev.Id;
            _settings.Save();
            if (TestPlaybackSpeakerCombo.SelectedItem != dev)
            {
                TestPlaybackSpeakerCombo.SelectedItem = dev;
            }
            _client.ReconfigureSpeakerDevice();
        }
    }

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

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _meterTimer.Stop();
    }

    private string _quickMicKeyLabel = "Ctrl+Alt+Q";
    private string _playbackKeyLabel = "Ctrl+Alt+S";

    public void SetHotkeyInfo(string summary, string micKeyLabel, string playbackKeyLabel)
    {
        _quickMicKeyLabel = micKeyLabel;
        _playbackKeyLabel = playbackKeyLabel;
        HotkeyHintText.Text = summary;
    }

    public void SetAutoStartFromOutside(bool enabled)
    {
        var ok = AutoStartService.SetEnabled(enabled);
        var actual = AutoStartService.IsEnabled();
        _initializing = true;
        AutoStartCheck.IsChecked = actual;
        _initializing = false;
        _tray.SyncAutoStartChecked(actual);
        FooterLogText.Text = ok
            ? (actual ? $"已开启「开机静默驻留托盘」：以后开机即可随时按 {_quickMicKeyLabel} 一键开会。" : "已关闭开机自动启动。")
            : "修改开机自启设置失败。";
    }

    private void AutoStartCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        SetAutoStartFromOutside(AutoStartCheck.IsChecked == true);
    }

    public async Task QuickToggleMicFromHotkeyAsync()
    {
        try
        {
            var currentlyActive = _client.CurrentStats.MicStreaming || _client.IsMicWanted;
            if (currentlyActive)
            {
                await _client.SetMicEnabledAsync(false);
                FooterLogText.Text = $"快捷键 {_quickMicKeyLabel}：已关闭手机麦克风。";
                _tray.ShowBalloon("手机互联 · 手机麦已关闭", $"再次按 {_quickMicKeyLabel} 可一键重新开启。");
                return;
            }

            if (_client.State == ConnectionState.Disconnected)
            {
                // Auto-launch phone app over USB so sudden meetings work with literally 1 keypress
                if (string.Equals(SelectedTransportMode, "usb", StringComparison.OrdinalIgnoreCase))
                {
                    FooterLogText.Text = $"快捷键 {_quickMicKeyLabel}：正在拉起手机 App 并开启麦克风…";
                    _tray.ShowBalloon("手机互联 · 一键开会中", "正在自动拉起手机 App、建立 USB 连接并开启虚拟麦克风…");
                    try
                    {
                        await _adb.LaunchPhoneAppAsync();
                        await Task.Delay(500);
                    }
                    catch { }
                }
                else
                {
                    FooterLogText.Text = $"快捷键 {_quickMicKeyLabel}：正在连接手机并开启麦克风…";
                    _tray.ShowBalloon("手机互联 · 一键开会中", "正在连接手机并开启虚拟麦克风…");
                }

                StartConnectionWithModules(startMic: true, startPlayback: false);
                return;
            }

            await _client.SetMicEnabledAsync(true);
            FooterLogText.Text = $"快捷键 {_quickMicKeyLabel}：已开启手机麦克风。";
            _tray.ShowBalloon("手机互联 · 手机麦已开启", "腾讯会议里选「CABLE Output」即可直接说话。");
        }
        catch (Exception ex)
        {
            FooterLogText.Text = $"快捷键切换麦克风异常：{ex.Message}";
        }
    }

    public async Task TogglePlaybackFromOutsideAsync()
    {
        try
        {
            if (_scrcpyAudio.IsRunning)
            {
                _scrcpyAudio.Stop();
                ApplyBridgeStats(_client.CurrentStats);
                FooterLogText.Text = $"快捷键 {_playbackKeyLabel}：已关闭手机声。";
                _tray.ShowBalloon("手机互联 · 手机声已关闭", "手机外放已恢复正常。");
                return;
            }
            if (_client.CurrentStats.PlaybackStreaming || _client.IsPlaybackWanted)
            {
                await _client.SetPlaybackEnabledAsync(false);
                FooterLogText.Text = $"快捷键 {_playbackKeyLabel}：已关闭手机声。";
                _tray.ShowBalloon("手机互联 · 手机声已关闭", "已停止把手机声播到电脑。");
                return;
            }

            if (ShouldUseScrcpyForPlayback)
            {
                var (ok, msg) = _scrcpyAudio.Start();
                FooterLogText.Text = msg;
                ApplyBridgeStats(_client.CurrentStats);
                _tray.ShowBalloon(ok ? "手机互联 · 手机声已开启" : "手机互联 · 手机声启动失败", msg,
                    ok ? System.Windows.Forms.ToolTipIcon.Info : System.Windows.Forms.ToolTipIcon.Warning);
                return;
            }

            if (_client.State == ConnectionState.Disconnected)
            {
                StartConnectionWithModules(startMic: false, startPlayback: true);
                _tray.ShowBalloon("手机互联 · 正在开启手机声", "正在连接手机并将声音播到电脑扬声器…");
                return;
            }

            await _client.SetPlaybackEnabledAsync(true);
            _tray.ShowBalloon("手机互联 · 手机声已开启", "手机声正在播到电脑扬声器。");
        }
        catch (Exception ex)
        {
            FooterLogText.Text = $"快捷键切换手机声音异常：{ex.Message}";
        }
    }

    private void ExitButton_Click(object sender, RoutedEventArgs e)
    {
        ((App)System.Windows.Application.Current).ExitCompletely();
    }
}
