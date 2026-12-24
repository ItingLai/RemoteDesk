using System.Diagnostics;

namespace RemoteDesk.Net;

internal enum WanCongestionState : byte
{
    Startup = 0,
    Cruise = 1,
    ProbeBw = 2,
    Drain = 3
}

/// <summary>
/// 純 C# 自訂 BBR 風格瓶頸頻寬 + 延遲梯度擁塞控制器：
/// - 追蹤 10 秒窗口 RttMinUs、SrttUs、QueuingDelayUs 與 100ms 區間 DelayGradientUs
/// - 追蹤 2 秒窗口 BtlBwBps 與短窗口 LossEma / 突發遺失指標
/// - 精準區分「非擁塞隨機 WAN 掉包」與「真實佇列膨脹 (Bufferbloat)」
/// - 僅在雙方協商 ProtocolCapabilities.AdaptiveLossTransport 後啟用非擁塞掉包保護
/// </summary>
internal sealed class WanCongestionController
{
    private const long RttMinWindowMs = 10_000;
    private const int RttMinBuckets = 5; // 5 x 2s = 10s
    private const long BtlBwWindowMs = 2_000;
    private const int BtlBwBuckets = 8; // 8 x 250ms = 2s
    private const double DelayBucketMs = 100.0;

    public const double NonCongestiveQueueDelayThresholdUs = 15_000.0;
    public const double NonCongestiveGradientThresholdUs = 3_000.0;
    public const double CongestionQueueDelayThresholdUs = 25_000.0;
    public const double CongestionGradientThresholdUs = 6_000.0;

    private readonly object _lock = new();
    private bool _enabled;

    private WanCongestionState _state = WanCongestionState.Startup;
    private double _latestRttUs;
    private double _srttUs = 35_000.0;
    private double _rttMinUs;
    private double _queuingDelayUs;
    private double _delayGradientUs;

    // 10s RttMin filter buckets
    private readonly double[] _rttMinBuckets = new double[RttMinBuckets];
    private readonly long[] _rttMinBucketTimesMs = new long[RttMinBuckets];

    // 100ms DelayGradient tracking
    private long _delayBucketStartTs;
    private double _delayBucketSumUs;
    private int _delayBucketCount;
    private double _prevBucketAvgDelayUs;
    private bool _hasPrevDelayBucket;

    // 2s BtlBw filter buckets
    private readonly double[] _bwBuckets = new double[BtlBwBuckets];
    private readonly long[] _bwBucketTimesMs = new long[BtlBwBuckets];
    private double _btlBwBps;
    private double _lastNonAppLimitedBwBps;
    private long _lastProbeStartTs;
    private int _startupPlateauRounds;
    private double _startupBestBwBps;

    // Loss & burst telemetry
    private double _lossEma;
    private long _lastLossTs;
    private uint _lastLossSeq;
    private bool _hasLastLossSeq;
    private long _lastBurstLossTs;

    public bool IsEnabled
    {
        get { lock (_lock) return _enabled; }
        set { lock (_lock) _enabled = value; }
    }

    public WanCongestionState State { get { lock (_lock) return _state; } }
    public double LatestRttUs { get { lock (_lock) return _latestRttUs; } }
    public double SrttUs { get { lock (_lock) return _srttUs; } }
    public double RttMinUs { get { lock (_lock) return _rttMinUs; } }
    public double QueuingDelayUs { get { lock (_lock) return _queuingDelayUs; } }
    public double DelayGradientUs { get { lock (_lock) return _delayGradientUs; } }
    public double BtlBwBps { get { lock (_lock) return _btlBwBps; } }
    public double LossEma { get { lock (_lock) return _lossEma; } }

    public bool IsBurstLossActive
    {
        get
        {
            lock (_lock)
            {
                if (_lastBurstLossTs == 0) return false;
                return Stopwatch.GetElapsedTime(_lastBurstLossTs).TotalMilliseconds < 500.0;
            }
        }
    }

    public bool IsTrueCongestion
    {
        get
        {
            lock (_lock)
            {
                return _queuingDelayUs >= CongestionQueueDelayThresholdUs ||
                       _delayGradientUs > CongestionGradientThresholdUs;
            }
        }
    }

