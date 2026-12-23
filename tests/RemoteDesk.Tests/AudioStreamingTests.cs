using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Windows.Forms;
using RemoteDesk.Audio;
using RemoteDesk.Common;
using RemoteDesk.Controls;
using RemoteDesk.Host;
using RemoteDesk.Net;
using RemoteDesk.Viewer;
using Xunit;

namespace RemoteDesk.Tests;

public class AudioStreamingTests
{
    private static short[] GenerateStereoSineFrame(int frameIndex, double leftFreqHz = 440.0, double rightFreqHz = 880.0, double amplitude = 12000.0)
    {
        var pcm = new short[AudioFormatSpec.FrameTotalSamples];
        long baseSample = (long)frameIndex * AudioFormatSpec.FrameSamplesPerChannel;
        for (int i = 0; i < AudioFormatSpec.FrameSamplesPerChannel; i++)
        {
            double t = (baseSample + i) / (double)AudioFormatSpec.SampleRate;
            pcm[i * 2] = (short)Math.Clamp(Math.Sin(2.0 * Math.PI * leftFreqHz * t) * amplitude, short.MinValue, short.MaxValue);
            pcm[i * 2 + 1] = (short)Math.Clamp(Math.Sin(2.0 * Math.PI * rightFreqHz * t) * amplitude, short.MinValue, short.MaxValue);
        }
        return pcm;
    }

    private static double ComputeRms(ReadOnlySpan<short> pcm)
    {
        double sumSq = 0;
        for (int i = 0; i < pcm.Length; i++)
        {
            double s = pcm[i];
            sumSq += s * s;
        }
        return Math.Sqrt(sumSq / pcm.Length);
    }

    private static (ReliableUdpStream client, ReliableUdpStream server) CreateUdpPair()
    {
        var s1 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s1.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        var s2 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s2.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        var ep1 = (IPEndPoint)s1.LocalEndPoint!;
        var ep2 = (IPEndPoint)s2.LocalEndPoint!;

        return (
            new ReliableUdpStream(s1, ep2, ownsSocket: true),
            new ReliableUdpStream(s2, ep1, ownsSocket: true));
    }

    private static int FindFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private sealed class DummyHostUi : IHostUi
    {
        public HostSession? ActiveSession { get; private set; }
        public Task<bool> ConfirmAccessAsync(string viewerName, string viewerId, string address, string code, CancellationToken ct) =>
            Task.FromResult(true);
        public void SessionStarted(HostSession session) => ActiveSession = session;
        public void SessionEnded(HostSession session) => ActiveSession = null;
        public void SetClipboardText(string text) { }
    }

    /// <summary>
    /// 專供加密音訊 Datagram 篡改與重放攻擊測試使用的記憶體雙工串流 + IAudioDatagramTransport 替身。
    /// </summary>
    private sealed class InterceptableAudioDuplexStream : Stream, IAudioDatagramTransport
    {
        private readonly Stream _readStream;
        private readonly Stream _writeStream;
        private AudioDatagramHandler? _handler;

        public InterceptableAudioDuplexStream? Peer { get; set; }
        public bool AutoForwardAudioDatagrams { get; set; } = true;
        public ConcurrentQueue<byte[]> CapturedSentDatagrams { get; } = new();

        public InterceptableAudioDuplexStream(Stream readStream, Stream writeStream)
        {
            _readStream = readStream;
            _writeStream = writeStream;
        }

        public bool TrySendAudioDatagram(ReadOnlySpan<byte> payload)
        {
            byte[] copy = payload.ToArray();
            CapturedSentDatagrams.Enqueue(copy);
            if (AutoForwardAudioDatagrams)
            {
                Peer?.InjectIncomingDatagram(copy);
            }
            return true;
        }

        public void SetAudioDatagramHandler(AudioDatagramHandler? handler) => _handler = handler;

        public void InjectIncomingDatagram(ReadOnlySpan<byte> datagram) => _handler?.Invoke(datagram);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _writeStream.Flush();
        public override Task FlushAsync(CancellationToken ct) => _writeStream.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => _readStream.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => _readStream.ReadAsync(buffer, ct);
        public override void Write(byte[] buffer, int offset, int count) => _writeStream.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => _writeStream.WriteAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static (InterceptableAudioDuplexStream a, InterceptableAudioDuplexStream b) CreateInterceptablePair()
    {
        var p1 = new Pipe();
        var p2 = new Pipe();
        var a = new InterceptableAudioDuplexStream(p1.Reader.AsStream(), p2.Writer.AsStream());
        var b = new InterceptableAudioDuplexStream(p2.Reader.AsStream(), p1.Writer.AsStream());
        a.Peer = b;
        b.Peer = a;
        return (a, b);
    }

