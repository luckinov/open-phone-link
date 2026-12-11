package com.luckyxrfu.phonebridge.ui

import android.widget.Toast
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.luckyxrfu.phonebridge.R
import com.luckyxrfu.phonebridge.protocol.BridgeConstants
import com.luckyxrfu.phonebridge.state.BridgeUiState

@Composable
fun PhoneBridgeScreen(
    state: BridgeUiState,
    hasMicPermission: Boolean,
    hasNotificationPermission: Boolean,
    onRequestPermissions: () -> Unit,
    onToggleService: () -> Unit,
    onToggleMute: () -> Unit,
    onUpdateEffects: (ns: Boolean, aec: Boolean, agc: Boolean) -> Unit,
    onAuthorizePlayback: () -> Unit,
    onStopPlayback: () -> Unit,
    onExitUsbExclusive: () -> Unit,
    onToggleAutoMuteSpeaker: (Boolean) -> Unit
) {
    val cs = MaterialTheme.colorScheme
    val clipboard = LocalClipboardManager.current
    val context = LocalContext.current

    val audioActive = state.usbExclusiveAudioActive || state.playbackStreaming
    val micActive = state.isStreaming
    val hasMultipleChannels = state.connectedChannels.size >= 2
    val hasDistinctDualActive = state.playbackStreaming && micActive &&
        state.micTransportLabel.isNotBlank() &&
        state.playbackTransportLabel.isNotBlank() &&
        state.micTransportLabel != state.playbackTransportLabel

    val connectionPillText = when {
        state.usbExclusiveAudioActive && micActive && state.micTransportLabel.startsWith("蓝牙") -> "蓝牙麦 + USB声"
        state.usbExclusiveAudioActive && micActive -> "USB 双通道"
        state.usbExclusiveAudioActive -> "USB 独占播音"
        hasMultipleChannels -> "双通道 (${state.connectedChannels.size}路)"
        state.clientConnected -> state.clientLabel.ifBlank { "已连接电脑" }
        state.serviceRunning -> "等待电脑连接"
        else -> "未启动"
    }

    val connectionDotColor = when {
        audioActive || (micActive && !state.phoneMuted) -> cs.secondary
        micActive && state.phoneMuted -> cs.tertiary
        state.clientConnected -> cs.primary
        state.serviceRunning -> cs.tertiary
        else -> cs.onSurfaceVariant.copy(alpha = 0.5f)
    }

    val activeModeSubtitle = when {
        hasDistinctDualActive ->
            "双通道并行 · 麦(${shortTransportName(state.micTransportLabel)}) + 声(${shortTransportName(state.playbackTransportLabel)})"
        audioActive && micActive -> "手机麦 + 手机声双开"
        state.usbExclusiveAudioActive -> "手机声运行中（外放已静音）"
        state.playbackStreaming -> "手机声运行中（App 内录）"
        micActive && state.phoneMuted -> "手机麦已静音（通道保持）"
        micActive -> "手机麦运行中 → 电脑虚拟麦"
        hasMultipleChannels -> "双通道已连接 · ${state.clientLabel}"
        state.clientConnected -> "已连接电脑 · 按需开启能力"
        state.serviceRunning -> "后台监听 USB / 局域网 / 蓝牙"
        else -> "手机互联 · 手机麦 & 手机声"
    }

    Column(
        modifier = Modifier
            .fillMaxSize()
            .background(cs.background)
            .statusBarsPadding()
            .navigationBarsPadding()
            .verticalScroll(rememberScrollState())
            .padding(horizontal = 16.dp, vertical = 14.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp)
    ) {
        // 1. Header + Live Connection Capsule
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.SpaceBetween
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Row(verticalAlignment = Alignment.Bottom) {
                    Text(
                        text = "手机互联",
                        fontSize = 23.sp,
                        fontWeight = FontWeight.Bold,
                        color = cs.onBackground
                    )
                    Spacer(Modifier.width(6.dp))
                    Text(
                        text = "OpenPhoneLink v2.0",
                        fontSize = 12.sp,
                        fontWeight = FontWeight.Medium,
                        color = cs.onSurfaceVariant,
                        modifier = Modifier.padding(bottom = 3.dp)
                    )
                }
                Text(
                    text = activeModeSubtitle,
                    fontSize = 12.5.sp,
                    color = cs.onSurfaceVariant,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
            }
            Spacer(Modifier.width(8.dp))
            Row(
                modifier = Modifier
                    .clip(RoundedCornerShape(999.dp))
                    .background(cs.surface)
                    .border(1.dp, cs.outline, RoundedCornerShape(999.dp))
                    .padding(horizontal = 11.dp, vertical = 6.dp),
                verticalAlignment = Alignment.CenterVertically
            ) {
                Box(
                    modifier = Modifier
                        .size(8.dp)
                        .clip(CircleShape)
                        .background(connectionDotColor)
                )
                Spacer(Modifier.width(6.dp))
                Text(
                    text = connectionPillText,
                    fontSize = 11.5.sp,
                    fontWeight = FontWeight.SemiBold,
                    color = cs.onSurface,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
            }
        }

        // 2. Permission Banner (Mic or Notification for status-bar icon)
        if (!hasMicPermission || !hasNotificationPermission) {
            Surface(
                color = cs.tertiaryContainer,
                shape = RoundedCornerShape(16.dp),
                modifier = Modifier
                    .fillMaxWidth()
                    .border(1.dp, cs.tertiary.copy(alpha = 0.45f), RoundedCornerShape(16.dp))
            ) {
                Row(
                    modifier = Modifier.padding(14.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.SpaceBetween
                ) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text(
                            text = if (!hasMicPermission) "需要麦克风与通知权限" else "需要通知权限以显示状态栏图标",
                            fontSize = 13.5.sp,
                            fontWeight = FontWeight.SemiBold,
                            color = cs.onTertiaryContainer
                        )
                        Spacer(Modifier.height(2.dp))
                        Text(
                            text = "授权后即可采集麦克风，并在手机顶部状态栏常驻显示当前桥接图标。",
                            fontSize = 11.5.sp,
                            color = cs.onTertiaryContainer.copy(alpha = 0.85f)
                        )
                    }
                    Spacer(Modifier.width(10.dp))
                    Button(
                        onClick = onRequestPermissions,
                        shape = RoundedCornerShape(10.dp),
                        colors = ButtonDefaults.buttonColors(containerColor = cs.tertiary)
                    ) {
                        Text("去授权", fontSize = 12.sp, fontWeight = FontWeight.Bold, color = Color.White)
                    }
                }
            }
        }

        // 3. ColorOS Control Center 2x2 Quick Action Tiles
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(10.dp)
        ) {
            ControlTile(
                modifier = Modifier.weight(1f),
                iconRes = R.drawable.ic_stat_phonebridge_audio,
                title = "手机声",
                subtitle = when {
                    state.usbExclusiveAudioActive -> "USB 独占 · 点此退出/切换"
                    state.playbackStreaming -> {
                        val ch = shortTransportName(state.playbackTransportLabel)
                        val prefix = if (ch.isNotBlank()) "$ch · " else ""
                        "${prefix}${state.playbackSampleRate / 1000}kHz · 点击停止"
                    }
                    state.playbackAuthorized -> "已授权 · 等电脑开启"
                    else -> "点此授权播到电脑"
                },
                badge = when {
                    audioActive -> "开启中"
                    state.playbackAuthorized -> "已授权"
                    else -> "已关闭"
                },
                active = audioActive,
                activeColor = cs.primary,
                onClick = {
                    when {
                        state.usbExclusiveAudioActive -> {
                            onExitUsbExclusive()
                            Toast.makeText(context, "已退出 USB 独占状态，可随时切换蓝牙/WiFi 或重新授权", Toast.LENGTH_SHORT).show()
                        }
                        state.playbackStreaming -> {
                            onStopPlayback()
                        }
                        else -> {
                            onAuthorizePlayback()
                        }
                    }
                }
            )

            ControlTile(
                modifier = Modifier.weight(1f),
                iconRes = R.drawable.ic_stat_phonebridge_mic,
                title = "手机麦",
                subtitle = when {
                    micActive && state.phoneMuted -> "已静音 · 点击恢复"
                    micActive -> {
                        val ch = shortTransportName(state.micTransportLabel)
                        val prefix = if (ch.isNotBlank()) "$ch · " else ""
                        "${prefix}${state.sampleRate / 1000}kHz · 传输中"
                    }
                    state.clientConnected -> "未占用 · 电脑端开启"
                    else -> "待机 · 未启动"
                },
                badge = when {
                    micActive && state.phoneMuted -> "已静音"
                    micActive -> "采集中"
                    else -> "待机"
                },
                active = micActive,
                activeColor = if (state.phoneMuted) cs.tertiary else cs.secondary,
                onClick = {
                    if (state.serviceRunning) onToggleMute() else onToggleService()
                }
            )
        }

        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(10.dp)
        ) {
            ControlTile(
                modifier = Modifier.weight(1f),
                iconRes = R.drawable.ic_stat_phonebridge_mic,
                title = if (state.phoneMuted) "取消麦克风静音" else "桌面一键静音",
                subtitle = if (state.phoneMuted) "当前发送静音帧" else "开会随时一键闭麦",
                badge = if (state.phoneMuted) "静音中" else "正常",
                active = state.phoneMuted,
                activeColor = cs.tertiary,
                enabled = state.serviceRunning,
                onClick = onToggleMute
            )

            ControlTile(
                modifier = Modifier.weight(1f),
                iconRes = R.drawable.ic_stat_phonebridge_both,
                title = if (state.serviceRunning) "停止后台服务" else "启动手机互联",
                subtitle = if (state.serviceRunning) "TCP 28860 + 蓝牙监听" else "启动后支持电脑连接",
                badge = if (state.serviceRunning) "运行中" else "已停用",
                active = state.serviceRunning,
                activeColor = Color(0xFF0284C7),
                onClick = onToggleService
            )
        }

        // 4. Live Audio Telemetry & Signal Card (Information-Rich!)
        SectionCard(title = "实时状态与音频遥测") {
            Text(
                text = state.statusMessage,
                fontSize = 12.5.sp,
                color = cs.onSurfaceVariant,
                lineHeight = 18.sp
            )

            Spacer(Modifier.height(10.dp))

            // Mic VU Level Meter
            val levelNorm = ((state.rmsDb + 60f) / 60f).coerceIn(0f, 1f)
            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = "手机麦电平",
                    fontSize = 11.5.sp,
                    color = cs.onSurfaceVariant
                )
                Spacer(Modifier.width(10.dp))
                Box(
                    modifier = Modifier
                        .weight(1f)
                        .height(10.dp)
                        .clip(RoundedCornerShape(5.dp))
                        .background(cs.surfaceVariant)
                ) {
                    Box(
                        modifier = Modifier
                            .fillMaxHeight()
                            .fillMaxWidth(levelNorm)
                            .clip(RoundedCornerShape(5.dp))
                            .background(
                                Brush.horizontalGradient(
                                    listOf(cs.secondary, Color(0xFF34D399), cs.tertiary, cs.error)
                                )
                            )
                    )
                }
                Spacer(Modifier.width(10.dp))
                Text(
                    text = if (!micActive) "关闭" else if (state.rmsDb <= -59.5f) "-∞ dB" else "${state.rmsDb.toInt()} dB",
                    fontFamily = FontFamily.Monospace,
                    fontSize = 11.5.sp,
                    fontWeight = FontWeight.SemiBold,
                    color = if (micActive) cs.onSurface else cs.onSurfaceVariant
                )
            }

            Spacer(Modifier.height(8.dp))

            // Phone Playback Audio VU Level Meter
            val playbackNorm = when {
                state.usbExclusiveAudioActive -> 1f
                state.playbackStreaming -> ((state.playbackRmsDb + 60f) / 60f).coerceIn(0.06f, 1f)
                else -> 0f
            }
            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    text = "手机声电平",
                    fontSize = 11.5.sp,
                    color = cs.onSurfaceVariant
                )
                Spacer(Modifier.width(10.dp))
                Box(
                    modifier = Modifier
                        .weight(1f)
                        .height(10.dp)
                        .clip(RoundedCornerShape(5.dp))
                        .background(cs.surfaceVariant)
                ) {
                    Box(
                        modifier = Modifier
                            .fillMaxHeight()
                            .fillMaxWidth(playbackNorm)
                            .clip(RoundedCornerShape(5.dp))
                            .background(
                                Brush.horizontalGradient(
                                    listOf(Color(0xFF38BDF8), cs.primary, Color(0xFF818CF8))
                                )
                            )
                    )
                }
                Spacer(Modifier.width(10.dp))
                Text(
                    text = when {
                        state.usbExclusiveAudioActive -> "USB直通"
                        !state.playbackStreaming -> "关闭"
                        state.playbackRmsDb <= -59.5f -> "静音"
                        else -> "${state.playbackRmsDb.toInt()} dB"
                    },
                    fontFamily = FontFamily.Monospace,
                    fontSize = 11.5.sp,
                    fontWeight = FontWeight.SemiBold,
                    color = if (audioActive) cs.primary else cs.onSurfaceVariant
                )
            }

            Spacer(Modifier.height(12.dp))

            // 2x2 Real-Time Telemetry Chips
            val sourceLabel = when (state.audioSource) {
                "voice_communication" -> "通话降噪"
                "voice_recognition" -> "语音识别"
                "unprocessed" -> "原始 RAW"
                else -> "标准 MIC"
            }
            val speakerStateLabel = when {
                state.usbExclusiveAudioActive -> "已静音 (USB独占)"
                state.playbackStreaming && state.speakerMutedByBridge -> "已静音 (无线内录)"
                state.playbackStreaming -> "同步外放中"
                else -> "正常外放"
            }
            val rateTelemetryLabel = when {
                state.playbackStreaming && !micActive -> "声 ${state.playbackSampleRate / 1000}kHz · ${state.playbackFrameMs}ms"
                state.playbackStreaming && micActive -> "麦${state.sampleRate / 1000}k · 声${state.playbackSampleRate / 1000}k"
                state.usbExclusiveAudioActive && !micActive -> "USB 48kHz Raw"
                else -> "${state.sampleRate}Hz · ${state.frameMs}ms"
            }
            val framesLabel = when {
                state.usbExclusiveAudioActive && !micActive -> "USB Raw PCM 直通"
                else -> "麦 ${state.micFramesSent} · 声 ${state.playbackFramesSent}"
            }

            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                TelemetryChip(
                    modifier = Modifier.weight(1f),
                    label = "采样率 / 分片",
                    value = rateTelemetryLabel
                )
                TelemetryChip(
                    modifier = Modifier.weight(1f),
                    label = "手机扬声器",
                    value = speakerStateLabel
                )
            }
            Spacer(Modifier.height(8.dp))
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                TelemetryChip(
                    modifier = Modifier.weight(1f),
                    label = "麦克风音源",
                    value = sourceLabel
                )
                TelemetryChip(
                    modifier = Modifier.weight(1f),
                    label = "传输帧数",
                    value = framesLabel
                )
            }

            Spacer(Modifier.height(10.dp))
            HorizontalDivider(color = cs.outline.copy(alpha = 0.6f))
            Spacer(Modifier.height(8.dp))

            val statusBarIconLabel = when {
                audioActive && micActive -> "双通道图标已常驻（声音+麦）"
                audioActive -> "耳机图标已常驻（声音回传中）"
                micActive -> "麦克风图标已常驻（采集中）"
                state.serviceRunning -> "待机图标已常驻（等待连接）"
                else -> "未启动（开启任意模式自动常驻）"
            }
            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.SpaceBetween
            ) {
                Text(
                    text = "顶部状态栏图标",
                    fontSize = 12.sp,
                    color = cs.onSurfaceVariant
                )
                Text(
                    text = statusBarIconLabel,
                    fontSize = 12.sp,
                    fontWeight = FontWeight.Medium,
                    color = if (audioActive || micActive || state.serviceRunning) cs.primary else cs.onSurfaceVariant
                )
            }
        }

        // 5. Three-Channel Connection Card (USB + WiFi LAN + Bluetooth RFCOMM)
        SectionCard(title = "连接通道与网络信息") {
            val usbConnected = state.connectedChannels.any { it.startsWith("USB") } ||
                (state.clientConnected && state.clientLabel.contains("USB"))
            val wifiConnectedChannel = state.connectedChannels.firstOrNull { it.startsWith("局域网") }
            val btConnected = state.connectedChannels.any { it.startsWith("蓝牙") } ||
                (state.clientConnected && state.clientLabel.contains("蓝牙"))

            val usbUsage = channelUsageSuffix(state, "USB")
            val usbStatus = when {
                state.usbExclusiveAudioActive -> state.usbExclusiveDetail.ifBlank { "USB 独占播音中" }
                usbConnected -> "USB 隧道已连接$usbUsage"
                else -> "监听 TCP ${BridgeConstants.DEFAULT_TCP_PORT}"
            }
            ChannelInfoRow(
                label = "USB 有线 (ADB)",
                value = usbStatus,
                highlight = state.usbExclusiveAudioActive || usbConnected
            )

            HorizontalDivider(
                modifier = Modifier.padding(vertical = 8.dp),
                color = cs.outline.copy(alpha = 0.6f)
            )

            val firstIp = state.lanIps.firstOrNull()
            val wifiUsage = channelUsageSuffix(state, "局域网")
            val ipText = when {
                wifiConnectedChannel != null -> "$wifiConnectedChannel 已连接$wifiUsage"
                firstIp != null -> "$firstIp:${BridgeConstants.DEFAULT_TCP_PORT}"
                else -> "未连接 WiFi"
            }
            Row(
                modifier = Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.SpaceBetween
            ) {
                Column(modifier = Modifier.weight(1f)) {
                    Text(
                        text = "局域网直连 (WiFi)",
                        fontSize = 12.5.sp,
                        fontWeight = FontWeight.Medium,
                        color = cs.onSurface
                    )
                    Text(
                        text = ipText,
                        fontFamily = FontFamily.Monospace,
                        fontSize = 12.sp,
                        color = if (wifiConnectedChannel != null) cs.secondary else if (firstIp != null) cs.primary else cs.onSurfaceVariant
                    )
                }
                if (firstIp != null) {
                    Box(
                        modifier = Modifier
                            .clip(RoundedCornerShape(8.dp))
                            .background(cs.primaryContainer)
                            .clickable {
                                clipboard.setText(AnnotatedString(firstIp))
                                Toast.makeText(context, "已复制 IP：$firstIp", Toast.LENGTH_SHORT).show()
                            }
                            .padding(horizontal = 10.dp, vertical = 5.dp)
                    ) {
                        Text(
                            text = "复制 IP",
                            fontSize = 11.5.sp,
                            fontWeight = FontWeight.SemiBold,
                            color = cs.onPrimaryContainer
                        )
                    }
                }
            }

            HorizontalDivider(
                modifier = Modifier.padding(vertical = 8.dp),
                color = cs.outline.copy(alpha = 0.6f)
            )

            val btUsage = channelUsageSuffix(state, "蓝牙")
            ChannelInfoRow(
                label = "蓝牙无线 (RFCOMM)",
                value = when {
                    btConnected -> "蓝牙已连接$btUsage"
                    state.bluetoothReady -> "已就绪（不受网段限制）"
                    else -> "未启动或未授予蓝牙权限"
                },
                highlight = btConnected || state.bluetoothReady
            )
        }

        // 6. Audio Enhancement & Playback Settings Card
        SectionCard(title = "音频增强与内录设置") {
            SettingSwitchRow(
                title = "硬件降噪 (Noise Suppressor)",
                subtitle = "压制环境风扇、键盘与空调底噪",
                checked = state.enableNs,
                onCheckedChange = { onUpdateEffects(it, state.enableAec, state.enableAgc) }
            )
            HorizontalDivider(color = cs.outline.copy(alpha = 0.5f))
            SettingSwitchRow(
                title = "回声消除 (AEC)",
                subtitle = "台式机外放音箱时防止回声串麦",
                checked = state.enableAec,
                onCheckedChange = { onUpdateEffects(state.enableNs, it, state.enableAgc) }
            )
            HorizontalDivider(color = cs.outline.copy(alpha = 0.5f))
            SettingSwitchRow(
                title = "自动增益 (AGC)",
                subtitle = "自动平衡远近音量（安静环境建议关闭）",
                checked = state.enableAgc,
                onCheckedChange = { onUpdateEffects(state.enableNs, state.enableAec, it) }
            )
            HorizontalDivider(color = cs.outline.copy(alpha = 0.5f))
            SettingSwitchRow(
                title = "App 内录时自动静音手机外放",
                subtitle = "仅用于无线/App 内录模式（USB 独占模式由系统自动静音）",
                checked = state.autoMuteSpeaker,
                onCheckedChange = onToggleAutoMuteSpeaker
            )
            Spacer(Modifier.height(6.dp))
            Box(
                modifier = Modifier
                    .fillMaxWidth()
                    .clip(RoundedCornerShape(12.dp))
                    .background(cs.surfaceVariant)
                    .clickable(onClick = onAuthorizePlayback)
                    .padding(horizontal = 12.dp, vertical = 10.dp),
                contentAlignment = Alignment.Center
            ) {
                Text(
                    text = if (state.playbackAuthorized) "✓ App 内录已授权（点此重新授权）" else "授权 App 系统声音内录（无线模式备用）",
                    fontSize = 12.5.sp,
                    fontWeight = FontWeight.SemiBold,
                    color = cs.onSurface
                )
            }
        }
    }
}

