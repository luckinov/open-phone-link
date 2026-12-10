package com.luckyxrfu.phonebridge.protocol

import org.json.JSONArray
import org.json.JSONObject
import java.io.DataInputStream
import java.io.EOFException
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder

object BridgeConstants {
    const val DEFAULT_TCP_PORT = 28860
    const val DISCOVERY_UDP_PORT = 28861
    const val PROTOCOL_VERSION = 1
    const val BLUETOOTH_RFCOMM_UUID = "8e7b4c20-6f3a-4b1e-9c2d-5a1f8e3d2b90"

    const val MAGIC_0: Byte = 'P'.code.toByte()
    const val MAGIC_1: Byte = 'B'.code.toByte()
    const val MAX_PAYLOAD_SIZE = 1024 * 1024
}

object FrameType {
    const val HELLO: Byte = 0x01
    const val CONTROL: Byte = 0x02
    const val MIC_PCM: Byte = 0x10

    // Reserved / active capability modules
    const val SPEAKER_PCM: Byte = 0x11
    const val PHONE_AUDIO_PCM: Byte = 0x12
    const val PHONE_AUDIO_ADPCM: Byte = 0x13
    const val CAMERA_H264: Byte = 0x20
    const val SENSOR_DATA: Byte = 0x30
    const val BLE_BRIDGE: Byte = 0x40
}

data class BridgeFrame(
    val type: Byte,
    val flags: Byte,
    val payload: ByteArray
)

object BridgeFrameCodec {

    fun writeFrame(
        out: OutputStream,
        type: Byte,
        payload: ByteArray,
        length: Int = payload.size,
        flags: Byte = 0
    ) {
        val header = ByteArray(8)
        header[0] = BridgeConstants.MAGIC_0
        header[1] = BridgeConstants.MAGIC_1
        header[2] = type
        header[3] = flags
        header[4] = ((length ushr 24) and 0xFF).toByte()
        header[5] = ((length ushr 16) and 0xFF).toByte()
        header[6] = ((length ushr 8) and 0xFF).toByte()
        header[7] = (length and 0xFF).toByte()

        out.write(header)
        if (length > 0) {
            out.write(payload, 0, length)
        }
        out.flush()
    }

    fun writeJson(out: OutputStream, type: Byte, json: JSONObject) {
        val bytes = json.toString().toByteArray(Charsets.UTF_8)
        writeFrame(out, type, bytes)
    }

    fun writeMicPcm(out: OutputStream, seq: Int, pcm: ByteArray, pcmLength: Int) {
        writePcmFrame(out, FrameType.MIC_PCM, seq, pcm, pcmLength)
    }

    fun writePhoneAudioPcm(out: OutputStream, seq: Int, pcm: ByteArray, pcmLength: Int) {
        writePcmFrame(out, FrameType.PHONE_AUDIO_PCM, seq, pcm, pcmLength)
    }

    fun writePhoneAudioAdpcm(out: OutputStream, seq: Int, adpcm: ByteArray, adpcmLength: Int = adpcm.size) {
        writePcmFrame(out, FrameType.PHONE_AUDIO_ADPCM, seq, adpcm, adpcmLength)
    }

    private fun writePcmFrame(out: OutputStream, type: Byte, seq: Int, pcm: ByteArray, pcmLength: Int) {
        val totalLen = 4 + pcmLength
        val headerAndSeq = ByteArray(12)
        headerAndSeq[0] = BridgeConstants.MAGIC_0
        headerAndSeq[1] = BridgeConstants.MAGIC_1
        headerAndSeq[2] = type
        headerAndSeq[3] = 0
        headerAndSeq[4] = ((totalLen ushr 24) and 0xFF).toByte()
        headerAndSeq[5] = ((totalLen ushr 16) and 0xFF).toByte()
        headerAndSeq[6] = ((totalLen ushr 8) and 0xFF).toByte()
        headerAndSeq[7] = (totalLen and 0xFF).toByte()
        headerAndSeq[8] = ((seq ushr 24) and 0xFF).toByte()
        headerAndSeq[9] = ((seq ushr 16) and 0xFF).toByte()
        headerAndSeq[10] = ((seq ushr 8) and 0xFF).toByte()
        headerAndSeq[11] = (seq and 0xFF).toByte()

        out.write(headerAndSeq)
        out.write(pcm, 0, pcmLength)
        out.flush()
    }

    fun readFrame(input: DataInputStream): BridgeFrame? {
        val header = ByteArray(8)
        try {
            input.readFully(header)
        } catch (_: EOFException) {
            return null
        }

        if (header[0] != BridgeConstants.MAGIC_0 || header[1] != BridgeConstants.MAGIC_1) {
            throw IllegalStateException("Invalid frame magic")
        }

        val type = header[2]
        val flags = header[3]
        val length = ByteBuffer.wrap(header, 4, 4).order(ByteOrder.BIG_ENDIAN).int
        if (length < 0 || length > BridgeConstants.MAX_PAYLOAD_SIZE) {
            throw IllegalStateException("Invalid payload length: $length")
        }

        val payload = ByteArray(length)
        if (length > 0) {
            try {
                input.readFully(payload)
            } catch (_: EOFException) {
                return null
            }
        }

        return BridgeFrame(type, flags, payload)
    }

    fun buildHelloJson(deviceName: String, lanIps: List<String>): JSONObject {
        return JSONObject().apply {
            put("deviceName", deviceName)
            put("version", BridgeConstants.PROTOCOL_VERSION)
            put("capabilities", JSONArray(listOf("mic", "playback")))
            put("lanIps", JSONArray(lanIps))
        }
    }

    fun buildDiscoveryBeacon(deviceName: String, tcpPort: Int): ByteArray {
        val obj = JSONObject().apply {
            put("app", "PhoneBridge")
            put("version", BridgeConstants.PROTOCOL_VERSION)
            put("deviceName", deviceName)
            put("tcpPort", tcpPort)
            put("capabilities", JSONArray(listOf("mic")))
        }
        return obj.toString().toByteArray(Charsets.UTF_8)
    }
}
