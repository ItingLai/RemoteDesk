using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace RemoteDesk.Common;

internal static class Protocol
{
    public const int DefaultTcpPort = 21119;
    public const int DiscoveryPort = 21118;
    public const ushort Version = 1;
    public static readonly byte[] Magic = "RDSK"u8.ToArray();
    public const int MaxMessageSize = 64 * 1024 * 1024;
    public const string AllMonitors = "*";
    /// <summary>主機注入輸入事件時寫入 dwExtraInfo 的標記，避免連到自己時造成回授迴圈。</summary>
    public static readonly IntPtr InjectedMarker = new(0x5244534B);
}

/// <summary>主機 → 檢視端訊息。</summary>
internal enum HostMsg : byte
{
    MonitorList = 0x01,
    VideoFrame = 0x02,
    CursorShape = 0x03,
    Wallpaper = 0x04,
    ImeState = 0x05,
    Clipboard = 0x06,
    Pong = 0x07,
    Caret = 0x08,
    Notice = 0x09,
    StreamInfo = 0x0A,
    Disconnect = 0x0B,
    StreamConfig = 0x0C,
    StreamTelemetry = 0x0D,
    VideoCodecFrame = 0x0E,
    AudioPacket = 0x0F,
    FrameEpochSkip = 0x10,
}

/// <summary>檢視端 → 主機訊息。</summary>
internal enum ViewerMsg : byte
{
    SelectMonitor = 0x41,
    MouseMove = 0x42,
    MouseButton = 0x43,
    MouseWheel = 0x44,
    Key = 0x45,
    Text = 0x46,
    ImeSet = 0x47,
    FrameAck = 0x48,
    VideoSettings = 0x49,
    Clipboard = 0x4A,
    Ping = 0x4B,
    LockKeys = 0x4C,
    Special = 0x4D,
    ImeMode = 0x4E,
    ReleaseAll = 0x4F,
    RequestKeyframe = 0x50,
    Disconnect = 0x51,
    StreamConfigAck = 0x52,
    ViewerTelemetry = 0x53,
    CodecCapabilities = 0x54,
    AudioControl = 0x55,
}

internal enum MouseButtonId : byte { Left = 0, Right = 1, Middle = 2, X1 = 3, X2 = 4 }

internal enum SpecialAction : byte { CtrlAltDel = 1, LockScreen = 2, TaskManager = 3 }

/// <summary>輸入法同步模式。</summary>
internal enum ImeSyncMode : byte
{
    /// <summary>綁定模式（預設）：按鍵原封不動送到遠端，由遠端輸入法組字；兩端中/英狀態與鍵盤配置雙向同步。</summary>
    Bound = 0,
    /// <summary>本機輸入法模式：在本機組字，完成的文字以 Unicode 送出；遠端輸入法會被強制切到英數。</summary>
    Local = 1,
}

[Flags]
internal enum KeyFlags : byte { None = 0, Extended = 1, Up = 2 }

/// <summary>握手階段協商的協定擴充能力（向後相容可選欄位）。</summary>
[Flags]
internal enum ProtocolCapabilities : uint
{
    None = 0,
    FrameSeqAck = 1 << 0,
    DualLaneControl = 1 << 1,
    SackArq = 1 << 2,
    VideoH264 = 1 << 3,
    VideoHevc = 1 << 4,
    TileLz4 = 1 << 5,
    AudioOpus = 1 << 6,
    UdpFec = 1 << 7,
    AdaptiveLossTransport = 1 << 8,
    FastNackAndFrameBoundary = 1 << 9,
    HybridSharpTiles = 1 << 10,
    ColorBt709Synced = 1 << 11,
}

[Flags]
internal enum AudioPacketFlags : byte
{
    None = 0,
    HasFec = 1 << 0,
    ResetStream = 1 << 1,
}

/// <summary>HostSession 執行期採用的 FrameAck 模式（握手時決定，互不混合）。</summary>
internal enum FrameAckMode : byte
{
    Legacy = 0,
    Sequence = 1,
}

