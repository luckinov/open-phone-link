using System.Diagnostics;
using System.IO;
using NAudio.CoreAudioApi;

namespace PhoneBridgePc.Services;

/// <summary>
/// Manages headless scrcpy audio-only forwarding (`--audio-source=output --no-video --no-control --no-window`).
/// Uses Android REMOTE_SUBMIX over USB ADB so that:
///  1. Phone speaker is automatically & completely muted while streaming to PC.
///  2. No MediaProjection screen-capture consent dialog is needed.
///  3. Works for ALL apps (including apps that block AudioPlaybackCapture) at ultra-low raw-PCM latency.
///  4. Supports independent volume, mute, live VU metering, and PC mix modes (Mix/Duck/Solo) via WASAPI AudioSession.
/// </summary>
public sealed class ScrcpyAudioService : IDisposable
{
    private readonly AdbService _adb;
    private readonly PcAudioMixerService _pcMixer;
    private readonly SettingsService _settings;
    private readonly object _lock = new();

    private Process? _process;
    private int? _pid;
    private string? _activeSerial;
    private string? _activeAdbPath;
    private bool _running;
    private int _launchGeneration;
    private string _statusText = "就绪（USB 独占模式：自动静音手机外放，无需手机授权弹窗）";
    private float _targetVolume = 1.0f;
    private bool _targetMuted;
    private bool _volumeSynced;

    public event Action<bool, string>? StateChanged;
    public event Action<string>? LogMessage;

    public bool IsRunning => _running;
    public int? ProcessId => _pid;
    public string StatusText => _statusText;

    public ScrcpyAudioService(AdbService adb, PcAudioMixerService pcMixer, SettingsService settings)
    {
        _adb = adb;
        _pcMixer = pcMixer;
        _settings = settings;
        CleanupOrphanScrcpyProcesses();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Stop();
    }

