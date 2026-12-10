package com.luckyxrfu.phonebridge.service

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import com.luckyxrfu.phonebridge.state.BridgeStateStore

/**
 * Receives lightweight USB exclusive audio state updates sent by PhoneBridgePc over ADB
 * (`adb shell am broadcast -n com.luckyxrfu.phonebridge/.service.UsbAudioSyncReceiver ...`)
 * so the Android status-bar icon & UI immediately reflect PC-initiated scrcpy playback
 * even if the user only wants to listen to phone audio without starting the mic service.
 */
class UsbAudioSyncReceiver : BroadcastReceiver() {

    override fun onReceive(context: Context, intent: Intent?) {
        if (intent?.action != ACTION_USB_AUDIO_STATE) return

        val active = intent.getBooleanExtra(EXTRA_ACTIVE, false)
        val rawDetail = intent.getStringExtra(EXTRA_DETAIL) ?: ""
        val detail = if (rawDetail.isBlank() || rawDetail == "USB_48kHz_PCM") {
            "USB 独占 · 48kHz Raw PCM"
        } else {
            rawDetail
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

    companion object {
        const val ACTION_USB_AUDIO_STATE = "com.luckyxrfu.phonebridge.USB_AUDIO_STATE"
        const val EXTRA_ACTIVE = "active"
        const val EXTRA_DETAIL = "detail"
    }
}
