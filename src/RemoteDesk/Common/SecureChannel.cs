using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace RemoteDesk.Common;

internal delegate void AudioDatagramHandler(ReadOnlySpan<byte> payload);

internal interface IAudioDatagramTransport
{
    bool TrySendAudioDatagram(ReadOnlySpan<byte> payload);
    void SetAudioDatagramHandler(AudioDatagramHandler? handler);
}

internal interface IDualLaneTransport
{
    bool IsDualLaneActive { get; }
    void ActivateDualLaneTransport(bool enableSack);
    ValueTask WriteLane0Async(ReadOnlyMemory<byte> buffer, CancellationToken ct = default);
    bool TryWriteLane0Sync(ReadOnlySpan<byte> buffer, int timeoutMs = 500);
    ValueTask<int> ReadLane0Async(Memory<byte> buffer, CancellationToken ct = default);
}

internal struct PooledPacket : IDisposable
{
    private byte[]? _rented;
    public int Length { get; }

    public PooledPacket(byte[]? rented, int length)
    {
        _rented = rented;
        Length = length;
    }

    public ReadOnlyMemory<byte> Memory => (_rented ?? Array.Empty<byte>()).AsMemory(0, _rented != null ? Length : 0);
    public ReadOnlySpan<byte> Span => (_rented ?? Array.Empty<byte>()).AsSpan(0, _rented != null ? Length : 0);

    public void Dispose()
    {
        var buf = _rented;
        _rented = null;
        if (buf != null)
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}

internal static class Crypto
{
    public static byte[] DerivePasswordKey(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);

    public static byte[] PasswordProof(byte[] passwordKey, byte[] transcript) =>
        HMACSHA256.HashData(passwordKey, Concat("RDSK-AUTH-v1"u8.ToArray(), transcript));

    public static string VerificationCode(byte[] transcript)
    {
        var h = SHA256.HashData(Concat(transcript, "RDSK-CODE"u8.ToArray()));
        return (BinaryPrimitives.ReadUInt32LittleEndian(h) % 1_000_000).ToString("D6");
    }

    public static byte[] Concat(params byte[][] parts)
    {
        var r = new byte[parts.Sum(p => p.Length)];
        int o = 0;
        foreach (var p in parts) { Buffer.BlockCopy(p, 0, r, o, p.Length); o += p.Length; }
        return r;
    }
}

/// <summary>以 AES-256-GCM 加密的訊息通道（長度前綴分框），金鑰由 ECDH P-256 交換並以 HKDF 衍生；支援 UDP 雙通道零 HoL 阻塞傳輸。</summary>
internal sealed class SecureChannel : IDisposable
{
    private const int TagSize = 16;
    private const uint DualLaneExtMagic = 0x444C4E32; // "DLN2"

    private readonly Stream _stream;
    private readonly IDualLaneTransport? _dualLaneTransport;
    private readonly bool _dualLaneActive;

    private readonly AesGcm _sendAes;
    private readonly AesGcm _recvAes;
    private ulong _sendCounter;
    private ulong _recvCounter;

    // Lane 0 (控制 / 輸入 / ACK / Ping) 獨立 AES-GCM 狀態與鎖
    private readonly AesGcm? _sendAesLane0;
    private readonly AesGcm? _recvAesLane0;
    private ulong _sendCounterLane0;
    private ulong _recvCounterLane0;
    private readonly SemaphoreSlim _lane0SendLock = new(1, 1);
    private readonly SemaphoreSlim _lane1SendLock = new(1, 1);

    // 獨立低延遲音訊加密通道 (UDP 不重傳 Datagram + 防重放滑動視窗)
    private readonly IAudioDatagramTransport? _audioTransport;
    private readonly AesGcm _sendAesAudio;
    private readonly AesGcm _recvAesAudio;
    private ulong _sendAudioCounter;
    private readonly object _audioSendLock = new();
    private readonly object _audioRecvLock = new();
    private bool _audioReplayInitialized;
    private ulong _audioReplayMaxSeq;
    private ulong _audioReplayMask;
    private AudioDatagramHandler? _audioPacketReceived;
    private long _audioDatagramsDroppedAuthOrReplay;

    // 單通道相容鎖與非自旋高優先權等待閘門
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _lowPriorityLock = new(1, 1);
    private readonly object _priorityGateLock = new();
    private TaskCompletionSource? _priorityDrainedTcs;
    private readonly bool _trackWriteWait;
    private int _priorityWaiters;
    private int _pendingLowPriority;
    private readonly QueueWaitWindowTracker _queueWaitTracker = new();
    private readonly object _lowPriorityAgeLock = new();
    private readonly List<long> _lowPriorityEnqueueTimestamps = new();
    private long _lastWriteDurationUs;
    private readonly object _throughputLock = new();
    private readonly long[] _bucketBytes = new long[8];
    private readonly long[] _bucketSecondTicks = new long[8]; // 250ms tick index
    private readonly byte[] _lenBuf = new byte[4];

    // Dual-lane 背景接收幫浦
    private readonly CancellationTokenSource? _pumpCts;
    private readonly ConcurrentQueue<(byte[] Buffer, int Length)>? _pendingLane0;
    private readonly ConcurrentQueue<(byte[] Buffer, int Length)>? _pendingLane1;
    private readonly SemaphoreSlim? _rxSignal;
    private readonly Task? _lane0PumpTask;
    private readonly Task? _lane1PumpTask;
    private Exception? _rxFault;

    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposeFlag;
    private int _activeOps;
    private bool IsDisposed => Volatile.Read(ref _disposeFlag) != 0;

    private bool TryEnterActiveOp()
    {
        if (IsDisposed) return false;
        Interlocked.Increment(ref _activeOps);
        if (IsDisposed)
        {
            Interlocked.Decrement(ref _activeOps);
            return false;
        }
        return true;
    }

    private void EnterActiveOpOrThrow()
    {
        if (!TryEnterActiveOp())
            throw new ObjectDisposedException(nameof(SecureChannel));
    }

    private void ExitActiveOp()
    {
        Interlocked.Decrement(ref _activeOps);
    }

