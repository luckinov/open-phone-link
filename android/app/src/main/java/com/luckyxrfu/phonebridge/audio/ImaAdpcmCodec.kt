package com.luckyxrfu.phonebridge.audio

/**
 * Stateless-per-frame stereo/mono 4-bit IMA-ADPCM encoder (4:1 compression).
 * Allows full 48kHz stereo phone audio to stream over Bluetooth Classic RFCOMM at only 384 kbps
 * with zero inter-frame error drift and sub-millisecond CPU cost.
 */
object ImaAdpcmCodec {

    private val INDEX_TABLE = intArrayOf(
        -1, -1, -1, -1, 2, 4, 6, 8,
        -1, -1, -1, -1, 2, 4, 6, 8
    )

    private val STEP_TABLE = intArrayOf(
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17,
        19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
        50, 55, 60, 66, 73, 80, 88, 97, 107, 118,
        130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
        337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
        876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066,
        2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358,
        5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
        15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
    )

    fun encodeFromPcm16(pcm: ByteArray, length: Int, channels: Int): ByteArray {
        val frameStride = channels * 2
        val totalSamplesPerCh = length / frameStride
        if (totalSamplesPerCh <= 0 || channels !in 1..2) return ByteArray(0)

        val predictors = IntArray(channels)
        val indices = IntArray(channels)
        val headerBytes = channels * 4
        val encodedNibbles = (totalSamplesPerCh - 1) * channels
        val dataBytes = (encodedNibbles + 1) / 2
        val out = ByteArray(headerBytes + dataBytes)

        // Write initial sample & seed step index per channel
        for (ch in 0 until channels) {
            val s0 = readInt16Le(pcm, ch * 2)
            predictors[ch] = s0
            // Seed initial index from first delta to avoid transient ramp on loud frames
            val s1 = if (totalSamplesPerCh > 1) readInt16Le(pcm, frameStride + ch * 2) else s0
            val firstDelta = kotlin.math.abs(s1 - s0)
            var bestIdx = 0
            while (bestIdx < 88 && STEP_TABLE[bestIdx] < firstDelta) {
                bestIdx++
            }
            indices[ch] = bestIdx

            val hdr = ch * 4
            out[hdr] = (s0 and 0xFF).toByte()
            out[hdr + 1] = ((s0 shr 8) and 0xFF).toByte()
            out[hdr + 2] = bestIdx.toByte()
            out[hdr + 3] = 0
        }

        var nibblePos = 0
        for (s in 1 until totalSamplesPerCh) {
            val baseOffset = s * frameStride
            for (ch in 0 until channels) {
                val sample = readInt16Le(pcm, baseOffset + ch * 2)
                var diff = sample - predictors[ch]
                var nibble = 0
                if (diff < 0) {
                    nibble = 8
                    diff = -diff
                }

                val step = STEP_TABLE[indices[ch]]
                var delta = step shr 3
                var rem = diff
                if (rem >= step) {
                    nibble = nibble or 4
                    rem -= step
                    delta += step
                }
                if (rem >= (step shr 1)) {
                    nibble = nibble or 2
                    rem -= (step shr 1)
                    delta += (step shr 1)
                }
                if (rem >= (step shr 2)) {
                    nibble = nibble or 1
                    delta += (step shr 2)
                }

                val pred = (predictors[ch] + if ((nibble and 8) != 0) -delta else delta)
                    .coerceIn(-32768, 32767)
                predictors[ch] = pred
                indices[ch] = (indices[ch] + INDEX_TABLE[nibble]).coerceIn(0, 88)

                val outByteIdx = headerBytes + (nibblePos shr 1)
                if ((nibblePos and 1) == 0) {
                    out[outByteIdx] = (nibble and 0x0F).toByte()
                } else {
                    out[outByteIdx] = (out[outByteIdx].toInt() or ((nibble and 0x0F) shl 4)).toByte()
                }
                nibblePos++
            }
        }

        return out
    }

    private fun readInt16Le(buf: ByteArray, offset: Int): Int {
        val lo = buf[offset].toInt() and 0xFF
        val hi = buf[offset + 1].toInt()
        return ((hi shl 8) or lo).toShort().toInt()
    }
}
