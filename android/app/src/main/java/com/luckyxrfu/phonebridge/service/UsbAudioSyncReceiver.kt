package com.luckyxrfu.phonebridge.service

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.os.BatteryManager
import android.os.Build
import com.luckyxrfu.phonebridge.state.BridgeStateStore

/**
 * Receives lightweight USB exclusive audio state updates sent by PhoneBridgePc over ADB
 * (`adb shell am broadcast -n com.luckyxrfu.phonebridge/.service.UsbAudioSyncReceiver ...`)
 * so the Android status-bar icon & UI immediately reflect PC-initiated scrcpy playback
 * even if the user only wants to listen to phone audio without starting the mic service.
 *
 * Also maintains a dynamic application-scoped USB disconnect watcher (required on Android 8+
 * because implicit USB/power disconnect broadcasts are not delivered to manifest receivers)
 * so unplugging the USB cable immediately exits USB exclusive mode without needing to kill the app.
 */
class UsbAudioSyncReceiver : BroadcastReceiver() {

    override fun onReceive(context: Context, intent: Intent?) {
        when (intent?.action) {
            ACTION_USB_AUDIO_STATE -> {
                val active = intent.getBooleanExtra(EXTRA_ACTIVE, false)
                val rawDetail = intent.getStringExtra(EXTRA_DETAIL) ?: ""
                val detail = if (rawDetail.isBlank() || rawDetail == "USB_48kHz_PCM") {
                    "USB 独占 · 48kHz Raw PCM"
                } else {
                    rawDetail
                }

                if (active) {
                    ensureUsbDisconnectWatcherRegistered(context.applicationContext)
                }

                BridgeStateStore.update {
                    it.copy(
                        usbExclusiveAudioActive = active,
                        usbExclusiveDetail = if (active) detail else "",
                        statusMessage = when {
                            active && it.isStreaming -> "手机麦 + 手机声同时运行中（USB 独占）"
                            active -> "手机声运行中（USB 独占 · 手机外放已静音）"
                            it.isStreaming -> "手机麦运行中 · ${it.sampleRate}Hz (${it.clientLabel})"
                            it.clientConnected -> "已连接电脑 · ${it.clientLabel}"
                            it.serviceRunning -> "服务运行中，等待电脑连接"
                            else -> "手机互联待命，插线后可在电脑一键开启"
                        }
                    )
                }

                BridgeNotificationHelper.updateOrCancelNotification(context)
            }

            ACTION_USB_STATE -> {
                val connected = intent.getBooleanExtra(EXTRA_USB_CONNECTED, true)
                if (!connected && BridgeStateStore.current.usbExclusiveAudioActive) {
                    clearUsbExclusiveState(context, "USB 数据线已断开，已自动退出 USB 独占模式")
                }
            }

            Intent.ACTION_POWER_DISCONNECTED -> {
                if (BridgeStateStore.current.usbExclusiveAudioActive && !isUsbDataConnected(context)) {
                    clearUsbExclusiveState(context, "USB 已断开，已自动退出 USB 独占模式")
                }
            }
        }
    }

    companion object {
        const val ACTION_USB_AUDIO_STATE = "com.luckyxrfu.phonebridge.USB_AUDIO_STATE"
        const val ACTION_USB_STATE = "android.hardware.usb.action.USB_STATE"
        const val EXTRA_USB_CONNECTED = "connected"
        const val EXTRA_ACTIVE = "active"
        const val EXTRA_DETAIL = "detail"

        private val watcherLock = Any()

        @Volatile
        private var disconnectWatcher: BroadcastReceiver? = null

        fun ensureUsbDisconnectWatcherRegistered(appContext: Context) {
            synchronized(watcherLock) {
                if (disconnectWatcher != null) return
                val receiver = object : BroadcastReceiver() {
                    override fun onReceive(ctx: Context, intent: Intent?) {
                        if (!BridgeStateStore.current.usbExclusiveAudioActive) return
                        when (intent?.action) {
                            ACTION_USB_STATE -> {
                                val connected = intent.getBooleanExtra(EXTRA_USB_CONNECTED, true)
                                if (!connected) {
                                    clearUsbExclusiveState(ctx, "USB 数据线已断开，已自动退出 USB 独占模式")
                                }
                            }
                            Intent.ACTION_POWER_DISCONNECTED -> {
                                if (!isUsbDataConnected(ctx)) {
                                    clearUsbExclusiveState(ctx, "USB 已断开，已自动退出 USB 独占模式")
                                }
                            }
                        }
                    }
                }
                val filter = IntentFilter().apply {
                    addAction(ACTION_USB_STATE)
                    addAction(Intent.ACTION_POWER_DISCONNECTED)
                }
                try {
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                        appContext.registerReceiver(receiver, filter, Context.RECEIVER_EXPORTED)
                    } else {
                        @Suppress("UnspecifiedRegisterReceiverFlag")
                        appContext.registerReceiver(receiver, filter)
                    }
                    disconnectWatcher = receiver
                } catch (_: Exception) {
                    // Ignore registration issues on restricted OEM ROMs; onResume & manual exit still protect user
                }
            }
        }

        fun isUsbDataConnected(context: Context): Boolean {
            try {
                val usbSticky = context.registerReceiver(null, IntentFilter(ACTION_USB_STATE))
                if (usbSticky != null && usbSticky.hasExtra(EXTRA_USB_CONNECTED)) {
                    return usbSticky.getBooleanExtra(EXTRA_USB_CONNECTED, false)
                }
            } catch (_: Exception) {
                // Fall back to battery plugged state
            }
            try {
                val batt = context.registerReceiver(null, IntentFilter(Intent.ACTION_BATTERY_CHANGED))
                if (batt != null) {
                    val plugged = batt.getIntExtra(BatteryManager.EXTRA_PLUGGED, 0)
                    return plugged == BatteryManager.BATTERY_PLUGGED_USB
                }
            } catch (_: Exception) {
                // Assume disconnected if unreadable
            }
            return false
        }

        fun verifyUsbExclusiveStillValid(context: Context): Boolean {
            if (!BridgeStateStore.current.usbExclusiveAudioActive) return false
            if (!isUsbDataConnected(context)) {
                clearUsbExclusiveState(context, "检测到 USB 已断开，已自动退出 USB 独占模式")
                return false
            }
            return true
        }

        fun clearUsbExclusiveState(context: Context, reason: String? = null) {
            if (!BridgeStateStore.current.usbExclusiveAudioActive) return
            BridgeStateStore.update {
                it.copy(
                    usbExclusiveAudioActive = false,
                    usbExclusiveDetail = "",
                    statusMessage = when {
                        it.playbackStreaming && it.isStreaming -> "手机麦 + 手机声运行中 (${it.clientLabel})"
                        it.playbackStreaming -> "手机声运行中 · ${it.playbackSampleRate / 1000}kHz 立体声 (${it.playbackTransportLabel.ifBlank { it.clientLabel }})"
                        it.isStreaming -> "手机麦运行中 · ${it.sampleRate}Hz (${it.micTransportLabel.ifBlank { it.clientLabel }})"
                        !reason.isNullOrBlank() -> reason
                        it.clientConnected -> "已连接电脑 · ${it.clientLabel}"
                        it.serviceRunning -> "服务运行中，等待电脑连接"
                        else -> "手机互联待命，插线或打开蓝牙后可在电脑一键开启"
                    }
                )
            }
            BridgeNotificationHelper.updateOrCancelNotification(context)
        }
    }
}
