using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using RemoteDesk.Common;
using RemoteDesk.Native;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace RemoteDesk.Viewer;

/// <summary>
/// 高效能遠端桌面畫布：
/// 支援硬體 D3D11/DXGI FlipDiscard SwapChain 零鎖縮放渲染（自動退回雙緩衝 GDI+）、
/// 座標縮放映射、零洩漏遠端游標與高精度滑鼠跟隨。
/// </summary>
internal sealed class DesktopCanvas : Control
{
    private readonly ViewerSession _session;
    private bool _fitToWindow = true;
    private Rectangle _destRect;
    private int _lastMouseX = -1, _lastMouseY = -1;
    private long _lastRenderedFrameVersion;

    // 快取待機提示字型與畫刷，避免每次 Paint 重新配置
    private readonly Font _waitFont = new("Microsoft JhengHei UI", 12f, FontStyle.Regular);
    private readonly SolidBrush _waitBrush = new(System.Drawing.Color.FromArgb(160, 160, 160));
    private readonly object _cursorLock = new();
    private Cursor? _ownedCustomCursor;
    private IntPtr _ownedCustomCursorHandle;
    private bool _cursorDisposed;

    // 顯式 GDI+ 後備雙緩衝（僅在 GDI+ 退回與待機畫面使用，絕不覆蓋 DXGI SwapChain 輸出）
    private BufferedGraphics? _gdiBackBuffer;
    private int _gdiBufW;
    private int _gdiBufH;
    private bool _gdiBackBufferDirtyFull = true;
    private uint _lastIncrementalDrawVer;
    private Rectangle _lastIncrementalDestRect;
    private int _lastIncrementalStreamW;
    private int _lastIncrementalStreamH;

    // D3D11 / DXGI SwapChain 狀態（僅在 IsHandleCreated && !DesignMode 時延遲初始化）
    private readonly object _d3dLock = new();
    private bool _d3dInitialized;
    private bool _d3dFailed;
    private int _d3dRetryCount;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private ID3D11VideoDevice? _videoDevice;
    private ID3D11VideoContext? _videoContext;
    private IDXGISwapChain1? _swapChain;
    private ID3D11Texture2D? _backBuffer;
    private ID3D11VideoProcessorEnumerator? _vpEnum;
    private ID3D11VideoProcessor? _vp;
    private ID3D11VideoProcessorOutputView? _vpOutView;
    private ID3D11Texture2D? _srcTex;
    private ID3D11VideoProcessorInputView? _vpInView;
    private int _srcTexW;
    private int _srcTexH;
    private uint _lastUploadedVersion;
    private int _swapW;
    private int _swapH;
    private sealed class CanvasSharedSlot
    {
        public IntPtr SharedHandle;
        public long ProducerEpoch;
        public long CanvasEpoch;
        public ID3D11Texture2D? Texture;
        public ID3D11VideoProcessorInputView? InputView;
    }
    private readonly CanvasSharedSlot[] _sharedSlots = new CanvasSharedSlot[D3D11ZeroCopyPresenter.SlotCount]
    {
        new(), new(), new()
    };

    public bool FitToWindow
    {
        get => _fitToWindow;
        set
        {
            _fitToWindow = value;
            _gdiBackBufferDirtyFull = true;
            _lastIncrementalDrawVer = 0;
            RecalculateLayout();
            Invalidate();
        }
    }

    public DesktopCanvas(ViewerSession session)
    {
        _session = session;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.Opaque |
            ControlStyles.Selectable, true);

