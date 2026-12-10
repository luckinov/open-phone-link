using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using PhoneBridgePc.Models;

namespace PhoneBridgePc.Services;

public sealed class AdbService : IDisposable
{
    private readonly SettingsService _settings;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _pollLock = new(1, 1);

    private string? _preferredSerial;
    private string? _forwardedSerial;
    private AdbStateSnapshot _snapshot;

    public event Action<AdbStateSnapshot>? StateChanged;

    public AdbService(SettingsService settings)
    {
        _settings = settings;
        _snapshot = new AdbStateSnapshot(
            AdbAvailable: false,
            ResolvedAdbPath: "",
            StatusCode: "checking",
            StatusMessage: "正在检测 USB / ADB 设备…",
            Devices: Array.Empty<AdbDeviceInfo>(),
            ActiveSerial: null);
    }

    public AdbStateSnapshot Snapshot => _snapshot;

    public void Start()
    {
        _ = Task.Run(PollLoopAsync);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _pollLock.Dispose();
        _cts.Dispose();
    }

    public async Task<AdbStateSnapshot> RefreshNowAsync(bool forceReforward = false)
    {
        if (forceReforward)
        {
            _forwardedSerial = null;
        }
        await PollOnceAsync().ConfigureAwait(false);
        return _snapshot;
    }

    public async Task<AdbStateSnapshot> SelectDeviceAsync(string serial)
    {
        _preferredSerial = serial;
        _forwardedSerial = null;
        await PollOnceAsync().ConfigureAwait(false);
        return _snapshot;
    }

    public async Task<(bool Ok, string Message)> EnsureForwardAsync(int localPort = BridgeConstants.DefaultTcpPort)
    {
        var adb = ResolveAdbPath(_settings.Current.CustomAdbPath);
        if (string.IsNullOrEmpty(adb))
        {
            return (false, "未找到 adb.exe，请安装 Android Platform-Tools");
        }

        await PollOnceAsync().ConfigureAwait(false);
        var serial = _snapshot.ActiveSerial;
        if (string.IsNullOrEmpty(serial) || _snapshot.StatusCode != "ready")
        {
            return (false, _snapshot.StatusMessage);
        }

        var (code, stdout, stderr) = await RunProcessAsync(
            adb,
            $"-s \"{serial}\" forward tcp:{localPort} tcp:{BridgeConstants.DefaultTcpPort}",
            4000).ConfigureAwait(false);

        if (code == 0)
        {
            _forwardedSerial = serial;
            return (true, $"ADB 端口转发就绪 (127.0.0.1:{localPort} → {serial})");
        }

        var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        return (false, $"ADB 转发失败：{detail.Trim()}");
    }

    public async Task<(bool Ok, string Message)> LaunchPhoneAppAsync()
    {
        var adb = ResolveAdbPath(_settings.Current.CustomAdbPath);
        if (string.IsNullOrEmpty(adb))
        {
            return (false, "未找到 adb.exe，请先安装 Android SDK Platform-Tools");
        }

        var serial = _snapshot.ActiveSerial;
        if (string.IsNullOrEmpty(serial))
        {
            return (false, "当前没有检测到可用的 USB 手机设备");
        }

        var (code, stdout, stderr) = await RunProcessAsync(
            adb,
            $"-s \"{serial}\" shell am start -n {BridgeConstants.AndroidActivity} --ez auto_start true",
            6000).ConfigureAwait(false);

        if (code == 0 && !stdout.Contains("Error", StringComparison.OrdinalIgnoreCase))
        {
            await EnsureForwardAsync().ConfigureAwait(false);
            return (true, "已拉起手机端「手机互联」");
        }

        var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        if (detail.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("unable to resolve", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "手机尚未安装「手机互联（OpenPhoneLink）」App，请先用 Android Studio 打开 projects/android/phone-bridge 并点 Run");
        }
        return (false, $"拉起失败：{detail.Trim()}");
    }

    public sealed record PhoneBluetoothInfo(
        string Serial,
        string BluetoothName,
        string ModelName,
        string? BluetoothMac,
        bool WasBluetoothJustEnabled);