    public Stream UnderlyingStream => _stream;
    public byte[] Transcript { get; }
    public string VerificationCode => Crypto.VerificationCode(Transcript);
    public bool IsDualLaneActive => _dualLaneActive;
    public ProtocolCapabilities NegotiatedCapabilities { get; }
    public bool SupportsUdpFec => (NegotiatedCapabilities & ProtocolCapabilities.UdpFec) != 0;
    public bool SupportsAdaptiveLossTransport => (NegotiatedCapabilities & ProtocolCapabilities.AdaptiveLossTransport) != 0;
    public bool SupportsFastNackAndFrameBoundary => (NegotiatedCapabilities & ProtocolCapabilities.FastNackAndFrameBoundary) != 0;
    public bool SupportsHybridSharpTiles => (NegotiatedCapabilities & ProtocolCapabilities.HybridSharpTiles) != 0;
    public bool SupportsColorBt709Synced => (NegotiatedCapabilities & ProtocolCapabilities.ColorBt709Synced) != 0;
    public bool SupportsUnreliableAudioDatagram => _audioTransport != null;
    public long AudioDatagramsDroppedAuthOrReplay => Interlocked.Read(ref _audioDatagramsDroppedAuthOrReplay);
    public long BytesSent;
    public long BytesReceived;
    public int PendingLowPriorityCount => Volatile.Read(ref _pendingLowPriority);
    public double OldestPendingLowPriorityAgeMs
    {
        get
        {
            lock (_lowPriorityAgeLock)
            {
                if (_lowPriorityEnqueueTimestamps.Count == 0) return 0.0;
                return Math.Max(0.0, System.Diagnostics.Stopwatch.GetElapsedTime(_lowPriorityEnqueueTimestamps[0]).TotalMilliseconds);
            }
        }
    }
    public int HighPriorityWaiters => Volatile.Read(ref _priorityWaiters);
    public float LastQueueWaitMs => _queueWaitTracker.GetFreshLastMs();
    public float LastWriteDurationMs => (float)(Interlocked.Read(ref _lastWriteDurationUs) / 1000.0);
    public QueueWaitWindowMetrics ConsumeWaitWindowSnapshot() => _queueWaitTracker.ConsumeWindow();

    private void RecordSentBytes(int bytes)
    {
        Interlocked.Add(ref BytesSent, bytes);
        long bucketTick = Environment.TickCount64 / 250;
        int slot = (int)(bucketTick & 7);
        lock (_throughputLock)
        {
            if (_bucketSecondTicks[slot] != bucketTick)
            {
                _bucketSecondTicks[slot] = bucketTick;
                _bucketBytes[slot] = bytes;
            }
            else
            {
                _bucketBytes[slot] += bytes;
            }
        }
    }

    public (float avgMbps, float peakMbps) GetWindowedThroughputMbps(int windowMs = 500)
    {
        long nowTick = Environment.TickCount64 / 250;
        long totalBytes = 0;
        long maxBucketBytes = 0;
        int activeWindowBuckets = Math.Clamp(windowMs / 250, 1, 8);
        lock (_throughputLock)
        {
            for (int i = 0; i < 8; i++)
            {
                if (nowTick - _bucketSecondTicks[i] < activeWindowBuckets && _bucketBytes[i] > 0)
                {
                    totalBytes += _bucketBytes[i];
                    if (_bucketBytes[i] > maxBucketBytes)
                        maxBucketBytes = _bucketBytes[i];
                }
            }
        }

        double windowSec = activeWindowBuckets * 0.25;
        float avgMbps = (float)(totalBytes * 8.0 / windowSec / 1_000_000.0);
        float peakMbps = (float)(maxBucketBytes * 8.0 / 0.25 / 1_000_000.0);
        return (avgMbps, peakMbps);
    }

    private SecureChannel(
        Stream stream,
        byte[] sendKey,
        byte[] recvKey,
        byte[]? sendKeyLane0,
        byte[]? recvKeyLane0,
        byte[] sendKeyAudio,
        byte[] recvKeyAudio,
        byte[] transcript,
        ProtocolCapabilities negotiatedCapabilities)
    {
        _stream = stream;
        _trackWriteWait = stream is not RemoteDesk.Net.ReliableUdpStream;
        NegotiatedCapabilities = negotiatedCapabilities;
        _sendAes = new AesGcm(sendKey, TagSize);
        _recvAes = new AesGcm(recvKey, TagSize);
        _sendAesAudio = new AesGcm(sendKeyAudio, TagSize);
        _recvAesAudio = new AesGcm(recvKeyAudio, TagSize);
        Transcript = transcript;

        if (stream is IAudioDatagramTransport audioTransport)
        {
            _audioTransport = audioTransport;
            _audioTransport.SetAudioDatagramHandler(OnRawAudioDatagramReceived);
        }

        if (sendKeyLane0 != null && recvKeyLane0 != null && stream is IDualLaneTransport dualTransport && dualTransport.IsDualLaneActive)
        {
            _dualLaneTransport = dualTransport;
            _dualLaneActive = true;
            _sendAesLane0 = new AesGcm(sendKeyLane0, TagSize);
            _recvAesLane0 = new AesGcm(recvKeyLane0, TagSize);
            if (stream is RemoteDesk.Net.ReliableUdpStream udpStream)
            {
                udpStream.ConfigureNegotiatedCapabilities(negotiatedCapabilities);
            }
            _pumpCts = new CancellationTokenSource();
            _pendingLane0 = new ConcurrentQueue<(byte[] Buffer, int Length)>();
            _pendingLane1 = new ConcurrentQueue<(byte[] Buffer, int Length)>();
            _rxSignal = new SemaphoreSlim(0);
            _lane0PumpTask = Task.Run(() => PumpLane0ReceiveAsync(_pumpCts.Token));
            _lane1PumpTask = Task.Run(() => PumpLane1ReceiveAsync(_pumpCts.Token));
        }
    }

