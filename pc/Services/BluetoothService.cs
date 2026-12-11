using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using PhoneBridgePc.Models;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;

namespace PhoneBridgePc.Services;

public sealed class BluetoothConnection : IDisposable
{
    public Stream ReadStream { get; }
    public Stream WriteStream { get; }
    public string DeviceName { get; }
    public uint? RfcommChannel { get; }
    public string EngineTag { get; }

    private readonly StreamSocket? _socket;
    private readonly RfcommDeviceService? _service;
    private readonly BluetoothDevice? _device;
    private readonly Win32RfcommStream? _win32Stream;

    public BluetoothConnection(
        BluetoothDevice device,
        RfcommDeviceService service,
        StreamSocket socket)
    {
        _device = device;
        _service = service;
        _socket = socket;
        DeviceName = device.Name;
        EngineTag = "WinRT";
        ReadStream = socket.InputStream.AsStreamForRead(bufferSize: 4096);
        WriteStream = socket.OutputStream.AsStreamForWrite(bufferSize: 4096);
    }

    internal BluetoothConnection(
        string deviceName,
        Win32RfcommStream stream,
        uint channel)
    {
        _win32Stream = stream;
        DeviceName = deviceName;
        RfcommChannel = channel;
        EngineTag = $"RFCOMM #{channel}";
        ReadStream = stream;
        WriteStream = stream;
    }

    public void Dispose()
    {
        if (_win32Stream is not null)
        {
            try { _win32Stream.Dispose(); } catch { }
            return;
        }
        try { ReadStream.Dispose(); } catch { }
        try { WriteStream.Dispose(); } catch { }
        try { _socket?.Dispose(); } catch { }
        try { _service?.Dispose(); } catch { }
        try { _device?.Dispose(); } catch { }
    }
}

internal sealed class Win32RfcommStream : Stream
{
    private const int SdBoth = 2;
    private static readonly IntPtr InvalidSocket = new(-1);

    private long _socketHandle;
    private readonly object _writeLock = new();

    public Win32RfcommStream(IntPtr socket)
    {
        _socketHandle = socket.ToInt64();
    }

    private IntPtr GetSocket() => new(Volatile.Read(ref _socketHandle));

    public override bool CanRead => Volatile.Read(ref _socketHandle) != InvalidSocket.ToInt64();
    public override bool CanSeek => false;
    public override bool CanWrite => Volatile.Read(ref _socketHandle) != InvalidSocket.ToInt64();
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        var sock = GetSocket();
        if (sock == InvalidSocket) return 0;
        if (count <= 0) return 0;

        byte[] target = offset == 0 ? buffer : new byte[count];
        int n = Win32BluetoothNative.recv(sock, target, count, 0);
        if (n > 0)
        {
            if (offset != 0) Buffer.BlockCopy(target, 0, buffer, offset, n);
            return n;
        }
        if (n == 0) return 0;

        var err = Win32BluetoothNative.WSAGetLastError();
        if (Volatile.Read(ref _socketHandle) == InvalidSocket.ToInt64()) return 0;
        throw new IOException($"蓝牙读取失败 (WSA {err})");
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var ctr = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(CloseSocket)
            : default;

        try
        {
            return await Task.Run(() => Read(buffer, offset, count)).ConfigureAwait(false);
        }
        catch when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tmp = new byte[buffer.Length];
        var n = await ReadAsync(tmp, 0, tmp.Length, cancellationToken).ConfigureAwait(false);
        if (n > 0) tmp.AsSpan(0, n).CopyTo(buffer.Span);
        return n;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        var sock = GetSocket();
        if (sock == InvalidSocket) throw new IOException("蓝牙连接已关闭");
        if (count <= 0) return;

        lock (_writeLock)
        {
            int sentTotal = 0;
            while (sentTotal < count)
            {
                int chunkLen = count - sentTotal;
                byte[] chunk;
                if (offset == 0 && sentTotal == 0)
                {
                    chunk = buffer;
                }
                else
                {
                    chunk = new byte[chunkLen];
                    Buffer.BlockCopy(buffer, offset + sentTotal, chunk, 0, chunkLen);
                }

                int sent = Win32BluetoothNative.send(sock, chunk, chunkLen, 0);
                if (sent <= 0)
                {
                    var err = Win32BluetoothNative.WSAGetLastError();
                    throw new IOException($"蓝牙写入失败 (WSA {err})");
                }
                sentTotal += sent;
            }
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() => Write(buffer, offset, count), cancellationToken);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var arr = buffer.ToArray();
        return new ValueTask(WriteAsync(arr, 0, arr.Length, cancellationToken));
    }

    private void CloseSocket()
    {
        var prev = Interlocked.Exchange(ref _socketHandle, InvalidSocket.ToInt64());
        if (prev != InvalidSocket.ToInt64())
        {
            var sock = new IntPtr(prev);
            try { Win32BluetoothNative.shutdown(sock, SdBoth); } catch { }
            try { Win32BluetoothNative.closesocket(sock); } catch { }
        }
    }

    protected override void Dispose(bool disposing)
    {
        CloseSocket();
        base.Dispose(disposing);
    }
}

internal static class Win32BluetoothNative
{
    public const int AfBth = 32;
    public const int SockStream = 1;
    public const int BthProtoRfcomm = 3;
    public const uint NsBth = 16;
    public const uint LupReturnName = 0x0010;
    public const uint LupReturnType = 0x0020;
    public const uint LupReturnAddr = 0x0100;
    public const uint LupFlushCache = 0x1000;
    public const int FionBio = unchecked((int)0x8004667E);
    public const int SolSocket = 0xFFFF;
    public const int SoSndTimeo = 0x1005;
    public const int SoRcvTimeo = 0x1006;
    public const int SoError = 0x1007;
    public const int WsaEWouldBlock = 10035;
    public const int WsaEInProgress = 10036;
    public const int WsaENoMore = 10110;
    public const int WsaServiceNotFound = 10108;

    public static readonly Guid RfcommProtocolUuid = Guid.Parse("00000003-0000-1000-8000-00805f9b34fb");
    private static readonly Lazy<bool> WsaInitialized = new(() =>
    {
        try { return WSAStartup(0x0202, out _) == 0; }
        catch { return false; }
    });

    public static bool EnsureWsa() => WsaInitialized.Value;