    /// <summary>
    /// Over an active USB ADB connection, gathers the phone's Bluetooth name & MAC address,
    /// turns on phone Bluetooth if disabled, grants BLUETOOTH_CONNECT if possible, and ensures PhoneBridge is running.
    /// </summary>
    public async Task<(bool Ok, PhoneBluetoothInfo? Info, string Message)> PreparePhoneForBluetoothAsync()
    {
        var adb = ResolveAdbPath(_settings.Current.CustomAdbPath);
        if (string.IsNullOrEmpty(adb))
        {
            return (false, null, "未找到 adb.exe");
        }

        await PollOnceAsync().ConfigureAwait(false);
        var serial = _snapshot.ActiveSerial;
        if (string.IsNullOrEmpty(serial) || _snapshot.StatusCode != "ready")
        {
            return (false, null, "未检测到已授权的 USB 手机，请先插上数据线");
        }

        var activeDev = _snapshot.Devices.FirstOrDefault(d => d.Serial == serial);
        var modelName = activeDev?.Model ?? "";

        // 1. Check & enable phone Bluetooth if OFF
        var (_, btOnOut, _) = await RunProcessAsync(adb, $"-s \"{serial}\" shell settings get global bluetooth_on", 3000).ConfigureAwait(false);
        var justEnabled = false;
        if (btOnOut.Trim() == "0")
        {
            await RunProcessAsync(adb, $"-s \"{serial}\" shell cmd bluetooth_manager enable", 3000).ConfigureAwait(false);
            await RunProcessAsync(adb, $"-s \"{serial}\" shell svc bluetooth enable", 3000).ConfigureAwait(false);
            justEnabled = true;
            await Task.Delay(1500).ConfigureAwait(false);
        }

        // 2. Best-effort grant BLUETOOTH_CONNECT so PhoneBridge RFCOMM server can bind without user missing permission
        await RunProcessAsync(adb, $"-s \"{serial}\" shell pm grant {BridgeConstants.AndroidPackage} android.permission.BLUETOOTH_CONNECT", 3000).ConfigureAwait(false);

        // 3. Read Bluetooth friendly name & MAC address (dumpsys bluetooth_manager has the exact live name & MAC on ColorOS/Android 12+)
        string? dumpName = null;
        string? btMac = null;
        var (_, dumpOut, _) = await RunProcessAsync(adb, $"-s \"{serial}\" shell dumpsys bluetooth_manager", 5000).ConfigureAwait(false);
        foreach (var rawLine in dumpOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(dumpName) &&
                trimmed.StartsWith("name:", StringComparison.OrdinalIgnoreCase))
            {
                var n = trimmed["name:".Length..].Trim();
                if (!string.IsNullOrWhiteSpace(n) && !string.Equals(n, "null", StringComparison.OrdinalIgnoreCase))
                {
                    dumpName = n;
                }
            }
            if (string.IsNullOrWhiteSpace(btMac) &&
                (trimmed.StartsWith("address:", StringComparison.OrdinalIgnoreCase) ||
                 trimmed.Contains("BluetoothAddress", StringComparison.OrdinalIgnoreCase) ||
                 trimmed.StartsWith("mAddress:", StringComparison.OrdinalIgnoreCase)))
            {
                btMac = ExtractValidMac(trimmed);
            }
            if (!string.IsNullOrWhiteSpace(dumpName) && !string.IsNullOrWhiteSpace(btMac)) break;
        }

        var btName = dumpName ?? "";
        if (string.IsNullOrWhiteSpace(btName))
        {
            btName = await ReadFirstNonEmptyShellAsync(adb, serial, new[]
            {
                "settings get secure bluetooth_name",
                "getprop persist.sys.device_name",
                "getprop ro.vivo.market.name",
                "getprop ro.vendor.oplus.market.name",
                "getprop ro.product.marketname",
                "getprop ro.product.model"
            }).ConfigureAwait(false);
        }
        if (string.IsNullOrWhiteSpace(btName))
        {
            btName = modelName;
        }

