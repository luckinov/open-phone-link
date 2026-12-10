using System.Buffers.Binary;

namespace PhoneBridgePc.Services;

/// <summary>
/// Stateless-per-frame stereo/mono 4-bit IMA-ADPCM decoder (4:1 compression).
/// Frame layout:
///   - For each channel (ch = 0..channels-1):
///       int16 LE initial sample (first PCM sample of frame)
///       byte   initial step index (0..88)
///       byte   reserved (0)
///   - Followed by nibble pairs (low nibble first, high nibble second) encoding subsequent samples,
///     interleaved across channels (L, R, L, R, ...).
/// </summary>
public static class ImaAdpcmCodec
{
    private static readonly int[] IndexTable =
    {
        -1, -1, -1, -1, 2, 4, 6, 8,
        -1, -1, -1, -1, 2, 4, 6, 8
    };

    private static readonly int[] StepTable =
    {
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17,
        19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
        50, 55, 60, 66, 73, 80, 88, 97, 107, 118,
        130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
        337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
        876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066,
        2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358,
        5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
        15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
    };

    public static byte[] DecodeToPcm16(byte[] payload, int offset, int length, int channels)
    {
        if (channels is < 1 or > 2) return Array.Empty<byte>();
        var headerBytes = channels * 4;
        if (length < headerBytes) return Array.Empty<byte>();

        var predictors = new int[channels];
        var indices = new int[channels];
        for (var ch = 0; ch < channels; ch++)
        {
            var pos = offset + ch * 4;
            predictors[ch] = BinaryPrimitives.ReadInt16LittleEndian(payload.AsSpan(pos, 2));
            indices[ch] = Math.Clamp((int)payload[pos + 2], 0, 88);
        }

        var dataBytes = length - headerBytes;
        var totalNibbles = dataBytes * 2;
        var encodedSamplesPerCh = totalNibbles / channels;
        var totalSamplesPerCh = 1 + encodedSamplesPerCh;
        var pcm = new byte[totalSamplesPerCh * channels * 2];

        var outPos = 0;
        for (var ch = 0; ch < channels; ch++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(outPos, 2), (short)predictors[ch]);
            outPos += 2;
        }

        var dataStart = offset + headerBytes;
        var nibbleIdx = 0;
        for (var s = 0; s < encodedSamplesPerCh; s++)
        {
            for (var ch = 0; ch < channels; ch++)
            {
                var byteVal = payload[dataStart + (nibbleIdx >> 1)];
                var nibble = (nibbleIdx & 1) == 0 ? (byteVal & 0x0F) : ((byteVal >> 4) & 0x0F);
                nibbleIdx++;

                var step = StepTable[indices[ch]];
                var diff = step >> 3;
                if ((nibble & 1) != 0) diff += step >> 2;
                if ((nibble & 2) != 0) diff += step >> 1;
                if ((nibble & 4) != 0) diff += step;
                if ((nibble & 8) != 0) diff = -diff;

                var pred = Math.Clamp(predictors[ch] + diff, -32768, 32767);
                predictors[ch] = pred;
                indices[ch] = Math.Clamp(indices[ch] + IndexTable[nibble], 0, 88);

                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(outPos, 2), (short)pred);
                outPos += 2;
            }
        }

        return pcm;
    }
}
