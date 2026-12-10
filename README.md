# 手机互联 · OpenPhoneLink

> **当前发布版本：v2.0.0** · Windows (.NET 8 WPF) + Android (Kotlin / Jetpack Compose) · **GPL-3.0**
>
> **OpenPhoneLink（手机互联）** 是一款免费开源的跨端手机与电脑硬件能力互联工具：将 Android 手机的 **麦克风（「手机麦」）** 与 **系统媒体音频（「手机声」）** 低延迟打通到 Windows 电脑，原生支持 **全双通道并行** 与 **USB (ADB)**、**蓝牙 Classic RFCOMM**、**局域网 WiFi** 三模传输。
>
> *English Summary: **OpenPhoneLink** is an open-source (GPL-3.0) Windows + Android hardware bridge featuring full dual-channel routing—turn your Android phone into a low-latency virtual PC microphone ("Phone Mic") and stream phone media audio to PC speakers ("Phone Audio") independently over USB ADB, Bluetooth Classic RFCOMM, or LAN WiFi.*

---

## v2.0.0 核心亮点

- **全新 Bento 小方块三页签界面**
  - **主控台**：顶部三路通道状态只读预览（USB / 蓝牙 / 局域网，点击仅跳转查看、绝不误切当前连接）+ 左右独立「手机麦」「手机声」双卡，一屏免滚动操作。
  - **设备与连接**：顶部「当前连接」摘要卡 + 三张连接方式对比与一键切换卡（清晰说明“为什么选它”与“正在用哪一路”），其余高级/排障与系统设置统一收进默认折叠的「高级连接与系统选项」。
  - **拾音与声卡**：2×2 小方块网格分区管理 `拾音基础`、`调音与延迟`、`虚拟麦克风路由（VB-CABLE）` 与 `电脑播放与试音`。
- **全双通道并行路由（PC + Android 双端升级）**
  - 「手机麦」与「手机声」各自独立选择通道：支持 **「蓝牙手机麦 + USB 独占手机声」**、**「蓝牙手机麦 + 局域网手机声」**，甚至两台手机分别负责麦与声；
  - 同通道同目标设备时自动智能共享单会话，100% 兼容单蓝牙 RFCOMM 端口与旧版手机端。
- **无 ADB 蓝牙无线体验升级**
  - 智能区分手机与耳机/手表/手柄外设，手机自动置顶；
  - 一键 **「自动寻找在线手机」**、应用内 **10 秒扫描附近手机并 6 位码配对**、只读蓝牙链路状态预览；
  - 实时显示 **首包 RTT 延迟（ms）、麦/声缓冲、实时码率与彩色信号质量胶囊**。
- **PC 内嵌手机端 APK + 免数据线扫码安装**
  - 安装包与便携包均内置手机端 APK，在「设备与连接 → 安装手机端」中打开零权限局域网二维码，手机一扫即可免数据线下载安装（亦支持 USB 一键推送）。
- **软件内一键安装 VB-CABLE + 默认扬声器防劫持**
  - 首次缺少虚拟麦克风时，支持直接点击 **「一键装虚拟麦」** 调用 Windows 官方 `winget` 安装原版 VB-CABLE（无需手动找网页、解压），并在装完后**自动把 Windows 默认播放设备切回原来的物理耳机/音箱**，避免安装后电脑无声。
- **试音自动联动开麦 & 全局快捷键**
  - 点击「试音」自动解除 PC 侧静音、自动开启手机麦、录 3 秒 WAV 并立即回放检验；
  - 全局快捷键：`Ctrl+Alt+Q`（手机麦）、`Ctrl+Alt+S`（手机声）、`Ctrl+Alt+P`（显示/隐藏主窗口），支持开机静默驻留托盘。

---

## v2.0.0 下载与安装

### 1. Windows PC 端（推荐直接下载 `.exe` 安装包）