/// <summary>FrameAck 拒絕或忽略原因分類。</summary>
internal enum FrameAckRejectReason : byte
{
    None = 0,
    InvalidFrameAckLength = 1,
    LegacyAckInSequenceMode = 2,
    StaleFrameAck = 3,
    DuplicateFrameAck = 4,
    UnknownFrameAck = 5,
}

internal enum TileEncoding : byte { Jpeg = 0, Deflate = 1, JpegDownscaled2x = 2, Lz4 = 3, Lz4Delta = 4 }

internal enum VideoCodecKind : byte
{
    H264 = 1,
    Hevc = 2,
}

[Flags]
internal enum VideoCodecFrameFlags : byte
{
    None = 0,
    KeyFrame = 1 << 0,
    ConfigChanged = 1 << 1,
    HasStreamConfigVersion = 1 << 7,
}

/// <summary>位移矩形（Move Rectangle）：來源點平移至目的地矩形。</summary>
internal readonly record struct MoveRectangle(System.Drawing.Point SourcePoint, System.Drawing.Rectangle DestinationRect);

internal readonly record struct ImeState(long KeyboardLayout, bool Open, int Conversion)
{
    public ushort LangId => (ushort)(KeyboardLayout & 0xFFFF);
    /// <summary>是否為「中文（原生）」輸入狀態。</summary>
    public bool IsNative => Open && (Conversion & 0x0001) != 0;
    public bool SameMode(ImeState o) => LangId == o.LangId && IsNative == o.IsNative && ((Conversion & 0x8) == (o.Conversion & 0x8));
}

internal sealed record MonitorInfo(string DeviceName, string FriendlyName, int Number, int X, int Y, int Width, int Height, bool Primary, int Dpi)
{
    public System.Drawing.Rectangle Bounds => new(X, Y, Width, Height);
    public string Label => $"螢幕 {Number}{(Primary ? " (主)" : "")}";
}

/// <summary>簡易二進位封包寫入器（支援 ArrayPool 零配置租借與零拷貝移交）。</summary>
internal sealed class PacketWriter : IDisposable
{
    private byte[] _buf;
    private int _pos;
    private bool _pooled;
    private bool _disposed;

    public PacketWriter(byte type, int capacity = 256)
    {
        _buf = new byte[Math.Max(1, capacity)];
        _buf[_pos++] = type;
        _pooled = false;
    }

    public static PacketWriter Raw(int capacity = 256) => new(Math.Max(1, capacity), pooled: false);

    public static PacketWriter Rent(byte type, int capacity = 256)
    {
        var w = new PacketWriter(Math.Max(1, capacity), pooled: true);
        w._buf[w._pos++] = type;
        return w;
    }

    public static PacketWriter RentRaw(int capacity = 256) => new(Math.Max(1, capacity), pooled: true);

    private PacketWriter(int capacity, bool pooled)
    {
        _pooled = pooled;
        _buf = pooled ? ArrayPool<byte>.Shared.Rent(capacity) : new byte[capacity];
    }

    public int Length => _pos;
    public ReadOnlyMemory<byte> WrittenMemory => _buf.AsMemory(0, _pos);
    public ReadOnlySpan<byte> WrittenSpan => _buf.AsSpan(0, _pos);

    private void Ensure(int n)
    {
        if (_pos + n <= _buf.Length) return;
        int newSize = Math.Max(_buf.Length * 2, _pos + n);
        if (_pooled)
        {
            var nb = ArrayPool<byte>.Shared.Rent(newSize);
            Buffer.BlockCopy(_buf, 0, nb, 0, _pos);
            ArrayPool<byte>.Shared.Return(_buf);
            _buf = nb;
        }
        else
        {
            var nb = new byte[newSize];
            Buffer.BlockCopy(_buf, 0, nb, 0, _pos);
            _buf = nb;
        }
    }

