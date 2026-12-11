package com.luckyxrfu.phonebridge.service

import android.Manifest
import android.annotation.SuppressLint
import android.app.Notification
import android.app.Service
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothServerSocket
import android.bluetooth.BluetoothSocket
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.media.AudioManager
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.PowerManager
import androidx.core.content.ContextCompat
import com.luckyxrfu.phonebridge.audio.ImaAdpcmCodec
import com.luckyxrfu.phonebridge.audio.MicCaptureEngine
import com.luckyxrfu.phonebridge.audio.PlaybackCaptureEngine
import com.luckyxrfu.phonebridge.protocol.BridgeConstants
import com.luckyxrfu.phonebridge.protocol.BridgeFrameCodec
import com.luckyxrfu.phonebridge.protocol.FrameType
import com.luckyxrfu.phonebridge.state.BridgeStateStore
import com.luckyxrfu.phonebridge.state.BridgeUiState
import com.luckyxrfu.phonebridge.util.NetworkUtils
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.Closeable
import java.io.DataInputStream
import java.io.InputStream
import java.io.OutputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

class BridgeForegroundService : Service() {

    private class ClientSession(
        val sessionId: Long,
        val transportKey: String,
        val transportLabel: String,
        val closeable: Closeable,
        val writeLock: Any = Any()
    ) {
        @Volatile
        var out: OutputStream? = null

        @Volatile
        var thread: Thread? = null

        val closed = AtomicBoolean(false)

        fun closeQuietly() {
            if (closed.compareAndSet(false, true)) {
                out = null
                try { closeable.close() } catch (_: Exception) {}
            }
        }
    }

    private val running = AtomicBoolean(false)
    private val micEngine = MicCaptureEngine()
    private val playbackEngine = PlaybackCaptureEngine()

    private val sessionLock = Any()
    private val micLock = Any()
    private val playbackLock = Any()
    private val wakeLockLock = Any()
    private val speakerMuteLock = Any()

    private val sessionSeq = AtomicLong(0)
    private val sessions = ConcurrentHashMap<Long, ClientSession>()

    @Volatile
    private var micOwnerSessionId: Long? = null

    @Volatile
    private var playbackOwnerSessionId: Long? = null

    @Volatile
    private var mediaProjection: MediaProjection? = null
    private var mediaProjectionCallback: MediaProjection.Callback? = null

    private var savedMusicVolume: Int? = null
    private var speakerMutedByBridge: Boolean = false

    private var serverSocket: ServerSocket? = null
    private var btServerSocket: BluetoothServerSocket? = null
    private var serverThread: Thread? = null
    private var btServerThread: Thread? = null
    private var beaconThread: Thread? = null

