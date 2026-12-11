using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using PhoneBridgePc.Models;

namespace PhoneBridgePc.UI;

public sealed class TrayManager : IDisposable
{
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool DestroyIcon(IntPtr handle);

    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _openWindowItem;
    private readonly ToolStripMenuItem _quickMicItem;
    private readonly ToolStripMenuItem _muteItem;
    private readonly ToolStripMenuItem _playbackItem;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly Icon _idleIcon;
    private readonly Icon _streamingIcon;
    private readonly Icon _mutedIcon;
    private string _micKeyLabel = "Ctrl+Alt+Q";
    private string _windowKeyLabel = "Ctrl+Alt+P";
    private string _playbackKeyLabel = "Ctrl+Alt+S";

    public event Action? OpenWindowRequested;
    public event Action? QuickMicRequested;
    public event Action? ToggleMuteRequested;
    public event Action? TogglePlaybackRequested;
    public event Action<bool>? AutoStartToggled;
    public event Action? CheckUpdateRequested;
    public event Action? ExitRequested;

    public TrayManager()
    {
        _idleIcon = CreateTrayIcon(badgeColor: null);
        _streamingIcon = CreateTrayIcon(badgeColor: Color.FromArgb(16, 185, 129));
        _mutedIcon = CreateTrayIcon(badgeColor: Color.FromArgb(245, 158, 11));

        var menu = new ContextMenuStrip();
        _statusItem = new ToolStripMenuItem("手机互联 · 未连接") { Enabled = false };
        _openWindowItem = new ToolStripMenuItem($"显示 / 隐藏主窗口 ({_windowKeyLabel})", null, (_, _) => OpenWindowRequested?.Invoke());
        _quickMicItem = new ToolStripMenuItem($"开启手机麦 ({_micKeyLabel})", null, (_, _) => QuickMicRequested?.Invoke());
        _muteItem = new ToolStripMenuItem("静音手机麦", null, (_, _) => ToggleMuteRequested?.Invoke());
        _playbackItem = new ToolStripMenuItem($"开关手机声 ({_playbackKeyLabel})", null, (_, _) => TogglePlaybackRequested?.Invoke());
        _autoStartItem = new ToolStripMenuItem("开机静默驻留托盘")
        {
            CheckOnClick = true,
            Checked = PhoneBridgePc.Services.AutoStartService.IsEnabled()
        };
        _autoStartItem.Click += (_, _) => AutoStartToggled?.Invoke(_autoStartItem.Checked);

        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_openWindowItem);
        menu.Items.Add(_quickMicItem);
        menu.Items.Add(_muteItem);
        menu.Items.Add(_playbackItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_autoStartItem);
        menu.Items.Add("检查更新…", null, (_, _) => CheckUpdateRequested?.Invoke());
        menu.Items.Add("退出手机互联", null, (_, _) => ExitRequested?.Invoke());

