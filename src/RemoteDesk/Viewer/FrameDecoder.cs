using System.Buffers;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using RemoteDesk.Common;
using Vortice;
using Vortice.Direct3D11;
using Vortice.Mathematics;

namespace RemoteDesk.Viewer;

/// <summary>
/// P1-03: DecodeFrame 的明確執行狀態，用於區分正常套用、靜態空影格、過期設定、版本失步與封包/解碼錯誤，
/// 讓 ViewerSession 能決定精準的 FrameAck / Keyframe (NACK) / 靜默丟棄策略。
/// </summary>
internal enum FrameDecodeStatus
{
    Applied = 0,
    EmptyNoChange = 1,
    StaleConfigVersion = 2,
    Desynced = 3,
    Failed = 4,
    StalePath = 5
}

/// <summary>
/// 影像區塊與硬體視訊串流解碼器：
/// 支援並行圖塊 (JPEG / LZ4 / Deflate) 與 Media Foundation H.264/HEVC 解碼，
/// 並採雙緩衝繪製快照徹底消除 DrawTo 與 DecodeFrame 間的 _renderLock 競爭。
/// </summary>
internal sealed unsafe class FrameDecoder : IDisposable
{
    internal const int MaxFrameDimension = 16384;
    internal const long MaxFrameBufferBytes = 512L * 1024 * 1024;
    internal const int MaxMoveRectCount = 4096;
    internal const int MaxTileCount = 16384;

    private Bitmap? _bitmap;
    private byte[]? _buffer;
    private byte* _bufPtr;

    // 繪製端雙緩衝快照，讓 g.DrawImage 絕不持有 _renderLock
    private readonly object _drawLock = new();
    private Bitmap? _drawBitmap;
    private byte[]? _drawBuffer;
    private byte* _drawPtr;
    private int _drawW;
    private int _drawH;
    private uint _drawVersion;
    private const int MaxTrackedDrawDirtyRects = 32;
    private const int MaxTrackedDrawMoveRects = 16;
    private const int MaxTrackedD3DDirtyBoxes = 24;
    private const int MaxStagedDrawDirtyBytes = 2 * 1024 * 1024;
    private readonly Rectangle[] _pendingDrawDirtyRects = new Rectangle[MaxTrackedDrawDirtyRects];
    private readonly MoveRectangle[] _pendingDrawMoveRects = new MoveRectangle[MaxTrackedDrawMoveRects];
    private readonly Rectangle[] _pendingD3DDirtyRects = new Rectangle[MaxTrackedD3DDirtyBoxes];
    private int _pendingDrawDirtyCount;
    private int _pendingDrawMoveCount;
    private int _pendingD3DDirtyCount;
    private bool _drawFullDirty = true;
    private bool _d3dFullDirty = true;
    private uint _d3dUploadedBaseVersion;
    private readonly D3D11ZeroCopyPresenter _zeroCopyPresenter = new();

    // FullFrame 單圖塊 O(1) POH 交換緩衝區（零 8.29MB 拷貝）
    private readonly object _decodeStagingLock = new();
    private Bitmap? _decodeStagingBitmap;
    private byte[]? _decodeStagingBuf;
    private byte* _decodeStagingPtr;
    private int _decodeStagingW;
    private int _decodeStagingH;

    // 視訊串流解碼器（H.264 / HEVC）及無鎖暫存緩衝區
    private readonly object _codecLock = new();
    private MfVideoDecoder? _videoDecoder;
    private VideoCodecKind _videoDecoderKind;
    private int _videoDecoderW;
    private int _videoDecoderH;
    private byte[]? _codecStagingBuf;
    private byte* _codecStagingPtr;
    private Bitmap? _codecStagingBitmap;
    private int _codecStagingW;
    private int _codecStagingH;

    private readonly object _renderLock = new();
    private int _width;
    private int _height;
    private int _disposed;
    private uint _canvasVersion;
    private uint _cpuBufferFrameVersion;
    private uint _gpuLatestFrameVersion;
    private uint _streamConfigVersion;
    private bool _hasValidBaseline;
    private int _decodeFailureCount;
    private float _lastDecodeDurationMs;
    private bool _isPathReconnecting;
    private uint _highestAcceptedFrameSeq;
    private uint _minAcceptedFrameSeqOnReconnect;
    private bool _enforceMinFrameSeq;
    private uint _minEpochSkipSeq;
    private bool _enforceEpochSkipSeq;
    private uint _reconnectBaselineConfigVersion;
    private bool _awaitingPostRecoveryConfig;
    private long _rejectedStalePathFrames;

    public event Action? DesyncDetected;

    public int Width => _width;
    public int Height => _height;
    public uint CanvasVersion => _canvasVersion;
    public uint StreamConfigVersion => _streamConfigVersion;
    public bool HasValidBaseline => _hasValidBaseline;
    public int DecodeFailureCount => Volatile.Read(ref _decodeFailureCount);
    public float LastDecodeDurationMs => Volatile.Read(ref _lastDecodeDurationMs);
    public bool IsPathReconnecting { get { lock (_renderLock) return _isPathReconnecting; } }
    public long RejectedStalePathFrames => Interlocked.Read(ref _rejectedStalePathFrames);
    internal D3D11ZeroCopyPresenter ZeroCopyPresenter => _zeroCopyPresenter;
    internal uint CpuBufferFrameVersion { get { lock (_renderLock) return _cpuBufferFrameVersion; } }
    internal uint GpuLatestFrameVersion { get { lock (_renderLock) return _gpuLatestFrameVersion; } }
    internal int LastD3D11UploadBoxCountForTest { get; private set; }
    internal long LastD3D11UploadByteCountForTest { get; private set; }

    public void ApplyFrameEpochSkip(uint minValidFrameSeq, uint newKeyframeSeq)
    {
        lock (_renderLock)
        {
            uint floor = Math.Max(minValidFrameSeq, newKeyframeSeq);
            if (!_enforceEpochSkipSeq || unchecked((int)(floor - _minEpochSkipSeq)) > 0)
            {
                _minEpochSkipSeq = floor;
            }
            _enforceEpochSkipSeq = true;
            _hasValidBaseline = false;
        }
    }

    public void BeginPathReconnection()
    {
        lock (_renderLock)
        {
            _isPathReconnecting = true;
            if (_streamConfigVersion > 0)
            {
                _reconnectBaselineConfigVersion = Math.Max(_reconnectBaselineConfigVersion, _streamConfigVersion);
                _awaitingPostRecoveryConfig = true;
            }
            if (_highestAcceptedFrameSeq > 0)
            {
                _minAcceptedFrameSeqOnReconnect = Math.Max(_minAcceptedFrameSeqOnReconnect, _highestAcceptedFrameSeq + 1);
            }
        }
    }

    public void CompletePathReconnection(bool requireNewFrameSeqAbovePrevious = true)
    {
        lock (_renderLock)
        {
            _isPathReconnecting = false;
            if (requireNewFrameSeqAbovePrevious && _highestAcceptedFrameSeq > 0)
            {
                _minAcceptedFrameSeqOnReconnect = Math.Max(_minAcceptedFrameSeqOnReconnect, _highestAcceptedFrameSeq + 1);
                _enforceMinFrameSeq = true;
            }
            _hasValidBaseline = false;
        }
    }

    internal static bool TryValidateFrameDimensions(int width, int height, out int bufferBytes)
    {
        bufferBytes = 0;
        if (width <= 0 || height <= 0 || width > MaxFrameDimension || height > MaxFrameDimension)
            return false;

        long rowBytes = (long)width * 4L;
        long totalBytes = rowBytes * height;
        if (rowBytes <= 0 || rowBytes > int.MaxValue || totalBytes <= 0 || totalBytes > MaxFrameBufferBytes)
            return false;

        bufferBytes = (int)totalBytes;
        return true;
    }

    internal static bool TryValidateMoveRectangle(in MoveRectangle m, int frameWidth, int frameHeight, out int rowBytes, out int byteCount)
    {
        rowBytes = 0;
        byteCount = 0;
        if (frameWidth <= 0 || frameHeight <= 0) return false;

        int srcX = m.SourcePoint.X;
        int srcY = m.SourcePoint.Y;
        int dstX = m.DestinationRect.X;
        int dstY = m.DestinationRect.Y;
        int w = m.DestinationRect.Width;
        int h = m.DestinationRect.Height;

        if (w <= 0 || h <= 0) return false;
        if (srcX < 0 || srcY < 0 || dstX < 0 || dstY < 0) return false;
        if ((long)srcX + w > frameWidth || (long)srcY + h > frameHeight) return false;
        if ((long)dstX + w > frameWidth || (long)dstY + h > frameHeight) return false;

        long rowBytesLong = (long)w * 4L;
        long totalBytesLong = rowBytesLong * h;
        if (rowBytesLong <= 0 || rowBytesLong > int.MaxValue || totalBytesLong <= 0 || totalBytesLong > MaxFrameBufferBytes)
            return false;

        rowBytes = (int)rowBytesLong;
        byteCount = (int)totalBytesLong;
        return true;
    }