    public PacketWriter U8(byte v) { Ensure(1); _buf[_pos++] = v; return this; }
    public PacketWriter Bool(bool v) => U8(v ? (byte)1 : (byte)0);
    public PacketWriter U16(ushort v) { Ensure(2); BinaryPrimitives.WriteUInt16LittleEndian(_buf.AsSpan(_pos), v); _pos += 2; return this; }
    public PacketWriter I16(short v) { Ensure(2); BinaryPrimitives.WriteInt16LittleEndian(_buf.AsSpan(_pos), v); _pos += 2; return this; }
    public PacketWriter I32(int v) { Ensure(4); BinaryPrimitives.WriteInt32LittleEndian(_buf.AsSpan(_pos), v); _pos += 4; return this; }
    public PacketWriter U32(uint v) { Ensure(4); BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(_pos), v); _pos += 4; return this; }
    public PacketWriter I64(long v) { Ensure(8); BinaryPrimitives.WriteInt64LittleEndian(_buf.AsSpan(_pos), v); _pos += 8; return this; }
    public PacketWriter F32(float v) { Ensure(4); BinaryPrimitives.WriteSingleLittleEndian(_buf.AsSpan(_pos), v); _pos += 4; return this; }
    public PacketWriter F64(double v) { Ensure(8); BinaryPrimitives.WriteDoubleLittleEndian(_buf.AsSpan(_pos), v); _pos += 8; return this; }

    public PacketWriter Bytes(ReadOnlySpan<byte> data)
    {
        I32(data.Length);
        Raw(data);
        return this;
    }

    public PacketWriter Raw(ReadOnlySpan<byte> data)
    {
        Ensure(data.Length);
        data.CopyTo(_buf.AsSpan(_pos));
        _pos += data.Length;
        return this;
    }

    public PacketWriter Str(string? s)
    {
        if (string.IsNullOrEmpty(s))
        {
            I32(0);
            return this;
        }
        int maxBytes = Encoding.UTF8.GetMaxByteCount(s.Length);
        Ensure(4 + maxBytes);
        int written = Encoding.UTF8.GetBytes(s.AsSpan(), _buf.AsSpan(_pos + 4));
        BinaryPrimitives.WriteInt32LittleEndian(_buf.AsSpan(_pos), written);
        _pos += 4 + written;
        return this;
    }

    public byte[] ToArray() => _buf.AsSpan(0, _pos).ToArray();
    public ReadOnlyMemory<byte> Memory => _buf.AsMemory(0, _pos);

    /// <summary>轉移底層緩衝區所有權給 IMemoryOwner&lt;byte&gt;（供 SecureChannel 零拷貝發送並歸還 ArrayPool）。</summary>
    internal IMemoryOwner<byte> DetachOwner(out int length)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        length = _pos;
        byte[] ownedBuf = _buf;
        bool wasPooled = _pooled;
        _buf = Array.Empty<byte>();
        _pos = 0;
        _pooled = false;
        _disposed = true;
        return new PooledBufferOwner(ownedBuf, length, wasPooled);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_pooled && _buf.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_buf);
        }
        _buf = Array.Empty<byte>();
        _pos = 0;
        _pooled = false;
    }

    private sealed class PooledBufferOwner : IMemoryOwner<byte>
    {
        private byte[]? _array;
        private readonly int _length;
        private readonly bool _pooled;

        public PooledBufferOwner(byte[] array, int length, bool pooled)
        {
            _array = array;
            _length = length;
            _pooled = pooled;
        }

        public Memory<byte> Memory => (_array ?? throw new ObjectDisposedException(nameof(PooledBufferOwner))).AsMemory(0, _length);

        public void Dispose()
        {
            var arr = Interlocked.Exchange(ref _array, null);
            if (arr != null && _pooled && arr.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(arr);
            }
        }
    }
}

