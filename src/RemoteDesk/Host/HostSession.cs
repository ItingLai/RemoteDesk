using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using RemoteDesk.Audio;
using RemoteDesk.Common;
using RemoteDesk.Native;
using RemoteDesk.Net;

namespace RemoteDesk.Host;

/// <summary>連線授權確認結果（是否接受、是否加入長期可信裝置）。</summary>
internal sealed record AccessConfirmationResult(bool IsAccepted, bool TrustDevice);

internal readonly record struct FrameAckHandleResult(
    bool Accepted,
    uint? FrameSeq,
    FrameAckRejectReason RejectReason,
    ulong Generation,
    int InflightCountAfter);

internal enum VideoFrameSendOutcome : byte
{
    Sent = 0,
    SkippedStaleGeneration = 1,
    TransportFailed = 2,
}

internal sealed record FrameAckDiagnosticsSnapshot(
    FrameAckMode Mode,
    ulong Generation,
    int InflightCount,
    uint[] InflightSeqs,
    float LastFrameRttMs,
    long ValidAckCount,
    long StaleAckCount,
    long DuplicateAckCount,
    long UnknownAckCount,
    long InvalidLengthAckCount,
    long LegacyInSequenceAckCount,
    long InflightResetCount,
    string LastResetReason,
    FrameAckRejectReason LastRejectReason,
    bool HasAckedInGeneration,
    uint HighestAckedSeqInGeneration,
    long AckEventSignalCount = 0,
    long SupersededSendSkippedCount = 0);

/// <summary>主機端與 UI 的互動介面（介面層或無頭模式各自實作）。</summary>
internal interface IHostUi
{
    Task<bool> ConfirmAccessAsync(string viewerName, string viewerId, string address, string code, CancellationToken ct);

    Task<AccessConfirmationResult> ConfirmAccessExtendedAsync(
        string viewerName,
        string viewerId,
        string address,
        string code,
        string fingerprint,
        bool keyMismatch,
        CancellationToken ct)
    {
        return ConfirmAccessAsync(viewerName, viewerId, address, code, ct)
            .ContinueWith(t => new AccessConfirmationResult(t.Result, false));
    }

    void SessionStarted(HostSession session);
    void SessionEnded(HostSession session);
    void SetClipboardText(string text);
}

/// <summary>一個已通過驗證的控制連線：負責擷取畫面、送出影像/游標/輸入法狀態，並注入遠端送來的輸入。</summary>
internal sealed class HostSession : IDisposable
{
    public const string AllMonitors = Protocol.AllMonitors;
    public const int TelemetryWindowMs = 500;
    private const int MaxInflight = 2; // 基礎雙影格管線化 (Base Dual-Buffer Pipelining)，維持低延遲並可在高 RTT 健康的 BDP 條件下受控擴展
    private const int MaxDynamicInflight = 6; // 高 RTT (>80ms) 且無壅塞/無掉包/BDP 充裕時之動態視窗上限
    private const int MaxStaleFrameAgeMs = 80; // WAN 反 HoL 跳幀閥值 (ms)

    private const uint CREATE_WAITABLE_TIMER_MANUAL_RESET = 0x00000001;
    private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
    private const uint TIMER_ALL_ACCESS = 0x001F0003;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr lpTimerAttributes, string? lpTimerName, uint dwFlags, uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimerEx(IntPtr hTimer, ref long pDueTime, int lPeriod, IntPtr pfnCompletionRoutine, IntPtr lpArgToCompletionRoutine, IntPtr WakeContext, uint TolerableDelay);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    private readonly SecureChannel _ch;
    private readonly IHostUi _ui;
    private readonly CancellationTokenSource _cts = new();
    private readonly InputInjector _injector = new();
    private readonly ImeController _ime = new();
    private readonly CursorTracker _cursor = new();
    private readonly InputThread _input = new();
    private readonly AutoResetEvent _ackEvent = new(false);
    private readonly AutoResetEvent _videoSlotFreedEvent = new(false);
    private readonly ConcurrentQueue<Action> _captureActions = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private readonly record struct InflightFrameEntry(long SentAtMs, ulong Generation);

    private readonly record struct PendingVideoFrame(
        uint Seq,
        ulong Generation,
        IMemoryOwner<byte> Owner,
        int Length,
        bool IsPendingConfigKeyframe,
        uint StreamConfigVersion,
        long EnqueuedAtMs = 0,
        bool IsKeyFrame = false,
        bool EmitEpochSkipBeforeSend = false);

    private readonly record struct PendingAudioPacket(byte[] Buffer, int Length);

    private enum ImeWorkKind : byte { ApplyBound = 0, ResetMode = 1 }
    private readonly record struct ImeWorkItem(ImeWorkKind Kind, ImeState State);

    private sealed class BoundedSeqWindow
    {
        private readonly int _capacity;
        private readonly Dictionary<uint, LinkedListNode<uint>> _map = new();
        private readonly LinkedList<uint> _order = new();

        public BoundedSeqWindow(int capacity = 128) => _capacity = capacity;
        public bool Contains(uint seq) => _map.ContainsKey(seq);

        public void Remove(uint seq)
        {
            if (_map.Remove(seq, out var node))
                _order.Remove(node);
        }

        public void Add(uint seq)
        {
            if (_map.TryGetValue(seq, out var existing))
            {
                _order.Remove(existing);
                _order.AddLast(existing);
                return;
            }

            var node = _order.AddLast(seq);
            _map[seq] = node;
            while (_order.Count > _capacity && _order.First is { } first)
            {
                _order.RemoveFirst();
                _map.Remove(first.Value);
            }
        }
    }

    private readonly object _inflightLock = new();
    private readonly object _recoveryStateLock = new();
    private readonly SemaphoreSlim _videoSendOrderGate = new(1, 1);
    private CancellationTokenSource _videoSendEpochCts = new();
    private long _recoveryEpochSeq;
    private readonly Channel<PendingVideoFrame> _videoSendChannel = Channel.CreateBounded<PendingVideoFrame>(
        new BoundedChannelOptions(1)
        {
            SingleReader = false,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });
    private readonly Channel<ImeWorkItem> _imeChannel = Channel.CreateBounded<ImeWorkItem>(
        new BoundedChannelOptions(16)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
    private readonly Channel<PendingAudioPacket> _audioSendChannel = Channel.CreateBounded<PendingAudioPacket>(
        new BoundedChannelOptions(3)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        },
        dropped => ArrayPool<byte>.Shared.Return(dropped.Buffer));

    // 低延遲系統音訊擷取與 Opus 編碼狀態
    private readonly object _audioStateLock = new();
    private WasapiAudioCapturer? _audioCapturer;
    private OpusAudioEncoder? _audioEncoder;
    private bool _viewerAudioEnabled;
    private int _audioTargetBitrateBps = AudioFormatSpec.DefaultBitrateBps;
    private uint _nextAudioSeq;
    private int _forceAudioResetFlag = 1;
    private long _audioPacketsSent;

    private int _inflight;
    private readonly Dictionary<uint, InflightFrameEntry> _inflightFrames = new();
    private readonly LinkedList<long> _legacyInflightSentAt = new();
    private readonly BoundedSeqWindow _ackedSeqs = new(128);
    private readonly BoundedSeqWindow _staleSeqs = new(128);
    private ulong _inflightGeneration = 1;
    private bool _hasAckedInGen;
    private uint _highestAckedSeqInGen;
    private long _validFrameAckCount;
    private long _staleFrameAckCount;
    private long _duplicateFrameAckCount;
    private long _unknownFrameAckCount;
    private long _invalidFrameAckLengthCount;
    private long _legacyAckInSequenceModeCount;
    private long _inflightResetCount;
    private long _ackEventSignalCount;
    private long _supersededFrameSendSkippedCount;
    private string _lastResetReason = "";
    private FrameAckRejectReason _lastAckRejectReason = FrameAckRejectReason.None;
    private long _lastAckRejectLogAtMs = -2000;
    private volatile string? _requestedSelection;
    private volatile bool _keyframeRequested;
    private long _lastKeyframeSentAt;
    private long _lastFrameSentAt;
    private long _lastFrameAckReceivedAt;
    private float _lastFrameRttMs;
    private volatile int _quality = 70;
    private volatile int _maxFps = 60;
    private volatile bool _lossless = true;
    private volatile ResolutionMode _resolutionMode = ResolutionMode.Auto;
    private ResolutionMode? _requestedMode;
    private readonly object _configAckLock = new();
    private uint _ackedConfigVersion;
    private uint _latestConfigVersion;
    private uint _configKeyframeSentForVersion;
    private uint _configKeyframeSendingVersion;
    private long _configKeyframeSendStartAtMs;
    private long _lastConfigKeyframeSentAtMs;
    private ViewerTelemetrySnapshot? _lastViewerTelemetry;
    private long _lastViewerTelemetryAtMs;
    private int _effectiveMaxInflight = MaxInflight;
    private long _frameDropsTotal;
    private volatile ImeSyncMode _imeMode = ImeSyncMode.Bound;
    private volatile bool _pathRecovering;
    private int _pathRecoveryCompletedFlag;
    private int _pathRecoveryCount;
    private uint _currentPathEpoch;
    private volatile bool _sessionClosed;
    private volatile bool _peerSessionReady;
    private long _lastInboundActivityTicks;
    private volatile ProtocolCapabilities _peerCodecCapabilities;
    private double _lastSentTransportWaitMs;
    private int _asyncFramesSentInWindow;
    private long _asyncFrameBytesInWindow;
    private long _asyncLastFrameSentAtMs;
    private double _asyncStallMsInWindow;
    private int _videoSendActive;
    private long _videoSendStartedTicks;
    private int _forceEpochSkipKeyframe;
    private long _frameEpochSkipCount;
    internal long FrameEpochSkipCountForTest => Interlocked.Read(ref _frameEpochSkipCount);

    public bool IsPathRecovering => _pathRecovering;
    public int PathRecoveryCount => Volatile.Read(ref _pathRecoveryCount);
    public uint CurrentPathEpoch => Volatile.Read(ref _currentPathEpoch);
    public bool IsClosedOrPeerDisconnected => _sessionClosed || _cts.IsCancellationRequested;
    internal int PeerInactivityTimeoutMs { get; set; } = 10_000;

    public HostStreamTelemetry? LatestTelemetry { get; private set; }

    // 輸入法綁定狀態（僅由背景 ImeWorker 存取）
    private ImeState? _boundIme;
    private ImeState? _lastReportedIme;
    private IntPtr _lastImeForeground;
    private long _imeGraceUntil;
    private string _lastCaret = "";

    private readonly bool _peerSupportsAudioOpus;

    public string ViewerName { get; }
    public string ViewerId { get; }
    public string RemoteAddress { get; }
    public FrameAckMode AckMode { get; }
    public bool SupportsFrameSeqAck => AckMode == FrameAckMode.Sequence;
    public bool SupportsAudioOpus => AllowAudio && _peerSupportsAudioOpus;
    public bool AllowAudio { get; set; } = true;
    internal bool EnableAudioCaptureHardware { get; set; } = true;
    public long AudioPacketsSent => Interlocked.Read(ref _audioPacketsSent);
    public DateTime StartedAt { get; } = DateTime.Now;
    public string CaptureMethod { get; private set; } = "";
    public bool AllowDxgi { get; set; } = true;
    internal Func<MonitorInfo?, bool, IScreenCapturer>? CapturerOverride { get; set; }
    internal Func<List<MonitorInfo>>? MonitorsOverride { get; set; }
    internal long ClockMsForTest => _clock.ElapsedMilliseconds;
    internal Action<uint, ulong>? BeforeVideoFrameSendHookForTest { get; set; }
    internal Func<byte[], bool>? VideoFrameSendTransportForTest { get; set; }
    internal bool EnableHardwareVideoCodec { get; set; } = true;

    public HostSession(SecureChannel ch, ClientHello hello, string remoteAddress, IHostUi ui)
    {
        _ch = ch;
        _ui = ui;
        ViewerName = hello.ViewerName;
        ViewerId = hello.ViewerId;
        RemoteAddress = remoteAddress;
        AckMode = (hello.Capabilities & ProtocolCapabilities.FrameSeqAck) != 0
            ? FrameAckMode.Sequence
            : FrameAckMode.Legacy;
        _peerSupportsAudioOpus = (hello.Capabilities & ProtocolCapabilities.AudioOpus) != 0;
        _peerCodecCapabilities = hello.Capabilities & (ProtocolCapabilities.VideoH264 | ProtocolCapabilities.VideoHevc | ProtocolCapabilities.TileLz4 | ProtocolCapabilities.HybridSharpTiles | ProtocolCapabilities.ColorBt709Synced);
        _lastInboundActivityTicks = Stopwatch.GetTimestamp();
    }

    public void Disconnect()
    {
        _sessionClosed = true;
        try
        {
            using var pw = PacketWriter.Rent((byte)HostMsg.Disconnect, 4);
            _ch.SendSync(pw.WrittenMemory, timeoutMs: 300);
        }
        catch { }
        finally
        {
            _cts.Cancel();
            _ackEvent.Set();
            ClearInflightOnShutdown();
            _ch.Dispose();
        }
    }

    public Task SendClipboardAsync(string text)
    {
        var w = PacketWriter.Rent((byte)HostMsg.Clipboard, 16 + (text?.Length ?? 0) * 3).Str(text);
        var owner = w.DetachOwner(out int len);
        return _ch.TrySendAsync(owner, len, highPriority: _peerSessionReady);
    }

