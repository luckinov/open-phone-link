using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using PhoneBridgePc.Models;
using PhoneBridgePc.Protocol;

namespace PhoneBridgePc.Services;

public sealed class BridgeClient : IDisposable
{
    private readonly AdbService _adb;
    private readonly AudioOutputEngine _audio;
    private readonly AudioOutputEngine _speakerAudio;
    private readonly PcAudioMixerService _pcMixer;
    private readonly SettingsService _settings;

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private CancellationTokenSource? _sessionCts;
    private long _sessionGeneration;
    private IDisposable? _activeTransportHandle;
    private Stream? _writeStream;

    private ConnectionState _state = ConnectionState.Disconnected;
    private string _transportMode = "usb";
    private string _transportLabel = "未连接";
    private string? _remoteDeviceName;
    private IReadOnlyList<string> _remoteLanIps = Array.Empty<string>();
    private bool _phoneMuted;
    private double _rttMs;
    private bool _hasRttSample;
    private double _bitrateKbps;
    private long _framesReceived;
    private string _statusDetail = "就绪";

    private bool _micWanted;
    private bool _micStreaming;
    private volatile bool _ownsMicAudio;
    private bool _playbackWanted;
    private bool _playbackStreaming;
    private volatile bool _ownsSpeakerAudio;
    private bool _playbackNeedPermission;
    private string _playbackStatus = "未开启（可单独开启，无需打开手机麦克风）";
    private long _playbackFramesReceived;
    private string _endpointKey = "";
    private DateTime? _connectingSinceUtc;
    private int _connectionAttempt;
    private string? _lastError;

    private long _bytesInWindow;
    private DateTime _windowStartUtc = DateTime.UtcNow;
    private DateTime _lastAudioPacketUtc = DateTime.MinValue;

    public event Action<BridgeStats>? StatsUpdated;
    public event Action<string>? LogMessage;

    public BridgeClient(
        AdbService adb,
        AudioOutputEngine audio,
        AudioOutputEngine speakerAudio,
        PcAudioMixerService pcMixer,
        SettingsService settings)
    {
        _adb = adb;
        _audio = audio;
        _speakerAudio = speakerAudio;
        _pcMixer = pcMixer;
        _settings = settings;
    }

    public ConnectionState State => _state;
    public bool IsMicWanted => _micWanted;
    public bool IsPlaybackWanted => _playbackWanted;
    public string TransportMode => _transportMode;
    public string EndpointKey => _endpointKey;

    public static string BuildEndpointKey(
        string transportMode,
        string? wifiHost,
        int wifiPort,
        string? bluetoothDeviceId,
        string? usbSerial = null)
    {
        var norm = (transportMode ?? "usb").Trim().ToLowerInvariant();
        if (norm == "bluetooth")
        {
            return $"bluetooth:{(bluetoothDeviceId ?? "").Trim().ToLowerInvariant()}";
        }
        if (norm == "wifi")
        {
            var host = (wifiHost ?? "").Trim().ToLowerInvariant();
            var port = wifiPort > 0 ? wifiPort : BridgeConstants.DefaultTcpPort;
            return $"wifi:{host}:{port}";
        }
        return $"usb:{(usbSerial ?? "").Trim().ToLowerInvariant()}";
    }

    public int ResolveEffectiveMicSampleRate()
    {
        var sr = _settings.Current.SampleRate > 0 ? _settings.Current.SampleRate : 48000;
        return string.Equals(_transportMode, "bluetooth", StringComparison.OrdinalIgnoreCase)
            ? Math.Min(sr, 16000)
            : sr;
    }

    public static (int FrameMs, int WasapiLatencyMs) ResolveLatencyTuningForMode(string transportMode, string? latencyProfile)
    {
        var baseTuning = (latencyProfile ?? "balanced").ToLowerInvariant() switch
        {
            "ultra" => (10, 15),
            "stable" => (20, 25),
            _ => (10, 20)
        };

        // Bluetooth RFCOMM benefits from 20ms framing to reduce radio packet overhead
        if (string.Equals(transportMode, "bluetooth", StringComparison.OrdinalIgnoreCase))
        {
            return (Math.Max(baseTuning.Item1, 20), Math.Max(baseTuning.Item2, 25));
        }

        return baseTuning;
    }

    public (int FrameMs, int WasapiLatencyMs) ResolveLatencyTuning() =>
        ResolveLatencyTuningForMode(_transportMode, _settings.Current.LatencyProfile);