    /// <summary>
    /// Kills any leftover bundled scrcpy.exe instances (e.g. if PhoneBridgePc was force-closed)
    /// so multiple scrcpy streams never fight over Android REMOTE_SUBMIX or mix crackling audio together.
    /// </summary>
    private static void CleanupOrphanScrcpyProcesses()
    {
        try
        {
            var bundledExe = ResolveScrcpyPath();
            foreach (var p in Process.GetProcessesByName("scrcpy"))
            {
                try
                {
                    var match = true;
                    if (!string.IsNullOrWhiteSpace(bundledExe))
                    {
                        try
                        {
                            var procPath = p.MainModule?.FileName;
                            if (!string.IsNullOrWhiteSpace(procPath))
                            {
                                match = string.Equals(procPath, bundledExe, StringComparison.OrdinalIgnoreCase);
                            }
                        }
                        catch
                        {
                            // If MainModule is inaccessible, still clean up only if matched above
                        }
                    }

                    if (match)
                    {
                        p.Kill();
                    }
                }
                catch { }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch { }
    }

    public static string? ResolveScrcpyPath()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "tools", "scrcpy", "scrcpy.exe"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "tools", "scrcpy", "scrcpy.exe")),
            Path.Combine(Environment.CurrentDirectory, "tools", "scrcpy", "scrcpy.exe"),
            "scrcpy.exe"
        };

        foreach (var path in candidates)
        {
            if (path == "scrcpy.exe")
            {
                var fromPath = FindOnPath("scrcpy.exe");
                if (fromPath is not null) return fromPath;
            }
            else if (File.Exists(path))
            {
                return path;
            }
        }
        return null;
    }

    private static string? FindOnPath(string exeName)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var full = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(full)) return full;
            }
            catch { }
        }
        return null;
    }

    public async Task<(bool Ok, string Message)> StartAsync()
    {
        var snap = _adb.Snapshot;
        if (snap.StatusCode != "ready" || string.IsNullOrWhiteSpace(snap.ActiveSerial))
        {
            snap = await _adb.RefreshNowAsync().ConfigureAwait(false);
        }

        return StartWithSnapshot(snap);
    }

    public (bool Ok, string Message) Start()
    {
        var snap = _adb.Snapshot;
        if (snap.StatusCode != "ready" || string.IsNullOrWhiteSpace(snap.ActiveSerial))
        {
            try
            {
                snap = _adb.RefreshNowAsync().GetAwaiter().GetResult();
            }
            catch
            {
                snap = _adb.Snapshot;
            }
        }

        return StartWithSnapshot(snap);
    }

    private (bool Ok, string Message) StartWithSnapshot(Models.AdbStateSnapshot snap)
    {
        lock (_lock)
        {
            var generation = ++_launchGeneration;
            StopLocked(emitEvent: false);
            CleanupOrphanScrcpyProcesses();

            var scrcpyExe = ResolveScrcpyPath();
            if (string.IsNullOrWhiteSpace(scrcpyExe))
            {
                var err = "未找到内置 scrcpy 组件（tools\\scrcpy\\scrcpy.exe）";
                SetStateLocked(false, err);
                return (false, err);
            }

            var serial = snap.StatusCode == "ready"
                ? (snap.ActiveSerial ?? snap.Devices.FirstOrDefault(d => d.State == "device")?.Serial)
                : snap.Devices.FirstOrDefault(d => d.State == "device")?.Serial;
            if (string.IsNullOrWhiteSpace(serial))
            {
                var err = snap.StatusCode == "unauthorized"
                    ? "检测到 USB 手机但尚未授权，请在手机屏幕上点击「允许 USB 调试」后重试"
                    : "未检测到已授权的 USB 手机，请插入数据线或切换为「App 内录模式」";
                SetStateLocked(false, err);
                return (false, err);
            }

            return LaunchScrcpyLocked(
                scrcpyExe,
                serial,
                generation,
                useForwardTunnel: false,
                retryAttempt: 0);
        }
    }

    private (bool Ok, string Message) LaunchScrcpyLocked(
        string scrcpyExe,
        string serial,
        int generation,
        bool useForwardTunnel,
        int retryAttempt)
    {
        // Always resolve the unified healthy adb.exe so scrcpy shares the exact ADB server without version clash
        // and avoids the Windows Platform-Tools 37.0.1 stdout-pipe bug (`ERROR: Could not list ADB devices`).
        var resolvedAdbPath = AdbService.ResolveAdbPath(_settings.Current.CustomAdbPath);

        // Keep scrcpy SDL output buffer >= 12ms even in ultra profile to prevent crackling/static on Bluetooth headphones (e.g. QC45)
        var (audioBufMs, outBufMs) = (_settings.Current.LatencyProfile ?? "balanced").ToLowerInvariant() switch
        {
            "ultra" => (40, 12),
            "stable" => (80, 20),
            _ => (50, 15)
        };

        var forwardFlag = useForwardTunnel ? " --force-adb-forward" : "";
        var args = $"-s \"{serial}\"{forwardFlag} --no-video --no-control --no-window --audio-source=output --audio-codec=raw --audio-buffer={audioBufMs} --audio-output-buffer={outBufMs} --require-audio";

        var psi = new ProcessStartInfo
        {
            FileName = scrcpyExe,
            Arguments = args,
            WorkingDirectory = Path.GetDirectoryName(scrcpyExe) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        if (!string.IsNullOrWhiteSpace(resolvedAdbPath) && File.Exists(resolvedAdbPath))
        {
            psi.Environment["ADB"] = resolvedAdbPath;
        }

        try
        {
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var startedAtUtc = DateTime.UtcNow;
            var errorLines = new List<string>();
            var outputSync = new object();

            void CaptureDiagnosticLine(string? line, bool isStderr)
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                var trimmed = line.Trim();
                if (trimmed.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Contains("WARN", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Contains("adb:", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) ||
                    (isStderr && !trimmed.Contains("1 file pushed", StringComparison.OrdinalIgnoreCase)))
                {
                    lock (outputSync)
                    {
                        if (errorLines.Count < 12)
                        {
                            errorLines.Add(trimmed);
                        }
                    }
                }
            }

            proc.OutputDataReceived += (_, e) => CaptureDiagnosticLine(e.Data, isStderr: false);
            proc.ErrorDataReceived += (_, e) => CaptureDiagnosticLine(e.Data, isStderr: true);

            proc.Exited += (_, _) =>
            {
                _ = Task.Run(() =>
                {
                    // Parameterless WaitForExit() flushes all remaining async OutputDataReceived/ErrorDataReceived lines
                    try { proc.WaitForExit(); } catch { }

                    var elapsed = DateTime.UtcNow - startedAtUtc;
                    int exitCode;
                    try { exitCode = proc.ExitCode; } catch { exitCode = -1; }
                    try { proc.Dispose(); } catch { }

                    List<string> captured;
                    lock (outputSync)
                    {
                        captured = new List<string>(errorLines);
                    }

                    var shouldAutoRetry = false;
                    string? serialToNotify = null;
                    string? adbToNotify = null;

                    lock (_lock)
                    {
                        if (_process != proc || _launchGeneration != generation) return;
                        _process = null;
                        _pid = null;
                        _volumeSynced = false;

                        var combinedErrors = string.Join(" | ", captured);
                        var isTransientConnFailure = elapsed <= TimeSpan.FromSeconds(4.5)
                            && (combinedErrors.Contains("Server connection failed", StringComparison.OrdinalIgnoreCase)
                                || combinedErrors.Contains("Could not list ADB devices", StringComparison.OrdinalIgnoreCase)
                                || combinedErrors.Contains("adb reverse", StringComparison.OrdinalIgnoreCase)
                                || combinedErrors.Contains("Connection refused", StringComparison.OrdinalIgnoreCase)
                                || combinedErrors.Contains("daemon started successfully", StringComparison.OrdinalIgnoreCase)
                                || (exitCode != 0 && captured.Count == 0));

                        if (retryAttempt == 0 && isTransientConnFailure)
                        {
                            shouldAutoRetry = true;
                            SetStateLocked(false, "USB 独占音频连接受阻，正在自动切换 forward 隧道重试…");
                            LogMessage?.Invoke($"USB 独占音频首次握手失败（{(string.IsNullOrWhiteSpace(combinedErrors) ? $"退出码 {exitCode}" : combinedErrors)}），400ms 后自动改用 --force-adb-forward 重试…");
                        }
                        else
                        {
                            serialToNotify = _activeSerial;
                            adbToNotify = _activeAdbPath;
                            _activeSerial = null;
                            _pcMixer.Restore();
                            var msg = FormatFriendlyExitMessage(captured, exitCode, useForwardTunnel);
                            SetStateLocked(false, msg);
                            LogMessage?.Invoke(msg);
                        }
                    }

                    if (shouldAutoRetry)
                    {
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(400).ConfigureAwait(false);
                            lock (_lock)
                            {
                                if (_launchGeneration != generation) return;
                                CleanupOrphanScrcpyProcesses();
                                LaunchScrcpyLocked(
                                    scrcpyExe,
                                    serial,
                                    generation,
                                    useForwardTunnel: true,
                                    retryAttempt: retryAttempt + 1);
                            }
                        });
                        return;
                    }

                    NotifyPhoneUsbAudioStateAsync(adbToNotify, serialToNotify, active: false, detail: "");
                });
            };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            _process = proc;
            _pid = proc.Id;
            _activeSerial = serial;
            _activeAdbPath = resolvedAdbPath;
            _volumeSynced = false;

            var tunnelTag = useForwardTunnel ? " · Forward 兼容隧道" : "";
            var okMsg = $"USB 独占播放中 · 手机外放已静音 · Raw PCM ({audioBufMs}ms 缓冲{tunnelTag})";
            SetStateLocked(true, okMsg);
            LogMessage?.Invoke($"已启动 USB 独占手机声音播放（设备 {serial}{tunnelTag}，手机扬声器已自动静音）");

            // Apply PC mix mode & notify phone shortly after scrcpy completes ADB handshake and SDL session registers
            _ = Task.Run(async () =>
            {
                await Task.Delay(600).ConfigureAwait(false);
                bool stillAlive;
                string? adbPathForNotify;
                lock (_lock)
                {
                    stillAlive = _process == proc && _launchGeneration == generation && _running;
                    adbPathForNotify = _activeAdbPath;
                }
                if (!stillAlive) return;
                NotifyPhoneUsbAudioStateAsync(adbPathForNotify, serial, active: true, detail: $"USB 独占 · {audioBufMs}ms Raw PCM");
                ApplyPcMixMode();
                SyncSessionVolume();
            });

            return (true, okMsg);
        }
        catch (Exception ex)
        {
            var err = $"启动 USB 独占音频失败：{ex.Message}";
            SetStateLocked(false, err);
            return (false, err);
        }
    }

    private static string FormatFriendlyExitMessage(List<string> errorLines, int exitCode, bool triedForward)
    {
        var combined = string.Join(" | ", errorLines);
        if (string.IsNullOrWhiteSpace(combined))
        {
            return exitCode == 0
                ? "USB 独占音频播放已停止（手机外放已恢复）"
                : $"USB 独占音频意外退出（退出码 {exitCode}），请检查 USB 数据线连接后重试";
        }

        if (combined.Contains("Could not list ADB devices", StringComparison.OrdinalIgnoreCase))
        {
            return "USB 独占音频中断：ADB 设备列表读取失败（adb 37.0.1 管道缺陷或 ADB 异常），请确认已安装 Android Platform-Tools 或点「刷新 USB」重试";
        }

        if (combined.Contains("unauthorized", StringComparison.OrdinalIgnoreCase))
        {
            return "USB 独占音频中断：手机尚未授权 USB 调试，请在手机屏幕点击「允许 USB 调试」后重试";
        }

        if (combined.Contains("more than one device", StringComparison.OrdinalIgnoreCase))
        {
            return "USB 独占音频中断：检测到多台 ADB 设备，请在左侧 USB 下拉框重新指定手机后重试";
        }

        if (combined.Contains("device offline", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return "USB 独占音频中断：USB 手机连接已断开或处于离线状态，请重新插拔数据线后重试";
        }

        if (combined.Contains("Server connection failed", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("adb reverse", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("Connection refused", StringComparison.OrdinalIgnoreCase))
        {
            var retryNote = triedForward ? "（已自动尝试 forward 兼容隧道仍失败）" : "";
            return $"USB 独占音频中断：手机音频服务连接失败{retryNote}，请点「刷新 USB」或重插数据线；也可切换为「App 内录模式」（{combined}）";
        }

        if (combined.Contains("audio", StringComparison.OrdinalIgnoreCase) &&
            (combined.Contains("disabled", StringComparison.OrdinalIgnoreCase) ||
             combined.Contains("not supported", StringComparison.OrdinalIgnoreCase) ||
             combined.Contains("Android", StringComparison.OrdinalIgnoreCase)))
        {
            return $"USB 独占音频中断：当前手机系统不支持独占音频采集（需 Android 11+），请改选「App 内录模式」（{combined}）";
        }

        return $"USB 独占音频中断：{combined}";
    }

    public void Stop()
    {
        Process? procToKill;
        string? serial;
        string? adbPath;
        bool wasRunning;

        lock (_lock)
        {
            _launchGeneration++;
            procToKill = _process;
            serial = _activeSerial;
            adbPath = _activeAdbPath;
            wasRunning = _running;

            _process = null;
            _pid = null;
            _activeSerial = null;
            _volumeSynced = false;
            _running = false;
            _statusText = "已停止播放（手机扬声器已自动恢复）";
        }

        if (procToKill is not null)
        {
            // Kill ONLY scrcpy.exe (never entireProcessTree, which could kill adb.exe and drop USB mic!).
            // Run process teardown on a background thread so WPF UI stays instant and responsive.
            _ = Task.Run(() =>
            {
                try
                {
                    if (!procToKill.HasExited)
                    {
                        procToKill.Kill();
                        procToKill.WaitForExit(1500);
                    }
                }
                catch { }
                finally
                {
                    try { procToKill.Dispose(); } catch { }
                }
            });
        }

        _pcMixer.Restore();

        if (!string.IsNullOrWhiteSpace(serial))
        {
            NotifyPhoneUsbAudioStateAsync(adbPath, serial, active: false, detail: "");
        }

        if (wasRunning)
        {
            StateChanged?.Invoke(false, _statusText);
            LogMessage?.Invoke("已停止 USB 独占音频播放，手机扬声器已恢复");
        }
    }

    private void StopLocked(bool emitEvent)
    {
        var proc = _process;
        var serial = _activeSerial;
        var adbPath = _activeAdbPath;
        _process = null;
        _pid = null;
        _activeSerial = null;
        _volumeSynced = false;

        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill();
                    proc.WaitForExit(1000);
                }
            }
            catch { }
            finally
            {
                try { proc.Dispose(); } catch { }
            }
        }

        _pcMixer.Restore();

        if (!string.IsNullOrWhiteSpace(serial))
        {
            NotifyPhoneUsbAudioStateAsync(adbPath, serial, active: false, detail: "");
        }

        if (emitEvent && _running)
        {
            SetStateLocked(false, "已停止播放（手机扬声器已自动恢复）");
            LogMessage?.Invoke("已停止 USB 独占音频播放，手机扬声器已恢复");
        }
        else if (emitEvent)
        {
            _running = false;
        }
    }

    private static void NotifyPhoneUsbAudioStateAsync(string? adbPath, string? serial, bool active, string detail)
    {
        if (string.IsNullOrWhiteSpace(adbPath) || string.IsNullOrWhiteSpace(serial)) return;
        _ = Task.Run(() =>
        {
            try
            {
                // Avoid spaces/quotes in adb shell extra strings (Android sh splits unquoted spaces!)
                var safeToken = string.IsNullOrWhiteSpace(detail) ? "USB_48kHz_PCM" : "USB_48kHz_PCM";
                var activeArg = active ? "true" : "false";
                // -f 0x01000020 = FLAG_RECEIVER_INCLUDE_BACKGROUND | FLAG_INCLUDE_STOPPED_PACKAGES
                var args = $"-s \"{serial}\" shell am broadcast -n com.luckyxrfu.phonebridge/.service.UsbAudioSyncReceiver -a com.luckyxrfu.phonebridge.USB_AUDIO_STATE -f 0x01000020 --ez active {activeArg} --es detail {safeToken}";
                var psi = new ProcessStartInfo
                {
                    FileName = adbPath,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi);
                p?.WaitForExit(2500);
            }
            catch
            {
                // Non-fatal: audio forwarding works even if phone notification sync fails
            }
        });
    }

    public void SetVolumeAndMute(float volume0To1, bool muted)
    {
        _targetVolume = Math.Clamp(volume0To1, 0f, 1f);
        _targetMuted = muted;
        SyncSessionVolume();
    }

    public void ApplyPcMixMode()
    {
        if (!_running) return;
        var mode = BridgeClient.ParseMixMode(_settings.Current.SpeakerMixMode);
        // scrcpy plays to Windows default multimedia render device, so apply mixer there while excluding scrcpy's PID
        _pcMixer.Apply(renderDeviceId: null, mode: mode, active: true, extraExcludedPid: _pid);
    }

    /// <summary>
    /// Reads live peak meter (0..1) from scrcpy's Windows WASAPI AudioSession,
    /// and lazily syncs target volume/mute once SDL3 creates its audio session.
    /// </summary>
    public float PollPeakLevelAndSyncVolume()
    {
        var pid = _pid;
        if (!_running || !pid.HasValue) return 0f;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var sessions = device.AudioSessionManager.Sessions;
            float foundPeak = 0f;
            for (var i = 0; i < sessions.Count; i++)
            {
                using var session = sessions[i];
                try
                {
                    if ((int)session.GetProcessID == pid.Value)
                    {
                        if (!_volumeSynced)
                        {
                            session.SimpleAudioVolume.Volume = _targetVolume;
                            session.SimpleAudioVolume.Mute = _targetMuted;
                            _volumeSynced = true;
                        }
                        foundPeak = Math.Clamp(session.AudioMeterInformation.MasterPeakValue, 0f, 1f);
                        break;
                    }
                }
                catch { }
            }
            return foundPeak;
        }
        catch { }
        return 0f;
    }

    private void SyncSessionVolume()
    {
        var pid = _pid;
        if (!_running || !pid.HasValue) return;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var sessions = device.AudioSessionManager.Sessions;
            for (var i = 0; i < sessions.Count; i++)
            {
                using var session = sessions[i];
                try
                {
                    if ((int)session.GetProcessID == pid.Value)
                    {
                        session.SimpleAudioVolume.Volume = _targetVolume;
                        session.SimpleAudioVolume.Mute = _targetMuted;
                        _volumeSynced = true;
                        return;
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    private void SetStateLocked(bool running, string status)
    {
        _running = running;
        _statusText = status;
        StateChanged?.Invoke(running, status);
    }

    public void Dispose()
    {
        Stop();
    }
}