@Composable
private fun ControlTile(
    modifier: Modifier = Modifier,
    iconRes: Int,
    title: String,
    subtitle: String,
    badge: String,
    active: Boolean,
    activeColor: Color,
    enabled: Boolean = true,
    onClick: () -> Unit
) {
    val cs = MaterialTheme.colorScheme
    val containerColor = if (active) activeColor else cs.surface
    val borderColor = if (active) activeColor else cs.outline
    val contentColor = if (active) Color.White else cs.onSurface
    val subColor = if (active) Color.White.copy(alpha = 0.86f) else cs.onSurfaceVariant
    val alpha = if (enabled) 1f else 0.55f

    Column(
        modifier = modifier
            .clip(RoundedCornerShape(18.dp))
            .background(containerColor.copy(alpha = alpha))
            .border(1.dp, borderColor.copy(alpha = alpha), RoundedCornerShape(18.dp))
            .clickable(enabled = enabled, onClick = onClick)
            .padding(14.dp),
        verticalArrangement = Arrangement.spacedBy(10.dp)
    ) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.SpaceBetween
        ) {
            Box(
                modifier = Modifier
                    .size(34.dp)
                    .clip(CircleShape)
                    .background(if (active) Color.White.copy(alpha = 0.20f) else cs.surfaceVariant),
                contentAlignment = Alignment.Center
            ) {
                Icon(
                    painter = painterResource(id = iconRes),
                    contentDescription = title,
                    tint = if (active) Color.White else cs.primary,
                    modifier = Modifier.size(19.dp)
                )
            }
            Box(
                modifier = Modifier
                    .clip(RoundedCornerShape(999.dp))
                    .background(if (active) Color.White.copy(alpha = 0.22f) else cs.surfaceVariant)
                    .padding(horizontal = 8.dp, vertical = 3.dp)
            ) {
                Text(
                    text = badge,
                    fontSize = 10.5.sp,
                    fontWeight = FontWeight.SemiBold,
                    color = if (active) Color.White else cs.onSurfaceVariant
                )
            }
        }
        Column(verticalArrangement = Arrangement.spacedBy(2.dp)) {
            Text(
                text = title,
                fontSize = 14.sp,
                fontWeight = FontWeight.Bold,
                color = contentColor,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
            Text(
                text = subtitle,
                fontSize = 11.sp,
                color = subColor,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
        }
    }
}