    /// <summary>
    /// Chooses optimal phone playback audio parameters for the active transport:
    /// - Bluetooth Classic RFCOMM uses 48kHz stereo 4:1 IMA-ADPCM (384 kbps!) + 90ms pre-buffer so it delivers
    ///   full 48kHz HD stereo without saturating Bluetooth or stuttering alongside QC45 headphones.
    /// - WiFi LAN & USB use uncompressed 48kHz stereo raw PCM.
    /// </summary>
    public static (int SampleRate, int Channels, int FrameMs, int WasapiLatencyMs, int PreBufferMs, int TargetBufferMs, string Codec)
        ResolvePlaybackAudioParamsForMode(string transportMode, string? latencyProfile)
    {
        var (frameMs, wasapiMs) = ResolveLatencyTuningForMode(transportMode, latencyProfile);
        if (string.Equals(transportMode, "bluetooth", StringComparison.OrdinalIgnoreCase))
        {
            return (48000, 2, 20, Math.Max(wasapiMs, 25), 90, 150, "adpcm");
        }
        if (string.Equals(transportMode, "wifi", StringComparison.OrdinalIgnoreCase))
        {
            return (48000, 2, Math.Max(frameMs, 10), Math.Max(wasapiMs, 20), 45, 80, "pcm");
        }
        return (48000, 2, frameMs, wasapiMs, 25, 50, "pcm");
    }

    public (int SampleRate, int Channels, int FrameMs, int WasapiLatencyMs, int PreBufferMs, int TargetBufferMs, string Codec) ResolvePlaybackAudioParams() =>
        ResolvePlaybackAudioParamsForMode(_transportMode, _settings.Current.LatencyProfile);

    public static PcMixMode ParseMixMode(string? mode) => (mode ?? "mix").ToLowerInvariant() switch
    {
        "duck" => PcMixMode.Duck,
        "solo" => PcMixMode.Solo,
        _ => PcMixMode.Mix
    };

    public void ApplyPcMixMode()
    {
        if (!_ownsSpeakerAudio || !_playbackStreaming) return;
        var mode = ParseMixMode(_settings.Current.SpeakerMixMode);
        _pcMixer.Apply(_settings.Current.SpeakerDeviceId, mode, active: true);
    }

    public BridgeStats CurrentStats => new(
        State: _state,
        TransportMode: _transportMode,
        TransportLabel: _transportLabel,
        RemoteDeviceName: _remoteDeviceName,
        RemoteLanIps: _remoteLanIps,
        SampleRate: ResolveEffectiveMicSampleRate(),
        AudioSource: _settings.Current.AudioSource,
        PhoneMuted: _phoneMuted,
        RttMs: _rttMs,
        BitrateKbps: _bitrateKbps,
        BufferMs: _ownsMicAudio ? _audio.BufferedMs : 0,
        FramesReceived: Interlocked.Read(ref _framesReceived),
        FramesTrimmed: _ownsMicAudio ? _audio.FramesTrimmed : 0,
        StatusDetail: _statusDetail,
        MicStreaming: _micStreaming,
        PlaybackStreaming: _playbackStreaming,
        PlaybackNeedPermission: _playbackNeedPermission,
        PlaybackStatus: _playbackStatus,
        PlaybackFramesReceived: Interlocked.Read(ref _playbackFramesReceived),
        SpeakerBufferMs: _ownsSpeakerAudio ? _speakerAudio.BufferedMs : 0,
        HasRttSample: _hasRttSample,
        ConnectingSinceUtc: _connectingSinceUtc,
        ConnectionAttempt: _connectionAttempt,
        LastError: _lastError);

    private static string FormatTransportLabel(string transportMode, string? wifiHost, int wifiPort) =>
        transportMode switch
        {
            "bluetooth" => "蓝牙 (RFCOMM)",
            "wifi" => string.IsNullOrWhiteSpace(wifiHost) ? "局域网" : $"局域网 ({wifiHost}:{wifiPort})",
            _ => "USB (ADB)"
        };

    private static string FormatConnectingDetail(string transportMode, string? wifiHost, int wifiPort) =>
        transportMode switch
        {
            "bluetooth" => "正在建立蓝牙 RFCOMM 无线通道…",
            "wifi" => string.IsNullOrWhiteSpace(wifiHost) ? "正在连接局域网…" : $"正在连接局域网 {wifiHost}:{wifiPort}…",
            _ => "正在准备 USB ADB 隧道…"
        };

    public void StartSession(
        string transportMode,
        string? wifiHost,
        int wifiPort,
        string? bluetoothDeviceId = null,
        bool startMic = false,
        bool startPlayback = false,
        string? endpointKey = null,
        string? bluetoothDeviceName = null)
    {
        StopSessionInternal(emitStats: false);

        var normalizedMode = transportMode.ToLowerInvariant();
        var trimmedHost = wifiHost?.Trim();
        var effectivePort = wifiPort > 0 ? wifiPort : BridgeConstants.DefaultTcpPort;
        var sessionGen = Interlocked.Increment(ref _sessionGeneration);

        _endpointKey = string.IsNullOrWhiteSpace(endpointKey)
            ? BuildEndpointKey(normalizedMode, trimmedHost, effectivePort, bluetoothDeviceId, _adb.Snapshot.ActiveSerial)
            : endpointKey;
        _micWanted = startMic;
        _playbackWanted = startPlayback;
        _transportMode = normalizedMode;
        _state = ConnectionState.Connecting;
        _transportLabel = FormatTransportLabel(normalizedMode, trimmedHost, effectivePort);
        _statusDetail = FormatConnectingDetail(normalizedMode, trimmedHost, effectivePort);
        if (startPlayback)
        {
            _playbackStatus = _statusDetail;
        }
        _remoteDeviceName = normalizedMode == "bluetooth" && !string.IsNullOrWhiteSpace(bluetoothDeviceName)
            ? bluetoothDeviceName.Trim()
            : null;
        _remoteLanIps = Array.Empty<string>();
        _phoneMuted = false;
        _bitrateKbps = 0;
        _rttMs = 0;
        _hasRttSample = false;
        _connectingSinceUtc = DateTime.UtcNow;
        _connectionAttempt = 1;
        _lastError = null;

        _sessionCts = new CancellationTokenSource();
        var ct = _sessionCts.Token;
        EmitStats();
        _ = Task.Run(() => SessionLoopAsync(normalizedMode, trimmedHost, effectivePort, bluetoothDeviceId, bluetoothDeviceName, sessionGen, ct), ct);
    }

