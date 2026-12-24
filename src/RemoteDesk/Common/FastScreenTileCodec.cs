using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace RemoteDesk.Common;

internal enum TileContentClass : byte
{
    Flat = 0,
    SharpUi = 1,
    ContinuousTone = 2,
}

/// <summary>
/// 100% 純 C# SIMD 螢幕區塊分析與「區塊內水平殘差 + 4 平面重排 + LZ4」(TileEncoding.Lz4Delta = 4) 編解碼器。
/// 完全獨立於前一幀緩衝區（100% Intra-Tile Self-Contained），無論接續於 JPEG、HW H.264/HEVC 或任何跳幀之後皆可無損 bit-exact 解碼。
/// </summary>
internal static unsafe class FastScreenTileCodec
{
    /// <summary>
    /// 使用 SIMD (Vector256 / Vector128) 快速分類 BGRA 區塊內容：
    /// Flat (純色)、SharpUi (文字/UI 邊緣：高對比階躍 + 大量連續相同像素)、ContinuousTone (照片/影片漸層)。
    /// </summary>
    public static TileContentClass ClassifyTileBgra(byte* src, int srcStride, int width, int height)
    {
        if (src == null || width <= 0 || height <= 0) return TileContentClass.Flat;

        int totalTransitions = 0;
        int flatPairs = 0;
        int sharpJumps = 0;
        int smoothGradients = 0;

        // 對較大區域以步長抽樣掃描列，維持微秒級分類延遲
        int yStep = height > 96 ? 2 : 1;

        for (int y = 0; y < height; y += yStep)
        {
            byte* row = src + (long)y * srcStride;
            int x = 1;

            if (Avx2.IsSupported && width >= 9)
            {
                var zero = Vector256<byte>.Zero;
                int simdLimit = width - 8;
                for (; x <= simdLimit; x += 8)
                {
                    byte* pCur = row + (long)x * 4;
                    var vCur = Vector256.Load(pCur);
                    var vPrev = Vector256.Load(pCur - 4);

                    // |cur - prev| = max(cur, prev) - min(cur, prev) per byte
                    var vMax = Avx2.Max(vCur, vPrev);
                    var vMin = Avx2.Min(vCur, vPrev);
                    var vDiff = Avx2.Subtract(vMax, vMin);

                    // Pixel-level equality: all 4 bytes of pixel diff == 0
                    var eqMaskBytes = Avx2.CompareEqual(vDiff, zero).AsUInt32();
                    uint eqMask = (uint)Avx2.MoveMask(Avx2.CompareEqual(eqMaskBytes, Vector256<uint>.AllBitsSet).AsByte());
                    // Each 32-bit pixel produces 4 identical bits in eqMask (bits 0..3, 4..7, ..., 28..31)
                    int flatIn8 = System.Numerics.BitOperations.PopCount(eqMask & 0x11111111u);
                    flatPairs += flatIn8;
                    totalTransitions += 8;

                    if (flatIn8 < 8)
                    {
                        // Channel-wise sharp jump (>= 24) vs smooth gradient (1..16)
                        // Sum B+G+R channel diffs approximately via max channel diff:
                        // (vDiff >= 24) <-> max(vDiff, 24) == vDiff? No: satSub(vDiff, 23) != 0
                        var vSharp = Avx2.CompareEqual(Avx2.SubtractSaturate(vDiff, Vector256.Create((byte)23)), zero);
                        // vSharp byte is 0xFF where diff <= 23, 0x00 where diff >= 24
                        uint nonSharpMask = (uint)Avx2.MoveMask(vSharp);
                        // Ignore alpha byte (mask out every 4th byte: keep BGR bits 0x77777777)
                        uint sharpRgbBytes = (~nonSharpMask) & 0x77777777u;
                        int sharpPx = 0;
                        int smoothPx = 0;
                        uint eq4 = eqMask & 0x11111111u;
                        uint nonSharpSmall = (uint)Avx2.MoveMask(Avx2.CompareEqual(Avx2.SubtractSaturate(vDiff, Vector256.Create((byte)14)), zero)) & 0x77777777u;

                        for (int k = 0; k < 8; k++)
                        {
                            int shift = k * 4;
                            if (((eq4 >> shift) & 1u) != 0) continue;
                            if (((sharpRgbBytes >> shift) & 0x7u) != 0) sharpPx++;
                            else if (((nonSharpSmall >> shift) & 0x7u) == 0x7u) smoothPx++;
                        }
                        sharpJumps += sharpPx;
                        smoothGradients += smoothPx;
                    }
                }
            }
            else if (Sse2.IsSupported && width >= 5)
            {
                var zero = Vector128<byte>.Zero;
                int simdLimit = width - 4;
                for (; x <= simdLimit; x += 4)
                {
                    byte* pCur = row + (long)x * 4;
                    var vCur = Vector128.Load(pCur);
                    var vPrev = Vector128.Load(pCur - 4);
                    var vDiff = Sse2.Or(Sse2.SubtractSaturate(vCur, vPrev), Sse2.SubtractSaturate(vPrev, vCur));
                    var eqBytes = Sse2.CompareEqual(vDiff, zero).AsUInt32();
                    var eqPx = Sse2.CompareEqual(eqBytes, Vector128<uint>.AllBitsSet).AsByte();
                    uint eqMask = (uint)Sse2.MoveMask(eqPx);
                    int flatIn4 = System.Numerics.BitOperations.PopCount(eqMask & 0x1111u);
                    flatPairs += flatIn4;
                    totalTransitions += 4;

                    if (flatIn4 < 4)
                    {
                        uint nonSharpMask = (uint)Sse2.MoveMask(Sse2.CompareEqual(Sse2.SubtractSaturate(vDiff, Vector128.Create((byte)23)), zero));
                        uint sharpRgbBytes = (~nonSharpMask) & 0x7777u;
                        uint nonSharpSmall = (uint)Sse2.MoveMask(Sse2.CompareEqual(Sse2.SubtractSaturate(vDiff, Vector128.Create((byte)14)), zero)) & 0x7777u;
                        uint eq4 = eqMask & 0x1111u;
                        for (int k = 0; k < 4; k++)
                        {
                            int shift = k * 4;
                            if (((eq4 >> shift) & 1u) != 0) continue;
                            if (((sharpRgbBytes >> shift) & 0x7u) != 0) sharpJumps++;
                            else if (((nonSharpSmall >> shift) & 0x7u) == 0x7u) smoothGradients++;
                        }
                    }
                }
            }

            for (; x < width; x++)
            {
                byte* pCur = row + (long)x * 4;
                byte* pPrev = pCur - 4;
                int db = Math.Abs(pCur[0] - pPrev[0]);
                int dg = Math.Abs(pCur[1] - pPrev[1]);
                int dr = Math.Abs(pCur[2] - pPrev[2]);
                int maxD = Math.Max(db, Math.Max(dg, dr));
                totalTransitions++;
                if (maxD == 0) flatPairs++;
                else if (maxD >= 24) sharpJumps++;
                else if (maxD <= 14) smoothGradients++;
            }
        }

        if (totalTransitions == 0) return TileContentClass.Flat;
        if (flatPairs == totalTransitions)
        {
            // Check vertical variation in column 0 so vertical gradients aren't falsely tagged Flat
            if (height > 1)
            {
                uint topPx = *(uint*)src;
                for (int y = 1; y < height; y++)
                {
                    if (*(uint*)(src + (long)y * srcStride) != topPx)
                        return TileContentClass.SharpUi;
                }
            }
            return TileContentClass.Flat;
        }

        // Sharp UI / text: majority flat or sharp step edges, very few smooth photo-like gradients
        double smoothRatio = (double)smoothGradients / totalTransitions;
        double flatOrSharpRatio = (double)(flatPairs + sharpJumps) / totalTransitions;
        if (sharpJumps > 0 && smoothRatio <= 0.14 && flatOrSharpRatio >= 0.72)
            return TileContentClass.SharpUi;

        if (smoothRatio <= 0.08 && flatPairs >= (totalTransitions * 3) / 4)
            return TileContentClass.SharpUi;

        return TileContentClass.ContinuousTone;
    }