    [Fact]
    public void OpusCodec_RoundTrip_SineWave_MeetsMtuAndRecoversSignal()
    {
        using var encoder = new OpusAudioEncoder(AudioFormatSpec.DefaultBitrateBps);
        using var decoder = new OpusAudioDecoder();

        byte[] opusBuf = new byte[AudioFormatSpec.MaxOpusPacketBytes];
        short[] decoded = new short[AudioFormatSpec.FrameTotalSamples];
        int totalEncodedBytes = 0;

        for (int i = 0; i < 15; i++)
        {
            short[] pcm = GenerateStereoSineFrame(i);
            bool ok = encoder.TryEncodeFrame(pcm, opusBuf, out int len, out bool woke);
            Assert.True(ok);
            Assert.Equal(i == 0, woke);
            Assert.InRange(len, 20, 450); // 64 kbps * 20ms ≈ 160 bytes，遠低於 1200 MTU
            totalEncodedBytes += len;

            int decodedSamplesPerCh = decoder.Decode(opusBuf.AsSpan(0, len), decoded, decodeFec: false);
            Assert.Equal(AudioFormatSpec.FrameSamplesPerChannel, decodedSamplesPerCh);

            // 跳過首 2 幀 Opus 預熱濾波器延遲後，確認波形能量顯著還原
            if (i >= 3)
            {
                double rms = ComputeRms(decoded);
                Assert.True(rms > 3000.0, $"解碼後音訊能量過低: {rms:F1}");
            }
        }

        // 平均每包約 160 bytes (64 kbps ≈ 8 KB/s)
        double avgBytesPerPacket = totalEncodedBytes / 15.0;
        Assert.InRange(avgBytesPerPacket, 60.0, 320.0);

        // 動態切換位元率 (48k -> 96k) 不應拋例外且可持續編解碼
        encoder.SetBitrate(48_000);
        Assert.Equal(48_000, encoder.BitrateBps);
        Assert.True(encoder.TryEncodeFrame(GenerateStereoSineFrame(15), opusBuf, out int len48, out _));
        Assert.True(len48 > 0);

        encoder.SetBitrate(96_000);
        Assert.Equal(96_000, encoder.BitrateBps);
        Assert.True(encoder.TryEncodeFrame(GenerateStereoSineFrame(16), opusBuf, out int len96, out _));
        Assert.True(len96 > 0);
    }

    [Fact]
    public void OpusEncoder_SilenceGate_StopsAfterHangoverAndWakesWithResetFlag()
    {
        using var encoder = new OpusAudioEncoder(64_000);
        byte[] opusBuf = new byte[AudioFormatSpec.MaxOpusPacketBytes];
        short[] silence = new short[AudioFormatSpec.FrameTotalSamples];

        // 初始為靜音待機狀態：完全不產生封包（0 bps）
        Assert.True(encoder.IsInSilenceState);
        Assert.False(encoder.TryEncodeFrame(silence, opusBuf, out int len0, out bool woke0));
        Assert.Equal(0, len0);
        Assert.False(woke0);

        // 出現真實訊號立即喚醒並標記 ResetStream
        Assert.True(encoder.TryEncodeFrame(GenerateStereoSineFrame(0), opusBuf, out int lenActive, out bool wokeActive));
        Assert.True(lenActive > 0);
        Assert.True(wokeActive);
        Assert.False(encoder.IsInSilenceState);

        // 進入連續靜音：前 20 幀 (400ms Hangover) 維持發送以避免尾音截斷
        for (int i = 0; i < AudioFormatSpec.SilenceHangoverFrames; i++)
        {
            Assert.True(encoder.TryEncodeFrame(silence, opusBuf, out int hangLen, out bool hangWoke));
            Assert.True(hangLen > 0);
            Assert.False(hangWoke);
        }

        // 第 21 幀靜音正式關閉傳輸（0 bps）
        Assert.False(encoder.TryEncodeFrame(silence, opusBuf, out int stoppedLen, out bool stoppedWoke));
        Assert.Equal(0, stoppedLen);
        Assert.False(stoppedWoke);
        Assert.True(encoder.IsInSilenceState);

        // 再次出現聲音時立即喚醒並帶 wokeFromSilence = true
        Assert.True(encoder.TryEncodeFrame(GenerateStereoSineFrame(1), opusBuf, out int lenWake2, out bool woke2));
        Assert.True(lenWake2 > 0);
        Assert.True(woke2);
    }

