using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Windows.Media.Imaging;
using QRCoder;

namespace PhoneBridgePc.Services;

public sealed record ApkInfo(
    string FilePath,
    string FileName,
    long SizeBytes,
    DateTime LastWriteTime,
    string SourceTag
)
{
    public string SizeLabel => $"{SizeBytes / (1024.0 * 1024.0):F2} MB";
}

public sealed record LanAddressCandidate(
    string IpAddress,
    string InterfaceName,
    int PriorityScore
)
{
    public string DisplayLabel => $"{IpAddress}  ({InterfaceName})";
}

/// <summary>
/// Ultra-lightweight zero-admin HTTP 1.1 single-file server built directly on TcpListener(IPAddress.Any, 0).
/// Unlike HttpListener, TcpListener requires NO Windows URLACL / Administrator privileges to serve over LAN IP!
/// </summary>
public sealed class ApkShareServer : IDisposable
{
    public const string DefaultDownloadFileName = "OpenPhoneLink-Android.apk";
    public const string GitHubReleasesUrl = "https://github.com/luckinov/open-phone-link/releases";

    private static readonly string[] VirtualAdapterKeywords =
    {
        "vethernet", "hyper-v", "vmware", "virtualbox", "vbox", "wsl", "docker", "tailscale",
        "zerotier", "wireguard", "tap-", "tun", "clash", "mihomo", "loopback", "pseudo",
        "bluetooth network", "radmin", "hamachi", "sangfor", "cisco anyconnect", "fortinet"
    };

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private string? _apkPath;
    private int _downloadCount;

    public int Port { get; private set; }
    public bool IsRunning => _listener is not null;
    public int DownloadCount => _downloadCount;

    public event Action<string>? StatusChanged;

    public static ApkInfo? LocateApk()
    {
        var baseDir = AppContext.BaseDirectory;

        // 1. Embedded exact filename: <BaseDir>\mobile\OpenPhoneLink-Android.apk
        var exactEmbedded = Path.Combine(baseDir, "mobile", DefaultDownloadFileName);
        if (File.Exists(exactEmbedded))
        {
            return BuildApkInfo(exactEmbedded, "内置手机端安装包");
        }

        // 2. Any APK inside <BaseDir>\mobile\
        var mobileDir = Path.Combine(baseDir, "mobile");
        var anyMobile = FindNewestApk(mobileDir);
        if (anyMobile is not null)
        {
            return BuildApkInfo(anyMobile, "内置安装包目录");
        }

        // 3. Dev-time fallback: look up parent directories for sibling projects/android/phone-bridge/app/build/outputs/apk
        var dir = new DirectoryInfo(baseDir);
        for (var depth = 0; depth < 7 && dir is not null; depth++, dir = dir.Parent)
        {
            var relCandidates = new[]
            {
                Path.Combine(dir.FullName, "android", "phone-bridge", "app", "build", "outputs", "apk"),
                Path.Combine(dir.FullName, "projects", "android", "phone-bridge", "app", "build", "outputs", "apk")
            };

            foreach (var apkRoot in relCandidates)
            {
                if (!Directory.Exists(apkRoot)) continue;

                var releaseApk = FindNewestApk(Path.Combine(apkRoot, "release"));
                if (releaseApk is not null)
                {
                    return BuildApkInfo(releaseApk, "本地 Release 构建");
                }

                var debugApk = FindNewestApk(Path.Combine(apkRoot, "debug"));
                if (debugApk is not null)
                {
                    return BuildApkInfo(debugApk, "本地 Debug 构建");
                }
            }
        }

        return null;
    }