        if (string.IsNullOrWhiteSpace(btMac))
        {
            var (_, macSettingOut, _) = await RunProcessAsync(adb, $"-s \"{serial}\" shell settings get secure bluetooth_address", 3000).ConfigureAwait(false);
            btMac = ExtractValidMac(macSettingOut);
        }

        // 4. Ensure PhoneBridge app & RFCOMM listener are started
        await LaunchPhoneAppAsync().ConfigureAwait(false);

        var info = new PhoneBluetoothInfo(serial, btName.Trim(), modelName, btMac, justEnabled);
        return (true, info, $"已读取手机蓝牙：{info.BluetoothName}" + (btMac is not null ? $" ({btMac})" : ""));
    }

    public async Task RequestPhoneBluetoothDiscoverableAsync()
    {
        var adb = ResolveAdbPath(_settings.Current.CustomAdbPath);
        var serial = _snapshot.ActiveSerial;
        if (string.IsNullOrEmpty(adb) || string.IsNullOrEmpty(serial)) return;

        await RunProcessAsync(
            adb,
            $"-s \"{serial}\" shell am start -a android.bluetooth.adapter.action.REQUEST_DISCOVERABLE --ei android.bluetooth.adapter.extra.DISCOVERABLE_DURATION 120",
            4000).ConfigureAwait(false);
    }

    private static async Task<string> ReadFirstNonEmptyShellAsync(string adb, string serial, string[] commands)
    {
        foreach (var cmd in commands)
        {
            var (code, stdout, _) = await RunProcessAsync(adb, $"-s \"{serial}\" shell {cmd}", 2500).ConfigureAwait(false);
            if (code == 0)
            {
                var val = stdout.Trim();
                if (!string.IsNullOrWhiteSpace(val) &&
                    !string.Equals(val, "null", StringComparison.OrdinalIgnoreCase))
                {
                    return val;
                }
            }
        }
        return "";
    }

    private static string? ExtractValidMac(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = Regex.Match(text, @"([0-9A-Fa-f]{2}:){5}[0-9A-Fa-f]{2}");
        if (!m.Success) return null;
        var mac = m.Value.ToLowerInvariant();
        if (mac is "02:00:00:00:00:00" or "00:00:00:00:00:00") return null;
        return mac;
    }

    private async Task PollLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync().ConfigureAwait(false);
            }
            catch
            {
                // Keep polling
            }

            try
            {
                await Task.Delay(2500, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task PollOnceAsync()
    {
        if (!await _pollLock.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            var adb = ResolveAdbPath(_settings.Current.CustomAdbPath);
            if (string.IsNullOrEmpty(adb))
            {
                UpdateSnapshot(new AdbStateSnapshot(
                    AdbAvailable: false,
                    ResolvedAdbPath: "",
                    StatusCode: "no_adb",
                    StatusMessage: "未找到 adb.exe（WiFi 模式仍可直接使用，USB 模式需安装 Platform-Tools）",
                    Devices: Array.Empty<AdbDeviceInfo>(),
                    ActiveSerial: null));
                return;
            }

            var (code, stdout, stderr) = await RunProcessAsync(adb, "devices -l", 5000).ConfigureAwait(false);
            if (code != 0)
            {
                UpdateSnapshot(new AdbStateSnapshot(
                    AdbAvailable: false,
                    ResolvedAdbPath: adb,
                    StatusCode: "no_adb",
                    StatusMessage: $"执行 adb 失败：{stderr.Trim()}",
                    Devices: Array.Empty<AdbDeviceInfo>(),
                    ActiveSerial: null));
                return;
            }

            var devices = ParseDevices(stdout);
            if (devices.Count == 0)
            {
                _forwardedSerial = null;
                UpdateSnapshot(new AdbStateSnapshot(
                    AdbAvailable: true,
                    ResolvedAdbPath: adb,
                    StatusCode: "no_device",
                    StatusMessage: "未检测到 USB 手机：请插上数据线并开启手机「USB 调试」",
                    Devices: devices,
                    ActiveSerial: null));
                return;
            }

            var ready = devices.Where(d => d.State == "device").ToList();
            if (ready.Count == 0)
            {
                _forwardedSerial = null;
                var first = devices[0];
                var unauth = first.State == "unauthorized";
                UpdateSnapshot(new AdbStateSnapshot(
                    AdbAvailable: true,
                    ResolvedAdbPath: adb,
                    StatusCode: unauth ? "unauthorized" : "offline",
                    StatusMessage: unauth
                        ? $"检测到 {first.Serial}，请在手机上点击「允许 USB 调试」"
                        : $"设备 {first.Serial} 状态为 {first.State}，请重插数据线",
                    Devices: devices,
                    ActiveSerial: first.Serial));
                return;
            }

            // Prefer real physical phones over Android Studio emulators (emulator-*)
            var orderedReady = ready
                .OrderBy(d => d.Serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ToList();
            var active = orderedReady.FirstOrDefault(d => d.Serial == _preferredSerial) ?? orderedReady[0];
            _preferredSerial = active.Serial;

            if (_forwardedSerial != active.Serial)
            {
                await RunProcessAsync(
                    adb,
                    $"-s \"{active.Serial}\" forward tcp:{BridgeConstants.DefaultTcpPort} tcp:{BridgeConstants.DefaultTcpPort}",
                    4000).ConfigureAwait(false);
                _forwardedSerial = active.Serial;
            }

            UpdateSnapshot(new AdbStateSnapshot(
                AdbAvailable: true,
                ResolvedAdbPath: adb,
                StatusCode: "ready",
                StatusMessage: $"USB 就绪 · {active.DisplayName}",
                Devices: devices,
                ActiveSerial: active.Serial));
        }
        finally
        {
            _pollLock.Release();
        }
    }

    private void UpdateSnapshot(AdbStateSnapshot next)
    {
        var changed = _snapshot.StatusCode != next.StatusCode
            || _snapshot.ActiveSerial != next.ActiveSerial
            || _snapshot.Devices.Count != next.Devices.Count
            || _snapshot.StatusMessage != next.StatusMessage;

        _snapshot = next;
        if (changed)
        {
            StateChanged?.Invoke(next);
        }
    }

    public static string ResolveAdbPath(string? customPath)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
        {
            return customPath;
        }

        var candidates = new List<string>();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            candidates.Add(Path.Combine(localAppData, "Android", "Sdk", "platform-tools", "adb.exe"));
        }

        foreach (var env in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            var sdk = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrWhiteSpace(sdk))
            {
                candidates.Add(Path.Combine(sdk, "platform-tools", "adb.exe"));
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            candidates.Add(Path.Combine(dir.Trim(), "adb.exe"));
        }

        foreach (var c in candidates)
        {
            try
            {
                if (File.Exists(c)) return c;
            }
            catch
            {
                // Ignore invalid path entries
            }
        }

        return "";
    }

    private static List<AdbDeviceInfo> ParseDevices(string output)
    {
        var list = new List<AdbDeviceInfo>();
        var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) || line.StartsWith("*"))
            {
                continue;
            }

            var parts = Regex.Split(line, @"\s+");
            if (parts.Length < 2) continue;

            var serial = parts[0];
            var state = parts[1];
            var model = "";
            var device = "";

            for (var i = 2; i < parts.Length; i++)
            {
                var p = parts[i];
                if (p.StartsWith("model:", StringComparison.OrdinalIgnoreCase))
                    model = p["model:".Length..].Replace('_', ' ');
                else if (p.StartsWith("device:", StringComparison.OrdinalIgnoreCase))
                    device = p["device:".Length..];
            }

            var display = !string.IsNullOrWhiteSpace(model) ? $"{model} ({serial})" : serial;
            list.Add(new AdbDeviceInfo(serial, state, model, device, display));
        }

        return list;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessAsync(
        string fileName,
        string arguments,
        int timeoutMs)
    {
        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        proc.Start();
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-1, "", "Command timed out");
        }

        return (proc.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }
}
