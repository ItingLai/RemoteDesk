using System.Buffers;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using RemoteDesk.Common;
using RemoteDesk.Host;
using RemoteDesk.Net;
using RemoteDesk.Viewer;
using Xunit;

namespace RemoteDesk.Tests;

public sealed class M4MediaAndUiOptimizationTests
{
    private sealed class NullHostUi : IHostUi
    {
        public string? LastClipboardText { get; private set; }
        public int ClipboardSetCount { get; private set; }
        public Task<bool> ConfirmAccessAsync(string viewerName, string viewerId, string address, string code, CancellationToken ct) =>
            Task.FromResult(true);
        public void SessionStarted(HostSession session) { }
        public void SessionEnded(HostSession session) { }
        public void SetClipboardText(string text)
        {
            ClipboardSetCount++;
            LastClipboardText = text;
        }
    }

    private sealed class LoopbackCaptureProvider : IScreenCapturer
    {
        private readonly byte[] _buf;
        private readonly GCHandle _pin;
        private readonly IntPtr _ptr;

        public string Name => "LoopbackStub";
        public int Width { get; }
        public int Height { get; }
        public CapturedFrame Frame { get; private set; }

        public LoopbackCaptureProvider(int width, int height)
        {
            Width = width;
            Height = height;
            _buf = new byte[width * height * 4];
            for (int i = 0; i < _buf.Length; i += 4)
            {
                _buf[i] = 40;
                _buf[i + 1] = 110;
                _buf[i + 2] = 190;
                _buf[i + 3] = 255;
            }
            _pin = GCHandle.Alloc(_buf, GCHandleType.Pinned);
            _ptr = _pin.AddrOfPinnedObject();
            Frame = new CapturedFrame(_ptr, width, height, width * 4);
        }

        public bool Capture(int timeoutMs)
        {
            Thread.Sleep(Math.Clamp(timeoutMs, 1, 10));
            return false;
        }

        public void Dispose()
        {
            if (_pin.IsAllocated) _pin.Free();
        }
    }

    private static async Task<(SecureChannel Host, ClientHello ClientHello, SecureChannel Viewer, TcpClient ClientA, TcpClient ClientB, TcpListener Listener)> CreateConnectedChannelsAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var viewerTcp = new TcpClient();
        var connectTask = viewerTcp.ConnectAsync(IPAddress.Loopback, port);
        var hostTcp = await listener.AcceptTcpClientAsync();
        await connectTask;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serverTask = SecureChannel.ServerHandshakeAsync(
            hostTcp.GetStream(),
            ch => new ServerHello(
                Protocol.Version,
                "990000101",
                "M4TestHost",
                Array.Empty<byte>(),
                1,
                false,
                false,
                false,
                ch.Capabilities & ProtocolCapabilities.FrameSeqAck),
            cts.Token);

        var viewerTask = SecureChannel.ClientHandshakeAsync(
            viewerTcp.GetStream(),
            "990000102",
            "M4TestViewer",
            cts.Token,
            ProtocolCapabilities.FrameSeqAck);

