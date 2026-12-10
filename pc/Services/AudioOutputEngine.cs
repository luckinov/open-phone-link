using System.IO;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using PhoneBridgePc.Models;

namespace PhoneBridgePc.Services;

public sealed class AudioOutputEngine : IDisposable
{
    private static readonly (string RenderKeyword, string CaptureKeyword, int Priority)[] VirtualCablePairs =
    {
        ("CABLE Input", "CABLE Output", 100),
        ("VB-Audio", "CABLE Output", 95),
        ("VoiceMeeter Input", "VoiceMeeter Output", 90),
        ("VoiceMeeter Aux", "VoiceMeeter Aux Output", 88),
        ("Line 1 (Virtual Audio Cable)", "Line 1 (Virtual Audio Cable)", 85),
        ("Virtual Speaker", "Virtual Mic", 80),
        ("Steam Streaming Microphone", "Steam Streaming Microphone", 75),
    };

    private readonly object _sync = new();
    private WasapiOut? _wasapiOut;
    private BufferedWaveProvider? _buffer;
    private MicDspSampleProvider? _dsp;
    private volatile int _preBufferMs;
    private volatile bool _preBufferReady = true;

    private WasapiOut? _monitorOut;
    private BufferedWaveProvider? _monitorBuffer;
    private bool _monitorEnabled;

    private string? _activeDeviceId;
    private int _sampleRate = 48000;
    private int _channels = 1;
    private long _framesTrimmed;

    public bool IsMuted { get; private set; }
    public float Gain { get; private set; } = 1.0f;
    public float NoiseGateDb { get; private set; } = -60f;
    public int TargetLatencyMs { get; set; } = 60;

    public float CurrentRmsDb => _dsp?.CurrentRmsDb ?? -60f;
    public float CurrentPeakDb => _dsp?.CurrentPeakDb ?? -60f;
    public double BufferedMs => _buffer?.BufferedDuration.TotalMilliseconds ?? 0.0;
    public long FramesTrimmed => Interlocked.Read(ref _framesTrimmed);
    public bool IsRunning => _wasapiOut?.PlaybackState == PlaybackState.Playing;