/// <summary>簡易二進位封包讀取器。</summary>
internal ref struct PacketReader
{
    private readonly ReadOnlySpan<byte> _buf;
    private int _pos;

    public PacketReader(ReadOnlySpan<byte> buf)
    {
        _buf = buf;
        _pos = 0;
    }

    public int Remaining => _buf.Length - _pos;

    private void Need(int n)
    {
        if (_pos + n > _buf.Length) throw new InvalidDataException("封包長度不足");
    }

    public byte U8() { Need(1); return _buf[_pos++]; }
    public bool Bool() => U8() != 0;
    public ushort U16() { Need(2); var v = BinaryPrimitives.ReadUInt16LittleEndian(_buf[_pos..]); _pos += 2; return v; }
    public short I16() { Need(2); var v = BinaryPrimitives.ReadInt16LittleEndian(_buf[_pos..]); _pos += 2; return v; }
    public int I32() { Need(4); var v = BinaryPrimitives.ReadInt32LittleEndian(_buf[_pos..]); _pos += 4; return v; }
    public uint U32() { Need(4); var v = BinaryPrimitives.ReadUInt32LittleEndian(_buf[_pos..]); _pos += 4; return v; }
    public long I64() { Need(8); var v = BinaryPrimitives.ReadInt64LittleEndian(_buf[_pos..]); _pos += 8; return v; }
    public float F32() { Need(4); var v = BinaryPrimitives.ReadSingleLittleEndian(_buf[_pos..]); _pos += 4; return v; }
    public double F64() { Need(8); var v = BinaryPrimitives.ReadDoubleLittleEndian(_buf[_pos..]); _pos += 8; return v; }

    public ReadOnlySpan<byte> Bytes()
    {
        int n = I32();
        if (n < 0) throw new InvalidDataException("長度錯誤");
        Need(n);
        var s = _buf.Slice(_pos, n);
        _pos += n;
        return s;
    }

    public ReadOnlySpan<byte> Raw(int n)
    {
        Need(n);
        var s = _buf.Slice(_pos, n);
        _pos += n;
        return s;
    }

    public string Str() => Encoding.UTF8.GetString(Bytes());
}

internal static class MessageCodec
{
    public static byte[] MonitorList(IReadOnlyList<MonitorInfo> monitors, string selected)
    {
        var w = new PacketWriter((byte)HostMsg.MonitorList);
        w.Str(selected).U16((ushort)monitors.Count);
        foreach (var m in monitors)
            w.Str(m.DeviceName).Str(m.FriendlyName).I32(m.Number).I32(m.X).I32(m.Y).I32(m.Width).I32(m.Height).Bool(m.Primary).I32(m.Dpi);
        return w.ToArray();
    }

    public static (List<MonitorInfo> list, string selected) ReadMonitorList(ref PacketReader r)
    {
        var selected = r.Str();
        int n = r.U16();
        var list = new List<MonitorInfo>(n);
        for (int i = 0; i < n; i++)
            list.Add(new MonitorInfo(r.Str(), r.Str(), r.I32(), r.I32(), r.I32(), r.I32(), r.I32(), r.Bool(), r.I32()));
        return (list, selected);
    }

    public static byte[] Ime(byte type, ImeState s) =>
        new PacketWriter(type, 16).I64(s.KeyboardLayout).Bool(s.Open).I32(s.Conversion).ToArray();

    public static ImeState ReadIme(ref PacketReader r) => new(r.I64(), r.Bool(), r.I32());

    public static byte[] Wallpaper(ReadOnlySpan<byte> jpeg) =>
        new PacketWriter((byte)HostMsg.Wallpaper, jpeg.Length + 5).Bytes(jpeg).ToArray();

    public static byte[] ReadWallpaper(ref PacketReader r) =>
        r.Bytes().ToArray();

    public static byte[] StreamConfig(
        uint configVersion,
        int originalWidth,
        int originalHeight,
        int streamWidth,
        int streamHeight,
        ResolutionLevel level,
        ResolutionMode mode,
        string? reason) =>
        new PacketWriter((byte)HostMsg.StreamConfig, 64)
            .U32(configVersion)
            .I32(originalWidth)
            .I32(originalHeight)
            .I32(streamWidth)
            .I32(streamHeight)
            .U8((byte)level)
            .U8((byte)mode)
            .Str(reason)
            .ToArray();

    public static (uint configVersion, int origW, int origH, int streamW, int streamH, ResolutionLevel level, ResolutionMode mode, string reason) ReadStreamConfig(ref PacketReader r) =>
        (r.U32(), r.I32(), r.I32(), r.I32(), r.I32(), (ResolutionLevel)r.U8(), (ResolutionMode)r.U8(), r.Str());

    public static byte[] StreamConfigAck(uint configVersion, int streamWidth, int streamHeight) =>
        new PacketWriter((byte)ViewerMsg.StreamConfigAck, 16)
            .U32(configVersion)
            .I32(streamWidth)
            .I32(streamHeight)
            .ToArray();

