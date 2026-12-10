using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using PhoneBridgePc.Models;

namespace PhoneBridgePc.Services;

public sealed record VbCableInstallResult(
    bool IsReady,
    bool NeedsReboot,
    bool RestoredDefaultSpeaker,
    string? RestoredSpeakerName,
    string MethodUsed,
    string Message);

/// <summary>
/// One-click VB-CABLE virtual audio cable installer:
/// 1. Prefers official Windows Package Manager (winget: VB-Audio.Cable) — compliant, no browser/unzip needed.
/// 2. Falls back to bundled local installer (tools\vbcable\VBCABLE_Setup_x64.exe) if present.
/// 3. Falls back to opening official VB-CABLE website.
/// Automatically protects & restores the user's original physical default Windows speaker
/// so installing VB-CABLE never causes "PC suddenly has no sound".
/// </summary>
public static class VbCableInstallerService
{
    public const string OfficialWebsiteUrl = "https://vb-audio.com/Cable/";
    private const string WingetPackageId = "VB-Audio.Cable";
    private const int PollTimeoutSeconds = 12;
    private const int PollIntervalMs = 800;

    // Known winget HRESULT/exit codes
    private const int ExitCodeRebootRequired = 3010;
    private const int WingetAlreadyInstalled1 = unchecked((int)0x8A15002B); // UPDATE_NOT_APPLICABLE
    private const int WingetAlreadyInstalled2 = unchecked((int)0x8A150061); // PACKAGE_ALREADY_INSTALLED

