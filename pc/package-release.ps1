param(
    [string]$Version = "2.0.0",
    [string]$ApkPath = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csproj = Join-Path $root "PhoneBridgePc.csproj"
$publishDir = Join-Path $root "publish"
$releaseRoot = Join-Path $root "release"
$issPath = Join-Path $root "installer\OpenPhoneLink.iss"
$stageName = "OpenPhoneLink-PC-v$Version-win-x64"
$stageDir = Join-Path $releaseRoot $stageName
$zipPath = Join-Path $releaseRoot "$stageName.zip"
$setupExePath = Join-Path $releaseRoot "OpenPhoneLink-Setup-v$Version.exe"

Write-Host "[1/5] Stopping running PhoneBridgePc..." -ForegroundColor Cyan
Get-Process -Name PhoneBridgePc -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400

Write-Host "[2/5] Publishing PhoneBridgePc v$Version (Release / win-x64)..." -ForegroundColor Cyan
dotnet publish $csproj -c Release -r win-x64 --self-contained false -o $publishDir `
    -p:UseAppHost=true -p:DebugType=none -p:DebugSymbols=false `
    -p:Version=$Version -p:InformationalVersion=$Version
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

Write-Host "[3/5] Bundling Android APK into publish\mobile\OpenPhoneLink-Android.apk..." -ForegroundColor Cyan
$resolvedApk = $null
$apkBuildKind = ""
if (-not [string]::IsNullOrWhiteSpace($ApkPath) -and (Test-Path $ApkPath)) {
    $resolvedApk = (Get-Item $ApkPath).FullName
    $apkBuildKind = "Specified"
}
else {
    $androidApkRoot = [System.IO.Path]::GetFullPath((Join-Path $root "..\android\phone-bridge\app\build\outputs\apk"))
    $releaseApk = Get-ChildItem -Path (Join-Path $androidApkRoot "release") -Filter "*.apk" -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    if ($releaseApk) {
        $resolvedApk = $releaseApk.FullName
        $apkBuildKind = "Release"
    }
    else {
        $debugApk = Get-ChildItem -Path (Join-Path $androidApkRoot "debug") -Filter "*.apk" -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
        if ($debugApk) {
            $resolvedApk = $debugApk.FullName
            $apkBuildKind = "Debug"
        }
    }
}

$publishMobileDir = Join-Path $publishDir "mobile"
if ($resolvedApk) {
    New-Item -ItemType Directory -Force -Path $publishMobileDir | Out-Null
    $destApk = Join-Path $publishMobileDir "OpenPhoneLink-Android.apk"
    Copy-Item -Path $resolvedApk -Destination $destApk -Force
    $apkItem = Get-Item $destApk
    Write-Host ("  -> Bundled {0} APK: {1} ({2:N2} MB)" -f $apkBuildKind, $apkItem.FullName, ($apkItem.Length / 1MB)) -ForegroundColor Green
}
else {
    Write-Host "  -> No Android APK found under projects\android\phone-bridge\app\build\outputs\apk\ (skipped)." -ForegroundColor Yellow
}

Write-Host "[4/5] Staging portable zip release: $zipPath" -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $releaseRoot | Out-Null
if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

# Copy publish contents excluding tools\vbcable (VB-Audio redistribution license)
Copy-Item -Path (Join-Path $publishDir "*") -Destination $stageDir -Recurse -Force
$stageVbCable = Join-Path $stageDir "tools\vbcable"
if (Test-Path $stageVbCable) {
    Remove-Item -Recurse -Force $stageVbCable
}

@'
@echo off
chcp 65001 >nul
start "" "%~dp0PhoneBridgePc.exe"
'@ | Set-Content (Join-Path $stageDir "启动手机互联.bat") -Encoding UTF8

@"
OpenPhoneLink（手机互联）PC v$Version
Build Date: $(Get-Date -Format "yyyy-MM-dd HH:mm:ss")

包含内容：
- PhoneBridgePc.exe（.NET 8 Windows x64，需已安装 .NET 8 Desktop Runtime）
- tools\scrcpy\（USB 独占高清手机声 + ADB 工具）
- mobile\OpenPhoneLink-Android.apk（内置手机端 APK，支持软件内扫码免数据线安装）
- 启动手机互联.bat

注：遵循 VB-Audio 许可协议，公开包不内嵌 VB-CABLE 驱动；软件内已支持一键调用 Windows 官方 winget 安装 VB-CABLE 并在装完自动恢复默认扬声器。

主要功能（v2.0.0）：
- 全新 Bento 小方块三页签界面（主控台 / 设备与连接 / 拾音与声卡），连接预览与活跃音频完全解耦
- 全双通道并行路由：手机麦与手机声各自独立选通道（如 蓝牙手机麦 + USB 独占手机声），同通道同目标自动复用单会话
- 无 ADB 蓝牙无线体验：智能区分手机与外设、自动寻找在线手机、应用内扫描附近手机并 6 位码配对、首包即测 RTT 与信号质量
- 内嵌手机端 APK：支持局域网扫码免数据线无线安装与 USB 一键推送安装
- 软件内一键安装 VB-CABLE 虚拟麦（优先官方 winget），装完自动恢复原默认扬声器防静音
- 试音自动联动开麦录 3 秒回放、全局快捷键（Ctrl+Alt+Q / Ctrl+Alt+S / Ctrl+Alt+P）与托盘开机自启
"@ | Set-Content (Join-Path $stageDir "VERSION.txt") -Encoding UTF8

Compress-Archive -Path $stageDir -DestinationPath $zipPath -CompressionLevel Optimal -Force
$zipItem = Get-Item $zipPath
$exeVer = (Get-Item (Join-Path $publishDir "PhoneBridgePc.exe")).VersionInfo
Write-Host ("  -> Portable zip ready: {0} ({1:N2} MB) | FileVersion={2}" -f $zipItem.FullName, ($zipItem.Length / 1MB), $exeVer.FileVersion) -ForegroundColor Green

Write-Host "[5/5] Building Windows Installer (.exe) via Inno Setup..." -ForegroundColor Cyan
$isccCandidates = @(
    (Get-Command ISCC -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue),
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe",
    (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) -and (Test-Path $_) }

$iscc = $isccCandidates | Select-Object -First 1
if ($iscc -and (Test-Path $issPath)) {
    Write-Host "  -> Using Inno Setup compiler: $iscc" -ForegroundColor Cyan
    & $iscc "/DAppVersion=$Version" $issPath
    if ($LASTEXITCODE -ne 0) {
        throw "ISCC failed with exit code $LASTEXITCODE"
    }
    if (Test-Path $setupExePath) {
        $setupItem = Get-Item $setupExePath
        Write-Host ("Done! Windows Installer ready: {0} ({1:N2} MB)" -f $setupItem.FullName, ($setupItem.Length / 1MB)) -ForegroundColor Green
    }
}
else {
    Write-Host "  -> Inno Setup (ISCC.exe) not found on this machine. Portable zip was still generated." -ForegroundColor Yellow
    Write-Host "  -> To enable building OpenPhoneLink-Setup-v$Version.exe, install Inno Setup 6 with:" -ForegroundColor Yellow
    Write-Host "     winget install JRSoftware.InnoSetup" -ForegroundColor White
    Write-Host "  -> Then re-run: .\package-release.ps1 -Version $Version" -ForegroundColor Yellow
}