    private static string? FindNewestApk(string dirPath)
    {
        if (!Directory.Exists(dirPath)) return null;
        try
        {
            return Directory.GetFiles(dirPath, "*.apk", SearchOption.TopDirectoryOnly)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static ApkInfo BuildApkInfo(string path, string sourceTag)
    {
        var fi = new FileInfo(path);
        return new ApkInfo(
            FilePath: fi.FullName,
            FileName: fi.Name,
            SizeBytes: fi.Length,
            LastWriteTime: fi.LastWriteTime,
            SourceTag: sourceTag);
    }

    public static List<LanAddressCandidate> GetLanIpv4Candidates()
    {
        var results = new List<LanAddressCandidate>();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var nameDesc = $"{nic.Name} {nic.Description}".ToLowerInvariant();
                if (VirtualAdapterKeywords.Any(k => nameDesc.Contains(k, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var ipProps = nic.GetIPProperties();
                var hasDefaultGateway = ipProps.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.Any.Equals(g.Address));

                foreach (var uni in ipProps.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = uni.Address;
                    if (IPAddress.IsLoopback(ip)) continue;
                    var bytes = ip.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254) continue; // APIPA link-local

                    var score = 0;
                    if (hasDefaultGateway) score += 100;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) score += 30;
                    else if (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet) score += 25;

                    // Prefer standard RFC1918 private LAN addresses
                    if (bytes[0] == 192 && bytes[1] == 168) score += 20;
                    else if (bytes[0] == 10) score += 15;
                    else if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) score += 15;

                    results.Add(new LanAddressCandidate(ip.ToString(), nic.Name, score));
                }
            }
        }
        catch
        {
            // Ignore transient NIC enumeration errors
        }