1. 前往 [Releases](https://github.com/luckinov/open-phone-link/releases/tag/v2.0.0) 下载：
   - **标准安装程序（推荐）**：`OpenPhoneLink-Setup-v2.0.0.exe`（免管理员权限安装、自动创建桌面/开始菜单快捷方式、升级自动覆盖、支持系统卸载）。
   - **免安装便携版**：`OpenPhoneLink-PC-v2.0.0-win-x64.zip`（解压后双击 `启动手机互联.bat` 或 `PhoneBridgePc.exe` 即可运行）。
2. 运行环境：Windows 10 / 11 (x64) + [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)。

> **说明**：为保持与历史版本的 100% 配置、开机自启和协议兼容，PC 端主程序文件名沿用 `PhoneBridgePc.exe`，界面与快捷方式均已统一为 **手机互联 · OpenPhoneLink**。

### 2. 安装 VB-CABLE 虚拟声卡（使用「手机麦」必需）

- **最简单方式**：打开手机互联 PC 端，若尚未安装虚拟声卡，直接点击主控台或「拾音与声卡」中的 **「一键安装虚拟声卡（VB-CABLE）」**，软件将通过 Windows 官方 `winget` 自动安装并在装完后自动保护/恢复你的原默认扬声器。
- **手动官网安装**：也可直接前往 [https://www.vb-cable.com/](https://www.vb-cable.com/)（Donationware，版权归 Vincent Burel / VB-Audio Software 所有）下载安装。
- 在手机互联 PC 端确认写入目标为 `★ CABLE Input`，在 **腾讯会议 / 微信 / OBS / Discord** 等软件中选择 **`CABLE Output`** 作为麦克风即可。

> **合规声明**：本仓库源码与 GitHub Release 发布包均**不内嵌** VB-CABLE 安装器，全部通过官方 `winget` 或官网引导获取。

### 3. Android 手机端

- 支持 Android 7.0+（「手机声」无线内录需 Android 10+）。
- **方式 A（最省事）**：安装 PC 端后，打开 **设备与连接 → 安装手机端**，用手机扫描屏幕二维码直接无线下载安装内置 APK，或插上数据线点「USB 一键安装」。
- **方式 B（源码构建）**：用 **Android Studio** 打开本仓库 `android/` 目录，连接手机点击 **Run** 即可编译安装最新 v2.0.0（支持单机双通道多会话）。

---

## 仓库结构

```text
open-phone-link/
├── pc/         # Windows PC 端（C# / .NET 8 / WPF / WPF-UI / NAudio / QRCoder / Inno Setup）
├── android/    # Android 手机端（Kotlin / Jetpack Compose / AudioRecord / AudioPlaybackCapture）
├── LICENSE     # GNU General Public License v3.0
└── README.md
```

---

## 从源码构建

### Windows PC 端

```powershell
# 需先安装 .NET 8 SDK
dotnet build .\pc\PhoneBridgePc.csproj -c Release

# 生成便携版 zip 与标准 .exe 安装包（需安装 Inno Setup 6：winget install JRSoftware.InnoSetup）
powershell -ExecutionPolicy Bypass -File .\pc\package-release.ps1 -Version "2.0.0"
```

如需在本地开发目录中启用 USB 独占高清「手机声」，可将 [scrcpy](https://github.com/Genymobile/scrcpy) Windows 发布包解压至 `pc/tools/scrcpy/`（推荐使用 Android Platform-Tools `36.0.0` 及以下稳定版 `adb.exe`，避开 `37.0.1` 的 Windows 管道空输出缺陷）。

### Android 端

使用 Android Studio 打开 `android/` 目录，等待 Gradle Sync 完成后点击 **Run**，或通过 `Build → Build APK(s)` 导出 APK。

---

## 后续路线图（含 iOS 适配规划）

- **iOS 手机端适配规划**：
  - **Phase 1（WiFi 手机麦 MVP）**：基于 Swift + `AVAudioEngine` + `XcodeGen` + GitHub Actions `macos-latest` 云编译，100% 复用现有 `PB` 帧协议与 UDP 广播发现。
  - **Phase 2（USB 有线 `usbmuxd` 通道）**：PC 端新增纯 C# `IosUsbMuxService` 直连本机 `127.0.0.1:27015` 转发 iPhone `28860` 端口，体验等价于 Android ADB。
  - **Phase 3（ReplayKit 手机声）**：采用 `RPBroadcastUploadExtension` 通过本机回环向主 App 推流，严格控制 50MB 扩展内存红线。
  - **Phase 4**：灵动岛 Live Activity、Bonjour/mDNS 发现与 TestFlight 自动分发。

---

## 开源协议与第三方致谢

- 本项目全部源码基于 **GNU General Public License v3.0 (GPL-3.0)** 开源协议发布，详见 [`LICENSE`](./LICENSE)。
- 感谢 [scrcpy](https://github.com/Genymobile/scrcpy)（Apache License 2.0，Copyright © Genymobile）为 USB 独占高清音频直通提供支持；Windows 发布包在 `tools\scrcpy\` 中附带其组件与 `LICENSE.txt`。
- 感谢 [QRCoder](https://github.com/codebude/QRCoder)（MIT）、[WPF-UI](https://github.com/lepoco/wpfui)（MIT）与 [NAudio](https://github.com/naudio/NAudio)（MIT）。
- 虚拟麦克风生态配合 [VB-CABLE](https://www.vb-cable.com/)（Donationware，Copyright © Vincent Burel / VB-Audio Software）使用，谨此致谢。
