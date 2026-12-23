using System.Buffers;
using RemoteDesk.Common;

namespace RemoteDesk.Audio;

/// <summary>
/// 低延遲自適應音訊 Jitter Buffer（預設 40–60 ms）：
/// - 使用 ArrayPool&lt;byte&gt; 儲存待播 Opus 封包，維持極低 GC 壓力。
/// - 掉單包時若下一包 (seq + 1) 已到達，自動以 Opus In-Band FEC 還原遺失影格。
/// - 連續掉包時執行 Opus 原生 PLC 平滑補音（上限 5 幀 = 100ms 並自動淡出至靜音）。
/// - 網路突發積壓超過上限時自動丟棄最舊封包，防止長時間連線延遲累積漂移。
/// </summary>
internal sealed class AudioJitterBuffer : IDisposable
{
    private const int MaxConsecutivePlcFrames = 5;

    private readonly struct BufferedPacket
    {
        public readonly uint Seq;
        public readonly byte[] Buffer;
        public readonly int Length;
        public readonly AudioPacketFlags Flags;

        public BufferedPacket(uint seq, byte[] buffer, int length, AudioPacketFlags flags)
        {
            Seq = seq;
            Buffer = buffer;
            Length = length;
            Flags = flags;
        }
    }

    private readonly object _lock = new();
    private readonly Dictionary<uint, BufferedPacket> _packets = new(32);
    private readonly int _targetDepthFrames;
    private readonly int _maxDepthFrames;

    private bool _hasNextSeq;
    private uint _nextExpectedSeq;
    private bool _buffering = true;
    private int _consecutivePlc;
    private bool _disposed;

    private long _packetsReceived;
    private long _packetsPlayed;
    private long _fecRecoveredCount;
    private long _plcConcealedCount;
    private long _lateDroppedCount;
    private long _overflowDroppedCount;

    /// <param name="targetDepthFrames">起播目標緩衝幀數（每幀 20ms：LAN 建議 2 幀 = 40ms，WAN 建議 3 幀 = 60ms）。</param>
    /// <param name="maxDepthFrames">最大緩衝上限（預設 8 幀 = 160ms，超過即追趕丟棄最舊幀）。</param>
    public AudioJitterBuffer(int targetDepthFrames = 3, int maxDepthFrames = 8)
    {
        _targetDepthFrames = Math.Clamp(targetDepthFrames, 1, 10);
        _maxDepthFrames = Math.Max(_targetDepthFrames + 3, maxDepthFrames);
    }

    private static int SeqDiff(uint a, uint b) => unchecked((int)(a - b));

    public void Reset()
    {
        lock (_lock)
        {
            ClearPacketsLocked();
            _hasNextSeq = false;
            _buffering = true;
            _consecutivePlc = 0;
        }
    }

    public void Push(uint seq, ReadOnlySpan<byte> opusPayload, AudioPacketFlags flags)
    {
        if (opusPayload.IsEmpty || opusPayload.Length > AudioFormatSpec.MaxOpusPacketBytes)
            return;

        lock (_lock)
        {
            if (_disposed) return;
            _packetsReceived++;

            bool isReset = (flags & AudioPacketFlags.ResetStream) != 0;
            if (isReset)
            {
                // 主機自靜音喚醒、重新切換音訊裝置或全新串流基準：
                // 僅忽略極近期亂序遲到的舊 ResetStream（落後 <= 64 幀），其餘皆平滑重置起播基準
                int diffFromExpected = _hasNextSeq ? SeqDiff(seq, _nextExpectedSeq) : 0;
                if (_packets.Count == 0 || !_hasNextSeq || diffFromExpected >= 0 || diffFromExpected < -64)
                {
                    ClearPacketsLocked();
                    _nextExpectedSeq = seq;
                    _hasNextSeq = true;
                    _buffering = true;
                    _consecutivePlc = 0;
                }
            }

            if (!_hasNextSeq)
            {
                _nextExpectedSeq = seq;
                _hasNextSeq = true;
                _buffering = true;
            }
            else if (!_buffering && SeqDiff(seq, _nextExpectedSeq) < 0)
            {
                // 遲到封包（播放指標已越過）：直接丟棄
                _lateDroppedCount++;
                return;
            }
            else if (_buffering && _packets.Count > 0 && SeqDiff(seq, _nextExpectedSeq) < 0)
            {
                // 緩衝階段收到較早亂序包（在合理窗口內）：往前對齊起播序號
                if (SeqDiff(_nextExpectedSeq, seq) <= _maxDepthFrames)
                {
                    _nextExpectedSeq = seq;
                }
                else
                {
                    _lateDroppedCount++;
                    return;
                }
            }

            if (_packets.ContainsKey(seq))
                return;

            byte[] rented = ArrayPool<byte>.Shared.Rent(opusPayload.Length);
            opusPayload.CopyTo(rented);
            _packets[seq] = new BufferedPacket(seq, rented, opusPayload.Length, flags);

            // 若緩衝深度超過上限（例如網路突發或時脈漂移），丟棄最舊幀追回至目標延遲
            if (_packets.Count > _maxDepthFrames)
            {
                TrimToTargetLocked();
            }
        }
    }