    // ---------------- 明文分框（僅握手使用） ----------------
    private static async Task WritePlainAsync(Stream s, byte[] data, CancellationToken ct)
    {
        var buf = ArrayPool<byte>.Shared.Rent(4 + data.Length);
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf, data.Length);
            data.CopyTo(buf, 4);
            await s.WriteAsync(buf.AsMemory(0, 4 + data.Length), ct).ConfigureAwait(false);
            await s.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static async Task<byte[]> ReadPlainAsync(Stream s, int maxLen, CancellationToken ct)
    {
        var lenBuf = new byte[4];
        await s.ReadExactlyAsync(lenBuf, ct).ConfigureAwait(false);
        int len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (len <= 0 || len > maxLen) throw new InvalidDataException("握手封包長度錯誤");
        var data = new byte[len];
        await s.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        return data;
    }

    // ---------------- 單通道非自旋高優先權閘門 ----------------
    private void EnterPriorityWaiter()
    {
        lock (_priorityGateLock)
        {
            if (Interlocked.Increment(ref _priorityWaiters) > 0)
            {
                if (_priorityDrainedTcs == null || _priorityDrainedTcs.Task.IsCompleted)
                    _priorityDrainedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    private void ExitPriorityWaiter()
    {
        TaskCompletionSource? toComplete = null;
        lock (_priorityGateLock)
        {
            if (Interlocked.Decrement(ref _priorityWaiters) <= 0)
            {
                toComplete = _priorityDrainedTcs;
                _priorityDrainedTcs = null;
            }
        }
        toComplete?.TrySetResult();
    }

    private Task GetPriorityDrainedTask()
    {
        lock (_priorityGateLock)
        {
            if (Volatile.Read(ref _priorityWaiters) <= 0)
                return Task.CompletedTask;
            if (_priorityDrainedTcs == null || _priorityDrainedTcs.Task.IsCompleted)
                _priorityDrainedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _priorityDrainedTcs.Task;
        }
    }

    public void SetAudioPacketHandler(AudioDatagramHandler? handler)
    {
        Volatile.Write(ref _audioPacketReceived, handler);
    }

    /// <summary>
    /// 發送低延遲加密音訊封包：
    /// - WAN UDP (ReliableUdpStream)：以獨立 AES-256-GCM 金鑰打包為不重傳 Datagram，零 HoL 阻塞且不與視訊/鍵鼠搶鎖。
    /// - LAN TCP：經高優先權加密通道送出。
    /// </summary>
    public async ValueTask<bool> TrySendAudioPacketAsync(ReadOnlyMemory<byte> plain, CancellationToken ct = default)
    {
        if (plain.IsEmpty) return false;

        if (_audioTransport != null)
        {
            if (plain.Length + 8 + TagSize > RemoteDesk.Net.ReliableUdpStream.MaxPayloadSize)
                return false;
            if (!TryEnterActiveOp()) return false;
            try
            {
                int datagramLen = 8 + plain.Length + TagSize;
                byte[] buf = ArrayPool<byte>.Shared.Rent(datagramLen);
                try
                {
                    ulong seq;
                    lock (_audioSendLock)
                    {
                        if (IsDisposed) return false;
                        seq = ++_sendAudioCounter;
                        Span<byte> nonce = stackalloc byte[12];
                        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], seq);
                        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(0, 8), seq);
                        _sendAesAudio.Encrypt(
                            nonce,
                            plain.Span,
                            buf.AsSpan(8, plain.Length),
                            buf.AsSpan(8 + plain.Length, TagSize));
                    }

                    bool sent = _audioTransport.TrySendAudioDatagram(buf.AsSpan(0, datagramLen));
                    if (sent) RecordSentBytes(datagramLen);
                    return sent;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }
            }
            finally
            {
                ExitActiveOp();
            }
        }

        try
        {
            await SendAsync(plain, highPriority: true, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void OnRawAudioDatagramReceived(ReadOnlySpan<byte> datagram)
    {
        if (datagram.Length <= 8 + TagSize || datagram.Length > RemoteDesk.Net.ReliableUdpStream.MaxPayloadSize)
            return;
        if (!TryEnterActiveOp()) return;
        try
        {
            ulong seq = BinaryPrimitives.ReadUInt64LittleEndian(datagram[0..8]);
            if (seq == 0) return;

            int plainLen = datagram.Length - 8 - TagSize;
            Span<byte> plainBuf = stackalloc byte[plainLen];
            Span<byte> nonce = stackalloc byte[12];
            BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], seq);

            lock (_audioRecvLock)
            {
                if (IsDisposed) return;

                if (_audioReplayInitialized)
                {
                    if (seq <= _audioReplayMaxSeq)
                    {
                        ulong diff = _audioReplayMaxSeq - seq;
                        if (diff >= 64 || ((_audioReplayMask >> (int)diff) & 1UL) != 0)
                        {
                            Interlocked.Increment(ref _audioDatagramsDroppedAuthOrReplay);
                            return;
                        }
                    }
                }

                try
                {
                    _recvAesAudio.Decrypt(
                        nonce,
                        datagram.Slice(8, plainLen),
                        datagram.Slice(8 + plainLen, TagSize),
                        plainBuf);
                }
                catch
                {
                    Interlocked.Increment(ref _audioDatagramsDroppedAuthOrReplay);
                    return;
                }

                // 認證通過後才推進防重放視窗
                if (!_audioReplayInitialized)
                {
                    _audioReplayInitialized = true;
                    _audioReplayMaxSeq = seq;
                    _audioReplayMask = 1UL;
                }
                else if (seq > _audioReplayMaxSeq)
                {
                    ulong shift = seq - _audioReplayMaxSeq;
                    _audioReplayMask = shift >= 64 ? 1UL : ((_audioReplayMask << (int)shift) | 1UL);
                    _audioReplayMaxSeq = seq;
                }
                else
                {
                    ulong diff = _audioReplayMaxSeq - seq;
                    _audioReplayMask |= 1UL << (int)diff;
                }
            }

            Interlocked.Add(ref BytesReceived, datagram.Length);
            var handler = Volatile.Read(ref _audioPacketReceived);
            handler?.Invoke(plainBuf);
        }
        finally
        {
            ExitActiveOp();
        }
    }

    // ---------------- 加密訊息 ----------------
    private long TrackLowPriorityEnter()
    {
        long ts = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_lowPriorityAgeLock) _lowPriorityEnqueueTimestamps.Add(ts);
        Interlocked.Increment(ref _pendingLowPriority);
        return ts;
    }

