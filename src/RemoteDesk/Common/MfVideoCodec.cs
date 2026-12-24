using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace RemoteDesk.Common;

/// <summary>
/// Windows Media Foundation 原生硬體 H.264 / HEVC 編解碼與 GPU/SIMD 色彩空間轉換模組（零額外 NuGet 相依）。
/// 支援失敗或無硬體 MFT 時無縫退回 SIMD Tile/LZ4/JPEG 編解碼管線。
/// </summary>
internal static unsafe class SimdColorConverter
{
    public static void BgraToNv12(byte* bgra, int bgraStride, byte* nv12Y, int yStride, byte* nv12Uv, int uvStride, int width, int height)
    {
        int evenW = width & ~1;
        int evenH = height & ~1;
        if (evenW <= 0 || evenH <= 0) return;

        // BT.709 Studio Range (16..235 Y, 16..240 UV), aligned with D3D11VideoColorConverter & MF BT.709 attributes
        for (int y = 0; y < evenH; y += 2)
        {
            byte* s0 = bgra + (long)y * bgraStride;
            byte* s1 = bgra + (long)(y + 1) * bgraStride;
            byte* y0 = nv12Y + (long)y * yStride;
            byte* y1 = nv12Y + (long)(y + 1) * yStride;
            byte* uv = nv12Uv + (long)(y >> 1) * uvStride;

            int x = 0;
            if (Avx2.IsSupported && evenW >= 8)
            {
                var cB_Y = Vector256.Create(16);
                var cG_Y = Vector256.Create(157);
                var cR_Y = Vector256.Create(47);
                var c128 = Vector256.Create(128);
                var c16 = Vector256.Create(16);
                var maskFF = Vector256.Create(0xFF);

                for (; x <= evenW - 8; x += 8)
                {
                    Vector256<int> px0 = Avx.LoadVector256((int*)(s0 + (long)x * 4));
                    Vector256<int> px1 = Avx.LoadVector256((int*)(s1 + (long)x * 4));

                    Vector256<int> b0 = Avx2.And(px0, maskFF);
                    Vector256<int> g0 = Avx2.And(Avx2.ShiftRightLogical(px0, 8), maskFF);
                    Vector256<int> r0 = Avx2.And(Avx2.ShiftRightLogical(px0, 16), maskFF);

                    Vector256<int> b1 = Avx2.And(px1, maskFF);
                    Vector256<int> g1 = Avx2.And(Avx2.ShiftRightLogical(px1, 8), maskFF);
                    Vector256<int> r1 = Avx2.And(Avx2.ShiftRightLogical(px1, 16), maskFF);

                    Vector256<int> yVec0 = Avx2.Add(Avx2.ShiftRightArithmetic(
                        Avx2.Add(Avx2.Add(Avx2.MultiplyLow(b0, cB_Y), Avx2.MultiplyLow(g0, cG_Y)),
                        Avx2.Add(Avx2.MultiplyLow(r0, cR_Y), c128)), 8), c16);
                    Vector256<int> yVec1 = Avx2.Add(Avx2.ShiftRightArithmetic(
                        Avx2.Add(Avx2.Add(Avx2.MultiplyLow(b1, cB_Y), Avx2.MultiplyLow(g1, cG_Y)),
                        Avx2.Add(Avx2.MultiplyLow(r1, cR_Y), c128)), 8), c16);

                    for (int k = 0; k < 8; k++)
                    {
                        y0[x + k] = (byte)Math.Clamp(yVec0.GetElement(k), 0, 255);
                        y1[x + k] = (byte)Math.Clamp(yVec1.GetElement(k), 0, 255);
                    }

                    for (int k = 0; k < 8; k += 2)
                    {
                        int bb = (b0.GetElement(k) + b0.GetElement(k + 1) + b1.GetElement(k) + b1.GetElement(k + 1) + 2) >> 2;
                        int gg = (g0.GetElement(k) + g0.GetElement(k + 1) + g1.GetElement(k) + g1.GetElement(k + 1) + 2) >> 2;
                        int rr = (r0.GetElement(k) + r0.GetElement(k + 1) + r1.GetElement(k) + r1.GetElement(k + 1) + 2) >> 2;

                        int u = ((-26 * rr - 86 * gg + 112 * bb + 128) >> 8) + 128;
                        int v = ((112 * rr - 102 * gg - 10 * bb + 128) >> 8) + 128;
                        uv[x + k] = (byte)Math.Clamp(u, 0, 255);
                        uv[x + k + 1] = (byte)Math.Clamp(v, 0, 255);
                    }
                }
            }

            for (; x < evenW; x += 2)
            {
                byte* p00 = s0 + (long)x * 4;
                byte* p01 = p00 + 4;
                byte* p10 = s1 + (long)x * 4;
                byte* p11 = p10 + 4;

                int b00 = p00[0], g00 = p00[1], r00 = p00[2];
                int b01 = p01[0], g01 = p01[1], r01 = p01[2];
                int b10 = p10[0], g10 = p10[1], r10 = p10[2];
                int b11 = p11[0], g11 = p11[1], r11 = p11[2];

                y0[x] = (byte)Math.Clamp(((47 * r00 + 157 * g00 + 16 * b00 + 128) >> 8) + 16, 0, 255);
                y0[x + 1] = (byte)Math.Clamp(((47 * r01 + 157 * g01 + 16 * b01 + 128) >> 8) + 16, 0, 255);
                y1[x] = (byte)Math.Clamp(((47 * r10 + 157 * g10 + 16 * b10 + 128) >> 8) + 16, 0, 255);
                y1[x + 1] = (byte)Math.Clamp(((47 * r11 + 157 * g11 + 16 * b11 + 128) >> 8) + 16, 0, 255);

                int rb = (r00 + r01 + r10 + r11 + 2) >> 2;
                int gb = (g00 + g01 + g10 + g11 + 2) >> 2;
                int bb = (b00 + b01 + b10 + b11 + 2) >> 2;
                uv[x] = (byte)Math.Clamp(((-26 * rb - 86 * gb + 112 * bb + 128) >> 8) + 128, 0, 255);
                uv[x + 1] = (byte)Math.Clamp(((112 * rb - 102 * gb - 10 * bb + 128) >> 8) + 128, 0, 255);
            }
        }
    }

