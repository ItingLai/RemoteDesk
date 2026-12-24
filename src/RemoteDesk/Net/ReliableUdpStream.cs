using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using RemoteDesk.Common;

namespace RemoteDesk.Net;

/// <summary>
/// 基於 UDP 的可靠串流傳輸層 (Dual-Lane + 64-bit SACK ARQ Reliable UDP Stream)。
/// - Lane 0 (TypeControlData 0x06 / TypeControlAck 0x07)：高優先控制/輸入/ACK/Ping 通道，繞過視訊步調與視窗立即傳送，嚴格 FIFO。
/// - Lane 1 (TypeData 0x01 / TypeAck 0x02)：視訊資料通道，具備 64-bit SACK、BDP 動態視窗 (256..1024)、高精度步調與自適應降載。
/// - 保留 byte[5] 嚴格作為 PathTag 實現 PathEpoch 舊路徑隔離。
/// </summary>
internal sealed class ReliableUdpStream : Stream, IDualLaneTransport, IAudioDatagramTransport
{
    public const uint Magic = 0x5244534B; // ASCII "RDSK"
    public const int MaxPayloadSize = 1200; // < MTU 1400/1500，防止 IP 分片遺失
    public const int HeaderSize = 16;
    public const int MaxWindowSize = 256; // 初始視窗上限 (依 BDP 動態調整於 [256..768])
    private const int MaxDynamicWindowSize = 768;
    private const int VideoRingCapacity = 4096;
    private const int ControlRingCapacity = 1024;

    private const int PacingBurstBytes = 16_384;
    private const double HealthyPaceBytesPerSec = 8_000_000;
    private const double MaxAdaptiveHealthyPaceBytesPerSec = 125_000_000;
    private const double MaxHealthyBurstBytes = 98_304.0;
    private const double LossyPaceBytesPerSec = 4_500_000;
    private const double MinAdaptiveLossyPaceBytesPerSec = 500_000;
    private const int MaxSackFastRetransmitsPerPacket = 4;

    public const byte TypeData = 0x01;
    public const byte TypeAck = 0x02;
    public const byte TypePing = 0x03;
    public const byte TypePong = 0x04;
    public const byte TypeClose = 0x05;
    public const byte TypeControlData = 0x06;
    public const byte TypeControlAck = 0x07;
    public const byte TypeAudioDatagram = 0x08;
    public const byte TypeFecParity = 0x09;
    public const byte TypeFastNack = 0x0A;

    private AudioDatagramHandler? _audioDatagramHandler;
    private uint _nextAudioDatagramSeq;
    private long _audioDatagramsSent;
    private long _audioDatagramsReceived;

    // 協商能力旗標（未協商時保持 false，完整維持舊版相容行為）
    private bool _supportsUdpFec;
    private bool _supportsAdaptiveLossTransport;
    private bool _supportsFastNackAndFrameBoundary;

    private readonly WanCongestionController _congestionController = new();
    private readonly WanFecEncoder _fecEncoder = new(WanFecEngine.FlagLaneVideo);
    private readonly WanFecDecoder _fecDecoder = new();
    private uint _nextFecParitySeq = 1;
    private long _fecParityPacketsSent;
    private long _fecParityPacketsReceived;
    private long _fecPacketsRecovered;
    private long _fastNacksSent;
    private long _fastNacksReceived;

    private readonly ConcurrentQueue<SentPacketInfo> _fecParityQueue = new();
    private int _fecParityQueueCount;
    private readonly AutoResetEvent _pacerWakeEvent = new(false);
    private readonly WaitHandle[] _pacerWaitHandles;
    private uint _lastVideoSeqPaced;

    // 接收端 FEC Holdoff / FastNACK 防重傳風暴狀態
    private readonly object _nackLock = new();
    private readonly Dictionary<uint, long> _pendingNackHoldoffs = new();
    private readonly Dictionary<uint, long> _fastNackSentTs = new();

    private Socket _socket;
    private bool _ownsSocket;
    private EndPoint _remoteEndPoint;
    private IceStreamPostPunchContext? _postPunchContext;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _pathControlLock = new(1, 1);
    private readonly object _recvCoordLock = new();
    private CancellationTokenSource _recvEpochCts;
    private bool _recvPauseRequested;
    private TaskCompletionSource _recvEnteredPauseTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _recvResumeTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private uint _pathEpoch;
    private long _rejectedStalePathPackets;
    private int _consecutiveSendSocketErrors;
    private int _consecutiveRecvSocketErrors;
    private int _lastSocketErrorCode;
    private bool _fatalSocketErrorOccurred;
    private bool _remoteCloseReceived;
    private long _lastSuccessfulSendTicks = DateTime.UtcNow.Ticks;
    private long _lastSuccessfulRecvTicks = DateTime.UtcNow.Ticks;
    private long _lastPeerContactTs = Stopwatch.GetTimestamp();
    private long _lastSendTimeTs = Stopwatch.GetTimestamp();
    private long _lastHeartbeatSentTicks;
    private long _lastHeartbeatAckTicks;
    private double _lastHeartbeatRttMs;
    private uint _nextHeartbeatProbeSeq;
    private uint _pendingHeartbeatProbeSeq;
    private long _pendingHeartbeatSentTs;
    private TaskCompletionSource<double?>? _pendingHeartbeatTcs;
    private readonly object _heartbeatLock = new();

    private bool _dualLaneActive;
    private bool _sackEnabled = true;

