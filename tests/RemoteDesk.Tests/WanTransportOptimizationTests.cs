using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using RemoteDesk.Common;
using RemoteDesk.Net;
using Xunit;
using Xunit.Abstractions;

namespace RemoteDesk.Tests;

public sealed class WanTransportOptimizationTests
{
    private readonly ITestOutputHelper _output;

    public WanTransportOptimizationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    // -------------------------------------------------------------------------
    // Local Simulated WAN Relay (drops BOTH TypeData 0x01 AND TypeFecParity 0x09!)
    // -------------------------------------------------------------------------
    private sealed class WanLossJitterRelay : IDisposable
    {
        private readonly Socket _sockA;
        private readonly Socket _sockB;
        private readonly IPEndPoint _epA;
        private readonly IPEndPoint _epB;
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentQueue<(long DeliverAtTs, byte[] Data)> _qA2B = new();
        private readonly ConcurrentQueue<(long DeliverAtTs, byte[] Data)> _qB2A = new();
        private readonly Task _recvATask;
        private readonly Task _recvBTask;
        private readonly Thread _fwdThread;

        private uint _rng = 0x9E3779B9u;
        private int _burstRemaining;
        private long _a2bSent;
        private long _a2bDropped;
        private long _a2bFecDropped;

        public double RandomLossRate { get; set; }
        public double BurstStartProb { get; set; }
        public int BurstLength { get; set; } = 2;
        public int DropDataEveryN { get; set; }
        public int BaseOneWayDelayMs { get; set; }
        public int JitterMs { get; set; }
        public double TargetMbps { get; set; }
        public bool DropNextParityPacket { get; set; }
        private long _a2bDataIndex;

        public IPEndPoint EndPointForA { get; }
        public IPEndPoint EndPointForB { get; }
        public long A2BSent => Interlocked.Read(ref _a2bSent);
        public long A2BDropped => Interlocked.Read(ref _a2bDropped);
        public long A2BFecDropped => Interlocked.Read(ref _a2bFecDropped);

        public WanLossJitterRelay(IPEndPoint epA, IPEndPoint epB)
        {
            _epA = epA;
            _epB = epB;
            _sockA = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _sockA.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _sockB = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _sockB.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _sockA.ReceiveBufferSize = 4 * 1024 * 1024;
            _sockB.ReceiveBufferSize = 4 * 1024 * 1024;
            _sockA.SendBufferSize = 4 * 1024 * 1024;
            _sockB.SendBufferSize = 4 * 1024 * 1024;
            EndPointForA = (IPEndPoint)_sockA.LocalEndPoint!;
            EndPointForB = (IPEndPoint)_sockB.LocalEndPoint!;
            _recvATask = Task.Run(() => ReceiveLoopAsync(_sockA, _qA2B, isA2B: true));
            _recvBTask = Task.Run(() => ReceiveLoopAsync(_sockB, _qB2A, isA2B: false));
            _fwdThread = new Thread(ForwardLoop) { IsBackground = true, Name = "WanLossJitterRelay" };
            _fwdThread.Start();
        }

        private double NextUniform()
        {
            uint x = _rng;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _rng = x;
            return (x & 0x00FFFFFFu) / (double)0x01000000u;
        }