    [Fact]
    public void Pcm48kStereoResampler_SupportsDirect48k_Resample441k_Downsample96k_MonoAndSurround51()
    {
        // 1. 48kHz Float32 Stereo 直通：1920 frames -> 精準產出 2 幀 (每幀 1920 shorts)
        var direct = new Pcm48kStereoResampler(48_000, 2, 32, isFloat32: true);
        byte[] raw48 = new byte[1920 * 2 * 4];
        for (int i = 0; i < 1920; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(raw48.AsSpan(i * 8, 4), 0.5f);
            BinaryPrimitives.WriteSingleLittleEndian(raw48.AsSpan(i * 8 + 4, 4), -0.25f);
        }
        int directFrames = 0;
        short firstL = 0, firstR = 0;
        direct.Process(raw48, frame =>
        {
            if (directFrames == 0)
            {
                firstL = frame[0];
                firstR = frame[1];
            }
            directFrames++;
            Assert.Equal(AudioFormatSpec.FrameTotalSamples, frame.Length);
        });
        Assert.Equal(2, directFrames);
        Assert.InRange(firstL, 16300, 16450);
        Assert.InRange(firstR, -8250, -8150);

        // 2. 44.1kHz -> 48kHz 跨回呼連續重採樣 (1 秒 44,100 frames 以不規則區塊餵入 -> 約 50 幀 20ms)
        var resamp441 = new Pcm48kStereoResampler(44_100, 2, 32, isFloat32: true);
        int frames441 = 0;
        int remaining = 44_100;
        int sampleCursor = 0;
        int[] chunkSizes = [441, 512, 882, 1024, 333];
        int chunkIdx = 0;
        while (remaining > 0)
        {
            int n = Math.Min(remaining, chunkSizes[chunkIdx++ % chunkSizes.Length]);
            byte[] buf = new byte[n * 8];
            for (int i = 0; i < n; i++)
            {
                float s = MathF.Sin(2f * MathF.PI * 440f * (sampleCursor + i) / 44_100f) * 0.6f;
                BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(i * 8, 4), s);
                BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(i * 8 + 4, 4), s);
            }
            resamp441.Process(buf, _ => frames441++);
            sampleCursor += n;
            remaining -= n;
        }
        Assert.InRange(frames441, 49, 50);

        // 3. 96kHz PCM16 Stereo -> 48kHz (1920*2 source frames = 40ms -> 精準 1~2 幀)
        var down96 = new Pcm48kStereoResampler(96_000, 2, 16, isFloat32: false);
        byte[] raw96 = new byte[3840 * 4];
        for (int i = 0; i < 3840; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(raw96.AsSpan(i * 4, 2), 10000);
            BinaryPrimitives.WriteInt16LittleEndian(raw96.AsSpan(i * 4 + 2, 2), -10000);
        }
        int frames96 = 0;
        down96.Process(raw96, frame =>
        {
            frames96++;
            Assert.InRange(frame[0], 9500, 10500);
            Assert.InRange(frame[1], -10500, -9500);
        });
        Assert.InRange(frames96, 1, 2);

        // 4. 單聲道複製至雙聲道
        var mono = new Pcm48kStereoResampler(48_000, 1, 32, isFloat32: true);
        byte[] rawMono = new byte[960 * 4];
        for (int i = 0; i < 960; i++)
            BinaryPrimitives.WriteSingleLittleEndian(rawMono.AsSpan(i * 4, 4), 0.4f);
        int monoFrames = 0;
        mono.Process(rawMono, frame =>
        {
            monoFrames++;
            Assert.Equal(frame[0], frame[1]);
            Assert.InRange(frame[0], 13000, 13200);
        });
        Assert.Equal(1, monoFrames);

