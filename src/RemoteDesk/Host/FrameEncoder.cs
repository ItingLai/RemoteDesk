using System.Buffers;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using RemoteDesk.Common;

namespace RemoteDesk.Host;

internal sealed record EncodedTile(int X, int Y, int W, int H, TileEncoding Encoding, byte[] Data);

/// <summary>
/// 區塊差異編碼器：把畫面切成 64x64 區塊，只送出有變動的部分（JPEG）；
/// 靜止一小段時間後再以無失真（Deflate / LZ4）或高品質重送，讓文字像原生畫面一樣銳利。
/// </summary>
internal sealed unsafe class FrameEncoder
{
    public const int Tile = 64;
    private static readonly List<EncodedTile> EmptyTiles = new(0);
    private readonly int _w, _h, _tx, _ty;
    private int _streamW, _streamH;
    private bool _isScaled;
    private readonly byte[] _prev; // pinned
    private readonly byte* _prevPtr;
    private byte[]? _scaledBuffer; // pinned, lazily allocated when downscaled
    private byte* _scaledPtr;
    private int[] _mapX0 = Array.Empty<int>();
    private int[] _mapX1 = Array.Empty<int>();
    private int[] _mapWx = Array.Empty<int>();
    private int[] _mapY0 = Array.Empty<int>();
    private int[] _mapY1 = Array.Empty<int>();
    private int[] _mapWy = Array.Empty<int>();
    private readonly long[] _changedAt;
    private readonly bool[] _needRefine;
    private bool _hasAnyPendingRefine;
    private byte[] _kindBuffer;
    private readonly List<(int x, int y, int w, int h, byte kind)> _rectsScratch = new(64);
    private readonly List<EncodedTile> _tilesResultScratch = new(64);
    private readonly List<PooledTileSlice> _pooledTilesScratch = new(64);
    private bool _forceKey = true;
    private static readonly ImageCodecInfo JpegCodec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
    [ThreadStatic] private static MemoryStream? t_encodeStream;
    [ThreadStatic] private static EncoderParameters? t_encoderParams;
    [ThreadStatic] private static int t_lastJpegQuality = -1;

    private readonly record struct PooledTileSlice(int X, int Y, int W, int H, TileEncoding Encoding, byte[] RentedBuffer, int Length);

    public int Quality { get; set; } = 70;
    public int CongestionQualityReduction { get; set; }
    public bool Lossless { get; set; } = false; // 外網預設採用 JPEG 高品質平滑補送，避免大量 Deflate 佔滿上傳頻寬
    public bool PreferLz4ForLossless { get; set; } = false;
    public bool PreferHybridSharpTiles { get; set; } = false;
    public int RefineDelayMs { get; set; } = 350;
    public int MaxRefineTilesPerFrame { get; set; } = 32; // 每次補送預算降至 32 塊 (<50KB)，避免影格突發造成外網佇列延遲飆升

    public bool HasPendingRefine => _hasAnyPendingRefine;
    public int OriginalWidth => _w;
    public int OriginalHeight => _h;
    public int StreamWidth => _streamW;
    public int StreamHeight => _streamH;
    public int Width => _streamW;
    public int Height => _streamH;

