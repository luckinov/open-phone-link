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

    public (bool Ok, string Message) Start()
    {
        lock (_lock)
        {
            StopLocked(emitEvent: false);
            CleanupOrphanScrcpyProcesses();

            var scrcpyExe = ResolveScrcpyPath();
            if (string.IsNullOrWhiteSpace(scrcpyExe))
            {
                var err = "未找到内置 scrcpy 组件（tools\\scrcpy\\scrcpy.exe）";
                SetStateLocked(false, err);
                return (false, err);
            }

            var snap = _adb.Snapshot;
            var serial = snap.ActiveSerial ?? snap.Devices.FirstOrDefault(d => d.State == "device")?.Serial;
            if (string.IsNullOrWhiteSpace(serial))
            {
                var err = "未检测到已授权的 USB 手机，请插入数据线或切换为「App 内录模式」";
                SetStateLocked(false, err);
                return (false, err);
            }

            // Keep scrcpy SDL output buffer >= 12ms even in ultra profile to prevent crackling/static on Bluetooth headphones (e.g. QC45)
            var (audioBufMs, outBufMs) = (_settings.Current.LatencyProfile ?? "balanced").ToLowerInvariant() switch
            {
                "ultra" => (40, 12),
                "stable" => (80, 20),
                _ => (50, 15)
            };

            var args = $"-s \"{serial}\" --no-video --no-control --no-window --audio-source=output --audio-codec=raw --audio-buffer={audioBufMs} --audio-output-buffer={outBufMs} --require-audio";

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

            // Share the exact ADB binary used by AdbService so ADB server versions never clash
            if (!string.IsNullOrWhiteSpace(snap.ResolvedAdbPath) && File.Exists(snap.ResolvedAdbPath))
            {
                psi.Environment["ADB"] = snap.ResolvedAdbPath;
            }

            try
            {
                var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                var lastErrLine = "";

                proc.OutputDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data))
                    {
                        if (e.Data.Contains("ERROR", StringComparison.OrdinalIgnoreCase))
                        {
                            lastErrLine = e.Data.Trim();
                        }
                    }
                };
                proc.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data))
                    {
                        if (e.Data.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
                            e.Data.Contains("WARN", StringComparison.OrdinalIgnoreCase))
                        {
                            lastErrLine = e.Data.Trim();
                        }
                    }
                };

                proc.Exited += (_, _) =>
                {
                    string? serialToNotify = null;
                    string? adbToNotify = null;
                    lock (_lock)
                    {
                        if (_process != proc) return;
                        _process = null;
                        _pid = null;
                        serialToNotify = _activeSerial;
                        adbToNotify = _activeAdbPath;
                        _activeSerial = null;
                        _volumeSynced = false;
                        _pcMixer.Restore();
                        var msg = string.IsNullOrWhiteSpace(lastErrLine)
                            ? "USB 独占音频播放已停止（手机外放已恢复）"
                            : $"USB 独占音频中断：{lastErrLine}";
                        SetStateLocked(false, msg);
                        LogMessage?.Invoke(msg);
                    }
                    NotifyPhoneUsbAudioStateAsync(adbToNotify, serialToNotify, active: false, detail: "");
                };

                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                _process = proc;
                _pid = proc.Id;
                _activeSerial = serial;
                _activeAdbPath = snap.ResolvedAdbPath;
                _volumeSynced = false;

                var okMsg = $"USB 独占播放中 · 手机外放已静音 · Raw PCM ({audioBufMs}ms 缓冲)";
                SetStateLocked(true, okMsg);
                LogMessage?.Invoke($"已启动 USB 独占手机声音播放（设备 {serial}，手机扬声器已自动静音）");

                NotifyPhoneUsbAudioStateAsync(_activeAdbPath, serial, active: true, detail: $"USB 独占 · {audioBufMs}ms Raw PCM");

                // Apply PC mix mode shortly after SDL audio session registers
                _ = Task.Run(async () =>
                {
                    await Task.Delay(600);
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
    }

    public void Stop()
    {
        Process? procToKill;
        string? serial;
        string? adbPath;
        bool wasRunning;

        lock (_lock)
        {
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
