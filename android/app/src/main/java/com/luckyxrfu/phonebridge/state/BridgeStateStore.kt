package com.luckyxrfu.phonebridge.state

import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update

data class BridgeUiState(
    val serviceRunning: Boolean = false,
    val clientConnected: Boolean = false,
    val clientLabel: String = "",
    val connectedChannels: List<String> = emptyList(),
    val micTransportLabel: String = "",
    val playbackTransportLabel: String = "",
    val isStreaming: Boolean = false,
    val phoneMuted: Boolean = false,
    val sampleRate: Int = 48000,
    val frameMs: Int = 10,
    val audioSource: String = "mic",
    val enableNs: Boolean = false,
    val enableAec: Boolean = false,
    val enableAgc: Boolean = false,
    val rmsDb: Float = -60f,
    val micFramesSent: Long = 0L,
    val playbackFramesSent: Long = 0L,
    val lanIps: List<String> = emptyList(),
    val bluetoothReady: Boolean = false,
    val playbackAuthorized: Boolean = false,
    val playbackStreaming: Boolean = false,
    val playbackSampleRate: Int = 48000,
    val playbackFrameMs: Int = 20,
    val playbackRmsDb: Float = -60f,
    val autoMuteSpeaker: Boolean = true,
    val speakerMutedByBridge: Boolean = false,
    val usbExclusiveAudioActive: Boolean = false,
    val usbExclusiveDetail: String = "",
    val statusMessage: String = "手机互联待命，可启动服务或在电脑端一键开启手机麦 / 手机声"
)

object BridgeStateStore {
    private val _state = MutableStateFlow(BridgeUiState())
    val state: StateFlow<BridgeUiState> = _state.asStateFlow()

    val current: BridgeUiState get() = _state.value

    fun update(transform: (BridgeUiState) -> BridgeUiState) {
        _state.update(transform)
    }
}
