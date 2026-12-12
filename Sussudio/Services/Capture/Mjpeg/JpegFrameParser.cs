using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Sussudio.Services.Capture.Mjpeg;

internal enum JpegSubsampling : uint
{
    Yuv420 = 0,
    Yuv422 = 1,
    Yuv444 = 2,
}

internal readonly record struct JpegRestartIntervalSlice(uint ByteOffset, uint ByteLength);

/// <summary>
/// Prebuilt Huffman lookup table for both fast CPU sparse unpacking (11-bit LUT)
/// and GPU compute-shader restart-interval decoding (8-bit LUT + canonical tables).
/// </summary>
internal sealed class JpegHuffmanTable
{
    public const int FastBits = 11;
    public const int FastSize = 1 << FastBits;
    public const int FastMask = FastSize - 1;
    public const int GpuFastBits = 8;
    public const int GpuFastSize = 1 << GpuFastBits;
    public const int GpuTableStrideUints = 384; // 256 LUT + 17 maxCode + 17 valOffset + 64 packed vals + padding

    public static readonly JpegHuffmanTable DefaultDcLuma = Build(
        [0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0],
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11]);

    public static readonly JpegHuffmanTable DefaultDcChroma = Build(
        [0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0],
        [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11]);

    public static readonly JpegHuffmanTable DefaultAcLuma = Build(
        [0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 125],
        [
            0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12,
            0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07,
            0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xa1, 0x08,
            0x23, 0x42, 0xb1, 0xc1, 0x15, 0x52, 0xd1, 0xf0,
            0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0a, 0x16,
            0x17, 0x18, 0x19, 0x1a, 0x25, 0x26, 0x27, 0x28,
            0x29, 0x2a, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39,
            0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49,
            0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59,
            0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69,
            0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79,
            0x7a, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
            0x8a, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98,
            0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5, 0xa6, 0xa7,
            0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4, 0xb5, 0xb6,
            0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3, 0xc4, 0xc5,
            0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2, 0xd3, 0xd4,
            0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda, 0xe1, 0xe2,
            0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9, 0xea,
            0xf1, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8,
            0xf9, 0xfa
        ]);

    public static readonly JpegHuffmanTable DefaultAcChroma = Build(
        [0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 119],
        [
            0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21,
            0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71,
            0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91,
            0xa1, 0xb1, 0xc1, 0x09, 0x23, 0x33, 0x52, 0xf0,
            0x15, 0x62, 0x72, 0xd1, 0x0a, 0x16, 0x24, 0x34,
            0xe1, 0x25, 0xf1, 0x17, 0x18, 0x19, 0x1a, 0x26,
            0x27, 0x28, 0x29, 0x2a, 0x35, 0x36, 0x37, 0x38,
            0x39, 0x3a, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48,
            0x49, 0x4a, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58,
            0x59, 0x5a, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68,
            0x69, 0x6a, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78,
            0x79, 0x7a, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
            0x88, 0x89, 0x8a, 0x92, 0x93, 0x94, 0x95, 0x96,
            0x97, 0x98, 0x99, 0x9a, 0xa2, 0xa3, 0xa4, 0xa5,
            0xa6, 0xa7, 0xa8, 0xa9, 0xaa, 0xb2, 0xb3, 0xb4,
            0xb5, 0xb6, 0xb7, 0xb8, 0xb9, 0xba, 0xc2, 0xc3,
            0xc4, 0xc5, 0xc6, 0xc7, 0xc8, 0xc9, 0xca, 0xd2,
            0xd3, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8, 0xd9, 0xda,
            0xe2, 0xe3, 0xe4, 0xe5, 0xe6, 0xe7, 0xe8, 0xe9,
            0xea, 0xf2, 0xf3, 0xf4, 0xf5, 0xf6, 0xf7, 0xf8,
            0xf9, 0xfa
        ]);

    public readonly ushort[] FastLut;
    public readonly int[] MaxCode;
    public readonly int[] ValOffset;
    public readonly byte[] HuffVal; // Always 256 bytes so corrupted codes cannot read out-of-bounds.
    public readonly uint[] GpuPacked;
    public readonly ulong ContentHash;
    private readonly byte[] _rawBitsAndVals;

    private JpegHuffmanTable(
        ushort[] fastLut,
        int[] maxCode,
        int[] valOffset,
        byte[] huffVal,
        uint[] gpuPacked,
        ulong contentHash,
        byte[] rawBitsAndVals)
    {
        FastLut = fastLut;
        MaxCode = maxCode;
        ValOffset = valOffset;
        HuffVal = huffVal;
        GpuPacked = gpuPacked;
        ContentHash = contentHash;
        _rawBitsAndVals = rawBitsAndVals;
    }

    public bool MatchesRaw(ReadOnlySpan<byte> bits16, ReadOnlySpan<byte> vals)
    {
        if (_rawBitsAndVals.Length != 16 + vals.Length)
        {
            return false;
        }

        return bits16.SequenceEqual(_rawBitsAndVals.AsSpan(0, 16)) &&
               vals.SequenceEqual(_rawBitsAndVals.AsSpan(16));
    }

    public static ulong ComputeHash(ReadOnlySpan<byte> bits16, ReadOnlySpan<byte> vals)
    {
        var hash = 14695981039346656037UL;
        for (var i = 0; i < bits16.Length; i++)
        {
            hash ^= bits16[i];
            hash *= 1099511628211UL;
        }

        for (var i = 0; i < vals.Length; i++)
        {
            hash ^= vals[i];
            hash *= 1099511628211UL;
        }

        return hash;
    }

    public static JpegHuffmanTable Build(ReadOnlySpan<byte> bits16, ReadOnlySpan<byte> vals)
    {
        var fast = new ushort[FastSize];
        var gpuPacked = new uint[GpuTableStrideUints];
        var maxCode = new int[17];
        var valOffset = new int[17];
        var huffVal = new byte[256];
        vals[..Math.Min(vals.Length, 256)].CopyTo(huffVal);

        maxCode[0] = -1;
        var code = 0;
        var idx = 0;
        for (var len = 1; len <= 16; len++)
        {
            var countAtLen = bits16[len - 1];
            if (countAtLen == 0)
            {
                maxCode[len] = -1;
            }
            else
            {
                valOffset[len] = idx - code;
                for (var k = 0; k < countAtLen; k++)
                {
                    var sym = idx < vals.Length ? vals[idx] : (byte)0;
                    idx++;

                    if (len <= FastBits)
                    {
                        var shift = FastBits - len;
                        var start = code << shift;
                        var span = 1 << shift;
                        var entry = (ushort)(sym | (len << 8));
                        if (start >= 0 && start + span <= FastSize)
                        {
                            for (var m = 0; m < span; m++)
                            {
                                fast[start + m] = entry;
                            }
                        }
                    }

                    if (len <= GpuFastBits)
                    {
                        var shift = GpuFastBits - len;
                        var start = code << shift;
                        var span = 1 << shift;
                        var entry = (uint)(sym | (len << 8));
                        if (start >= 0 && start + span <= GpuFastSize)
                        {
                            for (var m = 0; m < span; m++)
                            {
                                gpuPacked[start + m] = entry;
                            }
                        }
                    }

                    code++;
                }

                maxCode[len] = code - 1;
            }

            code <<= 1;
        }

        for (var len = 0; len <= 16; len++)
        {
            gpuPacked[256 + len] = unchecked((uint)maxCode[len]);
            gpuPacked[256 + 17 + len] = unchecked((uint)valOffset[len]);
        }

        for (var i = 0; i < 64; i++)
        {
            var baseIdx = i * 4;
            gpuPacked[256 + 34 + i] =
                huffVal[baseIdx] |
                ((uint)huffVal[baseIdx + 1] << 8) |
                ((uint)huffVal[baseIdx + 2] << 16) |
                ((uint)huffVal[baseIdx + 3] << 24);
        }

        var raw = new byte[16 + vals.Length];
        bits16.CopyTo(raw.AsSpan(0, 16));
        vals.CopyTo(raw.AsSpan(16));

        return new JpegHuffmanTable(
            fast,
            maxCode,
            valOffset,
            huffVal,
            gpuPacked,
            ComputeHash(bits16, vals),
            raw);
    }
}

