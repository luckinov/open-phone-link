using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using PhoneBridgePc.Models;
using PhoneBridgePc.Services;
using Wpf.Ui.Controls;

namespace PhoneBridgePc.UI;

public partial class BluetoothPairDialog : FluentWindow
{
    private readonly List<DiscoveredBluetoothDevice> _allDiscovered = new();
    private readonly ObservableCollection<DiscoveredBluetoothDevice> _visibleDevices = new();
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _pairCts;
    private DispatcherTimer? _countdownTimer;
    private int _remainingSeconds;
    private bool _isPairing;

    public BluetoothDeviceItem? PairedDevice { get; private set; }

    public BluetoothPairDialog()
    {
        InitializeComponent();
        DeviceListBox.ItemsSource = _visibleDevices;
        Loaded += (_, _) => StartScan();
    }

    private void StartScan()
    {
        StopScan();
        _allDiscovered.Clear();
        _visibleDevices.Clear();
        UpdateEmptyHint();

        _scanCts = new CancellationTokenSource();
        var ct = _scanCts.Token;

        _remainingSeconds = 10;
        ScanProgressBar.Visibility = Visibility.Visible;
        ScanProgressBar.IsIndeterminate = true;
        ScanStatusText.Text = $"正在扫描附近未配对手机（剩余 {_remainingSeconds} 秒）…";
        RescanButton.Content = "停止扫描";

        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdownTimer.Tick += (_, _) =>
        {
            _remainingSeconds = Math.Max(0, _remainingSeconds - 1);
            if (_remainingSeconds > 0 && !_isPairing)
            {
                ScanStatusText.Text = $"正在扫描附近未配对手机（剩余 {_remainingSeconds} 秒，已发现 {_visibleDevices.Count} 台）…";
            }
        };
        _countdownTimer.Start();

        _ = Task.Run(async () =>
        {
            try
            {
                await BluetoothService.ScanNearbyUnpairedPhonesAsync(
                    TimeSpan.FromSeconds(10),
                    dev => Dispatcher.BeginInvoke(() => AddOrUpdateDevice(dev)),
                    ct).ConfigureAwait(false);
            }
            catch
            {
                // Ignore transient watcher exceptions
            }
            finally
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    StopCountdownTimer();
                    ScanProgressBar.Visibility = Visibility.Collapsed;
                    RescanButton.Content = "重新扫描 (10s)";
                    if (!_isPairing)
                    {
                        ScanStatusText.Text = _visibleDevices.Count > 0
                            ? $"扫描完成，共发现 {_visibleDevices.Count} 台可配对设备，点选你的手机开始配对。"
                            : "扫描完成，暂未发现可配对手机（请让手机停留在蓝牙设置界面后重试）。";
                    }
                    UpdateEmptyHint();
                });
            }
        }, ct);
    }

    private void StopScan()
    {
        StopCountdownTimer();
        var cts = Interlocked.Exchange(ref _scanCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private void StopCountdownTimer()
    {
        if (_countdownTimer is not null)
        {
            _countdownTimer.Stop();
            _countdownTimer = null;
        }
    }

    private void AddOrUpdateDevice(DiscoveredBluetoothDevice dev)
    {
        var idx = _allDiscovered.FindIndex(d => string.Equals(d.DeviceId, dev.DeviceId, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            _allDiscovered[idx] = dev;
        }
        else
        {
            _allDiscovered.Add(dev);
        }

        RebuildVisibleList();
    }

    private void RebuildVisibleList()
    {
        var showAccessories = ShowAccessoriesCheck.IsChecked == true;
        var selectedId = (DeviceListBox.SelectedItem as DiscoveredBluetoothDevice)?.DeviceId;

        var filtered = _allDiscovered
            .Where(d => showAccessories || !d.IsLikelyAccessory)
            .OrderBy(d => d.IsLikelyAccessory ? 1 : 0)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _visibleDevices.Clear();
        foreach (var item in filtered)
        {
            _visibleDevices.Add(item);
        }

        if (!string.IsNullOrEmpty(selectedId))
        {
            var match = _visibleDevices.FirstOrDefault(d => string.Equals(d.DeviceId, selectedId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                DeviceListBox.SelectedItem = match;
            }
        }

        UpdateEmptyHint();
    }

    private void UpdateEmptyHint()
    {
        EmptyHintText.Visibility = _visibleDevices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PairButton.IsEnabled = !_isPairing && DeviceListBox.SelectedItem is DiscoveredBluetoothDevice;
    }

    private void ShowAccessoriesCheck_Changed(object sender, RoutedEventArgs e)
    {
        RebuildVisibleList();
    }

    private void DeviceListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        PairButton.IsEnabled = !_isPairing && DeviceListBox.SelectedItem is DiscoveredBluetoothDevice;
    }

    private void DeviceListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (!_isPairing && DeviceListBox.SelectedItem is DiscoveredBluetoothDevice)
        {
            _ = PairSelectedDeviceAsync();
        }
    }

    private void RescanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isPairing) return;
        if (_scanCts is not null && !_scanCts.IsCancellationRequested)
        {
            StopScan();
            ScanProgressBar.Visibility = Visibility.Collapsed;
            RescanButton.Content = "重新扫描 (10s)";
            ScanStatusText.Text = $"已停止扫描（已发现 {_visibleDevices.Count} 台设备）。";
        }
        else
        {
            StartScan();
        }
    }

    private async void PairButton_Click(object sender, RoutedEventArgs e)
    {
        await PairSelectedDeviceAsync();
    }

    private async Task PairSelectedDeviceAsync()
    {
        if (_isPairing) return;
        if (DeviceListBox.SelectedItem is not DiscoveredBluetoothDevice target) return;

        StopScan();
        _isPairing = true;
        PairButton.IsEnabled = false;
        RescanButton.IsEnabled = false;
        DeviceListBox.IsEnabled = false;
        ScanProgressBar.Visibility = Visibility.Visible;
        ScanProgressBar.IsIndeterminate = true;
        ScanStatusText.Text = $"正在与「{target.Name}」建立蓝牙配对…";
        PairDetailText.Text = "请在手机屏幕上留意弹出的配对码确认框。";

        _pairCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            var (pairedItem, message) = await BluetoothService.PairWithDeviceAsync(
                target.DeviceId,
                confirmPinMatchAsync: pin => Dispatcher.InvokeAsync(() => ShowPinConfirmPrompt(target.Name, pin)).Task,
                onProgress: msg => Dispatcher.BeginInvoke(() => PairDetailText.Text = msg),
                ct: _pairCts.Token);

            if (pairedItem is not null)
            {
                PairedDevice = pairedItem;
                PairDetailText.Text = message;
                DialogResult = true;
                Close();
                return;
            }

            ScanStatusText.Text = $"配对未完成：{message}";
            PairDetailText.Text = "提示：如手机提示无法配对，可先在手机蓝牙删除旧电脑记录，或点左下角「Windows 蓝牙设置」完成配对。";
        }
        catch (Exception ex)
        {
            ScanStatusText.Text = $"配对异常：{ex.Message}";
        }
        finally
        {
            _isPairing = false;
            _pairCts?.Dispose();
            _pairCts = null;
            ScanProgressBar.Visibility = Visibility.Collapsed;
            RescanButton.IsEnabled = true;
            DeviceListBox.IsEnabled = true;
            PairButton.IsEnabled = DeviceListBox.SelectedItem is DiscoveredBluetoothDevice;
        }
    }

    private bool ShowPinConfirmPrompt(string deviceName, string pin)
    {
        var result = System.Windows.MessageBox.Show(
            this,
            $"正在与「{deviceName}」进行蓝牙安全配对。\n\n" +
            $"电脑端配对码：  {pin}\n\n" +
            $"请核对手机屏幕显示的 6 位配对码是否完全一致：\n" +
            $"1. 先在手机上点击「配对 / 允许」\n" +
            $"2. 再点击下方「是 (Y)」完成电脑端确认",
            "核对 6 位蓝牙配对码",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Question);
        return result == System.Windows.MessageBoxResult.Yes;
    }

    private void OpenWindowsBluetooth_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
        }
        catch { }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        StopScan();
        try { _pairCts?.Cancel(); } catch { }
    }
}
