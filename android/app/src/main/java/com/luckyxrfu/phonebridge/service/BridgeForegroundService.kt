package com.luckyxrfu.phonebridge.service

import android.Manifest
import android.annotation.SuppressLint
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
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
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import com.luckyxrfu.phonebridge.MainActivity
import com.luckyxrfu.phonebridge.R
import com.luckyxrfu.phonebridge.audio.ImaAdpcmCodec
import com.luckyxrfu.phonebridge.audio.MicCaptureEngine
import com.luckyxrfu.phonebridge.audio.PlaybackCaptureEngine
import com.luckyxrfu.phonebridge.protocol.BridgeConstants
import com.luckyxrfu.phonebridge.protocol.BridgeFrameCodec
import com.luckyxrfu.phonebridge.protocol.FrameType
import com.luckyxrfu.phonebridge.state.BridgeStateStore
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
import java.net.Socket
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

class BridgeForegroundService : Service() {

    private val running = AtomicBoolean(false)
    private val micEngine = MicCaptureEngine()
    private val playbackEngine = PlaybackCaptureEngine()
    private val writeLock = Any()
    private val clientSessionLock = Any()
    private val sessionSeq = AtomicLong(0)

    private var mediaProjection: MediaProjection? = null
    private var mediaProjectionCallback: MediaProjection.Callback? = null

    private val speakerMuteLock = Any()
    private var savedMusicVolume: Int? = null
    private var speakerMutedByBridge: Boolean = false

    private var serverSocket: ServerSocket? = null
    private var btServerSocket: BluetoothServerSocket? = null
    private var serverThread: Thread? = null
    private var btServerThread: Thread? = null
    private var beaconThread: Thread? = null
    private var clientThread: Thread? = null

    @Volatile
    private var activeSessionId: Long = 0
    @Volatile
    private var activeClientCloseable: Closeable? = null
    @Volatile
    private var activeClientOut: OutputStream? = null

    private var wakeLock: PowerManager.WakeLock? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        BridgeNotificationHelper.ensureChannel(this)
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
                BridgeStateStore.update { it.copy(phoneMuted = nextMuted) }
                sendControlEventToClient(
                    JSONObject().apply {
                        put("module", "mic")
                        put("event", "mute_changed")
                        put("phoneMuted", nextMuted)
                    }
                )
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
                playbackEngine.stop()
                applyPhoneSpeakerMute(false)
                BridgeStateStore.update {
                    it.copy(
                        playbackStreaming = false,
                        playbackRmsDb = -60f,
                        statusMessage = if (it.isStreaming) {
                            "手机麦运行中 · ${it.sampleRate}Hz (${it.clientLabel})"
                        } else if (it.clientConnected) {
                            "已关闭手机声 · 已连接电脑 (${it.clientLabel})"
                        } else {
                            "已关闭手机声"
                        }
                    )
                }
                releaseWakeLockIfIdle()
                sendControlEventToClient(
                    JSONObject().apply {
                        put("module", "playback")
                        put("event", "stopped")
                    }
                )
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
                val viaUsb = remoteHost == "127.0.0.1" || remoteHost == "::1"
                val label = if (viaUsb) "USB (ADB)" else "局域网 ($remoteHost)"

