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
    /// (4.5s timeout each) for the PhoneBridge RFCOMM UUID, returning immediately as soon as an online phone replies.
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

        onProgress?.Invoke($"正在并行探测 {candidates.Count} 台已配对手机（每台最长 4.5 秒）…");

        var rfcommId = RfcommServiceId.FromUuid(BridgeConstants.BluetoothRfcommUuid);
        using var winnerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var probeTasks = candidates.Select(async item =>
        {
            using var devCts = CancellationTokenSource.CreateLinkedTokenSource(winnerCts.Token);
            devCts.CancelAfter(4500);
            try
            {
                using var dev = await BluetoothDevice.FromIdAsync(item.DeviceId).AsTask(devCts.Token).ConfigureAwait(false);
                if (dev is null) return null;
                var svc = await dev.GetRfcommServicesForIdAsync(rfcommId, BluetoothCacheMode.Uncached)
                    .AsTask(devCts.Token).ConfigureAwait(false);
                if (svc.Error == BluetoothError.Success && svc.Services.Count > 0)
                {
                    foreach (var s in svc.Services) { try { s.Dispose(); } catch { } }
                    return item;
                }
            }
            catch
            {
                // Device unreachable or not running PhoneBridge
            }
            return null;
        }).ToList();

        var remaining = new List<Task<BluetoothDeviceItem?>>(probeTasks);
        while (remaining.Count > 0)
        {
            var finished = await Task.WhenAny(remaining).ConfigureAwait(false);
            remaining.Remove(finished);
            var hit = await finished.ConfigureAwait(false);
            if (hit is not null)
            {
                winnerCts.Cancel();
                return (hit, candidates.Count, $"✓ 已找到在线手机「{hit.Name}」（共探测 {candidates.Count} 台）");
            }
        }

        return (
            null,
            candidates.Count,
            $"已探测 {candidates.Count} 台已配对手机，但未检测到运行中的「手机互联」蓝牙服务。请确认手机蓝牙已开、已打开「手机互联」并点「启动服务」。");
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