    [StructLayout(LayoutKind.Sequential)]
    public struct WSADATA
    {
        public ushort wVersion;
        public ushort wHighVersion;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 257)] public byte[] szDescription;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 129)] public byte[] szSystemStatus;
        public ushort iMaxSockets;
        public ushort iMaxUdpDg;
        public IntPtr lpVendorInfo;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WSAQUERYSET
    {
        public uint dwSize;
        public string? lpszServiceInstanceName;
        public IntPtr lpServiceClassId;
        public IntPtr lpVersion;
        public string? lpszComment;
        public uint dwNameSpace;
        public IntPtr lpNSProviderId;
        public string? lpszContext;
        public uint dwNumberOfProtocols;
        public IntPtr lpafpProtocols;
        public string? lpszQueryString;
        public uint dwNumberOfCsAddrs;
        public IntPtr lpcsaBuffer;
        public uint dwOutputFlags;
        public IntPtr lpBlob;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SOCKET_ADDRESS
    {
        public IntPtr lpSockaddr;
        public int iSockaddrLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CSADDR_INFO
    {
        public SOCKET_ADDRESS LocalAddr;
        public SOCKET_ADDRESS RemoteAddr;
        public int iSocketType;
        public int iProtocol;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct SOCKADDR_BTH
    {
        public ushort addressFamily;
        public ulong btAddr;
        public Guid serviceClassId;
        public uint port;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FD_SET_SINGLE
    {
        public uint fd_count;
        public IntPtr fd_0;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TIMEVAL
    {
        public int tv_sec;
        public int tv_usec;
    }

    [DllImport("ws2_32.dll")]
    public static extern int WSAStartup(ushort wVersionRequested, out WSADATA lpWSAData);

    [DllImport("ws2_32.dll")]
    public static extern int WSAGetLastError();

    [DllImport("ws2_32.dll", CharSet = CharSet.Unicode)]
    public static extern int WSALookupServiceBeginW(
        ref WSAQUERYSET lpqsRestrictions,
        uint dwControlFlags,
        out IntPtr lphLookup);

    [DllImport("ws2_32.dll", CharSet = CharSet.Unicode)]
    public static extern int WSALookupServiceNextW(
        IntPtr hLookup,
        uint dwControlFlags,
        ref uint lpdwBufferLength,
        IntPtr lpqsResults);

    [DllImport("ws2_32.dll")]
    public static extern int WSALookupServiceEnd(IntPtr hLookup);

    [DllImport("ws2_32.dll")]
    public static extern IntPtr socket(int af, int type, int protocol);

    [DllImport("ws2_32.dll")]
    public static extern int connect(IntPtr s, ref SOCKADDR_BTH name, int namelen);

    [DllImport("ws2_32.dll")]
    public static extern int ioctlsocket(IntPtr s, int cmd, ref uint argp);

    [DllImport("ws2_32.dll")]
    public static extern int select(
        int nfds,
        IntPtr readfds,
        ref FD_SET_SINGLE writefds,
        ref FD_SET_SINGLE exceptfds,
        ref TIMEVAL timeout);

    [DllImport("ws2_32.dll")]
    public static extern int setsockopt(IntPtr s, int level, int optname, ref uint optval, int optlen);

    [DllImport("ws2_32.dll")]
    public static extern int getsockopt(IntPtr s, int level, int optname, out int optval, ref int optlen);

    [DllImport("ws2_32.dll")]
    public static extern int recv(IntPtr s, byte[] buf, int len, int flags);

    [DllImport("ws2_32.dll")]
    public static extern int send(IntPtr s, byte[] buf, int len, int flags);

    [DllImport("ws2_32.dll")]
    public static extern int shutdown(IntPtr s, int how);

    [DllImport("ws2_32.dll")]
    public static extern int closesocket(IntPtr s);

    public sealed record SdpQueryResult(
        List<(string ServiceName, uint Channel)> Matches,
        int WsaError);

    public static SdpQueryResult QuerySdpServices(string macWithColons, Guid serviceUuid, bool flushCache)
    {
        var matches = new List<(string ServiceName, uint Channel)>();
        if (!EnsureWsa()) return new SdpQueryResult(matches, -1);

        var guidPtr = Marshal.AllocHGlobal(16);
        try
        {
            Marshal.Copy(serviceUuid.ToByteArray(), 0, guidPtr, 16);
            var qs = new WSAQUERYSET
            {
                dwSize = (uint)Marshal.SizeOf<WSAQUERYSET>(),
                dwNameSpace = NsBth,
                lpServiceClassId = guidPtr,
                lpszContext = $"({macWithColons})"
            };

            uint flags = LupReturnName | LupReturnAddr | LupReturnType;
            if (flushCache) flags |= LupFlushCache;

            int rc = WSALookupServiceBeginW(ref qs, flags, out var hLookup);
            if (rc != 0)
            {
                return new SdpQueryResult(matches, WSAGetLastError());
            }

            try
            {
                const uint bufLen = 16384;
                var buf = Marshal.AllocHGlobal((int)bufLen);
                try
                {
                    while (true)
                    {
                        uint curLen = bufLen;
                        rc = WSALookupServiceNextW(hLookup, flags, ref curLen, buf);
                        if (rc != 0)
                        {
                            int err = WSAGetLastError();
                            return new SdpQueryResult(matches, matches.Count > 0 ? 0 : err);
                        }

                        var res = Marshal.PtrToStructure<WSAQUERYSET>(buf);
                        uint port = 0;
                        if (res.dwNumberOfCsAddrs > 0 && res.lpcsaBuffer != IntPtr.Zero)
                        {
                            var cs = Marshal.PtrToStructure<CSADDR_INFO>(res.lpcsaBuffer);
                            if (cs.RemoteAddr.lpSockaddr != IntPtr.Zero &&
                                cs.RemoteAddr.iSockaddrLength >= Marshal.SizeOf<SOCKADDR_BTH>())
                            {
                                var sa = Marshal.PtrToStructure<SOCKADDR_BTH>(cs.RemoteAddr.lpSockaddr);
                                port = sa.port;
                            }
                        }

                        if (port is >= 1 and <= 30)
                        {
                            matches.Add((res.lpszServiceInstanceName ?? "", port));
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            finally
            {
                WSALookupServiceEnd(hLookup);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(guidPtr);
        }
    }
}

public static class BluetoothService
{
    private static readonly Regex MacInDeviceIdRegex = new(
        @"(?<mac>[0-9a-fA-F]{2}(?::[0-9a-fA-F]{2}){5})$",
        RegexOptions.Compiled);

    private static readonly string[] AudioAccessoryKeywords =
    {
        "bose", "quietcomfort", "qc35", "qc45", "qc ultra", "tws", "airpods", "buds", "freebuds",
        "enco", "headset", "headphone", "earphone", "earbuds", "speaker", "soundlink", "wh-1000",
        "wf-1000", "jbl", "beats", "marshall", "edifier", "漫步者", "soundcore", "sennheiser",
        "shokz", "韶音", "jabra", "b&o", "beoplay", "耳机", "音箱", "音响", "麦霸", "麦克风"
    };

    private static readonly string[] PeripheralAccessoryKeywords =
    {
        "controller", "gamepad", "xbox", "dualsense", "dualshock", "joy-con", "pro controller",
        "mouse", "keyboard", "mx master", "mx keys", "mx anywhere", "keychron", "logitech", "logi ",
        "razer", "hhkb", "nuphy", "trackpad", "pencil", "stylus", "鼠标", "键盘", "手柄", "触控板", "手写笔"
    };

    private static readonly string[] WearableAccessoryKeywords =
    {
        "watch", "band", "fitbit", "garmin", "smartband", "手表", "手环", "眼镜", "ring"
    };

    private static readonly string[] PhoneKeywords =
    {
        "iphone", "vivo", "oppo", "oneplus", "xiaomi", "redmi", "poco", "huawei", "honor",
        "samsung", "galaxy", "pixel", "iqoo", "realme", "meizu", "nubia", "find x", "x200",
        "x100", "mate ", "magic", "phone", "手机", "ipad", "tablet", "pad"
    };

    public static (bool IsLikelyAccessory, string CategoryTag, string IconGlyph) ClassifyDevice(
        string name,
        uint? classOfDevice = null)
    {
        var lower = (name ?? "").Trim().ToLowerInvariant();

        // 1. Name heuristics for audio/input/wearable accessories (most reliable for modern BT devices)
        if (AudioAccessoryKeywords.Any(k => lower.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            return (true, "外设", "🎧");
        }
        if (PeripheralAccessoryKeywords.Any(k => lower.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            return (true, "外设", "🎮");
        }
        if (WearableAccessoryKeywords.Any(k => lower.Contains(k, StringComparison.OrdinalIgnoreCase)) &&
            !PhoneKeywords.Any(k => lower.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            return (true, "穿戴外设", "⌚");
        }

        // 2. Explicit phone brand/model keywords
        if (PhoneKeywords.Any(k => lower.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            return (false, "手机", "📱");
        }

        // 3. Bluetooth Class of Device (Major Device Class bits 12..8)
        if (classOfDevice.HasValue && classOfDevice.Value != 0)
        {
            var majorClass = (classOfDevice.Value >> 8) & 0x1F;
            switch (majorClass)
            {
                case 0x02: // Phone
                    return (false, "手机", "📱");
                case 0x04: // Audio / Video
                    return (true, "外设", "🎧");
                case 0x05: // Peripheral (HID: mouse/keyboard/gamepad)
                    return (true, "外设", "🎮");
                case 0x07: // Wearable
                    return (true, "穿戴外设", "⌚");
                case 0x06: // Imaging (printer/camera/scanner)
                    return (true, "外设", "🖨️");
            }
        }

        // Default: treat unknown devices as potential phone so we never hide a user's phone
        return (false, "手机", "📱");
    }

    private static BluetoothDeviceItem CreateDeviceItem(string deviceId, string name, uint? classOfDevice = null)
    {
        var (isAccessory, tag, icon) = ClassifyDevice(name, classOfDevice);
        return new BluetoothDeviceItem(deviceId, name, isAccessory, tag, icon);
    }

    public static async Task<List<BluetoothDeviceItem>> ListPairedDevicesAsync()
    {
        var byKey = new Dictionary<string, BluetoothDeviceItem>(StringComparer.OrdinalIgnoreCase);
        var codByMac = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        var win32Devices = new List<(ulong Address, string Name, uint ClassOfDevice)>();

        // Gather Win32 Classic Bluetooth paired list first to enrich ClassOfDevice metadata
        try
        {
            win32Devices = EnumerateWin32PairedDevices();
            foreach (var (addr, _, cod) in win32Devices)
            {
                var macKey = addr.ToString("x12");
                if (cod != 0)
                {
                    codByMac[macKey] = cod;
                }
            }
        }
        catch
        {
            // Ignore Win32 Bluetooth API errors on systems without Bluetooth stack
        }

        // 1. Primary: WinRT paired Classic Bluetooth devices
        try
        {
            var selector = BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            var infos = await DeviceInformation.FindAllAsync(selector);
            foreach (var info in infos)
            {
                var macKey = ExtractMacKeyFromDeviceId(info.Id);
                var displayName = !string.IsNullOrWhiteSpace(info.Name)
                    ? info.Name.Trim()
                    : (!string.IsNullOrEmpty(macKey) ? $"蓝牙设备 ({FormatMac(macKey)})" : "");
                if (string.IsNullOrWhiteSpace(displayName)) continue;

                uint? cod = !string.IsNullOrEmpty(macKey) && codByMac.TryGetValue(macKey, out var c) ? c : null;
                var key = string.IsNullOrEmpty(macKey) ? info.Id : macKey;
                UpsertDevice(byKey, key, CreateDeviceItem(info.Id, displayName, cod));
            }
        }
        catch
        {
            // Bluetooth adapter may be missing or disabled
        }

        // 2. Fallback/supplement: Win32 BluetoothFindFirstDevice catches freshly paired / authenticated
        // Classic devices before WinRT's PnP cache populates DeviceInformation.Name
        try
        {
            foreach (var (addr, win32Name, cod) in win32Devices)
            {
                var macKey = addr.ToString("x12");
                if (byKey.TryGetValue(macKey, out var existing) && !LooksLikePlaceholderName(existing.Name))
                {
                    continue;
                }

                try
                {
                    using var btDev = await BluetoothDevice.FromBluetoothAddressAsync(addr).AsTask().ConfigureAwait(false);
                    if (btDev is null || string.IsNullOrWhiteSpace(btDev.DeviceId)) continue;
                    var bestName = !string.IsNullOrWhiteSpace(win32Name)
                        ? win32Name.Trim()
                        : (!string.IsNullOrWhiteSpace(btDev.Name) ? btDev.Name.Trim() : $"蓝牙设备 ({FormatMac(macKey)})");
                    UpsertDevice(byKey, macKey, CreateDeviceItem(btDev.DeviceId, bestName, cod != 0 ? cod : null));
                }
                catch
                {
                    // Ignore transient WinRT lookup failures
                }
            }
        }
        catch
        {
            // Ignore Win32 Bluetooth API errors on systems without Bluetooth stack
        }

        // Phones first, accessories at the bottom
        return byKey.Values
            .OrderBy(d => d.IsLikelyAccessory ? 1 : 0)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// No-ADB automatic discovery: probes all non-accessory paired Classic Bluetooth devices in parallel
    /// using native Win32 fresh SDP (LUP_FLUSHCACHE) for the OpenPhoneLink RFCOMM UUID, falling back to WinRT.
    /// </summary>
    public static async Task<(BluetoothDeviceItem? Device, int ProbedCount, string Message)> FindOnlinePhoneAsync(
        CancellationToken ct,
        Action<string>? onProgress = null)
    {
        var paired = await ListPairedDevicesAsync().ConfigureAwait(false);
        if (paired.Count == 0)
        {
            return (null, 0, "未找到已配对的蓝牙设备，请先点击「扫描附近手机并配对」完成配对。");
        }

        var candidates = paired.Where(d => !d.IsLikelyAccessory).ToList();
        if (candidates.Count == 0)
        {
            candidates = paired;
        }

        onProgress?.Invoke($"正在并行扫描 {candidates.Count} 台已配对手机的蓝牙服务（约 1~4 秒）…");

        using var winnerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var probeTasks = candidates.Select(async item =>
        {
            using var devCts = CancellationTokenSource.CreateLinkedTokenSource(winnerCts.Token);
            devCts.CancelAfter(5000);
            try
            {
                var probe = await ProbeDeviceReadinessAsync(item.DeviceId, item.Name, devCts.Token).ConfigureAwait(false);
                if (probe.ServiceOnline)
                {
                    return ((BluetoothDeviceItem?)item, probe.Channel);
                }
            }
            catch
            {
                // Device unreachable or not running OpenPhoneLink
            }
            return ((BluetoothDeviceItem?)null, 0u);
        }).ToList();

        var remaining = new List<Task<(BluetoothDeviceItem? Item, uint Channel)>>(probeTasks);
        while (remaining.Count > 0)
        {
            var finished = await Task.WhenAny(remaining).ConfigureAwait(false);
            remaining.Remove(finished);
            var (hit, ch) = await finished.ConfigureAwait(false);
            if (hit is not null)
            {
                winnerCts.Cancel();
                var chNote = ch > 0 ? $" · 通道 #{ch}" : "";
                return (hit, candidates.Count, $"✓ 已找到在线手机「{hit.Name}」{chNote}（共扫描 {candidates.Count} 台）");
            }
        }

        return (
            null,
            candidates.Count,
            $"已扫描 {candidates.Count} 台已配对手机，均未检测到运行中的「手机互联」蓝牙服务。请确认手机蓝牙已开、手机端已点「启动服务」并授予「附近设备」权限。");
    }

    /// <summary>
    /// Fast, non-disruptive readiness probe (~0.5~2s) using Win32 fresh SDP (LUP_FLUSHCACHE) to verify:
    /// (1) Is the paired phone reachable over Bluetooth radio?
    /// (2) Is the OpenPhoneLink RFCOMM service live, and on which exact channel?
    /// </summary>
    public static async Task<BluetoothProbeResult> ProbeDeviceReadinessAsync(
        string? deviceId,
        string? displayName,
        CancellationToken ct = default)
    {
        var label = string.IsNullOrWhiteSpace(displayName) ? "所选手机" : displayName.Trim();
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return new BluetoothProbeResult("", label, ServiceOnline: false, DeviceReachable: false, Channel: 0,
                "请先选择一台已配对的手机");
        }

        var macKey = ExtractMacKeyFromDeviceId(deviceId);
        if (macKey.Length == 12)
        {
            var macColon = FormatMac(macKey);
            try
            {
                var (channels, reachable, wsaErr) = await QueryPhoneBridgeChannelsWin32Async(macColon, ct)
                    .ConfigureAwait(false);
                if (channels.Count > 0)
                {
                    var ch = channels[^1];
                    return new BluetoothProbeResult(
                        deviceId, label,
                        ServiceOnline: true, DeviceReachable: true, Channel: ch,
                        $"✓ 已就绪 · 检测到「手机互联」蓝牙服务（通道 #{ch}）");
                }

                if (reachable)
                {
                    return new BluetoothProbeResult(
                        deviceId, label,
                        ServiceOnline: false, DeviceReachable: true, Channel: 0,
                        $"⚠ 已连通「{label}」，但未检测到「手机互联」服务：请打开手机 App 点「启动服务」并允许「附近设备」权限");
                }

                return new BluetoothProbeResult(
                    deviceId, label,
                    ServiceOnline: false, DeviceReachable: false, Channel: 0,
                    $"⚠ 无法连通「{label}」蓝牙（WSA {wsaErr}）：请确认手机蓝牙已开、在附近；若手机删过电脑配对请双方重新配对");
            }
            catch (OperationCanceledException)
            {
                return new BluetoothProbeResult(deviceId, label, false, false, 0, "检测已取消");
            }
            catch
            {
                // Fall through to WinRT probe
            }
        }

        // WinRT fallback when MAC cannot be parsed from DeviceId
        try
        {
            using var devCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            devCts.CancelAfter(4500);
            using var dev = await BluetoothDevice.FromIdAsync(deviceId).AsTask(devCts.Token).ConfigureAwait(false);
            if (dev is null)
            {
                return new BluetoothProbeResult(deviceId, label, false, false, 0, $"找不到设备「{label}」，请刷新蓝牙列表");
            }
            var rfcommId = RfcommServiceId.FromUuid(BridgeConstants.BluetoothRfcommUuid);
            var svc = await dev.GetRfcommServicesForIdAsync(rfcommId, BluetoothCacheMode.Uncached)
                .AsTask(devCts.Token).ConfigureAwait(false);
            if (svc.Error == BluetoothError.Success && svc.Services.Count > 0)
            {
                foreach (var s in svc.Services) { try { s.Dispose(); } catch { } }
                return new BluetoothProbeResult(deviceId, dev.Name, true, true, 0, "✓ 已就绪 · 检测到「手机互联」蓝牙服务");
            }
            return new BluetoothProbeResult(deviceId, dev.Name, false, dev.ConnectionStatus == BluetoothConnectionStatus.Connected, 0,
                $"未在「{dev.Name}」检测到手机互联服务（{svc.Error}），请确认手机 App 已点「启动服务」");
        }
        catch (OperationCanceledException)
        {
            return new BluetoothProbeResult(deviceId, label, false, false, 0, $"探测「{label}」蓝牙超时，请确认手机蓝牙已开");
        }
        catch (Exception ex)
        {
            return new BluetoothProbeResult(deviceId, label, false, false, 0, $"探测失败：{ex.Message}");
        }
    }

    private static async Task<(List<uint> Channels, bool DeviceReachable, int WsaError)> QueryPhoneBridgeChannelsWin32Async(
        string macColon,
        CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            // 1. Direct fresh SDP query for our exact OpenPhoneLink UUID (bypasses poisoned Windows SDP cache!)
            var direct = Win32BluetoothNative.QuerySdpServices(macColon, BridgeConstants.BluetoothRfcommUuid, flushCache: true);
            if (direct.Matches.Count > 0)
            {
                var chs = direct.Matches.Select(m => m.Channel).Distinct().ToList();
                return (chs, true, 0);
            }

            ct.ThrowIfCancellationRequested();

            // 2. Fallback: query ALL live RFCOMM services (00000003-...) with LUP_FLUSHCACHE.
            //    This simultaneously (a) catches "PhoneBridge" by name on quirky drivers and
            //    (b) proves whether the phone radio itself is reachable vs offline / stale-paired!
            var allRfcomm = Win32BluetoothNative.QuerySdpServices(macColon, Win32BluetoothNative.RfcommProtocolUuid, flushCache: true);
            if (allRfcomm.Matches.Count > 0)
            {
                var byName = allRfcomm.Matches
                    .Where(m => string.Equals(m.ServiceName.Trim(), "PhoneBridge", StringComparison.OrdinalIgnoreCase))
                    .Select(m => m.Channel)
                    .Distinct()
                    .ToList();
                if (byName.Count > 0)
                {
                    return (byName, true, 0);
                }

                // Other RFCOMM services (Headset/OBEX/etc.) responded -> phone IS reachable, app service is simply not running!
                return (new List<uint>(), true, direct.WsaError);
            }

            return (new List<uint>(), false, allRfcomm.WsaError != 0 ? allRfcomm.WsaError : direct.WsaError);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Scans nearby unpaired Classic Bluetooth devices for up to <paramref name="duration"/> using WinRT DeviceWatcher.
    /// </summary>
    public static async Task ScanNearbyUnpairedPhonesAsync(
        TimeSpan duration,
        Action<DiscoveredBluetoothDevice> onDeviceFound,
        CancellationToken ct)
    {
        var selector = BluetoothDevice.GetDeviceSelectorFromPairingState(false);
        var requestedProps = new[]
        {
            "System.Devices.Aep.DeviceAddress",
            "System.Devices.Aep.IsPaired",
            "System.Devices.Aep.CanPair"
        };

        var watcher = DeviceInformation.CreateWatcher(selector, requestedProps, DeviceInformationKind.AssociationEndpoint);
        var seen = new Dictionary<string, DiscoveredBluetoothDevice>(StringComparer.OrdinalIgnoreCase);
        var gate = new object();

        void HandleInfo(string id, string? rawName, bool canPair)
        {
            var name = (rawName ?? "").Trim();
            if (string.IsNullOrWhiteSpace(name) || LooksLikePlaceholderName(name)) return;

            var macKey = ExtractMacKeyFromDeviceId(id);
            var key = string.IsNullOrEmpty(macKey) ? id : macKey;
            var (isAccessory, tag, icon) = ClassifyDevice(name);
            var item = new DiscoveredBluetoothDevice(id, name, isAccessory, tag, icon, canPair);

            var shouldEmit = false;
            lock (gate)
            {
                if (!seen.TryGetValue(key, out var existing) ||
                    !string.Equals(existing.Name, item.Name, StringComparison.Ordinal))
                {
                    seen[key] = item;
                    shouldEmit = true;
                }
            }

            if (shouldEmit)
            {
                onDeviceFound(item);
            }
        }

        void OnAdded(DeviceWatcher sender, DeviceInformation info)
        {
            var canPair = info.Pairing?.CanPair ?? true;
            HandleInfo(info.Id, info.Name, canPair);
        }

        void OnUpdated(DeviceWatcher sender, DeviceInformationUpdate update)
        {
            // Name sometimes arrives on update if initially empty
            if (update.Properties.TryGetValue("System.ItemNameDisplay", out var nameObj) &&
                nameObj is string updatedName &&
                !string.IsNullOrWhiteSpace(updatedName))
            {
                var canPair = !update.Properties.TryGetValue("System.Devices.Aep.CanPair", out var cpObj)
                    || cpObj is not bool b || b;
                HandleInfo(update.Id, updatedName, canPair);
            }
        }

        watcher.Added += OnAdded;
        watcher.Updated += OnUpdated;

        try
        {
            watcher.Start();
            await Task.Delay(duration, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected when user stops scan early or picks a phone
        }
        finally
        {
            watcher.Added -= OnAdded;
            watcher.Updated -= OnUpdated;
            try
            {
                if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                {
                    watcher.Stop();
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// Pairs an unpaired Classic Bluetooth device inside the app using WinRT Custom.PairAsync,
    /// invoking <paramref name="confirmPinMatchAsync"/> to show the 6-digit PIN match confirmation dialog.
    /// </summary>
    public static async Task<(BluetoothDeviceItem? Device, string Message)> PairWithDeviceAsync(
        string deviceId,
        Func<string, Task<bool>> confirmPinMatchAsync,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        try
        {
            onProgress?.Invoke("正在连接目标手机并请求蓝牙配对…");
            var info = await DeviceInformation.CreateFromIdAsync(deviceId).AsTask(ct).ConfigureAwait(false);
            if (info is null)
            {
                return (null, "无法找到该蓝牙设备，请确认手机停留在蓝牙界面后重新扫描。");
            }

            if (info.Pairing.IsPaired)
            {
                var refreshedAlready = await ListPairedDevicesAsync().ConfigureAwait(false);
                var existing = MatchByIdOrName(refreshedAlready, deviceId, info.Name)
                    ?? CreateDeviceItem(info.Id, info.Name);
                return (existing, $"「{existing.Name}」已完成配对。");
            }

            if (!info.Pairing.CanPair)
            {
                return (null, $"设备「{info.Name}」当前不支持直接配对，请点击「打开 Windows 蓝牙设置」完成配对。");
            }

            var custom = info.Pairing.Custom;
            async void OnPairingRequested(DeviceInformationCustomPairing sender, DevicePairingRequestedEventArgs args)
            {
                var deferral = args.GetDeferral();
                try
                {
                    switch (args.PairingKind)
                    {
                        case DevicePairingKinds.ConfirmPinMatch:
                            onProgress?.Invoke($"请核对配对码：{args.Pin}（请在手机与电脑均确认一致）");
                            var accepted = await confirmPinMatchAsync(args.Pin).ConfigureAwait(false);
                            if (accepted)
                            {
                                args.Accept();
                            }
                            // Omitting args.Accept() before deferral.Complete() signals RejectedByHandler cleanly
                            break;

                        case DevicePairingKinds.ConfirmOnly:
                            onProgress?.Invoke("正在确认配对请求（请在手机屏幕点「配对」）…");
                            args.Accept();
                            break;

                        case DevicePairingKinds.DisplayPin:
                            onProgress?.Invoke($"请在手机上输入配对码：{args.Pin}");
                            _ = confirmPinMatchAsync(args.Pin);
                            args.Accept();
                            break;

                        default:
                            break;
                    }
                }
                catch
                {
                    // Leaving args unaccepted rejects the pairing safely
                }
                finally
                {
                    deferral.Complete();
                }
            }

            custom.PairingRequested += OnPairingRequested;
            try
            {
                var result = await custom.PairAsync(
                    DevicePairingKinds.ConfirmPinMatch | DevicePairingKinds.ConfirmOnly | DevicePairingKinds.DisplayPin,
                    DevicePairingProtectionLevel.Encryption)
                    .AsTask(ct).ConfigureAwait(false);

                if (result.Status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired)
                {
                    onProgress?.Invoke("配对成功，正在刷新 Windows 蓝牙列表…");
                    await Task.Delay(900, ct).ConfigureAwait(false);
                    var refreshed = await ListPairedDevicesAsync().ConfigureAwait(false);
                    var pairedItem = MatchByIdOrName(refreshed, deviceId, info.Name)
                        ?? CreateDeviceItem(info.Id, info.Name);
                    return (pairedItem, $"✓ 已成功配对「{pairedItem.Name}」！");
                }

                var reason = result.Status switch
                {
                    DevicePairingResultStatus.RejectedByHandler => "已取消配对",
                    DevicePairingResultStatus.AuthenticationFailure => "配对验证失败（请确认手机端也点击了「配对」）",
                    DevicePairingResultStatus.AuthenticationTimeout => "配对超时（请在手机弹出配对框时及时点「配对」）",
                    DevicePairingResultStatus.NotReadyToPair => "设备尚未准备好配对，请确认手机停留在蓝牙界面",
                    DevicePairingResultStatus.ConnectionRejected => "手机拒绝了配对请求",
                    _ => $"配对未完成（{result.Status}）"
                };
                return (null, reason);
            }
            finally
            {
                custom.PairingRequested -= OnPairingRequested;
            }
        }
        catch (OperationCanceledException)
        {
            return (null, "配对已取消");
        }
        catch (Exception ex)
        {
            return (null, $"配对异常：{ex.Message}");
        }
    }

    private static BluetoothDeviceItem? MatchByIdOrName(List<BluetoothDeviceItem> list, string deviceId, string? name)
    {
        var macKey = ExtractMacKeyFromDeviceId(deviceId);
        if (!string.IsNullOrEmpty(macKey))
        {
            var byMac = list.FirstOrDefault(d =>
                string.Equals(ExtractMacKeyFromDeviceId(d.DeviceId), macKey, StringComparison.OrdinalIgnoreCase));
            if (byMac is not null) return byMac;
        }
        var byId = list.FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
        if (byId is not null) return byId;
        if (!string.IsNullOrWhiteSpace(name))
        {
            return list.FirstOrDefault(d => string.Equals(d.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        return null;
    }

    private static void UpsertDevice(
        Dictionary<string, BluetoothDeviceItem> map,
        string key,
        BluetoothDeviceItem candidate)
    {
        if (!map.TryGetValue(key, out var existing))
        {
            map[key] = candidate;
            return;
        }

        // Prefer a real friendly name over a generic MAC placeholder
        if (LooksLikePlaceholderName(existing.Name) && !LooksLikePlaceholderName(candidate.Name))
        {
            map[key] = candidate;
        }
    }

    private static bool LooksLikePlaceholderName(string name)
    {
        return string.IsNullOrWhiteSpace(name)
            || name.StartsWith("Bluetooth ", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("蓝牙设备 (", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(name.Trim(), @"^([0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}$");
    }

    private static string ExtractMacKeyFromDeviceId(string deviceId)
    {
        var m = MacInDeviceIdRegex.Match(deviceId);
        return m.Success ? m.Groups["mac"].Value.Replace(":", "").ToLowerInvariant() : "";
    }

    private static string FormatMac(string compactHex12)
    {
        if (compactHex12.Length != 12) return compactHex12.ToUpperInvariant();
        return string.Join(":", Enumerable.Range(0, 6).Select(i => compactHex12.Substring(i * 2, 2).ToUpperInvariant()));
    }

    private static bool IsValidBluetoothMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return false;
        var norm = mac.Trim().ToUpperInvariant();
        if (norm is "02:00:00:00:00:00" or "00:00:00:00:00:00" or "FF:FF:FF:FF:FF:FF")
        {
            return false;
        }
        return TryParseBluetoothAddress(norm, out var addr) && addr != 0;
    }

    /// <summary>
    /// Automatically finds a paired Windows Bluetooth device matching the USB-connected phone
    /// (by exact MAC address, Bluetooth name/model, or live PhoneBridge RFCOMM UUID probe).
    /// If not paired yet and MAC is known, attempts WinRT pairing directly WITHOUT hijacking to another saved phone.
    /// </summary>
    public static async Task<(BluetoothDeviceItem? Device, bool PairedNow, string Message)> FindOrPairPhoneAsync(
        string? phoneMac,
        string? phoneBtName,
        string? phoneModel,
        CancellationToken ct,
        string? savedDeviceId = null)
    {
        var paired = await ListPairedDevicesAsync().ConfigureAwait(false);
        var hasValidMac = IsValidBluetoothMac(phoneMac);
        var hasPhoneIdentity = hasValidMac
            || !string.IsNullOrWhiteSpace(phoneBtName)
            || !string.IsNullOrWhiteSpace(phoneModel);

        // 1. Exact Bluetooth MAC or Name/Model match inside Windows paired list
        var matched = TryMatchPairedByMacOrName(paired, hasValidMac ? phoneMac : null, phoneBtName, phoneModel);
        if (matched is not null)
        {
            return (matched, false, $"已自动匹配到已配对手机：{matched.Name}");
        }

        // 2. If phone MAC is known and NOT in Windows' paired list, do NOT hijack to another saved phone!
        //    Go straight to WinRT pairing for this exact phone MAC first.
        string? pairFailureReason = null;
        if (hasValidMac && TryParseBluetoothAddress(phoneMac!, out var btAddr))
        {
            try
            {
                using var remote = await BluetoothDevice.FromBluetoothAddressAsync(btAddr).AsTask(ct).ConfigureAwait(false);
                if (remote is not null)
                {
                    if (!remote.DeviceInformation.Pairing.IsPaired && remote.DeviceInformation.Pairing.CanPair)
                    {
                        var custom = remote.DeviceInformation.Pairing.Custom;
                        void OnPairingRequested(DeviceInformationCustomPairing sender, DevicePairingRequestedEventArgs args)
                        {
                            if (args.PairingKind is DevicePairingKinds.ConfirmOnly
                                or DevicePairingKinds.ConfirmPinMatch
                                or DevicePairingKinds.DisplayPin)
                            {
                                args.Accept();
                            }
                        }

                        custom.PairingRequested += OnPairingRequested;
                        try
                        {
                            var pairResult = await custom.PairAsync(
                                DevicePairingKinds.ConfirmOnly | DevicePairingKinds.ConfirmPinMatch | DevicePairingKinds.DisplayPin)
                                .AsTask(ct).ConfigureAwait(false);

                            if (pairResult.Status is DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired)
                            {
                                // Give Windows Bluetooth stack a brief moment to register the newly paired PnP device
                                await Task.Delay(900, ct).ConfigureAwait(false);
                                var refreshed = await ListPairedDevicesAsync().ConfigureAwait(false);
                                var newlyPaired = TryMatchPairedByMacOrName(refreshed, phoneMac, phoneBtName, phoneModel)
                                    ?? CreateDeviceItem(
                                        remote.DeviceId,
                                        !LooksLikePlaceholderName(remote.Name) ? remote.Name : (phoneBtName ?? phoneMac!));
                                return (newlyPaired, true, $"已完成蓝牙配对：{newlyPaired.Name}");
                            }

                            pairFailureReason = pairResult.Status.ToString();
                        }
                        finally
                        {
                            custom.PairingRequested -= OnPairingRequested;
                        }
                    }
                    else if (remote.DeviceInformation.Pairing.IsPaired)
                    {
                        var refreshed = await ListPairedDevicesAsync().ConfigureAwait(false);
                        var existing = TryMatchPairedByMacOrName(refreshed, phoneMac, phoneBtName, phoneModel)
                            ?? CreateDeviceItem(
                                remote.DeviceId,
                                !LooksLikePlaceholderName(remote.Name) ? remote.Name : (phoneBtName ?? phoneMac!));
                        return (existing, false, $"已匹配到已配对手机：{existing.Name}");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pairFailureReason = ex.Message;
            }

            // Re-check paired list once in case pairing completed via Windows native notification/dialog
            var postPaired = await ListPairedDevicesAsync().ConfigureAwait(false);
            var postMatch = TryMatchPairedByMacOrName(postPaired, phoneMac, phoneBtName, phoneModel);
            if (postMatch is not null)
            {
                return (postMatch, true, $"检测到已完成配对：{postMatch.Name}");
            }
        }

        // 3. Only when phone MAC wasn't readable (e.g. Android privacy MAC 02:00:00:00:00:00),
        //    probe already-paired non-accessory devices in parallel for PhoneBridge RFCOMM UUID
        if (!hasValidMac)
        {
            var (probedPhone, _, _) = await FindOnlinePhoneAsync(ct).ConfigureAwait(false);
            if (probedPhone is not null)
            {
                return (probedPhone, false, $"已通过手机互联（OpenPhoneLink）蓝牙服务自动发现手机：{probedPhone.Name}");
            }
        }

        // 4. Last-resort fallback to previously saved device ONLY when we couldn't identify the USB phone at all
        if (!hasPhoneIdentity && !string.IsNullOrWhiteSpace(savedDeviceId))
        {
            var savedItem = paired.FirstOrDefault(d => string.Equals(d.DeviceId, savedDeviceId, StringComparison.OrdinalIgnoreCase));
            if (savedItem is not null && !savedItem.IsLikelyAccessory)
            {
                return (savedItem, false, $"已沿用已配对设备：{savedItem.Name}");
            }
        }

        var hintName = string.IsNullOrWhiteSpace(phoneBtName) ? "你的手机" : $"「{phoneBtName}」";
        var reasonSuffix = string.IsNullOrWhiteSpace(pairFailureReason) ? "" : $"（自动配对返回：{pairFailureReason}）";
        return (
            null,
            false,
            $"Windows 电脑侧尚未保存 {hintName} 的经典蓝牙配对记录{reasonSuffix}。若手机端显示已配对过本电脑，请先在手机蓝牙里取消配对该电脑，再在 Windows 蓝牙设置里重新添加。");
    }

    #region Win32 Bluetooth Paired Device Enumeration

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_DEVICE_SEARCH_PARAMS
    {
        public uint dwSize;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnAuthenticated;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnUnknown;
        [MarshalAs(UnmanagedType.Bool)] public bool fReturnConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool fIssueInquiry;
        public byte cTimeoutMultiplier;
        public IntPtr hRadio;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BLUETOOTH_DEVICE_INFO
    {
        public uint dwSize;
        public ulong Address;
        public uint ulClassofDevice;
        [MarshalAs(UnmanagedType.Bool)] public bool fConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool fRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool fAuthenticated;
        public SYSTEMTIME stLastSeen;
        public SYSTEMTIME stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
        public string szName;
    }

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstDevice(
        ref BLUETOOTH_DEVICE_SEARCH_PARAMS pbtsp,
        ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindNextDevice(
        IntPtr hFind,
        ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("BluetoothAPIs.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BluetoothFindDeviceClose(IntPtr hFind);

    private static List<(ulong Address, string Name, uint ClassOfDevice)> EnumerateWin32PairedDevices()
    {
        var results = new List<(ulong Address, string Name, uint ClassOfDevice)>();
        var sp = new BLUETOOTH_DEVICE_SEARCH_PARAMS
        {
            dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_SEARCH_PARAMS>(),
            fReturnAuthenticated = true,
            fReturnRemembered = true,
            fReturnUnknown = false,
            fReturnConnected = true,
            fIssueInquiry = false,
            cTimeoutMultiplier = 1,
            hRadio = IntPtr.Zero
        };
        var info = new BLUETOOTH_DEVICE_INFO
        {
            dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>()
        };

        var handle = BluetoothFindFirstDevice(ref sp, ref info);
        if (handle == IntPtr.Zero) return results;

        try
        {
            do
            {
                if (info.Address != 0 && (info.fAuthenticated || info.fRemembered))
                {
                    results.Add((info.Address, info.szName ?? "", info.ulClassofDevice));
                }
            } while (BluetoothFindNextDevice(handle, ref info));
        }
        finally
        {
            BluetoothFindDeviceClose(handle);
        }

        return results;
    }

    #endregion

    private static BluetoothDeviceItem? TryMatchPairedByMacOrName(
        List<BluetoothDeviceItem> paired,
        string? phoneMac,
        string? phoneBtName,
        string? phoneModel)
    {
        if (!string.IsNullOrWhiteSpace(phoneMac))
        {
            var normMac = phoneMac.Trim().ToLowerInvariant();
            var compactMac = normMac.Replace(":", "");
            var byMac = paired.FirstOrDefault(d =>
                d.DeviceId.Contains(normMac, StringComparison.OrdinalIgnoreCase) ||
                d.DeviceId.Contains(compactMac, StringComparison.OrdinalIgnoreCase));
            if (byMac is not null) return byMac;
        }

        var nameCandidates = new[] { phoneBtName, phoneModel }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var cand in nameCandidates)
        {
            var exact = paired.FirstOrDefault(d => string.Equals(d.Name, cand, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact;
        }

        foreach (var cand in nameCandidates)
        {
            var partial = paired.FirstOrDefault(d =>
                d.Name.Contains(cand, StringComparison.OrdinalIgnoreCase) ||
                cand.Contains(d.Name, StringComparison.OrdinalIgnoreCase));
            if (partial is not null) return partial;
        }

        return null;
    }

    private static bool TryParseBluetoothAddress(string mac, out ulong address)
    {
        var hex = mac.Replace(":", "").Replace("-", "").Trim();
        return ulong.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out address);
    }

    public static async Task<BluetoothLinkPreview> GetDeviceLinkPreviewAsync(
        string? deviceId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return new BluetoothLinkPreview("", "未选择手机", IsPaired: false, IsConnected: false, StatusLabel: "未配对");
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(2000);

            using var btDevice = await BluetoothDevice.FromIdAsync(deviceId)
                .AsTask(timeoutCts.Token)
                .ConfigureAwait(false);
            if (btDevice is null)
            {
                return new BluetoothLinkPreview(deviceId, "", IsPaired: false, IsConnected: false, StatusLabel: "未配对");
            }

            var name = !string.IsNullOrWhiteSpace(btDevice.Name) ? btDevice.Name.Trim() : "";
            var isPaired = btDevice.DeviceInformation?.Pairing?.IsPaired ?? true;
            var isConnected = btDevice.ConnectionStatus == BluetoothConnectionStatus.Connected;
            var label = isConnected
                ? "已连接 · 待命"
                : isPaired
                    ? "已配对 · 待命"
                    : "未配对";
            return new BluetoothLinkPreview(deviceId, name, isPaired, isConnected, label);
        }
        catch
        {
            return new BluetoothLinkPreview(deviceId, "", IsPaired: true, IsConnected: false, StatusLabel: "已配对 · 待命");
        }
    }

    public static async Task<(BluetoothConnection? Connection, string ErrorMessage)> ConnectAsync(
        string deviceId,
        CancellationToken ct,
        Action<string>? onProgress = null,
        string? knownDeviceName = null)
    {
        var displayName = !string.IsNullOrWhiteSpace(knownDeviceName) ? knownDeviceName.Trim() : "蓝牙手机";
        var macKey = ExtractMacKeyFromDeviceId(deviceId);

        // Try to resolve friendly name quickly if caller didn't pass one
        if (string.IsNullOrWhiteSpace(knownDeviceName))
        {
            try
            {
                using var nameCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                nameCts.CancelAfter(1500);
                using var nameDev = await BluetoothDevice.FromIdAsync(deviceId).AsTask(nameCts.Token).ConfigureAwait(false);
                if (nameDev is not null && !string.IsNullOrWhiteSpace(nameDev.Name))
                {
                    displayName = nameDev.Name.Trim();
                }
            }
            catch { }
        }

        // === Primary Engine: Native Win32 Fresh SDP (LUP_FLUSHCACHE) + Direct AF_BTH RFCOMM Channel Connect ===
        // Why: Android's RFCOMM channel number changes across restarts/reconnects, while Windows WinRT
        // StreamSocket.ConnectAsync keeps dialing stale cached SDP channels and fails on already-paired phones!
        if (macKey.Length == 12 && TryParseBluetoothAddress(macKey, out var btAddr))
        {
            var macColon = FormatMac(macKey);
            try
            {
                onProgress?.Invoke($"正在扫描「{displayName}」实时蓝牙通道（刷新 SDP）…");
                using var sdpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                sdpCts.CancelAfter(7000);
                var (channels, reachable, wsaErr) = await QueryPhoneBridgeChannelsWin32Async(macColon, sdpCts.Token)
                    .ConfigureAwait(false);

                // Brief retry once if an older Android APK was mid-recreate of its RFCOMM server socket
                if (channels.Count == 0 && !ct.IsCancellationRequested)
                {
                    onProgress?.Invoke(reachable
                        ? $"已连通「{displayName}」，未立即找到服务，正在第 2 次刷新通道…"
                        : $"首次蓝牙探测无响应，正在第 2 次唤醒「{displayName}」…");
                    await Task.Delay(650, ct).ConfigureAwait(false);
                    using var retrySdpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    retrySdpCts.CancelAfter(6000);
                    (channels, reachable, wsaErr) = await QueryPhoneBridgeChannelsWin32Async(macColon, retrySdpCts.Token)
                        .ConfigureAwait(false);
                }

                if (channels.Count > 0)
                {
                    int lastConnectErr = 0;
                    // Try newest channel entry first
                    for (var i = channels.Count - 1; i >= 0; i--)
                    {
                        var ch = channels[i];
                        ct.ThrowIfCancellationRequested();
                        onProgress?.Invoke($"已发现「{displayName}」蓝牙通道 #{ch}，正在建立 RFCOMM 连接…");

                        var (sock, connectErr) = await ConnectWin32RfcommChannelAsync(btAddr, ch, timeoutMs: 7000, ct)
                            .ConfigureAwait(false);
                        if (sock != new IntPtr(-1))
                        {
                            var stream = new Win32RfcommStream(sock);
                            return (new BluetoothConnection(displayName, stream, ch), "");
                        }
                        lastConnectErr = connectErr;
                    }

                    // Service WAS advertised on the phone, but direct Win32 AF_BTH connect returned a socket error;
                    // try WinRT StreamSocket fallback before giving up.
                    onProgress?.Invoke($"Win32 直连返回 WSA {lastConnectErr}，正在尝试 WinRT 备用通道…");
                    var (winRtConn, winRtErr) = await ConnectWinRtFallbackAsync(deviceId, displayName, ct, onProgress)
                        .ConfigureAwait(false);
                    if (winRtConn is not null)
                    {
                        return (winRtConn, "");
                    }
                    return (null, $"已发现「{displayName}」蓝牙服务，但建立通道失败（WSA {lastConnectErr}；备用通道：{winRtErr}）。若手机端删除过电脑配对记录，请在电脑与手机两侧删除配对后重新配对。");
                }

                // Channels.Count == 0 after two fresh LUP_FLUSHCACHE queries: return exact, actionable diagnosis!
                if (reachable)
                {
                    return (null, $"已连通「{displayName}」蓝牙，但手机端未运行「手机互联」服务。请打开手机 App 点「启动服务」并授予「附近设备」权限。");
                }

                return (null, $"无法连通「{displayName}」蓝牙射频（WSA {wsaErr}）。请确认手机蓝牙已开且在 10 米内；若手机已删除电脑配对，请在电脑和手机两侧取消配对后重配。");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return (null, "蓝牙连接已取消");
            }
            catch (OperationCanceledException)
            {
                return (null, $"查询「{displayName}」蓝牙通道超时。请确认手机蓝牙已开启、距离电脑较近，且手机端「手机互联」服务正在运行。");
            }
            catch
            {
                // Unexpected Win32 interop failure -> fall through to WinRT fallback below
            }
        }

        // === Secondary Fallback: Hardened WinRT RfcommDeviceService ===
        return await ConnectWinRtFallbackAsync(deviceId, displayName, ct, onProgress).ConfigureAwait(false);
    }

    private static Task<(IntPtr Socket, int WsaError)> ConnectWin32RfcommChannelAsync(
        ulong btAddr,
        uint channel,
        int timeoutMs,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var invalid = new IntPtr(-1);
            if (!Win32BluetoothNative.EnsureWsa()) return (invalid, -1);

            IntPtr sock = Win32BluetoothNative.socket(
                Win32BluetoothNative.AfBth,
                Win32BluetoothNative.SockStream,
                Win32BluetoothNative.BthProtoRfcomm);
            if (sock == invalid)
            {
                return (invalid, Win32BluetoothNative.WSAGetLastError());
            }

            try
            {
                uint nonBlocking = 1;
                Win32BluetoothNative.ioctlsocket(sock, Win32BluetoothNative.FionBio, ref nonBlocking);

                var sa = new Win32BluetoothNative.SOCKADDR_BTH
                {
                    addressFamily = Win32BluetoothNative.AfBth,
                    btAddr = btAddr,
                    serviceClassId = Guid.Empty,
                    port = channel
                };
                int saSize = Marshal.SizeOf<Win32BluetoothNative.SOCKADDR_BTH>();
                int rc = Win32BluetoothNative.connect(sock, ref sa, saSize);
                if (rc != 0)
                {
                    int err = Win32BluetoothNative.WSAGetLastError();
                    if (err != Win32BluetoothNative.WsaEWouldBlock && err != Win32BluetoothNative.WsaEInProgress)
                    {
                        Win32BluetoothNative.closesocket(sock);
                        return (invalid, err);
                    }

                    var deadline = Environment.TickCount64 + timeoutMs;
                    bool connected = false;
                    int finalErr = 10060; // WSAETIMEDOUT

                    while (Environment.TickCount64 < deadline)
                    {
                        if (ct.IsCancellationRequested)
                        {
                            Win32BluetoothNative.closesocket(sock);
                            return (invalid, 995);
                        }

                        var writeFds = new Win32BluetoothNative.FD_SET_SINGLE { fd_count = 1, fd_0 = sock };
                        var exceptFds = new Win32BluetoothNative.FD_SET_SINGLE { fd_count = 1, fd_0 = sock };
                        var tv = new Win32BluetoothNative.TIMEVAL { tv_sec = 0, tv_usec = 150_000 };

                        int sel = Win32BluetoothNative.select(0, IntPtr.Zero, ref writeFds, ref exceptFds, ref tv);
                        if (sel > 0)
                        {
                            int optLen = sizeof(int);
                            Win32BluetoothNative.getsockopt(sock, Win32BluetoothNative.SolSocket, Win32BluetoothNative.SoError, out int soErr, ref optLen);
                            if (exceptFds.fd_count > 0 || soErr != 0)
                            {
                                finalErr = soErr != 0 ? soErr : 10061;
                                break;
                            }
                            if (writeFds.fd_count > 0)
                            {
                                connected = true;
                                break;
                            }
                        }
                        else if (sel < 0)
                        {
                            finalErr = Win32BluetoothNative.WSAGetLastError();
                            break;
                        }
                    }

                    if (!connected)
                    {
                        Win32BluetoothNative.closesocket(sock);
                        return (invalid, finalErr);
                    }
                }

                // Switch back to blocking I/O for steady streaming; bound send timeout to 5s
                uint blocking = 0;
                Win32BluetoothNative.ioctlsocket(sock, Win32BluetoothNative.FionBio, ref blocking);
                uint sndTimeout = 5000;
                Win32BluetoothNative.setsockopt(sock, Win32BluetoothNative.SolSocket, Win32BluetoothNative.SoSndTimeo, ref sndTimeout, sizeof(uint));
                return (sock, 0);
            }
            catch
            {
                try { Win32BluetoothNative.closesocket(sock); } catch { }
                return (invalid, -1);
            }
        }, ct);
    }

    private static async Task<(BluetoothConnection? Connection, string ErrorMessage)> ConnectWinRtFallbackAsync(
        string deviceId,
        string displayName,
        CancellationToken ct,
        Action<string>? onProgress)
    {
        BluetoothDevice? btDevice = null;
        try
        {
            onProgress?.Invoke($"正在通过 WinRT 查询「{displayName}」蓝牙服务…");
            using var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            openCts.CancelAfter(4000);
            btDevice = await BluetoothDevice.FromIdAsync(deviceId).AsTask(openCts.Token).ConfigureAwait(false);
            if (btDevice is null)
            {
                return (null, $"无法打开蓝牙设备「{displayName}」，请确认手机已配对");
            }

            var rfcommId = RfcommServiceId.FromUuid(BridgeConstants.BluetoothRfcommUuid);
            using var sdpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            sdpCts.CancelAfter(9000);
            var servicesResult = await btDevice
                .GetRfcommServicesForIdAsync(rfcommId, BluetoothCacheMode.Uncached)
                .AsTask(sdpCts.Token)
                .ConfigureAwait(false);

            if (servicesResult.Error != BluetoothError.Success || servicesResult.Services.Count == 0)
            {
                var errCode = servicesResult.Error;
                var name = btDevice.Name;
                btDevice.Dispose();
                return (null, $"未在「{name}」找到手机互联蓝牙服务（WinRT: {errCode}），请确认手机端已启动服务并授予「附近设备」权限");
            }

            // Try services from newest to oldest
            Exception? lastEx = null;
            for (var i = servicesResult.Services.Count - 1; i >= 0; i--)
            {
                var service = servicesResult.Services[i];
                var socket = new StreamSocket();
                try
                {
                    onProgress?.Invoke($"正在通过 WinRT 连接「{btDevice.Name}」蓝牙通道…");
                    using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    connCts.CancelAfter(8000);
                    await socket.ConnectAsync(
                        service.ConnectionHostName,
                        service.ConnectionServiceName,
                        SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication)
                        .AsTask(connCts.Token)
                        .ConfigureAwait(false);

                    // Dispose unused service handles
                    for (var j = 0; j < servicesResult.Services.Count; j++)
                    {
                        if (j != i)
                        {
                            try { servicesResult.Services[j].Dispose(); } catch { }
                        }
                    }
                    return (new BluetoothConnection(btDevice, service, socket), "");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    lastEx = ex;
                    socket.Dispose();
                    service.Dispose();
                }
            }

            btDevice.Dispose();
            return (null, $"WinRT 蓝牙连接失败：{lastEx?.Message ?? "未知错误"}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            btDevice?.Dispose();
            return (null, "蓝牙连接已取消");
        }
        catch (OperationCanceledException)
        {
            btDevice?.Dispose();
            return (null, $"连接「{displayName}」蓝牙超时，请确认手机蓝牙已开且手机端「手机互联」服务正在运行");
        }
        catch (Exception ex)
        {
            btDevice?.Dispose();
            return (null, $"蓝牙 RFCOMM 连接失败：{ex.Message}");
        }
    }
}