        _notifyIcon = new NotifyIcon
        {
            Icon = _idleIcon,
            Text = "手机互联 · OpenPhoneLink（未连接）",
            Visible = true,
            ContextMenuStrip = menu
        };
        _notifyIcon.DoubleClick += (_, _) => OpenWindowRequested?.Invoke();
    }

    public void SetHotkeyLabels(string? micKey, string? windowKey, string? playbackKey)
    {
        if (!string.IsNullOrWhiteSpace(micKey)) _micKeyLabel = micKey;
        if (!string.IsNullOrWhiteSpace(windowKey)) _windowKeyLabel = windowKey;
        if (!string.IsNullOrWhiteSpace(playbackKey)) _playbackKeyLabel = playbackKey;
        _openWindowItem.Text = $"显示 / 隐藏主窗口 ({_windowKeyLabel})";
        _quickMicItem.Text = $"开启手机麦 ({_micKeyLabel})";
        _playbackItem.Text = $"开关手机声 ({_playbackKeyLabel})";
    }

    public void SyncAutoStartChecked(bool enabled)
    {
        _autoStartItem.Checked = enabled;
    }

    public void ShowBalloon(string title, string message, ToolTipIcon icon = ToolTipIcon.Info)
    {
        try
        {
            _notifyIcon.ShowBalloonTip(2200, title, message, icon);
        }
        catch
        {
            // Ignore shell notification errors
        }
    }

    public void UpdateDualState(
        bool micActive,
        bool micMuted,
        bool playbackActive,
        bool isConnecting,
        string summaryLabel)
    {
        if (micActive && micMuted)
        {
            _notifyIcon.Icon = _mutedIcon;
            _muteItem.Text = "取消静音手机麦";
        }
        else if (micActive || playbackActive)
        {
            _notifyIcon.Icon = _streamingIcon;
            _muteItem.Text = micMuted ? "取消静音手机麦" : "静音手机麦";
        }
        else
        {
            _notifyIcon.Icon = _idleIcon;
            _muteItem.Text = micMuted ? "取消静音手机麦" : "静音手机麦";
        }

        _quickMicItem.Text = micActive
            ? $"关闭手机麦 ({_micKeyLabel})"
            : $"开启手机麦 ({_micKeyLabel})";
        _playbackItem.Text = playbackActive
            ? $"关闭手机声 ({_playbackKeyLabel})"
            : $"开启手机声 ({_playbackKeyLabel})";

        var label = string.IsNullOrWhiteSpace(summaryLabel)
            ? (isConnecting ? "手机互联 · 正在连接…" : "手机互联 · 待命")
            : $"手机互联 · {summaryLabel}";

        _statusItem.Text = label;
        _notifyIcon.Text = label.Length > 63 ? label[..63] : label;
    }

    public void UpdateState(ConnectionState state, bool muted, string? deviceName)
    {
        if (muted)
        {
            _notifyIcon.Icon = _mutedIcon;
            _muteItem.Text = "取消静音";
            _quickMicItem.Text = $"关闭手机麦 ({_micKeyLabel})";
        }
        else if (state == ConnectionState.Streaming)
        {
            _notifyIcon.Icon = _streamingIcon;
            _muteItem.Text = "静音手机麦";
            _quickMicItem.Text = $"关闭手机麦 ({_micKeyLabel})";
        }
        else
        {
            _notifyIcon.Icon = _idleIcon;
            _muteItem.Text = "静音手机麦";
            _quickMicItem.Text = $"开启手机麦 ({_micKeyLabel})";
        }

        var label = state switch
        {
            ConnectionState.Streaming => muted
                ? $"手机互联 · 手机麦已静音 ({deviceName ?? "手机"})"
                : $"手机互联 · 手机麦运行中 ({deviceName ?? "手机"})",
            ConnectionState.Connected => $"手机互联 · 已连接 ({deviceName ?? "手机"})",
            ConnectionState.Connecting => "手机互联 · 正在连接…",
            _ => "手机互联 · 未连接"
        };

        _statusItem.Text = label;
        _notifyIcon.Text = label.Length > 63 ? label[..63] : label;
    }

    private static Icon CreateTrayIcon(Color? badgeColor)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        var loadedIcon = false;
        try
        {
            var res = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.png"));
            if (res?.Stream is not null)
            {
                using var stream = res.Stream;
                using var src = Image.FromStream(stream);
                g.DrawImage(src, 0, 0, 32, 32);
                loadedIcon = true;
            }
        }
        catch
        {
            // Fall through to vector fallback
        }

        if (!loadedIcon)
        {
            using var bg = new SolidBrush(Color.FromArgb(2, 132, 199));
            g.FillEllipse(bg, 1, 1, 30, 30);
        }

        if (badgeColor.HasValue)
        {
            // Crisp bottom-right status dot with dark ring for contrast on any taskbar
            using var ring = new SolidBrush(Color.FromArgb(15, 23, 42));
            using var dot = new SolidBrush(badgeColor.Value);
            g.FillEllipse(ring, 19, 19, 13, 13);
            g.FillEllipse(dot, 21, 21, 9, 9);
        }

        var hIcon = bmp.GetHicon();
        try
        {
            return (Icon)Icon.FromHandle(hIcon).Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _idleIcon.Dispose();
        _streamingIcon.Dispose();
        _mutedIcon.Dispose();
    }
}