    private var wakeLock: PowerManager.WakeLock? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        BridgeNotificationHelper.ensureChannel(this)
        UsbAudioSyncReceiver.ensureUsbDisconnectWatcherRegistered(applicationContext)
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                stopBridge()
                stopSelf()
                return START_NOT_STICKY
            }

            ACTION_TOGGLE_MUTE -> {
                val nextMuted = !BridgeStateStore.current.phoneMuted
                micEngine.muted = nextMuted
                BridgeStateStore.update {
                    val updated = it.copy(phoneMuted = nextMuted)
                    updated.copy(statusMessage = buildStatusMessage(updated))
                }
                val muteEvent = JSONObject().apply {
                    put("module", "mic")
                    put("event", "mute_changed")
                    put("phoneMuted", nextMuted)
                }
                val ownerId = micOwnerSessionId
                if (ownerId != null) {
                    sendControlEventToSession(ownerId, muteEvent)
                } else {
                    broadcastControlEvent(muteEvent)
                }
                refreshNotification()
                return START_STICKY
            }

            ACTION_APPLY_EFFECTS -> {
                val s = BridgeStateStore.current
                micEngine.updateEffects(s.enableNs, s.enableAec, s.enableAgc)
                return START_STICKY
            }

            ACTION_SET_AUTO_MUTE_SPEAKER -> {
                val enabled = intent.getBooleanExtra(EXTRA_AUTO_MUTE_SPEAKER, true)
                BridgeStateStore.update { it.copy(autoMuteSpeaker = enabled) }
                if (BridgeStateStore.current.playbackStreaming) {
                    applyPhoneSpeakerMute(enabled)
                } else if (!enabled) {
                    applyPhoneSpeakerMute(false)
                }
                return START_STICKY
            }

            ACTION_STOP_PLAYBACK -> {
                val ownerId: Long?
                synchronized(playbackLock) {
                    ownerId = playbackOwnerSessionId
                    playbackOwnerSessionId = null
                    playbackEngine.stop()
                    applyPhoneSpeakerMute(false)
                }
                BridgeStateStore.update {
                    val updated = it.copy(
                        playbackStreaming = false,
                        playbackTransportLabel = "",
                        playbackRmsDb = -60f
                    )
                    updated.copy(
                        statusMessage = if (updated.isStreaming) {
                            buildStatusMessage(updated)
                        } else if (updated.clientConnected) {
                            "已关闭手机声 · 已连接电脑 (${updated.clientLabel})"
                        } else {
                            "已关闭手机声"
                        }
                    )
                }
                releaseWakeLockIfIdle()
                val stoppedEvent = JSONObject().apply {
                    put("module", "playback")
                    put("event", "stopped")
                }
                if (ownerId != null) {
                    sendControlEventToSession(ownerId, stoppedEvent)
                } else {
                    broadcastControlEvent(stoppedEvent)
                }
                refreshNotification()
                return START_STICKY
            }

            ACTION_SET_MEDIA_PROJECTION -> {
                val resultCode = intent.getIntExtra(EXTRA_RESULT_CODE, 0)
                val resultData = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                    intent.getParcelableExtra(EXTRA_RESULT_DATA, Intent::class.java)
                } else {
                    @Suppress("DEPRECATION")
                    intent.getParcelableExtra(EXTRA_RESULT_DATA)
                }
                if (resultData != null) {
                    // Android 14+ requires foreground service type MEDIA_PROJECTION BEFORE calling getMediaProjection
                    startForegroundCompat(
                        buildNotification("已授权共享手机声音，等待电脑播放…"),
                        includeMediaProjection = true
                    )
                    if (running.compareAndSet(false, true)) {
                        startBridgeThreads()
                    }
                    initMediaProjection(resultCode, resultData)
                }
                return START_STICKY
            }

            else -> {
                if (!hasRecordPermission()) {
                    BridgeStateStore.update {
                        it.copy(
                            serviceRunning = false,
                            statusMessage = "请先授予麦克风录音权限后再启动服务"
                        )
                    }
                    stopSelf()
                    return START_NOT_STICKY
                }

                startForegroundCompat(buildNotification("等待电脑通过 USB / 局域网 / 蓝牙连接…"))
                if (running.compareAndSet(false, true)) {
                    startBridgeThreads()
                } else if (btServerThread?.isAlive != true && hasBluetoothPermission()) {
                    startBluetoothListenerThread()
                }
                return START_STICKY
            }
        }
    }

    override fun onDestroy() {
        stopBridge()
        super.onDestroy()
    }

    private fun startBridgeThreads() {
        val ips = NetworkUtils.getLocalIpv4Addresses()
        BridgeStateStore.update {
            it.copy(
                serviceRunning = true,
                lanIps = ips,
                statusMessage = "服务已启动（TCP ${BridgeConstants.DEFAULT_TCP_PORT} + 蓝牙 RFCOMM），等待电脑连接"
            )
        }

        serverThread = Thread({ tcpAcceptLoop() }, "PhoneBridge-TcpServer").apply {
            isDaemon = true
            start()
        }

        beaconThread = Thread({ discoveryBeaconLoop() }, "PhoneBridge-UdpBeacon").apply {
            isDaemon = true
            start()
        }

        startBluetoothListenerThread()
    }

    private fun startBluetoothListenerThread() {
        if (!hasBluetoothPermission()) {
            BridgeStateStore.update { it.copy(bluetoothReady = false) }
            return
        }
        if (btServerThread?.isAlive == true) return
        btServerThread = Thread({ bluetoothAcceptLoop() }, "PhoneBridge-BtServer").apply {
            isDaemon = true
            start()
        }
    }

    private fun tcpAcceptLoop() {
        try {
            val ss = ServerSocket().apply {
                reuseAddress = true
                bind(InetSocketAddress(BridgeConstants.DEFAULT_TCP_PORT))
            }
            serverSocket = ss

            while (running.get()) {
                val client = try {
                    ss.accept()
                } catch (_: Exception) {
                    if (!running.get()) break
                    continue
                }

                val remoteHost = client.inetAddress?.hostAddress ?: "PC"
                val viaUsb = client.inetAddress?.isLoopbackAddress == true ||
                    remoteHost == "127.0.0.1" ||
                    remoteHost == "::1" ||
                    remoteHost == "0:0:0:0:0:0:0:1"
                val transportKey = if (viaUsb) TRANSPORT_KEY_USB else "$TRANSPORT_KEY_WIFI_PREFIX$remoteHost"
                val label = if (viaUsb) "USB (ADB)" else "局域网 ($remoteHost)"

                launchClientSession(
                    transportKey = transportKey,
                    closeable = client,
                    transportLabel = label,
                    prepareStreams = {
                        client.tcpNoDelay = true
                        client.keepAlive = true
                        client.soTimeout = 7000
                        Pair(client.getInputStream(), client.getOutputStream())
                    }
                )
            }
        } catch (e: Exception) {
            if (running.get()) {
                BridgeStateStore.update {
                    it.copy(
                        serviceRunning = false,
                        statusMessage = "TCP 服务启动失败：${e.message}"
                    )
                }
            }
        }
    }

    @SuppressLint("MissingPermission")
    private fun bluetoothAcceptLoop() {
        val btManager = getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager
        val uuid = UUID.fromString(BridgeConstants.BLUETOOTH_RFCOMM_UUID)

        while (running.get()) {
            val adapter = btManager?.adapter
            if (adapter == null || !adapter.isEnabled || !hasBluetoothPermission()) {
                BridgeStateStore.update { it.copy(bluetoothReady = false) }
                try { Thread.sleep(2000) } catch (_: InterruptedException) { break }
                continue
            }

            var server: BluetoothServerSocket? = null
            try {
                // Keep ONE persistent RFCOMM server socket open across reconnects so Android does NOT
                // rotate the RFCOMM channel number or drop the SDP record after each client disconnect.
                server = adapter.listenUsingRfcommWithServiceRecord("PhoneBridge", uuid)
                btServerSocket = server
                BridgeStateStore.update { it.copy(bluetoothReady = true) }

                while (running.get() && adapter.isEnabled) {
                    val btSocket: BluetoothSocket = server.accept()
                    val remoteName = try {
                        btSocket.remoteDevice?.name ?: "PC"
                    } catch (_: Exception) {
                        "PC"
                    }

                    launchClientSession(
                        transportKey = TRANSPORT_KEY_BT,
                        closeable = btSocket,
                        transportLabel = "蓝牙 ($remoteName)",
                        prepareStreams = {
                            Pair(btSocket.inputStream, btSocket.outputStream)
                        }
                    )
                }
            } catch (_: Exception) {
                if (!running.get()) break
                BridgeStateStore.update { it.copy(bluetoothReady = false) }
                try { Thread.sleep(1500) } catch (_: InterruptedException) { break }
            } finally {
                try { server?.close() } catch (_: Exception) {}
                if (btServerSocket === server) {
                    btServerSocket = null
                }
            }
        }
        BridgeStateStore.update { it.copy(bluetoothReady = false) }
    }

    private fun launchClientSession(
        transportKey: String,
        closeable: Closeable,
        transportLabel: String,
        prepareStreams: () -> Pair<InputStream, OutputStream>
    ) {
        val mySessionId = sessionSeq.incrementAndGet()
        val newSession = ClientSession(
            sessionId = mySessionId,
            transportKey = transportKey,
            transportLabel = transportLabel,
            closeable = closeable
        )

        val evicted = mutableListOf<ClientSession>()
        synchronized(sessionLock) {
            if (!running.get()) {
                newSession.closeQuietly()
                return
            }
            for (existing in sessions.values) {
                if (existing.transportKey == transportKey) {
                    if (sessions.remove(existing.sessionId, existing)) {
                        evicted.add(existing)
                    }
                }
            }
            sessions[mySessionId] = newSession
        }

        // Only tear down stale sessions on the SAME transportKey; other channels stay untouched
        for (old in evicted) {
            old.closeQuietly()
            old.thread?.interrupt()
            val (stoppedMic, stoppedPlayback) = releaseSessionModules(old.sessionId)
            if (stoppedMic || stoppedPlayback) {
                syncSessionUiState(stoppedMic = stoppedMic, stoppedPlayback = stoppedPlayback)
                releaseWakeLockIfIdle()
            }
            try { old.thread?.join(300) } catch (_: Exception) {}
        }

        if (!running.get() || newSession.closed.get()) {
            sessions.remove(mySessionId, newSession)
            newSession.closeQuietly()
            return
        }

        val thread = Thread({
            handleClientSession(newSession, prepareStreams)
        }, "PhoneBridge-Client-$mySessionId-$transportKey").apply {
            isDaemon = true
        }
        newSession.thread = thread
        thread.start()
    }

    private fun handleClientSession(
        session: ClientSession,
        prepareStreams: () -> Pair<InputStream, OutputStream>
    ) {
        try {
            val (rawIn, rawOut) = prepareStreams()
            val out = BufferedOutputStream(rawOut, 8192)
            val input = DataInputStream(BufferedInputStream(rawIn, 8192))

            if (!running.get() || session.closed.get() || sessions[session.sessionId] !== session) {
                session.closeQuietly()
                return
            }

            session.out = out
            syncSessionUiState()
            refreshNotification()

            // Send HELLO handshake
            val hello = BridgeFrameCodec.buildHelloJson(
                deviceName = deviceDisplayName(),
                lanIps = NetworkUtils.getLocalIpv4Addresses()
            )
            synchronized(session.writeLock) {
                BridgeFrameCodec.writeJson(out, FrameType.HELLO, hello)
            }

            // Read control frames from PC
            while (running.get() && !session.closed.get() && sessions[session.sessionId] === session) {
                val frame = BridgeFrameCodec.readFrame(input) ?: break
                if (frame.type == FrameType.CONTROL) {
                    val json = JSONObject(String(frame.payload, Charsets.UTF_8))
                    handleControlMessage(session, json)
                }
            }
        } catch (_: Exception) {
            // Client disconnected or network reset
        } finally {
            session.closeQuietly()
            sessions.remove(session.sessionId, session)

            val (stoppedMic, stoppedPlayback) = releaseSessionModules(session.sessionId)
            if (session.transportKey == TRANSPORT_KEY_USB) {
                UsbAudioSyncReceiver.verifyUsbExclusiveStillValid(this)
            }
            syncSessionUiState(
                stoppedMic = stoppedMic,
                stoppedPlayback = stoppedPlayback,
                disconnectedEmptyHint = true
            )
            releaseWakeLockIfIdle()
            refreshNotification()
        }
    }

    private fun releaseSessionModules(sessionId: Long): Pair<Boolean, Boolean> {
        var stoppedMic = false
        synchronized(micLock) {
            if (micOwnerSessionId == sessionId) {
                micOwnerSessionId = null
                micEngine.stop()
                stoppedMic = true
            }
        }

        var stoppedPlayback = false
        synchronized(playbackLock) {
            if (playbackOwnerSessionId == sessionId) {
                playbackOwnerSessionId = null
                playbackEngine.stop()
                applyPhoneSpeakerMute(false)
                stoppedPlayback = true
            }
        }

        return Pair(stoppedMic, stoppedPlayback)
    }

    private fun handleControlMessage(session: ClientSession, json: JSONObject) {
        val module = json.optString("module")
        val action = json.optString("action")

        if (module == "core" && action == "ping") {
            val pong = JSONObject().apply {
                put("module", "core")
                put("event", "pong")
                if (json.has("clientTs")) {
                    put("clientTs", json.optLong("clientTs"))
                }
            }
            sendControlEventToSession(session, pong)
            return
        }

        if (module == "mic") {
            when (action) {
                "start" -> {
                    val sampleRate = json.optInt("sampleRate", 48000)
                    val source = json.optString("source", "mic")
                    val frameMs = json.optInt("frameMs", 10)
                    if (json.has("enableNs") || json.has("enableAec") || json.has("enableAgc")) {
                        BridgeStateStore.update {
                            it.copy(
                                enableNs = json.optBoolean("enableNs", it.enableNs),
                                enableAec = json.optBoolean("enableAec", it.enableAec),
                                enableAgc = json.optBoolean("enableAgc", it.enableAgc)
                            )
                        }
                    }
                    startMicStreaming(session, sampleRate, source, frameMs)
                }

                "stop" -> {
                    var stopped = false
                    synchronized(micLock) {
                        if (micOwnerSessionId == session.sessionId || micOwnerSessionId == null) {
                            micOwnerSessionId = null
                            micEngine.stop()
                            stopped = true
                        }
                    }
                    if (stopped) {
                        BridgeStateStore.update {
                            val updated = it.copy(
                                isStreaming = false,
                                micTransportLabel = "",
                                rmsDb = -60f
                            )
                            updated.copy(
                                statusMessage = if (updated.playbackStreaming) {
                                    "仅手机声音传输中（已关闭麦克风 · ${updated.playbackTransportLabel.ifBlank { updated.clientLabel }}）"
                                } else {
                                    "已暂停麦克风采集"
                                }
                            )
                        }
                        releaseWakeLockIfIdle()
                        refreshNotification()
                    }
                    sendControlEventToSession(
                        session,
                        JSONObject().apply {
                            put("module", "mic")
                            put("event", "stopped")
                        }
                    )
                }
            }
            return
        }

        if (module == "playback") {
            when (action) {
                "start" -> {
                    val sampleRate = json.optInt("sampleRate", 48000)
                    val channels = json.optInt("channels", 2)
                    val frameMs = json.optInt("frameMs", 20)
                    val codec = json.optString("codec", "pcm")
                    if (json.has("mutePhoneSpeaker")) {
                        val mute = json.optBoolean("mutePhoneSpeaker", true)
                        BridgeStateStore.update { it.copy(autoMuteSpeaker = mute) }
                    }
                    startPlaybackStreaming(session, sampleRate, channels, frameMs, codec)
                }

                "set_mute_speaker" -> {
                    val mute = json.optBoolean("mutePhoneSpeaker", true)
                    BridgeStateStore.update { it.copy(autoMuteSpeaker = mute) }
                    if (BridgeStateStore.current.playbackStreaming) {
                        applyPhoneSpeakerMute(mute)
                    } else if (!mute) {
                        applyPhoneSpeakerMute(false)
                    }
                }

                "stop" -> {
                    var stopped = false
                    synchronized(playbackLock) {
                        if (playbackOwnerSessionId == session.sessionId || playbackOwnerSessionId == null) {
                            playbackOwnerSessionId = null
                            playbackEngine.stop()
                            applyPhoneSpeakerMute(false)
                            stopped = true
                        }
                    }
                    if (stopped) {
                        BridgeStateStore.update {
                            val updated = it.copy(
                                playbackStreaming = false,
                                playbackTransportLabel = "",
                                playbackRmsDb = -60f
                            )
                            updated.copy(
                                statusMessage = if (updated.isStreaming) {
                                    buildStatusMessage(updated)
                                } else {
                                    "已关闭手机声 · 已连接电脑 (${updated.clientLabel})"
                                }
                            )
                        }
                        releaseWakeLockIfIdle()
                        refreshNotification()
                    }
                    sendControlEventToSession(
                        session,
                        JSONObject().apply {
                            put("module", "playback")
                            put("event", "stopped")
                        }
                    )
                }

                "clear_usb_exclusive" -> {
                    UsbAudioSyncReceiver.clearUsbExclusiveState(this)
                }
            }
        }
    }

    private fun initMediaProjection(resultCode: Int, data: Intent) {
        releaseMediaProjection()
        try {
            val mgr = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
            val proj = mgr.getMediaProjection(resultCode, data) ?: return
            val cb = object : MediaProjection.Callback() {
                override fun onStop() {
                    val ownerId: Long?
                    synchronized(playbackLock) {
                        ownerId = playbackOwnerSessionId
                        playbackOwnerSessionId = null
                        playbackEngine.stop()
                        applyPhoneSpeakerMute(false)
                        mediaProjection = null
                        mediaProjectionCallback = null
                    }
                    BridgeStateStore.update {
                        val updated = it.copy(
                            playbackAuthorized = false,
                            playbackStreaming = false,
                            playbackTransportLabel = "",
                            playbackRmsDb = -60f
                        )
                        updated.copy(
                            statusMessage = if (updated.isStreaming) {
                                "手机麦运行中 (${updated.micTransportLabel.ifBlank { updated.clientLabel }}) · 手机声授权已失效"
                            } else {
                                "手机声共享已停止"
                            }
                        )
                    }
                    releaseWakeLockIfIdle()
                    val stoppedEvent = JSONObject().apply {
                        put("module", "playback")
                        put("event", "stopped")
                    }
                    if (ownerId != null) {
                        sendControlEventToSession(ownerId, stoppedEvent)
                    } else {
                        broadcastControlEvent(stoppedEvent)
                    }
                    refreshNotification()
                }
            }
            proj.registerCallback(cb, Handler(Looper.getMainLooper()))
            synchronized(playbackLock) {
                mediaProjection = proj
                mediaProjectionCallback = cb
            }
            BridgeStateStore.update {
                it.copy(
                    playbackAuthorized = true,
                    usbExclusiveAudioActive = false,
                    usbExclusiveDetail = ""
                )
            }
            onPlaybackProjectionReady()
        } catch (e: Exception) {
            BridgeStateStore.update {
                it.copy(playbackAuthorized = false, statusMessage = "共享手机声音授权失败：${e.message}")
            }
        }
    }

    private fun onPlaybackProjectionReady() {
        sendPlaybackReadyToClient()
        refreshNotification()
    }

    private fun sendPlaybackReadyToClient() {
        val readyEvent = JSONObject().apply {
            put("module", "playback")
            put("event", "ready")
        }
        val ownerId = playbackOwnerSessionId
        if (ownerId != null && sessions.containsKey(ownerId)) {
            sendControlEventToSession(ownerId, readyEvent)
        }
        // Broadcast to all connected sessions so any channel awaiting authorization can start immediately
        for (session in sessions.values) {
            if (session.sessionId != ownerId) {
                sendControlEventToSession(session, readyEvent)
            }
        }
    }

    private fun releaseMediaProjection() {
        val proj: MediaProjection?
        val cb: MediaProjection.Callback?
        synchronized(playbackLock) {
            playbackOwnerSessionId = null
            playbackEngine.stop()
            applyPhoneSpeakerMute(false)
            proj = mediaProjection
            cb = mediaProjectionCallback
            mediaProjection = null
            mediaProjectionCallback = null
        }
        if (proj != null) {
            try {
                if (cb != null) proj.unregisterCallback(cb)
                proj.stop()
            } catch (_: Exception) {}
        }
        BridgeStateStore.update {
            it.copy(
                playbackAuthorized = false,
                playbackStreaming = false,
                playbackTransportLabel = "",
                playbackRmsDb = -60f
            )
        }
    }

    private fun startPlaybackStreaming(
        session: ClientSession,
        sampleRate: Int,
        channels: Int,
        frameMs: Int,
        codec: String = "pcm"
    ) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) {
            sendControlEventToSession(
                session,
                JSONObject().apply {
                    put("module", "playback")
                    put("event", "error")
                    put("message", "手机系统低于 Android 10，不支持内录播放")
                }
            )
            return
        }

        val useAdpcm = codec.equals("adpcm", ignoreCase = true)
        var previousOwner: ClientSession? = null
        var needPermission = false
        var started = false

        synchronized(playbackLock) {
            if (session.closed.get() || sessions[session.sessionId] !== session) return

            val proj = mediaProjection
            if (proj == null) {
                needPermission = true
            } else {
                val prevId = playbackOwnerSessionId
                if (prevId != null && prevId != session.sessionId) {
                    previousOwner = sessions[prevId]
                }
                playbackOwnerSessionId = session.sessionId

                started = playbackEngine.start(
                    mediaProjection = proj,
                    sampleRate = sampleRate,
                    channels = channels,
                    frameMs = frameMs,
                    onFrame = { seq, pcm, len ->
                        if (playbackOwnerSessionId != session.sessionId) {
                            throw IllegalStateException("Session superseded")
                        }
                        val out = session.out ?: throw IllegalStateException("Playback session closed")
                        if (useAdpcm) {
                            val adpcm = ImaAdpcmCodec.encodeFromPcm16(pcm, len, channels)
                            try {
                                synchronized(session.writeLock) {
                                    BridgeFrameCodec.writePhoneAudioAdpcm(out, seq, adpcm, adpcm.size)
                                }
                            } catch (e: Exception) {
                                session.closeQuietly()
                                throw e
                            }
                        } else {
                            try {
                                synchronized(session.writeLock) {
                                    BridgeFrameCodec.writePhoneAudioPcm(out, seq, pcm, len)
                                }
                            } catch (e: Exception) {
                                session.closeQuietly()
                                throw e
                            }
                        }
                        if ((seq and 3) == 0) {
                            val db = computePcm16RmsDb(pcm, len)
                            BridgeStateStore.update {
                                it.copy(
                                    playbackFramesSent = seq.toLong() + 1L,
                                    playbackRmsDb = db
                                )
                            }
                        }
                    },
                    onError = { msg ->
                        if (playbackOwnerSessionId == session.sessionId) {
                            playbackOwnerSessionId = null
                            applyPhoneSpeakerMute(false)
                            BridgeStateStore.update {
                                it.copy(
                                    playbackStreaming = false,
                                    playbackTransportLabel = "",
                                    playbackRmsDb = -60f,
                                    statusMessage = msg
                                )
                            }
                            releaseWakeLockIfIdle()
                            refreshNotification()
                        }
                        sendControlEventToSession(
                            session,
                            JSONObject().apply {
                                put("module", "playback")
                                put("event", "error")
                                put("message", msg)
                            }
                        )
                    }
                )

                if (started) {
                    acquireWakeLock()
                    if (BridgeStateStore.current.autoMuteSpeaker) {
                        applyPhoneSpeakerMute(true)
                    }
                    BridgeStateStore.update {
                        val updated = it.copy(
                            playbackStreaming = true,
                            playbackTransportLabel = session.transportLabel,
                            playbackSampleRate = sampleRate,
                            playbackFrameMs = frameMs,
                            usbExclusiveAudioActive = false,
                            usbExclusiveDetail = ""
                        )
                        updated.copy(statusMessage = buildStatusMessage(updated))
                    }
                } else {
                    if (playbackOwnerSessionId == session.sessionId) {
                        playbackOwnerSessionId = null
                    }
                    applyPhoneSpeakerMute(false)
                    BridgeStateStore.update {
                        it.copy(
                            playbackStreaming = false,
                            playbackTransportLabel = "",
                            playbackRmsDb = -60f
                        )
                    }
                    releaseWakeLockIfIdle()
                }
            }
        }

        if (needPermission) {
            sendControlEventToSession(
                session,
                JSONObject().apply {
                    put("module", "playback")
                    put("event", "need_permission")
                    put("message", "请在手机「手机互联」界面点一次「手机声」授权共享")
                }
            )
            return
        }

        previousOwner?.let { prev ->
            sendControlEventToSession(
                prev,
                JSONObject().apply {
                    put("module", "playback")
                    put("event", "stopped")
                }
            )
        }

        if (started) {
            sendControlEventToSession(
                session,
                JSONObject().apply {
                    put("module", "playback")
                    put("event", "started")
                    put("sampleRate", sampleRate)
                    put("channels", channels)
                }
            )
        }
        refreshNotification()
    }

    private fun computePcm16RmsDb(pcm: ByteArray, len: Int): Float {
        if (len < 2) return -60f
        var sumSq = 0.0
        var count = 0
        var i = 0
        while (i + 1 < len) {
            val lo = pcm[i].toInt() and 0xFF
            val hi = pcm[i + 1].toInt()
            val sample = ((hi shl 8) or lo).toShort() / 32768.0
            sumSq += sample * sample
            count++
            i += 2
        }
        if (count == 0) return -60f
        val rms = kotlin.math.sqrt(sumSq / count)
        return if (rms <= 1e-4) -60f else (20.0 * kotlin.math.log10(rms)).toFloat().coerceIn(-60f, 0f)
    }

    private fun startMicStreaming(session: ClientSession, sampleRate: Int, source: String, frameMs: Int) {
        if (!hasRecordPermission()) {
            sendControlEventToSession(
                session,
                JSONObject().apply {
                    put("module", "mic")
                    put("event", "error")
                    put("message", "手机端缺少录音权限，请在手机 App 授权")
                }
            )
            return
        }

        var previousOwner: ClientSession? = null
        var started = false
        var currentPhoneMuted = false

        synchronized(micLock) {
            if (session.closed.get() || sessions[session.sessionId] !== session) return

            val prevId = micOwnerSessionId
            if (prevId != null && prevId != session.sessionId) {
                previousOwner = sessions[prevId]
            }
            micOwnerSessionId = session.sessionId

            val current = BridgeStateStore.current
            currentPhoneMuted = current.phoneMuted
            micEngine.muted = currentPhoneMuted

            started = micEngine.start(
                sampleRate = sampleRate,
                sourceName = source,
                frameMs = frameMs,
                enableNs = current.enableNs,
                enableAec = current.enableAec,
                enableAgc = current.enableAgc,
                onFrame = { seq, pcm, len ->
                    if (micOwnerSessionId != session.sessionId) {
                        throw IllegalStateException("Session superseded")
                    }
                    val out = session.out ?: throw IllegalStateException("Mic session closed")
                    try {
                        synchronized(session.writeLock) {
                            BridgeFrameCodec.writeMicPcm(out, seq, pcm, len)
                        }
                    } catch (e: Exception) {
                        session.closeQuietly()
                        throw e
                    }
                    if ((seq and 31) == 0) {
                        BridgeStateStore.update { it.copy(micFramesSent = seq.toLong() + 1L) }
                    }
                },
                onLevelDb = { db ->
                    if (micOwnerSessionId == session.sessionId || db <= -59.5f) {
                        BridgeStateStore.update {
                            if (micOwnerSessionId == session.sessionId || !it.isStreaming) {
                                it.copy(rmsDb = db)
                            } else {
                                it
                            }
                        }
                    }
                },
                onError = { msg ->
                    if (micOwnerSessionId == session.sessionId) {
                        micOwnerSessionId = null
                        BridgeStateStore.update {
                            it.copy(
                                isStreaming = false,
                                micTransportLabel = "",
                                rmsDb = -60f,
                                statusMessage = msg
                            )
                        }
                        releaseWakeLockIfIdle()
                        refreshNotification()
                    }
                    sendControlEventToSession(
                        session,
                        JSONObject().apply {
                            put("module", "mic")
                            put("event", "error")
                            put("message", msg)
                        }
                    )
                }
            )

            if (started) {
                acquireWakeLock()
                BridgeStateStore.update {
                    val updated = it.copy(
                        isStreaming = true,
                        micTransportLabel = session.transportLabel,
                        sampleRate = sampleRate,
                        frameMs = frameMs,
                        audioSource = source,
                        micFramesSent = 0L
                    )
                    updated.copy(statusMessage = buildStatusMessage(updated))
                }
            } else {
                if (micOwnerSessionId == session.sessionId) {
                    micOwnerSessionId = null
                }
                BridgeStateStore.update {
                    it.copy(
                        isStreaming = false,
                        micTransportLabel = "",
                        rmsDb = -60f
                    )
                }
                releaseWakeLockIfIdle()
            }
        }

        previousOwner?.let { prev ->
            sendControlEventToSession(
                prev,
                JSONObject().apply {
                    put("module", "mic")
                    put("event", "stopped")
                }
            )
        }

        if (started) {
            sendControlEventToSession(
                session,
                JSONObject().apply {
                    put("module", "mic")
                    put("event", "started")
                    put("sampleRate", sampleRate)
                    put("source", source)
                    put("phoneMuted", currentPhoneMuted)
                }
            )
        }
        refreshNotification()
    }

    private fun discoveryBeaconLoop() {
        var udp: DatagramSocket? = null
        try {
            udp = DatagramSocket().apply { broadcast = true }
            while (running.get()) {
                val ips = NetworkUtils.getLocalIpv4Addresses()
                BridgeStateStore.update { it.copy(lanIps = ips) }

                val payload = BridgeFrameCodec.buildDiscoveryBeacon(
                    deviceName = deviceDisplayName(),
                    tcpPort = BridgeConstants.DEFAULT_TCP_PORT
                )
                for (bcast in NetworkUtils.getBroadcastAddresses()) {
                    try {
                        val packet = DatagramPacket(
                            payload,
                            payload.size,
                            bcast,
                            BridgeConstants.DISCOVERY_UDP_PORT
                        )
                        udp.send(packet)
                    } catch (_: Exception) {
                        // Ignore per-interface broadcast restrictions
                    }
                }

                Thread.sleep(2000)
            }
        } catch (_: InterruptedException) {
            // Normal shutdown
        } catch (_: Exception) {
            // WiFi might be off; USB & Bluetooth unaffected
        } finally {
            try { udp?.close() } catch (_: Exception) {}
        }
    }

    private fun sendControlEventToSession(sessionId: Long, json: JSONObject) {
        val session = sessions[sessionId] ?: return
        sendControlEventToSession(session, json)
    }

    private fun sendControlEventToSession(session: ClientSession, json: JSONObject) {
        val out = session.out ?: return
        if (session.closed.get()) return
        try {
            synchronized(session.writeLock) {
                BridgeFrameCodec.writeJson(out, FrameType.CONTROL, json)
            }
        } catch (_: Exception) {
            // Ignore write errors on closing socket
        }
    }

    private fun broadcastControlEvent(json: JSONObject) {
        for (session in sessions.values) {
            sendControlEventToSession(session, json)
        }
    }

    private fun syncSessionUiState(
        stoppedMic: Boolean = false,
        stoppedPlayback: Boolean = false,
        disconnectedEmptyHint: Boolean = false
    ) {
        val liveSessions = sessions.values
            .filter { !it.closed.get() }
            .sortedBy { it.sessionId }
        val labels = liveSessions.map { it.transportLabel }
        val aggregatedLabel = labels.joinToString(" + ")
        val connected = labels.isNotEmpty()
        val micLabel = micOwnerSessionId?.let { sessions[it]?.transportLabel } ?: ""
        val playbackLabel = playbackOwnerSessionId?.let { sessions[it]?.transportLabel } ?: ""

        BridgeStateStore.update { prev ->
            val updated = prev.copy(
                clientConnected = connected,
                clientLabel = aggregatedLabel,
                connectedChannels = labels,
                micTransportLabel = if (stoppedMic) "" else micLabel,
                playbackTransportLabel = if (stoppedPlayback) "" else playbackLabel,
                isStreaming = if (stoppedMic) false else prev.isStreaming && micOwnerSessionId != null,
                playbackStreaming = if (stoppedPlayback) false else prev.playbackStreaming && playbackOwnerSessionId != null,
                rmsDb = if (stoppedMic) -60f else prev.rmsDb,
                playbackRmsDb = if (stoppedPlayback) -60f else prev.playbackRmsDb
            )
            val status = if (!connected && disconnectedEmptyHint) {
                if (running.get()) "电脑已断开，等待重新连接…" else "服务已停止"
            } else {
                buildStatusMessage(updated)
            }
            updated.copy(statusMessage = status)
        }
    }

    private fun buildStatusMessage(s: BridgeUiState): String {
        val micTag = s.micTransportLabel.ifBlank { s.clientLabel }
        val playTag = s.playbackTransportLabel.ifBlank { s.clientLabel }
        return when {
            s.usbExclusiveAudioActive && s.isStreaming ->
                "手机麦 ($micTag) + 手机声 (USB 独占) 双通道运行中"
            s.playbackStreaming && s.isStreaming -> {
                if (s.micTransportLabel.isNotBlank() &&
                    s.playbackTransportLabel.isNotBlank() &&
                    s.micTransportLabel != s.playbackTransportLabel
                ) {
                    "双通道运行中 · 麦: ${s.micTransportLabel} | 声: ${s.playbackTransportLabel}"
                } else {
                    "手机麦 + 手机声运行中 (${s.clientLabel})"
                }
            }
            s.usbExclusiveAudioActive ->
                "手机声运行中（USB 独占 · 手机外放已静音）"
            s.playbackStreaming ->
                "手机声运行中 · ${s.playbackSampleRate / 1000}kHz 立体声 ($playTag)"
            s.isStreaming && s.phoneMuted ->
                "手机麦已静音 · ${s.sampleRate}Hz ($micTag)"
            s.isStreaming ->
                "手机麦运行中 · ${s.sampleRate}Hz / ${s.frameMs}ms ($micTag)"
            s.connectedChannels.size >= 2 ->
                "双通道已连接 · ${s.clientLabel}"
            s.clientConnected ->
                "已连接电脑 · ${s.clientLabel}"
            running.get() ->
                "服务已启动（TCP ${BridgeConstants.DEFAULT_TCP_PORT} + 蓝牙 RFCOMM），等待电脑连接"
            else ->
                "服务已停止"
        }
    }

    private fun stopBridge() {
        running.set(false)

        // Close client sockets first so any blocked capture write unblocks immediately
        val allSessions = synchronized(sessionLock) {
            val list = sessions.values.toList()
            sessions.clear()
            list
        }
        for (s in allSessions) {
            s.closeQuietly()
            s.thread?.interrupt()
        }

        synchronized(micLock) {
            micOwnerSessionId = null
            micEngine.stop()
        }
        releaseMediaProjection()
        releaseWakeLock()

        try { serverSocket?.close() } catch (_: Exception) {}
        serverSocket = null
        try { btServerSocket?.close() } catch (_: Exception) {}
        btServerSocket = null

        beaconThread?.interrupt()
        serverThread?.interrupt()
        btServerThread?.interrupt()
        beaconThread = null
        serverThread = null
        btServerThread = null

        val usbStillConnected = UsbAudioSyncReceiver.isUsbDataConnected(this)
        BridgeStateStore.update {
            val keepUsbExclusive = it.usbExclusiveAudioActive && usbStillConnected
            it.copy(
                serviceRunning = false,
                clientConnected = false,
                clientLabel = "",
                connectedChannels = emptyList(),
                micTransportLabel = "",
                playbackTransportLabel = "",
                isStreaming = false,
                playbackStreaming = false,
                bluetoothReady = false,
                usbExclusiveAudioActive = keepUsbExclusive,
                usbExclusiveDetail = if (keepUsbExclusive) it.usbExclusiveDetail else "",
                rmsDb = -60f,
                playbackRmsDb = -60f,
                statusMessage = if (keepUsbExclusive) {
                    "手机声音正通过电脑播音（USB 独占 · 外放已静音）"
                } else {
                    "服务已停止"
                }
            )
        }
        try { stopForeground(STOP_FOREGROUND_REMOVE) } catch (_: Exception) {}
        BridgeNotificationHelper.updateOrCancelNotification(this)
    }

    private fun acquireWakeLock() {
        synchronized(wakeLockLock) {
            if (wakeLock?.isHeld == true) return
            try {
                val pm = getSystemService(Context.POWER_SERVICE) as PowerManager
                wakeLock = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "PhoneBridge::MicStream").apply {
                    setReferenceCounted(false)
                    acquire(4 * 60 * 60 * 1000L)
                }
            } catch (_: Exception) {
                // Ignore
            }
        }
    }

    private fun releaseWakeLock() {
        synchronized(wakeLockLock) {
            try {
                if (wakeLock?.isHeld == true) {
                    wakeLock?.release()
                }
            } catch (_: Exception) {
                // Ignore
            }
            wakeLock = null
        }
    }

    private fun releaseWakeLockIfIdle() {
        val hasOnlineSession = sessions.values.any { !it.closed.get() }
        val hasActiveAudio = micOwnerSessionId != null || playbackOwnerSessionId != null
        if (!hasOnlineSession || !hasActiveAudio) {
            releaseWakeLock()
        }
    }

    private fun applyPhoneSpeakerMute(mute: Boolean) {
        synchronized(speakerMuteLock) {
            try {
                val am = getSystemService(Context.AUDIO_SERVICE) as? AudioManager ?: return
                if (mute) {
                    if (!speakerMutedByBridge) {
                        savedMusicVolume = am.getStreamVolume(AudioManager.STREAM_MUSIC)
                        am.setStreamVolume(AudioManager.STREAM_MUSIC, 0, 0)
                        speakerMutedByBridge = true
                        BridgeStateStore.update { it.copy(speakerMutedByBridge = true) }
                    }
                } else {
                    if (speakerMutedByBridge) {
                        val restore = savedMusicVolume
                        if (restore != null) {
                            am.setStreamVolume(AudioManager.STREAM_MUSIC, restore, 0)
                        }
                        savedMusicVolume = null
                        speakerMutedByBridge = false
                        BridgeStateStore.update { it.copy(speakerMutedByBridge = false) }
                    }
                }
            } catch (_: Exception) {
                // Ignore if device restricts volume changes (e.g. DND)
            }
        }
    }

    private fun hasRecordPermission(): Boolean {
        return ContextCompat.checkSelfPermission(
            this,
            Manifest.permission.RECORD_AUDIO
        ) == PackageManager.PERMISSION_GRANTED
    }

    private fun hasBluetoothPermission(): Boolean {
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            ContextCompat.checkSelfPermission(
                this,
                Manifest.permission.BLUETOOTH_CONNECT
            ) == PackageManager.PERMISSION_GRANTED
        } else {
            true
        }
    }

    private fun deviceDisplayName(): String {
        val brand = Build.BRAND?.replaceFirstChar { it.uppercase() } ?: ""
        val model = Build.MODEL ?: "Android"
        return if (model.startsWith(brand, ignoreCase = true)) model else "$brand $model".trim()
    }

    private fun startForegroundCompat(notification: Notification, includeMediaProjection: Boolean = false) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            val type = if (includeMediaProjection) {
                ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE or ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION
            } else {
                ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE
            }
            startForeground(BridgeNotificationHelper.NOTIFICATION_ID, notification, type)
        } else if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q && includeMediaProjection) {
            startForeground(BridgeNotificationHelper.NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)
        } else {
            startForeground(BridgeNotificationHelper.NOTIFICATION_ID, notification)
        }
    }

    private fun refreshNotification() {
        if (!running.get()) return
        BridgeNotificationHelper.updateOrCancelNotification(this)
    }

    private fun buildNotification(contentText: String): Notification {
        return BridgeNotificationHelper.buildNotification(this, overrideText = contentText)
    }

    companion object {
        private const val TRANSPORT_KEY_USB = "usb"
        private const val TRANSPORT_KEY_BT = "bt"
        private const val TRANSPORT_KEY_WIFI_PREFIX = "wifi:"

        const val ACTION_START = "com.luckyxrfu.phonebridge.START"
        const val ACTION_STOP = "com.luckyxrfu.phonebridge.STOP"
        const val ACTION_TOGGLE_MUTE = "com.luckyxrfu.phonebridge.TOGGLE_MUTE"
        const val ACTION_APPLY_EFFECTS = "com.luckyxrfu.phonebridge.APPLY_EFFECTS"
        const val ACTION_SET_MEDIA_PROJECTION = "com.luckyxrfu.phonebridge.SET_MEDIA_PROJECTION"
        const val ACTION_SET_AUTO_MUTE_SPEAKER = "com.luckyxrfu.phonebridge.SET_AUTO_MUTE_SPEAKER"
        const val ACTION_STOP_PLAYBACK = "com.luckyxrfu.phonebridge.STOP_PLAYBACK"

        const val EXTRA_RESULT_CODE = "result_code"
        const val EXTRA_RESULT_DATA = "result_data"
        const val EXTRA_AUTO_MUTE_SPEAKER = "auto_mute_speaker"

        fun stopPlayback(context: Context) {
            val intent = Intent(context, BridgeForegroundService::class.java).apply {
                action = ACTION_STOP_PLAYBACK
            }
            context.startService(intent)
        }

        fun setAutoMuteSpeaker(context: Context, enabled: Boolean) {
            val intent = Intent(context, BridgeForegroundService::class.java).apply {
                action = ACTION_SET_AUTO_MUTE_SPEAKER
                putExtra(EXTRA_AUTO_MUTE_SPEAKER, enabled)
            }
            context.startService(intent)
        }

        fun setMediaProjection(context: Context, resultCode: Int, data: Intent) {
            val intent = Intent(context, BridgeForegroundService::class.java).apply {
                action = ACTION_SET_MEDIA_PROJECTION
                putExtra(EXTRA_RESULT_CODE, resultCode)
                putExtra(EXTRA_RESULT_DATA, data)
            }
            ContextCompat.startForegroundService(context, intent)
        }

        fun startService(context: Context) {
            val intent = Intent(context, BridgeForegroundService::class.java).apply {
                action = ACTION_START
            }
            ContextCompat.startForegroundService(context, intent)
        }

        fun stopService(context: Context) {
            val intent = Intent(context, BridgeForegroundService::class.java).apply {
                action = ACTION_STOP
            }
            context.startService(intent)
        }

        fun toggleMute(context: Context) {
            val intent = Intent(context, BridgeForegroundService::class.java).apply {
                action = ACTION_TOGGLE_MUTE
            }
            context.startService(intent)
        }

        fun applyEffects(context: Context) {
            val intent = Intent(context, BridgeForegroundService::class.java).apply {
                action = ACTION_APPLY_EFFECTS
            }
            context.startService(intent)
        }
    }
}