    private void TrackLowPriorityExit(long ts)
    {
        lock (_lowPriorityAgeLock) _lowPriorityEnqueueTimestamps.Remove(ts);
        Interlocked.Decrement(ref _pendingLowPriority);
    }

    public Task SendFrameEpochSkipAsync(uint minValidFrameSeq, uint newKeyframeSeq, CancellationToken ct = default)
    {
        var (owner, len) = MessageCodec.FrameEpochSkipRent(minValidFrameSeq, newKeyframeSeq);
        return SendAsync(owner, len, highPriority: false, ct);
    }

    public async Task SendAsync(ReadOnlyMemory<byte> plain, bool highPriority = false, CancellationToken ct = default)
    {
        // FrameEpochSkip 必須嚴格走 Lane 1 與視訊影格保序，禁止經 Lane 0 超車舊未送出影格
        if (highPriority && plain.Length == 9 && plain.Span[0] == (byte)HostMsg.FrameEpochSkip)
            highPriority = false;

        EnterActiveOpOrThrow();
        try
        {
            using var linkedCts = ct.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token)
                : null;
            CancellationToken opCt = linkedCts?.Token ?? _disposeCts.Token;

            int totalLen = 4 + plain.Length + TagSize;
            byte[] frame = ArrayPool<byte>.Shared.Rent(totalLen);
            try
            {
                BinaryPrimitives.WriteInt32LittleEndian(frame, plain.Length + TagSize);

                if (_dualLaneActive)
                {
                    if (highPriority)
                    {
                        await _lane0SendLock.WaitAsync(opCt).ConfigureAwait(false);
                        try
                        {
                            ObjectDisposedException.ThrowIf(IsDisposed, this);
                            Span<byte> nonce = stackalloc byte[12];
                            BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], _sendCounterLane0++);
                            _sendAesLane0!.Encrypt(nonce, plain.Span, frame.AsSpan(4, plain.Length), frame.AsSpan(4 + plain.Length, TagSize));
                            long writeStart = System.Diagnostics.Stopwatch.GetTimestamp();
                            await _dualLaneTransport!.WriteLane0Async(frame.AsMemory(0, totalLen), opCt).ConfigureAwait(false);
                            long writeUs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(writeStart).TotalMicroseconds;
                            Interlocked.Exchange(ref _lastWriteDurationUs, writeUs);
                            RecordSentBytes(totalLen);
                        }
                        finally { _lane0SendLock.Release(); }
                    }
                    else
                    {
                        long waitId = _queueWaitTracker.BeginWait(out long queueStart);
                        bool waitEnded = false;
                        long ageTs = TrackLowPriorityEnter();
                        try
                        {
                            await _lane1SendLock.WaitAsync(opCt).ConfigureAwait(false);
                            try
                            {
                                if (!_trackWriteWait)
                                {
                                    _queueWaitTracker.EndWait(waitId, queueStart);
                                    waitEnded = true;
                                }

                                ObjectDisposedException.ThrowIf(IsDisposed, this);
                                Span<byte> nonce = stackalloc byte[12];
                                BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], _sendCounter++);
                                _sendAes.Encrypt(nonce, plain.Span, frame.AsSpan(4, plain.Length), frame.AsSpan(4 + plain.Length, TagSize));
                                long writeStart = System.Diagnostics.Stopwatch.GetTimestamp();
                                await _stream.WriteAsync(frame.AsMemory(0, totalLen), opCt).ConfigureAwait(false);
                                long writeUs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(writeStart).TotalMicroseconds;
                                Interlocked.Exchange(ref _lastWriteDurationUs, writeUs);
                                RecordSentBytes(totalLen);

                                if (_trackWriteWait)
                                {
                                    _queueWaitTracker.EndWait(waitId, queueStart);
                                    waitEnded = true;
                                }
                            }
                            finally { _lane1SendLock.Release(); }
                        }
                        finally
                        {
                            if (!waitEnded) _queueWaitTracker.CancelWait(waitId);
                            TrackLowPriorityExit(ageTs);
                        }
                    }
                    return;
                }

                if (highPriority)
                {
                    EnterPriorityWaiter();
                    try
                    {
                        await _writeLock.WaitAsync(opCt).ConfigureAwait(false);
                    }
                    finally
                    {
                        ExitPriorityWaiter();
                    }

                    try
                    {
                        ObjectDisposedException.ThrowIf(IsDisposed, this);
                        Span<byte> nonce = stackalloc byte[12];
                        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], _sendCounter++);
                        _sendAes.Encrypt(nonce, plain.Span, frame.AsSpan(4, plain.Length), frame.AsSpan(4 + plain.Length, TagSize));
                        long writeStart = System.Diagnostics.Stopwatch.GetTimestamp();
                        await _stream.WriteAsync(frame.AsMemory(0, totalLen), opCt).ConfigureAwait(false);
                        long writeUs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(writeStart).TotalMicroseconds;
                        Interlocked.Exchange(ref _lastWriteDurationUs, writeUs);
                        RecordSentBytes(totalLen);
                    }
                    finally { _writeLock.Release(); }
                }
                else
                {
                    long waitId = _queueWaitTracker.BeginWait(out long queueStart);
                    bool waitEnded = false;
                    long ageTs = TrackLowPriorityEnter();
                    try
                    {
                        await _lowPriorityLock.WaitAsync(opCt).ConfigureAwait(false);
                        try
                        {
                            while (Volatile.Read(ref _priorityWaiters) > 0)
                            {
                                await GetPriorityDrainedTask().WaitAsync(opCt).ConfigureAwait(false);
                            }

                            await _writeLock.WaitAsync(opCt).ConfigureAwait(false);
                            try
                            {
                                if (!_trackWriteWait)
                                {
                                    _queueWaitTracker.EndWait(waitId, queueStart);
                                    waitEnded = true;
                                }

                                ObjectDisposedException.ThrowIf(IsDisposed, this);
                                Span<byte> nonce = stackalloc byte[12];
                                BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], _sendCounter++);
                                _sendAes.Encrypt(nonce, plain.Span, frame.AsSpan(4, plain.Length), frame.AsSpan(4 + plain.Length, TagSize));
                                long writeStart = System.Diagnostics.Stopwatch.GetTimestamp();
                                await _stream.WriteAsync(frame.AsMemory(0, totalLen), opCt).ConfigureAwait(false);
                                long writeUs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(writeStart).TotalMicroseconds;
                                Interlocked.Exchange(ref _lastWriteDurationUs, writeUs);
                                RecordSentBytes(totalLen);

                                if (_trackWriteWait)
                                {
                                    _queueWaitTracker.EndWait(waitId, queueStart);
                                    waitEnded = true;
                                }
                            }
                            finally { _writeLock.Release(); }
                        }
                        finally { _lowPriorityLock.Release(); }
                    }
                    finally
                    {
                        if (!waitEnded) _queueWaitTracker.CancelWait(waitId);
                        TrackLowPriorityExit(ageTs);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(frame);
            }
        }
        finally
        {
            ExitActiveOp();
        }
    }

    public Task SendAsync(ReadOnlyMemory<byte> plain, CancellationToken ct) =>
        SendAsync(plain, highPriority: false, ct);

    /// <summary>零額外配置發送 [msgType | payload]，直接將 msgType 與 payload 組合加密寫入通道。</summary>
    public async Task SendAsync(byte msgType, ReadOnlyMemory<byte> payload, bool highPriority = false, CancellationToken ct = default)
    {
        int plainLen = 1 + payload.Length;
        byte[] tmp = ArrayPool<byte>.Shared.Rent(plainLen);
        try
        {
            tmp[0] = msgType;
            if (!payload.IsEmpty)
                payload.Span.CopyTo(tmp.AsSpan(1));
            await SendAsync(tmp.AsMemory(0, plainLen), highPriority, ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(tmp);
        }
    }

    /// <summary>發送由 ArrayPool 擁有的緩衝區，並於完成（或異常）後自動歸還 plainOwner。</summary>
    public async Task SendAsync(IMemoryOwner<byte> plainOwner, int plainLength, bool highPriority = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plainOwner);
        try
        {
            await SendAsync(plainOwner.Memory.Slice(0, plainLength), highPriority, ct).ConfigureAwait(false);
        }
        finally
        {
            plainOwner.Dispose();
        }
    }

    public async Task<bool> TrySendAsync(IMemoryOwner<byte> plainOwner, int plainLength, bool highPriority = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plainOwner);
        try
        {
            await SendAsync(plainOwner.Memory.Slice(0, plainLength), highPriority, ct).ConfigureAwait(false);
            return true;
        }
        catch { return false; }
        finally
        {
            plainOwner.Dispose();
        }
    }

    /// <summary>傳送訊息，忽略連線已中斷的例外（用於非關鍵通知）。</summary>
    public async Task<bool> TrySendAsync(ReadOnlyMemory<byte> plain, bool highPriority = false, CancellationToken ct = default)
    {
        try { await SendAsync(plain, highPriority, ct).ConfigureAwait(false); return true; }
        catch { return false; }
    }

    public Task<bool> TrySendAsync(ReadOnlyMemory<byte> plain, CancellationToken ct) =>
        TrySendAsync(plain, highPriority: false, ct);

    /// <summary>同步發送訊息並立即 Flush（用於連線關閉前的關鍵 Disconnect 封包，防止非同步未完成即被釋放）。</summary>
    public bool SendSync(ReadOnlyMemory<byte> plain, int timeoutMs = 500)
    {
        if (!TryEnterActiveOp()) return false;
        try
        {
            int totalLen = 4 + plain.Length + TagSize;
            byte[] frame = ArrayPool<byte>.Shared.Rent(totalLen);
            try
            {
                BinaryPrimitives.WriteInt32LittleEndian(frame, plain.Length + TagSize);

                if (_dualLaneActive)
                {
                    try
                    {
                        if (!_lane0SendLock.Wait(timeoutMs, _disposeCts.Token)) return false;
                    }
                    catch (OperationCanceledException) { return false; }

                    try
                    {
                        if (IsDisposed) return false;
                        Span<byte> nonce = stackalloc byte[12];
                        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], _sendCounterLane0++);
                        _sendAesLane0!.Encrypt(nonce, plain.Span, frame.AsSpan(4, plain.Length), frame.AsSpan(4 + plain.Length, TagSize));
                        if (!_dualLaneTransport!.TryWriteLane0Sync(frame.AsSpan(0, totalLen), timeoutMs))
                            return false;
                        RecordSentBytes(totalLen);
                        return true;
                    }
                    catch { return false; }
                    finally { _lane0SendLock.Release(); }
                }

                try
                {
                    if (!_writeLock.Wait(timeoutMs, _disposeCts.Token)) return false;
                }
                catch (OperationCanceledException) { return false; }

                try
                {
                    if (IsDisposed) return false;
                    Span<byte> nonce = stackalloc byte[12];
                    BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], _sendCounter++);
                    _sendAes.Encrypt(nonce, plain.Span, frame.AsSpan(4, plain.Length), frame.AsSpan(4 + plain.Length, TagSize));
                    _stream.Write(frame.AsSpan(0, totalLen));
                    _stream.Flush();
                    RecordSentBytes(totalLen);
                    return true;
                }
                catch { return false; }
                finally { _writeLock.Release(); }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(frame);
            }
        }
        finally
        {
            ExitActiveOp();
        }
    }

    /// <summary>即時檢查通道是否有效。</summary>
    public bool IsConnected
    {
        get
        {
            if (IsDisposed) return false;
            try
            {
                if (_stream is NetworkStream ns)
                {
                    var s = ns.Socket;
                    if (s == null || !s.Connected) return false;
                }
                return true;
            }
            catch { return false; }
        }
    }

    private static async Task ReadExactlyLane0Async(IDualLaneTransport transport, Memory<byte> dest, CancellationToken ct)
    {
        int offset = 0;
        while (offset < dest.Length)
        {
            int n = await transport.ReadLane0Async(dest.Slice(offset), ct).ConfigureAwait(false);
            if (n <= 0) throw new EndOfStreamException("Lane 0 已關閉");
            offset += n;
        }
    }

    private async Task PumpLane0ReceiveAsync(CancellationToken ct)
    {
        byte[] lenBuf = new byte[4];
        try
        {
            while (!ct.IsCancellationRequested && !IsDisposed)
            {
                await ReadExactlyLane0Async(_dualLaneTransport!, lenBuf, ct).ConfigureAwait(false);
                int len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                if (len < TagSize || len > Protocol.MaxMessageSize)
                    throw new InvalidDataException($"訊息長度錯誤: {len}");
                byte[] cipherBuf = ArrayPool<byte>.Shared.Rent(len);
                try
                {
                    await ReadExactlyLane0Async(_dualLaneTransport!, cipherBuf.AsMemory(0, len), ct).ConfigureAwait(false);
                    _pendingLane0!.Enqueue((cipherBuf, len));
                    _rxSignal!.Release();
                }
                catch
                {
                    ArrayPool<byte>.Shared.Return(cipherBuf);
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || IsDisposed) { }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref _rxFault, ex, null);
            try { _rxSignal?.Release(); } catch { }
        }
    }

    private async Task PumpLane1ReceiveAsync(CancellationToken ct)
    {
        byte[] lenBuf = new byte[4];
        try
        {
            while (!ct.IsCancellationRequested && !IsDisposed)
            {
                await _stream.ReadExactlyAsync(lenBuf, ct).ConfigureAwait(false);
                int len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                if (len < TagSize || len > Protocol.MaxMessageSize)
                    throw new InvalidDataException($"訊息長度錯誤: {len}");
                byte[] cipherBuf = ArrayPool<byte>.Shared.Rent(len);
                try
                {
                    await _stream.ReadExactlyAsync(cipherBuf.AsMemory(0, len), ct).ConfigureAwait(false);
                    _pendingLane1!.Enqueue((cipherBuf, len));
                    _rxSignal!.Release();
                }
                catch
                {
                    ArrayPool<byte>.Shared.Return(cipherBuf);
                    throw;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || IsDisposed) { }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref _rxFault, ex, null);
            try { _rxSignal?.Release(); } catch { }
        }
    }

    /// <summary>接收一則訊息（零 LOH 配置，呼叫端必須 Dispose）；只能由單一執行緒呼叫。</summary>
    internal async ValueTask<PooledPacket> ReceivePooledAsync(CancellationToken ct = default)
    {
        EnterActiveOpOrThrow();
        try
        {
            if (_dualLaneActive)
            {
                using var rxWaitCts = ct.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct, _pumpCts!.Token)
                    : null;
                var rxWaitToken = rxWaitCts?.Token ?? _pumpCts!.Token;
                await _rxSignal!.WaitAsync(rxWaitToken).ConfigureAwait(false);
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                if (_pendingLane0!.TryDequeue(out var item0))
                {
                    try
                    {
                        int plainLen = item0.Length - TagSize;
                        byte[] plainBuf = ArrayPool<byte>.Shared.Rent(plainLen);
                        try
                        {
                            Span<byte> nonce = stackalloc byte[12];
                            BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], _recvCounterLane0++);
                            _recvAesLane0!.Decrypt(nonce, item0.Buffer.AsSpan(0, plainLen), item0.Buffer.AsSpan(plainLen, TagSize), plainBuf.AsSpan(0, plainLen));
                            Interlocked.Add(ref BytesReceived, item0.Length + 4);
                            return new PooledPacket(plainBuf, plainLen);
                        }
                        catch
                        {
                            ArrayPool<byte>.Shared.Return(plainBuf);
                            throw;
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(item0.Buffer);
                    }
                }

                if (_pendingLane1!.TryDequeue(out var item1))
                {
                    try
                    {
                        int plainLen = item1.Length - TagSize;
                        byte[] plainBuf = ArrayPool<byte>.Shared.Rent(plainLen);
                        try
                        {
                            Span<byte> nonce = stackalloc byte[12];
                            BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], _recvCounter++);
                            _recvAes.Decrypt(nonce, item1.Buffer.AsSpan(0, plainLen), item1.Buffer.AsSpan(plainLen, TagSize), plainBuf.AsSpan(0, plainLen));
                            Interlocked.Add(ref BytesReceived, item1.Length + 4);
                            return new PooledPacket(plainBuf, plainLen);
                        }
                        catch
                        {
                            ArrayPool<byte>.Shared.Return(plainBuf);
                            throw;
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(item1.Buffer);
                    }
                }

                try { _rxSignal.Release(); } catch { }
                var fault = Volatile.Read(ref _rxFault);
                if (fault != null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fault).Throw();
                throw new EndOfStreamException("通道已關閉");
            }

            using var readLinkedCts = ct.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token)
                : null;
            CancellationToken readCt = readLinkedCts?.Token ?? _disposeCts.Token;

            await _stream.ReadExactlyAsync(_lenBuf, readCt).ConfigureAwait(false);
            int len = BinaryPrimitives.ReadInt32LittleEndian(_lenBuf);
            if (len < TagSize || len > Protocol.MaxMessageSize) throw new InvalidDataException($"訊息長度錯誤: {len}");
            byte[] cipher = ArrayPool<byte>.Shared.Rent(len);
            try
            {
                await _stream.ReadExactlyAsync(cipher.AsMemory(0, len), readCt).ConfigureAwait(false);
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                int plainLen = len - TagSize;
                byte[] plainBuf = ArrayPool<byte>.Shared.Rent(plainLen);
                try
                {
                    Span<byte> nonce = stackalloc byte[12];
                    BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], _recvCounter++);
                    _recvAes.Decrypt(nonce, cipher.AsSpan(0, plainLen), cipher.AsSpan(plainLen, TagSize), plainBuf.AsSpan(0, plainLen));
                    Interlocked.Add(ref BytesReceived, len + 4);
                    return new PooledPacket(plainBuf, plainLen);
                }
                catch
                {
                    ArrayPool<byte>.Shared.Return(plainBuf);
                    throw;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(cipher);
            }
        }
        finally
        {
            ExitActiveOp();
        }
    }

    /// <summary>接收一則訊息；只能由單一執行緒呼叫。</summary>
    public async Task<byte[]> ReceiveAsync(CancellationToken ct = default)
    {
        using var pkt = await ReceivePooledAsync(ct).ConfigureAwait(false);
        return pkt.Length == 0 ? Array.Empty<byte>() : pkt.Span.ToArray();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeFlag, 1) != 0) return;

        try { _audioTransport?.SetAudioDatagramHandler(null); } catch { }
        try { _disposeCts.Cancel(); } catch { }
        try { _pumpCts?.Cancel(); } catch { }
        try { _stream.Dispose(); } catch { }

        if (_lane0PumpTask != null || _lane1PumpTask != null)
        {
            try
            {
                var pumps = (_lane0PumpTask != null && _lane1PumpTask != null)
                    ? new[] { _lane0PumpTask, _lane1PumpTask }
                    : new[] { (_lane0PumpTask ?? _lane1PumpTask)! };
                Task.WaitAll(pumps, 300);
            }
            catch { }
        }

        TaskCompletionSource? gateTcs;
        lock (_priorityGateLock)
        {
            gateTcs = _priorityDrainedTcs;
            _priorityDrainedTcs = null;
        }
        gateTcs?.TrySetCanceled();

        if (Volatile.Read(ref _activeOps) > 0)
        {
            var sw = new SpinWait();
            long deadlineTicks = Environment.TickCount64 + 500;
            while (Volatile.Read(ref _activeOps) > 0 && Environment.TickCount64 < deadlineTicks)
            {
                if (sw.NextSpinWillYield)
                    Thread.Sleep(1);
                else
                    sw.SpinOnce();
            }
        }

        if (_pendingLane0 != null)
        {
            while (_pendingLane0.TryDequeue(out var item))
                ArrayPool<byte>.Shared.Return(item.Buffer);
        }
        if (_pendingLane1 != null)
        {
            while (_pendingLane1.TryDequeue(out var item))
                ArrayPool<byte>.Shared.Return(item.Buffer);
        }

        if (Volatile.Read(ref _activeOps) == 0)
        {
            try { _pumpCts?.Dispose(); } catch { }
            try { _disposeCts.Dispose(); } catch { }
            _sendAes.Dispose();
            _recvAes.Dispose();
            _sendAesLane0?.Dispose();
            _recvAesLane0?.Dispose();
            _sendAesAudio.Dispose();
            _recvAesAudio.Dispose();
        }
    }

    // ---------------- 握手 ----------------

    private static (byte[] c2s, byte[] s2c) DeriveKeys(byte[] secret, byte[] transcript)
    {
        var c2s = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, transcript, "RDSK c2s"u8.ToArray());
        var s2c = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, transcript, "RDSK s2c"u8.ToArray());
        return (c2s, s2c);
    }

    private static (byte[] c2sCtrl, byte[] s2cCtrl) DeriveLane0Keys(byte[] secret, byte[] transcript)
    {
        var c2sCtrl = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, transcript, "RDSK c2s ctrl"u8.ToArray());
        var s2cCtrl = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, transcript, "RDSK s2c ctrl"u8.ToArray());
        return (c2sCtrl, s2cCtrl);
    }

    private static (byte[] c2sAudio, byte[] s2cAudio) DeriveAudioKeys(byte[] secret, byte[] transcript)
    {
        var c2sAudio = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, transcript, "RDSK c2s audio"u8.ToArray());
        var s2cAudio = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, transcript, "RDSK s2c audio"u8.ToArray());
        return (c2sAudio, s2cAudio);
    }

    private static byte[] Agree(ECDiffieHellman me, byte[] peerSpki)
    {
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(peerSpki, out _);
        return me.DeriveRawSecretAgreement(peer.PublicKey);
    }

    /// <summary>檢視端：送出 ClientHello，取得 ServerHello 並建立加密通道（尚未驗證身分）。</summary>
    public static async Task<(SecureChannel channel, ServerHello hello)> ClientHandshakeAsync(
        Stream stream,
        string viewerId,
        string viewerName,
        CancellationToken ct,
        ProtocolCapabilities capabilities = ProtocolCapabilities.FrameSeqAck)
    {
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        bool offerDualLane = stream is IDualLaneTransport || capabilities.HasFlag(ProtocolCapabilities.DualLaneControl);
        var helloWriter = PacketWriter.Raw(256).Raw(Protocol.Magic).U16(Protocol.Version)
            .Str(viewerId).Str(viewerName).Bytes(ecdh.ExportSubjectPublicKeyInfo());
        if (capabilities != ProtocolCapabilities.None || offerDualLane)
            helloWriter.U32((uint)capabilities);
        if (offerDualLane)
            helloWriter.U32(DualLaneExtMagic);
        var clientHello = helloWriter.ToArray();
        await WritePlainAsync(stream, clientHello, ct).ConfigureAwait(false);

        var serverHelloBytes = await ReadPlainAsync(stream, 8192, ct).ConfigureAwait(false);
        var hello = ServerHello.Parse(serverHelloBytes, out var serverPub, out bool serverAcceptedDualLane);
        var transcript = SHA256.HashData(Crypto.Concat(clientHello, serverHelloBytes));
        var secret = Agree(ecdh, serverPub);
        var (c2s, s2c) = DeriveKeys(secret, transcript);
        var (c2sAudio, s2cAudio) = DeriveAudioKeys(secret, transcript);

        bool dualLaneActive = offerDualLane && serverAcceptedDualLane && stream is IDualLaneTransport;
        byte[]? c2sCtrl = null;
        byte[]? s2cCtrl = null;
        if (dualLaneActive)
        {
            (c2sCtrl, s2cCtrl) = DeriveLane0Keys(secret, transcript);
            ((IDualLaneTransport)stream).ActivateDualLaneTransport(enableSack: true);
        }

        ProtocolCapabilities negotiated = capabilities & hello.Capabilities;
        return (new SecureChannel(stream, c2s, s2c, c2sCtrl, s2cCtrl, c2sAudio, s2cAudio, transcript, negotiated), hello);
    }

    /// <summary>主機：讀取 ClientHello，回覆 ServerHello 並建立加密通道。</summary>
    public static async Task<(SecureChannel channel, ClientHello hello)> ServerHandshakeAsync(
        Stream stream, Func<ClientHello, ServerHello> makeHello, CancellationToken ct)
    {
        var clientHelloBytes = await ReadPlainAsync(stream, 8192, ct).ConfigureAwait(false);
        var r = new PacketReader(clientHelloBytes);
        if (!r.Raw(4).SequenceEqual(Protocol.Magic)) throw new InvalidDataException("非 RemoteDesk 連線");
        var ver = r.U16();
        if (ver != Protocol.Version) throw new InvalidDataException($"不支援的 RemoteDesk 協定版本: {ver}");
        var viewerId = r.Str();
        var viewerName = r.Str();
        var clientPub = r.Bytes().ToArray();
        if (r.Remaining is > 0 and < 4) throw new InvalidDataException("ClientHello 擴充欄位截斷");
        var clientCaps = r.Remaining >= 4 ? (ProtocolCapabilities)r.U32() : ProtocolCapabilities.None;
        if (r.Remaining is > 0 and < 4) throw new InvalidDataException("ClientHello DualLane 擴充欄位截斷");
        bool clientOfferedDualLane = (r.Remaining >= 4 && r.U32() == DualLaneExtMagic) || clientCaps.HasFlag(ProtocolCapabilities.DualLaneControl);
        if (r.Remaining is > 0 and < 4) throw new InvalidDataException("ClientHello 包含截斷的尾部資料");
        var ch = new ClientHello(ver, viewerId, viewerName, clientCaps);

        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var sh = makeHello(ch);
        bool dualLaneActive = clientOfferedDualLane && stream is IDualLaneTransport;
        var serverHelloBytes = sh.Serialize(ecdh.ExportSubjectPublicKeyInfo(), includeDualLaneExt: dualLaneActive);
        await WritePlainAsync(stream, serverHelloBytes, ct).ConfigureAwait(false);
        var transcript = SHA256.HashData(Crypto.Concat(clientHelloBytes, serverHelloBytes));
        var secret = Agree(ecdh, clientPub);
        var (c2s, s2c) = DeriveKeys(secret, transcript);
        var (c2sAudio, s2cAudio) = DeriveAudioKeys(secret, transcript);

        byte[]? c2sCtrl = null;
        byte[]? s2cCtrl = null;
        if (dualLaneActive)
        {
            (c2sCtrl, s2cCtrl) = DeriveLane0Keys(secret, transcript);
            ((IDualLaneTransport)stream).ActivateDualLaneTransport(enableSack: true);
        }

        ProtocolCapabilities negotiated = sh.Capabilities & ch.Capabilities;
        return (new SecureChannel(stream, s2c, c2s, s2cCtrl, c2sCtrl, s2cAudio, c2sAudio, transcript, negotiated), ch);
    }

    public static void TuneSocket(Socket s)
    {
        s.NoDelay = true;
        s.SendBufferSize = 256 * 1024; // 調整為 256 KB (杜絕 TCP 4MB 緩衝膨脹延遲 3 秒)
        s.ReceiveBufferSize = 1024 * 1024;
        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        try
        {
            s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
            s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 3);
            s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 5);
        }
        catch { }
    }
}