/// <summary>
/// Reusable per-worker parsed JPEG header and cached Huffman table set.
/// </summary>
internal sealed class JpegParsedFrameHeader
{
    public int Width;
    public int Height;
    public int RestartInterval;
    public int ScanOffset;
    public int ScanLength;
    public JpegSubsampling Subsampling;
    public int McusX;
    public int McusY;
    public int TotalMcus;
    public int BlocksPerMcu;
    public int TotalBlocks;
    public ulong HuffmanSetHash;

    // Quantization tables in raster 8x8 order: [tableId 0..3, rasterIdx 0..63].
    public readonly int[] QuantTables = new int[4 * 64];
    public readonly bool[] QuantTableDefined = new bool[4];

    // Component descriptors (0=Y, 1=Cb, 2=Cr).
    public readonly int[] CompId = new int[3];
    public readonly int[] CompH = new int[3];
    public readonly int[] CompV = new int[3];
    public readonly int[] CompQt = new int[3];
    public readonly int[] CompDcTbl = new int[3];
    public readonly int[] CompAcTbl = new int[3];

    // Active Huffman tables for this frame: 0..3 = DC 0..3, 4..7 = AC 0..3.
    public readonly JpegHuffmanTable[] ActiveTables = new JpegHuffmanTable[8];

    // Last custom Huffman table seen in each slot across frames so per-frame DHT markers
    // with identical tables reuse the already-built 11-bit LUT without reallocating.
    public readonly JpegHuffmanTable?[] CachedCustomTables = new JpegHuffmanTable?[8];

