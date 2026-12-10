# 手机互联 · OpenPhoneLink

> **当前发布版本：v1.9.0** · Windows (.NET 8 WPF) + Android (Kotlin / Jetpack Compose) · **GPL-3.0**
>
> **OpenPhoneLink（手机互联）** 是一款免费开源的跨端手机与电脑硬件能力互联工具：将 Android 手机的 **麦克风（「手机麦」）** 与 **系统媒体音频（「手机声」）** 低延迟打通到 Windows 电脑，支持 **USB (ADB)**、**局域网 WiFi** 与 **蓝牙 Classic RFCOMM** 三模传输。
>
> *English Summary: **OpenPhoneLink** is an open-source (GPL-3.0) Windows + Android bridge that turns your Android phone into a low-latency virtual PC microphone ("Phone Mic") and forwards phone media audio to PC speakers ("Phone Audio") over USB ADB, LAN WiFi, or Bluetooth Classic RFCOMM.*

---

## 核心功能

- **「手机麦」→ 电脑虚拟麦克风**
  - 支持 **USB (ADB) / 局域网 WiFi / 蓝牙 RFCOMM** 三种传输模式，支持 16kHz / 44.1kHz / 48kHz、增益调节、噪声门、会议直通、耳返与一键静音。
  - **试音自动联动开麦**：点击「试音」时若尚未开启手机麦，会自动连接手机并开启手机麦（自动解除 PC 侧静音），录 3 秒 WAV 并立即通过选定耳机/音箱回放检验。
  - **防误切默认扬声器**：若 Windows 默认播放设备被意外切到 `CABLE Input`，主界面顶部会自动提醒并提供一键切回物理耳机/音箱按钮。
- **「手机声」→ 电脑耳机/音箱**
  - **USB 独占高清模式**：自动使用内置 `scrcpy`（Apache-2.0）音频直通，自动静音手机外放、免弹窗授权、低延迟零断流。
  - **无线模式（局域网 / 蓝牙）**：自动跟随切换为 App 系统内录，蓝牙模式下采用无状态 4:1 **IMA-ADPCM** 编码传输 **48kHz 立体声（384 kbps）**，可与「手机麦」同时工作。
  - 支持 PC 端 **混音 / 闪避 / 独享** 三种电脑声音混音模式。
- **有线一键转蓝牙**
  - 插着 USB 数据线点击「一键转蓝牙」，自动通过 ADB 读取手机蓝牙名称与 MAC、开启手机蓝牙、匹配或发起 Windows 配对并无缝切换为蓝牙无线连接（拔线不中断）。
  - 支持 WinRT + Win32 双通道已配对枚举、Cached SDP 快速连接与 Uncached 自动降级。
- **全局快捷键与托盘常驻**
  - `Ctrl+Alt+Q`：一键开会 / 开关「手机麦」
  - `Ctrl+Alt+S`：开关「手机声」
  - `Ctrl+Alt+P`：显示 / 隐藏主窗口并置顶唤醒
  - 支持关闭最小化到托盘、开机静默驻留托盘（`--tray`）、单实例静默唤醒。

---

## v1.9.0 下载与安装

### 1. Windows PC 端

1. 前往 [Releases](https://github.com/luckinov/open-phone-link/releases) 下载 `OpenPhoneLink-PC-v1.9.0-win-x64.zip`。
2. 确保系统已安装 [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)（Windows 10 / 11 x64）。
3. 解压压缩包后，双击 `启动手机互联.bat` 或 `PhoneBridgePc.exe` 运行。

> **说明**：为保持与历史版本的 100% 配置、开机自启和协议兼容，PC 端主程序文件名沿用 `PhoneBridgePc.exe`，界面与托盘已统一升级为 **手机互联 · OpenPhoneLink**。

### 2. 安装 VB-CABLE 虚拟声卡（使用「手机麦」必需）

「手机麦」需要将手机采集到的声音写入虚拟麦克风回路，请安装免费虚拟声卡 **VB-CABLE**：

1. 前往官网下载：[https://www.vb-cable.com/](https://www.vb-cable.com/)（Donationware，版权归 Vincent Burel / VB-Audio Software 所有；程序界面内亦提供一键直达官网的引导按钮）。
2. 解压后以管理员身份运行 `VBCABLE_Setup_x64.exe` 并点击 **Install Driver**，安装完成后按提示重启或在手机互联中点击「刷新声卡」。
3. 在手机互联 PC 端选择 `★ CABLE Input` 作为写入目标；在 **腾讯会议 / 微信 / OBS / Discord** 等软件中选择 **`CABLE Output`** 作为麦克风。
4. 若安装后电脑没声音（Windows 默认扬声器被改成了 `CABLE Input`），点击手机互联界面提示条中的 **「一键切回默认扬声器」** 即可恢复。

> **合规声明**：本仓库源码与 GitHub Release 发布包均**不内嵌** VB-CABLE 安装器，请务必从 VB-Audio 官网自行下载安装。

### 3. Android 手机端

- 支持 Android 7.0+（已在 ColorOS / OriginOS / Android 16 实测验证；「手机声」无线内录需 Android 10+）。
- 用 **Android Studio** 打开本仓库 `android/` 目录，连接手机点击 **Run** 即可构建并安装「手机互联」App。

---

## 仓库结构

```text
open-phone-link/
├── pc/         # Windows PC 端（C# / .NET 8 / WPF / WPF-UI / NAudio）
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

# 或发布运行目录
dotnet publish .\pc\PhoneBridgePc.csproj -c Release -r win-x64 --self-contained false -o .\pc\publish -p:UseAppHost=true
```

如需在本地开发目录中直接启用 USB 独占高清「手机声」，可将 [scrcpy](https://github.com/Genymobile/scrcpy) Windows 发布包解压至 `pc/tools/scrcpy/`。

### Android 端

使用 Android Studio 打开 `android/` 目录，等待 Gradle Sync 完成后点击 **Run**，或在终端执行 Gradle 构建任务生成 APK。

---

## 后续路线图（含 iOS 适配规划）

- **iOS 手机端适配规划**：
  - **「手机麦」跨端打通（高优先级）**：基于 Swift + `AVAudioEngine` / `AudioUnit` 采集 48kHz PCM 音频，复用现有 `PB` 帧协议，通过 **局域网 WiFi（Bonjour / UDP 发现）** 与 **USB（usbmuxd 端口转发）** 直连 Windows 端 OpenPhoneLink，实现 iPhone 变身电脑无线/有线麦克风。
  - **「手机声」方向探索**：受 iOS 沙盒限制（无类 Android `REMOTE_SUBMIX` 全局免授权内录接口），后续计划评估 **Broadcast Upload Extension（ReplayKit）** 转发方案或结合轻量 AirPlay 音频接收方案，并在 PC 端与现有混音/闪避能力统一整合。
- **更多硬件能力扩展**：预留协议帧已规划相机视频流（手机摄像头）、剪贴板与通知互联等模块。

---

## 开源协议与第三方致谢

- 本项目全部源码基于 **GNU General Public License v3.0 (GPL-3.0)** 开源协议发布，详见 [`LICENSE`](./LICENSE)。
- 感谢 [scrcpy](https://github.com/Genymobile/scrcpy)（Apache License 2.0，Copyright © Genymobile）为 USB 独占高清音频直通与 ADB 能力提供支持；Windows 发布包在 `tools\scrcpy\` 中附带其原版组件与 `LICENSE.txt`。
- 虚拟麦克风生态配合 [VB-CABLE](https://www.vb-cable.com/)（Donationware，Copyright © Vincent Burel / VB-Audio Software）使用，谨此致谢。