    public static bool IsSharpUiTile(byte* src, int srcStride, int width, int height) =>
        ClassifyTileBgra(src, srcStride, width, height) != TileContentClass.ContinuousTone;

    /// <summary>
    /// 編碼 100% 區塊內自包含無損圖塊：
    /// 1) 沿每條掃描線計算左鄰像素水平差分 (mod 256)
    /// 2) 重排為 4 個連續平面 B[N], G[N], R[N], A[N]
    /// 3) 使用純 C# Lz4Codec 壓縮
    /// 回傳壓縮後長度，目標緩衝區由 rentedOut (ArrayPool) 租借並由呼叫端歸還。
    /// </summary>
    public static int CompressTile(byte* src, int srcStride, int width, int height, out byte[] rentedOut)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));

        int pixelCount = checked(width * height);
        int rawBytes = checked(pixelCount * 4);
        byte[] planarBuf = ArrayPool<byte>.Shared.Rent(rawBytes);

        try
        {
            fixed (byte* pPlanar = planarBuf)
            {
                byte* dstB = pPlanar;
                byte* dstG = pPlanar + pixelCount;
                byte* dstR = pPlanar + pixelCount * 2;
                byte* dstA = pPlanar + pixelCount * 3;

                ComputeHorizontalResidualAndPlanarShuffle(src, srcStride, width, height, dstB, dstG, dstR, dstA);
            }

            int maxComp = Lz4Codec.MaxCompressedLength(rawBytes);
            rentedOut = ArrayPool<byte>.Shared.Rent(maxComp);
            try
            {
                return Lz4Codec.Compress(planarBuf.AsSpan(0, rawBytes), rentedOut.AsSpan(0, maxComp));
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(rentedOut);
                rentedOut = Array.Empty<byte>();
                throw;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(planarBuf);
        }
    }

    /// <summary>
    /// 編碼至呼叫端提供的目標緩衝區，若空間不足則拋出例外。
    /// </summary>
    public static int CompressTile(byte* src, int srcStride, int width, int height, Span<byte> destination)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));

        int pixelCount = checked(width * height);
        int rawBytes = checked(pixelCount * 4);
        byte[] planarBuf = ArrayPool<byte>.Shared.Rent(rawBytes);
        try
        {
            fixed (byte* pPlanar = planarBuf)
            {
                byte* dstB = pPlanar;
                byte* dstG = pPlanar + pixelCount;
                byte* dstR = pPlanar + pixelCount * 2;
                byte* dstA = pPlanar + pixelCount * 3;

                ComputeHorizontalResidualAndPlanarShuffle(src, srcStride, width, height, dstB, dstG, dstR, dstA);
            }

            return Lz4Codec.Compress(planarBuf.AsSpan(0, rawBytes), destination);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(planarBuf);
        }
    }

    /// <summary>
    /// 解碼 TileEncoding.Lz4Delta 圖塊至密集 BGRA 緩衝區 (stride = width * 4)。
    /// 100% 區塊內自包含、不讀取任何外部像素。
    /// </summary>
    public static void DecompressTile(ReadOnlySpan<byte> compressedData, byte[] destBgra, int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));

        int pixelCount = checked(width * height);
        int expectedBytes = checked(pixelCount * 4);
        if (destBgra.Length < expectedBytes)
            throw new ArgumentException("Destination buffer too small.", nameof(destBgra));

        byte[] planarBuf = ArrayPool<byte>.Shared.Rent(expectedBytes);
        try
        {
            int decompressed = Lz4Codec.Decompress(compressedData, planarBuf.AsSpan(0, expectedBytes));
            if (decompressed != expectedBytes)
                throw new InvalidDataException($"Lz4Delta 區塊長度不符: 預期 {expectedBytes} bytes，實際 {decompressed} bytes");

            fixed (byte* pPlanar = planarBuf)
            fixed (byte* pDst = destBgra)
            {
                byte* srcB = pPlanar;
                byte* srcG = pPlanar + pixelCount;
                byte* srcR = pPlanar + pixelCount * 2;
                byte* srcA = pPlanar + pixelCount * 3;

                ReconstructFromPlanarResidual(srcB, srcG, srcR, srcA, pDst, width * 4, width, height);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(planarBuf);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ComputeHorizontalResidualAndPlanarShuffle(
        byte* src,
        int srcStride,
        int width,
        int height,
        byte* dstB,
        byte* dstG,
        byte* dstR,
        byte* dstA)
    {
        // AVX2 8-pixel shuffle masks for BGRA -> planar B, G, R, A
        var shuffleMask128 = Vector128.Create(
            (byte)0, 4, 8, 12,
            1, 5, 9, 13,
            2, 6, 10, 14,
            3, 7, 11, 15);
        var shuffleMask256 = Vector256.Create(shuffleMask128, shuffleMask128);

        int idx = 0;
        for (int y = 0; y < height; y++)
        {
            byte* row = src + (long)y * srcStride;
            byte p0B = row[0], p0G = row[1], p0R = row[2], p0A = row[3];
            dstB[idx] = p0B;
            dstG[idx] = p0G;
            dstR[idx] = p0R;
            dstA[idx] = p0A;
            idx++;

            int x = 1;
            if (Avx2.IsSupported && width - x >= 8)
            {
                for (; x <= width - 8; x += 8)
                {
                    byte* pCur = row + (long)x * 4;
                    var vCur = Vector256.Load(pCur);
                    var vPrev = Vector256.Load(pCur - 4);
                    var vRes = Avx2.Subtract(vCur, vPrev);

                    // Deinterleave each 128-bit lane (4 pixels): [B0..B3, G0..G3, R0..R3, A0..A3]
                    var shuf = Avx2.Shuffle(vRes, shuffleMask256);
                    // Permute 32-bit elements across 256-bit lanes so B0..B7, G0..G7, R0..R7, A0..A7 are contiguous:
                    // Lane0: [0:B0..3, 1:G0..3, 2:R0..3, 3:A0..3]
                    // Lane1: [4:B4..7, 5:G4..7, 6:R4..7, 7:A4..7]
                    var perm = Avx2.PermuteVar8x32(shuf.AsInt32(), Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7));
                    ulong b8 = perm.AsUInt64().GetElement(0);
                    ulong g8 = perm.AsUInt64().GetElement(1);
                    ulong r8 = perm.AsUInt64().GetElement(2);
                    ulong a8 = perm.AsUInt64().GetElement(3);

                    *(ulong*)(dstB + idx) = b8;
                    *(ulong*)(dstG + idx) = g8;
                    *(ulong*)(dstR + idx) = r8;
                    *(ulong*)(dstA + idx) = a8;
                    idx += 8;
                }
            }
            else if (Ssse3.IsSupported && width - x >= 4)
            {
                for (; x <= width - 4; x += 4)
                {
                    byte* pCur = row + (long)x * 4;
                    var vCur = Vector128.Load(pCur);
                    var vPrev = Vector128.Load(pCur - 4);
                    var vRes = Sse2.Subtract(vCur, vPrev);
                    var shuf = Ssse3.Shuffle(vRes, shuffleMask128).AsUInt32();

                    *(uint*)(dstB + idx) = shuf.GetElement(0);
                    *(uint*)(dstG + idx) = shuf.GetElement(1);
                    *(uint*)(dstR + idx) = shuf.GetElement(2);
                    *(uint*)(dstA + idx) = shuf.GetElement(3);
                    idx += 4;
                }
            }

            byte prevB = row[(x - 1) * 4 + 0];
            byte prevG = row[(x - 1) * 4 + 1];
            byte prevR = row[(x - 1) * 4 + 2];
            byte prevA = row[(x - 1) * 4 + 3];
            for (; x < width; x++)
            {
                byte* p = row + (long)x * 4;
                byte cb = p[0], cg = p[1], cr = p[2], ca = p[3];
                dstB[idx] = unchecked((byte)(cb - prevB));
                dstG[idx] = unchecked((byte)(cg - prevG));
                dstR[idx] = unchecked((byte)(cr - prevR));
                dstA[idx] = unchecked((byte)(ca - prevA));
                prevB = cb; prevG = cg; prevR = cr; prevA = ca;
                idx++;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReconstructFromPlanarResidual(
        byte* srcB,
        byte* srcG,
        byte* srcR,
        byte* srcA,
        byte* dstBgra,
        int dstStride,
        int width,
        int height)
    {
        int idx = 0;
        for (int y = 0; y < height; y++)
        {
            uint* dstRow = (uint*)(dstBgra + (long)y * dstStride);
            byte accB = 0, accG = 0, accR = 0, accA = 0;
            int x = 0;
            for (; x + 4 <= width; x += 4)
            {
                accB = unchecked((byte)(accB + srcB[idx]));
                accG = unchecked((byte)(accG + srcG[idx]));
                accR = unchecked((byte)(accR + srcR[idx]));
                accA = unchecked((byte)(accA + srcA[idx]));
                dstRow[x] = (uint)(accB | (accG << 8) | (accR << 16) | (accA << 24));

                accB = unchecked((byte)(accB + srcB[idx + 1]));
                accG = unchecked((byte)(accG + srcG[idx + 1]));
                accR = unchecked((byte)(accR + srcR[idx + 1]));
                accA = unchecked((byte)(accA + srcA[idx + 1]));
                dstRow[x + 1] = (uint)(accB | (accG << 8) | (accR << 16) | (accA << 24));

                accB = unchecked((byte)(accB + srcB[idx + 2]));
                accG = unchecked((byte)(accG + srcG[idx + 2]));
                accR = unchecked((byte)(accR + srcR[idx + 2]));
                accA = unchecked((byte)(accA + srcA[idx + 2]));
                dstRow[x + 2] = (uint)(accB | (accG << 8) | (accR << 16) | (accA << 24));

                accB = unchecked((byte)(accB + srcB[idx + 3]));
                accG = unchecked((byte)(accG + srcG[idx + 3]));
                accR = unchecked((byte)(accR + srcR[idx + 3]));
                accA = unchecked((byte)(accA + srcA[idx + 3]));
                dstRow[x + 3] = (uint)(accB | (accG << 8) | (accR << 16) | (accA << 24));

                idx += 4;
            }
            for (; x < width; x++)
            {
                accB = unchecked((byte)(accB + srcB[idx]));
                accG = unchecked((byte)(accG + srcG[idx]));
                accR = unchecked((byte)(accR + srcR[idx]));
                accA = unchecked((byte)(accA + srcA[idx]));
                dstRow[x] = (uint)(accB | (accG << 8) | (accR << 16) | (accA << 24));
                idx++;
            }
        }
    }
}
