using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PhoneBridgePc.Models;

namespace PhoneBridgePc.Services;

public sealed class LanDiscoveryService : IDisposable
{
    private readonly ConcurrentDictionary<string, DiscoveredPhone> _phones = new();
    private readonly CancellationTokenSource _cts = new();
    private UdpClient? _udp;

    public event Action<IReadOnlyList<DiscoveredPhone>>? PhonesChanged;

    public IReadOnlyList<DiscoveredPhone> Phones =>
        _phones.Values
            .OrderByDescending(p => p.LastSeenUtc)
            .ToList();

    public void Start()
    {
        _ = Task.Run(ListenLoopAsync);
        _ = Task.Run(CleanupLoopAsync);
    }

    private async Task ListenLoopAsync()
    {
        try
        {
            _udp = new UdpClient();
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, BridgeConstants.DiscoveryUdpPort));

            while (!_cts.IsCancellationRequested)
            {
                var result = await _udp.ReceiveAsync(_cts.Token).ConfigureAwait(false);
                try
                {
                    var json = Encoding.UTF8.GetString(result.Buffer);
                    var beacon = JsonSerializer.Deserialize<DiscoveryBeacon>(json, JsonDefaults.Options);
                    if (beacon is null || !string.Equals(beacon.App, "PhoneBridge", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var ip = result.RemoteEndPoint.Address.ToString();
                    var port = beacon.TcpPort > 0 ? beacon.TcpPort : BridgeConstants.DefaultTcpPort;
                    var key = $"{ip}:{port}";
                    var phone = new DiscoveredPhone(
                        DeviceName: string.IsNullOrWhiteSpace(beacon.DeviceName) ? "Android 手机" : beacon.DeviceName,
                        IpAddress: ip,
                        Port: port,
                        Capabilities: beacon.Capabilities ?? new[] { "mic" },
                        LastSeenUtc: DateTime.UtcNow);

                    var existed = _phones.TryGetValue(key, out var prev);
                    _phones[key] = phone;
                    if (!existed || prev?.DeviceName != phone.DeviceName)
                    {
                        PhonesChanged?.Invoke(Phones);
                    }
                }
                catch
                {
                    // Ignore malformed UDP packets
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch
        {
            // Port might be busy or blocked by firewall; manual IP still works
        }
    }

    private async Task CleanupLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(3000, _cts.Token).ConfigureAwait(false);
                var cutoff = DateTime.UtcNow.AddSeconds(-10);
                var removed = false;
                foreach (var kv in _phones)
                {
                    if (kv.Value.LastSeenUtc < cutoff && _phones.TryRemove(kv.Key, out _))
                    {
                        removed = true;
                    }
                }
                if (removed)
                {
                    PhonesChanged?.Invoke(Phones);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _udp?.Close(); } catch { }
        _udp?.Dispose();
        _cts.Dispose();
    }
}