    public readonly List<JpegRestartIntervalSlice> RestartIntervals = new(512);

    public JpegParsedFrameHeader()
    {
        ResetToDefaults();
    }

    public void ResetToDefaults()
    {
        Width = 0;
        Height = 0;
        RestartInterval = 0;
        ScanOffset = 0;
        ScanLength = 0;
        Subsampling = JpegSubsampling.Yuv420;
        McusX = 0;
        McusY = 0;
        TotalMcus = 0;
        BlocksPerMcu = 6;
        TotalBlocks = 0;
        HuffmanSetHash = 0;
        Array.Clear(QuantTableDefined);
        RestartIntervals.Clear();

        // Standard JPEG Annex K defaults for UVC MJPEG frames that omit DHT.
        ActiveTables[0] = JpegHuffmanTable.DefaultDcLuma;
        ActiveTables[1] = JpegHuffmanTable.DefaultDcChroma;
        ActiveTables[2] = JpegHuffmanTable.DefaultDcChroma;
        ActiveTables[3] = JpegHuffmanTable.DefaultDcChroma;
        ActiveTables[4] = JpegHuffmanTable.DefaultAcLuma;
        ActiveTables[5] = JpegHuffmanTable.DefaultAcChroma;
        ActiveTables[6] = JpegHuffmanTable.DefaultAcChroma;
        ActiveTables[7] = JpegHuffmanTable.DefaultAcChroma;
    }

    public void CopyMetadataTo(JpegParsedFrameHeader destination)
    {
        destination.Width = Width;
        destination.Height = Height;
        destination.RestartInterval = RestartInterval;
        destination.ScanOffset = ScanOffset;
        destination.ScanLength = ScanLength;
        destination.Subsampling = Subsampling;
        destination.McusX = McusX;
        destination.McusY = McusY;
        destination.TotalMcus = TotalMcus;
        destination.BlocksPerMcu = BlocksPerMcu;
        destination.TotalBlocks = TotalBlocks;
        destination.HuffmanSetHash = HuffmanSetHash;
        Array.Copy(QuantTables, destination.QuantTables, QuantTables.Length);
        Array.Copy(QuantTableDefined, destination.QuantTableDefined, QuantTableDefined.Length);
        Array.Copy(CompId, destination.CompId, 3);
        Array.Copy(CompH, destination.CompH, 3);
        Array.Copy(CompV, destination.CompV, 3);
        Array.Copy(CompQt, destination.CompQt, 3);
        Array.Copy(CompDcTbl, destination.CompDcTbl, 3);
        Array.Copy(CompAcTbl, destination.CompAcTbl, 3);
        Array.Copy(ActiveTables, destination.ActiveTables, 8);
    }
}

/// <summary>
/// Baseline sequential JPEG (SOF0) header parser, restart-marker scanner,
/// and ultra-fast unsafe SWAR + 11-bit LUT sparse Huffman decoder.
/// </summary>
internal static class JpegFrameParser
{
    public const int MaxSparseTokensLimit = 0xFFFFFF; // 16,777,215 (24-bit blockMeta offset)

    public static readonly byte[] ZigZagToRaster =
    [
         0,  1,  8, 16,  9,  2,  3, 10, 17, 24, 32, 25, 18, 11,  4,  5,
        12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13,  6,  7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
        58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];

    // Exact AAN scale factors (IJG jidctflt.c).
    public static readonly float[] AanScaleFactors =
    [
        1.0f, 1.387039845f, 1.306562965f, 1.175875602f,
        1.0f, 0.785694958f, 0.541196100f, 0.275899379f,
    ];

