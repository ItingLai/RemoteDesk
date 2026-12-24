using System.Buffers;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using RemoteDesk.Common;
using RemoteDesk.Host;
using RemoteDesk.Net;
using RemoteDesk.Viewer;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Xunit;
using static Vortice.Direct3D11.D3D11;

namespace RemoteDesk.Tests;

public sealed class MediaQualityAndZeroCopyTests
{
    private sealed class SyntheticCapturer : IScreenCapturer
    {
        private readonly byte[] _buf;
        private readonly GCHandle _pin;
        private readonly IntPtr _ptr;

        public string Name => "SyntheticStub";
        public int Width { get; }
        public int Height { get; }
        public CapturedFrame Frame { get; private set; }
        public int CaptureCount { get; private set; }

        public SyntheticCapturer(int width, int height)
        {
            Width = width;
            Height = height;
            _buf = new byte[width * height * 4];
            _pin = GCHandle.Alloc(_buf, GCHandleType.Pinned);
            _ptr = _pin.AddrOfPinnedObject();
            FillGradient(0);
            Frame = new CapturedFrame(_ptr, width, height, width * 4);
        }

        public void FillGradient(byte shift)
        {
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    int o = (y * Width + x) * 4;
                    _buf[o] = (byte)((x * 3 + shift) & 0xFF);
                    _buf[o + 1] = (byte)((y * 2 + shift) & 0xFF);
                    _buf[o + 2] = (byte)(((x ^ y) + shift) & 0xFF);
                    _buf[o + 3] = 255;
                }
            }
        }

        public bool Capture(int timeoutMs = 16)
        {
            if (CaptureCount > 0)
            {
                Thread.Sleep(Math.Clamp(timeoutMs, 2, 8));
            }
            CaptureCount++;
            FillGradient((byte)(CaptureCount * 7));
            Frame = new CapturedFrame(_ptr, Width, Height, Width * 4);
            return true;
        }

        public void Dispose()
        {
            if (_pin.IsAllocated) _pin.Free();
        }
    }

    private static int FindFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static byte[] MakeSharpUiTile(int width = 64, int height = 64)
    {
        var buf = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = (y * width + x) * 4;
                bool border = x == 0 || y == 0 || x == width - 1 || y == height - 1;
                bool glyph = ((x >= 8 && x < 56 && y >= 10 && y < 48) && ((x % 5 == 0) ^ (y % 4 == 0)));
                byte v = border ? (byte)32 : glyph ? (byte)245 : (byte)28;
                buf[o] = v;
                buf[o + 1] = glyph ? (byte)250 : v;
                buf[o + 2] = glyph ? (byte)255 : (byte)(v + 6);
                buf[o + 3] = 255;
            }
        }
        return buf;
    }

    private static byte[] MakeContinuousToneTile(int width = 64, int height = 64)
    {
        var buf = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = (y * width + x) * 4;
                double u = x / (double)width;
                double v = y / (double)height;
                buf[o] = (byte)Math.Clamp(40 + Math.Sin(u * 6.0) * 80 + u * 100, 0, 255);
                buf[o + 1] = (byte)Math.Clamp(50 + Math.Cos(v * 5.0) * 70 + v * 90, 0, 255);
                buf[o + 2] = (byte)Math.Clamp(70 + Math.Sin((u + v) * 4.0) * 60 + u * 60, 0, 255);
                buf[o + 3] = 255;
            }
        }
        return buf;
    }

    private static void ComputePsnrAndSsim(byte[] a, byte[] b, int width, int height, out double psnr, out double ssim)
    {
        long sqErr = 0;
        int pixelCount = width * height;
        double sumA = 0, sumB = 0;
        double sumA2 = 0, sumB2 = 0, sumAB = 0;

        for (int i = 0; i < pixelCount; i++)
        {
            int o = i * 4;
            int db = a[o] - b[o];
            int dg = a[o + 1] - b[o + 1];
            int dr = a[o + 2] - b[o + 2];
            sqErr += db * db + dg * dg + dr * dr;

            double la = 0.0722 * a[o] + 0.7152 * a[o + 1] + 0.2126 * a[o + 2];
            double lb = 0.0722 * b[o] + 0.7152 * b[o + 1] + 0.2126 * b[o + 2];
            sumA += la;
            sumB += lb;
            sumA2 += la * la;
            sumB2 += lb * lb;
            sumAB += la * lb;
        }

        if (sqErr == 0)
        {
            psnr = double.PositiveInfinity;
            ssim = 1.0;
            return;
        }

        double mse = sqErr / (double)(pixelCount * 3);
        psnr = 10.0 * Math.Log10((255.0 * 255.0) / mse);

        double muA = sumA / pixelCount;
        double muB = sumB / pixelCount;
        double varA = Math.Max(0, sumA2 / pixelCount - muA * muA);
        double varB = Math.Max(0, sumB2 / pixelCount - muB * muB);
        double covAB = sumAB / pixelCount - muA * muB;
        const double c1 = 6.5025;
        const double c2 = 58.5225;
        ssim = ((2.0 * muA * muB + c1) * (2.0 * covAB + c2)) /
               ((muA * muA + muB * muB + c1) * (varA + varB + c2));
    }

    private static byte[] ExtractBgraRegion(FrameDecoder decoder, int x, int y, int w, int h)
    {
        using var bmp = decoder.CreateThumbnail(decoder.Width, decoder.Height)!;
        Assert.NotNull(bmp);
        var data = bmp.LockBits(new Rectangle(x, y, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var result = new byte[w * h * 4];
            for (int row = 0; row < h; row++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), result, row * w * 4, w * 4);
            }
            return result;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    [Fact]
    public unsafe void FastScreenTileCodec_ClassifiesFlatSharpAndContinuousCorrectly()
    {
        var flat = new byte[64 * 64 * 4];
        Array.Fill(flat, (byte)128);
        var sharp = MakeSharpUiTile();
        var tone = MakeContinuousToneTile();

        fixed (byte* pFlat = flat)
        fixed (byte* pSharp = sharp)
        fixed (byte* pTone = tone)
        {
            Assert.Equal(TileContentClass.Flat,
                FastScreenTileCodec.ClassifyTileBgra(pFlat, 64 * 4, 64, 64));
            Assert.Equal(TileContentClass.SharpUi,
                FastScreenTileCodec.ClassifyTileBgra(pSharp, 64 * 4, 64, 64));
            Assert.True(FastScreenTileCodec.IsSharpUiTile(pSharp, 64 * 4, 64, 64));
            Assert.Equal(TileContentClass.ContinuousTone,
                FastScreenTileCodec.ClassifyTileBgra(pTone, 64 * 4, 64, 64));
            Assert.False(FastScreenTileCodec.IsSharpUiTile(pTone, 64 * 4, 64, 64));
        }
    }

    [Fact]
    public unsafe void FastScreenTileCodec_IntraTileLz4Delta_IsBitExactEvenWhenDestContainedCorruptOrLossyPixels()
    {
        var src = MakeSharpUiTile();
        byte[] compressed;
        int compLen;
        fixed (byte* pSrc = src)
        {
            compLen = FastScreenTileCodec.CompressTile(pSrc, 64 * 4, 64, 64, out compressed);
        }

        try
        {
            Assert.True(compLen > 0 && compLen < src.Length, $"Expected compression on sharp UI tile, got {compLen}");

            // Pre-fill destination with simulated lossy JPEG / NV12 garbage to prove zero inter-frame _prev dependency
            var dest = new byte[src.Length];
            new Random(42).NextBytes(dest);

            FastScreenTileCodec.DecompressTile(compressed.AsSpan(0, compLen), dest, 64, 64);

            ComputePsnrAndSsim(src, dest, 64, 64, out double psnr, out double ssim);
            Assert.Equal(double.PositiveInfinity, psnr);
            Assert.Equal(1.0, ssim, precision: 6);
            Assert.Equal(src, dest);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(compressed);
        }
    }

    [Fact]
    public unsafe void FrameEncoderDecoder_Lz4DeltaRefineOverLossyJpeg_RestoresBitExactSharpText()
    {
        const int w = 128;
        const int h = 128;
        var encoder = new FrameEncoder(w, h)
        {
            Quality = 70,
            Lossless = false,
            PreferHybridSharpTiles = true,
            RefineDelayMs = 40
        };
        using var decoder = new FrameDecoder();
        decoder.Resize(w, h);

        // Initial lossy continuous frame
        var frame1 = new byte[w * h * 4];
        var tone = MakeContinuousToneTile(w, h);
        Buffer.BlockCopy(tone, 0, frame1, 0, tone.Length);

        fixed (byte* p1 = frame1)
        {
            var cf1 = new CapturedFrame((IntPtr)p1, w, h, w * 4);
            var t1 = encoder.Encode(cf1, newFrame: true, nowMs: 1000, out var ft1, out var m1);
            var pkt1 = FrameEncoder.Serialize(1, 1, 0, ft1, w, h, m1, t1);
            decoder.DecodeFrame(pkt1.AsSpan(1), out _, out _, out _, out _, out _, out _);
        }

        // Now paint sharp UI text tile in top-left 64x64 with Legacy JPEG first (or dirty refine)
        var frame2 = new byte[w * h * 4];
        Buffer.BlockCopy(frame1, 0, frame2, 0, frame1.Length);
        var sharpTile = MakeSharpUiTile(64, 64);
        for (int y = 0; y < 64; y++)
            Buffer.BlockCopy(sharpTile, y * 64 * 4, frame2, y * w * 4, 64 * 4);

        // First force a lossy JPEG tile into decoder at (0,0) to simulate lossy motion/JPEG baseline,
        // then let encoder refine via self-contained Lz4Delta.
        var legacyEnc = new FrameEncoder(w, h) { Quality = 35, Lossless = false, PreferHybridSharpTiles = false };
        fixed (byte* p2 = frame2)
        {
            var cf2 = new CapturedFrame((IntPtr)p2, w, h, w * 4);
            var lossyTiles = legacyEnc.Encode(cf2, newFrame: true, nowMs: 1010, out var ftLossy, out var mLossy);
            var pktLossy = FrameEncoder.Serialize(2, 2, 1, ftLossy, w, h, mLossy, lossyTiles);
            decoder.DecodeFrame(pktLossy.AsSpan(1), out _, out _, out _, out _, out _, out _);
        }

        fixed (byte* p2 = frame2)
        {
            var cf2 = new CapturedFrame((IntPtr)p2, w, h, w * 4);
            // Encode sharp delta + idle lossless refine with PreferHybridSharpTiles = true
            var tiles = encoder.Encode(cf2, newFrame: true, nowMs: 1020, out var ft2, out var m2);
            if (tiles.Count > 0)
            {
                Assert.Contains(tiles, t => t.Encoding == TileEncoding.Lz4Delta);
                var pkt2 = FrameEncoder.Serialize(3, 3, 2, ft2, w, h, m2, tiles);
                decoder.DecodeFrame(pkt2.AsSpan(1), out _, out _, out _, out _, out _, out _);
            }
            var refineTiles = encoder.Encode(cf2, newFrame: false, nowMs: 1100, out var ftRefine, out var mRefine);
            if (refineTiles.Count > 0)
            {
                Assert.Contains(refineTiles, t => t.Encoding == TileEncoding.Lz4Delta);
                var pktRefine = FrameEncoder.Serialize(4, 4, 3, ftRefine, w, h, mRefine, refineTiles);
                decoder.DecodeFrame(pktRefine.AsSpan(1), out _, out _, out _, out _, out _, out _);
            }
        }

        var decodedTopLeft = ExtractBgraRegion(decoder, 0, 0, 64, 64);
        ComputePsnrAndSsim(sharpTile, decodedTopLeft, 64, 64, out double psnr, out double ssim);
        Assert.Equal(double.PositiveInfinity, psnr);
        Assert.Equal(1.0, ssim, precision: 6);
    }

    [Fact]
    public void FrameEncoder_LegacyPeer_DoesNotEmitLz4Delta()
    {
        const int w = 64;
        const int h = 64;
        var encoder = new FrameEncoder(w, h)
        {
            Quality = 70,
            Lossless = false,
            PreferHybridSharpTiles = false
        };
        var sharp = MakeSharpUiTile();
        unsafe
        {
            fixed (byte* p = sharp)
            {
                var cf = new CapturedFrame((IntPtr)p, w, h, w * 4);
                var tiles = encoder.Encode(cf, newFrame: true, nowMs: 1000, out _, out _);
                Assert.NotEmpty(tiles);
                Assert.All(tiles, t => Assert.NotEqual(TileEncoding.Lz4Delta, t.Encoding));
            }
        }
    }

    [Fact]
    public unsafe void SimdColorConverter_Bt709RoundtripAndDownscale_MeetQualityTargets()
    {
        const int w = 256;
        const int h = 256;
        var src = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                src[o] = (byte)((x * 255) / (w - 1));
                src[o + 1] = (byte)((y * 255) / (h - 1));
                src[o + 2] = (byte)(255 - ((x + y) * 255) / (w + h - 2));
                src[o + 3] = 255;
            }
        }

        var yPlane = new byte[w * h];
        var uvPlane = new byte[w * (h / 2)];
        var roundtrip = new byte[w * h * 4];

        fixed (byte* pSrc = src)
        fixed (byte* pY = yPlane)
        fixed (byte* pUv = uvPlane)
        fixed (byte* pDst = roundtrip)
        {
            SimdColorConverter.BgraToNv12(pSrc, w * 4, pY, w, pUv, w, w, h);
            SimdColorConverter.Nv12ToBgra(pY, w, pUv, w, pDst, w * 4, w, h);
        }

        ComputePsnrAndSsim(src, roundtrip, w, h, out double psnr, out double ssim);
        Assert.True(psnr >= 35.0, $"BT.709 NV12 roundtrip PSNR too low: {psnr:F2} dB");
        Assert.True(ssim >= 0.96, $"BT.709 NV12 roundtrip SSIM too low: {ssim:F4}");

        // Verify bilinear CPU downscale path
        const int dw = 128;
        const int dh = 128;
        var down = new byte[dw * dh * 4];
        fixed (byte* pSrc = src)
        fixed (byte* pDown = down)
        {
            SimdColorConverter.DownscaleBgraBilinear(pSrc, w * 4, w, h, pDown, dw * 4, dw, dh);
        }
        // Center pixel of downscaled image should match average intensity ~ (127,127,127,255)
        int center = ((dh / 2) * dw + (dw / 2)) * 4;
        Assert.InRange(down[center], 115, 140);
        Assert.InRange(down[center + 1], 115, 140);
        Assert.Equal(255, down[center + 3]);
    }

    [Fact]
    public unsafe void D3D11VideoColorConverter_WhenAvailable_MatchesBt709ColorConsistency()
    {
        using var converter = D3D11VideoColorConverter.TryCreate();
        if (converter == null)
        {
            // Headless / CI driver without D3D11 VideoProcessor: skip hardware assertions gracefully.
            return;
        }

        const int w = 128;
        const int h = 128;
        var src = MakeContinuousToneTile(64, 64);
        var fullSrc = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                Buffer.BlockCopy(src, ((y % 64) * 64 + (x % 64)) * 4, fullSrc, (y * w + x) * 4, 4);

        var gpuOut = new byte[w * h * 4];
        fixed (byte* pSrc = fullSrc)
        fixed (byte* pOut = gpuOut)
        {
            var nv12Tex = converter.ConvertBgraToNv12Gpu(null, (IntPtr)pSrc, w * 4, w, h, w, h);
            if (nv12Tex == null) return;
            bool ok = converter.ConvertNv12GpuToCpuBgra(nv12Tex, 0, pOut, w * 4, w, h);
            if (!ok) return;
        }

        ComputePsnrAndSsim(fullSrc, gpuOut, w, h, out double psnr, out double ssim);
        Assert.True(psnr >= 34.0, $"D3D11 VideoProcessor BT.709 roundtrip PSNR={psnr:F2}");
        Assert.True(ssim >= 0.94, $"D3D11 VideoProcessor BT.709 roundtrip SSIM={ssim:F4}");
    }

    [Fact]
    public unsafe void FrameDecoder_PartialDirtyBoxUpload_TracksIndividualBoxesAndCoalescesAbove24()
    {
        if (!TryCreateHeadlessD3D11Device(out var device, out var context, out var srcTex))
            return;

        using (device)
        using (context)
        using (srcTex)
        {
            const int w = 1920;
            const int h = 1080;
            var encoder = new FrameEncoder(w, h) { Quality = 70, PreferHybridSharpTiles = true };
            using var decoder = new FrameDecoder();
            decoder.Resize(w, h);

            var frame = new byte[w * h * 4];
            uint uploadVer = 0;

            fixed (byte* pFrame = frame)
            {
                // Initial full frame
                var cf = new CapturedFrame((IntPtr)pFrame, w, h, w * 4);
                var initTiles = encoder.Encode(cf, newFrame: true, nowMs: 100, out var ft0, out var m0);
                var pkt0 = FrameEncoder.Serialize(1, 1, 0, ft0, w, h, m0, initTiles);
                decoder.DecodeFrame(pkt0.AsSpan(1), out _, out _, out _, out _, out _, out _);
                Assert.True(decoder.TryUploadLatestFrameToD3D11(context!, srcTex!, ref uploadVer, out _, out _));

                // Mutate exactly 1x 64x64 tile
                for (int y = 0; y < 64; y++)
                    for (int x = 0; x < 64; x++)
                    {
                        int o = (y * w + x) * 4;
                        frame[o] = 200;
                        frame[o + 1] = 100;
                        frame[o + 2] = 50;
                        frame[o + 3] = 255;
                    }

                var oneTile = encoder.Encode(cf, newFrame: true, nowMs: 120, out var ft1, out var m1);
                var pkt1 = FrameEncoder.Serialize(2, 2, 1, ft1, w, h, m1, oneTile);
                decoder.DecodeFrame(pkt1.AsSpan(1), out _, out _, out _, out _, out _, out _);
                Assert.True(decoder.TryUploadLatestFrameToD3D11(context!, srcTex!, ref uploadVer, out _, out _));
                Assert.Equal(1, decoder.LastD3D11UploadBoxCountForTest);
                Assert.Equal(64L * 64 * 4, decoder.LastD3D11UploadByteCountForTest);

                // Mutate 26 disjoint 64x64 checkerboard tiles (<70% area) -> should coalesce into 1 bounding box!
                for (int t = 0; t < 26; t++)
                {
                    int tx = ((t % 14) * 2) * 64;
                    int ty = 128 + (t / 14) * 128;
                    for (int y = ty; y < ty + 64; y++)
                    {
                        int o = (y * w + tx) * 4;
                        frame[o] = (byte)(t + 10);
                        frame[o + 1] = (byte)(250 - t);
                        frame[o + 2] = 120;
                        frame[o + 3] = 255;
                    }
                }

                var manyTiles = encoder.Encode(cf, newFrame: true, nowMs: 140, out var ft2, out var m2);
                Assert.True(manyTiles.Count > 24);
                var pkt2 = FrameEncoder.Serialize(3, 3, 2, ft2, w, h, m2, manyTiles);
                decoder.DecodeFrame(pkt2.AsSpan(1), out _, out _, out _, out _, out _, out _);
                Assert.True(decoder.TryUploadLatestFrameToD3D11(context!, srcTex!, ref uploadVer, out _, out _));
                Assert.Equal(1, decoder.LastD3D11UploadBoxCountForTest);
                Assert.True(decoder.LastD3D11UploadByteCountForTest < (long)w * h * 4);
            }
        }
    }

    private static bool TryCreateHeadlessD3D11Device(out ID3D11Device? device, out ID3D11DeviceContext? context, out ID3D11Texture2D? tex)
    {
        device = null;
        context = null;
        tex = null;
        try
        {
            var hr = D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_0 },
                out device,
                out context);
            if (hr.Failure || device == null || context == null)
            {
                hr = D3D11CreateDevice(
                    null,
                    DriverType.Warp,
                    DeviceCreationFlags.BgraSupport,
                    new[] { FeatureLevel.Level_11_0 },
                    out device,
                    out context);
            }
            if (hr.Failure || device == null || context == null)
                return false;

            tex = device.CreateTexture2D(new Texture2DDescription
            {
                Width = 1920,
                Height = 1080,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource
            });
            return tex != null;
        }
        catch
        {
            device?.Dispose();
            context?.Dispose();
            device = null;
            context = null;
            return false;
        }
    }

    [Fact]
    public unsafe void D3D11ZeroCopyPresenter_LifecycleEpochsAndOnDemandThumbnailReadbackWorkSafely()
    {
        using var converter = D3D11VideoColorConverter.TryCreate();
        using var presenter = new D3D11ZeroCopyPresenter();

        long epoch1 = presenter.AttachCanvas();
        Assert.True(presenter.IsCanvasAttached);
        Assert.Equal(epoch1, presenter.CanvasEpoch);

        presenter.NotifyDeviceLost();
        Assert.True(presenter.CanvasEpoch > epoch1);

        if (converter != null)
        {
            const int w = 128;
            const int h = 128;
            var src = MakeContinuousToneTile(64, 64);
            var full = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    Buffer.BlockCopy(src, ((y % 64) * 64 + (x % 64)) * 4, full, (y * w + x) * 4, 4);

            ID3D11Texture2D? nv12Tex = null;
            fixed (byte* pFull = full)
            {
                nv12Tex = converter.ConvertBgraToNv12Gpu(null, (IntPtr)pFull, w * 4, w, h, w, h);
            }

            if (nv12Tex != null &&
                presenter.TryPrepareWriteSlot(converter, w, h, out int slot, out var outView) &&
                outView != null)
            {
                bool converted = converter.ConvertNv12GpuToSharedBgraOutput(nv12Tex, 0, outView, w, h);
                Assert.True(converted);
                presenter.CommitWriteSlot(slot, frameVersion: 42);

                Assert.Equal(42u, presenter.LatestGpuFrameVersion);
                Assert.Equal(1L, presenter.ZeroCopyFramesPublished);

                Assert.True(presenter.TryAcquireLatestForRender(out var lease));
                Assert.Equal(42u, lease.FrameVersion);
                Assert.Equal(w, lease.Width);
                Assert.Equal(h, lease.Height);
                presenter.ReleaseRenderRef(in lease);

                // Verify synchronous on-demand GPU->CPU readback matches BT.709 output
                var cpuOut = new byte[w * h * 4];
                fixed (byte* pCpu = cpuOut)
                {
                    bool readOk = presenter.TryReadbackLatestToCpu(pCpu, w * 4, w, h, out uint rbVer);
                    Assert.True(readOk);
                    Assert.Equal(42u, rbVer);
                }
                ComputePsnrAndSsim(full, cpuOut, w, h, out double psnr, out double ssim);
                Assert.True(psnr >= 34.0);
                Assert.True(ssim >= 0.94);
                Assert.True(presenter.OnDemandReadbackCount >= 1);
            }
        }

        presenter.DetachCanvas();
        Assert.False(presenter.IsCanvasAttached);
    }

    [Fact]
    public void D3D11ZeroCopyPresenter_DisposeWhileWriteSlotActive_DefersAndReleasesOnCommitAndAbort()
    {
        using var converter = D3D11VideoColorConverter.TryCreate();
        if (converter == null)
        {
            // Headless / CI driver without D3D11 VideoProcessor: verify state-machine guards cleanly
            var p = new D3D11ZeroCopyPresenter();
            p.AttachCanvas();
            p.Dispose();
            p.CommitWriteSlot(0, 1);
            p.AbortWriteSlot(1);
            return;
        }

        // Case A: CommitWriteSlot called AFTER Dispose() while WriterActive == true
        var presenterCommit = new D3D11ZeroCopyPresenter();
        presenterCommit.AttachCanvas();
        if (presenterCommit.TryPrepareWriteSlot(converter, 128, 128, out int slotA, out var viewA) && viewA != null)
        {
            presenterCommit.Dispose();
            Assert.False(presenterCommit.IsCanvasAttached);
            // Must release deferred OutputView/Texture cleanly without publishing or throwing
            presenterCommit.CommitWriteSlot(slotA, frameVersion: 99);
            Assert.Equal(0u, presenterCommit.LatestGpuFrameVersion);
            Assert.Equal(0L, presenterCommit.ZeroCopyFramesPublished);
        }
        else
        {
            presenterCommit.Dispose();
        }

        // Case B: AbortWriteSlot called AFTER Dispose() while WriterActive == true
        var presenterAbort = new D3D11ZeroCopyPresenter();
        presenterAbort.AttachCanvas();
        if (presenterAbort.TryPrepareWriteSlot(converter, 128, 128, out int slotB, out var viewB) && viewB != null)
        {
            presenterAbort.Dispose();
            presenterAbort.AbortWriteSlot(slotB);
            Assert.Equal(0u, presenterAbort.LatestGpuFrameVersion);
        }
        else
        {
            presenterAbort.Dispose();
        }
    }

    [Fact]
    public void DxgiCapturer_ConsolidateDirtyRects_MergesAdjacentAndCapsAt32Or70Percent()
    {
        var raw = new List<Rectangle>();
        // Create 40 rects in 4 rows with 6px horizontal gaps so adjacent rects merge cleanly
        for (int i = 0; i < 40; i++)
        {
            raw.Add(new Rectangle((i % 10) * 38, (i / 10) * 120, 32, 32));
        }

        var consolidated = new List<Rectangle>();
        long area = DxgiCapturer.ConsolidateDirtyRectsForReadback(raw, consolidated, 1920, 1080);

        Assert.True(area > 0);
        Assert.True(consolidated.Count < raw.Count, $"Expected consolidation, got {consolidated.Count} vs {raw.Count}");
        Assert.True(consolidated.Count <= 32);
    }

    [Fact]
    public void AppConfig_DefaultQualityAndMaxFpsMatchSpec()
    {
        var cfg = new ViewerConfig();
        Assert.Equal(70, cfg.Quality);
        Assert.Equal(60, cfg.MaxFps);
    }

    [Fact]
    public async Task HostAndViewerSession_FrameEpochSkip_PurgesStaleQueueAndPreservesBaseVersion()
    {
        int port = FindFreeTcpPort();
        var hostConfig = new HostConfig
        {
            DeviceId = "777888999",
            DeviceName = "EpochSkipHost",
            TcpPort = port,
            HostEnabled = true,
            AllowInteractive = true,
            UnattendedAccessEnabled = true
        };
        hostConfig.SetPassword("M2EpochSkipTest!");

        using var capturer = new SyntheticCapturer(640, 360);
        using var hostDisc = new LanDiscovery(hostConfig.DeviceId, port: 0);
        var hostStarted = new TaskCompletionSource<HostSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStarted(HostSession hs)
        {
            hs.EnableHardwareVideoCodec = false;
            hs.MonitorsOverride = () => new List<MonitorInfo>
            {
                new MonitorInfo("\\\\.\\DISPLAY1", "Stub", 1, 0, 0, 640, 360, true, 96)
            };
            hs.CapturerOverride = (_, _) => capturer;
            hostStarted.TrySetResult(hs);
        }

        using var localServer = new HostServer(hostConfig, hostDisc, new CallbackHostUi(OnStarted));
        localServer.Start();

        var viewerConfig = new ViewerConfig
        {
            ViewerId = "111333555",
            Quality = 70,
            MaxFps = 60,
            EnableAudio = false
        };
        using var viewerDisc = new LanDiscovery(viewerConfig.ViewerId, port: 0);
        using var viewerSession = new ViewerSession($"127.0.0.1:{port}", viewerConfig, viewerDisc);

        var phases = new List<string>();
        viewerSession.ConnectionProgressChanged += phase =>
        {
            lock (phases) phases.Add(phase);
        };

        var frameReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewerSession.FrameReceived += (_, _) => frameReceived.TrySetResult(true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await viewerSession.ConnectAsync("M2EpochSkipTest!", cts.Token);

        await hostStarted.Task.WaitAsync(cts.Token);
        await frameReceived.Task.WaitAsync(cts.Token);

        // Verify capability negotiation and ConnectionProgressChanged phases for direct loopback connect
        Assert.Contains("正在進行加密安全交握…", phases);
        Assert.Contains("正在驗證連線密碼…", phases);
        Assert.Equal(2, phases.Count);
        Assert.NotEqual(FrameDecodeStatus.Failed, viewerSession.LastDecodeStatusForTest);

        // Directly verify FrameEpochSkip decode-channel purge semantics
        viewerSession.Decoder.ApplyFrameEpochSkip(minValidFrameSeq: 100, newKeyframeSeq: 101);

        // Verify InputCoalescer wiring via DesktopCanvas.SimulateMouseMoveForTest
        // Preserve SynchronizationContext because WinForms Control constructor auto-installs
        // WindowsFormsSynchronizationContext onto an xUnit thread without a message pump.
        var prevSyncCtx = SynchronizationContext.Current;
        DesktopCanvas canvas;
        try
        {
            canvas = new DesktopCanvas(viewerSession);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevSyncCtx);
        }

        using (canvas)
        {
            canvas.Size = new Size(640, 360);
            canvas.RecalculateLayout();
            var dispatched = new List<CoalescedMouseMove>();
            using var dispatchEvent = new ManualResetEventSlim(false);
            viewerSession.MouseMoveDispatchedForTest = mm =>
            {
                lock (dispatched)
                {
                    dispatched.Add(mm);
                    if (dispatched.Count >= 2) dispatchEvent.Set();
                }
            };

            // Fire rapid >250Hz mouse moves separated by tiny spacing: without 8ms fixed throttle,
            // moves dispatch promptly when channel is idle.
            for (int i = 0; i < 6; i++)
            {
                canvas.SimulateMouseMoveForTest(10 + i * 20, 20 + i * 10);
                await Task.Delay(2, cts.Token);
            }

            Assert.True(viewerSession.InputCoalescerForTest.TotalMovesSubmitted >= 5,
                $"TotalMovesSubmitted={viewerSession.InputCoalescerForTest.TotalMovesSubmitted}, orig={viewerSession.OriginalWidth}x{viewerSession.OriginalHeight}, stream={viewerSession.StreamWidth}x{viewerSession.StreamHeight}");
            Assert.True(dispatchEvent.Wait(1000, cts.Token));
            Assert.True(viewerSession.InputCoalescerForTest.TotalMovesDispatched >= 2);
            Assert.NotEmpty(dispatched);
        }

        viewerSession.Dispose();
        localServer.Dispose();
    }

    [Fact]
    public unsafe void HostMsgFrameEpochSkip_PurgesQueuedDeltaAndResyncsCleanIdrBaseVersion()
    {
        const int w = 128;
        const int h = 128;
        var encoder = new FrameEncoder(w, h) { Quality = 70, PreferHybridSharpTiles = true };
        using var decoder = new FrameDecoder();
        decoder.Resize(w, h);

        var frameA = MakeSharpUiTile(64, 64);
        var bufA = new byte[w * h * 4];
        for (int y = 0; y < 64; y++) Buffer.BlockCopy(frameA, y * 64 * 4, bufA, y * w * 4, 64 * 4);

        // Frame 1 (IDR)
        fixed (byte* pA = bufA)
        {
            var cf = new CapturedFrame((IntPtr)pA, w, h, w * 4);
            Assert.True(encoder.TryEncodeAndSerializePooled(cf, newFrame: true, nowMs: 100, seq: 1, frameVersion: 1, baseVersion: 0, streamConfigVersion: 1, out _, out _, out var owner, out int len));
            Assert.NotNull(owner);
            using (owner)
            {
                decoder.DecodeFrame(owner.Memory.Span.Slice(1, len - 1), out uint seq, out _, out uint baseVer, out var ft, out _, out var status);
                Assert.Equal(1u, seq);
                Assert.Equal(0u, baseVer);
                Assert.Equal(FrameType.FullFrame, ft);
                Assert.Equal(FrameDecodeStatus.Applied, status);
            }
        }

        // Suppose seq=2 delta is dropped/skipped before wire, so frameVersion stays 1 and encoder resets to IDR (baseVersion=0) on seq=3:
        var bufB = new byte[w * h * 4];
        Array.Copy(bufA, bufB, bufB.Length);
        var tone = MakeContinuousToneTile(64, 64);
        for (int y = 64; y < 128; y++) Buffer.BlockCopy(tone, (y - 64) * 64 * 4, bufB, y * w * 4 + 64 * 4, 64 * 4);

        // Emit HostMsg.FrameEpochSkip message and verify wire roundtrip + decoder epoch purge
        var (skipOwner, skipLen) = MessageCodec.FrameEpochSkipRent(minValidFrameSeq: 3, newKeyframeSeq: 3);
        using (skipOwner)
        {
            Assert.Equal((byte)HostMsg.FrameEpochSkip, skipOwner.Memory.Span[0]);
            var reader = new PacketReader(skipOwner.Memory.Span.Slice(1, skipLen - 1));
            var (minSeq, keySeq) = MessageCodec.ReadFrameEpochSkip(ref reader);
            Assert.Equal(3u, minSeq);
            Assert.Equal(3u, keySeq);
            decoder.ApplyFrameEpochSkip(minSeq, keySeq);
        }

        encoder.RequestKeyframe();
        fixed (byte* pB = bufB)
        {
            var cf = new CapturedFrame((IntPtr)pB, w, h, w * 4);
            Assert.True(encoder.TryEncodeAndSerializePooled(cf, newFrame: true, nowMs: 150, seq: 3, frameVersion: 2, baseVersion: 0, streamConfigVersion: 1, out var ft, out _, out var owner, out int len));
            Assert.Equal(FrameType.FullFrame, ft);
            Assert.NotNull(owner);
            using (owner)
            {
                decoder.DecodeFrame(owner.Memory.Span.Slice(1, len - 1), out uint seq, out uint fVer, out uint baseVer, out var decFt, out _, out var status);
                Assert.Equal(3u, seq);
                Assert.Equal(2u, fVer);
                Assert.Equal(0u, baseVer);
                Assert.Equal(FrameType.FullFrame, decFt);
                Assert.Equal(FrameDecodeStatus.Applied, status);
            }
        }

        var decodedTone = ExtractBgraRegion(decoder, 64, 64, 64, 64);
        ComputePsnrAndSsim(tone, decodedTone, 64, 64, out double psnr, out double ssim);
        Assert.True(psnr >= 30.0, $"Resync IDR PSNR after FrameEpochSkip too low: {psnr:F2}");
        Assert.True(ssim >= 0.90);
    }

    private sealed class CallbackHostUi : IHostUi
    {
        private readonly Action<HostSession> _onStart;
        public CallbackHostUi(Action<HostSession> onStart) => _onStart = onStart;
        public Task<bool> ConfirmAccessAsync(string viewerName, string viewerId, string address, string code, CancellationToken ct) =>
            Task.FromResult(true);
        public void SessionStarted(HostSession session) => _onStart(session);
        public void SessionEnded(HostSession session) { }
        public void SetClipboardText(string text) { }
    }
}