    // 雙通道獨立狀態：Lane 1 (Video) 與 Lane 0 (Control)
    private readonly LaneState _videoLane;
    private readonly LaneState _ctrlLane;
    private readonly Channel<SentPacketInfo> _videoPaceChannel = Channel.CreateBounded<SentPacketInfo>(new BoundedChannelOptions(512)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait
    });

    // 視窗動態控制 (Lane 1)
    private int _effectiveMaxWindow = MaxWindowSize;
    private int _reservedVideoWindow;
    private readonly object _windowGateLock = new();
    private TaskCompletionSource? _windowSpaceTcs;

    private long _cleanPacketsAckedSinceLoss;
    private int _rtoContiguousRun;

    // RTT 與 RTO 動態估算 (RFC 6298 + 單調 Stopwatch)
    private double _srttMs = 35.0;
    private double _rttVarMs = 15.0;
    private int _rtoMs = 95;

    // 診斷監控與遙測統計 (聚合 Lane 0 + Lane 1)
    private long _totalPacketsSent;
    private long _totalAcksReceived;
    private long _totalRetransmissions;
    private long _totalPacketLossCount;
    private long _uniquePacketsLost;
    private long _uniquePacketsAcked;
    private long _totalRtoTimeouts;
    private long _totalFastRetransmits;
    private long _totalPayloadBytesSent;
    private long _totalPayloadBytesAcked;
    private long _totalWireBytesSent;
    private long _totalWireBytesAcked;
    private long _totalUnrecoverableLost;
    private readonly object _bwLock = new();
    private long _burstFirstAckTs;
    private long _burstLastAckTs;
    private long _burstWireBytes;
    private int _burstPacketCount;
    private double _lastDeliverySampleMbps;
    private long _lastDeliverySampleTs;
    private double _estimatedDeliveryBps;
    private double _peakHealthyDeliveryBps;
    private double _steadyDeliveryBps;
    private int _steadyDeliverySampleCount;

    private readonly QueueWaitWindowTracker _semWaitTracker = new();
    private long _maxSemaphoreWaitMs;
    private long _lastFrameWriteDurationMs;
    private long _lastPacingWaitUs;
    private long _totalPacingWaitUs;
    private long _lastSocketWriteUs;
    private long _totalSocketWriteUs;
    private long _lastLossObservedTs;
    private long _lastHealthyProbeTs = Stopwatch.GetTimestamp();
    private double _dynamicHealthyPaceBps = HealthyPaceBytesPerSec;
    private double _pacingTokensBytes = PacingBurstBytes;
    private long _lastTokenRefillTs = Stopwatch.GetTimestamp();
    private long _retransmitDebitBytes;
    private double _rtoBackoffScale = 1.0;
    private long _lastRtoBackoffTs;
    private int _hasRtoInLossEpisode;
    private int _rtoInLossEpisodeCount;

    // 高解析度等待計時器 (Windows CreateWaitableTimerExW + CancelEvent)
    private readonly HighResWaitTimer _pacerTimer = new();
    private readonly HighResWaitTimer _rtoTimer = new();

    // 背景任務
    private readonly Task _recvLoopTask;
    private readonly Task _pacerTask;
    private readonly Task _retransmitLoopTask;
    private readonly Task _keepAliveTask;
    private int _disposeFlag;
    private int _activeCallers;
    private volatile bool _disposed;

    private bool TryEnterCaller()
    {
        if (_disposed) return false;
        Interlocked.Increment(ref _activeCallers);
        if (_disposed)
        {
            Interlocked.Decrement(ref _activeCallers);
            return false;
        }
        return true;
    }

    private void EnterCallerOrThrow()
    {
        if (!TryEnterCaller())
            throw new ObjectDisposedException(nameof(ReliableUdpStream));
    }

    private void ExitCaller()
    {
        Interlocked.Decrement(ref _activeCallers);
    }

    private readonly struct RecvChunk
    {
        public byte[] Buffer { get; }
        public int Length { get; }

        public RecvChunk(byte[] buffer, int length)
        {
            Buffer = buffer;
            Length = length;
        }
    }

    private sealed class SentPacketInfo
    {
        private byte[]? _buffer;
        private int _refCount = 1; // 初始由 inFlight 持有
        private long _firstSentTs;
        private long _sentAtTs;
        private long _lastFastRetransmitTs;
        private int _retries;
        private int _sacked;
        private int _fastRetransmitCount;
        private int _dupOrSackSinceFastRetransmit;

        public uint Seq { get; }
        public int Length { get; }
        public int PayloadLength { get; }
        public int CountedLost;
        public int CountedWireInflight;
        public bool IsFecParity { get; init; }
        public uint FecGroupEndSeq { get; init; }

        public long FirstSentTs
        {
            get => Volatile.Read(ref _firstSentTs);
            set => Volatile.Write(ref _firstSentTs, value);
        }

        public long SentAtTs
        {
            get => Volatile.Read(ref _sentAtTs);
            set => Volatile.Write(ref _sentAtTs, value);
        }

        public long LastFastRetransmitTs
        {
            get => Volatile.Read(ref _lastFastRetransmitTs);
            set => Volatile.Write(ref _lastFastRetransmitTs, value);
        }

        public int Retries => Volatile.Read(ref _retries);
        public bool IsSacked => Volatile.Read(ref _sacked) != 0;
        public int FastRetransmitCount => Volatile.Read(ref _fastRetransmitCount);
        public int DupOrSackSinceFastRetransmit => Volatile.Read(ref _dupOrSackSinceFastRetransmit);

        public SentPacketInfo(uint seq, byte[] pooledBuffer, int packetLength, int payloadLength, bool markSentNow)
        {
            Seq = seq;
            _buffer = pooledBuffer;
            Length = packetLength;
            PayloadLength = payloadLength;
            if (markSentNow)
            {
                long nowTs = Stopwatch.GetTimestamp();
                _firstSentTs = nowTs;
                _sentAtTs = nowTs;
            }
        }

        public bool TryPin(out byte[] buffer)
        {
            while (true)
            {
                int cur = Volatile.Read(ref _refCount);
                if (cur <= 0)
                {
                    buffer = Array.Empty<byte>();
                    return false;
                }
                if (Interlocked.CompareExchange(ref _refCount, cur + 1, cur) == cur)
                {
                    var b = Volatile.Read(ref _buffer);
                    if (b == null)
                    {
                        Unpin();
                        buffer = Array.Empty<byte>();
                        return false;
                    }
                    buffer = b;
                    return true;
                }
            }
        }

        public void Unpin()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                var b = Interlocked.Exchange(ref _buffer, null);
                if (b != null && b.Length > 0)
                    ArrayPool<byte>.Shared.Return(b);
            }
        }

        public int IncrementRetries() => Interlocked.Increment(ref _retries);
        public bool TryMarkSacked() => Interlocked.Exchange(ref _sacked, 1) == 0;
        public void RecordFastRetransmit(long nowTs)
        {
            Interlocked.Increment(ref _fastRetransmitCount);
            Volatile.Write(ref _lastFastRetransmitTs, nowTs);
            Interlocked.Exchange(ref _dupOrSackSinceFastRetransmit, 0);
        }
        public int IncrementDupOrSackEvent() => Interlocked.Increment(ref _dupOrSackSinceFastRetransmit);
    }

    private sealed class LaneState
    {
        public readonly bool IsControlLane;
        public readonly byte DataType;
        public readonly byte AckType;
        public readonly SemaphoreSlim WriteLock = new(1, 1);
        public readonly object InFlightLock = new();
        public readonly SentPacketInfo?[] Slots;
        public readonly int Mask;
        public uint HeadSeq = 1;
        public uint TailSeq = 1;
        public int InFlightCount;
        public int WireInFlightCount;
        public uint NextSendSeq = 1;
        public uint HighestAckReceived = 1;
        public int DuplicateAckCount;

        public readonly object RecvLock = new();
        public uint NextExpectedRecvSeq = 1;
        public bool HasReceivedAnyData;
        public int PendingDataAckCount;
        public readonly Dictionary<uint, RecvChunk> OutOfOrderBuffer = new();
        public readonly Channel<RecvChunk> RecvChannel = Channel.CreateUnbounded<RecvChunk>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        public RecvChunk? CurrentReadChunk;
        public int CurrentReadOffset;

        public LaneState(bool isControlLane, int ringCapacity)
        {
            IsControlLane = isControlLane;
            DataType = isControlLane ? TypeControlData : TypeData;
            AckType = isControlLane ? TypeControlAck : TypeAck;
            Slots = new SentPacketInfo?[ringCapacity];
            Mask = ringCapacity - 1;
        }

        public void AddInFlightLocked(uint seq, SentPacketInfo info)
        {
            int idx = (int)(seq & (uint)Mask);
            var existing = Slots[idx];
            if (existing != null)
            {
                if (Interlocked.Exchange(ref existing.CountedWireInflight, 0) == 1)
                    WireInFlightCount--;
                existing.Unpin();
                InFlightCount--;
            }
            Slots[idx] = info;
            InFlightCount++;
            if (IsSeqBefore(TailSeq, unchecked(seq + 1)) || TailSeq == seq)
                TailSeq = unchecked(seq + 1);
        }

        public bool RemoveSingleLocked(uint seq)
        {
            if (IsSeqBefore(seq, HeadSeq) || !IsSeqBefore(seq, TailSeq))
                return false;
            int idx = (int)(seq & (uint)Mask);
            var info = Slots[idx];
            if (info == null || info.Seq != seq)
                return false;
            Slots[idx] = null;
            InFlightCount--;
            if (Interlocked.Exchange(ref info.CountedWireInflight, 0) == 1)
                WireInFlightCount--;
            while (HeadSeq != TailSeq && Slots[(int)(HeadSeq & (uint)Mask)] == null)
            {
                HeadSeq = unchecked(HeadSeq + 1);
            }
            info.Unpin();
            return true;
        }

        public SentPacketInfo? GetBySeqLocked(uint seq)
        {
            if (IsSeqBefore(seq, HeadSeq) || !IsSeqBefore(seq, TailSeq))
                return null;
            var info = Slots[(int)(seq & (uint)Mask)];
            return info != null && info.Seq == seq ? info : null;
        }

        public ulong ComputeSackMaskLocked(uint ack)
        {
            if (OutOfOrderBuffer.Count == 0) return 0UL;
            ulong mask = 0UL;
            for (int i = 0; i < 64; i++)
            {
                uint candidateSeq = unchecked(ack + 1u + (uint)i);
                if (OutOfOrderBuffer.ContainsKey(candidateSeq))
                    mask |= 1UL << i;
            }
            return mask;
        }
    }

    private sealed class HighResWaitTimer : IDisposable
    {
        private const uint CREATE_WAITABLE_TIMER_MANUAL_RESET = 0x00000001;
        private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
        private const uint TIMER_ALL_ACCESS = 0x001F0003;
        private const uint INFINITE = 0xFFFFFFFF;

        private readonly IntPtr _timerHandle;
        private readonly IntPtr _cancelHandle;
        private readonly IntPtr _wakeHandle;
        private readonly IntPtr[] _waitHandles;
        private readonly ManualResetEventSlim _fallbackCancel = new(false);
        private readonly AutoResetEvent _fallbackWake = new(false);
        private readonly bool _useNative;
        private int _disposed;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWaitableTimerExW(
            IntPtr lpTimerAttributes, string? lpTimerName, uint dwFlags, uint dwDesiredAccess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetWaitableTimer(
            IntPtr hTimer, ref long pDueTime, int lPeriod, IntPtr pfnCompletionRoutine, IntPtr lpArgToCompletionRoutine, bool fResume);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForMultipleObjects(
            uint nCount, IntPtr[] lpHandles, bool bWaitAll, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateEventW(
            IntPtr lpEventAttributes, bool bManualReset, bool bInitialState, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetEvent(IntPtr hEvent);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        public HighResWaitTimer()
        {
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    IntPtr timer = CreateWaitableTimerExW(
                        IntPtr.Zero, null,
                        CREATE_WAITABLE_TIMER_MANUAL_RESET | CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
                        TIMER_ALL_ACCESS);
                    if (timer == IntPtr.Zero)
                    {
                        timer = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_MANUAL_RESET, TIMER_ALL_ACCESS);
                    }
                    IntPtr cancelEvt = CreateEventW(IntPtr.Zero, true, false, null);
                    IntPtr wakeEvt = CreateEventW(IntPtr.Zero, false, false, null);
                    if (timer != IntPtr.Zero && cancelEvt != IntPtr.Zero && wakeEvt != IntPtr.Zero)
                    {
                        _timerHandle = timer;
                        _cancelHandle = cancelEvt;
                        _wakeHandle = wakeEvt;
                        _waitHandles = new[] { timer, cancelEvt, wakeEvt };
                        _useNative = true;
                        return;
                    }
                    if (timer != IntPtr.Zero) CloseHandle(timer);
                    if (cancelEvt != IntPtr.Zero) CloseHandle(cancelEvt);
                    if (wakeEvt != IntPtr.Zero) CloseHandle(wakeEvt);
                }
                catch { }
            }
            _waitHandles = Array.Empty<IntPtr>();
        }

        public bool WaitMicroseconds(double microseconds, CancellationToken ct)
        {
            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                return false;

            if (_useNative)
            {
                long dueTime100Ns = -Math.Max(1_000L, (long)(microseconds * 10.0));
                if (SetWaitableTimer(_timerHandle, ref dueTime100Ns, 0, IntPtr.Zero, IntPtr.Zero, false))
                {
                    uint res = WaitForMultipleObjects(3, _waitHandles, false, INFINITE);
                    return (res == 0 || res == 2) && !ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0;
                }
            }

            try
            {
                int ms = Math.Max(1, (int)Math.Ceiling(microseconds / 1000.0));
                int idx = WaitHandle.WaitAny(new[] { _fallbackCancel.WaitHandle, _fallbackWake, ct.WaitHandle }, ms);
                return (idx == WaitHandle.WaitTimeout || idx == 1) && !ct.IsCancellationRequested && !_fallbackCancel.IsSet;
            }
            catch
            {
                return false;
            }
        }

        public void Wake()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (_useNative && _wakeHandle != IntPtr.Zero)
            {
                try { SetEvent(_wakeHandle); } catch { }
            }
            try { _fallbackWake.Set(); } catch { }
        }

        public void Cancel()
        {
            if (_useNative && _cancelHandle != IntPtr.Zero)
            {
                try { SetEvent(_cancelHandle); } catch { }
            }
            try { _fallbackCancel.Set(); } catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Cancel();
            if (_timerHandle != IntPtr.Zero) CloseHandle(_timerHandle);
            if (_cancelHandle != IntPtr.Zero) CloseHandle(_cancelHandle);
            if (_wakeHandle != IntPtr.Zero) CloseHandle(_wakeHandle);
            _fallbackCancel.Dispose();
            _fallbackWake.Dispose();
        }
    }

    private static bool IsSeqBefore(uint a, uint b) => unchecked((int)(a - b)) < 0;

    public ReliableUdpStream(Socket socket, EndPoint remoteEndPoint, bool ownsSocket = false, IceStreamPostPunchContext? postPunchContext = null)
    {
        _socket = socket;
        _remoteEndPoint = remoteEndPoint;
        _ownsSocket = ownsSocket;
        _postPunchContext = postPunchContext;
        _recvEpochCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _recvResumeTcs.TrySetResult();

        _videoLane = new LaneState(isControlLane: false, VideoRingCapacity);
        _ctrlLane = new LaneState(isControlLane: true, ControlRingCapacity);
        _pacerWaitHandles = new WaitHandle[] { _pacerWakeEvent, _cts.Token.WaitHandle };

        ConfigureUdpSocket(_socket);

        _recvLoopTask = Task.Run(ReceiveLoopAsync);
        _pacerTask = Task.Factory.StartNew(PacerLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _retransmitLoopTask = Task.Factory.StartNew(RetransmitLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _keepAliveTask = Task.Run(KeepAliveLoopAsync);
    }

    private static void ConfigureUdpSocket(Socket sock)
    {
        try { sock.SendBufferSize = 4 * 1024 * 1024; } catch { }
        try { sock.ReceiveBufferSize = 4 * 1024 * 1024; } catch { }

        if (OperatingSystem.IsWindows())
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            try { sock.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null); } catch { }
        }
    }

    public bool IsDualLaneActive => Volatile.Read(ref _dualLaneActive);
    public bool SupportsUdpFec => Volatile.Read(ref _supportsUdpFec);
    public bool SupportsAdaptiveLossTransport => Volatile.Read(ref _supportsAdaptiveLossTransport);
    public bool SupportsFastNackAndFrameBoundary => Volatile.Read(ref _supportsFastNackAndFrameBoundary);
    public long FecParityPacketsSent => Interlocked.Read(ref _fecParityPacketsSent);
    public long FecParityPacketsReceived => Interlocked.Read(ref _fecParityPacketsReceived);
    public long FecPacketsRecovered => Interlocked.Read(ref _fecPacketsRecovered);
    public long FastNacksSent => Interlocked.Read(ref _fastNacksSent);
    public long FastNacksReceived => Interlocked.Read(ref _fastNacksReceived);
    internal WanCongestionController CongestionController => _congestionController;

    internal void ConfigureNegotiatedCapabilities(ProtocolCapabilities caps)
    {
        bool fec = (caps & ProtocolCapabilities.UdpFec) != 0;
        bool adaptive = (caps & ProtocolCapabilities.AdaptiveLossTransport) != 0;
        bool fastNack = (caps & ProtocolCapabilities.FastNackAndFrameBoundary) != 0;

        Volatile.Write(ref _supportsUdpFec, fec);
        Volatile.Write(ref _supportsAdaptiveLossTransport, adaptive);
        Volatile.Write(ref _supportsFastNackAndFrameBoundary, fastNack);
        _congestionController.IsEnabled = adaptive;
    }

    public void ActivateDualLaneTransport(bool enableSack)
    {
        Volatile.Write(ref _dualLaneActive, true);
        Volatile.Write(ref _sackEnabled, enableSack);
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => false;
    public override bool CanWrite => !_disposed;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public EndPoint RemoteEndPoint => Volatile.Read(ref _remoteEndPoint);
    public Socket ActiveSocket { get { lock (_recvCoordLock) return _socket; } }
    public EndPoint? LocalEndPoint { get { try { return ActiveSocket.LocalEndPoint; } catch { return null; } } }
    public uint PathEpoch => Volatile.Read(ref _pathEpoch);
    public long RejectedStalePathPackets => Interlocked.Read(ref _rejectedStalePathPackets);
    public bool RemoteCloseReceived => Volatile.Read(ref _remoteCloseReceived);
    public bool IsDisposed => _disposed;
    public bool SuppressDeadDisconnectDuringRecovery { get; set; }
    public bool SuppressInternalKeepAlive { get; set; }
    public bool AllowAlternatePairCheckResponses { get; set; }
    internal Func<IPEndPoint, ReadOnlyMemory<byte>, bool>? ExternalDatagramInterceptor { get; set; }
    internal event Action<IPEndPoint, IceCheckMessage>? PeerNominatedSwitchObserved;

    public int ConsecutiveSendSocketErrors => Volatile.Read(ref _consecutiveSendSocketErrors);
    public int ConsecutiveRecvSocketErrors => Volatile.Read(ref _consecutiveRecvSocketErrors);
    public int ConsecutiveSocketErrors => Math.Max(ConsecutiveSendSocketErrors, ConsecutiveRecvSocketErrors);
    public bool FatalSocketErrorOccurred => Volatile.Read(ref _fatalSocketErrorOccurred);
    public SocketError? LastSocketError
    {
        get
        {
            int code = Volatile.Read(ref _lastSocketErrorCode);
            return code != 0 ? (SocketError)code : null;
        }
    }
    public DateTime LastSuccessfulSendTimestampUtc => new(Interlocked.Read(ref _lastSuccessfulSendTicks), DateTimeKind.Utc);
    public DateTime LastSuccessfulReceiveTimestampUtc => new(Interlocked.Read(ref _lastSuccessfulRecvTicks), DateTimeKind.Utc);
    public DateTime LastHeartbeatSentTimestampUtc => new(Interlocked.Read(ref _lastHeartbeatSentTicks), DateTimeKind.Utc);
    public DateTime LastHeartbeatAckTimestampUtc => new(Interlocked.Read(ref _lastHeartbeatAckTicks), DateTimeKind.Utc);
    public double LastMeasuredHeartbeatRttMs => Volatile.Read(ref _lastHeartbeatRttMs);
    public bool IsUnderlyingSocketAlive
    {
        get
        {
            try
            {
                var sock = ActiveSocket;
                if (sock == null || sock.SafeHandle == null || sock.SafeHandle.IsInvalid || sock.SafeHandle.IsClosed)
                    return false;
                _ = sock.LocalEndPoint;
                return true;
            }
            catch { return false; }
        }
    }

    private static byte EncodePathTag(uint epoch) =>
        epoch == 0 ? (byte)0 : (byte)(1 + ((epoch - 1) % 255));

    private byte CurrentPathTag() => EncodePathTag(Volatile.Read(ref _pathEpoch));

    private static bool EndPointMatches(EndPoint incoming, EndPoint expected)
    {
        if (incoming.Equals(expected)) return true;
        if (incoming is IPEndPoint inIp && expected is IPEndPoint exIp)
        {
            var a = inIp.Address.IsIPv4MappedToIPv6 ? inIp.Address.MapToIPv4() : inIp.Address;
            var b = exIp.Address.IsIPv4MappedToIPv6 ? exIp.Address.MapToIPv4() : exIp.Address;
            return inIp.Port == exIp.Port && a.Equals(b);
        }
        return false;
    }

    private static bool IsFatalUdpSocketError(SocketError err) =>
        err is SocketError.NetworkDown
            or SocketError.NotConnected
            or SocketError.Shutdown
            or SocketError.InvalidArgument
            or SocketError.OperationAborted
            or SocketError.Interrupted
            or SocketError.HostUnreachable
            or SocketError.NetworkUnreachable
            or SocketError.AddressNotAvailable;

    private (Socket Sock, EndPoint RemoteEp, byte PathTag) GetActiveTransportWithTag()
    {
        lock (_recvCoordLock)
        {
            return (_socket, _remoteEndPoint, EncodePathTag(_pathEpoch));
        }
    }

    private void RecordSocketSendSuccess()
    {
        Interlocked.Exchange(ref _consecutiveSendSocketErrors, 0);
        Volatile.Write(ref _lastSendTimeTs, Stopwatch.GetTimestamp());
        Interlocked.Exchange(ref _lastSuccessfulSendTicks, DateTime.UtcNow.Ticks);
    }

    private void RecordSocketSendError(Exception ex)
    {
        if (ex is SocketException sex)
        {
            Interlocked.Exchange(ref _lastSocketErrorCode, (int)sex.SocketErrorCode);
            Interlocked.Increment(ref _consecutiveSendSocketErrors);
            if (IsFatalUdpSocketError(sex.SocketErrorCode))
                Volatile.Write(ref _fatalSocketErrorOccurred, true);
        }
        else if (ex is ObjectDisposedException)
        {
            Interlocked.Increment(ref _consecutiveSendSocketErrors);
        }
    }

    private void RecordSocketRecvError(Exception ex)
    {
        if (ex is SocketException sex)
        {
            Interlocked.Exchange(ref _lastSocketErrorCode, (int)sex.SocketErrorCode);
            Interlocked.Increment(ref _consecutiveRecvSocketErrors);
            if (IsFatalUdpSocketError(sex.SocketErrorCode))
                Volatile.Write(ref _fatalSocketErrorOccurred, true);
        }
    }

    // 診斷監控指標 (聚合 Lane 0 + Lane 1；CurrentInflightPackets 對應實際已送出未確認之視訊在途封包數)
    public int CurrentInflightPackets
    {
        get { lock (_videoLane.InFlightLock) return _videoLane.WireInFlightCount; }
    }
    public int MaxInflightPackets => Volatile.Read(ref _effectiveMaxWindow);
    public long TotalPacketsSent => Interlocked.Read(ref _totalPacketsSent);
    public long TotalAcksReceived => Interlocked.Read(ref _totalAcksReceived);
    public long TotalRetransmissions => Interlocked.Read(ref _totalRetransmissions);
    public long TotalPacketLossCount => Interlocked.Read(ref _totalPacketLossCount);
    public long UniquePacketsLost => Interlocked.Read(ref _uniquePacketsLost);
    public long UniquePacketsAcked => Interlocked.Read(ref _uniquePacketsAcked);
    public long TotalRtoTimeouts => Interlocked.Read(ref _totalRtoTimeouts);
    public long TotalFastRetransmits => Interlocked.Read(ref _totalFastRetransmits);
    public long TotalPayloadBytesSent => Interlocked.Read(ref _totalPayloadBytesSent);
    public long TotalPayloadBytesAcked => Interlocked.Read(ref _totalPayloadBytesAcked);
    public long TotalWireBytesSent => Interlocked.Read(ref _totalWireBytesSent);
    public long TotalWireBytesAcked => Interlocked.Read(ref _totalWireBytesAcked);
    public long TotalUnrecoverableLost => Interlocked.Read(ref _totalUnrecoverableLost);
    public const int UdpIpOverheadBytes = 28; // IPv4 (20B) + UDP (8B)

    public int GetAgedUnackedCount(int minRetries = 2)
    {
        int count = 0;
        count += CountAgedInLane(_videoLane, minRetries);
        count += CountAgedInLane(_ctrlLane, minRetries);
        return count;
    }

    private static int CountAgedInLane(LaneState lane, int minRetries)
    {
        int count = 0;
        lock (lane.InFlightLock)
        {
            for (uint s = lane.HeadSeq; IsSeqBefore(s, lane.TailSeq); s = unchecked(s + 1))
            {
                var info = lane.Slots[(int)(s & (uint)lane.Mask)];
                if (info != null && info.Seq == s && info.Retries >= minRetries)
                    count++;
            }
        }
        return count;
    }

    public float ConsumeDeliveryBandwidthSampleMbps(double staleMs = 1500.0)
    {
        long nowTs = Stopwatch.GetTimestamp();
        lock (_bwLock)
        {
            if (_lastDeliverySampleTs == 0) return 0f;
            if (Stopwatch.GetElapsedTime(_lastDeliverySampleTs, nowTs).TotalMilliseconds > staleMs)
            {
                _lastDeliverySampleMbps = 0;
                _lastDeliverySampleTs = 0;
                return 0f;
            }
            return (float)_lastDeliverySampleMbps;
        }
    }

    public long LastSemaphoreWaitMs => (long)_semWaitTracker.GetFreshLastMs();
    public long MaxSemaphoreWaitMs => Interlocked.Read(ref _maxSemaphoreWaitMs);
    public long LastFrameWriteDurationMs => Interlocked.Read(ref _lastFrameWriteDurationMs);
    public float LastPacingWaitMs => (float)(Interlocked.Read(ref _lastPacingWaitUs) / 1000.0);
    public double TotalPacingWaitMs => Interlocked.Read(ref _totalPacingWaitUs) / 1000.0;
    public float LastSocketWriteDurationMs => (float)(Interlocked.Read(ref _lastSocketWriteUs) / 1000.0);
    public double TotalSocketWriteDurationMs => Interlocked.Read(ref _totalSocketWriteUs) / 1000.0;

    private bool IsRecentLossActive(out long observedTs)
    {
        observedTs = Interlocked.Read(ref _lastLossObservedTs);
        if (observedTs == 0) return false;
        double sinceLossMs = Stopwatch.GetElapsedTime(observedTs).TotalMilliseconds;
        bool recoveredByCleanTraffic = sinceLossMs >= 800.0 && Interlocked.Read(ref _cleanPacketsAckedSinceLoss) >= 120;
        return sinceLossMs < 2000.0 && !recoveredByCleanTraffic;
    }

    private void RecordLossObserved()
    {
        Interlocked.Exchange(ref _cleanPacketsAckedSinceLoss, 0);
        Interlocked.Exchange(ref _lastLossObservedTs, Stopwatch.GetTimestamp());
    }

    private double ComputeAdaptiveLossyPaceBps(double healthyPaceBps)
    {
        double backoff = Volatile.Read(ref _rtoBackoffScale);
        int rtoCount = Volatile.Read(ref _rtoInLossEpisodeCount);
        double floor = rtoCount <= 1
            ? Math.Min(5_800_000.0, healthyPaceBps * 0.85)
            : (backoff < 0.99 ? MinAdaptiveLossyPaceBytesPerSec : LossyPaceBytesPerSec);
        double anchorBps = Volatile.Read(ref _peakHealthyDeliveryBps);
        if (anchorBps > 0.0)
        {
            if (anchorBps < LossyPaceBytesPerSec)
            {
                double subTarget = Math.Clamp(anchorBps * 0.85, MinAdaptiveLossyPaceBytesPerSec, LossyPaceBytesPerSec);
                return Math.Max(MinAdaptiveLossyPaceBytesPerSec, subTarget * backoff);
            }
            double maxLossy = Math.Max(LossyPaceBytesPerSec, healthyPaceBps * 0.85);
            double scaled = Math.Max(anchorBps * 0.75, floor);
            double baseLossy = Math.Clamp(scaled, MinAdaptiveLossyPaceBytesPerSec, maxLossy);
            return Math.Max(MinAdaptiveLossyPaceBytesPerSec, baseLossy * backoff);
        }

        double steadyBps = Volatile.Read(ref _steadyDeliveryBps);
        int steadyCount = Volatile.Read(ref _steadyDeliverySampleCount);
        if (steadyCount >= 2 && steadyBps > 0.0 && steadyBps < 4_200_000.0)
        {
            double subTarget = Math.Clamp(steadyBps * 0.85, MinAdaptiveLossyPaceBytesPerSec, LossyPaceBytesPerSec);
            return Math.Max(MinAdaptiveLossyPaceBytesPerSec, subTarget * backoff);
        }

        return Math.Max(MinAdaptiveLossyPaceBytesPerSec, Math.Max(LossyPaceBytesPerSec, floor) * backoff);
    }

    public double CurrentEffectivePaceBytesPerSec
    {
        get
        {
            double healthy = Volatile.Read(ref _dynamicHealthyPaceBps);
            if (SupportsAdaptiveLossTransport)
                return _congestionController.GetTargetPaceBytesPerSec(healthy);
            return IsRecentLossActive(out _) ? ComputeAdaptiveLossyPaceBps(healthy) : healthy;
        }
    }

    public double CurrentTokenBucketBytes => Volatile.Read(ref _pacingTokensBytes);
    internal string LastRtoDiagnostic { get; private set; } = string.Empty;
    public QueueWaitWindowMetrics ConsumeWaitWindowSnapshot() => _semWaitTracker.ConsumeWindow();
    public int CurrentRtoMs => Volatile.Read(ref _rtoMs);
    public double CurrentSrttMs => Volatile.Read(ref _srttMs);
    public int PendingRetransmissionCount
    {
        get
        {
            long nowTs = Stopwatch.GetTimestamp();
            int rto = Volatile.Read(ref _rtoMs);
            return CountPendingRtx(_videoLane, nowTs, rto) + CountPendingRtx(_ctrlLane, nowTs, rto);
        }
    }

    private static int CountPendingRtx(LaneState lane, long nowTs, int baseRto)
    {
        int pending = 0;
        lock (lane.InFlightLock)
        {
            for (uint s = lane.HeadSeq; IsSeqBefore(s, lane.TailSeq); s = unchecked(s + 1))
            {
                var info = lane.Slots[(int)(s & (uint)lane.Mask)];
                if (info == null || info.Seq != s || info.IsSacked) continue;
                long sentTs = info.SentAtTs;
                if (sentTs == 0) continue;
                int currentRto = Math.Min(2000, baseRto + (info.Retries * 100));
                if (Stopwatch.GetElapsedTime(sentTs, nowTs).TotalMilliseconds >= currentRto)
                    pending++;
            }
        }
        return pending;
    }

    // ---------------- 視窗門閥 (Lane 1 快速無配置檢查) ----------------

    private bool TryAcquireVideoWindowSlot(out Task? waitTask)
    {
        lock (_windowGateLock)
        {
            int maxWin = Volatile.Read(ref _effectiveMaxWindow);
            if (_reservedVideoWindow < maxWin)
            {
                _reservedVideoWindow++;
                waitTask = null;
                return true;
            }
            if (_windowSpaceTcs == null || _windowSpaceTcs.Task.IsCompleted)
                _windowSpaceTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waitTask = _windowSpaceTcs.Task;
            return false;
        }
    }

    private void ReleaseVideoWindowSlots(int count)
    {
        if (count <= 0) return;
        TaskCompletionSource? toSignal = null;
        lock (_windowGateLock)
        {
            _reservedVideoWindow = Math.Max(0, _reservedVideoWindow - count);
            if (_reservedVideoWindow < Volatile.Read(ref _effectiveMaxWindow))
            {
                toSignal = _windowSpaceTcs;
                _windowSpaceTcs = null;
            }
        }
        toSignal?.TrySetResult();
    }

    private void UpdateDynamicVideoWindow()
    {
        int nextWin;
        if (SupportsAdaptiveLossTransport)
        {
            nextWin = _congestionController.GetTargetWindowPackets(
                MaxPayloadSize + HeaderSize + UdpIpOverheadBytes,
                MaxWindowSize,
                MaxDynamicWindowSize);
            if (!IsRecentLossActive(out _))
            {
                Volatile.Write(ref _rtoBackoffScale, 1.0);
                Volatile.Write(ref _hasRtoInLossEpisode, 0);
                Volatile.Write(ref _rtoInLossEpisodeCount, 0);
            }
        }
        else
        {
            double estBps = Volatile.Read(ref _estimatedDeliveryBps);
            double srttMs = Volatile.Read(ref _srttMs);
            bool recentLoss = IsRecentLossActive(out _);
            if (!recentLoss)
            {
                Volatile.Write(ref _rtoBackoffScale, 1.0);
                Volatile.Write(ref _hasRtoInLossEpisode, 0);
                Volatile.Write(ref _rtoInLossEpisodeCount, 0);
                if (estBps > 0 && srttMs > 0)
                {
                    double bdpPackets = (estBps * (srttMs / 1000.0)) / (MaxPayloadSize + HeaderSize + UdpIpOverheadBytes);
                    nextWin = Math.Clamp((int)Math.Ceiling(bdpPackets * 1.5), MaxWindowSize, MaxDynamicWindowSize);
                }
                else
                {
                    nextWin = MaxWindowSize;
                }
            }
            else if (Volatile.Read(ref _hasRtoInLossEpisode) != 0)
            {
                double bdpPackets = (estBps > 0 && srttMs > 0)
                    ? (estBps * (srttMs / 1000.0)) / (MaxPayloadSize + HeaderSize + UdpIpOverheadBytes)
                    : 0.0;
                nextWin = bdpPackets > 0.0
                    ? Math.Clamp((int)Math.Ceiling(bdpPackets * 1.5), 48, 128)
                    : 64;
            }
            else
            {
                nextWin = 128;
            }
        }

        int prev = Interlocked.Exchange(ref _effectiveMaxWindow, nextWin);
        if (nextWin > prev)
        {
            TaskCompletionSource? toSignal = null;
            lock (_windowGateLock)
            {
                if (_reservedVideoWindow < nextWin)
                {
                    toSignal = _windowSpaceTcs;
                    _windowSpaceTcs = null;
                }
            }
            toSignal?.TrySetResult();
        }
    }

    private async ValueTask AcquireVideoWindowAsync(CancellationToken ct)
    {
        if (TryAcquireVideoWindowSlot(out var waitTask))
            return;

        long waitId = _semWaitTracker.BeginWait(out long semStartTs);
        bool semAcquired = false;
        using var linkedCts = ct.CanBeCanceled && !ct.Equals(_cts.Token)
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token)
            : null;
        CancellationToken opCt = linkedCts?.Token ?? _cts.Token;

        try
        {
            while (true)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                opCt.ThrowIfCancellationRequested();

                if (waitTask != null)
                {
                    await waitTask.WaitAsync(opCt).ConfigureAwait(false);
                }

                if (TryAcquireVideoWindowSlot(out waitTask))
                {
                    float exactSemWaitMs = _semWaitTracker.EndWait(waitId, semStartTs);
                    semAcquired = true;
                    long semWaitMs = (long)exactSemWaitMs;
                    if (semWaitMs > Interlocked.Read(ref _maxSemaphoreWaitMs))
                        Interlocked.Exchange(ref _maxSemaphoreWaitMs, semWaitMs);

                    if (semWaitMs > 100)
                    {
                        uint oldestSeq = 0;
                        int oldestRetries = 0;
                        lock (_videoLane.InFlightLock)
                        {
                            var headInfo = _videoLane.GetBySeqLocked(_videoLane.HeadSeq);
                            if (headInfo != null)
                            {
                                oldestSeq = headInfo.Seq;
                                oldestRetries = headInfo.Retries;
                            }
                        }
                        string severity = semWaitMs >= 1000 ? "嚴重阻塞 (>1000ms)" : (semWaitMs >= 500 ? "顯著延遲 (>500ms)" : "輕微等待 (>100ms)");
                        Log.Warn($"[ReliableUDP][視窗等待警告-{severity}] 等待耗時={semWaitMs}ms, Inflight={CurrentInflightPackets}/{MaxInflightPackets}, " +
                                 $"OldestInflightSeq={oldestSeq}(重試={oldestRetries}), HighestAck={Volatile.Read(ref _videoLane.HighestAckReceived)}, " +
                                 $"RTO={_rtoMs}ms, SRTT={_srttMs:F1}ms, 待重傳數={PendingRetransmissionCount}, 累積掉包={TotalPacketLossCount}");
                    }
                    return;
                }
            }
        }
        finally
        {
            if (!semAcquired) _semWaitTracker.CancelWait(waitId);
        }
    }

    // ---------------- Lane 0 (控制通道：立即傳送、繞過視訊步調與視窗) ----------------

    public async ValueTask WriteLane0Async(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        EnterCallerOrThrow();
        try
        {
            if (buffer.IsEmpty) return;

            using var linkedCts = ct.CanBeCanceled && !ct.Equals(_cts.Token)
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token)
                : null;
            CancellationToken opCt = linkedCts?.Token ?? _cts.Token;

            await _ctrlLane.WriteLock.WaitAsync(opCt).ConfigureAwait(false);
            try
            {
                int total = buffer.Length;
                int offset = 0;

                while (offset < total)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    opCt.ThrowIfCancellationRequested();

                    // 防護極端狀況避免超過 Lane 0 Ring 容量
                    while (true)
                    {
                        bool hasSpace;
                        lock (_ctrlLane.InFlightLock)
                        {
                            int idx = (int)(_ctrlLane.NextSendSeq & (uint)_ctrlLane.Mask);
                            hasSpace = _ctrlLane.InFlightCount < ControlRingCapacity - 8 && _ctrlLane.Slots[idx] == null;
                        }
                        if (hasSpace) break;
                        await Task.Delay(2, opCt).ConfigureAwait(false);
                    }

                    int chunkSize = Math.Min(total - offset, MaxPayloadSize);
                    int packetLen = HeaderSize + chunkSize;
                    byte[] pooledBuf = ArrayPool<byte>.Shared.Rent(packetLen);

                    uint seq = _ctrlLane.NextSendSeq++;
                    uint ack = Volatile.Read(ref _ctrlLane.NextExpectedRecvSeq);
                    var (activeSock, activeRemoteEp, pathTag) = GetActiveTransportWithTag();
                    WriteHeader(pooledBuf.AsSpan(0, HeaderSize), TypeControlData, pathTag, seq, ack, (ushort)chunkSize);
                    buffer.Span.Slice(offset, chunkSize).CopyTo(pooledBuf.AsSpan(HeaderSize, chunkSize));

                    var info = new SentPacketInfo(seq, pooledBuf, packetLen, chunkSize, markSentNow: true);
                    lock (_ctrlLane.InFlightLock)
                    {
                        _ctrlLane.AddInFlightLocked(seq, info);
                    }

                    long sockStartTs = Stopwatch.GetTimestamp();
                    if (info.TryPin(out var sendBuf))
                    {
                        try
                        {
                            await activeSock.SendToAsync(sendBuf.AsMemory(0, packetLen), SocketFlags.None, activeRemoteEp, _cts.Token).ConfigureAwait(false);
                            long sockUs = (long)Stopwatch.GetElapsedTime(sockStartTs).TotalMicroseconds;
                            Interlocked.Exchange(ref _lastSocketWriteUs, sockUs);
                            Interlocked.Add(ref _totalSocketWriteUs, sockUs);
                            Interlocked.Increment(ref _totalPacketsSent);
                            Interlocked.Add(ref _totalPayloadBytesSent, chunkSize);
                            Interlocked.Add(ref _totalWireBytesSent, packetLen + UdpIpOverheadBytes);
                            RecordSocketSendSuccess();
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            RecordSocketSendError(ex);
                        }
                        finally
                        {
                            info.Unpin();
                        }
                    }

                    offset += chunkSize;
                }
            }
            finally
            {
                _ctrlLane.WriteLock.Release();
            }
        }
        finally
        {
            ExitCaller();
        }
    }

    public long AudioDatagramsSent => Interlocked.Read(ref _audioDatagramsSent);
    public long AudioDatagramsReceived => Interlocked.Read(ref _audioDatagramsReceived);

    public void SetAudioDatagramHandler(AudioDatagramHandler? handler)
    {
        Volatile.Write(ref _audioDatagramHandler, handler);
    }

    public bool TrySendAudioDatagram(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty || payload.Length > MaxPayloadSize || _disposed || _cts.IsCancellationRequested)
            return false;
        if (!TryEnterCaller()) return false;
        try
        {
            int packetLen = HeaderSize + payload.Length;
            byte[] pooledBuf = ArrayPool<byte>.Shared.Rent(packetLen);
            try
            {
                uint seq = Interlocked.Increment(ref _nextAudioDatagramSeq);
                var (activeSock, activeRemoteEp, pathTag) = GetActiveTransportWithTag();
                WriteHeader(pooledBuf.AsSpan(0, HeaderSize), TypeAudioDatagram, pathTag, seq, 0, (ushort)payload.Length);
                payload.CopyTo(pooledBuf.AsSpan(HeaderSize, payload.Length));
                activeSock.SendTo(pooledBuf, 0, packetLen, SocketFlags.None, activeRemoteEp);
                Interlocked.Increment(ref _audioDatagramsSent);
                Interlocked.Add(ref _totalPayloadBytesSent, payload.Length);
                Interlocked.Add(ref _totalWireBytesSent, packetLen + UdpIpOverheadBytes);
                RecordSocketSendSuccess();
                return true;
            }
            catch (Exception ex)
            {
                RecordSocketSendError(ex);
                return false;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pooledBuf);
            }
        }
        finally
        {
            ExitCaller();
        }
    }

    public bool TryWriteLane0Sync(ReadOnlySpan<byte> buffer, int timeoutMs = 500)
    {
        if (buffer.IsEmpty || !TryEnterCaller()) return false;
        try
        {
            var sw = Stopwatch.StartNew();
            try
            {
                if (!_ctrlLane.WriteLock.Wait(timeoutMs, _cts.Token)) return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            try
            {
                if (_disposed || _cts.IsCancellationRequested) return false;
                int total = buffer.Length;
                int offset = 0;
                while (offset < total)
                {
                    while (true)
                    {
                        if (_disposed || _cts.IsCancellationRequested) return false;
                        bool hasSpace;
                        lock (_ctrlLane.InFlightLock)
                        {
                            int idx = (int)(_ctrlLane.NextSendSeq & (uint)_ctrlLane.Mask);
                            hasSpace = _ctrlLane.InFlightCount < ControlRingCapacity - 8 && _ctrlLane.Slots[idx] == null;
                        }
                        if (hasSpace) break;

                        long remainingMs = timeoutMs - sw.ElapsedMilliseconds;
                        if (remainingMs <= 0) return false;
                        Thread.Sleep((int)Math.Min(2, remainingMs));
                    }

                    int chunkSize = Math.Min(total - offset, MaxPayloadSize);
                    int packetLen = HeaderSize + chunkSize;
                    byte[] pooledBuf = ArrayPool<byte>.Shared.Rent(packetLen);

                    uint seq = _ctrlLane.NextSendSeq++;
                    uint ack = Volatile.Read(ref _ctrlLane.NextExpectedRecvSeq);
                    var (activeSock, activeRemoteEp, pathTag) = GetActiveTransportWithTag();
                    WriteHeader(pooledBuf.AsSpan(0, HeaderSize), TypeControlData, pathTag, seq, ack, (ushort)chunkSize);
                    buffer.Slice(offset, chunkSize).CopyTo(pooledBuf.AsSpan(HeaderSize, chunkSize));

                    var info = new SentPacketInfo(seq, pooledBuf, packetLen, chunkSize, markSentNow: true);
                    lock (_ctrlLane.InFlightLock)
                    {
                        _ctrlLane.AddInFlightLocked(seq, info);
                    }

                    if (info.TryPin(out var sendBuf))
                    {
                        try
                        {
                            activeSock.SendTo(sendBuf, 0, packetLen, SocketFlags.None, activeRemoteEp);
                            Interlocked.Increment(ref _totalPacketsSent);
                            Interlocked.Add(ref _totalPayloadBytesSent, chunkSize);
                            Interlocked.Add(ref _totalWireBytesSent, packetLen + UdpIpOverheadBytes);
                            RecordSocketSendSuccess();
                        }
                        catch (Exception ex)
                        {
                            RecordSocketSendError(ex);
                            return false;
                        }
                        finally
                        {
                            info.Unpin();
                        }
                    }

                    offset += chunkSize;
                }
                return true;
            }
            finally
            {
                _ctrlLane.WriteLock.Release();
            }
        }
        finally
        {
            ExitCaller();
        }
    }

    public ValueTask<int> ReadLane0Async(Memory<byte> buffer, CancellationToken ct = default) =>
        ReadFromLaneAsync(_ctrlLane, buffer, ct);

    // ---------------- Lane 1 寫入 (非阻塞步調器管線) ----------------

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        EnterCallerOrThrow();
        try
        {
            if (buffer.IsEmpty) return;

            var frameSw = Stopwatch.StartNew();
            using var lockLinkedCts = ct.CanBeCanceled && !ct.Equals(_cts.Token)
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token)
                : null;
            CancellationToken lockCt = lockLinkedCts?.Token ?? _cts.Token;

            await _videoLane.WriteLock.WaitAsync(lockCt).ConfigureAwait(false);
            try
            {
                bool useFec = SupportsUdpFec;
                int maxChunk = useFec ? WanFecEngine.MaxProtectedPayloadSize : MaxPayloadSize;
                List<FecParityPacket>? fecOut = useFec ? new List<FecParityPacket>(WanFecEngine.MaxGroupM) : null;
                uint lastSeqWritten = 0;
                bool wroteAny = false;

                int total = buffer.Length;
                int offset = 0;

                while (offset < total)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    lockCt.ThrowIfCancellationRequested();

                    await AcquireVideoWindowAsync(lockCt).ConfigureAwait(false);
                    bool canWritePace;
                    try
                    {
                        canWritePace = await _videoPaceChannel.Writer.WaitToWriteAsync(lockCt).ConfigureAwait(false);
                    }
                    catch
                    {
                        ReleaseVideoWindowSlots(1);
                        throw;
                    }
                    if (!canWritePace)
                    {
                        ReleaseVideoWindowSlots(1);
                        throw new ObjectDisposedException(nameof(ReliableUdpStream));
                    }

                    int chunkSize = Math.Min(total - offset, maxChunk);
                    int packetLen = HeaderSize + chunkSize;
                    byte[] pooledBuf = ArrayPool<byte>.Shared.Rent(packetLen);

                    uint seq = _videoLane.NextSendSeq++;
                    uint ack = Volatile.Read(ref _videoLane.NextExpectedRecvSeq);
                    WriteHeader(pooledBuf.AsSpan(0, HeaderSize), TypeData, CurrentPathTag(), seq, ack, (ushort)chunkSize);
                    ReadOnlySpan<byte> chunkSpan = buffer.Span.Slice(offset, chunkSize);
                    chunkSpan.CopyTo(pooledBuf.AsSpan(HeaderSize, chunkSize));

                    var info = new SentPacketInfo(seq, pooledBuf, packetLen, chunkSize, markSentNow: false);
                    bool firstInFlight;
                    lock (_videoLane.InFlightLock)
                    {
                        _videoLane.AddInFlightLocked(seq, info);
                        firstInFlight = _videoLane.InFlightCount == 1;
                    }

                    if (info.TryPin(out _))
                    {
                        if (!_videoPaceChannel.Writer.TryWrite(info))
                        {
                            info.Unpin();
                            lock (_videoLane.InFlightLock)
                            {
                                if (_videoLane.RemoveSingleLocked(seq))
                                    ReleaseVideoWindowSlots(1);
                            }
                            throw new ObjectDisposedException(nameof(ReliableUdpStream));
                        }
                    }

                    lastSeqWritten = seq;
                    wroteAny = true;

                    if (useFec && fecOut != null)
                    {
                        var (targetK, targetM) = _congestionController.GetRecommendedFecParams();
                        if (targetM > 0 || _fecEncoder.HasPendingPackets)
                        {
                            _fecEncoder.AddDataPacket(seq, chunkSpan, targetK, targetM, fecOut);
                            if (fecOut.Count > 0)
                            {
                                EnqueueFecParityPackets(fecOut, seq);
                                fecOut.Clear();
                            }
                        }
                    }

                    _pacerWakeEvent.Set();
                    if (firstInFlight)
                        _rtoTimer.Wake();

                    offset += chunkSize;
                }

                // 影格邊界立即沖刷剩餘 FEC 群組，避免尾端單/小影格等待未來影格
                if (useFec && wroteAny && fecOut != null && _fecEncoder.HasPendingPackets)
                {
                    _fecEncoder.Flush(fecOut);
                    if (fecOut.Count > 0)
                    {
                        EnqueueFecParityPackets(fecOut, lastSeqWritten);
                        fecOut.Clear();
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _lastFrameWriteDurationMs, frameSw.ElapsedMilliseconds);
                _videoLane.WriteLock.Release();
            }
        }
        finally
        {
            ExitCaller();
        }
    }

    private void EnqueueFecParityPackets(List<FecParityPacket> parities, uint groupEndSeq)
    {
        if (_disposed || _cts.IsCancellationRequested || parities.Count == 0)
        {
            foreach (var p in parities) p.Dispose();
            return;
        }

        uint ack = Volatile.Read(ref _videoLane.NextExpectedRecvSeq);
        byte pathTag = CurrentPathTag();

        for (int i = 0; i < parities.Count; i++)
        {
            var fp = parities[i];
            try
            {
                if (Volatile.Read(ref _fecParityQueueCount) >= 256 || fp.Length > MaxPayloadSize)
                    continue;

                int packetLen = HeaderSize + fp.Length;
                byte[] pktBuf = ArrayPool<byte>.Shared.Rent(packetLen);
                uint fecSeq = Interlocked.Increment(ref _nextFecParitySeq);
                WriteHeader(pktBuf.AsSpan(0, HeaderSize), TypeFecParity, pathTag, fecSeq, ack, (ushort)fp.Length);
                fp.Span.CopyTo(pktBuf.AsSpan(HeaderSize, fp.Length));

                var parityInfo = new SentPacketInfo(fecSeq, pktBuf, packetLen, fp.Length, markSentNow: false)
                {
                    IsFecParity = true,
                    FecGroupEndSeq = groupEndSeq
                };
                _fecParityQueue.Enqueue(parityInfo);
                Interlocked.Increment(ref _fecParityQueueCount);
            }
            finally
            {
                fp.Dispose();
            }
        }

        _pacerWakeEvent.Set();
    }

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        await WriteAsync(buffer.AsMemory(offset, count), ct).ConfigureAwait(false);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
    }

    // ---------------- 高精度專用 Pacer 工作執行緒 ----------------

    private void PacerLoop()
    {
        var reader = _videoPaceChannel.Reader;
        var token = _cts.Token;
        long writePacingUs = 0;
        double pendingDebitBytes = 0.0;
        List<FecParityPacket>? idleFecOut = null;

        try
        {
            while (!token.IsCancellationRequested && !_disposed)
            {
                SentPacketInfo? info = null;
                bool isParity = false;

                if (_fecParityQueue.TryPeek(out var peekParity) &&
                    (!reader.TryPeek(out _) || !IsSeqBefore(_lastVideoSeqPaced, peekParity.FecGroupEndSeq)))
                {
                    if (_fecParityQueue.TryDequeue(out info))
                    {
                        Interlocked.Decrement(ref _fecParityQueueCount);
                        isParity = true;
                    }
                }

                if (info == null)
                {
                    if (reader.TryRead(out var videoInfo))
                    {
                        info = videoInfo;
                        isParity = false;
                    }
                    else if (_fecParityQueue.TryDequeue(out var fallbackParity))
                    {
                        Interlocked.Decrement(ref _fecParityQueueCount);
                        info = fallbackParity;
                        isParity = true;
                    }
                    else
                    {
                        if (SupportsUdpFec && _fecEncoder.HasPendingPackets)
                        {
                            long openedTs = _fecEncoder.GroupOpenedTimestamp;
                            if (openedTs != 0 && Stopwatch.GetElapsedTime(openedTs).TotalMilliseconds >= 4.0)
                            {
                                idleFecOut ??= new List<FecParityPacket>(WanFecEngine.MaxGroupM);
                                idleFecOut.Clear();
                                _fecEncoder.Flush(idleFecOut);
                                if (idleFecOut.Count > 0)
                                {
                                    EnqueueFecParityPackets(idleFecOut, _lastVideoSeqPaced);
                                    idleFecOut.Clear();
                                    continue;
                                }
                            }
                            if (WaitHandle.WaitAny(_pacerWaitHandles, 2) == 1)
                                break;
                            continue;
                        }

                        if (WaitHandle.WaitAny(_pacerWaitHandles, 50) == 1)
                            break;
                        continue;
                    }
                }

                try
                {
                    if (_disposed || token.IsCancellationRequested)
                        break;

                    // 若此資料封包已被快速重傳或已移除，跳過不再重複步調
                    if (!isParity && info.FirstSentTs != 0)
                        continue;

                    int packetLen = info.Length;
                    bool adaptiveLossActive = SupportsAdaptiveLossTransport;
                    bool recentLoss = IsRecentLossActive(out long lastLossTs);
                    if (!recentLoss)
                    {
                        if (lastLossTs != 0)
                            Interlocked.CompareExchange(ref _lastLossObservedTs, 0, lastLossTs);
                        Volatile.Write(ref _rtoBackoffScale, 1.0);
                        Volatile.Write(ref _hasRtoInLossEpisode, 0);
                        Volatile.Write(ref _rtoInLossEpisodeCount, 0);
                    }

                    double healthyPaceBps = Volatile.Read(ref _dynamicHealthyPaceBps);
                    if (recentLoss && !adaptiveLossActive)
                    {
                        healthyPaceBps = HealthyPaceBytesPerSec;
                        Volatile.Write(ref _dynamicHealthyPaceBps, healthyPaceBps);
                    }
                    else
                    {
                        float measuredMbps = ConsumeDeliveryBandwidthSampleMbps();
                        if (measuredMbps >= 35.0f)
                        {
                            healthyPaceBps = Math.Clamp(
                                Math.Max(healthyPaceBps, measuredMbps * 125_000.0 * 1.15),
                                HealthyPaceBytesPerSec,
                                MaxAdaptiveHealthyPaceBytesPerSec);
                            Volatile.Write(ref _dynamicHealthyPaceBps, healthyPaceBps);
                        }
                    }

                    double paceBytesPerSec;
                    double maxBurst;
                    if (adaptiveLossActive)
                    {
                        paceBytesPerSec = _congestionController.GetTargetPaceBytesPerSec(healthyPaceBps);
                        bool isDrain = _congestionController.State == WanCongestionState.Drain;
                        maxBurst = isDrain
                            ? PacingBurstBytes
                            : Math.Clamp(paceBytesPerSec * 0.003, PacingBurstBytes, MaxHealthyBurstBytes);
                    }
                    else
                    {
                        paceBytesPerSec = recentLoss
                            ? ComputeAdaptiveLossyPaceBps(healthyPaceBps)
                            : healthyPaceBps;
                        maxBurst = recentLoss
                            ? PacingBurstBytes
                            : Math.Clamp(paceBytesPerSec * 0.003, PacingBurstBytes, MaxHealthyBurstBytes);
                    }

                    long tokenNowTs = Stopwatch.GetTimestamp();
                    double elapsedSec = Math.Clamp(Stopwatch.GetElapsedTime(_lastTokenRefillTs, tokenNowTs).TotalSeconds, 0.0, 1.0);
                    _lastTokenRefillTs = tokenNowTs;

                    long incomingDebit = Interlocked.Exchange(ref _retransmitDebitBytes, 0);
                    if (incomingDebit > 0)
                        pendingDebitBytes = Math.Min(maxBurst, pendingDebitBytes + incomingDebit);

                    double available = Volatile.Read(ref _pacingTokensBytes) + (elapsedSec * paceBytesPerSec);
                    if (pendingDebitBytes > 0.0)
                    {
                        double paid = Math.Min(available, pendingDebitBytes);
                        available -= paid;
                        pendingDebitBytes -= paid;
                    }
                    double tokens = Math.Clamp(available, 0.0, maxBurst);

                    if (pendingDebitBytes > 0.0 || tokens < packetLen)
                    {
                        int curInflight;
                        lock (_videoLane.InFlightLock) curInflight = _videoLane.InFlightCount;
                        bool allowHealthyProbe = adaptiveLossActive
                            ? (_congestionController.State != WanCongestionState.Drain && _congestionController.LossEma < 0.02)
                            : !recentLoss;
                        if (allowHealthyProbe &&
                            pendingDebitBytes <= 0.0 &&
                            curInflight < 48 &&
                            Volatile.Read(ref _rtoContiguousRun) == 0 &&
                            Interlocked.Read(ref _totalPayloadBytesAcked) >= 128 * 1024 &&
                            Stopwatch.GetElapsedTime(_lastHealthyProbeTs, tokenNowTs).TotalMilliseconds >= 60.0)
                        {
                            _lastHealthyProbeTs = tokenNowTs;
                            healthyPaceBps = Math.Min(MaxAdaptiveHealthyPaceBytesPerSec, healthyPaceBps * 1.15);
                            Volatile.Write(ref _dynamicHealthyPaceBps, healthyPaceBps);
                            paceBytesPerSec = adaptiveLossActive
                                ? _congestionController.GetTargetPaceBytesPerSec(healthyPaceBps)
                                : healthyPaceBps;
                            maxBurst = Math.Clamp(paceBytesPerSec * 0.003, PacingBurstBytes, MaxHealthyBurstBytes);
                        }

                        for (int w = 0; w < 8 && (pendingDebitBytes > 0.0 || tokens < packetLen) && !token.IsCancellationRequested && !_disposed; w++)
                        {
                            double targetTokens = Math.Min(maxBurst, Math.Max(packetLen, paceBytesPerSec * 0.002));
                            double neededBytes = pendingDebitBytes + Math.Max(0.0, targetTokens - tokens);
                            double neededUs = (neededBytes * 1_000_000.0) / paceBytesPerSec;
                            if (neededUs < 400.0)
                                break;

                            long paceStartTs = Stopwatch.GetTimestamp();
                            _pacerTimer.WaitMicroseconds(Math.Min(neededUs, 8_000.0), token);
                            long sleptUs = (long)Stopwatch.GetElapsedTime(paceStartTs).TotalMicroseconds;
                            writePacingUs = sleptUs;
                            Interlocked.Exchange(ref _lastPacingWaitUs, sleptUs);
                            Interlocked.Add(ref _totalPacingWaitUs, sleptUs);

                            long afterWaitTs = Stopwatch.GetTimestamp();
                            double waitSec = Math.Clamp(Stopwatch.GetElapsedTime(_lastTokenRefillTs, afterWaitTs).TotalSeconds, 0.0, 1.0);
                            _lastTokenRefillTs = afterWaitTs;

                            long extraDebit = Interlocked.Exchange(ref _retransmitDebitBytes, 0);
                            if (extraDebit > 0)
                                pendingDebitBytes = Math.Min(maxBurst, pendingDebitBytes + extraDebit);

                            double availAfter = tokens + (waitSec * paceBytesPerSec);
                            if (pendingDebitBytes > 0.0)
                            {
                                double paidAfter = Math.Min(availAfter, pendingDebitBytes);
                                availAfter -= paidAfter;
                                pendingDebitBytes -= paidAfter;
                            }
                            tokens = Math.Clamp(availAfter, 0.0, maxBurst);
                        }
                    }
                    Volatile.Write(ref _pacingTokensBytes, Math.Max(0.0, tokens - packetLen));

                    if (!info.TryPin(out var sendBuf))
                        continue;

                    try
                    {
                        long nowTs = Stopwatch.GetTimestamp();
                        if (!isParity)
                        {
                            lock (_videoLane.InFlightLock)
                            {
                                if (_disposed || !ReferenceEquals(_videoLane.GetBySeqLocked(info.Seq), info))
                                    continue;
                                info.FirstSentTs = nowTs;
                                info.SentAtTs = nowTs;
                                if (Interlocked.Exchange(ref info.CountedWireInflight, 1) == 0)
                                    _videoLane.WireInFlightCount++;
                            }
                            _lastVideoSeqPaced = info.Seq;
                        }
                        else
                        {
                            info.FirstSentTs = nowTs;
                            info.SentAtTs = nowTs;
                        }

                        var (activeSock, activeRemoteEp, pathTag) = GetActiveTransportWithTag();
                        sendBuf[5] = pathTag;

                        long sockStartTs = Stopwatch.GetTimestamp();
                        try
                        {
                            activeSock.SendTo(sendBuf, 0, packetLen, SocketFlags.None, activeRemoteEp);
                            long sockUs = (long)Stopwatch.GetElapsedTime(sockStartTs).TotalMicroseconds;
                            Interlocked.Exchange(ref _lastSocketWriteUs, sockUs);
                            Interlocked.Add(ref _totalSocketWriteUs, sockUs);
                            Interlocked.Increment(ref _totalPacketsSent);
                            if (isParity)
                                Interlocked.Increment(ref _fecParityPacketsSent);
                            else
                                Interlocked.Add(ref _totalPayloadBytesSent, info.PayloadLength);
                            Interlocked.Add(ref _totalWireBytesSent, packetLen + UdpIpOverheadBytes);
                            RecordSocketSendSuccess();
                        }
                        catch (Exception ex) when ((ex is ObjectDisposedException || ex is SocketException) && !ReferenceEquals(activeSock, ActiveSocket))
                        {
                            var (retrySock, retryRemoteEp, retryTag) = GetActiveTransportWithTag();
                            sendBuf[5] = retryTag;
                            try
                            {
                                retrySock.SendTo(sendBuf, 0, packetLen, SocketFlags.None, retryRemoteEp);
                                long sockUs = (long)Stopwatch.GetElapsedTime(sockStartTs).TotalMicroseconds;
                                Interlocked.Exchange(ref _lastSocketWriteUs, sockUs);
                                Interlocked.Add(ref _totalSocketWriteUs, sockUs);
                                Interlocked.Increment(ref _totalPacketsSent);
                                if (isParity)
                                    Interlocked.Increment(ref _fecParityPacketsSent);
                                else
                                    Interlocked.Add(ref _totalPayloadBytesSent, info.PayloadLength);
                                Interlocked.Add(ref _totalWireBytesSent, packetLen + UdpIpOverheadBytes);
                                RecordSocketSendSuccess();
                            }
                            catch (Exception retryEx)
                            {
                                long sockUs = (long)Stopwatch.GetElapsedTime(sockStartTs).TotalMicroseconds;
                                Interlocked.Exchange(ref _lastSocketWriteUs, sockUs);
                                Interlocked.Add(ref _totalSocketWriteUs, sockUs);
                                RecordSocketSendError(retryEx);
                            }
                        }
                        catch (Exception ex)
                        {
                            long sockUs = (long)Stopwatch.GetElapsedTime(sockStartTs).TotalMicroseconds;
                            Interlocked.Exchange(ref _lastSocketWriteUs, sockUs);
                            Interlocked.Add(ref _totalSocketWriteUs, sockUs);
                            RecordSocketSendError(ex);
                        }
                    }
                    finally
                    {
                        info.Unpin();
                    }
                }
                finally
                {
                    info.Unpin(); // 釋放來自 _videoPaceChannel 或 _fecParityQueue 的 pin
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_disposed) Log.Warn($"[ReliableUDP] Pacer 異常: {ex.Message}");
        }
        finally
        {
            while (reader.TryRead(out var leftover))
                leftover.Unpin();
            while (_fecParityQueue.TryDequeue(out var leftoverParity))
            {
                Interlocked.Decrement(ref _fecParityQueueCount);
                leftoverParity.Unpin();
            }
        }
    }

    // ---------------- 讀取 (Read / ReadAsync) ----------------

    private async ValueTask<int> ReadFromLaneAsync(LaneState lane, Memory<byte> buffer, CancellationToken ct)
    {
        EnterCallerOrThrow();
        try
        {
            if (buffer.IsEmpty) return 0;

            while (true)
            {
                int copied = 0;
                lock (lane.RecvLock)
                {
                    if (_disposed)
                    {
                        if (lane.CurrentReadChunk is { } disposedCur && disposedCur.Buffer.Length > 0)
                            ArrayPool<byte>.Shared.Return(disposedCur.Buffer);
                        lane.CurrentReadChunk = null;
                        lane.CurrentReadOffset = 0;
                        return 0;
                    }

                    if (lane.CurrentReadChunk is { } cur && lane.CurrentReadOffset < cur.Length)
                    {
                        int available = cur.Length - lane.CurrentReadOffset;
                        copied = Math.Min(buffer.Length, available);
                        cur.Buffer.AsSpan(lane.CurrentReadOffset, copied).CopyTo(buffer.Span);
                        lane.CurrentReadOffset += copied;
                        if (lane.CurrentReadOffset >= cur.Length)
                        {
                            if (cur.Buffer.Length > 0)
                                ArrayPool<byte>.Shared.Return(cur.Buffer);
                            lane.CurrentReadChunk = null;
                            lane.CurrentReadOffset = 0;
                        }
                    }
                }
                if (copied > 0) return copied;

                try
                {
                    if (await lane.RecvChannel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                    {
                        if (lane.RecvChannel.Reader.TryRead(out var chunk))
                        {
                            if (chunk.Length == 0)
                            {
                                if (chunk.Buffer.Length > 0)
                                    ArrayPool<byte>.Shared.Return(chunk.Buffer);
                                return 0;
                            }
                            lock (lane.RecvLock)
                            {
                                if (_disposed)
                                {
                                    if (chunk.Buffer.Length > 0)
                                        ArrayPool<byte>.Shared.Return(chunk.Buffer);
                                    return 0;
                                }
                                lane.CurrentReadChunk = chunk;
                                lane.CurrentReadOffset = 0;
                            }
                            continue;
                        }
                    }
                    return 0;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    return 0;
                }
            }
        }
        finally
        {
            ExitCaller();
        }
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
        ReadFromLaneAsync(_videoLane, buffer, ct);

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        await ReadAsync(buffer.AsMemory(offset, count), ct).ConfigureAwait(false);

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override async Task FlushAsync(CancellationToken ct)
    {
        await FlushLaneAckAsync(_videoLane, ct).ConfigureAwait(false);
        if (IsDualLaneActive)
            await FlushLaneAckAsync(_ctrlLane, ct).ConfigureAwait(false);

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 2000 && !ct.IsCancellationRequested)
        {
            int pending;
            lock (_videoLane.InFlightLock) pending = _videoLane.InFlightCount;
            if (IsDualLaneActive)
            {
                lock (_ctrlLane.InFlightLock) pending += _ctrlLane.InFlightCount;
            }
            if (pending == 0) break;
            await Task.Delay(5, ct).ConfigureAwait(false);
        }
    }

    private async Task FlushLaneAckAsync(LaneState lane, CancellationToken ct)
    {
        bool sendAck;
        uint ackSeq;
        ulong sackMask;
        lock (lane.RecvLock)
        {
            sendAck = lane.HasReceivedAnyData;
            ackSeq = lane.NextExpectedRecvSeq;
            sackMask = _sackEnabled ? lane.ComputeSackMaskLocked(ackSeq) : 0UL;
            lane.PendingDataAckCount = 0;
        }
        if (sendAck)
        {
            await SendAckPacketAsync(lane.AckType, ackSeq, sackMask, ct).ConfigureAwait(false);
        }
    }

    public override void Flush() => FlushAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    // ---------------- 接收背景迴圈 ----------------

    private async Task ReceiveLoopAsync()
    {
        byte[] buffer = new byte[2048];
        EndPoint senderEp = new IPEndPoint(IPAddress.Any, 0);

        while (!_cts.IsCancellationRequested && !_disposed)
        {
            Task? resumeTask = null;
            CancellationToken epochToken;
            Socket activeSock;
            EndPoint activeRemoteEp;
            byte expectedTag;
            lock (_recvCoordLock)
            {
                if (_recvPauseRequested)
                {
                    _recvEnteredPauseTcs.TrySetResult();
                    resumeTask = _recvResumeTcs.Task;
                }
                activeSock = _socket;
                activeRemoteEp = _remoteEndPoint;
                expectedTag = EncodePathTag(_pathEpoch);
                epochToken = _recvEpochCts.Token;
            }

            if (resumeTask != null)
            {
                try { await resumeTask.WaitAsync(_cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            try
            {
                SocketReceiveFromResult firstResult;
                try
                {
                    firstResult = await activeSock.ReceiveFromAsync(buffer, SocketFlags.None, senderEp, epochToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!_cts.IsCancellationRequested && !_disposed)
                {
                    continue;
                }

                for (int batch = 0; batch < 32; batch++)
                {
                    int receivedBytes;
                    EndPoint remoteEp;
                    if (batch == 0)
                    {
                        receivedBytes = firstResult.ReceivedBytes;
                        remoteEp = firstResult.RemoteEndPoint;
                    }
                    else
                    {
                        if (_cts.IsCancellationRequested || _disposed || epochToken.IsCancellationRequested)
                            break;

                        bool pausedNow;
                        lock (_recvCoordLock)
                        {
                            pausedNow = _recvPauseRequested;
                            if (!pausedNow)
                            {
                                activeSock = _socket;
                                activeRemoteEp = _remoteEndPoint;
                                expectedTag = EncodePathTag(_pathEpoch);
                            }
                        }
                        if (pausedNow)
                            break;

                        int avail;
                        try { avail = activeSock.Available; }
                        catch { break; }
                        if (avail <= 0)
                            break;

                        EndPoint batchSenderEp = senderEp;
                        try
                        {
                            receivedBytes = activeSock.ReceiveFrom(buffer, 0, buffer.Length, SocketFlags.None, ref batchSenderEp);
                            remoteEp = batchSenderEp;
                        }
                        catch (SocketException sex) when (sex.SocketErrorCode == SocketError.WouldBlock)
                        {
                            break;
                        }
                    }

                    Interlocked.Exchange(ref _consecutiveRecvSocketErrors, 0);

                    if (ExternalDatagramInterceptor != null && remoteEp is IPEndPoint rawSenderIp)
                    {
                        IPEndPoint normIp = rawSenderIp.Address.IsIPv4MappedToIPv6
                            ? new IPEndPoint(rawSenderIp.Address.MapToIPv4(), rawSenderIp.Port)
                            : rawSenderIp;
                        try
                        {
                            if (ExternalDatagramInterceptor.Invoke(normIp, buffer.AsMemory(0, receivedBytes)))
                                continue;
                        }
                        catch { }
                    }

                    if (receivedBytes < HeaderSize) continue;

                    var span = buffer.AsSpan(0, receivedBytes);

                    // 殘留打洞探針 (Type 0x10 -> 0x11)
                    if (span.Length >= 5 && span[0] == 0x52 && span[1] == 0x44 && span[2] == 0x53 && span[3] == 0x4B && span[4] == 0x10)
                    {
                        if (EndPointMatches(remoteEp, activeRemoteEp) || AllowAlternatePairCheckResponses)
                        {
                            byte[] ackPkt = ArrayPool<byte>.Shared.Rent(span.Length);
                            try
                            {
                                span.CopyTo(ackPkt);
                                ackPkt[4] = 0x11;
                                await activeSock.SendToAsync(ackPkt.AsMemory(0, span.Length), SocketFlags.None, remoteEp, _cts.Token).ConfigureAwait(false);
                            }
                            catch { }
                            finally { ArrayPool<byte>.Shared.Return(ackPkt); }
                        }
                        continue;
                    }

                    // RDIC Connectivity Check / NominateRequest 補回（含 HMAC 驗證）
                    var postCtx = Volatile.Read(ref _postPunchContext);
                    ReadOnlySpan<byte> iceAuthKey = postCtx?.IceAuthKey ?? ReadOnlySpan<byte>.Empty;
                    if (IceCheckCodec.TryParse(span, iceAuthKey, out var iceMsg))
                    {
                        bool endpointAllowed = EndPointMatches(remoteEp, activeRemoteEp) || AllowAlternatePairCheckResponses;
                        if (postCtx != null &&
                            endpointAllowed &&
                            string.Equals(iceMsg.SessionId, postCtx.SessionId, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(iceMsg.SenderDeviceId, postCtx.RemoteDeviceId, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(iceMsg.ReceiverDeviceId, postCtx.SelfDeviceId, StringComparison.OrdinalIgnoreCase))
                        {
                            if (iceMsg.MessageType == IceCheckMessageType.CheckRequest ||
                                iceMsg.MessageType == IceCheckMessageType.NominateRequest)
                            {
                                bool peerSwitchDetected = false;
                                IPEndPoint? normalizedSwitchEp = null;

                                if (iceMsg.MessageType == IceCheckMessageType.NominateRequest &&
                                    remoteEp is IPEndPoint nomRemoteIp)
                                {
                                    normalizedSwitchEp = nomRemoteIp.Address.IsIPv4MappedToIPv6
                                        ? new IPEndPoint(nomRemoteIp.Address.MapToIPv4(), nomRemoteIp.Port)
                                        : nomRemoteIp;

                                    bool hasSwitchTag = HasRecoverySwitchTag(iceMsg);
                                    bool hasTargetEpoch = TryExtractRecoveryTargetEpoch(iceMsg, out uint targetEpoch);
                                    bool endpointChangedNow = !EndPointMatches(normalizedSwitchEp, activeRemoteEp);

                                    if (endpointChangedNow || (hasSwitchTag && (!hasTargetEpoch || targetEpoch > Volatile.Read(ref _pathEpoch))))
                                    {
                                        if (PeerNominatedSwitchObserved != null)
                                        {
                                            lock (_recvCoordLock)
                                            {
                                                if (!_recvPauseRequested)
                                                {
                                                    if (TryAdoptSameSocketPeerSwitchLocked(normalizedSwitchEp, iceMsg, hasTargetEpoch ? targetEpoch : null, out uint adoptedEpoch, out uint prevEpoch))
                                                    {
                                                        expectedTag = EncodePathTag(adoptedEpoch);
                                                        activeRemoteEp = normalizedSwitchEp;
                                                        peerSwitchDetected = true;
                                                        Log.Info($"[ReliableUDP] Eager peer switch synced before NominateAck: OldEpoch={prevEpoch} -> NewEpoch={adoptedEpoch}, Remote={normalizedSwitchEp}");
                                                    }
                                                }
                                                else
                                                {
                                                    peerSwitchDetected = true;
                                                }
                                            }
                                        }
                                        else
                                        {
                                            peerSwitchDetected = true;
                                        }
                                    }
                                }

                                var replyType = iceMsg.MessageType == IceCheckMessageType.NominateRequest
                                    ? IceCheckMessageType.NominateAck
                                    : IceCheckMessageType.CheckResponse;
                                byte[] iceAck = IceCheckCodec.Serialize(
                                    replyType,
                                    isControlling: postCtx.IsControlling,
                                    useCandidate: replyType == IceCheckMessageType.NominateAck,
                                    roleConflictRejected: false,
                                    attemptNumber: iceMsg.AttemptNumber,
                                    transactionId: iceMsg.TransactionId,
                                    tieBreaker: postCtx.TieBreaker,
                                    priority: iceMsg.Priority,
                                    observedEndPoint: remoteEp as IPEndPoint,
                                    sessionId: postCtx.SessionId,
                                    senderDeviceId: postCtx.SelfDeviceId,
                                    receiverDeviceId: postCtx.RemoteDeviceId,
                                    localCandidateId: postCtx.SelectedLocalCandidateId,
                                    remoteCandidateId: postCtx.SelectedRemoteCandidateId,
                                    pairId: postCtx.SelectedPairId,
                                    authKey: postCtx.IceAuthKey);
                                try { await activeSock.SendToAsync(iceAck, SocketFlags.None, remoteEp, _cts.Token).ConfigureAwait(false); } catch { }

                                if (peerSwitchDetected && normalizedSwitchEp != null)
                                {
                                    PeerNominatedSwitchObserved?.Invoke(normalizedSwitchEp, iceMsg);
                                }
                            }
                        }
                        continue;
                    }

                    if (!ParseHeader(span, out byte type, out byte flags, out uint seq, out uint ack, out ushort payloadLen))
                        continue;

                    if (!EndPointMatches(remoteEp, activeRemoteEp) || flags != expectedTag)
                    {
                        Interlocked.Increment(ref _rejectedStalePathPackets);
                        continue;
                    }

                    if (receivedBytes < HeaderSize + payloadLen) continue;

                    long nowTicks = DateTime.UtcNow.Ticks;
                    Volatile.Write(ref _lastPeerContactTs, Stopwatch.GetTimestamp());
                    Interlocked.Exchange(ref _lastSuccessfulRecvTicks, nowTicks);

                    switch (type)
                    {
                        case TypeData:
                        {
                            ProcessPeerAck(_videoLane, ack, 0UL, isExplicitAck: false);
                            var payloadSlice = span.Slice(HeaderSize, payloadLen);
                            List<FecRecoveredPacket>? lateFecRecovered = null;
                            if (SupportsUdpFec)
                            {
                                lateFecRecovered = new List<FecRecoveredPacket>(WanFecEngine.MaxGroupM);
                                _fecDecoder.OnDataPacketReceived(seq, payloadSlice, lateFecRecovered);
                            }
                            await ProcessIncomingLaneDataAsync(_videoLane, seq, payloadSlice, isFecRecovery: false).ConfigureAwait(false);
                            if (lateFecRecovered != null && lateFecRecovered.Count > 0)
                            {
                                for (int rIdx = 0; rIdx < lateFecRecovered.Count; rIdx++)
                                {
                                    var rec = lateFecRecovered[rIdx];
                                    try
                                    {
                                        Interlocked.Increment(ref _fecPacketsRecovered);
                                        await ProcessIncomingLaneDataAsync(_videoLane, rec.Seq, rec.Span, isFecRecovery: true).ConfigureAwait(false);
                                    }
                                    finally
                                    {
                                        rec.Dispose();
                                    }
                                }
                            }
                            break;
                        }

                        case TypeControlData:
                        {
                            ProcessPeerAck(_ctrlLane, ack, 0UL, isExplicitAck: false);
                            await ProcessIncomingLaneDataAsync(_ctrlLane, seq, span.Slice(HeaderSize, payloadLen), isFecRecovery: false).ConfigureAwait(false);
                            break;
                        }

                        case TypeFecParity:
                        {
                            if (!SupportsUdpFec)
                                break;

                            Interlocked.Increment(ref _fecParityPacketsReceived);
                            var recoveredList = new List<FecRecoveredPacket>(WanFecEngine.MaxGroupM);
                            bool parsedOk = _fecDecoder.OnParityPacketReceived(
                                span.Slice(HeaderSize, payloadLen),
                                recoveredList,
                                out bool unrecoverableBlock,
                                out uint unrecBaseSeq,
                                out int unrecGroupK);

                            if (parsedOk && recoveredList.Count > 0)
                            {
                                for (int rIdx = 0; rIdx < recoveredList.Count; rIdx++)
                                {
                                    var rec = recoveredList[rIdx];
                                    try
                                    {
                                        Interlocked.Increment(ref _fecPacketsRecovered);
                                        await ProcessIncomingLaneDataAsync(_videoLane, rec.Seq, rec.Span, isFecRecovery: true).ConfigureAwait(false);
                                    }
                                    finally
                                    {
                                        rec.Dispose();
                                    }
                                }
                            }
                            else
                            {
                                for (int rIdx = 0; rIdx < recoveredList.Count; rIdx++)
                                    recoveredList[rIdx].Dispose();
                            }

                            if (unrecoverableBlock && SupportsFastNackAndFrameBoundary)
                            {
                                await EmitImmediateFastNackForRangeAsync(unrecBaseSeq, unrecGroupK).ConfigureAwait(false);
                            }
                            break;
                        }

                        case TypeFastNack:
                        {
                            if (!SupportsFastNackAndFrameBoundary || payloadLen < 12)
                                break;

                            Interlocked.Increment(ref _fastNacksReceived);
                            ProcessPeerAck(_videoLane, ack, 0UL, isExplicitAck: false);
                            uint missingBaseSeq = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(HeaderSize, 4));
                            ulong missingMask = BinaryPrimitives.ReadUInt64BigEndian(span.Slice(HeaderSize + 4, 8));
                            ProcessIncomingFastNack(missingBaseSeq, missingMask);
                            break;
                        }

                        case TypeAck:
                        {
                            ulong sackMask = (_sackEnabled && payloadLen >= 8)
                                ? BinaryPrimitives.ReadUInt64BigEndian(span.Slice(HeaderSize, 8))
                                : 0UL;
                            ProcessPeerAck(_videoLane, ack, sackMask, isExplicitAck: true);
                            break;
                        }

                        case TypeControlAck:
                        {
                            ulong sackMask = (_sackEnabled && payloadLen >= 8)
                                ? BinaryPrimitives.ReadUInt64BigEndian(span.Slice(HeaderSize, 8))
                                : 0UL;
                            ProcessPeerAck(_ctrlLane, ack, sackMask, isExplicitAck: true);
                            break;
                        }

                        case TypePing:
                        {
                            ProcessPeerAck(_videoLane, ack, 0UL, isExplicitAck: false);
                            await SendControlPacketAsync(TypePong, seq, Volatile.Read(ref _videoLane.NextExpectedRecvSeq)).ConfigureAwait(false);
                            break;
                        }

                        case TypePong:
                        {
                            ProcessPeerAck(_videoLane, ack, 0UL, isExplicitAck: false);
                            Interlocked.Exchange(ref _lastHeartbeatAckTicks, nowTicks);
                            CompleteHeartbeatProbeIfMatches(seq);
                            break;
                        }

                        case TypeClose:
                        {
                            Volatile.Write(ref _remoteCloseReceived, true);
                            _videoLane.RecvChannel.Writer.TryComplete();
                            _ctrlLane.RecvChannel.Writer.TryComplete();
                            return;
                        }

                        case TypeAudioDatagram:
                        {
                            Interlocked.Increment(ref _audioDatagramsReceived);
                            var handler = Volatile.Read(ref _audioDatagramHandler);
                            if (handler != null && payloadLen > 0)
                            {
                                try
                                {
                                    handler(span.Slice(HeaderSize, payloadLen));
                                }
                                catch { }
                            }
                            break;
                        }
                    }
                }

                // 若處理完批次封包且 socket 已清空，立刻補送待確認之累積 ACK
                if (_videoLane.PendingDataAckCount > 0 && IsSocketReceiveEmpty())
                {
                    uint ackSeq;
                    ulong sackMask;
                    lock (_videoLane.RecvLock)
                    {
                        _videoLane.PendingDataAckCount = 0;
                        ackSeq = _videoLane.NextExpectedRecvSeq;
                        sackMask = _sackEnabled ? _videoLane.ComputeSackMaskLocked(ackSeq) : 0UL;
                    }
                    await SendAckPacketAsync(TypeAck, ackSeq, sackMask).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException)
            {
                if (_cts.IsCancellationRequested || _disposed) break;
                try { await Task.Delay(15, _cts.Token).ConfigureAwait(false); } catch { break; }
            }
            catch (SocketException sex)
            {
                RecordSocketRecvError(sex);
                if (!_disposed && !_cts.IsCancellationRequested)
                {
                    int consec = Volatile.Read(ref _consecutiveRecvSocketErrors);
                    if (consec <= 3 || consec % 20 == 0)
                        Log.Warn($"[ReliableUDP] 接收 Socket 異常 ({sex.SocketErrorCode}, consec={consec}): {sex.Message}");
                    if (IsFatalUdpSocketError(sex.SocketErrorCode))
                    {
                        try { await Task.Delay(50, _cts.Token).ConfigureAwait(false); } catch { break; }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_disposed)
                    Log.Warn($"[ReliableUDP] 接收異常: {ex.Message}");
            }
        }
    }

    private bool IsSocketReceiveEmpty()
    {
        try { return ActiveSocket.Available == 0; }
        catch { return true; }
    }

    private void RecordBandwidthSample(int wireLen, long nowTs)
    {
        lock (_bwLock)
        {
            if (_burstPacketCount == 0 || Stopwatch.GetElapsedTime(_burstLastAckTs, nowTs).TotalMilliseconds > 40.0)
            {
                _burstFirstAckTs = nowTs;
                _burstLastAckTs = nowTs;
                _burstWireBytes = wireLen;
                _burstPacketCount = 1;
            }
            else
            {
                _burstLastAckTs = nowTs;
                _burstWireBytes += wireLen;
                _burstPacketCount++;
                double spanMs = Stopwatch.GetElapsedTime(_burstFirstAckTs, _burstLastAckTs).TotalMilliseconds;
                if (_burstPacketCount >= 12 && spanMs >= 8.0)
                {
                    double mbps = Math.Clamp((_burstWireBytes * 8.0) / (spanMs * 1000.0), 0.1, 10_000.0);
                    _lastDeliverySampleMbps = mbps;
                    _lastDeliverySampleTs = nowTs;
                    double bps = mbps * 125_000.0;
                    double prevEst = Volatile.Read(ref _estimatedDeliveryBps);
                    double nextEst = prevEst <= 0.0 ? bps : (prevEst * 0.70 + bps * 0.30);
                    Volatile.Write(ref _estimatedDeliveryBps, nextEst);
                    if (Volatile.Read(ref _rtoContiguousRun) == 0)
                    {
                        double prevSteady = Volatile.Read(ref _steadyDeliveryBps);
                        double nextSteady = prevSteady <= 0.0 ? bps : (prevSteady * 0.70 + bps * 0.30);
                        Volatile.Write(ref _steadyDeliveryBps, nextSteady);
                        Interlocked.Increment(ref _steadyDeliverySampleCount);
                    }
                    if (!IsRecentLossActive(out _))
                    {
                        double prevPeak = Volatile.Read(ref _peakHealthyDeliveryBps);
                        double nextPeak = prevPeak <= 0.0 ? nextEst : Math.Max(prevPeak * 0.90, nextEst);
                        Volatile.Write(ref _peakHealthyDeliveryBps, nextPeak);
                    }

                    int curInflightSnap;
                    lock (_videoLane.InFlightLock) curInflightSnap = _videoLane.InFlightCount;
                    _congestionController.OnDeliverySample(
                        _burstWireBytes,
                        spanMs / 1000.0,
                        isAppLimited: curInflightSnap < 16 && _videoPaceChannel.Reader.Count == 0,
                        nowTs);

                    // 啟動下一個 8ms+ 量測視窗，兼顧抗 OS 瞬間微突發雜訊與高速爬升靈敏度
                    _burstFirstAckTs = nowTs;
                    _burstWireBytes = 0;
                    _burstPacketCount = 0;
                }
            }
        }
    }

    private void ProcessPeerAck(LaneState lane, uint ack, ulong sackMask, bool isExplicitAck)
    {
        uint highestAck = Volatile.Read(ref lane.HighestAckReceived);
        bool advancesCumulative = IsSeqBefore(highestAck, ack);
        if (!isExplicitAck && !advancesCumulative)
            return;

        if (isExplicitAck || advancesCumulative)
            Interlocked.Increment(ref _totalAcksReceived);

        long nowTs = Stopwatch.GetTimestamp();
        List<SentPacketInfo>? fastRetxTargets = null;

        if (advancesCumulative)
        {
            Volatile.Write(ref lane.HighestAckReceived, ack);
            Interlocked.Exchange(ref lane.DuplicateAckCount, 0);

            int removedCount = 0;
            bool anyRetriedAckedInBatch = false;
            bool anySackedInBatch = false;
            bool hasLatestCleanSample = false;
            uint latestCleanSeq = 0;
            long latestCleanFirstSentTs = 0;
            long latestSackCleanFirstSentTs = 0;
            SentPacketInfo? minRemainingInfo = null;

            lock (lane.InFlightLock)
            {
                uint s = lane.HeadSeq;
                while (IsSeqBefore(s, ack) && IsSeqBefore(s, lane.TailSeq))
                {
                    int idx = (int)(s & (uint)lane.Mask);
                    var info = lane.Slots[idx];
                    if (info != null && info.Seq == s)
                    {
                        lane.Slots[idx] = null;
                        lane.InFlightCount--;
                        if (Interlocked.Exchange(ref info.CountedWireInflight, 0) == 1)
                            lane.WireInFlightCount--;
                        removedCount++;

                        Interlocked.Increment(ref _uniquePacketsAcked);
                        int wireLen = info.Length + UdpIpOverheadBytes;
                        Interlocked.Add(ref _totalPayloadBytesAcked, info.PayloadLength);
                        Interlocked.Add(ref _totalWireBytesAcked, wireLen);

                        if (info.Retries > 0)
                        {
                            anyRetriedAckedInBatch = true;
                        }
                        else if (info.IsSacked)
                        {
                            anySackedInBatch = true;
                        }
                        else if (!anyRetriedAckedInBatch && !anySackedInBatch && removedCount <= 32)
                        {
                            RecordBandwidthSample(wireLen, nowTs);
                            if (info.FirstSentTs > 0 && (!hasLatestCleanSample || IsSeqBefore(latestCleanSeq, s)))
                            {
                                hasLatestCleanSample = true;
                                latestCleanSeq = s;
                                latestCleanFirstSentTs = info.FirstSentTs;
                            }
                        }

                        info.Unpin();
                    }
                    s = unchecked(s + 1);
                }

                while (lane.HeadSeq != lane.TailSeq && lane.Slots[(int)(lane.HeadSeq & (uint)lane.Mask)] == null)
                {
                    lane.HeadSeq = unchecked(lane.HeadSeq + 1);
                }

                if (lane.HeadSeq != lane.TailSeq)
                {
                    minRemainingInfo = lane.Slots[(int)(lane.HeadSeq & (uint)lane.Mask)];
                    if (minRemainingInfo != null && !lane.IsControlLane && SupportsFastNackAndFrameBoundary &&
                        (anyRetriedAckedInBatch || anySackedInBatch) &&
                        !minRemainingInfo.IsSacked && minRemainingInfo.FastRetransmitCount == 0 && minRemainingInfo.FirstSentTs > 0)
                    {
                        double curRtoMs = Volatile.Read(ref _rtoMs);
                        if (Stopwatch.GetElapsedTime(minRemainingInfo.SentAtTs, nowTs).TotalMilliseconds >= curRtoMs * 0.60)
                        {
                            double halfSrttMs = Math.Max(20.0, Volatile.Read(ref _srttMs) * 0.5);
                            minRemainingInfo.SentAtTs = nowTs - (long)(halfSrttMs * (Stopwatch.Frequency / 1000.0));
                        }
                    }
                }

                if (sackMask != 0UL)
                {
                    bool allowSackRttBw = !(anyRetriedAckedInBatch || anySackedInBatch || removedCount > 32);
                    MarkSackBitsLocked(lane, ack, sackMask, nowTs, allowSackRttBw, out latestSackCleanFirstSentTs);
                    CollectSackHolesLocked(lane, ack, sackMask, nowTs, dupCount: 0, ref fastRetxTargets);
                }
            }

            if (!lane.IsControlLane && removedCount > 0)
            {
                ReleaseVideoWindowSlots(removedCount);
            }

            if (!anyRetriedAckedInBatch && removedCount > 0)
            {
                Interlocked.Add(ref _cleanPacketsAckedSinceLoss, removedCount);
                if (!lane.IsControlLane)
                    _congestionController.OnPacketsCleanAcked(removedCount);
            }

            long rttSampleFirstSentTs = (anyRetriedAckedInBatch || anySackedInBatch || removedCount > 32)
                ? latestSackCleanFirstSentTs
                : Math.Max(latestCleanFirstSentTs, latestSackCleanFirstSentTs);
            if (rttSampleFirstSentTs > 0)
            {
                UpdateRttFromFirstSentTs(rttSampleFirstSentTs, nowTs);
            }

            if (!lane.IsControlLane)
            {
                UpdateDynamicVideoWindow();
                if (minRemainingInfo == null)
                {
                    Volatile.Write(ref _rtoContiguousRun, 0);
                }
                else
                {
                    int headRto = Math.Min(2000, Volatile.Read(ref _rtoMs) + (minRemainingInfo.Retries * 100));
                    long headSentTs = minRemainingInfo.SentAtTs;
                    if (headSentTs > 0 && removedCount <= 2 && Stopwatch.GetElapsedTime(headSentTs, nowTs).TotalMilliseconds >= headRto)
                        Interlocked.Increment(ref _rtoContiguousRun);
                    else
                        Volatile.Write(ref _rtoContiguousRun, 0);
                }
            }
        }
        else if (isExplicitAck && ack == highestAck)
        {
            int dup = Interlocked.Increment(ref lane.DuplicateAckCount);
            long latestSackCleanFirstSentTs = 0;
            lock (lane.InFlightLock)
            {
                if (sackMask != 0UL)
                {
                    MarkSackBitsLocked(lane, ack, sackMask, nowTs, allowRttBwSample: true, out latestSackCleanFirstSentTs);
                    CollectSackHolesLocked(lane, ack, sackMask, nowTs, dup, ref fastRetxTargets);
                }
                else
                {
                    var lostPkt = lane.GetBySeqLocked(ack);
                    if (lostPkt != null && lostPkt.FirstSentTs > 0)
                    {
                        bool shouldFast = dup == 3;
                        if (!shouldFast && dup >= 6 && dup % 6 == 0)
                        {
                            double retryCooldownMs = Math.Max(12.0, Volatile.Read(ref _srttMs) * 1.25);
                            if (Stopwatch.GetElapsedTime(lostPkt.SentAtTs, nowTs).TotalMilliseconds >= retryCooldownMs)
                                shouldFast = true;
                        }
                        if (shouldFast && lostPkt.TryPin(out _))
                        {
                            lostPkt.SentAtTs = nowTs;
                            lostPkt.RecordFastRetransmit(nowTs);
                            fastRetxTargets ??= new List<SentPacketInfo>(1);
                            fastRetxTargets.Add(lostPkt);
                        }
                    }
                }
            }

            if (latestSackCleanFirstSentTs > 0)
            {
                UpdateRttFromFirstSentTs(latestSackCleanFirstSentTs, nowTs);
            }
        }

        if (fastRetxTargets != null)
        {
            var (fastSock, fastRemoteEp, fastTag) = GetActiveTransportWithTag();
            foreach (var lostPkt in fastRetxTargets)
            {
                try
                {
                    if (lostPkt.TryPin(out var pktBuf))
                    {
                        try
                        {
                            lostPkt.IncrementRetries();
                            if (Interlocked.Exchange(ref lostPkt.CountedLost, 1) == 0)
                                Interlocked.Increment(ref _uniquePacketsLost);
                            Interlocked.Increment(ref _totalPacketLossCount);
                            Interlocked.Increment(ref _totalRetransmissions);
                            Interlocked.Increment(ref _totalFastRetransmits);
                            RecordLossObserved();
                            if (!lane.IsControlLane)
                                _congestionController.OnPacketLost(lostPkt.Seq, nowTs);
                            Interlocked.Add(ref _totalWireBytesSent, lostPkt.Length + UdpIpOverheadBytes);
                            if (!lane.IsControlLane)
                                Interlocked.Add(ref _retransmitDebitBytes, lostPkt.Length);
                            pktBuf[5] = fastTag;
                            fastSock.SendTo(pktBuf, 0, lostPkt.Length, SocketFlags.None, fastRemoteEp);
                            RecordSocketSendSuccess();
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            RecordSocketSendError(ex);
                        }
                        finally
                        {
                            lostPkt.Unpin();
                        }
                    }
                }
                finally
                {
                    lostPkt.Unpin(); // 釋放 CollectSackHolesLocked 所 pin 的引用
                }
            }
            if (!lane.IsControlLane)
                UpdateDynamicVideoWindow();
        }
    }

    private void UpdateRttFromFirstSentTs(long firstSentTs, long nowTs)
    {
        if (firstSentTs <= 0) return;
        double sampleRtt = Stopwatch.GetElapsedTime(firstSentTs, nowTs).TotalMilliseconds;
        if (sampleRtt <= 0 || sampleRtt >= 3000) return;

        double srtt = Volatile.Read(ref _srttMs);
        double rttVar = Volatile.Read(ref _rttVarMs);
        rttVar = (0.75 * rttVar) + (0.25 * Math.Abs(srtt - sampleRtt));
        srtt = (0.875 * srtt) + (0.125 * sampleRtt);
        int minRto = Math.Clamp((int)Math.Ceiling(srtt * 2.0 + 30.0), 65, 2000);
        int rto = Math.Clamp((int)Math.Ceiling(srtt + Math.Max(25.0, 4.0 * rttVar)), minRto, 2000);

        Volatile.Write(ref _rttVarMs, rttVar);
        Volatile.Write(ref _srttMs, srtt);
        Volatile.Write(ref _rtoMs, rto);
        _congestionController.OnRttSampleUs(srtt * 1000.0, nowTs);
    }

    private void MarkSackBitsLocked(LaneState lane, uint ack, ulong sackMask, long nowTs, bool allowRttBwSample, out long latestSackCleanFirstSentTs)
    {
        latestSackCleanFirstSentTs = 0;
        for (int i = 0; i < 64; i++)
        {
            if ((sackMask & (1UL << i)) == 0) continue;
            uint s = unchecked(ack + 1u + (uint)i);
            var info = lane.GetBySeqLocked(s);
            if (info != null && info.TryMarkSacked())
            {
                if (allowRttBwSample && info.Retries == 0)
                {
                    RecordBandwidthSample(info.Length + UdpIpOverheadBytes, nowTs);
                    if (info.FirstSentTs > 0)
                        latestSackCleanFirstSentTs = info.FirstSentTs;
                }
            }
        }
    }

    private void CollectSackHolesLocked(
        LaneState lane,
        uint ack,
        ulong sackMask,
        long nowTs,
        int dupCount,
        ref List<SentPacketInfo>? targets)
    {
        if (sackMask == 0UL) return;

        int highestBit = 63 - System.Numerics.BitOperations.LeadingZeroCount(sackMask);
        uint highestSacked = unchecked(ack + 1u + (uint)highestBit);
        double srttNow = Volatile.Read(ref _srttMs);
        double cooldownMs = Math.Max(12.0, srttNow * 1.25);
        int activeFecM = (!lane.IsControlLane && SupportsUdpFec) ? _congestionController.GetRecommendedFecParams().GroupM : 0;
        double fecSackHoldMs = activeFecM > 0 ? Math.Clamp(srttNow * 0.35, 6.0, 20.0) : 0.0;

        // 計算每個未 SACK 缺口前方已抵達的 SACK 封包總數（倒序累計以 O(W) 掃描取代 O(W^2)）
        int sackedAhead = 0;
        for (uint s = highestSacked; !IsSeqBefore(s, ack); s = unchecked(s - 1))
        {
            var info = lane.GetBySeqLocked(s);
            if (info == null) continue;

            if (info.IsSacked)
            {
                sackedAhead++;
                continue;
            }

            if (info.FirstSentTs == 0) continue;

            int events = info.IncrementDupOrSackEvent();
            bool hasEnoughEvidence = sackedAhead >= 3 || (s == ack && dupCount >= 3);
            if (!hasEnoughEvidence) continue;

            // If FEC is actively protecting this stream, give parity a brief grace window to arrive before firing 1st SACK FastRetx
            if (activeFecM > 0 && info.FastRetransmitCount == 0 &&
                Stopwatch.GetElapsedTime(info.FirstSentTs, nowTs).TotalMilliseconds < srttNow + fecSackHoldMs)
            {
                continue;
            }

            bool shouldFast = info.FastRetransmitCount == 0;
            if (!shouldFast && info.FastRetransmitCount < MaxSackFastRetransmitsPerPacket)
            {
                bool enoughEvents = events >= 3 || (s == ack && dupCount >= 6 && dupCount % 6 == 0);
                if (enoughEvents && Stopwatch.GetElapsedTime(info.LastFastRetransmitTs, nowTs).TotalMilliseconds >= cooldownMs)
                    shouldFast = true;
            }

            if (shouldFast && info.TryPin(out _))
            {
                info.SentAtTs = nowTs;
                info.RecordFastRetransmit(nowTs);
                targets ??= new List<SentPacketInfo>(4);
                targets.Add(info);
                if (targets.Count >= 4) break;
            }
        }

        if (targets is { Count: > 1 })
        {
            targets.Sort((a, b) => unchecked((int)(a.Seq - b.Seq)));
        }
    }

    private Task ProcessIncomingLaneDataAsync(LaneState lane, uint seq, ReadOnlySpan<byte> payloadSpan, bool isFecRecovery = false)
    {
        bool shouldSendAck = false;
        uint ackToSend = 0;
        ulong sackMaskToSend = 0;
        uint fastNackBase = 0;
        ulong fastNackMask = 0;
        bool wakeRtoForHoldoff = false;

        lock (lane.RecvLock)
        {
            lane.HasReceivedAnyData = true;
            uint nextExpected = lane.NextExpectedRecvSeq;

            if (seq == nextExpected)
            {
                EnqueueRecvChunk(lane, payloadSpan);
                lane.NextExpectedRecvSeq = unchecked(nextExpected + 1);

                bool drainedOutOfOrder = false;
                while (lane.OutOfOrderBuffer.Remove(lane.NextExpectedRecvSeq, out var cachedChunk))
                {
                    lane.RecvChannel.Writer.TryWrite(cachedChunk);
                    lane.NextExpectedRecvSeq = unchecked(lane.NextExpectedRecvSeq + 1);
                    drainedOutOfOrder = true;
                }

                if (!lane.IsControlLane && SupportsFastNackAndFrameBoundary)
                {
                    CleanupNackStateBeforeLocked(lane.NextExpectedRecvSeq);
                    if (drainedOutOfOrder && lane.OutOfOrderBuffer.Count > 0)
                    {
                        uint highestInWindow = lane.NextExpectedRecvSeq;
                        for (uint d = 1; d < 64; d++)
                        {
                            uint cand = unchecked(lane.NextExpectedRecvSeq + d);
                            if (lane.OutOfOrderBuffer.ContainsKey(cand))
                                highestInWindow = cand;
                        }
                        if (IsSeqBefore(lane.NextExpectedRecvSeq, highestInWindow))
                        {
                            CollectGapForFastNackLocked(
                                lane,
                                lane.NextExpectedRecvSeq,
                                highestInWindow,
                                out fastNackBase,
                                out fastNackMask,
                                out wakeRtoForHoldoff);
                        }
                    }
                }

                lane.PendingDataAckCount++;
                if (lane.IsControlLane || drainedOutOfOrder || lane.PendingDataAckCount >= 2 || IsSocketReceiveEmpty())
                {
                    lane.PendingDataAckCount = 0;
                    ackToSend = lane.NextExpectedRecvSeq;
                    sackMaskToSend = _sackEnabled ? lane.ComputeSackMaskLocked(ackToSend) : 0UL;
                    shouldSendAck = true;
                }
            }
            else if (IsSeqBefore(nextExpected, seq))
            {
                bool newlyBuffered = false;
                if (lane.OutOfOrderBuffer.Count < 4096 && !lane.OutOfOrderBuffer.ContainsKey(seq))
                {
                    byte[] copyBuf = payloadSpan.Length == 0 ? Array.Empty<byte>() : ArrayPool<byte>.Shared.Rent(payloadSpan.Length);
                    if (payloadSpan.Length > 0)
                        payloadSpan.CopyTo(copyBuf);
                    lane.OutOfOrderBuffer[seq] = new RecvChunk(copyBuf, payloadSpan.Length);
                    newlyBuffered = true;
                }

                if (!lane.IsControlLane && SupportsFastNackAndFrameBoundary)
                {
                    RemovePendingNackForSeq(seq);
                    if (newlyBuffered && !isFecRecovery)
                    {
                        CollectGapForFastNackLocked(
                            lane,
                            nextExpected,
                            seq,
                            out fastNackBase,
                            out fastNackMask,
                            out wakeRtoForHoldoff);
                    }
                }

                lane.PendingDataAckCount = 0;
                ackToSend = nextExpected;
                sackMaskToSend = _sackEnabled ? lane.ComputeSackMaskLocked(ackToSend) : 0UL;
                shouldSendAck = true;
            }
            else
            {
                lane.PendingDataAckCount = 0;
                ackToSend = nextExpected;
                sackMaskToSend = _sackEnabled ? lane.ComputeSackMaskLocked(ackToSend) : 0UL;
                shouldSendAck = true;
            }
        }

        if (wakeRtoForHoldoff)
            _rtoTimer.Wake();

        if (!shouldSendAck && fastNackMask == 0UL)
            return Task.CompletedTask;

        if (shouldSendAck && fastNackMask == 0UL)
            return SendAckPacketAsync(lane.AckType, ackToSend, sackMaskToSend);

        return SendAckAndFastNackAsync(lane.AckType, ackToSend, sackMaskToSend, shouldSendAck, fastNackBase, fastNackMask);
    }

    private async Task SendAckAndFastNackAsync(
        byte ackType,
        uint ackToSend,
        ulong sackMaskToSend,
        bool sendAck,
        uint fastNackBase,
        ulong fastNackMask)
    {
        if (sendAck)
            await SendAckPacketAsync(ackType, ackToSend, sackMaskToSend).ConfigureAwait(false);
        if (fastNackMask != 0UL)
            await SendFastNackPacketAsync(fastNackBase, fastNackMask).ConfigureAwait(false);
    }

    private void RemovePendingNackForSeq(uint seq)
    {
        lock (_nackLock)
        {
            _pendingNackHoldoffs.Remove(seq);
        }
    }

    private void CleanupNackStateBeforeLocked(uint nextExpected)
    {
        lock (_nackLock)
        {
            if (_pendingNackHoldoffs.Count > 0)
            {
                List<uint>? stale = null;
                foreach (var k in _pendingNackHoldoffs.Keys)
                {
                    if (IsSeqBefore(k, nextExpected))
                    {
                        stale ??= new List<uint>();
                        stale.Add(k);
                    }
                }
                if (stale != null)
                {
                    foreach (var k in stale) _pendingNackHoldoffs.Remove(k);
                }
            }

            if (_fastNackSentTs.Count > 0)
            {
                List<uint>? staleSent = null;
                foreach (var k in _fastNackSentTs.Keys)
                {
                    if (IsSeqBefore(k, nextExpected))
                    {
                        staleSent ??= new List<uint>();
                        staleSent.Add(k);
                    }
                }
                if (staleSent != null)
                {
                    foreach (var k in staleSent) _fastNackSentTs.Remove(k);
                }
            }
        }
    }

    private void CollectGapForFastNackLocked(
        LaneState lane,
        uint nextExpected,
        uint arrivedSeq,
        out uint baseSeq,
        out ulong mask,
        out bool wakeRtoForHoldoff)
    {
        uint dist = unchecked(arrivedSeq - nextExpected);
        if (dist > 64u)
        {
            baseSeq = unchecked(arrivedSeq - 32u);
            dist = 32u;
        }
        else
        {
            baseSeq = nextExpected;
        }

        mask = 0UL;
        wakeRtoForHoldoff = false;

        int span = (int)dist;
        if (span <= 0) return;

        long nowTs = Stopwatch.GetTimestamp();
        double antiSpamMs = Math.Max(Volatile.Read(ref _srttMs) * 0.5, 8.0);
        bool useFecHoldoff = SupportsUdpFec;
        double srttMs = Volatile.Read(ref _srttMs);

        lock (_nackLock)
        {
            for (int i = 0; i < span; i++)
            {
                uint missingSeq = unchecked(baseSeq + (uint)i);
                if (lane.OutOfOrderBuffer.ContainsKey(missingSeq))
                    continue;

                if (_fastNackSentTs.TryGetValue(missingSeq, out long lastSentTs) &&
                    Stopwatch.GetElapsedTime(lastSentTs, nowTs).TotalMilliseconds < antiSpamMs)
                {
                    continue;
                }

                if (useFecHoldoff && _fecDecoder.ShouldHoldOffNack(missingSeq, srttMs, out long holdDeadlineTs))
                {
                    if (_pendingNackHoldoffs.Count < 128 && !_pendingNackHoldoffs.ContainsKey(missingSeq))
                    {
                        _pendingNackHoldoffs[missingSeq] = holdDeadlineTs;
                        wakeRtoForHoldoff = true;
                    }
                    continue;
                }

                mask |= 1UL << i;
                if (_fastNackSentTs.Count < 256)
                    _fastNackSentTs[missingSeq] = nowTs;
            }
        }
    }

    private async Task EmitImmediateFastNackForRangeAsync(uint baseSeq, int count)
    {
        if (count <= 0 || !SupportsFastNackAndFrameBoundary) return;
        int clamped = Math.Min(count, 64);
        ulong mask = 0UL;
        long nowTs = Stopwatch.GetTimestamp();
        double antiSpamMs = Math.Max(Volatile.Read(ref _srttMs) * 0.5, 8.0);

        lock (_videoLane.RecvLock)
        {
            uint nextExp = _videoLane.NextExpectedRecvSeq;
            lock (_nackLock)
            {
                for (int i = 0; i < clamped; i++)
                {
                    uint s = unchecked(baseSeq + (uint)i);
                    _pendingNackHoldoffs.Remove(s);
                    if (IsSeqBefore(s, nextExp) || _videoLane.OutOfOrderBuffer.ContainsKey(s))
                        continue;
                    if (_fastNackSentTs.TryGetValue(s, out long prevTs) &&
                        Stopwatch.GetElapsedTime(prevTs, nowTs).TotalMilliseconds < antiSpamMs)
                        continue;

                    mask |= 1UL << i;
                    if (_fastNackSentTs.Count < 256)
                        _fastNackSentTs[s] = nowTs;
                }
            }
        }

        if (mask != 0UL)
        {
            await SendFastNackPacketAsync(baseSeq, mask).ConfigureAwait(false);
        }
    }

    private async Task FlushExpiredFastNacksAsync(long nowTs)
    {
        if (!SupportsFastNackAndFrameBoundary) return;

        uint baseSeq = 0;
        ulong mask = 0UL;
        double antiSpamMs = Math.Max(Volatile.Read(ref _srttMs) * 0.5, 8.0);

        lock (_videoLane.RecvLock)
        {
            uint nextExp = _videoLane.NextExpectedRecvSeq;
            lock (_nackLock)
            {
                if (_pendingNackHoldoffs.Count == 0) return;

                List<uint>? toRemove = null;
                List<uint>? readySeqs = null;

                foreach (var kv in _pendingNackHoldoffs)
                {
                    uint s = kv.Key;
                    if (IsSeqBefore(s, nextExp) || _videoLane.OutOfOrderBuffer.ContainsKey(s))
                    {
                        toRemove ??= new List<uint>();
                        toRemove.Add(s);
                        continue;
                    }

                    if (nowTs >= kv.Value)
                    {
                        toRemove ??= new List<uint>();
                        toRemove.Add(s);
                        if (!_fastNackSentTs.TryGetValue(s, out long prevTs) ||
                            Stopwatch.GetElapsedTime(prevTs, nowTs).TotalMilliseconds >= antiSpamMs)
                        {
                            readySeqs ??= new List<uint>();
                            readySeqs.Add(s);
                        }
                    }
                }

                if (toRemove != null)
                {
                    foreach (var s in toRemove) _pendingNackHoldoffs.Remove(s);
                }

                if (readySeqs != null && readySeqs.Count > 0)
                {
                    readySeqs.Sort((a, b) => unchecked((int)(a - b)));
                    baseSeq = readySeqs[0];
                    for (int i = 0; i < readySeqs.Count; i++)
                    {
                        uint diff = unchecked(readySeqs[i] - baseSeq);
                        if (diff >= 64) break;
                        mask |= 1UL << (int)diff;
                        if (_fastNackSentTs.Count < 256)
                            _fastNackSentTs[readySeqs[i]] = nowTs;
                    }
                }
            }
        }

        if (mask != 0UL)
        {
            await SendFastNackPacketAsync(baseSeq, mask).ConfigureAwait(false);
        }
    }

    private async Task SendFastNackPacketAsync(uint missingBaseSeq, ulong missingMask, CancellationToken ct = default)
    {
        if (!SupportsFastNackAndFrameBoundary || missingMask == 0UL) return;

        var (activeSock, activeRemoteEp, pathTag) = GetActiveTransportWithTag();
        uint ack = Volatile.Read(ref _videoLane.NextExpectedRecvSeq);
        const int totalLen = HeaderSize + 12;
        byte[] packet = ArrayPool<byte>.Shared.Rent(totalLen);
        WriteHeader(packet.AsSpan(0, HeaderSize), TypeFastNack, pathTag, 0, ack, 12);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(HeaderSize, 4), missingBaseSeq);
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(HeaderSize + 4, 8), missingMask);

        try
        {
            using var linkedCts = ct.CanBeCanceled && !ct.Equals(_cts.Token)
                ? CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct)
                : null;
            var sendCt = linkedCts?.Token ?? _cts.Token;
            await activeSock.SendToAsync(packet.AsMemory(0, totalLen), SocketFlags.None, activeRemoteEp, sendCt).ConfigureAwait(false);
            Interlocked.Increment(ref _fastNacksSent);
            RecordSocketSendSuccess();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RecordSocketSendError(ex);
        }
        catch { }
        finally
        {
            ArrayPool<byte>.Shared.Return(packet);
        }
    }

    private void ProcessIncomingFastNack(uint missingBaseSeq, ulong missingMask)
    {
        if (missingMask == 0UL) return;

        long nowTs = Stopwatch.GetTimestamp();
        double guardMs = Math.Max(Volatile.Read(ref _srttMs) * 0.5, 8.0);
        List<SentPacketInfo>? fastRetxTargets = null;

        lock (_videoLane.InFlightLock)
        {
            ulong remaining = missingMask;
            while (remaining != 0UL)
            {
                int bit = System.Numerics.BitOperations.TrailingZeroCount(remaining);
                remaining &= remaining - 1;

                uint targetSeq = unchecked(missingBaseSeq + (uint)bit);
                var info = _videoLane.GetBySeqLocked(targetSeq);
                if (info == null || info.IsSacked || info.FirstSentTs == 0)
                    continue;

                if (info.FastRetransmitCount >= 8)
                    continue;

                long refTs = info.LastFastRetransmitTs > 0 ? info.LastFastRetransmitTs : info.SentAtTs;
                if (refTs > 0 && Stopwatch.GetElapsedTime(refTs, nowTs).TotalMilliseconds < guardMs)
                    continue;

                if (info.TryPin(out _))
                {
                    info.SentAtTs = nowTs;
                    info.RecordFastRetransmit(nowTs);
                    fastRetxTargets ??= new List<SentPacketInfo>(4);
                    fastRetxTargets.Add(info);
                }
            }
        }

        if (fastRetxTargets != null)
        {
            var (fastSock, fastRemoteEp, fastTag) = GetActiveTransportWithTag();
            foreach (var lostPkt in fastRetxTargets)
            {
                try
                {
                    if (lostPkt.TryPin(out var pktBuf))
                    {
                        try
                        {
                            lostPkt.IncrementRetries();
                            if (Interlocked.Exchange(ref lostPkt.CountedLost, 1) == 0)
                                Interlocked.Increment(ref _uniquePacketsLost);
                            Interlocked.Increment(ref _totalPacketLossCount);
                            Interlocked.Increment(ref _totalRetransmissions);
                            Interlocked.Increment(ref _totalFastRetransmits);
                            RecordLossObserved();
                            _congestionController.OnPacketLost(lostPkt.Seq, nowTs);
                            Interlocked.Add(ref _totalWireBytesSent, lostPkt.Length + UdpIpOverheadBytes);
                            Interlocked.Add(ref _retransmitDebitBytes, lostPkt.Length);
                            pktBuf[5] = fastTag;
                            fastSock.SendTo(pktBuf, 0, lostPkt.Length, SocketFlags.None, fastRemoteEp);
                            RecordSocketSendSuccess();
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            RecordSocketSendError(ex);
                        }
                        finally
                        {
                            lostPkt.Unpin();
                        }
                    }
                }
                finally
                {
                    lostPkt.Unpin();
                }
            }

            UpdateDynamicVideoWindow();
            _rtoTimer.Wake();
        }
    }

    private static void EnqueueRecvChunk(LaneState lane, ReadOnlySpan<byte> payloadSpan)
    {
        if (payloadSpan.Length == 0)
        {
            lane.RecvChannel.Writer.TryWrite(new RecvChunk(Array.Empty<byte>(), 0));
            return;
        }

        byte[] pooled = ArrayPool<byte>.Shared.Rent(payloadSpan.Length);
        payloadSpan.CopyTo(pooled);
        if (!lane.RecvChannel.Writer.TryWrite(new RecvChunk(pooled, payloadSpan.Length)))
        {
            ArrayPool<byte>.Shared.Return(pooled);
        }
    }

    private async Task SendAckPacketAsync(byte ackType, uint ack, ulong sackMask, CancellationToken ct = default)
    {
        if (!_sackEnabled || sackMask == 0UL)
        {
            await SendControlPacketAsync(ackType, 0, ack, ct).ConfigureAwait(false);
            return;
        }

        var (activeSock, activeRemoteEp, pathTag) = GetActiveTransportWithTag();
        const int totalLen = HeaderSize + 8;
        byte[] packet = ArrayPool<byte>.Shared.Rent(totalLen);
        WriteHeader(packet.AsSpan(0, HeaderSize), ackType, pathTag, 0, ack, 8);
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(HeaderSize, 8), sackMask);
        try
        {
            using var linkedCts = ct.CanBeCanceled && !ct.Equals(_cts.Token)
                ? CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct)
                : null;
            var sendCt = linkedCts?.Token ?? _cts.Token;
            await activeSock.SendToAsync(packet.AsMemory(0, totalLen), SocketFlags.None, activeRemoteEp, sendCt).ConfigureAwait(false);
            RecordSocketSendSuccess();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RecordSocketSendError(ex);
        }
        catch { }
        finally
        {
            ArrayPool<byte>.Shared.Return(packet);
        }
    }

    private async Task SendControlPacketAsync(byte type, uint seq, uint ack, CancellationToken ct = default)
    {
        var (activeSock, activeRemoteEp, pathTag) = GetActiveTransportWithTag();
        byte[] packet = ArrayPool<byte>.Shared.Rent(HeaderSize);
        WriteHeader(packet.AsSpan(0, HeaderSize), type, pathTag, seq, ack, 0);
        try
        {
            using var linkedCts = ct.CanBeCanceled && !ct.Equals(_cts.Token)
                ? CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct)
                : null;
            var sendCt = linkedCts?.Token ?? _cts.Token;
            await activeSock.SendToAsync(packet.AsMemory(0, HeaderSize), SocketFlags.None, activeRemoteEp, sendCt).ConfigureAwait(false);
            RecordSocketSendSuccess();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RecordSocketSendError(ex);
        }
        catch { }
        finally
        {
            ArrayPool<byte>.Shared.Return(packet);
        }
    }

    private void CompleteHeartbeatProbeIfMatches(uint ackedProbeSeq)
    {
        TaskCompletionSource<double?>? tcsToComplete = null;
        double measuredRttMs = 0;
        lock (_heartbeatLock)
        {
            if (_pendingHeartbeatTcs != null &&
                ((ackedProbeSeq != 0 && ackedProbeSeq == _pendingHeartbeatProbeSeq) ||
                 (SuppressInternalKeepAlive && ackedProbeSeq == 0)))
            {
                measuredRttMs = Math.Max(0.05, Stopwatch.GetElapsedTime(_pendingHeartbeatSentTs).TotalMilliseconds);
                Volatile.Write(ref _lastHeartbeatRttMs, measuredRttMs);
                tcsToComplete = _pendingHeartbeatTcs;
                _pendingHeartbeatTcs = null;
            }
        }
        tcsToComplete?.TrySetResult(measuredRttMs);
    }

    public async Task<double?> SendHeartbeatProbeAsync(int timeoutMs, CancellationToken ct = default)
    {
        if (!TryEnterCaller()) return null;
        try
        {
            if (_cts.IsCancellationRequested) return null;

            uint probeSeq = Interlocked.Increment(ref _nextHeartbeatProbeSeq);
            if (probeSeq == 0) probeSeq = Interlocked.Increment(ref _nextHeartbeatProbeSeq);

            var tcs = new TaskCompletionSource<double?>(TaskCreationOptions.RunContinuationsAsynchronously);
            long sentTs = Stopwatch.GetTimestamp();
            lock (_heartbeatLock)
            {
                _pendingHeartbeatProbeSeq = probeSeq;
                _pendingHeartbeatSentTs = sentTs;
                _pendingHeartbeatTcs?.TrySetResult(null);
                _pendingHeartbeatTcs = tcs;
            }

            Interlocked.Exchange(ref _lastHeartbeatSentTicks, DateTime.UtcNow.Ticks);
            await SendControlPacketAsync(TypePing, probeSeq, Volatile.Read(ref _videoLane.NextExpectedRecvSeq), ct).ConfigureAwait(false);

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct);
            linkedCts.CancelAfter(Math.Max(50, timeoutMs));
            using var reg = linkedCts.Token.Register(() => tcs.TrySetResult(null));

            double? rtt = await tcs.Task.ConfigureAwait(false);
            if (rtt == null)
            {
                lock (_heartbeatLock)
                {
                    if (ReferenceEquals(_pendingHeartbeatTcs, tcs))
                        _pendingHeartbeatTcs = null;
                }
            }
            return rtt;
        }
        finally
        {
            ExitCaller();
        }
    }

    // ---------------- 路徑檢查暫停與原子切換 (PathEpoch) ----------------

    internal async Task<bool> PauseReceiveLoopForCheckAsync(int timeoutMs = 2000, CancellationToken ct = default)
    {
        if (!TryEnterCaller()) return false;
        try
        {
            if (_disposed || _cts.IsCancellationRequested) return false;
            CancellationTokenSource? lockCts = null;
            try
            {
                lockCts = ct.CanBeCanceled && !ct.Equals(_cts.Token)
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token)
                    : null;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            using (lockCts)
            {
                CancellationToken waitCt = lockCts?.Token ?? _cts.Token;
                try
                {
                    await _pathControlLock.WaitAsync(waitCt).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_disposed || _cts.IsCancellationRequested)
                {
                    return false;
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }

                bool holdLock = true;
                try
                {
                    var enteredTask = PauseReceiveLoopCore();
                    if (enteredTask == null || _disposed || _cts.IsCancellationRequested)
                    {
                        ResumeReceiveLoopCore();
                        return false;
                    }

                    using var ctsWait = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct);
                    ctsWait.CancelAfter(Math.Max(100, timeoutMs));
                    try
                    {
                        await enteredTask.WaitAsync(ctsWait.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        ResumeReceiveLoopCore();
                        return false;
                    }

                    if (_disposed || _cts.IsCancellationRequested)
                    {
                        ResumeReceiveLoopCore();
                        return false;
                    }

                    holdLock = false;
                    return true;
                }
                catch (ObjectDisposedException)
                {
                    ResumeReceiveLoopCore();
                    return false;
                }
                finally
                {
                    if (holdLock) _pathControlLock.Release();
                }
            }
        }
        finally
        {
            ExitCaller();
        }
    }

    internal void ResumeReceiveAfterCheck()
    {
        try
        {
            ResumeReceiveLoopCore();
        }
        finally
        {
            try { _pathControlLock.Release(); } catch { }
        }
    }

    private Task? PauseReceiveLoopCore()
    {
        CancellationTokenSource? toCancel = null;
        TaskCompletionSource enteredTcs;
        lock (_recvCoordLock)
        {
            if (_disposed || _cts.IsCancellationRequested) return null;
            if (!_recvPauseRequested)
            {
                _recvPauseRequested = true;
                _recvEnteredPauseTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _recvResumeTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                toCancel = _recvEpochCts;
            }
            enteredTcs = _recvEnteredPauseTcs;
        }
        try { toCancel?.Cancel(); } catch { }
        return enteredTcs.Task;
    }

    private void ResumeReceiveLoopCore()
    {
        CancellationTokenSource? oldCts = null;
        TaskCompletionSource? resumeTcs = null;
        lock (_recvCoordLock)
        {
            if (_recvPauseRequested)
            {
                oldCts = _recvEpochCts;
                bool ctsCanceled = _disposed;
                if (!ctsCanceled)
                {
                    try { ctsCanceled = _cts.IsCancellationRequested; }
                    catch (ObjectDisposedException) { ctsCanceled = true; }
                }
                _recvEpochCts = ctsCanceled
                    ? new CancellationTokenSource()
                    : CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                _recvPauseRequested = false;
                resumeTcs = _recvResumeTcs;
            }
        }
        try { oldCts?.Dispose(); } catch { }
        resumeTcs?.TrySetResult();
    }

    internal void EnsurePostPunchContext(IceStreamPostPunchContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Interlocked.CompareExchange(ref _postPunchContext, context, null);
    }

    internal static bool HasRecoverySwitchTag(IceCheckMessage msg)
    {
        static bool ContainsTag(string? s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            return s.Contains("#recheck-", StringComparison.Ordinal) ||
                   s.Contains("#s2-", StringComparison.Ordinal) ||
                   s.Contains("#s2a-", StringComparison.Ordinal) ||
                   s.Contains("#s3-", StringComparison.Ordinal) ||
                   s.Contains("#ep-", StringComparison.Ordinal);
        }
        return ContainsTag(msg.PairId) || ContainsTag(msg.LocalCandidateId);
    }

    internal static bool TryExtractRecoveryTargetEpoch(IceCheckMessage msg, out uint targetEpoch)
    {
        static bool TryParseFromString(string? s, out uint epoch)
        {
            epoch = 0;
            if (string.IsNullOrEmpty(s)) return false;
            string[] prefixes = { "#recheck-", "#s2a-", "#s2-", "#s3-", "#ep-" };
            uint best = 0;
            foreach (var p in prefixes)
            {
                int idx = s.IndexOf(p, StringComparison.Ordinal);
                while (idx >= 0)
                {
                    int start = idx + p.Length;
                    int end = start;
                    while (end < s.Length && char.IsDigit(s[end])) end++;
                    if (end > start && uint.TryParse(s.AsSpan(start, end - start), out uint parsed) && parsed > best)
                    {
                        best = parsed;
                    }
                    idx = s.IndexOf(p, start, StringComparison.Ordinal);
                }
            }
            if (best > 0)
            {
                epoch = best;
                return true;
            }
            return false;
        }

        if (TryParseFromString(msg.LocalCandidateId, out targetEpoch))
            return true;
        return TryParseFromString(msg.PairId, out targetEpoch);
    }

    private void RetagInFlightLane(LaneState lane, byte newTag, long nowTs)
    {
        lock (lane.InFlightLock)
        {
            for (uint s = lane.HeadSeq; IsSeqBefore(s, lane.TailSeq); s = unchecked(s + 1))
            {
                var info = lane.Slots[(int)(s & (uint)lane.Mask)];
                if (info == null || info.Seq != s) continue;
                if (info.TryPin(out var buf))
                {
                    try
                    {
                        if (buf.Length >= HeaderSize)
                            buf[5] = newTag;
                        if (info.SentAtTs != 0)
                            info.SentAtTs = nowTs;
                    }
                    finally { info.Unpin(); }
                }
            }
        }
    }

    private bool TryAdoptSameSocketPeerSwitchLocked(
        IPEndPoint normalizedNomIp,
        IceCheckMessage nomMsg,
        uint? targetEpoch,
        out uint adoptedEpoch,
        out uint previousEpoch)
    {
        previousEpoch = _pathEpoch;
        bool endpointChanged = !EndPointMatches(_remoteEndPoint, normalizedNomIp);
        if (!endpointChanged && (!targetEpoch.HasValue || targetEpoch.Value <= _pathEpoch))
        {
            adoptedEpoch = _pathEpoch;
            return false;
        }

        if (targetEpoch.HasValue)
        {
            if (targetEpoch.Value > _pathEpoch)
                adoptedEpoch = targetEpoch.Value;
            else if (targetEpoch.Value == _pathEpoch && endpointChanged)
                adoptedEpoch = _pathEpoch;
            else
                adoptedEpoch = _pathEpoch + 1;
        }
        else
        {
            adoptedEpoch = _pathEpoch + 1;
        }

        _remoteEndPoint = normalizedNomIp;
        _pathEpoch = adoptedEpoch;
        byte newTag = EncodePathTag(adoptedEpoch);

        var curCtx = Volatile.Read(ref _postPunchContext);
        if (curCtx != null)
        {
            Volatile.Write(ref _postPunchContext, new IceStreamPostPunchContext
            {
                SessionId = curCtx.SessionId,
                SelfDeviceId = curCtx.SelfDeviceId,
                RemoteDeviceId = curCtx.RemoteDeviceId,
                SelectedLocalCandidateId = string.IsNullOrWhiteSpace(nomMsg.RemoteCandidateId) ? curCtx.SelectedLocalCandidateId : nomMsg.RemoteCandidateId,
                SelectedRemoteCandidateId = string.IsNullOrWhiteSpace(nomMsg.LocalCandidateId) ? curCtx.SelectedRemoteCandidateId : nomMsg.LocalCandidateId,
                SelectedPairId = string.IsNullOrWhiteSpace(nomMsg.PairId) ? curCtx.SelectedPairId : nomMsg.PairId,
                IsControlling = curCtx.IsControlling,
                TieBreaker = curCtx.TieBreaker,
                IceAuthKey = curCtx.IceAuthKey
            });
        }

        Interlocked.Exchange(ref _consecutiveSendSocketErrors, 0);
        Interlocked.Exchange(ref _consecutiveRecvSocketErrors, 0);
        Volatile.Write(ref _lastSocketErrorCode, 0);
        Volatile.Write(ref _fatalSocketErrorOccurred, false);

        long nowTicks = DateTime.UtcNow.Ticks;
        long nowTs = Stopwatch.GetTimestamp();
        Volatile.Write(ref _lastPeerContactTs, nowTs);
        Interlocked.Exchange(ref _lastSuccessfulSendTicks, nowTicks);
        Interlocked.Exchange(ref _lastSuccessfulRecvTicks, nowTicks);
        Volatile.Write(ref _rtoContiguousRun, 0);
        Volatile.Write(ref _rtoBackoffScale, 1.0);
        Volatile.Write(ref _hasRtoInLossEpisode, 0);
        Volatile.Write(ref _rtoInLossEpisodeCount, 0);
        Interlocked.Exchange(ref _lastRtoBackoffTs, 0);
        Interlocked.Exchange(ref _retransmitDebitBytes, 0);
        Volatile.Write(ref _steadyDeliveryBps, 0.0);
        Interlocked.Exchange(ref _steadyDeliverySampleCount, 0);

        RetagInFlightLane(_videoLane, newTag, nowTs);
        RetagInFlightLane(_ctrlLane, newTag, nowTs);
        ResetFecAndTransportStateOnPathSwitch();

        return true;
    }

    private void ResetFecAndTransportStateOnPathSwitch()
    {
        _fecDecoder.Reset();
        _fecEncoder.Reset();
        _congestionController.ResetOnPathSwitch();
        lock (_nackLock)
        {
            _pendingNackHoldoffs.Clear();
            _fastNackSentTs.Clear();
        }
        while (_fecParityQueue.TryDequeue(out var staleParity))
        {
            Interlocked.Decrement(ref _fecParityQueueCount);
            staleParity.Unpin();
        }
    }

    internal async Task<uint> SwitchPathAsync(
        Socket newSocket,
        EndPoint newRemoteEndPoint,
        bool newOwnsSocket,
        IceStreamPostPunchContext? updatedPostPunchContext = null,
        bool callerAlreadyPausedReceive = false,
        CancellationToken ct = default,
        uint? targetEpoch = null)
    {
        bool ownsPathLock = callerAlreadyPausedReceive;
        try
        {
            ArgumentNullException.ThrowIfNull(newSocket);
            ArgumentNullException.ThrowIfNull(newRemoteEndPoint);
            EnterCallerOrThrow();
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!callerAlreadyPausedReceive)
                {
                    using var lockCts = ct.CanBeCanceled && !ct.Equals(_cts.Token)
                        ? CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token)
                        : null;
                    CancellationToken waitCt = lockCts?.Token ?? _cts.Token;
                    await _pathControlLock.WaitAsync(waitCt).ConfigureAwait(false);
                    ownsPathLock = true;
                }

                Socket? socketToDispose = null;
                uint newEpoch;
                try
                {
                    if (!callerAlreadyPausedReceive)
                    {
                        var enteredTask = PauseReceiveLoopCore();
                        if (enteredTask != null)
                        {
                            using var pauseCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, ct);
                            pauseCts.CancelAfter(2000);
                            try { await enteredTask.WaitAsync(pauseCts.Token).ConfigureAwait(false); } catch { }
                        }
                    }

                    CancellationTokenSource? oldEpochCts;
                    TaskCompletionSource resumeTcs;
                    lock (_recvCoordLock)
                    {
                        if (_disposed) throw new ObjectDisposedException(nameof(ReliableUdpStream));

                        Socket oldSocket = _socket;
                        bool oldOwns = _ownsSocket;
                        bool sameSocket = ReferenceEquals(newSocket, oldSocket);
                        bool alreadySyncedSameSocket = sameSocket &&
                            EndPointMatches(_remoteEndPoint, newRemoteEndPoint) &&
                            targetEpoch.HasValue &&
                            _pathEpoch >= targetEpoch.Value;

                        if (!sameSocket)
                        {
                            ConfigureUdpSocket(newSocket);
                            _socket = newSocket;
                            _ownsSocket = newOwnsSocket;
                            if (oldOwns)
                                socketToDispose = oldSocket;
                        }
                        else
                        {
                            _ownsSocket = newOwnsSocket;
                        }

                        bool epChanged = !EndPointMatches(_remoteEndPoint, newRemoteEndPoint);
                        _remoteEndPoint = newRemoteEndPoint;
                        if (updatedPostPunchContext != null)
                        {
                            Volatile.Write(ref _postPunchContext, updatedPostPunchContext);
                        }

                        if (alreadySyncedSameSocket)
                        {
                            newEpoch = _pathEpoch;
                        }
                        else
                        {
                            if (targetEpoch.HasValue)
                            {
                                if (targetEpoch.Value > _pathEpoch)
                                    newEpoch = targetEpoch.Value;
                                else if (targetEpoch.Value == _pathEpoch && (!sameSocket || epChanged))
                                    newEpoch = _pathEpoch;
                                else
                                    newEpoch = _pathEpoch + 1;
                            }
                            else
                            {
                                newEpoch = _pathEpoch + 1;
                            }

                            _pathEpoch = newEpoch;
                            byte newTag = EncodePathTag(newEpoch);

                            Interlocked.Exchange(ref _consecutiveSendSocketErrors, 0);
                            Interlocked.Exchange(ref _consecutiveRecvSocketErrors, 0);
                            Volatile.Write(ref _lastSocketErrorCode, 0);
                            Volatile.Write(ref _fatalSocketErrorOccurred, false);

                            long nowTicks = DateTime.UtcNow.Ticks;
                            long nowTs = Stopwatch.GetTimestamp();
                            Volatile.Write(ref _lastPeerContactTs, nowTs);
                            Interlocked.Exchange(ref _lastSuccessfulSendTicks, nowTicks);
                            Interlocked.Exchange(ref _lastSuccessfulRecvTicks, nowTicks);
                            Volatile.Write(ref _rtoContiguousRun, 0);
                            Volatile.Write(ref _rtoBackoffScale, 1.0);
                            Volatile.Write(ref _hasRtoInLossEpisode, 0);
                            Volatile.Write(ref _rtoInLossEpisodeCount, 0);
                            Interlocked.Exchange(ref _lastRtoBackoffTs, 0);
                            Interlocked.Exchange(ref _retransmitDebitBytes, 0);
                            Volatile.Write(ref _steadyDeliveryBps, 0.0);
                            Interlocked.Exchange(ref _steadyDeliverySampleCount, 0);

                            RetagInFlightLane(_videoLane, newTag, nowTs);
                            RetagInFlightLane(_ctrlLane, newTag, nowTs);
                            ResetFecAndTransportStateOnPathSwitch();
                        }

                        oldEpochCts = _recvEpochCts;
                        _recvEpochCts = _cts.IsCancellationRequested
                            ? new CancellationTokenSource()
                            : CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                        _recvPauseRequested = false;
                        resumeTcs = _recvResumeTcs;
                    }

                    try { oldEpochCts?.Dispose(); } catch { }
                    resumeTcs.TrySetResult();

                    if (socketToDispose != null)
                    {
                        try { socketToDispose.Dispose(); } catch { }
                    }

                    uint videoAckSeq;
                    ulong videoSackMask;
                    lock (_videoLane.RecvLock)
                    {
                        videoAckSeq = _videoLane.NextExpectedRecvSeq;
                        videoSackMask = _sackEnabled ? _videoLane.ComputeSackMaskLocked(videoAckSeq) : 0UL;
                    }
                    await SendAckPacketAsync(TypeAck, videoAckSeq, videoSackMask, ct).ConfigureAwait(false);

                    if (IsDualLaneActive)
                    {
                        uint ctrlAckSeq;
                        ulong ctrlSackMask;
                        lock (_ctrlLane.RecvLock)
                        {
                            ctrlAckSeq = _ctrlLane.NextExpectedRecvSeq;
                            ctrlSackMask = _sackEnabled ? _ctrlLane.ComputeSackMaskLocked(ctrlAckSeq) : 0UL;
                        }
                        await SendAckPacketAsync(TypeControlAck, ctrlAckSeq, ctrlSackMask, ct).ConfigureAwait(false);
                    }

                    await ResendInFlightLaneOnSwitchAsync(_ctrlLane).ConfigureAwait(false);
                    await ResendInFlightLaneOnSwitchAsync(_videoLane).ConfigureAwait(false);

                    Log.Info($"[ReliableUDP] Path switched atomically: PathEpoch={newEpoch}, Local={LocalEndPoint}, Remote={newRemoteEndPoint}, RequeuedInflight={CurrentInflightPackets}");
                    return newEpoch;
                }
                finally
                {
                    ResumeReceiveLoopCore();
                }
            }
            finally
            {
                ExitCaller();
            }
        }
        finally
        {
            if (callerAlreadyPausedReceive)
            {
                try { ResumeReceiveLoopCore(); } catch { }
            }
            if (ownsPathLock)
            {
                try { _pathControlLock.Release(); } catch { }
            }
        }
    }

    private async Task ResendInFlightLaneOnSwitchAsync(LaneState lane)
    {
        var pending = new List<SentPacketInfo>();
        lock (lane.InFlightLock)
        {
            for (uint s = lane.HeadSeq; IsSeqBefore(s, lane.TailSeq); s = unchecked(s + 1))
            {
                var info = lane.Slots[(int)(s & (uint)lane.Mask)];
                if (info == null || info.Seq != s || info.IsSacked || info.FirstSentTs == 0) continue;
                if (info.TryPin(out _))
                    pending.Add(info);
            }
        }

        if (pending.Count == 0) return;

        var (sockNow, remoteNow, tagNow) = GetActiveTransportWithTag();
        long nowTs = Stopwatch.GetTimestamp();
        foreach (var info in pending)
        {
            try
            {
                if (_cts.IsCancellationRequested || _disposed) break;
                if (info.TryPin(out var buf))
                {
                    try
                    {
                        buf[5] = tagNow;
                        info.SentAtTs = nowTs;
                        await sockNow.SendToAsync(buf.AsMemory(0, info.Length), SocketFlags.None, remoteNow, _cts.Token).ConfigureAwait(false);
                        RecordSocketSendSuccess();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        RecordSocketSendError(ex);
                    }
                    finally { info.Unpin(); }
                }
            }
            finally
            {
                info.Unpin();
            }
        }
    }

    // ---------------- 逾時重傳專用迴圈 (單調 Stopwatch + SACK 過濾 + 批量恢復) ----------------

    private void RetransmitLoop()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested && !_disposed)
        {
            try
            {
                long checkTs = Stopwatch.GetTimestamp();
                int baseRtoNow = Volatile.Read(ref _rtoMs);
                double nextWaitUs = ComputeNextDeadlineUs(checkTs, baseRtoNow);

                if (!_rtoTimer.WaitMicroseconds(nextWaitUs, token))
                    break;

                bool recvPaused;
                lock (_recvCoordLock) { recvPaused = _recvPauseRequested; }
                if (recvPaused) continue;

                long nowTs = Stopwatch.GetTimestamp();
                int baseRto = Volatile.Read(ref _rtoMs);

                if (SupportsFastNackAndFrameBoundary)
                    FlushExpiredFastNacksSync(nowTs);

                if (ProcessLaneRto(_ctrlLane, nowTs, baseRto, maxBurst: 8))
                    return;

                if (ProcessLaneRto(_videoLane, nowTs, baseRto, maxBurst: 4))
                    return;
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private double ComputeNextDeadlineUs(long nowTs, int baseRtoMs)
    {
        double minDeadlineUs = double.MaxValue;

        minDeadlineUs = Math.Min(minDeadlineUs, ComputeLaneMinDeadlineUs(_ctrlLane, nowTs, baseRtoMs));
        minDeadlineUs = Math.Min(minDeadlineUs, ComputeLaneMinDeadlineUs(_videoLane, nowTs, baseRtoMs));

        if (SupportsFastNackAndFrameBoundary)
        {
            lock (_nackLock)
            {
                foreach (var kv in _pendingNackHoldoffs)
                {
                    double remUs = kv.Value <= nowTs
                        ? 500.0
                        : Stopwatch.GetElapsedTime(nowTs, kv.Value).TotalMicroseconds;
                    if (remUs < minDeadlineUs)
                        minDeadlineUs = remUs;
                }
            }
        }

        if (minDeadlineUs == double.MaxValue)
            return 25_000.0;

        return Math.Clamp(minDeadlineUs, 500.0, 20_000.0);
    }

    private static double ComputeLaneMinDeadlineUs(LaneState lane, long nowTs, int baseRtoMs)
    {
        double minUs = double.MaxValue;
        lock (lane.InFlightLock)
        {
            if (lane.InFlightCount == 0) return minUs;
            for (uint s = lane.HeadSeq; IsSeqBefore(s, lane.TailSeq); s = unchecked(s + 1))
            {
                var info = lane.Slots[(int)(s & (uint)lane.Mask)];
                if (info == null || info.Seq != s || info.IsSacked || info.FirstSentTs == 0)
                    continue;
                int rtoAttempts = Math.Max(0, info.Retries - info.FastRetransmitCount);
                int pktRtoMs = Math.Min(2000, baseRtoMs * (1 << Math.Min(4, rtoAttempts)));
                double elapsedUs = Stopwatch.GetElapsedTime(info.SentAtTs, nowTs).TotalMicroseconds;
                double remUs = (pktRtoMs * 1000.0) - elapsedUs;
                if (remUs < minUs)
                    minUs = remUs;
                break;
            }
        }
        return minUs;
    }

    private void FlushExpiredFastNacksSync(long nowTs)
    {
        uint baseSeq = 0;
        ulong mask = 0UL;
        double antiSpamMs = Math.Max(Volatile.Read(ref _srttMs) * 0.5, 8.0);

        lock (_videoLane.RecvLock)
        {
            uint nextExp = _videoLane.NextExpectedRecvSeq;
            lock (_nackLock)
            {
                if (_pendingNackHoldoffs.Count == 0) return;

                List<uint>? toRemove = null;
                List<uint>? readySeqs = null;

                foreach (var kv in _pendingNackHoldoffs)
                {
                    uint s = kv.Key;
                    if (IsSeqBefore(s, nextExp) || _videoLane.OutOfOrderBuffer.ContainsKey(s))
                    {
                        toRemove ??= new List<uint>();
                        toRemove.Add(s);
                        continue;
                    }

                    if (nowTs >= kv.Value)
                    {
                        toRemove ??= new List<uint>();
                        toRemove.Add(s);
                        if (!_fastNackSentTs.TryGetValue(s, out long prevTs) ||
                            Stopwatch.GetElapsedTime(prevTs, nowTs).TotalMilliseconds >= antiSpamMs)
                        {
                            readySeqs ??= new List<uint>();
                            readySeqs.Add(s);
                        }
                    }
                }

                if (toRemove != null)
                {
                    foreach (var s in toRemove) _pendingNackHoldoffs.Remove(s);
                }

                if (readySeqs != null && readySeqs.Count > 0)
                {
                    readySeqs.Sort((a, b) => unchecked((int)(a - b)));
                    baseSeq = readySeqs[0];
                    for (int i = 0; i < readySeqs.Count; i++)
                    {
                        uint diff = unchecked(readySeqs[i] - baseSeq);
                        if (diff >= 64) break;
                        mask |= 1UL << (int)diff;
                        if (_fastNackSentTs.Count < 256)
                            _fastNackSentTs[readySeqs[i]] = nowTs;
                    }
                }
            }
        }

        if (mask != 0UL)
        {
            var (activeSock, activeRemoteEp, pathTag) = GetActiveTransportWithTag();
            uint ack = Volatile.Read(ref _videoLane.NextExpectedRecvSeq);
            const int totalLen = HeaderSize + 12;
            byte[] packet = ArrayPool<byte>.Shared.Rent(totalLen);
            WriteHeader(packet.AsSpan(0, HeaderSize), TypeFastNack, pathTag, 0, ack, 12);
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(HeaderSize, 4), baseSeq);
            BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(HeaderSize + 4, 8), mask);
            try
            {
                activeSock.SendTo(packet, 0, totalLen, SocketFlags.None, activeRemoteEp);
                Interlocked.Increment(ref _fastNacksSent);
                RecordSocketSendSuccess();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RecordSocketSendError(ex);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(packet);
            }
        }
    }

    private bool ProcessLaneRto(LaneState lane, long nowTs, int baseRto, int maxBurst)
    {
        List<SentPacketInfo>? fastRetx = null;
        List<SentPacketInfo>? timedOut = null;
        SentPacketInfo? oldestInfo = null;
        int inflightCount;
        int dupAcks = Volatile.Read(ref lane.DuplicateAckCount);

        lock (lane.InFlightLock)
        {
            inflightCount = lane.InFlightCount;
            if (inflightCount == 0) return false;

            bool hasSackHoleRange = false;
            uint highestSackedSeq = lane.HeadSeq;
            int totalSackedInWindow = 0;
            if (_sackEnabled)
            {
                for (uint s = lane.HeadSeq; IsSeqBefore(s, lane.TailSeq); s = unchecked(s + 1))
                {
                    var info = lane.Slots[(int)(s & (uint)lane.Mask)];
                    if (info != null && info.Seq == s && info.IsSacked)
                    {
                        hasSackHoleRange = true;
                        highestSackedSeq = s;
                        totalSackedInWindow++;
                    }
                }
            }

            double srttForCooldown = Volatile.Read(ref _srttMs);
            double fastCooldownMs = (!lane.IsControlLane && SupportsFastNackAndFrameBoundary)
                ? Math.Clamp(srttForCooldown * 0.70, 12.0, 65.0)
                : Math.Max(12.0, srttForCooldown * 1.25);
            int sackedSeenBefore = 0;

            for (uint s = lane.HeadSeq; IsSeqBefore(s, lane.TailSeq); s = unchecked(s + 1))
            {
                var info = lane.Slots[(int)(s & (uint)lane.Mask)];
                if (info == null || info.Seq != s) continue;
                if (info.IsSacked)
                {
                    sackedSeenBefore++;
                    continue;
                }
                if (info.FirstSentTs == 0) continue; // 尚在步調佇列等待初次送出

                oldestInfo ??= info;
                bool isFirstUnacked = ReferenceEquals(oldestInfo, info);
                bool insideSackGap = hasSackHoleRange && IsSeqBefore(info.Seq, highestSackedSeq);

                // 無 SACK 證據指出後方封包已抵達時，僅針對最舊左緣 (head) 探測 1 包，避免排隊延遲引爆全視窗 RTO 風暴
                if (!isFirstUnacked && !insideSackGap)
                    break;

                // 視窗飽和或無新 ACK 抵達時，由 RetransmitLoop 直接對已達冷卻且具備 >=3 SACK/DupAck 證據的缺口觸發快速重傳
                if (!lane.IsControlLane && _sackEnabled && (insideSackGap || isFirstUnacked) && info.FastRetransmitCount < MaxSackFastRetransmitsPerPacket)
                {
                    int sackedAhead = totalSackedInWindow - sackedSeenBefore;
                    bool atSackHorizonEdge = SupportsFastNackAndFrameBoundary && info.FastRetransmitCount == 0 && sackedAhead >= 1 && unchecked(info.Seq - lane.HeadSeq) >= 56u;
                    bool alreadyRetriedInGap = SupportsFastNackAndFrameBoundary && info.FastRetransmitCount >= 1 && (sackedAhead >= 1 || isFirstUnacked);
                    if ((insideSackGap && (sackedAhead >= 3 || atSackHorizonEdge || alreadyRetriedInGap)) || (isFirstUnacked && (dupAcks >= 3 || alreadyRetriedInGap)))
                    {
                        double effCooldownMs = (isFirstUnacked && !insideSackGap)
                            ? Math.Clamp(srttForCooldown * 1.10, 20.0, 100.0)
                            : fastCooldownMs;
                        long refTs = info.LastFastRetransmitTs > 0 ? info.LastFastRetransmitTs : info.SentAtTs;
                        if (refTs > 0 && Stopwatch.GetElapsedTime(refTs, nowTs).TotalMilliseconds >= effCooldownMs)
                        {
                            if (info.TryPin(out _))
                            {
                                info.SentAtTs = nowTs;
                                info.RecordFastRetransmit(nowTs);
                                fastRetx ??= new List<SentPacketInfo>(4);
                                fastRetx.Add(info);
                                if ((fastRetx.Count + (timedOut?.Count ?? 0)) >= maxBurst) break;
                                continue;
                            }
                        }
                    }
                }

                long sentTs = info.SentAtTs;
                int rtoAttempts = Math.Max(0, info.Retries - info.FastRetransmitCount);
                int pktRto = Math.Min(2000, baseRto * (1 << Math.Min(4, rtoAttempts)));
                if (Stopwatch.GetElapsedTime(sentTs, nowTs).TotalMilliseconds >= pktRto)
                {
                    if (info.TryPin(out _))
                    {
                        timedOut ??= new List<SentPacketInfo>(4);
                        timedOut.Add(info);
                        if (!hasSackHoleRange || (timedOut.Count + (fastRetx?.Count ?? 0)) >= maxBurst) break;
                    }
                }
                else if (isFirstUnacked && !insideSackGap)
                {
                    break;
                }
            }
        }

        if (fastRetx != null)
        {
            var (fastSock, fastRemoteEp, fastTag) = GetActiveTransportWithTag();
            foreach (var info in fastRetx)
            {
                try
                {
                    if (_cts.IsCancellationRequested || _disposed) continue;
                    if (info.TryPin(out var pktBuf))
                    {
                        try
                        {
                            info.IncrementRetries();
                            if (Interlocked.Exchange(ref info.CountedLost, 1) == 0)
                                Interlocked.Increment(ref _uniquePacketsLost);
                            Interlocked.Increment(ref _totalPacketLossCount);
                            Interlocked.Increment(ref _totalRetransmissions);
                            Interlocked.Increment(ref _totalFastRetransmits);
                            RecordLossObserved();
                            if (!lane.IsControlLane)
                                _congestionController.OnPacketLost(info.Seq, nowTs);
                            Interlocked.Add(ref _totalWireBytesSent, info.Length + UdpIpOverheadBytes);
                            if (!lane.IsControlLane)
                                Interlocked.Add(ref _retransmitDebitBytes, info.Length);
                            pktBuf[5] = fastTag;
                            fastSock.SendTo(pktBuf, 0, info.Length, SocketFlags.None, fastRemoteEp);
                            RecordSocketSendSuccess();
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            RecordSocketSendError(ex);
                        }
                        finally
                        {
                            info.Unpin();
                        }
                    }
                }
                finally
                {
                    info.Unpin();
                }
            }
            if (!lane.IsControlLane)
                UpdateDynamicVideoWindow();
        }

        if (timedOut == null || timedOut.Count == 0)
            return false;

        var (rtxSock, rtxRemoteEp, rtxTag) = GetActiveTransportWithTag();
        bool deadDisconnected = false;

        if (!lane.IsControlLane)
        {
            bool preserveNonCongestive = SupportsAdaptiveLossTransport && _congestionController.IsNonCongestiveLossEnvironment;
            if (!preserveNonCongestive)
            {
                double estBps = Volatile.Read(ref _estimatedDeliveryBps);
                double srttMs = Volatile.Read(ref _srttMs);
                bool congested = (srttMs >= 20.0 && inflightCount >= 40) ||
                                 Volatile.Read(ref _rtoContiguousRun) >= 2 ||
                                 (estBps > 0.0 && estBps < 4_200_000.0);
                if (congested || srttMs >= 20.0)
                    Volatile.Write(ref _hasRtoInLossEpisode, 1);

                long prevBackoffTs = Interlocked.Read(ref _lastRtoBackoffTs);
                if (prevBackoffTs == 0 || Stopwatch.GetElapsedTime(prevBackoffTs, nowTs).TotalMilliseconds >= 60.0)
                {
                    Interlocked.Exchange(ref _lastRtoBackoffTs, nowTs);
                    int curRtoCount = Volatile.Read(ref _rtoInLossEpisodeCount);
                    int rtoCount = (congested || srttMs >= 20.0 || curRtoCount == 0)
                        ? Interlocked.Increment(ref _rtoInLossEpisodeCount)
                        : curRtoCount;
                    if (rtoCount >= 3 && congested)
                    {
                        double nextScale = Math.Max(0.30, Volatile.Read(ref _rtoBackoffScale) * 0.70);
                        Volatile.Write(ref _rtoBackoffScale, nextScale);
                    }

                    double curPeak = Volatile.Read(ref _peakHealthyDeliveryBps);
                    if (curPeak > 0.0 && (congested || rtoCount >= 2))
                    {
                        double targetCap = estBps > 0.0 ? Math.Max(LossyPaceBytesPerSec, estBps) : LossyPaceBytesPerSec;
                        double factor = rtoCount >= 3 ? 0.75 : 0.85;
                        double decayed = Math.Max(LossyPaceBytesPerSec, Math.Min(curPeak * factor, targetCap));
                        Volatile.Write(ref _peakHealthyDeliveryBps, decayed);
                    }
                }
            }
        }

        foreach (var info in timedOut)
        {
            try
            {
                if (deadDisconnected || _cts.IsCancellationRequested || _disposed)
                    continue;

                double rtoAgeMs = Stopwatch.GetElapsedTime(info.SentAtTs, nowTs).TotalMilliseconds;
                int rtoAttempts = Math.Max(0, info.Retries - info.FastRetransmitCount);
                int pktRto = Math.Min(2000, baseRto * (1 << Math.Min(4, rtoAttempts)));
                int retriesAfter = info.IncrementRetries();
                if (Interlocked.Exchange(ref info.CountedLost, 1) == 0)
                    Interlocked.Increment(ref _uniquePacketsLost);
                Interlocked.Increment(ref _totalPacketLossCount);
                Interlocked.Increment(ref _totalRetransmissions);
                Interlocked.Increment(ref _totalRtoTimeouts);
                RecordLossObserved();
                if (!lane.IsControlLane)
                    _congestionController.OnPacketLost(info.Seq, nowTs);
                LastRtoDiagnostic = $"Lane={(lane.IsControlLane ? "Ctrl" : "Video")},Seq={info.Seq},AgeMs={rtoAgeMs:F1},RtoMs={pktRto},BaseRto={baseRto},Retries={retriesAfter},Inflight={inflightCount},HighAck={Volatile.Read(ref lane.HighestAckReceived)},NextSend={lane.NextSendSeq},DupAck={dupAcks},SentPkts={TotalPacketsSent}";

                double secSinceContact = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastPeerContactTs), nowTs).TotalSeconds;
                if (retriesAfter > 40 && secSinceContact >= 20.0 && !SuppressDeadDisconnectDuringRecovery)
                {
                    Interlocked.Add(ref _totalUnrecoverableLost, Math.Max(1, inflightCount));
                    Log.Warn($"[ReliableUDP] 封包 Seq={info.Seq} 連續重傳逾時且超過 20 秒無回應，判定連線中斷");
                    _videoLane.RecvChannel.Writer.TryComplete();
                    _ctrlLane.RecvChannel.Writer.TryComplete();
                    deadDisconnected = true;
                    continue;
                }

                if (info.TryPin(out var pktBuf))
                {
                    try
                    {
                        info.SentAtTs = nowTs;
                        Interlocked.Add(ref _totalWireBytesSent, info.Length + UdpIpOverheadBytes);
                        if (!lane.IsControlLane)
                            Interlocked.Add(ref _retransmitDebitBytes, info.Length);
                        pktBuf[5] = rtxTag;
                        rtxSock.SendTo(pktBuf, 0, info.Length, SocketFlags.None, rtxRemoteEp);
                        RecordSocketSendSuccess();
                    }
                    catch (Exception ex)
                    {
                        RecordSocketSendError(ex);
                    }
                    finally
                    {
                        info.Unpin();
                    }
                }
            }
            finally
            {
                info.Unpin();
            }
        }

        if (!lane.IsControlLane && !deadDisconnected)
            UpdateDynamicVideoWindow();

        return deadDisconnected;
    }

    // ---------------- NAT 穿透保活 (Keepalive Ping) ----------------

    private async Task KeepAliveLoopAsync()
    {
        while (!_cts.IsCancellationRequested && !_disposed)
        {
            try
            {
                await Task.Delay(2000, _cts.Token).ConfigureAwait(false);

                if (SuppressInternalKeepAlive) continue;
                bool recvPaused;
                lock (_recvCoordLock) { recvPaused = _recvPauseRequested; }
                if (recvPaused) continue;

                long lastSendTs = Volatile.Read(ref _lastSendTimeTs);
                if (Stopwatch.GetElapsedTime(lastSendTs).TotalSeconds > 2.0)
                {
                    await SendControlPacketAsync(TypePing, 0, Volatile.Read(ref _videoLane.NextExpectedRecvSeq)).ConfigureAwait(false);
                    Volatile.Write(ref _lastSendTimeTs, Stopwatch.GetTimestamp());
                }
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    // ---------------- 標頭編碼與解析 ----------------

    private static void WriteHeader(Span<byte> header, byte type, byte flags, uint seq, uint ack, ushort payloadLen)
    {
        BinaryPrimitives.WriteUInt32BigEndian(header[0..4], Magic);
        header[4] = type;
        header[5] = flags;
        BinaryPrimitives.WriteUInt32BigEndian(header[6..10], seq);
        BinaryPrimitives.WriteUInt32BigEndian(header[10..14], ack);
        BinaryPrimitives.WriteUInt16BigEndian(header[14..16], payloadLen);
    }

    private static bool ParseHeader(ReadOnlySpan<byte> header, out byte type, out byte flags, out uint seq, out uint ack, out ushort payloadLen)
    {
        type = 0; flags = 0; seq = 0; ack = 0; payloadLen = 0;
        if (header.Length < HeaderSize) return false;

        uint magic = BinaryPrimitives.ReadUInt32BigEndian(header[0..4]);
        if (magic != Magic) return false;

        type = header[4];
        flags = header[5];
        seq = BinaryPrimitives.ReadUInt32BigEndian(header[6..10]);
        ack = BinaryPrimitives.ReadUInt32BigEndian(header[10..14]);
        payloadLen = BinaryPrimitives.ReadUInt16BigEndian(header[14..16]);
        return true;
    }

    private void BeginShutdown()
    {
        _disposed = true;
        try
        {
            var (closeSock, closeRemoteEp, closeTag) = GetActiveTransportWithTag();
            Span<byte> packet = stackalloc byte[HeaderSize];
            WriteHeader(packet, TypeClose, closeTag, 0, Volatile.Read(ref _videoLane.NextExpectedRecvSeq), 0);
            closeSock.SendTo(packet, SocketFlags.None, closeRemoteEp);
        }
        catch { }

        try { _cts.Cancel(); } catch { }
        try { _recvEpochCts.Cancel(); } catch { }
        _pacerTimer.Cancel();
        _rtoTimer.Cancel();
        try { _pacerWakeEvent.Set(); } catch { }
        _videoPaceChannel.Writer.TryComplete();
        _videoLane.RecvChannel.Writer.TryComplete();
        _ctrlLane.RecvChannel.Writer.TryComplete();

        TaskCompletionSource? winTcs;
        lock (_windowGateLock)
        {
            winTcs = _windowSpaceTcs;
            _windowSpaceTcs = null;
        }
        winTcs?.TrySetCanceled();

        lock (_heartbeatLock)
        {
            _pendingHeartbeatTcs?.TrySetResult(null);
            _pendingHeartbeatTcs = null;
        }
    }

    private void CleanupResourcesAfterLoops()
    {
        CleanupLaneBuffers(_videoLane);
        CleanupLaneBuffers(_ctrlLane);

        while (_videoPaceChannel.Reader.TryRead(out var leftover))
            leftover.Unpin();
        while (_fecParityQueue.TryDequeue(out var leftoverParity))
        {
            Interlocked.Decrement(ref _fecParityQueueCount);
            leftoverParity.Unpin();
        }
        _fecEncoder.Dispose();
        _fecDecoder.Dispose();
        _pacerWakeEvent.Dispose();

        // Note: Do NOT dispose _videoLane.WriteLock, _ctrlLane.WriteLock, or _pathControlLock
        // (AvailableWaitHandle is never accessed so they hold zero OS handles).
        // Keeping them undisposed ensures SemaphoreSlim.Release() in unwinding finally blocks
        // can NEVER throw ObjectDisposedException or leave waiters stranded.
        _pacerTimer.Dispose();
        _rtoTimer.Dispose();
        if (Volatile.Read(ref _activeCallers) == 0)
        {
            try { _recvEpochCts.Dispose(); } catch { }
            try { _cts.Dispose(); } catch { }
        }

        lock (_recvCoordLock)
        {
            if (_ownsSocket)
            {
                try { _socket.Dispose(); } catch { }
            }
        }
    }

    private static void CleanupLaneBuffers(LaneState lane)
    {
        lock (lane.InFlightLock)
        {
            for (int i = 0; i < lane.Slots.Length; i++)
            {
                var info = lane.Slots[i];
                if (info != null)
                {
                    lane.Slots[i] = null;
                    if (Interlocked.Exchange(ref info.CountedWireInflight, 0) == 1)
                        lane.WireInFlightCount--;
                    info.Unpin();
                }
            }
            lane.InFlightCount = 0;
            lane.WireInFlightCount = 0;
        }

        lock (lane.RecvLock)
        {
            foreach (var kv in lane.OutOfOrderBuffer)
            {
                if (kv.Value.Buffer.Length > 0)
                    ArrayPool<byte>.Shared.Return(kv.Value.Buffer);
            }
            lane.OutOfOrderBuffer.Clear();

            if (lane.CurrentReadChunk is { } cur && cur.Buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(cur.Buffer);
            }
            lane.CurrentReadChunk = null;
            lane.CurrentReadOffset = 0;
        }

        while (lane.RecvChannel.Reader.TryRead(out var chunk))
        {
            if (chunk.Buffer.Length > 0)
                ArrayPool<byte>.Shared.Return(chunk.Buffer);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposeFlag, 1) != 0) return;
        _disposed = true;

        if (disposing)
        {
            BeginShutdown();
            try
            {
                Task.WhenAll(_recvLoopTask, _pacerTask, _retransmitLoopTask, _keepAliveTask).Wait(400);
            }
            catch { }

            if (Volatile.Read(ref _activeCallers) > 0)
            {
                var sw = new SpinWait();
                long deadline = Environment.TickCount64 + 500;
                while (Volatile.Read(ref _activeCallers) > 0 && Environment.TickCount64 < deadline)
                {
                    if (sw.NextSpinWillYield) Thread.Sleep(1);
                    else sw.SpinOnce();
                }
            }

            CleanupResourcesAfterLoops();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeFlag, 1) != 0) return;
        _disposed = true;

        BeginShutdown();
        try
        {
            await Task.WhenAll(_recvLoopTask, _pacerTask, _retransmitLoopTask, _keepAliveTask)
                .WaitAsync(TimeSpan.FromMilliseconds(400))
                .ConfigureAwait(false);
        }
        catch { }

        if (Volatile.Read(ref _activeCallers) > 0)
        {
            long deadline = Environment.TickCount64 + 500;
            while (Volatile.Read(ref _activeCallers) > 0 && Environment.TickCount64 < deadline)
            {
                await Task.Delay(1).ConfigureAwait(false);
            }
        }

        CleanupResourcesAfterLoops();
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
