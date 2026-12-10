param(
    [string]$Version = "1.9.0"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csproj = Join-Path $root "PhoneBridgePc.csproj"
$publishDir = Join-Path $root "publish"
$releaseRoot = Join-Path $root "release"
$stageName = "OpenPhoneLink-PC-v$Version-win-x64"
$stageDir = Join-Path $releaseRoot $stageName
$zipPath = Join-Path $releaseRoot "$stageName.zip"

Write-Host "[1/4] Stopping running PhoneBridgePc..." -ForegroundColor Cyan
Get-Process -Name PhoneBridgePc -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400

Write-Host "[2/4] Publishing PhoneBridgePc v$Version (Release / win-x64)..." -ForegroundColor Cyan
dotnet publish $csproj -c Release -r win-x64 --self-contained false -o $publishDir `
    -p:UseAppHost=true -p:DebugType=none -p:DebugSymbols=false `
    -p:Version=$Version -p:InformationalVersion=$Version
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

Write-Host "[3/4] Staging release directory: $stageDir" -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $releaseRoot | Out-Null
if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

Copy-Item -Path (Join-Path $publishDir "*") -Destination $stageDir -Recurse -Force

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
- tools\vbcable\（VB-CABLE 虚拟声卡安装包）
- 启动手机互联.bat

主要功能：
- 手机麦（USB / 局域网 / 蓝牙 RFCOMM -> VB-CABLE 虚拟麦克风，支持试音自动联动开麦）
- 手机声（USB 独占高清 scrcpy / 无线 48kHz IMA-ADPCM 立体声，随传输模式自动切换）
- 有线一键转蓝牙（自动匹配/配对，Cached 快速重连 + Uncached 自动降级）
- 全局快捷键（Ctrl+Alt+Q 手机麦 / Ctrl+Alt+S 手机声 / Ctrl+Alt+P 主窗口）与托盘开机自启
"@ | Set-Content (Join-Path $stageDir "VERSION.txt") -Encoding UTF8

Write-Host "[4/4] Compressing release archive: $zipPath" -ForegroundColor Cyan
Compress-Archive -Path $stageDir -DestinationPath $zipPath -CompressionLevel Optimal -Force

$zipItem = Get-Item $zipPath
$exeVer = (Get-Item (Join-Path $publishDir "PhoneBridgePc.exe")).VersionInfo
Write-Host ("Done! Package: {0} ({1:N2} MB) | FileVersion={2} | ProductVersion={3}" -f $zipItem.FullName, ($zipItem.Length / 1MB), $exeVer.FileVersion, $exeVer.ProductVersion) -ForegroundColor Green
