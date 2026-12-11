package com.luckyxrfu.phonebridge

import android.Manifest
import android.app.Activity
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.core.content.ContextCompat
import com.luckyxrfu.phonebridge.service.BridgeForegroundService
import com.luckyxrfu.phonebridge.service.UsbAudioSyncReceiver
import com.luckyxrfu.phonebridge.state.BridgeStateStore
import com.luckyxrfu.phonebridge.ui.PhoneBridgeScreen
import com.luckyxrfu.phonebridge.ui.theme.PhoneBridgeTheme
import com.luckyxrfu.phonebridge.util.NetworkUtils

class MainActivity : ComponentActivity() {

    private val hasMicPermissionState = mutableStateOf(false)
    private val hasBtPermissionState = mutableStateOf(true)
    private val hasNotifPermissionState = mutableStateOf(true)
    private var btPermissionPrompted = false

    private val permissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) {
        refreshPermissions()
        if (hasMicPermissionState.value) {
            BridgeForegroundService.startService(this)
        }
    }

    private val mediaProjectionLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { result ->
        val data = result.data
        if (result.resultCode == Activity.RESULT_OK && data != null) {
            BridgeForegroundService.setMediaProjection(this, result.resultCode, data)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        refreshPermissions()
        UsbAudioSyncReceiver.ensureUsbDisconnectWatcherRegistered(applicationContext)
        UsbAudioSyncReceiver.verifyUsbExclusiveStillValid(this)
        BridgeStateStore.update { it.copy(lanIps = NetworkUtils.getLocalIpv4Addresses()) }
        handleAutoStartIntent(intent)

        setContent {
            PhoneBridgeTheme {
                val uiState by BridgeStateStore.state.collectAsState()
                PhoneBridgeScreen(
                    state = uiState,
                    hasMicPermission = hasMicPermissionState.value,
                    hasNotificationPermission = hasNotifPermissionState.value,
                    onRequestPermissions = { requestNeededPermissions() },
                    onToggleService = {
                        if (uiState.serviceRunning) {
                            BridgeForegroundService.stopService(this)
                        } else if (hasMicPermissionState.value && (hasBtPermissionState.value || btPermissionPrompted)) {
                            BridgeForegroundService.startService(this)
                        } else {
                            btPermissionPrompted = true
                            requestNeededPermissions()
                        }
                    },
                    onToggleMute = {
                        if (uiState.serviceRunning) {
                            BridgeForegroundService.toggleMute(this)
                        }
                    },
                    onUpdateEffects = { ns, aec, agc ->
                        BridgeStateStore.update {
                            it.copy(enableNs = ns, enableAec = aec, enableAgc = agc)
                        }
                        if (uiState.serviceRunning) {
                            BridgeForegroundService.applyEffects(this)
                        }
                    },
                    onAuthorizePlayback = {
                        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                            val mgr = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
                            mediaProjectionLauncher.launch(mgr.createScreenCaptureIntent())
                        }
                    },
                    onStopPlayback = {
                        if (uiState.serviceRunning) {
                            BridgeForegroundService.stopPlayback(this)
                        }
                    },
                    onExitUsbExclusive = {
                        val usbConnected = UsbAudioSyncReceiver.isUsbDataConnected(this)
                        UsbAudioSyncReceiver.clearUsbExclusiveState(
                            this,
                            if (usbConnected) "已退出 USB 独占状态，可切换至蓝牙/局域网或重新授权"
                            else "检测到 USB 已断开，已自动退出 USB 独占模式"
                        )
                    },
                    onToggleAutoMuteSpeaker = { enabled ->
                        BridgeStateStore.update { it.copy(autoMuteSpeaker = enabled) }
                        if (uiState.serviceRunning) {
                            BridgeForegroundService.setAutoMuteSpeaker(this, enabled)
                        }
                    }
                )
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        refreshPermissions()
        handleAutoStartIntent(intent)
    }

    override fun onResume() {
        super.onResume()
        refreshPermissions()
        UsbAudioSyncReceiver.verifyUsbExclusiveStillValid(this)
        BridgeStateStore.update { it.copy(lanIps = NetworkUtils.getLocalIpv4Addresses()) }
    }

    private fun handleAutoStartIntent(intent: Intent?) {
        val autoStart = intent?.getBooleanExtra("auto_start", false) == true
        if (autoStart && hasMicPermissionState.value && !BridgeStateStore.current.serviceRunning) {
            BridgeForegroundService.startService(this)
        }
    }

    private fun refreshPermissions() {
        hasMicPermissionState.value = ContextCompat.checkSelfPermission(
            this,
            Manifest.permission.RECORD_AUDIO
        ) == PackageManager.PERMISSION_GRANTED
        hasBtPermissionState.value = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            ContextCompat.checkSelfPermission(
                this,
                Manifest.permission.BLUETOOTH_CONNECT
            ) == PackageManager.PERMISSION_GRANTED
        } else {
            true
        }
        hasNotifPermissionState.value = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            ContextCompat.checkSelfPermission(
                this,
                Manifest.permission.POST_NOTIFICATIONS
            ) == PackageManager.PERMISSION_GRANTED
        } else {
            true
        }
    }

    private fun requestNeededPermissions() {
        val perms = mutableListOf(Manifest.permission.RECORD_AUDIO)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            perms.add(Manifest.permission.POST_NOTIFICATIONS)
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            perms.add(Manifest.permission.BLUETOOTH_CONNECT)
        }
        permissionLauncher.launch(perms.toTypedArray())
    }
}