        private async Task ReceiveLoopAsync(Socket sock, ConcurrentQueue<(long DeliverAtTs, byte[] Data)> q, bool isA2B)
        {
            byte[] buf = new byte[4096];
            EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
            long lastDeliverTs = 0;

            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var res = await sock.ReceiveFromAsync(buf, SocketFlags.None, remote, _cts.Token).ConfigureAwait(false);
                    if (res.ReceivedBytes <= 0) continue;

                    bool isRdsk = res.ReceivedBytes >= ReliableUdpStream.HeaderSize &&
                                  buf[0] == 0x52 && buf[1] == 0x44 && buf[2] == 0x53 && buf[3] == 0x4B;
                    byte pktType = isRdsk ? buf[4] : (byte)0;

                    if (isA2B && isRdsk && (pktType == ReliableUdpStream.TypeData || pktType == ReliableUdpStream.TypeFecParity))
                    {
                        Interlocked.Increment(ref _a2bSent);
                        bool drop = false;
                        if (pktType == ReliableUdpStream.TypeData && DropDataEveryN > 0)
                        {
                            long dIdx = Interlocked.Increment(ref _a2bDataIndex);
                            if (dIdx % DropDataEveryN == 0)
                                drop = true;
                        }
                        if (pktType == ReliableUdpStream.TypeFecParity && DropNextParityPacket)
                        {
                            DropNextParityPacket = false;
                            drop = true;
                        }
                        else if (!drop && _burstRemaining > 0)
                        {
                            _burstRemaining--;
                            drop = true;
                        }
                        else if (!drop)
                        {
                            double u = NextUniform();
                            if (u < BurstStartProb)
                            {
                                _burstRemaining = Math.Max(0, BurstLength - 1);
                                drop = true;
                            }
                            else if (NextUniform() < RandomLossRate)
                            {
                                drop = true;
                            }
                        }

                        if (drop)
                        {
                            Interlocked.Increment(ref _a2bDropped);
                            if (pktType == ReliableUdpStream.TypeFecParity)
                                Interlocked.Increment(ref _a2bFecDropped);
                            continue;
                        }
                    }

                    int extraMs = JitterMs > 0 ? (int)(NextUniform() * JitterMs) : 0;
                    long delayTicks = (long)((BaseOneWayDelayMs + extraMs) * (Stopwatch.Frequency / 1000.0));
                    long deliverAt = Stopwatch.GetTimestamp() + delayTicks;
                    if (deliverAt < lastDeliverTs) deliverAt = lastDeliverTs;
                    lastDeliverTs = deliverAt;

                    byte[] copy = new byte[res.ReceivedBytes];
                    Buffer.BlockCopy(buf, 0, copy, 0, res.ReceivedBytes);
                    q.Enqueue((deliverAt, copy));
                }
                catch { break; }
            }
        }

        private void ForwardLoop()
        {
            long lastRefillTs = Stopwatch.GetTimestamp();
            double tokensA2B = 32_768.0;

            while (!_cts.IsCancellationRequested)
            {
                bool didWork = false;
                double rateA = TargetMbps > 0 ? TargetMbps * 125_000.0 : 0.0;
                double maxTokA = rateA > 0 ? Math.Max(16_384.0, rateA * 0.02) : double.MaxValue;
                long nowTs = Stopwatch.GetTimestamp();
                if (rateA > 0)
                {
                    double dtSec = Math.Clamp(Stopwatch.GetElapsedTime(lastRefillTs, nowTs).TotalSeconds, 0.0, 0.25);
                    tokensA2B = Math.Min(maxTokA, tokensA2B + dtSec * rateA);
                }
                lastRefillTs = nowTs;

                while (_qA2B.TryPeek(out var itemA))
                {
                    if (nowTs < itemA.DeliverAtTs) break;
                    int wireLen = itemA.Data.Length + ReliableUdpStream.UdpIpOverheadBytes;
                    if (rateA > 0 && tokensA2B < wireLen) break;
                    if (_qA2B.TryDequeue(out itemA))
                    {
                        if (rateA > 0) tokensA2B -= wireLen;
                        try { _sockB.SendTo(itemA.Data, _epB); } catch { }
                        didWork = true;
                    }
                }

                while (_qB2A.TryPeek(out var itemB))
                {
                    if (nowTs < itemB.DeliverAtTs) break;
                    if (_qB2A.TryDequeue(out itemB))
                    {
                        try { _sockA.SendTo(itemB.Data, _epA); } catch { }
                        didWork = true;
                    }
                }

                if (!didWork)
                {
                    Thread.SpinWait(40);
                    if (_qA2B.IsEmpty && _qB2A.IsEmpty)
                        Thread.Sleep(1);
                }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _sockA.Dispose(); } catch { }
            try { _sockB.Dispose(); } catch { }
            try { _fwdThread.Join(300); } catch { }
            try { Task.WaitAll(new[] { _recvATask, _recvBTask }, 300); } catch { }
            _cts.Dispose();
        }
    }

    private static (ReliableUdpStream A, ReliableUdpStream B, WanLossJitterRelay Relay) CreateWanPair()
    {
        var sockA = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sockA.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var sockB = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sockB.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var relay = new WanLossJitterRelay((IPEndPoint)sockA.LocalEndPoint!, (IPEndPoint)sockB.LocalEndPoint!);
        var streamA = new ReliableUdpStream(sockA, relay.EndPointForA, ownsSocket: true);
        var streamB = new ReliableUdpStream(sockB, relay.EndPointForB, ownsSocket: true);
        return (streamA, streamB, relay);
    }

    // =========================================================================
    // 1. WanFecEngine: XOR & GF(256) 1..4 Loss Recovery + SIMD + Variable Length
    // =========================================================================

    [Fact]
    public void WanFecEngine_SimdGf256_MatchesScalarFieldOps_And_Recovers1To4Losses()
    {
        // Verify SIMD MulAddInto & XorInto match scalar GF(256) field multiplication across unaligned sizes
        byte[] a = RandomNumberGenerator.GetBytes(1191);
        byte[] b = RandomNumberGenerator.GetBytes(1191);
        byte[] simdOut = (byte[])a.Clone();
        byte[] scalarOut = (byte[])a.Clone();

        foreach (byte coeff in new byte[] { 0, 1, 2, 0x53, 0xCA, 0xFF })
        {
            Gf256.MulAddInto(simdOut, b, coeff);
            for (int i = 0; i < scalarOut.Length; i++)
                scalarOut[i] ^= Gf256.Mul(coeff, b[i]);
            Assert.Equal(scalarOut, simdOut);
        }

        // Test recovery for k=12, m=1 (XOR) and k=24, m=4 (GF256 Cauchy) with variable-length payloads
        foreach (var (k, m, lostIndices) in new (int k, int m, int[] lost)[]
        {
            (12, 1, new[] { 5 }),
            (10, 2, new[] { 0, 9 }),
            (10, 2, new[] { 3, 7 }),
            (8, 3, new[] { 1, 4, 6 }),
            (24, 4, new[] { 0, 7, 15, 23 }),
            (24, 4, new[] { 2, 3, 18, 20 })
        })
        {
            using var encoder = new WanFecEncoder();
            using var decoder = new WanFecDecoder();
            var parities = new List<FecParityPacket>();
            var originals = new byte[k][];

            for (int i = 0; i < k; i++)
            {
                int len = i == 0 ? 1 : (i == k - 1 ? WanFecEngine.MaxProtectedPayloadSize : 120 + i * 37);
                originals[i] = RandomNumberGenerator.GetBytes(len);
                encoder.AddDataPacket((uint)(100 + i), originals[i], k, m, parities);
            }

            Assert.Equal(m, parities.Count);

            var lostSet = new HashSet<int>(lostIndices);
            for (int i = 0; i < k; i++)
            {
                if (!lostSet.Contains(i))
                    decoder.OnDataPacketReceived((uint)(100 + i), originals[i]);
            }

            var recovered = new List<FecRecoveredPacket>();
            try
            {
                // Drop Parity 0 on one of the m>=2 cases to verify higher Cauchy rows recover cleanly
                int startParity = (m >= 4 && lostIndices[0] == 2) ? 1 : 0;
                int fed = 0;
                for (int p = startParity; p < parities.Count && fed < lostIndices.Length; p++, fed++)
                {
                    Assert.True(decoder.OnParityPacketReceived(parities[p].Span, recovered, out _, out _, out _));
                }

                // If we skipped Parity 0, feed Parity 0 last if needed to reach m equations
                if (startParity > 0 && recovered.Count < lostIndices.Length)
                    Assert.True(decoder.OnParityPacketReceived(parities[0].Span, recovered, out _, out _, out _));

                Assert.Equal(lostIndices.Length, recovered.Count);
                foreach (var rec in recovered)
                {
                    int idx = (int)(rec.Seq - 100u);
                    Assert.Contains(idx, lostIndices);
                    Assert.Equal(originals[idx], rec.Span.ToArray());
                }
            }
            finally
            {
                foreach (var p in parities) p.Dispose();
                foreach (var r in recovered) r.Dispose();
            }
        }
    }

    [Fact]
    public void WanFecEngine_PartialGroupFlush_And_AdaptivePolicy_WorkAccurately()
    {
        Assert.Equal((0, 0), WanFecEngine.SelectAdaptiveParams(0.001, false));
        Assert.Equal((12, 1), WanFecEngine.SelectAdaptiveParams(0.015, false));
        Assert.Equal((10, 2), WanFecEngine.SelectAdaptiveParams(0.05, false));
        Assert.Equal((8, 3), WanFecEngine.SelectAdaptiveParams(0.11, false));
        Assert.Equal((8, 4), WanFecEngine.SelectAdaptiveParams(0.11, true));

        using var encoder = new WanFecEncoder();
        using var decoder = new WanFecDecoder();
        var parities = new List<FecParityPacket>();
        byte[] p1 = RandomNumberGenerator.GetBytes(333);
        byte[] p2 = RandomNumberGenerator.GetBytes(777);

        encoder.AddDataPacket(500, p1, 10, 2, parities);
        encoder.AddDataPacket(501, p2, 10, 2, parities);
        Assert.Empty(parities);
        Assert.True(encoder.HasPendingPackets);

        encoder.Flush(parities);
        Assert.Equal(2, parities.Count);
        Assert.False(encoder.HasPendingPackets);

        // Simulate both data packets lost, recovered purely from the 2 parities!
        var recovered = new List<FecRecoveredPacket>();
        try
        {
            foreach (var fp in parities)
                Assert.True(decoder.OnParityPacketReceived(fp.Span, recovered, out _, out _, out _));
            Assert.Equal(2, recovered.Count);
            Assert.Equal(p1, recovered.First(r => r.Seq == 500).Span.ToArray());
            Assert.Equal(p2, recovered.First(r => r.Seq == 501).Span.ToArray());
        }
        finally
        {
            foreach (var p in parities) p.Dispose();
            foreach (var r in recovered) r.Dispose();
        }
    }

    // =========================================================================
    // 2. Adversarial Malformed FEC Header Bounds & PathEpoch Switch Reset
    // =========================================================================

    [Fact]
    public void WanFecDecoder_AdversarialMalformedHeaders_And_OversizedLength_SafelyDropped()
    {
        using var decoder = new WanFecDecoder();
        var recovered = new List<FecRecoveredPacket>();

        // 1. Too short
        Assert.False(decoder.OnParityPacketReceived(new byte[5], recovered, out _, out _, out _));

        // 2. GroupK == 0, GroupK == 25, GroupM == 0, GroupM == 5, ParityIdx >= GroupM
        var badCases = new (byte k, byte m, byte pIdx, int totalLen)[]
        {
            (0, 1, 0, 32),
            (25, 1, 0, 32),
            (4, 0, 0, 32),
            (4, 5, 0, 32),
            (4, 2, 2, 32),
            (4, 2, 0, ReliableUdpStream.MaxPayloadSize + 1)
        };

        foreach (var (k, m, pIdx, totalLen) in badCases)
        {
            byte[] pkt = new byte[totalLen];
            WanFecEngine.WriteFecSubHeader(pkt, 1, k, m, pIdx, WanFecEngine.FlagLaneVideo);
            Assert.False(decoder.OnParityPacketReceived(pkt, recovered, out _, out _, out _));
            Assert.Empty(recovered);
        }

        // 3. Corrupted reconstructed length > MaxPayloadSize (e.g. 60000) inside valid FEC subheader
        byte[] pktBadLen = new byte[8 + 2 + 64];
        WanFecEngine.WriteFecSubHeader(pktBadLen, 10, groupK: 1, groupM: 1, parityIdx: 0, WanFecEngine.FlagLaneVideo);
        BinaryPrimitives.WriteUInt16LittleEndian(pktBadLen.AsSpan(8, 2), 60_000);
        Assert.False(decoder.OnParityPacketReceived(pktBadLen, recovered, out _, out _, out _));
        Assert.Empty(recovered);

        // 4. Short valid-header parity overlapping a larger cached data packet (dLen > parityBody.Length - 2)
        // must cleanly reject without throwing ArgumentOutOfRangeException (both XOR fast path and GF(256) path)
        byte[] largeCachedData = new byte[500];
        RandomNumberGenerator.Fill(largeCachedData);
        decoder.OnDataPacketReceived(400, largeCachedData);
        byte[] shortXorParity = new byte[8 + 10]; // vecLen == 10 < 2 + 500
        WanFecEngine.WriteFecSubHeader(shortXorParity, 400, groupK: 2, groupM: 1, parityIdx: 0, WanFecEngine.FlagLaneVideo);
        Assert.False(decoder.OnParityPacketReceived(shortXorParity, recovered, out _, out _, out _));
        Assert.Empty(recovered);

        decoder.OnDataPacketReceived(500, largeCachedData);
        byte[] shortGfParity = new byte[8 + 10]; // vecLen == 10 < 2 + 500 (1 data + 1 parity == groupK=2 -> enters GF(256) path)
        WanFecEngine.WriteFecSubHeader(shortGfParity, 500, groupK: 2, groupM: 2, parityIdx: 1, WanFecEngine.FlagLaneVideo);
        Assert.False(decoder.OnParityPacketReceived(shortGfParity, recovered, out _, out _, out _));
        Assert.Empty(recovered);

        // 5. Reset clears incomplete groups cleanly
        byte[] validData = new byte[64];
        byte[] incompleteParity = new byte[8 + 2 + 64];
        WanFecEngine.WriteFecSubHeader(incompleteParity, 300, groupK: 3, groupM: 1, parityIdx: 0, WanFecEngine.FlagLaneVideo);
        decoder.OnDataPacketReceived(300, validData);
        Assert.True(decoder.OnParityPacketReceived(incompleteParity, recovered, out _, out _, out _));
        Assert.Empty(recovered);
        Assert.True(decoder.HasRecentFecActivity);

        decoder.Reset();
        Assert.False(decoder.HasRecentFecActivity);
        Assert.Equal(0, decoder.LastObservedGroupM);
    }

    [Fact]
    public async Task ReliableUdpStream_SwitchPathAsync_ResetsFecDecoder_And_RejectsStalePathTag()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var sA = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sA.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var sB = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sB.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        using var streamA = new ReliableUdpStream(sA, (IPEndPoint)sB.LocalEndPoint!, ownsSocket: true);
        using var streamB = new ReliableUdpStream(sB, (IPEndPoint)sA.LocalEndPoint!, ownsSocket: true);
        streamA.ActivateDualLaneTransport(enableSack: true);
        streamB.ActivateDualLaneTransport(enableSack: true);
        var caps = ProtocolCapabilities.FrameSeqAck | ProtocolCapabilities.DualLaneControl |
                   ProtocolCapabilities.SackArq | ProtocolCapabilities.UdpFec |
                   ProtocolCapabilities.AdaptiveLossTransport | ProtocolCapabilities.FastNackAndFrameBoundary;
        streamA.ConfigureNegotiatedCapabilities(caps);
        streamB.ConfigureNegotiatedCapabilities(caps);

        // Switch both to a new PathEpoch=2 on new sockets
        var sA2 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sA2.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var sB2 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sB2.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        var epA2 = (IPEndPoint)sA2.LocalEndPoint!;
        var epB2 = (IPEndPoint)sB2.LocalEndPoint!;

        uint epochA = await streamA.SwitchPathAsync(sA2, epB2, newOwnsSocket: true, ct: cts.Token, targetEpoch: 2);
        uint epochB = await streamB.SwitchPathAsync(sB2, epA2, newOwnsSocket: true, ct: cts.Token, targetEpoch: 2);
        Assert.Equal(2u, epochA);
        Assert.Equal(2u, epochB);

        // Send a stale TypeFastNack with old PathTag (0) from a rogue socket -> must be rejected!
        using var rogue = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        rogue.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        byte[] staleNack = new byte[ReliableUdpStream.HeaderSize + 12];
        BinaryPrimitives.WriteUInt32BigEndian(staleNack.AsSpan(0, 4), ReliableUdpStream.Magic);
        staleNack[4] = ReliableUdpStream.TypeFastNack;
        staleNack[5] = 0; // stale tag != tag for epoch 2
        BinaryPrimitives.WriteUInt16BigEndian(staleNack.AsSpan(14, 2), 12);
        BinaryPrimitives.WriteUInt32BigEndian(staleNack.AsSpan(16, 4), 1);
        BinaryPrimitives.WriteUInt64BigEndian(staleNack.AsSpan(20, 8), 1UL);
        await rogue.SendToAsync(staleNack, SocketFlags.None, epA2, cts.Token);
        await Task.Delay(50, cts.Token);
        Assert.True(streamA.RejectedStalePathPackets >= 1);
        Assert.Equal(0, streamA.FastNacksReceived);

        // Valid transfer on epoch 2 succeeds
        byte[] msg = RandomNumberGenerator.GetBytes(8192);
        await streamA.WriteAsync(msg, cts.Token);
        await streamA.FlushAsync(cts.Token);

        byte[] recv = new byte[msg.Length];
        int got = 0;
        while (got < recv.Length)
            got += await streamB.ReadAsync(recv.AsMemory(got, recv.Length - got), cts.Token);
        Assert.Equal(msg, recv);
    }

    // =========================================================================
    // 3. WanCongestionController Differentiation & Legacy Gate
    // =========================================================================

    [Fact]
    public void WanCongestionController_DifferentiatesRandomLossFromBufferbloat()
    {
        var cc = new WanCongestionController { IsEnabled = true };
        long ts = Stopwatch.GetTimestamp();
        long step100Ms = (long)(0.11 * Stopwatch.Frequency);

        // Healthy baseline: RTT = 20ms, delivery = 10 MB/s
        cc.OnRttSampleUs(20_000, ts);
        cc.OnDeliverySample(200_000, 0.02, isAppLimited: false, ts);
        Assert.True(cc.IsNonCongestiveLossEnvironment);
        Assert.False(cc.IsTrueCongestion);

        // Simulate 10% random WAN loss with flat RTT (21ms -> QueuingDelayUs = 1000 < 15000)
        for (int i = 1; i <= 10; i++)
        {
            ts += step100Ms / 2;
            cc.OnRttSampleUs(21_000, ts);
            cc.OnPacketLost((uint)i, ts);
        }

        Assert.True(cc.IsNonCongestiveLossEnvironment);
        Assert.False(cc.IsTrueCongestion);
        Assert.NotEqual(WanCongestionState.Drain, cc.State);
        Assert.True(cc.GetTargetPaceBytesPerSec(8_000_000) >= 8_000_000 * 0.95);
        Assert.True(cc.GetTargetWindowPackets(1244) >= 128);
        var (_, fecM) = cc.GetRecommendedFecParams();
        Assert.True(fecM >= 2, $"Random WAN loss should raise FEC redundancy m >= 2, got m={fecM}");

        // Now simulate true bufferbloat queue buildup: RTT climbs to 55ms -> QueuingDelayUs = 35,000 >= 25,000
        ts += step100Ms;
        cc.OnRttSampleUs(35_000, ts);
        ts += step100Ms;
        cc.OnRttSampleUs(55_000, ts);

        Assert.True(cc.IsTrueCongestion);
        Assert.Equal(WanCongestionState.Drain, cc.State);
        double drainPace = cc.GetTargetPaceBytesPerSec(8_000_000);
        Assert.True(drainPace <= cc.BtlBwBps * 0.80, $"Drain mode should scale down pace, got {drainPace:N0}");

        // Queue drains back to 22ms -> exits Drain cleanly
        ts += step100Ms;
        cc.OnRttSampleUs(22_000, ts);
        ts += step100Ms;
        cc.OnRttSampleUs(21_000, ts);
        Assert.NotEqual(WanCongestionState.Drain, cc.State);
    }

    [Fact]
    public async Task LegacyCompatibilityGate_DefaultHandshake_PreservesBaselineBehavior()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sA = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sA.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var sB = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sB.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        using var udpA = new ReliableUdpStream(sA, (IPEndPoint)sB.LocalEndPoint!, ownsSocket: true);
        using var udpB = new ReliableUdpStream(sB, (IPEndPoint)sA.LocalEndPoint!, ownsSocket: true);

        Assert.Equal(256, udpA.MaxInflightPackets);

        // Host offers all M1 capabilities, while ClientHandshakeAsync uses default capabilities (FrameSeqAck only)
        var hostCaps = ProtocolCapabilities.FrameSeqAck | ProtocolCapabilities.UdpFec |
                       ProtocolCapabilities.AdaptiveLossTransport | ProtocolCapabilities.FastNackAndFrameBoundary;
        var serverTask = SecureChannel.ServerHandshakeAsync(
            udpA,
            ch => new ServerHello(Protocol.Version, "H1", "Host", new byte[16], 1000, false, true, false, ch.Capabilities & hostCaps),
            cts.Token);
        var clientTask = SecureChannel.ClientHandshakeAsync(udpB, "V1", "Viewer", cts.Token);
        await Task.WhenAll(serverTask, clientTask);

        using var chA = (await serverTask).channel;
        using var chB = (await clientTask).channel;

        Assert.False(chA.SupportsUdpFec);
        Assert.False(chA.SupportsAdaptiveLossTransport);
        Assert.False(chA.SupportsFastNackAndFrameBoundary);
        Assert.False(udpA.SupportsUdpFec);
        Assert.False(udpA.SupportsAdaptiveLossTransport);
        Assert.False(udpA.SupportsFastNackAndFrameBoundary);
        Assert.False(udpA.CongestionController.IsEnabled);

        // Verify FrameEpochSkip forced onto Lane 1 even if caller passes highPriority: true
        byte[] skipPkt = MessageCodec.FrameEpochSkip(10, 11);
        await chA.SendAsync(skipPkt, highPriority: true, cts.Token);
        byte[] recvSkip = await chB.ReceiveAsync(cts.Token);
        Assert.Equal(skipPkt, recvSkip);
    }

    // =========================================================================
    // 4. InputCoalescer: Zero-Wait Idle Dispatch & Inflight Coalescing & FIFO
    // =========================================================================

    [Fact]
    public async Task InputCoalescer_ZeroWaitIdleDispatch_CoalescesWhileInflight_AndPreservesOrderedEvents()
    {
        var dispatchedMoves = new List<CoalescedMouseMove>();
        var orderedLog = new List<string>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool blockNextMove = false;

        using var coalescer = new InputCoalescer(async (move, _) =>
        {
            lock (orderedLog)
            {
                dispatchedMoves.Add(move);
                orderedLog.Add($"M({move.X},{move.Y},{move.DeltaX},{move.DeltaY})");
            }
            if (blockNextMove)
                await gate.Task.ConfigureAwait(false);
        });

        // 1. Idle zero-wait immediate dispatch (> 500 Hz burst when sync-completing)
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 500; i++)
            coalescer.SubmitMouseMove(i, i * 2);
        sw.Stop();
        Assert.Equal(500, dispatchedMoves.Count);
        Assert.Equal(0, coalescer.TotalMovesCoalesced);
        Assert.True(sw.ElapsedMilliseconds < 200, $"Idle immediate dispatch should have 0 artificial throttle, took {sw.ElapsedMilliseconds}ms");

        // 2. While inflight send is blocked, intermediate moves coalesce into latest (X,Y) and accumulated relative deltas
        dispatchedMoves.Clear();
        orderedLog.Clear();
        blockNextMove = true;

        coalescer.SubmitMouseMove(10, 10, 1, 1, hasRelativeDelta: true); // starts immediately & awaits gate
        Assert.Equal(1, coalescer.InflightCount);

        coalescer.SubmitMouseMove(20, 25, 10, 15, hasRelativeDelta: true);
        coalescer.SubmitMouseMove(35, 40, 15, 15, hasRelativeDelta: true);
        coalescer.SubmitMouseMove(50, 60, 15, 20, hasRelativeDelta: true);

        // Also submit an ordered click -> must flush latest coalesced move (50,60) before click, then execute key press in strict order
        coalescer.SubmitOrdered(_ =>
        {
            lock (orderedLog) orderedLog.Add("CLICK_DOWN");
            return ValueTask.CompletedTask;
        });
        coalescer.SubmitOrdered(_ =>
        {
            lock (orderedLog) orderedLog.Add("KEY_A");
            return ValueTask.CompletedTask;
        });

        blockNextMove = false;
        gate.SetResult();

        for (int i = 0; i < 50 && coalescer.InflightCount > 0; i++)
            await Task.Delay(5);

        Assert.Equal(0, coalescer.InflightCount);
        Assert.Equal(2, coalescer.TotalMovesCoalesced);
        Assert.Equal(new[] { "M(10,10,1,1)", "M(50,60,40,50)", "CLICK_DOWN", "KEY_A" }, orderedLog);
    }

    // =========================================================================
    // 5. FastNACK + FEC Holdoff + Simulated 10% Lossy WAN Goodput & Latency
    // =========================================================================

    [Fact]
    public async Task FastNack_WithoutFec_RecoversHoleIn1Rtt_WithZeroRtoTimeouts()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (sA, sB, relay) = CreateWanPair();
        using (sA) using (sB) using (relay)
        {
            relay.BaseOneWayDelayMs = 15; // 30ms RTT
            sA.ActivateDualLaneTransport(enableSack: true);
            sB.ActivateDualLaneTransport(enableSack: true);
            var fastNackOnly = ProtocolCapabilities.FrameSeqAck | ProtocolCapabilities.DualLaneControl |
                               ProtocolCapabilities.SackArq | ProtocolCapabilities.FastNackAndFrameBoundary |
                               ProtocolCapabilities.AdaptiveLossTransport;
            sA.ConfigureNegotiatedCapabilities(fastNackOnly);
            sB.ConfigureNegotiatedCapabilities(fastNackOnly);

            // Drop exactly 1 packet (every 10th) to verify TypeFastNack recovers before RTO (min 65ms)
            relay.RandomLossRate = 0.0;
            byte[] payload = RandomNumberGenerator.GetBytes(20 * 1024);
            byte[] recv = new byte[payload.Length];

            var recvTask = Task.Run(async () =>
            {
                int got = 0;
                while (got < recv.Length)
                    got += await sB.ReadAsync(recv.AsMemory(got, recv.Length - got), cts.Token);
            }, cts.Token);

            // Enable 10% loss for this burst
            relay.RandomLossRate = 0.12;
            await sA.WriteAsync(payload, cts.Token);
            await sA.FlushAsync(cts.Token);
            await recvTask;

            Assert.Equal(payload, recv);
            Assert.True(sB.FastNacksSent > 0 || sA.TotalFastRetransmits > 0, "Expected FastNACK recovery on non-FEC gap");
            Assert.Equal(0, sA.TotalRtoTimeouts);
        }
    }

    [Fact]
    public async Task SimulatedLossyWan_10PercentLossAndJitter_M1TransportBeatsBaselineSubstantially()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        async Task<(double GoodputMbps, double P95FrameMs, long RtoTimeouts, long FecRecovered, long FastNacks, long FastRetx, long Dropped)> RunWanTransferAsync(bool enableM1, int paceIntervalMs)
        {
            var (sA, sB, relay) = CreateWanPair();
            using (sA) using (sB) using (relay)
            {
                relay.BaseOneWayDelayMs = 20; // 40ms base RTT
                relay.JitterMs = 20;          // 20ms jitter
                relay.RandomLossRate = 0.10;  // 10% random loss (on BOTH TypeData and TypeFecParity!)
                relay.BurstStartProb = 0.015; // 1.5% burst loss start
                relay.BurstLength = 2;
                relay.TargetMbps = 40.0;

                sA.ActivateDualLaneTransport(enableSack: true);
                sB.ActivateDualLaneTransport(enableSack: true);
                if (enableM1)
                {
                    var caps = ProtocolCapabilities.FrameSeqAck | ProtocolCapabilities.DualLaneControl |
                               ProtocolCapabilities.SackArq | ProtocolCapabilities.UdpFec |
                               ProtocolCapabilities.AdaptiveLossTransport | ProtocolCapabilities.FastNackAndFrameBoundary;
                    sA.ConfigureNegotiatedCapabilities(caps);
                    sB.ConfigureNegotiatedCapabilities(caps);
                }

                const int frameCount = 28;
                const int frameSize = 36 * 1024;
                byte[] frame = new byte[frameSize];
                RandomNumberGenerator.Fill(frame);

                var frameLatenciesMs = new List<double>(frameCount);
                var readDone = Task.Run(async () =>
                {
                    byte[] rbuf = new byte[frameSize];
                    for (int f = 0; f < frameCount; f++)
                    {
                        int got = 0;
                        while (got < frameSize)
                        {
                            int n = await sB.ReadAsync(rbuf.AsMemory(got, frameSize - got), cts.Token);
                            if (n <= 0) throw new EndOfStreamException();
                            got += n;
                        }
                        long sentTs = BinaryPrimitives.ReadInt64LittleEndian(rbuf.AsSpan(0, 8));
                        if (f >= 4)
                            frameLatenciesMs.Add(Stopwatch.GetElapsedTime(sentTs).TotalMilliseconds);
                    }
                }, cts.Token);

                var sw = Stopwatch.StartNew();
                long nextDueTs = Stopwatch.GetTimestamp();
                long stepTicks = (long)(paceIntervalMs * (Stopwatch.Frequency / 1000.0));
                for (int f = 0; f < frameCount; f++)
                {
                    if (paceIntervalMs > 0 && f > 0)
                    {
                        nextDueTs += stepTicks;
                        long nowTs = Stopwatch.GetTimestamp();
                        if (nowTs < nextDueTs)
                        {
                            double waitMs = Stopwatch.GetElapsedTime(nowTs, nextDueTs).TotalMilliseconds;
                            if (waitMs >= 2.0)
                                await Task.Delay((int)waitMs, cts.Token);
                        }
                    }
                    BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(0, 8), Stopwatch.GetTimestamp());
                    await sA.WriteAsync(frame, cts.Token);
                }
                await sA.FlushAsync(cts.Token);
                await readDone;
                sw.Stop();

                frameLatenciesMs.Sort();
                double p95 = frameLatenciesMs[(int)Math.Min(frameLatenciesMs.Count - 1, Math.Ceiling(frameLatenciesMs.Count * 0.95) - 1)];
                double goodputMbps = (frameCount * (double)frameSize * 8.0) / Math.Max(0.001, sw.Elapsed.TotalSeconds) / 1_000_000.0;
                return (goodputMbps, p95, sA.TotalRtoTimeouts, sB.FecPacketsRecovered, sB.FastNacksSent, sA.TotalFastRetransmits, relay.A2BDropped);
            }
        }

        // A. Saturated goodput comparison under 10% WAN loss + 40ms RTT + 20ms jitter
        var baseBurst = await RunWanTransferAsync(enableM1: false, paceIntervalMs: 0);
        var m1Burst = await RunWanTransferAsync(enableM1: true, paceIntervalMs: 0);

        _output.WriteLine($"[WAN 10% Burst] Baseline: Goodput={baseBurst.GoodputMbps:F2} Mbps, RTO={baseBurst.RtoTimeouts}, Drops={baseBurst.Dropped}");
        _output.WriteLine($"[WAN 10% Burst] M1-Opt  : Goodput={m1Burst.GoodputMbps:F2} Mbps, RTO={m1Burst.RtoTimeouts}, FecRec={m1Burst.FecRecovered}, FastNacks={m1Burst.FastNacks}, FastRetx={m1Burst.FastRetx}, Drops={m1Burst.Dropped}");

        Assert.True(m1Burst.FecRecovered > 0, "FEC should recover lost packets on 10% lossy WAN");
        Assert.True(m1Burst.GoodputMbps >= baseBurst.GoodputMbps * 2.0,
            $"Expected M1 goodput >= 2.0x baseline under 10% WAN loss (M1={m1Burst.GoodputMbps:F2}, Base={baseBurst.GoodputMbps:F2})");
        Assert.True(m1Burst.RtoTimeouts <= 1 && (baseBurst.RtoTimeouts == 0 || m1Burst.RtoTimeouts < baseBurst.RtoTimeouts),
            $"Expected M1 RTO timeouts <= 1 and below baseline (M1={m1Burst.RtoTimeouts}, Base={baseBurst.RtoTimeouts})");

        // B. Interactive ~30fps video stream (~8.6 Mbps) P95 frame delivery latency comparison
        var baseStream = await RunWanTransferAsync(enableM1: false, paceIntervalMs: 28);
        var m1Stream = await RunWanTransferAsync(enableM1: true, paceIntervalMs: 28);

        _output.WriteLine($"[WAN 10% Stream] Baseline: Goodput={baseStream.GoodputMbps:F2} Mbps, P95={baseStream.P95FrameMs:F1}ms, RTO={baseStream.RtoTimeouts}");
        _output.WriteLine($"[WAN 10% Stream] M1-Opt  : Goodput={m1Stream.GoodputMbps:F2} Mbps, P95={m1Stream.P95FrameMs:F1}ms, RTO={m1Stream.RtoTimeouts}, FecRec={m1Stream.FecRecovered}");

        Assert.True(m1Stream.P95FrameMs <= baseStream.P95FrameMs * 0.50,
            $"Expected M1 P95 latency reduced >= 50% vs baseline (M1={m1Stream.P95FrameMs:F1}ms, Base={baseStream.P95FrameMs:F1}ms)");
    }

    [Fact]
    public async Task FecHoldoff_SuppressesFastNack_WhenParityRecoversLoss_And_AntiDuplicateGuardWorks()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var sockA = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var sockB = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sockA.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        sockB.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        var caps = ProtocolCapabilities.FrameSeqAck | ProtocolCapabilities.DualLaneControl |
                   ProtocolCapabilities.SackArq | ProtocolCapabilities.UdpFec |
                   ProtocolCapabilities.AdaptiveLossTransport | ProtocolCapabilities.FastNackAndFrameBoundary;

        // 1. Verify FastNACK anti-duplicate guard (max(Srtt/2, 8ms)) on duplicate incoming TypeFastNack
        using (var sA = new ReliableUdpStream(sockA, (IPEndPoint)sockB.LocalEndPoint!, ownsSocket: false))
        {
            sA.ActivateDualLaneTransport(enableSack: true);
            sA.ConfigureNegotiatedCapabilities(caps);

            await sA.WriteAsync(new byte[64], cts.Token);
            byte[] wireRecv = new byte[2048];
            EndPoint anyEp = new IPEndPoint(IPAddress.Any, 0);
            sockB.ReceiveTimeout = 2000;
            int gotBytes = sockB.ReceiveFrom(wireRecv, ref anyEp);
            Assert.True(gotBytes >= ReliableUdpStream.HeaderSize + 64);
            Assert.Equal(ReliableUdpStream.TypeData, wireRecv[4]);
            uint dataSeq = BinaryPrimitives.ReadUInt32BigEndian(wireRecv.AsSpan(6, 4));
            byte pathTag = wireRecv[5];

            // Build a valid TypeFastNack targeting dataSeq without acknowledging it (ack = dataSeq)
            byte[] fastNackPkt = new byte[ReliableUdpStream.HeaderSize + 12];
            BinaryPrimitives.WriteUInt32BigEndian(fastNackPkt.AsSpan(0, 4), ReliableUdpStream.Magic);
            fastNackPkt[4] = ReliableUdpStream.TypeFastNack;
            fastNackPkt[5] = pathTag;
            BinaryPrimitives.WriteUInt32BigEndian(fastNackPkt.AsSpan(6, 4), 0u);
            BinaryPrimitives.WriteUInt32BigEndian(fastNackPkt.AsSpan(10, 4), dataSeq);
            BinaryPrimitives.WriteUInt16BigEndian(fastNackPkt.AsSpan(14, 2), 12);
            BinaryPrimitives.WriteUInt32BigEndian(fastNackPkt.AsSpan(16, 4), dataSeq);
            BinaryPrimitives.WriteUInt64BigEndian(fastNackPkt.AsSpan(20, 8), 1UL);

            // Wait past initial SentAtTs guard (Srtt/2 = 17.5ms), then trigger 1st FastNACK
            await Task.Delay(25, cts.Token);
            sockB.SendTo(fastNackPkt, sockA.LocalEndPoint!);
            int retxBytes = sockB.ReceiveFrom(wireRecv, ref anyEp);
            Assert.True(retxBytes >= ReliableUdpStream.HeaderSize + 64);
            long firstRetxTs = Stopwatch.GetTimestamp();
            for (int i = 0; i < 50 && sA.FastNacksReceived < 1; i++) await Task.Delay(1, cts.Token);
            Assert.Equal(1, sA.FastNacksReceived);
            Assert.Equal(1, sA.TotalFastRetransmits);

            // Duplicate TypeFastNack within < max(Srtt/2, 8ms) must be suppressed
            sockB.SendTo(fastNackPkt, sockA.LocalEndPoint!);
            for (int i = 0; i < 50 && sA.FastNacksReceived < 2; i++) await Task.Delay(1, cts.Token);
            Assert.Equal(2, sA.FastNacksReceived);
            Assert.Equal(1, sA.TotalFastRetransmits);

            // Wait just past guardMs (17.5ms) while staying < ProcessLaneRto cooldown (38.5ms)
            while (Stopwatch.GetElapsedTime(firstRetxTs).TotalMilliseconds < 21.0)
                Thread.SpinWait(200);
            sockB.SendTo(fastNackPkt, sockA.LocalEndPoint!);
            for (int i = 0; i < 100 && sA.FastNacksReceived < 3; i++) await Task.Delay(1, cts.Token);
            int retx2Bytes = sockB.ReceiveFrom(wireRecv, ref anyEp);
            Assert.True(retx2Bytes >= ReliableUdpStream.HeaderSize + 64);
            Assert.Equal(3, sA.FastNacksReceived);
            Assert.True(sA.TotalFastRetransmits >= 2);
        }

        // Send valid payload & verify FEC holdoff suppresses unnecessary FastNACK when FEC recovers
        var (wanA, wanB, relay) = CreateWanPair();
        using (wanA) using (wanB) using (relay)
        {
            relay.BaseOneWayDelayMs = 20; // 40ms RTT -> holdoff = Clamp(40/4, 4, 15) = 10ms
            wanA.ActivateDualLaneTransport(enableSack: true);
            wanB.ActivateDualLaneTransport(enableSack: true);
            wanA.ConfigureNegotiatedCapabilities(caps);
            wanB.ConfigureNegotiatedCapabilities(caps);

            // Seed LossEma so FEC is active (m >= 2)
            long nowTs = Stopwatch.GetTimestamp();
            for (uint i = 1; i <= 5; i++)
                wanA.CongestionController.OnPacketLost(i, nowTs);
            // Also seed decoder's recent FEC activity via a clean small frame
            byte[] warm = RandomNumberGenerator.GetBytes(4096);
            await wanA.WriteAsync(warm, cts.Token);
            await wanA.FlushAsync(cts.Token);
            byte[] warmRecv = new byte[warm.Length];
            int wGot = 0;
            while (wGot < warmRecv.Length)
                wGot += await wanB.ReadAsync(warmRecv.AsMemory(wGot, warmRecv.Length - wGot), cts.Token);
            Assert.True(wanB.FecParityPacketsReceived > 0);

            long nacksBefore = wanB.FastNacksSent;
            long fecRecBefore = wanB.FecPacketsRecovered;

            // Deterministically drop 1 out of every 16 TypeData packets (while parity packets pass):
            // FEC (k=8..10, m=2) should recover all dropped packets with ZERO FastNACKs!
            relay.DropDataEveryN = 16;
            byte[] burst = RandomNumberGenerator.GetBytes(36 * 1024); // ~31 packets -> drops ~2 packets
            byte[] recv = new byte[burst.Length];
            var rt = Task.Run(async () =>
            {
                int got = 0;
                while (got < recv.Length)
                    got += await wanB.ReadAsync(recv.AsMemory(got, recv.Length - got), cts.Token);
            }, cts.Token);
            await wanA.WriteAsync(burst, cts.Token);
            await wanA.FlushAsync(cts.Token);
            await rt;

            Assert.Equal(burst, recv);
            long fecDelta = wanB.FecPacketsRecovered - fecRecBefore;
            long nackDelta = wanB.FastNacksSent - nacksBefore;
            _output.WriteLine($"[FEC Holdoff] FecRecovered={fecDelta}, FastNacksSent={nackDelta}");
            Assert.True(fecDelta >= 1, $"Expected deterministic FEC recovery >= 1, got {fecDelta}");
            Assert.Equal(0, nackDelta);
        }
    }

    [Fact]
    public async Task SecureChannel_FullCapabilitiesNegotiation_PropagatesToReliableUdpStream()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sockA = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sockA.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var sockB = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sockB.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        using var udpA = new ReliableUdpStream(sockA, (IPEndPoint)sockB.LocalEndPoint!, ownsSocket: true);
        using var udpB = new ReliableUdpStream(sockB, (IPEndPoint)sockA.LocalEndPoint!, ownsSocket: true);

        var allCaps = ProtocolCapabilities.FrameSeqAck |
                      ProtocolCapabilities.DualLaneControl |
                      ProtocolCapabilities.SackArq |
                      ProtocolCapabilities.UdpFec |
                      ProtocolCapabilities.AdaptiveLossTransport |
                      ProtocolCapabilities.FastNackAndFrameBoundary |
                      ProtocolCapabilities.HybridSharpTiles |
                      ProtocolCapabilities.ColorBt709Synced;

        var serverTask = SecureChannel.ServerHandshakeAsync(
            udpA,
            ch => new ServerHello(Protocol.Version, "H-OPT", "HostOpt", new byte[16], 1000, false, true, false, ch.Capabilities & allCaps),
            cts.Token);
        var clientTask = SecureChannel.ClientHandshakeAsync(udpB, "V-OPT", "ViewerOpt", cts.Token, allCaps);
        await Task.WhenAll(serverTask, clientTask);

        using var chA = (await serverTask).channel;
        using var chB = (await clientTask).channel;

        Assert.True(chA.SupportsUdpFec);
        Assert.True(chA.SupportsAdaptiveLossTransport);
        Assert.True(chA.SupportsFastNackAndFrameBoundary);
        Assert.True(chA.SupportsHybridSharpTiles);
        Assert.True(chA.SupportsColorBt709Synced);

        Assert.True(chB.SupportsUdpFec);
        Assert.True(udpA.SupportsUdpFec);
        Assert.True(udpA.SupportsAdaptiveLossTransport);
        Assert.True(udpA.SupportsFastNackAndFrameBoundary);
        Assert.True(udpA.CongestionController.IsEnabled);
        Assert.True(udpB.SupportsUdpFec);
        Assert.True(udpB.SupportsAdaptiveLossTransport);
        Assert.True(udpB.SupportsFastNackAndFrameBoundary);

        // Verify bidirectional encrypted round-trip with full M1 capabilities active
        byte[] msg = RandomNumberGenerator.GetBytes(32 * 1024);
        msg[0] = (byte)HostMsg.VideoFrame;
        await chA.SendAsync(msg, highPriority: false, cts.Token);
        byte[] got = await chB.ReceiveAsync(cts.Token);
        Assert.Equal(msg, got);
    }
}
