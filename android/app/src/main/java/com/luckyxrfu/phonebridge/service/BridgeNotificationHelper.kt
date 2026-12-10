package com.luckyxrfu.phonebridge.service

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.os.Build
import androidx.core.app.NotificationCompat
import com.luckyxrfu.phonebridge.MainActivity
import com.luckyxrfu.phonebridge.R
import com.luckyxrfu.phonebridge.state.BridgeStateStore
import com.luckyxrfu.phonebridge.state.BridgeUiState

/**
 * Centralized notification & top status-bar icon manager.
 * Uses a silent IMPORTANCE_DEFAULT channel (v2) so Android 8+ / ColorOS ALWAYS pins
 * the monochrome mode icon in the top-left status bar without sound or vibration.
 */
object BridgeNotificationHelper {

    const val CHANNEL_ID = "phone_bridge_status_channel_v2"
    const val NOTIFICATION_ID = 28860

    fun ensureChannel(context: Context) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val nm = context.getSystemService(NotificationManager::class.java) ?: return
            val channel = NotificationChannel(
                CHANNEL_ID,
                "手机互联运行状态（状态栏常驻图标）",
                NotificationManager.IMPORTANCE_DEFAULT
            ).apply {
                description = "在顶部状态栏常驻显示当前声音回传或麦克风桥接模式（静音无打扰）"
                setSound(null, null)
                enableVibration(false)
                enableLights(false)
                setShowBadge(false)
            }
            nm.createNotificationChannel(channel)
        }
    }

    fun buildNotification(context: Context, overrideText: String? = null): Notification {
        ensureChannel(context)
        val s = BridgeStateStore.current
        val audioActive = s.usbExclusiveAudioActive || s.playbackStreaming
        val micActive = s.isStreaming

        val smallIcon = when {
            audioActive && micActive -> R.drawable.ic_stat_phonebridge_both
            audioActive -> R.drawable.ic_stat_phonebridge_audio
            micActive -> R.drawable.ic_stat_phonebridge_mic
            else -> R.drawable.ic_stat_phonebridge
        }

        val title = when {
            audioActive && micActive -> "手机互联 · 手机麦 + 手机声运行中"
            s.usbExclusiveAudioActive -> "手机互联 · 手机声运行中（外放已静音）"
            s.playbackStreaming -> "手机互联 · 手机声运行中（App 内录）"
            micActive && s.phoneMuted -> "手机互联 · 手机麦已静音"
            micActive -> "手机互联 · 手机麦运行中"
            s.connectedChannels.size >= 2 -> "手机互联 · 双通道已连接"
            s.clientConnected -> "手机互联 · 已连接电脑待命"
            else -> "手机互联 · 后台待命"
        }

        val text = overrideText ?: buildDefaultBodyText(s)

        val openIntent = PendingIntent.getActivity(
            context,
            0,
            Intent(context, MainActivity::class.java).apply {
                flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_NEW_TASK
            },
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val builder = NotificationCompat.Builder(context, CHANNEL_ID)
            .setSmallIcon(smallIcon)
            .setContentTitle(title)
            .setContentText(text)
            .setStyle(NotificationCompat.BigTextStyle().bigText(text))
            .setCategory(NotificationCompat.CATEGORY_STATUS)
            .setPriority(NotificationCompat.PRIORITY_DEFAULT)
            .setSilent(true)
            .setOnlyAlertOnce(true)
            .setOngoing(true)
            .setShowWhen(false)
            .setContentIntent(openIntent)

        if (s.serviceRunning) {
            val muteIntent = PendingIntent.getService(
                context,
                1,
                Intent(context, BridgeForegroundService::class.java).apply {
                    action = BridgeForegroundService.ACTION_TOGGLE_MUTE
                },
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )
            val stopIntent = PendingIntent.getService(
                context,
                2,
                Intent(context, BridgeForegroundService::class.java).apply {
                    action = BridgeForegroundService.ACTION_STOP
                },
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )
            val muteLabel = if (s.phoneMuted) "恢复麦克风" else "静音麦克风"
            builder.addAction(0, muteLabel, muteIntent)
            builder.addAction(0, "停止服务", stopIntent)
        } else {
            builder.addAction(0, "打开控制面板", openIntent)
        }

        return builder.build()
    }

    fun updateOrCancelNotification(context: Context) {
        try {
            val nm = context.getSystemService(NotificationManager::class.java) ?: return
            val s = BridgeStateStore.current
            if (s.serviceRunning || s.usbExclusiveAudioActive) {
                nm.notify(NOTIFICATION_ID, buildNotification(context))
            } else {
                nm.cancel(NOTIFICATION_ID)
            }
        } catch (_: SecurityException) {
            // Notification permission may not be granted yet on Android 13+
        } catch (_: Exception) {
            // Ignore transient NotificationManager failures
        }
    }

    private fun buildDefaultBodyText(s: BridgeUiState): String {
        val audioActive = s.usbExclusiveAudioActive || s.playbackStreaming
        val micCh = s.micTransportLabel.ifBlank { s.clientLabel }
        val playCh = s.playbackTransportLabel.ifBlank { s.clientLabel }
        return when {
            audioActive && s.isStreaming -> {
                if (!s.usbExclusiveAudioActive &&
                    s.micTransportLabel.isNotBlank() &&
                    s.playbackTransportLabel.isNotBlank() &&
                    s.micTransportLabel != s.playbackTransportLabel
                ) {
                    "双通道并行 · 麦(${s.micTransportLabel}) + 声(${s.playbackTransportLabel})"
                } else {
                    val modeTag = if (s.usbExclusiveAudioActive) "USB 独占（外放静音）" else "App 内录"
                    val micSuffix = if (s.micTransportLabel.isNotBlank()) " [${s.micTransportLabel}]" else ""
                    "$modeTag + 麦克风 ${s.sampleRate}Hz$micSuffix · 电脑耳机实时混音中"
                }
            }
            s.usbExclusiveAudioActive -> {
                val detail = s.usbExclusiveDetail.ifBlank { "USB 独占模式 · 48kHz 立体声" }
                "$detail · 与电脑声音混音播放中（未占用麦克风）"
            }
            s.playbackStreaming ->
                "${s.playbackSampleRate / 1000}kHz 立体声传至电脑 ($playCh) · ${if (s.speakerMutedByBridge) "手机外放已静音" else "手机外放开启"}"
            s.isStreaming && s.phoneMuted ->
                "麦克风已静音 · $micCh"
            s.isStreaming ->
                "${s.sampleRate}Hz 低延迟虚拟麦 · $micCh"
            s.connectedChannels.size >= 2 ->
                "双通道已连接 (${s.clientLabel})，可按需开启手机麦与手机声"
            s.clientConnected ->
                "已连接 ${s.clientLabel}，可在电脑端随时开启声音或麦克风"
            else ->
                "等待电脑通过 USB / 局域网 / 蓝牙连接…"
        }
    }
}