    public bool IsNonCongestiveLossEnvironment
    {
        get
        {
            lock (_lock)
            {
                return _queuingDelayUs < NonCongestiveQueueDelayThresholdUs &&
                       _delayGradientUs <= NonCongestiveGradientThresholdUs;
            }
        }
    }

    public void OnRttSampleUs(double rttUs, long nowTs)
    {
        if (rttUs <= 0 || double.IsNaN(rttUs) || double.IsInfinity(rttUs)) return;

        lock (_lock)
        {
            _latestRttUs = rttUs;
            _srttUs = _srttUs <= 0 ? rttUs : (_srttUs * 0.875 + rttUs * 0.125);

            long nowMs = (long)(nowTs * (1000.0 / Stopwatch.Frequency));
            int rttBucketIdx = (int)((nowMs / 2000L) % RttMinBuckets);
            if (_rttMinBucketTimesMs[rttBucketIdx] == 0 ||
                nowMs - _rttMinBucketTimesMs[rttBucketIdx] >= 2000L)
            {
                _rttMinBucketTimesMs[rttBucketIdx] = nowMs;
                _rttMinBuckets[rttBucketIdx] = rttUs;
            }
            else if (rttUs < _rttMinBuckets[rttBucketIdx])
            {
                _rttMinBuckets[rttBucketIdx] = rttUs;
            }

            double minRtt = double.MaxValue;
            for (int i = 0; i < RttMinBuckets; i++)
            {
                if (_rttMinBucketTimesMs[i] != 0 && nowMs - _rttMinBucketTimesMs[i] <= RttMinWindowMs)
                {
                    if (_rttMinBuckets[i] < minRtt)
                        minRtt = _rttMinBuckets[i];
                }
            }
            _rttMinUs = minRtt < double.MaxValue ? minRtt : rttUs;
            _queuingDelayUs = Math.Max(0.0, _latestRttUs - _rttMinUs);

            // 100ms bucketed DelayGradientUs
            if (_delayBucketStartTs == 0)
            {
                _delayBucketStartTs = nowTs;
                _delayBucketSumUs = _queuingDelayUs;
                _delayBucketCount = 1;
            }
            else
            {
                double bucketElapsedMs = Stopwatch.GetElapsedTime(_delayBucketStartTs, nowTs).TotalMilliseconds;
                if (bucketElapsedMs >= DelayBucketMs)
                {
                    double curAvg = _delayBucketCount > 0 ? (_delayBucketSumUs / _delayBucketCount) : _queuingDelayUs;
                    if (_hasPrevDelayBucket)
                    {
                        double rawSlope = curAvg - _prevBucketAvgDelayUs;
                        _delayGradientUs = (_delayGradientUs * 0.65) + (rawSlope * 0.35);
                    }
                    _prevBucketAvgDelayUs = curAvg;
                    _hasPrevDelayBucket = true;
                    _delayBucketStartTs = nowTs;
                    _delayBucketSumUs = _queuingDelayUs;
                    _delayBucketCount = 1;
                }
                else
                {
                    _delayBucketSumUs += _queuingDelayUs;
                    _delayBucketCount++;
                    if (_hasPrevDelayBucket && _delayBucketCount >= 4)
                    {
                        double partialAvg = _delayBucketSumUs / _delayBucketCount;
                        double instSlope = partialAvg - _prevBucketAvgDelayUs;
                        if (instSlope > CongestionGradientThresholdUs)
                            _delayGradientUs = (_delayGradientUs * 0.60) + (instSlope * 0.40);
                    }
                }
            }

            UpdateStateFromDelayLocked(nowTs);
        }
    }

