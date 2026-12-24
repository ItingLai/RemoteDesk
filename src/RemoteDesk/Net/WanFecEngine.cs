using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace RemoteDesk.Net;

/// <summary>
/// 純 C# 自訂 GF(2^8) 有限體運算（本原多項式 0x11D），包含 SIMD Nibble 查表加速與系統化 Cauchy 矩陣。
/// </summary>
internal static class Gf256
{
    public const int PrimitivePoly = 0x11D;

    private static readonly byte[] Exp = new byte[512];
    private static readonly byte[] Log = new byte[256];
    private static readonly byte[] InvTable = new byte[256];
    private static readonly byte[] MulTable = new byte[256 * 256];
    private static readonly byte[] NibbleLo = new byte[256 * 16];
    private static readonly byte[] NibbleHi = new byte[256 * 16];

    // Normalized Cauchy matrix for k <= 24, m <= 4:
    // Row 0 is all 1s (pure XOR fast path); rows 1..3 retain full MDS invertibility over GF(256).
    private static readonly byte[,] CauchyRows = new byte[WanFecEngine.MaxGroupM, WanFecEngine.MaxGroupK];

    static Gf256()
    {
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            Exp[i] = (byte)x;
            Exp[i + 255] = (byte)x;
            Log[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0)
                x ^= PrimitivePoly;
        }
        Exp[510] = Exp[0];
        Exp[511] = Exp[1];

        InvTable[0] = 0;
        for (int i = 1; i < 256; i++)
            InvTable[i] = Exp[255 - Log[i]];

        for (int a = 0; a < 256; a++)
        {
            int rowOff = a << 8;
            if (a == 0) continue;
            byte logA = Log[a];
            for (int b = 1; b < 256; b++)
            {
                MulTable[rowOff | b] = Exp[logA + Log[b]];
            }
        }

        for (int c = 0; c < 256; c++)
        {
            int baseOff = c << 4;
            for (int nib = 0; nib < 16; nib++)
            {
                NibbleLo[baseOff + nib] = MulTable[(c << 8) | nib];
                NibbleHi[baseOff + nib] = MulTable[(c << 8) | (nib << 4)];
            }
        }