@Composable
private fun SectionCard(
    title: String,
    content: @Composable () -> Unit
) {
    val cs = MaterialTheme.colorScheme
    Column(
        modifier = Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(18.dp))
            .background(cs.surface)
            .border(1.dp, cs.outline, RoundedCornerShape(18.dp))
            .padding(14.dp)
    ) {
        Text(
            text = title,
            fontSize = 13.5.sp,
            fontWeight = FontWeight.Bold,
            color = cs.onSurface
        )
        Spacer(Modifier.height(10.dp))
        content()
    }
}

@Composable
private fun TelemetryChip(
    modifier: Modifier = Modifier,
    label: String,
    value: String
) {
    val cs = MaterialTheme.colorScheme
    Column(
        modifier = modifier
            .clip(RoundedCornerShape(12.dp))
            .background(cs.surfaceVariant.copy(alpha = 0.65f))
            .padding(horizontal = 10.dp, vertical = 8.dp),
        verticalArrangement = Arrangement.spacedBy(2.dp)
    ) {
        Text(
            text = label,
            fontSize = 10.5.sp,
            color = cs.onSurfaceVariant
        )
        Text(
            text = value,
            fontSize = 12.sp,
            fontWeight = FontWeight.SemiBold,
            color = cs.onSurface,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis
        )
    }
}