    public static void Nv12ToBgra(byte* nv12Y, int yStride, byte* nv12Uv, int uvStride, byte* bgra, int bgraStride, int width, int height)
    {
        int evenW = width & ~1;
        int evenH = height & ~1;
        if (evenW <= 0 || evenH <= 0) return;

        // BT.709 Studio Range -> Full RGB
        for (int y = 0; y < evenH; y += 2)
        {
            byte* y0 = nv12Y + (long)y * yStride;
            byte* y1 = nv12Y + (long)(y + 1) * yStride;
            byte* uv = nv12Uv + (long)(y >> 1) * uvStride;
            uint* d0 = (uint*)(bgra + (long)y * bgraStride);
            uint* d1 = (uint*)(bgra + (long)(y + 1) * bgraStride);

            int x = 0;
            if (Avx2.IsSupported && evenW >= 8)
            {
                var v16 = Vector256.Create(16);
                var v298 = Vector256.Create(298);
                var v128 = Vector256.Create(128);
                var vZero = Vector256<int>.Zero;
                var v255 = Vector256.Create(255);
                var v459 = Vector256.Create(459);
                var vNeg55 = Vector256.Create(-55);
                var vNeg136 = Vector256.Create(-136);
                var v541 = Vector256.Create(541);
                var alpha = Vector256.Create(unchecked((int)0xFF000000));

                for (; x <= evenW - 8; x += 8)
                {
                    Vector256<int> yVec0 = Avx2.MultiplyLow(Avx2.Max(vZero, Avx2.Subtract(Avx2.ConvertToVector256Int32(y0 + x), v16)), v298);
                    Vector256<int> yVec1 = Avx2.MultiplyLow(Avx2.Max(vZero, Avx2.Subtract(Avx2.ConvertToVector256Int32(y1 + x), v16)), v298);

                    int uv0 = *(int*)(uv + x);
                    int uv1 = *(int*)(uv + x + 4);
                    var dVec = Vector256.Create(
                        (uv0 & 0xFF) - 128, (uv0 & 0xFF) - 128, ((uv0 >> 16) & 0xFF) - 128, ((uv0 >> 16) & 0xFF) - 128,
                        (uv1 & 0xFF) - 128, (uv1 & 0xFF) - 128, ((uv1 >> 16) & 0xFF) - 128, ((uv1 >> 16) & 0xFF) - 128);
                    var eVec = Vector256.Create(
                        ((uv0 >> 8) & 0xFF) - 128, ((uv0 >> 8) & 0xFF) - 128, ((uv0 >> 24) & 0xFF) - 128, ((uv0 >> 24) & 0xFF) - 128,
                        ((uv1 >> 8) & 0xFF) - 128, ((uv1 >> 8) & 0xFF) - 128, ((uv1 >> 24) & 0xFF) - 128, ((uv1 >> 24) & 0xFF) - 128);

                    var rDelta = Avx2.MultiplyLow(v459, eVec);
                    var gDelta = Avx2.Add(Avx2.MultiplyLow(vNeg55, dVec), Avx2.MultiplyLow(vNeg136, eVec));
                    var bDelta = Avx2.MultiplyLow(v541, dVec);

                    var r0 = Avx2.Min(v255, Avx2.Max(vZero, Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(yVec0, rDelta), v128), 8)));
                    var g0 = Avx2.Min(v255, Avx2.Max(vZero, Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(yVec0, gDelta), v128), 8)));
                    var b0 = Avx2.Min(v255, Avx2.Max(vZero, Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(yVec0, bDelta), v128), 8)));

                    var r1 = Avx2.Min(v255, Avx2.Max(vZero, Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(yVec1, rDelta), v128), 8)));
                    var g1 = Avx2.Min(v255, Avx2.Max(vZero, Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(yVec1, gDelta), v128), 8)));
                    var b1 = Avx2.Min(v255, Avx2.Max(vZero, Avx2.ShiftRightArithmetic(Avx2.Add(Avx2.Add(yVec1, bDelta), v128), 8)));

                    var bgra0 = Avx2.Or(alpha, Avx2.Or(b0, Avx2.Or(Avx2.ShiftLeftLogical(g0, 8), Avx2.ShiftLeftLogical(r0, 16))));
                    var bgra1 = Avx2.Or(alpha, Avx2.Or(b1, Avx2.Or(Avx2.ShiftLeftLogical(g1, 8), Avx2.ShiftLeftLogical(r1, 16))));

                    Avx.Store((int*)(d0 + x), bgra0);
                    Avx.Store((int*)(d1 + x), bgra1);
                }
            }

            for (; x < evenW; x += 2)
            {
                int d = uv[x] - 128;
                int e = uv[x + 1] - 128;
                int rAdd = 459 * e + 128;
                int gAdd = -55 * d - 136 * e + 128;
                int bAdd = 541 * d + 128;

                for (int k = 0; k < 2; k++)
                {
                    int c0 = Math.Max(0, y0[x + k] - 16) * 298;
                    int r0 = Math.Clamp((c0 + rAdd) >> 8, 0, 255);
                    int g0 = Math.Clamp((c0 + gAdd) >> 8, 0, 255);
                    int b0 = Math.Clamp((c0 + bAdd) >> 8, 0, 255);
                    d0[x + k] = (uint)(0xFF000000u | ((uint)r0 << 16) | ((uint)g0 << 8) | (uint)b0);

                    int c1 = Math.Max(0, y1[x + k] - 16) * 298;
                    int r1 = Math.Clamp((c1 + rAdd) >> 8, 0, 255);
                    int g1 = Math.Clamp((c1 + gAdd) >> 8, 0, 255);
                    int b1 = Math.Clamp((c1 + bAdd) >> 8, 0, 255);
                    d1[x + k] = (uint)(0xFF000000u | ((uint)r1 << 16) | ((uint)g1 << 8) | (uint)b1);
                }
            }
        }
    }

    public static void DownscaleBgraBilinear(byte* src, int srcStride, int srcW, int srcH, byte* dst, int dstStride, int dstW, int dstH)
    {
        if (src == null || dst == null || srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0) return;

        int[] x0Lut = ArrayPool<int>.Shared.Rent(dstW);
        int[] x1Lut = ArrayPool<int>.Shared.Rent(dstW);
        int[] wxLut = ArrayPool<int>.Shared.Rent(dstW);
        try
        {
            for (int dx = 0; dx < dstW; dx++)
            {
                double fx = Math.Clamp(((dx + 0.5) * srcW / dstW) - 0.5, 0.0, srcW - 1.0);
                int x0 = (int)Math.Floor(fx);
                x0Lut[dx] = x0;
                x1Lut[dx] = Math.Min(srcW - 1, x0 + 1);
                wxLut[dx] = Math.Clamp((int)Math.Round((fx - x0) * 16.0), 0, 16);
            }

            for (int dy = 0; dy < dstH; dy++)
            {
                double fy = Math.Clamp(((dy + 0.5) * srcH / dstH) - 0.5, 0.0, srcH - 1.0);
                int y0 = (int)Math.Floor(fy);
                int y1 = Math.Min(srcH - 1, y0 + 1);
                int wy = Math.Clamp((int)Math.Round((fy - y0) * 16.0), 0, 16);
                int iwy = 16 - wy;

                byte* row0 = src + (long)y0 * srcStride;
                byte* row1 = src + (long)y1 * srcStride;
                uint* dstRow = (uint*)(dst + (long)dy * dstStride);

                for (int dx = 0; dx < dstW; dx++)
                {
                    int x0 = x0Lut[dx];
                    int x1 = x1Lut[dx];
                    int wx = wxLut[dx];
                    int iwx = 16 - wx;

                    uint w00 = (uint)(iwx * iwy);
                    uint w01 = (uint)(wx * iwy);
                    uint w10 = (uint)(iwx * wy);
                    uint w11 = (uint)(wx * wy);

                    uint p00 = *(uint*)(row0 + (long)x0 * 4);
                    uint p01 = *(uint*)(row0 + (long)x1 * 4);
                    uint p10 = *(uint*)(row1 + (long)x0 * 4);
                    uint p11 = *(uint*)(row1 + (long)x1 * 4);

                    uint rb = ((p00 & 0x00FF00FFu) * w00)
                            + ((p01 & 0x00FF00FFu) * w01)
                            + ((p10 & 0x00FF00FFu) * w10)
                            + ((p11 & 0x00FF00FFu) * w11)
                            + 0x00800080u;
                    uint g = (((p00 >> 8) & 0xFFu) * w00)
                           + (((p01 >> 8) & 0xFFu) * w01)
                           + (((p10 >> 8) & 0xFFu) * w10)
                           + (((p11 >> 8) & 0xFFu) * w11)
                           + 128u;
                    dstRow[dx] = ((rb >> 8) & 0x00FF00FFu) | (g & 0x0000FF00u) | 0xFF000000u;
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(x0Lut);
            ArrayPool<int>.Shared.Return(x1Lut);
            ArrayPool<int>.Shared.Return(wxLut);
        }
    }
}

internal static unsafe class MfPlatform
{
    public const uint MF_VERSION = 0x00020070;
    public const uint MFSTARTUP_NOSOCKET = 1;
    public const uint MFT_ENUM_FLAG_SYNCMFT = 0x00000001;
    public const uint MFT_ENUM_FLAG_ASYNCMFT = 0x00000002;
    public const uint MFT_ENUM_FLAG_HARDWARE = 0x00000004;
    public const uint MFT_ENUM_FLAG_LOCALMFT = 0x00000010;
    public const uint MFT_ENUM_FLAG_SORTANDFILTER = 0x00000040;
    public const uint MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x00000100;
    public const uint MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES = 0x00000200;

    public const uint MFT_MESSAGE_COMMAND_FLUSH = 0x00000000;
    public const uint MFT_MESSAGE_SET_D3D_MANAGER = 0x00000002;
    public const uint MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000;
    public const uint MFT_MESSAGE_NOTIFY_END_STREAMING = 0x10000001;
    public const uint MFT_MESSAGE_NOTIFY_END_OF_STREAM = 0x10000002;
    public const uint MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;

    public const uint METransformNeedInput = 601;
    public const uint METransformHaveOutput = 602;
    public const uint METransformDrainComplete = 603;
    public const uint MF_EVENT_FLAG_NO_WAIT = 1;

    public const int MF_E_ATTRIBUTENOTFOUND = unchecked((int)0xC00D36E6);
    public const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B5);
    public const int MF_E_NO_EVENTS_AVAILABLE = unchecked((int)0xC00D3E80);
    public const int MF_E_SHUTDOWN = unchecked((int)0xC00D3E85);
    public const int MF_E_TRANSFORM_TYPE_NOT_SET = unchecked((int)0xC00D6D60);
    public const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
    public const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    public const int E_NOTIMPL = unchecked((int)0x80004001);

    public static readonly Guid MFT_CATEGORY_VIDEO_ENCODER = new("f79eac7d-e545-4387-bdee-d647d7bde42a");
    public static readonly Guid MFT_CATEGORY_VIDEO_DECODER = new("d6c02d4b-6833-45b4-971a-05a4b04bab91");
    public static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00aa00389b71");
    public static readonly Guid MFVideoFormat_NV12 = new("3231564e-0000-0010-8000-00aa00389b71");
    public static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00aa00389b71");
    public static readonly Guid MFVideoFormat_HEVC = new("43564548-0000-0010-8000-00aa00389b71");

    public static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    public static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    public static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    public static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    public static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    public static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    public static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    public static readonly Guid MF_MT_MPEG2_PROFILE = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    public static readonly Guid MF_MT_MPEG_SEQUENCE_HEADER = new("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");
    public static readonly Guid MF_MT_TRANSFER_FUNCTION = new("5fb0fce9-be5c-4935-a811-ec838f8eed93");
    public static readonly Guid MF_MT_VIDEO_PRIMARIES = new("dbfbe4d7-0740-4ee0-8192-850ab0e21935");
    public static readonly Guid MF_MT_YUV_MATRIX = new("3e23d450-2c75-4d25-a00e-b91670d12327");
    public static readonly Guid MF_MT_VIDEO_NOMINAL_RANGE = new("c21b8ee5-b956-4071-8daf-325edf5cab11");
    public static readonly Guid MF_LOW_LATENCY = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");

    public const uint MFVideoTransferMatrix_BT709 = 1;
    public const uint MFVideoPrimaries_BT709 = 2;
    public const uint MFVideoTransFunc_709 = 5;
    public const uint MFNominalRange_0_255 = 1;
    public const uint MFNominalRange_16_235 = 2;

    public static readonly Guid MF_SA_D3D11_AWARE = new("206b4fc8-fcf9-4c51-afe3-9764369e33a0");
    public static readonly Guid MF_TRANSFORM_ASYNC = new("f81a699a-649a-497d-8c73-29f8fed6ad7a");
    public static readonly Guid MF_TRANSFORM_ASYNC_UNLOCK = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");
    public static readonly Guid MFSampleExtension_CleanPoint = new("9cdf01d8-a0f0-43ba-b077-eaa06cbd728a");

    public static readonly Guid CODECAPI_AVLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    public static readonly Guid CODECAPI_AVEncMPVDefaultBPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    public static readonly Guid CODECAPI_AVEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid CODECAPI_AVEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    public static readonly Guid CODECAPI_AVEncCommonMaxBitRate = new("9651eae4-39b9-4ebf-85ef-d7f444ec7465");
    public static readonly Guid CODECAPI_AVEncCommonQuality = new("fcbf57a3-7ea5-4b0c-9644-69b40c39c391");
    public static readonly Guid CODECAPI_AVEncMPVGOPSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    public static readonly Guid CODECAPI_AVEncVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
    public static readonly Guid CODECAPI_AVEncVideoMinQP = new("0ee22c6a-a37c-4568-b5f1-9d4c2b3ab886");
    public static readonly Guid CODECAPI_AVEncVideoMaxQP = new("3daf6f66-a6a7-45e0-a8e5-f2743f46a3a2");
    public static readonly Guid CODECAPI_AVEncVideoEncodeQP = new("2cb5696b-23fb-4ce1-a0f9-ef5b90fd55ca");

    public static readonly Guid IID_IMFTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    public static readonly Guid IID_IMFMediaEventGenerator = new("2cd0bd52-bcd5-4b89-b62c-eadc0c031e7d");
    public static readonly Guid IID_ICodecAPI = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    public static readonly Guid IID_IMF2DBuffer = new("7dc9d5f9-9ed9-44ec-9bbf-0600bb589fbb");
    public static readonly Guid IID_IMFDXGIBuffer = new("e7174cfa-1c9e-48b1-8866-626226bfc258");
    public static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private static readonly object InitLock = new();
    private static int _initState; // 0 = not tried, 1 = ok, -1 = unavailable

    [StructLayout(LayoutKind.Sequential)]
    public struct MFT_REGISTER_TYPE_INFO
    {
        public Guid guidMajorType;
        public Guid guidSubtype;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MFT_OUTPUT_STREAM_INFO
    {
        public uint dwFlags;
        public uint cbSize;
        public uint cbAlignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MFT_OUTPUT_DATA_BUFFER
    {
        public uint dwStreamID;
        public IntPtr pSample;
        public uint dwStatus;
        public IntPtr pEvents;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    public struct CodecApiVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public short boolVal;
        [FieldOffset(8)] public uint uintVal;
        [FieldOffset(8)] public ulong ulongVal;

        public static CodecApiVariant FromBool(bool v) => new() { vt = 11 /* VT_BOOL */, boolVal = v ? (short)-1 : (short)0 };
        public static CodecApiVariant FromUInt32(uint v) => new() { vt = 19 /* VT_UI4 */, uintVal = v };
        public static CodecApiVariant FromUInt64(ulong v) => new() { vt = 21 /* VT_UI8 */, ulongVal = v };
    }

    [DllImport("mfplat.dll")]
    private static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll")]
    public static extern int MFTEnumEx(
        Guid guidCategory,
        uint Flags,
        MFT_REGISTER_TYPE_INFO* pInputType,
        MFT_REGISTER_TYPE_INFO* pOutputType,
        out IntPtr* pppMFTActivate,
        out uint pnumMFTActivate);

    [DllImport("mfplat.dll")]
    public static extern int MFCreateMediaType(out IntPtr ppMFType);

    [DllImport("mfplat.dll")]
    public static extern int MFCreateSample(out IntPtr ppIMFSample);

    [DllImport("mfplat.dll")]
    public static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IntPtr ppBuffer);

    [DllImport("mfplat.dll")]
    public static extern int MFCreateDXGIDeviceManager(out uint resetToken, out IntPtr ppDeviceManager);

    [DllImport("mfplat.dll")]
    public static extern int MFCreateDXGISurfaceBuffer(ref Guid riid, IntPtr punkSurface, uint uSubresourceIndex, int fBottomUpWhenLinear, out IntPtr ppBuffer);

    public static bool EnsureInitialized()
    {
        int state = Volatile.Read(ref _initState);
        if (state != 0) return state == 1;
        lock (InitLock)
        {
            if (_initState != 0) return _initState == 1;
            try
            {
                int hr = MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET);
                _initState = hr >= 0 ? 1 : -1;
            }
            catch
            {
                _initState = -1;
            }
            return _initState == 1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong PackUInt64(int hi, int lo) => ((ulong)(uint)hi << 32) | (uint)lo;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static IntPtr Slot(IntPtr obj, int index) => (*(IntPtr**)obj)[index];

    public static int QueryInterface(IntPtr obj, ref Guid iid, out IntPtr ppv)
    {
        if (obj == IntPtr.Zero) { ppv = IntPtr.Zero; return unchecked((int)0x80004003); }
        fixed (Guid* pIid = &iid)
        fixed (IntPtr* pOut = &ppv)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Slot(obj, 0))(obj, pIid, pOut);
        }
    }

    public static void SafeRelease(ref IntPtr obj)
    {
        IntPtr p = Interlocked.Exchange(ref obj, IntPtr.Zero);
        if (p != IntPtr.Zero)
        {
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(p, 2))(p);
        }
    }

    public static int AttrGetUInt32(IntPtr obj, ref Guid key, out uint value)
    {
        fixed (Guid* pKey = &key)
        fixed (uint* pVal = &value)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint*, int>)Slot(obj, 7))(obj, pKey, pVal);
        }
    }

    public static int AttrGetUInt64(IntPtr obj, ref Guid key, out ulong value)
    {
        fixed (Guid* pKey = &key)
        fixed (ulong* pVal = &value)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, ulong*, int>)Slot(obj, 8))(obj, pKey, pVal);
        }
    }

    public static int AttrGetGuid(IntPtr obj, ref Guid key, out Guid value)
    {
        fixed (Guid* pKey = &key)
        fixed (Guid* pVal = &value)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, int>)Slot(obj, 10))(obj, pKey, pVal);
        }
    }

    public static int AttrGetBlobSize(IntPtr obj, ref Guid key, out uint size)
    {
        fixed (Guid* pKey = &key)
        fixed (uint* pSize = &size)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint*, int>)Slot(obj, 14))(obj, pKey, pSize);
        }
    }

    public static int AttrGetBlob(IntPtr obj, ref Guid key, byte* buf, uint bufSize, out uint blobSize)
    {
        fixed (Guid* pKey = &key)
        fixed (uint* pSize = &blobSize)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, byte*, uint, uint*, int>)Slot(obj, 15))(obj, pKey, buf, bufSize, pSize);
        }
    }

    public static int AttrSetUInt32(IntPtr obj, ref Guid key, uint value)
    {
        fixed (Guid* pKey = &key)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint, int>)Slot(obj, 21))(obj, pKey, value);
        }
    }

    public static int AttrSetUInt64(IntPtr obj, ref Guid key, ulong value)
    {
        fixed (Guid* pKey = &key)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, ulong, int>)Slot(obj, 22))(obj, pKey, value);
        }
    }

    public static int AttrSetGuid(IntPtr obj, ref Guid key, ref Guid value)
    {
        fixed (Guid* pKey = &key)
        fixed (Guid* pVal = &value)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, int>)Slot(obj, 24))(obj, pKey, pVal);
        }
    }

    public static int ActivateObject(IntPtr activate, ref Guid riid, out IntPtr ppv)
    {
        fixed (Guid* pIid = &riid)
        fixed (IntPtr* pOut = &ppv)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Slot(activate, 33))(activate, pIid, pOut);
        }
    }

    public static int ActivateShutdownObject(IntPtr activate) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(activate, 34))(activate);

    public static int SampleSetTime(IntPtr sample, long time100Ns) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, long, int>)Slot(sample, 36))(sample, time100Ns);

    public static int SampleSetDuration(IntPtr sample, long dur100Ns) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, long, int>)Slot(sample, 38))(sample, dur100Ns);

    public static int SampleGetBufferCount(IntPtr sample, out uint count)
    {
        fixed (uint* p = &count) return ((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Slot(sample, 39))(sample, p);
    }

    public static int SampleGetBufferByIndex(IntPtr sample, uint index, out IntPtr ppBuf)
    {
        fixed (IntPtr* p = &ppBuf) return ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(sample, 40))(sample, index, p);
    }

    public static int SampleConvertToContiguousBuffer(IntPtr sample, out IntPtr ppBuf)
    {
        fixed (IntPtr* p = &ppBuf) return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(sample, 41))(sample, p);
    }

    public static int SampleAddBuffer(IntPtr sample, IntPtr buf) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(sample, 42))(sample, buf);

    public static int BufferLock(IntPtr buf, out byte* ptr, out uint maxLen, out uint curLen)
    {
        byte* p; uint m, c;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, uint*, int>)Slot(buf, 3))(buf, &p, &m, &c);
        ptr = p; maxLen = m; curLen = c;
        return hr;
    }

    public static int BufferUnlock(IntPtr buf) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(buf, 4))(buf);

    public static int BufferGetCurrentLength(IntPtr buf, out uint len)
    {
        fixed (uint* p = &len) return ((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Slot(buf, 5))(buf, p);
    }

    public static int BufferSetCurrentLength(IntPtr buf, uint len) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)Slot(buf, 6))(buf, len);

    public static int Buffer2DLock(IntPtr buf2d, out byte* scanline0, out int pitch)
    {
        byte* p; int s;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, byte**, int*, int>)Slot(buf2d, 3))(buf2d, &p, &s);
        scanline0 = p; pitch = s;
        return hr;
    }

    public static int Buffer2DUnlock(IntPtr buf2d) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(buf2d, 4))(buf2d);

    public static int DxgiBufferGetResource(IntPtr dxgiBuf, ref Guid riid, out IntPtr ppv)
    {
        fixed (Guid* pIid = &riid)
        fixed (IntPtr* pOut = &ppv)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Slot(dxgiBuf, 3))(dxgiBuf, pIid, pOut);
        }
    }

    public static int DxgiBufferGetSubresourceIndex(IntPtr dxgiBuf, out uint subresourceIndex)
    {
        fixed (uint* pIdx = &subresourceIndex)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Slot(dxgiBuf, 4))(dxgiBuf, pIdx);
        }
    }

    public static int DxgiDeviceManagerResetDevice(IntPtr mgr, IntPtr d3dDevicePtr, uint resetToken) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int>)Slot(mgr, 7))(mgr, d3dDevicePtr, resetToken);

    public static int MftGetStreamIDs(IntPtr mft, uint inSize, uint* inIds, uint outSize, uint* outIds) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint*, uint, uint*, int>)Slot(mft, 5))(mft, inSize, inIds, outSize, outIds);

    public static int MftGetOutputStreamInfo(IntPtr mft, uint outId, out MFT_OUTPUT_STREAM_INFO info)
    {
        fixed (MFT_OUTPUT_STREAM_INFO* p = &info)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, uint, MFT_OUTPUT_STREAM_INFO*, int>)Slot(mft, 7))(mft, outId, p);
        }
    }

    public static int MftGetAttributes(IntPtr mft, out IntPtr attrs)
    {
        fixed (IntPtr* p = &attrs) return ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(mft, 8))(mft, p);
    }

    public static int MftGetOutputAvailableType(IntPtr mft, uint outId, uint idx, out IntPtr mediaType)
    {
        fixed (IntPtr* p = &mediaType) return ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr*, int>)Slot(mft, 14))(mft, outId, idx, p);
    }

    public static int MftSetInputType(IntPtr mft, uint inId, IntPtr mediaType, uint flags) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)Slot(mft, 15))(mft, inId, mediaType, flags);

    public static int MftSetOutputType(IntPtr mft, uint outId, IntPtr mediaType, uint flags) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)Slot(mft, 16))(mft, outId, mediaType, flags);

    public static int MftGetOutputCurrentType(IntPtr mft, uint outId, out IntPtr mediaType)
    {
        fixed (IntPtr* p = &mediaType) return ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(mft, 18))(mft, outId, p);
    }

    public static int MftProcessMessage(IntPtr mft, uint msg, UIntPtr param) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, UIntPtr, int>)Slot(mft, 23))(mft, msg, param);

    public static int MftProcessInput(IntPtr mft, uint inId, IntPtr sample, uint flags) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)Slot(mft, 24))(mft, inId, sample, flags);

    public static int MftProcessOutput(IntPtr mft, uint flags, uint count, MFT_OUTPUT_DATA_BUFFER* pBuf, out uint status)
    {
        fixed (uint* pStatus = &status)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, MFT_OUTPUT_DATA_BUFFER*, uint*, int>)Slot(mft, 25))(mft, flags, count, pBuf, pStatus);
        }
    }

    public static int EventGenGetEvent(IntPtr evGen, uint flags, out IntPtr ppEvent)
    {
        fixed (IntPtr* p = &ppEvent) return ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(evGen, 3))(evGen, flags, p);
    }

    public static int EventGetType(IntPtr ev, out uint type)
    {
        fixed (uint* p = &type) return ((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Slot(ev, 33))(ev, p);
    }

    public static int CodecApiSetValue(IntPtr codecApi, ref Guid api, ref CodecApiVariant val)
    {
        fixed (Guid* pApi = &api)
        fixed (CodecApiVariant* pVal = &val)
        {
            return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, CodecApiVariant*, int>)Slot(codecApi, 9))(codecApi, pApi, pVal);
        }
    }

    public static void GetStreamIdsBestEffort(IntPtr mft, out uint inId, out uint outId)
    {
        inId = 0;
        outId = 0;
        uint i = 0, o = 0;
        int hr = MftGetStreamIDs(mft, 1, &i, 1, &o);
        if (hr >= 0)
        {
            inId = i;
            outId = o;
        }
    }
}