        return results
            .GroupBy(c => c.IpAddress, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.PriorityScore).First())
            .OrderByDescending(c => c.PriorityScore)
            .ToList();
    }

    public static BitmapImage RenderQrCode(string payload, int pixelsPerModule = 10)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        var pngQr = new PngByteQRCode(data);
        var bytes = pngQr.GetGraphic(pixelsPerModule);

        using var ms = new MemoryStream(bytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    public int Start(string apkPath)
    {
        Stop();

        if (!File.Exists(apkPath))
        {
            throw new FileNotFoundException("APK 文件不存在", apkPath);
        }

        _apkPath = apkPath;
        _downloadCount = 0;
        _cts = new CancellationTokenSource();

        _listener = new TcpListener(IPAddress.Any, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

        var ct = _cts.Token;
        _ = Task.Run(() => AcceptLoopAsync(_listener, ct), ct);
        return Port;
    }

    public string BuildDownloadUrl(string ipAddress) =>
        $"http://{ipAddress}:{Port}/{DefaultDownloadFileName}";

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 30000;
                client.NoDelay = true;

                await using var stream = client.GetStream();
                var requestText = await ReadHttpRequestHeadersAsync(stream, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestText)) return;

                var lines = requestText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                if (lines.Length == 0) return;

                var requestLineParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (requestLineParts.Length < 2) return;

                var method = requestLineParts[0].ToUpperInvariant();
                var rawPath = requestLineParts[1];
                var qIdx = rawPath.IndexOf('?');
                var path = qIdx >= 0 ? rawPath[..qIdx] : rawPath;

                if (method is not ("GET" or "HEAD"))
                {
                    await WriteSimpleResponseAsync(stream, "405 Method Not Allowed", "Method Not Allowed", ct).ConfigureAwait(false);
                    return;
                }

                var isApkRoute = path == "/"
                    || path.Equals("/download", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".apk", StringComparison.OrdinalIgnoreCase);

                var apkPath = _apkPath;
                if (!isApkRoute || string.IsNullOrWhiteSpace(apkPath) || !File.Exists(apkPath))
                {
                    await WriteSimpleResponseAsync(stream, "404 Not Found", "Not Found", ct).ConfigureAwait(false);
                    return;
                }

                var fi = new FileInfo(apkPath);
                var totalLen = fi.Length;
                long rangeStart = 0;
                long rangeEnd = totalLen - 1;
                var isPartial = false;

                foreach (var headerLine in lines.Skip(1))
                {
                    if (headerLine.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                    {
                        var val = headerLine["Range:".Length..].Trim();
                        if (val.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                        {
                            var rangeSpec = val["bytes=".Length..].Split(',')[0].Trim();
                            var bounds = rangeSpec.Split('-');
                            if (bounds.Length == 2 && long.TryParse(bounds[0], out var s) && s >= 0 && s < totalLen)
                            {
                                rangeStart = s;
                                if (!string.IsNullOrWhiteSpace(bounds[1]) && long.TryParse(bounds[1], out var e))
                                {
                                    rangeEnd = Math.Min(e, totalLen - 1);
                                }
                                if (rangeEnd >= rangeStart)
                                {
                                    isPartial = true;
                                }
                            }
                        }
                        break;
                    }
                }

                var contentLen = rangeEnd - rangeStart + 1;
                var sb = new StringBuilder();
                sb.Append(isPartial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
                sb.Append("Content-Type: application/vnd.android.package-archive\r\n");
                sb.Append($"Content-Disposition: attachment; filename=\"{DefaultDownloadFileName}\"\r\n");
                sb.Append($"Content-Length: {contentLen}\r\n");
                sb.Append("Accept-Ranges: bytes\r\n");
                if (isPartial)
                {
                    sb.Append($"Content-Range: bytes {rangeStart}-{rangeEnd}/{totalLen}\r\n");
                }
                sb.Append("Cache-Control: no-cache\r\n");
                sb.Append("Connection: close\r\n\r\n");

                var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
                await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);

                if (method == "HEAD")
                {
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    return;
                }

                var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "手机";
                StatusChanged?.Invoke($"正在向 {remoteIp} 发送安装包（{fi.Length / (1024.0 * 1024.0):F2} MB）…");

                await using var fs = new FileStream(
                    apkPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    bufferSize: 65536,
                    useAsync: true);

                if (rangeStart > 0)
                {
                    fs.Seek(rangeStart, SeekOrigin.Begin);
                }

                var buffer = new byte[65536];
                var remaining = contentLen;
                while (remaining > 0 && !ct.IsCancellationRequested)
                {
                    var toRead = (int)Math.Min(buffer.Length, remaining);
                    var read = await fs.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                    if (read <= 0) break;
                    await stream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    remaining -= read;
                }

                await stream.FlushAsync(ct).ConfigureAwait(false);

                if (remaining == 0 && !isPartial)
                {
                    var count = Interlocked.Increment(ref _downloadCount);
                    StatusChanged?.Invoke($"✓ 手机 ({remoteIp}) 已完成安装包下载（累计 {count} 次），请在手机点开安装！");
                }
            }
            catch
            {
                // Client disconnected or aborted mid-transfer
            }
        }
    }

    private static async Task<string> ReadHttpRequestHeadersAsync(NetworkStream stream, CancellationToken ct)
    {
        var ms = new MemoryStream();
        var buf = new byte[2048];
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readCts.CancelAfter(5000);

        while (ms.Length < 16384)
        {
            var n = await stream.ReadAsync(buf, readCts.Token).ConfigureAwait(false);
            if (n <= 0) break;
            ms.Write(buf, 0, n);

            var data = ms.GetBuffer();
            var len = (int)ms.Length;
            for (var i = Math.Max(0, len - n - 3); i <= len - 4; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                {
                    return Encoding.ASCII.GetString(data, 0, i);
                }
            }
        }

        return ms.Length > 0 ? Encoding.ASCII.GetString(ms.ToArray()) : "";
    }

    private static async Task WriteSimpleResponseAsync(NetworkStream stream, string status, string body, CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var header = $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Stop()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        var listener = Interlocked.Exchange(ref _listener, null);
        if (listener is not null)
        {
            try { listener.Stop(); } catch { }
        }
        Port = 0;
    }

    public void Dispose()
    {
        Stop();
    }
}
