using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace PhoneBridgePc.Services;

/// <summary>
/// Registers system-wide Windows hotkeys on a dedicated WPF HwndSource message window so
/// hotkeys keep working reliably even when MainWindow is hidden in the system tray,
/// with automatic conflict fallback when another app already owns a key combo.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;

    private const int IdQuickMic = 0x50B1;
    private const int IdToggleWindow = 0x50B2;
    private const int IdTogglePlayback = 0x50B3;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly HwndSource _hwndSource;
    private bool _disposed;

    public string? QuickMicHotkeyLabel { get; private set; }
    public string? ToggleWindowHotkeyLabel { get; private set; }
    public string? TogglePlaybackHotkeyLabel { get; private set; }

    public event Action? QuickMicPressed;
    public event Action? ToggleWindowPressed;
    public event Action? TogglePlaybackPressed;

    public GlobalHotkeyService()
    {
        var p = new HwndSourceParameters("PhoneBridgePc_HotkeySink")
        {
            Width = 0,
            Height = 0,
            PositionX = -32000,
            PositionY = -32000,
            WindowStyle = 0
        };
        _hwndSource = new HwndSource(p);
        _hwndSource.AddHook(WndProc);

        QuickMicHotkeyLabel = TryRegisterFirstAvailable(IdQuickMic, new (string Label, uint Mod, uint Vk)[]
        {
            ("Ctrl+Alt+Q", ModControl | ModAlt, (uint)'Q'),
            ("Ctrl+Alt+F9", ModControl | ModAlt, 0x78),
            ("Ctrl+Shift+F9", ModControl | ModShift, 0x78),
            ("Ctrl+Alt+M", ModControl | ModAlt, (uint)'M'),
        });

        ToggleWindowHotkeyLabel = TryRegisterFirstAvailable(IdToggleWindow, new (string Label, uint Mod, uint Vk)[]
        {
            ("Ctrl+Alt+P", ModControl | ModAlt, (uint)'P'),
            ("Ctrl+Alt+F10", ModControl | ModAlt, 0x79),
            ("Ctrl+Shift+F10", ModControl | ModShift, 0x79),
        });

        TogglePlaybackHotkeyLabel = TryRegisterFirstAvailable(IdTogglePlayback, new (string Label, uint Mod, uint Vk)[]
        {
            ("Ctrl+Alt+S", ModControl | ModAlt, (uint)'S'),
            ("Ctrl+Alt+F11", ModControl | ModAlt, 0x7A),
            ("Ctrl+Shift+F11", ModControl | ModShift, 0x7A),
        });
    }

    private string? TryRegisterFirstAvailable(int id, (string Label, uint Mod, uint Vk)[] candidates)
    {
        foreach (var c in candidates)
        {
            if (RegisterHotKey(_hwndSource.Handle, id, c.Mod | ModNoRepeat, c.Vk))
            {
                return c.Label;
            }
        }
        return null;
    }

    public string SummaryText
    {
        get
        {
            var items = new List<string>();
            if (!string.IsNullOrEmpty(QuickMicHotkeyLabel)) items.Add($"{QuickMicHotkeyLabel} 手机麦");
            if (!string.IsNullOrEmpty(TogglePlaybackHotkeyLabel)) items.Add($"{TogglePlaybackHotkeyLabel} 手机声");
            if (!string.IsNullOrEmpty(ToggleWindowHotkeyLabel)) items.Add($"{ToggleWindowHotkeyLabel} 主窗口");
            return items.Count > 0
                ? "快捷键：" + string.Join(" · ", items)
                : "全局快捷键均被其他软件占用";
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            var id = wParam.ToInt32();
            switch (id)
            {
                case IdQuickMic:
                    QuickMicPressed?.Invoke();
                    handled = true;
                    break;
                case IdToggleWindow:
                    ToggleWindowPressed?.Invoke();
                    handled = true;
                    break;
                case IdTogglePlayback:
                    TogglePlaybackPressed?.Invoke();
                    handled = true;
                    break;
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_hwndSource.Handle != IntPtr.Zero)
            {
                if (!string.IsNullOrEmpty(QuickMicHotkeyLabel)) UnregisterHotKey(_hwndSource.Handle, IdQuickMic);
                if (!string.IsNullOrEmpty(ToggleWindowHotkeyLabel)) UnregisterHotKey(_hwndSource.Handle, IdToggleWindow);
                if (!string.IsNullOrEmpty(TogglePlaybackHotkeyLabel)) UnregisterHotKey(_hwndSource.Handle, IdTogglePlayback);
            }
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
        }
        catch
        {
            // Ignore cleanup errors on exit
        }
    }
}