@Composable
private fun ChannelInfoRow(
    label: String,
    value: String,
    highlight: Boolean
) {
    val cs = MaterialTheme.colorScheme
    Row(
        modifier = Modifier.fillMaxWidth(),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.SpaceBetween
    ) {
        Text(
            text = label,
            fontSize = 12.5.sp,
            fontWeight = FontWeight.Medium,
            color = cs.onSurface
        )
        Text(
            text = value,
            fontSize = 12.sp,
            fontWeight = if (highlight) FontWeight.SemiBold else FontWeight.Normal,
            color = if (highlight) cs.secondary else cs.onSurfaceVariant
        )
    }
}

@Composable
private fun SettingSwitchRow(
    title: String,
    subtitle: String,
    checked: Boolean,
    onCheckedChange: (Boolean) -> Unit
) {
    val cs = MaterialTheme.colorScheme
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .padding(vertical = 8.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.SpaceBetween
    ) {
        Column(modifier = Modifier.weight(1f).padding(end = 10.dp)) {
            Text(text = title, fontSize = 13.sp, fontWeight = FontWeight.Medium, color = cs.onSurface)
            Text(text = subtitle, fontSize = 11.sp, color = cs.onSurfaceVariant)
        }
        Switch(checked = checked, onCheckedChange = onCheckedChange)
    }
}

private fun shortTransportName(label: String): String = when {
    label.startsWith("蓝牙") -> "蓝牙"
    label.startsWith("USB") -> "USB"
    label.startsWith("局域网") -> "局域网"
    else -> label
}

private fun channelUsageSuffix(state: BridgeUiState, prefix: String): String {
    val micOn = state.isStreaming && state.micTransportLabel.startsWith(prefix)
    val playOn = state.playbackStreaming && state.playbackTransportLabel.startsWith(prefix)
    return when {
        micOn && playOn -> "（麦+声）"
        micOn -> "（手机麦）"
        playOn -> "（手机声）"
        else -> ""
    }
}