        UpdateStyles();
        BackColor = System.Drawing.Color.FromArgb(24, 24, 24);
        Cursor = Cursors.Default;
    }

    internal void SetRemoteCursor(Cursor? cur)
    {
        bool pinned = CursorHandleManager.TrySanitizeAndPin(cur, out var next, out IntPtr nextHandle);
        Cursor? prevOwned = null;
        IntPtr prevHandle = IntPtr.Zero;
        lock (_cursorLock)
        {
            if (_cursorDisposed)
            {
                if (pinned)
                {
                    CursorHandleManager.UnpinAndDisposeIfOwned(next, nextHandle);
                }
                return;
            }
            prevOwned = _ownedCustomCursor;
            prevHandle = _ownedCustomCursorHandle;
            if (ReferenceEquals(prevOwned, next))
            {
                if (pinned)
                {
                    CursorHandleManager.UnpinForCanvas(nextHandle);
                }
                Cursor = next;
                return;
            }
            _ownedCustomCursor = pinned ? next : null;
            _ownedCustomCursorHandle = pinned ? nextHandle : IntPtr.Zero;
            Cursor = next;
        }
        if (prevOwned != null)
        {
            CursorHandleManager.UnpinAndDisposeIfOwned(prevOwned, prevHandle);
        }
    }

    public void RecalculateLayout()
    {
        int rw = _session.OriginalWidth > 0 ? _session.OriginalWidth : _session.StreamWidth;
        int rh = _session.OriginalHeight > 0 ? _session.OriginalHeight : _session.StreamHeight;
        if (rw <= 0 || rh <= 0 || ClientSize.Width <= 0 || ClientSize.Height <= 0)
        {
            _destRect = Rectangle.Empty;
            return;
        }

        if (!_fitToWindow)
        {
            int x = Math.Max(0, (ClientSize.Width - rw) / 2);
            int y = Math.Max(0, (ClientSize.Height - rh) / 2);
            _destRect = new Rectangle(x, y, rw, rh);
            return;
        }

        float scaleX = (float)ClientSize.Width / rw;
        float scaleY = (float)ClientSize.Height / rh;
        float scale = Math.Min(scaleX, scaleY);

        int dw = (int)(rw * scale);
        int dh = (int)(rh * scale);
        int dx = (ClientSize.Width - dw) / 2;
        int dy = (ClientSize.Height - dh) / 2;
        _destRect = new Rectangle(dx, dy, dw, dh);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (!DesignMode)
        {
            EnsureD3D11Initialized();
        }
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        ReleaseGdiBackBuffer();
        ReleaseD3D11Resources();
        base.OnHandleDestroyed(e);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (ClientSize.Width != _gdiBufW || ClientSize.Height != _gdiBufH)
        {
            ReleaseGdiBackBuffer();
        }
        else
        {
            _gdiBackBufferDirtyFull = true;
            _lastIncrementalDrawVer = 0;
        }
        RecalculateLayout();
        ResizeSwapChainIfReady();
        Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        // AllPaintingInWmPaint + Opaque：抑制背景清除造成的閃爍
    }

    public void InvalidateRemoteRect(Rectangle remoteRect)
    {
        if (remoteRect.IsEmpty) return;
        int sw = _session.StreamWidth;
        int sh = _session.StreamHeight;
        if (_destRect.IsEmpty || sw <= 0 || sh <= 0)
        {
            Invalidate();
            return;
        }

        if (remoteRect.Width >= sw && remoteRect.Height >= sh)
        {
            Invalidate(_destRect);
            return;
        }

        float scaleX = (float)_destRect.Width / sw;
        float scaleY = (float)_destRect.Height / sh;

        int cx = _destRect.X + (int)Math.Floor(remoteRect.X * scaleX);
        int cy = _destRect.Y + (int)Math.Floor(remoteRect.Y * scaleY);
        int cw = (int)Math.Ceiling(remoteRect.Width * scaleX) + 2;
        int ch = (int)Math.Ceiling(remoteRect.Height * scaleY) + 2;

        var clientDirty = Rectangle.Intersect(new Rectangle(cx, cy, cw, ch), _destRect);
        if (!clientDirty.IsEmpty)
        {
            Invalidate(clientDirty);
        }
        else
        {
            Invalidate(_destRect);
        }
    }

    private BufferedGraphics EnsureGdiBackBuffer(Graphics targetGraphics, int width, int height)
    {
        if (_gdiBackBuffer == null || _gdiBufW != width || _gdiBufH != height)
        {
            ReleaseGdiBackBuffer();
            _gdiBackBuffer = BufferedGraphicsManager.Current.Allocate(targetGraphics, new Rectangle(0, 0, width, height));
            _gdiBufW = width;
            _gdiBufH = height;
            _gdiBackBufferDirtyFull = true;
            _lastIncrementalDrawVer = 0;
        }
        return _gdiBackBuffer;
    }

    private void ReleaseGdiBackBuffer()
    {
        _gdiBackBuffer?.Dispose();
        _gdiBackBuffer = null;
        _gdiBufW = 0;
        _gdiBufH = 0;
        _gdiBackBufferDirtyFull = true;
        _lastIncrementalDrawVer = 0;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        if (_destRect.IsEmpty || _session.StreamWidth <= 0)
        {
            if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
            var buf = EnsureGdiBackBuffer(g, ClientSize.Width, ClientSize.Height);
            var bg = buf.Graphics;
            bg.Clear(System.Drawing.Color.FromArgb(24, 24, 24));
            var text = "等待遠端畫面傳輸中...";
            var size = bg.MeasureString(text, _waitFont);
            bg.DrawString(text, _waitFont, _waitBrush, (ClientSize.Width - size.Width) / 2, (ClientSize.Height - size.Height) / 2);
            _gdiBackBufferDirtyFull = true;
            _lastIncrementalDrawVer = 0;
            buf.Render(g);
            return;
        }

        if (IsHandleCreated && !DesignMode && TryRenderD3D11())
        {
            if (_gdiBackBuffer != null) ReleaseGdiBackBuffer();
            return;
        }

        if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
        var gdiBuf = EnsureGdiBackBuffer(g, ClientSize.Width, ClientSize.Height);
        long decodedVer = _session.CurrentDecodedFrameVersion;
        if (_gdiBackBufferDirtyFull || decodedVer > _lastRenderedFrameVersion)
        {
            if (_gdiBackBufferDirtyFull && (_destRect.X > 0 || _destRect.Y > 0 || _destRect.Right < ClientSize.Width || _destRect.Bottom < ClientSize.Height))
            {
                gdiBuf.Graphics.Clear(System.Drawing.Color.FromArgb(20, 20, 20));
            }
            RenderFrameForPaint(gdiBuf.Graphics);
            _gdiBackBufferDirtyFull = false;
        }
        gdiBuf.Render(g);
    }

    /// <summary>
    /// 實際繪製影像並依最新解碼影格版本去重回報渲染事件，
    /// 同時支援無 HWND 測試（MediaPipelineBenchmarkHarness / Stage2Batch3RegressionTests）與 GDI+ 後備渲染。
    /// </summary>
    internal bool RenderFrameForPaint(Graphics g)
    {
        if (_destRect.IsEmpty || _session.StreamWidth <= 0) return false;

        long decodedVer = _session.CurrentDecodedFrameVersion;
        int curW = _session.StreamWidth;
        int curH = _session.StreamHeight;
        var renderSw = Stopwatch.StartNew();

        if (decodedVer > _lastRenderedFrameVersion)
        {
            if (_lastIncrementalDrawVer != 0
                && _destRect == _lastIncrementalDestRect
                && curW == _lastIncrementalStreamW
                && curH == _lastIncrementalStreamH)
            {
                _lastIncrementalDrawVer = _session.Decoder.DrawIncrementalTo(g, _destRect, _lastIncrementalDrawVer);
            }
            else
            {
                _lastIncrementalDrawVer = _session.Decoder.DrawFullAndGetVersion(g, _destRect);
                _lastIncrementalDestRect = _destRect;
                _lastIncrementalStreamW = curW;
                _lastIncrementalStreamH = curH;
            }
            renderSw.Stop();

            _lastRenderedFrameVersion = decodedVer;
            _session.ReportFrameRendered(renderSw.Elapsed.TotalMilliseconds, decodedVer);
            return true;
        }

        _session.Decoder.DrawTo(g, _destRect);
        return false;
    }

    private bool EnsureD3D11Initialized()
    {
        lock (_d3dLock)
        {
            if (_d3dInitialized) return true;
            if (_d3dFailed || !IsHandleCreated || DesignMode || ClientSize.Width <= 0 || ClientSize.Height <= 0)
                return false;

            try
            {
                var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 };
                if (D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport, levels, out _device, out _context).Failure)
                {
                    _d3dFailed = true;
                    return false;
                }
                if (_device == null || _context == null)
                {
                    ReleaseD3D11ResourcesLocked();
                    _d3dFailed = true;
                    return false;
                }

                using (var mt = _device.QueryInterfaceOrNull<ID3D11Multithread>())
                {
                    mt?.SetMultithreadProtected(true);
                }

                _videoDevice = _device.QueryInterfaceOrNull<ID3D11VideoDevice>();
                _videoContext = _context.QueryInterfaceOrNull<ID3D11VideoContext>();
                if (_videoDevice == null || _videoContext == null)
                {
                    ReleaseD3D11ResourcesLocked();
                    _d3dFailed = true;
                    return false;
                }

                using var dxgiDev = _device.QueryInterface<IDXGIDevice>();
                using var adapter = dxgiDev.GetAdapter();
                using var factory2 = adapter.GetParent<IDXGIFactory2>();
                factory2.MakeWindowAssociation(Handle, WindowAssociationFlags.IgnoreAll);

                _swapW = ClientSize.Width;
                _swapH = ClientSize.Height;

                var scDesc = new SwapChainDescription1
                {
                    Width = (uint)_swapW,
                    Height = (uint)_swapH,
                    Format = Format.B8G8R8A8_UNorm,
                    Stereo = false,
                    SampleDescription = new SampleDescription(1, 0),
                    BufferUsage = Usage.RenderTargetOutput,
                    BufferCount = 2,
                    Scaling = Scaling.Stretch,
                    SwapEffect = SwapEffect.FlipDiscard,
                    AlphaMode = AlphaMode.Ignore,
                    Flags = SwapChainFlags.None
                };

                try
                {
                    _swapChain = factory2.CreateSwapChainForHwnd(_device, Handle, scDesc);
                }
                catch
                {
                    scDesc.SwapEffect = SwapEffect.FlipSequential;
                    _swapChain = factory2.CreateSwapChainForHwnd(_device, Handle, scDesc);
                }

                _d3dInitialized = true;
                _session.Decoder.ZeroCopyPresenter.AttachCanvas();
                return true;
            }
            catch
            {
                ReleaseD3D11ResourcesLocked();
                _d3dFailed = true;
                return false;
            }
        }
    }

    private void ResizeSwapChainIfReady()
    {
        lock (_d3dLock)
        {
            if (!_d3dInitialized || _swapChain == null) return;
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w <= 0 || h <= 0 || (w == _swapW && h == _swapH)) return;

            try
            {
                _context?.UnsetRenderTargets();
                _vpOutView?.Dispose(); _vpOutView = null;
                _backBuffer?.Dispose(); _backBuffer = null;

                var hr = _swapChain.ResizeBuffers(0, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
                if (hr == Vortice.DXGI.ResultCode.DeviceRemoved || hr == Vortice.DXGI.ResultCode.DeviceReset || hr == Vortice.DXGI.ResultCode.DeviceHung)
                {
                    HandleDeviceLostLocked();
                    return;
                }
                hr.CheckError();
                _swapW = w;
                _swapH = h;
            }
            catch
            {
                ReleaseD3D11ResourcesLocked();
                _d3dFailed = true;
            }
        }
    }

    private bool TryRenderD3D11()
    {
        lock (_d3dLock)
        {
            if (!_d3dInitialized && !EnsureD3D11Initialized())
                return false;

            if (_device == null || _context == null || _videoDevice == null || _videoContext == null || _swapChain == null)
                return false;

            if (ClientSize.Width <= 0 || ClientSize.Height <= 0)
                return false;

            if (ClientSize.Width != _swapW || ClientSize.Height != _swapH)
            {
                ResizeSwapChainIfReady();
                if (!_d3dInitialized) return false;
            }

            long decodedVer = _session.CurrentDecodedFrameVersion;
            var renderSw = Stopwatch.StartNew();
            var presenter = _session.Decoder.ZeroCopyPresenter;
            presenter.AttachCanvas();
            ZeroCopyRenderLease zeroCopyLease = default;
            bool hasZeroCopyLease = false;
            try
            {
                int frameW = _session.Decoder.Width;
                int frameH = _session.Decoder.Height;
                if (frameW <= 0 || frameH <= 0) return false;

                if (_srcTexW != frameW || _srcTexH != frameH || _vp == null || _vpEnum == null)
                {
                    _vpInView?.Dispose(); _vpInView = null;
                    _srcTex?.Dispose(); _srcTex = null;
                    _vpOutView?.Dispose(); _vpOutView = null;
                    ReleaseSharedSlotViewsLocked(disposeTextures: false);
                    _vp?.Dispose(); _vp = null;
                    _vpEnum?.Dispose(); _vpEnum = null;

                    var vpDesc = new VideoProcessorContentDescription
                    {
                        InputFrameFormat = VideoFrameFormat.Progressive,
                        InputFrameRate = new Rational(60, 1),
                        InputWidth = (uint)frameW,
                        InputHeight = (uint)frameH,
                        OutputFrameRate = new Rational(60, 1),
                        OutputWidth = (uint)_swapW,
                        OutputHeight = (uint)_swapH,
                        Usage = VideoUsage.OptimalSpeed
                    };
                    _videoDevice.CreateVideoProcessorEnumerator(ref vpDesc, out _vpEnum).CheckError();
                    _videoDevice.CreateVideoProcessor(_vpEnum!, 0, out _vp).CheckError();

                    _srcTexW = frameW;
                    _srcTexH = frameH;
                    _lastUploadedVersion = 0;
                }

                ID3D11VideoProcessorInputView? activeInputView = null;
                uint cpuVer = _session.Decoder.CpuBufferFrameVersion;
                if (presenter.TryAcquireLatestForRender(out zeroCopyLease))
                {
                    hasZeroCopyLease = true;
                    if (zeroCopyLease.Width == frameW
                        && zeroCopyLease.Height == frameH
                        && unchecked((int)(zeroCopyLease.FrameVersion - cpuVer)) >= 0)
                    {
                        activeInputView = TryGetOrOpenSharedInputViewLocked(in zeroCopyLease);
                        if (activeInputView == null)
                        {
                            presenter.DisableCrossAdapterZeroCopy();
                            presenter.ReleaseRenderRef(zeroCopyLease);
                            hasZeroCopyLease = false;
                        }
                    }
                    else
                    {
                        presenter.ReleaseRenderRef(zeroCopyLease);
                        hasZeroCopyLease = false;
                    }
                }

                if (activeInputView == null)
                {
                    if (_srcTex == null || _vpInView == null)
                    {
                        _vpInView?.Dispose(); _vpInView = null;
                        _srcTex?.Dispose(); _srcTex = null;
                        _srcTex = _device.CreateTexture2D(new Texture2DDescription
                        {
                            Width = (uint)frameW,
                            Height = (uint)frameH,
                            MipLevels = 1,
                            ArraySize = 1,
                            Format = Format.B8G8R8A8_UNorm,
                            SampleDescription = new SampleDescription(1, 0),
                            Usage = ResourceUsage.Default,
                            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
                        });
                        _videoDevice.CreateVideoProcessorInputView(_srcTex, _vpEnum!, new VideoProcessorInputViewDescription
                        {
                            FourCC = 0,
                            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                            Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 }
                        }, out _vpInView).CheckError();
                        _lastUploadedVersion = 0;
                    }

                    if (!_session.Decoder.TryUploadLatestFrameToD3D11(_context, _srcTex, ref _lastUploadedVersion, out int curW, out int curH))
                        return false;

                    if (curW != _srcTexW || curH != _srcTexH)
                        return false;

                    activeInputView = _vpInView;
                }

                if (_backBuffer == null || _vpOutView == null)
                {
                    _vpOutView?.Dispose(); _vpOutView = null;
                    _backBuffer?.Dispose(); _backBuffer = null;
                    _backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
                    _videoDevice.CreateVideoProcessorOutputView(_backBuffer, _vpEnum!, new VideoProcessorOutputViewDescription
                    {
                        ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
                        Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 }
                    }, out _vpOutView).CheckError();
                }

                _videoContext.VideoProcessorSetStreamFrameFormat(_vp!, 0, VideoFrameFormat.Progressive);
                _videoContext.VideoProcessorSetStreamColorSpace(_vp!, 0, new VideoProcessorColorSpace { Usage = 0, RGB_Range = 0, YCbCr_Matrix = 1, Nominal_Range = 2 });
                _videoContext.VideoProcessorSetStreamAlpha(_vp!, 0, false, 1.0f);
                _videoContext.VideoProcessorSetStreamSourceRect(_vp!, 0, true, new RawRect(0, 0, frameW, frameH));
                _videoContext.VideoProcessorSetStreamDestRect(_vp!, 0, true, new RawRect(_destRect.Left, _destRect.Top, _destRect.Right, _destRect.Bottom));
                _videoContext.VideoProcessorSetOutputTargetRect(_vp!, true, new RawRect(0, 0, _swapW, _swapH));
                _videoContext.VideoProcessorSetOutputBackgroundColor(_vp!, false, new VideoColor
                {
                    Rgba = new VideoColorRgba { R = 20f / 255f, G = 20f / 255f, B = 20f / 255f, A = 1f }
                });

                var stream = new VideoProcessorStream { Enable = true, InputSurface = activeInputView! };
                _videoContext.VideoProcessorBlt(_vp!, _vpOutView!, 0, 1, new[] { stream });
                var presentHr = _swapChain.Present(0, PresentFlags.None);
                renderSw.Stop();

                if (presentHr == Vortice.DXGI.ResultCode.DeviceRemoved || presentHr == Vortice.DXGI.ResultCode.DeviceReset || presentHr == Vortice.DXGI.ResultCode.DeviceHung)
                {
                    HandleDeviceLostLocked();
                    return false;
                }
                presentHr.CheckError();

                if (decodedVer > _lastRenderedFrameVersion)
                {
                    _lastRenderedFrameVersion = decodedVer;
                    _session.ReportFrameRendered(renderSw.Elapsed.TotalMilliseconds, decodedVer);
                }
                return true;
            }
            catch
            {
                ReleaseD3D11ResourcesLocked();
                _d3dFailed = true;
                return false;
            }
            finally
            {
                if (hasZeroCopyLease)
                {
                    presenter.ReleaseRenderRef(zeroCopyLease);
                }
            }
        }
    }

    private ID3D11VideoProcessorInputView? TryGetOrOpenSharedInputViewLocked(in ZeroCopyRenderLease lease)
    {
        if (_device == null || _videoDevice == null || _vpEnum == null || (uint)lease.SlotIndex >= _sharedSlots.Length)
            return null;

        var slot = _sharedSlots[lease.SlotIndex];
        if (slot.Texture != null
            && slot.InputView != null
            && slot.SharedHandle == lease.SharedHandle
            && slot.ProducerEpoch == lease.ProducerEpoch
            && slot.CanvasEpoch == lease.CanvasEpoch)
        {
            return slot.InputView;
        }

        slot.InputView?.Dispose(); slot.InputView = null;
        slot.Texture?.Dispose(); slot.Texture = null;
        slot.SharedHandle = IntPtr.Zero;

        try
        {
            var sharedTex = _device.OpenSharedResource<ID3D11Texture2D>(lease.SharedHandle);
            if (sharedTex == null) return null;

            ID3D11VideoProcessorInputView? inView = null;
            try
            {
                _videoDevice.CreateVideoProcessorInputView(sharedTex, _vpEnum, new VideoProcessorInputViewDescription
                {
                    FourCC = 0,
                    ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                    Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 }
                }, out inView).CheckError();

                slot.Texture = sharedTex;
                slot.InputView = inView;
                slot.SharedHandle = lease.SharedHandle;
                slot.ProducerEpoch = lease.ProducerEpoch;
                slot.CanvasEpoch = lease.CanvasEpoch;
                return inView;
            }
            catch
            {
                inView?.Dispose();
                sharedTex.Dispose();
                return null;
            }
        }
        catch
        {
            return null;
        }
    }

    private void ReleaseSharedSlotViewsLocked(bool disposeTextures)
    {
        for (int i = 0; i < _sharedSlots.Length; i++)
        {
            _sharedSlots[i].InputView?.Dispose();
            _sharedSlots[i].InputView = null;
            if (disposeTextures)
            {
                _sharedSlots[i].Texture?.Dispose();
                _sharedSlots[i].Texture = null;
                _sharedSlots[i].SharedHandle = IntPtr.Zero;
                _sharedSlots[i].ProducerEpoch = 0;
                _sharedSlots[i].CanvasEpoch = 0;
            }
        }
    }

    private void HandleDeviceLostLocked()
    {
        _session.Decoder.ZeroCopyPresenter.NotifyDeviceLost();
        ReleaseD3D11ResourcesLocked();
        _d3dRetryCount++;
        if (_d3dRetryCount >= 2)
        {
            _d3dFailed = true;
        }
    }

    private void ReleaseD3D11Resources()
    {
        lock (_d3dLock)
        {
            ReleaseD3D11ResourcesLocked();
        }
    }

    private void ReleaseD3D11ResourcesLocked()
    {
        _session.Decoder.ZeroCopyPresenter.DetachCanvas();
        _d3dInitialized = false;
        ReleaseSharedSlotViewsLocked(disposeTextures: true);
        _vpInView?.Dispose(); _vpInView = null;
        _vpOutView?.Dispose(); _vpOutView = null;
        _srcTex?.Dispose(); _srcTex = null;
        _backBuffer?.Dispose(); _backBuffer = null;
        _vp?.Dispose(); _vp = null;
        _vpEnum?.Dispose(); _vpEnum = null;
        _swapChain?.Dispose(); _swapChain = null;
        _videoContext?.Dispose(); _videoContext = null;
        _videoDevice?.Dispose(); _videoDevice = null;
        _context?.Dispose(); _context = null;
        _device?.Dispose(); _device = null;
        _srcTexW = 0;
        _srcTexH = 0;
        _swapW = 0;
        _swapH = 0;
        _lastUploadedVersion = 0;
    }

    private bool TryMapToRemote(int clientX, int clientY, out int remoteX, out int remoteY)
    {
        int origW = _session.OriginalWidth > 0 ? _session.OriginalWidth : _session.RemoteWidth;
        int origH = _session.OriginalHeight > 0 ? _session.OriginalHeight : _session.RemoteHeight;
        return ResolutionProfileManager.TryMapViewerPointToHostOriginal(
            clientX, clientY, _destRect, origW, origH, out remoteX, out remoteY);
    }

    internal void SimulateMouseMoveForTest(int clientX, int clientY) =>
        OnMouseMove(new MouseEventArgs(MouseButtons.None, 0, clientX, clientY, 0));

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (TryMapToRemote(e.X, e.Y, out int rx, out int ry))
        {
            if (rx != _lastMouseX || ry != _lastMouseY)
            {
                _lastMouseX = rx;
                _lastMouseY = ry;
                _session.SendMouseMove(rx, ry);
            }
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (TryMapToRemote(e.X, e.Y, out int rx, out int ry))
        {
            _lastMouseX = rx;
            _lastMouseY = ry;
            _session.SendMouseMove(rx, ry);
            var btn = MapButton(e.Button);
            if (btn.HasValue) _session.SendMouseButton(btn.Value, true, rx, ry);
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (TryMapToRemote(e.X, e.Y, out int rx, out int ry))
        {
            var btn = MapButton(e.Button);
            if (btn.HasValue) _session.SendMouseButton(btn.Value, false, rx, ry);
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (TryMapToRemote(e.X, e.Y, out int rx, out int ry))
        {
            _session.SendMouseWheel(e.Delta, horizontal: false, rx, ry);
        }
    }

    private static MouseButtonId? MapButton(MouseButtons btn) => btn switch
    {
        MouseButtons.Left => MouseButtonId.Left,
        MouseButtons.Right => MouseButtonId.Right,
        MouseButtons.Middle => MouseButtonId.Middle,
        MouseButtons.XButton1 => MouseButtonId.X1,
        MouseButtons.XButton2 => MouseButtonId.X2,
        _ => null
    };

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ReleaseGdiBackBuffer();
            ReleaseD3D11Resources();
            Cursor? owned;
            IntPtr ownedHandle;
            lock (_cursorLock)
            {
                _cursorDisposed = true;
                owned = _ownedCustomCursor;
                ownedHandle = _ownedCustomCursorHandle;
                _ownedCustomCursor = null;
                _ownedCustomCursorHandle = IntPtr.Zero;
                Cursor = Cursors.Default;
            }
            if (owned != null)
            {
                CursorHandleManager.UnpinAndDisposeIfOwned(owned, ownedHandle);
            }
            _waitFont.Dispose();
            _waitBrush.Dispose();
        }
        base.Dispose(disposing);
    }
}