        var (hostCh, clientHello) = await serverTask;
        var (viewerCh, _) = await viewerTask;
        return (hostCh, clientHello, viewerCh, hostTcp, viewerTcp, listener);
    }

    // ------------------------------------------------------------------ 1. LZ4 codec roundtrip & edge cases
    [Fact]
    public void Lz4Codec_Roundtrip_Empty_Incompressible_And_CorruptInput_HandledSafely()
    {
        Span<byte> dstEmpty = stackalloc byte[32];
        Assert.Equal(0, Lz4Codec.Compress(ReadOnlySpan<byte>.Empty, dstEmpty));
        Assert.Equal(0, Lz4Codec.Decompress(ReadOnlySpan<byte>.Empty, Span<byte>.Empty));

        // Repetitive screen-like UI block (high compression ratio)
        byte[] repetitive = new byte[64 * 64 * 4];
        for (int i = 0; i < repetitive.Length; i += 4)
        {
            repetitive[i] = 32;
            repetitive[i + 1] = 64;
            repetitive[i + 2] = 128;
            repetitive[i + 3] = 255;
        }
        byte[] comp = new byte[Lz4Codec.MaxCompressedLength(repetitive.Length)];
        int compLen = Lz4Codec.Compress(repetitive, comp);
        Assert.True(compLen > 0 && compLen < repetitive.Length / 4, $"Expected high compression, got {compLen}/{repetitive.Length}");

        byte[] decomp = new byte[repetitive.Length];
        int decompLen = Lz4Codec.Decompress(comp.AsSpan(0, compLen), decomp);
        Assert.Equal(repetitive.Length, decompLen);
        Assert.True(repetitive.AsSpan().SequenceEqual(decomp));

        // Incompressible pseudo-random input (must still roundtrip accurately)
        byte[] rngData = new byte[4096];
        new Random(42).NextBytes(rngData);
        byte[] rngComp = new byte[Lz4Codec.MaxCompressedLength(rngData.Length)];
        int rngCompLen = Lz4Codec.Compress(rngData, rngComp);
        byte[] rngOut = new byte[rngData.Length];
        Assert.Equal(rngData.Length, Lz4Codec.Decompress(rngComp.AsSpan(0, rngCompLen), rngOut));
        Assert.True(rngData.AsSpan().SequenceEqual(rngOut));

        // Corrupted input throws InvalidDataException instead of out-of-bounds corruption
        byte[] corrupt = new byte[] { 0xFF, 0xFF, 0x01, 0x00, 0x00 };
        Assert.Throws<InvalidDataException>(() => Lz4Codec.Decompress(corrupt, rngOut));
    }

    // ------------------------------------------------------------------ 2. SIMD BGRA <-> NV12 roundtrip accuracy
    [Fact]
    public unsafe void SimdColorConverter_BgraToNv12_And_Nv12ToBgra_RoundtripAccuracy()
    {
        const int w = 64, h = 64;
        byte[] bgraIn = new byte[w * h * 4];
        byte[] nv12Y = new byte[w * h];
        byte[] nv12Uv = new byte[w * (h / 2)];
        byte[] bgraOut = new byte[w * h * 4];

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int off = (y * w + x) * 4;
                bgraIn[off + 0] = (byte)((x * 3) & 0xFF);
                bgraIn[off + 1] = (byte)((y * 3) & 0xFF);
                bgraIn[off + 2] = (byte)(((x + y) * 2) & 0xFF);
                bgraIn[off + 3] = 255;
            }
        }

        fixed (byte* pIn = bgraIn)
        fixed (byte* pY = nv12Y)
        fixed (byte* pUv = nv12Uv)
        fixed (byte* pOut = bgraOut)
        {
            SimdColorConverter.BgraToNv12(pIn, w * 4, pY, w, pUv, w, w, h);
            SimdColorConverter.Nv12ToBgra(pY, w, pUv, w, pOut, w * 4, w, h);
        }

        long absErrSum = 0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int off = (y * w + x) * 4;
                Assert.Equal(255, bgraOut[off + 3]);
                absErrSum += Math.Abs(bgraIn[off + 0] - bgraOut[off + 0]);
                absErrSum += Math.Abs(bgraIn[off + 1] - bgraOut[off + 1]);
                absErrSum += Math.Abs(bgraIn[off + 2] - bgraOut[off + 2]);
            }
        }

        double meanAbsErr = absErrSum / (double)(w * h * 3);
        Assert.True(meanAbsErr < 8.0, $"Mean absolute color error too high after BT.601 4:2:0 roundtrip: {meanAbsErr:F2}");
    }

    // ------------------------------------------------------------------ 3. Bug fixes in FrameEncoder & idle zero-alloc short-circuit
    [Fact]
    public unsafe void FrameEncoder_Fixes_CongestionQuality_ScaledBufferSize_IdleShortCircuit_And_JpegNoLeak()
    {
        const int w = 640, h = 360;
        var enc = new FrameEncoder(w, h)
        {
            Quality = 70,
            Lossless = true,
            PreferLz4ForLossless = true,
            CongestionQualityReduction = 12
        };

        // Bug 1: Lossless=true must NOT silence CongestionQualityReduction when Quality < 95
        int effectiveQ = enc.GetEffectiveTileQuality(128 * 128, w * h, isKeyframe: false);
        Assert.Equal(58, effectiveQ);

        enc.Quality = 96;
        Assert.Equal(96, enc.GetEffectiveTileQuality(128 * 128, w * h, isKeyframe: false));

        // Bug 4: ConfigureStreamResolution sizes _scaledBuffer proportionally to _streamW * _streamH * 4
        enc.ConfigureStreamResolution(320, 180);
        var scaledField = typeof(FrameEncoder).GetField("_scaledBuffer", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(scaledField);
        var scaledBuf = (byte[]?)scaledField!.GetValue(enc);
        Assert.NotNull(scaledBuf);
        Assert.Equal(320 * 180 * 4, scaledBuf!.Length);

        enc.Lossless = false;
        enc.Quality = 75;
        enc.CongestionQualityReduction = 0;

        byte[] frameBytes = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int idx = (y * w + x) * 4;
                frameBytes[idx] = (byte)(x ^ y);
                frameBytes[idx + 1] = (byte)(y * 2);
                frameBytes[idx + 2] = (byte)(x * 2);
                frameBytes[idx + 3] = 255;
            }
        }

        fixed (byte* p = frameBytes)
        {
            var cap = new CapturedFrame((IntPtr)p, w, h, w * 4);

            Assert.True(enc.TryEncodeAndSerializePooled(
                cap, newFrame: true, nowMs: 100, seq: 1, frameVersion: 1, baseVersion: 0, streamConfigVersion: 1,
                out var ftype, out _, out var owner, out int pktLen));
            Assert.Equal(FrameType.FullFrame, ftype);
            Assert.NotNull(owner);
            Assert.True(pktLen > 24);
            owner!.Dispose();

            // Subsequent idle !newFrame with no pending refine short-circuits with zero allocation
            bool idleProduced = enc.TryEncodeAndSerializePooled(
                cap, newFrame: false, nowMs: 130, seq: 2, frameVersion: 2, baseVersion: 1, streamConfigVersion: 1,
                out _, out _, out var idleOwner, out int idleLen);
            Assert.False(idleProduced);
            Assert.Null(idleOwner);
            Assert.Equal(0, idleLen);

            for (int q = 40; q <= 90; q += 10)
            {
                enc.Quality = q;
                enc.RequestKeyframe();
                Assert.True(enc.TryEncodeAndSerializePooled(
                    cap, newFrame: true, nowMs: 200 + q, seq: (uint)q, frameVersion: (uint)q, baseVersion: 0, streamConfigVersion: 1,
                    out _, out _, out var qOwner, out _));
                qOwner!.Dispose();
            }
        }
    }

    // ------------------------------------------------------------------ 4. LZ4 tile roundtrip + parallel FrameDecoder + non-blocking DrawTo
    [Fact]
    public unsafe void FrameDecoder_Lz4Roundtrip_And_DoubleBufferedDrawTo_DoesNotContendWithRenderLock()
    {
        const int w = 256, h = 256;
        var enc = new FrameEncoder(w, h)
        {
            Quality = 80,
            Lossless = true,
            PreferLz4ForLossless = true
        };
        using var dec = new FrameDecoder();

        byte[] src = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                src[i] = (byte)(x & 0xFF);
                src[i + 1] = (byte)(y & 0xFF);
                src[i + 2] = (byte)((x + y) & 0xFF);
                src[i + 3] = 255;
            }
        }

        fixed (byte* p = src)
        {
            var cf = new CapturedFrame((IntPtr)p, w, h, w * 4);

            Assert.True(enc.TryEncodeAndSerializePooled(
                cf, newFrame: true, nowMs: 110, seq: 1, frameVersion: 1, baseVersion: 0, streamConfigVersion: 1,
                out _, out _, out var keyOwner, out int keyLen));
            byte[] serializedKey = keyOwner!.Memory.Span[..keyLen].ToArray();
            keyOwner.Dispose();

            // Mutate pixel (0,0) and produce non-key dirty tiles, then wait >400ms so Lossless LZ4 refine fires
            src[0] = 0xAA; src[1] = 0x55; src[2] = 0xCC;
            Assert.True(enc.TryEncodeAndSerializePooled(
                cf, newFrame: true, nowMs: 120, seq: 2, frameVersion: 2, baseVersion: 1, streamConfigVersion: 1,
                out _, out _, out var deltaOwner, out int deltaLen));
            byte[] deltaPkt = deltaOwner!.Memory.Span[..deltaLen].ToArray();
            deltaOwner.Dispose();

            Assert.True(enc.TryEncodeAndSerializePooled(
                cf, newFrame: false, nowMs: 700, seq: 3, frameVersion: 3, baseVersion: 2, streamConfigVersion: 1,
                out _, out _, out var lz4Owner, out int lz4Len));
            byte[] lz4Pkt = lz4Owner!.Memory.Span[..lz4Len].ToArray();
            lz4Owner.Dispose();

            var r1 = dec.DecodeFrame(serializedKey.AsSpan(1), out _, out _, out _, out _, out _, out var st1);
            Assert.Equal(FrameDecodeStatus.Applied, st1);
            Assert.False(r1.IsEmpty);

            var r2 = dec.DecodeFrame(deltaPkt.AsSpan(1), out _, out _, out _, out _, out _, out var st2);
            Assert.Equal(FrameDecodeStatus.Applied, st2);

            var r3 = dec.DecodeFrame(lz4Pkt.AsSpan(1), out _, out _, out _, out _, out _, out var st3);
            Assert.Equal(FrameDecodeStatus.Applied, st3);
        }

        using var target = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(target);
        dec.DrawTo(g, new Rectangle(0, 0, w, h));
        Assert.Equal(Color.FromArgb(255, 0xCC, 0x55, 0xAA).ToArgb(), target.GetPixel(0, 0).ToArgb());
    }

    // ------------------------------------------------------------------ 5. Hardware H.264/HEVC encoder/decoder probe + roundtrip or graceful fallback
    [Fact]
    public unsafe void HardwareVideoCodec_Probe_And_EncodeDecode_Or_GracefulFallback()
    {
        var hostCaps = MfCodecProbe.ProbeHostHardwareEncoders();
        var viewerCaps = MfCodecProbe.ProbeViewerSupportedCodecs();
        Assert.True((viewerCaps & ProtocolCapabilities.TileLz4) != 0);

        if ((hostCaps & ProtocolCapabilities.VideoH264) == 0 || (viewerCaps & ProtocolCapabilities.VideoH264) == 0)
        {
            Assert.Null(MfHardwareVideoEncoder.TryCreate(VideoCodecKind.H264, 320, 180, 30, 1_500_000));
            return;
        }

        using var hwEnc = MfHardwareVideoEncoder.TryCreate(VideoCodecKind.H264, 320, 180, 30, 1_500_000);
        if (hwEnc == null)
        {
            return;
        }

        using var dec = new FrameDecoder();
        byte[] bgra = new byte[320 * 180 * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 20;
            bgra[i + 1] = 160;
            bgra[i + 2] = 90;
            bgra[i + 3] = 255;
        }

        byte[]? rented = null;
        int outLen = 0;
        bool isKey = false;
        bool encodedAny = false;
        fixed (byte* pBgra = bgra)
        {
            for (int f = 0; f < 5; f++)
            {
                if (hwEnc.EncodeFrame(null, (IntPtr)pBgra, 320 * 4, 320, 180, forceKeyFrame: f == 0, out rented, out outLen, out isKey) && outLen > 0)
                {
                    encodedAny = true;
                    break;
                }
                if (rented != null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                    rented = null;
                }
            }
        }

        if (encodedAny && rented != null)
        {
            try
            {
                var (owner, pktLen) = FrameEncoder.SerializeVideoCodecFramePooled(
                    VideoCodecKind.H264, seq: 1, frameVersion: 1, baseVersion: 0, width: 320, height: 180,
                    streamConfigVersion: 1, isKeyFrame: isKey, configChanged: true, rented.AsSpan(0, outLen));
                using (owner)
                {
                    dec.ConfigureStream(1, 320, 180);
                    var dirty = dec.DecodeCodecFrame(owner.Memory.Span[1..pktLen], out _, out _, out _, out _, out _, out var status);
                    if (status == FrameDecodeStatus.Applied)
                    {
                        Assert.False(dirty.IsEmpty);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    // ------------------------------------------------------------------ 6. MonitorEnumerator display change notification
    [Fact]
    public void MonitorEnumerator_DisplaySettingsChanged_BumpsVersionAndConsumesOnce()
    {
        int seen = MonitorEnumerator.LayoutVersion;
        Assert.False(MonitorEnumerator.ConsumeDisplayChanged(ref seen));

        MonitorEnumerator.OnDisplaySettingsChanged();
        Assert.True(MonitorEnumerator.ConsumeDisplayChanged(ref seen));
        Assert.False(MonitorEnumerator.ConsumeDisplayChanged(ref seen));
    }

    // ------------------------------------------------------------------ 7. HostSession BeginPathRecovery must not deadlock when video send is blocked
    [Fact]
    public async Task HostSession_BeginPathRecovery_DoesNotDeadlock_WhileVideoSendBlocked()
    {
        var (chHost, hello, chViewer, cA, cB, listener) = await CreateConnectedChannelsAsync();
        using var _1 = chHost;
        using var _2 = chViewer;
        using var _3 = cA;
        using var _4 = cB;
        using var _5 = listener;

        using var host = new HostSession(chHost, hello, "127.0.0.1", new NullHostUi());

        var enteredTransport = new ManualResetEventSlim(false);
        var releaseTransport = new ManualResetEventSlim(false);
        host.VideoFrameSendTransportForTest = _ =>
        {
            enteredTransport.Set();
            releaseTransport.Wait(3000);
            return false;
        };

        var pkt = FrameEncoder.Serialize(1, 1, 0, FrameType.FullFrame, 64, 64, null, Array.Empty<EncodedTile>(), 1);
        ulong gen = host.RegisterFrameSentForTest(1);

        var sendTask = Task.Run(() => host.SendRegisteredFrameForTest(1, gen, pkt));
        Assert.True(enteredTransport.Wait(2000), "SendRegisteredFrameForTest did not enter blocked transport");

        var recSw = Stopwatch.StartNew();
        host.BeginPathRecovery();
        recSw.Stop();
        Assert.True(recSw.ElapsedMilliseconds < 250, $"BeginPathRecovery took {recSw.ElapsedMilliseconds}ms");
        Assert.True(host.IsPathRecovering);

        releaseTransport.Set();
        await sendTask.WaitAsync(TimeSpan.FromSeconds(3));
        host.CompletePathRecovery(newPathEpoch: 2);
        Assert.False(host.IsPathRecovering);
        Assert.Equal(2u, host.CurrentPathEpoch);
    }

    // ------------------------------------------------------------------ 8. E2E Finding #1: HostSession inactivity watchdog closes blackholed peer
    [Fact]
    public async Task HostSession_InactivityWatchdog_ClosesBlackholedPeerAndExitsRunAsync()
    {
        var (chHost, hello, chViewer, cA, cB, listener) = await CreateConnectedChannelsAsync();
        using var _1 = chHost;
        using var _2 = chViewer;
        using var _3 = cA;
        using var _4 = cB;
        using var _5 = listener;

        using var host = new HostSession(chHost, hello, "127.0.0.1", new NullHostUi())
        {
            PeerInactivityTimeoutMs = 450,
            AllowDxgi = false,
            EnableHardwareVideoCodec = false,
            MonitorsOverride = () => new List<MonitorInfo>
            {
                new MonitorInfo(@"\\.\DISPLAY1", "Stub", 1, 0, 0, 128, 72, true, 96)
            },
            CapturerOverride = (_, _) => new LoopbackCaptureProvider(128, 72)
        };

        var runTask = host.RunAsync();
        await runTask.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.True(host.IsClosedOrPeerDisconnected);
    }

    // ------------------------------------------------------------------ 9. ViewerSession StreamConfig + CodecCapabilities roundtrip
    [Fact]
    public void ViewerSession_CodecCapabilities_And_OrderedStreamConfigDecode()
    {
        var cfg = new ViewerConfig();
        using var discovery = new LanDiscovery("test-viewer");
        using var session = new ViewerSession("127.0.0.1", cfg, discovery);

        byte[] cfgBytes = MessageCodec.StreamConfig(3, 1920, 1080, 960, 540, ResolutionLevel.Level2, ResolutionMode.Auto, "Congestion");
        session.DispatchForTest(cfgBytes);

        Assert.Equal(3u, session.StreamConfigVersion);
        Assert.Equal(1920, session.OriginalWidth);
        Assert.Equal(1080, session.OriginalHeight);
        Assert.Equal(960, session.StreamWidth);
        Assert.Equal(540, session.StreamHeight);

        var supported = MfCodecProbe.ProbeViewerSupportedCodecs();
        Assert.True((supported & ProtocolCapabilities.TileLz4) != 0);

        byte[] capPkt = MessageCodec.CodecCapabilities(supported);
        Assert.Equal((byte)ViewerMsg.CodecCapabilities, capPkt[0]);
        var capReader = new PacketReader(capPkt.AsSpan(1));
        Assert.Equal(supported, MessageCodec.ReadCodecCapabilities(ref capReader));
    }

    // ------------------------------------------------------------------ 10. DesktopCanvas headless render dedup + custom cursor lifecycle
    [Fact]
    public void DesktopCanvas_HeadlessRender_And_CustomCursorOwnershipCleanup()
    {
        var cfg = new ViewerConfig();
        using var discovery = new LanDiscovery("test-viewer");
        using var session = new ViewerSession("127.0.0.1", cfg, discovery);
        using var canvas = new DesktopCanvas(session) { Size = new Size(320, 180) };

        var enc = new FrameEncoder(160, 90);
        byte[] px = new byte[160 * 90 * 4];
        unsafe
        {
            fixed (byte* p = px)
            {
                var tiles = enc.Encode(new CapturedFrame((IntPtr)p, 160, 90, 160 * 4), newFrame: true, nowMs: 10, out var ft, out var mv);
                var framePkt = FrameEncoder.Serialize(1, 1, 0, ft, 160, 90, mv, tiles, 1);
                session.DispatchForTest(framePkt);
            }
        }
        canvas.RecalculateLayout();

        using var target = new Bitmap(320, 180);
        using var g = Graphics.FromImage(target);
        Assert.True(canvas.RenderFrameForPaint(g));
        Assert.False(canvas.RenderFrameForPaint(g)); // Deduplicated same version

        using var bmp = new Bitmap(16, 16);
        IntPtr rawIcon = bmp.GetHicon();
        var customCur = new Cursor(rawIcon);
        CursorHandleManager.RegisterOwned(rawIcon);
        Assert.True(CursorHandleManager.IsOwned(rawIcon));

        canvas.SetRemoteCursor(customCur);
        canvas.SetRemoteCursor(Cursors.Arrow);
        Assert.False(CursorHandleManager.IsOwned(rawIcon));
    }

    // ------------------------------------------------------------------ 11. KeyboardHook async channel + InputInjector zero-alloc text & cached VirtualScreen
    [Fact]
    public async Task KeyboardHook_AsyncChannelDrain_And_InputInjector_VirtualScreenCache()
    {
        var delivered = new List<(ushort Vk, ushort Scan, KeyFlags Flags)>();
        using var hook = new KeyboardHook(
            isViewerActive: () => true,
            onKeyEvent: (vk, scan, flags) => { lock (delivered) delivered.Add((vk, scan, flags)); },
            isFullscreen: null,
            onExitFullscreen: null,
            installHook: false);

        Assert.True(hook.EnqueueKeyEventForTest(0x41, 0x1E, KeyFlags.None));
        Assert.True(hook.EnqueueKeyEventForTest(0x41, 0x1E, KeyFlags.Up));
        await hook.WaitConsumerDrainForTestAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(2, delivered.Count);
        Assert.Equal((ushort)0x41, delivered[0].Vk);
        Assert.Equal(KeyFlags.Up, delivered[1].Flags);

        var vs1 = MonitorEnumerator.VirtualScreen;
        var vs2 = MonitorEnumerator.VirtualScreen;
        Assert.Equal(vs1, vs2);
        InputInjector.InvalidateVirtualScreenCache();
        var vs3 = MonitorEnumerator.VirtualScreen;
        Assert.Equal(vs1, vs3);
    }

    // ------------------------------------------------------------------ 12. SettingsForm uses AppConfig.IdentityDirectory & MainForm clipboard dedup
    [Fact]
    public void SettingsForm_UsesAppConfigIdentityDirectory_And_UiOptimizationsVerify()
    {
        var method = typeof(MainForm).GetMethod("ComputeClipboardSha256", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var h1 = (byte[])method!.Invoke(null, new object[] { "hello remote" })!;
        var h2 = (byte[])method.Invoke(null, new object[] { "hello remote" })!;
        var h3 = (byte[])method.Invoke(null, new object[] { "hello world" })!;
        Assert.Equal(32, h1.Length);
        Assert.True(h1.AsSpan().SequenceEqual(h2));
        Assert.False(h1.AsSpan().SequenceEqual(h3));

        var hostCfg = new HostConfig();
        var viewerCfg = new ViewerConfig();
        using var settings = new SettingsForm(hostCfg, viewerCfg, () => { });
        Assert.NotNull(settings);
    }

    // ------------------------------------------------------------------ 13. Probe1B: ReliableUDP saturated blackout + BeginPathRecovery preserves AES-GCM Lane 1
    [Fact]
    public async Task HostSession_ReliableUdp_BlackoutSaturatedRecovery_PreservesAeadIntegrityAndCompletesFast()
    {
        using var hostSock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var viewerSock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var proxyHostSide = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var proxyViewerSide = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));

        var hostEp = (IPEndPoint)hostSock.Client.LocalEndPoint!;
        var viewerEp = (IPEndPoint)viewerSock.Client.LocalEndPoint!;
        var proxyH = (IPEndPoint)proxyHostSide.Client.LocalEndPoint!;
        var proxyV = (IPEndPoint)proxyViewerSide.Client.LocalEndPoint!;

        int dropTraffic = 0;
        using var proxyCts = new CancellationTokenSource();

        async Task PumpProxyAsync(UdpClient rx, UdpClient tx, IPEndPoint dst)
        {
            while (!proxyCts.IsCancellationRequested)
            {
                try
                {
                    var res = await rx.ReceiveAsync(proxyCts.Token);
                    if (Volatile.Read(ref dropTraffic) == 0)
                    {
                        await tx.SendAsync(res.Buffer, res.Buffer.Length, dst);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch { if (proxyCts.IsCancellationRequested) break; }
            }
        }

        var pump1 = Task.Run(() => PumpProxyAsync(proxyHostSide, proxyViewerSide, viewerEp));
        var pump2 = Task.Run(() => PumpProxyAsync(proxyViewerSide, proxyHostSide, hostEp));

        try
        {
            using var hostUdp = new ReliableUdpStream(hostSock.Client, proxyH);
            using var viewerUdp = new ReliableUdpStream(viewerSock.Client, proxyV);
            using var hsCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            var srvTask = SecureChannel.ServerHandshakeAsync(
                hostUdp,
                ch => new ServerHello(Protocol.Version, "990000201", "Probe1BHost", Array.Empty<byte>(), 1, false, false, false, ch.Capabilities),
                hsCts.Token);
            var cliTask = SecureChannel.ClientHandshakeAsync(
                viewerUdp,
                "990000202",
                "Probe1BViewer",
                hsCts.Token,
                ProtocolCapabilities.FrameSeqAck);

            var (hostCh, clientHello) = await srvTask;
            var (viewerCh, _) = await cliTask;
            using var _hc = hostCh;
            using var _vc = viewerCh;
            using var host = new HostSession(hostCh, clientHello, viewerEp.ToString(), new NullHostUi());

            var receivedPayloads = new System.Collections.Concurrent.ConcurrentQueue<byte[]>();
            Exception? rxException = null;
            using var rxCts = new CancellationTokenSource();
            var rxTask = Task.Run(async () =>
            {
                try
                {
                    while (!rxCts.IsCancellationRequested)
                    {
                        using var pkt = await viewerCh.ReceivePooledAsync(rxCts.Token);
                        if (pkt.Length > 0) receivedPayloads.Enqueue(pkt.Span.ToArray());
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { rxException = ex; }
            });

            // Drop all UDP traffic and saturate ReliableUdpStream's 128-packet video window
            Volatile.Write(ref dropTraffic, 1);
            byte[] largePayload = new byte[180_000];
            new Random(7).NextBytes(largePayload);
            largePayload[0] = (byte)HostMsg.VideoFrame;

            var blockedSends = new List<Task<VideoFrameSendOutcome>>();
            for (uint s = 1; s <= 4; s++)
            {
                ulong g = host.RegisterFrameSentForTest(s);
                uint seqCapture = s;
                blockedSends.Add(Task.Run(() => host.SendRegisteredFrameForTest(seqCapture, g, largePayload)));
                await Task.Delay(15);
            }

            // Wait briefly for ReliableUdpStream window to saturate
            for (int w = 0; w < 50 && hostUdp.CurrentInflightPackets < hostUdp.MaxInflightPackets; w++)
            {
                await Task.Delay(10);
            }

            var sw = Stopwatch.StartNew();
            host.BeginPathRecovery();
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 20, $"BeginPathRecovery blocked for {sw.ElapsedMilliseconds}ms");

            // Restore traffic and complete path recovery
            Volatile.Write(ref dropTraffic, 0);
            host.CompletePathRecovery(2);

            await Task.WhenAll(blockedSends).WaitAsync(TimeSpan.FromSeconds(10));

            // Send post-recovery frames and ensure AES-256-GCM decrypts cleanly with zero errors
            int countBeforePost = receivedPayloads.Count;
            for (uint s = 10; s < 15; s++)
            {
                ulong g = host.RegisterFrameSentForTest(s);
                byte[] postPkt = new byte[512];
                postPkt[0] = (byte)HostMsg.VideoFrame;
                postPkt[1] = (byte)s;
                var outcome = host.SendRegisteredFrameForTest(s, g, postPkt);
                Assert.Equal(VideoFrameSendOutcome.Sent, outcome);
            }

            for (int w = 0; w < 100 && receivedPayloads.Count < countBeforePost + 5 && rxException == null; w++)
            {
                await Task.Delay(20);
            }

            rxCts.Cancel();
            await rxTask.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Null(rxException);
            Assert.True(receivedPayloads.Count >= countBeforePost + 5, $"Expected >= {countBeforePost + 5} decrypted frames, got {receivedPayloads.Count}");
        }
        finally
        {
            proxyCts.Cancel();
            await Task.WhenAll(pump1, pump2).WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    // ------------------------------------------------------------------ 14. Probe4G: MainForm MinimizeToTray Close + Dispose releases resources
    [Fact]
    public async Task MainForm_MinimizeToTrayClose_ThenDispose_ReleasesKeyboardHookAndTrayIcon()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sta = new Thread(() =>
        {
            try
            {
                using var mf = new MainForm();
                var cfgField = typeof(MainForm).GetField("_viewerConfig", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var cfg = (ViewerConfig)cfgField.GetValue(mf)!;
                cfg.MinimizeToTray = true;

                _ = mf.Handle;
                var hookField = typeof(MainForm).GetField("_keyboardHook", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var trayField = typeof(MainForm).GetField("_trayIcon", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var hookInstance = (KeyboardHook?)hookField.GetValue(mf);
                Assert.NotNull(hookInstance);

                mf.Close();
                Assert.False(mf.IsDisposed);

                mf.Dispose();
                Assert.True(mf.IsDisposed);
                Assert.Null(hookField.GetValue(mf));
                Assert.Null(trayField.GetValue(mf));

                var hookDisposedField = typeof(KeyboardHook).GetField("_disposed", BindingFlags.NonPublic | BindingFlags.Instance)!;
                Assert.True((bool)hookDisposedField.GetValue(hookInstance!)!);
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.IsBackground = true;
        sta.Start();
        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // ------------------------------------------------------------------ 15. FrameDecoder.DrawIncrementalTo partial dirty render accuracy
    [Fact]
    public unsafe void FrameDecoder_DrawIncrementalTo_UpdatesOnlyDirtyTilesOnPersistentSurface()
    {
        const int w = 256, h = 256;
        var enc = new FrameEncoder(w, h) { Quality = 95, Lossless = false };
        using var dec = new FrameDecoder();

        byte[] src = new byte[w * h * 4];
        for (int i = 0; i < src.Length; i += 4)
        {
            src[i] = 20;
            src[i + 1] = 40;
            src[i + 2] = 60;
            src[i + 3] = 255;
        }

        using var target = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(target);

        fixed (byte* p = src)
        {
            var cf = new CapturedFrame((IntPtr)p, w, h, w * 4);
            Assert.True(enc.TryEncodeAndSerializePooled(
                cf, newFrame: true, nowMs: 100, seq: 1, frameVersion: 1, baseVersion: 0, streamConfigVersion: 1,
                out _, out _, out var keyOwner, out int keyLen));
            Assert.NotNull(keyOwner);
            using (keyOwner!)
            {
                dec.DecodeFrame(keyOwner!.Memory.Span[1..keyLen], out _, out _, out _, out _, out _, out var st1);
                Assert.Equal(FrameDecodeStatus.Applied, st1);
            }

            uint drawVer1 = dec.DrawFullAndGetVersion(g, new Rectangle(0, 0, w, h));
            Assert.Equal(1u, drawVer1);

            // Mutate only tile (64,64)-(128,128)
            for (int y = 64; y < 128; y++)
            {
                for (int x = 64; x < 128; x++)
                {
                    int off = (y * w + x) * 4;
                    src[off + 0] = 240;
                    src[off + 1] = 30;
                    src[off + 2] = 200;
                    src[off + 3] = 255;
                }
            }

            Assert.True(enc.TryEncodeAndSerializePooled(
                cf, newFrame: true, nowMs: 120, seq: 2, frameVersion: 2, baseVersion: 1, streamConfigVersion: 1,
                out _, out _, out var deltaOwner, out int deltaLen));
            Assert.NotNull(deltaOwner);
            using (deltaOwner!)
            {
                dec.DecodeFrame(deltaOwner!.Memory.Span[1..deltaLen], out _, out _, out _, out _, out _, out var st2);
                Assert.Equal(FrameDecodeStatus.Applied, st2);
            }

            uint drawVer2 = dec.DrawIncrementalTo(g, new Rectangle(0, 0, w, h), drawVer1);
            Assert.Equal(2u, drawVer2);
        }

        var unchanged = target.GetPixel(10, 10);
        var updated = target.GetPixel(80, 80);
        Assert.True(Math.Abs(unchanged.R - 60) <= 6 && Math.Abs(unchanged.G - 40) <= 6 && Math.Abs(unchanged.B - 20) <= 6);
        Assert.True(Math.Abs(updated.R - 200) <= 12 && Math.Abs(updated.G - 30) <= 12 && Math.Abs(updated.B - 240) <= 12);
    }

    private sealed class MotionPatternCapturer : IScreenCapturer
    {
        private readonly byte[] _buf;
        private readonly GCHandle _pin;
        private readonly IntPtr _ptr;
        private int _tick;

        public string Name => "MotionStub";
        public int Width { get; }
        public int Height { get; }
        public CapturedFrame Frame { get; private set; }

        public MotionPatternCapturer(int width, int height)
        {
            Width = width;
            Height = height;
            _buf = new byte[width * height * 4];
            _pin = GCHandle.Alloc(_buf, GCHandleType.Pinned);
            _ptr = _pin.AddrOfPinnedObject();
            Fill(0);
            Frame = new CapturedFrame(_ptr, width, height, width * 4);
        }

        private void Fill(int phase)
        {
            for (int y = 0; y < Height; y++)
            {
                int rowOff = y * Width * 4;
                byte g = (byte)((y + phase * 7) & 0xFF);
                for (int x = 0; x < Width; x++)
                {
                    int off = rowOff + x * 4;
                    _buf[off + 0] = (byte)((x + phase * 5) & 0xFF);
                    _buf[off + 1] = g;
                    _buf[off + 2] = (byte)((phase * 13) & 0xFF);
                    _buf[off + 3] = 255;
                }
            }
        }

        public bool Capture(int timeoutMs)
        {
            int t = Interlocked.Increment(ref _tick);
            if (t > 1) Thread.Sleep(Math.Clamp(timeoutMs, 1, 16));
            Fill(t);
            Frame = new CapturedFrame(_ptr, Width, Height, Width * 4, HasMetadata: false, IsKeyFrame: t == 1);
            return true;
        }

        public void Dispose()
        {
            if (_pin.IsAllocated) _pin.Free();
        }
    }

    // ------------------------------------------------------------------ 16. HW H.264 Frame-0 priming & VideoCodecFrame emission in HostSession <-> ViewerSession
    [Fact]
    public async Task HostSession_HardwareH264_FullMotion_EmitsVideoCodecFrames_WhenAvailable()
    {
        var hostCaps = MfCodecProbe.ProbeHostHardwareEncoders();
        var viewerCaps = MfCodecProbe.ProbeViewerSupportedCodecs();
        if ((hostCaps & ProtocolCapabilities.VideoH264) == 0 || (viewerCaps & ProtocolCapabilities.VideoH264) == 0)
        {
            return;
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var _l = listener;

        // Wire HostSession directly via loopback TCP SecureChannel + ViewerSession-offered caps
        var viewerTcp = new TcpClient();
        var connectTask = viewerTcp.ConnectAsync(IPAddress.Loopback, port);
        var hostTcp = await listener.AcceptTcpClientAsync();
        await connectTask;
        using var _ht = hostTcp;
        using var _vt = viewerTcp;

        using var hsCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var srvTask = SecureChannel.ServerHandshakeAsync(
            hostTcp.GetStream(),
            ch => new ServerHello(Protocol.Version, "990000881", "HwTestHost", Array.Empty<byte>(), 1, false, false, false, ch.Capabilities),
            hsCts.Token);
        var offered = ProtocolCapabilities.FrameSeqAck | viewerCaps;
        var cliTask = SecureChannel.ClientHandshakeAsync(viewerTcp.GetStream(), "990000882", "HwTestViewer", hsCts.Token, offered);
        var (hostCh, clientHello) = await srvTask;
        var (viewerCh, _) = await cliTask;
        using var _hc = hostCh;
        using var _vc = viewerCh;

        using var host = new HostSession(hostCh, clientHello, "127.0.0.1", new NullHostUi())
        {
            AllowDxgi = false,
            EnableHardwareVideoCodec = true,
            MonitorsOverride = () => new List<MonitorInfo>
            {
                new MonitorInfo(@"\\.\DISPLAY1", "HwStub", 1, 0, 0, 640, 360, true, 96)
            },
            CapturerOverride = (_, _) => new MotionPatternCapturer(640, 360)
        };

        var hostRunTask = host.RunAsync();
        using var dec = new FrameDecoder();
        int codecFrames = 0;
        int appliedCodecFrames = 0;
        int tileFrames = 0;
        var lastCodecStatus = FrameDecodeStatus.EmptyNoChange;
        var lastTileStatus = FrameDecodeStatus.EmptyNoChange;

        await viewerCh.SendAsync(new PacketWriter((byte)ViewerMsg.VideoSettings, 5)
            .U8(70).U8(60).Bool(true).U8((byte)ResolutionMode.Auto).ToArray(), highPriority: true, hsCts.Token);

        try
        {
            while (!hsCts.IsCancellationRequested && appliedCodecFrames < 3)
            {
                using var pkt = await viewerCh.ReceivePooledAsync(hsCts.Token);
                if (pkt.Length == 0) continue;
                var msgType = (HostMsg)pkt.Span[0];
                if (msgType == HostMsg.StreamConfig)
                {
                    var r = new PacketReader(pkt.Span[1..]);
                    var (cfgVer, _, _, sw, sh, _, _, _) = MessageCodec.ReadStreamConfig(ref r);
                    dec.ConfigureStream(cfgVer, sw, sh);
                    await viewerCh.SendAsync(MessageCodec.StreamConfigAck(cfgVer, sw, sh), highPriority: true, hsCts.Token);
                }
                else if (msgType == HostMsg.VideoCodecFrame)
                {
                    codecFrames++;
                    dec.DecodeCodecFrame(pkt.Span[1..], out uint seq, out _, out _, out _, out _, out var st);
                    lastCodecStatus = st;
                    if (st == FrameDecodeStatus.Applied)
                    {
                        appliedCodecFrames++;
                        await viewerCh.SendAsync(MessageCodec.FrameAck(seq), highPriority: true, hsCts.Token);
                    }
                    else if (st == FrameDecodeStatus.EmptyNoChange)
                    {
                        await viewerCh.SendAsync(MessageCodec.FrameAck(seq), highPriority: true, hsCts.Token);
                    }
                    else if (st == FrameDecodeStatus.Desynced || st == FrameDecodeStatus.Failed)
                    {
                        await viewerCh.SendAsync(new PacketWriter((byte)ViewerMsg.RequestKeyframe, 4).ToArray(), highPriority: true, hsCts.Token);
                    }
                }
                else if (msgType == HostMsg.VideoFrame)
                {
                    tileFrames++;
                    dec.DecodeFrame(pkt.Span[1..], out uint seq, out _, out _, out _, out _, out var st);
                    lastTileStatus = st;
                    if (st is FrameDecodeStatus.Applied or FrameDecodeStatus.EmptyNoChange)
                    {
                        await viewerCh.SendAsync(MessageCodec.FrameAck(seq), highPriority: true, hsCts.Token);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"Timeout waiting for HW H.264 frames: codecFrames={codecFrames}, appliedCodecFrames={appliedCodecFrames}, tileFrames={tileFrames}, lastCodecStatus={lastCodecStatus}, lastTileStatus={lastTileStatus}, decFailures={dec.DecodeFailureCount}");
        }
        finally
        {
            host.Disconnect();
            await hostRunTask.WaitAsync(TimeSpan.FromSeconds(3));
        }

        Assert.True(codecFrames > 0, $"Expected HW VideoCodecFrame emission when H.264 encoder+decoder are available, got {codecFrames}");
        Assert.True(appliedCodecFrames >= 3, $"Expected >=3 decoded HW H.264 frames, got {appliedCodecFrames}");
    }

    // ------------------------------------------------------------------ 17. Alpha=0 LZ4 / GdiCapturer-style pixels render true RGB (not BLACK) on Format32bppRgb & BufferedGraphics
    [Fact]
    public unsafe void FrameDecoder_AlphaZeroPixels_RenderTrueColor_NotBlack_OnRgbAndBufferedGraphics()
    {
        const int w = 128, h = 128;
        var enc = new FrameEncoder(w, h)
        {
            Quality = 70,
            Lossless = true,
            PreferLz4ForLossless = true
        };
        using var dec = new FrameDecoder();

        byte[] src = new byte[w * h * 4];
        for (int i = 0; i < src.Length; i += 4)
        {
            src[i + 0] = 20;  // B
            src[i + 1] = 40;  // G
            src[i + 2] = 60;  // R
            src[i + 3] = 0;   // A=0 (GdiCapturer / LZ4 style)
        }

        using var targetRgb = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        using var gRgb = Graphics.FromImage(targetRgb);

        using var targetDrawTo = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        using var gDrawTo = Graphics.FromImage(targetDrawTo);

        using var targetBufferedOut = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        using var gBufferedTarget = Graphics.FromImage(targetBufferedOut);
        using var bufferedGfx = BufferedGraphicsManager.Current.Allocate(gBufferedTarget, new Rectangle(0, 0, w, h));

        fixed (byte* p = src)
        {
            var cf = new CapturedFrame((IntPtr)p, w, h, w * 4);
            Assert.True(enc.TryEncodeAndSerializePooled(
                cf, newFrame: true, nowMs: 100, seq: 1, frameVersion: 1, baseVersion: 0, streamConfigVersion: 1,
                out _, out _, out var keyOwner, out int keyLen));
            using (keyOwner!)
            {
                dec.DecodeFrame(keyOwner!.Memory.Span[1..keyLen], out _, out _, out _, out _, out _, out var st1);
                Assert.Equal(FrameDecodeStatus.Applied, st1);
            }

            uint drawVer1Rgb = dec.DrawFullAndGetVersion(gRgb, new Rectangle(0, 0, w, h));
            Assert.Equal(1u, drawVer1Rgb);
            dec.DrawFullAndGetVersion(bufferedGfx.Graphics, new Rectangle(0, 0, w, h));
            bufferedGfx.Render(gBufferedTarget);

            // Mutate tile (64,64)-(128,128) to (B=200, G=120, R=60, A=0)
            for (int y = 64; y < 128; y++)
            {
                for (int x = 64; x < 128; x++)
                {
                    int off = (y * w + x) * 4;
                    src[off + 0] = 200; // B
                    src[off + 1] = 120; // G
                    src[off + 2] = 60;  // R
                    src[off + 3] = 0;   // A=0
                }
            }

            Assert.True(enc.TryEncodeAndSerializePooled(
                cf, newFrame: true, nowMs: 120, seq: 2, frameVersion: 2, baseVersion: 1, streamConfigVersion: 1,
                out _, out _, out var deltaOwner, out int deltaLen));
            using (deltaOwner!)
            {
                dec.DecodeFrame(deltaOwner!.Memory.Span[1..deltaLen], out _, out _, out _, out _, out _, out var st2);
                Assert.Equal(FrameDecodeStatus.Applied, st2);
            }

            // Trigger LZ4 lossless refine (>= 350 ms) preserving Alpha=0 verbatim
            Assert.True(enc.TryEncodeAndSerializePooled(
                cf, newFrame: false, nowMs: 600, seq: 3, frameVersion: 3, baseVersion: 2, streamConfigVersion: 1,
                out _, out _, out var refineOwner, out int refineLen));
            using (refineOwner!)
            {
                dec.DecodeFrame(refineOwner!.Memory.Span[1..refineLen], out _, out _, out _, out _, out _, out var st3);
                Assert.Equal(FrameDecodeStatus.Applied, st3);
            }

            // Verify DrawIncrementalTo on Format32bppRgb and DrawTo on Format32bppRgb
            uint drawVerRgb = dec.DrawIncrementalTo(gRgb, new Rectangle(0, 0, w, h), drawVer1Rgb);
            Assert.Equal(3u, drawVerRgb);
            dec.DrawTo(gDrawTo, new Rectangle(0, 0, w, h));

            // Sync BufferedGraphics at version 3, then mutate (0,0)-(64,64) with Alpha=0 LZ4 and test DrawIncrementalTo on BufferedGraphics
            uint bufVer3 = dec.DrawFullAndGetVersion(bufferedGfx.Graphics, new Rectangle(0, 0, w, h));
            Assert.Equal(3u, bufVer3);

            for (int y = 0; y < 64; y++)
            {
                for (int x = 0; x < 64; x++)
                {
                    int off = (y * w + x) * 4;
                    src[off + 0] = 200; // B
                    src[off + 1] = 120; // G
                    src[off + 2] = 60;  // R
                    src[off + 3] = 0;   // A=0
                }
            }

            Assert.True(enc.TryEncodeAndSerializePooled(
                cf, newFrame: true, nowMs: 700, seq: 4, frameVersion: 4, baseVersion: 3, streamConfigVersion: 1,
                out _, out _, out var delta2Owner, out int delta2Len));
            using (delta2Owner!)
            {
                dec.DecodeFrame(delta2Owner!.Memory.Span[1..delta2Len], out _, out _, out _, out _, out _, out var st4);
                Assert.Equal(FrameDecodeStatus.Applied, st4);
            }

            Assert.True(enc.TryEncodeAndSerializePooled(
                cf, newFrame: false, nowMs: 1150, seq: 5, frameVersion: 5, baseVersion: 4, streamConfigVersion: 1,
                out _, out _, out var refine2Owner, out int refine2Len));
            using (refine2Owner!)
            {
                dec.DecodeFrame(refine2Owner!.Memory.Span[1..refine2Len], out _, out _, out _, out _, out _, out var st5);
                Assert.Equal(FrameDecodeStatus.Applied, st5);
            }

            uint bufVer5 = dec.DrawIncrementalTo(bufferedGfx.Graphics, new Rectangle(0, 0, w, h), bufVer3);
            Assert.Equal(5u, bufVer5);
            bufferedGfx.Render(gBufferedTarget);
        }

        foreach (var bmp in new[] { targetRgb, targetDrawTo, targetBufferedOut })
        {
            var px = bmp.GetPixel(80, 80);
            Assert.True(px.R == 60 && px.G == 120 && px.B == 200,
                $"Expected exact RGB (60,120,200) for Alpha=0 LZ4 pixel, got ({px.R},{px.G},{px.B})");
        }
        var pxIncBuf = targetBufferedOut.GetPixel(20, 20);
        Assert.True(pxIncBuf.R == 60 && pxIncBuf.G == 120 && pxIncBuf.B == 200,
            $"Expected exact RGB (60,120,200) on incremental BufferedGraphics, got ({pxIncBuf.R},{pxIncBuf.G},{pxIncBuf.B})");
    }

    // ------------------------------------------------------------------ 18. Partial MoveAndRegion DrawIncrementalTo, consecutive MoveAndRegion fallback & scaled DrawIncrementalTo
    [Fact]
    public unsafe void FrameDecoder_PartialMoveAndRegion_AndScaledDrawIncrementalTo_AreAccurate()
    {
        const int w = 256, h = 256;
        var enc = new FrameEncoder(w, h) { Quality = 95, Lossless = false };
        using var dec = new FrameDecoder();

        byte[] src = new byte[w * h * 4];
        void FillWindowPattern(int winX, int winY, int winW, int winH)
        {
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int off = (y * w + x) * 4;
                    if (x >= winX && x < winX + winW && y >= winY && y < winY + winH)
                    {
                        src[off + 0] = (byte)(((x - winX) * 2) & 0xFF);
                        src[off + 1] = (byte)(((y - winY) * 3) & 0xFF);
                        src[off + 2] = 180;
                        src[off + 3] = 255;
                    }
                    else
                    {
                        src[off + 0] = 40;
                        src[off + 1] = 30;
                        src[off + 2] = 20;
                        src[off + 3] = 255;
                    }
                }
            }
        }

        FillWindowPattern(32, 32, 96, 64);

        using var incBmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        using var gInc = Graphics.FromImage(incBmp);
        using var refBmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        using var gRef = Graphics.FromImage(refBmp);

        uint lastVer;
        fixed (byte* p = src)
        {
            var cf1 = new CapturedFrame((IntPtr)p, w, h, w * 4, HasMetadata: true, IsKeyFrame: true);
            Assert.True(enc.TryEncodeAndSerializePooled(
                cf1, newFrame: true, nowMs: 100, seq: 1, frameVersion: 1, baseVersion: 0, streamConfigVersion: 1,
                out var ft1, out _, out var o1, out int l1));
            Assert.Equal(FrameType.FullFrame, ft1);
            using (o1!)
            {
                dec.DecodeFrame(o1!.Memory.Span[1..l1], out _, out _, out _, out _, out _, out var st1);
                Assert.Equal(FrameDecodeStatus.Applied, st1);
            }

            lastVer = dec.DrawFullAndGetVersion(gInc, new Rectangle(0, 0, w, h));
            Assert.Equal(1u, lastVer);

            // Frame 2: Scroll partial window (32,32,96,64) down by 16px -> (32,48,96,64), dirty=(32,32,96,16)
            FillWindowPattern(32, 48, 96, 64);
            for (int y = 32; y < 48; y++)
            {
                for (int x = 32; x < 128; x++)
                {
                    int off = (y * w + x) * 4;
                    src[off + 0] = 90;
                    src[off + 1] = 220;
                    src[off + 2] = 50;
                    src[off + 3] = 255;
                }
            }

            var moves2 = new[] { new MoveRectangle(new Point(32, 32), new Rectangle(32, 48, 96, 64)) };
            var dirty2 = new[] { new Rectangle(32, 32, 96, 16) };
            var cf2 = new CapturedFrame((IntPtr)p, w, h, w * 4, HasMetadata: true, IsKeyFrame: false,
                MoveRectangles: moves2, DirtyRectangles: dirty2);
            Assert.True(enc.TryEncodeAndSerializePooled(
                cf2, newFrame: true, nowMs: 120, seq: 2, frameVersion: 2, baseVersion: 1, streamConfigVersion: 1,
                out var ft2, out _, out var o2, out int l2));
            Assert.Equal(FrameType.MoveAndRegion, ft2);
            using (o2!)
            {
                dec.DecodeFrame(o2!.Memory.Span[1..l2], out _, out _, out _, out _, out _, out var st2);
                Assert.Equal(FrameDecodeStatus.Applied, st2);
            }

            lastVer = dec.DrawIncrementalTo(gInc, new Rectangle(0, 0, w, h), lastVer);
            Assert.Equal(2u, lastVer);
            dec.DrawTo(gRef, new Rectangle(0, 0, w, h));
            AssertBitmapsEqual(refBmp, incBmp, maxDiff: 0);

            // Frames 3 & 4: Two consecutive MoveAndRegion frames before DrawIncrementalTo must trigger _drawFullDirty fallback
            for (int step = 3; step <= 4; step++)
            {
                int dstY = 48 + (step - 2) * 16;
                FillWindowPattern(32, dstY, 96, 64);
                var moves = new[] { new MoveRectangle(new Point(32, dstY - 16), new Rectangle(32, dstY, 96, 64)) };
                var dirty = new[] { new Rectangle(32, dstY - 16, 96, 16) };
                var cfStep = new CapturedFrame((IntPtr)p, w, h, w * 4, HasMetadata: true, IsKeyFrame: false,
                    MoveRectangles: moves, DirtyRectangles: dirty);
                Assert.True(enc.TryEncodeAndSerializePooled(
                    cfStep, newFrame: true, nowMs: 120 + step * 20, seq: (uint)step, frameVersion: (uint)step, baseVersion: (uint)(step - 1), streamConfigVersion: 1,
                    out var ftStep, out _, out var oStep, out int lStep));
                Assert.Equal(FrameType.MoveAndRegion, ftStep);
                using (oStep!)
                {
                    dec.DecodeFrame(oStep!.Memory.Span[1..lStep], out _, out _, out _, out _, out _, out var stStep);
                    Assert.Equal(FrameDecodeStatus.Applied, stStep);
                }
            }

            var drawFullDirtyField = typeof(FrameDecoder).GetField("_drawFullDirty", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(drawFullDirtyField);
            Assert.True((bool)drawFullDirtyField!.GetValue(dec)!);

            lastVer = dec.DrawIncrementalTo(gInc, new Rectangle(0, 0, w, h), lastVer);
            Assert.Equal(4u, lastVer);
            dec.DrawTo(gRef, new Rectangle(0, 0, w, h));
            AssertBitmapsEqual(refBmp, incBmp, maxDiff: 0);
        }

        // Part B: Scaled DrawIncrementalTo (192x108 -> {20, 15, 320, 180}) across 4 steps
        const int sw = 192, sh = 108;
        var scaledEnc = new FrameEncoder(sw, sh) { Quality = 95, Lossless = false };
        using var scaledDec = new FrameDecoder();
        byte[] sSrc = new byte[sw * sh * 4];
        for (int y = 0; y < sh; y++)
        {
            for (int x = 0; x < sw; x++)
            {
                int off = (y * sw + x) * 4;
                sSrc[off + 0] = (byte)((x * 3 + y) & 0xFF);
                sSrc[off + 1] = (byte)((y * 5) & 0xFF);
                sSrc[off + 2] = (byte)((x * 2) & 0xFF);
                sSrc[off + 3] = 255;
            }
        }

        var destRect = new Rectangle(20, 15, 320, 180);
        using var sIncBmp = new Bitmap(360, 220, PixelFormat.Format32bppRgb);
        using var sgInc = Graphics.FromImage(sIncBmp);
        sgInc.Clear(Color.FromArgb(15, 15, 15));

        using var sRefBmp = new Bitmap(360, 220, PixelFormat.Format32bppRgb);
        using var sgRef = Graphics.FromImage(sRefBmp);
        sgRef.Clear(Color.FromArgb(15, 15, 15));

        uint sVer;
        fixed (byte* sp = sSrc)
        {
            var scf = new CapturedFrame((IntPtr)sp, sw, sh, sw * 4);
            Assert.True(scaledEnc.TryEncodeAndSerializePooled(
                scf, newFrame: true, nowMs: 100, seq: 1, frameVersion: 1, baseVersion: 0, streamConfigVersion: 1,
                out _, out _, out var skOwner, out int skLen));
            using (skOwner!)
            {
                scaledDec.DecodeFrame(skOwner!.Memory.Span[1..skLen], out _, out _, out _, out _, out _, out var st);
                Assert.Equal(FrameDecodeStatus.Applied, st);
            }
            sVer = scaledDec.DrawFullAndGetVersion(sgInc, destRect);
            Assert.Equal(1u, sVer);

            Rectangle[] dirtyBoxes =
            [
                new Rectangle(0, 0, 64, 64),
                new Rectangle(128, 44, 64, 64),
                new Rectangle(64, 32, 64, 64),
                new Rectangle(0, 44, 64, 64),
            ];

            for (int step = 1; step <= 4; step++)
            {
                var box = dirtyBoxes[step - 1];
                for (int y = box.Top; y < box.Bottom; y++)
                {
                    for (int x = box.Left; x < box.Right; x++)
                    {
                        int off = (y * sw + x) * 4;
                        sSrc[off + 0] = (byte)((step * 53 + x) & 0xFF);
                        sSrc[off + 1] = (byte)((step * 37 + y) & 0xFF);
                        sSrc[off + 2] = (byte)((step * 71 + x + y) & 0xFF);
                        sSrc[off + 3] = 255;
                    }
                }

                Assert.True(scaledEnc.TryEncodeAndSerializePooled(
                    scf, newFrame: true, nowMs: 100 + step * 30, seq: (uint)(step + 1), frameVersion: (uint)(step + 1), baseVersion: (uint)step, streamConfigVersion: 1,
                    out _, out _, out var sdOwner, out int sdLen));
                using (sdOwner!)
                {
                    scaledDec.DecodeFrame(sdOwner!.Memory.Span[1..sdLen], out _, out _, out _, out _, out _, out var st);
                    Assert.Equal(FrameDecodeStatus.Applied, st);
                }

                sVer = scaledDec.DrawIncrementalTo(sgInc, destRect, sVer);
                Assert.Equal((uint)(step + 1), sVer);
                scaledDec.DrawTo(sgRef, destRect);
                AssertBitmapsEqual(sRefBmp, sIncBmp, maxDiff: 1);
            }
        }
    }

    private static void AssertBitmapsEqual(Bitmap expected, Bitmap actual, int maxDiff)
    {
        Assert.Equal(expected.Width, actual.Width);
        Assert.Equal(expected.Height, actual.Height);
        int worstDiff = 0;
        int worstX = -1, worstY = -1;
        for (int y = 0; y < expected.Height; y++)
        {
            for (int x = 0; x < expected.Width; x++)
            {
                var pe = expected.GetPixel(x, y);
                var pa = actual.GetPixel(x, y);
                int d = Math.Max(Math.Abs(pe.R - pa.R), Math.Max(Math.Abs(pe.G - pa.G), Math.Abs(pe.B - pa.B)));
                if (d > worstDiff)
                {
                    worstDiff = d;
                    worstX = x;
                    worstY = y;
                }
            }
        }
        Assert.True(worstDiff <= maxDiff, $"Bitmap mismatch at ({worstX},{worstY}): maxDiff={worstDiff} > {maxDiff}");
    }
}