    public async Task RunAsync()
    {
        Interlocked.Exchange(ref _lastInboundActivityTicks, Stopwatch.GetTimestamp());
        var captureThread = new Thread(CaptureLoop) { IsBackground = true, Name = "RemoteDesk-Capture", Priority = ThreadPriority.AboveNormal };
        captureThread.Start();
        var videoSendTask = Task.Run(VideoSendLoopAsync);
        var audioSendTask = Task.Run(AudioSendLoopAsync);
        var imeTask = Task.Run(ImeWorkerLoopAsync);
        var watchdogTask = Task.Run(InactivityWatchdogLoopAsync);
        try
        {
            await ReceiveLoopAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or EndOfStreamException)
        {
            Log.Info($"控制端 {ViewerName} 連線結束: {ex.Message}");
        }
        catch (Exception ex)
        {
            Log.Error("主機工作階段錯誤", ex);
        }
        finally
        {
            _sessionClosed = true;
            _cts.Cancel();
            StopAndDisposeAudio();
            _videoSendChannel.Writer.TryComplete();
            _audioSendChannel.Writer.TryComplete();
            _imeChannel.Writer.TryComplete();
            _ackEvent.Set();
            _videoSlotFreedEvent.Set();
            captureThread.Join(300);
            try { await Task.WhenAll(videoSendTask, audioSendTask, imeTask, watchdogTask).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
            DrainPendingVideoFrames();
            DrainPendingAudioPackets();
            ClearInflightOnShutdown();
            _input.Post(_injector.ReleaseAll);
            _input.Dispose();
            _ch.Dispose();
        }
    }

    private void DrainPendingVideoFrames()
    {
        while (_videoSendChannel.Reader.TryRead(out var item))
        {
            try { item.Owner.Dispose(); } catch { }
        }
    }

    private async Task InactivityWatchdogLoopAsync()
    {
        var ct = _cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
                int timeoutMs = PeerInactivityTimeoutMs;
                if (timeoutMs <= 0) continue;

                double inactiveMs = Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastInboundActivityTicks)).TotalMilliseconds;
                int effectiveLimit = IsPathRecovering ? Math.Max(45_000, timeoutMs * 4) : timeoutMs;
                if (inactiveMs >= effectiveLimit)
                {
                    Log.Warn($"[HostSession] HostSession Ping/Pong inactivity timeout ({inactiveMs:F0}ms >= {effectiveLimit}ms)");
                    _sessionClosed = true;
                    _cts.Cancel();
                    _ackEvent.Set();
                    _ch.Dispose();
                    break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private int GetInflightCount()
    {
        lock (_inflightLock) return _inflight;
    }

    private float GetLastFrameRttMs()
    {
        lock (_inflightLock) return _lastFrameRttMs;
    }

    private ulong RegisterSentFrameInflight(uint frameSeq, long sentAtMs)
    {
        lock (_inflightLock)
        {
            if (AckMode == FrameAckMode.Sequence)
            {
                _staleSeqs.Remove(frameSeq);
                _ackedSeqs.Remove(frameSeq);
                _inflightFrames[frameSeq] = new InflightFrameEntry(sentAtMs, _inflightGeneration);
                _inflight = _inflightFrames.Count;
            }
            else
            {
                _legacyInflightSentAt.AddLast(sentAtMs);
                _inflight = _legacyInflightSentAt.Count;
            }

            return _inflightGeneration;
        }
    }

    private void RollbackUnqueuedFrameInflight(uint frameSeq, ulong frameGen)
    {
        lock (_inflightLock)
        {
            if (AckMode == FrameAckMode.Sequence)
            {
                if (_inflightFrames.TryGetValue(frameSeq, out var entry) && entry.Generation == frameGen)
                {
                    _inflightFrames.Remove(frameSeq);
                    _inflight = _inflightFrames.Count;
                }
            }
            else if (_inflightGeneration == frameGen && _legacyInflightSentAt.Count > 0)
            {
                _legacyInflightSentAt.RemoveLast();
                _inflight = _legacyInflightSentAt.Count;
            }
        }
    }

    private int ResetInflightTracking(string reason)
    {
        int cleared;
        lock (_inflightLock)
        {
            if (AckMode == FrameAckMode.Sequence)
            {
                cleared = _inflightFrames.Count;
                foreach (uint pendingSeq in _inflightFrames.Keys)
                {
                    _ackedSeqs.Remove(pendingSeq);
                    _staleSeqs.Add(pendingSeq);
                }
                _inflightFrames.Clear();
            }
            else
            {
                cleared = _legacyInflightSentAt.Count;
                _legacyInflightSentAt.Clear();
            }

            _inflight = 0;
            _inflightGeneration++;
            _hasAckedInGen = false;
            _highestAckedSeqInGen = 0;
            _inflightResetCount++;
            _lastResetReason = reason;
        }

        return cleared;
    }

    private void ClearInflightOnShutdown()
    {
        lock (_inflightLock)
        {
            if (AckMode == FrameAckMode.Sequence)
            {
                if (_inflightFrames.Count == 0 && _inflight == 0) return;
                foreach (uint pendingSeq in _inflightFrames.Keys)
                {
                    _ackedSeqs.Remove(pendingSeq);
                    _staleSeqs.Add(pendingSeq);
                }
                _inflightFrames.Clear();
            }
            else
            {
                if (_legacyInflightSentAt.Count == 0 && _inflight == 0) return;
                _legacyInflightSentAt.Clear();
            }

            _inflight = 0;
            _inflightGeneration++;
            _hasAckedInGen = false;
            _highestAckedSeqInGen = 0;
            _inflightResetCount++;
            _lastResetReason = "SessionEnded";
        }
    }

    private FrameAckHandleResult HandleFrameAck(ReadOnlySpan<byte> payload)
    {
        long ackNow = _clock.ElapsedMilliseconds;
        bool wake = false;
        bool shouldLogReject = false;
        FrameAckHandleResult result;

        lock (_inflightLock)
        {
            if (AckMode == FrameAckMode.Legacy)
            {
                if (payload.Length != 0)
                {
                    _invalidFrameAckLengthCount++;
                    _lastAckRejectReason = FrameAckRejectReason.InvalidFrameAckLength;
                    if (ackNow - _lastAckRejectLogAtMs >= 1000)
                    {
                        _lastAckRejectLogAtMs = ackNow;
                        shouldLogReject = true;
                    }
                    result = new FrameAckHandleResult(false, null, FrameAckRejectReason.InvalidFrameAckLength, _inflightGeneration, _inflight);
                }
                else
                {
                    _lastFrameAckReceivedAt = ackNow;
                    bool hasSentAt;
                    long sentAt;
                    if (_legacyInflightSentAt.First is { } first)
                    {
                        sentAt = first.Value;
                        _legacyInflightSentAt.RemoveFirst();
                        hasSentAt = true;
                    }
                    else
                    {
                        sentAt = Volatile.Read(ref _lastFrameSentAt);
                        hasSentAt = sentAt > 0;
                    }

                    if (hasSentAt && ackNow >= sentAt)
                    {
                        float sample = ackNow - sentAt;
                        _lastFrameRttMs = _lastFrameRttMs <= 0 ? sample : (_lastFrameRttMs * 0.7f + sample * 0.3f);
                    }

                    _inflight = _legacyInflightSentAt.Count;
                    _validFrameAckCount++;
                    wake = true;
                    result = new FrameAckHandleResult(true, null, FrameAckRejectReason.None, _inflightGeneration, _inflight);
                }
            }
            else if (payload.Length == 0)
            {
                _legacyAckInSequenceModeCount++;
                _lastAckRejectReason = FrameAckRejectReason.LegacyAckInSequenceMode;
                if (ackNow - _lastAckRejectLogAtMs >= 1000)
                {
                    _lastAckRejectLogAtMs = ackNow;
                    shouldLogReject = true;
                }
                result = new FrameAckHandleResult(false, null, FrameAckRejectReason.LegacyAckInSequenceMode, _inflightGeneration, _inflight);
            }
            else if (payload.Length != 4)
            {
                _invalidFrameAckLengthCount++;
                _lastAckRejectReason = FrameAckRejectReason.InvalidFrameAckLength;
                if (ackNow - _lastAckRejectLogAtMs >= 1000)
                {
                    _lastAckRejectLogAtMs = ackNow;
                    shouldLogReject = true;
                }
                result = new FrameAckHandleResult(false, null, FrameAckRejectReason.InvalidFrameAckLength, _inflightGeneration, _inflight);
            }
            else
            {
                uint ackSeq = BinaryPrimitives.ReadUInt32LittleEndian(payload);
                if (_inflightFrames.TryGetValue(ackSeq, out var entry) && entry.Generation == _inflightGeneration)
                {
                    _inflightFrames.Remove(ackSeq);
                    _inflight = _inflightFrames.Count;
                    _staleSeqs.Remove(ackSeq);
                    _ackedSeqs.Add(ackSeq);
                    _lastFrameAckReceivedAt = ackNow;

                    bool isNewerInGen = !_hasAckedInGen || unchecked((int)(ackSeq - _highestAckedSeqInGen)) > 0;
                    if (isNewerInGen)
                    {
                        _hasAckedInGen = true;
                        _highestAckedSeqInGen = ackSeq;
                        if (ackNow >= entry.SentAtMs)
                        {
                            float sample = ackNow - entry.SentAtMs;
                            _lastFrameRttMs = _lastFrameRttMs <= 0 ? sample : (_lastFrameRttMs * 0.7f + sample * 0.3f);
                        }
                    }

                    _validFrameAckCount++;
                    wake = true;
                    result = new FrameAckHandleResult(true, ackSeq, FrameAckRejectReason.None, _inflightGeneration, _inflight);
                }
                else
                {
                    FrameAckRejectReason reason;
                    if (_staleSeqs.Contains(ackSeq))
                    {
                        reason = FrameAckRejectReason.StaleFrameAck;
                        _staleFrameAckCount++;
                    }
                    else if (_ackedSeqs.Contains(ackSeq))
                    {
                        reason = FrameAckRejectReason.DuplicateFrameAck;
                        _duplicateFrameAckCount++;
                    }
                    else
                    {
                        reason = FrameAckRejectReason.UnknownFrameAck;
                        _unknownFrameAckCount++;
                    }

                    _lastAckRejectReason = reason;
                    if (ackNow - _lastAckRejectLogAtMs >= 1000)
                    {
                        _lastAckRejectLogAtMs = ackNow;
                        shouldLogReject = true;
                    }
                    result = new FrameAckHandleResult(false, ackSeq, reason, _inflightGeneration, _inflight);
                }
            }
        }

        if (wake)
        {
            Interlocked.Increment(ref _ackEventSignalCount);
            _ackEvent.Set();
        }
        else if (shouldLogReject)
        {
            Log.Warn($"[HostSession] 忽略非法或過期 FrameAck (Mode={AckMode}, Reason={result.RejectReason}, Seq={(result.FrameSeq.HasValue ? result.FrameSeq.Value.ToString() : "N/A")}, PayloadLen={payload.Length}, Gen={result.Generation}, Inflight={result.InflightCountAfter})");
        }

        return result;
    }

    internal FrameAckDiagnosticsSnapshot GetFrameAckDiagnosticsSnapshot()
    {
        lock (_inflightLock)
        {
            return new FrameAckDiagnosticsSnapshot(
                AckMode,
                _inflightGeneration,
                _inflight,
                _inflightFrames.Keys.ToArray(),
                _lastFrameRttMs,
                _validFrameAckCount,
                _staleFrameAckCount,
                _duplicateFrameAckCount,
                _unknownFrameAckCount,
                _invalidFrameAckLengthCount,
                _legacyAckInSequenceModeCount,
                _inflightResetCount,
                _lastResetReason,
                _lastAckRejectReason,
                _hasAckedInGen,
                _highestAckedSeqInGen,
                Interlocked.Read(ref _ackEventSignalCount),
                Interlocked.Read(ref _supersededFrameSendSkippedCount));
        }
    }

    internal bool IsSeqInStaleLruForTest(uint frameSeq)
    {
        lock (_inflightLock) return _staleSeqs.Contains(frameSeq);
    }

    internal bool IsSeqInAckedLruForTest(uint frameSeq)
    {
        lock (_inflightLock) return _ackedSeqs.Contains(frameSeq);
    }

    internal VideoFrameSendOutcome SendRegisteredFrameForTest(uint frameSeq, ulong frameGen, byte[] serialized) =>
        SendRegisteredVideoFrame(frameSeq, frameGen, serialized);

    private CancellationToken GetCurrentEpochToken()
    {
        lock (_recoveryStateLock)
        {
            return _videoSendEpochCts.Token;
        }
    }

    private VideoFrameSendOutcome SendRegisteredVideoFrame(uint frameSeq, ulong frameGen, byte[] serialized)
    {
        BeforeVideoFrameSendHookForTest?.Invoke(frameSeq, frameGen);
        CancellationToken epochCt;
        CancellationTokenSource linkedCts;
        lock (_recoveryStateLock)
        {
            epochCt = _videoSendEpochCts.Token;
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, epochCt);
        }

        bool gateAcquired = false;
        try
        {
            using (linkedCts)
            {
                _videoSendOrderGate.Wait(linkedCts.Token);
                gateAcquired = true;

                if (_cts.IsCancellationRequested)
                {
                    RollbackUnqueuedFrameInflight(frameSeq, frameGen);
                    return VideoFrameSendOutcome.TransportFailed;
                }

                if (!ValidateGenerationOrMarkStale(frameSeq, frameGen))
                {
                    return VideoFrameSendOutcome.SkippedStaleGeneration;
                }

                if (_ch.UnderlyingStream is ReliableUdpStream udp && udp.MaxInflightPackets > 0)
                {
                    while (udp.CurrentInflightPackets >= udp.MaxInflightPackets)
                    {
                        linkedCts.Token.ThrowIfCancellationRequested();
                        if (linkedCts.Token.WaitHandle.WaitOne(5))
                        {
                            linkedCts.Token.ThrowIfCancellationRequested();
                        }
                    }
                    if (!ValidateGenerationOrMarkStale(frameSeq, frameGen))
                    {
                        return VideoFrameSendOutcome.SkippedStaleGeneration;
                    }
                }

                bool sent = VideoFrameSendTransportForTest != null
                    ? VideoFrameSendTransportForTest(serialized)
                    : SendWithToken(serialized, highPriority: false, _cts.Token);
                if (!sent)
                {
                    if (epochCt.IsCancellationRequested && !_cts.IsCancellationRequested)
                    {
                        RollbackUnqueuedFrameInflight(frameSeq, frameGen);
                        return VideoFrameSendOutcome.SkippedStaleGeneration;
                    }
                    RollbackUnqueuedFrameInflight(frameSeq, frameGen);
                    return VideoFrameSendOutcome.TransportFailed;
                }

                return VideoFrameSendOutcome.Sent;
            }
        }
        catch (OperationCanceledException)
        {
            RollbackUnqueuedFrameInflight(frameSeq, frameGen);
            return _cts.IsCancellationRequested ? VideoFrameSendOutcome.TransportFailed : VideoFrameSendOutcome.SkippedStaleGeneration;
        }
        catch (ObjectDisposedException) when (!_cts.IsCancellationRequested)
        {
            RollbackUnqueuedFrameInflight(frameSeq, frameGen);
            return VideoFrameSendOutcome.SkippedStaleGeneration;
        }
        finally
        {
            if (gateAcquired) _videoSendOrderGate.Release();
        }
    }

    private async Task<VideoFrameSendOutcome> SendRegisteredVideoFramePooledAsync(PendingVideoFrame frame)
    {
        BeforeVideoFrameSendHookForTest?.Invoke(frame.Seq, frame.Generation);
        CancellationToken epochCt;
        CancellationTokenSource linkedCts;
        lock (_recoveryStateLock)
        {
            epochCt = _videoSendEpochCts.Token;
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, epochCt);
        }

