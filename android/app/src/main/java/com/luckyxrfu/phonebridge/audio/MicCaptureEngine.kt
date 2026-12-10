package com.luckyxrfu.phonebridge.audio

import android.annotation.SuppressLint
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaRecorder
import android.media.audiofx.AcousticEchoCanceler
import android.media.audiofx.AutomaticGainControl
import android.media.audiofx.NoiseSuppressor
import android.os.Process
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.math.log10
import kotlin.math.sqrt

class MicCaptureEngine {

    private val running = AtomicBoolean(false)
    @Volatile
    var muted: Boolean = false

    private var captureThread: Thread? = null
    private var audioRecord: AudioRecord? = null
    private var ns: NoiseSuppressor? = null
    private var aec: AcousticEchoCanceler? = null
    private var agc: AutomaticGainControl? = null

    @SuppressLint("MissingPermission")
    fun start(
        sampleRate: Int,
        sourceName: String,
        frameMs: Int,
        enableNs: Boolean,
        enableAec: Boolean,
        enableAgc: Boolean,
        onFrame: (seq: Int, pcm: ByteArray, length: Int) -> Unit,
        onLevelDb: (rmsDb: Float) -> Unit,
        onError: (message: String) -> Unit
    ): Boolean {
        stop()

        val audioSource = mapAudioSource(sourceName)
        val channelConfig = AudioFormat.CHANNEL_IN_MONO
        val encoding = AudioFormat.ENCODING_PCM_16BIT

        val minBuf = AudioRecord.getMinBufferSize(sampleRate, channelConfig, encoding)
        if (minBuf <= 0) {
            onError("当前设备不支持 ${sampleRate}Hz 采样率")
            return false
        }

        val clampedFrameMs = frameMs.coerceIn(5, 40)
        val frameSamples = (sampleRate * clampedFrameMs) / 1000
        val frameBytes = frameSamples * 2
        val recordBufSize = if (clampedFrameMs <= 10) {
            maxOf(minBuf, frameBytes * 2)
        } else {
            maxOf(minBuf * 2, frameBytes * 4)
        }

        val recorder = try {
            AudioRecord(audioSource, sampleRate, channelConfig, encoding, recordBufSize)
        } catch (e: Exception) {
            onError("创建 AudioRecord 失败：${e.message}")
            return false
        }

        if (recorder.state != AudioRecord.STATE_INITIALIZED) {
            recorder.release()
            onError("麦克风初始化失败，请确认已授予录音权限且未被其他通话独占")
            return false
        }

        audioRecord = recorder
        attachEffects(recorder.audioSessionId, enableNs, enableAec, enableAgc)

        try {
            recorder.startRecording()
        } catch (e: Exception) {
            stop()
            onError("启动录音失败：${e.message}")
            return false
        }

        running.set(true)
        captureThread = Thread({
            Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO)
            val buffer = ByteArray(frameBytes)
            var seq = 0
            var levelCounter = 0

            while (running.get()) {
                var offset = 0
                while (offset < frameBytes && running.get()) {
                    val read = recorder.read(buffer, offset, frameBytes - offset)
                    if (read > 0) {
                        offset += read
                    } else if (read < 0) {
                        onError("AudioRecord 读取异常 ($read)")
                        running.set(false)
                        break
                    }
                }

                if (!running.get() || offset <= 0) break

                if (muted) {
                    buffer.fill(0, 0, offset)
                }

                levelCounter++
                if (levelCounter >= 3) {
                    levelCounter = 0
                    onLevelDb(computeRmsDb(buffer, offset))
                }

                try {
                    onFrame(seq++, buffer, offset)
                } catch (_: Exception) {
                    // Socket closed by client or network error
                    running.set(false)
                    break
                }
            }
            onLevelDb(-60f)
        }, "PhoneBridge-MicCapture").apply {
            isDaemon = true
            start()
        }

        return true
    }

    fun updateEffects(enableNs: Boolean, enableAec: Boolean, enableAgc: Boolean) {
        try { ns?.enabled = enableNs } catch (_: Exception) {}
        try { aec?.enabled = enableAec } catch (_: Exception) {}
        try { agc?.enabled = enableAgc } catch (_: Exception) {}
    }

    fun stop() {
        running.set(false)
        val rec = audioRecord
        val thread = captureThread
        audioRecord = null
        captureThread = null
        try { rec?.stop() } catch (_: Exception) {}
        try { thread?.join(1500) } catch (_: Exception) {}

        releaseEffects()
        if (thread == null || !thread.isAlive) {
            try { rec?.release() } catch (_: Exception) {}
        }
    }

    private fun attachEffects(sessionId: Int, enableNs: Boolean, enableAec: Boolean, enableAgc: Boolean) {
        releaseEffects()
        if (NoiseSuppressor.isAvailable()) {
            try {
                ns = NoiseSuppressor.create(sessionId)?.apply { enabled = enableNs }
            } catch (_: Exception) {}
        }
        if (AcousticEchoCanceler.isAvailable()) {
            try {
                aec = AcousticEchoCanceler.create(sessionId)?.apply { enabled = enableAec }
            } catch (_: Exception) {}
        }
        if (AutomaticGainControl.isAvailable()) {
            try {
                agc = AutomaticGainControl.create(sessionId)?.apply { enabled = enableAgc }
            } catch (_: Exception) {}
        }
    }

    private fun releaseEffects() {
        try { ns?.release() } catch (_: Exception) {}
        try { aec?.release() } catch (_: Exception) {}
        try { agc?.release() } catch (_: Exception) {}
        ns = null
        aec = null
        agc = null
    }

    companion object {
        fun mapAudioSource(name: String): Int = when (name.lowercase()) {
            "mic" -> MediaRecorder.AudioSource.MIC
            "voice_recognition" -> MediaRecorder.AudioSource.VOICE_RECOGNITION
            "unprocessed" -> MediaRecorder.AudioSource.UNPROCESSED
            else -> MediaRecorder.AudioSource.VOICE_COMMUNICATION
        }

        private fun computeRmsDb(pcm16Le: ByteArray, length: Int): Float {
            val samples = length / 2
            if (samples <= 0) return -60f
            var sumSq = 0.0
            var i = 0
            while (i + 1 < length) {
                val lo = pcm16Le[i].toInt() and 0xFF
                val hi = pcm16Le[i + 1].toInt()
                val s = ((hi shl 8) or lo).toShort().toDouble() / 32768.0
                sumSq += s * s
                i += 2
            }
            val rms = sqrt(sumSq / samples)
            return if (rms > 1e-5) {
                (20.0 * log10(rms)).toFloat().coerceIn(-60f, 0f)
            } else {
                -60f
            }
        }
    }
}