    public static bool TryParseHeader(ReadOnlySpan<byte> jpegData, JpegParsedFrameHeader header, out string? errorReason)
    {
        header.ResetToDefaults();
        errorReason = null;

        if (jpegData.Length < 16 || jpegData[0] != 0xFF || jpegData[1] != 0xD8)
        {
            errorReason = "missing_soi";
            return false;
        }

        var hasSof0 = false;
        var hasSos = false;
        var pos = 2;
        var dataLen = jpegData.Length;

        while (pos + 2 <= dataLen)
        {
            if (jpegData[pos] != 0xFF)
            {
                pos++;
                continue;
            }

            while (pos < dataLen && jpegData[pos] == 0xFF)
            {
                pos++;
            }

            if (pos >= dataLen)
            {
                break;
            }

            var marker = jpegData[pos++];
            if (marker == 0xD9)
            {
                break;
            }

            if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD8))
            {
                continue;
            }

            if (pos + 2 > dataLen)
            {
                errorReason = "truncated_segment_length";
                return false;
            }

            var segLen = (jpegData[pos] << 8) | jpegData[pos + 1];
            if (segLen < 2 || pos + segLen > dataLen)
            {
                errorReason = "invalid_segment_length";
                return false;
            }

            var segEnd = pos + segLen;
            var p = pos + 2;

