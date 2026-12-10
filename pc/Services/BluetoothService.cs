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

    private readonly StreamSocket _socket;
    private readonly RfcommDeviceService _service;
    private readonly BluetoothDevice _device;

    public BluetoothConnection(
        BluetoothDevice device,
        RfcommDeviceService service,
        StreamSocket socket)
    {
        _device = device;
        _service = service;
        _socket = socket;
        DeviceName = device.Name;
        ReadStream = socket.InputStream.AsStreamForRead(bufferSize: 4096);
        WriteStream = socket.OutputStream.AsStreamForWrite(bufferSize: 4096);
    }

    public void Dispose()
    {
        try { ReadStream.Dispose(); } catch { }
        try { WriteStream.Dispose(); } catch { }
        try { _socket.Dispose(); } catch { }
        try { _service.Dispose(); } catch { }
        try { _device.Dispose(); } catch { }
    }
}

public static class BluetoothService
{
    private static readonly Regex MacInDeviceIdRegex = new(
        @"(?<mac>[0-9a-fA-F]{2}(?::[0-9a-fA-F]{2}){5})$",
        RegexOptions.Compiled);

    public static async Task<List<BluetoothDeviceItem>> ListPairedDevicesAsync()
    {
        var byKey = new Dictionary<string, BluetoothDeviceItem>(StringComparer.OrdinalIgnoreCase);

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

                var key = string.IsNullOrEmpty(macKey) ? info.Id : macKey;
                UpsertDevice(byKey, key, new BluetoothDeviceItem(info.Id, displayName));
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
            var win32Devices = EnumerateWin32PairedDevices();
            foreach (var (addr, win32Name) in win32Devices)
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
                    UpsertDevice(byKey, macKey, new BluetoothDeviceItem(btDev.DeviceId, bestName));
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

        return byKey.Values
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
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
            || name.StartsWith("蓝牙设备 (", StringComparison.OrdinalIgnoreCase);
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

        // 2. If phone MAC is known and NOT in Windows' paired list, do NOT hijack to another saved phone (e.g. an old tablet/phone)!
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
                                    ?? new BluetoothDeviceItem(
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
                            ?? new BluetoothDeviceItem(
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
        //    probe already-paired devices in parallel for PhoneBridge RFCOMM UUID
        if (!hasValidMac)
        {
            var rfcommId = RfcommServiceId.FromUuid(BridgeConstants.BluetoothRfcommUuid);
            var probeTasks = paired.Select(async item =>
            {
                using var devCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                devCts.CancelAfter(4500);
                try
                {
                    using var dev = await BluetoothDevice.FromIdAsync(item.DeviceId).AsTask(devCts.Token).ConfigureAwait(false);
                    if (dev is null) return null;
                    var svc = await dev.GetRfcommServicesForIdAsync(rfcommId, BluetoothCacheMode.Uncached)
                        .AsTask(devCts.Token).ConfigureAwait(false);
                    if (svc.Error == BluetoothError.Success && svc.Services.Count > 0)
                    {
                        return item;
                    }
                }
                catch
                {
                    // Ignore unreachable devices (e.g. powered-off headphones/controllers)
                }
                return null;
            }).ToList();

            if (probeTasks.Count > 0)
            {
                var probeResults = await Task.WhenAll(probeTasks).ConfigureAwait(false);
                var probedPhone = probeResults.FirstOrDefault(x => x is not null);
                if (probedPhone is not null)
                {
                    return (probedPhone, false, $"已通过手机互联（OpenPhoneLink）蓝牙服务自动发现手机：{probedPhone.Name}");
                }
            }
        }

        // 4. Last-resort fallback to previously saved device ONLY when we couldn't identify the USB phone at all
        if (!hasPhoneIdentity && !string.IsNullOrWhiteSpace(savedDeviceId))
        {
            var savedItem = paired.FirstOrDefault(d => string.Equals(d.DeviceId, savedDeviceId, StringComparison.OrdinalIgnoreCase));
            if (savedItem is not null && !LooksLikeAudioAccessory(savedItem.Name))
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

    private static List<(ulong Address, string Name)> EnumerateWin32PairedDevices()
    {
        var results = new List<(ulong Address, string Name)>();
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
                    results.Add((info.Address, info.szName ?? ""));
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

    private static bool LooksLikeAudioAccessory(string name)
    {
        return name.Contains("Bose", StringComparison.OrdinalIgnoreCase)
            || name.Contains("QuietComfort", StringComparison.OrdinalIgnoreCase)
            || name.Contains("TWS", StringComparison.OrdinalIgnoreCase)
            || name.Contains("AirPods", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Buds", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Controller", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseBluetoothAddress(string mac, out ulong address)
    {
        var hex = mac.Replace(":", "").Replace("-", "").Trim();
        return ulong.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out address);
    }

    public static async Task<(BluetoothConnection? Connection, string ErrorMessage)> ConnectAsync(
        string deviceId,
        CancellationToken ct,
        Action<string>? onProgress = null)
    {
        BluetoothDevice? btDevice = null;
        try
        {
            btDevice = await BluetoothDevice.FromIdAsync(deviceId).AsTask(ct).ConfigureAwait(false);
            if (btDevice is null)
            {
                return (null, "无法打开选中的蓝牙设备，请确认手机蓝牙已开启且已配对");
            }

            var rfcommId = RfcommServiceId.FromUuid(BridgeConstants.BluetoothRfcommUuid);

            // Fast path: try Windows cached SDP record first (<50ms vs 10s+ for Uncached SDP on some adapters!).
            // If Android restarted and changed RFCOMM channel number, cached connect fails quickly and we fall through to Uncached.
            var cachedResult = await btDevice
                .GetRfcommServicesForIdAsync(rfcommId, BluetoothCacheMode.Cached)
                .AsTask(ct)
                .ConfigureAwait(false);

            if (cachedResult.Error == BluetoothError.Success && cachedResult.Services.Count > 0)
            {
                var cachedSvc = cachedResult.Services[0];
                var fastSock = new StreamSocket();
                try
                {
                    using var fastCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    fastCts.CancelAfter(6000);
                    await fastSock.ConnectAsync(
                        cachedSvc.ConnectionHostName,
                        cachedSvc.ConnectionServiceName,
                        SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication)
                        .AsTask(fastCts.Token)
                        .ConfigureAwait(false);
                    return (new BluetoothConnection(btDevice, cachedSvc, fastSock), "");
                }
                catch when (!ct.IsCancellationRequested)
                {
                    fastSock.Dispose();
                    cachedSvc.Dispose();
                    // Cached RFCOMM channel may be stale after phone app restart; refresh via Uncached SDP below
                }
            }

            onProgress?.Invoke($"正在向「{btDevice.Name}」查询蓝牙通道（首次或重连约需 5~12 秒）…");
            var servicesResult = await btDevice
                .GetRfcommServicesForIdAsync(rfcommId, BluetoothCacheMode.Uncached)
                .AsTask(ct)
                .ConfigureAwait(false);

            // Right after pairing or Bluetooth radio wake-up, SDP query can miss on the first try; retry once
            if (servicesResult.Error != BluetoothError.Success || servicesResult.Services.Count == 0)
            {
                await Task.Delay(900, ct).ConfigureAwait(false);
                servicesResult = await btDevice
                    .GetRfcommServicesForIdAsync(rfcommId, BluetoothCacheMode.Uncached)
                    .AsTask(ct)
                    .ConfigureAwait(false);
            }

            if (servicesResult.Error != BluetoothError.Success || servicesResult.Services.Count == 0)
            {
                var name = btDevice.Name;
                btDevice.Dispose();
                return (null, $"未在「{name}」上找到手机互联蓝牙服务，请确认手机端已启动服务并授予「附近设备」权限");
            }

            var service = servicesResult.Services[0];
            var socket = new StreamSocket();
            try
            {
                onProgress?.Invoke($"正在连接「{btDevice.Name}」蓝牙通道…");
                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connCts.CancelAfter(10000);
                await socket.ConnectAsync(
                    service.ConnectionHostName,
                    service.ConnectionServiceName,
                    SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication)
                    .AsTask(connCts.Token)
                    .ConfigureAwait(false);

                return (new BluetoothConnection(btDevice, service, socket), "");
            }
            catch
            {
                socket.Dispose();
                service.Dispose();
                throw;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            btDevice?.Dispose();
            return (null, "蓝牙连接已取消");
        }
        catch (OperationCanceledException)
        {
            btDevice?.Dispose();
            return (null, "蓝牙连接超时，请确认手机蓝牙已开启且手机端「手机互联」服务正在运行");
        }
        catch (Exception ex)
        {
            btDevice?.Dispose();
            return (null, $"蓝牙 RFCOMM 连接失败：{ex.Message}");
        }
    }
}