        for (int r = 0; r < WanFecEngine.MaxGroupM; r++)
        {
            for (int c = 0; c < WanFecEngine.MaxGroupK; c++)
            {
                byte y = (byte)(WanFecEngine.MaxGroupM + c);
                byte inv = InvTable[(byte)(r ^ y)];
                // Column-normalize by y = (0 ^ y) so row 0 == 1 for every column
                CauchyRows[r, c] = Mul(y, inv);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte Mul(byte a, byte b) => MulTable[(a << 8) | b];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte Div(byte a, byte b)
    {
        if (b == 0) throw new DivideByZeroException("GF(256) division by zero.");
        if (a == 0) return 0;
        return MulTable[(a << 8) | InvTable[b]];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte Inv(byte a)
    {
        if (a == 0) throw new DivideByZeroException("GF(256) inverse of zero.");
        return InvTable[a];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte GetCauchyCoeff(int parityIdx, int dataIdx) => CauchyRows[parityIdx, dataIdx];

    public static void XorInto(Span<byte> dst, ReadOnlySpan<byte> src)
    {
        int len = Math.Min(dst.Length, src.Length);
        int i = 0;

        if (Vector256.IsHardwareAccelerated && len >= Vector256<byte>.Count)
        {
            ref byte dstRef = ref MemoryMarshal.GetReference(dst);
            ref byte srcRef = ref MemoryMarshal.GetReference(src);
            int limit = len - Vector256<byte>.Count;
            for (; i <= limit; i += Vector256<byte>.Count)
            {
                var d = Vector256.LoadUnsafe(ref dstRef, (nuint)i);
                var s = Vector256.LoadUnsafe(ref srcRef, (nuint)i);
                Vector256.StoreUnsafe(d ^ s, ref dstRef, (nuint)i);
            }
        }
        else if (Vector128.IsHardwareAccelerated && len >= Vector128<byte>.Count)
        {
            ref byte dstRef = ref MemoryMarshal.GetReference(dst);
            ref byte srcRef = ref MemoryMarshal.GetReference(src);
            int limit = len - Vector128<byte>.Count;
            for (; i <= limit; i += Vector128<byte>.Count)
            {
                var d = Vector128.LoadUnsafe(ref dstRef, (nuint)i);
                var s = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                Vector128.StoreUnsafe(d ^ s, ref dstRef, (nuint)i);
            }
        }

        for (; i < len; i++)
            dst[i] ^= src[i];
    }

    public static void MulAddInto(Span<byte> dst, ReadOnlySpan<byte> src, byte coeff)
    {
        if (coeff == 0) return;
        if (coeff == 1)
        {
            XorInto(dst, src);
            return;
        }

        int len = Math.Min(dst.Length, src.Length);
        int i = 0;

        if (Avx2.IsSupported && len >= Vector256<byte>.Count)
        {
            int tabOff = coeff << 4;
            var lo128 = Vector128.LoadUnsafe(ref NibbleLo[tabOff]);
            var hi128 = Vector128.LoadUnsafe(ref NibbleHi[tabOff]);
            var loTbl = Vector256.Create(lo128, lo128);
            var hiTbl = Vector256.Create(hi128, hi128);
            var mask0F = Vector256.Create((byte)0x0F);

            ref byte dstRef = ref MemoryMarshal.GetReference(dst);
            ref byte srcRef = ref MemoryMarshal.GetReference(src);
            int limit = len - Vector256<byte>.Count;
            for (; i <= limit; i += Vector256<byte>.Count)
            {
                var s = Vector256.LoadUnsafe(ref srcRef, (nuint)i);
                var d = Vector256.LoadUnsafe(ref dstRef, (nuint)i);
                var lo = Avx2.Shuffle(loTbl, s & mask0F);
                var hi = Avx2.Shuffle(hiTbl, Vector256.ShiftRightLogical(s.AsUInt16(), 4).AsByte() & mask0F);
                Vector256.StoreUnsafe(d ^ lo ^ hi, ref dstRef, (nuint)i);
            }
        }
        else if (Ssse3.IsSupported && len >= Vector128<byte>.Count)
        {
            int tabOff = coeff << 4;
            var loTbl = Vector128.LoadUnsafe(ref NibbleLo[tabOff]);
            var hiTbl = Vector128.LoadUnsafe(ref NibbleHi[tabOff]);
            var mask0F = Vector128.Create((byte)0x0F);

            ref byte dstRef = ref MemoryMarshal.GetReference(dst);
            ref byte srcRef = ref MemoryMarshal.GetReference(src);
            int limit = len - Vector128<byte>.Count;
            for (; i <= limit; i += Vector128<byte>.Count)
            {
                var s = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                var d = Vector128.LoadUnsafe(ref dstRef, (nuint)i);
                var lo = Ssse3.Shuffle(loTbl, s & mask0F);
                var hi = Ssse3.Shuffle(hiTbl, Vector128.ShiftRightLogical(s.AsUInt16(), 4).AsByte() & mask0F);
                Vector128.StoreUnsafe(d ^ lo ^ hi, ref dstRef, (nuint)i);
            }
        }

        int mulRow = coeff << 8;
        for (; i < len; i++)
            dst[i] ^= MulTable[mulRow | src[i]];
    }
}

internal struct FecParityPacket : IDisposable
{
    private byte[]? _buffer;
    public int Length { get; }
    public uint BaseDataSeq { get; }
    public byte GroupK { get; }
    public byte GroupM { get; }
    public byte ParityIdx { get; }
    public byte Flags { get; }

    public FecParityPacket(byte[] buffer, int length, uint baseDataSeq, byte groupK, byte groupM, byte parityIdx, byte flags)
    {
        _buffer = buffer;
        Length = length;
        BaseDataSeq = baseDataSeq;
        GroupK = groupK;
        GroupM = groupM;
        ParityIdx = parityIdx;
        Flags = flags;
    }

    public ReadOnlySpan<byte> Span => _buffer != null ? _buffer.AsSpan(0, Length) : ReadOnlySpan<byte>.Empty;

    public byte[]? DetachBuffer()
    {
        var b = _buffer;
        _buffer = null;
        return b;
    }

    public void Dispose()
    {
        var b = _buffer;
        _buffer = null;
        if (b != null && b.Length > 0)
            ArrayPool<byte>.Shared.Return(b);
    }
}

internal readonly struct FecRecoveredPacket : IDisposable
{
    private readonly byte[]? _pooledBuffer;
    public uint Seq { get; }
    public int Length { get; }

    public FecRecoveredPacket(uint seq, byte[] pooledBuffer, int length)
    {
        Seq = seq;
        _pooledBuffer = pooledBuffer;
        Length = length;
    }

    public ReadOnlySpan<byte> Span => _pooledBuffer != null ? _pooledBuffer.AsSpan(0, Length) : ReadOnlySpan<byte>.Empty;

    public void Dispose()
    {
        if (_pooledBuffer != null && _pooledBuffer.Length > 0)
            ArrayPool<byte>.Shared.Return(_pooledBuffer);
    }
}

internal static class WanFecEngine
{
    public const int MaxGroupK = 24;
    public const int MaxGroupM = 4;
    public const int FecSubHeaderSize = 8;
    public const int LengthPrefixSize = 2;
    public const int MaxProtectedPayloadSize = ReliableUdpStream.MaxPayloadSize - FecSubHeaderSize - LengthPrefixSize; // 1190 bytes
    public const byte FlagLaneControl = 0x01;
    public const byte FlagLaneVideo = 0x02;

    public static (int GroupK, int GroupM) SelectAdaptiveParams(double lossEma, bool burstLoss)
    {
        if (lossEma < 0.005)
            return burstLoss ? (12, 1) : (0, 0);
        if (lossEma < 0.025)
            return (12, 1);
        if (lossEma < 0.10)
            return (burstLoss && lossEma >= 0.06) ? (8, 3) : (10, 2);
        return burstLoss ? (8, 4) : (8, 3);
    }

    public static void WriteFecSubHeader(
        Span<byte> dest,
        uint baseDataSeq,
        byte groupK,
        byte groupM,
        byte parityIdx,
        byte flags)
    {
        BinaryPrimitives.WriteUInt32BigEndian(dest[0..4], baseDataSeq);
        dest[4] = groupK;
        dest[5] = groupM;
        dest[6] = parityIdx;
        dest[7] = flags;
    }

    public static bool TryParseFecSubHeader(
        ReadOnlySpan<byte> payload,
        out uint baseDataSeq,
        out byte groupK,
        out byte groupM,
        out byte parityIdx,
        out byte flags,
        out ReadOnlySpan<byte> parityBody)
    {
        baseDataSeq = 0;
        groupK = 0;
        groupM = 0;
        parityIdx = 0;
        flags = 0;
        parityBody = default;

        if (payload.Length < FecSubHeaderSize + LengthPrefixSize || payload.Length > ReliableUdpStream.MaxPayloadSize)
            return false;

        baseDataSeq = BinaryPrimitives.ReadUInt32BigEndian(payload[0..4]);
        groupK = payload[4];
        groupM = payload[5];
        parityIdx = payload[6];
        flags = payload[7];

        if (groupK < 1 || groupK > MaxGroupK) return false;
        if (groupM < 1 || groupM > MaxGroupM) return false;
        if (parityIdx >= groupM) return false;

        parityBody = payload.Slice(FecSubHeaderSize);
        return parityBody.Length >= LengthPrefixSize;
    }
}

/// <summary>
/// 發送端系統化 XOR / GF(256) FEC 編碼器：支援群組滿額送出、影格邊界送出與 <= 4ms 逾時強制沖刷。
/// </summary>
internal sealed class WanFecEncoder : IDisposable
{
    private readonly struct BufferedSource
    {
        public uint Seq { get; }
        public byte[] Buffer { get; }
        public int Length { get; }

        public BufferedSource(uint seq, byte[] buffer, int length)
        {
            Seq = seq;
            Buffer = buffer;
            Length = length;
        }
    }

    private readonly object _lock = new();
    private readonly BufferedSource[] _group = new BufferedSource[WanFecEngine.MaxGroupK];
    private readonly byte _laneFlag;
    private int _count;
    private uint _baseSeq;
    private int _groupK;
    private int _groupM;
    private int _maxDataLen;
    private long _groupOpenedTs;
    private bool _disposed;

    public WanFecEncoder(byte laneFlag = WanFecEngine.FlagLaneVideo)
    {
        _laneFlag = laneFlag;
    }

    public bool HasPendingPackets
    {
        get { lock (_lock) return _count > 0; }
    }

    public long GroupOpenedTimestamp
    {
        get { lock (_lock) return _count > 0 ? _groupOpenedTs : 0; }
    }

    public void AddDataPacket(
        uint seq,
        ReadOnlySpan<byte> payload,
        int targetK,
        int targetM,
        List<FecParityPacket> outParities)
    {
        if (payload.Length > WanFecEngine.MaxProtectedPayloadSize)
            throw new ArgumentOutOfRangeException(nameof(payload), $"Payload length {payload.Length} exceeds FEC limit {WanFecEngine.MaxProtectedPayloadSize}.");

        lock (_lock)
        {
            if (_disposed) return;

            if (targetM <= 0 || targetK <= 0)
            {
                if (_count > 0)
                    FlushLocked(outParities);
                return;
            }

            targetK = Math.Clamp(targetK, 1, WanFecEngine.MaxGroupK);
            targetM = Math.Clamp(targetM, 1, WanFecEngine.MaxGroupM);

            if (_count > 0 && seq != unchecked(_baseSeq + (uint)_count))
            {
                FlushLocked(outParities);
            }

            if (_count == 0)
            {
                _baseSeq = seq;
                _groupK = targetK;
                _groupM = targetM;
                _maxDataLen = 0;
                _groupOpenedTs = Stopwatch.GetTimestamp();
            }

            byte[] rented = payload.Length == 0 ? Array.Empty<byte>() : ArrayPool<byte>.Shared.Rent(payload.Length);
            if (payload.Length > 0)
                payload.CopyTo(rented);

            _group[_count++] = new BufferedSource(seq, rented, payload.Length);
            if (payload.Length > _maxDataLen)
                _maxDataLen = payload.Length;

            if (_count >= _groupK)
            {
                FlushLocked(outParities);
            }
        }
    }

    public void Flush(List<FecParityPacket> outParities)
    {
        lock (_lock)
        {
            if (_disposed || _count == 0) return;
            FlushLocked(outParities);
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            ClearGroupLocked();
        }
    }

    private void ClearGroupLocked()
    {
        for (int i = 0; i < _count; i++)
        {
            var b = _group[i].Buffer;
            if (b.Length > 0)
                ArrayPool<byte>.Shared.Return(b);
            _group[i] = default;
        }
        _count = 0;
        _baseSeq = 0;
        _groupK = 0;
        _groupM = 0;
        _maxDataLen = 0;
        _groupOpenedTs = 0;
    }

    private void FlushLocked(List<FecParityPacket> outParities)
    {
        int k = _count;
        if (k <= 0) return;

        // 單封包群組僅需 m=1 即可完整保護且避免多餘頻寬浪費
        int m = k == 1 ? Math.Min(_groupM, 1) : Math.Clamp(_groupM, 1, WanFecEngine.MaxGroupM);
        int vecLen = WanFecEngine.LengthPrefixSize + _maxDataLen;
        int totalPacketPayloadLen = WanFecEngine.FecSubHeaderSize + vecLen;

        Span<byte> lenBytes = stackalloc byte[2];
        for (int p = 0; p < m; p++)
        {
            byte[] parityBuf = ArrayPool<byte>.Shared.Rent(totalPacketPayloadLen);
            Span<byte> fullSpan = parityBuf.AsSpan(0, totalPacketPayloadLen);
            fullSpan.Clear();

            WanFecEngine.WriteFecSubHeader(
                fullSpan.Slice(0, WanFecEngine.FecSubHeaderSize),
                _baseSeq,
                (byte)k,
                (byte)m,
                (byte)p,
                _laneFlag);

            Span<byte> parityVec = fullSpan.Slice(WanFecEngine.FecSubHeaderSize, vecLen);
            for (int c = 0; c < k; c++)
            {
                var src = _group[c];
                byte coeff = p == 0 ? (byte)1 : Gf256.GetCauchyCoeff(p, c);
                BinaryPrimitives.WriteUInt16LittleEndian(lenBytes, (ushort)src.Length);

                if (coeff == 1)
                {
                    parityVec[0] ^= lenBytes[0];
                    parityVec[1] ^= lenBytes[1];
                    if (src.Length > 0)
                        Gf256.XorInto(parityVec.Slice(2, src.Length), src.Buffer.AsSpan(0, src.Length));
                }
                else
                {
                    parityVec[0] ^= Gf256.Mul(coeff, lenBytes[0]);
                    parityVec[1] ^= Gf256.Mul(coeff, lenBytes[1]);
                    if (src.Length > 0)
                        Gf256.MulAddInto(parityVec.Slice(2, src.Length), src.Buffer.AsSpan(0, src.Length), coeff);
                }
            }

            outParities.Add(new FecParityPacket(
                parityBuf,
                totalPacketPayloadLen,
                _baseSeq,
                (byte)k,
                (byte)m,
                (byte)p,
                _laneFlag));
        }

        ClearGroupLocked();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ClearGroupLocked();
        }
    }
}

/// <summary>
/// 接收端系統化 XOR / GF(256) FEC 解碼器：嚴格驗證標頭邊界、支援滑動區塊恢復、
/// 路徑切換自動重置與 FastNACK 暫緩協調。
/// </summary>
internal sealed class WanFecDecoder : IDisposable
{
    private const int MaxActiveBlocks = 32;
    private const int RecentDataCacheSize = 128;

    private sealed class FecBlock : IDisposable
    {
        public uint BaseSeq { get; }
        public byte GroupK { get; }
        public byte GroupM { get; }
        public int VectorLen { get; private set; }
        public long CreatedTs { get; }
        public bool Completed { get; set; }

        public readonly byte[]?[] DataBufs = new byte[]?[WanFecEngine.MaxGroupK];
        public readonly int[] DataLens = new int[WanFecEngine.MaxGroupK];
        public readonly bool[] HasData = new bool[WanFecEngine.MaxGroupK];
        public int DataCount;

        public readonly byte[]?[] ParityBufs = new byte[]?[WanFecEngine.MaxGroupM];
        public readonly bool[] HasParity = new bool[WanFecEngine.MaxGroupM];
        public int ParityCount;

        public FecBlock(uint baseSeq, byte groupK, byte groupM, int vectorLen, long nowTs)
        {
            BaseSeq = baseSeq;
            GroupK = groupK;
            GroupM = groupM;
            VectorLen = vectorLen;
            CreatedTs = nowTs;
        }

        public void SetData(int idx, ReadOnlySpan<byte> payload)
        {
            if (HasData[idx]) return;
            byte[] buf = payload.Length == 0 ? Array.Empty<byte>() : ArrayPool<byte>.Shared.Rent(payload.Length);
            if (payload.Length > 0)
                payload.CopyTo(buf);
            DataBufs[idx] = buf;
            DataLens[idx] = payload.Length;
            HasData[idx] = true;
            DataCount++;
        }

        public void SetParity(int pIdx, ReadOnlySpan<byte> parityBody)
        {
            if (HasParity[pIdx]) return;
            if (parityBody.Length > VectorLen)
                VectorLen = parityBody.Length;

            byte[] buf = ArrayPool<byte>.Shared.Rent(parityBody.Length);
            parityBody.CopyTo(buf);
            ParityBufs[pIdx] = buf;
            HasParity[pIdx] = true;
            ParityCount++;
        }

        public void Dispose()
        {
            for (int i = 0; i < GroupK; i++)
            {
                var b = DataBufs[i];
                DataBufs[i] = null;
                if (b != null && b.Length > 0)
                    ArrayPool<byte>.Shared.Return(b);
            }
            for (int p = 0; p < GroupM; p++)
            {
                var b = ParityBufs[p];
                ParityBufs[p] = null;
                if (b != null && b.Length > 0)
                    ArrayPool<byte>.Shared.Return(b);
            }
        }
    }

    private readonly struct RecentDataSlot
    {
        public readonly uint Seq;
        public readonly byte[]? Buffer;
        public readonly int Length;
        public readonly bool Valid;

        public RecentDataSlot(uint seq, byte[]? buffer, int length, bool valid)
        {
            Seq = seq;
            Buffer = buffer;
            Length = length;
            Valid = valid;
        }
    }

    private readonly object _lock = new();
    private readonly Dictionary<uint, FecBlock> _blocks = new();
    private readonly Queue<uint> _blockOrder = new();
    private readonly RecentDataSlot[] _recentData = new RecentDataSlot[RecentDataCacheSize];
    private int _observedGroupM;
    private int _observedGroupK;
    private long _lastFecActivityTs;
    private bool _disposed;

    public bool HasRecentFecActivity
    {
        get
        {
            lock (_lock)
            {
                if (_observedGroupM <= 0 || _lastFecActivityTs == 0) return false;
                return Stopwatch.GetElapsedTime(_lastFecActivityTs).TotalMilliseconds < 1000.0;
            }
        }
    }

    public int LastObservedGroupM
    {
        get { lock (_lock) return _observedGroupM; }
    }

    public bool ShouldHoldOffNack(uint missingSeq, double srttMs, out long holdoffDeadlineTs)
    {
        lock (_lock)
        {
            holdoffDeadlineTs = 0;
            if (_disposed || _observedGroupM <= 0 || _lastFecActivityTs == 0)
                return false;

            if (Stopwatch.GetElapsedTime(_lastFecActivityTs).TotalMilliseconds >= 1000.0)
                return false;

            foreach (var kv in _blocks)
            {
                var b = kv.Value;
                if (IsInRange(missingSeq, b.BaseSeq, b.GroupK))
                {
                    if (b.Completed) return false;
                    int missingCount = b.GroupK - b.DataCount;
                    // 若已知最後一筆 parity 已到達且缺口仍 > GroupM，無須再等 FEC，立即觸發 FastNACK
                    if (b.HasParity[b.GroupM - 1] && missingCount > b.GroupM)
                        return false;
                    break;
                }
            }

            double holdMs = Math.Clamp(srttMs / 3.0, 4.0, 22.0);
            holdoffDeadlineTs = Stopwatch.GetTimestamp() + (long)(holdMs * (Stopwatch.Frequency / 1000.0));
            return true;
        }
    }

    public void OnDataPacketReceived(uint seq, ReadOnlySpan<byte> payload, List<FecRecoveredPacket>? outRecovered = null)
    {
        if (payload.Length > ReliableUdpStream.MaxPayloadSize) return;

        lock (_lock)
        {
            if (_disposed) return;

            int slotIdx = (int)(seq & (RecentDataCacheSize - 1));
            var old = _recentData[slotIdx];
            if (old.Valid && old.Buffer != null && old.Buffer.Length > 0)
                ArrayPool<byte>.Shared.Return(old.Buffer);

            byte[]? copy = payload.Length == 0 ? Array.Empty<byte>() : ArrayPool<byte>.Shared.Rent(payload.Length);
            if (payload.Length > 0)
                payload.CopyTo(copy);
            _recentData[slotIdx] = new RecentDataSlot(seq, copy, payload.Length, valid: true);

            foreach (var kv in _blocks)
            {
                var b = kv.Value;
                if (!b.Completed && IsInRange(seq, b.BaseSeq, b.GroupK))
                {
                    int idx = (int)unchecked(seq - b.BaseSeq);
                    b.SetData(idx, payload);
                    if (b.DataCount >= b.GroupK)
                    {
                        b.Completed = true;
                    }
                    else if (outRecovered != null && b.ParityCount > 0 && b.DataCount + b.ParityCount >= b.GroupK)
                    {
                        int before = outRecovered.Count;
                        if (TryRecoverBlockLocked(b, outRecovered))
                        {
                            b.Completed = true;
                            for (int r = before; r < outRecovered.Count; r++)
                            {
                                var rec = outRecovered[r];
                                int recSlotIdx = (int)(rec.Seq & (RecentDataCacheSize - 1));
                                var recOld = _recentData[recSlotIdx];
                                if (recOld.Valid && recOld.Buffer != null && recOld.Buffer.Length > 0)
                                    ArrayPool<byte>.Shared.Return(recOld.Buffer);
                                byte[]? recCopy = rec.Length == 0 ? Array.Empty<byte>() : ArrayPool<byte>.Shared.Rent(rec.Length);
                                if (rec.Length > 0)
                                    rec.Span.CopyTo(recCopy);
                                _recentData[recSlotIdx] = new RecentDataSlot(rec.Seq, recCopy, rec.Length, valid: true);
                            }
                        }
                    }
                }
            }
        }
    }

    public bool OnParityPacketReceived(
        ReadOnlySpan<byte> fecPayload,
        List<FecRecoveredPacket> outRecovered,
        out bool unrecoverableBlockDetected,
        out uint unrecoverableBaseSeq,
        out int unrecoverableGroupK)
    {
        unrecoverableBlockDetected = false;
        unrecoverableBaseSeq = 0;
        unrecoverableGroupK = 0;

        if (!WanFecEngine.TryParseFecSubHeader(
                fecPayload,
                out uint baseDataSeq,
                out byte groupK,
                out byte groupM,
                out byte parityIdx,
                out _,
                out ReadOnlySpan<byte> parityBody))
        {
            return false;
        }

        if (parityBody.Length > WanFecEngine.LengthPrefixSize + WanFecEngine.MaxProtectedPayloadSize)
        {
            // Strict upper bound check: parityBody encodes <= MaxPayloadSize packets
            if (parityBody.Length > ReliableUdpStream.MaxPayloadSize)
                return false;
        }

        lock (_lock)
        {
            if (_disposed) return false;

            long nowTs = Stopwatch.GetTimestamp();
            _observedGroupK = groupK;
            _observedGroupM = groupM;
            _lastFecActivityTs = nowTs;

            if (!_blocks.TryGetValue(baseDataSeq, out var block))
            {
                while (_blocks.Count >= MaxActiveBlocks && _blockOrder.TryDequeue(out uint oldestBase))
                {
                    if (_blocks.Remove(oldestBase, out var oldBlock))
                        oldBlock.Dispose();
                }

                block = new FecBlock(baseDataSeq, groupK, groupM, parityBody.Length, nowTs);
                _blocks[baseDataSeq] = block;
                _blockOrder.Enqueue(baseDataSeq);

                for (int i = 0; i < groupK; i++)
                {
                    uint seq = unchecked(baseDataSeq + (uint)i);
                    int slotIdx = (int)(seq & (RecentDataCacheSize - 1));
                    var cached = _recentData[slotIdx];
                    if (cached.Valid && cached.Seq == seq && cached.Buffer != null)
                        block.SetData(i, cached.Buffer.AsSpan(0, cached.Length));
                }
            }
            else
            {
                if (block.GroupK != groupK || block.GroupM != groupM)
                    return false;
                if (block.Completed)
                    return true;
            }

            if (block.VectorLen != parityBody.Length)
            {
                // All parities in the same group have identical VectorLen
                if (block.ParityCount > 0)
                    return false;
            }

            block.SetParity(parityIdx, parityBody);

            if (block.DataCount >= block.GroupK)
            {
                block.Completed = true;
                return true;
            }

            int totalAvailable = block.DataCount + block.ParityCount;
            if (totalAvailable >= block.GroupK)
            {
                if (TryRecoverBlockLocked(block, outRecovered))
                {
                    block.Completed = true;
                    foreach (var rec in outRecovered)
                    {
                        int slotIdx = (int)(rec.Seq & (RecentDataCacheSize - 1));
                        var old = _recentData[slotIdx];
                        if (old.Valid && old.Buffer != null && old.Buffer.Length > 0)
                            ArrayPool<byte>.Shared.Return(old.Buffer);
                        byte[]? cachedCopy = rec.Length == 0 ? Array.Empty<byte>() : ArrayPool<byte>.Shared.Rent(rec.Length);
                        if (rec.Length > 0)
                            rec.Span.CopyTo(cachedCopy);
                        _recentData[slotIdx] = new RecentDataSlot(rec.Seq, cachedCopy, rec.Length, valid: true);
                    }
                    return true;
                }
                return false;
            }

            int missingData = block.GroupK - block.DataCount;
            if (parityIdx == block.GroupM - 1 && missingData > block.GroupM)
            {
                unrecoverableBlockDetected = true;
                unrecoverableBaseSeq = baseDataSeq;
                unrecoverableGroupK = groupK;
            }

            return true;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            ClearLocked();
        }
    }

    private void ClearLocked()
    {
        foreach (var kv in _blocks)
            kv.Value.Dispose();
        _blocks.Clear();
        _blockOrder.Clear();

        for (int i = 0; i < _recentData.Length; i++)
        {
            var slot = _recentData[i];
            if (slot.Valid && slot.Buffer != null && slot.Buffer.Length > 0)
                ArrayPool<byte>.Shared.Return(slot.Buffer);
            _recentData[i] = default;
        }

        _observedGroupM = 0;
        _observedGroupK = 0;
        _lastFecActivityTs = 0;
    }

    private static bool TryRecoverBlockLocked(FecBlock block, List<FecRecoveredPacket> outRecovered)
    {
        int k = block.GroupK;
        int m = block.GroupM;
        int vecLen = block.VectorLen;
        if (vecLen < WanFecEngine.LengthPrefixSize || vecLen > ReliableUdpStream.MaxPayloadSize)
            return false;

        int missingCount = 0;
        Span<int> missingIndices = stackalloc int[WanFecEngine.MaxGroupM];
        for (int i = 0; i < k; i++)
        {
            if (!block.HasData[i])
            {
                if (missingCount >= m) return false;
                missingIndices[missingCount++] = i;
            }
        }

        if (missingCount == 0) return true;

        // Fast path: 1 missing packet and Parity[0] (pure XOR row) is present
        if (missingCount == 1 && block.HasParity[0])
        {
            int miss = missingIndices[0];
            byte[] work = ArrayPool<byte>.Shared.Rent(vecLen);
            try
            {
                Span<byte> workSpan = work.AsSpan(0, vecLen);
                block.ParityBufs[0]!.AsSpan(0, vecLen).CopyTo(workSpan);

                Span<byte> lenBytes = stackalloc byte[2];
                for (int c = 0; c < k; c++)
                {
                    if (c == miss) continue;
                    int dLen = block.DataLens[c];
                    if (dLen < 0 || 2 + dLen > vecLen)
                        return false;
                    BinaryPrimitives.WriteUInt16LittleEndian(lenBytes, (ushort)dLen);
                    workSpan[0] ^= lenBytes[0];
                    workSpan[1] ^= lenBytes[1];
                    if (dLen > 0)
                        Gf256.XorInto(workSpan.Slice(2, dLen), block.DataBufs[c]!.AsSpan(0, dLen));
                }

                int recLen = BinaryPrimitives.ReadUInt16LittleEndian(workSpan.Slice(0, 2));
                if (recLen > ReliableUdpStream.MaxPayloadSize || 2 + recLen > vecLen)
                    return false;

                byte[] recBuf = recLen == 0 ? Array.Empty<byte>() : ArrayPool<byte>.Shared.Rent(recLen);
                if (recLen > 0)
                    workSpan.Slice(2, recLen).CopyTo(recBuf);

                outRecovered.Add(new FecRecoveredPacket(unchecked(block.BaseSeq + (uint)miss), recBuf, recLen));
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(work);
            }
        }

        // General GF(256) MDS recovery for 1..4 losses using available parity rows
        Span<int> parityIndices = stackalloc int[WanFecEngine.MaxGroupM];
        int pFound = 0;
        for (int p = 0; p < m && pFound < missingCount; p++)
        {
            if (block.HasParity[p])
                parityIndices[pFound++] = p;
        }
        if (pFound < missingCount) return false;

        int n = missingCount;
        byte[]?[] eqVecs = new byte[]?[n];
        byte[,] mat = new byte[n, n];

        try
        {
            Span<byte> lenBytes = stackalloc byte[2];
            for (int eq = 0; eq < n; eq++)
            {
                int pIdx = parityIndices[eq];
                byte[] rhs = ArrayPool<byte>.Shared.Rent(vecLen);
                eqVecs[eq] = rhs;
                Span<byte> rhsSpan = rhs.AsSpan(0, vecLen);
                block.ParityBufs[pIdx]!.AsSpan(0, vecLen).CopyTo(rhsSpan);

                for (int c = 0; c < k; c++)
                {
                    if (!block.HasData[c]) continue;
                    byte coeff = pIdx == 0 ? (byte)1 : Gf256.GetCauchyCoeff(pIdx, c);
                    int dLen = block.DataLens[c];
                    if (dLen < 0 || 2 + dLen > vecLen)
                        return false;
                    BinaryPrimitives.WriteUInt16LittleEndian(lenBytes, (ushort)dLen);

                    if (coeff == 1)
                    {
                        rhsSpan[0] ^= lenBytes[0];
                        rhsSpan[1] ^= lenBytes[1];
                        if (dLen > 0)
                            Gf256.XorInto(rhsSpan.Slice(2, dLen), block.DataBufs[c]!.AsSpan(0, dLen));
                    }
                    else
                    {
                        rhsSpan[0] ^= Gf256.Mul(coeff, lenBytes[0]);
                        rhsSpan[1] ^= Gf256.Mul(coeff, lenBytes[1]);
                        if (dLen > 0)
                            Gf256.MulAddInto(rhsSpan.Slice(2, dLen), block.DataBufs[c]!.AsSpan(0, dLen), coeff);
                    }
                }

                for (int col = 0; col < n; col++)
                {
                    int missCol = missingIndices[col];
                    mat[eq, col] = pIdx == 0 ? (byte)1 : Gf256.GetCauchyCoeff(pIdx, missCol);
                }
            }

            // Gaussian elimination over GF(256)
            for (int pivot = 0; pivot < n; pivot++)
            {
                int bestRow = -1;
                for (int r = pivot; r < n; r++)
                {
                    if (mat[r, pivot] != 0)
                    {
                        bestRow = r;
                        break;
                    }
                }
                if (bestRow < 0) return false;

                if (bestRow != pivot)
                {
                    for (int c = pivot; c < n; c++)
                        (mat[pivot, c], mat[bestRow, c]) = (mat[bestRow, c], mat[pivot, c]);
                    (eqVecs[pivot], eqVecs[bestRow]) = (eqVecs[bestRow], eqVecs[pivot]);
                }

                byte invPivot = Gf256.Inv(mat[pivot, pivot]);
                if (invPivot != 1)
                {
                    for (int c = pivot; c < n; c++)
                        mat[pivot, c] = Gf256.Mul(mat[pivot, c], invPivot);
                    ScaleSpanInPlace(eqVecs[pivot]!.AsSpan(0, vecLen), invPivot);
                }

                for (int r = 0; r < n; r++)
                {
                    if (r == pivot) continue;
                    byte factor = mat[r, pivot];
                    if (factor == 0) continue;

                    for (int c = pivot; c < n; c++)
                        mat[r, c] ^= Gf256.Mul(factor, mat[pivot, c]);

                    Gf256.MulAddInto(
                        eqVecs[r]!.AsSpan(0, vecLen),
                        eqVecs[pivot]!.AsSpan(0, vecLen),
                        factor);
                }
            }

            int addedBefore = outRecovered.Count;
            for (int i = 0; i < n; i++)
            {
                Span<byte> solved = eqVecs[i]!.AsSpan(0, vecLen);
                int recLen = BinaryPrimitives.ReadUInt16LittleEndian(solved.Slice(0, 2));
                if (recLen > ReliableUdpStream.MaxPayloadSize || 2 + recLen > vecLen)
                {
                    for (int j = outRecovered.Count - 1; j >= addedBefore; j--)
                    {
                        outRecovered[j].Dispose();
                        outRecovered.RemoveAt(j);
                    }
                    return false;
                }

                byte[] recBuf = recLen == 0 ? Array.Empty<byte>() : ArrayPool<byte>.Shared.Rent(recLen);
                if (recLen > 0)
                    solved.Slice(2, recLen).CopyTo(recBuf);

                outRecovered.Add(new FecRecoveredPacket(unchecked(block.BaseSeq + (uint)missingIndices[i]), recBuf, recLen));
            }

            return true;
        }
        finally
        {
            for (int i = 0; i < n; i++)
            {
                if (eqVecs[i] != null)
                    ArrayPool<byte>.Shared.Return(eqVecs[i]!);
            }
        }
    }

    private static void ScaleSpanInPlace(Span<byte> data, byte factor)
    {
        if (factor == 1) return;
        for (int i = 0; i < data.Length; i++)
            data[i] = Gf256.Mul(data[i], factor);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsInRange(uint seq, uint baseSeq, int count) =>
        unchecked(seq - baseSeq) < (uint)count;

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ClearLocked();
        }
    }
}