    public static (uint configVersion, int streamW, int streamH) ReadStreamConfigAck(ref PacketReader r) =>
        (r.U32(), r.I32(), r.I32());

    public static byte[] LegacyFrameAck() =>
        new PacketWriter((byte)ViewerMsg.FrameAck, 1).ToArray();

    public static byte[] FrameAck(uint frameSeq) =>
        new PacketWriter((byte)ViewerMsg.FrameAck, 5).U32(frameSeq).ToArray();

    public static byte[] FrameEpochSkip(uint minValidFrameSeq, uint newKeyframeSeq) =>
        new PacketWriter((byte)HostMsg.FrameEpochSkip, 9).U32(minValidFrameSeq).U32(newKeyframeSeq).ToArray();

    public static (uint MinValidFrameSeq, uint NewKeyframeSeq) ReadFrameEpochSkip(ref PacketReader r) =>
        (r.U32(), r.U32());

    public static byte[] StreamTelemetry(HostStreamTelemetry t) =>
        new PacketWriter((byte)HostMsg.StreamTelemetry, 256)
            .U32(t.ConfigVersion)
            .U8((byte)t.Mode)
            .U8((byte)t.Level)
            .I32(t.OriginalWidth)
            .I32(t.OriginalHeight)
            .I32(t.StreamWidth)
            .I32(t.StreamHeight)
            .I32(t.Quality)
            .I32(t.TargetFps)
            .F32(t.ActualSendFps)
            .F32(t.ViewerRenderFps)
            .I64(t.FrameDropCount)
            .I32(t.SendQueuePending)
            .F32(t.SendQueueWaitMs)
            .F32(t.UdpRawLossRate)
            .F32(t.RetransmissionRate)
            .F32(t.ArqFinalSuccessRate)
            .I32(t.InflightPackets)
            .I32(t.MaxWindowSize)
            .I32(t.RtoTimeoutCount)
            .I32(t.FastRetransmitCount)
            .F32(t.RttMs)
            .F32(t.CurrentRtoMs)
            .F32(t.EndToEndDelayMs)
            .F32(t.AvgThroughputMbps)
            .F32(t.PeakThroughputMbps)
            .F32(t.EstimatedBandwidthMbps)
            .I32(t.AverageFrameSizeBytes)
            .F32(t.AvgEncodeDurationMs)
            .F32(t.AvgDecodeDurationMs)
            .F32(t.AvgRenderDurationMs)
            .I32(t.DecodeFailureCount)
            .Bool(t.CongestionWarning)
            .Bool(t.IsUdpTransport)
            .Str(t.LastSwitchReason)
            .Str(t.TransportSummary)
            .F32(t.SendQueueWaitLastMs)
            .F32(t.SendQueueWaitMaxMs)
            .F32(t.SendQueueWaitAvgMs)
            .F32(t.SourceFrameRate)
            .F32(t.CaptureFrameRate)
            .F32(t.SendFrameRate)
            .F32(t.RenderFrameRate)
            .I32(t.TargetFrameRate)
            .I32(t.TelemetryWindowMs)
            .Bool(t.IsStreamIdle)
            .F32(t.GoodputMbps)
            .F32(t.WireThroughputMbps)
            .I32(t.EffectiveMaxInflightFrames)
            .Str(t.EndToEndDelayStages)
            .ToArray();