        // 5. 5.1 環繞 (6ch) ITU-R 降混立體聲且防削波
        var ch6 = new Pcm48kStereoResampler(48_000, 6, 32, isFloat32: true);
        byte[] raw51 = new byte[960 * 6 * 4];
        for (int i = 0; i < 960; i++)
        {
            int o = i * 24;
            BinaryPrimitives.WriteSingleLittleEndian(raw51.AsSpan(o + 0, 4), 0.3f);  // FL
            BinaryPrimitives.WriteSingleLittleEndian(raw51.AsSpan(o + 4, 4), 0.1f);  // FR
            BinaryPrimitives.WriteSingleLittleEndian(raw51.AsSpan(o + 8, 4), 0.4f);  // FC
            BinaryPrimitives.WriteSingleLittleEndian(raw51.AsSpan(o + 12, 4), 0.0f); // LFE
            BinaryPrimitives.WriteSingleLittleEndian(raw51.AsSpan(o + 16, 4), 0.2f); // BL
            BinaryPrimitives.WriteSingleLittleEndian(raw51.AsSpan(o + 20, 4), 0.2f); // BR
        }
        int frames51 = 0;
        ch6.Process(raw51, frame =>
        {
            frames51++;
            // L = 0.3 + 0.4*0.7071 + 0.2*0.5 ≈ 0.6828 -> ~22374
            // R = 0.1 + 0.4*0.7071 + 0.2*0.5 ≈ 0.4828 -> ~15821
            Assert.InRange(frame[0], 22000, 22800);
            Assert.InRange(frame[1], 15400, 16200);
        });
        Assert.Equal(1, frames51);
    }

    [Fact]
    public void AudioJitterBuffer_PrebuffersReordersRecoversFecConcealsPlcAndHandlesOverflowAndWrapAround()
    {
        using var encoder = new OpusAudioEncoder(64_000);
        using var decoder = new OpusAudioDecoder();
        using var jitter = new AudioJitterBuffer(targetDepthFrames: 3, maxDepthFrames: 8);

        // 先編碼 25 幀真實 Opus 封包
        var encodedPackets = new List<byte[]>(25);
        byte[] tmp = new byte[AudioFormatSpec.MaxOpusPacketBytes];
        for (int i = 0; i < 25; i++)
        {
            Assert.True(encoder.TryEncodeFrame(GenerateStereoSineFrame(i), tmp, out int len, out _));
            encodedPackets.Add(tmp[..len]);
        }

        short[] pcmOut = new short[AudioFormatSpec.FrameTotalSamples];

        // 1. 預緩衝階段 (target = 3)：僅送入 2 幀（且亂序 seq 2, 0）-> 維持 SilenceBuffering
        jitter.Push(2, encodedPackets[2], AudioPacketFlags.HasFec);
        jitter.Push(0, encodedPackets[0], AudioPacketFlags.HasFec | AudioPacketFlags.ResetStream);
        Assert.Equal(AudioPullOutcome.SilenceBuffering, jitter.PullNextPcmFrame(pcmOut, decoder));

        // 補齊 seq 1 -> 達 3 幀，依序 0, 1, 2 正常解碼
        jitter.Push(1, encodedPackets[1], AudioPacketFlags.HasFec);
        Assert.Equal(AudioPullOutcome.Normal, jitter.PullNextPcmFrame(pcmOut, decoder));
        Assert.Equal(AudioPullOutcome.Normal, jitter.PullNextPcmFrame(pcmOut, decoder));
        Assert.Equal(AudioPullOutcome.Normal, jitter.PullNextPcmFrame(pcmOut, decoder));

        // 2. 掉單包 In-Band FEC 復原：跳過 seq 3，直接推入 seq 4, 5
        jitter.Push(4, encodedPackets[4], AudioPacketFlags.HasFec);
        jitter.Push(5, encodedPackets[5], AudioPacketFlags.HasFec);
        Assert.Equal(AudioPullOutcome.FecRecovered, jitter.PullNextPcmFrame(pcmOut, decoder));
        Assert.Equal(AudioPullOutcome.Normal, jitter.PullNextPcmFrame(pcmOut, decoder)); // seq 4 保留正常播
        Assert.Equal(AudioPullOutcome.Normal, jitter.PullNextPcmFrame(pcmOut, decoder)); // seq 5

        // 3. 遲到封包 seq 3 才到達 -> 直接丟棄
        jitter.Push(3, encodedPackets[3], AudioPacketFlags.HasFec);
        var statsAfterLate = jitter.GetStats();
        Assert.Equal(1, statsAfterLate.FecRecoveredCount);
        Assert.Equal(1, statsAfterLate.LateDroppedCount);

        // 4. 連續掉包 -> 5 幀 PLC 補音（第 5 幀尾端線性淡出至 0），第 6 幀進入靜音待機
        for (int p = 0; p < 5; p++)
        {
            Assert.Equal(AudioPullOutcome.PlcConcealed, jitter.PullNextPcmFrame(pcmOut, decoder));
        }
        // 最後一幀 PLC 尾端幾個樣本應淡出到接近 0
        Assert.True(Math.Abs(pcmOut[^2]) <= 32 && Math.Abs(pcmOut[^1]) <= 32,
            $"PLC 淡出尾端振幅過高: L={pcmOut[^2]}, R={pcmOut[^1]}");
        Assert.Equal(AudioPullOutcome.SilenceIdle, jitter.PullNextPcmFrame(pcmOut, decoder));
        Assert.Equal(5, jitter.GetStats().PlcConcealedCount);

        // 5. 突發溢位追趕（推入 15 包進入 maxDepth = 8）：自動裁切最舊包控制延遲
        for (uint seq = 100; seq < 115; seq++)
        {
            jitter.Push(seq, encodedPackets[(int)(seq % 20)], AudioPacketFlags.HasFec);
        }
        var statsOverflow = jitter.GetStats();
        Assert.True(statsOverflow.OverflowDroppedCount > 0);
        Assert.True(statsOverflow.CurrentBufferedFrames <= 8);

        // 6. uint 32-bit 序號回繞 (uint.MaxValue - 1 -> uint.MaxValue -> 0 -> 1) + ResetStream
        jitter.Push(uint.MaxValue - 1, encodedPackets[0], AudioPacketFlags.HasFec | AudioPacketFlags.ResetStream);
        jitter.Push(uint.MaxValue, encodedPackets[1], AudioPacketFlags.HasFec);
        jitter.Push(0, encodedPackets[2], AudioPacketFlags.HasFec);
        jitter.Push(1, encodedPackets[3], AudioPacketFlags.HasFec);
        for (int k = 0; k < 4; k++)
        {
            Assert.Equal(AudioPullOutcome.Normal, jitter.PullNextPcmFrame(pcmOut, decoder));
        }
    }

    [Fact]
    public async Task SecureChannel_UdpAudioDatagram_EncryptedEndToEnd_AndAntiTamperReplayProtection()
    {
        // Part A: 真實 Loopback ReliableUdpStream + SecureChannel 端對端加密不重傳 Datagram
        var (clientUdp, serverUdp) = CreateUdpPair();
        using (clientUdp)
        using (serverUdp)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var offered = ProtocolCapabilities.FrameSeqAck | ProtocolCapabilities.AudioOpus;

            var serverTask = SecureChannel.ServerHandshakeAsync(
                serverUdp,
                ch => new ServerHello(Protocol.Version, "HOST00001", "AudioHost", Array.Empty<byte>(), 0, false, true, false, ch.Capabilities & offered),
                cts.Token);

            var clientTask = SecureChannel.ClientHandshakeAsync(
                clientUdp,
                "VIEW00001",
                "AudioViewer",
                cts.Token,
                capabilities: offered);

            var (serverCh, clientHello) = await serverTask;
            var (clientCh, serverHello) = await clientTask;
            using (serverCh)
            using (clientCh)
            {
                Assert.True((clientHello.Capabilities & ProtocolCapabilities.AudioOpus) != 0);
                Assert.True((serverHello.Capabilities & ProtocolCapabilities.AudioOpus) != 0);
                Assert.True(serverCh.SupportsUnreliableAudioDatagram);
                Assert.True(clientCh.SupportsUnreliableAudioDatagram);

                var receivedAudio = new ConcurrentQueue<byte[]>();
                var allReceivedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                const int totalAudioPackets = 12;

                clientCh.SetAudioPacketHandler(plain =>
                {
                    receivedAudio.Enqueue(plain.ToArray());
                    if (receivedAudio.Count >= totalAudioPackets)
                        allReceivedTcs.TrySetResult();
                });

                // 同時夾雜可靠 Lane 0 控制封包，確認音訊 Datagram 零干擾、零 HoL 阻塞
                var controlRecvTask = clientCh.ReceiveAsync(cts.Token);
                byte[] controlMsg = Encoding.UTF8.GetBytes("CTRL-LANE0-PING");
                await serverCh.SendAsync(controlMsg, highPriority: true, cts.Token);

                var expectedPayloads = new List<byte[]>(totalAudioPackets);
                for (uint i = 1; i <= totalAudioPackets; i++)
                {
                    byte[] dummyOpus = new byte[120];
                    BinaryPrimitives.WriteUInt32LittleEndian(dummyOpus, i);
                    byte[] audioPacket = new byte[13 + dummyOpus.Length];
                    MessageCodec.WriteAudioPacket(audioPacket, i, i * 20, AudioPacketFlags.HasFec, dummyOpus);
                    expectedPayloads.Add(audioPacket);

                    Assert.True(await serverCh.TrySendAudioPacketAsync(audioPacket, cts.Token));
                }

                byte[] gotControl = await controlRecvTask;
                Assert.True(controlMsg.AsSpan().SequenceEqual(gotControl));

                var finished = await Task.WhenAny(allReceivedTcs.Task, Task.Delay(3000, cts.Token));
                Assert.Equal(allReceivedTcs.Task, finished);
                Assert.Equal(totalAudioPackets, receivedAudio.Count);
                Assert.True(serverUdp.AudioDatagramsSent >= totalAudioPackets);
                Assert.True(clientUdp.AudioDatagramsReceived >= totalAudioPackets);

                foreach (var got in receivedAudio)
                {
                    Assert.Equal((byte)HostMsg.AudioPacket, got[0]);
                    Assert.True(MessageCodec.TryReadAudioPacket(got.AsSpan(1), out uint seq, out _, out var flags, out byte codec, out var opus));
                    Assert.Equal((byte)1, codec);
                    Assert.Equal(AudioPacketFlags.HasFec, flags);
                    Assert.Equal(seq, BinaryPrimitives.ReadUInt32LittleEndian(opus));
                }
            }
        }

        // Part B: 篡改偵測 + 64-bit 滑動視窗防重放保護（攔截原始加密 Datagram）
        var (clientWire, serverWire) = CreateInterceptablePair();
        using (clientWire)
        using (serverWire)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var serverTask = SecureChannel.ServerHandshakeAsync(
                serverWire,
                ch => new ServerHello(Protocol.Version, "HOST00002", "SecHost", Array.Empty<byte>(), 0, false, true, false, ch.Capabilities & ProtocolCapabilities.AudioOpus),
                cts.Token);
            var clientTask = SecureChannel.ClientHandshakeAsync(
                clientWire, "VIEW00002", "SecViewer", cts.Token, ProtocolCapabilities.AudioOpus);

            var (serverCh, _) = await serverTask;
            var (clientCh, _) = await clientTask;
            using (serverCh)
            using (clientCh)
            {
                serverWire.AutoForwardAudioDatagrams = false;

                var acceptedSeqs = new List<uint>();
                clientCh.SetAudioPacketHandler(plain =>
                {
                    if (MessageCodec.TryReadAudioPacket(plain[1..], out uint seq, out _, out _, out _, out _))
                        acceptedSeqs.Add(seq);
                });

                // 產生 5 個已加密封包 (crypto seq 1..5)
                var wireDatagrams = new List<byte[]>();
                for (uint s = 1; s <= 5; s++)
                {
                    byte[] pkt = new byte[13 + 32];
                    MessageCodec.WriteAudioPacket(pkt, s, s * 20, AudioPacketFlags.HasFec, new byte[32]);
                    Assert.True(await serverCh.TrySendAudioPacketAsync(pkt, cts.Token));
                    Assert.True(serverWire.CapturedSentDatagrams.TryDequeue(out var raw));
                    wireDatagrams.Add(raw);
                }

                // 1) 篡改第 1 包密文 1 bit -> 必須靜默丟棄，不可觸發 handler，且計數器 +1
                byte[] tampered = (byte[])wireDatagrams[0].Clone();
                tampered[^1] ^= 0x01;
                clientWire.InjectIncomingDatagram(tampered);
                Assert.Empty(acceptedSeqs);
                Assert.Equal(1, clientCh.AudioDatagramsDroppedAuthOrReplay);

                // 2) 亂序投遞 seq 5, 3, 4 (皆在 64 視窗內) -> 全部通過解密認證
                clientWire.InjectIncomingDatagram(wireDatagrams[4]); // seq 5
                clientWire.InjectIncomingDatagram(wireDatagrams[2]); // seq 3
                clientWire.InjectIncomingDatagram(wireDatagrams[3]); // seq 4
                Assert.Equal(new uint[] { 5, 3, 4 }, acceptedSeqs);

                // 3) 重放已收過的 seq 3 與 seq 5 -> 必須被防重放視窗攔截
                clientWire.InjectIncomingDatagram(wireDatagrams[2]);
                clientWire.InjectIncomingDatagram(wireDatagrams[4]);
                Assert.Equal(new uint[] { 5, 3, 4 }, acceptedSeqs);
                Assert.Equal(3, clientCh.AudioDatagramsDroppedAuthOrReplay);
            }
        }
    }

    [Fact]
    public async Task HostAndViewerSession_AudioNegotiation_LoopbackStream_AndV210BackwardCompatibility()
    {
        // Case A: 雙方皆啟用 AudioOpus -> 驗證 AudioControl 控制 + 編碼發送 + Viewer 解密計數
        {
            int port = FindFreeTcpPort();
            var hostConfig = new HostConfig
            {
                DeviceId = "888777666",
                DeviceName = "AudioLoopbackHost",
                TcpPort = port,
                HostEnabled = true,
                AllowInteractive = true,
                UnattendedAccessEnabled = true,
                AllowAudio = true
            };
            hostConfig.SetPassword("AudioTestPass!2026");

            var ui = new DummyHostUi();
            using var hostDisc = new LanDiscovery(hostConfig.DeviceId, port: 21131);
            using var hostServer = new HostServer(hostConfig, hostDisc, ui);
            hostServer.Start();

            var viewerConfig = new ViewerConfig
            {
                ViewerId = "111333555",
                EnableAudio = true,
                AudioBitrateKbps = 64,
                AudioVolumePercent = 80
            };
            using var viewerDisc = new LanDiscovery(viewerConfig.ViewerId, port: 21132);
            using var viewer = new ViewerSession($"127.0.0.1:{port}", viewerConfig, viewerDisc)
            {
                EnableAudioPlaybackHardware = false // 測試環境靜音，不從本機喇叭出聲
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await viewer.ConnectAsync("AudioTestPass!2026", cts.Token);

            for (int i = 0; i < 60 && hostServer.ActiveSession == null; i++) await Task.Delay(20);
            var hostSession = hostServer.ActiveSession;
            Assert.NotNull(hostSession);
            Assert.True(viewer.SupportsAudioOpus);
            Assert.True(hostSession!.SupportsAudioOpus);
            Assert.True(viewer.AudioEnabled);

            // 關閉實體 WASAPI 擷取並改注入決定性合成 48kHz 音訊幀
            hostSession.EnableAudioCaptureHardware = false;
            viewer.SetAudioBitrateKbps(96);
            viewer.SetAudioEnabled(true);
            await Task.Delay(120);

            for (int f = 0; f < 6; f++)
            {
                hostSession.OnCapturedAudioPcmFrame(GenerateStereoSineFrame(f));
            }

            for (int i = 0; i < 60 && viewer.AudioPacketsReceived < 4; i++)
                await Task.Delay(30);

            Assert.True(hostSession.AudioPacketsSent >= 4, $"Host AudioPacketsSent={hostSession.AudioPacketsSent}");
            Assert.True(viewer.AudioPacketsReceived >= 4, $"Viewer AudioPacketsReceived={viewer.AudioPacketsReceived}");
            Assert.NotNull(viewer.CurrentAudioStats);
            Assert.True(viewer.CurrentAudioStats!.Value.PacketsReceived >= 4);

            // 確認控制端靜音後不再送出新封包
            viewer.SetAudioEnabled(false);
            await Task.Delay(120);
            long sentBeforeMute = hostSession.AudioPacketsSent;
            for (int f = 6; f < 10; f++)
                hostSession.OnCapturedAudioPcmFrame(GenerateStereoSineFrame(f));
            await Task.Delay(100);
            Assert.Equal(sentBeforeMute, hostSession.AudioPacketsSent);

            viewer.Dispose();
            hostServer.Dispose();
        }

        // Case B: v2.1.0 向下相容（主機關閉 AllowAudio / 不宣告 AudioOpus 能力）
        {
            int port = FindFreeTcpPort();
            var legacyHostConfig = new HostConfig
            {
                DeviceId = "777666555",
                DeviceName = "LegacyNoAudioHost",
                TcpPort = port,
                HostEnabled = true,
                AllowInteractive = true,
                UnattendedAccessEnabled = true,
                AllowAudio = false
            };
            legacyHostConfig.SetPassword("LegacyPass!2026");

            var ui = new DummyHostUi();
            using var hostDisc = new LanDiscovery(legacyHostConfig.DeviceId, port: 21133);
            using var hostServer = new HostServer(legacyHostConfig, hostDisc, ui);
            hostServer.Start();

            var viewerConfig = new ViewerConfig
            {
                ViewerId = "222444666",
                EnableAudio = true
            };
            using var viewerDisc = new LanDiscovery(viewerConfig.ViewerId, port: 21134);
            using var viewer = new ViewerSession($"127.0.0.1:{port}", viewerConfig, viewerDisc)
            {
                EnableAudioPlaybackHardware = false
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await viewer.ConnectAsync("LegacyPass!2026", cts.Token);

            for (int i = 0; i < 60 && hostServer.ActiveSession == null; i++) await Task.Delay(20);
            Assert.NotNull(hostServer.ActiveSession);
            Assert.False(viewer.SupportsAudioOpus);
            Assert.False(hostServer.ActiveSession!.SupportsAudioOpus);
            Assert.Equal(0, viewer.AudioPacketsReceived);

            viewer.Dispose();
            hostServer.Dispose();
        }
    }

    [Fact]
    public void Protocol_AudioControlAndPacketCodec_RoundTripAndMalformedHandling()
    {
        byte[] ctrl = MessageCodec.AudioControl(enabled: true, targetBitrateBps: 96_000);
        Assert.Equal((byte)ViewerMsg.AudioControl, ctrl[0]);
        var ctrlReader = new PacketReader(ctrl.AsSpan(1));
        var (enabled, bps) = MessageCodec.ReadAudioControl(ref ctrlReader);
        Assert.True(enabled);
        Assert.Equal(96_000, bps);

        byte[] opusPayload = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE];
        byte[] pkt = new byte[13 + opusPayload.Length];
        int written = MessageCodec.WriteAudioPacket(pkt, seq: 42, timestampMs: 840, AudioPacketFlags.HasFec | AudioPacketFlags.ResetStream, opusPayload);
        Assert.Equal(pkt.Length, written);
        Assert.Equal((byte)HostMsg.AudioPacket, pkt[0]);

        Assert.True(MessageCodec.TryReadAudioPacket(pkt.AsSpan(1), out uint seq, out uint ts, out var flags, out byte codec, out var decodedPayload));
        Assert.Equal(42u, seq);
        Assert.Equal(840u, ts);
        Assert.Equal(AudioPacketFlags.HasFec | AudioPacketFlags.ResetStream, flags);
        Assert.Equal((byte)1, codec);
        Assert.True(opusPayload.AsSpan().SequenceEqual(decodedPayload));

        // 截斷封包必須安全回傳 false，不拋出例外
        Assert.False(MessageCodec.TryReadAudioPacket(pkt.AsSpan(1, 5), out _, out _, out _, out _, out _));
        Assert.False(MessageCodec.TryReadAudioPacket(pkt.AsSpan(1, 14), out _, out _, out _, out _, out _));
    }

    [Fact]
    public void SettingsForm_AndMainForm_ExposeActiveAudioControls()
    {
        var hostConfig = new HostConfig { DeviceId = "123456789", DeviceName = "AudioUiHost", AllowAudio = true };
        var viewerConfig = new ViewerConfig { EnableAudio = true, AudioBitrateKbps = 96 };

        using var settings = new SettingsForm(hostConfig, viewerConfig, () => { });
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;

        var chkHostAudio = Assert.IsType<CheckBox>(typeof(SettingsForm).GetField("_chkHostAllowAudio", flags)!.GetValue(settings));
        var chkViewerAudio = Assert.IsType<CheckBox>(typeof(SettingsForm).GetField("_chkAudioEnabled", flags)!.GetValue(settings));
        var cboBitrate = Assert.IsType<ComboBox>(typeof(SettingsForm).GetField("_cboAudioBitrate", flags)!.GetValue(settings));

        Assert.True(chkHostAudio.Enabled);
        Assert.True(chkHostAudio.Checked);
        Assert.True(chkViewerAudio.Enabled);
        Assert.True(chkViewerAudio.Checked);
        Assert.Equal(2, cboBitrate.SelectedIndex); // 96 kbps

        using var main = new MainForm();
        var btnAudioToggle = Assert.IsType<Button>(typeof(MainForm).GetField("_btnAudioToggle", flags)!.GetValue(main));
        Assert.NotNull(btnAudioToggle.Image);
        Assert.Equal(16, btnAudioToggle.Image!.Width);
    }

    [Fact]
    public void AudioControlPopup_SliderBitratePillsAndToggle_WorkAndRenderCleanly()
    {
        using var popup = new AudioControlPopup();
        popup.SyncState(enabled: true, volumePercent: 80, bitrateKbps: 64, isUdpTransport: true);

        Assert.True(popup.AudioEnabled);
        Assert.Equal(80, popup.VolumePercent);
        Assert.Equal(64, popup.BitrateKbps);

        int? lastVol = null;
        bool? lastCommit = null;
        int? lastBitrate = null;
        bool? lastEnabled = null;

        popup.VolumeChanged += (v, c) => { lastVol = v; lastCommit = c; };
        popup.BitrateSelected += b => lastBitrate = b;
        popup.AudioEnabledChanged += e => lastEnabled = e;

        // 拖曳滑桿調整音量（不中斷即時更新 + 放開提交寫盤）
        popup.VolumeSliderForTest.SetValueInteractive(35, commit: false);
        Assert.Equal(35, lastVol);
        Assert.False(lastCommit);
        popup.VolumeSliderForTest.SetValueInteractive(42, commit: true);
        Assert.Equal(42, lastVol);
        Assert.True(lastCommit);

        // 分段膠囊按鈕切換 Opus 位元率（無打勾選單）
        popup.BitrateSelectorForTest.SelectBitrate(96);
        Assert.Equal(96, lastBitrate);
        Assert.Equal(96, popup.BitrateKbps);

        // 切換靜音開關後再拉高音量滑桿應自動取消靜音
        popup.SyncState(enabled: false, volumePercent: 42, bitrateKbps: 96, isUdpTransport: false);
        Assert.False(popup.AudioEnabled);
        popup.VolumeSliderForTest.SetValueInteractive(75, commit: true);
        Assert.True(lastEnabled);
        Assert.True(popup.AudioEnabled);
        Assert.Equal(75, lastVol);

        // 驗證自繪 GDI+ 面板渲染無例外
        var host = Assert.IsType<ToolStripControlHost>(popup.Items[0]);
        using var bmp = new System.Drawing.Bitmap(host.Control.Width, host.Control.Height);
        host.Control.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height));
        Assert.Equal(286, bmp.Width);
        Assert.Equal(208, bmp.Height);
    }
}