    public AudioPullOutcome PullNextPcmFrame(Span<short> pcmOut, OpusAudioDecoder decoder)
    {
        if (pcmOut.Length < AudioFormatSpec.FrameTotalSamples)
            throw new ArgumentException($"pcmOut 長度不足 ({pcmOut.Length})", nameof(pcmOut));

        BufferedPacket? exactPacket = null;
        BufferedPacket? fecLookaheadPacket = null;
        bool doPlc = false;
        bool fadeOutPlc = false;
        AudioPullOutcome earlyOutcome = AudioPullOutcome.SilenceIdle;

        lock (_lock)
        {
            if (_disposed || !_hasNextSeq)
            {
                pcmOut[..AudioFormatSpec.FrameTotalSamples].Clear();
                return AudioPullOutcome.SilenceIdle;
            }

            if (_buffering)
            {
                if (_packets.Count < _targetDepthFrames)
                {
                    pcmOut[..AudioFormatSpec.FrameTotalSamples].Clear();
                    return AudioPullOutcome.SilenceBuffering;
                }

                // 緩衝達標：將播放指標對齊至目前緩衝中最小序號開始播放
                _nextExpectedSeq = FindMinSeqLocked();
                _buffering = false;
                _consecutivePlc = 0;
            }

            uint seq = _nextExpectedSeq;
            if (_packets.Remove(seq, out var pkt))
            {
                exactPacket = pkt;
                _nextExpectedSeq = unchecked(seq + 1);
                _consecutivePlc = 0;
                _packetsPlayed++;
            }
            else
            {
                // 檢查 seq + 1 是否已在緩衝區且具備 FEC，若是則立即進行 In-Band FEC 還原
                uint nextSeq = unchecked(seq + 1);
                if (_consecutivePlc < MaxConsecutivePlcFrames &&
                    _packets.TryGetValue(nextSeq, out var lookahead) &&
                    (lookahead.Flags & AudioPacketFlags.HasFec) != 0)
                {
                    // 複製出一份臨時租借緩衝給鎖外解碼（原本封包留在 _packets 供下個 20ms 正常解碼）
                    byte[] copy = ArrayPool<byte>.Shared.Rent(lookahead.Length);
                    Buffer.BlockCopy(lookahead.Buffer, 0, copy, 0, lookahead.Length);
                    fecLookaheadPacket = new BufferedPacket(lookahead.Seq, copy, lookahead.Length, lookahead.Flags);
                    _nextExpectedSeq = nextSeq;
                    _consecutivePlc++;
                    _fecRecoveredCount++;
                }
                else if (_consecutivePlc < MaxConsecutivePlcFrames)
                {
                    doPlc = true;
                    _consecutivePlc++;
                    fadeOutPlc = _consecutivePlc >= MaxConsecutivePlcFrames;
                    _nextExpectedSeq = unchecked(seq + 1);
                    _plcConcealedCount++;
                }
                else
                {
                    // 連續遺失達上限（對方進入靜音或網路暫停）：切回靜音待機並清空殘餘舊指標
                    _buffering = true;
                    _consecutivePlc = 0;
                    if (_packets.Count > 0)
                    {
                        _nextExpectedSeq = FindMinSeqLocked();
                    }
                    else
                    {
                        _hasNextSeq = false;
                    }
                    earlyOutcome = AudioPullOutcome.SilenceIdle;
                }
            }
        }

        // 在鎖外執行 Opus 解碼，避免阻塞網路接收執行緒 Push
        if (exactPacket is { } exact)
        {
            try
            {
                int samples = decoder.Decode(exact.Buffer.AsSpan(0, exact.Length), pcmOut, decodeFec: false);
                if (samples < AudioFormatSpec.FrameSamplesPerChannel)
                    pcmOut[..AudioFormatSpec.FrameTotalSamples].Clear();
                return AudioPullOutcome.Normal;
            }
            catch
            {
                pcmOut[..AudioFormatSpec.FrameTotalSamples].Clear();
                return AudioPullOutcome.SilenceIdle;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(exact.Buffer);
            }
        }

        if (fecLookaheadPacket is { } fecPkt)
        {
            try
            {
                int samples = decoder.Decode(fecPkt.Buffer.AsSpan(0, fecPkt.Length), pcmOut, decodeFec: true);
                if (samples < AudioFormatSpec.FrameSamplesPerChannel)
                    pcmOut[..AudioFormatSpec.FrameTotalSamples].Clear();
                return AudioPullOutcome.FecRecovered;
            }
            catch
            {
                pcmOut[..AudioFormatSpec.FrameTotalSamples].Clear();
                return AudioPullOutcome.SilenceIdle;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(fecPkt.Buffer);
            }
        }

        if (doPlc)
        {
            try
            {
                int samples = decoder.DecodePlc(pcmOut);
                if (samples < AudioFormatSpec.FrameSamplesPerChannel)
                {
                    pcmOut[..AudioFormatSpec.FrameTotalSamples].Clear();
                }
                else if (fadeOutPlc)
                {
                    // 最後一幀 PLC 線性淡出，消除轉靜音時的爆音 (Click/Pop)
                    int frames = AudioFormatSpec.FrameSamplesPerChannel;
                    for (int i = 0; i < frames; i++)
                    {
                        float gain = 1.0f - (float)i / frames;
                        int idx = i * 2;
                        pcmOut[idx] = (short)(pcmOut[idx] * gain);
                        pcmOut[idx + 1] = (short)(pcmOut[idx + 1] * gain);
                    }
                }
                return AudioPullOutcome.PlcConcealed;
            }
            catch
            {
                pcmOut[..AudioFormatSpec.FrameTotalSamples].Clear();
                return AudioPullOutcome.SilenceIdle;
            }
        }

        pcmOut[..AudioFormatSpec.FrameTotalSamples].Clear();
        return earlyOutcome;
    }

