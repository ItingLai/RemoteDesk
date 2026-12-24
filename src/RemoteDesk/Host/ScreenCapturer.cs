using System.Buffers;
using System.Collections;
using System.Drawing;
using System.Runtime.InteropServices;
using RemoteDesk.Common;
using RemoteDesk.Native;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace RemoteDesk.Host;

internal sealed class CaptureLostException(string msg) : Exception(msg);

/// <summary>零配置可重用切片清單，取代每幀 ToArray() 配置。</summary>
internal sealed class ReusableSliceList<T> : IReadOnlyList<T>
{
    private T[] _items;
    private int _count;

    public ReusableSliceList(int capacity = 16)
    {
        _items = capacity > 0 ? new T[capacity] : Array.Empty<T>();
    }

    public int Count => _count;

    public T this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(index));
            return _items[index];
        }
    }

    public void Clear() => _count = 0;

    public void Add(T item)
    {
        if (_count == _items.Length)
        {
            Array.Resize(ref _items, _items.Length == 0 ? 16 : _items.Length * 2);
        }
        _items[_count++] = item;
    }

    public IEnumerator<T> GetEnumerator()
    {
        for (int i = 0; i < _count; i++)
            yield return _items[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>擷取到的畫面（BGRA，32bpp），Data 在下一次 Capture 前有效。</summary>
internal readonly record struct CapturedFrame(
    IntPtr Data,
    int Width,
    int Height,
    int Stride,
    bool HasMetadata = false,
    IReadOnlyList<Rectangle>? DirtyRectangles = null,
    IReadOnlyList<MoveRectangle>? MoveRectangles = null,
    bool IsKeyFrame = false);

internal interface IScreenCapturer : IDisposable
{
    string Name { get; }
    int Width { get; }
    int Height { get; }
    /// <summary>擷取下一張畫面。回傳 true 表示 Frame 內容可能已更新；false 表示逾時沒有變化。</summary>
    bool Capture(int timeoutMs);
    CapturedFrame Frame { get; }
}

/// <summary>GDI BitBlt 擷取，任何環境皆可使用（後備方案；也用於「全部螢幕」模式）。</summary>
internal sealed class GdiCapturer : IScreenCapturer
{
    private readonly Rectangle _bounds;
    private readonly IntPtr _memDc;
    private readonly IntPtr _dib;
    private readonly IntPtr _old;
    private readonly IntPtr _bits;
    private bool _disposed;

    public string Name => "GDI";
    public int Width => _bounds.Width;
    public int Height => _bounds.Height;
    public CapturedFrame Frame => new(_bits, _bounds.Width, _bounds.Height, _bounds.Width * 4);

    public GdiCapturer(Rectangle bounds)
    {
        _bounds = bounds;
        var screenDc = Win32.GetDC(IntPtr.Zero);
        try
        {
            _memDc = Win32.CreateCompatibleDC(screenDc);
            var bih = new Win32.BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
                biWidth = bounds.Width,
                biHeight = -bounds.Height, // top-down
                biPlanes = 1,
                biBitCount = 32,
            };
            _dib = Win32.CreateDIBSection(screenDc, ref bih, 0, out _bits, IntPtr.Zero, 0);
            if (_dib == IntPtr.Zero) throw new InvalidOperationException("CreateDIBSection 失敗");
            _old = Win32.SelectObject(_memDc, _dib);
        }
        finally { Win32.ReleaseDC(IntPtr.Zero, screenDc); }
    }

    public bool Capture(int timeoutMs)
    {
        var screenDc = Win32.GetDC(IntPtr.Zero);
        try
        {
            if (!Win32.BitBlt(_memDc, 0, 0, _bounds.Width, _bounds.Height, screenDc, _bounds.X, _bounds.Y, Win32.SRCCOPY))
            {
                // 安全桌面（UAC/鎖定）時會失敗，交給上層切換桌面後重試
                throw new CaptureLostException("BitBlt 失敗");
            }
        }
        finally { Win32.ReleaseDC(IntPtr.Zero, screenDc); }
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Win32.SelectObject(_memDc, _old);
        Win32.DeleteObject(_dib);
        Win32.DeleteDC(_memDc);
    }
}

/// <summary>DXGI Desktop Duplication 擷取：GPU 直接取得畫面，支援局部髒區讀回與零拷貝 GPU 紋理輸出。</summary>
internal sealed class DxgiCapturer : IScreenCapturer
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDXGIOutputDuplication _dup;
    private readonly ID3D11Texture2D _staging;
    private ID3D11Texture2D? _gpuTexture;
    private readonly IntPtr _buffer;
    private readonly int _width, _height;
    private OutduplMoveRect[] _moveRectBuffer = new OutduplMoveRect[16];
    private RawRect[] _dirtyRectBuffer = new RawRect[64];
    private readonly ReusableSliceList<MoveRectangle> _moveRects = new(16);
    private readonly ReusableSliceList<Rectangle> _dirtyRects = new(64);
    private readonly List<Rectangle> _consolidatedScratch = new(16);
    private CapturedFrame _frame;
    private bool _first = true;
    private bool _disposed;

    public string Name => "DXGI";
    public int Width => _width;
    public int Height => _height;
    public CapturedFrame Frame => _frame;

    internal ID3D11Device Device => _device;
    internal ID3D11DeviceContext Context => _context;
    internal ID3D11Texture2D? LastGpuTexture => _gpuTexture;
    internal bool SkipCpuReadbackForGpuEncoder { get; set; }
    internal int DirtyExpandPx { get; set; }

    public DxgiCapturer(MonitorInfo monitor)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        IDXGIAdapter1? foundAdapter = null;
        IDXGIOutput? foundOutput = null;
        for (uint a = 0; foundOutput == null && factory.EnumAdapters1(a, out var adapter).Success; a++)
        {
            for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
            {
                if (string.Equals(output.Description.DeviceName, monitor.DeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    foundAdapter = adapter;
                    foundOutput = output;
                    break;
                }
                output.Dispose();
            }
            if (foundOutput == null) adapter.Dispose();
        }
        if (foundAdapter == null || foundOutput == null)
            throw new InvalidOperationException($"找不到 DXGI 輸出 {monitor.DeviceName}");

        try
        {
            var desc = foundOutput.Description;
            if (desc.Rotation != ModeRotation.Identity && desc.Rotation != ModeRotation.Unspecified)
                throw new NotSupportedException("旋轉螢幕改用 GDI 擷取");

            var featureLevels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 };
            ID3D11Device? device = null;
            ID3D11DeviceContext? context = null;
            var createHr = D3D11.D3D11CreateDevice(
                foundAdapter, DriverType.Unknown,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                featureLevels, out device, out context);
            if (createHr.Failure)
            {
                D3D11.D3D11CreateDevice(
                    foundAdapter, DriverType.Unknown,
                    DeviceCreationFlags.BgraSupport,
                    featureLevels, out device, out context).CheckError();
            }

            _device = device!;
            _context = context!;
            using (var mt = _device.QueryInterfaceOrNull<ID3D11Multithread>())
            {
                mt?.SetMultithreadProtected(true);
            }

            using var output1 = foundOutput.QueryInterface<IDXGIOutput1>();
            _dup = output1.DuplicateOutput(_device);
            var dd = _dup.Description;
            _width = (int)dd.ModeDescription.Width;
            _height = (int)dd.ModeDescription.Height;
            if (_width != monitor.Width || _height != monitor.Height)
                Log.Warn($"DXGI 尺寸 {_width}x{_height} 與螢幕資訊 {monitor.Width}x{monitor.Height} 不同");

            _staging = _device.CreateTexture2D(new Texture2DDescription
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
            _buffer = Marshal.AllocHGlobal(_width * _height * 4);
        }
        finally
        {
            foundOutput.Dispose();
            foundAdapter.Dispose();
        }
    }

    public unsafe bool Capture(int timeoutMs)
    {
        var hr = _dup.AcquireNextFrame((uint)Math.Max(0, timeoutMs), out var info, out var resource);
        if (hr == Vortice.DXGI.ResultCode.WaitTimeout) return false;
        if (hr.Failure) throw new CaptureLostException($"AcquireNextFrame 0x{hr.Code:X8}");
        try
        {
            if (info.LastPresentTime == 0 && !_first) return false; // 只有游標移動
            bool isKey = _first;
            _first = false;

            _moveRects.Clear();
            _dirtyRects.Clear();

            if (isKey)
            {
                _dirtyRects.Add(new Rectangle(0, 0, _width, _height));
            }
            else if (info.TotalMetadataBufferSize > 0)
            {
                int neededMoveBytes = (int)info.TotalMetadataBufferSize;
                int reqMoveCount = neededMoveBytes / 24 + 1;
                if (_moveRectBuffer.Length < reqMoveCount)
                    _moveRectBuffer = new OutduplMoveRect[reqMoveCount];

                var moveRes = _dup.GetFrameMoveRects((uint)(_moveRectBuffer.Length * 24), _moveRectBuffer, out uint moveBytesOut);
                if (moveRes.Success && moveBytesOut > 0)
                {
                    int count = (int)(moveBytesOut / 24);
                    for (int i = 0; i < count; i++)
                    {
                        var m = _moveRectBuffer[i];
                        int dw = m.DestinationRect.Right - m.DestinationRect.Left;
                        int dh = m.DestinationRect.Bottom - m.DestinationRect.Top;
                        if (dw > 0 && dh > 0)
                        {
                            int origDstX = m.DestinationRect.Left;
                            int origDstY = m.DestinationRect.Top;
                            var dstRect = new Rectangle(origDstX, origDstY, dw, dh);
                            dstRect.Intersect(new Rectangle(0, 0, _width, _height));
                            if (!dstRect.IsEmpty)
                            {
                                int srcX = m.SourcePoint.X + (dstRect.X - origDstX);
                                int srcY = m.SourcePoint.Y + (dstRect.Y - origDstY);
                                if (srcX < 0) { int s = -srcX; srcX = 0; dstRect.X += s; dstRect.Width -= s; }
                                if (srcY < 0) { int s = -srcY; srcY = 0; dstRect.Y += s; dstRect.Height -= s; }
                                if (srcX + dstRect.Width > _width) dstRect.Width = _width - srcX;
                                if (srcY + dstRect.Height > _height) dstRect.Height = _height - srcY;
                                if (dstRect.Width > 0 && dstRect.Height > 0)
                                {
                                    _moveRects.Add(new MoveRectangle(new Point(srcX, srcY), dstRect));
                                }
                            }
                        }
                    }
                }

                int neededDirtyBytes = (int)info.TotalMetadataBufferSize;
                int reqDirtyCount = neededDirtyBytes / 16 + 1;
                if (_dirtyRectBuffer.Length < reqDirtyCount)
                    _dirtyRectBuffer = new RawRect[reqDirtyCount];

                var dirtyRes = _dup.GetFrameDirtyRects((uint)(_dirtyRectBuffer.Length * 16), _dirtyRectBuffer, out uint dirtyBytesOut);
                if (dirtyRes.Success && dirtyBytesOut > 0)
                {
                    int count = (int)(dirtyBytesOut / 16);
                    for (int i = 0; i < count; i++)
                    {
                        var d = _dirtyRectBuffer[i];
                        int dw = d.Right - d.Left;
                        int dh = d.Bottom - d.Top;
                        if (dw > 0 && dh > 0)
                        {
                            var r = new Rectangle(d.Left, d.Top, dw, dh);
                            r.Intersect(new Rectangle(0, 0, _width, _height));
                            if (!r.IsEmpty)
                            {
                                _dirtyRects.Add(r);
                            }
                        }
                    }
                }
            }

            if (!isKey && _moveRects.Count == 0 && _dirtyRects.Count == 0)
            {
                return false;
            }

            using var tex = resource!.QueryInterface<ID3D11Texture2D>();

            if (SkipCpuReadbackForGpuEncoder)
            {
                EnsureGpuTexture();
                _context.CopyResource(_gpuTexture!, tex);
                _frame = new CapturedFrame(
                    IntPtr.Zero, _width, _height, _width * 4,
                    HasMetadata: true,
                    DirtyRectangles: _dirtyRects,
                    MoveRectangles: _moveRects,
                    IsKeyFrame: isKey);
                return true;
            }

            bool usePartialReadback = false;
            if (!isKey && _dirtyRects.Count > 0)
            {
                long dirtyArea = ConsolidateDirtyRectsForReadback(_dirtyRects, _consolidatedScratch, _width, _height, DirtyExpandPx);
                long totalArea = (long)_width * _height;
                usePartialReadback = dirtyArea < (long)(totalArea * 0.70) && _consolidatedScratch.Count <= 32;
            }
            else if (!isKey && _moveRects.Count > 0)
            {
                _consolidatedScratch.Clear();
                usePartialReadback = true;
            }

            if (usePartialReadback)
            {
                ApplyMovesInCpuShadow();
                CopyDirtyRegionsPartial(tex);
            }
            else
            {
                _context.CopyResource(_staging, tex);
                var map = _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    int rowBytes = _width * 4;
                    byte* src = (byte*)map.DataPointer;
                    byte* dst = (byte*)_buffer;
                    if (map.RowPitch == rowBytes)
                        Buffer.MemoryCopy(src, dst, (long)rowBytes * _height, (long)rowBytes * _height);
                    else
                        for (int y = 0; y < _height; y++)
                            Buffer.MemoryCopy(src + (long)y * map.RowPitch, dst + (long)y * rowBytes, rowBytes, rowBytes);
                }
                finally { _context.Unmap(_staging, 0); }
            }

            _frame = new CapturedFrame(
                _buffer, _width, _height, _width * 4,
                HasMetadata: true,
                DirtyRectangles: _dirtyRects,
                MoveRectangles: _moveRects,
                IsKeyFrame: isKey);

            return true;
        }
        finally
        {
            resource?.Dispose();
            try { _dup.ReleaseFrame(); } catch { }
        }
    }

    internal unsafe bool ReadbackLastGpuTextureToCpu()
    {
        if (_disposed || _gpuTexture == null) return false;
        _context.CopyResource(_staging, _gpuTexture);
        var map = _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int rowBytes = _width * 4;
            byte* src = (byte*)map.DataPointer;
            byte* dst = (byte*)_buffer;
            if (map.RowPitch == rowBytes)
                Buffer.MemoryCopy(src, dst, (long)rowBytes * _height, (long)rowBytes * _height);
            else
                for (int y = 0; y < _height; y++)
                    Buffer.MemoryCopy(src + (long)y * map.RowPitch, dst + (long)y * rowBytes, rowBytes, rowBytes);
        }
        finally { _context.Unmap(_staging, 0); }

        _frame = new CapturedFrame(
            _buffer, _width, _height, _width * 4,
            HasMetadata: _frame.HasMetadata,
            DirtyRectangles: _frame.DirtyRectangles,
            MoveRectangles: _frame.MoveRectangles,
            IsKeyFrame: _frame.IsKeyFrame);
        return true;
    }

    private void EnsureGpuTexture()
    {
        if (_gpuTexture != null) return;
        _gpuTexture = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
        });
    }

    internal static long ConsolidateDirtyRectsForReadback(
        IReadOnlyList<Rectangle> rawRects,
        List<Rectangle> dst,
        int width,
        int height,
        int expandPx = 0)
    {
        dst.Clear();
        int expand = Math.Max(0, expandPx);
        for (int i = 0; i < rawRects.Count; i++)
        {
            var r = rawRects[i];
            if (expand > 0)
            {
                int left = Math.Max(0, r.Left - expand);
                int top = Math.Max(0, r.Top - expand);
                int right = Math.Min(width, r.Right + expand);
                int bottom = Math.Min(height, r.Bottom + expand);
                r = new Rectangle(left, top, right - left, bottom - top);
            }
            else
            {
                r = Rectangle.Intersect(r, new Rectangle(0, 0, width, height));
            }
            if (r.Width > 0 && r.Height > 0)
                dst.Add(r);
        }

        if (dst.Count > 1)
        {
            bool merged = true;
            while (merged && dst.Count > 1)
            {
                merged = false;
                for (int i = 0; i < dst.Count - 1 && !merged; i++)
                {
                    for (int j = i + 1; j < dst.Count; j++)
                    {
                        var r1 = dst[i];
                        var r2 = dst[j];
                        var inflated = Rectangle.Inflate(r1, 16, 16);
                        if (inflated.IntersectsWith(r2))
                        {
                            dst[i] = Rectangle.Union(r1, r2);
                            dst.RemoveAt(j);
                            merged = true;
                            break;
                        }
                    }
                }
            }
        }

        long area = 0;
        for (int i = 0; i < dst.Count; i++)
            area += (long)dst[i].Width * dst[i].Height;
        return area;
    }

    private unsafe void CopyDirtyRegionsPartial(ID3D11Texture2D tex)
    {
        if (_consolidatedScratch.Count == 0) return;

        for (int i = 0; i < _consolidatedScratch.Count; i++)
        {
            var r = _consolidatedScratch[i];
            _context.CopySubresourceRegion(
                _staging, 0, (uint)r.X, (uint)r.Y, 0,
                tex, 0, new Box(r.X, r.Y, 0, r.Right, r.Bottom, 1));
        }

        var map = _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int dstStride = _width * 4;
            byte* srcBase = (byte*)map.DataPointer;
            byte* dstBase = (byte*)_buffer;
            for (int i = 0; i < _consolidatedScratch.Count; i++)
            {
                var r = _consolidatedScratch[i];
                int copyBytes = r.Width * 4;
                long xOff = (long)r.X * 4;
                for (int y = r.Top; y < r.Bottom; y++)
                {
                    Buffer.MemoryCopy(
                        srcBase + (long)y * map.RowPitch + xOff,
                        dstBase + (long)y * dstStride + xOff,
                        copyBytes,
                        copyBytes);
                }
            }
        }
        finally
        {
            _context.Unmap(_staging, 0);
        }
    }

    private unsafe void ApplyMovesInCpuShadow()
    {
        if (_moveRects.Count == 0) return;
        int stride = _width * 4;
        byte* buf = (byte*)_buffer;

        if (_moveRects.Count == 1)
        {
            ApplySingleMoveShadow(buf, stride, _moveRects[0]);
            return;
        }

        bool hasConflict = false;
        for (int i = 0; i < _moveRects.Count && !hasConflict; i++)
        {
            var dstI = _moveRects[i].DestinationRect;
            for (int j = 0; j < _moveRects.Count; j++)
            {
                if (i == j) continue;
                var mJ = _moveRects[j];
                var srcJ = new Rectangle(mJ.SourcePoint.X, mJ.SourcePoint.Y, mJ.DestinationRect.Width, mJ.DestinationRect.Height);
                if (dstI.IntersectsWith(srcJ))
                {
                    hasConflict = true;
                    break;
                }
            }
        }

        if (!hasConflict)
        {
            for (int i = 0; i < _moveRects.Count; i++)
            {
                ApplySingleMoveShadow(buf, stride, _moveRects[i]);
            }
            return;
        }

        var scratch = new List<(byte[] Buf, int RowBytes, Rectangle Dst)>(_moveRects.Count);
        try
        {
            for (int i = 0; i < _moveRects.Count; i++)
            {
                var m = _moveRects[i];
                int rowBytes = m.DestinationRect.Width * 4;
                int byteCount = rowBytes * m.DestinationRect.Height;
                byte[] tmp = ArrayPool<byte>.Shared.Rent(byteCount);
                scratch.Add((tmp, rowBytes, m.DestinationRect));
                fixed (byte* pTmp = tmp)
                {
                    for (int row = 0; row < m.DestinationRect.Height; row++)
                    {
                        Buffer.MemoryCopy(
                            buf + (long)(m.SourcePoint.Y + row) * stride + (long)m.SourcePoint.X * 4,
                            pTmp + (long)row * rowBytes,
                            rowBytes,
                            rowBytes);
                    }
                }
            }

            for (int i = 0; i < scratch.Count; i++)
            {
                var (tmp, rowBytes, dst) = scratch[i];
                fixed (byte* pTmp = tmp)
                {
                    for (int row = 0; row < dst.Height; row++)
                    {
                        Buffer.MemoryCopy(
                            pTmp + (long)row * rowBytes,
                            buf + (long)(dst.Y + row) * stride + (long)dst.X * 4,
                            rowBytes,
                            rowBytes);
                    }
                }
            }
        }
        finally
        {
            for (int i = 0; i < scratch.Count; i++)
                ArrayPool<byte>.Shared.Return(scratch[i].Buf);
        }
    }

    private static unsafe void ApplySingleMoveShadow(byte* buf, int stride, MoveRectangle m)
    {
        int rowBytes = m.DestinationRect.Width * 4;
        int srcX = m.SourcePoint.X, srcY = m.SourcePoint.Y;
        int dstX = m.DestinationRect.X, dstY = m.DestinationRect.Y;
        int h = m.DestinationRect.Height;
        if (dstY > srcY)
        {
            for (int row = h - 1; row >= 0; row--)
                Buffer.MemoryCopy(buf + (long)(srcY + row) * stride + (long)srcX * 4, buf + (long)(dstY + row) * stride + (long)dstX * 4, rowBytes, rowBytes);
        }
        else
        {
            for (int row = 0; row < h; row++)
                Buffer.MemoryCopy(buf + (long)(srcY + row) * stride + (long)srcX * 4, buf + (long)(dstY + row) * stride + (long)dstX * 4, rowBytes, rowBytes);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _gpuTexture?.Dispose();
        _gpuTexture = null;
        _staging?.Dispose();
        _dup?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
        if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
    }
}

internal static class CapturerFactory
{
    /// <summary>建立擷取器：單一螢幕優先使用 DXGI，失敗則退回 GDI；monitor 為 null 代表整個虛擬桌面。</summary>
    public static IScreenCapturer Create(MonitorInfo? monitor, bool allowDxgi)
    {
        if (monitor != null && allowDxgi)
        {
            try { return new DxgiCapturer(monitor); }
            catch (Exception ex) { Log.Warn($"DXGI 擷取無法使用 ({monitor.DeviceName})，改用 GDI: {ex.Message}"); }
        }
        return new GdiCapturer(monitor?.Bounds ?? MonitorEnumerator.VirtualScreen);
    }
}