    public void StopSession() => StopSessionInternal(emitStats: true);

    private void ReleaseOwnedMicAudio()
    {
        if (_ownsMicAudio)
        {
            _ownsMicAudio = false;
            _audio.Stop();
        }
    }

    private void ReleaseOwnedSpeakerAudio()
    {
        if (_ownsSpeakerAudio)
        {
            _ownsSpeakerAudio = false;
            _speakerAudio.Stop();
            _pcMixer.Restore();
        }
    }

    private void StopSessionInternal(bool emitStats)
    {
        Interlocked.Increment(ref _sessionGeneration);

        var cts = Interlocked.Exchange(ref _sessionCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        CloseConnection();
        ReleaseOwnedMicAudio();
        ReleaseOwnedSpeakerAudio();

        _endpointKey = "";
        _state = ConnectionState.Disconnected;
        _transportLabel = "未连接";
        _remoteDeviceName = null;
        _remoteLanIps = Array.Empty<string>();
        _phoneMuted = false;
        _bitrateKbps = 0;
        _rttMs = 0;
        _hasRttSample = false;
        _micWanted = false;
        _micStreaming = false;
        _playbackWanted = false;
        _playbackStreaming = false;
        _playbackNeedPermission = false;
        _playbackStatus = "未开启（可单独开启，无需打开手机麦克风）";
        _statusDetail = "已断开连接";
        _connectingSinceUtc = null;
        _connectionAttempt = 0;
        _lastError = null;
        if (emitStats)
        {
            EmitStats();
        }
    }

    public async Task SetMicEnabledAsync(bool enabled)
    {
        _micWanted = enabled;
        if (!enabled)
        {
            ReleaseOwnedMicAudio();
            _micStreaming = false;
            if (_state == ConnectionState.Streaming && !_playbackStreaming)
            {
                _state = ConnectionState.Connected;
            }
            _statusDetail = _playbackStreaming ? "仅播放手机声音（麦克风已关闭）" : "已连接（麦克风未开启）";
            EmitStats();

            var stream = _writeStream;
            if (stream is not null)
            {
                try
                {
                    await SendControlAsync(stream, new ControlMessage(
                        Module: "mic",
                        Action: "stop"), CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }
            return;
        }

        var activeStream = _writeStream;
        if (activeStream is null || _state is not (ConnectionState.Connected or ConnectionState.Streaming))
        {
            _statusDetail = "正在连接并开启手机麦…";
            EmitStats();
            return;
        }

        await StartMicOnActiveStreamAsync(activeStream, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task StartMicOnActiveStreamAsync(Stream stream, CancellationToken ct)
    {
        var sampleRate = ResolveEffectiveMicSampleRate();
        var source = _settings.Current.AudioSource;
        var (frameMs, wasapiMs) = ResolveLatencyTuning();

        var (ok, msg) = _audio.Start(
            _settings.Current.OutputDeviceId,
            sampleRate,
            channels: 1,
            preferVirtualCable: true,
            wasapiLatencyMs: wasapiMs);
        Log($"麦克风：{msg}");
        if (!ok)
        {
            _statusDetail = msg;
            EmitStats();
            return;
        }
        _ownsMicAudio = true;

        try
        {
            var bypass = _settings.Current.PhoneBypassEffects;
            await SendControlAsync(stream, new ControlMessage(
                Module: "mic",
                Action: "start",
                SampleRate: sampleRate,
                Channels: 1,
                FrameMs: frameMs,
                Source: source,
                EnableNs: !bypass,
                EnableAec: false,
                EnableAgc: false), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _statusDetail = $"发送麦克风开启请求失败：{ex.Message}";
            EmitStats();
        }
    }

    public async Task SetPlaybackEnabledAsync(bool enabled)
    {
        _playbackWanted = enabled;
        if (!enabled)
        {
            ReleaseOwnedSpeakerAudio();
            _playbackStreaming = false;
            _playbackNeedPermission = false;
            _playbackStatus = "已停止手机声音播放";
            EmitStats();

            var stream = _writeStream;
            if (stream is not null)
            {
                try
                {
                    await SendControlAsync(stream, new ControlMessage(
                        Module: "playback",
                        Action: "stop"), CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }
            return;
        }

        var activeStream = _writeStream;
        if (activeStream is null || _state is not (ConnectionState.Connected or ConnectionState.Streaming))
        {
            _playbackStatus = "正在建立连接并开启手机声…";
            EmitStats();
            return;
        }

        await StartPlaybackOnActiveStreamAsync(activeStream, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task SendClearUsbExclusiveAsync()
    {
        var stream = _writeStream;
        if (stream is null || _state is not (ConnectionState.Connected or ConnectionState.Streaming)) return;
        try
        {
            await SendControlAsync(stream, new ControlMessage(
                Module: "playback",
                Action: "clear_usb_exclusive"), CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
    }

    public void ReconfigureSpeakerDevice()
    {
        if (!_playbackStreaming || !_ownsSpeakerAudio) return;
        var (sampleRate, channels, _, wasapiMs, preBufMs, targetBufMs, _) = ResolvePlaybackAudioParams();
        _speakerAudio.ConfigureParameters(_speakerAudio.IsMuted, _speakerAudio.Gain, noiseGateDb: -60f, targetLatencyMs: targetBufMs);
        var (ok, msg) = _speakerAudio.Start(
            _settings.Current.SpeakerDeviceId,
            sampleRate,
            channels: channels,
            preferVirtualCable: false,
            wasapiLatencyMs: wasapiMs,
            preBufferMs: preBufMs);
        Log(msg);
        if (!ok)
        {
            _playbackStatus = msg;
            EmitStats();
        }
        else
        {
            ApplyPcMixMode();
        }
    }

    private async Task StartPlaybackOnActiveStreamAsync(Stream stream, CancellationToken ct)
    {
        var (sampleRate, channels, frameMs, wasapiMs, preBufMs, targetBufMs, codec) = ResolvePlaybackAudioParams();
        _speakerAudio.ConfigureParameters(_speakerAudio.IsMuted, _speakerAudio.Gain, noiseGateDb: -60f, targetLatencyMs: targetBufMs);
        var (ok, msg) = _speakerAudio.Start(
            _settings.Current.SpeakerDeviceId,
            sampleRate,
            channels: channels,
            preferVirtualCable: false,
            wasapiLatencyMs: wasapiMs,
            preBufferMs: preBufMs);
        Log($"手机声播放：{msg}");
        if (!ok)
        {
            _playbackStatus = msg;
            EmitStats();
            return;
        }
        _ownsSpeakerAudio = true;

        var btTag = string.Equals(codec, "adpcm", StringComparison.OrdinalIgnoreCase)
            ? $"蓝牙 48kHz 高清立体声 (384kbps)"
            : $"{sampleRate / 1000}kHz 立体声";
        _playbackStatus = $"正在请求手机开启手机声（{btTag} · {frameMs}ms）…";
        _playbackNeedPermission = false;
        Interlocked.Exchange(ref _playbackFramesReceived, 0);
        EmitStats();

        try
        {
            await SendControlAsync(stream, new ControlMessage(
                Module: "playback",
                Action: "start",
                SampleRate: sampleRate,
                Channels: channels,
                FrameMs: frameMs,
                Codec: codec), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _playbackStatus = $"发送播放请求失败：{ex.Message}";
            EmitStats();
        }
    }

    /// <summary>
    /// Verifies that a phone IP actually completes a PhoneBridge HELLO handshake over LAN
    /// (catches corporate transparent proxies / VLAN isolation that accept TCP SYN then stall).
    /// </summary>
    public static async Task<(bool Ok, string Message)> ProbeLanAsync(string ip, int port, CancellationToken ct = default)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(2600);

            using var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(ip.Trim(), port, timeoutCts.Token).ConfigureAwait(false);

            // Detect transparent local proxy hijack (local endpoint becomes 127.0.0.1 for non-loopback target)
            if (tcp.Client.LocalEndPoint is IPEndPoint localEp &&
                IPAddress.IsLoopback(localEp.Address) &&
                !IPAddress.IsLoopback(IPAddress.Parse(ip.Trim())))
            {
                return (false, $"检测到本机代理/VPN 拦截了 {ip}:{port}（本地出口为 127.0.0.1），无法直连手机局域网 IP；请在代理中放行内网或改用 USB / 蓝牙模式。");
            }

            var stream = tcp.GetStream();
            var frame = await BridgeFrameCodec.ReadFrameAsync(stream, timeoutCts.Token).ConfigureAwait(false);
            if (frame is not null && frame.Value.Type == FrameType.Hello)
            {
                var hello = BridgeFrameCodec.DeserializeJson<PhoneHelloPayload>(frame.Value.Payload);
                return (true, $"局域网直连可用 · {hello?.DeviceName ?? ip} ({ip}:{port})");
            }

            return (false, $"已连上 {ip}:{port} 但未收到手机握手包，请确认手机端服务已启动且未跨网段隔离。");
        }
        catch (OperationCanceledException)
        {
            return (false, $"无法在 2.6 秒内直连 {ip}:{port}（常见原因：电脑有线网与手机 WiFi 处于不同网段/被路由器隔离）。建议继续用 USB 或切换「蓝牙无线」模式。");
        }
        catch (Exception ex)
        {
            return (false, $"局域网探测失败：{ex.Message}");
        }
    }

    public async Task ReconfigureMicAsync(bool includePlayback = false)
    {
        if (_state is not (ConnectionState.Connected or ConnectionState.Streaming)) return;
        var stream = _writeStream;
        if (stream is null) return;

        if (_micStreaming || _micWanted)
        {
            await StartMicOnActiveStreamAsync(stream, CancellationToken.None).ConfigureAwait(false);
        }

        if (includePlayback && (_playbackStreaming || _playbackWanted))
        {
            await StartPlaybackOnActiveStreamAsync(stream, CancellationToken.None).ConfigureAwait(false);
        }

        var (frameMs, wasapiMs) = ResolveLatencyTuning();
        Log($"已应用低延迟参数：{frameMs}ms 分片 / WASAPI {wasapiMs}ms");
    }

    private void UpdateConnectingProgress(string detail, string? lastError = null)
    {
        _statusDetail = detail;
        _lastError = lastError;
        if (_playbackWanted && !_playbackStreaming)
        {
            _playbackStatus = detail;
        }
        EmitStats();
    }

    private async Task SessionLoopAsync(
        string transportMode,
        string? wifiHost,
        int wifiPort,
        string? bluetoothDeviceId,
        string? bluetoothDeviceName,
        long sessionGen,
        CancellationToken ct)
    {
        bool IsCurrentSession() => Volatile.Read(ref _sessionGeneration) == sessionGen && !ct.IsCancellationRequested;
        int attempt = 0;

        while (IsCurrentSession())
        {
            attempt++;
            _connectionAttempt = attempt;
            _connectingSinceUtc ??= DateTime.UtcNow;

            IDisposable? localHandle = null;
            try
            {
                _state = ConnectionState.Connecting;
                _transportLabel = FormatTransportLabel(transportMode, wifiHost, wifiPort);
                var attemptPrefix = attempt > 1 ? $"[第 {attempt} 次重试] " : "";
                UpdateConnectingProgress($"{attemptPrefix}{FormatConnectingDetail(transportMode, wifiHost, wifiPort)}", _lastError);

                Stream readStream;
                Stream writeStream;

                if (transportMode == "bluetooth")
                {
                    if (string.IsNullOrWhiteSpace(bluetoothDeviceId))
                    {
                        if (!IsCurrentSession()) return;
                        _state = ConnectionState.Disconnected;
                        _transportLabel = "未连接";
                        _connectingSinceUtc = null;
                        UpdateConnectingProgress("请先在「设备与连接 → 蓝牙无线」选择已配对的手机蓝牙设备", "未选择蓝牙设备");
                        return;
                    }

                    var (btConn, btErr) = await BluetoothService.ConnectAsync(
                        bluetoothDeviceId,
                        ct,
                        onProgress: msg =>
                        {
                            if (!IsCurrentSession()) return;
                            UpdateConnectingProgress($"{attemptPrefix}{msg}", _lastError);
                        },
                        knownDeviceName: bluetoothDeviceName).ConfigureAwait(false);
                    if (!IsCurrentSession())
                    {
                        try { btConn?.Dispose(); } catch { }
                        return;
                    }
                    if (btConn is null)
                    {
                        Log(btErr);
                        if (!_settings.Current.AutoReconnect)
                        {
                            _state = ConnectionState.Disconnected;
                            _transportLabel = "未连接";
                            _connectingSinceUtc = null;
                            UpdateConnectingProgress(btErr, btErr);
                            return;
                        }

                        // Keep exact error visible while counting down to next automatic retry
                        for (int sec = 4; sec >= 1; sec--)
                        {
                            if (!IsCurrentSession()) return;
                            UpdateConnectingProgress($"{btErr}（{sec} 秒后第 {attempt + 1} 次自动重试）", btErr);
                            await Task.Delay(1000, ct).ConfigureAwait(false);
                        }
                        continue;
                    }

                    localHandle = btConn;
                    _activeTransportHandle = btConn;
                    readStream = btConn.ReadStream;
                    writeStream = btConn.WriteStream;
                    _writeStream = writeStream;
                    if (!string.IsNullOrWhiteSpace(btConn.DeviceName))
                    {
                        _remoteDeviceName = btConn.DeviceName;
                    }
                    Log($"蓝牙 RFCOMM 通道已连通：{btConn.DeviceName}（{btConn.EngineTag}）");
                }
                else
                {
                    string targetHost;
                    int targetPort;

                    if (transportMode == "usb")
                    {
                        var (ok, msg) = await _adb.EnsureForwardAsync(BridgeConstants.DefaultTcpPort).ConfigureAwait(false);
                        if (!IsCurrentSession()) return;
                        if (!ok)
                        {
                            if (!_settings.Current.AutoReconnect)
                            {
                                _state = ConnectionState.Disconnected;
                                _transportLabel = "未连接";
                                _connectingSinceUtc = null;
                                UpdateConnectingProgress(msg, msg);
                                return;
                            }
                            UpdateConnectingProgress(msg, msg);
                            await Task.Delay(2000, ct).ConfigureAwait(false);
                            continue;
                        }
                        targetHost = "127.0.0.1";
                        targetPort = BridgeConstants.DefaultTcpPort;
                    }
                    else
                    {
                        if (string.IsNullOrWhiteSpace(wifiHost))
                        {
                            if (!IsCurrentSession()) return;
                            _state = ConnectionState.Disconnected;
                            _transportLabel = "未连接";
                            _connectingSinceUtc = null;
                            UpdateConnectingProgress("请先选择手机或输入手机局域网 IP（或先用 USB 连接自动获取）", "未填写局域网 IP");
                            return;
                        }
                        targetHost = wifiHost.Trim();
                        targetPort = wifiPort > 0 ? wifiPort : BridgeConstants.DefaultTcpPort;
                    }

                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    connectCts.CancelAfter(4500);

                    var tcp = new TcpClient { NoDelay = true };
                    try
                    {
                        await tcp.ConnectAsync(targetHost, targetPort, connectCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        tcp.Dispose();
                        throw;
                    }

                    if (!IsCurrentSession())
                    {
                        tcp.Dispose();
                        return;
                    }

                    // Guard against transparent local proxy hijack on non-loopback LAN connections
                    if (transportMode == "wifi" &&
                        tcp.Client.LocalEndPoint is IPEndPoint localEp &&
                        IPAddress.IsLoopback(localEp.Address) &&
                        IPAddress.TryParse(targetHost, out var targetIp) &&
                        !IPAddress.IsLoopback(targetIp))
                    {
                        tcp.Dispose();
                        var proxyErr = $"本机代理拦截了 {targetHost}:{targetPort}，请在代理中放行内网或改用 USB / 蓝牙模式";
                        Log(proxyErr);
                        _state = ConnectionState.Disconnected;
                        _transportLabel = "未连接";
                        _connectingSinceUtc = null;
                        UpdateConnectingProgress(proxyErr, proxyErr);
                        return;
                    }

                    localHandle = tcp;
                    _activeTransportHandle = tcp;
                    var netStream = tcp.GetStream();
                    readStream = netStream;
                    writeStream = netStream;
                    _writeStream = writeStream;
                }

                if (!IsCurrentSession()) break;

                _state = ConnectionState.Connected;
                _connectingSinceUtc = null;
                _connectionAttempt = 0;
                _lastError = null;
                _statusDetail = "已建立通道，等待手机握手…";
                if (_playbackWanted && !_playbackStreaming)
                {
                    _playbackStatus = _statusDetail;
                }
                Interlocked.Exchange(ref _framesReceived, 0);
                _bytesInWindow = 0;
                _bitrateKbps = 0;
                _rttMs = 0;
                _hasRttSample = false;
                _windowStartUtc = DateTime.UtcNow;
                _lastAudioPacketUtc = DateTime.MinValue;
                EmitStats();

                // Verify initial HELLO arrives within 6 seconds (prevents hanging on half-open / proxied sockets)
                using (var helloCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    helloCts.CancelAfter(transportMode == "bluetooth" ? 6000 : 4000);
                    BridgeFrame? firstFrame;
                    try
                    {
                        firstFrame = await BridgeFrameCodec.ReadFrameAsync(readStream, helloCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new TimeoutException("通道已连通但等待手机握手超时，请确认手机端「手机互联」服务正在运行");
                    }
                    if (!IsCurrentSession()) break;
                    if (firstFrame is null)
                    {
                        throw new IOException("连接已建立但手机端立即关闭，请确认手机端已点「启动手机互联」");
                    }
                    HandleFrame(firstFrame.Value);
                }

                // Start only the modules the user actually enabled (Mic and Phone Audio are independent!)
                if (_micWanted && IsCurrentSession())
                {
                    await StartMicOnActiveStreamAsync(writeStream, ct).ConfigureAwait(false);
                }

                if (_playbackWanted && IsCurrentSession())
                {
                    await StartPlaybackOnActiveStreamAsync(writeStream, ct).ConfigureAwait(false);
                }

                if (!_micWanted && !_playbackWanted && IsCurrentSession())
                {
                    _statusDetail = "已连接手机 · 请按需开启「麦克风」或「手机声音播放」";
                    EmitStats();
                }

                // Start background heartbeat ping task
                using var hbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var hbTask = Task.Run(() => HeartbeatLoopAsync(writeStream, hbCts.Token), hbCts.Token);

                // Main read loop
                while (IsCurrentSession())
                {
                    var frame = await BridgeFrameCodec.ReadFrameAsync(readStream, ct).ConfigureAwait(false);
                    if (frame is null || !IsCurrentSession())
                    {
                        break;
                    }
                    HandleFrame(frame.Value);
                }

                hbCts.Cancel();
                try { await hbTask.ConfigureAwait(false); } catch { }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                if (!IsCurrentSession()) break;
                _lastError = "连接超时，请确认手机端服务已启动";
                _statusDetail = _lastError;
                Log(_statusDetail);
            }
            catch (Exception ex)
            {
                if (!IsCurrentSession()) break;
                _lastError = $"连接中断：{ex.Message}";
                _statusDetail = _lastError;
                Log(_statusDetail);
            }
            finally
            {
                if (Volatile.Read(ref _sessionGeneration) == sessionGen)
                {
                    CloseConnection();
                    ReleaseOwnedMicAudio();
                    ReleaseOwnedSpeakerAudio();
                    _micStreaming = false;
                    _playbackStreaming = false;
                }
                else
                {
                    try { localHandle?.Dispose(); } catch { }
                }
            }

            if (!IsCurrentSession()) break;

            if (!_settings.Current.AutoReconnect)
            {
                _state = ConnectionState.Disconnected;
                _transportLabel = "未连接";
                _connectingSinceUtc = null;
                if (_playbackWanted) _playbackStatus = _statusDetail;
                EmitStats();
                break;
            }

            _state = ConnectionState.Connecting;
            _connectingSinceUtc ??= DateTime.UtcNow;
            var dropPrefix = string.IsNullOrWhiteSpace(_lastError) ? "连接断开" : _lastError;
            UpdateConnectingProgress($"{dropPrefix}，2 秒后自动重连…", _lastError);

            try
            {
                await Task.Delay(2000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void HandleFrame(BridgeFrame frame)
    {
        switch (frame.Type)
        {
            case FrameType.Hello:
            {
                var hello = BridgeFrameCodec.DeserializeJson<PhoneHelloPayload>(frame.Payload);
                if (hello is not null)
                {
                    _remoteDeviceName = hello.DeviceName;
                    _remoteLanIps = hello.LanIps?.Where(ip => !string.IsNullOrWhiteSpace(ip)).ToList()
                        ?? new List<string>();
                    _statusDetail = $"已握手 · {hello.DeviceName}";
                    var ipNote = _remoteLanIps.Count > 0 ? $" · 局域网 IP: {_remoteLanIps[0]}" : "";
                    Log($"已连接手机：{hello.DeviceName}{ipNote}");
                    EmitStats();
                }
                break;
            }

            case FrameType.Control:
            {
                var ctrl = BridgeFrameCodec.DeserializeJson<ControlMessage>(frame.Payload);
                if (ctrl is null) break;

                if (ctrl.Module == "core" && ctrl.Event == "pong" && ctrl.ClientTs.HasValue)
                {
                    var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var sample = Math.Max(0, nowMs - ctrl.ClientTs.Value);
                    if (!_hasRttSample)
                    {
                        _rttMs = sample;
                        _hasRttSample = true;
                    }
                    else
                    {
                        // Smooth RTT with light EMA so live latency stays responsive without jitter spikes
                        _rttMs = (_rttMs * 0.35) + (sample * 0.65);
                    }

                    if (_lastAudioPacketUtc != DateTime.MinValue &&
                        (DateTime.UtcNow - _lastAudioPacketUtc).TotalSeconds > 2.2)
                    {
                        _bitrateKbps = 0;
                    }

                    EmitStats();
                }
                else if (ctrl.Module == "mic")
                {
                    if (ctrl.PhoneMuted.HasValue)
                    {
                        _phoneMuted = ctrl.PhoneMuted.Value;
                    }

                    if (ctrl.Event == "started")
                    {
                        _micStreaming = true;
                        _state = ConnectionState.Streaming;
                        _statusDetail = $"麦克风传输中 · {ctrl.SampleRate ?? _settings.Current.SampleRate}Hz";
                        Log(_statusDetail);
                    }
                    else if (ctrl.Event == "stopped")
                    {
                        _micStreaming = false;
                        _state = _playbackStreaming ? ConnectionState.Streaming : ConnectionState.Connected;
                        _statusDetail = _playbackStreaming ? "仅播放手机声音（麦克风已关闭）" : "已连接（麦克风已关闭）";
                    }
                    else if (ctrl.Event == "error")
                    {
                        _statusDetail = $"手机端错误：{ctrl.Message}";
                        Log(_statusDetail);
                    }
                    EmitStats();
                }
                else if (ctrl.Module == "playback")
                {
                    if (ctrl.Event == "started")
                    {
                        _playbackStreaming = true;
                        _playbackNeedPermission = false;
                        _state = ConnectionState.Streaming;
                        _playbackStatus = $"手机声音播放中 · {ctrl.SampleRate ?? 48000}Hz 立体声";
                        ApplyPcMixMode();
                        Log(_playbackStatus);
                    }
                    else if (ctrl.Event == "stopped")
                    {
                        _playbackStreaming = false;
                        ReleaseOwnedSpeakerAudio();
                        if (!_micStreaming && _state == ConnectionState.Streaming)
                        {
                            _state = ConnectionState.Connected;
                        }
                        _playbackStatus = "手机端已停止系统声音共享";
                    }
                    else if (ctrl.Event == "need_permission")
                    {
                        _playbackStreaming = false;
                        _playbackNeedPermission = true;
                        _playbackStatus = ctrl.Message ?? "请在手机屏幕点一次「授权共享手机声音」";
                        Log(_playbackStatus);
                    }
                    else if (ctrl.Event == "ready")
                    {
                        _playbackNeedPermission = false;
                        _playbackStatus = "手机已授权，正在自动开始播放…";
                        Log("手机已完成系统声音授权，自动开始播放");
                        var activeStream = _writeStream;
                        if (_playbackWanted && activeStream is not null)
                        {
                            _ = Task.Run(() => StartPlaybackOnActiveStreamAsync(activeStream, CancellationToken.None));
                        }
                    }
                    else if (ctrl.Event == "error")
                    {
                        _playbackStreaming = false;
                        _playbackStatus = $"手机声音捕获失败：{ctrl.Message}";
                        Log(_playbackStatus);
                    }
                    EmitStats();
                }
                break;
            }

            case FrameType.PhoneAudioPcm:
            case FrameType.PhoneAudioAdpcm:
            {
                if (frame.Payload.Length <= 4) break;
                if (frame.Type == FrameType.PhoneAudioAdpcm)
                {
                    var decoded = ImaAdpcmCodec.DecodeToPcm16(frame.Payload, 4, frame.Payload.Length - 4, channels: 2);
                    if (decoded.Length > 0)
                    {
                        _speakerAudio.PushPcm16(decoded, 0, decoded.Length);
                    }
                }
                else
                {
                    var pcmLen = frame.Payload.Length - 4;
                    _speakerAudio.PushPcm16(frame.Payload, 4, pcmLen);
                }

                var pbCount = Interlocked.Increment(ref _playbackFramesReceived);
                var updatedBitrate = RecordIncomingAudioBytes(frame.Payload.Length - 4);
                if (!_playbackStreaming)
                {
                    _playbackStreaming = true;
                    _playbackNeedPermission = false;
                    _playbackStatus = frame.Type == FrameType.PhoneAudioAdpcm
                        ? "手机声播放中 · 蓝牙 48kHz 高清立体声"
                        : "手机声播放中 · 48kHz 立体声";
                    EmitStats();
                }
                else if (pbCount == 1 || updatedBitrate)
                {
                    EmitStats();
                }
                break;
            }

            case FrameType.MicPcm:
            {
                if (frame.Payload.Length <= 4) break;
                _ = BinaryPrimitives.ReadUInt32BigEndian(frame.Payload.AsSpan(0, 4));
                var pcmLen = frame.Payload.Length - 4;
                _audio.PushPcm16(frame.Payload, 4, pcmLen);

                var count = Interlocked.Increment(ref _framesReceived);
                if (_state != ConnectionState.Streaming)
                {
                    _state = ConnectionState.Streaming;
                    _statusDetail = $"麦克风传输中 · {ResolveEffectiveMicSampleRate()}Hz";
                }

                var updatedBitrate = RecordIncomingAudioBytes(pcmLen);
                if (updatedBitrate || count == 1)
                {
                    EmitStats();
                }
                break;
            }
        }
    }

    private bool RecordIncomingAudioBytes(int byteCount)
    {
        var now = DateTime.UtcNow;
        _lastAudioPacketUtc = now;
        _bytesInWindow += byteCount;
        var elapsed = (now - _windowStartUtc).TotalSeconds;
        if (elapsed >= 1.0)
        {
            _bitrateKbps = (_bytesInWindow * 8.0 / 1000.0) / elapsed;
            _bytesInWindow = 0;
            _windowStartUtc = now;
            return true;
        }
        return false;
    }

    private async Task HeartbeatLoopAsync(Stream stream, CancellationToken ct)
    {
        // Send the first ping immediately after handshake so RTT appears right away (no 2s blind wait)
        var firstPing = true;
        while (!ct.IsCancellationRequested)
        {
            if (firstPing)
            {
                firstPing = false;
            }
            else
            {
                await Task.Delay(2000, ct).ConfigureAwait(false);
            }

            var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await SendControlAsync(stream, new ControlMessage(
                Module: "core",
                Action: "ping",
                ClientTs: ts), ct).ConfigureAwait(false);
        }
    }

    private async Task SendControlAsync(Stream stream, ControlMessage msg, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await BridgeFrameCodec.WriteJsonAsync(stream, FrameType.Control, msg, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private void CloseConnection()
    {
        _writeStream = null;
        var handle = Interlocked.Exchange(ref _activeTransportHandle, null);
        try { handle?.Dispose(); } catch { }
    }

    private void EmitStats() => StatsUpdated?.Invoke(CurrentStats);
    private void Log(string msg) => LogMessage?.Invoke(msg);

    public void Dispose()
    {
        StopSession();
        _sendLock.Dispose();
    }
}