            switch (marker)
            {
                case 0xDB: // DQT
                    while (p < segEnd)
                    {
                        var pqTq = jpegData[p++];
                        var pq = pqTq >> 4;
                        var tq = pqTq & 0x0F;
                        if (tq > 3 || (pq != 0 && pq != 1))
                        {
                            errorReason = "invalid_dqt_header";
                            return false;
                        }

                        var needed = pq == 0 ? 64 : 128;
                        if (p + needed > segEnd)
                        {
                            errorReason = "truncated_dqt";
                            return false;
                        }

                        var baseOff = tq * 64;
                        if (pq == 0)
                        {
                            for (var i = 0; i < 64; i++)
                            {
                                header.QuantTables[baseOff + ZigZagToRaster[i]] = jpegData[p++];
                            }
                        }
                        else
                        {
                            for (var i = 0; i < 64; i++)
                            {
                                header.QuantTables[baseOff + ZigZagToRaster[i]] = (jpegData[p] << 8) | jpegData[p + 1];
                                p += 2;
                            }
                        }

                        header.QuantTableDefined[tq] = true;
                    }
                    break;

                case 0xC0: // SOF0 (Baseline DCT)
                    if (p + 6 > segEnd)
                    {
                        errorReason = "truncated_sof0";
                        return false;
                    }

                    var precision = jpegData[p];
                    if (precision != 8)
                    {
                        errorReason = $"unsupported_precision_{precision}";
                        return false;
                    }

                    header.Height = (jpegData[p + 1] << 8) | jpegData[p + 2];
                    header.Width = (jpegData[p + 3] << 8) | jpegData[p + 4];
                    var numComps = jpegData[p + 5];
                    p += 6;

                    if (header.Width < 2 || header.Height < 2 || (header.Width & 1) != 0 || (header.Height & 1) != 0)
                    {
                        errorReason = $"unsupported_dimensions_{header.Width}x{header.Height}";
                        return false;
                    }

                    if (numComps != 3 || p + 9 > segEnd)
                    {
                        errorReason = $"unsupported_components_{numComps}";
                        return false;
                    }

                    for (var c = 0; c < 3; c++)
                    {
                        header.CompId[c] = jpegData[p++];
                        var hv = jpegData[p++];
                        header.CompH[c] = hv >> 4;
                        header.CompV[c] = hv & 0x0F;
                        header.CompQt[c] = jpegData[p++];
                        if (header.CompQt[c] > 3)
                        {
                            errorReason = "invalid_comp_qt";
                            return false;
                        }
                    }

                    if (header.CompH[1] != 1 || header.CompV[1] != 1 || header.CompH[2] != 1 || header.CompV[2] != 1)
                    {
                        errorReason = "unsupported_chroma_sampling";
                        return false;
                    }

                    if (header.CompH[0] == 2 && header.CompV[0] == 2)
                    {
                        header.Subsampling = JpegSubsampling.Yuv420;
                        header.McusX = (header.Width + 15) >> 4;
                        header.McusY = (header.Height + 15) >> 4;
                        header.BlocksPerMcu = 6;
                    }
                    else if (header.CompH[0] == 2 && header.CompV[0] == 1)
                    {
                        header.Subsampling = JpegSubsampling.Yuv422;
                        header.McusX = (header.Width + 15) >> 4;
                        header.McusY = (header.Height + 7) >> 3;
                        header.BlocksPerMcu = 4;
                    }
                    else if (header.CompH[0] == 1 && header.CompV[0] == 1)
                    {
                        header.Subsampling = JpegSubsampling.Yuv444;
                        header.McusX = (header.Width + 7) >> 3;
                        header.McusY = (header.Height + 7) >> 3;
                        header.BlocksPerMcu = 3;
                    }
                    else
                    {
                        errorReason = $"unsupported_subsampling_{header.CompH[0]}x{header.CompV[0]}";
                        return false;
                    }

                    header.TotalMcus = header.McusX * header.McusY;
                    header.TotalBlocks = header.TotalMcus * header.BlocksPerMcu;
                    hasSof0 = true;
                    break;

                case 0xC1:
                case 0xC2:
                case 0xC3:
                    errorReason = $"unsupported_sof_0x{marker:X2}";
                    return false;

                case 0xDD: // DRI
                    if (p + 2 > segEnd)
                    {
                        errorReason = "truncated_dri";
                        return false;
                    }
                    header.RestartInterval = (jpegData[p] << 8) | jpegData[p + 1];
                    break;

                case 0xC4: // DHT
                    while (p < segEnd)
                    {
                        var tcTh = jpegData[p++];
                        var tc = tcTh >> 4;
                        var th = tcTh & 0x0F;
                        if (tc > 1 || th > 3 || p + 16 > segEnd)
                        {
                            errorReason = "invalid_dht";
                            return false;
                        }

                        var bits16 = jpegData.Slice(p, 16);
                        p += 16;

                        var totalSyms = 0;
                        for (var i = 0; i < 16; i++)
                        {
                            totalSyms += bits16[i];
                        }

                        if (totalSyms > 256 || p + totalSyms > segEnd)
                        {
                            errorReason = "invalid_dht_count";
                            return false;
                        }

                        var vals = jpegData.Slice(p, totalSyms);
                        p += totalSyms;

                        var slot = tc * 4 + th;
                        var cached = header.CachedCustomTables[slot];
                        if (cached != null && cached.MatchesRaw(bits16, vals))
                        {
                            header.ActiveTables[slot] = cached;
                        }
                        else
                        {
                            var built = JpegHuffmanTable.Build(bits16, vals);
                            header.CachedCustomTables[slot] = built;
                            header.ActiveTables[slot] = built;
                        }
                    }
                    break;

                case 0xDA: // SOS
                    if (!hasSof0 || p + 1 > segEnd)
                    {
                        errorReason = "sos_before_sof0";
                        return false;
                    }

                    var ns = jpegData[p++];
                    if (ns != 3 || p + 6 + 3 > segEnd)
                    {
                        errorReason = $"unsupported_scan_components_{ns}";
                        return false;
                    }

                    for (var s = 0; s < 3; s++)
                    {
                        var cs = jpegData[p++];
                        var tdTa = jpegData[p++];
                        var td = tdTa >> 4;
                        var ta = tdTa & 0x0F;
                        if (td > 3 || ta > 3 || cs != header.CompId[s])
                        {
                            errorReason = "unsupported_scan_order_or_table";
                            return false;
                        }

                        header.CompDcTbl[s] = td;
                        header.CompAcTbl[s] = ta;
                    }

                    var ss = jpegData[p++];
                    var se = jpegData[p++];
                    var ahAl = jpegData[p];
                    if (ss != 0 || se != 63 || ahAl != 0)
                    {
                        errorReason = "non_baseline_scan";
                        return false;
                    }

                    header.ScanOffset = segEnd;
                    header.ScanLength = dataLen - segEnd;
                    hasSos = true;
                    break;
            }

            if (hasSos)
            {
                break;
            }

