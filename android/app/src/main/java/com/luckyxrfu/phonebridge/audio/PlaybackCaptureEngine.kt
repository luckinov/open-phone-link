package com.luckyxrfu.phonebridge.audio

import android.annotation.SuppressLint
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioPlaybackCaptureConfiguration
import android.media.AudioRecord
import android.media.projection.MediaProjection
import android.os.Build
import android.os.Process
import java.util.concurrent.atomic.AtomicBoolean

class PlaybackCaptureEngine {

    private val running = AtomicBoolean(false)
    private var captureThread: Thread? = null
    private var audioRecord: AudioRecord? = null

    @SuppressLint("MissingPermission")
    fun start(
        mediaProjection: MediaProjection,
        sampleRate: Int,
        channels: Int,
        frameMs: Int,
        onFrame: (seq: Int, pcm: ByteArray, length: Int) -> Unit,
        onError: (message: String) -> Unit
    ): Boolean {
        stop()

        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) {
            onError("手机系统版本低于 Android 10，不支持内部播放音频捕获")
            return false
        }

        val channelMask = if (channels == 2) AudioFormat.CHANNEL_IN_STEREO else AudioFormat.CHANNEL_IN_MONO
        val encoding = AudioFormat.ENCODING_PCM_16BIT

        val minBuf = AudioRecord.getMinBufferSize(sampleRate, channelMask, encoding)
        if (minBuf <= 0) {
            onError("当前设备不支持 ${sampleRate}Hz ${channels}ch 音频内录")
            return false
        }

        val clampedFrameMs = frameMs.coerceIn(5, 40)
        val frameSamples = (sampleRate * clampedFrameMs) / 1000
        val frameBytes = frameSamples * channels * 2
        val recordBufSize = if (clampedFrameMs <= 10) {
            maxOf(minBuf, frameBytes * 2)
        } else {
            maxOf(minBuf * 2, frameBytes * 4)
        }

        val captureConfig = AudioPlaybackCaptureConfiguration.Builder(mediaProjection)
            .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
            .addMatchingUsage(AudioAttributes.USAGE_GAME)
            .addMatchingUsage(AudioAttributes.USAGE_UNKNOWN)
            .build()

        val audioFormat = AudioFormat.Builder()
            .setEncoding(encoding)
            .setSampleRate(sampleRate)
            .setChannelMask(channelMask)
            .build()

        val recorder = try {
            AudioRecord.Builder()
                .setAudioFormat(audioFormat)
                .setBufferSizeInBytes(recordBufSize)
                .setAudioPlaybackCaptureConfig(captureConfig)
                .build()
        } catch (e: Exception) {
            onError("创建系统音频内录失败：${e.message}")
            return false
        }

        if (recorder.state != AudioRecord.STATE_INITIALIZED) {
            recorder.release()
            onError("系统音频内录初始化失败，请重新授权「共享手机声音」")
            return false
        }

        audioRecord = recorder
        try {
            recorder.startRecording()
        } catch (e: Exception) {
            stop()
            onError("启动系统音频内录失败：${e.message}")
            return false
        }

        running.set(true)
        captureThread = Thread({
            Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO)
            val buffer = ByteArray(frameBytes)
            var seq = 0

            while (running.get()) {
                var offset = 0
                while (offset < frameBytes && running.get()) {
                    val read = recorder.read(buffer, offset, frameBytes - offset)
                    if (read > 0) {
                        offset += read
                    } else if (read < 0) {
                        onError("系统音频读取异常 ($read)")
                        running.set(false)
                        break
                    }
                }

                if (!running.get() || offset <= 0) break

                try {
                    onFrame(seq++, buffer, offset)
                } catch (_: Exception) {
                    running.set(false)
                    break
                }
            }
        }, "PhoneBridge-PlaybackCapture").apply {
            isDaemon = true
            start()
        }

        return true
    }

    fun stop() {
        running.set(false)
        val rec = audioRecord
        val thread = captureThread
        audioRecord = null
        captureThread = null
        try { rec?.stop() } catch (_: Exception) {}
        try { thread?.join(1500) } catch (_: Exception) {}
        if (thread == null || !thread.isAlive) {
            try { rec?.release() } catch (_: Exception) {}
        }
    }
}
