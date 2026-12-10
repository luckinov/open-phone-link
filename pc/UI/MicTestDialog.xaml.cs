using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using PhoneBridgePc.Models;
using PhoneBridgePc.Services;
using Wpf.Ui.Controls;

namespace PhoneBridgePc.UI;

public partial class MicTestDialog : FluentWindow
{
    private readonly SettingsService _settings;
    private readonly Func<Task<(bool Ok, string Message, bool AutoStarted)>> _ensureMicStreamingAsync;
    private readonly Action<string>? _onSpeakerChanged;
    private bool _initializing = true;

    public MicTestDialog(
        SettingsService settings,
        IReadOnlyList<AudioDeviceInfo> physicalSpeakers,
        string virtualMicDisplayName,
        Func<Task<(bool Ok, string Message, bool AutoStarted)>> ensureMicStreamingAsync,
        Action<string>? onSpeakerChanged = null)
    {
        InitializeComponent();
        _settings = settings;
        _ensureMicStreamingAsync = ensureMicStreamingAsync;
        _onSpeakerChanged = onSpeakerChanged;

        VirtualMicInfoText.Text = string.IsNullOrWhiteSpace(virtualMicDisplayName)
            ? "未检测到虚拟声卡（请先在「拾音与声卡」安装或选择 VB-CABLE）"
            : virtualMicDisplayName;

        PlaybackSpeakerCombo.ItemsSource = physicalSpeakers;
        var current = physicalSpeakers.FirstOrDefault(d => d.Id == _settings.Current.SpeakerDeviceId)
            ?? physicalSpeakers.FirstOrDefault();
        if (current is not null)
        {
            PlaybackSpeakerCombo.SelectedItem = current;
        }

        _initializing = false;
    }

    private void PlaybackSpeakerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (PlaybackSpeakerCombo.SelectedItem is AudioDeviceInfo dev)
        {
            _settings.Current.SpeakerDeviceId = dev.Id;
            _settings.Save();
            _onSpeakerChanged?.Invoke(dev.Id);
        }
    }

    private async void StartTest_Click(object sender, RoutedEventArgs e)
    {
        StartTestButton.IsEnabled = false;
        ResultStatusText.SetResourceReference(
            System.Windows.Controls.TextBlock.ForegroundProperty,
            "TextFillColorPrimaryBrush");

        try
        {
            StartTestButton.Content = "开麦中…";
            ResultStatusText.Text = "● 正在检查并联动开启手机麦…";

            var (micOk, micMsg, autoStarted) = await _ensureMicStreamingAsync();
            if (!micOk)
            {
                ResultStatusText.Text = micMsg;
                ResultStatusText.SetResourceReference(
                    System.Windows.Controls.TextBlock.ForegroundProperty,
                    "SystemFillColorCautionBrush");
                return;
            }

            StartTestButton.Content = "录音中…";
            ResultStatusText.Text = autoStarted
                ? "● 已自动开启手机麦，正在录制 3 秒说话声，请对着手机正常说话…"
                : "● 正在从虚拟麦录制 3 秒说话声，请对着手机正常说话…";

            var playbackSpkId = (PlaybackSpeakerCombo.SelectedItem as AudioDeviceInfo)?.Id
                ?? _settings.Current.SpeakerDeviceId;

            var (ok, summary, savedPath) = await AudioOutputEngine.RecordAndPlaybackVirtualMicAsync(
                virtualRenderDeviceId: _settings.Current.OutputDeviceId,
                speakerDeviceId: playbackSpkId,
                onProgress: msg => Dispatcher.BeginInvoke(() =>
                {
                    ResultStatusText.Text = msg;
                    if (msg.StartsWith("▶"))
                    {
                        StartTestButton.Content = "回放中…";
                    }
                }));

            ResultStatusText.Text = savedPath is not null
                ? $"{summary}\n录音已保存：{savedPath}"
                : summary;
            ResultStatusText.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                ok ? "SystemFillColorSuccessBrush" : "SystemFillColorCautionBrush");
        }
        catch (Exception ex)
        {
            ResultStatusText.Text = $"试音异常：{ex.Message}";
            ResultStatusText.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                "SystemFillColorCautionBrush");
        }
        finally
        {
            StartTestButton.Content = "开始 3 秒试音";
            StartTestButton.IsEnabled = true;
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", AudioOutputEngine.RecordingsDirectory) { UseShellExecute = true });
        }
        catch { }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
