using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using PhoneBridgePc.Services;
using Wpf.Ui.Controls;

namespace PhoneBridgePc.UI;

public partial class UpdateDialog : FluentWindow
{
    private UpdateCheckResult? _result;
    private CancellationTokenSource? _cts;
    private bool _downloading;

    public UpdateCheckResult? LatestResult => _result;

    public UpdateDialog(UpdateCheckResult? initialResult = null)
    {
        InitializeComponent();
        UpdateVersionText.Text = $"当前版本：v{UpdateCheckService.CurrentVersion}";

        if (initialResult is not null)
        {
            ApplyResult(initialResult);
        }
        else
        {
            Loaded += async (_, _) => await RunCheckAsync();
        }
    }

    private async Task RunCheckAsync()
    {
        CancelPending();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        RecheckButton.IsEnabled = false;
        DownloadInstallButton.Visibility = Visibility.Collapsed;
        DownloadProgressPanel.Visibility = Visibility.Visible;
        DownloadProgressBar.IsIndeterminate = true;
        DownloadStatusText.Text = "正在向 GitHub Releases 查询最新版本…";
        UpdateHeadlineText.Text = "正在检查更新…";
        UpdateStatusIcon.Symbol = SymbolRegular.ArrowSync20;
        ReleaseNotesText.Text = "正在获取最新版本号与更新日志，请稍候…";

        try
        {
            var res = await UpdateCheckService.CheckForUpdatesAsync(ct);
            if (!ct.IsCancellationRequested)
            {
                ApplyResult(res);
            }
        }
        finally
        {
            RecheckButton.IsEnabled = true;
            if (!_downloading)
            {
                DownloadProgressPanel.Visibility = Visibility.Collapsed;
                DownloadProgressBar.IsIndeterminate = false;
            }
        }
    }

    private void ApplyResult(UpdateCheckResult res)
    {
        _result = res;
        var green = new SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 185, 129));
        var amber = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11));
        var blue = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248));

        if (!res.Success)
        {
            UpdateStatusIcon.Symbol = SymbolRegular.Warning20;
            UpdateStatusIcon.Foreground = amber;
            UpdateHeadlineText.Text = "检查更新失败";
            UpdateVersionText.Text = $"当前版本：v{res.CurrentVersion}";
            ReleaseNotesText.Text = res.Message;
            DownloadInstallButton.Visibility = Visibility.Collapsed;
            return;
        }

        if (res.HasUpdate)
        {
            UpdateStatusIcon.Symbol = SymbolRegular.ArrowDownload20;
            UpdateStatusIcon.Foreground = blue;
            UpdateHeadlineText.Text = $"发现新版本：v{res.LatestVersion}";
            UpdateVersionText.Text = $"当前版本：v{res.CurrentVersion}  →  最新版本：v{res.LatestVersion}";
            ReleaseNotesText.Text = res.ReleaseNotes;
            DownloadInstallButton.Visibility = !string.IsNullOrWhiteSpace(res.SetupDownloadUrl)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        else
        {
            UpdateStatusIcon.Symbol = SymbolRegular.CheckmarkCircle20;
            UpdateStatusIcon.Foreground = green;
            UpdateHeadlineText.Text = "当前已是最新版本";
            UpdateVersionText.Text = $"当前版本：v{res.CurrentVersion}（GitHub 最新：v{res.LatestVersion}）";
            ReleaseNotesText.Text = string.IsNullOrWhiteSpace(res.ReleaseNotes)
                ? "无需升级，感谢使用手机互联 · OpenPhoneLink！"
                : res.ReleaseNotes;
            DownloadInstallButton.Visibility = Visibility.Collapsed;
        }
    }

    private async void RecheckButton_Click(object sender, RoutedEventArgs e)
    {
        if (_downloading) return;
        await RunCheckAsync();
    }

    private async void DownloadInstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (_downloading || _result is null || string.IsNullOrWhiteSpace(_result.SetupDownloadUrl)) return;

        CancelPending();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _downloading = true;
        DownloadInstallButton.IsEnabled = false;
        RecheckButton.IsEnabled = false;
        DownloadProgressPanel.Visibility = Visibility.Visible;
        DownloadProgressBar.IsIndeterminate = true;
        DownloadStatusText.Text = "正在连接 GitHub 下载安装包…";

        try
        {
            var (ok, msg) = await UpdateCheckService.DownloadAndLaunchInstallerAsync(
                _result.SetupDownloadUrl,
                _result.SetupFileName,
                onProgress: (pct, text) => Dispatcher.BeginInvoke(() =>
                {
                    DownloadStatusText.Text = text;
                    if (pct < 0)
                    {
                        DownloadProgressBar.IsIndeterminate = true;
                    }
                    else
                    {
                        DownloadProgressBar.IsIndeterminate = false;
                        DownloadProgressBar.Value = pct;
                    }
                }),
                ct);

            DownloadStatusText.Text = msg;
            if (ok)
            {
                DownloadProgressBar.IsIndeterminate = false;
                DownloadProgressBar.Value = 100;
                Close();
            }
        }
        finally
        {
            _downloading = false;
            DownloadInstallButton.IsEnabled = true;
            RecheckButton.IsEnabled = true;
        }
    }

    private void OpenReleasePageButton_Click(object sender, RoutedEventArgs e)
    {
        var url = _result?.ReleasePageUrl;
        if (string.IsNullOrWhiteSpace(url)) url = UpdateCheckService.LatestWebUrl;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch { }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        CancelPending();
    }

    private void CancelPending()
    {
        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
        _cts = null;
    }
}