                launchClientSession(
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
            BridgeStateStore.update {
                it.copy(
                    serviceRunning = false,
                    statusMessage = "TCP 服务启动失败：${e.message}"
                )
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
                server = adapter.listenUsingRfcommWithServiceRecord("PhoneBridge", uuid)
                btServerSocket = server
                BridgeStateStore.update { it.copy(bluetoothReady = true) }

                val btSocket: BluetoothSocket = server.accept()
                try { server.close() } catch (_: Exception) {}
                btServerSocket = null

                val remoteName = try {
                    btSocket.remoteDevice?.name ?: "PC"
                } catch (_: Exception) {
                    "PC"
                }

                launchClientSession(
                    closeable = btSocket,
                    transportLabel = "蓝牙 ($remoteName)",
                    prepareStreams = {
                        Pair(btSocket.inputStream, btSocket.outputStream)
                    }
                )
            } catch (_: Exception) {
                try { server?.close() } catch (_: Exception) {}
                btServerSocket = null
                if (!running.get()) break
                try { Thread.sleep(1500) } catch (_: InterruptedException) { break }
            }
        }
        BridgeStateStore.update { it.copy(bluetoothReady = false) }
    }

    private fun launchClientSession(
        closeable: Closeable,
        transportLabel: String,
        prepareStreams: () -> Pair<InputStream, OutputStream>
    ) {
        val mySessionId = sessionSeq.incrementAndGet()
        synchronized(clientSessionLock) {
            // Cleanly stop previous mic, playback & socket before handing off to the new session
            activeSessionId = mySessionId
            micEngine.stop()
            playbackEngine.stop()
            applyPhoneSpeakerMute(false)
            releaseWakeLock()
            closeActiveClient()

            val prev = clientThread
            if (prev != null && prev.isAlive) {
                prev.interrupt()
                try { prev.join(400) } catch (_: Exception) {}
            }

            clientThread = Thread({
                handleClientSession(mySessionId, closeable, transportLabel, prepareStreams)
            }, "PhoneBridge-Client-$mySessionId").apply {
                isDaemon = true
                start()
            }
        }
    }

    private fun handleClientSession(
        sessionId: Long,
        closeable: Closeable,
        transportLabel: String,
        prepareStreams: () -> Pair<InputStream, OutputStream>
    ) {
        try {
            val (rawIn, rawOut) = prepareStreams()
            val out = BufferedOutputStream(rawOut, 8192)
            val input = DataInputStream(BufferedInputStream(rawIn, 8192))

            if (activeSessionId != sessionId) {
                try { closeable.close() } catch (_: Exception) {}
                return
            }

            activeClientCloseable = closeable
            activeClientOut = out

            BridgeStateStore.update {
                it.copy(
                    clientConnected = true,
                    clientLabel = transportLabel,
                    statusMessage = "已连接电脑 · $transportLabel"
                )
            }
            refreshNotification()

            // Send HELLO handshake
            val hello = BridgeFrameCodec.buildHelloJson(
                deviceName = deviceDisplayName(),
                lanIps = NetworkUtils.getLocalIpv4Addresses()
            )
            synchronized(writeLock) {
                BridgeFrameCodec.writeJson(out, FrameType.HELLO, hello)
            }

            // Read control frames from PC
            while (running.get() && activeSessionId == sessionId) {
                val frame = BridgeFrameCodec.readFrame(input) ?: break
                if (frame.type == FrameType.CONTROL) {
                    val json = JSONObject(String(frame.payload, Charsets.UTF_8))
                    handleControlMessage(sessionId, json)
                }
            }
        } catch (_: Exception) {
            // Client disconnected or network reset
        } finally {
            try { closeable.close() } catch (_: Exception) {}
            if (activeSessionId == sessionId) {
                micEngine.stop()
                playbackEngine.stop()
                applyPhoneSpeakerMute(false)
                releaseWakeLock()
                closeActiveClient()
                BridgeStateStore.update {
                    it.copy(
                        clientConnected = false,
                        clientLabel = "",
                        isStreaming = false,
                        playbackStreaming = false,
                        rmsDb = -60f,
                        playbackRmsDb = -60f,
                        statusMessage = if (running.get()) "电脑已断开，等待重新连接…" else "服务已停止"
                    )
                }
                refreshNotification()
            }
        }
    }

    private fun handleControlMessage(sessionId: Long, json: JSONObject) {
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
            sendControlEventToClient(pong)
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
                    startMicStreaming(sessionId, sampleRate, source, frameMs)
                }

                "stop" -> {
                    micEngine.stop()
                    BridgeStateStore.update {
                        it.copy(
                            isStreaming = false,
                            rmsDb = -60f,
                            statusMessage = if (it.playbackStreaming) "仅手机声音传输中（已关闭麦克风）" else "已暂停麦克风采集"
                        )
                    }
                    releaseWakeLockIfIdle()
                    sendControlEventToClient(
                        JSONObject().apply {
                            put("module", "mic")
                            put("event", "stopped")
                        }
                    )
                    refreshNotification()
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
                    startPlaybackStreaming(sessionId, sampleRate, channels, frameMs, codec)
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
                    playbackEngine.stop()
                    applyPhoneSpeakerMute(false)
                    BridgeStateStore.update {
                        it.copy(
                            playbackStreaming = false,
                            playbackRmsDb = -60f,
                            statusMessage = if (it.isStreaming) {
                                "手机麦运行中 · ${it.sampleRate}Hz (${it.clientLabel})"
                            } else {
                                "已关闭手机声 · 已连接电脑 (${it.clientLabel})"
                            }
                        )
                    }
                    releaseWakeLockIfIdle()
                    sendControlEventToClient(
                        JSONObject().apply {
                            put("module", "playback")
                            put("event", "stopped")
                        }
                    )
                    refreshNotification()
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
                    playbackEngine.stop()
                    applyPhoneSpeakerMute(false)
                    mediaProjection = null
                    mediaProjectionCallback = null
                    BridgeStateStore.update {
                        it.copy(
                            playbackAuthorized = false,
                            playbackStreaming = false,
                            playbackRmsDb = -60f,
                            statusMessage = if (it.isStreaming) "手机麦运行中 · 手机声授权已失效" else "手机声共享已停止"
                        )
                    }
                    releaseWakeLockIfIdle()
                    sendControlEventToClient(
                        JSONObject().apply {
                            put("module", "playback")
                            put("event", "stopped")
                        }
                    )
                    refreshNotification()
                }
            }
            proj.registerCallback(cb, Handler(Looper.getMainLooper()))
            mediaProjection = proj
            mediaProjectionCallback = cb
            BridgeStateStore.update { it.copy(playbackAuthorized = true) }

            // Notify PC that phone audio playback capture is now authorized and ready
            sendControlEventToClient(
                JSONObject().apply {
                    put("module", "playback")
                    put("event", "ready")
                }
            )
        } catch (e: Exception) {
            BridgeStateStore.update {
                it.copy(playbackAuthorized = false, statusMessage = "共享手机声音授权失败：${e.message}")
            }
        }
    }

    private fun releaseMediaProjection() {
        playbackEngine.stop()
        applyPhoneSpeakerMute(false)
        val proj = mediaProjection
        val cb = mediaProjectionCallback
        mediaProjection = null
        mediaProjectionCallback = null
        if (proj != null) {
            try {
                if (cb != null) proj.unregisterCallback(cb)
                proj.stop()
            } catch (_: Exception) {}
        }
        BridgeStateStore.update { it.copy(playbackAuthorized = false, playbackStreaming = false) }
    }

    private fun startPlaybackStreaming(
        sessionId: Long,
        sampleRate: Int,
        channels: Int,
        frameMs: Int,
        codec: String = "pcm"
    ) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) {
            sendControlEventToClient(
                JSONObject().apply {
                    put("module", "playback")
                    put("event", "error")
                    put("message", "手机系统低于 Android 10，不支持内录播放")
                }
            )
            return
        }

        val proj = mediaProjection
        if (proj == null) {
            sendControlEventToClient(
                JSONObject().apply {
                    put("module", "playback")
                    put("event", "need_permission")
                    put("message", "请在手机「手机互联」界面点一次「手机声」授权共享")
                }
            )
            return
        }

        val useAdpcm = codec.equals("adpcm", ignoreCase = true)
        val started = playbackEngine.start(
            mediaProjection = proj,
            sampleRate = sampleRate,
            channels = channels,
            frameMs = frameMs,
            onFrame = { seq, pcm, len ->
                if (activeSessionId != sessionId) throw IllegalStateException("Session superseded")
                val out = activeClientOut ?: throw IllegalStateException("No active PC client")
                if (useAdpcm) {
                    val adpcm = ImaAdpcmCodec.encodeFromPcm16(pcm, len, channels)
                    synchronized(writeLock) {
                        BridgeFrameCodec.writePhoneAudioAdpcm(out, seq, adpcm, adpcm.size)
                    }
                } else {
                    synchronized(writeLock) {
                        BridgeFrameCodec.writePhoneAudioPcm(out, seq, pcm, len)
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
                applyPhoneSpeakerMute(false)
                BridgeStateStore.update {
                    it.copy(
                        playbackStreaming = false,
                        playbackRmsDb = -60f,
                        statusMessage = msg
                    )
                }
                releaseWakeLockIfIdle()
                sendControlEventToClient(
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
                it.copy(
                    playbackStreaming = true,
                    playbackSampleRate = sampleRate,
                    playbackFrameMs = frameMs,
                    statusMessage = if (it.isStreaming) {
                        "手机麦 + 手机声运行中 (${it.clientLabel})"
                    } else {
                        "手机声运行中 · ${sampleRate / 1000}kHz 立体声 (${it.clientLabel})"
                    }
                )
            }
            sendControlEventToClient(
                JSONObject().apply {
                    put("module", "playback")
                    put("event", "started")
                    put("sampleRate", sampleRate)
                    put("channels", channels)
                }
            )
            refreshNotification()
        }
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

    private fun startMicStreaming(sessionId: Long, sampleRate: Int, source: String, frameMs: Int) {
        if (!hasRecordPermission()) {
            sendControlEventToClient(
                JSONObject().apply {
                    put("module", "mic")
                    put("event", "error")
                    put("message", "手机端缺少录音权限，请在手机 App 授权")
                }
            )
            return
        }

        val current = BridgeStateStore.current
        micEngine.muted = current.phoneMuted

        val started = micEngine.start(
            sampleRate = sampleRate,
            sourceName = source,
            frameMs = frameMs,
            enableNs = current.enableNs,
            enableAec = current.enableAec,
            enableAgc = current.enableAgc,
            onFrame = { seq, pcm, len ->
                if (activeSessionId != sessionId) throw IllegalStateException("Session superseded")
                val out = activeClientOut ?: throw IllegalStateException("No active PC client")
                synchronized(writeLock) {
                    BridgeFrameCodec.writeMicPcm(out, seq, pcm, len)
                }
                if ((seq and 31) == 0) {
                    BridgeStateStore.update { it.copy(micFramesSent = seq.toLong() + 1L) }
                }
            },
            onLevelDb = { db ->
                BridgeStateStore.update { it.copy(rmsDb = db) }
            },
            onError = { msg ->
                BridgeStateStore.update { it.copy(isStreaming = false, statusMessage = msg) }
                sendControlEventToClient(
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
                it.copy(
                    isStreaming = true,
                    sampleRate = sampleRate,
                    frameMs = frameMs,
                    audioSource = source,
                    micFramesSent = 0L,
                    statusMessage = "麦克风传输中 · ${sampleRate}Hz / ${frameMs}ms (${it.clientLabel})"
                )
            }
            sendControlEventToClient(
                JSONObject().apply {
                    put("module", "mic")
                    put("event", "started")
                    put("sampleRate", sampleRate)
                    put("source", source)
                    put("phoneMuted", current.phoneMuted)
                }
            )
            refreshNotification()
        }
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

    private fun sendControlEventToClient(json: JSONObject) {
        val out = activeClientOut ?: return
        try {
            synchronized(writeLock) {
                BridgeFrameCodec.writeJson(out, FrameType.CONTROL, json)
            }
        } catch (_: Exception) {
            // Ignore write errors on closing socket
        }
    }

    private fun stopBridge() {
        running.set(false)
        activeSessionId = sessionSeq.incrementAndGet()
        micEngine.stop()
        releaseMediaProjection()
        releaseWakeLock()
        closeActiveClient()

        try { serverSocket?.close() } catch (_: Exception) {}
        serverSocket = null
        try { btServerSocket?.close() } catch (_: Exception) {}
        btServerSocket = null

        beaconThread?.interrupt()
        serverThread?.interrupt()
        btServerThread?.interrupt()
        clientThread?.interrupt()
        beaconThread = null
        serverThread = null
        btServerThread = null
        clientThread = null

        BridgeStateStore.update {
            it.copy(
                serviceRunning = false,
                clientConnected = false,
                clientLabel = "",
                isStreaming = false,
                bluetoothReady = false,
                rmsDb = -60f,
                statusMessage = if (it.usbExclusiveAudioActive) {
                    "手机声音正通过电脑播音（USB 独占 · 外放已静音）"
                } else {
                    "服务已停止"
                }
            )
        }
        try { stopForeground(STOP_FOREGROUND_REMOVE) } catch (_: Exception) {}
        BridgeNotificationHelper.updateOrCancelNotification(this)
    }

    private fun closeActiveClient() {
        activeClientOut = null
        val c = activeClientCloseable
        activeClientCloseable = null
        try { c?.close() } catch (_: Exception) {}
    }

    private fun acquireWakeLock() {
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

    private fun releaseWakeLock() {
        try {
            if (wakeLock?.isHeld == true) {
                wakeLock?.release()
            }
        } catch (_: Exception) {
            // Ignore
        }
        wakeLock = null
    }

    private fun releaseWakeLockIfIdle() {
        val s = BridgeStateStore.current
        if (!s.isStreaming && !s.playbackStreaming) {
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