    public void OnDeliverySample(long deliveredBytes, double intervalSec, bool isAppLimited, long nowTs)
    {
        if (deliveredBytes <= 0 || intervalSec <= 0.0005) return;

        lock (_lock)
        {
            double effectiveIntervalSec = Math.Max(intervalSec, _srttUs > 0 ? Math.Min(intervalSec, _srttUs / 1_000_000.0) : intervalSec);
            double sampleBps = Math.Clamp(deliveredBytes / effectiveIntervalSec, 50_000.0, 1_250_000_000.0);

            if (!isAppLimited || sampleBps > _btlBwBps)
            {
                if (!isAppLimited)
                    _lastNonAppLimitedBwBps = sampleBps;

                long nowMs = (long)(nowTs * (1000.0 / Stopwatch.Frequency));
                int bwIdx = (int)((nowMs / 250L) % BtlBwBuckets);
                if (_bwBucketTimesMs[bwIdx] == 0 || nowMs - _bwBucketTimesMs[bwIdx] >= 250L)
                {
                    _bwBucketTimesMs[bwIdx] = nowMs;
                    _bwBuckets[bwIdx] = sampleBps;
                }
                else if (sampleBps > _bwBuckets[bwIdx])
                {
                    _bwBuckets[bwIdx] = sampleBps;
                }

                double maxBw = 0.0;
                for (int i = 0; i < BtlBwBuckets; i++)
                {
                    if (_bwBucketTimesMs[i] != 0 && nowMs - _bwBucketTimesMs[i] <= BtlBwWindowMs)
                    {
                        if (_bwBuckets[i] > maxBw)
                            maxBw = _bwBuckets[i];
                    }
                }
                _btlBwBps = maxBw > 0.0 ? maxBw : sampleBps;

                if (_state == WanCongestionState.Startup)
                {
                    if (_btlBwBps >= _startupBestBwBps * 1.15)
                    {
                        _startupBestBwBps = _btlBwBps;
                        _startupPlateauRounds = 0;
                    }
                    else if (!isAppLimited && ++_startupPlateauRounds >= 3)
                    {
                        _state = WanCongestionState.Cruise;
                        _lastProbeStartTs = nowTs;
                    }
                }
            }

            if (_state == WanCongestionState.Cruise && _lastProbeStartTs != 0)
            {
                double probeWaitMs = Math.Max(200.0, (_srttUs / 1000.0) * 8.0);
                if (Stopwatch.GetElapsedTime(_lastProbeStartTs, nowTs).TotalMilliseconds >= probeWaitMs &&
                    _queuingDelayUs < NonCongestiveQueueDelayThresholdUs)
                {
                    _state = WanCongestionState.ProbeBw;
                    _lastProbeStartTs = nowTs;
                }
            }
            else if (_state == WanCongestionState.ProbeBw && _lastProbeStartTs != 0)
            {
                double probeDurMs = Math.Max(30.0, _srttUs / 1000.0);
                if (Stopwatch.GetElapsedTime(_lastProbeStartTs, nowTs).TotalMilliseconds >= probeDurMs)
                {
                    _state = WanCongestionState.Cruise;
                    _lastProbeStartTs = nowTs;
                }
            }
        }
    }

    public void OnPacketsCleanAcked(int packetCount)
    {
        if (packetCount <= 0) return;
        lock (_lock)
        {
            const double alpha = 0.025;
            double factor = Math.Pow(1.0 - alpha, packetCount);
            _lossEma *= factor;
            if (_lossEma < 1e-6) _lossEma = 0.0;
        }
    }

    public void OnPacketLost(uint seq, long nowTs)
    {
        lock (_lock)
        {
            const double alpha = 0.04;
            _lossEma = (_lossEma * (1.0 - alpha)) + alpha;

            bool nearPrev = _hasLastLossSeq && unchecked(seq - _lastLossSeq) <= 3 && unchecked(seq - _lastLossSeq) > 0;
            bool recentLoss = _lastLossTs != 0 && Stopwatch.GetElapsedTime(_lastLossTs, nowTs).TotalMilliseconds <= 60.0;
            if (nearPrev || recentLoss)
            {
                _lastBurstLossTs = nowTs;
            }

            _lastLossSeq = seq;
            _hasLastLossSeq = true;
            _lastLossTs = nowTs;

            UpdateStateFromDelayLocked(nowTs);
        }
    }