    public FrameEncoder(int width, int height)
    {
        _w = width;
        _h = height;
        _streamW = width;
        _streamH = height;
        _isScaled = false;
        _tx = (width + Tile - 1) / Tile;
        _ty = (height + Tile - 1) / Tile;
        _prev = GC.AllocateUninitializedArray<byte>(width * height * 4, pinned: true);
        _prevPtr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_prev));
        _changedAt = new long[_tx * _ty];
        _needRefine = new bool[_tx * _ty];
        _kindBuffer = new byte[_tx * _ty];
    }

    /// <summary>
    /// 配置目前的串流編碼解析度（必須 <= 原始擷取解析度）。
    /// 此設定與 JPEG Quality 完全解耦：僅由自適應解析度控制器或使用者模式切換呼叫。
    /// </summary>
    public void ConfigureStreamResolution(int streamWidth, int streamHeight)
    {
        int minW = Math.Min(2, Math.Max(1, _w));
        int minH = Math.Min(2, Math.Max(1, _h));
        int clampedW = Math.Clamp(streamWidth, minW, Math.Max(minW, _w));
        int clampedH = Math.Clamp(streamHeight, minH, Math.Max(minH, _h));
        if (clampedW == _streamW && clampedH == _streamH) return;

        _streamW = clampedW;
        _streamH = clampedH;
        _isScaled = (_streamW != _w || _streamH != _h);
        Array.Clear(_needRefine);
        Array.Clear(_changedAt);
        _hasAnyPendingRefine = false;
        _forceKey = true;

        if (!_isScaled) return;

        int neededBytes = Math.Max(1, _streamW * _streamH * 4);
        if (_scaledBuffer == null || _scaledBuffer.Length < neededBytes)
        {
            _scaledBuffer = GC.AllocateUninitializedArray<byte>(neededBytes, pinned: true);
            _scaledPtr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_scaledBuffer));
        }

        BuildResampleLut(_w, _h, _streamW, _streamH);
    }

    private void BuildResampleLut(int srcW, int srcH, int dstW, int dstH)
    {
        _mapX0 = new int[dstW];
        _mapX1 = new int[dstW];
        _mapWx = new int[dstW];
        _mapY0 = new int[dstH];
        _mapY1 = new int[dstH];
        _mapWy = new int[dstH];

        for (int dx = 0; dx < dstW; dx++)
        {
            double fx = Math.Clamp(((dx + 0.5) * srcW / dstW) - 0.5, 0.0, srcW - 1.0);
            int x0 = (int)Math.Floor(fx);
            int x1 = Math.Min(srcW - 1, x0 + 1);
            int wx = (int)Math.Round((fx - x0) * 16.0);
            _mapX0[dx] = x0;
            _mapX1[dx] = x1;
            _mapWx[dx] = Math.Clamp(wx, 0, 16);
        }

        for (int dy = 0; dy < dstH; dy++)
        {
            double fy = Math.Clamp(((dy + 0.5) * srcH / dstH) - 0.5, 0.0, srcH - 1.0);
            int y0 = (int)Math.Floor(fy);
            int y1 = Math.Min(srcH - 1, y0 + 1);
            int wy = (int)Math.Round((fy - y0) * 16.0);
            _mapY0[dy] = y0;
            _mapY1[dy] = y1;
            _mapWy[dy] = Math.Clamp(wy, 0, 16);
        }
    }

    public void RequestKeyframe() => _forceKey = true;

    internal void MarkExternalDirtyForRefine(IReadOnlyList<Rectangle>? dirtyRects, int srcW, int srcH, long nowMs)
    {
        int stx = (_streamW + Tile - 1) / Tile;
        int sty = (_streamH + Tile - 1) / Tile;
        if (dirtyRects == null || dirtyRects.Count == 0)
        {
            for (int i = 0; i < stx * sty; i++)
            {
                _changedAt[i] = nowMs;
                _needRefine[i] = true;
            }
            if (stx * sty > 0) _hasAnyPendingRefine = true;
            return;
        }

        double sx = srcW > 0 ? (double)_streamW / srcW : 1.0;
        double sy = srcH > 0 ? (double)_streamH / srcH : 1.0;
        bool marked = false;
        for (int i = 0; i < dirtyRects.Count; i++)
        {
            var r = dirtyRects[i];
            int x0 = Math.Clamp((int)Math.Floor(r.Left * sx), 0, _streamW);
            int y0 = Math.Clamp((int)Math.Floor(r.Top * sy), 0, _streamH);
            int x1 = Math.Clamp((int)Math.Ceiling(r.Right * sx), 0, _streamW);
            int y1 = Math.Clamp((int)Math.Ceiling(r.Bottom * sy), 0, _streamH);
            if (x1 <= x0 || y1 <= y0) continue;

            int tx0 = x0 / Tile;
            int ty0 = y0 / Tile;
            int tx1 = Math.Min(stx - 1, (x1 - 1) / Tile);
            int ty1 = Math.Min(sty - 1, (y1 - 1) / Tile);
            for (int ty = ty0; ty <= ty1; ty++)
            {
                for (int tx = tx0; tx <= tx1; tx++)
                {
                    int idx = ty * stx + tx;
                    _changedAt[idx] = nowMs;
                    _needRefine[idx] = true;
                    marked = true;
                }
            }
        }
        if (marked) _hasAnyPendingRefine = true;
    }

    internal bool HasReadyRefine(long nowMs)
    {
        if (!_hasAnyPendingRefine) return false;
        int stx = (_streamW + Tile - 1) / Tile;
        int sty = (_streamH + Tile - 1) / Tile;
        int tileTotal = stx * sty;
        for (int i = 0; i < tileTotal; i++)
        {
            if (_needRefine[i] && nowMs - _changedAt[i] >= RefineDelayMs)
                return true;
        }
        return false;
    }

    private void SyncRefineRectToPrev(IntPtr frameData, int frameStride, int x, int y, int w, int h)
    {
        if (frameData == IntPtr.Zero || frameData == (IntPtr)_prevPtr) return;
        byte* rawSrc = (byte*)frameData;
        int rawStride = frameStride > 0 ? frameStride : _w * 4;
        int dstStride = _streamW * 4;
        if (_isScaled)
        {
            ResampleRegionBgra(rawSrc, rawStride, _prevPtr, dstStride, x, y, w, h, allowParallel: false);
            return;
        }

        int rowBytes = w * 4;
        for (int row = 0; row < h; row++)
        {
            byte* s = rawSrc + (long)(y + row) * rawStride + (long)x * 4;
            byte* d = _prevPtr + (long)(y + row) * dstStride + (long)x * 4;
            Buffer.MemoryCopy(s, d, rowBytes, rowBytes);
        }
    }

    public int GetEffectiveTileQuality(long rectPixels, long totalPixels, bool isKeyframe) =>
        ComputeTileQuality(rectPixels, totalPixels, isKeyframe);

    private int ComputeTileQuality(long rectPixels, long totalPixels, bool isKeyframe)
    {
        int q = Math.Clamp(Quality, 10, 100);
        // 僅由真實網路壅塞遙測（CongestionQualityReduction）決定臨時壓縮降載，
        // 不再因 Lossless=true（文字靜止補送）而靜默屏蔽動態壅塞品質調整。
        int penalty = q >= 95 ? 0 : Math.Clamp(CongestionQualityReduction, 0, 20);
        if (isKeyframe)
        {
            return Math.Clamp(q - (penalty / 2), 10, 95);
        }
        return Math.Max(20, q - penalty);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CompareSpanSimd(byte* a, byte* b, int byteCount)
    {
        int i = 0;
        if (Vector256.IsHardwareAccelerated && byteCount >= 32)
        {
            for (; i <= byteCount - 32; i += 32)
            {
                var va = Vector256.Load(a + i);
                var vb = Vector256.Load(b + i);
                if (!Vector256.EqualsAll(va, vb)) return false;
            }
        }
        else if (Vector128.IsHardwareAccelerated && byteCount >= 16)
        {
            for (; i <= byteCount - 16; i += 16)
            {
                var va = Vector128.Load(a + i);
                var vb = Vector128.Load(b + i);
                if (!Vector128.EqualsAll(va, vb)) return false;
            }
        }

        while (i + 8 <= byteCount)
        {
            if (*(ulong*)(a + i) != *(ulong*)(b + i)) return false;
            i += 8;
        }
        while (i < byteCount)
        {
            if (a[i] != b[i]) return false;
            i++;
        }
        return true;
    }

    private void ResampleRegionBgra(byte* src, int srcStride, byte* dst, int dstStride, int dx0, int dy0, int dw, int dh, bool allowParallel = true)
    {
        if (_streamW * 2 == _w && _streamH * 2 == _h)
        {
            ResampleRegion2xBoxBgra(src, srcStride, dst, dstStride, dx0, dy0, dw, dh, allowParallel);
            return;
        }

        int[] x0Lut = _mapX0;
        int[] x1Lut = _mapX1;
        int[] wxLut = _mapWx;
        int[] y0Lut = _mapY0;
        int[] y1Lut = _mapY1;
        int[] wyLut = _mapWy;

        void ProcessRow(int dy)
        {
            int y0 = y0Lut[dy];
            int y1 = y1Lut[dy];
            int wy = wyLut[dy];
            int iwy = 16 - wy;
            byte* row0 = src + (long)y0 * srcStride;
            byte* row1 = src + (long)y1 * srcStride;
            uint* dstRow = (uint*)(dst + (long)dy * dstStride) + dx0;

            for (int i = 0; i < dw; i++)
            {
                int dx = dx0 + i;
                int x0 = x0Lut[dx];
                int x1 = x1Lut[dx];
                int wx = wxLut[dx];
                int iwx = 16 - wx;

                uint w00 = (uint)(iwx * iwy);
                uint w01 = (uint)(wx * iwy);
                uint w10 = (uint)(iwx * wy);
                uint w11 = (uint)(wx * wy);

                uint p00 = *(uint*)(row0 + (long)x0 * 4);
                uint p01 = *(uint*)(row0 + (long)x1 * 4);
                uint p10 = *(uint*)(row1 + (long)x0 * 4);
                uint p11 = *(uint*)(row1 + (long)x1 * 4);

                uint rb = ((p00 & 0x00FF00FFu) * w00)
                        + ((p01 & 0x00FF00FFu) * w01)
                        + ((p10 & 0x00FF00FFu) * w10)
                        + ((p11 & 0x00FF00FFu) * w11)
                        + 0x00800080u;

                uint g = (((p00 >> 8) & 0xFFu) * w00)
                       + (((p01 >> 8) & 0xFFu) * w01)
                       + (((p10 >> 8) & 0xFFu) * w10)
                       + (((p11 >> 8) & 0xFFu) * w11)
                       + 128u;

                dstRow[i] = ((rb >> 8) & 0x00FF00FFu) | (g & 0x0000FF00u) | 0xFF000000u;
            }
        }

        if (allowParallel && dh >= 64 && dw >= 128)
        {
            Parallel.For(dy0, dy0 + dh, ProcessRow);
        }
        else
        {
            for (int dy = dy0; dy < dy0 + dh; dy++) ProcessRow(dy);
        }
    }

    private void ResampleRegion2xBoxBgra(byte* src, int srcStride, byte* dst, int dstStride, int dx0, int dy0, int dw, int dh, bool allowParallel)
    {
        void ProcessRow(int dy)
        {
            int sy = dy << 1;
            byte* r0 = src + (long)sy * srcStride + (long)(dx0 << 1) * 4;
            byte* r1 = r0 + srcStride;
            uint* d = (uint*)(dst + (long)dy * dstStride) + dx0;

            int i = 0;
            if (Avx2.IsSupported && dw >= 4)
            {
                var alphaMask = Vector128.Create(0xFF000000u);
                for (; i <= dw - 4; i += 4)
                {
                    byte* p0 = r0 + (long)i * 8;
                    byte* p1 = r1 + (long)i * 8;
                    var v0 = Avx.LoadVector256(p0);
                    var v1 = Avx.LoadVector256(p1);
                    var vAvgY = Avx2.Average(v0, v1).AsUInt32();
                    var even = Avx2.Shuffle(vAvgY, 0x88);
                    var odd = Avx2.Shuffle(vAvgY, 0xDD);
                    var avg = Avx2.Average(even.AsByte(), odd.AsByte()).AsUInt64();
                    var packed = Avx2.Permute4x64(avg, 0b11_01_10_00).GetLower().AsUInt32();
                    Sse2.Store(d + i, Sse2.Or(packed, alphaMask));
                }
            }

            for (; i < dw; i++)
            {
                byte* p0 = r0 + (long)i * 8;
                byte* p1 = r1 + (long)i * 8;
                uint b = ((uint)p0[0] + p0[4] + p1[0] + p1[4] + 2u) >> 2;
                uint g = ((uint)p0[1] + p0[5] + p1[1] + p1[5] + 2u) >> 2;
                uint r = ((uint)p0[2] + p0[6] + p1[2] + p1[6] + 2u) >> 2;
                d[i] = 0xFF000000u | (r << 16) | (g << 8) | b;
            }
        }

        if (allowParallel && dh >= 64 && dw >= 128)
        {
            Parallel.For(dy0, dy0 + dh, ProcessRow);
        }
        else
        {
            for (int dy = dy0; dy < dy0 + dh; dy++) ProcessRow(dy);
        }
    }

    /// <summary>比對新畫面並產生要傳送的區塊。支援 DXGI 原生 Dirty/Move 元資料，避免 CPU 逐格記憶體比對。</summary>
    public List<EncodedTile> Encode(
        CapturedFrame frame,
        bool newFrame,
        long nowMs,
        out FrameType frameType,
        out IReadOnlyList<MoveRectangle>? outMoveRects)
    {
        bool key = _forceKey;
        _forceKey = false;
        outMoveRects = null;

        if (!newFrame && !key && (frame.HasMetadata || !_hasAnyPendingRefine))
        {
            frameType = FrameType.RegionUpdate;
            return EmptyTiles;
        }

        // ====== 1. DXGI 原生變動資訊處理路徑 ======
        if (frame.HasMetadata && (newFrame || key))
        {
            if (frame.Width != _w || frame.Height != _h) throw new ArgumentException("畫面尺寸改變");

            byte* rawSrc = (byte*)frame.Data;
            int rawStride = frame.Stride > 0 ? frame.Stride : _w * 4;

            if (key || frame.IsKeyFrame)
            {
                frameType = FrameType.FullFrame;
                int kQuality = ComputeTileQuality((long)_streamW * _streamH, (long)_streamW * _streamH, isKeyframe: true);

                EncodedTile fullTile;
                if (_isScaled)
                {
                    ResampleRegionBgra(rawSrc, rawStride, _scaledPtr, _streamW * 4, 0, 0, _streamW, _streamH, allowParallel: true);
                    fullTile = EncodeJpeg(0, 0, _streamW, _streamH, kQuality, _scaledPtr, _streamW * 4);
                }
                else
                {
                    if (rawSrc != null && (IntPtr)_prevPtr != (IntPtr)rawSrc)
                    {
                        Buffer.MemoryCopy(rawSrc, _prevPtr, (long)_w * _h * 4, (long)_w * _h * 4);
                    }
                    fullTile = (rawSrc != null && PreferHybridSharpTiles && FastScreenTileCodec.IsSharpUiTile(rawSrc, rawStride, _w, _h))
                        ? EncodeLz4Delta(0, 0, _w, _h, rawSrc, rawStride)
                        : EncodeJpeg(0, 0, _w, _h, kQuality, rawSrc, rawStride);
                }
                _tilesResultScratch.Clear();
                _tilesResultScratch.Add(fullTile);
                return _tilesResultScratch;
            }

            List<Rectangle> consolidated;
            byte* encSrc;
            int encStride;

            if (_isScaled)
            {
                outMoveRects = ResolutionProfileManager.ScaleMoveRectangles(frame.MoveRectangles, _w, _h, _streamW, _streamH);
                var scaledDirty = ResolutionProfileManager.ScaleDirtyRectangles(
                    frame.DirtyRectangles ?? Array.Empty<Rectangle>(), _w, _h, _streamW, _streamH);
                consolidated = ConsolidateDirtyRectangles(scaledDirty, _streamW, _streamH);
                encSrc = _scaledPtr;
                encStride = _streamW * 4;
            }
            else
            {
                outMoveRects = ResolutionProfileManager.ClipMoveRectangles(frame.MoveRectangles, _w, _h);
                consolidated = ConsolidateDirtyRectangles(frame.DirtyRectangles ?? Array.Empty<Rectangle>(), _w, _h);
                encSrc = rawSrc;
                encStride = rawStride;
            }

            if (consolidated.Count == 0 && (outMoveRects == null || outMoveRects.Count == 0))
            {
                frameType = FrameType.RegionUpdate;
                return EmptyTiles;
            }

            frameType = (outMoveRects != null && outMoveRects.Count > 0)
                ? FrameType.MoveAndRegion
                : FrameType.RegionUpdate;

            _tilesResultScratch.Clear();
            long totalStreamPixels = (long)_streamW * _streamH;

            if (consolidated.Count == 1)
            {
                var r = consolidated[0];
                if (_isScaled)
                {
                    ResampleRegionBgra(rawSrc, rawStride, _scaledPtr, _streamW * 4, r.X, r.Y, r.Width, r.Height, allowParallel: true);
                }
                if (PreferHybridSharpTiles
                    && r.Width * r.Height <= 256 * 256
                    && FastScreenTileCodec.IsSharpUiTile(encSrc + (long)r.Y * encStride + (long)r.X * 4, encStride, r.Width, r.Height))
                {
                    _tilesResultScratch.Add(EncodeLz4Delta(r.X, r.Y, r.Width, r.Height, encSrc, encStride));
                }
                else
                {
                    int q = ComputeTileQuality((long)r.Width * r.Height, totalStreamPixels, isKeyframe: false);
                    _tilesResultScratch.Add(EncodeJpeg(r.X, r.Y, r.Width, r.Height, q, encSrc, encStride));
                    if (Lossless && PreferHybridSharpTiles && r.Width * r.Height < totalStreamPixels * 0.70)
                        MarkStreamRectForRefine(r, nowMs);
                }
            }
            else if (consolidated.Count > 1)
            {
                var tileArray = new EncodedTile[consolidated.Count];
                var refinedMask = (Lossless && PreferHybridSharpTiles) ? new bool[consolidated.Count] : null;
                Parallel.For(0, consolidated.Count, i =>
                {
                    var r = consolidated[i];
                    if (_isScaled)
                    {
                        ResampleRegionBgra(rawSrc, rawStride, _scaledPtr, _streamW * 4, r.X, r.Y, r.Width, r.Height, allowParallel: false);
                    }
                    if (PreferHybridSharpTiles
                        && r.Width * r.Height <= 256 * 256
                        && FastScreenTileCodec.IsSharpUiTile(encSrc + (long)r.Y * encStride + (long)r.X * 4, encStride, r.Width, r.Height))
                    {
                        tileArray[i] = EncodeLz4Delta(r.X, r.Y, r.Width, r.Height, encSrc, encStride);
                        if (refinedMask != null) refinedMask[i] = true;
                    }
                    else
                    {
                        int q = ComputeTileQuality((long)r.Width * r.Height, totalStreamPixels, isKeyframe: false);
                        tileArray[i] = EncodeJpeg(r.X, r.Y, r.Width, r.Height, q, encSrc, encStride);
                    }
                });
                _tilesResultScratch.AddRange(tileArray);
                if (refinedMask != null)
                {
                    for (int i = 0; i < consolidated.Count; i++)
                    {
                        if (!refinedMask[i])
                            MarkStreamRectForRefine(consolidated[i], nowMs);
                    }
                }
            }

            return _tilesResultScratch;
        }

        // ====== 2. GDI / 無元資料軟體比對降級路徑 ======
        frameType = key ? FrameType.FullFrame : FrameType.RegionUpdate;

        int stx = (_streamW + Tile - 1) / Tile;
        int sty = (_streamH + Tile - 1) / Tile;
        int tileTotal = stx * sty;
        if (_kindBuffer.Length < tileTotal) _kindBuffer = new byte[tileTotal];
        Array.Clear(_kindBuffer, 0, tileTotal);
        var kind = _kindBuffer;

        if (newFrame || key)
        {
            if (frame.Width != _w || frame.Height != _h) throw new ArgumentException("畫面尺寸改變");
            byte* rawSrc = (byte*)frame.Data;
            int rawStride = frame.Stride > 0 ? frame.Stride : _w * 4;
            byte* src;
            int srcStride;
            if (_isScaled)
            {
                ResampleRegionBgra(rawSrc, rawStride, _scaledPtr, _streamW * 4, 0, 0, _streamW, _streamH, allowParallel: true);
                src = _scaledPtr;
                srcStride = _streamW * 4;
            }
            else
            {
                src = rawSrc;
                srcStride = rawStride;
            }

            int dstStride = _streamW * 4;
            byte* dst = _prevPtr;
            int anyChanged = 0;
            Parallel.For(0, sty, ty =>
            {
                int y0 = ty * Tile, y1 = Math.Min(_streamH, y0 + Tile);
                for (int tx = 0; tx < stx; tx++)
                {
                    int x0 = tx * Tile, x1 = Math.Min(_streamW, x0 + Tile);
                    int bytes = (x1 - x0) * 4;
                    bool changed = key;
                    if (!changed)
                    {
                        long xByteOff = (long)x0 * 4;
                        for (int y = y0; y < y1; y++)
                        {
                            if (!CompareSpanSimd(src + (long)y * srcStride + xByteOff, dst + (long)y * dstStride + xByteOff, bytes))
                            {
                                changed = true;
                                break;
                            }
                        }
                    }
                    if (changed)
                    {
                        long xByteOff = (long)x0 * 4;
                        for (int y = y0; y < y1; y++)
                            Buffer.MemoryCopy(src + (long)y * srcStride + xByteOff, dst + (long)y * dstStride + xByteOff, bytes, bytes);
                        int idx = ty * stx + tx;
                        if (PreferHybridSharpTiles
                            && FastScreenTileCodec.IsSharpUiTile(dst + (long)y0 * dstStride + xByteOff, dstStride, x1 - x0, y1 - y0))
                        {
                            kind[idx] = 3;
                            _needRefine[idx] = false;
                        }
                        else
                        {
                            kind[idx] = 1;
                            if (Lossless)
                            {
                                _changedAt[idx] = nowMs;
                                _needRefine[idx] = true;
                                Volatile.Write(ref anyChanged, 1);
                            }
                        }
                    }
                }
            });
            if (Lossless && anyChanged != 0) _hasAnyPendingRefine = true;
        }

        if (_hasAnyPendingRefine)
        {
            if (!Lossless)
            {
                Array.Clear(_needRefine);
                _hasAnyPendingRefine = false;
            }
            else
            {
                int refineBudget = MaxRefineTilesPerFrame;
                bool anyRemaining = false;
                for (int i = 0; i < tileTotal; i++)
                {
                    if (_needRefine[i])
                    {
                        if (kind[i] == 0 && refineBudget > 0 && nowMs - _changedAt[i] >= RefineDelayMs)
                        {
                            kind[i] = 2;
                            _needRefine[i] = false;
                            refineBudget--;
                        }
                        else
                        {
                            anyRemaining = true;
                        }
                    }
                }
                _hasAnyPendingRefine = anyRemaining;
            }
        }

        _rectsScratch.Clear();
        var rects = _rectsScratch;
        for (int ty = 0; ty < sty; ty++)
        {
            int tx = 0;
            while (tx < stx)
            {
                byte k = kind[ty * stx + tx];
                if (k == 0) { tx++; continue; }
                int start = tx;
                while (tx < stx && kind[ty * stx + tx] == k) tx++;
                int x = start * Tile, y = ty * Tile;
                rects.Add((x, y, Math.Min(_streamW, tx * Tile) - x, Math.Min(_streamH, y + Tile) - y, k));
            }
        }

        if (rects.Count > 1)
        {
            for (int i = 0; i < rects.Count; i++)
            {
                var cur = rects[i];
                int j = i + 1;
                while (j < rects.Count)
                {
                    var next = rects[j];
                    if (cur.kind == next.kind && cur.x == next.x && cur.w == next.w && (cur.y + cur.h) == next.y)
                    {
                        cur = (cur.x, cur.y, cur.w, cur.h + next.h, cur.kind);
                        rects[i] = cur;
                        rects.RemoveAt(j);
                    }
                    else
                    {
                        j++;
                    }
                }
            }
        }

        if (rects.Count == 0) return EmptyTiles;

        _tilesResultScratch.Clear();
        long totalPixels = (long)_streamW * _streamH;

        if (rects.Count == 1)
        {
            var r = rects[0];
            if (r.kind == 1)
            {
                int q = ComputeTileQuality((long)r.w * r.h, totalPixels, isKeyframe: key);
                _tilesResultScratch.Add(EncodeJpeg(r.x, r.y, r.w, r.h, q));
            }
            else if (r.kind == 3)
            {
                _tilesResultScratch.Add(EncodeLz4Delta(r.x, r.y, r.w, r.h, _prevPtr, _streamW * 4));
            }
            else
            {
                _tilesResultScratch.Add(Lossless
                    ? (PreferHybridSharpTiles ? EncodeLz4Delta(r.x, r.y, r.w, r.h, _prevPtr, _streamW * 4)
                        : (PreferLz4ForLossless ? EncodeLz4(r.x, r.y, r.w, r.h) : EncodeDeflate(r.x, r.y, r.w, r.h)))
                    : EncodeJpeg(r.x, r.y, r.w, r.h, 92));
            }
            return _tilesResultScratch;
        }

        var result = new EncodedTile[rects.Count];
        Parallel.For(0, rects.Count, i =>
        {
            var r = rects[i];
            if (r.kind == 1)
            {
                int q = ComputeTileQuality((long)r.w * r.h, totalPixels, isKeyframe: key);
                result[i] = EncodeJpeg(r.x, r.y, r.w, r.h, q);
            }
            else if (r.kind == 3)
            {
                result[i] = EncodeLz4Delta(r.x, r.y, r.w, r.h, _prevPtr, _streamW * 4);
            }
            else
            {
                result[i] = Lossless
                    ? (PreferHybridSharpTiles ? EncodeLz4Delta(r.x, r.y, r.w, r.h, _prevPtr, _streamW * 4)
                        : (PreferLz4ForLossless ? EncodeLz4(r.x, r.y, r.w, r.h) : EncodeDeflate(r.x, r.y, r.w, r.h)))
                    : EncodeJpeg(r.x, r.y, r.w, r.h, 92);
            }
        });
        _tilesResultScratch.AddRange(result);
        return _tilesResultScratch;
    }

    public List<EncodedTile> Encode(CapturedFrame frame, bool newFrame, long nowMs) =>
        Encode(frame, newFrame, nowMs, out _, out _);

    /// <summary>
    /// 零 LOH 配置編碼並直接序列化至 ArrayPool 租借封包（供 HostSession 熱路徑使用）。
    /// 回傳 false 表示本幀無任何更新（不配置任何位元組）。
    /// </summary>
    internal bool TryEncodeAndSerializePooled(
        CapturedFrame frame,
        bool newFrame,
        long nowMs,
        uint seq,
        uint frameVersion,
        uint baseVersion,
        uint streamConfigVersion,
        out FrameType frameType,
        out IReadOnlyList<MoveRectangle>? outMoveRects,
        out IMemoryOwner<byte>? owner,
        out int packetLength)
    {
        owner = null;
        packetLength = 0;
        bool key = _forceKey;
        _forceKey = false;
        outMoveRects = null;

        if (!newFrame && !key && !_hasAnyPendingRefine)
        {
            frameType = FrameType.RegionUpdate;
            return false;
        }

        _pooledTilesScratch.Clear();
        try
        {
            if (frame.HasMetadata && (newFrame || key))
            {
                if (frame.Width != _w || frame.Height != _h) throw new ArgumentException("畫面尺寸改變");

                byte* rawSrc = (byte*)frame.Data;
                int rawStride = frame.Stride > 0 ? frame.Stride : _w * 4;

                if (key || frame.IsKeyFrame)
                {
                    frameType = FrameType.FullFrame;
                    int kQuality = ComputeTileQuality((long)_streamW * _streamH, (long)_streamW * _streamH, isKeyframe: true);
                    if (_isScaled)
                    {
                        ResampleRegionBgra(rawSrc, rawStride, _scaledPtr, _streamW * 4, 0, 0, _streamW, _streamH, allowParallel: true);
                        EncodeRectAdaptiveJpegPooled(0, 0, _streamW, _streamH, kQuality, _scaledPtr, _streamW * 4, _pooledTilesScratch);
                    }
                    else
                    {
                        if (rawSrc != null && (IntPtr)_prevPtr != (IntPtr)rawSrc)
                            Buffer.MemoryCopy(rawSrc, _prevPtr, (long)_w * _h * 4, (long)_w * _h * 4);
                        if (rawSrc != null && PreferHybridSharpTiles && FastScreenTileCodec.IsSharpUiTile(rawSrc, rawStride, _w, _h))
                            _pooledTilesScratch.Add(EncodeLz4DeltaPooled(0, 0, _w, _h, rawSrc, rawStride));
                        else
                            EncodeRectAdaptiveJpegPooled(0, 0, _w, _h, kQuality, rawSrc, rawStride, _pooledTilesScratch);
                    }
                }
                else
                {
                    List<Rectangle> consolidated;
                    byte* encSrc;
                    int encStride;
                    if (_isScaled)
                    {
                        outMoveRects = ResolutionProfileManager.ScaleMoveRectangles(frame.MoveRectangles, _w, _h, _streamW, _streamH);
                        var scaledDirty = ResolutionProfileManager.ScaleDirtyRectangles(
                            frame.DirtyRectangles ?? Array.Empty<Rectangle>(), _w, _h, _streamW, _streamH);
                        consolidated = ConsolidateDirtyRectangles(scaledDirty, _streamW, _streamH);
                        encSrc = _scaledPtr;
                        encStride = _streamW * 4;
                    }
                    else
                    {
                        outMoveRects = ResolutionProfileManager.ClipMoveRectangles(frame.MoveRectangles, _w, _h);
                        consolidated = ConsolidateDirtyRectangles(frame.DirtyRectangles ?? Array.Empty<Rectangle>(), _w, _h);
                        encSrc = rawSrc;
                        encStride = rawStride;
                    }

                    if (consolidated.Count == 0 && (outMoveRects == null || outMoveRects.Count == 0))
                    {
                        frameType = FrameType.RegionUpdate;
                        return false;
                    }

                    frameType = (outMoveRects != null && outMoveRects.Count > 0)
                        ? FrameType.MoveAndRegion
                        : FrameType.RegionUpdate;

                    long totalStreamPixels = (long)_streamW * _streamH;
                    if (consolidated.Count == 1)
                    {
                        var r = consolidated[0];
                        if (_isScaled)
                            ResampleRegionBgra(rawSrc, rawStride, _scaledPtr, _streamW * 4, r.X, r.Y, r.Width, r.Height, allowParallel: true);
                        if (PreferHybridSharpTiles
                            && r.Width * r.Height <= 256 * 256
                            && FastScreenTileCodec.IsSharpUiTile(encSrc + (long)r.Y * encStride + (long)r.X * 4, encStride, r.Width, r.Height))
                        {
                            _pooledTilesScratch.Add(EncodeLz4DeltaPooled(r.X, r.Y, r.Width, r.Height, encSrc, encStride));
                        }
                        else
                        {
                            int q = ComputeTileQuality((long)r.Width * r.Height, totalStreamPixels, isKeyframe: false);
                            EncodeRectAdaptiveJpegPooled(r.X, r.Y, r.Width, r.Height, q, encSrc, encStride, _pooledTilesScratch);
                            if (Lossless && PreferHybridSharpTiles && r.Width * r.Height < totalStreamPixels * 0.70)
                                MarkStreamRectForRefine(r, nowMs);
                        }
                    }
                    else if (consolidated.Count > 1)
                    {
                        var arr = new PooledTileSlice[consolidated.Count];
                        var refinedMask = (Lossless && PreferHybridSharpTiles) ? new bool[consolidated.Count] : null;
                        Parallel.For(0, consolidated.Count, i =>
                        {
                            var r = consolidated[i];
                            if (_isScaled)
                                ResampleRegionBgra(rawSrc, rawStride, _scaledPtr, _streamW * 4, r.X, r.Y, r.Width, r.Height, allowParallel: false);
                            if (PreferHybridSharpTiles
                                && r.Width * r.Height <= 256 * 256
                                && FastScreenTileCodec.IsSharpUiTile(encSrc + (long)r.Y * encStride + (long)r.X * 4, encStride, r.Width, r.Height))
                            {
                                arr[i] = EncodeLz4DeltaPooled(r.X, r.Y, r.Width, r.Height, encSrc, encStride);
                                if (refinedMask != null) refinedMask[i] = true;
                            }
                            else
                            {
                                int q = ComputeTileQuality((long)r.Width * r.Height, totalStreamPixels, isKeyframe: false);
                                arr[i] = EncodeJpegPooled(r.X, r.Y, r.Width, r.Height, q, encSrc, encStride);
                            }
                        });
                        _pooledTilesScratch.AddRange(arr);
                        if (refinedMask != null)
                        {
                            for (int i = 0; i < consolidated.Count; i++)
                            {
                                if (!refinedMask[i])
                                    MarkStreamRectForRefine(consolidated[i], nowMs);
                            }
                        }
                    }
                }
            }
            else
            {
                frameType = key ? FrameType.FullFrame : FrameType.RegionUpdate;
                int stx = (_streamW + Tile - 1) / Tile;
                int sty = (_streamH + Tile - 1) / Tile;
                int tileTotal = stx * sty;
                if (_kindBuffer.Length < tileTotal) _kindBuffer = new byte[tileTotal];
                Array.Clear(_kindBuffer, 0, tileTotal);
                var kind = _kindBuffer;

                if (newFrame || key)
                {
                    if (frame.Width != _w || frame.Height != _h) throw new ArgumentException("畫面尺寸改變");
                    byte* rawSrc = (byte*)frame.Data;
                    int rawStride = frame.Stride > 0 ? frame.Stride : _w * 4;
                    byte* src;
                    int srcStride;
                    if (_isScaled)
                    {
                        ResampleRegionBgra(rawSrc, rawStride, _scaledPtr, _streamW * 4, 0, 0, _streamW, _streamH, allowParallel: true);
                        src = _scaledPtr;
                        srcStride = _streamW * 4;
                    }
                    else
                    {
                        src = rawSrc;
                        srcStride = rawStride;
                    }

                    int dstStride = _streamW * 4;
                    byte* dst = _prevPtr;
                    int anyChanged = 0;
                    Parallel.For(0, sty, ty =>
                    {
                        int y0 = ty * Tile, y1 = Math.Min(_streamH, y0 + Tile);
                        for (int tx = 0; tx < stx; tx++)
                        {
                            int x0 = tx * Tile, x1 = Math.Min(_streamW, x0 + Tile);
                            int bytes = (x1 - x0) * 4;
                            bool changed = key;
                            if (!changed)
                            {
                                long xByteOff = (long)x0 * 4;
                                for (int y = y0; y < y1; y++)
                                {
                                    if (!CompareSpanSimd(src + (long)y * srcStride + xByteOff, dst + (long)y * dstStride + xByteOff, bytes))
                                    {
                                        changed = true;
                                        break;
                                    }
                                }
                            }
                            if (changed)
                            {
                                long xByteOff = (long)x0 * 4;
                                for (int y = y0; y < y1; y++)
                                    Buffer.MemoryCopy(src + (long)y * srcStride + xByteOff, dst + (long)y * dstStride + xByteOff, bytes, bytes);
                                int idx = ty * stx + tx;
                                if (PreferHybridSharpTiles
                                    && FastScreenTileCodec.IsSharpUiTile(dst + (long)y0 * dstStride + xByteOff, dstStride, x1 - x0, y1 - y0))
                                {
                                    kind[idx] = 3;
                                    _needRefine[idx] = false;
                                }
                                else
                                {
                                    kind[idx] = 1;
                                    if (Lossless)
                                    {
                                        _changedAt[idx] = nowMs;
                                        _needRefine[idx] = true;
                                        Volatile.Write(ref anyChanged, 1);
                                    }
                                }
                            }
                        }
                    });
                    if (Lossless && anyChanged != 0) _hasAnyPendingRefine = true;
                }

                if (_hasAnyPendingRefine)
                {
                    if (!Lossless)
                    {
                        Array.Clear(_needRefine);
                        _hasAnyPendingRefine = false;
                    }
                    else
                    {
                        int refineBudget = MaxRefineTilesPerFrame;
                        bool anyRemaining = false;
                        for (int i = 0; i < tileTotal; i++)
                        {
                            if (_needRefine[i])
                            {
                                if (kind[i] == 0 && refineBudget > 0 && nowMs - _changedAt[i] >= RefineDelayMs)
                                {
                                    kind[i] = 2;
                                    _needRefine[i] = false;
                                    refineBudget--;
                                }
                                else
                                {
                                    anyRemaining = true;
                                }
                            }
                        }
                        _hasAnyPendingRefine = anyRemaining;
                    }
                }

                _rectsScratch.Clear();
                var rects = _rectsScratch;
                for (int ty = 0; ty < sty; ty++)
                {
                    int tx = 0;
                    while (tx < stx)
                    {
                        byte k = kind[ty * stx + tx];
                        if (k == 0) { tx++; continue; }
                        int start = tx;
                        while (tx < stx && kind[ty * stx + tx] == k) tx++;
                        int x = start * Tile, y = ty * Tile;
                        rects.Add((x, y, Math.Min(_streamW, tx * Tile) - x, Math.Min(_streamH, y + Tile) - y, k));
                    }
                }

                if (rects.Count > 1)
                {
                    for (int i = 0; i < rects.Count; i++)
                    {
                        var cur = rects[i];
                        int j = i + 1;
                        while (j < rects.Count)
                        {
                            var next = rects[j];
                            if (cur.kind == next.kind && cur.x == next.x && cur.w == next.w && (cur.y + cur.h) == next.y)
                            {
                                cur = (cur.x, cur.y, cur.w, cur.h + next.h, cur.kind);
                                rects[i] = cur;
                                rects.RemoveAt(j);
                            }
                            else
                            {
                                j++;
                            }
                        }
                    }
                }

                if (rects.Count == 0) return false;

                long totalPixels = (long)_streamW * _streamH;
                bool syncRefineFromFrame = !newFrame && !key && frame.Data != IntPtr.Zero;
                if (rects.Count == 1)
                {
                    var r = rects[0];
                    if (r.kind == 1)
                    {
                        int q = ComputeTileQuality((long)r.w * r.h, totalPixels, isKeyframe: key);
                        EncodeRectAdaptiveJpegPooled(r.x, r.y, r.w, r.h, q, null, 0, _pooledTilesScratch);
                    }
                    else if (r.kind == 3)
                    {
                        _pooledTilesScratch.Add(EncodeLz4DeltaPooled(r.x, r.y, r.w, r.h, _prevPtr, _streamW * 4));
                    }
                    else
                    {
                        if (syncRefineFromFrame) SyncRefineRectToPrev(frame.Data, frame.Stride, r.x, r.y, r.w, r.h);
                        _pooledTilesScratch.Add(Lossless
                            ? (PreferHybridSharpTiles ? EncodeLz4DeltaPooled(r.x, r.y, r.w, r.h, _prevPtr, _streamW * 4)
                                : (PreferLz4ForLossless ? EncodeLz4Pooled(r.x, r.y, r.w, r.h) : EncodeDeflatePooled(r.x, r.y, r.w, r.h)))
                            : EncodeJpegPooled(r.x, r.y, r.w, r.h, 92));
                    }
                }
                else
                {
                    var arr = new PooledTileSlice[rects.Count];
                    Parallel.For(0, rects.Count, i =>
                    {
                        var r = rects[i];
                        if (r.kind == 1)
                        {
                            int q = ComputeTileQuality((long)r.w * r.h, totalPixels, isKeyframe: key);
                            arr[i] = EncodeJpegPooled(r.x, r.y, r.w, r.h, q);
                        }
                        else if (r.kind == 3)
                        {
                            arr[i] = EncodeLz4DeltaPooled(r.x, r.y, r.w, r.h, _prevPtr, _streamW * 4);
                        }
                        else
                        {
                            if (syncRefineFromFrame) SyncRefineRectToPrev(frame.Data, frame.Stride, r.x, r.y, r.w, r.h);
                            arr[i] = Lossless
                                ? (PreferHybridSharpTiles ? EncodeLz4DeltaPooled(r.x, r.y, r.w, r.h, _prevPtr, _streamW * 4)
                                    : (PreferLz4ForLossless ? EncodeLz4Pooled(r.x, r.y, r.w, r.h) : EncodeDeflatePooled(r.x, r.y, r.w, r.h)))
                                : EncodeJpegPooled(r.x, r.y, r.w, r.h, 92);
                        }
                    });
                    _pooledTilesScratch.AddRange(arr);
                }
            }

            if (_pooledTilesScratch.Count == 0 && (outMoveRects == null || outMoveRects.Count == 0))
                return false;

            int moveCount = outMoveRects?.Count ?? 0;
            int totalTilePayload = 0;
            for (int i = 0; i < _pooledTilesScratch.Count; i++)
                totalTilePayload += _pooledTilesScratch[i].Length + 16;

            int capSize = 36 + (moveCount * 24) + totalTilePayload;
            var w = PacketWriter.Rent((byte)HostMsg.VideoFrame, capSize);
            try
            {
                byte rawFrameType = streamConfigVersion > 0
                    ? (byte)((byte)frameType | 0x80)
                    : (byte)frameType;
                w.U32(seq).I32(_streamW).I32(_streamH).U32(frameVersion).U32(baseVersion).U8(rawFrameType);
                if (streamConfigVersion > 0) w.U32(streamConfigVersion);

                w.U16((ushort)moveCount);
                if (outMoveRects != null)
                {
                    for (int i = 0; i < outMoveRects.Count; i++)
                    {
                        var m = outMoveRects[i];
                        w.I32(m.SourcePoint.X).I32(m.SourcePoint.Y)
                         .I32(m.DestinationRect.X).I32(m.DestinationRect.Y)
                         .I32(m.DestinationRect.Width).I32(m.DestinationRect.Height);
                    }
                }

                w.U16((ushort)_pooledTilesScratch.Count);
                for (int i = 0; i < _pooledTilesScratch.Count; i++)
                {
                    var t = _pooledTilesScratch[i];
                    w.U16((ushort)t.X).U16((ushort)t.Y).U16((ushort)t.W).U16((ushort)t.H).U8((byte)t.Encoding)
                     .Bytes(t.RentedBuffer.AsSpan(0, t.Length));
                }

                owner = w.DetachOwner(out packetLength);
                return true;
            }
            catch
            {
                w.Dispose();
                throw;
            }
        }
        finally
        {
            for (int i = 0; i < _pooledTilesScratch.Count; i++)
            {
                if (_pooledTilesScratch[i].RentedBuffer != null)
                    ArrayPool<byte>.Shared.Return(_pooledTilesScratch[i].RentedBuffer);
            }
            _pooledTilesScratch.Clear();
        }
    }

    /// <summary>
    /// 合併 Dirty Rectangles，過濾超出邊界及零面積區域，合併相鄰及重疊區塊。
    /// </summary>
    public static List<Rectangle> ConsolidateDirtyRectangles(IReadOnlyList<Rectangle> rawRects, int screenWidth, int screenHeight)
    {
        if (rawRects == null || rawRects.Count == 0) return new List<Rectangle>();

        var list = new List<Rectangle>(rawRects.Count);
        var screenBounds = new Rectangle(0, 0, screenWidth, screenHeight);
        long totalArea = 0;

        for (int i = 0; i < rawRects.Count; i++)
        {
            var intersect = Rectangle.Intersect(rawRects[i], screenBounds);
            if (intersect.Width > 0 && intersect.Height > 0)
            {
                list.Add(intersect);
                totalArea += (long)intersect.Width * intersect.Height;
            }
        }

        if (list.Count <= 1) return list;

        if (totalArea >= (long)screenWidth * screenHeight * 0.70 || list.Count > 32)
        {
            int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
            for (int i = 0; i < list.Count; i++)
            {
                var r = list[i];
                if (r.Left < minX) minX = r.Left;
                if (r.Top < minY) minY = r.Top;
                if (r.Right > maxX) maxX = r.Right;
                if (r.Bottom > maxY) maxY = r.Bottom;
            }
            return new List<Rectangle> { new Rectangle(minX, minY, maxX - minX, maxY - minY) };
        }

        bool merged = true;
        while (merged && list.Count > 1)
        {
            merged = false;
            for (int i = 0; i < list.Count - 1 && !merged; i++)
            {
                for (int j = i + 1; j < list.Count; j++)
                {
                    var r1 = list[i];
                    var r2 = list[j];
                    var inflated = Rectangle.Inflate(r1, 16, 16);
                    if (inflated.IntersectsWith(r2))
                    {
                        list[i] = Rectangle.Union(r1, r2);
                        list.RemoveAt(j);
                        merged = true;
                        break;
                    }
                }
            }
        }

        return list;
    }

    private MemoryStream EncodeJpegToThreadStream(int x, int y, int w, int h, int quality, byte* pSrc, int stride)
    {
        byte* p = (pSrc != null) ? pSrc : _prevPtr;
        int s = (stride > 0) ? stride : _streamW * 4;
        using var bmp = new Bitmap(w, h, s, PixelFormat.Format32bppRgb, (IntPtr)(p + (long)y * s + x * 4));

        var ms = t_encodeStream;
        if (ms == null)
        {
            ms = new MemoryStream(Math.Max(16384, w * h / 4));
            t_encodeStream = ms;
        }
        else
        {
            ms.SetLength(0);
        }

        var ep = t_encoderParams;
        if (ep == null)
        {
            ep = new EncoderParameters(1);
            t_encoderParams = ep;
            t_lastJpegQuality = -1;
        }

        if (quality != t_lastJpegQuality || ep.Param[0] == null)
        {
            ep.Param[0]?.Dispose();
            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
            t_lastJpegQuality = quality;
        }

        bmp.Save(ms, JpegCodec, ep);
        return ms;
    }

    private EncodedTile EncodeJpeg(int x, int y, int w, int h, int quality, byte* pSrc = null, int stride = 0)
    {
        var ms = EncodeJpegToThreadStream(x, y, w, h, quality, pSrc, stride);
        if (ms.TryGetBuffer(out var seg))
        {
            return new EncodedTile(x, y, w, h, TileEncoding.Jpeg, seg.AsSpan().ToArray());
        }
        return new EncodedTile(x, y, w, h, TileEncoding.Jpeg, ms.ToArray());
    }

    private void EncodeRectAdaptiveJpegPooled(
        int x, int y, int w, int h, int quality,
        byte* pSrc, int stride, List<PooledTileSlice> dst)
    {
        if (w * h >= 640 * 480 && h >= 256 && Environment.ProcessorCount >= 4)
        {
            const int MaxStripPixels = 240_000;
            int byPixels = (w * h + MaxStripPixels - 1) / MaxStripPixels;
            int stripCount = Math.Clamp(Math.Max(Math.Min(Environment.ProcessorCount, 8), byPixels), 2, 16);
            var strips = new PooledTileSlice[stripCount];
            int baseH = h / stripCount;
            int remH = h % stripCount;
            Parallel.For(0, stripCount, s =>
            {
                int sy = y + s * baseH + Math.Min(s, remH);
                int sh = baseH + (s < remH ? 1 : 0);
                strips[s] = EncodeJpegPooled(x, sy, w, sh, quality, pSrc, stride);
            });
            dst.AddRange(strips);
            return;
        }
        dst.Add(EncodeJpegPooled(x, y, w, h, quality, pSrc, stride));
    }

    private PooledTileSlice EncodeJpegPooled(int x, int y, int w, int h, int quality, byte* pSrc = null, int stride = 0)
    {
        var ms = EncodeJpegToThreadStream(x, y, w, h, quality, pSrc, stride);
        if (ms.TryGetBuffer(out var seg))
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent(seg.Count);
            seg.AsSpan().CopyTo(rented);
            return new PooledTileSlice(x, y, w, h, TileEncoding.Jpeg, rented, seg.Count);
        }
        byte[] arr = ms.ToArray();
        byte[] rentedFallback = ArrayPool<byte>.Shared.Rent(arr.Length);
        arr.CopyTo(rentedFallback, 0);
        return new PooledTileSlice(x, y, w, h, TileEncoding.Jpeg, rentedFallback, arr.Length);
    }

    private EncodedTile EncodeDeflate(int x, int y, int w, int h)
    {
        int rowLen = w * 3;
        byte[] row = ArrayPool<byte>.Shared.Rent(rowLen);
        try
        {
            using var ms = new MemoryStream(w * h);
            using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                byte* p = _prevPtr;
                int stride = _streamW * 4;
                for (int yy = 0; yy < h; yy++)
                {
                    byte* s = p + (long)(y + yy) * stride + x * 4;
                    for (int xx = 0, o = 0; xx < w; xx++, s += 4, o += 3)
                    {
                        row[o] = s[0]; row[o + 1] = s[1]; row[o + 2] = s[2];
                    }
                    z.Write(row, 0, rowLen);
                }
            }
            return new EncodedTile(x, y, w, h, TileEncoding.Deflate, ms.ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(row);
        }
    }

    private PooledTileSlice EncodeDeflatePooled(int x, int y, int w, int h)
    {
        int rowLen = w * 3;
        byte[] row = ArrayPool<byte>.Shared.Rent(rowLen);
        try
        {
            using var ms = new MemoryStream(w * h);
            using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                byte* p = _prevPtr;
                int stride = _streamW * 4;
                for (int yy = 0; yy < h; yy++)
                {
                    byte* s = p + (long)(y + yy) * stride + x * 4;
                    for (int xx = 0, o = 0; xx < w; xx++, s += 4, o += 3)
                    {
                        row[o] = s[0]; row[o + 1] = s[1]; row[o + 2] = s[2];
                    }
                    z.Write(row, 0, rowLen);
                }
            }
            if (ms.TryGetBuffer(out var seg))
            {
                byte[] rented = ArrayPool<byte>.Shared.Rent(seg.Count);
                seg.AsSpan().CopyTo(rented);
                return new PooledTileSlice(x, y, w, h, TileEncoding.Deflate, rented, seg.Count);
            }
            byte[] arr = ms.ToArray();
            byte[] rentedFallback = ArrayPool<byte>.Shared.Rent(arr.Length);
            arr.CopyTo(rentedFallback, 0);
            return new PooledTileSlice(x, y, w, h, TileEncoding.Deflate, rentedFallback, arr.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(row);
        }
    }

    private void MarkStreamRectForRefine(Rectangle r, long nowMs)
    {
        int stx = (_streamW + Tile - 1) / Tile;
        int sty = (_streamH + Tile - 1) / Tile;
        int x0 = Math.Clamp(r.Left, 0, _streamW);
        int y0 = Math.Clamp(r.Top, 0, _streamH);
        int x1 = Math.Clamp(r.Right, 0, _streamW);
        int y1 = Math.Clamp(r.Bottom, 0, _streamH);
        if (x1 <= x0 || y1 <= y0) return;

        int tx0 = x0 / Tile;
        int ty0 = y0 / Tile;
        int tx1 = Math.Min(stx - 1, (x1 - 1) / Tile);
        int ty1 = Math.Min(sty - 1, (y1 - 1) / Tile);
        bool marked = false;
        for (int ty = ty0; ty <= ty1; ty++)
        {
            for (int tx = tx0; tx <= tx1; tx++)
            {
                int idx = ty * stx + tx;
                _changedAt[idx] = nowMs;
                _needRefine[idx] = true;
                marked = true;
            }
        }
        if (marked) _hasAnyPendingRefine = true;
    }

    private EncodedTile EncodeLz4Delta(int x, int y, int w, int h, byte* srcBase, int srcStride)
    {
        var slice = EncodeLz4DeltaPooled(x, y, w, h, srcBase, srcStride);
        try
        {
            return new EncodedTile(x, y, w, h, TileEncoding.Lz4Delta, slice.RentedBuffer.AsSpan(0, slice.Length).ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(slice.RentedBuffer);
        }
    }

    private PooledTileSlice EncodeLz4DeltaPooled(int x, int y, int w, int h, byte* srcBase, int srcStride)
    {
        byte* tilePtr = srcBase + (long)y * srcStride + (long)x * 4;
        int compLen = FastScreenTileCodec.CompressTile(tilePtr, srcStride, w, h, out byte[] rentedOut);
        return new PooledTileSlice(x, y, w, h, TileEncoding.Lz4Delta, rentedOut, compLen);
    }

    private EncodedTile EncodeLz4(int x, int y, int w, int h)
    {
        var slice = EncodeLz4Pooled(x, y, w, h);
        try
        {
            return new EncodedTile(x, y, w, h, TileEncoding.Lz4, slice.RentedBuffer.AsSpan(0, slice.Length).ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(slice.RentedBuffer);
        }
    }

    private PooledTileSlice EncodeLz4Pooled(int x, int y, int w, int h)
    {
        int rowBytes = w * 4;
        int rawBytes = rowBytes * h;
        byte[] rawBuf = ArrayPool<byte>.Shared.Rent(rawBytes);
        try
        {
            byte* p = _prevPtr;
            int stride = _streamW * 4;
            fixed (byte* pRaw = rawBuf)
            {
                for (int yy = 0; yy < h; yy++)
                {
                    byte* s = p + (long)(y + yy) * stride + (long)x * 4;
                    Buffer.MemoryCopy(s, pRaw + (long)yy * rowBytes, rowBytes, rowBytes);
                }
            }

            int maxCompressed = Lz4Codec.MaxCompressedLength(rawBytes);
            byte[] outBuf = ArrayPool<byte>.Shared.Rent(maxCompressed);
            int compLen = Lz4Codec.Compress(rawBuf.AsSpan(0, rawBytes), outBuf.AsSpan(0, maxCompressed));
            return new PooledTileSlice(x, y, w, h, TileEncoding.Lz4, outBuf, compLen);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rawBuf);
        }
    }

    public static byte[] Serialize(
        uint seq,
        uint frameVersion,
        uint baseVersion,
        FrameType frameType,
        int width,
        int height,
        IReadOnlyList<MoveRectangle>? moveRects,
        IReadOnlyList<EncodedTile> tiles,
        uint streamConfigVersion)
    {
        int moveCount = moveRects?.Count ?? 0;
        int tileBytes = 0;
        for (int i = 0; i < tiles.Count; i++) tileBytes += tiles[i].Data.Length + 16;
        int size = 34 + (moveCount * 24) + tileBytes;
        using var w = PacketWriter.Rent((byte)HostMsg.VideoFrame, size);
        byte rawFrameType = streamConfigVersion > 0
            ? (byte)((byte)frameType | 0x80)
            : (byte)frameType;
        w.U32(seq).I32(width).I32(height).U32(frameVersion).U32(baseVersion).U8(rawFrameType);
        if (streamConfigVersion > 0)
        {
            w.U32(streamConfigVersion);
        }

        w.U16((ushort)moveCount);
        if (moveRects != null)
        {
            for (int i = 0; i < moveRects.Count; i++)
            {
                var m = moveRects[i];
                w.I32(m.SourcePoint.X).I32(m.SourcePoint.Y)
                 .I32(m.DestinationRect.X).I32(m.DestinationRect.Y)
                 .I32(m.DestinationRect.Width).I32(m.DestinationRect.Height);
            }
        }

        w.U16((ushort)tiles.Count);
        for (int i = 0; i < tiles.Count; i++)
        {
            var t = tiles[i];
            w.U16((ushort)t.X).U16((ushort)t.Y).U16((ushort)t.W).U16((ushort)t.H).U8((byte)t.Encoding).Bytes(t.Data);
        }

        return w.ToArray();
    }

    public static (IMemoryOwner<byte> Owner, int Length) SerializePooled(
        uint seq,
        uint frameVersion,
        uint baseVersion,
        FrameType frameType,
        int width,
        int height,
        IReadOnlyList<MoveRectangle>? moveRects,
        IReadOnlyList<EncodedTile> tiles,
        uint streamConfigVersion)
    {
        int moveCount = moveRects?.Count ?? 0;
        int tileBytes = 0;
        for (int i = 0; i < tiles.Count; i++) tileBytes += tiles[i].Data.Length + 16;
        int size = 34 + (moveCount * 24) + tileBytes;
        var w = PacketWriter.Rent((byte)HostMsg.VideoFrame, size);
        try
        {
            byte rawFrameType = streamConfigVersion > 0
                ? (byte)((byte)frameType | 0x80)
                : (byte)frameType;
            w.U32(seq).I32(width).I32(height).U32(frameVersion).U32(baseVersion).U8(rawFrameType);
            if (streamConfigVersion > 0) w.U32(streamConfigVersion);

            w.U16((ushort)moveCount);
            if (moveRects != null)
            {
                for (int i = 0; i < moveRects.Count; i++)
                {
                    var m = moveRects[i];
                    w.I32(m.SourcePoint.X).I32(m.SourcePoint.Y)
                     .I32(m.DestinationRect.X).I32(m.DestinationRect.Y)
                     .I32(m.DestinationRect.Width).I32(m.DestinationRect.Height);
                }
            }

            w.U16((ushort)tiles.Count);
            for (int i = 0; i < tiles.Count; i++)
            {
                var t = tiles[i];
                w.U16((ushort)t.X).U16((ushort)t.Y).U16((ushort)t.W).U16((ushort)t.H).U8((byte)t.Encoding).Bytes(t.Data);
            }

            return (w.DetachOwner(out int len), len);
        }
        catch
        {
            w.Dispose();
            throw;
        }
    }

    internal static (IMemoryOwner<byte> Owner, int Length) SerializeVideoCodecFramePooled(
        VideoCodecKind codecKind,
        uint seq,
        uint frameVersion,
        uint baseVersion,
        int width,
        int height,
        uint streamConfigVersion,
        bool isKeyFrame,
        bool configChanged,
        ReadOnlySpan<byte> payload)
    {
        var flags = VideoCodecFrameFlags.None;
        if (isKeyFrame) flags |= VideoCodecFrameFlags.KeyFrame;
        if (configChanged) flags |= VideoCodecFrameFlags.ConfigChanged;
        if (streamConfigVersion > 0) flags |= VideoCodecFrameFlags.HasStreamConfigVersion;

        var w = PacketWriter.Rent((byte)HostMsg.VideoCodecFrame, 32 + payload.Length);
        try
        {
            w.U8((byte)codecKind)
             .U8((byte)flags)
             .U32(seq)
             .I32(width)
             .I32(height)
             .U32(frameVersion)
             .U32(baseVersion);
            if (streamConfigVersion > 0)
            {
                w.U32(streamConfigVersion);
            }
            w.Bytes(payload);
            return (w.DetachOwner(out int len), len);
        }
        catch
        {
            w.Dispose();
            throw;
        }
    }

    public static byte[] Serialize(
        uint seq,
        uint frameVersion,
        uint baseVersion,
        FrameType frameType,
        int width,
        int height,
        IReadOnlyList<MoveRectangle>? moveRects,
        IReadOnlyList<EncodedTile> tiles) =>
        Serialize(seq, frameVersion, baseVersion, frameType, width, height, moveRects, tiles, 0);

    public static byte[] Serialize(
        uint seq,
        uint frameVersion,
        FrameType frameType,
        int width,
        int height,
        IReadOnlyList<MoveRectangle>? moveRects,
        IReadOnlyList<EncodedTile> tiles) =>
        Serialize(seq, frameVersion, frameVersion > 1 ? frameVersion - 1 : 0, frameType, width, height, moveRects, tiles);

    public static byte[] Serialize(uint seq, int width, int height, IReadOnlyList<EncodedTile> tiles)
    {
        bool isFull = seq == 1 || (tiles.Count == 1 && tiles[0].X == 0 && tiles[0].Y == 0 && tiles[0].W == width && tiles[0].H == height);
        var fType = isFull ? FrameType.FullFrame : FrameType.RegionUpdate;
        uint baseVer = isFull ? 0 : (seq > 1 ? seq - 1 : 0);
        return Serialize(seq, seq, baseVer, fType, width, height, null, tiles);
    }
}