internal sealed class MfCodecProbe
{
    private static readonly object ProbeLock = new();
    private static ProtocolCapabilities? _cachedHostHwEncoders;
    private static ProtocolCapabilities? _cachedViewerDecoders;

    public static ProtocolCapabilities ProbeHostHardwareEncoders()
    {
        if (_cachedHostHwEncoders.HasValue) return _cachedHostHwEncoders.Value;
        lock (ProbeLock)
        {
            if (_cachedHostHwEncoders.HasValue) return _cachedHostHwEncoders.Value;
            var caps = ProtocolCapabilities.None;
            if (MfPlatform.EnsureInitialized())
            {
                if (HasMft(MfPlatform.MFT_CATEGORY_VIDEO_ENCODER, MfPlatform.MFT_ENUM_FLAG_HARDWARE | MfPlatform.MFT_ENUM_FLAG_SORTANDFILTER, isEncoder: true, MfPlatform.MFVideoFormat_H264))
                    caps |= ProtocolCapabilities.VideoH264;
                if (HasMft(MfPlatform.MFT_CATEGORY_VIDEO_ENCODER, MfPlatform.MFT_ENUM_FLAG_HARDWARE | MfPlatform.MFT_ENUM_FLAG_SORTANDFILTER, isEncoder: true, MfPlatform.MFVideoFormat_HEVC))
                    caps |= ProtocolCapabilities.VideoHevc;
            }
            _cachedHostHwEncoders = caps;
            return caps;
        }
    }

    public static ProtocolCapabilities ProbeViewerSupportedCodecs()
    {
        if (_cachedViewerDecoders.HasValue) return _cachedViewerDecoders.Value;
        lock (ProbeLock)
        {
            if (_cachedViewerDecoders.HasValue) return _cachedViewerDecoders.Value;
            var caps = ProtocolCapabilities.TileLz4 | ProtocolCapabilities.HybridSharpTiles | ProtocolCapabilities.ColorBt709Synced;
            if (MfPlatform.EnsureInitialized())
            {
                uint decFlags = MfPlatform.MFT_ENUM_FLAG_HARDWARE | MfPlatform.MFT_ENUM_FLAG_SYNCMFT | MfPlatform.MFT_ENUM_FLAG_ASYNCMFT | MfPlatform.MFT_ENUM_FLAG_SORTANDFILTER;
                if (HasMft(MfPlatform.MFT_CATEGORY_VIDEO_DECODER, decFlags, isEncoder: false, MfPlatform.MFVideoFormat_H264))
                    caps |= ProtocolCapabilities.VideoH264;
                if (HasMft(MfPlatform.MFT_CATEGORY_VIDEO_DECODER, MfPlatform.MFT_ENUM_FLAG_HARDWARE | MfPlatform.MFT_ENUM_FLAG_ASYNCMFT | MfPlatform.MFT_ENUM_FLAG_SORTANDFILTER, isEncoder: false, MfPlatform.MFVideoFormat_HEVC))
                    caps |= ProtocolCapabilities.VideoHevc;
            }
            _cachedViewerDecoders = caps;
            return caps;
        }
    }

    private static unsafe bool HasMft(Guid category, uint flags, bool isEncoder, Guid codecSubtype)
    {
        try
        {
            var typeInfo = new MfPlatform.MFT_REGISTER_TYPE_INFO
            {
                guidMajorType = MfPlatform.MFMediaType_Video,
                guidSubtype = codecSubtype
            };
            IntPtr* ppAct = null;
            uint count = 0;
            int hr = MfPlatform.MFTEnumEx(
                category,
                flags,
                isEncoder ? null : &typeInfo,
                isEncoder ? &typeInfo : null,
                out ppAct,
                out count);
            if (ppAct != null)
            {
                for (uint i = 0; i < count; i++)
                {
                    IntPtr p = ppAct[i];
                    MfPlatform.SafeRelease(ref p);
                }
                Marshal.FreeCoTaskMem((IntPtr)ppAct);
            }
            return hr >= 0 && count > 0;
        }
        catch
        {
            return false;
        }
    }
}

