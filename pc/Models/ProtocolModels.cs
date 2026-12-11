using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhoneBridgePc.Models;

public static class BridgeConstants
{
    public const int DefaultTcpPort = 28860;
    public const int DiscoveryUdpPort = 28861;
    public const string AndroidPackage = "com.luckyxrfu.phonebridge";
    public const string AndroidActivity = "com.luckyxrfu.phonebridge/.MainActivity";
    public const int ProtocolVersion = 1;
    public static readonly Guid BluetoothRfcommUuid = Guid.Parse("8e7b4c20-6f3a-4b1e-9c2d-5a1f8e3d2b90");
}

public enum FrameType : byte
{
    Hello = 0x01,
    Control = 0x02,
    MicPcm = 0x10,

    // Reserved / active capability modules
    SpeakerPcm = 0x11,      // PC -> Phone playback (reserved)
    PhoneAudioPcm = 0x12,   // Phone media/system audio -> PC speaker (raw PCM)
    PhoneAudioAdpcm = 0x13, // Phone media/system audio -> PC speaker (4:1 IMA-ADPCM for HD wireless Bluetooth)
    CameraH264 = 0x20,
    SensorData = 0x30,
    BleBridge = 0x40
}

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

public sealed record AdbDeviceInfo(
    string Serial,
    string State,
    string Model,
    string Device,
    string DisplayName
);

public sealed record AdbStateSnapshot(
    bool AdbAvailable,
    string ResolvedAdbPath,
    string StatusCode,
    string StatusMessage,
    IReadOnlyList<AdbDeviceInfo> Devices,
    string? ActiveSerial
);

public sealed record DiscoveredPhone(
    string DeviceName,
    string IpAddress,
    int Port,
    string[] Capabilities,
    DateTime LastSeenUtc
)
{
    public string DisplayLabel => $"{DeviceName}  ({IpAddress}:{Port})";
}

public sealed record BluetoothDeviceItem(
    string DeviceId,
    string Name,
    bool IsLikelyAccessory = false,
    string CategoryTag = "手机",
    string IconGlyph = "📱"
)
{
    public string DisplayLabel => IsLikelyAccessory
        ? $"{IconGlyph} {Name}（{CategoryTag}）"
        : $"{IconGlyph} {Name}";
}

public sealed record BluetoothLinkPreview(
    string DeviceId,
    string DeviceName,
    bool IsPaired,
    bool IsConnected,
    string StatusLabel
);

public sealed record BluetoothProbeResult(
    string DeviceId,
    string DeviceName,
    bool ServiceOnline,
    bool DeviceReachable,
    uint Channel,
    string Message
);

public sealed record DiscoveredBluetoothDevice(
    string DeviceId,
    string Name,
    bool IsLikelyAccessory,
    string CategoryTag,
    string IconGlyph,
    bool CanPair
)
{
    public string DisplayLabel => IsLikelyAccessory
        ? $"{IconGlyph} {Name}（{CategoryTag}）"
        : $"{IconGlyph} {Name}";
}

public sealed record AudioDeviceInfo(
    string Id,
    string FriendlyName,
    bool IsVirtualCable,
    string? PairedCaptureName
)
{
    public string DisplayLabel => IsVirtualCable
        ? $"★ {FriendlyName}（虚拟声卡）"
        : FriendlyName;
}

public sealed record PhoneHelloPayload(
    string DeviceName,
    int Version,
    string[] Capabilities,
    string[]? LanIps
);

public sealed record ControlMessage(
    string Module,
    string? Action = null,
    string? Event = null,
    int? SampleRate = null,
    int? Channels = null,
    int? FrameMs = null,
    string? Source = null,
    bool? PhoneMuted = null,
    bool? EnableNs = null,
    bool? EnableAec = null,
    bool? EnableAgc = null,
    long? ClientTs = null,
    string? Message = null,
    string? Codec = null
);

public sealed record DiscoveryBeacon(
    string App,
    int Version,
    string DeviceName,
    int TcpPort,
    string[]? Capabilities
);

public enum ConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Streaming
}

public sealed record BridgeStats(
    ConnectionState State,
    string TransportMode,
    string TransportLabel,
    string? RemoteDeviceName,
    IReadOnlyList<string> RemoteLanIps,
    int SampleRate,
    string AudioSource,
    bool PhoneMuted,
    double RttMs,
    double BitrateKbps,
    double BufferMs,
    long FramesReceived,
    long FramesTrimmed,
    string StatusDetail,
    bool MicStreaming,
    bool PlaybackStreaming,
    bool PlaybackNeedPermission,
    string PlaybackStatus,
    long PlaybackFramesReceived,
    double SpeakerBufferMs,
    bool HasRttSample = false,
    DateTime? ConnectingSinceUtc = null,
    int ConnectionAttempt = 0,
    string? LastError = null
);

public sealed class AppSettings
{
    public string TransportMode { get; set; } = "usb"; // Legacy fallback: "usb", "wifi", "bluetooth"
    public string MicTransportMode { get; set; } = "usb"; // v2.0 independent mic transport: "usb", "wifi", "bluetooth"
    public string PlaybackTransportMode { get; set; } = "usb_scrcpy"; // v2.0 independent playback transport: "usb_scrcpy", "usb_app", "wifi", "bluetooth"
    public string WifiHost { get; set; } = "";
    public int WifiPort { get; set; } = BridgeConstants.DefaultTcpPort;
    public string BluetoothDeviceId { get; set; } = "";
    public string OutputDeviceId { get; set; } = "";
    public string SpeakerDeviceId { get; set; } = "";
    public float SpeakerVolume { get; set; } = 1.0f;
    public string SpeakerMixMode { get; set; } = "duck"; // "mix", "duck", "solo"
    public string PlaybackEngine { get; set; } = "scrcpy"; // Legacy fallback: "scrcpy", "app"
    public string LatencyProfile { get; set; } = "balanced"; // "ultra", "balanced", "stable"
    public int SampleRate { get; set; } = 48000;
    public string AudioSource { get; set; } = "mic"; // "mic" or "unprocessed" avoids double-NS conflict with Tencent Meeting
    public bool PhoneBypassEffects { get; set; } = true; // Disable Android NS/AEC/AGC so PC meeting app handles noise cancellation cleanly
    public float Gain { get; set; } = 1.4f;
    public float NoiseGateDb { get; set; } = -60f; // <= -60 means OFF
    public int TargetLatencyMs { get; set; } = 45;
    public bool AutoReconnect { get; set; } = true;
    public string CustomAdbPath { get; set; } = "";
    public string ThemeMode { get; set; } = "dark"; // "system", "dark", "light"
    public int SettingsSchemaVersion { get; set; } = 3;
}