    internal static bool TryValidateTileBounds(int x, int y, int w, int h, int frameWidth, int frameHeight, out int byteCount)
    {
        byteCount = 0;
        if (frameWidth <= 0 || frameHeight <= 0) return false;
        if (w <= 0 || h <= 0 || x < 0 || y < 0) return false;
        if ((long)x + w > frameWidth || (long)y + h > frameHeight) return false;

        long rowBytesLong = (long)w * 4L;
        long totalBytesLong = rowBytesLong * h;
        if (rowBytesLong <= 0 || rowBytesLong > int.MaxValue || totalBytesLong <= 0 || totalBytesLong > MaxFrameBufferBytes)
            return false;

        byteCount = (int)totalBytesLong;
        return true;
    }

    public void ConfigureStream(uint configVersion, int width, int height)
    {
        if (!TryValidateFrameDimensions(width, height, out _))
        {
            Log.Warn($"[FrameDecoder] ConfigureStream 收到非法解析度 {width}x{height} (Cfg v{configVersion})，已拒絕套用。");
            return;
        }

        lock (_renderLock)
        {
            if (configVersion < _streamConfigVersion) return;
            if (_awaitingPostRecoveryConfig && configVersion > _reconnectBaselineConfigVersion)
            {
                _awaitingPostRecoveryConfig = false;
            }
            _streamConfigVersion = configVersion;
            Resize(width, height);
        }
    }

    public void Resize(int width, int height)
    {
        if (!TryValidateFrameDimensions(width, height, out int bufferBytes)) return;
        lock (_renderLock)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (_width == width && _height == height && _bitmap != null) return;

            var newBuffer = GC.AllocateUninitializedArray<byte>(bufferBytes, pinned: true);
            byte* newPtr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(newBuffer));
            var newBitmap = new Bitmap(width, height, checked(width * 4), PixelFormat.Format32bppRgb, (IntPtr)newPtr);

            if (_bitmap != null && _width > 0 && _height > 0)
            {
                using var g = Graphics.FromImage(newBitmap);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                g.DrawImage(_bitmap, new Rectangle(0, 0, width, height), 0, 0, _width, _height, GraphicsUnit.Pixel);
            }
            else
            {
                Array.Clear(newBuffer);
            }

