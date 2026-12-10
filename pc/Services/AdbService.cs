using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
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
        await PollOnceAsync(waitIfBusy: true).ConfigureAwait(false);
        return _snapshot;
    }

    public async Task<AdbStateSnapshot> SelectDeviceAsync(string serial)
    {
        _preferredSerial = serial;
        _forwardedSerial = null;
        await PollOnceAsync(waitIfBusy: true).ConfigureAwait(false);
        return _snapshot;
    }

    public async Task<(bool Ok, string Message)> EnsureForwardAsync(int localPort = BridgeConstants.DefaultTcpPort)
    {
        var adb = ResolveAdbPath(_settings.Current.CustomAdbPath);
        if (string.IsNullOrEmpty(adb))
        {
            return (false, "未找到 adb.exe，请安装 Android Platform-Tools");
        }

        await PollOnceAsync(waitIfBusy: true).ConfigureAwait(false);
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

        if (_snapshot.StatusCode != "ready" || string.IsNullOrEmpty(_snapshot.ActiveSerial))
        {
            await PollOnceAsync(waitIfBusy: true).ConfigureAwait(false);
        }
        var serial = _snapshot.ActiveSerial;
        if (string.IsNullOrEmpty(serial) || _snapshot.StatusCode != "ready")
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
            return (false, "手机尚未安装「手机互联（OpenPhoneLink）」App，请点击右上角「安装手机端」扫码或 USB 一键安装");
        }
        return (false, $"拉起失败：{detail.Trim()}");
    }

    public async Task<(bool Ok, string Message)> InstallApkAsync(string apkPath)
    {
        if (string.IsNullOrWhiteSpace(apkPath) || !File.Exists(apkPath))
        {
            return (false, "未找到本地 APK 安装包文件");
        }

        var adb = ResolveAdbPath(_settings.Current.CustomAdbPath);
        if (string.IsNullOrEmpty(adb))
        {
            return (false, "未找到 adb.exe（请确认 tools\\scrcpy\\adb.exe 存在或已安装 Platform-Tools）");
        }

        await PollOnceAsync(waitIfBusy: true).ConfigureAwait(false);
        var serial = _snapshot.ActiveSerial;
        if (string.IsNullOrEmpty(serial) || _snapshot.StatusCode != "ready")
        {
            return (false, "未检测到已授权的 USB 手机：请插上数据线并开启手机「USB 调试」后重试");
        }

        var (code, stdout, stderr) = await RunProcessAsync(
            adb,
            $"-s \"{serial}\" install -r \"{apkPath}\"",
            90000).ConfigureAwait(false);

        var combined = $"{stdout}\n{stderr}".Trim();
        if (code == 0 && combined.Contains("Success", StringComparison.OrdinalIgnoreCase))
        {
            return (true, "✓ 已通过 USB 成功安装「手机互联」到手机！");
        }

        if (combined.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "安装失败：手机上已有签名不一致的旧版「手机互联」，请先在手机卸载旧版后再点 USB 一键安装。");
        }
        if (combined.Contains("INSTALL_FAILED_USER_RESTRICTED", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("INSTALL_CANCELED_BY_USER", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "安装被手机拦截或取消：请在手机屏幕上点「继续安装」并在开发者选项中允许「USB 安装」。");
        }

        var shortDetail = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
        return (false, $"USB 安装失败：{(string.IsNullOrWhiteSpace(shortDetail) ? $"退出码 {code}" : shortDetail)}");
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

        await PollOnceAsync(waitIfBusy: true).ConfigureAwait(false);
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

    private async Task PollOnceAsync(bool waitIfBusy = false)
    {
        var acquired = waitIfBusy
            ? await _pollLock.WaitAsync(3500).ConfigureAwait(false)
            : await _pollLock.WaitAsync(0).ConfigureAwait(false);
        if (!acquired) return;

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

            var (ok, devicesOutput, errorDetail) = await QueryDevicesReliableAsync(adb).ConfigureAwait(false);
            if (!ok)
            {
                // Transient glitch (e.g. adb server starting or pipe hiccup): never clobber an active ready snapshot
                if (_snapshot.StatusCode == "ready" && !string.IsNullOrEmpty(_snapshot.ActiveSerial))
                {
                    return;
                }

                UpdateSnapshot(new AdbStateSnapshot(
                    AdbAvailable: false,
                    ResolvedAdbPath: adb,
                    StatusCode: "no_adb",
                    StatusMessage: $"执行 adb 失败：{errorDetail}",
                    Devices: Array.Empty<AdbDeviceInfo>(),
                    ActiveSerial: null));
                return;
            }

            var devices = ParseDevices(devicesOutput);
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

    /// <summary>
    /// Queries attached USB devices directly from the running ADB server via TCP (127.0.0.1:5037, `host:devices-l`).
    /// This avoids an upstream Windows Platform-Tools 37.0.1 bug where `adb.exe devices -l` intermittently exits 0 with
    /// empty stdout when stdout is redirected to a pipe, and eliminates spawning an `adb.exe` process every 2.5 seconds.
    /// If the ADB server isn't running yet, starts it once via `adb start-server` and re-queries over TCP.
    /// </summary>
    private static async Task<(bool Ok, string DevicesOutput, string Error)> QueryDevicesReliableAsync(string adbPath)
    {
        var port = ResolveAdbServerPort();

        // 1. Fast path: talk directly to the running ADB server (< 1 ms, zero process spawn)
        var (tcpOk, tcpPayload, _) = await QueryDevicesViaAdbServerAsync(port, 1500).ConfigureAwait(false);
        if (tcpOk)
        {
            return (true, tcpPayload, "");
        }

        // 2. Server not running yet: start it with the unified adb.exe and re-query over TCP
        var (startCode, startOut, startErr) = await RunProcessAsync(adbPath, "start-server", 8000).ConfigureAwait(false);
        if (startCode == 0)
        {
            var (tcpOk2, tcpPayload2, _) = await QueryDevicesViaAdbServerAsync(port, 2000).ConfigureAwait(false);
            if (tcpOk2)
            {
                return (true, tcpPayload2, "");
            }
        }

        // 3. Fallback to CLI `adb devices -l` (validating that stdout actually contains "List of devices")
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var (code, stdout, stderr) = await RunProcessAsync(adbPath, "devices -l", 5000).ConfigureAwait(false);
            if (code == 0 && stdout.Contains("List of devices", StringComparison.OrdinalIgnoreCase))
            {
                return (true, stdout, "");
            }
            if (code != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                return (false, "", detail.Trim());
            }
            await Task.Delay(120).ConfigureAwait(false);
        }

        var fallbackDetail = string.IsNullOrWhiteSpace(startErr) ? startOut : startErr;
        return (false, "", string.IsNullOrWhiteSpace(fallbackDetail) ? "ADB 设备列表响应异常" : fallbackDetail.Trim());
    }

    private static int ResolveAdbServerPort()
    {
        var env = Environment.GetEnvironmentVariable("ANDROID_ADB_SERVER_PORT");
        return int.TryParse(env, out var port) && port is > 0 and <= 65535 ? port : 5037;
    }

    private static async Task<(bool Ok, string Payload, string Error)> QueryDevicesViaAdbServerAsync(int port, int timeoutMs)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            using var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync("127.0.0.1", port, cts.Token).ConfigureAwait(false);

            var stream = tcp.GetStream();
            const string cmd = "host:devices-l";
            var reqBytes = Encoding.ASCII.GetBytes($"{cmd.Length:x4}{cmd}");
            await stream.WriteAsync(reqBytes, cts.Token).ConfigureAwait(false);

            var statusBuf = new byte[4];
            if (!await ReadExactAsync(stream, statusBuf, cts.Token).ConfigureAwait(false))
            {
                return (false, "", "ADB server closed connection");
            }

            var status = Encoding.ASCII.GetString(statusBuf);
            var lenBuf = new byte[4];
            if (!await ReadExactAsync(stream, lenBuf, cts.Token).ConfigureAwait(false))
            {
                return (false, "", "ADB server truncated length");
            }

            var lenHex = Encoding.ASCII.GetString(lenBuf);
            if (!int.TryParse(lenHex, System.Globalization.NumberStyles.HexNumber, null, out var len) || len < 0 || len > 1024 * 1024)
            {
                return (false, "", $"Invalid ADB response length: {lenHex}");
            }

            var body = len > 0 ? new byte[len] : Array.Empty<byte>();
            if (len > 0 && !await ReadExactAsync(stream, body, cts.Token).ConfigureAwait(false))
            {
                return (false, "", "ADB server truncated body");
            }

            var text = Encoding.UTF8.GetString(body);
            return status == "OKAY"
                ? (true, text, "")
                : (false, "", string.IsNullOrWhiteSpace(text) ? $"ADB status {status}" : text);
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n <= 0) return false;
            offset += n;
        }
        return true;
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

    private sealed record AdbBinaryProbe(
        bool IsHealthy,
        int? ProtocolVersion,
        bool HasPipeBug,
        string VersionSummary);

    private static readonly ConcurrentDictionary<string, AdbBinaryProbe> _adbProbeCache = new(StringComparer.OrdinalIgnoreCase);

    public static string ResolveAdbPath(string? customPath)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
        {
            return customPath;
        }

        // Tier 1: Currently running adb.exe process(es) — reuse the active ADB server's binary whenever healthy
        // so different ADB protocol versions never kill each other's adb server.
        var runningCandidates = GetRunningAdbPaths();

        // Tier 2: System Android SDK / PATH adb.exe (healthy Platform-Tools without scrcpy's bundled 37.0.1 pipe bug)
        var systemCandidates = new List<string>();
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            TryAddExistingPath(systemCandidates, Path.Combine(localAppData, "Android", "Sdk", "platform-tools", "adb.exe"));
        }

        foreach (var env in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
        {
            var sdk = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrWhiteSpace(sdk))
            {
                TryAddExistingPath(systemCandidates, Path.Combine(sdk, "platform-tools", "adb.exe"));
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            TryAddExistingPath(systemCandidates, Path.Combine(dir.Trim(), "adb.exe"));
        }

        // Tier 3: Bundled tools\scrcpy\adb.exe (last fallback only — scrcpy 5.0.1 ships adb 37.0.1 which has a Windows stdout-pipe bug)
        var bundledCandidates = new List<string>();
        var baseDir = AppContext.BaseDirectory;
        TryAddExistingPath(bundledCandidates, Path.Combine(baseDir, "tools", "scrcpy", "adb.exe"));
        try
        {
            TryAddExistingPath(bundledCandidates, Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "tools", "scrcpy", "adb.exe")));
        }
        catch { }

        if (runningCandidates.Count > 0)
        {
            int? runningProtocol = null;
            foreach (var running in runningCandidates)
            {
                var probe = ProbeAdbBinary(running);
                if (probe.IsHealthy)
                {
                    return running;
                }
                runningProtocol ??= probe.ProtocolVersion;
            }

            // Running adb.exe has the 37.0.1 stdout-pipe bug (which breaks `scrcpy`'s internal `adb devices` call).
            // Prefer a healthy system/bundled adb.exe with the EXACT SAME ADB protocol version (e.g. 1.0.41 / 0x0029),
            // which talks cleanly to the running adb server without ever killing it!
            runningProtocol ??= QueryRunningAdbProtocolVersionSync(ResolveAdbServerPort());
            foreach (var candidate in systemCandidates.Concat(bundledCandidates))
            {
                var probe = ProbeAdbBinary(candidate);
                if (probe.IsHealthy && (!runningProtocol.HasValue || probe.ProtocolVersion == runningProtocol.Value))
                {
                    return candidate;
                }
            }

            // No healthy protocol-compatible alternative found: stick with running adb.exe to avoid server thrashing
            return runningCandidates[0];
        }

        // No adb server running yet: prefer first healthy binary in System SDK / PATH, then bundled fallback
        foreach (var candidate in systemCandidates.Concat(bundledCandidates))
        {
            if (ProbeAdbBinary(candidate).IsHealthy)
            {
                return candidate;
            }
        }

        return systemCandidates.Concat(bundledCandidates).FirstOrDefault() ?? "";
    }

    private static List<string> GetRunningAdbPaths()
    {
        var results = new List<string>();
        try
        {
            foreach (var p in Process.GetProcessesByName("adb"))
            {
                try
                {
                    var exePath = p.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(exePath))
                    {
                        TryAddExistingPath(results, exePath);
                    }
                }
                catch
                {
                    // Process may be elevated or already exited
                }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch
        {
            // Ignore process enumeration failures
        }
        return results;
    }

    private static void TryAddExistingPath(List<string> list, string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return;
        try
        {
            var full = Path.GetFullPath(rawPath);
            if (File.Exists(full) && !list.Contains(full, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(full);
            }
        }
        catch
        {
            // Ignore invalid path entries
        }
    }

    private static AdbBinaryProbe ProbeAdbBinary(string adbPath)
    {
        try
        {
            var fi = new FileInfo(adbPath);
            var cacheKey = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            return _adbProbeCache.GetOrAdd(cacheKey, _ => ProbeAdbBinaryUncached(fi.FullName));
        }
        catch
        {
            return new AdbBinaryProbe(IsHealthy: false, ProtocolVersion: null, HasPipeBug: false, VersionSummary: "");
        }
    }

    private static AdbBinaryProbe ProbeAdbBinaryUncached(string adbPath)
    {
        try
        {
            using var proc = new Process();
            proc.StartInfo = new ProcessStartInfo
            {
                FileName = adbPath,
                Arguments = "version",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            proc.Start();
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(1500))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new AdbBinaryProbe(IsHealthy: false, ProtocolVersion: null, HasPipeBug: false, VersionSummary: "timeout");
            }

            var stdout = stdoutTask.GetAwaiter().GetResult();
            _ = stderrTask.GetAwaiter().GetResult();

            int? protocolVersion = null;
            var protoMatch = Regex.Match(stdout, @"version\s+1\.0\.(\d+)", RegexOptions.IgnoreCase);
            if (protoMatch.Success && int.TryParse(protoMatch.Groups[1].Value, out var pv))
            {
                protocolVersion = pv;
            }

            // Platform-Tools 37.0.1 on Windows has an upstream redirected-stdout pipe bug where `adb devices`
            // intermittently exits 0 with 0 bytes of stdout, causing scrcpy `ERROR: Could not list ADB devices`.
            var hasPipeBug = (proc.ExitCode == 0 && string.IsNullOrWhiteSpace(stdout))
                || stdout.Contains("Version 37.0.1", StringComparison.OrdinalIgnoreCase);

            var isHealthy = proc.ExitCode == 0
                && !hasPipeBug
                && stdout.Contains("Android Debug Bridge", StringComparison.OrdinalIgnoreCase);

            var verLine = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(l => l.StartsWith("Version ", StringComparison.OrdinalIgnoreCase))
                ?? "";

            return new AdbBinaryProbe(isHealthy, protocolVersion, hasPipeBug, verLine.Trim());
        }
        catch
        {
            return new AdbBinaryProbe(IsHealthy: false, ProtocolVersion: null, HasPipeBug: false, VersionSummary: "");
        }
    }

    private static int? QueryRunningAdbProtocolVersionSync(int port)
    {
        try
        {
            using var tcp = new TcpClient { NoDelay = true, ReceiveTimeout = 800, SendTimeout = 800 };
            var connectTask = tcp.ConnectAsync("127.0.0.1", port);
            if (!connectTask.Wait(800) || !tcp.Connected) return null;

            var stream = tcp.GetStream();
            const string cmd = "host:version";
            var req = Encoding.ASCII.GetBytes($"{cmd.Length:x4}{cmd}");
            stream.Write(req, 0, req.Length);

            var header = new byte[8];
            var off = 0;
            while (off < header.Length)
            {
                var n = stream.Read(header, off, header.Length - off);
                if (n <= 0) return null;
                off += n;
            }

            if (Encoding.ASCII.GetString(header, 0, 4) != "OKAY") return null;
            if (!int.TryParse(Encoding.ASCII.GetString(header, 4, 4), System.Globalization.NumberStyles.HexNumber, null, out var len)
                || len <= 0 || len > 32)
            {
                return null;
            }

            var body = new byte[len];
            off = 0;
            while (off < body.Length)
            {
                var n = stream.Read(body, off, body.Length - off);
                if (n <= 0) return null;
                off += n;
            }

            var hex = Encoding.ASCII.GetString(body).Trim();
            return int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var proto)
                ? proto
                : null;
        }
        catch
        {
            return null;
        }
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