    public static HostStreamTelemetry ReadStreamTelemetry(ref PacketReader r)
    {
        var t = new HostStreamTelemetry
        {
            ConfigVersion = r.U32(),
            Mode = (ResolutionMode)r.U8(),
            Level = (ResolutionLevel)r.U8(),
            OriginalWidth = r.I32(),
            OriginalHeight = r.I32(),
            StreamWidth = r.I32(),
            StreamHeight = r.I32(),
            Quality = r.I32(),
            TargetFps = r.I32(),
            ActualSendFps = r.F32(),
            ViewerRenderFps = r.F32(),
            FrameDropCount = r.I64(),
            SendQueuePending = r.I32(),
            SendQueueWaitMs = r.F32(),
            UdpRawLossRate = r.F32(),
            RetransmissionRate = r.F32(),
            ArqFinalSuccessRate = r.F32(),
            InflightPackets = r.I32(),
            MaxWindowSize = r.I32(),
            RtoTimeoutCount = r.I32(),
            FastRetransmitCount = r.I32(),
            RttMs = r.F32(),
            CurrentRtoMs = r.F32(),
            EndToEndDelayMs = r.F32(),
            AvgThroughputMbps = r.F32(),
            PeakThroughputMbps = r.F32(),
            EstimatedBandwidthMbps = r.F32(),
            AverageFrameSizeBytes = r.I32(),
            AvgEncodeDurationMs = r.F32(),
            AvgDecodeDurationMs = r.F32(),
            AvgRenderDurationMs = r.F32(),
            DecodeFailureCount = r.I32(),
            CongestionWarning = r.Bool(),
            IsUdpTransport = r.Bool(),
            LastSwitchReason = r.Str(),
            TransportSummary = r.Str()
        };
        if (r.Remaining >= 32)
        {
            t.SendQueueWaitLastMs = r.F32();
            t.SendQueueWaitMaxMs = r.F32();
            t.SendQueueWaitAvgMs = r.F32();
            t.SourceFrameRate = r.F32();
            t.CaptureFrameRate = r.F32();
            t.SendFrameRate = r.F32();
            t.RenderFrameRate = r.F32();
            t.TargetFrameRate = r.I32();
        }
        else
        {
            t.SendQueueWaitLastMs = t.SendQueueWaitMs;
            t.SendQueueWaitMaxMs = t.SendQueueWaitMs;
            t.SendQueueWaitAvgMs = t.SendQueueWaitMs;
            t.SendFrameRate = t.ActualSendFps;
            t.RenderFrameRate = t.ViewerRenderFps;
            t.TargetFrameRate = t.TargetFps;
        }
        if (r.Remaining >= 17)
        {
            t.TelemetryWindowMs = r.I32();
            t.IsStreamIdle = r.Bool();
            t.GoodputMbps = r.F32();
            t.WireThroughputMbps = r.F32();
            t.EffectiveMaxInflightFrames = r.I32();
        }
        if (r.Remaining >= 4)
        {
            t.EndToEndDelayStages = r.Str();
        }
        return t;
    }

    public static byte[] ViewerTelemetry(ViewerTelemetrySnapshot v) =>
        new PacketWriter((byte)ViewerMsg.ViewerTelemetry, 36)
            .U32(v.ConfigVersion)
            .F32(v.RenderFps)
            .F32(v.AvgDecodeDurationMs)
            .F32(v.AvgRenderDurationMs)
            .F32(v.EndToEndDelayMs)
            .I32(v.DecodeFailureCount)
            .I32(v.TelemetryWindowMs)
            .Bool(v.IsIdle)
            .ToArray();

    public static ViewerTelemetrySnapshot ReadViewerTelemetry(ref PacketReader r)
    {
        var v = new ViewerTelemetrySnapshot
        {
            ConfigVersion = r.U32(),
            RenderFps = r.F32(),
            AvgDecodeDurationMs = r.F32(),
            AvgRenderDurationMs = r.F32(),
            EndToEndDelayMs = r.F32(),
            DecodeFailureCount = r.I32()
        };
        if (r.Remaining >= 5)
        {
            v.TelemetryWindowMs = r.I32();
            v.IsIdle = r.Bool();
        }
        return v;
    }

    public static byte[] CodecCapabilities(ProtocolCapabilities caps) =>
        new PacketWriter((byte)ViewerMsg.CodecCapabilities, 8).U32((uint)caps).ToArray();

    public static (IMemoryOwner<byte> Owner, int Length) CodecCapabilitiesRent(ProtocolCapabilities caps)
    {
        var w = PacketWriter.Rent((byte)ViewerMsg.CodecCapabilities, 8).U32((uint)caps);
        return (w.DetachOwner(out int len), len);
    }

    public static ProtocolCapabilities ReadCodecCapabilities(ref PacketReader r) =>
        (ProtocolCapabilities)r.U32();

    public static byte[] AudioControl(bool enabled, int targetBitrateBps) =>
        new PacketWriter((byte)ViewerMsg.AudioControl, 8)
            .Bool(enabled)
            .I32(targetBitrateBps)
            .ToArray();