            Cleanup();
            _width = width;
            _height = height;
            _canvasVersion = 0;
            _cpuBufferFrameVersion = 0;
            _gpuLatestFrameVersion = 0;
            _hasValidBaseline = false;
            _drawFullDirty = true;
            _pendingDrawDirtyCount = 0;
            _pendingDrawMoveCount = 0;
            _d3dFullDirty = true;
            _pendingD3DDirtyCount = 0;
            _d3dUploadedBaseVersion = 0;
            _buffer = newBuffer;
            _bufPtr = newPtr;
            _bitmap = newBitmap;
        }
    }

    private readonly record struct TileMeta(int X, int Y, int W, int H, TileEncoding Enc, int DataOffset, int DataLen, int ByteCount);
    private readonly record struct DecodedTile(int X, int Y, int W, int H, byte[] Buffer);

    public Rectangle DecodeFrame(
        ReadOnlySpan<byte> packet,
        out uint sequence,
        out uint frameVersion,
        out uint baseVersion,
        out FrameType frameType,
        out uint packetConfigVersion,
        out FrameDecodeStatus status)
    {
        var decodeSw = System.Diagnostics.Stopwatch.StartNew();
        sequence = 0;
        frameVersion = 0;
        baseVersion = 0;
        frameType = default;
        packetConfigVersion = 0;
        status = FrameDecodeStatus.Failed;

        DecodedTile[]? decoded = null;
        TileMeta[]? metas = null;
        int tileCount = 0;
        bool stagingTaken = false;
        bool swappedStaging = false;
        try
        {
            var r = new PacketReader(packet);
            sequence = r.U32();
            int frameW = r.I32();
            int frameH = r.I32();
            frameVersion = r.U32();
            baseVersion = r.U32();
            byte rawType = r.U8();
            bool hasConfigVer = (rawType & 0x80) != 0;
            frameType = (FrameType)(rawType & 0x7F);
            packetConfigVersion = hasConfigVer ? r.U32() : 0;

            if (!Enum.IsDefined(frameType))
            {
                Interlocked.Increment(ref _decodeFailureCount);
                Log.Warn($"[FrameDecoder] 收到未知 FrameType={rawType & 0x7F} (序號={sequence})，拒絕套用並請求 Keyframe。");
                status = FrameDecodeStatus.Failed;
                DesyncDetected?.Invoke();
                return Rectangle.Empty;
            }

            if (!TryValidateFrameDimensions(frameW, frameH, out int frameBufferBytes))
            {
                Interlocked.Increment(ref _decodeFailureCount);
                Log.Warn($"[FrameDecoder] 影格尺寸非法或溢位 {frameW}x{frameH} (序號={sequence})，拒絕配置並請求 Keyframe。");
                status = FrameDecodeStatus.Failed;
                DesyncDetected?.Invoke();
                return Rectangle.Empty;
            }

            uint pendingConfigVersion;
            lock (_renderLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    status = FrameDecodeStatus.Failed;
                    return Rectangle.Empty;
                }

                if (_isPathReconnecting
                    || (_enforceMinFrameSeq && sequence < _minAcceptedFrameSeqOnReconnect)
                    || (_enforceEpochSkipSeq && unchecked((int)(sequence - _minEpochSkipSeq)) < 0)
                    || (_awaitingPostRecoveryConfig && (!hasConfigVer || packetConfigVersion <= _reconnectBaselineConfigVersion)))
                {
                    Interlocked.Increment(ref _rejectedStalePathFrames);
                    status = FrameDecodeStatus.StalePath;
                    return Rectangle.Empty;
                }

                if (hasConfigVer && packetConfigVersion < _streamConfigVersion)
                {
                    status = FrameDecodeStatus.StaleConfigVersion;
                    return Rectangle.Empty;
                }

                if (frameType == FrameType.FullFrame)
                {
                    if (hasConfigVer && packetConfigVersion > _streamConfigVersion)
                        _streamConfigVersion = packetConfigVersion;
                    if (_width != frameW || _height != frameH || _bitmap == null)
                        Resize(frameW, frameH);
                    if (_bufPtr == null || _width != frameW || _height != frameH)
                    {
                        Interlocked.Increment(ref _decodeFailureCount);
                        status = FrameDecodeStatus.Failed;
                        DesyncDetected?.Invoke();
                        return Rectangle.Empty;
                    }
                    pendingConfigVersion = _streamConfigVersion;
                }
                else
                {
                    if (hasConfigVer && packetConfigVersion != _streamConfigVersion)
                    {
                        Log.Warn($"[FrameDecoder] 增量影格組態版本不符 (畫布={_streamConfigVersion}, 封包={packetConfigVersion}, 序號={sequence})，放棄並請求重同步。");
                        status = FrameDecodeStatus.Desynced;
                        DesyncDetected?.Invoke();
                        return Rectangle.Empty;
                    }

                    if (!_hasValidBaseline || _canvasVersion != baseVersion || _width != frameW || _height != frameH)
                    {
                        Log.Warn($"[FrameDecoder] 畫面版本或解析度不符！本機版本={_canvasVersion}({_width}x{_height}), 影格基準={baseVersion}({frameW}x{frameH}), 影格序號={sequence}。放棄增量更新並請求 FullFrame 重新同步！");
                        status = FrameDecodeStatus.Desynced;
                        DesyncDetected?.Invoke();
                        return Rectangle.Empty;
                    }
                    pendingConfigVersion = _streamConfigVersion;
                }
            }

            int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;

            int moveCount = r.U16();
            if (moveCount > MaxMoveRectCount)
            {
                Interlocked.Increment(ref _decodeFailureCount);
                Log.Warn($"[FrameDecoder] MoveRect 數量超過上限 ({moveCount} > {MaxMoveRectCount}, 序號={sequence})，拒絕套用並請求 Keyframe。");
                status = FrameDecodeStatus.Failed;
                DesyncDetected?.Invoke();
                return Rectangle.Empty;
            }

            List<MoveRectangle>? moveRects = null;
            if (moveCount > 0)
            {
                moveRects = new List<MoveRectangle>(moveCount);
                for (int i = 0; i < moveCount; i++)
                {
                    int sx = r.I32(), sy = r.I32();
                    int dx = r.I32(), dy = r.I32(), dw = r.I32(), dh = r.I32();
                    var m = new MoveRectangle(new Point(sx, sy), new Rectangle(dx, dy, dw, dh));
                    if (!TryValidateMoveRectangle(m, frameW, frameH, out _, out _))
                    {
                        Interlocked.Increment(ref _decodeFailureCount);
                        Log.Warn($"[FrameDecoder] 非法 MoveRectangle ({sx},{sy} -> {dx},{dy},{dw}x{dh} 於 {frameW}x{frameH}, 序號={sequence})，拒絕套用並請求 Keyframe。");
                        status = FrameDecodeStatus.Failed;
                        DesyncDetected?.Invoke();
                        return Rectangle.Empty;
                    }

                    moveRects.Add(m);

                    if (dx < minX) minX = dx;
                    if (dy < minY) minY = dy;
                    if (dx + dw > maxX) maxX = dx + dw;
                    if (dy + dh > maxY) maxY = dy + dh;
                }
            }

            tileCount = r.U16();
            if (tileCount > MaxTileCount)
            {
                Interlocked.Increment(ref _decodeFailureCount);
                Log.Warn($"[FrameDecoder] Tile 數量超過上限 ({tileCount} > {MaxTileCount}, 序號={sequence})，拒絕套用並請求 Keyframe。");
                status = FrameDecodeStatus.Failed;
                DesyncDetected?.Invoke();
                return Rectangle.Empty;
            }

            if (tileCount > 0)
            {
                metas = ArrayPool<TileMeta>.Shared.Rent(tileCount);
                decoded = ArrayPool<DecodedTile>.Shared.Rent(tileCount);
                Array.Clear(decoded, 0, tileCount);

                fixed (byte* pPktBase = packet)
                {
                    for (int i = 0; i < tileCount; i++)
                    {
                        int x = r.U16();
                        int y = r.U16();
                        int w = r.U16();
                        int h = r.U16();
                        var enc = (TileEncoding)r.U8();
                        var data = r.Bytes();

                        if (!TryValidateTileBounds(x, y, w, h, frameW, frameH, out int byteCount))
                        {
                            Interlocked.Increment(ref _decodeFailureCount);
                            Log.Warn($"[FrameDecoder] 非法 Tile 邊界或尺寸溢位 ({x},{y},{w}x{h} 於 {frameW}x{frameH}, 序號={sequence})，拒絕套用並請求 Keyframe。");
                            status = FrameDecodeStatus.Failed;
                            DesyncDetected?.Invoke();
                            return Rectangle.Empty;
                        }

                        int offset = data.IsEmpty
                            ? 0
                            : (int)Unsafe.ByteOffset(ref Unsafe.AsRef<byte>(pPktBase), ref MemoryMarshal.GetReference(data));
                        metas[i] = new TileMeta(x, y, w, h, enc, offset, data.Length, byteCount);

                        if (x < minX) minX = x;
                        if (y < minY) minY = y;
                        if (x + w > maxX) maxX = x + w;
                        if (y + h > maxY) maxY = y + h;
                    }

                    // 2. 無鎖並行解碼所有圖塊（單一全畫面 FullFrame 直接寫入 POH 交換緩衝區，省去 8.29MB 拷貝）
                    if (tileCount == 1
                        && frameType == FrameType.FullFrame
                        && (moveRects == null || moveRects.Count == 0)
                        && metas[0].X == 0 && metas[0].Y == 0
                        && metas[0].W == frameW && metas[0].H == frameH
                        && Monitor.TryEnter(_decodeStagingLock))
                    {
                        stagingTaken = true;
                        if (_decodeStagingBitmap == null
                            || _decodeStagingBuf == null
                            || _decodeStagingBuf.Length < frameBufferBytes
                            || _decodeStagingW != frameW
                            || _decodeStagingH != frameH)
                        {
                            _decodeStagingBitmap?.Dispose();
                            _decodeStagingBuf = GC.AllocateUninitializedArray<byte>(frameBufferBytes, pinned: true);
                            _decodeStagingPtr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_decodeStagingBuf));
                            _decodeStagingBitmap = new Bitmap(frameW, frameH, checked(frameW * 4), PixelFormat.Format32bppRgb, (IntPtr)_decodeStagingPtr);
                            _decodeStagingW = frameW;
                            _decodeStagingH = frameH;
                        }
                        DecodeSingleTileToBuffer(pPktBase, metas[0], _decodeStagingBuf);
                        swappedStaging = true;
                    }
                    else if (tileCount == 1)
                    {
                        DecodeSingleTile(pPktBase, metas[0], out decoded[0]);
                    }
                    else
                    {
                        byte* pPktPinned = pPktBase;
                        var metasLocal = metas;
                        var decodedLocal = decoded;
                        Parallel.For(0, tileCount, i =>
                        {
                            DecodeSingleTile(pPktPinned, metasLocal[i], out decodedLocal[i]);
                        });
                    }
                }
            }

            // 3. 短暫持有 _renderLock 套用位移與圖塊複製
            lock (_renderLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || _bufPtr == null)
                {
                    status = FrameDecodeStatus.Failed;
                    return Rectangle.Empty;
                }

                if (_isPathReconnecting
                    || (_enforceMinFrameSeq && sequence < _minAcceptedFrameSeqOnReconnect)
                    || (_enforceEpochSkipSeq && unchecked((int)(sequence - _minEpochSkipSeq)) < 0)
                    || (_awaitingPostRecoveryConfig && (!hasConfigVer || packetConfigVersion <= _reconnectBaselineConfigVersion)))
                {
                    Interlocked.Increment(ref _rejectedStalePathFrames);
                    status = FrameDecodeStatus.StalePath;
                    return Rectangle.Empty;
                }

                if (_streamConfigVersion != pendingConfigVersion)
                {
                    status = FrameDecodeStatus.StaleConfigVersion;
                    return Rectangle.Empty;
                }

                if (_width != frameW || _height != frameH)
                {
                    status = FrameDecodeStatus.Desynced;
                    DesyncDetected?.Invoke();
                    return Rectangle.Empty;
                }

                if (frameType != FrameType.FullFrame && (!_hasValidBaseline || _canvasVersion != baseVersion))
                {
                    status = FrameDecodeStatus.Desynced;
                    DesyncDetected?.Invoke();
                    return Rectangle.Empty;
                }

                if (swappedStaging)
                {
                    (_buffer, _decodeStagingBuf) = (_decodeStagingBuf, _buffer);
                    byte* tmpPtr = _bufPtr;
                    _bufPtr = _decodeStagingPtr;
                    _decodeStagingPtr = tmpPtr;
                    (_bitmap, _decodeStagingBitmap) = (_decodeStagingBitmap, _bitmap);
                    _decodeStagingW = _width;
                    _decodeStagingH = _height;
                    _drawFullDirty = true;
                    _pendingDrawDirtyCount = 0;
                    _pendingDrawMoveCount = 0;
                    _d3dFullDirty = true;
                    _pendingD3DDirtyCount = 0;
                }
                else
                {
                    if (frameType != FrameType.FullFrame)
                    {
                        EnsureCpuBufferSyncedLocked();
                    }

                    if (moveRects != null && moveRects.Count > 0)
                    {
                        if (!ApplyMoveRectangles(moveRects))
                        {
                            Interlocked.Increment(ref _decodeFailureCount);
                            status = FrameDecodeStatus.Failed;
                            DesyncDetected?.Invoke();
                            return Rectangle.Empty;
                        }
                    }

                    int dstStride = checked(_width * 4);
                    for (int i = 0; i < tileCount; i++)
                    {
                        var dt = decoded![i];
                        if (dt.Buffer == null || !TryValidateTileBounds(dt.X, dt.Y, dt.W, dt.H, _width, _height, out _)) continue;
                        int rowBytes = checked(dt.W * 4);
                        fixed (byte* pSrc = dt.Buffer)
                        {
                            if (dt.X == 0 && rowBytes == dstStride)
                            {
                                long totalBytes = (long)dt.H * dstStride;
                                Buffer.MemoryCopy(pSrc, _bufPtr + (long)dt.Y * dstStride, totalBytes, totalBytes);
                            }
                            else
                            {
                                for (int row = 0; row < dt.H; row++)
                                {
                                    byte* s = pSrc + (long)row * rowBytes;
                                    byte* d = _bufPtr + (long)(dt.Y + row) * dstStride + (long)dt.X * 4;
                                    Buffer.MemoryCopy(s, d, rowBytes, rowBytes);
                                }
                            }
                        }
                    }

                    if (frameType == FrameType.FullFrame)
                    {
                        _drawFullDirty = true;
                        _pendingDrawDirtyCount = 0;
                        _pendingDrawMoveCount = 0;
                        _d3dFullDirty = true;
                        _pendingD3DDirtyCount = 0;
                    }
                    else if (moveRects != null && moveRects.Count > 0)
                    {
                        _d3dFullDirty = true;
                        _pendingD3DDirtyCount = 0;
                        if (!_drawFullDirty
                            && _pendingDrawMoveCount == 0
                            && _pendingDrawDirtyCount == 0
                            && moveRects.Count <= MaxTrackedDrawMoveRects
                            && tileCount <= MaxTrackedDrawDirtyRects)
                        {
                            for (int i = 0; i < moveRects.Count; i++)
                                _pendingDrawMoveRects[_pendingDrawMoveCount++] = moveRects[i];

                            for (int i = 0; i < tileCount; i++)
                            {
                                var dt = decoded![i];
                                if (dt.Buffer == null || !TryValidateTileBounds(dt.X, dt.Y, dt.W, dt.H, _width, _height, out _)) continue;
                                _pendingDrawDirtyRects[_pendingDrawDirtyCount++] = new Rectangle(dt.X, dt.Y, dt.W, dt.H);
                            }
                        }
                        else
                        {
                            _drawFullDirty = true;
                            _pendingDrawDirtyCount = 0;
                            _pendingDrawMoveCount = 0;
                        }
                    }
                    else
                    {
                        if (!_drawFullDirty && tileCount > 0)
                        {
                            if (_pendingDrawDirtyCount + tileCount > MaxTrackedDrawDirtyRects)
                            {
                                _drawFullDirty = true;
                                _pendingDrawDirtyCount = 0;
                                _pendingDrawMoveCount = 0;
                            }
                            else
                            {
                                long pendingArea = 0;
                                for (int k = 0; k < _pendingDrawDirtyCount; k++)
                                    pendingArea += (long)_pendingDrawDirtyRects[k].Width * _pendingDrawDirtyRects[k].Height;
                                for (int i = 0; i < tileCount; i++)
                                {
                                    var dt = decoded![i];
                                    if (dt.Buffer == null || !TryValidateTileBounds(dt.X, dt.Y, dt.W, dt.H, _width, _height, out _)) continue;
                                    var rect = new Rectangle(dt.X, dt.Y, dt.W, dt.H);
                                    _pendingDrawDirtyRects[_pendingDrawDirtyCount++] = rect;
                                    pendingArea += (long)rect.Width * rect.Height;
                                }
                                if (pendingArea > ((long)_width * _height) / 2)
                                {
                                    _drawFullDirty = true;
                                    _pendingDrawDirtyCount = 0;
                                    _pendingDrawMoveCount = 0;
                                }
                            }
                        }

                        if (!_d3dFullDirty && tileCount > 0)
                        {
                            if (_pendingD3DDirtyCount + tileCount <= MaxTrackedD3DDirtyBoxes)
                            {
                                for (int i = 0; i < tileCount; i++)
                                {
                                    var dt = decoded![i];
                                    if (dt.Buffer == null || !TryValidateTileBounds(dt.X, dt.Y, dt.W, dt.H, _width, _height, out _)) continue;
                                    _pendingD3DDirtyRects[_pendingD3DDirtyCount++] = new Rectangle(dt.X, dt.Y, dt.W, dt.H);
                                }
                            }
                            else
                            {
                                Rectangle union = Rectangle.Empty;
                                for (int k = 0; k < _pendingD3DDirtyCount; k++)
                                    union = union.IsEmpty ? _pendingD3DDirtyRects[k] : Rectangle.Union(union, _pendingD3DDirtyRects[k]);
                                for (int i = 0; i < tileCount; i++)
                                {
                                    var dt = decoded![i];
                                    if (dt.Buffer == null || !TryValidateTileBounds(dt.X, dt.Y, dt.W, dt.H, _width, _height, out _)) continue;
                                    var tileRect = new Rectangle(dt.X, dt.Y, dt.W, dt.H);
                                    union = union.IsEmpty ? tileRect : Rectangle.Union(union, tileRect);
                                }
                                if (union.IsEmpty || (long)union.Width * union.Height > ((long)_width * _height * 70) / 100)
                                {
                                    _d3dFullDirty = true;
                                    _pendingD3DDirtyCount = 0;
                                }
                                else
                                {
                                    _pendingD3DDirtyRects[0] = union;
                                    _pendingD3DDirtyCount = 1;
                                }
                            }
                        }
                    }
                }

                _canvasVersion = frameVersion;
                if (frameType == FrameType.FullFrame || tileCount > 0 || (moveRects != null && moveRects.Count > 0))
                {
                    _cpuBufferFrameVersion = frameVersion;
                }
                if (sequence > _highestAcceptedFrameSeq)
                {
                    _highestAcceptedFrameSeq = sequence;
                }
                if (frameType == FrameType.FullFrame)
                {
                    _hasValidBaseline = true;
                    if (_awaitingPostRecoveryConfig && hasConfigVer && packetConfigVersion > _reconnectBaselineConfigVersion)
                        _awaitingPostRecoveryConfig = false;
                }
            }

            if (frameType == FrameType.FullFrame)
            {
                status = FrameDecodeStatus.Applied;
                return new Rectangle(0, 0, frameW, frameH);
            }

            if (minX < maxX && minY < maxY)
            {
                status = FrameDecodeStatus.Applied;
                return new Rectangle(minX, minY, maxX - minX, maxY - minY);
            }

            status = FrameDecodeStatus.EmptyNoChange;
            return Rectangle.Empty;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _decodeFailureCount);
            Log.Warn($"[FrameDecoder] 解碼失敗 (序號={sequence}): {ex.Message}");
            status = FrameDecodeStatus.Failed;
            DesyncDetected?.Invoke();
            return Rectangle.Empty;
        }
        finally
        {
            if (stagingTaken) Monitor.Exit(_decodeStagingLock);
            if (decoded != null)
            {
                for (int i = 0; i < tileCount; i++)
                {
                    if (decoded[i].Buffer != null)
                        ArrayPool<byte>.Shared.Return(decoded[i].Buffer);
                }
                ArrayPool<DecodedTile>.Shared.Return(decoded);
            }
            if (metas != null)
                ArrayPool<TileMeta>.Shared.Return(metas);
            Volatile.Write(ref _lastDecodeDurationMs, (float)decodeSw.Elapsed.TotalMilliseconds);
        }
    }

    private static void DecodeSingleTileToBuffer(byte* pPktBase, in TileMeta meta, byte[] targetBuffer)
    {
        var data = new ReadOnlySpan<byte>(pPktBase + meta.DataOffset, meta.DataLen);
        if (meta.Enc == TileEncoding.Jpeg)
        {
            DecodeJpegTileToBuffer(meta.W, meta.H, data, targetBuffer);
        }
        else if (meta.Enc == TileEncoding.JpegDownscaled2x)
        {
            DecodeJpegDownscaled2xTileToBuffer(meta.W, meta.H, data, targetBuffer);
        }
        else if (meta.Enc == TileEncoding.Deflate)
        {
            DecodeDeflateTileToBuffer(meta.W, meta.H, data, targetBuffer);
        }
        else if (meta.Enc == TileEncoding.Lz4)
        {
            DecodeLz4TileToBuffer(meta.W, meta.H, data, targetBuffer);
        }
        else if (meta.Enc == TileEncoding.Lz4Delta)
        {
            FastScreenTileCodec.DecompressTile(data, targetBuffer, meta.W, meta.H);
        }
        else
        {
            throw new InvalidDataException($"未知區塊編碼類型 {(byte)meta.Enc}");
        }
    }

    private static void DecodeSingleTile(byte* pPktBase, in TileMeta meta, out DecodedTile dt)
    {
        byte[] rented = ArrayPool<byte>.Shared.Rent(meta.ByteCount);
        try
        {
            DecodeSingleTileToBuffer(pPktBase, meta, rented);
            dt = new DecodedTile(meta.X, meta.Y, meta.W, meta.H, rented);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(rented);
            throw;
        }
    }

    internal Rectangle DecodeCodecFrame(
        ReadOnlySpan<byte> packet,
        out uint sequence,
        out uint frameVersion,
        out uint baseVersion,
        out bool isKeyFrame,
        out uint packetConfigVersion,
        out FrameDecodeStatus status)
    {
        var decodeSw = System.Diagnostics.Stopwatch.StartNew();
        sequence = 0;
        frameVersion = 0;
        baseVersion = 0;
        isKeyFrame = false;
        packetConfigVersion = 0;
        status = FrameDecodeStatus.Failed;

        try
        {
            var r = new PacketReader(packet);
            var kind = (VideoCodecKind)r.U8();
            var flags = (VideoCodecFrameFlags)r.U8();
            isKeyFrame = (flags & VideoCodecFrameFlags.KeyFrame) != 0;
            bool hasConfigVer = (flags & VideoCodecFrameFlags.HasStreamConfigVersion) != 0;

            sequence = r.U32();
            int frameW = r.I32();
            int frameH = r.I32();
            frameVersion = r.U32();
            baseVersion = r.U32();
            packetConfigVersion = hasConfigVer ? r.U32() : 0;
            var payload = r.Bytes();

            if (!Enum.IsDefined(kind) || !TryValidateFrameDimensions(frameW, frameH, out int bufferBytes))
            {
                Interlocked.Increment(ref _decodeFailureCount);
                status = FrameDecodeStatus.Failed;
                DesyncDetected?.Invoke();
                return Rectangle.Empty;
            }

            uint pendingConfigVersion;
            lock (_renderLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    status = FrameDecodeStatus.Failed;
                    return Rectangle.Empty;
                }

                if (_isPathReconnecting
                    || (_enforceMinFrameSeq && sequence < _minAcceptedFrameSeqOnReconnect)
                    || (_enforceEpochSkipSeq && unchecked((int)(sequence - _minEpochSkipSeq)) < 0)
                    || (_awaitingPostRecoveryConfig && (!hasConfigVer || packetConfigVersion <= _reconnectBaselineConfigVersion)))
                {
                    Interlocked.Increment(ref _rejectedStalePathFrames);
                    status = FrameDecodeStatus.StalePath;
                    return Rectangle.Empty;
                }

                if (hasConfigVer && packetConfigVersion < _streamConfigVersion)
                {
                    status = FrameDecodeStatus.StaleConfigVersion;
                    return Rectangle.Empty;
                }

                if (isKeyFrame)
                {
                    if (hasConfigVer && packetConfigVersion > _streamConfigVersion)
                        _streamConfigVersion = packetConfigVersion;
                    if (_width != frameW || _height != frameH || _bitmap == null)
                        Resize(frameW, frameH);
                    pendingConfigVersion = _streamConfigVersion;
                }
                else
                {
                    if (hasConfigVer && packetConfigVersion != _streamConfigVersion)
                    {
                        status = FrameDecodeStatus.Desynced;
                        DesyncDetected?.Invoke();
                        return Rectangle.Empty;
                    }
                    if (!_hasValidBaseline || _canvasVersion != baseVersion || _width != frameW || _height != frameH)
                    {
                        status = FrameDecodeStatus.Desynced;
                        DesyncDetected?.Invoke();
                        return Rectangle.Empty;
                    }
                    pendingConfigVersion = _streamConfigVersion;
                }
            }

            bool produced = false;
            bool producedGpuOnly = false;
            lock (_codecLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    status = FrameDecodeStatus.Failed;
                    return Rectangle.Empty;
                }

                if (_videoDecoder == null || _videoDecoderKind != kind || _videoDecoderW != frameW || _videoDecoderH != frameH)
                {
                    _videoDecoder?.Dispose();
                    _videoDecoder = MfVideoDecoder.TryCreate(kind, frameW, frameH);
                    _videoDecoderKind = kind;
                    _videoDecoderW = frameW;
                    _videoDecoderH = frameH;
                }

                if (_videoDecoder == null)
                {
                    Interlocked.Increment(ref _decodeFailureCount);
                    status = FrameDecodeStatus.Failed;
                    DesyncDetected?.Invoke();
                    return Rectangle.Empty;
                }

                bool canSkipCpuAlloc = _zeroCopyPresenter.IsCanvasAttached;
                byte* stagingPtr = null;
                if (!canSkipCpuAlloc)
                {
                    if (_codecStagingBitmap == null
                        || _codecStagingBuf == null
                        || _codecStagingBuf.Length < bufferBytes
                        || _codecStagingW != frameW
                        || _codecStagingH != frameH)
                    {
                        _codecStagingBitmap?.Dispose();
                        _codecStagingBuf = GC.AllocateUninitializedArray<byte>(bufferBytes, pinned: true);
                        _codecStagingPtr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_codecStagingBuf));
                        _codecStagingBitmap = new Bitmap(frameW, frameH, checked(frameW * 4), PixelFormat.Format32bppRgb, (IntPtr)_codecStagingPtr);
                        _codecStagingW = frameW;
                        _codecStagingH = frameH;
                    }
                    stagingPtr = _codecStagingPtr;
                }
                else
                {
                    stagingPtr = _codecStagingPtr;
                }

                if (!_videoDecoder.DecodeFrameToOutput(payload, _zeroCopyPresenter, frameVersion, stagingPtr, frameW * 4, frameW, frameH, out produced, out producedGpuOnly))
                {
                    Interlocked.Increment(ref _decodeFailureCount);
                    status = FrameDecodeStatus.Failed;
                    DesyncDetected?.Invoke();
                    return Rectangle.Empty;
                }

                if (!produced)
                {
                    if (isKeyFrame)
                    {
                        lock (_renderLock)
                        {
                            if (Volatile.Read(ref _disposed) == 0
                                && !_isPathReconnecting
                                && !(_enforceMinFrameSeq && sequence < _minAcceptedFrameSeqOnReconnect)
                                && !(_enforceEpochSkipSeq && unchecked((int)(sequence - _minEpochSkipSeq)) < 0)
                                && !(_awaitingPostRecoveryConfig && (!hasConfigVer || packetConfigVersion <= _reconnectBaselineConfigVersion))
                                && _streamConfigVersion == pendingConfigVersion)
                            {
                                if (_awaitingPostRecoveryConfig && hasConfigVer && packetConfigVersion > _reconnectBaselineConfigVersion)
                                    _awaitingPostRecoveryConfig = false;
                                _canvasVersion = frameVersion;
                                _hasValidBaseline = true;
                                if (sequence > _highestAcceptedFrameSeq)
                                    _highestAcceptedFrameSeq = sequence;
                            }
                        }
                    }
                    status = FrameDecodeStatus.EmptyNoChange;
                    return Rectangle.Empty;
                }

                lock (_renderLock)
                {
                    if (Volatile.Read(ref _disposed) != 0 || _bufPtr == null)
                    {
                        status = FrameDecodeStatus.Failed;
                        return Rectangle.Empty;
                    }
                    if (_isPathReconnecting
                        || (_enforceMinFrameSeq && sequence < _minAcceptedFrameSeqOnReconnect)
                        || (_enforceEpochSkipSeq && unchecked((int)(sequence - _minEpochSkipSeq)) < 0)
                        || (_awaitingPostRecoveryConfig && (!hasConfigVer || packetConfigVersion <= _reconnectBaselineConfigVersion)))
                    {
                        Interlocked.Increment(ref _rejectedStalePathFrames);
                        status = FrameDecodeStatus.StalePath;
                        return Rectangle.Empty;
                    }
                    if (_streamConfigVersion != pendingConfigVersion || _width != frameW || _height != frameH)
                    {
                        status = FrameDecodeStatus.StaleConfigVersion;
                        return Rectangle.Empty;
                    }

                    if (producedGpuOnly)
                    {
                        _gpuLatestFrameVersion = frameVersion;
                        _drawFullDirty = true;
                        _pendingDrawDirtyCount = 0;
                        _pendingDrawMoveCount = 0;
                        _d3dFullDirty = true;
                        _pendingD3DDirtyCount = 0;
                    }
                    else
                    {
                        if (_codecStagingBuf == null || _codecStagingPtr == null)
                        {
                            // Fallback if presenter detached mid-frame without preallocated staging
                            _codecStagingBitmap?.Dispose();
                            _codecStagingBuf = GC.AllocateUninitializedArray<byte>(bufferBytes, pinned: true);
                            _codecStagingPtr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_codecStagingBuf));
                            _codecStagingBitmap = new Bitmap(frameW, frameH, checked(frameW * 4), PixelFormat.Format32bppRgb, (IntPtr)_codecStagingPtr);
                            _codecStagingW = frameW;
                            _codecStagingH = frameH;
                            if (!_videoDecoder.DecodeFrameToOutput(payload, null, frameVersion, _codecStagingPtr, frameW * 4, frameW, frameH, out _, out _))
                            {
                                status = FrameDecodeStatus.Failed;
                                return Rectangle.Empty;
                            }
                        }

                        (_buffer, _codecStagingBuf) = (_codecStagingBuf, _buffer);
                        byte* tmpCodecPtr = _bufPtr;
                        _bufPtr = _codecStagingPtr;
                        _codecStagingPtr = tmpCodecPtr;
                        (_bitmap, _codecStagingBitmap) = (_codecStagingBitmap, _bitmap);
                        _codecStagingW = _width;
                        _codecStagingH = _height;
                        _cpuBufferFrameVersion = frameVersion;
                        _drawFullDirty = true;
                        _pendingDrawDirtyCount = 0;
                        _pendingDrawMoveCount = 0;
                        _d3dFullDirty = true;
                        _pendingD3DDirtyCount = 0;
                    }

                    _canvasVersion = frameVersion;
                    if (sequence > _highestAcceptedFrameSeq)
                        _highestAcceptedFrameSeq = sequence;
                    if (isKeyFrame)
                    {
                        _hasValidBaseline = true;
                        if (_awaitingPostRecoveryConfig && hasConfigVer && packetConfigVersion > _reconnectBaselineConfigVersion)
                            _awaitingPostRecoveryConfig = false;
                    }
                }
            }

            status = FrameDecodeStatus.Applied;
            return new Rectangle(0, 0, frameW, frameH);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _decodeFailureCount);
            Log.Warn($"[FrameDecoder] 硬體視訊解碼失敗 (序號={sequence}): {ex.Message}");
            status = FrameDecodeStatus.Failed;
            DesyncDetected?.Invoke();
            return Rectangle.Empty;
        }
        finally
        {
            Volatile.Write(ref _lastDecodeDurationMs, (float)decodeSw.Elapsed.TotalMilliseconds);
        }
    }

    public Rectangle DecodeFrame(
        ReadOnlySpan<byte> packet,
        out uint sequence,
        out uint frameVersion,
        out uint baseVersion,
        out FrameType frameType,
        out uint packetConfigVersion) =>
        DecodeFrame(packet, out sequence, out frameVersion, out baseVersion, out frameType, out packetConfigVersion, out _);

    public Rectangle DecodeFrame(
        ReadOnlySpan<byte> packet,
        out uint sequence,
        out uint frameVersion,
        out uint baseVersion,
        out FrameType frameType) =>
        DecodeFrame(packet, out sequence, out frameVersion, out baseVersion, out frameType, out _);

    public Rectangle DecodeFrame(
        ReadOnlySpan<byte> packet,
        out uint sequence,
        out uint frameVersion,
        out FrameType frameType) =>
        DecodeFrame(packet, out sequence, out frameVersion, out _, out frameType);

    public Rectangle DecodeFrame(ReadOnlySpan<byte> packet, out uint sequence) =>
        DecodeFrame(packet, out sequence, out _, out _, out _);

    internal bool ApplyMoveRectangles(IReadOnlyList<MoveRectangle> moves)
    {
        if (moves == null || moves.Count == 0) return true;

        int moveCount = moves.Count;
        MoveRectangle[]? rented = null;
        Span<MoveRectangle> moveSpan = moveCount <= 32
            ? stackalloc MoveRectangle[moveCount]
            : (rented = ArrayPool<MoveRectangle>.Shared.Rent(moveCount)).AsSpan(0, moveCount);
        for (int i = 0; i < moveCount; i++) moveSpan[i] = moves[i];

        try
        {
            lock (_renderLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || _bufPtr == null || _width <= 0 || _height <= 0) return false;
                return ApplyMoveRectanglesOnBuffer(_bufPtr, _width, _height, moveSpan);
            }
        }
        finally
        {
            if (rented != null) ArrayPool<MoveRectangle>.Shared.Return(rented);
        }
    }

    private static bool ApplyMoveRectanglesOnBuffer(byte* targetPtr, int frameWidth, int frameHeight, ReadOnlySpan<MoveRectangle> moves)
    {
        if (moves.IsEmpty) return true;
        if (targetPtr == null || frameWidth <= 0 || frameHeight <= 0) return false;
        int stride = checked(frameWidth * 4);

        for (int i = 0; i < moves.Length; i++)
        {
            if (!TryValidateMoveRectangle(moves[i], frameWidth, frameHeight, out _, out _))
                return false;
        }

        if (moves.Length == 1)
        {
            return ApplySingleMoveOnBuffer(targetPtr, frameWidth, frameHeight, moves[0], stride);
        }

        bool hasConflict = false;
        for (int i = 0; i < moves.Length && !hasConflict; i++)
        {
            var dstI = moves[i].DestinationRect;
            for (int j = 0; j < moves.Length; j++)
            {
                if (i == j) continue;
                var srcJ = new Rectangle(
                    moves[j].SourcePoint.X,
                    moves[j].SourcePoint.Y,
                    moves[j].DestinationRect.Width,
                    moves[j].DestinationRect.Height);
                if (dstI.IntersectsWith(srcJ))
                {
                    hasConflict = true;
                    break;
                }
            }
        }

        if (!hasConflict)
        {
            for (int i = 0; i < moves.Length; i++)
            {
                if (!ApplySingleMoveOnBuffer(targetPtr, frameWidth, frameHeight, moves[i], stride))
                    return false;
            }
            return true;
        }

        var scratch = new List<(byte[] buf, int rowBytes, Rectangle dst)>(moves.Length);
        try
        {
            for (int i = 0; i < moves.Length; i++)
            {
                var m = moves[i];
                if (!TryValidateMoveRectangle(m, frameWidth, frameHeight, out int rowBytes, out int byteCount))
                    return false;

                byte[] tmp = ArrayPool<byte>.Shared.Rent(byteCount);
                scratch.Add((tmp, rowBytes, m.DestinationRect));

                int h = m.DestinationRect.Height;
                fixed (byte* pTmp = tmp)
                {
                    if (m.SourcePoint.X == 0 && rowBytes == stride)
                    {
                        Buffer.MemoryCopy(targetPtr + (long)m.SourcePoint.Y * stride, pTmp, byteCount, byteCount);
                    }
                    else
                    {
                        for (int row = 0; row < h; row++)
                        {
                            byte* s = targetPtr + (long)(m.SourcePoint.Y + row) * stride + (long)m.SourcePoint.X * 4;
                            byte* d = pTmp + (long)row * rowBytes;
                            Buffer.MemoryCopy(s, d, rowBytes, rowBytes);
                        }
                    }
                }
            }

            for (int i = 0; i < scratch.Count; i++)
            {
                var (data, rowBytes, dst) = scratch[i];
                fixed (byte* pData = data)
                {
                    if (dst.X == 0 && rowBytes == stride)
                    {
                        long totalBytes = (long)dst.Height * stride;
                        Buffer.MemoryCopy(pData, targetPtr + (long)dst.Y * stride, totalBytes, totalBytes);
                    }
                    else
                    {
                        for (int row = 0; row < dst.Height; row++)
                        {
                            byte* s = pData + (long)row * rowBytes;
                            byte* d = targetPtr + (long)(dst.Y + row) * stride + (long)dst.X * 4;
                            Buffer.MemoryCopy(s, d, rowBytes, rowBytes);
                        }
                    }
                }
            }

            return true;
        }
        finally
        {
            for (int i = 0; i < scratch.Count; i++)
            {
                ArrayPool<byte>.Shared.Return(scratch[i].buf);
            }
        }
    }

    private static bool ApplySingleMoveOnBuffer(byte* targetPtr, int frameWidth, int frameHeight, in MoveRectangle m, int stride)
    {
        if (!TryValidateMoveRectangle(m, frameWidth, frameHeight, out int rowBytes, out _))
            return false;

        int srcX = m.SourcePoint.X;
        int srcY = m.SourcePoint.Y;
        int dstX = m.DestinationRect.X;
        int dstY = m.DestinationRect.Y;
        int h = m.DestinationRect.Height;

        if (srcX == 0 && dstX == 0 && rowBytes == stride)
        {
            long totalBytes = (long)h * stride;
            Buffer.MemoryCopy(targetPtr + (long)srcY * stride, targetPtr + (long)dstY * stride, totalBytes, totalBytes);
            return true;
        }

        if (dstY > srcY)
        {
            for (int row = h - 1; row >= 0; row--)
            {
                byte* s = targetPtr + (long)(srcY + row) * stride + (long)srcX * 4;
                byte* d = targetPtr + (long)(dstY + row) * stride + (long)dstX * 4;
                Buffer.MemoryCopy(s, d, rowBytes, rowBytes);
            }
        }
        else
        {
            for (int row = 0; row < h; row++)
            {
                byte* s = targetPtr + (long)(srcY + row) * stride + (long)srcX * 4;
                byte* d = targetPtr + (long)(dstY + row) * stride + (long)dstX * 4;
                Buffer.MemoryCopy(s, d, rowBytes, rowBytes);
            }
        }

        return true;
    }

    private static void DecodeJpegTileToBuffer(int w, int h, ReadOnlySpan<byte> data, byte[] dest)
    {
        fixed (byte* pData = data)
        {
            using var ms = new UnmanagedMemoryStream(pData, data.Length);
            using var tileBmp = (Bitmap)Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);
            if (tileBmp.Width != w || tileBmp.Height != h)
                throw new InvalidDataException($"JPEG 區塊尺寸不符: 預期 {w}x{h}，實際 {tileBmp.Width}x{tileBmp.Height}");

            var bd = tileBmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                byte* src = (byte*)bd.Scan0;
                int srcStride = bd.Stride;
                int rowBytes = checked(w * 4);

                fixed (byte* dst = dest)
                {
                    if (srcStride == rowBytes)
                    {
                        Buffer.MemoryCopy(src, dst, (long)rowBytes * h, (long)rowBytes * h);
                    }
                    else
                    {
                        for (int row = 0; row < h; row++)
                        {
                            byte* s = src + (long)row * srcStride;
                            byte* d = dst + (long)row * rowBytes;
                            Buffer.MemoryCopy(s, d, rowBytes, rowBytes);
                        }
                    }
                }
            }
            finally
            {
                tileBmp.UnlockBits(bd);
            }
        }
    }

    private static void DecodeJpegDownscaled2xTileToBuffer(int w, int h, ReadOnlySpan<byte> data, byte[] dest)
    {
        fixed (byte* pData = data)
        {
            using var ms = new UnmanagedMemoryStream(pData, data.Length);
            using var tileBmp = (Bitmap)Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);

            int dw = tileBmp.Width;
            int dh = tileBmp.Height;
            if (dw <= 0 || dh <= 0)
                throw new InvalidDataException($"降採樣 JPEG 區塊尺寸無效: {dw}x{dh}");

            var bd = tileBmp.LockBits(new Rectangle(0, 0, dw, dh), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                byte* src = (byte*)bd.Scan0;
                int srcStride = bd.Stride;
                int rowBytes = checked(w * 4);

                fixed (byte* dst = dest)
                {
                    for (int row = 0; row < h; row++)
                    {
                        int srcRow = Math.Min(dh - 1, row >> 1);
                        byte* s = src + (long)srcRow * srcStride;
                        byte* d = dst + (long)row * rowBytes;

                        for (int col = 0; col < w; col++)
                        {
                            int srcCol = Math.Min(dw - 1, col >> 1);
                            *(uint*)(d + (long)col * 4) = *(uint*)(s + (long)srcCol * 4);
                        }
                    }
                }
            }
            finally
            {
                tileBmp.UnlockBits(bd);
            }
        }
    }

    private static void DecodeDeflateTileToBuffer(int w, int h, ReadOnlySpan<byte> data, byte[] dest)
    {
        fixed (byte* pData = data)
        {
            using var ms = new UnmanagedMemoryStream(pData, data.Length);
            using var z = new ZLibStream(ms, CompressionMode.Decompress);

            int rowBytes = checked(w * 3);
            var rowBuf = ArrayPool<byte>.Shared.Rent(rowBytes);
            try
            {
                int dstStride = checked(w * 4);
                fixed (byte* dst = dest)
                {
                    for (int row = 0; row < h; row++)
                    {
                        int read = 0;
                        while (read < rowBytes)
                        {
                            int n = z.Read(rowBuf, read, rowBytes - read);
                            if (n == 0) break;
                            read += n;
                        }
                        if (read < rowBytes)
                            throw new EndOfStreamException($"Deflate 區塊資料不足 (第 {row} 列僅讀取 {read}/{rowBytes} bytes)");

                        byte* d = dst + (long)row * dstStride;
                        for (int col = 0, so = 0; col < w; col++, so += 3, d += 4)
                        {
                            d[0] = rowBuf[so];
                            d[1] = rowBuf[so + 1];
                            d[2] = rowBuf[so + 2];
                            d[3] = 255;
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rowBuf);
            }
        }
    }

    private static void DecodeLz4TileToBuffer(int w, int h, ReadOnlySpan<byte> data, byte[] dest)
    {
        int expectedBytes = checked(w * h * 4);
        int decompressed = Lz4Codec.Decompress(data, dest.AsSpan(0, expectedBytes));
        if (decompressed != expectedBytes)
            throw new InvalidDataException($"LZ4 區塊長度不符: 預期 {expectedBytes} bytes，實際 {decompressed} bytes");
    }

    private void EnsureCpuBufferSyncedLocked()
    {
        if (unchecked((int)(_gpuLatestFrameVersion - _cpuBufferFrameVersion)) > 0
            && _bufPtr != null
            && _width > 0
            && _height > 0)
        {
            if (_zeroCopyPresenter.TryReadbackLatestToCpu(_bufPtr, _width * 4, _width, _height, out uint readbackVer))
            {
                if (unchecked((int)(readbackVer - _cpuBufferFrameVersion)) > 0)
                    _cpuBufferFrameVersion = readbackVer;
                _drawFullDirty = true;
                _pendingDrawDirtyCount = 0;
                _pendingDrawMoveCount = 0;
                _d3dFullDirty = true;
                _pendingD3DDirtyCount = 0;
            }
        }
    }

    internal bool TryUploadLatestFrameToD3D11(ID3D11DeviceContext ctx, ID3D11Texture2D dstTex, ref uint lastVersion, out int width, out int height)
    {
        lock (_renderLock)
        {
            width = _width;
            height = _height;
            if (Volatile.Read(ref _disposed) != 0 || _bufPtr == null || _width <= 0 || _height <= 0)
                return false;

            EnsureCpuBufferSyncedLocked();

            if (_canvasVersion != lastVersion || lastVersion == 0)
            {
                if (_d3dFullDirty || lastVersion == 0 || lastVersion != _d3dUploadedBaseVersion || _pendingD3DDirtyCount == 0)
                {
                    ctx.UpdateSubresource(dstTex, 0, new Box(0, 0, 0, _width, _height, 1), (IntPtr)_bufPtr, (uint)(_width * 4), 0);
                    LastD3D11UploadBoxCountForTest = 1;
                    LastD3D11UploadByteCountForTest = (long)_width * _height * 4;
                }
                else
                {
                    uint rowPitch = (uint)(_width * 4);
                    long totalBytes = 0;
                    for (int i = 0; i < _pendingD3DDirtyCount; i++)
                    {
                        var r = _pendingD3DDirtyRects[i];
                        IntPtr srcPtr = (IntPtr)(_bufPtr + (long)r.Y * rowPitch + (long)r.X * 4);
                        ctx.UpdateSubresource(dstTex, 0, new Box(r.Left, r.Top, 0, r.Right, r.Bottom, 1), srcPtr, rowPitch, 0);
                        totalBytes += (long)r.Width * r.Height * 4;
                    }
                    LastD3D11UploadBoxCountForTest = _pendingD3DDirtyCount;
                    LastD3D11UploadByteCountForTest = totalBytes;
                }

                lastVersion = _canvasVersion;
                _d3dUploadedBaseVersion = _canvasVersion;
                _d3dFullDirty = false;
                _pendingD3DDirtyCount = 0;
            }
            else
            {
                LastD3D11UploadBoxCountForTest = 0;
                LastD3D11UploadByteCountForTest = 0;
            }
            return true;
        }
    }

    private bool SyncDrawSnapshot(
        uint expectedPrevDrawVersion,
        out int w,
        out int h,
        out Bitmap? drawBmp,
        Span<Rectangle> dirtyOut,
        out int dirtyCount,
        out bool fullDirty,
        out bool canIncremental,
        out uint syncedVer)
    {
        dirtyCount = 0;
        fullDirty = true;
        canIncremental = false;
        syncedVer = 0;

        Span<MoveRectangle> deferredMoves = stackalloc MoveRectangle[MaxTrackedDrawMoveRects];
        int deferredMoveCount = 0;
        Span<Rectangle> deferredDirtyRects = stackalloc Rectangle[MaxTrackedDrawDirtyRects];
        int deferredDirtyCount = 0;
        byte[]? stagedDirtyBuf = null;
        int stagedDirtyBytes = 0;

        try
        {
            lock (_renderLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || _bitmap == null || _bufPtr == null || _width <= 0 || _height <= 0)
                {
                    drawBmp = null;
                    w = 0;
                    h = 0;
                    return false;
                }

                EnsureCpuBufferSyncedLocked();

                w = _width;
                h = _height;
                int neededBytes = checked(w * h * 4);
                if (_drawBitmap == null || _drawW != w || _drawH != h || _drawBuffer == null || _drawBuffer.Length < neededBytes)
                {
                    _drawBitmap?.Dispose();
                    _drawBuffer = GC.AllocateUninitializedArray<byte>(neededBytes, pinned: true);
                    _drawPtr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_drawBuffer));
                    _drawBitmap = new Bitmap(w, h, checked(w * 4), PixelFormat.Format32bppRgb, (IntPtr)_drawPtr);
                    _drawW = w;
                    _drawH = h;
                    _drawVersion = uint.MaxValue;
                    _drawFullDirty = true;
                    _pendingDrawDirtyCount = 0;
                    _pendingDrawMoveCount = 0;
                }

                canIncremental = expectedPrevDrawVersion != 0
                    && _drawVersion == expectedPrevDrawVersion
                    && _canvasVersion != expectedPrevDrawVersion
                    && !_drawFullDirty
                    && (_pendingDrawDirtyCount > 0 || _pendingDrawMoveCount > 0)
                    && _pendingDrawDirtyCount <= MaxTrackedDrawDirtyRects
                    && _pendingDrawMoveCount <= MaxTrackedDrawMoveRects;

                if (_drawVersion != _canvasVersion || _canvasVersion == 0)
                {
                    if (_drawFullDirty || _drawVersion == uint.MaxValue || _canvasVersion == 0)
                    {
                        Buffer.MemoryCopy(_bufPtr, _drawPtr, neededBytes, neededBytes);
                        fullDirty = true;
                        canIncremental = false;
                    }
                    else if (_pendingDrawMoveCount == 0)
                    {
                        int stride = checked(w * 4);
                        int count = _pendingDrawDirtyCount;
                        for (int i = 0; i < count; i++)
                        {
                            var r = _pendingDrawDirtyRects[i];
                            int rowBytes = checked(r.Width * 4);
                            long off = (long)r.Y * stride + (long)r.X * 4;
                            if (r.X == 0 && r.Width == w)
                            {
                                long totalBytes = (long)r.Height * stride;
                                Buffer.MemoryCopy(_bufPtr + off, _drawPtr + off, totalBytes, totalBytes);
                            }
                            else
                            {
                                for (int row = 0; row < r.Height; row++)
                                {
                                    Buffer.MemoryCopy(_bufPtr + off + (long)row * stride, _drawPtr + off + (long)row * stride, rowBytes, rowBytes);
                                }
                            }
                            if (i < dirtyOut.Length) dirtyOut[i] = r;
                        }
                        dirtyCount = Math.Min(count, dirtyOut.Length);
                        fullDirty = false;
                    }
                    else
                    {
                        long totalStagedLong = 0;
                        for (int i = 0; i < _pendingDrawDirtyCount; i++)
                        {
                            var r = _pendingDrawDirtyRects[i];
                            totalStagedLong += (long)r.Width * r.Height * 4L;
                        }

                        if (totalStagedLong <= MaxStagedDrawDirtyBytes)
                        {
                            stagedDirtyBytes = (int)totalStagedLong;
                            deferredMoveCount = _pendingDrawMoveCount;
                            for (int i = 0; i < deferredMoveCount; i++)
                            {
                                deferredMoves[i] = _pendingDrawMoveRects[i];
                                if (dirtyCount < dirtyOut.Length)
                                    dirtyOut[dirtyCount++] = deferredMoves[i].DestinationRect;
                            }

                            deferredDirtyCount = _pendingDrawDirtyCount;
                            for (int i = 0; i < deferredDirtyCount; i++)
                            {
                                deferredDirtyRects[i] = _pendingDrawDirtyRects[i];
                                if (dirtyCount < dirtyOut.Length)
                                    dirtyOut[dirtyCount++] = deferredDirtyRects[i];
                            }

                            if (stagedDirtyBytes > 0)
                            {
                                stagedDirtyBuf = ArrayPool<byte>.Shared.Rent(stagedDirtyBytes);
                                int stride = checked(w * 4);
                                int writeOff = 0;
                                fixed (byte* pStaged = stagedDirtyBuf)
                                {
                                    for (int i = 0; i < deferredDirtyCount; i++)
                                    {
                                        var r = deferredDirtyRects[i];
                                        int rowBytes = checked(r.Width * 4);
                                        long srcOff = (long)r.Y * stride + (long)r.X * 4;
                                        if (r.X == 0 && r.Width == w)
                                        {
                                            long blockBytes = (long)r.Height * stride;
                                            Buffer.MemoryCopy(_bufPtr + srcOff, pStaged + writeOff, blockBytes, blockBytes);
                                            writeOff += (int)blockBytes;
                                        }
                                        else
                                        {
                                            for (int row = 0; row < r.Height; row++)
                                            {
                                                Buffer.MemoryCopy(_bufPtr + srcOff + (long)row * stride, pStaged + writeOff, rowBytes, rowBytes);
                                                writeOff += rowBytes;
                                            }
                                        }
                                    }
                                }
                            }
                            fullDirty = false;
                        }
                        else
                        {
                            Buffer.MemoryCopy(_bufPtr, _drawPtr, neededBytes, neededBytes);
                            fullDirty = true;
                            canIncremental = false;
                        }
                    }
                    _drawVersion = _canvasVersion;
                    _pendingDrawDirtyCount = 0;
                    _pendingDrawMoveCount = 0;
                    _drawFullDirty = false;
                }
                else
                {
                    fullDirty = false;
                }

                syncedVer = _drawVersion;
                drawBmp = _drawBitmap;
                if (drawBmp == null) return false;
            }

            if (deferredMoveCount > 0 && _drawPtr != null)
            {
                if (!ApplyMoveRectanglesOnBuffer(_drawPtr, w, h, deferredMoves[..deferredMoveCount]))
                {
                    fullDirty = true;
                    canIncremental = false;
                }
                else if (stagedDirtyBuf != null && deferredDirtyCount > 0)
                {
                    int stride = checked(w * 4);
                    int readOff = 0;
                    fixed (byte* pStaged = stagedDirtyBuf)
                    {
                        for (int i = 0; i < deferredDirtyCount; i++)
                        {
                            var r = deferredDirtyRects[i];
                            int rowBytes = checked(r.Width * 4);
                            long dstOff = (long)r.Y * stride + (long)r.X * 4;
                            if (r.X == 0 && r.Width == w)
                            {
                                long blockBytes = (long)r.Height * stride;
                                Buffer.MemoryCopy(pStaged + readOff, _drawPtr + dstOff, blockBytes, blockBytes);
                                readOff += (int)blockBytes;
                            }
                            else
                            {
                                for (int row = 0; row < r.Height; row++)
                                {
                                    Buffer.MemoryCopy(pStaged + readOff, _drawPtr + dstOff + (long)row * stride, rowBytes, rowBytes);
                                    readOff += rowBytes;
                                }
                            }
                        }
                    }
                }
            }

            return drawBmp != null;
        }
        finally
        {
            if (stagedDirtyBuf != null)
                ArrayPool<byte>.Shared.Return(stagedDirtyBuf);
        }
    }

    /// <summary>
    /// 在指定的 Graphics 上繪製目前畫面（可縮放與保持比例）。
    /// 僅在微秒級快照複製期間持有 _renderLock，徹底解除 g.DrawImage 與 DecodeFrame 的鎖競爭。
    /// </summary>
    public void DrawTo(Graphics g, Rectangle destRect) => DrawFullAndGetVersion(g, destRect);

    internal uint DrawFullAndGetVersion(Graphics g, Rectangle destRect)
    {
        lock (_drawLock)
        {
            if (SyncDrawSnapshot(0, out int w, out int h, out var drawBmp, Span<Rectangle>.Empty, out _, out _, out _, out uint syncedVer)
                && drawBmp != null && w > 0 && h > 0)
            {
                var prevComp = g.CompositingMode;
                bool is1To1 = destRect.Width == w && destRect.Height == h;
                var prevInterp = g.InterpolationMode;
                var prevPixelOffset = g.PixelOffsetMode;
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                try
                {
                    if (!is1To1)
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                    }
                    g.DrawImage(drawBmp, destRect, 0, 0, w, h, GraphicsUnit.Pixel);
                }
                finally
                {
                    if (!is1To1)
                    {
                        g.InterpolationMode = prevInterp;
                        g.PixelOffsetMode = prevPixelOffset;
                    }
                    g.CompositingMode = prevComp;
                }
                return syncedVer;
            }

            g.Clear(System.Drawing.Color.FromArgb(30, 30, 30));
            return 0;
        }
    }

    internal uint DrawIncrementalTo(Graphics g, Rectangle destRect, uint expectedPrevDrawVersion)
    {
        lock (_drawLock)
        {
            Span<Rectangle> dirtyBuf = stackalloc Rectangle[MaxTrackedDrawMoveRects + MaxTrackedDrawDirtyRects];
            if (!SyncDrawSnapshot(expectedPrevDrawVersion, out int w, out int h, out var drawBmp, dirtyBuf, out int dirtyCount, out bool fullDirty, out bool canIncremental, out uint syncedVer)
                || drawBmp == null || w <= 0 || h <= 0)
            {
                g.Clear(System.Drawing.Color.FromArgb(30, 30, 30));
                return 0;
            }

            var prevComp = g.CompositingMode;
            bool is1To1 = destRect.Width == w && destRect.Height == h;
            var prevInterp = is1To1 ? default : g.InterpolationMode;
            var prevPixelOffset = is1To1 ? default : g.PixelOffsetMode;
            g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
            try
            {
                if (!is1To1)
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                    g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                }

                if (canIncremental && !fullDirty && dirtyCount > 0)
                {
                    if (is1To1)
                    {
                        long totalRectArea = 0;
                        if (dirtyCount > 1)
                        {
                            for (int i = 0; i < dirtyCount; i++)
                                totalRectArea += (long)dirtyBuf[i].Width * dirtyBuf[i].Height;
                        }
                        if (dirtyCount > 1 && totalRectArea >= ((long)w * h * 85) / 100)
                        {
                            g.DrawImage(drawBmp, destRect, 0, 0, w, h, GraphicsUnit.Pixel);
                        }
                        else
                        {
                            for (int i = 0; i < dirtyCount; i++)
                            {
                                var r = dirtyBuf[i];
                                g.DrawImage(
                                    drawBmp,
                                    new Rectangle(destRect.X + r.X, destRect.Y + r.Y, r.Width, r.Height),
                                    r.X, r.Y, r.Width, r.Height,
                                    GraphicsUnit.Pixel);
                            }
                        }
                    }
                    else
                    {
                        float sx = (float)destRect.Width / w;
                        float sy = (float)destRect.Height / h;
                        int padX = Math.Max(4, (int)Math.Ceiling(sx) + 2);
                        int padY = Math.Max(4, (int)Math.Ceiling(sy) + 2);
                        Rectangle union = Rectangle.Empty;
                        for (int i = 0; i < dirtyCount; i++)
                        {
                            var r = dirtyBuf[i];
                            int left = destRect.X + (int)Math.Floor(r.X * sx) - padX;
                            int top = destRect.Y + (int)Math.Floor(r.Y * sy) - padY;
                            int right = destRect.X + (int)Math.Ceiling(r.Right * sx) + padX;
                            int bottom = destRect.Y + (int)Math.Ceiling(r.Bottom * sy) + padY;
                            var mapped = Rectangle.Intersect(Rectangle.FromLTRB(left, top, right, bottom), destRect);
                            if (!mapped.IsEmpty)
                            {
                                union = union.IsEmpty ? mapped : Rectangle.Union(union, mapped);
                            }
                        }

                        if (!union.IsEmpty)
                        {
                            long unionArea = (long)union.Width * union.Height;
                            long destArea = (long)destRect.Width * destRect.Height;
                            if (unionArea >= (destArea * 85) / 100)
                            {
                                g.DrawImage(drawBmp, destRect, 0, 0, w, h, GraphicsUnit.Pixel);
                            }
                            else
                            {
                                var state = g.Save();
                                try
                                {
                                    g.SetClip(union);
                                    g.DrawImage(drawBmp, destRect, 0, 0, w, h, GraphicsUnit.Pixel);
                                }
                                finally
                                {
                                    g.Restore(state);
                                }
                            }
                        }
                    }
                }
                else
                {
                    g.DrawImage(drawBmp, destRect, 0, 0, w, h, GraphicsUnit.Pixel);
                }
            }
            finally
            {
                if (!is1To1)
                {
                    g.InterpolationMode = prevInterp;
                    g.PixelOffsetMode = prevPixelOffset;
                }
                g.CompositingMode = prevComp;
            }

            return syncedVer;
        }
    }

    public Bitmap? CreateThumbnail(int thumbWidth = 240, int thumbHeight = 135)
    {
        lock (_renderLock)
        {
            if (_bitmap == null || _width <= 0 || _height <= 0) return null;
            EnsureCpuBufferSyncedLocked();
            var thumb = new Bitmap(thumbWidth, thumbHeight, PixelFormat.Format32bppRgb);
            using var g = Graphics.FromImage(thumb);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            g.DrawImage(_bitmap, new Rectangle(0, 0, thumbWidth, thumbHeight), 0, 0, _width, _height, GraphicsUnit.Pixel);
            return thumb;
        }
    }

    private void Cleanup()
    {
        _bitmap?.Dispose();
        _bitmap = null;
        _buffer = null;
        _bufPtr = null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _zeroCopyPresenter.Dispose();
        lock (_renderLock)
        {
            Cleanup();
        }
        lock (_decodeStagingLock)
        {
            _decodeStagingBitmap?.Dispose();
            _decodeStagingBitmap = null;
            _decodeStagingBuf = null;
            _decodeStagingPtr = null;
            _decodeStagingW = 0;
            _decodeStagingH = 0;
        }
        lock (_drawLock)
        {
            _drawBitmap?.Dispose();
            _drawBitmap = null;
            _drawBuffer = null;
            _drawPtr = null;
        }
        lock (_codecLock)
        {
            _videoDecoder?.Dispose();
            _videoDecoder = null;
            _codecStagingBitmap?.Dispose();
            _codecStagingBitmap = null;
            _codecStagingBuf = null;
            _codecStagingPtr = null;
            _codecStagingW = 0;
            _codecStagingH = 0;
        }
    }
}