    public AudioJitterStats GetStats()
    {
        lock (_lock)
        {
            return new AudioJitterStats(
                _packetsReceived,
                _packetsPlayed,
                _fecRecoveredCount,
                _plcConcealedCount,
                _lateDroppedCount,
                _overflowDroppedCount,
                _packets.Count,
                _targetDepthFrames,
                _buffering);
        }
    }

    private uint FindMinSeqLocked()
    {
        bool first = true;
        uint min = 0;
        foreach (uint s in _packets.Keys)
        {
            if (first || SeqDiff(s, min) < 0)
            {
                min = s;
                first = false;
            }
        }
        return min;
    }

    private void TrimToTargetLocked()
    {
        while (_packets.Count > _targetDepthFrames)
        {
            uint oldest = FindMinSeqLocked();
            if (_packets.Remove(oldest, out var dropped))
            {
                ArrayPool<byte>.Shared.Return(dropped.Buffer);
                _overflowDroppedCount++;
            }
            else
            {
                break;
            }
        }

        if (_packets.Count > 0)
        {
            uint newMin = FindMinSeqLocked();
            if (SeqDiff(newMin, _nextExpectedSeq) > 0)
                _nextExpectedSeq = newMin;
        }
    }

    private void ClearPacketsLocked()
    {
        foreach (var pkt in _packets.Values)
            ArrayPool<byte>.Shared.Return(pkt.Buffer);
        _packets.Clear();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ClearPacketsLocked();
        }
    }
}
