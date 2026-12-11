using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBridgePc.Services;

public sealed record UpdateCheckResult(
    bool Success,
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseTitle,
    string ReleaseNotes,
    string ReleasePageUrl,
    string? SetupDownloadUrl,
    string? SetupFileName,
    string? ZipDownloadUrl,
    string Message
);

public static class UpdateCheckService
{
    public const string RepoOwner = "luckinov";
    public const string RepoName = "open-phone-link";
    public const string LatestApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    public const string LatestWebUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/latest";

    private static readonly Regex SemVerRegex = new(@"(?<ver>\d+\.\d+(?:\.\d+)?(?:\.\d+)?)", RegexOptions.Compiled);

    public static string CurrentVersion
    {
        get
        {
            var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                var clean = info.Split('+')[0].Trim().TrimStart('v', 'V');
                if (!string.IsNullOrWhiteSpace(clean)) return clean;
            }
            var v = asm.GetName().Version;
            return v is not null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "2.1.0";
        }
    }

    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        var currentStr = CurrentVersion;
        var currentVer = ParseVersion(currentStr);

        using var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = true
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"OpenPhoneLink/{currentStr}");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        try
        {
            using var resp = await http.GetAsync(LatestApiUrl, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                var tag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
                var latestStr = NormalizeVersionString(tag);
                var latestVer = ParseVersion(latestStr);
                var title = root.TryGetProperty("name", out var nameEl) ? (nameEl.GetString() ?? $"OpenPhoneLink v{latestStr}") : $"OpenPhoneLink v{latestStr}";
                var notes = root.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? "") : "";
                var htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? (urlEl.GetString() ?? LatestWebUrl) : LatestWebUrl;

                string? setupUrl = null;
                string? setupName = null;
                string? zipUrl = null;

                if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assetsEl.EnumerateArray())
                    {
                        var aName = asset.TryGetProperty("name", out var an) ? (an.GetString() ?? "") : "";
                        var aUrl = asset.TryGetProperty("browser_download_url", out var au) ? (au.GetString() ?? "") : "";
                        if (string.IsNullOrWhiteSpace(aUrl)) continue;

                        if (aName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                            aName.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                        {
                            setupUrl = aUrl;
                            setupName = aName;
                        }
                        else if (aName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            zipUrl = aUrl;
                        }
                    }
                }

                var hasUpdate = latestVer > currentVer;
                var msg = hasUpdate
                    ? $"发现新版本 v{latestStr}（当前 v{currentStr}）"
                    : $"当前已是最新版本（v{currentStr}）";

                return new UpdateCheckResult(
                    Success: true,
                    HasUpdate: hasUpdate,
                    CurrentVersion: currentStr,
                    LatestVersion: latestStr,
                    ReleaseTitle: title,
                    ReleaseNotes: string.IsNullOrWhiteSpace(notes) ? "请点击「打开 GitHub 发布页」查看详细更新说明。" : notes.Trim(),
                    ReleasePageUrl: htmlUrl,
                    SetupDownloadUrl: setupUrl,
                    SetupFileName: setupName,
                    ZipDownloadUrl: zipUrl,
                    Message: msg);
            }

            // Fallback when GitHub API hits anonymous rate limit (403/429): inspect /releases/latest redirect URL
            var fallback = await TryFallbackRedirectCheckAsync(currentStr, currentVer, ct).ConfigureAwait(false);
            if (fallback is not null) return fallback;

            return new UpdateCheckResult(
                Success: false,
                HasUpdate: false,
                CurrentVersion: currentStr,
                LatestVersion: currentStr,
                ReleaseTitle: "",
                ReleaseNotes: "",
                ReleasePageUrl: LatestWebUrl,
                SetupDownloadUrl: null,
                SetupFileName: null,
                ZipDownloadUrl: null,
                Message: $"检查更新失败（GitHub 返回 HTTP {(int)resp.StatusCode}），可直接前往 GitHub 发布页查看。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new UpdateCheckResult(false, false, currentStr, currentStr, "", "", LatestWebUrl, null, null, null, "已取消检查更新");
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(
                Success: false,
                HasUpdate: false,
                CurrentVersion: currentStr,
                LatestVersion: currentStr,
                ReleaseTitle: "",
                ReleaseNotes: "",
                ReleasePageUrl: LatestWebUrl,
                SetupDownloadUrl: null,
                SetupFileName: null,
                ZipDownloadUrl: null,
                Message: $"无法连接 GitHub 检查更新（{ex.Message}），请检查网络或代理设置。");
        }
    }

    private static async Task<UpdateCheckResult?> TryFallbackRedirectCheckAsync(
        string currentStr,
        Version currentVer,
        CancellationToken ct)
    {
        try
        {
            using var noRedirectHandler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(noRedirectHandler) { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"OpenPhoneLink/{currentStr}");

            using var resp = await http.GetAsync(LatestWebUrl, ct).ConfigureAwait(false);
            var location = resp.Headers.Location?.ToString();
            if (string.IsNullOrWhiteSpace(location)) return null;

            var idx = location.LastIndexOf("/tag/", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;

            var tag = location[(idx + 5)..].Trim().TrimEnd('/');
            var latestStr = NormalizeVersionString(tag);
            var latestVer = ParseVersion(latestStr);
            var hasUpdate = latestVer > currentVer;

            var setupName = $"OpenPhoneLink-Setup-v{latestStr}.exe";
            var setupUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/download/v{latestStr}/{setupName}";
            var zipUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/download/v{latestStr}/OpenPhoneLink-PC-v{latestStr}-win-x64.zip";

            return new UpdateCheckResult(
                Success: true,
                HasUpdate: hasUpdate,
                CurrentVersion: currentStr,
                LatestVersion: latestStr,
                ReleaseTitle: $"OpenPhoneLink v{latestStr}",
                ReleaseNotes: "已通过 GitHub Releases 检测到最新版本；点击下方按钮可直接下载安装包升级或打开发布页查看更新日志。",
                ReleasePageUrl: location,
                SetupDownloadUrl: setupUrl,
                SetupFileName: setupName,
                ZipDownloadUrl: zipUrl,
                Message: hasUpdate ? $"发现新版本 v{latestStr}（当前 v{currentStr}）" : $"当前已是最新版本（v{currentStr}）");
        }
        catch
        {
            return null;
        }
    }

    public static async Task<(bool Ok, string Message)> DownloadAndLaunchInstallerAsync(
        string downloadUrl,
        string? preferredFileName,
        Action<double, string>? onProgress,
        CancellationToken ct)
    {
        try
        {
            var fileName = !string.IsNullOrWhiteSpace(preferredFileName)
                ? preferredFileName
                : $"OpenPhoneLink-Setup-latest.exe";
            var tempDir = Path.Combine(Path.GetTempPath(), "OpenPhoneLinkUpdates");
            Directory.CreateDirectory(tempDir);
            var destPath = Path.Combine(tempDir, fileName);

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"OpenPhoneLink/{CurrentVersion}");

            onProgress?.Invoke(0, "正在连接 GitHub 下载安装包…");
            using var resp = await http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            var totalBytes = resp.Content.Headers.ContentLength ?? -1L;
            await using (var remoteStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fileStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long downloaded = 0;
                var lastReportTick = 0L;

                while (true)
                {
                    var read = await remoteStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read <= 0) break;
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    downloaded += read;

                    var now = Environment.TickCount64;
                    if (now - lastReportTick >= 150)
                    {
                        lastReportTick = now;
                        if (totalBytes > 0)
                        {
                            var pct = Math.Clamp(downloaded * 100.0 / totalBytes, 0, 100);
                            onProgress?.Invoke(pct, $"正在下载安装包：{downloaded / 1048576.0:F1} MB / {totalBytes / 1048576.0:F1} MB ({pct:F0}%)");
                        }
                        else
                        {
                            onProgress?.Invoke(-1, $"正在下载安装包：{downloaded / 1048576.0:F1} MB…");
                        }
                    }
                }
            }

            onProgress?.Invoke(100, "下载完成，正在启动安装向导…");
            Process.Start(new ProcessStartInfo
            {
                FileName = destPath,
                UseShellExecute = true
            });
            return (true, "已启动新版安装程序，按向导完成覆盖升级即可（会自动关闭当前旧进程）。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, "已取消下载安装包");
        }
        catch (Exception ex)
        {
            return (false, $"下载安装包失败：{ex.Message}（可改点「打开 GitHub 发布页」使用浏览器下载）");
        }
    }

    private static string NormalizeVersionString(string raw)
    {
        var m = SemVerRegex.Match(raw ?? "");
        return m.Success ? m.Groups["ver"].Value : CurrentVersion;
    }

    private static Version ParseVersion(string raw)
    {
        var norm = NormalizeVersionString(raw);
        var parts = norm.Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        return new Version(
            parts.Length > 0 ? parts[0] : 0,
            parts.Length > 1 ? parts[1] : 0,
            parts.Length > 2 ? parts[2] : 0,
            parts.Length > 3 ? parts[3] : 0);
    }
}