internal sealed unsafe class D3D11VideoColorConverter : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly bool _ownsDevice;
    private ID3D11VideoDevice? _videoDevice;
    private ID3D11VideoContext? _videoContext;
    private const int Nv12PoolSize = 4;
    private ID3D11VideoProcessorEnumerator? _vpEnum;
    private ID3D11VideoProcessor? _vp;
    private ID3D11Texture2D? _bgraUploadTex;
    private readonly ID3D11Texture2D?[] _nv12Pool = new ID3D11Texture2D?[Nv12PoolSize];
    private readonly ID3D11VideoProcessorOutputView?[] _nv12Views = new ID3D11VideoProcessorOutputView?[Nv12PoolSize];
    private int _nv12PoolIdx;
    private ID3D11VideoProcessorInputView? _bgraInputView;
    private ID3D11Texture2D? _cachedInputTexRef;
    private ID3D11VideoProcessorInputView? _cachedExternalInputView;
    private ID3D11Texture2D? _bgraOutTex;
    private ID3D11Texture2D? _bgraReadbackStaging;
    private ID3D11VideoProcessorOutputView? _bgraOutputView;
    private readonly struct CachedNv12InputView
    {
        public readonly IntPtr TexPtr;
        public readonly uint SubresourceIndex;
        public readonly ID3D11VideoProcessorInputView View;
        public CachedNv12InputView(IntPtr texPtr, uint subresourceIndex, ID3D11VideoProcessorInputView view)
        {
            TexPtr = texPtr;
            SubresourceIndex = subresourceIndex;
            View = view;
        }
    }
    private readonly List<CachedNv12InputView> _nv12ReadbackInputViews = new(16);
    private int _srcWidth;
    private int _srcHeight;
    private int _width;
    private int _height;
    private bool _disposed;

    public ID3D11Device Device => _device;
    public ID3D11DeviceContext Context => _context;
    public bool IsHardwareVideoProcessorAvailable => _vp != null;

    private D3D11VideoColorConverter(ID3D11Device device, ID3D11DeviceContext context, bool ownsDevice)
    {
        _device = device;
        _context = context;
        _ownsDevice = ownsDevice;
        using var mt = _device.QueryInterfaceOrNull<ID3D11Multithread>();
        mt?.SetMultithreadProtected(true);
        _videoDevice = _device.QueryInterfaceOrNull<ID3D11VideoDevice>();
        _videoContext = _context.QueryInterfaceOrNull<ID3D11VideoContext>();
    }

    public static D3D11VideoColorConverter? TryCreate(ID3D11Device? existingDevice = null, ID3D11DeviceContext? existingContext = null)
    {
        try
        {
            if (existingDevice != null && existingContext != null)
            {
                return new D3D11VideoColorConverter(existingDevice, existingContext, ownsDevice: false);
            }

            var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 };
            if (D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport, levels, out ID3D11Device? dev, out ID3D11DeviceContext? ctx).Failure)
            {
                if (D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels, out dev, out ctx).Failure)
                    return null;
            }
            if (dev == null || ctx == null)
            {
                dev?.Dispose();
                ctx?.Dispose();
                return null;
            }
            return new D3D11VideoColorConverter(dev, ctx, ownsDevice: true);
        }
        catch
        {
            return null;
        }
    }

    public bool EnsureVideoProcessor(int width, int height) => EnsureVideoProcessor(width, height, width, height);

    public bool EnsureVideoProcessor(int srcWidth, int srcHeight, int dstWidth, int dstHeight)
    {
        if (_videoDevice == null || _videoContext == null) return false;
        int sw = Math.Max(2, srcWidth & ~1);
        int sh = Math.Max(2, srcHeight & ~1);
        int dw = Math.Max(2, dstWidth & ~1);
        int dh = Math.Max(2, dstHeight & ~1);
        if (_vp != null && _srcWidth == sw && _srcHeight == sh && _width == dw && _height == dh) return true;

        ReleaseSizeResources();
        _srcWidth = sw;
        _srcHeight = sh;
        _width = dw;
        _height = dh;

        try
        {
            var desc = new VideoProcessorContentDescription
            {
                InputFrameFormat = VideoFrameFormat.Progressive,
                InputFrameRate = new Rational(60, 1),
                InputWidth = (uint)sw,
                InputHeight = (uint)sh,
                OutputFrameRate = new Rational(60, 1),
                OutputWidth = (uint)dw,
                OutputHeight = (uint)dh,
                Usage = VideoUsage.OptimalSpeed
            };
            _videoDevice.CreateVideoProcessorEnumerator(ref desc, out _vpEnum).CheckError();
            _vpEnum!.CheckVideoProcessorFormat(Format.B8G8R8A8_UNorm, out var bgraSupport).CheckError();
            _vpEnum.CheckVideoProcessorFormat(Format.NV12, out var nv12Support).CheckError();
            if ((bgraSupport & VideoProcessorFormatSupport.Input) == 0 || (nv12Support & VideoProcessorFormatSupport.Output) == 0)
            {
                ReleaseSizeResources();
                return false;
            }

            _videoDevice.CreateVideoProcessor(_vpEnum, 0, out _vp).CheckError();
            return _vp != null;
        }
        catch
        {
            ReleaseSizeResources();
            return false;
        }
    }

    public ID3D11Texture2D? ConvertBgraToNv12Gpu(ID3D11Texture2D? gpuBgraTex, IntPtr cpuBgraPtr, int cpuStride, int srcW, int srcH) =>
        ConvertBgraToNv12Gpu(gpuBgraTex, cpuBgraPtr, cpuStride, srcW, srcH, srcW, srcH);

    public ID3D11Texture2D? ConvertBgraToNv12Gpu(ID3D11Texture2D? gpuBgraTex, IntPtr cpuBgraPtr, int cpuStride, int srcW, int srcH, int dstW, int dstH)
    {
        if (!EnsureVideoProcessor(srcW, srcH, dstW, dstH) || _vp == null || _vpEnum == null || _videoDevice == null || _videoContext == null)
            return null;

        try
        {
            int slot = _nv12PoolIdx;
            _nv12PoolIdx = (_nv12PoolIdx + 1) % Nv12PoolSize;

            if (_nv12Pool[slot] == null || _nv12Views[slot] == null)
            {
                _nv12Views[slot]?.Dispose();
                _nv12Views[slot] = null;
                _nv12Pool[slot]?.Dispose();
                _nv12Pool[slot] = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)_width,
                    Height = (uint)_height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.NV12,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                });
                _videoDevice.CreateVideoProcessorOutputView(_nv12Pool[slot]!, _vpEnum, new VideoProcessorOutputViewDescription
                {
                    ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
                    Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 }
                }, out _nv12Views[slot]).CheckError();
            }

            ID3D11VideoProcessorInputView? inView;
            if (gpuBgraTex != null)
            {
                if (!ReferenceEquals(_cachedInputTexRef, gpuBgraTex) || _cachedExternalInputView == null)
                {
                    _cachedExternalInputView?.Dispose();
                    _cachedExternalInputView = null;
                    _videoDevice.CreateVideoProcessorInputView(gpuBgraTex, _vpEnum, new VideoProcessorInputViewDescription
                    {
                        FourCC = 0,
                        ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                        Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 }
                    }, out _cachedExternalInputView).CheckError();
                    _cachedInputTexRef = gpuBgraTex;
                }
                inView = _cachedExternalInputView;
            }
            else
            {
                if (cpuBgraPtr == IntPtr.Zero) return null;
                if (_bgraUploadTex == null)
                {
                    _bgraUploadTex = _device.CreateTexture2D(new Texture2DDescription
                    {
                        Width = (uint)_srcWidth,
                        Height = (uint)_srcHeight,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.B8G8R8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
                    });
                    _videoDevice.CreateVideoProcessorInputView(_bgraUploadTex, _vpEnum, new VideoProcessorInputViewDescription
                    {
                        FourCC = 0,
                        ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                        Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 }
                    }, out _bgraInputView).CheckError();
                }

                int rowPitch = cpuStride > 0 ? cpuStride : srcW * 4;
                _context.UpdateSubresource(_bgraUploadTex, 0, new Box(0, 0, 0, _srcWidth, _srcHeight, 1), cpuBgraPtr, (uint)rowPitch, 0);
                inView = _bgraInputView;
            }

            var nv12OutView = _nv12Views[slot];
            if (inView == null || nv12OutView == null) return null;

            _videoContext.VideoProcessorSetStreamFrameFormat(_vp, 0, VideoFrameFormat.Progressive);
            _videoContext.VideoProcessorSetStreamColorSpace(_vp, 0, new VideoProcessorColorSpace { Usage = 0, RGB_Range = 0, YCbCr_Matrix = 1 /* BT.709 */, Nominal_Range = 2 /* 0..255 */ });
            _videoContext.VideoProcessorSetOutputColorSpace(_vp, new VideoProcessorColorSpace { Usage = 0, RGB_Range = 0, YCbCr_Matrix = 1 /* BT.709 */, Nominal_Range = 1 /* 16..235 */ });
            _videoContext.VideoProcessorSetStreamSourceRect(_vp, 0, true, new RawRect(0, 0, _srcWidth, _srcHeight));
            _videoContext.VideoProcessorSetStreamDestRect(_vp, 0, true, new RawRect(0, 0, _width, _height));
            _videoContext.VideoProcessorSetOutputTargetRect(_vp, true, new RawRect(0, 0, _width, _height));

            var stream = new VideoProcessorStream { Enable = true, InputSurface = inView };
            _videoContext.VideoProcessorBlt(_vp, nv12OutView, 0, 1, new[] { stream });
            return _nv12Pool[slot];
        }
        catch
        {
            return null;
        }
    }

    public bool ConvertNv12GpuToCpuBgra(ID3D11Texture2D nv12Tex, int subresourceIndex, byte* dstBgra, int dstStride, int width, int height)
    {
        if (!EnsureVideoProcessor(width, height) || _vp == null || _vpEnum == null || _videoDevice == null || _videoContext == null)
            return false;

        try
        {
            if (_bgraOutTex == null)
            {
                _bgraOutTex = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)_width,
                    Height = (uint)_height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                });
                _bgraReadbackStaging = _device.CreateTexture2D(new Texture2DDescription
                {
                    Width = (uint)_width,
                    Height = (uint)_height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging,
                    BindFlags = BindFlags.None,
                    CPUAccessFlags = CpuAccessFlags.Read,
                });
                _videoDevice.CreateVideoProcessorOutputView(_bgraOutTex, _vpEnum, new VideoProcessorOutputViewDescription
                {
                    ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
                    Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 }
                }, out _bgraOutputView).CheckError();
            }

            IntPtr texPtr = nv12Tex.NativePointer;
            uint subIdx = (uint)subresourceIndex;
            ID3D11VideoProcessorInputView? inRes = null;
            for (int i = 0; i < _nv12ReadbackInputViews.Count; i++)
            {
                var entry = _nv12ReadbackInputViews[i];
                if (entry.TexPtr == texPtr && entry.SubresourceIndex == subIdx)
                {
                    inRes = entry.View;
                    break;
                }
            }
            if (inRes == null)
            {
                if (_nv12ReadbackInputViews.Count >= 16)
                {
                    _nv12ReadbackInputViews[0].View.Dispose();
                    _nv12ReadbackInputViews.RemoveAt(0);
                }
                _videoDevice.CreateVideoProcessorInputView(nv12Tex, _vpEnum, new VideoProcessorInputViewDescription
                {
                    FourCC = 0,
                    ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                    Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = subIdx }
                }, out inRes).CheckError();
                _nv12ReadbackInputViews.Add(new CachedNv12InputView(texPtr, subIdx, inRes!));
            }

            _videoContext.VideoProcessorSetStreamFrameFormat(_vp, 0, VideoFrameFormat.Progressive);
            _videoContext.VideoProcessorSetStreamColorSpace(_vp, 0, new VideoProcessorColorSpace { Usage = 0, RGB_Range = 0, YCbCr_Matrix = 1 /* BT.709 */, Nominal_Range = 1 /* 16..235 */ });
            _videoContext.VideoProcessorSetOutputColorSpace(_vp, new VideoProcessorColorSpace { Usage = 0, RGB_Range = 0, YCbCr_Matrix = 1 /* BT.709 */, Nominal_Range = 2 /* 0..255 */ });
            _videoContext.VideoProcessorSetStreamSourceRect(_vp, 0, true, new RawRect(0, 0, _width, _height));
            _videoContext.VideoProcessorSetStreamDestRect(_vp, 0, true, new RawRect(0, 0, _width, _height));
            _videoContext.VideoProcessorSetOutputTargetRect(_vp, true, new RawRect(0, 0, _width, _height));

            var stream = new VideoProcessorStream { Enable = true, InputSurface = inRes };
            _videoContext.VideoProcessorBlt(_vp, _bgraOutputView!, 0, 1, new[] { stream });
            _context.CopyResource(_bgraReadbackStaging!, _bgraOutTex!);

            var map = _context.Map(_bgraReadbackStaging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                int copyRowBytes = Math.Min(width, _width) * 4;
                int copyRows = Math.Min(height, _height);
                byte* src = (byte*)map.DataPointer;
                if (map.RowPitch == dstStride && copyRowBytes == dstStride)
                {
                    Buffer.MemoryCopy(src, dstBgra, (long)dstStride * copyRows, (long)dstStride * copyRows);
                }
                else
                {
                    for (int row = 0; row < copyRows; row++)
                    {
                        Buffer.MemoryCopy(src + (long)row * map.RowPitch, dstBgra + (long)row * dstStride, copyRowBytes, copyRowBytes);
                    }
                }
            }
            finally
            {
                _context.Unmap(_bgraReadbackStaging!, 0);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryCreateSharedBgraTarget(
        int width,
        int height,
        out ID3D11Texture2D? texture,
        out ID3D11VideoProcessorOutputView? outputView,
        out IntPtr sharedHandle)
    {
        texture = null;
        outputView = null;
        sharedHandle = IntPtr.Zero;
        if (!EnsureVideoProcessor(width, height) || _vpEnum == null || _videoDevice == null)
            return false;

        try
        {
            texture = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)_width,
                Height = (uint)_height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                MiscFlags = ResourceOptionFlags.Shared,
            });

            using (var dxgiRes = texture.QueryInterface<IDXGIResource>())
            {
                sharedHandle = dxgiRes.SharedHandle;
            }
            if (sharedHandle == IntPtr.Zero)
            {
                texture.Dispose();
                texture = null;
                return false;
            }

            _videoDevice.CreateVideoProcessorOutputView(texture, _vpEnum, new VideoProcessorOutputViewDescription
            {
                ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
                Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 }
            }, out outputView).CheckError();

            return outputView != null;
        }
        catch
        {
            outputView?.Dispose();
            outputView = null;
            texture?.Dispose();
            texture = null;
            sharedHandle = IntPtr.Zero;
            return false;
        }
    }

    public bool ConvertNv12GpuToSharedBgraOutput(
        ID3D11Texture2D nv12Tex,
        int subresourceIndex,
        ID3D11VideoProcessorOutputView targetOutView,
        int width,
        int height)
    {
        if (!EnsureVideoProcessor(width, height) || _vp == null || _vpEnum == null || _videoDevice == null || _videoContext == null)
            return false;

        try
        {
            IntPtr texPtr = nv12Tex.NativePointer;
            uint subIdx = (uint)subresourceIndex;
            ID3D11VideoProcessorInputView? inRes = null;
            for (int i = 0; i < _nv12ReadbackInputViews.Count; i++)
            {
                var entry = _nv12ReadbackInputViews[i];
                if (entry.TexPtr == texPtr && entry.SubresourceIndex == subIdx)
                {
                    inRes = entry.View;
                    break;
                }
            }
            if (inRes == null)
            {
                if (_nv12ReadbackInputViews.Count >= 16)
                {
                    _nv12ReadbackInputViews[0].View.Dispose();
                    _nv12ReadbackInputViews.RemoveAt(0);
                }
                _videoDevice.CreateVideoProcessorInputView(nv12Tex, _vpEnum, new VideoProcessorInputViewDescription
                {
                    FourCC = 0,
                    ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                    Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = subIdx }
                }, out inRes).CheckError();
                _nv12ReadbackInputViews.Add(new CachedNv12InputView(texPtr, subIdx, inRes!));
            }

            _videoContext.VideoProcessorSetStreamFrameFormat(_vp, 0, VideoFrameFormat.Progressive);
            _videoContext.VideoProcessorSetStreamColorSpace(_vp, 0, new VideoProcessorColorSpace { Usage = 0, RGB_Range = 0, YCbCr_Matrix = 1 /* BT.709 */, Nominal_Range = 1 /* 16..235 */ });
            _videoContext.VideoProcessorSetOutputColorSpace(_vp, new VideoProcessorColorSpace { Usage = 0, RGB_Range = 0, YCbCr_Matrix = 1 /* BT.709 */, Nominal_Range = 2 /* 0..255 */ });
            _videoContext.VideoProcessorSetStreamSourceRect(_vp, 0, true, new RawRect(0, 0, _width, _height));
            _videoContext.VideoProcessorSetStreamDestRect(_vp, 0, true, new RawRect(0, 0, _width, _height));
            _videoContext.VideoProcessorSetOutputTargetRect(_vp, true, new RawRect(0, 0, _width, _height));

            var stream = new VideoProcessorStream { Enable = true, InputSurface = inRes };
            _videoContext.VideoProcessorBlt(_vp, targetOutView, 0, 1, new[] { stream });
            _context.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ReleaseSizeResources()
    {
        _cachedExternalInputView?.Dispose(); _cachedExternalInputView = null;
        _cachedInputTexRef = null;
        _bgraInputView?.Dispose(); _bgraInputView = null;
        for (int i = 0; i < Nv12PoolSize; i++)
        {
            _nv12Views[i]?.Dispose(); _nv12Views[i] = null;
            _nv12Pool[i]?.Dispose(); _nv12Pool[i] = null;
        }
        _nv12PoolIdx = 0;
        _bgraOutputView?.Dispose(); _bgraOutputView = null;
        for (int i = 0; i < _nv12ReadbackInputViews.Count; i++)
        {
            _nv12ReadbackInputViews[i].View.Dispose();
        }
        _nv12ReadbackInputViews.Clear();
        _bgraUploadTex?.Dispose(); _bgraUploadTex = null;
        _bgraOutTex?.Dispose(); _bgraOutTex = null;
        _bgraReadbackStaging?.Dispose(); _bgraReadbackStaging = null;
        _vp?.Dispose(); _vp = null;
        _vpEnum?.Dispose(); _vpEnum = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseSizeResources();
        _videoContext?.Dispose(); _videoContext = null;
        _videoDevice?.Dispose(); _videoDevice = null;
        if (_ownsDevice)
        {
            _context.Dispose();
            _device.Dispose();
        }
    }
}

internal sealed unsafe class MfHardwareVideoEncoder : IDisposable
{
    private IntPtr _activate;
    private IntPtr _mft;
    private IntPtr _eventGen;
    private IntPtr _codecApi;
    private IntPtr _dxgiMgr;
    private D3D11VideoColorConverter? _converter;
    private uint _inId;
    private uint _outId;
    private bool _isAsync;
    private bool _providesSamples;
    private uint _outBufMinSize;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private uint _currentBitrate;
    private long _sampleTime100Ns;
    private readonly long _frameDuration100Ns;
    private byte[]? _spsPpsHeader;
    private byte[]? _cpuNv12Scratch;
    private byte[]? _cpuScaledBgraScratch;
    private int _pendingInputRequests;
    private readonly Queue<(byte[] Buf, int Len, bool IsKey)> _pendingOutputs = new();
    private int _quality;
    private bool _disposed;

    public VideoCodecKind CodecKind { get; }
    public int EncodedWidth => _width;
    public int EncodedHeight => _height;
    public bool SupportsGpuInput => _dxgiMgr != IntPtr.Zero && _converter != null && _converter.IsHardwareVideoProcessorAvailable;

    private MfHardwareVideoEncoder(VideoCodecKind kind, int width, int height, int fps, uint bitrateBps, int quality)
    {
        CodecKind = kind;
        _width = Math.Max(2, width & ~1);
        _height = Math.Max(2, height & ~1);
        _fps = Math.Clamp(fps, 1, 120);
        _currentBitrate = bitrateBps;
        _quality = Math.Clamp(quality, 10, 100);
        _frameDuration100Ns = 10_000_000L / _fps;
    }

    public static MfHardwareVideoEncoder? TryCreate(
        VideoCodecKind kind,
        int width,
        int height,
        int fps,
        uint bitrateBps,
        ID3D11Device? sharedDevice = null,
        ID3D11DeviceContext? sharedContext = null,
        int quality = 70)
    {
        if (!MfPlatform.EnsureInitialized()) return null;

        var enc = new MfHardwareVideoEncoder(kind, width, height, fps, bitrateBps, quality);
        if (enc.Initialize(sharedDevice, sharedContext))
            return enc;

        enc.Dispose();
        return null;
    }