        bool gateAcquired = false;
        try
        {
            using (linkedCts)
            {
                await _videoSendOrderGate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                gateAcquired = true;

                if (_cts.IsCancellationRequested)
                {
                    RollbackUnqueuedFrameInflight(frame.Seq, frame.Generation);
                    frame.Owner.Dispose();
                    return VideoFrameSendOutcome.TransportFailed;
                }

                if (!ValidateGenerationOrMarkStale(frame.Seq, frame.Generation))
                {
                    frame.Owner.Dispose();
                    return VideoFrameSendOutcome.SkippedStaleGeneration;
                }

                if (_ch.UnderlyingStream is ReliableUdpStream udp && udp.MaxInflightPackets > 0)
                {
                    while (udp.CurrentInflightPackets >= udp.MaxInflightPackets)
                    {
                        linkedCts.Token.ThrowIfCancellationRequested();
                        await Task.Delay(5, linkedCts.Token).ConfigureAwait(false);
                    }
                    if (!ValidateGenerationOrMarkStale(frame.Seq, frame.Generation))
                    {
                        frame.Owner.Dispose();
                        return VideoFrameSendOutcome.SkippedStaleGeneration;
                    }
                }

                if (VideoFrameSendTransportForTest != null)
                {
                    if (frame.EmitEpochSkipBeforeSend && _ch.SupportsFastNackAndFrameBoundary)
                    {
                        VideoFrameSendTransportForTest(MessageCodec.FrameEpochSkip(frame.Seq, frame.Seq));
                        Interlocked.Increment(ref _frameEpochSkipCount);
                    }
                    byte[] copy = frame.Owner.Memory.Slice(0, frame.Length).ToArray();
                    frame.Owner.Dispose();
                    bool sentHook = VideoFrameSendTransportForTest(copy);
                    if (!sentHook)
                    {
                        RollbackUnqueuedFrameInflight(frame.Seq, frame.Generation);
                        return VideoFrameSendOutcome.TransportFailed;
                    }
                    return VideoFrameSendOutcome.Sent;
                }

                Interlocked.Exchange(ref _videoSendActive, 1);
                Interlocked.Exchange(ref _videoSendStartedTicks, Stopwatch.GetTimestamp());
                try
                {
                    if (frame.EmitEpochSkipBeforeSend && _ch.SupportsFastNackAndFrameBoundary)
                    {
                        var (skipOwner, skipLen) = MessageCodec.FrameEpochSkipRent(frame.Seq, frame.Seq);
                        await _ch.SendAsync(skipOwner, skipLen, highPriority: false, _cts.Token).ConfigureAwait(false);
                        Interlocked.Increment(ref _frameEpochSkipCount);
                    }
                    await _ch.SendAsync(frame.Owner, frame.Length, highPriority: false, _cts.Token).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Exchange(ref _videoSendStartedTicks, 0);
                    Interlocked.Exchange(ref _videoSendActive, 0);
                    _videoSlotFreedEvent.Set();
                }
                return VideoFrameSendOutcome.Sent;
            }
        }
        catch (OperationCanceledException)
        {
            frame.Owner.Dispose();
            RollbackUnqueuedFrameInflight(frame.Seq, frame.Generation);
            return _cts.IsCancellationRequested ? VideoFrameSendOutcome.TransportFailed : VideoFrameSendOutcome.SkippedStaleGeneration;
        }
        catch (ObjectDisposedException) when (!_cts.IsCancellationRequested && epochCt.IsCancellationRequested)
        {
            frame.Owner.Dispose();
            RollbackUnqueuedFrameInflight(frame.Seq, frame.Generation);
            return VideoFrameSendOutcome.SkippedStaleGeneration;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            frame.Owner.Dispose();
            RollbackUnqueuedFrameInflight(frame.Seq, frame.Generation);
            if (!epochCt.IsCancellationRequested) _cts.Cancel();
            return VideoFrameSendOutcome.TransportFailed;
        }
        finally
        {
            if (gateAcquired) _videoSendOrderGate.Release();
        }
    }

    private bool ValidateGenerationOrMarkStale(uint frameSeq, ulong frameGen)
    {
        lock (_inflightLock)
        {
            bool stillActive = !_pathRecovering && _inflightGeneration == frameGen && (AckMode == FrameAckMode.Sequence
                ? (_inflightFrames.TryGetValue(frameSeq, out var entry) && entry.Generation == frameGen)
                : _legacyInflightSentAt.Count > 0);
            if (stillActive) return true;

            if (AckMode == FrameAckMode.Sequence && _inflightFrames.TryGetValue(frameSeq, out var e) && e.Generation == frameGen)
            {
                _inflightFrames.Remove(frameSeq);
                _staleSeqs.Add(frameSeq);
                _inflight = _inflightFrames.Count;
            }
            Interlocked.Increment(ref _supersededFrameSendSkippedCount);
            return false;
        }
    }

    private async Task VideoSendLoopAsync()
    {
        try
        {
            while (await _videoSendChannel.Reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                while (_videoSendChannel.Reader.TryRead(out var item))
                {
                    _videoSlotFreedEvent.Set();

                    if (!item.IsPendingConfigKeyframe
                        && !item.IsKeyFrame
                        && item.EnqueuedAtMs > 0
                        && (_ch.UnderlyingStream is ReliableUdpStream || _ch.PendingLowPriorityCount > 0))
                    {
                        double sendSrttMs = (_ch.UnderlyingStream is ReliableUdpStream udpSend && udpSend.CurrentSrttMs > 0)
                            ? udpSend.CurrentSrttMs
                            : Math.Max(0.0, GetLastFrameRttMs());
                        long sendStaleDropMs = _ch.UnderlyingStream is ReliableUdpStream
                            ? Math.Max(250L, (long)(sendSrttMs * 3.0) + 120L)
                            : 160L;
                        long queuedAgeMs = _clock.ElapsedMilliseconds - item.EnqueuedAtMs;
                        if (queuedAgeMs > sendStaleDropMs)
                        {
                            RollbackUnqueuedFrameInflight(item.Seq, item.Generation);
                            item.Owner.Dispose();
                            Interlocked.Increment(ref _frameDropsTotal);
                            Interlocked.Increment(ref _supersededFrameSendSkippedCount);
                            Volatile.Write(ref _forceEpochSkipKeyframe, 1);
                            _keyframeRequested = true;
                            _ackEvent.Set();
                            continue;
                        }
                    }

                    var sendSw = Stopwatch.StartNew();
                    bool isCfgKf = item.IsPendingConfigKeyframe && item.StreamConfigVersion == Volatile.Read(ref _latestConfigVersion);
                    if (isCfgKf)
                    {
                        Volatile.Write(ref _configKeyframeSendStartAtMs, _clock.ElapsedMilliseconds);
                        Volatile.Write(ref _configKeyframeSendingVersion, item.StreamConfigVersion);
                    }
                    VideoFrameSendOutcome outcome;
                    try
                    {
                        outcome = await SendRegisteredVideoFramePooledAsync(item).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (isCfgKf)
                        {
                            Interlocked.CompareExchange(ref _configKeyframeSendingVersion, 0u, item.StreamConfigVersion);
                        }
                    }
                    sendSw.Stop();

                    if (outcome == VideoFrameSendOutcome.TransportFailed)
                    {
                        return;
                    }
                    if (outcome == VideoFrameSendOutcome.SkippedStaleGeneration)
                    {
                        if (item.IsPendingConfigKeyframe)
                        {
                            Interlocked.CompareExchange(ref _configKeyframeSentForVersion, 0u, item.StreamConfigVersion);
                        }
                        else if (!item.IsKeyFrame)
                        {
                            Volatile.Write(ref _forceEpochSkipKeyframe, 1);
                            _keyframeRequested = true;
                        }
                        continue;
                    }

                    long sentDoneMs = _clock.ElapsedMilliseconds;
                    Interlocked.Increment(ref _asyncFramesSentInWindow);
                    Interlocked.Add(ref _asyncFrameBytesInWindow, item.Length);
                    Volatile.Write(ref _asyncLastFrameSentAtMs, sentDoneMs);
                    if (item.IsPendingConfigKeyframe && item.StreamConfigVersion == Volatile.Read(ref _latestConfigVersion))
                    {
                        Volatile.Write(ref _lastConfigKeyframeSentAtMs, sentDoneMs);
                    }

                    if (_ch.UnderlyingStream is not ReliableUdpStream udpStream)
                    {
                        Volatile.Write(ref _lastSentTransportWaitMs, sendSw.Elapsed.TotalMilliseconds);
                        AddAsyncStallMs(sendSw.Elapsed.TotalMilliseconds);
                    }
                    else
                    {
                        double realWaitAndWriteMs = Math.Max(0.0, sendSw.Elapsed.TotalMilliseconds - udpStream.LastPacingWaitMs);
                        if (_ch.LastQueueWaitMs >= 10f || udpStream.LastSemaphoreWaitMs >= 10 || udpStream.LastSocketWriteDurationMs >= 25f)
                        {
                            AddAsyncStallMs(realWaitAndWriteMs);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Warn($"[HostSession] VideoSendLoop 結束: {ex.Message}");
        }
    }

    private readonly object _asyncMetricsLock = new();
    private void AddAsyncStallMs(double ms)
    {
        lock (_asyncMetricsLock) { _asyncStallMsInWindow += ms; }
    }
    private double ConsumeAsyncStallMs()
    {
        lock (_asyncMetricsLock)
        {
            double v = _asyncStallMsInWindow;
            _asyncStallMsInWindow = 0;
            return v;
        }
    }

    internal ulong RegisterFrameSentForTest(uint frameSeq, long? sentAtMsOverride = null)
    {
        long ts = sentAtMsOverride ?? _clock.ElapsedMilliseconds;
        Volatile.Write(ref _lastFrameSentAt, ts);
        return RegisterSentFrameInflight(frameSeq, ts);
    }

    internal FrameAckHandleResult InjectFrameAckForTest(byte[] msg)
    {
        if (msg.Length == 0 || msg[0] != (byte)ViewerMsg.FrameAck)
            throw new ArgumentException("訊息不是 ViewerMsg.FrameAck", nameof(msg));
        return HandleFrameAck(msg.AsSpan(1));
    }

    internal int ResetInflightForTest(string reason) => ResetInflightTracking(reason);

    /// <summary>
    /// Phase 5-4 / M4 無鎖防死鎖修復：P2P 路徑失效重連開始時呼叫。
    /// 絕不等待可能正阻塞在 ReliableUdpStream.WriteAsync 的 _videoSendOrderGate，
    /// 改以取消 _videoSendEpochCts 立即中斷卡住的視訊發送，並立即推進 ACK 世代防止舊路徑延遲 ACK 生效。
    /// </summary>
    private void DrainPendingVideoFramesWithRollback()
    {
        while (_videoSendChannel.Reader.TryRead(out var item))
        {
            RollbackUnqueuedFrameInflight(item.Seq, item.Generation);
            if (item.IsPendingConfigKeyframe)
            {
                Interlocked.CompareExchange(ref _configKeyframeSentForVersion, 0u, item.StreamConfigVersion);
            }
            try { item.Owner.Dispose(); } catch { }
        }
    }

    public int BeginPathRecovery()
    {
        CancellationTokenSource oldEpochCts;
        int cleared;
        lock (_recoveryStateLock)
        {
            _pathRecovering = true;
            _recoveryEpochSeq++;
            cleared = ResetInflightTracking("PathRecovery");
            DrainPendingVideoFramesWithRollback();
            oldEpochCts = _videoSendEpochCts;
            _videoSendEpochCts = new CancellationTokenSource();
        }
        try { oldEpochCts.Cancel(); } catch { }
        _ackEvent.Set();
        _videoSlotFreedEvent.Set();
        return cleared;
    }

    /// <summary>
    /// Phase 5-4：P2P 路徑切換成功後呼叫。
    /// </summary>
    public void CompletePathRecovery(uint newPathEpoch)
    {
        bool gateAcquired = false;
        try
        {
            gateAcquired = _videoSendOrderGate.Wait(250);
            lock (_recoveryStateLock)
            {
                _recoveryEpochSeq++;
                Volatile.Write(ref _currentPathEpoch, newPathEpoch);
                Interlocked.Increment(ref _pathRecoveryCount);
                ResetInflightTracking("PathRecoveryComplete");
                _pathRecovering = false;
                Interlocked.Exchange(ref _pathRecoveryCompletedFlag, 1);
                Interlocked.Exchange(ref _forceAudioResetFlag, 1);
                _keyframeRequested = true;
                _ackEvent.Set();
                _videoSlotFreedEvent.Set();
            }
        }
        finally
        {
            if (gateAcquired) _videoSendOrderGate.Release();
        }
    }

    // ---------------------------------------------------------------- 接收
    private async Task ReceiveLoopAsync()
    {
        var ct = _cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var pkt = await _ch.ReceivePooledAsync(ct).ConfigureAwait(false);
                Interlocked.Exchange(ref _lastInboundActivityTicks, Stopwatch.GetTimestamp());
                if (pkt.Length == 0) continue;
                Dispatch(pkt.Span);
            }
        }
        finally
        {
            _cts.Cancel();
            _ackEvent.Set();
        }
    }

    private void Dispatch(ReadOnlySpan<byte> msg)
    {
        _peerSessionReady = true;
        var r = new PacketReader(msg[1..]);
        switch ((ViewerMsg)msg[0])
        {
            case ViewerMsg.Disconnect:
            {
                Log.Info($"控制端 {ViewerName} 要求中斷連線");
                _sessionClosed = true;
                _cts.Cancel();
                _ackEvent.Set();
                _ch.Dispose();
                break;
            }
            case ViewerMsg.MouseMove:
            {
                int x = r.I32(), y = r.I32();
                _input.Post(() => _injector.MouseMove(x, y));
                break;
            }
            case ViewerMsg.MouseButton:
            {
                var b = (MouseButtonId)r.U8(); bool down = r.Bool(); int x = r.I32(), y = r.I32();
                _input.Post(() => _injector.MouseButton(b, down, x, y));
                break;
            }
            case ViewerMsg.MouseWheel:
            {
                int delta = r.I32(); bool h = r.Bool(); int x = r.I32(), y = r.I32();
                _input.Post(() => _injector.Wheel(delta, h, x, y));
                break;
            }
            case ViewerMsg.Key:
            {
                ushort vk = r.U16(), scan = r.U16(); var flags = (KeyFlags)r.U8();
                _input.Post(() => _injector.Key(vk, scan, flags));
                break;
            }
            case ViewerMsg.Text:
            {
                var text = r.Str();
                _input.Post(() => _injector.Text(text));
                break;
            }
            case ViewerMsg.LockKeys:
            {
                var s = r.U8();
                _input.Post(() => _injector.SyncLockKeys(s));
                break;
            }
            case ViewerMsg.Special:
            {
                var a = (SpecialAction)r.U8();
                _input.Post(() => _injector.Special(a));
                break;
            }
            case ViewerMsg.ReleaseAll:
                _input.Post(_injector.ReleaseAll);
                break;
            case ViewerMsg.FrameAck:
            {
                HandleFrameAck(msg[1..]);
                break;
            }
            case ViewerMsg.SelectMonitor:
                _requestedSelection = r.Str();
                _ackEvent.Set();
                break;
            case ViewerMsg.VideoSettings:
                _quality = Math.Clamp((int)r.U8(), 10, 100);
                _maxFps = Math.Clamp((int)r.U8(), 1, 120);
                _lossless = r.Bool();
                if (r.Remaining > 0)
                {
                    var m = (ResolutionMode)r.U8();
                    if (Enum.IsDefined(m))
                    {
                        _resolutionMode = m;
                        _captureActions.Enqueue(() => _requestedMode = m);
                        _ackEvent.Set();
                    }
                }
                break;
            case ViewerMsg.StreamConfigAck:
            {
                var (cfgVer, _, _) = MessageCodec.ReadStreamConfigAck(ref r);
                lock (_configAckLock)
                {
                    uint latestCfg = Volatile.Read(ref _latestConfigVersion);
                    if (cfgVer > _ackedConfigVersion && cfgVer <= latestCfg)
                        _ackedConfigVersion = cfgVer;
                }
                _ackEvent.Set();
                break;
            }
            case ViewerMsg.ViewerTelemetry:
            {
                var vt = MessageCodec.ReadViewerTelemetry(ref r);
                Volatile.Write(ref _lastViewerTelemetry, vt);
                Volatile.Write(ref _lastViewerTelemetryAtMs, _clock.ElapsedMilliseconds);
                break;
            }
            case ViewerMsg.RequestKeyframe:
                _keyframeRequested = true;
                ResetInflightTracking("RequestKeyframe");
                _ackEvent.Set();
                break;
            case ViewerMsg.Ping:
            {
                var ts = r.I64();
                var pw = PacketWriter.Rent((byte)HostMsg.Pong, 16).I64(ts);
                var owner = pw.DetachOwner(out int len);
                _ = _ch.TrySendAsync(owner, len, highPriority: true);
                break;
            }
            case ViewerMsg.Clipboard:
                _ui.SetClipboardText(r.Str());
                break;
            case ViewerMsg.ImeMode:
            {
                var mode = (ImeSyncMode)r.U8();
                _imeMode = mode;
                _imeChannel.Writer.TryWrite(new ImeWorkItem(ImeWorkKind.ResetMode, default));
                break;
            }
            case ViewerMsg.ImeSet:
            {
                var s = MessageCodec.ReadIme(ref r);
                _imeChannel.Writer.TryWrite(new ImeWorkItem(ImeWorkKind.ApplyBound, s));
                break;
            }
            case ViewerMsg.CodecCapabilities:
            {
                var caps = MessageCodec.ReadCodecCapabilities(ref r);
                _peerCodecCapabilities = caps;
                _ackEvent.Set();
                break;
            }
            case ViewerMsg.AudioControl:
            {
                var (enabled, targetBitrateBps) = MessageCodec.ReadAudioControl(ref r);
                ApplyViewerAudioControl(enabled, targetBitrateBps);
                break;
            }
            default:
                Log.Warn($"未知訊息 0x{msg[0]:X2}");
                break;
        }
    }

    // ---------------------------------------------------------------- 輸入法背景工作者（與擷取迴圈徹底解耦）
    private async Task ImeWorkerLoopAsync()
    {
        var ct = _cts.Token;
        long nextPollMs = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                while (_imeChannel.Reader.TryRead(out var work))
                {
                    if (work.Kind == ImeWorkKind.ResetMode)
                    {
                        _boundIme = null;
                        _lastReportedIme = null;
                    }
                    else if (work.Kind == ImeWorkKind.ApplyBound && _imeMode == ImeSyncMode.Bound)
                    {
                        _boundIme = work.State;
                        await _ime.ApplyAsync(work.State, ct).ConfigureAwait(false);
                        _imeGraceUntil = _clock.ElapsedMilliseconds + 400;
                        _lastReportedIme = work.State;
                    }
                }

                long now = _clock.ElapsedMilliseconds;
                if (now >= nextPollMs)
                {
                    nextPollMs = now + 200;
                    await PollImeAsync(ct).ConfigureAwait(false);
                }

                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                waitCts.CancelAfter(200);
                try { await _imeChannel.Reader.WaitToReadAsync(waitCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Warn($"[HostSession] IME 背景工作者結束: {ex.Message}");
        }
    }

    private async Task PollImeAsync(CancellationToken ct)
    {
        long now = _clock.ElapsedMilliseconds;
        if (_imeMode == ImeSyncMode.Local)
        {
            _ime.ForceAlphanumeric();
            var caret = ImeController.GetCaretScreenRect();
            var key = caret == null ? "" : $"{caret.Value.Left},{caret.Value.Top},{caret.Value.Height}";
            if (key != _lastCaret)
            {
                _lastCaret = key;
                var origin = _injector.Origin;
                var w = PacketWriter.Rent((byte)HostMsg.Caret, 16).Bool(caret != null);
                if (caret != null) w.I32(caret.Value.Left - origin.X).I32(caret.Value.Top - origin.Y).I32(caret.Value.Height);
                else w.I32(0).I32(0).I32(0);
                var owner = w.DetachOwner(out int len);
                await _ch.TrySendAsync(owner, len, highPriority: _peerSessionReady, ct).ConfigureAwait(false);
            }
            return;
        }

        var cur = _ime.Read();
        if (cur == null) return;
        var fg = _ime.LastForeground;
        bool foregroundChanged = fg != _lastImeForeground;
        _lastImeForeground = fg;

        if (now < _imeGraceUntil) return;

        if (foregroundChanged && _boundIme is { } bound && !cur.Value.SameMode(bound))
        {
            await _ime.ApplyAsync(bound, ct).ConfigureAwait(false);
            _imeGraceUntil = _clock.ElapsedMilliseconds + 400;
            return;
        }

        if (_lastReportedIme is not { } last || !cur.Value.SameMode(last) || cur.Value.KeyboardLayout != last.KeyboardLayout)
        {
            _boundIme = cur;
            _lastReportedIme = cur;
            var (owner, len) = MessageCodec.ImeRent((byte)HostMsg.ImeState, cur.Value);
            await _ch.TrySendAsync(owner, len, highPriority: _peerSessionReady, ct).ConfigureAwait(false);
        }
    }

    // ---------------------------------------------------------------- 擷取
    internal static int ComputeEffectiveMaxInflight(
        float rttMs,
        int targetFps,
        float effectiveWaitMs,
        int sendQueuePending,
        float udpLossRatePercent,
        float retransRatePercent,
        int rtoDelta,
        float arqFinalSuccessRatePercent,
        float inflightRatio,
        bool isCongested,
        int avgFrameSizeBytes,
        float estimatedBandwidthMbps)
    {
        bool fecAbsorbedLoss = retransRatePercent <= 1.5f && arqFinalSuccessRatePercent >= 99.5f && rtoDelta == 0;
        if (rttMs < 25f
            || effectiveWaitMs >= 15f
            || sendQueuePending > 0
            || (!fecAbsorbedLoss && udpLossRatePercent > 1.0f)
            || retransRatePercent > 1.5f
            || rtoDelta > 0
            || arqFinalSuccessRatePercent < 99.0f
            || inflightRatio >= 0.35f
            || isCongested)
        {
            return MaxInflight;
        }

        if (avgFrameSizeBytes <= 0 && estimatedBandwidthMbps <= 0f)
        {
            return MaxInflight;
        }

        double pipelineCycleSec = (rttMs + 12.0) / 1000.0;
        int desired = Math.Clamp((int)Math.Ceiling(Math.Max(1, targetFps) * pipelineCycleSec), MaxInflight, MaxDynamicInflight);
        double budgetBytes = 192.0 * 1024.0;
        if (estimatedBandwidthMbps > 0f)
        {
            double bdpBytes = estimatedBandwidthMbps * 125_000.0 * (rttMs / 1000.0);
            budgetBytes = Math.Min(budgetBytes, bdpBytes * 0.75);
        }

        int effectiveAvgFrameBytes = avgFrameSizeBytes > 0 ? avgFrameSizeBytes : 32 * 1024;
        int maxByBytes = Math.Max(MaxInflight, (int)(budgetBytes / effectiveAvgFrameBytes));

        return Math.Clamp(Math.Min(desired, maxByBytes), MaxInflight, MaxDynamicInflight);
    }

    private bool SendWithToken(byte[] data, bool highPriority, CancellationToken ct)
    {
        try
        {
            _ch.SendAsync(data, highPriority && _peerSessionReady, ct).GetAwaiter().GetResult();
            return true;
        }
        catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            _cts.Cancel();
            return false;
        }
    }

    private bool Send(byte[] data, bool highPriority = false) => SendWithToken(data, highPriority, _cts.Token);

    private bool SendPooled((IMemoryOwner<byte> Owner, int Length) packet, bool highPriority)
    {
        try
        {
            _ch.SendAsync(packet.Owner, packet.Length, highPriority && _peerSessionReady, _cts.Token).GetAwaiter().GetResult();
            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            packet.Owner.Dispose();
            _cts.Cancel();
            return false;
        }
    }

    private static IntPtr CreatePacingTimer()
    {
        try
        {
            IntPtr h = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_MANUAL_RESET | CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
            if (h != IntPtr.Zero) return h;
            return CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_MANUAL_RESET, TIMER_ALL_ACCESS);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private static void WaitHybridTicks(long targetTicks, IntPtr hTimer)
    {
        while (true)
        {
            long now = Stopwatch.GetTimestamp();
            long remTicks = targetTicks - now;
            if (remTicks <= 0) return;

            double remMs = (remTicks * 1000.0) / Stopwatch.Frequency;
            if (remMs < 0.2) return;

            double waitMs = Math.Min(remMs, 15.0);
            if (hTimer != IntPtr.Zero && waitMs >= 0.2)
            {
                long dueTime100Ns = -Math.Max(1_000L, (long)(waitMs * 10_000.0));
                if (SetWaitableTimerEx(hTimer, ref dueTime100Ns, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0))
                {
                    WaitForSingleObject(hTimer, 20);
                    continue;
                }
            }

            if (remMs < 1.2) return;
            Thread.Sleep(Math.Max(1, (int)(remMs - 0.5)));
        }
    }

    private void CaptureLoop()
    {
        Win32.timeBeginPeriod(1);
        Win32.SetThreadExecutionState(Win32.ES_CONTINUOUS | Win32.ES_DISPLAY_REQUIRED | Win32.ES_SYSTEM_REQUIRED);
        IntPtr hPacingTimer = CreatePacingTimer();
        IScreenCapturer? cap = null;
        FrameEncoder? enc = null;
        MfHardwareVideoEncoder? hwEnc = null;
        bool hwEncFailed = false;
        bool hwEncPrimed = false;
        int hwConsecutiveNoOutput = 0;
        int hwConsecutiveNoIdr = 0;
        bool hwForceNextKeyframe = false;
        bool prevGotFrame = false;
        int hwEncW = 0, hwEncH = 0, hwEncFps = 0;
        int consecutiveLargeMotionFrames = 0;
        long lastLargeMotionAtMs = 0;
        bool hwEncSlowFallback = false;
        double hwEncodeEmaMs = 0;
        int hwEncodeSamples = 0;
        AdaptiveResolutionController? adaptiveCtrl = null;
        List<MonitorInfo> monitors = MonitorsOverride?.Invoke() ?? MonitorEnumerator.GetMonitors();
        string selection = (monitors.FirstOrDefault(m => m.Primary) ?? monitors.FirstOrDefault())?.DeviceName ?? AllMonitors;
        int monitorLayoutVersion = MonitorEnumerator.LayoutVersion;
        bool needRecreate = true;
        long lastMonitorCheck = 0, lastFrameAt = -1000;
        long nextCaptureDueTicks = Stopwatch.GetTimestamp();
        long lastSampleAt = 0, lastTelemetryPushAt = 0, lastTelemetryLogAt = 0;
        uint seq = 0;
        uint frameVersion = 0;
        uint streamConfigVersion = 0;
        long configSentAt = 0;
        bool configRetrySent = false;
        bool hasCapturedOnce = false;
        bool pendingSwitchKeyframe = false;
        int failures = 0;
        long dxgiRetryAt = 0;

        int capturesInWindow = 0;
        int captureNoUpdateInWindow = 0;
        int sourceUpdatesInWindow = 0;
        double encodeMsInWindow = 0;
        double transportStallMsInWindow = 0;
        long dropsInWindow = 0;
        int lastAvgFrameSizeBytes = 0;
        float lastActualSendFps = 0f;
        float lastCaptureFps = 0f;
        float lastSourceFps = 0f;
        float lastAvgEncodeMs = 0f;
        float lastEstimatedBwMbps = 0f;
        bool lastCongestionWarning = false;
        int congestionQualityReduction = 0;
        float lastPacingWaitMs = 0f;
        float lastSocketWriteMs = 0f;
        double prevTotalPacingMs = 0;
        double prevTotalSocketWriteMs = 0;

        long prevPktSent = 0, prevUniqueLost = 0, prevRetrans = 0, prevAcked = 0;
        long prevRtoTimeouts = 0, prevFastRetrans = 0, prevBytesAcked = 0, prevWireBytesSent = 0, prevUnrecoverableLost = 0;
        long lastSampleBytesAcked = 0;
        void SyncUdpTelemetryBaseline(ReliableUdpStream? udpSource)
        {
            if (udpSource == null) return;
            prevPktSent = udpSource.TotalPacketsSent;
            prevUniqueLost = udpSource.UniquePacketsLost;
            prevRetrans = udpSource.TotalRetransmissions;
            prevAcked = udpSource.UniquePacketsAcked;
            prevRtoTimeouts = udpSource.TotalRtoTimeouts;
            prevFastRetrans = udpSource.TotalFastRetransmits;
            prevBytesAcked = udpSource.TotalPayloadBytesAcked;
            prevWireBytesSent = udpSource.TotalWireBytesSent;
            prevUnrecoverableLost = udpSource.TotalUnrecoverableLost;
            lastSampleBytesAcked = prevBytesAcked;
            prevTotalPacingMs = udpSource.TotalPacingWaitMs;
            prevTotalSocketWriteMs = udpSource.TotalSocketWriteDurationMs;
        }
        SyncUdpTelemetryBaseline(_ch.UnderlyingStream as ReliableUdpStream);

        void DisposeHwEncoder()
        {
            hwEnc?.Dispose();
            hwEnc = null;
            hwEncW = 0;
            hwEncH = 0;
            hwEncFps = 0;
            hwEncPrimed = false;
            hwConsecutiveNoOutput = 0;
            hwConsecutiveNoIdr = 0;
            hwForceNextKeyframe = false;
            consecutiveLargeMotionFrames = 0;
            lastLargeMotionAtMs = 0;
            hwEncodeEmaMs = 0;
            hwEncodeSamples = 0;
            if (cap is DxgiCapturer dx)
            {
                dx.SkipCpuReadbackForGpuEncoder = false;
            }
        }

        void TriggerConfigSwitch(AdaptiveDecision d, long ts)
        {
            if (enc == null || cap == null || adaptiveCtrl == null) return;
            streamConfigVersion++;
            Volatile.Write(ref _latestConfigVersion, streamConfigVersion);
            enc.ConfigureStreamResolution(d.Profile.StreamWidth, d.Profile.StreamHeight);
            if (cap is DxgiCapturer dx)
                dx.DirtyExpandPx = (d.Profile.StreamWidth != cap.Width || d.Profile.StreamHeight != cap.Height) ? 2 : 0;
            DisposeHwEncoder();
            hwEncSlowFallback = false;
            configSentAt = ts;
            configRetrySent = false;
            Volatile.Write(ref _configKeyframeSentForVersion, 0u);
            Volatile.Write(ref _configKeyframeSendingVersion, 0u);
            Volatile.Write(ref _configKeyframeSendStartAtMs, 0L);
            Volatile.Write(ref _lastConfigKeyframeSentAtMs, 0L);
            pendingSwitchKeyframe = true;
            ResetInflightTracking("ConfigSwitch");
            SendPooled(MessageCodec.StreamConfigRent(
                streamConfigVersion,
                cap.Width,
                cap.Height,
                d.Profile.StreamWidth,
                d.Profile.StreamHeight,
                d.NewLevel,
                adaptiveCtrl.Mode,
                d.Reason), highPriority: true);
            configSentAt = _clock.ElapsedMilliseconds;
        }

        uint ComputeTargetHwBitrateBps(int w, int h, int fps, int q, int qRed, float estBwMbps)
        {
            int effQ = q >= 95 ? q : Math.Max(20, q - qRed);
            double pixelsPerSec = (double)w * h * Math.Clamp(fps, 15, 120);
            double bppFactor = 0.04 + (effQ / 100.0) * 0.14; // ~3 Mbps - 18 Mbps @ 1080p60
            double target = Math.Clamp(pixelsPerSec * bppFactor, 800_000, 28_000_000);
            if (estBwMbps >= 1.5f)
            {
                // Leave ~15% headroom for FEC/ARQ/audio/control on constrained WAN links
                target = Math.Min(target, Math.Max(800_000.0, estBwMbps * 850_000.0));
            }
            return (uint)target;
        }

        try
        {
            DesktopHelper.SyncThreadDesktop();
            SendPooled(MessageCodec.MonitorListRent(monitors, selection), highPriority: true);

            try
            {
                var wpBytes = DesktopHelper.GetDesktopWallpaperBytes();
                if (wpBytes != null && wpBytes.Length > 0)
                {
                    SendPooled(MessageCodec.WallpaperRent(wpBytes), highPriority: false);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("讀取並傳送被控端桌布失敗: " + ex.Message);
            }

            while (!_cts.IsCancellationRequested)
            {
                long now = _clock.ElapsedMilliseconds;
                while (_captureActions.TryDequeue(out var action))
                {
                    try { action(); } catch (Exception ex) { Log.Warn("擷取執行緒動作失敗: " + ex.Message); }
                }

                bool checkMonitors = MonitorsOverride != null
                    ? (now - lastMonitorCheck > 1000)
                    : (MonitorEnumerator.ConsumeDisplayChanged(ref monitorLayoutVersion) || (now - lastMonitorCheck > 15_000));
                if (checkMonitors)
                {
                    lastMonitorCheck = now;
                    var m = MonitorsOverride?.Invoke() ?? MonitorEnumerator.GetMonitors();
                    if (!MonitorEnumerator.SameLayout(m, monitors))
                    {
                        Log.Info($"偵測到螢幕配置變更：{m.Count} 個螢幕");
                        monitors = m;
                        if (selection != AllMonitors && monitors.All(x => x.DeviceName != selection))
                            selection = (monitors.FirstOrDefault(x => x.Primary) ?? monitors.FirstOrDefault())?.DeviceName ?? AllMonitors;
                        SendPooled(MessageCodec.MonitorListRent(monitors, selection), highPriority: true);
                        needRecreate = true;
                    }
                }

                var req = _requestedSelection;
                if (req != null)
                {
                    _requestedSelection = null;
                    if (req == AllMonitors || monitors.Any(x => x.DeviceName == req))
                    {
                        if (req != selection)
                        {
                            selection = req;
                            needRecreate = true;
                            SendPooled(MessageCodec.MonitorListRent(monitors, selection), highPriority: true);
                        }
                    }
                }

                if (needRecreate || cap == null)
                {
                    DisposeHwEncoder();
                    cap?.Dispose();
                    cap = null;
                    var mon = selection == AllMonitors ? null : monitors.FirstOrDefault(x => x.DeviceName == selection);
                    try
                    {
                        cap = CapturerOverride?.Invoke(mon, AllowDxgi && now >= dxgiRetryAt)
                            ?? CapturerFactory.Create(mon, AllowDxgi && now >= dxgiRetryAt);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("建立擷取器失敗: " + ex.Message);
                        Thread.Sleep(500);
                        continue;
                    }
                    CaptureMethod = cap.Name;
                    var bounds = mon?.Bounds ?? MonitorEnumerator.VirtualScreen;
                    _injector.Origin = bounds.Location;
                    enc = new FrameEncoder(cap.Width, cap.Height);
                    adaptiveCtrl = new AdaptiveResolutionController(cap.Width, cap.Height, _resolutionMode);
                    streamConfigVersion++;
                    Volatile.Write(ref _latestConfigVersion, streamConfigVersion);
                    lock (_configAckLock) { _ackedConfigVersion = streamConfigVersion; }
                    Volatile.Write(ref _configKeyframeSentForVersion, 0u);
                    Volatile.Write(ref _configKeyframeSendingVersion, 0u);
                    Volatile.Write(ref _configKeyframeSendStartAtMs, 0L);
                    Volatile.Write(ref _lastConfigKeyframeSentAtMs, 0L);
                    hasCapturedOnce = false;
                    pendingSwitchKeyframe = false;
                    hwEncFailed = false;
                    hwEncSlowFallback = false;
                    ResetInflightTracking("CapturerRecreate");
                    _cursor.Reset();
                    _lastCaret = "~";
                    var infoWriter = PacketWriter.Rent((byte)HostMsg.StreamInfo, 64)
                        .Str(selection).I32(cap.Width).I32(cap.Height).I32(bounds.X).I32(bounds.Y).Str(cap.Name);
                    SendPooled((infoWriter.DetachOwner(out int infoLen), infoLen), highPriority: true);
                    SendPooled(MessageCodec.StreamConfigRent(
                        streamConfigVersion,
                        cap.Width,
                        cap.Height,
                        adaptiveCtrl.CurrentProfile.StreamWidth,
                        adaptiveCtrl.CurrentProfile.StreamHeight,
                        adaptiveCtrl.CurrentLevel,
                        adaptiveCtrl.Mode,
                        adaptiveCtrl.LastReason), highPriority: true);
                    Log.Info($"開始擷取 {selection} {cap.Width}x{cap.Height}（{cap.Name}）");
                    needRecreate = false;
                }

                if (_requestedMode is { } reqMode && adaptiveCtrl != null)
                {
                    _requestedMode = null;
                    var modeDecision = adaptiveCtrl.SetMode(reqMode, now);
                    if (modeDecision.Changed)
                    {
                        TriggerConfigSwitch(modeDecision, now);
                    }
                }

                uint currentAckedConfig;
                lock (_configAckLock) { currentAckedConfig = _ackedConfigVersion; }
                uint curCfgKfSent = Volatile.Read(ref _configKeyframeSentForVersion);
                long effectiveConfigSentAt = configSentAt;
                bool cfgKfSendingNow = Volatile.Read(ref _configKeyframeSendingVersion) == streamConfigVersion;
                if (curCfgKfSent == streamConfigVersion)
                {
                    long kfStartAt = Volatile.Read(ref _configKeyframeSendStartAtMs);
                    long kfSentAt = Volatile.Read(ref _lastConfigKeyframeSentAtMs);
                    long latestKfAt = Math.Max(kfStartAt, kfSentAt);
                    if (latestKfAt > effectiveConfigSentAt) effectiveConfigSentAt = latestKfAt;
                }
                bool waitForSlowInFlightCfgKf = cfgKfSendingNow && (now - effectiveConfigSentAt) < 5000;
                if (currentAckedConfig < streamConfigVersion && !waitForSlowInFlightCfgKf && (now - effectiveConfigSentAt) >= 2000 && adaptiveCtrl != null && enc != null && cap != null)
                {
                    if (!configRetrySent)
                    {
                        configRetrySent = true;
                        Volatile.Write(ref _configKeyframeSentForVersion, 0u);
                        Volatile.Write(ref _configKeyframeSendingVersion, 0u);
                        Volatile.Write(ref _configKeyframeSendStartAtMs, 0L);
                        Volatile.Write(ref _lastConfigKeyframeSentAtMs, 0L);
                        pendingSwitchKeyframe = true;
                        ResetInflightTracking("ConfigSwitchRetry");
                        Log.Warn($"[HostSession] StreamConfig v{streamConfigVersion} ACK 逾時 (2000ms)，重送組態並重新發送 Keyframe。");
                        SendPooled(MessageCodec.StreamConfigRent(
                            streamConfigVersion,
                            cap.Width,
                            cap.Height,
                            adaptiveCtrl.CurrentProfile.StreamWidth,
                            adaptiveCtrl.CurrentProfile.StreamHeight,
                            adaptiveCtrl.CurrentLevel,
                            adaptiveCtrl.Mode,
                            adaptiveCtrl.LastReason), highPriority: true);
                        configSentAt = _clock.ElapsedMilliseconds;
                    }
                    else
                    {
                        lock (_configAckLock) { _ackedConfigVersion = streamConfigVersion; }
                        pendingSwitchKeyframe = true;
                        enc.RequestKeyframe();
                    }
                }

                if (adaptiveCtrl != null && (now - lastSampleAt >= TelemetryWindowMs || lastSampleAt == 0))
                {
                    double dtSec = lastSampleAt > 0 ? Math.Max(0.1, (now - lastSampleAt) / 1000.0) : 0.5;
                    lastSampleAt = now;

                    int winFramesSent = Interlocked.Exchange(ref _asyncFramesSentInWindow, 0);
                    long winFrameBytes = Interlocked.Exchange(ref _asyncFrameBytesInWindow, 0L);
                    float actualSendFps = (float)(winFramesSent / dtSec);
                    float captureFps = (float)(capturesInWindow / dtSec);
                    float sourceFps = (float)(sourceUpdatesInWindow / dtSec);
                    lastActualSendFps = actualSendFps;
                    lastCaptureFps = captureFps;
                    lastSourceFps = sourceFps;
                    if (winFramesSent > 0)
                    {
                        lastAvgFrameSizeBytes = (int)(winFrameBytes / winFramesSent);
                        lastAvgEncodeMs = (float)(encodeMsInWindow / winFramesSent);
                    }
                    else
                    {
                        lastAvgFrameSizeBytes = 0;
                        lastAvgEncodeMs = 0f;
                    }

                    bool isStreamActive = winFramesSent >= 2;
                    int winNoUpdate = captureNoUpdateInWindow;
                    double winStallMs = transportStallMsInWindow + ConsumeAsyncStallMs();

                    capturesInWindow = 0;
                    captureNoUpdateInWindow = 0;
                    sourceUpdatesInWindow = 0;
                    encodeMsInWindow = 0;
                    transportStallMsInWindow = 0;
                    long droppedDelta = dropsInWindow;
                    dropsInWindow = 0;

                    var rawVt = Volatile.Read(ref _lastViewerTelemetry);
                    long vtAgeMs = now - Volatile.Read(ref _lastViewerTelemetryAtMs);
                    var vt = (rawVt != null && vtAgeMs <= 1500) ? rawVt : null;
                    var udp = _ch.UnderlyingStream as ReliableUdpStream;
                    bool isUdp = udp != null;

                    var chWait = _ch.ConsumeWaitWindowSnapshot();
                    var udpWait = udp != null ? udp.ConsumeWaitWindowSnapshot() : default;
                    float waitLastMs = Math.Max(chWait.LastMs, udpWait.LastMs);
                    float waitAvgMs = Math.Max(chWait.EffectiveAverageWaitMs, udpWait.EffectiveAverageWaitMs);
                    float effectiveWaitMs = Math.Max(chWait.EffectiveWaitMs, udpWait.EffectiveWaitMs);

                    float udpLossRate = 0f, retransRate = 0f, arqSuccessRate = 100f;
                    float inflightRatio = 0f;
                    int inflightPkts = GetInflightCount();
                    int curEffectiveMaxInflight = Volatile.Read(ref _effectiveMaxInflight);
                    int maxWin = curEffectiveMaxInflight;
                    int rtoDelta = 0, fastDelta = 0;
                    float rttMs = GetLastFrameRttMs();
                    float currentRtoMs = 0f;
                    float goodputMbps = 0f;
                    float wireThroughputMbps = 0f;
                    long dAckedWindow = 0;
                    float dSockWrAvgMs = 0f;

                    if (udp != null)
                    {
                        long curSent = udp.TotalPacketsSent;
                        long curUniqueLost = udp.UniquePacketsLost;
                        long curRetrans = udp.TotalRetransmissions;
                        long curAcked = udp.UniquePacketsAcked;
                        long curRto = udp.TotalRtoTimeouts;
                        long curFast = udp.TotalFastRetransmits;
                        long curBytesAcked = udp.TotalPayloadBytesAcked;
                        long curWireSent = udp.TotalWireBytesSent;
                        long curUnrecoverable = udp.TotalUnrecoverableLost;
                        double curTotalPacingMs = udp.TotalPacingWaitMs;
                        double curTotalSockWrMs = udp.TotalSocketWriteDurationMs;

                        long dSent = Math.Max(0, curSent - prevPktSent);
                        long dUniqueLost = Math.Max(0, curUniqueLost - prevUniqueLost);
                        long dRetrans = Math.Max(0, curRetrans - prevRetrans);
                        long dAcked = Math.Max(0, curAcked - prevAcked);
                        dAckedWindow = dAcked;
                        rtoDelta = (int)Math.Max(0, curRto - prevRtoTimeouts);
                        fastDelta = (int)Math.Max(0, curFast - prevFastRetrans);
                        long dBytesAcked = Math.Max(0, curBytesAcked - lastSampleBytesAcked);
                        long dWireSent = Math.Max(0, curWireSent - prevWireBytesSent);
                        long dUnrecoverable = Math.Max(0, curUnrecoverable - prevUnrecoverableLost);
                        double dPacingMs = Math.Max(0.0, curTotalPacingMs - prevTotalPacingMs);
                        double dSockWrMs = Math.Max(0.0, curTotalSockWrMs - prevTotalSocketWriteMs);

                        prevPktSent = curSent;
                        prevUniqueLost = curUniqueLost;
                        prevRetrans = curRetrans;
                        prevAcked = curAcked;
                        prevRtoTimeouts = curRto;
                        prevFastRetrans = curFast;
                        lastSampleBytesAcked = curBytesAcked;
                        prevWireBytesSent = curWireSent;
                        prevUnrecoverableLost = curUnrecoverable;
                        prevTotalPacingMs = curTotalPacingMs;
                        prevTotalSocketWriteMs = curTotalSockWrMs;

                        lastPacingWaitMs = winFramesSent > 0 ? (float)(dPacingMs / winFramesSent) : 0f;
                        dSockWrAvgMs = winFramesSent > 0 ? (float)(dSockWrMs / winFramesSent) : 0f;
                        lastSocketWriteMs = dSockWrAvgMs;

                        udpLossRate = dSent > 0 ? Math.Min(100f, (float)(dUniqueLost * 100.0 / dSent)) : 0f;
                        retransRate = dSent > 0 ? Math.Min(100f, (float)(dRetrans * 100.0 / dSent)) : 0f;

                        int agedUnacked = udp.GetAgedUnackedCount(minRetries: 2);
                        long unrecovered = dUnrecoverable + (dAcked == 0 && rtoDelta > 0 ? Math.Max(agedUnacked, rtoDelta) : agedUnacked);
                        long totalOutcomes = dAcked + unrecovered;
                        arqSuccessRate = totalOutcomes > 0
                            ? Math.Clamp((float)(dAcked * 100.0 / totalOutcomes), 0f, 100f)
                            : 100f;

                        inflightPkts = udp.CurrentInflightPackets;
                        maxWin = udp.MaxInflightPackets;
                        inflightRatio = maxWin > 0 ? (float)inflightPkts / maxWin : 0f;
                        rttMs = (float)(udp.CurrentSrttMs > 0 ? udp.CurrentSrttMs : rttMs);
                        currentRtoMs = udp.CurrentRtoMs;

                        goodputMbps = (float)(dBytesAcked * 8.0 / dtSec / 1_000_000.0);
                        wireThroughputMbps = (float)(dWireSent * 8.0 / dtSec / 1_000_000.0);

                        float deliverySample = udp.ConsumeDeliveryBandwidthSampleMbps();
                        if (winFramesSent == 0 && dAcked == 0)
                        {
                            lastEstimatedBwMbps = 0f;
                        }
                        else if (deliverySample > 0f)
                        {
                            lastEstimatedBwMbps = lastEstimatedBwMbps <= 0 ? deliverySample : (lastEstimatedBwMbps * 0.6f + deliverySample * 0.4f);
                        }
                        else if (dAcked == 0)
                        {
                            lastEstimatedBwMbps = 0f;
                        }
                    }
                    int rawPending = _ch.PendingLowPriorityCount;
                    int effectivePending = Math.Max(0, rawPending - Volatile.Read(ref _videoSendActive));
                    if (udp == null)
                    {
                        lastPacingWaitMs = 0f;
                        lastSocketWriteMs = winFramesSent > 0 ? _ch.LastWriteDurationMs : 0f;
                        bool tcpHasBackpressure = effectivePending > 0 || effectiveWaitMs >= 10f || _ch.LastWriteDurationMs >= 25f;
                        inflightRatio = tcpHasBackpressure
                            ? (float)GetInflightCount() / Math.Max(1, curEffectiveMaxInflight)
                            : 0f;
                        goodputMbps = (float)(winFrameBytes * 8.0 / dtSec / 1_000_000.0);
                    }

                    bool isStreamIdle = winFramesSent == 0 && dAckedWindow == 0;
                    var (avgMbps, peakMbps) = _ch.GetWindowedThroughputMbps(TelemetryWindowMs);
                    if (!isUdp) wireThroughputMbps = avgMbps;

                    bool hasTransportQueueSignal =
                        effectiveWaitMs >= 10f
                        || effectivePending >= 1
                        || udpLossRate > 1.0f
                        || retransRate > 1.5f
                        || rtoDelta > 0
                        || inflightRatio >= 0.25f
                        || (isUdp
                            ? (udp!.LastSemaphoreWaitMs >= 10 || dSockWrAvgMs >= 25f || (winFramesSent > 0 && udp.LastSocketWriteDurationMs >= 30f))
                            : _ch.LastWriteDurationMs >= 30f);

                    bool isTransportConstrained =
                        droppedDelta > 0
                        || (winStallMs >= dtSec * 250.0 && hasTransportQueueSignal)
                        || (winNoUpdate == 0 && winStallMs >= dtSec * 80.0 && winFramesSent > 0 && actualSendFps < _maxFps * 0.85f && hasTransportQueueSignal)
                        || ((effectiveWaitMs >= 20f || lastSocketWriteMs >= 30f || udpLossRate > 2.0f || retransRate > 2.5f || rtoDelta > 0 || effectivePending >= 2)
                            && actualSendFps < _maxFps * 0.85f);

                    float transportWaitMs = isUdp ? Math.Max(effectiveWaitMs, lastSocketWriteMs) : effectiveWaitMs;
                    float avgDecMs = isStreamIdle && vt == null ? 0f : (vt?.AvgDecodeDurationMs ?? 0f);
                    float avgRenMs = isStreamIdle && vt == null ? 0f : (vt?.AvgRenderDurationMs ?? 0f);
                    float e2eDelay = transportWaitMs + lastAvgEncodeMs + (rttMs * 0.5f) + avgDecMs + avgRenMs;
                    float viewerRenderFpsRaw = vt?.RenderFps ?? 0f;
                    float telemetryRenderFps = viewerRenderFpsRaw;

                    var sample = new AdaptiveSample(
                        NowMs: now,
                        SendQueueWaitMs: transportWaitMs,
                        SendQueuePending: effectivePending,
                        UdpRawLossRatePercent: udpLossRate,
                        RetransmissionRatePercent: retransRate,
                        ArqFinalSuccessRatePercent: arqSuccessRate,
                        InflightRatio: inflightRatio,
                        RtoTimeoutsDelta: rtoDelta,
                        FastRetransmitsDelta: fastDelta,
                        TargetFps: _maxFps,
                        ActualFps: actualSendFps,
                        FrameDropsDelta: droppedDelta,
                        EndToEndDelayMs: e2eDelay,
                        IsStreamActive: isStreamActive,
                        SendQueueWaitAvgMs: waitAvgMs,
                        SendQueueWaitLastMs: waitLastMs,
                        SourceFps: sourceFps,
                        CaptureFps: captureFps,
                        ViewerRenderFps: viewerRenderFpsRaw,
                        IsTransportConstrained: isTransportConstrained);

                    var decision = adaptiveCtrl.Evaluate(in sample);
                    if (decision.Changed)
                    {
                        TriggerConfigSwitch(decision, now);
                    }

                    int nextReduction =
                        (transportWaitMs >= 250f || retransRate >= 8.0f || rtoDelta >= 4 || inflightRatio >= 0.80f || (isTransportConstrained && adaptiveCtrl.CongestionWarning && transportWaitMs >= 120f))
                            ? 10
                            : (adaptiveCtrl.CongestionWarning || isTransportConstrained || transportWaitMs >= 100f || retransRate >= 5.0f || rtoDelta >= 2 || inflightRatio >= 0.60f)
                                ? 5
                                : 0;
                    congestionQualityReduction = nextReduction > 0
                        ? nextReduction
                        : (isStreamIdle ? 0 : Math.Max(0, congestionQualityReduction - 5));

                    int nextMaxInflight = ComputeEffectiveMaxInflight(
                        rttMs,
                        _maxFps,
                        transportWaitMs,
                        effectivePending,
                        udpLossRate,
                        retransRate,
                        rtoDelta,
                        arqSuccessRate,
                        inflightRatio,
                        isCongested: adaptiveCtrl.CongestionWarning || isTransportConstrained,
                        lastAvgFrameSizeBytes,
                        lastEstimatedBwMbps);
                    Volatile.Write(ref _effectiveMaxInflight, nextMaxInflight);

                    if (hwEncSlowFallback && (isUdp || adaptiveCtrl.CongestionWarning || congestionQualityReduction > 0 || adaptiveCtrl.CurrentLevel != ResolutionLevel.Level0 || effectiveWaitMs >= 15f))
                    {
                        hwEncSlowFallback = false;
                        consecutiveLargeMotionFrames = 0;
            lastLargeMotionAtMs = 0;
                        hwEncodeSamples = 0;
                        hwEncodeEmaMs = 0;
                    }

                    var prof = adaptiveCtrl.CurrentProfile;
                    var telemetry = new HostStreamTelemetry
                    {
                        ConfigVersion = streamConfigVersion,
                        Mode = adaptiveCtrl.Mode,
                        Level = adaptiveCtrl.CurrentLevel,
                        OriginalWidth = prof.OriginalWidth,
                        OriginalHeight = prof.OriginalHeight,
                        StreamWidth = prof.StreamWidth,
                        StreamHeight = prof.StreamHeight,
                        Quality = _quality,
                        EffectiveEncodingQuality = _quality >= 95 ? _quality : Math.Max(20, _quality - congestionQualityReduction),
                        TargetFps = _maxFps,
                        ActualSendFps = lastActualSendFps,
                        ViewerRenderFps = telemetryRenderFps,
                        FrameDropCount = Interlocked.Read(ref _frameDropsTotal),
                        SendQueuePending = effectivePending,
                        SendQueueWaitMs = effectiveWaitMs,
                        SendQueueWaitLastMs = waitLastMs,
                        SendQueueWaitMaxMs = effectiveWaitMs,
                        SendQueueWaitAvgMs = waitAvgMs,
                        PacingWaitMs = lastPacingWaitMs,
                        SocketWriteDurationMs = lastSocketWriteMs,
                        SourceFrameRate = lastSourceFps,
                        CaptureFrameRate = lastCaptureFps,
                        SendFrameRate = lastActualSendFps,
                        RenderFrameRate = telemetryRenderFps,
                        TargetFrameRate = _maxFps,
                        TelemetryWindowMs = TelemetryWindowMs,
                        IsStreamIdle = isStreamIdle,
                        GoodputMbps = goodputMbps,
                        WireThroughputMbps = wireThroughputMbps,
                        EffectiveMaxInflightFrames = nextMaxInflight,
                        EndToEndDelayStages = "QueueWait+Encode+RTT/2+Decode+Render (不含Capture/Display)",
                        UdpRawLossRate = udpLossRate,
                        RetransmissionRate = retransRate,
                        ArqFinalSuccessRate = arqSuccessRate,
                        InflightPackets = inflightPkts,
                        MaxWindowSize = maxWin,
                        RtoTimeoutCount = udp != null ? (int)Math.Min(int.MaxValue, udp.TotalRtoTimeouts) : 0,
                        FastRetransmitCount = udp != null ? (int)Math.Min(int.MaxValue, udp.TotalFastRetransmits) : 0,
                        RttMs = rttMs,
                        CurrentRtoMs = currentRtoMs,
                        EndToEndDelayMs = e2eDelay,
                        AvgThroughputMbps = avgMbps,
                        PeakThroughputMbps = peakMbps,
                        EstimatedBandwidthMbps = isUdp ? lastEstimatedBwMbps : 0f,
                        AverageFrameSizeBytes = lastAvgFrameSizeBytes,
                        AvgEncodeDurationMs = lastAvgEncodeMs,
                        AvgDecodeDurationMs = avgDecMs,
                        AvgRenderDurationMs = avgRenMs,
                        DecodeFailureCount = vt?.DecodeFailureCount ?? 0,
                        CongestionWarning = adaptiveCtrl.CongestionWarning,
                        IsUdpTransport = isUdp,
                        LastSwitchReason = adaptiveCtrl.LastReason,
                        TransportSummary = isUdp
                            ? $"UDP P2P | Loss={udpLossRate:F1}% | Retrans={retransRate:F1}% | ARQ={arqSuccessRate:F1}% | Inflight={inflightPkts}/{maxWin} | Pipe={nextMaxInflight} | RTO={currentRtoMs:F0}ms"
                            : $"TCP LAN | QueueWait={effectiveWaitMs:F1}ms(Avg={waitAvgMs:F1}) | Inflight={inflightPkts}/{maxWin}"
                    };
                    LatestTelemetry = telemetry;

                    if (decision.Changed || adaptiveCtrl.CongestionWarning != lastCongestionWarning || now - lastTelemetryLogAt >= 5000)
                    {
                        if (!isStreamIdle || decision.Changed || adaptiveCtrl.CongestionWarning != lastCongestionWarning || lastTelemetryLogAt == 0)
                        {
                            lastTelemetryLogAt = now;
                            Log.Info($"[HostTelemetry] {telemetry.FormatLogSummary()}");
                        }
                    }

                    bool urgentTelemetry = decision.Changed || adaptiveCtrl.CongestionWarning != lastCongestionWarning;
                    if (urgentTelemetry || (now - lastTelemetryPushAt >= 1000 && (Volatile.Read(ref _videoSendActive) == 0 || now - lastTelemetryPushAt >= 1500)))
                    {
                        lastCongestionWarning = adaptiveCtrl.CongestionWarning;
                        lastTelemetryPushAt = now;
                        SendPooled(MessageCodec.StreamTelemetryRent(telemetry), highPriority: true);
                    }
                }

                // 游標形狀（高優先權 Lane 0）
                var cursorMsg = _cursor.Poll();
                if (cursorMsg != null) Send(cursorMsg, highPriority: true);

                if (_pathRecovering)
                {
                    _ackEvent.WaitOne(15);
                    continue;
                }

                if (Interlocked.Exchange(ref _pathRecoveryCompletedFlag, 0) == 1)
                {
                    SyncUdpTelemetryBaseline(_ch.UnderlyingStream as ReliableUdpStream);
                    if (cap != null && enc != null && adaptiveCtrl != null)
                    {
                        streamConfigVersion++;
                        Volatile.Write(ref _latestConfigVersion, streamConfigVersion);
                        pendingSwitchKeyframe = true;
                        configSentAt = now;
                        configRetrySent = false;
                        Volatile.Write(ref _configKeyframeSentForVersion, 0u);
                        Volatile.Write(ref _configKeyframeSendingVersion, 0u);
                        Volatile.Write(ref _configKeyframeSendStartAtMs, 0L);
                        Volatile.Write(ref _lastConfigKeyframeSentAtMs, 0L);
                        _keyframeRequested = true;
                        DisposeHwEncoder();
                        hwEncSlowFallback = false;
                        SendPooled(MessageCodec.StreamConfigRent(
                            streamConfigVersion,
                            cap.Width,
                            cap.Height,
                            enc.StreamWidth,
                            enc.StreamHeight,
                            adaptiveCtrl.CurrentLevel,
                            adaptiveCtrl.Mode,
                            "PathRecovered"), highPriority: true);
                        configSentAt = _clock.ElapsedMilliseconds;
                    }
                    lastFrameAt = now;
                }

                uint ackedCfgBeforeCapture;
                lock (_configAckLock) { ackedCfgBeforeCapture = _ackedConfigVersion; }
                bool waitingForConfigAck = ackedCfgBeforeCapture < streamConfigVersion;
                curCfgKfSent = Volatile.Read(ref _configKeyframeSentForVersion);
                if (waitingForConfigAck && curCfgKfSent == streamConfigVersion)
                {
                    long effectiveCfgSentAt = Math.Max(configSentAt, Math.Max(Volatile.Read(ref _configKeyframeSendStartAtMs), Volatile.Read(ref _lastConfigKeyframeSentAtMs)));
                    long waitBudgetMs = Math.Clamp(2000 - (now - effectiveCfgSentAt), 5, 25);
                    _ackEvent.WaitOne((int)waitBudgetMs);
                    continue;
                }

                int activeMaxInflight = Volatile.Read(ref _effectiveMaxInflight);
                int curInflight = GetInflightCount();
                if (curInflight >= activeMaxInflight)
                {
                    long latestSentAt = Math.Max(lastFrameAt, Volatile.Read(ref _asyncLastFrameSentAtMs));
                    double srttMs = (_ch.UnderlyingStream is ReliableUdpStream udpForWait && udpForWait.CurrentSrttMs > 0)
                        ? udpForWait.CurrentSrttMs
                        : Math.Max(0.0, GetLastFrameRttMs());
                    long waitLimit = Math.Max(400L, (long)(srttMs * 3.0) + 150L);
                    if (now - latestSentAt > waitLimit)
                    {
                        dropsInWindow++;
                        Interlocked.Increment(ref _frameDropsTotal);
                        if (now - _lastKeyframeSentAt >= 350)
                        {
                            Log.Warn($"[HostSession] 影格確認逾時 ({waitLimit}ms無回覆)，重置串流管線並請求關鍵影格 (Inflight={curInflight})");
                            _keyframeRequested = true;
                            _lastKeyframeSentAt = now;
                            hwForceNextKeyframe = true;
                        }
                        else
                        {
                            Log.Warn($"[HostSession] 影格確認逾時但處於關鍵影格冷卻中 ({now - _lastKeyframeSentAt}ms < 350ms)，僅重置 Inflight 佇列");
                        }
                        Volatile.Write(ref _forceEpochSkipKeyframe, 1);
                        ResetInflightTracking("Timeout1200ms");
                    }
                    else
                    {
                        var waitSw = Stopwatch.StartNew();
                        _ackEvent.WaitOne(15);
                        waitSw.Stop();
                        transportStallMsInWindow += waitSw.Elapsed.TotalMilliseconds;
                        continue;
                    }
                }

                bool needConfigKeyframe = waitingForConfigAck && curCfgKfSent != streamConfigVersion;
                bool immediateSwitchFrame = (pendingSwitchKeyframe || needConfigKeyframe) && hasCapturedOnce;
                bool isUdpTransport = _ch.UnderlyingStream is ReliableUdpStream;
                if (!immediateSwitchFrame && !needConfigKeyframe && isUdpTransport && _ch.PendingLowPriorityCount > 0)
                {
                    double preCapSrttMs = (_ch.UnderlyingStream is ReliableUdpStream udpPre && udpPre.CurrentSrttMs > 0)
                        ? udpPre.CurrentSrttMs
                        : Math.Max(0.0, GetLastFrameRttMs());
                    long preCapStaleMs = Math.Max(MaxStaleFrameAgeMs, (long)(preCapSrttMs * 1.6) + 20L);
                    if (_ch.OldestPendingLowPriorityAgeMs > preCapStaleMs)
                    {
                        var ageWaitSw = Stopwatch.StartNew();
                        _videoSlotFreedEvent.WaitOne(8);
                        ageWaitSw.Stop();
                        if (_ch.PendingLowPriorityCount > 0 && _ch.OldestPendingLowPriorityAgeMs > preCapStaleMs)
                        {
                            transportStallMsInWindow += ageWaitSw.Elapsed.TotalMilliseconds;
                            captureNoUpdateInWindow++;
                            continue;
                        }
                    }
                }
                long sendStartedTicks = Interlocked.Read(ref _videoSendStartedTicks);
                bool tcpWriteBusy = !isUdpTransport && sendStartedTicks != 0 && Stopwatch.GetElapsedTime(sendStartedTicks).TotalMilliseconds >= 15.0;
                if (!immediateSwitchFrame && !needConfigKeyframe && (_videoSendChannel.Reader.Count > 0 || tcpWriteBusy))
                {
                    var slotWaitSw = Stopwatch.StartNew();
                    _videoSlotFreedEvent.WaitOne(15);
                    slotWaitSw.Stop();
                    sendStartedTicks = Interlocked.Read(ref _videoSendStartedTicks);
                    tcpWriteBusy = !isUdpTransport && sendStartedTicks != 0 && Stopwatch.GetElapsedTime(sendStartedTicks).TotalMilliseconds >= 15.0;
                    if (_videoSendChannel.Reader.Count > 0 || tcpWriteBusy)
                    {
                        transportStallMsInWindow += slotWaitSw.Elapsed.TotalMilliseconds;
                        captureNoUpdateInWindow++;
                        continue;
                    }
                }

                double intervalTicks = (double)Stopwatch.Frequency / Math.Max(1, _maxFps);
                bool isDxgiCap = cap is DxgiCapturer;
                if (!immediateSwitchFrame)
                {
                    long curTs = Stopwatch.GetTimestamp();
                    if ((!isDxgiCap || prevGotFrame) && curTs < nextCaptureDueTicks)
                    {
                        WaitHybridTicks(nextCaptureDueTicks, hPacingTimer);
                        curTs = Stopwatch.GetTimestamp();
                    }

                    if (curTs - nextCaptureDueTicks > (long)(intervalTicks * 2.0))
                        nextCaptureDueTicks = curTs + (long)intervalTicks;
                    else
                        nextCaptureDueTicks += (long)intervalTicks;
                }

                long capRecoveryEpoch = Volatile.Read(ref _recoveryEpochSeq);
                if (_pathRecovering || Volatile.Read(ref _pathRecoveryCompletedFlag) != 0)
                {
                    continue;
                }

                int intervalMs = Math.Max(1, (int)Math.Round(1000.0 / Math.Max(1, _maxFps)));
                bool firstCaptureBeforeThis = !hasCapturedOnce;
                bool got;
                try
                {
                    int capTimeoutMs = isDxgiCap ? (immediateSwitchFrame ? 0 : Math.Min(intervalMs, 8)) : 0;
                    got = cap!.Capture(capTimeoutMs);
                    prevGotFrame = got;
                    capturesInWindow++;
                    if (got)
                    {
                        hasCapturedOnce = true;
                        if (firstCaptureBeforeThis)
                        {
                            nextCaptureDueTicks = Stopwatch.GetTimestamp() + (long)intervalTicks;
                        }
                    }
                    failures = 0;
                }
                catch (Exception ex)
                {
                    prevGotFrame = false;
                    failures++;
                    Log.Warn($"擷取中斷（{cap?.Name}）：{ex.Message}");
                    if (cap is DxgiCapturer && failures >= 3) dxgiRetryAt = _clock.ElapsedMilliseconds + 10_000;
                    DisposeHwEncoder();
                    cap?.Dispose();
                    cap = null;
                    DesktopHelper.SyncThreadDesktop();
                    Thread.Sleep(Math.Min(1000, 50 * failures));
                    continue;
                }

                if (!hasCapturedOnce && !got)
                {
                    consecutiveLargeMotionFrames = 0;
            lastLargeMotionAtMs = 0;
                    captureNoUpdateInWindow++;
                    continue;
                }

                if (_pathRecovering || Volatile.Read(ref _pathRecoveryCompletedFlag) != 0)
                {
                    continue;
                }

                bool forceKeyThisFrame = false;
                if (immediateSwitchFrame || needConfigKeyframe)
                {
                    enc!.RequestKeyframe();
                    forceKeyThisFrame = true;
                    pendingSwitchKeyframe = false;
                }

                var peerCaps = _peerCodecCapabilities;
                bool peerHybridSharp = (peerCaps & ProtocolCapabilities.HybridSharpTiles) != 0;
                enc!.Quality = _quality;
                enc.CongestionQualityReduction = congestionQualityReduction;
                enc.Lossless = _lossless;
                enc.PreferLz4ForLossless = (peerCaps & ProtocolCapabilities.TileLz4) != 0;
                enc.PreferHybridSharpTiles = peerHybridSharp;
                enc.RefineDelayMs = peerHybridSharp ? 80 : 350;
                if (_keyframeRequested || Volatile.Read(ref _forceEpochSkipKeyframe) != 0)
                {
                    _keyframeRequested = false;
                    enc.RequestKeyframe();
                    forceKeyThisFrame = true;
                    hwForceNextKeyframe = true;
                }

                // 閒置 DXGI 短路：無新畫面、無強制 Keyframe 且無待補送圖塊時直接略過 FrameEncoder.Encode（零配置）
                if (!got)
                {
                    consecutiveLargeMotionFrames = 0;
            lastLargeMotionAtMs = 0;
                }
                if (!got && !forceKeyThisFrame && !(_lossless && enc.HasReadyRefine(now)))
                {
                    captureNoUpdateInWindow++;
                    continue;
                }

                // 決定是否使用硬體 H.264 / HEVC 編碼器
                bool allowHwCodec = EnableHardwareVideoCodec
                    && (peerCaps & (ProtocolCapabilities.VideoH264 | ProtocolCapabilities.VideoHevc)) != 0
                    && !hwEncFailed
                    && !hwEncSlowFallback
                    && enc.StreamWidth >= 64
                    && enc.StreamHeight >= 64;

                uint ackedCfg;
                lock (_configAckLock) { ackedCfg = _ackedConfigVersion; }
                bool isPendingConfigKeyframe = ackedCfg < streamConfigVersion;

                bool isLargeForHw = false;
                bool isSceneCutForHw = false;
                if (allowHwCodec && got)
                {
                    if (cap is DxgiCapturer dxCur && dxCur.SkipCpuReadbackForGpuEncoder)
                    {
                        isLargeForHw = true;
                    }
                    else if (!forceKeyThisFrame && !isPendingConfigKeyframe && !cap.Frame.IsKeyFrame)
                    {
                        if (!cap.Frame.HasMetadata)
                        {
                            isLargeForHw = true;
                        }
                        else if (cap.Frame.DirtyRectangles is { Count: > 0 } dl)
                        {
                            long area = 0;
                            for (int i = 0; i < dl.Count; i++) area += (long)dl[i].Width * dl[i].Height;
                            long totalCapPixels = (long)cap.Width * cap.Height;
                            isLargeForHw = area >= (long)(totalCapPixels * 0.12);
                            // 僅於靜止或低變動後突發 >= 60% 畫面切換時視為 Scene Cut，避免連續全螢幕動態播放期間每 1s 強塞 IDR
                            isSceneCutForHw = area >= (long)(totalCapPixels * 0.60)
                                && consecutiveLargeMotionFrames == 0
                                && (lastLargeMotionAtMs == 0 || (now - lastLargeMotionAtMs >= 500));
                        }
                    }
                }
                consecutiveLargeMotionFrames = isLargeForHw ? (consecutiveLargeMotionFrames + 1) : 0;
                if (isLargeForHw) lastLargeMotionAtMs = now;

                // 當偵測到 >= 12% 動態更新或已啟用 DXGI GPU 零拷貝紋理時啟動/維持 HW H.264/HEVC，停止動態後 80ms 自動補送 Lz4Delta 無損銳利文字。
                bool useHwForThisFrame = false;
                if (allowHwCodec && got && (hwEnc != null || consecutiveLargeMotionFrames >= 1))
                {
                    if (hwEnc == null || hwEncW != enc.StreamWidth || hwEncH != enc.StreamHeight || hwEncFps != _maxFps)
                    {
                        DisposeHwEncoder();
                        VideoCodecKind? chosenKind = null;
                        var hostHw = MfCodecProbe.ProbeHostHardwareEncoders();
                        if ((peerCaps & hostHw & ProtocolCapabilities.VideoH264) != 0) chosenKind = VideoCodecKind.H264;
                        else if ((peerCaps & hostHw & ProtocolCapabilities.VideoHevc) != 0) chosenKind = VideoCodecKind.Hevc;

                        if (chosenKind.HasValue)
                        {
                            var dx = cap as DxgiCapturer;
                            uint bps = ComputeTargetHwBitrateBps(enc.StreamWidth, enc.StreamHeight, _maxFps, _quality, congestionQualityReduction, lastEstimatedBwMbps);
                            bool canShareDxgi = dx != null;
                            hwEnc = MfHardwareVideoEncoder.TryCreate(
                                chosenKind.Value,
                                enc.StreamWidth,
                                enc.StreamHeight,
                                _maxFps,
                                bps,
                                canShareDxgi ? dx!.Device : null,
                                canShareDxgi ? dx!.Context : null,
                                _quality);
                            if (hwEnc != null)
                            {
                                hwEncW = enc.StreamWidth;
                                hwEncH = enc.StreamHeight;
                                hwEncFps = _maxFps;
                                // SkipCpuReadbackForGpuEncoder 僅在第一張 IDR 順利產出且 SupportsGpuInput 為真時才啟用
                            }
                            else
                            {
                                hwEncFailed = true;
                            }
                        }
                    }

                    if (hwEnc != null)
                    {
                        if (cap is DxgiCapturer dx && dx.SkipCpuReadbackForGpuEncoder)
                        {
                            useHwForThisFrame = true;
                        }
                        else if (forceKeyThisFrame || isPendingConfigKeyframe || !hwEncPrimed || !cap.Frame.HasMetadata)
                        {
                            useHwForThisFrame = true;
                        }
                        else if (cap.Frame.DirtyRectangles is { Count: > 0 } dirtyList)
                        {
                            long area = 0;
                            for (int i = 0; i < dirtyList.Count; i++) area += (long)dirtyList[i].Width * dirtyList[i].Height;
                            useHwForThisFrame = area >= (long)(cap.Width * cap.Height * 0.12);
                        }
                    }
                }
                else if (!allowHwCodec && hwEnc != null)
                {
                    DisposeHwEncoder();
                    forceKeyThisFrame = true;
                    enc.RequestKeyframe();
                }

                var encSw = Stopwatch.StartNew();
                IMemoryOwner<byte>? pktOwner = null;
                int pktLen = 0;
                bool isKeyFrameOut = false;
                bool encodedOk = false;

                if (useHwForThisFrame && hwEnc != null)
                {
                    uint targetBps = ComputeTargetHwBitrateBps(enc.StreamWidth, enc.StreamHeight, _maxFps, _quality, congestionQualityReduction, lastEstimatedBwMbps);
                    hwEnc.UpdateBitrate(targetBps);
                    hwEnc.UpdateQuality(_quality);
                    var dx = cap as DxgiCapturer;
                    var gpuTex = (dx != null && dx.SkipCpuReadbackForGpuEncoder) ? dx.LastGpuTexture : null;
                    bool sceneCutIdr = isSceneCutForHw && hwEncPrimed && (now - _lastKeyframeSentAt >= 2000);
                    bool hwCallOk = hwEnc.EncodeFrame(
                        gpuTex,
                        cap.Frame.Data,
                        cap.Frame.Stride,
                        cap.Width,
                        cap.Height,
                        forceKeyThisFrame || isPendingConfigKeyframe || cap.Frame.IsKeyFrame || !hwEncPrimed || hwForceNextKeyframe || sceneCutIdr || Volatile.Read(ref _forceEpochSkipKeyframe) != 0,
                        out byte[]? hwBuf,
                        out int hwLen,
                        out bool hwIdr,
                        out bool needMoreInput);

                    if (!hwCallOk)
                    {
                        if (hwBuf != null) ArrayPool<byte>.Shared.Return(hwBuf);
                        Log.Warn("[HostSession] 硬體視訊編碼器執行失敗，自動無縫退回 SIMD Tile/LZ4/JPEG 模式。");
                        DisposeHwEncoder();
                        hwEncFailed = true;
                        enc.RequestKeyframe();
                        forceKeyThisFrame = true;
                        if (dx != null && cap.Frame.Data == IntPtr.Zero && !dx.ReadbackLastGpuTextureToCpu())
                        {
                            continue;
                        }
                    }
                    else if (hwBuf == null || hwLen <= 0)
                    {
                        if (hwBuf != null) ArrayPool<byte>.Shared.Return(hwBuf);
                        hwConsecutiveNoOutput++;
                        if (hwConsecutiveNoOutput > 4)
                        {
                            Log.Warn("[HostSession] 硬體視訊編碼器連續未輸出有效影格，退回 SIMD Tile/LZ4/JPEG 模式。");
                            DisposeHwEncoder();
                            hwEncFailed = true;
                            enc.RequestKeyframe();
                            forceKeyThisFrame = true;
                            if (dx != null && cap.Frame.Data == IntPtr.Zero && !dx.ReadbackLastGpuTextureToCpu())
                            {
                                continue;
                            }
                        }
                        else
                        {
                            hwForceNextKeyframe = !hwEncPrimed || isPendingConfigKeyframe || forceKeyThisFrame || needMoreInput;
                            continue;
                        }
                    }
                    else
                    {
                        hwConsecutiveNoOutput = 0;
                        try
                        {
                            if ((isPendingConfigKeyframe || !hwEncPrimed || Volatile.Read(ref _forceEpochSkipKeyframe) != 0) && !hwIdr)
                            {
                                hwConsecutiveNoIdr++;
                                hwForceNextKeyframe = true;
                                _keyframeRequested = true;
                                if (hwConsecutiveNoIdr > 4)
                                {
                                    Log.Warn("[HostSession] 硬體視訊編碼器未如期輸出 IDR 關鍵影格，退回 SIMD Tile/LZ4/JPEG 模式。");
                                    DisposeHwEncoder();
                                    hwEncFailed = true;
                                    enc.RequestKeyframe();
                                    forceKeyThisFrame = true;
                                    if (dx != null && cap.Frame.Data == IntPtr.Zero && !dx.ReadbackLastGpuTextureToCpu())
                                    {
                                        continue;
                                    }
                                }
                                else
                                {
                                    continue;
                                }
                            }
                            else
                            {
                                hwConsecutiveNoIdr = 0;
                                hwForceNextKeyframe = false;
                                if (hwIdr)
                                {
                                    hwEncPrimed = true;
                                    if (dx != null && hwEnc.SupportsGpuInput)
                                    {
                                        dx.SkipCpuReadbackForGpuEncoder = true;
                                    }
                                }

                                sourceUpdatesInWindow++;
                                uint nextSeq = ++seq;
                                uint currentBase = hwIdr ? 0 : frameVersion;
                                frameVersion = nextSeq;
                                if (hwIdr) _lastKeyframeSentAt = now;
                                isKeyFrameOut = hwIdr;
                                (pktOwner, pktLen) = FrameEncoder.SerializeVideoCodecFramePooled(
                                    hwEnc.CodecKind,
                                    nextSeq,
                                    frameVersion,
                                    currentBase,
                                    hwEnc.EncodedWidth,
                                    hwEnc.EncodedHeight,
                                    streamConfigVersion,
                                    hwIdr,
                                    configChanged: isPendingConfigKeyframe,
                                    hwBuf.AsSpan(0, hwLen));
                                if (_lossless && !cap.Frame.IsKeyFrame && !isPendingConfigKeyframe)
                                {
                                    long dirtyAreaRefine = 0;
                                    if (cap.Frame.DirtyRectangles is { Count: > 0 } refRects)
                                    {
                                        for (int i = 0; i < refRects.Count; i++)
                                            dirtyAreaRefine += (long)refRects[i].Width * refRects[i].Height;
                                    }
                                    // 僅對局部非全螢幕動態 (<45% 區域) 標記延遲無損補送；連續全螢幕動態播放不標記 Refine 以免無損補送撐爆記憶體與頻寬
                                    if (cap.Frame.HasMetadata && dirtyAreaRefine > 0 && dirtyAreaRefine < (long)(cap.Width * cap.Height * 0.45))
                                    {
                                        enc.MarkExternalDirtyForRefine(cap.Frame.DirtyRectangles, cap.Width, cap.Height, now);
                                    }
                                }
                                encodedOk = true;
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(hwBuf);
                        }
                    }
                }

                if (!encodedOk && cap.Frame.Data == IntPtr.Zero && cap is DxgiCapturer dxCpuNeeded)
                {
                    dxCpuNeeded.ReadbackLastGpuTextureToCpu();
                }

                if (!encodedOk && cap.Frame.Data != IntPtr.Zero)
                {
                    uint nextSeqCandidate = seq + 1;
                    bool encodedTile = enc.TryEncodeAndSerializePooled(
                        cap.Frame,
                        got,
                        _clock.ElapsedMilliseconds,
                        nextSeqCandidate,
                        nextSeqCandidate,
                        frameVersion, // placeholder, corrected below only if not FullFrame
                        streamConfigVersion,
                        out var frameType,
                        out _,
                        out pktOwner,
                        out pktLen);

                    if (encodedTile && pktOwner != null)
                    {
                        if (isPendingConfigKeyframe && (frameType != FrameType.FullFrame || Volatile.Read(ref _configKeyframeSentForVersion) == streamConfigVersion))
                        {
                            pktOwner.Dispose();
                            pktOwner = null;
                            continue;
                        }

                        // Patch baseVersion in header to 0 when FullFrame (offset 13 in VideoFrame payload: 1(type)+4(seq)+4(w)+4(h)+4(frameVer) = 17)
                        if (frameType == FrameType.FullFrame)
                        {
                            BinaryPrimitives.WriteUInt32LittleEndian(pktOwner.Memory.Span.Slice(17, 4), 0u);
                            _lastKeyframeSentAt = now;
                            isKeyFrameOut = true;
                        }
                        if (got && hwEnc != null)
                        {
                            hwForceNextKeyframe = true;
                        }
                        seq = nextSeqCandidate;
                        frameVersion = nextSeqCandidate;
                        sourceUpdatesInWindow++;
                        encodedOk = true;
                    }
                }

                encSw.Stop();

                if (encodedOk
                    && useHwForThisFrame
                    && !isUdpTransport
                    && cap is not DxgiCapturer
                    && !hwEncSlowFallback
                    && hwEnc != null
                    && hwEncPrimed
                    && !adaptiveCtrl!.CongestionWarning
                    && congestionQualityReduction == 0
                    && adaptiveCtrl.CurrentLevel == ResolutionLevel.Level0
                    && _ch.LastQueueWaitMs < 10f)
                {
                    double ms = encSw.Elapsed.TotalMilliseconds;
                    hwEncodeEmaMs = hwEncodeSamples == 0 ? ms : (hwEncodeEmaMs * 0.7 + ms * 0.3);
                    hwEncodeSamples++;
                    double slowThresholdMs = Math.Max(14.0, (1000.0 / Math.Max(1, _maxFps)) * 0.85);
                    if (hwEncodeSamples >= 4 && hwEncodeEmaMs > slowThresholdMs)
                    {
                        hwEncSlowFallback = true;
                        DisposeHwEncoder();
                        enc.RequestKeyframe();
                        _keyframeRequested = true;
                    }
                }

                if (encodedOk && pktOwner != null)
                {
                    encodeMsInWindow += encSw.Elapsed.TotalMilliseconds;

                    ulong frameGen = 0;
                    bool staleBeforeSend = false;
                    lock (_recoveryStateLock)
                    {
                        if (_pathRecovering
                            || Volatile.Read(ref _pathRecoveryCompletedFlag) != 0
                            || Volatile.Read(ref _recoveryEpochSeq) != capRecoveryEpoch
                            || streamConfigVersion != Volatile.Read(ref _latestConfigVersion))
                        {
                            staleBeforeSend = true;
                        }
                        else
                        {
                            long frameSentNow = _clock.ElapsedMilliseconds;
                            Volatile.Write(ref _lastFrameSentAt, frameSentNow);
                            frameGen = RegisterSentFrameInflight(seq, frameSentNow);
                            lastFrameAt = frameSentNow;
                            if (isPendingConfigKeyframe)
                            {
                                Volatile.Write(ref _configKeyframeSentForVersion, streamConfigVersion);
                            }
                        }
                    }

                    if (staleBeforeSend)
                    {
                        pktOwner.Dispose();
                        continue;
                    }

                    bool emitEpochSkip = isKeyFrameOut && Interlocked.Exchange(ref _forceEpochSkipKeyframe, 0) == 1;
                    var pending = new PendingVideoFrame(
                        seq,
                        frameGen,
                        pktOwner,
                        pktLen,
                        isPendingConfigKeyframe,
                        streamConfigVersion,
                        EnqueuedAtMs: _clock.ElapsedMilliseconds,
                        IsKeyFrame: isKeyFrameOut,
                        EmitEpochSkipBeforeSend: emitEpochSkip);
                    if (!_videoSendChannel.Writer.TryWrite(pending))
                    {
                        try
                        {
                            _videoSendChannel.Writer.WriteAsync(pending, _cts.Token).AsTask().GetAwaiter().GetResult();
                        }
                        catch
                        {
                            RollbackUnqueuedFrameInflight(seq, frameGen);
                            if (isPendingConfigKeyframe)
                            {
                                Interlocked.CompareExchange(ref _configKeyframeSentForVersion, 0u, streamConfigVersion);
                            }
                            pktOwner.Dispose();
                            break;
                        }
                    }
                    _ = isKeyFrameOut;
                }
                else
                {
                    captureNoUpdateInWindow++;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("擷取迴圈錯誤", ex);
            _cts.Cancel();
        }
        finally
        {
            DisposeHwEncoder();
            cap?.Dispose();
            if (hPacingTimer != IntPtr.Zero) CloseHandle(hPacingTimer);
            Win32.SetThreadExecutionState(Win32.ES_CONTINUOUS);
            Win32.timeEndPeriod(1);
        }
    }

    private void ApplyViewerAudioControl(bool enabled, int targetBitrateBps)
    {
        int clampedBps = AudioFormatSpec.ClampBitrateBps(targetBitrateBps);
        lock (_audioStateLock)
        {
            _audioTargetBitrateBps = clampedBps;
            _viewerAudioEnabled = enabled;

            if (_sessionClosed || _cts.IsCancellationRequested || !AllowAudio || !SupportsAudioOpus || !enabled)
            {
                _audioCapturer?.Stop();
                _audioEncoder?.ResetState();
                return;
            }

            _audioEncoder ??= new OpusAudioEncoder(clampedBps);
            _audioEncoder.SetBitrate(clampedBps);
            Interlocked.Exchange(ref _forceAudioResetFlag, 1);

            if (EnableAudioCaptureHardware)
            {
                _audioCapturer ??= new WasapiAudioCapturer(
                    OnCapturedAudioPcmFrame,
                    onDeviceRestarted: () => Interlocked.Exchange(ref _forceAudioResetFlag, 1));
                _audioCapturer.Start();
            }
        }
    }

    internal void OnCapturedAudioPcmFrame(ReadOnlySpan<short> pcmInterleaved)
    {
        if (_sessionClosed || _cts.IsCancellationRequested || _pathRecovering || !AllowAudio || !SupportsAudioOpus)
            return;

        OpusAudioEncoder? encoder;
        lock (_audioStateLock)
        {
            if (!_viewerAudioEnabled) return;
            encoder = _audioEncoder;
        }
        if (encoder == null) return;

        Span<byte> opusBuf = stackalloc byte[AudioFormatSpec.MaxOpusPacketBytes];
        if (!encoder.TryEncodeFrame(pcmInterleaved, opusBuf, out int opusLen, out bool wokeFromSilence))
            return;

        var flags = AudioPacketFlags.HasFec;
        if (wokeFromSilence || Interlocked.Exchange(ref _forceAudioResetFlag, 0) != 0)
            flags |= AudioPacketFlags.ResetStream;

        uint seq = Interlocked.Increment(ref _nextAudioSeq);
        uint tsMs = (uint)_clock.ElapsedMilliseconds;
        int packetLen = 13 + opusLen;
        byte[] rented = ArrayPool<byte>.Shared.Rent(packetLen);
        MessageCodec.WriteAudioPacket(rented.AsSpan(0, packetLen), seq, tsMs, flags, opusBuf[..opusLen]);

        if (!_audioSendChannel.Writer.TryWrite(new PendingAudioPacket(rented, packetLen)))
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private async Task AudioSendLoopAsync()
    {
        var ct = _cts.Token;
        try
        {
            while (await _audioSendChannel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (_audioSendChannel.Reader.TryRead(out var item))
                {
                    try
                    {
                        if (_sessionClosed || ct.IsCancellationRequested || _pathRecovering)
                            continue;
                        if (await _ch.TrySendAudioPacketAsync(item.Buffer.AsMemory(0, item.Length), ct).ConfigureAwait(false))
                        {
                            Interlocked.Increment(ref _audioPacketsSent);
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(item.Buffer);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Warn($"[HostSession] AudioSendLoop 結束: {ex.Message}");
        }
        finally
        {
            DrainPendingAudioPackets();
        }
    }

    private void DrainPendingAudioPackets()
    {
        while (_audioSendChannel.Reader.TryRead(out var item))
        {
            ArrayPool<byte>.Shared.Return(item.Buffer);
        }
    }

    private void StopAndDisposeAudio()
    {
        WasapiAudioCapturer? cap;
        OpusAudioEncoder? enc;
        lock (_audioStateLock)
        {
            _viewerAudioEnabled = false;
            cap = _audioCapturer;
            _audioCapturer = null;
            enc = _audioEncoder;
            _audioEncoder = null;
        }
        try { cap?.Dispose(); } catch { }
        try { enc?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        _sessionClosed = true;
        _cts.Cancel();
        StopAndDisposeAudio();
        _videoSendChannel.Writer.TryComplete();
        _audioSendChannel.Writer.TryComplete();
        _imeChannel.Writer.TryComplete();
        _ackEvent.Set();
        _videoSlotFreedEvent.Set();
        DrainPendingVideoFrames();
        DrainPendingAudioPackets();
        ClearInflightOnShutdown();
        _ch.Dispose();
    }
}