    public static List<AudioDeviceInfo> EnumerateOutputDevices()
    {
        var ranked = new List<(AudioDeviceInfo Info, int Priority)>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var captureNames = new List<string>();
            foreach (var cap in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                captureNames.Add(cap.FriendlyName);
                cap.Dispose();
            }

            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var d in devices)
            {
                var name = d.FriendlyName;
                var match = FindVirtualCableMatch(name, captureNames);
                ranked.Add((
                    new AudioDeviceInfo(d.ID, name, match.IsVirtual, match.PairedCaptureName),
                    match.Priority));
                d.Dispose();
            }
        }
        catch
        {
            // Return empty list if audio subsystem unavailable
        }

        // Put highest-priority virtual cable devices first so user spots VB-CABLE / Steam Virtual Mic immediately
        return ranked
            .OrderByDescending(x => x.Priority)
            .ThenBy(x => x.Info.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Info)
            .ToList();
    }

    private static readonly string[] ExtraVirtualRenderKeywords =
    {
        "CABLE In 16ch",
        "Steam Streaming Speakers",
        "VB-Audio",
        "VoiceMeeter",
        "Virtual Audio Cable",
    };

    public static bool IsVirtualOrAuxRenderDevice(string name)
    {
        if (IsVirtualCableDeviceName(name)) return true;
        foreach (var kw in ExtraVirtualRenderKeywords)
        {
            if (name.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static (bool IsVirtual, string? PairedCaptureName, int Priority) FindVirtualCableMatch(
        string renderName,
        IReadOnlyList<string> activeCaptures)
    {
        // Skip VB-CABLE's 16ch auxiliary endpoint so it doesn't duplicate "CABLE Input"
        if (renderName.Contains("CABLE In 16ch", StringComparison.OrdinalIgnoreCase))
        {
            return (false, null, 0);
        }

        foreach (var pair in VirtualCablePairs)
        {
            if (renderName.Contains(pair.RenderKeyword, StringComparison.OrdinalIgnoreCase))
            {
                var paired = activeCaptures.FirstOrDefault(c =>
                    c.Contains(pair.CaptureKeyword, StringComparison.OrdinalIgnoreCase));
                return (true, paired, pair.Priority);
            }
        }
        return (false, null, 0);
    }

    public void ConfigureParameters(bool muted, float gain, float noiseGateDb, int targetLatencyMs)
    {
        IsMuted = muted;
        Gain = Math.Clamp(gain, 0f, 3.0f);
        NoiseGateDb = Math.Clamp(noiseGateDb, -60f, -15f);
        TargetLatencyMs = Math.Clamp(targetLatencyMs, 12, 200);

        var dsp = _dsp;
        if (dsp is not null)
        {
            dsp.Muted = IsMuted;
            dsp.Gain = Gain;
            dsp.NoiseGateDb = NoiseGateDb;
        }
    }

    public void SetMonitorEnabled(bool enabled)
    {
        lock (_sync)
        {
            if (_monitorEnabled == enabled) return;
            _monitorEnabled = enabled;
            StopMonitorLocked();
            if (_monitorEnabled && _wasapiOut is not null)
            {
                TryStartMonitorLocked(_sampleRate, _channels);
            }
        }
    }

    public static string? GetDefaultRenderDeviceId()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return dev.ID;
        }
        catch
        {
            return null;
        }
    }

    public static bool SetDefaultRenderDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return false;

        try
        {
            var policy = (IPolicyConfig)new PolicyConfigClient();
            try
            {
                policy.SetDefaultEndpoint(deviceId, Role.Console);
                policy.SetDefaultEndpoint(deviceId, Role.Multimedia);
                policy.SetDefaultEndpoint(deviceId, Role.Communications);
                return true;
            }
            finally
            {
                Marshal.ReleaseComObject(policy);
            }
        }
        catch
        {
            return false;
        }
    }

    [ComImport]
    [Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class PolicyConfigClient
    {
    }

    [ComImport]
    [Guid("f8679f50-850a-41cf-9c72-430f290290c8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(string pszDeviceName, IntPtr ppFormat);
        [PreserveSig] int GetDeviceFormat(string pszDeviceName, bool bDefault, IntPtr ppFormat);
        [PreserveSig] int ResetDeviceFormat(string pszDeviceName);
        [PreserveSig] int SetDeviceFormat(string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod(string pszDeviceName, bool bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod(string pszDeviceName, IntPtr pmftPeriod);
        [PreserveSig] int GetShareMode(string pszDeviceName, IntPtr pMode);
        [PreserveSig] int SetShareMode(string pszDeviceName, IntPtr mode);
        [PreserveSig] int GetPropertyValue(string pszDeviceName, bool bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetPropertyValue(string pszDeviceName, bool bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetDefaultEndpoint([In, MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, [In] Role eRole);
        [PreserveSig] int SetEndpointVisibility(string pszDeviceName, bool bVisible);
    }

    public (bool Ok, string Message) Start(
        string? deviceId,
        int sampleRate,
        int channels = 1,
        bool preferVirtualCable = true,
        int wasapiLatencyMs = 15,
        int preBufferMs = 0)
    {
        lock (_sync)
        {
            StopLocked();
            Interlocked.Exchange(ref _framesTrimmed, 0);

            _sampleRate = sampleRate;
            _channels = channels;
            _preBufferMs = Math.Clamp(preBufferMs, 0, 200);
            _preBufferReady = _preBufferMs <= 0;

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                MMDevice? device = null;

                if (!string.IsNullOrWhiteSpace(deviceId))
                {
                    try
                    {
                        device = enumerator.GetDevice(deviceId);
                        if (device.State != DeviceState.Active)
                        {
                            device.Dispose();
                            device = null;
                        }
                    }
                    catch
                    {
                        device = null;
                    }
                }

                if (device is null)
                {
                    if (preferVirtualCable)
                    {
                        // Prefer virtual cable if present, else fall back to system default
                        var all = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
                        var bestPriority = -1;
                        foreach (var d in all)
                        {
                            var prio = 0;
                            foreach (var pair in VirtualCablePairs)
                            {
                                if (d.FriendlyName.Contains(pair.RenderKeyword, StringComparison.OrdinalIgnoreCase))
                                {
                                    prio = pair.Priority;
                                    break;
                                }
                            }

                            if (prio > bestPriority)
                            {
                                device?.Dispose();
                                device = d;
                                bestPriority = prio;
                            }
                            else
                            {
                                d.Dispose();
                            }
                        }

                        if (bestPriority <= 0 || device is null)
                        {
                            device?.Dispose();
                            device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                        }
                    }
                    else
                    {
                        device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    }
                }

                _activeDeviceId = device.ID;
                var deviceName = device.FriendlyName;
                var mixFormat = device.AudioClient.MixFormat;

                // Ensure virtual cable loopback endpoints are calibrated for clean 1:1 unity gain:
                //  1. Render endpoint -> unmuted & 100% (0 dB)
                //  2. Paired Capture endpoint -> unmuted & <= 0 dB (Steam Streaming Mic defaults to +13.9 dB overdrive!)
                var volNote = "";
                if (preferVirtualCable && IsVirtualCableDeviceName(deviceName))
                {
                    try
                    {
                        var epVol = device.AudioEndpointVolume;
                        var prevPct = (int)Math.Round(epVol.MasterVolumeLevelScalar * 100);
                        if (epVol.Mute || epVol.MasterVolumeLevelScalar < 0.95f)
                        {
                            epVol.Mute = false;
                            epVol.MasterVolumeLevelScalar = 1.0f;
                            volNote = $"（输出已从 {prevPct}% 提至 100%";
                        }

                        var capDev = FindPairedCaptureDevice(enumerator, deviceName);
                        if (capDev is not null)
                        {
                            using (capDev)
                            {
                                var capVol = capDev.AudioEndpointVolume;
                                var capDb = capVol.MasterVolumeLevel;
                                if (capVol.Mute || capDb > 1.5f)
                                {
                                    capVol.Mute = false;
                                    if (capDb > 1.5f && capVol.VolumeRange.MinDecibels <= 0f && capVol.VolumeRange.MaxDecibels >= 0f)
                                    {
                                        capVol.MasterVolumeLevel = 0.0f;
                                        volNote += string.IsNullOrEmpty(volNote)
                                            ? $"（虚拟麦输入已从 +{capDb:F1}dB 过载校准为 0dB 防破音）"
                                            : $"，虚拟麦输入从 +{capDb:F1}dB 校准为 0dB）";
                                    }
                                    else if (!string.IsNullOrEmpty(volNote))
                                    {
                                        volNote += "）";
                                    }
                                }
                                else if (!string.IsNullOrEmpty(volNote))
                                {
                                    volNote += "）";
                                }
                            }
                        }
                        else if (!string.IsNullOrEmpty(volNote))
                        {
                            volNote += "）";
                        }
                    }
                    catch
                    {
                        // Ignore if endpoint volume interface unavailable
                    }
                }

                var inputFormat = new WaveFormat(sampleRate, 16, channels);
                _buffer = new BufferedWaveProvider(inputFormat)
                {
                    BufferDuration = TimeSpan.FromMilliseconds(600),
                    DiscardOnBufferOverflow = true,
                    ReadFully = true
                };

                ISampleProvider chain = _buffer.ToSampleProvider();
                _dsp = new MicDspSampleProvider(chain)
                {
                    Muted = IsMuted,
                    Gain = Gain,
                    NoiseGateDb = NoiseGateDb
                };
                chain = _dsp;

                // Resample to WASAPI shared mix rate if needed (e.g. 48kHz <-> 44.1kHz)
                if (chain.WaveFormat.SampleRate != mixFormat.SampleRate)
                {
                    chain = new WdlResamplingSampleProvider(chain, mixFormat.SampleRate);
                }

                // Adapt mono -> stereo or device channel count cleanly
                if (chain.WaveFormat.Channels == 1 && mixFormat.Channels == 2)
                {
                    chain = new MonoToStereoSampleProvider(chain);
                }
                else if (chain.WaveFormat.Channels != mixFormat.Channels)
                {
                    var mux = new MultiplexingSampleProvider(new[] { chain }, mixFormat.Channels);
                    for (var ch = 0; ch < mixFormat.Channels; ch++)
                    {
                        mux.ConnectInputToOutput(ch % chain.WaveFormat.Channels, ch);
                    }
                    chain = mux;
                }

                var clampedWasapiLatency = Math.Clamp(wasapiLatencyMs, 15, 50);
                _wasapiOut = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: clampedWasapiLatency);
                _wasapiOut.Init(chain);
                if (_preBufferReady)
                {
                    _wasapiOut.Play();
                }

                if (_monitorEnabled)
                {
                    TryStartMonitorLocked(sampleRate, channels);
                }

                return (true, $"音频已输出至 {deviceName} ({sampleRate}Hz → {mixFormat.SampleRate}Hz, WASAPI {clampedWasapiLatency}ms){volNote}");
            }
            catch (Exception ex)
            {
                StopLocked();
                return (false, $"初始化音频输出失败：{ex.Message}");
            }
        }
    }

    private static bool IsVirtualCableDeviceName(string name)
    {
        if (name.Contains("CABLE In 16ch", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        foreach (var pair in VirtualCablePairs)
        {
            if (name.Contains(pair.RenderKeyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static MMDevice? FindPairedCaptureDevice(MMDeviceEnumerator enumerator, string renderName)
    {
        foreach (var pair in VirtualCablePairs)
        {
            if (renderName.Contains(pair.RenderKeyword, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var cap in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                {
                    if (cap.FriendlyName.Contains(pair.CaptureKeyword, StringComparison.OrdinalIgnoreCase))
                    {
                        return cap;
                    }
                    cap.Dispose();
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Checks whether a virtual cable's Render and Capture Windows MixFormats mismatch
    /// (e.g. Steam Streaming Microphone defaults to Render 48kHz 2ch vs Capture 44.1kHz 1ch,
    /// which causes its driver to output 0.46x slow-motion audio!).
    /// </summary>
    public static string? CheckVirtualCableFormatMismatch(string? virtualRenderDeviceId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var render = !string.IsNullOrWhiteSpace(virtualRenderDeviceId)
                ? enumerator.GetDevice(virtualRenderDeviceId)
                : enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

            if (!render.FriendlyName.Contains("Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var cap = FindPairedCaptureDevice(enumerator, render.FriendlyName);
            if (cap is null) return null;

            using (cap)
            {
                var rf = render.AudioClient.MixFormat;
                var cf = cap.AudioClient.MixFormat;
                if (rf.SampleRate != cf.SampleRate || rf.Channels != cf.Channels)
                {
                    var ratio = (double)(cf.SampleRate * cf.Channels) / (rf.SampleRate * rf.Channels);
                    return $"检测到「Steam Streaming Microphone」驱动格式不匹配（输出 {rf.SampleRate}Hz {rf.Channels}ch → 录音 {cf.SampleRate}Hz {cf.Channels}ch），其驱动会直接裸拷字节导致声音变成 {ratio:F2}× 慢速失真！请点击下方「一键安装 VB-CABLE」切换为专业 1:1 虚拟声卡。";
                }
            }
        }
        catch { }
        return null;
    }

    public static string RecordingsDirectory
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PhoneBridgePc",
                "recordings");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>
    /// Records real audio from the paired virtual microphone for 3 seconds, saves it as a standard WAV file
    /// in %LocalAppData%\PhoneBridgePc\recordings\, computes real peak/RMS levels, and immediately plays
    /// it back through the user-selected PC speaker/headphones.
    /// </summary>
    public static Task<(bool Ok, string Summary, string? SavedWavPath)> RecordAndPlaybackVirtualMicAsync(
        string? virtualRenderDeviceId,
        string? speakerDeviceId,
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        return Task.Run<(bool Ok, string Summary, string? SavedWavPath)>(() =>
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                using var render = !string.IsNullOrWhiteSpace(virtualRenderDeviceId)
                    ? enumerator.GetDevice(virtualRenderDeviceId)
                    : enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

                var capDev = FindPairedCaptureDevice(enumerator, render.FriendlyName);
                if (capDev is null)
                {
                    return (false, $"当前所选「{render.FriendlyName}」不是成对虚拟声卡，无法录制虚拟麦克风。", null);
                }

                using (capDev)
                {
                    // Auto-calibrate unity gain (0 dB) if overdriven
                    var capVol = capDev.AudioEndpointVolume;
                    if (capVol.Mute) capVol.Mute = false;
                    if (capVol.MasterVolumeLevel > 1.5f && capVol.VolumeRange.MinDecibels <= 0f && capVol.VolumeRange.MaxDecibels >= 0f)
                    {
                        capVol.MasterVolumeLevel = 0.0f;
                    }

                    // Resolve the user-selected physical playback device (NEVER play back into the virtual cable!)
                    MMDevice? playbackDev = null;
                    if (!string.IsNullOrWhiteSpace(speakerDeviceId))
                    {
                        try
                        {
                            var cand = enumerator.GetDevice(speakerDeviceId);
                            if (cand.State == DeviceState.Active && !IsVirtualOrAuxRenderDevice(cand.FriendlyName))
                            {
                                playbackDev = cand;
                            }
                            else
                            {
                                cand.Dispose();
                            }
                        }
                        catch { }
                    }
                    if (playbackDev is null)
                    {
                        try
                        {
                            var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                            if (!IsVirtualOrAuxRenderDevice(def.FriendlyName))
                            {
                                playbackDev = def;
                            }
                            else
                            {
                                def.Dispose();
                            }
                        }
                        catch { }
                    }
                    if (playbackDev is null)
                    {
                        foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                        {
                            if (!IsVirtualOrAuxRenderDevice(d.FriendlyName))
                            {
                                playbackDev = d;
                                break;
                            }
                            d.Dispose();
                        }
                    }

                    using var recordedStream = new MemoryStream();
                    var streamLock = new object();
                    WaveFormat captureFormat;
                    float maxPeak = 0f;
                    double sumSq = 0;
                    long sampleCount = 0;

                    using (var cap = new WasapiCapture(capDev))
                    {
                        captureFormat = cap.WaveFormat;
                        cap.DataAvailable += (_, e) =>
                        {
                            if (e.BytesRecorded <= 0) return;
                            lock (streamLock)
                            {
                                recordedStream.Write(e.Buffer, 0, e.BytesRecorded);
                            }
                            for (var i = 0; i + 3 < e.BytesRecorded; i += 4)
                            {
                                var v = BitConverter.ToSingle(e.Buffer, i);
                                var a = MathF.Abs(v);
                                if (a > maxPeak) maxPeak = a;
                                sumSq += v * v;
                                sampleCount++;
                            }
                        };

                        cap.StartRecording();
                        for (var sec = 3; sec >= 1; sec--)
                        {
                            if (ct.IsCancellationRequested) break;
                            onProgress?.Invoke($"● 正在从「{capDev.FriendlyName}」真实录音（还剩 {sec} 秒），请对着手机正常说话…");
                            Thread.Sleep(1000);
                        }
                        cap.StopRecording();
                        Thread.Sleep(120);
                    }

                    if (ct.IsCancellationRequested)
                    {
                        playbackDev?.Dispose();
                        return (false, "录音回放测试已取消。", null);
                    }

                    var rawBytes = recordedStream.ToArray();
                    if (rawBytes.Length == 0)
                    {
                        playbackDev?.Dispose();
                        return (false, $"未从「{capDev.FriendlyName}」录到任何数据，请检查 Windows 麦克风隐私权限。", null);
                    }

                    // Save standard playable 16-bit PCM WAV file for inspection
                    var wavPath = Path.Combine(RecordingsDirectory, $"mic-test-{DateTime.Now:yyyyMMdd-HHmmss}.wav");
                    try
                    {
                        using var rawForFile = new RawSourceWaveStream(rawBytes, 0, rawBytes.Length, captureFormat);
                        var pcm16Provider = new SampleToWaveProvider16(rawForFile.ToSampleProvider());
                        WaveFileWriter.CreateWaveFile(wavPath, pcm16Provider);
                        File.Copy(wavPath, Path.Combine(RecordingsDirectory, "latest-mic-test.wav"), overwrite: true);
                    }
                    catch
                    {
                        wavPath = null;
                    }

                    var rms = sampleCount > 0 ? MathF.Sqrt((float)(sumSq / sampleCount)) : 0f;
                    var peakDb = maxPeak > 1e-5f ? 20f * MathF.Log10(maxPeak) : -90f;
                    var rmsDb = rms > 1e-5f ? 20f * MathF.Log10(rms) : -90f;

                    if (playbackDev is null)
                    {
                        return (maxPeak >= 0.002f, $"录音完成（峰值 {peakDb:F1} dB），已保存 WAV，但未找到物理耳机/音箱回放。", wavPath);
                    }

                    using (playbackDev)
                    {
                        var spkName = playbackDev.FriendlyName;
                        onProgress?.Invoke($"▶ 正在通过「{spkName}」回放刚才录到的 3 秒虚拟麦声音（峰值 {peakDb:F1} dB）…");

                        using var playStream = new RawSourceWaveStream(rawBytes, 0, rawBytes.Length, captureFormat);
                        ISampleProvider chain = playStream.ToSampleProvider();
                        var outMix = playbackDev.AudioClient.MixFormat;

                        if (chain.WaveFormat.SampleRate != outMix.SampleRate)
                        {
                            chain = new WdlResamplingSampleProvider(chain, outMix.SampleRate);
                        }
                        if (chain.WaveFormat.Channels == 1 && outMix.Channels == 2)
                        {
                            chain = new MonoToStereoSampleProvider(chain);
                        }
                        else if (chain.WaveFormat.Channels != outMix.Channels)
                        {
                            var mux = new MultiplexingSampleProvider(new[] { chain }, outMix.Channels);
                            for (var ch = 0; ch < outMix.Channels; ch++)
                            {
                                mux.ConnectInputToOutput(ch % chain.WaveFormat.Channels, ch);
                            }
                            chain = mux;
                        }

                        using var playDone = new ManualResetEventSlim(false);
                        using var wasapiOut = new WasapiOut(playbackDev, AudioClientShareMode.Shared, useEventSync: true, latency: 40);
                        wasapiOut.PlaybackStopped += (_, _) => playDone.Set();
                        wasapiOut.Init(chain);
                        wasapiOut.Play();

                        playDone.Wait(TimeSpan.FromSeconds(5), ct);
                        try { wasapiOut.Stop(); } catch { }

                        var savedNote = !string.IsNullOrWhiteSpace(wavPath) ? $"\n录音已保存：{Path.GetFileName(wavPath)}" : "";
                        if (maxPeak < 0.002f)
                        {
                            return (false, $"已通过「{spkName}」回放，但几乎无声（峰值 {peakDb:F1} dB）：请确认右上角已点「开启麦克风」且未静音。{savedNote}", wavPath);
                        }

                        var clipWarn = maxPeak > 0.98f ? " ⚠ 轻微削波" : "，无削波";
                        return (true, $"✓ 已通过「{spkName}」回放完成：峰值 {peakDb:F1} dB / 均方根 {rmsDb:F1} dB{clipWarn}。{savedNote}", wavPath);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return (false, "录音回放测试已取消。", null);
            }
            catch (Exception ex)
            {
                return (false, $"录音回放测试失败：{ex.Message}", null);
            }
        }, ct);
    }

    public void PushPcm16(byte[] pcmBytes, int offset, int count)
    {
        var buf = _buffer;
        if (buf is null || count <= 0) return;

        // Thread-safe drift control: NEVER call buf.Read() from the producer thread
        // (calling Read concurrently with WASAPI audio thread corrupts sample frames!).
        // Instead, use generous hysteresis and simply skip incoming overflow frames cleanly.
        var maxAllowedMs = Math.Max(TargetLatencyMs + 80, TargetLatencyMs * 2);
        var currentMs = buf.BufferedDuration.TotalMilliseconds;
        if (currentMs > maxAllowedMs)
        {
            Interlocked.Increment(ref _framesTrimmed);
            return;
        }

        buf.AddSamples(pcmBytes, offset, count);

        // Smooth pre-buffering for wireless playback: wait until jitter cushion fills before starting WASAPI
        if (!_preBufferReady && buf.BufferedDuration.TotalMilliseconds >= _preBufferMs)
        {
            lock (_sync)
            {
                if (!_preBufferReady && _wasapiOut is not null)
                {
                    _preBufferReady = true;
                    try { _wasapiOut.Play(); } catch { }
                }
            }
        }

        var monBuf = _monitorBuffer;
        if (_monitorEnabled && monBuf is not null)
        {
            if (monBuf.BufferedDuration.TotalMilliseconds > maxAllowedMs)
            {
                monBuf.ClearBuffer();
            }
            monBuf.AddSamples(pcmBytes, offset, count);
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            StopLocked();
        }
    }

    private void TryStartMonitorLocked(int sampleRate, int channels)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var defaultDev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (defaultDev.ID == _activeDeviceId)
            {
                defaultDev.Dispose();
                return;
            }

            var mixFormat = defaultDev.AudioClient.MixFormat;
            var inputFormat = new WaveFormat(sampleRate, 16, channels);
            _monitorBuffer = new BufferedWaveProvider(inputFormat)
            {
                BufferDuration = TimeSpan.FromMilliseconds(400),
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };

            ISampleProvider chain = _monitorBuffer.ToSampleProvider();
            if (chain.WaveFormat.SampleRate != mixFormat.SampleRate)
            {
                chain = new WdlResamplingSampleProvider(chain, mixFormat.SampleRate);
            }
            if (chain.WaveFormat.Channels == 1 && mixFormat.Channels == 2)
            {
                chain = new MonoToStereoSampleProvider(chain);
            }

            _monitorOut = new WasapiOut(defaultDev, AudioClientShareMode.Shared, useEventSync: true, latency: 35);
            _monitorOut.Init(chain);
            _monitorOut.Play();
        }
        catch
        {
            StopMonitorLocked();
        }
    }

    private void StopMonitorLocked()
    {
        try { _monitorOut?.Stop(); } catch { }
        try { _monitorOut?.Dispose(); } catch { }
        _monitorOut = null;
        _monitorBuffer = null;
    }

    private void StopLocked()
    {
        StopMonitorLocked();
        try { _wasapiOut?.Stop(); } catch { }
        try { _wasapiOut?.Dispose(); } catch { }
        _wasapiOut = null;
        _buffer = null;
        _dsp = null;
        _activeDeviceId = null;
    }

    public void Dispose()
    {
        Stop();
    }

    private sealed class MicDspSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private float _muteRamp = 1.0f;
        private float _gateEnvelope = 1.0f;
        private float _rmsDb = -60f;
        private float _peakDb = -60f;

        public volatile bool Muted;
        public volatile float Gain = 1.0f;
        public volatile float NoiseGateDb = -60f;

        public float CurrentRmsDb => _rmsDb;
        public float CurrentPeakDb => _peakDb;
        public WaveFormat WaveFormat => _source.WaveFormat;

        public MicDspSampleProvider(ISampleProvider source)
        {
            _source = source;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            var read = _source.Read(buffer, offset, count);
            if (read <= 0) return read;

            var muted = Muted;
            var gain = Gain;
            var gateThresholdDb = NoiseGateDb;
            var gateActive = gateThresholdDb > -59.5f;
            var gateThresholdLinear = gateActive ? MathF.Pow(10f, gateThresholdDb / 20f) : 0f;

            var sampleRate = Math.Max(8000, WaveFormat.SampleRate);
            var muteStep = 1.0f / (sampleRate * 0.015f); // 15ms clickless fade
            var gateAttack = 1.0f / (sampleRate * 0.005f); // 5ms open
            var gateRelease = 1.0f / (sampleRate * 0.140f); // 140ms smooth close

            double sumSq = 0;
            float peak = 0;

            for (var i = 0; i < read; i++)
            {
                var s = buffer[offset + i];

                // Noise gate envelope on raw input
                if (gateActive)
                {
                    var abs = MathF.Abs(s);
                    if (abs >= gateThresholdLinear)
                    {
                        _gateEnvelope = MathF.Min(1.0f, _gateEnvelope + gateAttack);
                    }
                    else
                    {
                        _gateEnvelope = MathF.Max(0.0f, _gateEnvelope - gateRelease);
                    }
                }
                else
                {
                    _gateEnvelope = 1.0f;
                }

                // Soft mute ramp
                if (muted)
                {
                    _muteRamp = MathF.Max(0.0f, _muteRamp - muteStep);
                }
                else
                {
                    _muteRamp = MathF.Min(1.0f, _muteRamp + muteStep);
                }

                var processed = s * gain * _gateEnvelope * _muteRamp;

                // Soft limiter above 0.85 to avoid harsh digital clipping
                if (MathF.Abs(processed) > 0.85f)
                {
                    processed = MathF.Tanh(processed);
                }

                buffer[offset + i] = processed;

                var a = MathF.Abs(processed);
                if (a > peak) peak = a;
                sumSq += processed * processed;
            }

            var rms = MathF.Sqrt((float)(sumSq / read));
            var rmsDb = rms > 1e-5f ? Math.Clamp(20f * MathF.Log10(rms), -60f, 0f) : -60f;
            var peakDb = peak > 1e-5f ? Math.Clamp(20f * MathF.Log10(peak), -60f, 0f) : -60f;

            // Smooth meter decay
            _rmsDb = rmsDb > _rmsDb ? rmsDb : (_rmsDb * 0.75f + rmsDb * 0.25f);
            _peakDb = peakDb > _peakDb ? peakDb : (_peakDb * 0.80f + peakDb * 0.20f);

            return read;
        }
    }
}