    private bool Initialize(ID3D11Device? sharedDevice, ID3D11DeviceContext? sharedContext)
    {
        try
        {
            Guid subtype = CodecKind == VideoCodecKind.Hevc ? MfPlatform.MFVideoFormat_HEVC : MfPlatform.MFVideoFormat_H264;
            var outTypeInfo = new MfPlatform.MFT_REGISTER_TYPE_INFO
            {
                guidMajorType = MfPlatform.MFMediaType_Video,
                guidSubtype = subtype
            };

            IntPtr* ppAct = null;
            uint count = 0;
            int hr = MfPlatform.MFTEnumEx(
                MfPlatform.MFT_CATEGORY_VIDEO_ENCODER,
                MfPlatform.MFT_ENUM_FLAG_HARDWARE | MfPlatform.MFT_ENUM_FLAG_SORTANDFILTER,
                null,
                &outTypeInfo,
                out ppAct,
                out count);
            if (hr < 0 || count == 0 || ppAct == null) return false;

            try
            {
                for (uint i = 0; i < count; i++)
                {
                    IntPtr cand = ppAct[i];
                    if (cand == IntPtr.Zero) continue;
                    if (TryBindCandidate(cand, subtype, sharedDevice, sharedContext))
                    {
                        _activate = cand;
                        ppAct[i] = IntPtr.Zero;
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                for (uint i = 0; i < count; i++)
                {
                    IntPtr p = ppAct[i];
                    MfPlatform.SafeRelease(ref p);
                }
                Marshal.FreeCoTaskMem((IntPtr)ppAct);
            }
        }
        catch
        {
            return false;
        }
    }

    private bool TryBindCandidate(IntPtr activate, Guid codecSubtype, ID3D11Device? sharedDevice, ID3D11DeviceContext? sharedContext)
    {
        IntPtr mft = IntPtr.Zero;
        IntPtr attrs = IntPtr.Zero;
        IntPtr evGen = IntPtr.Zero;
        IntPtr codecApi = IntPtr.Zero;
        IntPtr dxgiMgr = IntPtr.Zero;
        IntPtr inType = IntPtr.Zero;
        IntPtr outType = IntPtr.Zero;
        D3D11VideoColorConverter? converter = null;

        try
        {
            Guid iidTransform = MfPlatform.IID_IMFTransform;
            if (MfPlatform.ActivateObject(activate, ref iidTransform, out mft) < 0 || mft == IntPtr.Zero)
                return false;

            bool isAsync = false;
            if (MfPlatform.MftGetAttributes(mft, out attrs) >= 0 && attrs != IntPtr.Zero)
            {
                var lowLatKey = MfPlatform.MF_LOW_LATENCY;
                MfPlatform.AttrSetUInt32(attrs, ref lowLatKey, 1);

                var asyncKey = MfPlatform.MF_TRANSFORM_ASYNC;
                if (MfPlatform.AttrGetUInt32(attrs, ref asyncKey, out uint asyncVal) >= 0 && asyncVal != 0)
                {
                    isAsync = true;
                    var unlockKey = MfPlatform.MF_TRANSFORM_ASYNC_UNLOCK;
                    if (MfPlatform.AttrSetUInt32(attrs, ref unlockKey, 1) < 0)
                        return false;
                }
            }

            if (isAsync)
            {
                var iidEv = MfPlatform.IID_IMFMediaEventGenerator;
                if (MfPlatform.QueryInterface(mft, ref iidEv, out evGen) < 0 || evGen == IntPtr.Zero)
                    return false;
            }

            MfPlatform.GetStreamIdsBestEffort(mft, out uint inId, out uint outId);

            converter = D3D11VideoColorConverter.TryCreate(sharedDevice, sharedContext);
            if (converter != null && attrs != IntPtr.Zero)
            {
                var d3dKey = MfPlatform.MF_SA_D3D11_AWARE;
                if (MfPlatform.AttrGetUInt32(attrs, ref d3dKey, out uint d3dAware) >= 0 && d3dAware != 0)
                {
                    if (MfPlatform.MFCreateDXGIDeviceManager(out uint resetToken, out dxgiMgr) >= 0 && dxgiMgr != IntPtr.Zero)
                    {
                        if (MfPlatform.DxgiDeviceManagerResetDevice(dxgiMgr, converter.Device.NativePointer, resetToken) >= 0)
                        {
                            MfPlatform.MftProcessMessage(mft, MfPlatform.MFT_MESSAGE_SET_D3D_MANAGER, (UIntPtr)(void*)dxgiMgr);
                        }
                        else
                        {
                            MfPlatform.SafeRelease(ref dxgiMgr);
                        }
                    }
                }
            }

            var iidCodecApi = MfPlatform.IID_ICodecAPI;
            if (MfPlatform.QueryInterface(mft, ref iidCodecApi, out codecApi) >= 0 && codecApi != IntPtr.Zero)
            {
                ConfigureCodecApi(codecApi, _currentBitrate, _fps, _quality);
            }

            if (!TryNegotiateEncoderTypes(mft, inId, outId, codecSubtype, includeColorMetadata: true, out outType, out inType))
            {
                MfPlatform.SafeRelease(ref inType);
                MfPlatform.SafeRelease(ref outType);
                if (!TryNegotiateEncoderTypes(mft, inId, outId, codecSubtype, includeColorMetadata: false, out outType, out inType))
                    return false;
            }

            if (codecApi != IntPtr.Zero)
            {
                ConfigureCodecApi(codecApi, _currentBitrate, _fps, _quality);
            }

            if (MfPlatform.MftGetOutputStreamInfo(mft, outId, out var osi) < 0) return false;
            if (MfPlatform.MftProcessMessage(mft, MfPlatform.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, UIntPtr.Zero) < 0) return false;
            if (MfPlatform.MftProcessMessage(mft, MfPlatform.MFT_MESSAGE_NOTIFY_START_OF_STREAM, UIntPtr.Zero) < 0) return false;

            // Probe GPU VideoProcessor availability on this converter
            converter?.EnsureVideoProcessor(_width, _height, _width, _height);

            // Cache sequence header if exposed on negotiated output type
            if (MfPlatform.MftGetOutputCurrentType(mft, outId, out IntPtr curOutType) >= 0 && curOutType != IntPtr.Zero)
            {
                TryExtractSequenceHeader(curOutType);
                MfPlatform.SafeRelease(ref curOutType);
            }

            _mft = mft; mft = IntPtr.Zero;
            _eventGen = evGen; evGen = IntPtr.Zero;
            _codecApi = codecApi; codecApi = IntPtr.Zero;
            _dxgiMgr = dxgiMgr; dxgiMgr = IntPtr.Zero;
            _converter = converter; converter = null;
            _inId = inId;
            _outId = outId;
            _isAsync = isAsync;
            _providesSamples = (osi.dwFlags & (MfPlatform.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MfPlatform.MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
            _outBufMinSize = Math.Max(osi.cbSize, (uint)(_width * _height));
            return true;
        }
        finally
        {
            MfPlatform.SafeRelease(ref inType);
            MfPlatform.SafeRelease(ref outType);
            MfPlatform.SafeRelease(ref attrs);
            MfPlatform.SafeRelease(ref codecApi);
            MfPlatform.SafeRelease(ref evGen);
            MfPlatform.SafeRelease(ref mft);
            MfPlatform.SafeRelease(ref dxgiMgr);
            converter?.Dispose();
            if (_mft == IntPtr.Zero)
            {
                try { MfPlatform.ActivateShutdownObject(activate); } catch { }
            }
        }
    }

    private bool TryNegotiateEncoderTypes(
        IntPtr mft,
        uint inId,
        uint outId,
        Guid codecSubtype,
        bool includeColorMetadata,
        out IntPtr outType,
        out IntPtr inType)
    {
        outType = BuildVideoMediaType(codecSubtype, _width, _height, _fps, _currentBitrate, CodecKind, includeColorMetadata);
        inType = BuildVideoMediaType(MfPlatform.MFVideoFormat_NV12, _width, _height, _fps, 0, CodecKind, includeColorMetadata);
        if (outType == IntPtr.Zero || inType == IntPtr.Zero) return false;

        int hrOut = MfPlatform.MftSetOutputType(mft, outId, outType, 0);
        if (hrOut == MfPlatform.MF_E_TRANSFORM_TYPE_NOT_SET)
        {
            if (MfPlatform.MftSetInputType(mft, inId, inType, 0) < 0) return false;
            if (MfPlatform.MftSetOutputType(mft, outId, outType, 0) < 0) return false;
            if (MfPlatform.MftSetInputType(mft, inId, inType, 0) < 0) return false;
            return true;
        }
        if (hrOut >= 0)
        {
            return MfPlatform.MftSetInputType(mft, inId, inType, 0) >= 0;
        }
        return false;
    }

    private static void ConfigureCodecApi(IntPtr codecApi, uint bitrateBps, int fps, int quality)
    {
        var apiLowLat = MfPlatform.CODECAPI_AVLowLatencyMode;
        var valBool = MfPlatform.CodecApiVariant.FromBool(true);
        MfPlatform.CodecApiSetValue(codecApi, ref apiLowLat, ref valBool);

        var apiBFrames = MfPlatform.CODECAPI_AVEncMPVDefaultBPictureCount;
        var valZero = MfPlatform.CodecApiVariant.FromUInt32(0);
        MfPlatform.CodecApiSetValue(codecApi, ref apiBFrames, ref valZero);

        var apiRc = MfPlatform.CODECAPI_AVEncCommonRateControlMode;
        var valRc = MfPlatform.CodecApiVariant.FromUInt32(4 /* LowDelayVBR */);
        if (MfPlatform.CodecApiSetValue(codecApi, ref apiRc, ref valRc) < 0)
        {
            valRc = MfPlatform.CodecApiVariant.FromUInt32(0 /* CBR */);
            if (MfPlatform.CodecApiSetValue(codecApi, ref apiRc, ref valRc) < 0)
            {
                valRc = MfPlatform.CodecApiVariant.FromUInt32(1 /* PeakConstrainedVBR */);
                MfPlatform.CodecApiSetValue(codecApi, ref apiRc, ref valRc);
            }
        }

        var apiBitrate = MfPlatform.CODECAPI_AVEncCommonMeanBitRate;
        var valBps = MfPlatform.CodecApiVariant.FromUInt32(bitrateBps);
        MfPlatform.CodecApiSetValue(codecApi, ref apiBitrate, ref valBps);

        var apiMaxBitrate = MfPlatform.CODECAPI_AVEncCommonMaxBitRate;
        var valMaxBps = MfPlatform.CodecApiVariant.FromUInt32((uint)Math.Min(uint.MaxValue, (long)bitrateBps * 3 / 2));
        MfPlatform.CodecApiSetValue(codecApi, ref apiMaxBitrate, ref valMaxBps);

        var apiGop = MfPlatform.CODECAPI_AVEncMPVGOPSize;
        var valGop = MfPlatform.CodecApiVariant.FromUInt32((uint)Math.Clamp(fps * 4, 30, 480));
        MfPlatform.CodecApiSetValue(codecApi, ref apiGop, ref valGop);

        ApplyQualityAndQpBounds(codecApi, quality);
    }

    private static void ApplyQualityAndQpBounds(IntPtr codecApi, int quality)
    {
        int q = Math.Clamp(quality, 10, 100);
        try
        {
            // Keep LowDelayVBR + CODECAPI_AVEncCommonMeanBitRate in control on continuous motion:
            // tight MaxQP (e.g. 27) or CommonQuality overrides at q=70 inflate 1080p P-frames 4-6x
            // and saturate 10-20 Mbps WAN links. Use gentle MinQP for sharp UI detail when bitrate
            // allows, and keep MaxQP open (46-51) below q=90 so bitrate budgets are strictly honored.
            uint minQp = (uint)Math.Clamp(20 - (q / 10), 10, 18);
            uint maxQp = q >= 90
                ? (uint)Math.Clamp(44 - ((q - 90) * 8 / 10), 36, 44)
                : (uint)Math.Clamp(51 - Math.Max(0, q - 70) / 3, 46, 51);

            var apiMinQp = MfPlatform.CODECAPI_AVEncVideoMinQP;
            var valMinQp = MfPlatform.CodecApiVariant.FromUInt32(minQp);
            MfPlatform.CodecApiSetValue(codecApi, ref apiMinQp, ref valMinQp);

            var apiMaxQp = MfPlatform.CODECAPI_AVEncVideoMaxQP;
            var valMaxQp = MfPlatform.CodecApiVariant.FromUInt32(maxQp);
            MfPlatform.CodecApiSetValue(codecApi, ref apiMaxQp, ref valMaxQp);

            if (q >= 90)
            {
                var apiQual = MfPlatform.CODECAPI_AVEncCommonQuality;
                var valQual = MfPlatform.CodecApiVariant.FromUInt32((uint)q);
                MfPlatform.CodecApiSetValue(codecApi, ref apiQual, ref valQual);
            }
        }
        catch { }
    }

    private static IntPtr BuildVideoMediaType(Guid subtype, int width, int height, int fps, uint avgBitrate, VideoCodecKind kind, bool includeColorMetadata = true)
    {
        if (MfPlatform.MFCreateMediaType(out IntPtr type) < 0 || type == IntPtr.Zero) return IntPtr.Zero;
        Guid kMajor = MfPlatform.MF_MT_MAJOR_TYPE, vMajor = MfPlatform.MFMediaType_Video;
        Guid kSub = MfPlatform.MF_MT_SUBTYPE, vSub = subtype;
        Guid kSize = MfPlatform.MF_MT_FRAME_SIZE;
        Guid kRate = MfPlatform.MF_MT_FRAME_RATE;
        Guid kPar = MfPlatform.MF_MT_PIXEL_ASPECT_RATIO;
        Guid kInterlace = MfPlatform.MF_MT_INTERLACE_MODE;

        MfPlatform.AttrSetGuid(type, ref kMajor, ref vMajor);
        MfPlatform.AttrSetGuid(type, ref kSub, ref vSub);
        MfPlatform.AttrSetUInt64(type, ref kSize, MfPlatform.PackUInt64(width, height));
        MfPlatform.AttrSetUInt64(type, ref kRate, MfPlatform.PackUInt64(fps, 1));
        MfPlatform.AttrSetUInt64(type, ref kPar, MfPlatform.PackUInt64(1, 1));
        MfPlatform.AttrSetUInt32(type, ref kInterlace, 2 /* MFVideoInterlace_Progressive */);

        if (includeColorMetadata)
        {
            Guid kMatrix = MfPlatform.MF_MT_YUV_MATRIX;
            Guid kRange = MfPlatform.MF_MT_VIDEO_NOMINAL_RANGE;
            Guid kPrim = MfPlatform.MF_MT_VIDEO_PRIMARIES;
            Guid kTrans = MfPlatform.MF_MT_TRANSFER_FUNCTION;
            MfPlatform.AttrSetUInt32(type, ref kMatrix, MfPlatform.MFVideoTransferMatrix_BT709);
            MfPlatform.AttrSetUInt32(type, ref kRange, MfPlatform.MFNominalRange_16_235);
            MfPlatform.AttrSetUInt32(type, ref kPrim, MfPlatform.MFVideoPrimaries_BT709);
            MfPlatform.AttrSetUInt32(type, ref kTrans, MfPlatform.MFVideoTransFunc_709);
        }

        if (avgBitrate > 0)
        {
            Guid kBitrate = MfPlatform.MF_MT_AVG_BITRATE;
            MfPlatform.AttrSetUInt32(type, ref kBitrate, avgBitrate);
            Guid kProf = MfPlatform.MF_MT_MPEG2_PROFILE;
            uint profile = kind == VideoCodecKind.Hevc ? 1u /* Main */ : 77u /* H264 Main */;
            MfPlatform.AttrSetUInt32(type, ref kProf, profile);
        }
        return type;
    }

    private void TryExtractSequenceHeader(IntPtr mediaType)
    {
        var kSeq = MfPlatform.MF_MT_MPEG_SEQUENCE_HEADER;
        if (MfPlatform.AttrGetBlobSize(mediaType, ref kSeq, out uint sz) >= 0 && sz > 0 && sz <= 4096)
        {
            var buf = new byte[sz];
            fixed (byte* p = buf)
            {
                if (MfPlatform.AttrGetBlob(mediaType, ref kSeq, p, sz, out uint actual) >= 0 && actual > 0)
                {
                    _spsPpsHeader = actual == sz ? buf : buf.AsSpan(0, (int)actual).ToArray();
                }
            }
        }
    }

    public void UpdateBitrate(uint bitrateBps)
    {
        if (_disposed || _codecApi == IntPtr.Zero) return;
        if (Math.Abs((long)bitrateBps - _currentBitrate) < Math.Max(200_000L, _currentBitrate / 10)) return;
        _currentBitrate = bitrateBps;
        var apiBitrate = MfPlatform.CODECAPI_AVEncCommonMeanBitRate;
        var val = MfPlatform.CodecApiVariant.FromUInt32(bitrateBps);
        MfPlatform.CodecApiSetValue(_codecApi, ref apiBitrate, ref val);
        var apiMax = MfPlatform.CODECAPI_AVEncCommonMaxBitRate;
        var valMax = MfPlatform.CodecApiVariant.FromUInt32((uint)Math.Min(uint.MaxValue, (long)bitrateBps * 3 / 2));
        MfPlatform.CodecApiSetValue(_codecApi, ref apiMax, ref valMax);
    }

    public void UpdateQuality(int quality)
    {
        int clamped = Math.Clamp(quality, 10, 100);
        if (Volatile.Read(ref _disposed) || _codecApi == IntPtr.Zero || clamped == _quality) return;
        _quality = clamped;
        ApplyQualityAndQpBounds(_codecApi, clamped);
    }

    public bool EncodeFrame(
        ID3D11Texture2D? gpuBgraTexture,
        IntPtr cpuBgraPtr,
        int cpuStride,
        int srcWidth,
        int srcHeight,
        bool forceKeyFrame,
        out byte[]? rentedOutput,
        out int outputLength,
        out bool isKeyFrame) =>
        EncodeFrame(gpuBgraTexture, cpuBgraPtr, cpuStride, srcWidth, srcHeight, forceKeyFrame, out rentedOutput, out outputLength, out isKeyFrame, out _);

    internal bool EncodeFrame(
        ID3D11Texture2D? gpuBgraTexture,
        IntPtr cpuBgraPtr,
        int cpuStride,
        int srcWidth,
        int srcHeight,
        bool forceKeyFrame,
        out byte[]? rentedOutput,
        out int outputLength,
        out bool isKeyFrame,
        out bool needMoreInput)
    {
        rentedOutput = null;
        outputLength = 0;
        isKeyFrame = false;
        needMoreInput = false;
        if (_disposed || _mft == IntPtr.Zero) return false;

        IntPtr inSample = IntPtr.Zero;
        IntPtr inBuffer = IntPtr.Zero;
        try
        {
            if (MfPlatform.MFCreateSample(out inSample) < 0 || inSample == IntPtr.Zero) return false;

            ID3D11Texture2D? nv12Tex = null;
            if (_dxgiMgr != IntPtr.Zero && _converter != null)
            {
                nv12Tex = _converter.ConvertBgraToNv12Gpu(gpuBgraTexture, cpuBgraPtr, cpuStride, srcWidth, srcHeight, _width, _height);
            }

            if (nv12Tex != null)
            {
                Guid iidTex = MfPlatform.IID_ID3D11Texture2D;
                if (MfPlatform.MFCreateDXGISurfaceBuffer(ref iidTex, nv12Tex.NativePointer, 0, 0, out inBuffer) < 0 || inBuffer == IntPtr.Zero)
                    return false;
                MfPlatform.BufferSetCurrentLength(inBuffer, (uint)(_width * _height * 3 / 2));
            }
            else
            {
                if (cpuBgraPtr == IntPtr.Zero || srcWidth <= 0 || srcHeight <= 0)
                    return false;

                int inStride = cpuStride > 0 ? cpuStride : srcWidth * 4;
                byte* bgraSrcPtr = (byte*)cpuBgraPtr;
                if ((srcWidth & ~1) != _width || (srcHeight & ~1) != _height)
                {
                    int scaledBytes = _width * _height * 4;
                    if (_cpuScaledBgraScratch == null || _cpuScaledBgraScratch.Length < scaledBytes)
                        _cpuScaledBgraScratch = GC.AllocateUninitializedArray<byte>(scaledBytes, pinned: true);
                    fixed (byte* pScaled = _cpuScaledBgraScratch)
                    {
                        SimdColorConverter.DownscaleBgraBilinear(bgraSrcPtr, inStride, srcWidth, srcHeight, pScaled, _width * 4, _width, _height);
                    }
                    bgraSrcPtr = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_cpuScaledBgraScratch));
                    inStride = _width * 4;
                }

                int nv12Bytes = _width * _height * 3 / 2;
                if (_cpuNv12Scratch == null || _cpuNv12Scratch.Length < nv12Bytes)
                    _cpuNv12Scratch = GC.AllocateUninitializedArray<byte>(nv12Bytes, pinned: true);

                fixed (byte* pNv12 = _cpuNv12Scratch)
                {
                    SimdColorConverter.BgraToNv12(
                        bgraSrcPtr, inStride,
                        pNv12, _width,
                        pNv12 + _width * _height, _width,
                        _width, _height);

                    if (MfPlatform.MFCreateMemoryBuffer((uint)nv12Bytes, out inBuffer) < 0 || inBuffer == IntPtr.Zero)
                        return false;
                    if (MfPlatform.BufferLock(inBuffer, out byte* dstPtr, out _, out _) < 0)
                        return false;
                    try
                    {
                        Buffer.MemoryCopy(pNv12, dstPtr, nv12Bytes, nv12Bytes);
                    }
                    finally
                    {
                        MfPlatform.BufferUnlock(inBuffer);
                    }
                    MfPlatform.BufferSetCurrentLength(inBuffer, (uint)nv12Bytes);
                }
            }

            MfPlatform.SampleAddBuffer(inSample, inBuffer);
            MfPlatform.SampleSetTime(inSample, _sampleTime100Ns);
            MfPlatform.SampleSetDuration(inSample, _frameDuration100Ns);
            _sampleTime100Ns += _frameDuration100Ns;

            if (forceKeyFrame && _codecApi != IntPtr.Zero)
            {
                var apiKf = MfPlatform.CODECAPI_AVEncVideoForceKeyFrame;
                var val = MfPlatform.CodecApiVariant.FromUInt32(1);
                MfPlatform.CodecApiSetValue(_codecApi, ref apiKf, ref val);
            }

            if (_isAsync)
            {
                return EncodeAsyncStep(inSample, ref rentedOutput, out outputLength, out isKeyFrame, out needMoreInput);
            }
            else
            {
                int hr = MfPlatform.MftProcessInput(_mft, _inId, inSample, 0);
                if (hr < 0) return false;
                DrainOutput(ref rentedOutput, out outputLength, out isKeyFrame, out needMoreInput, out bool fatal);
                return !fatal;
            }
        }
        finally
        {
            MfPlatform.SafeRelease(ref inBuffer);
            MfPlatform.SafeRelease(ref inSample);
        }
    }

    private bool EncodeAsyncStep(IntPtr inSample, ref byte[]? rentedOutput, out int outputLength, out bool isKeyFrame, out bool needMoreInput)
    {
        outputLength = 0;
        isKeyFrame = false;
        needMoreInput = false;
        if (_pendingOutputs.Count > 0)
        {
            var queued = _pendingOutputs.Dequeue();
            rentedOutput = queued.Buf;
            outputLength = queued.Len;
            isKeyFrame = queued.IsKey;
        }

        bool inputFed = false;
        if (_pendingInputRequests > 0)
        {
            _pendingInputRequests--;
            if (MfPlatform.MftProcessInput(_mft, _inId, inSample, 0) < 0) return false;
            inputFed = true;
        }

        long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        while (!Volatile.Read(ref _disposed))
        {
            while (!Volatile.Read(ref _disposed))
            {
                int evHr = MfPlatform.EventGenGetEvent(_eventGen, MfPlatform.MF_EVENT_FLAG_NO_WAIT, out IntPtr ev);
                if (evHr == MfPlatform.MF_E_NO_EVENTS_AVAILABLE || ev == IntPtr.Zero)
                    break;
                if (evHr < 0)
                {
                    if (rentedOutput != null) { ArrayPool<byte>.Shared.Return(rentedOutput); rentedOutput = null; outputLength = 0; }
                    return false;
                }

                uint evType = 0;
                try
                {
                    if (MfPlatform.EventGetType(ev, out evType) < 0)
                    {
                        if (rentedOutput != null) { ArrayPool<byte>.Shared.Return(rentedOutput); rentedOutput = null; outputLength = 0; }
                        return false;
                    }
                }
                finally
                {
                    MfPlatform.SafeRelease(ref ev);
                }

                if (evType == MfPlatform.METransformNeedInput)
                {
                    if (!inputFed)
                    {
                        if (MfPlatform.MftProcessInput(_mft, _inId, inSample, 0) < 0)
                        {
                            if (rentedOutput != null) { ArrayPool<byte>.Shared.Return(rentedOutput); rentedOutput = null; outputLength = 0; }
                            return false;
                        }
                        inputFed = true;
                    }
                    else
                    {
                        _pendingInputRequests++;
                    }
                }
                if (evType == MfPlatform.METransformHaveOutput)
                {
                    byte[]? outBuf = null;
                    if (DrainOutput(ref outBuf, out int outLen, out bool outKey, out _, out bool fatal) && outBuf != null && outLen > 0)
                    {
                        if (rentedOutput == null)
                        {
                            rentedOutput = outBuf;
                            outputLength = outLen;
                            isKeyFrame = outKey;
                        }
                        else
                        {
                            _pendingOutputs.Enqueue((outBuf, outLen, outKey));
                        }
                    }
                    else
                    {
                        if (outBuf != null) ArrayPool<byte>.Shared.Return(outBuf);
                        if (fatal)
                        {
                            if (rentedOutput != null) { ArrayPool<byte>.Shared.Return(rentedOutput); rentedOutput = null; outputLength = 0; }
                            return false;
                        }
                    }
                }
            }

            if (inputFed)
            {
                if (outputLength > 0)
                    return true;

                if (_pendingOutputs.Count > 0)
                {
                    var queued = _pendingOutputs.Dequeue();
                    rentedOutput = queued.Buf;
                    outputLength = queued.Len;
                    isKeyFrame = queued.IsKey;
                    return true;
                }

                if (_pendingInputRequests > 0)
                {
                    needMoreInput = true;
                    return true;
                }
            }

            double elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
            if (elapsedMs >= 60.0 || Volatile.Read(ref _disposed))
            {
                if (inputFed && !Volatile.Read(ref _disposed))
                {
                    needMoreInput = true;
                    return true;
                }
                if (rentedOutput != null) { ArrayPool<byte>.Shared.Return(rentedOutput); rentedOutput = null; outputLength = 0; }
                return false;
            }

            if (elapsedMs < 1.5) Thread.SpinWait(50);
            else Thread.Sleep(1);
        }
        if (rentedOutput != null) { ArrayPool<byte>.Shared.Return(rentedOutput); rentedOutput = null; outputLength = 0; }
        return false;
    }

    private bool DrainOutput(ref byte[]? rentedOutput, out int outputLength, out bool isKeyFrame, out bool needMoreInput, out bool fatal)
    {
        outputLength = 0;
        isKeyFrame = false;
        needMoreInput = false;
        fatal = false;
        Guid expectedSubtype = CodecKind == VideoCodecKind.Hevc ? MfPlatform.MFVideoFormat_HEVC : MfPlatform.MFVideoFormat_H264;

        for (int attempt = 0; attempt < 4; attempt++)
        {
            IntPtr outSample = IntPtr.Zero;
            IntPtr allocSample = IntPtr.Zero;
            IntPtr allocBuf = IntPtr.Zero;
            try
            {
                if (!_providesSamples)
                {
                    if (MfPlatform.MFCreateSample(out allocSample) < 0) { fatal = true; return false; }
                    if (MfPlatform.MFCreateMemoryBuffer(_outBufMinSize, out allocBuf) < 0) { fatal = true; return false; }
                    MfPlatform.SampleAddBuffer(allocSample, allocBuf);
                }

                var odb = new MfPlatform.MFT_OUTPUT_DATA_BUFFER
                {
                    dwStreamID = _outId,
                    pSample = allocSample,
                    dwStatus = 0,
                    pEvents = IntPtr.Zero
                };

                int hr = MfPlatform.MftProcessOutput(_mft, 0, 1, &odb, out _);
                if (odb.pEvents != IntPtr.Zero) MfPlatform.SafeRelease(ref odb.pEvents);

                if (hr == MfPlatform.MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    if (odb.pSample != IntPtr.Zero && odb.pSample != allocSample) MfPlatform.SafeRelease(ref odb.pSample);
                    bool typeSet = false;
                    IntPtr fallbackType = IntPtr.Zero;
                    for (uint idx = 0; idx < 16; idx++)
                    {
                        if (MfPlatform.MftGetOutputAvailableType(_mft, _outId, idx, out IntPtr cand) < 0 || cand == IntPtr.Zero)
                            break;
                        var kSub = MfPlatform.MF_MT_SUBTYPE;
                        if (MfPlatform.AttrGetGuid(cand, ref kSub, out Guid sub) >= 0 && sub == expectedSubtype)
                        {
                            if (MfPlatform.MftSetOutputType(_mft, _outId, cand, 0) >= 0)
                            {
                                TryExtractSequenceHeader(cand);
                                typeSet = true;
                                MfPlatform.SafeRelease(ref cand);
                                break;
                            }
                        }
                        if (fallbackType == IntPtr.Zero) fallbackType = cand;
                        else MfPlatform.SafeRelease(ref cand);
                    }
                    if (!typeSet && fallbackType != IntPtr.Zero)
                    {
                        if (MfPlatform.MftSetOutputType(_mft, _outId, fallbackType, 0) >= 0)
                        {
                            TryExtractSequenceHeader(fallbackType);
                            typeSet = true;
                        }
                    }
                    MfPlatform.SafeRelease(ref fallbackType);

                    if (typeSet && MfPlatform.MftGetOutputStreamInfo(_mft, _outId, out var osi) >= 0)
                    {
                        _providesSamples = (osi.dwFlags & (MfPlatform.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MfPlatform.MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
                        _outBufMinSize = Math.Max(osi.cbSize, (uint)(_width * _height));
                    }
                    if (_isAsync)
                    {
                        // Async MFT consumes one METransformHaveOutput per ProcessOutput; await next event
                        needMoreInput = true;
                        return false;
                    }
                    continue;
                }

                if (hr == MfPlatform.MF_E_TRANSFORM_NEED_MORE_INPUT)
                {
                    if (odb.pSample != IntPtr.Zero && odb.pSample != allocSample) MfPlatform.SafeRelease(ref odb.pSample);
                    needMoreInput = true;
                    return false;
                }

                if (hr < 0)
                {
                    if (odb.pSample != IntPtr.Zero && odb.pSample != allocSample) MfPlatform.SafeRelease(ref odb.pSample);
                    fatal = true;
                    return false;
                }

                outSample = odb.pSample;
                if (outSample == IntPtr.Zero)
                {
                    needMoreInput = true;
                    return false;
                }

                var kClean = MfPlatform.MFSampleExtension_CleanPoint;
                if (MfPlatform.AttrGetUInt32(outSample, ref kClean, out uint cleanVal) >= 0 && cleanVal != 0)
                {
                    isKeyFrame = true;
                }

                IntPtr outBuf = IntPtr.Zero;
                try
                {
                    if (MfPlatform.SampleConvertToContiguousBuffer(outSample, out outBuf) < 0 || outBuf == IntPtr.Zero)
                    {
                        fatal = true;
                        return false;
                    }

                    if (MfPlatform.BufferLock(outBuf, out byte* pSrc, out _, out uint curLen) < 0 || curLen == 0)
                    {
                        needMoreInput = true;
                        return false;
                    }

                    try
                    {
                        var span = new ReadOnlySpan<byte>(pSrc, (int)curLen);
                        if (!isKeyFrame)
                        {
                            isKeyFrame = AnnexBHasIdr(span, CodecKind);
                        }
                        if (isKeyFrame && !AnnexBHasParameterSets(span, CodecKind))
                        {
                            if (_spsPpsHeader != null && _spsPpsHeader.Length > 0)
                            {
                                int total = _spsPpsHeader.Length + (int)curLen;
                                rentedOutput = ArrayPool<byte>.Shared.Rent(total);
                                _spsPpsHeader.CopyTo(rentedOutput, 0);
                                span.CopyTo(rentedOutput.AsSpan(_spsPpsHeader.Length));
                                outputLength = total;
                                return true;
                            }
                        }
                        else if (isKeyFrame && _spsPpsHeader == null)
                        {
                            TryCacheParameterSetsFromAnnexB(span, CodecKind);
                        }

                        rentedOutput = ArrayPool<byte>.Shared.Rent((int)curLen);
                        span.CopyTo(rentedOutput);
                        outputLength = (int)curLen;
                        return true;
                    }
                    finally
                    {
                        MfPlatform.BufferUnlock(outBuf);
                    }
                }
                finally
                {
                    MfPlatform.SafeRelease(ref outBuf);
                }
            }
            finally
            {
                if (outSample != IntPtr.Zero && outSample != allocSample)
                    MfPlatform.SafeRelease(ref outSample);
                MfPlatform.SafeRelease(ref allocBuf);
                MfPlatform.SafeRelease(ref allocSample);
            }
        }

        needMoreInput = true;
        return false;
    }

    private static bool AnnexBHasIdr(ReadOnlySpan<byte> data, VideoCodecKind kind)
    {
        for (int i = 0; i + 4 < data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                int nalIdx = -1;
                if (data[i + 2] == 1) nalIdx = i + 3;
                else if (data[i + 2] == 0 && i + 4 < data.Length && data[i + 3] == 1) nalIdx = i + 4;
                if (nalIdx >= 0 && nalIdx < data.Length)
                {
                    byte b = data[nalIdx];
                    if (kind == VideoCodecKind.H264)
                    {
                        int nalType = b & 0x1F;
                        if (nalType == 5) return true;
                    }
                    else
                    {
                        int nalType = (b >> 1) & 0x3F;
                        if (nalType is 19 or 20) return true;
                    }
                    i = nalIdx;
                }
            }
        }
        return false;
    }

    private static bool AnnexBHasParameterSets(ReadOnlySpan<byte> data, VideoCodecKind kind)
    {
        for (int i = 0; i + 4 < data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                int nalIdx = -1;
                if (data[i + 2] == 1) nalIdx = i + 3;
                else if (data[i + 2] == 0 && i + 4 < data.Length && data[i + 3] == 1) nalIdx = i + 4;
                if (nalIdx >= 0 && nalIdx < data.Length)
                {
                    byte b = data[nalIdx];
                    if (kind == VideoCodecKind.H264)
                    {
                        if ((b & 0x1F) == 7) return true;
                    }
                    else
                    {
                        if (((b >> 1) & 0x3F) == 33) return true;
                    }
                    i = nalIdx;
                }
            }
        }
        return false;
    }

    private void TryCacheParameterSetsFromAnnexB(ReadOnlySpan<byte> data, VideoCodecKind kind)
    {
        int headerEnd = -1;
        for (int i = 0; i + 4 < data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                int scStart = i;
                int nalIdx = -1;
                if (data[i + 2] == 1) nalIdx = i + 3;
                else if (data[i + 2] == 0 && i + 4 < data.Length && data[i + 3] == 1) nalIdx = i + 4;
                if (nalIdx >= 0 && nalIdx < data.Length)
                {
                    byte b = data[nalIdx];
                    bool isVcl = kind == VideoCodecKind.H264 ? ((b & 0x1F) is >= 1 and <= 5) : (((b >> 1) & 0x3F) <= 31);
                    if (isVcl && scStart > 0)
                    {
                        headerEnd = scStart;
                        break;
                    }
                    i = nalIdx;
                }
            }
        }
        if (headerEnd > 0 && headerEnd <= 4096)
        {
            _spsPpsHeader = data[..headerEnd].ToArray();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        while (_pendingOutputs.Count > 0)
        {
            var item = _pendingOutputs.Dequeue();
            if (item.Buf != null) ArrayPool<byte>.Shared.Return(item.Buf);
        }
        if (_mft != IntPtr.Zero)
        {
            try
            {
                MfPlatform.MftProcessMessage(_mft, MfPlatform.MFT_MESSAGE_NOTIFY_END_OF_STREAM, UIntPtr.Zero);
                MfPlatform.MftProcessMessage(_mft, MfPlatform.MFT_MESSAGE_COMMAND_FLUSH, UIntPtr.Zero);
            }
            catch { }
        }
        MfPlatform.SafeRelease(ref _codecApi);
        MfPlatform.SafeRelease(ref _eventGen);
        MfPlatform.SafeRelease(ref _mft);
        if (_activate != IntPtr.Zero)
        {
            try { MfPlatform.ActivateShutdownObject(_activate); } catch { }
            MfPlatform.SafeRelease(ref _activate);
        }
        MfPlatform.SafeRelease(ref _dxgiMgr);
        _converter?.Dispose();
        _converter = null;
        _cpuNv12Scratch = null;
        _cpuScaledBgraScratch = null;
    }
}

internal sealed unsafe class MfVideoDecoder : IDisposable
{
    private IntPtr _activate;
    private IntPtr _mft;
    private IntPtr _eventGen;
    private IntPtr _dxgiMgr;
    private D3D11VideoColorConverter? _converter;
    private uint _inId;
    private uint _outId;
    private bool _isAsync;
    private int _pendingInputRequests;
    private bool _providesSamples;
    private uint _outBufMinSize;
    private int _width;
    private int _height;
    private int _stride;
    private long _sampleTime100Ns;
    private bool _disposed;

    public VideoCodecKind CodecKind { get; }
    public int Width => _width;
    public int Height => _height;

    private MfVideoDecoder(VideoCodecKind kind, int width, int height)
    {
        CodecKind = kind;
        _width = Math.Max(2, width & ~1);
        _height = Math.Max(2, height & ~1);
        _stride = _width;
    }

    public static MfVideoDecoder? TryCreate(VideoCodecKind kind, int width, int height)
    {
        if (!MfPlatform.EnsureInitialized()) return null;
        var dec = new MfVideoDecoder(kind, width, height);
        if (dec.Initialize()) return dec;
        dec.Dispose();
        return null;
    }

    private bool Initialize()
    {
        try
        {
            Guid subtype = CodecKind == VideoCodecKind.Hevc ? MfPlatform.MFVideoFormat_HEVC : MfPlatform.MFVideoFormat_H264;
            var inTypeInfo = new MfPlatform.MFT_REGISTER_TYPE_INFO
            {
                guidMajorType = MfPlatform.MFMediaType_Video,
                guidSubtype = subtype
            };

            uint flags = CodecKind == VideoCodecKind.Hevc
                ? (MfPlatform.MFT_ENUM_FLAG_HARDWARE | MfPlatform.MFT_ENUM_FLAG_ASYNCMFT | MfPlatform.MFT_ENUM_FLAG_SORTANDFILTER)
                : (MfPlatform.MFT_ENUM_FLAG_HARDWARE | MfPlatform.MFT_ENUM_FLAG_SYNCMFT | MfPlatform.MFT_ENUM_FLAG_ASYNCMFT | MfPlatform.MFT_ENUM_FLAG_SORTANDFILTER);
            IntPtr* ppAct = null;
            uint count = 0;
            int hr = MfPlatform.MFTEnumEx(
                MfPlatform.MFT_CATEGORY_VIDEO_DECODER,
                flags,
                &inTypeInfo,
                null,
                out ppAct,
                out count);
            if (hr < 0 || count == 0 || ppAct == null) return false;

            try
            {
                for (uint i = 0; i < count; i++)
                {
                    IntPtr cand = ppAct[i];
                    if (cand == IntPtr.Zero) continue;
                    if (TryBindCandidate(cand, subtype))
                    {
                        _activate = cand;
                        ppAct[i] = IntPtr.Zero;
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                for (uint i = 0; i < count; i++)
                {
                    IntPtr p = ppAct[i];
                    MfPlatform.SafeRelease(ref p);
                }
                Marshal.FreeCoTaskMem((IntPtr)ppAct);
            }
        }
        catch
        {
            return false;
        }
    }

    private bool TryBindCandidate(IntPtr activate, Guid codecSubtype)
    {
        IntPtr mft = IntPtr.Zero;
        IntPtr attrs = IntPtr.Zero;
        IntPtr evGen = IntPtr.Zero;
        IntPtr dxgiMgr = IntPtr.Zero;
        IntPtr inType = IntPtr.Zero;
        D3D11VideoColorConverter? converter = null;

        try
        {
            Guid iidTransform = MfPlatform.IID_IMFTransform;
            if (MfPlatform.ActivateObject(activate, ref iidTransform, out mft) < 0 || mft == IntPtr.Zero)
                return false;

            bool isAsync = false;
            if (MfPlatform.MftGetAttributes(mft, out attrs) >= 0 && attrs != IntPtr.Zero)
            {
                var asyncKey = MfPlatform.MF_TRANSFORM_ASYNC;
                if (MfPlatform.AttrGetUInt32(attrs, ref asyncKey, out uint asyncVal) >= 0 && asyncVal != 0)
                {
                    isAsync = true;
                    var unlockKey = MfPlatform.MF_TRANSFORM_ASYNC_UNLOCK;
                    if (MfPlatform.AttrSetUInt32(attrs, ref unlockKey, 1) < 0) return false;
                }
                var lowLatKey = MfPlatform.MF_LOW_LATENCY;
                MfPlatform.AttrSetUInt32(attrs, ref lowLatKey, 1);

                converter = D3D11VideoColorConverter.TryCreate();
                var d3dKey = MfPlatform.MF_SA_D3D11_AWARE;
                if (converter != null && MfPlatform.AttrGetUInt32(attrs, ref d3dKey, out uint d3dAware) >= 0 && d3dAware != 0)
                {
                    if (MfPlatform.MFCreateDXGIDeviceManager(out uint resetToken, out dxgiMgr) >= 0 && dxgiMgr != IntPtr.Zero)
                    {
                        if (MfPlatform.DxgiDeviceManagerResetDevice(dxgiMgr, converter.Device.NativePointer, resetToken) >= 0)
                            MfPlatform.MftProcessMessage(mft, MfPlatform.MFT_MESSAGE_SET_D3D_MANAGER, (UIntPtr)(void*)dxgiMgr);
                        else
                            MfPlatform.SafeRelease(ref dxgiMgr);
                    }
                }
            }

            if (isAsync)
            {
                var iidEv = MfPlatform.IID_IMFMediaEventGenerator;
                if (MfPlatform.QueryInterface(mft, ref iidEv, out evGen) < 0 || evGen == IntPtr.Zero)
                    return false;
            }

            MfPlatform.GetStreamIdsBestEffort(mft, out uint inId, out uint outId);

            if (MfPlatform.MFCreateMediaType(out inType) < 0 || inType == IntPtr.Zero) return false;
            Guid kMajor = MfPlatform.MF_MT_MAJOR_TYPE, vMajor = MfPlatform.MFMediaType_Video;
            Guid kSub = MfPlatform.MF_MT_SUBTYPE, vSub = codecSubtype;
            Guid kSize = MfPlatform.MF_MT_FRAME_SIZE;
            Guid kRate = MfPlatform.MF_MT_FRAME_RATE;
            Guid kInterlace = MfPlatform.MF_MT_INTERLACE_MODE;
            Guid kMatrix = MfPlatform.MF_MT_YUV_MATRIX;
            Guid kRange = MfPlatform.MF_MT_VIDEO_NOMINAL_RANGE;
            Guid kPrim = MfPlatform.MF_MT_VIDEO_PRIMARIES;
            Guid kTrans = MfPlatform.MF_MT_TRANSFER_FUNCTION;
            MfPlatform.AttrSetGuid(inType, ref kMajor, ref vMajor);
            MfPlatform.AttrSetGuid(inType, ref kSub, ref vSub);
            MfPlatform.AttrSetUInt64(inType, ref kSize, MfPlatform.PackUInt64(_width, _height));
            MfPlatform.AttrSetUInt64(inType, ref kRate, MfPlatform.PackUInt64(60, 1));
            MfPlatform.AttrSetUInt32(inType, ref kInterlace, 2);
            MfPlatform.AttrSetUInt32(inType, ref kMatrix, MfPlatform.MFVideoTransferMatrix_BT709);
            MfPlatform.AttrSetUInt32(inType, ref kRange, MfPlatform.MFNominalRange_16_235);
            MfPlatform.AttrSetUInt32(inType, ref kPrim, MfPlatform.MFVideoPrimaries_BT709);
            MfPlatform.AttrSetUInt32(inType, ref kTrans, MfPlatform.MFVideoTransFunc_709);

            if (MfPlatform.MftSetInputType(mft, inId, inType, 0) < 0)
            {
                MfPlatform.SafeRelease(ref inType);
                if (MfPlatform.MFCreateMediaType(out inType) < 0 || inType == IntPtr.Zero) return false;
                MfPlatform.AttrSetGuid(inType, ref kMajor, ref vMajor);
                MfPlatform.AttrSetGuid(inType, ref kSub, ref vSub);
                MfPlatform.AttrSetUInt64(inType, ref kSize, MfPlatform.PackUInt64(_width, _height));
                MfPlatform.AttrSetUInt64(inType, ref kRate, MfPlatform.PackUInt64(60, 1));
                MfPlatform.AttrSetUInt32(inType, ref kInterlace, 2);
                if (MfPlatform.MftSetInputType(mft, inId, inType, 0) < 0) return false;
            }
            if (!TrySelectNv12OutputType(mft, outId)) return false;
            if (MfPlatform.MftGetOutputStreamInfo(mft, outId, out var osi) < 0) return false;
            if (MfPlatform.MftProcessMessage(mft, MfPlatform.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, UIntPtr.Zero) < 0) return false;
            if (MfPlatform.MftProcessMessage(mft, MfPlatform.MFT_MESSAGE_NOTIFY_START_OF_STREAM, UIntPtr.Zero) < 0) return false;

            _mft = mft; mft = IntPtr.Zero;
            _eventGen = evGen; evGen = IntPtr.Zero;
            _dxgiMgr = dxgiMgr; dxgiMgr = IntPtr.Zero;
            _converter = converter; converter = null;
            _inId = inId;
            _outId = outId;
            _isAsync = isAsync;
            _providesSamples = (osi.dwFlags & (MfPlatform.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MfPlatform.MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
            _outBufMinSize = Math.Max(osi.cbSize, (uint)(_width * _height * 3 / 2));
            return true;
        }
        finally
        {
            MfPlatform.SafeRelease(ref inType);
            MfPlatform.SafeRelease(ref attrs);
            MfPlatform.SafeRelease(ref evGen);
            MfPlatform.SafeRelease(ref mft);
            MfPlatform.SafeRelease(ref dxgiMgr);
            converter?.Dispose();
            if (_mft == IntPtr.Zero)
            {
                try { MfPlatform.ActivateShutdownObject(activate); } catch { }
            }
        }
    }

    private bool TrySelectNv12OutputType(IntPtr mft, uint outId)
    {
        for (uint idx = 0; idx < 32; idx++)
        {
            if (MfPlatform.MftGetOutputAvailableType(mft, outId, idx, out IntPtr candidate) < 0 || candidate == IntPtr.Zero)
                break;
            try
            {
                var kSub = MfPlatform.MF_MT_SUBTYPE;
                if (MfPlatform.AttrGetGuid(candidate, ref kSub, out Guid sub) >= 0 && sub == MfPlatform.MFVideoFormat_NV12)
                {
                    if (MfPlatform.MftSetOutputType(mft, outId, candidate, 0) >= 0)
                    {
                        var kSize = MfPlatform.MF_MT_FRAME_SIZE;
                        if (MfPlatform.AttrGetUInt64(candidate, ref kSize, out ulong packed) >= 0)
                        {
                            int w = (int)(packed >> 32);
                            int h = (int)(packed & 0xFFFFFFFF);
                            if (w > 0 && h > 0)
                            {
                                _width = w;
                                _height = h;
                                _stride = w;
                            }
                        }
                        return true;
                    }
                }
            }
            finally
            {
                MfPlatform.SafeRelease(ref candidate);
            }
        }
        return false;
    }

    public bool DecodeFrameToBgra(ReadOnlySpan<byte> annexBPayload, byte* dstBgra, int dstStride, int expectedW, int expectedH, out bool decodedFrameProduced) =>
        DecodeFrameToOutput(annexBPayload, zeroCopyPresenter: null, frameVersion: 0, dstBgra, dstStride, expectedW, expectedH, out decodedFrameProduced, out _);

    internal bool DecodeFrameToOutput(
        ReadOnlySpan<byte> annexBPayload,
        RemoteDesk.Viewer.D3D11ZeroCopyPresenter? zeroCopyPresenter,
        uint frameVersion,
        byte* dstBgra,
        int dstStride,
        int expectedW,
        int expectedH,
        out bool decodedFrameProduced,
        out bool producedGpuOnly)
    {
        decodedFrameProduced = false;
        producedGpuOnly = false;
        if (Volatile.Read(ref _disposed) || _mft == IntPtr.Zero || annexBPayload.IsEmpty) return false;

        IntPtr inSample = IntPtr.Zero;
        IntPtr inBuf = IntPtr.Zero;
        try
        {
            if (MfPlatform.MFCreateSample(out inSample) < 0 || inSample == IntPtr.Zero) return false;
            if (MfPlatform.MFCreateMemoryBuffer((uint)annexBPayload.Length, out inBuf) < 0 || inBuf == IntPtr.Zero) return false;
            if (MfPlatform.BufferLock(inBuf, out byte* dst, out _, out _) < 0) return false;
            try
            {
                fixed (byte* src = annexBPayload)
                    Buffer.MemoryCopy(src, dst, annexBPayload.Length, annexBPayload.Length);
            }
            finally
            {
                MfPlatform.BufferUnlock(inBuf);
            }
            MfPlatform.BufferSetCurrentLength(inBuf, (uint)annexBPayload.Length);
            MfPlatform.SampleAddBuffer(inSample, inBuf);
            MfPlatform.SampleSetTime(inSample, _sampleTime100Ns);
            _sampleTime100Ns += 166_667;

            if (!_isAsync)
            {
                if (MfPlatform.MftProcessInput(_mft, _inId, inSample, 0) < 0) return false;
                return DrainDecoderOutput(zeroCopyPresenter, frameVersion, dstBgra, dstStride, expectedW, expectedH, ref decodedFrameProduced, ref producedGpuOnly);
            }

            bool inputFed = false;
            if (_pendingInputRequests > 0)
            {
                _pendingInputRequests--;
                if (MfPlatform.MftProcessInput(_mft, _inId, inSample, 0) < 0) return false;
                inputFed = true;
            }

            long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            while (!Volatile.Read(ref _disposed))
            {
                while (!Volatile.Read(ref _disposed))
                {
                    int evHr = MfPlatform.EventGenGetEvent(_eventGen, MfPlatform.MF_EVENT_FLAG_NO_WAIT, out IntPtr ev);
                    if (evHr == MfPlatform.MF_E_NO_EVENTS_AVAILABLE || ev == IntPtr.Zero)
                        break;
                    if (evHr < 0) return false;

                    uint evType = 0;
                    try
                    {
                        if (MfPlatform.EventGetType(ev, out evType) < 0) return false;
                    }
                    finally
                    {
                        MfPlatform.SafeRelease(ref ev);
                    }

                    if (evType == MfPlatform.METransformNeedInput)
                    {
                        if (!inputFed)
                        {
                            if (MfPlatform.MftProcessInput(_mft, _inId, inSample, 0) < 0) return false;
                            inputFed = true;
                        }
                        else
                        {
                            _pendingInputRequests++;
                        }
                    }
                    else if (evType == MfPlatform.METransformHaveOutput)
                    {
                        if (!DrainDecoderOutput(zeroCopyPresenter, frameVersion, dstBgra, dstStride, expectedW, expectedH, ref decodedFrameProduced, ref producedGpuOnly))
                            return false;
                    }
                }

                if (inputFed && (decodedFrameProduced || _pendingInputRequests > 0))
                    return true;

                double elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
                if (elapsedMs >= 80.0 || Volatile.Read(ref _disposed))
                    return inputFed && !Volatile.Read(ref _disposed);

                if (elapsedMs < 1.5) Thread.SpinWait(50);
                else Thread.Sleep(1);
            }
            return false;
        }
        finally
        {
            MfPlatform.SafeRelease(ref inBuf);
            MfPlatform.SafeRelease(ref inSample);
        }
    }

    private bool DrainDecoderOutput(
        RemoteDesk.Viewer.D3D11ZeroCopyPresenter? zeroCopyPresenter,
        uint frameVersion,
        byte* dstBgra,
        int dstStride,
        int expectedW,
        int expectedH,
        ref bool decodedFrameProduced,
        ref bool producedGpuOnly)
    {
        int maxIter = _isAsync ? 1 : 16;
        for (int iter = 0; iter < maxIter; iter++)
        {
            IntPtr outSample = IntPtr.Zero;
            IntPtr allocSample = IntPtr.Zero;
            IntPtr allocBuf = IntPtr.Zero;
            try
            {
                if (!_providesSamples)
                {
                    if (MfPlatform.MFCreateSample(out allocSample) < 0) return false;
                    if (MfPlatform.MFCreateMemoryBuffer(_outBufMinSize, out allocBuf) < 0) return false;
                    MfPlatform.SampleAddBuffer(allocSample, allocBuf);
                }

                var odb = new MfPlatform.MFT_OUTPUT_DATA_BUFFER { dwStreamID = _outId, pSample = allocSample };
                int hr = MfPlatform.MftProcessOutput(_mft, 0, 1, &odb, out _);
                if (odb.pEvents != IntPtr.Zero) MfPlatform.SafeRelease(ref odb.pEvents);

                if (hr == MfPlatform.MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    if (odb.pSample != IntPtr.Zero && odb.pSample != allocSample) MfPlatform.SafeRelease(ref odb.pSample);
                    if (!TrySelectNv12OutputType(_mft, _outId)) return false;
                    if (MfPlatform.MftGetOutputStreamInfo(_mft, _outId, out var osi) >= 0)
                    {
                        _providesSamples = (osi.dwFlags & (MfPlatform.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MfPlatform.MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
                        _outBufMinSize = Math.Max(osi.cbSize, (uint)(_width * _height * 3 / 2));
                    }
                    if (_isAsync) break;
                    continue;
                }

                if (hr == MfPlatform.MF_E_TRANSFORM_NEED_MORE_INPUT)
                {
                    if (odb.pSample != IntPtr.Zero && odb.pSample != allocSample) MfPlatform.SafeRelease(ref odb.pSample);
                    break;
                }
                if (hr < 0)
                {
                    if (odb.pSample != IntPtr.Zero && odb.pSample != allocSample) MfPlatform.SafeRelease(ref odb.pSample);
                    return false;
                }

                outSample = odb.pSample;
                if (outSample == IntPtr.Zero) break;

                if (WriteSampleToOutput(outSample, zeroCopyPresenter, frameVersion, dstBgra, dstStride, expectedW, expectedH, out bool gpuOnly))
                {
                    decodedFrameProduced = true;
                    producedGpuOnly = gpuOnly;
                }
            }
            finally
            {
                if (outSample != IntPtr.Zero && outSample != allocSample)
                    MfPlatform.SafeRelease(ref outSample);
                MfPlatform.SafeRelease(ref allocBuf);
                MfPlatform.SafeRelease(ref allocSample);
            }
        }
        return true;
    }

    private bool WriteSampleToOutput(
        IntPtr outSample,
        RemoteDesk.Viewer.D3D11ZeroCopyPresenter? zeroCopyPresenter,
        uint frameVersion,
        byte* dstBgra,
        int dstStride,
        int expectedW,
        int expectedH,
        out bool producedGpuOnly)
    {
        producedGpuOnly = false;
        IntPtr buf = IntPtr.Zero;
        IntPtr dxgiBuf = IntPtr.Zero;
        IntPtr buf2d = IntPtr.Zero;
        IntPtr texPtr = IntPtr.Zero;

        try
        {
            if (MfPlatform.SampleGetBufferByIndex(outSample, 0, out buf) < 0 || buf == IntPtr.Zero)
                return false;

            int copyW = Math.Min(expectedW, _width);
            int copyH = Math.Min(expectedH, _height);

            // 1. Try zero-copy DXGI surface GPU conversion
            Guid iidDxgi = MfPlatform.IID_IMFDXGIBuffer;
            if (_converter != null && MfPlatform.QueryInterface(buf, ref iidDxgi, out dxgiBuf) >= 0 && dxgiBuf != IntPtr.Zero)
            {
                Guid iidTex = MfPlatform.IID_ID3D11Texture2D;
                if (MfPlatform.DxgiBufferGetResource(dxgiBuf, ref iidTex, out texPtr) >= 0 && texPtr != IntPtr.Zero)
                {
                    using var tex = new ID3D11Texture2D(texPtr);
                    texPtr = IntPtr.Zero; // ID3D11Texture2D took ownership of ref
                    uint subresourceIndex = 0;
                    MfPlatform.DxgiBufferGetSubresourceIndex(dxgiBuf, out subresourceIndex);

                    if (zeroCopyPresenter != null && frameVersion > 0 && zeroCopyPresenter.IsCanvasAttached)
                    {
                        if (zeroCopyPresenter.TryPrepareWriteSlot(_converter, copyW, copyH, out int slotIdx, out var outView) && outView != null)
                        {
                            if (_converter.ConvertNv12GpuToSharedBgraOutput(tex, (int)subresourceIndex, outView, copyW, copyH))
                            {
                                zeroCopyPresenter.CommitWriteSlot(slotIdx, frameVersion);
                                producedGpuOnly = true;
                                return true;
                            }
                            zeroCopyPresenter.AbortWriteSlot(slotIdx);
                        }
                    }

                    if (dstBgra != null && _converter.ConvertNv12GpuToCpuBgra(tex, (int)subresourceIndex, dstBgra, dstStride, copyW, copyH))
                        return true;
                }
            }

            if (dstBgra == null) return false;

            // 2. Try IMF2DBuffer (respecting pitch!)
            Guid iid2D = MfPlatform.IID_IMF2DBuffer;
            if (MfPlatform.QueryInterface(buf, ref iid2D, out buf2d) >= 0 && buf2d != IntPtr.Zero)
            {
                if (MfPlatform.Buffer2DLock(buf2d, out byte* scan0, out int pitch) >= 0)
                {
                    try
                    {
                        int absPitch = Math.Abs(pitch);
                        byte* yPtr = scan0;
                        byte* uvPtr = yPtr + (long)absPitch * _height;
                        SimdColorConverter.Nv12ToBgra(yPtr, absPitch, uvPtr, absPitch, dstBgra, dstStride, copyW, copyH);
                        return true;
                    }
                    finally
                    {
                        MfPlatform.Buffer2DUnlock(buf2d);
                    }
                }
            }

            // 3. Fallback IMFMediaBuffer.Lock
            if (MfPlatform.BufferLock(buf, out byte* pData, out _, out uint curLen) >= 0)
            {
                try
                {
                    if (curLen >= (uint)(_width * _height * 3 / 2))
                    {
                        SimdColorConverter.Nv12ToBgra(pData, _stride, pData + _stride * _height, _stride, dstBgra, dstStride, copyW, copyH);
                        return true;
                    }
                }
                finally
                {
                    MfPlatform.BufferUnlock(buf);
                }
            }
            return false;
        }
        finally
        {
            MfPlatform.SafeRelease(ref texPtr);
            MfPlatform.SafeRelease(ref buf2d);
            MfPlatform.SafeRelease(ref dxgiBuf);
            MfPlatform.SafeRelease(ref buf);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_mft != IntPtr.Zero)
        {
            try
            {
                MfPlatform.MftProcessMessage(_mft, MfPlatform.MFT_MESSAGE_NOTIFY_END_OF_STREAM, UIntPtr.Zero);
                MfPlatform.MftProcessMessage(_mft, MfPlatform.MFT_MESSAGE_COMMAND_FLUSH, UIntPtr.Zero);
            }
            catch { }
        }
        MfPlatform.SafeRelease(ref _eventGen);
        MfPlatform.SafeRelease(ref _mft);
        if (_activate != IntPtr.Zero)
        {
            try { MfPlatform.ActivateShutdownObject(_activate); } catch { }
            MfPlatform.SafeRelease(ref _activate);
        }
        MfPlatform.SafeRelease(ref _dxgiMgr);
        _converter?.Dispose();
        _converter = null;
    }
}
