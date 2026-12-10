using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using PhoneBridgePc.Services;
using Wpf.Ui.Controls;

namespace PhoneBridgePc.UI;

public partial class InstallPhoneDialog : FluentWindow
{
    private readonly AdbService _adb;
    private readonly ApkShareServer _server = new();
    private ApkInfo? _apkInfo;
    private List<LanAddressCandidate> _lanCandidates = new();
    private bool _showingReleasesQr;
    private string _activeUrl = "";

    public InstallPhoneDialog(AdbService adb)
    {
        InitializeComponent();
        _adb = adb;
        _server.StatusChanged += msg => Dispatcher.BeginInvoke(() => ShareServerStatusText.Text = msg);
        Loaded += (_, _) => InitializeShareState();
    }

    private void InitializeShareState()
    {
        _apkInfo = ApkShareServer.LocateApk();
        _lanCandidates = ApkShareServer.GetLanIpv4Candidates();
        LanIpCombo.ItemsSource = _lanCandidates;
        if (_lanCandidates.Count > 0)
        {
            LanIpCombo.SelectedIndex = 0;
        }

        UpdateUsbStatusText();

        if (_apkInfo is null)
        {
            ApkStatusIcon.Symbol = SymbolRegular.Warning24;
            ApkStatusIcon.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "SystemFillColorCautionBrush");
            ApkTitleText.Text = "本机尚未放入内置手机端 APK（mobile\\OpenPhoneLink-Android.apk）";
            ApkDetailText.Text = "可直接扫下方 GitHub Releases 二维码下载手机端，或将 APK 放入程序 mobile\\ 目录后再打开本窗口。";
            UsbInstallButton.IsEnabled = false;
            OpenFolderButton.Content = "打开 mobile 目录";
            _showingReleasesQr = true;
            ToggleQrModeButton.Visibility = Visibility.Collapsed;
            RenderReleasesQr();
            return;
        }

        ApkStatusIcon.Symbol = SymbolRegular.CheckmarkCircle24;
        ApkStatusIcon.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "SystemFillColorSuccessBrush");
        ApkTitleText.Text = $"已就绪：{_apkInfo.FileName}（{_apkInfo.SizeLabel} · {_apkInfo.SourceTag}）";
        ApkDetailText.Text = $"更新时间：{_apkInfo.LastWriteTime:yyyy-MM-dd HH:mm}  |  路径：{_apkInfo.FilePath}";
        UsbInstallButton.IsEnabled = true;

        try
        {
            _server.Start(_apkInfo.FilePath);
            if (_lanCandidates.Count > 0)
            {
                _showingReleasesQr = false;
                RenderLanQr();
            }
            else
            {
                _showingReleasesQr = true;
                ShareServerStatusText.Text = "未检测到可用的局域网 IPv4 地址，已切换为 GitHub Releases 二维码（也可使用方式 2/3 安装）。";
                RenderReleasesQr();
            }
        }
        catch (Exception ex)
        {
            _showingReleasesQr = true;
            ShareServerStatusText.Text = $"启动局域网下载服务失败：{ex.Message}，已切换为 GitHub Releases 二维码。";
            RenderReleasesQr();
        }
    }

    private void UpdateUsbStatusText()
    {
        var snap = _adb.Snapshot;
        if (snap.StatusCode == "ready" && !string.IsNullOrEmpty(snap.ActiveSerial))
        {
            var dev = snap.Devices.FirstOrDefault(d => d.Serial == snap.ActiveSerial);
            UsbInstallStatusText.Text = $"已检测到 USB 手机：{dev?.DisplayName ?? snap.ActiveSerial}，点下方按钮直接推送安装。";
        }
        else
        {
            UsbInstallStatusText.Text = "当前未检测到已授权 USB 手机（插上数据线并允许 USB 调试后即可一键推送安装）。";
        }
    }

    private void RenderLanQr()
    {
        var selectedIp = (LanIpCombo.SelectedItem as LanAddressCandidate)?.IpAddress
            ?? _lanCandidates.FirstOrDefault()?.IpAddress;
        if (string.IsNullOrWhiteSpace(selectedIp) || !_server.IsRunning)
        {
            RenderReleasesQr();
            return;
        }

        _activeUrl = _server.BuildDownloadUrl(selectedIp);
        QrCodeImage.Source = ApkShareServer.RenderQrCode(_activeUrl);
        DownloadUrlText.Text = _activeUrl;
        NicSelectorPanel.Visibility = _lanCandidates.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        QrSubtitleText.Text = "手机与电脑连在同一 WiFi / 局域网，用手机相机或浏览器扫码即可免数据线下载 APK";
        ToggleQrModeButton.Content = "切 GitHub 二维码";
        ShareServerStatusText.Text = $"✓ 局域网临时下载服务已启动（端口 {_server.Port}，免管理员权限），关闭窗口自动释放。";
    }

    private void RenderReleasesQr()
    {
        _activeUrl = ApkShareServer.GitHubReleasesUrl;
        QrCodeImage.Source = ApkShareServer.RenderQrCode(_activeUrl);
        DownloadUrlText.Text = _activeUrl;
        NicSelectorPanel.Visibility = Visibility.Collapsed;
        QrSubtitleText.Text = "手机扫码打开 OpenPhoneLink GitHub Releases 页面，直接下载最新 Android APK 安装";
        ToggleQrModeButton.Content = "切局域网扫码";
        if (_apkInfo is null)
        {
            ShareServerStatusText.Text = "当前展示 GitHub Releases 下载二维码；放入本地 APK 后即可免外网局域网高速扫码安装。";
        }
    }

    private void LanIpCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_showingReleasesQr && _server.IsRunning)
        {
            RenderLanQr();
        }
    }

    private void ToggleQrModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_apkInfo is null) return;
        _showingReleasesQr = !_showingReleasesQr;
        if (_showingReleasesQr)
        {
            RenderReleasesQr();
        }
        else
        {
            RenderLanQr();
        }
    }

    private void CopyUrlButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_activeUrl)) return;
        try
        {
            System.Windows.Clipboard.SetText(_activeUrl);
            ShareServerStatusText.Text = $"✓ 已复制链接：{_activeUrl}";
        }
        catch { }
    }

    private async void UsbInstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (_apkInfo is null) return;

        UsbInstallButton.IsEnabled = false;
        UsbInstallButton.Content = "正在推送安装…";
        UsbInstallStatusText.Text = "正在通过 ADB 推送安装 APK，如手机弹出安装确认请点「允许」…";

        try
        {
            var (ok, msg) = await _adb.InstallApkAsync(_apkInfo.FilePath);
            UsbInstallStatusText.Text = msg;
            if (ok)
            {
                await _adb.LaunchPhoneAppAsync();
            }
        }
        catch (Exception ex)
        {
            UsbInstallStatusText.Text = $"USB 安装异常：{ex.Message}";
        }
        finally
        {
            UsbInstallButton.Content = "USB 一键安装到手机";
            UsbInstallButton.IsEnabled = _apkInfo is not null;
        }
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_apkInfo is not null && File.Exists(_apkInfo.FilePath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_apkInfo.FilePath}\"") { UseShellExecute = true });
                return;
            }

            var mobileDir = Path.Combine(AppContext.BaseDirectory, "mobile");
            Directory.CreateDirectory(mobileDir);
            Process.Start(new ProcessStartInfo("explorer.exe", mobileDir) { UseShellExecute = true });
        }
        catch { }
    }

    private void OpenReleasesButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(ApkShareServer.GitHubReleasesUrl) { UseShellExecute = true });
        }
        catch { }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _server.Dispose();
    }
}