            pos = segEnd;
        }

        if (!hasSof0 || !hasSos || header.ScanLength <= 0)
        {
            errorReason ??= "missing_sof0_or_sos";
            return false;
        }

        for (var c = 0; c < 3; c++)
        {
            if (!header.QuantTableDefined[header.CompQt[c]])
            {
                errorReason = "missing_quant_table";
                return false;
            }
        }

        // Hash the active 8-table set so GPU upload can skip unchanged DHT tables.
        var setHash = 14695981039346656037UL;
        for (var i = 0; i < 8; i++)
        {
            setHash ^= header.ActiveTables[i].ContentHash;
            setHash *= 1099511628211UL;
        }
        header.HuffmanSetHash = setHash;

        return true;
    }

    /// <summary>
    /// Scans an entropy-coded scan segment with DRI &gt; 0 for RST0..RST7 markers,
    /// recording exact byte offset and byte length of every restart interval relative
    /// to <see cref="JpegParsedFrameHeader.ScanOffset"/>.
    /// Returns true if the interval count matches the expected MCU layout.
    /// </summary>
    public static unsafe bool TryScanRestartIntervals(
        ReadOnlySpan<byte> jpegData,
        JpegParsedFrameHeader header)
    {
        header.RestartIntervals.Clear();
        var dri = header.RestartInterval;
        if (dri <= 0 || header.TotalMcus <= 0 || header.ScanOffset >= jpegData.Length)
        {
            return false;
        }

        var expectedIntervals = (header.TotalMcus + dri - 1) / dri;
        if (expectedIntervals <= 1)
        {
            return false;
        }

        var scanStart = header.ScanOffset;
        var scanLen = jpegData.Length - scanStart;
        var intervalStart = 0;
        var expectedRst = 0;

        fixed (byte* basePtr = jpegData)
        {
            var scanPtr = basePtr + scanStart;
            var i = 0;

            while (i < scanLen)
            {
                // Fast-skip non-0xFF bytes 8 bytes at a time via SWAR.
                while (i + 8 <= scanLen)
                {
                    var v = ~(*(ulong*)(scanPtr + i));
                    if ((((v - 0x0101010101010101UL) & ~v) & 0x8080808080808080UL) != 0)
                    {
                        break;
                    }

                    i += 8;
                }

                if (i >= scanLen)
                {
                    break;
                }

                if (scanPtr[i] != 0xFF)
                {
                    i++;
                    continue;
                }

                var markerStart = i;
                while (i < scanLen && scanPtr[i] == 0xFF)
                {
                    i++;
                }

                if (i >= scanLen)
                {
                    break;
                }

                var code = scanPtr[i++];
                if (code == 0x00)
                {
                    // Byte-stuffed 0xFF inside entropy data.
                    continue;
                }

                if (code >= 0xD0 && code <= 0xD7)
                {
                    var rstIndex = code - 0xD0;
                    if (rstIndex != (expectedRst & 7) || header.RestartIntervals.Count >= expectedIntervals - 1)
                    {
                        header.RestartIntervals.Clear();
                        return false;
                    }

                    var length = markerStart - intervalStart;
                    header.RestartIntervals.Add(new JpegRestartIntervalSlice((uint)intervalStart, (uint)Math.Max(0, length)));
                    intervalStart = i;
                    expectedRst++;
                }
                else
                {
                    // EOI (0xD9) or another non-RST marker ends the entropy scan.
                    var length = markerStart - intervalStart;
                    header.RestartIntervals.Add(new JpegRestartIntervalSlice((uint)intervalStart, (uint)Math.Max(0, length)));
                    return header.RestartIntervals.Count == expectedIntervals;
                }
            }
        }

        if (header.RestartIntervals.Count < expectedIntervals && intervalStart < scanLen)
        {
            header.RestartIntervals.Add(new JpegRestartIntervalSlice((uint)intervalStart, (uint)(scanLen - intervalStart)));
        }

        return header.RestartIntervals.Count == expectedIntervals;
    }

    /// <summary>
    /// Fast unsafe CPU Huffman-only unpacker emitting compact 16-bit sparse AC tokens
    /// plus 16-bit DC coefficients and 32-bit block metadata for GPU AAN IDCT.
    /// Supports 4:2:0, 4:2:2, and 4:4:4 baseline sequential frames (both DRI == 0 and DRI &gt; 0).
    /// Returns the number of ushort sparse tokens written, or -1 if the sparse buffer needs growth
    /// or the frame exceeds limits.
    /// </summary>
    public static unsafe int DecodeHuffmanToSparseTokens(
        ReadOnlySpan<byte> jpegData,
        JpegParsedFrameHeader header,
        uint[] blockMeta,
        short[] blockDc,
        ushort[] sparseOut)
    {
        var totalMcus = header.TotalMcus;
        var blocksPerMcu = header.BlocksPerMcu;
        var totalBlocks = header.TotalBlocks;
        if (totalBlocks <= 0 || blockMeta.Length < totalBlocks || blockDc.Length < totalBlocks)
        {
            return -1;
        }

        var dcYTable = header.ActiveTables[header.CompDcTbl[0]];
        var dcCbTable = header.ActiveTables[header.CompDcTbl[1]];
        var dcCrTable = header.ActiveTables[header.CompDcTbl[2]];
        var acYTable = header.ActiveTables[4 + header.CompAcTbl[0]];
        var acCbTable = header.ActiveTables[4 + header.CompAcTbl[1]];
        var acCrTable = header.ActiveTables[4 + header.CompAcTbl[2]];

        var maxSparse = Math.Min(sparseOut.Length, MaxSparseTokensLimit);
        var lumaBlocks = blocksPerMcu - 2; // 4 for 4:2:0, 2 for 4:2:2, 1 for 4:4:4
        var dri = header.RestartInterval;

        fixed (byte* srcBase = jpegData)
        fixed (uint* blockMetaPtr = blockMeta)
        fixed (short* blockDcPtr = blockDc)
        fixed (ushort* sparsePtr = sparseOut)
        fixed (ushort* dcYFast = dcYTable.FastLut, dcCbFast = dcCbTable.FastLut, dcCrFast = dcCrTable.FastLut)
        fixed (ushort* acYFast = acYTable.FastLut, acCbFast = acCbTable.FastLut, acCrFast = acCrTable.FastLut)
        fixed (int* dcYMax = dcYTable.MaxCode, dcCbMax = dcCbTable.MaxCode, dcCrMax = dcCrTable.MaxCode)
        fixed (int* acYMax = acYTable.MaxCode, acCbMax = acCbTable.MaxCode, acCrMax = acCrTable.MaxCode)
        fixed (int* dcYOff = dcYTable.ValOffset, dcCbOff = dcCbTable.ValOffset, dcCrOff = dcCrTable.ValOffset)
        fixed (int* acYOff = acYTable.ValOffset, acCbOff = acCbTable.ValOffset, acCrOff = acCrTable.ValOffset)
        fixed (byte* dcYVal = dcYTable.HuffVal, dcCbVal = dcCbTable.HuffVal, dcCrVal = dcCrTable.HuffVal)
        fixed (byte* acYVal = acYTable.HuffVal, acCbVal = acCbTable.HuffVal, acCrVal = acCrTable.HuffVal)
        {
            var p = srcBase + header.ScanOffset;
            var end = srcBase + jpegData.Length;
            var fastEnd = end - 8;
            ulong bitBuf = 0;
            var bitCnt = 0;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            void Refill()
            {
                if (bitCnt <= 32 && p <= fastEnd)
                {
                    var w = *(uint*)p;
                    var inv = ~w;
                    if ((((inv - 0x01010101u) & ~inv) & 0x80808080u) == 0)
                    {
                        bitBuf = (bitBuf << 32) | BinaryPrimitives.ReverseEndianness(w);
                        bitCnt += 32;
                        p += 4;
                        return;
                    }
                }

                while (bitCnt <= 56 && p < end)
                {
                    var b = *p++;
                    if (b == 0xFF)
                    {
                        if (p < end)
                        {
                            var next = *p++;
                            if (next != 0x00)
                            {
                                p -= 2;
                                break;
                            }
                        }
                    }

                    bitBuf = (bitBuf << 8) | b;
                    bitCnt += 8;
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            int DecodeSym(ushort* fast, int* maxC, int* valO, byte* valA)
            {
                if (bitCnt < 16)
                {
                    Refill();
                }

                if (bitCnt < JpegHuffmanTable.FastBits)
                {
                    bitBuf <<= (JpegHuffmanTable.FastBits - bitCnt);
                    bitCnt = JpegHuffmanTable.FastBits;
                }

                var peek = (int)((bitBuf >> (bitCnt - JpegHuffmanTable.FastBits)) & JpegHuffmanTable.FastMask);
                var entry = fast[peek];
                if (entry != 0)
                {
                    bitCnt -= (entry >> 8);
                    return entry & 0xFF;
                }

                var code = peek;
                bitCnt -= JpegHuffmanTable.FastBits;
                for (var len = JpegHuffmanTable.FastBits + 1; len <= 16; len++)
                {
                    if (bitCnt == 0)
                    {
                        Refill();
                    }

                    var bit = 0;
                    if (bitCnt > 0)
                    {
                        bit = (int)((bitBuf >> (--bitCnt)) & 1);
                    }

                    code = (code << 1) | bit;
                    if (code <= maxC[len])
                    {
                        var valIdx = (uint)(valO[len] + code);
                        return valIdx < 256u ? valA[valIdx] : 0;
                    }
                }

                return 0;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            int ReceiveExtend(int s)
            {
                if (s == 0)
                {
                    return 0;
                }

                if (bitCnt < s)
                {
                    Refill();
                }

                if (bitCnt < s)
                {
                    bitBuf <<= (s - bitCnt);
                    bitCnt = s;
                }

                bitCnt -= s;
                var v = (int)((bitBuf >> bitCnt) & ((1UL << s) - 1UL));
                var half = 1 << (s - 1);
                return v < half ? v - ((half << 1) - 1) : v;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            void SkipRestartMarker()
            {
                bitBuf = 0;
                bitCnt = 0;
                while (p < end)
                {
                    if (*p++ != 0xFF)
                    {
                        continue;
                    }

                    while (p < end && *p == 0xFF)
                    {
                        p++;
                    }

                    if (p >= end)
                    {
                        break;
                    }

                    var marker = *p++;
                    if (marker >= 0xD0 && marker <= 0xD7)
                    {
                        return;
                    }

                    if (marker != 0x00)
                    {
                        p -= 2;
                        return;
                    }
                }
            }

            var dcY = 0;
            var dcCb = 0;
            var dcCr = 0;
            var sparsePos = 0;
            var blockIdx = 0;
            var mcusUntilRestart = dri;

            for (var mcu = 0; mcu < totalMcus; mcu++)
            {
                if (dri > 0 && mcusUntilRestart == 0)
                {
                    SkipRestartMarker();
                    dcY = 0;
                    dcCb = 0;
                    dcCr = 0;
                    mcusUntilRestart = dri;
                }

                for (var b = 0; b < blocksPerMcu; b++)
                {
                    var startSparse = sparsePos;
                    ushort* dcFast;
                    int* dcMax;
                    int* dcOff;
                    byte* dcVal;
                    ushort* acFast;
                    int* acMax;
                    int* acOff;
                    byte* acVal;

                    if (b < lumaBlocks)
                    {
                        dcFast = dcYFast; dcMax = dcYMax; dcOff = dcYOff; dcVal = dcYVal;
                        acFast = acYFast; acMax = acYMax; acOff = acYOff; acVal = acYVal;
                    }
                    else if (b == lumaBlocks)
                    {
                        dcFast = dcCbFast; dcMax = dcCbMax; dcOff = dcCbOff; dcVal = dcCbVal;
                        acFast = acCbFast; acMax = acCbMax; acOff = acCbOff; acVal = acCbVal;
                    }
                    else
                    {
                        dcFast = dcCrFast; dcMax = dcCrMax; dcOff = dcCrOff; dcVal = dcCrVal;
                        acFast = acCrFast; acMax = acCrMax; acOff = acCrOff; acVal = acCrVal;
                    }

                    var s = DecodeSym(dcFast, dcMax, dcOff, dcVal) & 0x0F;
                    var diff = ReceiveExtend(s);
                    int dc;
                    if (b < lumaBlocks)
                    {
                        dcY += diff;
                        dc = dcY;
                    }
                    else if (b == lumaBlocks)
                    {
                        dcCb += diff;
                        dc = dcCb;
                    }
                    else
                    {
                        dcCr += diff;
                        dc = dcCr;
                    }

                    blockDcPtr[blockIdx] = (short)dc;

                    var k = 1;
                    while (k < 64)
                    {
                        var rs = DecodeSym(acFast, acMax, acOff, acVal);
                        if (rs == 0)
                        {
                            break;
                        }

                        var run = rs >> 4;
                        var sz = rs & 0x0F;
                        if (sz == 0)
                        {
                            if (run == 15)
                            {
                                k += 16;
                                continue;
                            }

                            break;
                        }

                        k += run;
                        if (k >= 64)
                        {
                            break;
                        }

                        var ac = ReceiveExtend(sz);
                        if (ac != 0)
                        {
                            if (sparsePos + 2 > maxSparse)
                            {
                                return -1;
                            }

                            if (ac >= -511 && ac <= 511)
                            {
                                sparsePtr[sparsePos++] = (ushort)((k << 10) | (ac & 0x3FF));
                            }
                            else
                            {
                                // 0x200 (-512 in 10-bit two's complement) is the lossless escape sentinel.
                                sparsePtr[sparsePos++] = (ushort)((k << 10) | 0x200);
                                sparsePtr[sparsePos++] = unchecked((ushort)(short)ac);
                            }
                        }

                        k++;
                    }

                    var tokenCount = sparsePos - startSparse;
                    blockMetaPtr[blockIdx] = (uint)(startSparse | (tokenCount << 24));
                    blockIdx++;
                }

                if (dri > 0)
                {
                    mcusUntilRestart--;
                }
            }

            return sparsePos;
        }
    }
}