internal sealed record ClientHello(
    ushort Version,
    string ViewerId,
    string ViewerName,
    ProtocolCapabilities Capabilities = ProtocolCapabilities.None);

internal enum AuthMethod : byte { Password = 1, RequestAccess = 2, DeviceIdentity = 3 }

internal sealed record ServerHello(
    ushort Version, string HostId, string HostName, byte[] Salt, int Iterations,
    bool HasPassword, bool AllowInteractive, bool Busy,
    ProtocolCapabilities Capabilities = ProtocolCapabilities.None)
{
    private const uint DualLaneExtMagic = 0x444C4E32; // "DLN2"

    public byte[] Serialize(byte[] pub) => Serialize(pub, includeDualLaneExt: false);

    internal byte[] Serialize(byte[] pub, bool includeDualLaneExt)
    {
        var w = PacketWriter.Raw(256).Raw(Protocol.Magic).U16(Version).Str(HostId).Str(HostName).Bytes(pub)
            .Bytes(Salt).I32(Iterations).Bool(HasPassword).Bool(AllowInteractive).Bool(Busy);
        if (Capabilities != ProtocolCapabilities.None || includeDualLaneExt)
            w.U32((uint)Capabilities);
        if (includeDualLaneExt)
            w.U32(DualLaneExtMagic);
        return w.ToArray();
    }

    public static ServerHello Parse(byte[] data, out byte[] pub) => Parse(data, out pub, out _);

    internal static ServerHello Parse(byte[] data, out byte[] pub, out bool dualLaneExt)
    {
        var r = new PacketReader(data);
        if (!r.Raw(4).SequenceEqual(Protocol.Magic)) throw new InvalidDataException("對方不是 RemoteDesk 主機");
        var ver = r.U16();
        if (ver != Protocol.Version) throw new InvalidDataException($"主機 RemoteDesk 協定版本不相容: {ver}");
        var id = r.Str();
        var name = r.Str();
        pub = r.Bytes().ToArray();
        var salt = r.Bytes().ToArray();
        int iterations = r.I32();
        bool hasPassword = r.Bool();
        bool allowInteractive = r.Bool();
        bool busy = r.Bool();
        if (r.Remaining is > 0 and < 4) throw new InvalidDataException("ServerHello 擴充欄位截斷");
        var capabilities = r.Remaining >= 4 ? (ProtocolCapabilities)r.U32() : ProtocolCapabilities.None;
        if (r.Remaining is > 0 and < 4) throw new InvalidDataException("ServerHello DualLane 擴充欄位截斷");
        dualLaneExt = r.Remaining >= 4 && r.U32() == DualLaneExtMagic;
        if (r.Remaining is > 0 and < 4) throw new InvalidDataException("ServerHello 包含截斷的尾部資料");
        return new ServerHello(ver, id, name, salt, iterations, hasPassword, allowInteractive, busy, capabilities);
    }
}