    private void UpdateStateFromDelayLocked(long nowTs)
    {
        bool trueCong = _queuingDelayUs >= CongestionQueueDelayThresholdUs ||
                        _delayGradientUs > CongestionGradientThresholdUs;
        if (trueCong)
        {
            _state = WanCongestionState.Drain;
        }
        else if (_state == WanCongestionState.Drain &&
                 _queuingDelayUs < NonCongestiveQueueDelayThresholdUs &&
                 _delayGradientUs <= NonCongestiveGradientThresholdUs)
        {
            _state = WanCongestionState.Cruise;
            _lastProbeStartTs = nowTs;
        }
    }

    public (int GroupK, int GroupM) GetRecommendedFecParams()
    {
        lock (_lock)
        {
            bool burst = _lastBurstLossTs != 0 && Stopwatch.GetElapsedTime(_lastBurstLossTs).TotalMilliseconds < 500.0;
            return WanFecEngine.SelectAdaptiveParams(_lossEma, burst);
        }
    }

    public double GetTargetPaceBytesPerSec(double baselineHealthyPaceBps)
    {
        lock (_lock)
        {
            double btl = _btlBwBps;
            double anchor = btl > 0.0
                ? (_lastNonAppLimitedBwBps > 0.0 ? Math.Max(btl, baselineHealthyPaceBps * 0.5) : Math.Max(btl, baselineHealthyPaceBps))
                : baselineHealthyPaceBps;

            double gain = _state switch
            {
                WanCongestionState.Startup => 1.25,
                WanCongestionState.ProbeBw => _lossEma >= 0.02 ? 1.00 : 1.15,
                WanCongestionState.Drain => 0.75,
                _ => _lossEma >= 0.005 ? 0.95 : 1.00
            };

            // If we are in non-congestive random WAN loss, preserve >= 0.95 * anchor instead of collapsing!
            if (_state != WanCongestionState.Drain && _lossEma >= 0.005)
            {
                anchor = Math.Max(anchor, baselineHealthyPaceBps);
                gain = Math.Max(gain, 0.95);
            }

            return Math.Clamp(anchor * gain, 500_000.0, 125_000_000.0);
        }
    }

    public int GetTargetWindowPackets(int mssWireBytes, int minHealthyWindow = 256, int maxDynamicWindow = 768)
    {
        lock (_lock)
        {
            double bw = _btlBwBps > 0.0 ? Math.Max(_btlBwBps, _lossEma >= 0.005 ? 4_500_000.0 : _btlBwBps) : 8_000_000.0;
            double srttSec = Math.Max(0.001, _srttUs / 1_000_000.0);
            double bdpPackets = (bw * srttSec) / Math.Max(1, mssWireBytes);
            int effectiveMax = _lossEma >= 0.01 ? Math.Min(maxDynamicWindow, 192) : maxDynamicWindow;

            if (_state == WanCongestionState.Drain)
            {
                return Math.Clamp((int)Math.Ceiling(bdpPackets * 1.1), 160, effectiveMax);
            }

            int floor = _lossEma >= 0.005 ? 128 : minHealthyWindow;
            int target = (int)Math.Ceiling(bdpPackets * 1.5);
            return Math.Clamp(Math.Max(floor, target), Math.Min(128, minHealthyWindow), effectiveMax);
        }
    }

    public void ResetOnPathSwitch()
    {
        lock (_lock)
        {
            _state = WanCongestionState.Startup;
            _queuingDelayUs = 0.0;
            _delayGradientUs = 0.0;
            _delayBucketStartTs = 0;
            _delayBucketSumUs = 0.0;
            _delayBucketCount = 0;
            _hasPrevDelayBucket = false;
            _startupPlateauRounds = 0;
            _startupBestBwBps = 0.0;
            _lastBurstLossTs = 0;
            Array.Clear(_rttMinBuckets);
            Array.Clear(_rttMinBucketTimesMs);
            Array.Clear(_bwBuckets);
            Array.Clear(_bwBucketTimesMs);
            _rttMinUs = 0.0;
            _btlBwBps = 0.0;
            _lastNonAppLimitedBwBps = 0.0;
        }
    }
}