    public static (bool Enabled, int TargetBitrateBps) ReadAudioControl(ref PacketReader r)
    {
        bool enabled = r.Bool();
        int bitrate = r.Remaining >= 4 ? r.I32() : 64_000;
        return (enabled, bitrate);
    }

    public static int WriteAudioPacket(
        Span<byte> destination,
        uint seq,
        uint timestampMs,
        AudioPacketFlags flags,
        ReadOnlySpan<byte> opusPayload)
    {
        int totalLen = 1 + 4 + 4 + 1 + 1 + 2 + opusPayload.Length;
        destination[0] = (byte)HostMsg.AudioPacket;
        BinaryPrimitives.WriteUInt32LittleEndian(destination[1..], seq);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[5..], timestampMs);
        destination[9] = (byte)flags;
        destination[10] = 1; // Codec: 1 = Opus 48kHz Stereo 20ms
        BinaryPrimitives.WriteUInt16LittleEndian(destination[11..], (ushort)opusPayload.Length);
        opusPayload.CopyTo(destination[13..]);
        return totalLen;
    }

    public static bool TryReadAudioPacket(
        ReadOnlySpan<byte> payload,
        out uint seq,
        out uint timestampMs,
        out AudioPacketFlags flags,
        out byte codec,
        out ReadOnlySpan<byte> opusPayload)
    {
        seq = 0;
        timestampMs = 0;
        flags = AudioPacketFlags.None;
        codec = 0;
        opusPayload = default;
        if (payload.Length < 12) return false;

        seq = BinaryPrimitives.ReadUInt32LittleEndian(payload[0..4]);
        timestampMs = BinaryPrimitives.ReadUInt32LittleEndian(payload[4..8]);
        flags = (AudioPacketFlags)payload[8];
        codec = payload[9];
        int dataLen = BinaryPrimitives.ReadUInt16LittleEndian(payload[10..12]);
        if (dataLen < 0 || 12 + dataLen > payload.Length) return false;
        opusPayload = payload.Slice(12, dataLen);
        return true;
    }

    public static (IMemoryOwner<byte> Owner, int Length) MonitorListRent(IReadOnlyList<MonitorInfo> monitors, string selected)
    {
        var w = PacketWriter.Rent((byte)HostMsg.MonitorList, 128 + monitors.Count * 64);
        w.Str(selected).U16((ushort)monitors.Count);
        foreach (var m in monitors)
            w.Str(m.DeviceName).Str(m.FriendlyName).I32(m.Number).I32(m.X).I32(m.Y).I32(m.Width).I32(m.Height).Bool(m.Primary).I32(m.Dpi);
        return (w.DetachOwner(out int len), len);
    }

    public static (IMemoryOwner<byte> Owner, int Length) ImeRent(byte type, ImeState s)
    {
        var w = PacketWriter.Rent(type, 16).I64(s.KeyboardLayout).Bool(s.Open).I32(s.Conversion);
        return (w.DetachOwner(out int len), len);
    }

    public static (IMemoryOwner<byte> Owner, int Length) WallpaperRent(ReadOnlySpan<byte> jpeg)
    {
        var w = PacketWriter.Rent((byte)HostMsg.Wallpaper, jpeg.Length + 8).Bytes(jpeg);
        return (w.DetachOwner(out int len), len);
    }

    public static (IMemoryOwner<byte> Owner, int Length) StreamConfigRent(
        uint configVersion,
        int originalWidth,
        int originalHeight,
        int streamWidth,
        int streamHeight,
        ResolutionLevel level,
        ResolutionMode mode,
        string? reason)
    {
        var w = PacketWriter.Rent((byte)HostMsg.StreamConfig, 64)
            .U32(configVersion)
            .I32(originalWidth)
            .I32(originalHeight)
            .I32(streamWidth)
            .I32(streamHeight)
            .U8((byte)level)
            .U8((byte)mode)
            .Str(reason);
        return (w.DetachOwner(out int len), len);
    }

    public static (IMemoryOwner<byte> Owner, int Length) StreamConfigAckRent(uint configVersion, int streamWidth, int streamHeight)
    {
        var w = PacketWriter.Rent((byte)ViewerMsg.StreamConfigAck, 16)
            .U32(configVersion)
            .I32(streamWidth)
            .I32(streamHeight);
        return (w.DetachOwner(out int len), len);
    }

    public static (IMemoryOwner<byte> Owner, int Length) LegacyFrameAckRent()
    {
        var w = PacketWriter.Rent((byte)ViewerMsg.FrameAck, 4);
        return (w.DetachOwner(out int len), len);
    }

    public static (IMemoryOwner<byte> Owner, int Length) FrameAckRent(uint frameSeq)
    {
        var w = PacketWriter.Rent((byte)ViewerMsg.FrameAck, 8).U32(frameSeq);
        return (w.DetachOwner(out int len), len);
    }

    public static (IMemoryOwner<byte> Owner, int Length) FrameEpochSkipRent(uint minValidFrameSeq, uint newKeyframeSeq)
    {
        var w = PacketWriter.Rent((byte)HostMsg.FrameEpochSkip, 12).U32(minValidFrameSeq).U32(newKeyframeSeq);
        return (w.DetachOwner(out int len), len);
    }

    public static (IMemoryOwner<byte> Owner, int Length) StreamTelemetryRent(HostStreamTelemetry t)
    {
        var w = PacketWriter.Rent((byte)HostMsg.StreamTelemetry, 320)
            .U32(t.ConfigVersion)
            .U8((byte)t.Mode)
            .U8((byte)t.Level)
            .I32(t.OriginalWidth)
            .I32(t.OriginalHeight)
            .I32(t.StreamWidth)
            .I32(t.StreamHeight)
            .I32(t.Quality)
            .I32(t.TargetFps)
            .F32(t.ActualSendFps)
            .F32(t.ViewerRenderFps)
            .I64(t.FrameDropCount)
            .I32(t.SendQueuePending)
            .F32(t.SendQueueWaitMs)
            .F32(t.UdpRawLossRate)
            .F32(t.RetransmissionRate)
            .F32(t.ArqFinalSuccessRate)
            .I32(t.InflightPackets)
            .I32(t.MaxWindowSize)
            .I32(t.RtoTimeoutCount)
            .I32(t.FastRetransmitCount)
            .F32(t.RttMs)
            .F32(t.CurrentRtoMs)
            .F32(t.EndToEndDelayMs)
            .F32(t.AvgThroughputMbps)
            .F32(t.PeakThroughputMbps)
            .F32(t.EstimatedBandwidthMbps)
            .I32(t.AverageFrameSizeBytes)
            .F32(t.AvgEncodeDurationMs)
            .F32(t.AvgDecodeDurationMs)
            .F32(t.AvgRenderDurationMs)
            .I32(t.DecodeFailureCount)
            .Bool(t.CongestionWarning)
            .Bool(t.IsUdpTransport)
            .Str(t.LastSwitchReason)
            .Str(t.TransportSummary)
            .F32(t.SendQueueWaitLastMs)
            .F32(t.SendQueueWaitMaxMs)
            .F32(t.SendQueueWaitAvgMs)
            .F32(t.SourceFrameRate)
            .F32(t.CaptureFrameRate)
            .F32(t.SendFrameRate)
            .F32(t.RenderFrameRate)
            .I32(t.TargetFrameRate)
            .I32(t.TelemetryWindowMs)
            .Bool(t.IsStreamIdle)
            .F32(t.GoodputMbps)
            .F32(t.WireThroughputMbps)
            .I32(t.EffectiveMaxInflightFrames)
            .Str(t.EndToEndDelayStages);
        return (w.DetachOwner(out int len), len);
    }

    public static (IMemoryOwner<byte> Owner, int Length) ViewerTelemetryRent(ViewerTelemetrySnapshot v)
    {
        var w = PacketWriter.Rent((byte)ViewerMsg.ViewerTelemetry, 40)
            .U32(v.ConfigVersion)
            .F32(v.RenderFps)
            .F32(v.AvgDecodeDurationMs)
            .F32(v.AvgRenderDurationMs)
            .F32(v.EndToEndDelayMs)
            .I32(v.DecodeFailureCount)
            .I32(v.TelemetryWindowMs)
            .Bool(v.IsIdle);
        return (w.DetachOwner(out int len), len);
    }
}