    private static readonly Regex AnsiEscapeRegex = new(@"\x1B\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);

    public static AudioDeviceInfo? FindReadyVbCableDevice()
    {
        var devices = AudioOutputEngine.EnumerateOutputDevices();
        return devices.FirstOrDefault(d =>
            d.IsVirtualCable &&
            d.FriendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(d.PairedCaptureName) &&
            AudioOutputEngine.CheckVirtualCableFormatMismatch(d.Id) is null);
    }

    public static bool IsVbCableInstalled() => FindReadyVbCableDevice() is not null;

    public static bool IsVbCableRenderName(string? friendlyName)
    {
        if (string.IsNullOrWhiteSpace(friendlyName)) return false;
        return friendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)
            || friendlyName.Contains("CABLE In 16ch", StringComparison.OrdinalIgnoreCase)
            || friendlyName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase);
    }

    public static (string? DeviceId, string? FriendlyName) CaptureCurrentPhysicalDefaultSpeaker()
    {
        var defaultId = AudioOutputEngine.GetDefaultRenderDeviceId();
        if (string.IsNullOrWhiteSpace(defaultId))
        {
            return (null, null);
        }

        var devices = AudioOutputEngine.EnumerateOutputDevices();
        var current = devices.FirstOrDefault(d =>
            string.Equals(d.Id, defaultId, StringComparison.OrdinalIgnoreCase));

        if (current is not null && !AudioOutputEngine.IsVirtualOrAuxRenderDevice(current.FriendlyName))
        {
            return (current.Id, current.FriendlyName);
        }

        return (null, null);
    }

    public static string? FindWingetExecutable()
    {
        try
        {
            var localApps = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "WindowsApps", "winget.exe");
            if (File.Exists(localApps))
            {
                return localApps;
            }

            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir, "winget.exe");
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch { }
            }
        }
        catch { }

        return null;
    }

    public static string? FindLocalInstallerExecutable()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "tools", "vbcable", "VBCABLE_Setup_x64.exe"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "tools", "vbcable", "VBCABLE_Setup_x64.exe"))
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    public static async Task<VbCableInstallResult> InstallAsync(
        Action<string>? onProgress = null,
        CancellationToken ct = default)
    {
        // Step 0: Snapshot user's current physical Windows default playback device BEFORE installing
        var (prevPhysicalId, prevPhysicalName) = CaptureCurrentPhysicalDefaultSpeaker();
        string? wingetFailureNote = null;

        // Step 1: Prefer official Windows Package Manager (winget)
        var wingetPath = FindWingetExecutable();
        if (!string.IsNullOrWhiteSpace(wingetPath))
        {
            onProgress?.Invoke("正在通过 Windows 官方软件源下载并安装 VB-CABLE（若弹出管理员 UAC 请点允许）…");

            var wingetRun = await RunWingetInstallAsync(wingetPath, onProgress, ct);
            if (ct.IsCancellationRequested)
            {
                return new VbCableInstallResult(
                    IsReady: false,
                    NeedsReboot: false,
                    RestoredDefaultSpeaker: false,
                    RestoredSpeakerName: null,
                    MethodUsed: "cancelled",
                    Message: "已取消 VB-CABLE 安装。");
            }

            var wingetSucceeded = wingetRun.ExitCode is 0 or ExitCodeRebootRequired
                or WingetAlreadyInstalled1 or WingetAlreadyInstalled2
                || IsVbCableInstalled();

            if (wingetSucceeded)
            {
                return await FinalizeAndProtectSpeakerAsync(
                    methodUsed: "winget",
                    installerRequestedReboot: wingetRun.ExitCode == ExitCodeRebootRequired,
                    prevPhysicalId: prevPhysicalId,
                    prevPhysicalName: prevPhysicalName,
                    onProgress: onProgress,
                    ct: ct);
            }

            wingetFailureNote = string.IsNullOrWhiteSpace(wingetRun.LastMeaningfulLine)
                ? $"winget 返回码 {wingetRun.ExitCode}"
                : wingetRun.LastMeaningfulLine;
            onProgress?.Invoke($"官方软件源安装未成功（{wingetFailureNote}），正在检查本地安装包…");
        }
        else
        {
            onProgress?.Invoke("未检测到 winget 官方软件源，正在检查本地安装包…");
        }

        // Step 2: Local bundled installer fallback (tools\vbcable\VBCABLE_Setup_x64.exe)
        var localInstaller = FindLocalInstallerExecutable();
        if (!string.IsNullOrWhiteSpace(localInstaller))
        {
            onProgress?.Invoke("正在以管理员身份启动本地 VB-CABLE 安装器（请在弹窗中点击「Install Driver」）…");
            var (started, exitCode, userCancelled, errMsg) = await RunLocalInstallerAsync(localInstaller, ct);
            if (ct.IsCancellationRequested || userCancelled)
            {
                return new VbCableInstallResult(
                    IsReady: false,
                    NeedsReboot: false,
                    RestoredDefaultSpeaker: false,
                    RestoredSpeakerName: null,
                    MethodUsed: "cancelled",
                    Message: userCancelled
                        ? "已取消管理员授权，VB-CABLE 未安装。"
                        : "已取消 VB-CABLE 安装。");
            }

            if (started)
            {
                return await FinalizeAndProtectSpeakerAsync(
                    methodUsed: "local_installer",
                    installerRequestedReboot: exitCode == ExitCodeRebootRequired,
                    prevPhysicalId: prevPhysicalId,
                    prevPhysicalName: prevPhysicalName,
                    onProgress: onProgress,
                    ct: ct);
            }

            onProgress?.Invoke($"本地安装器启动失败（{errMsg}），正在打开官网下载页…");
        }

        // Step 3: Official website fallback
        onProgress?.Invoke("未能自动完成安装，正在打开 VB-CABLE 官网下载页…");
        OpenOfficialWebsite();

        var reasonPrefix = string.IsNullOrWhiteSpace(wingetFailureNote)
            ? "本机暂未检测到 winget 或本地安装包"
            : $"官方软件源暂不可用（{wingetFailureNote}）";

        return new VbCableInstallResult(
            IsReady: false,
            NeedsReboot: false,
            RestoredDefaultSpeaker: false,
            RestoredSpeakerName: null,
            MethodUsed: "website",
            Message: $"{reasonPrefix}，已为你打开 VB-CABLE 官网（{OfficialWebsiteUrl}）。下载解压后以管理员身份运行 VBCABLE_Setup_x64.exe，装完回到软件点「刷新声卡」即可。");
    }

    public static void OpenOfficialWebsite()
    {
        try
        {
            Process.Start(new ProcessStartInfo(OfficialWebsiteUrl) { UseShellExecute = true });
        }
        catch { }
    }

    private static async Task<(int ExitCode, string LastMeaningfulLine)> RunWingetInstallAsync(
        string wingetPath,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        var lastLine = "";
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = wingetPath,
                Arguments = $"install --id {WingetPackageId} -e --source winget --accept-package-agreements --accept-source-agreements",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return (-1, "无法启动 winget 进程");
            }

            var outputSync = new object();

            void HandleRawLine(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                var cleaned = CleanWingetLine(raw);
                if (string.IsNullOrWhiteSpace(cleaned)) return;

                lock (outputSync)
                {
                    lastLine = cleaned;
                }

                var friendly = MapWingetLineToFriendlyProgress(cleaned);
                if (!string.IsNullOrWhiteSpace(friendly))
                {
                    onProgress?.Invoke(friendly);
                }
            }

            var outTask = ReadLinesAsync(proc.StandardOutput, HandleRawLine, ct);
            var errTask = ReadLinesAsync(proc.StandardError, HandleRawLine, ct);

            try
            {
                await proc.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            try { await Task.WhenAll(outTask, errTask); } catch { }
            return (proc.ExitCode, lastLine);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    private static async Task ReadLinesAsync(StreamReader reader, Action<string> onLine, CancellationToken ct)
    {
        var buffer = new char[256];
        var sb = new StringBuilder();

        while (!ct.IsCancellationRequested)
        {
            int read;
            try
            {
                read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
            }
            catch
            {
                break;
            }

            if (read <= 0) break;

            for (var i = 0; i < read; i++)
            {
                var ch = buffer[i];
                if (ch is '\r' or '\n')
                {
                    if (sb.Length > 0)
                    {
                        onLine(sb.ToString());
                        sb.Clear();
                    }
                }
                else
                {
                    sb.Append(ch);
                }
            }
        }

        if (sb.Length > 0)
        {
            onLine(sb.ToString());
        }
    }

    private static string CleanWingetLine(string raw)
    {
        var text = AnsiEscapeRegex.Replace(raw, "").Trim();
        if (string.IsNullOrEmpty(text)) return "";

        // Filter out spinner-only or progress-bar-only lines
        if (text.Length <= 2 && text.All(c => c is '-' or '\\' or '|' or '/' or ' '))
        {
            return "";
        }
        if (text.All(c => c is '█' or '▒' or '░' or '-' or '=' or ' ' or '.' or '#'))
        {
            return "";
        }
        return text;
    }

    private static string? MapWingetLineToFriendlyProgress(string line)
    {
        if (line.Contains("Downloading", StringComparison.OrdinalIgnoreCase) || line.Contains("正在下载", StringComparison.OrdinalIgnoreCase))
            return "正在从 Windows 官方软件源下载 VB-CABLE 安装包…";
        if (line.Contains("Successfully verified", StringComparison.OrdinalIgnoreCase) || line.Contains("校验", StringComparison.OrdinalIgnoreCase))
            return "安装包校验通过，正在准备安装虚拟声卡驱动…";
        if (line.Contains("Starting package install", StringComparison.OrdinalIgnoreCase) || line.Contains("正在安装", StringComparison.OrdinalIgnoreCase))
            return "正在安装 VB-CABLE 驱动（若弹出管理员 UAC 请点允许）…";
        if (line.Contains("Successfully installed", StringComparison.OrdinalIgnoreCase) || line.Contains("已成功安装", StringComparison.OrdinalIgnoreCase))
            return "VB-CABLE 安装完成，正在等待 Windows 注册虚拟声卡…";
        if (line.Contains("already installed", StringComparison.OrdinalIgnoreCase) || line.Contains("已安装", StringComparison.OrdinalIgnoreCase))
            return "检测到系统已安装 VB-CABLE，正在核验虚拟声卡状态…";
        return null;
    }

    private static async Task<(bool Started, int ExitCode, bool UserCancelled, string ErrorMessage)> RunLocalInstallerAsync(
        string installerPath,
        CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(installerPath)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(installerPath) ?? AppContext.BaseDirectory
            };

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return (false, -1, false, "未能启动安装程序");
            }

            await proc.WaitForExitAsync(ct);
            return (true, proc.ExitCode, false, "");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (false, 1223, true, "用户取消了管理员授权");
        }
        catch (OperationCanceledException)
        {
            return (false, -1, true, "已取消");
        }
        catch (Exception ex)
        {
            return (false, -1, false, ex.Message);
        }
    }

    private static async Task<VbCableInstallResult> FinalizeAndProtectSpeakerAsync(
        string methodUsed,
        bool installerRequestedReboot,
        string? prevPhysicalId,
        string? prevPhysicalName,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        var restoredSpeaker = false;
        string? restoredSpeakerName = null;
        var isReady = false;

        onProgress?.Invoke("安装程序已结束，正在等待 Windows 注册 VB-CABLE 虚拟声卡并保护默认扬声器…");

        var startUtc = DateTime.UtcNow;
        var deadline = startUtc.AddSeconds(PollTimeoutSeconds);

        while (DateTime.UtcNow <= deadline && !ct.IsCancellationRequested)
        {
            TryRestoreDefaultSpeakerIfHijacked(
                prevPhysicalId,
                prevPhysicalName,
                ref restoredSpeaker,
                ref restoredSpeakerName,
                onProgress);

            if (IsVbCableInstalled())
            {
                isReady = true;

                // Grace delay: Windows Audio occasionally switches default playback device shortly after endpoint registration.
                try { await Task.Delay(PollIntervalMs, ct); } catch (OperationCanceledException) { break; }

                TryRestoreDefaultSpeakerIfHijacked(
                    prevPhysicalId,
                    prevPhysicalName,
                    ref restoredSpeaker,
                    ref restoredSpeakerName,
                    onProgress);
                break;
            }

            var elapsed = Math.Max(1, (int)Math.Ceiling((DateTime.UtcNow - startUtc).TotalSeconds));
            onProgress?.Invoke($"正在等待 Windows 注册 CABLE Input 虚拟声卡（{Math.Min(elapsed, PollTimeoutSeconds)}/{PollTimeoutSeconds} 秒）…");

            try
            {
                await Task.Delay(PollIntervalMs, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        // Final safety check on default speaker
        TryRestoreDefaultSpeakerIfHijacked(
            prevPhysicalId,
            prevPhysicalName,
            ref restoredSpeaker,
            ref restoredSpeakerName,
            onProgress);

        if (isReady)
        {
            var speakerNote = restoredSpeaker && !string.IsNullOrWhiteSpace(restoredSpeakerName)
                ? $"已自动将 Windows 默认扬声器恢复为「{restoredSpeakerName}」（电脑声音不受影响），"
                : "";
            var msg = $"✓ VB-CABLE 虚拟声卡安装就绪！{speakerNote}已自动选中 ★ CABLE Input，会议软件里选择「CABLE Output」即可使用。";
            return new VbCableInstallResult(
                IsReady: true,
                NeedsReboot: false,
                RestoredDefaultSpeaker: restoredSpeaker,
                RestoredSpeakerName: restoredSpeakerName,
                MethodUsed: methodUsed,
                Message: msg);
        }

        var needsReboot = true;
        var rebootSpeakerNote = restoredSpeaker && !string.IsNullOrWhiteSpace(restoredSpeakerName)
            ? $"（已自动保护并恢复默认扬声器「{restoredSpeakerName}」）"
            : "";
        var rebootReason = installerRequestedReboot
            ? "安装程序提示需要重启电脑以激活虚拟声卡驱动"
            : "安装程序已执行完成，但 Windows 音频服务尚未注册出 CABLE Input";
        var rebootMsg = $"{rebootReason}。请重启一次电脑，重启后软件会自动识别并选中 ★ CABLE Input。{rebootSpeakerNote}";

        return new VbCableInstallResult(
            IsReady: false,
            NeedsReboot: needsReboot,
            RestoredDefaultSpeaker: restoredSpeaker,
            RestoredSpeakerName: restoredSpeakerName,
            MethodUsed: methodUsed,
            Message: rebootMsg);
    }

    private static bool TryRestoreDefaultSpeakerIfHijacked(
        string? prevPhysicalId,
        string? prevPhysicalName,
        ref bool restoredSpeaker,
        ref string? restoredSpeakerName,
        Action<string>? onProgress)
    {
        var currentDefaultId = AudioOutputEngine.GetDefaultRenderDeviceId();
        if (string.IsNullOrWhiteSpace(currentDefaultId))
        {
            return false;
        }

        var devices = AudioOutputEngine.EnumerateOutputDevices();
        var currentDefault = devices.FirstOrDefault(d =>
            string.Equals(d.Id, currentDefaultId, StringComparison.OrdinalIgnoreCase));

        if (currentDefault is null || !IsVbCableRenderName(currentDefault.FriendlyName))
        {
            return false;
        }

        var targetId = prevPhysicalId;
        var targetName = prevPhysicalName;

        if (string.IsNullOrWhiteSpace(targetId))
        {
            var fallback = devices.FirstOrDefault(d => !AudioOutputEngine.IsVirtualOrAuxRenderDevice(d.FriendlyName));
            targetId = fallback?.Id;
            targetName = fallback?.FriendlyName;
        }

        if (string.IsNullOrWhiteSpace(targetId))
        {
            return false;
        }

        if (AudioOutputEngine.SetDefaultRenderDevice(targetId))
        {
            restoredSpeaker = true;
            restoredSpeakerName = targetName ?? "原物理扬声器";
            onProgress?.Invoke($"检测到默认扬声器被改为 VB-CABLE，已自动恢复为「{restoredSpeakerName}」…");
            return true;
        }

        return false;
    }
}
