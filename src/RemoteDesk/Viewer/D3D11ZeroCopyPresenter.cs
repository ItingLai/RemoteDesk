using System.Runtime.InteropServices;
using RemoteDesk.Common;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace RemoteDesk.Viewer;

internal readonly record struct ZeroCopyRenderLease(
    int SlotIndex,
    IntPtr SharedHandle,
    int Width,
    int Height,
    uint FrameVersion,
    long ProducerEpoch,
    long CanvasEpoch);

/// <summary>
/// 零拷貝 GPU 視訊呈現橋接器：
/// 管理 DecodeLoopAsync (ThreadPool) 與 DesktopCanvas (UI Thread) 之間鎖保護、參考計數的共享 GPU BGRA 紋理池 (ResourceOptionFlags.Shared)。
/// 僅在已建立 HWND 的 DesktopCanvas D3D11 呈現器作用時略過每幀 8.29MB CPU 讀回；
/// 支援裝置遺失 (DEVICE_REMOVED/RESET) 紀元切換、無頭渲染與縮圖擷取時的同步按需 GPU→CPU 讀回。
/// </summary>
internal sealed unsafe class D3D11ZeroCopyPresenter : IDisposable
{
    public const int SlotCount = 3;

    private sealed class ProducerSlot
    {
        public ID3D11Texture2D? Texture;
        public ID3D11VideoProcessorOutputView? OutputView;
        public IntPtr SharedHandle;
        public int Width;
        public int Height;
        public uint FrameVersion;
        public int ReaderRefCount;
        public bool WriterActive;
        public long SlotEpoch;
    }

    private readonly object _lock = new();
    private readonly object _readbackLock = new();
    private readonly ProducerSlot[] _slots = new ProducerSlot[SlotCount];

    private ID3D11Device? _producerDevice;
    private ID3D11DeviceContext? _producerContext;
    private ID3D11Texture2D? _readbackStaging;
    private int _readbackStagingW;
    private int _readbackStagingH;

    private int _latestSlotIdx = -1;
    private uint _latestGpuFrameVersion;
    private long _producerEpoch = 1;
    private long _canvasEpoch = 1;
    private bool _canvasAttached;
    private bool _disabledCrossAdapter;
    private bool _disposed;

    // 測試與診斷計數器
    private long _zeroCopyFramesPublished;
    private long _onDemandReadbackCount;

    public D3D11ZeroCopyPresenter()
    {
        for (int i = 0; i < SlotCount; i++)
            _slots[i] = new ProducerSlot();
    }

    public bool IsCanvasAttached
    {
        get
        {
            lock (_lock)
                return !_disposed && _canvasAttached && !_disabledCrossAdapter;
        }
    }

    public uint LatestGpuFrameVersion
    {
        get
        {
            lock (_lock)
                return _latestGpuFrameVersion;
        }
    }

    public long CanvasEpoch
    {
        get
        {
            lock (_lock)
                return _canvasEpoch;
        }
    }

    public long ProducerEpoch
    {
        get
        {
            lock (_lock)
                return _producerEpoch;
        }
    }

    public long ZeroCopyFramesPublished => Interlocked.Read(ref _zeroCopyFramesPublished);
    public long OnDemandReadbackCount => Interlocked.Read(ref _onDemandReadbackCount);

    public long AttachCanvas()
    {
        lock (_lock)
        {
            if (_disposed) return _canvasEpoch;
            if (!_canvasAttached)
            {
                _canvasAttached = true;
                _canvasEpoch++;
            }
            return _canvasEpoch;
        }
    }

    public void DetachCanvas()
    {
        lock (_lock)
        {
            if (_canvasAttached)
            {
                _canvasAttached = false;
                _canvasEpoch++;
            }
            else
            {
                _canvasEpoch++;
            }
        }
    }

    public void NotifyDeviceLost()
    {
        lock (_lock)
        {
            _canvasAttached = false;
            _canvasEpoch++;
        }
    }

    public void DisableCrossAdapterZeroCopy()
    {
        lock (_lock)
        {
            _disabledCrossAdapter = true;
            _canvasEpoch++;
        }
    }

    /// <summary>
    /// 供解碼執行緒 (MfVideoDecoder) 取得可用寫入槽位，並在生產端 GPU 裝置上確保共享紋理與 VideoProcessorOutputView 就緒。
    /// </summary>
    internal bool TryPrepareWriteSlot(
        D3D11VideoColorConverter converter,
        int width,
        int height,
        out int slotIndex,
        out ID3D11VideoProcessorOutputView? outputView)
    {
        slotIndex = -1;
        outputView = null;
        if (converter == null || width <= 0 || height <= 0) return false;

        lock (_lock)
        {
            if (_disposed || !_canvasAttached || _disabledCrossAdapter)
                return false;

            if (!ReferenceEquals(_producerDevice, converter.Device))
            {
                ReleaseProducerResourcesLocked(forceImmediate: false);
                _producerDevice = converter.Device;
                _producerContext = converter.Context;
                _producerEpoch++;
            }

            // 挑選目前沒有 Reader 持有且非最新已發佈的槽位
            int chosen = -1;
            for (int i = 0; i < SlotCount; i++)
            {
                if (_slots[i].ReaderRefCount == 0 && !_slots[i].WriterActive && i != _latestSlotIdx)
                {
                    chosen = i;
                    break;
                }
            }
            if (chosen < 0)
            {
                for (int i = 0; i < SlotCount; i++)
                {
                    if (_slots[i].ReaderRefCount == 0 && !_slots[i].WriterActive)
                    {
                        chosen = i;
                        break;
                    }
                }
            }
            if (chosen < 0) return false;

            var slot = _slots[chosen];
            if (slot.Texture == null || slot.OutputView == null || slot.Width != width || slot.Height != height)
            {
                slot.OutputView?.Dispose();
                slot.OutputView = null;
                slot.Texture?.Dispose();
                slot.Texture = null;
                slot.SharedHandle = IntPtr.Zero;
                slot.Width = 0;
                slot.Height = 0;

                if (!converter.TryCreateSharedBgraTarget(width, height, out var tex, out var outView, out var sharedHandle)
                    || tex == null || outView == null || sharedHandle == IntPtr.Zero)
                {
                    tex?.Dispose();
                    outView?.Dispose();
                    return false;
                }

                slot.Texture = tex;
                slot.OutputView = outView;
                slot.SharedHandle = sharedHandle;
                slot.Width = width;
                slot.Height = height;
                slot.SlotEpoch = ++_producerEpoch;
            }

            slot.WriterActive = true;
            slotIndex = chosen;
            outputView = slot.OutputView;
            return true;
        }
    }

    private static void DisposeSlotResourcesLocked(ProducerSlot slot)
    {
        slot.OutputView?.Dispose();
        slot.OutputView = null;
        slot.Texture?.Dispose();
        slot.Texture = null;
        slot.SharedHandle = IntPtr.Zero;
        slot.Width = 0;
        slot.Height = 0;
        slot.FrameVersion = 0;
    }

    internal void CommitWriteSlot(int slotIndex, uint frameVersion)
    {
        lock (_lock)
        {
            if ((uint)slotIndex >= SlotCount) return;
            var slot = _slots[slotIndex];
            slot.WriterActive = false;
            if (_disposed)
            {
                if (slot.ReaderRefCount == 0)
                {
                    DisposeSlotResourcesLocked(slot);
                }
                return;
            }

            slot.FrameVersion = frameVersion;
            _latestSlotIdx = slotIndex;
            _latestGpuFrameVersion = frameVersion;
            Interlocked.Increment(ref _zeroCopyFramesPublished);
        }
    }

    internal void AbortWriteSlot(int slotIndex)
    {
        lock (_lock)
        {
            if ((uint)slotIndex >= SlotCount) return;
            var slot = _slots[slotIndex];
            slot.WriterActive = false;
            if (_disposed && slot.ReaderRefCount == 0)
            {
                DisposeSlotResourcesLocked(slot);
            }
        }
    }

    /// <summary>
    /// 供 DesktopCanvas UI 執行緒於鎖定下借用最新已發佈的 GPU 共享紋理句柄進行 VideoProcessorBlt 呈現。
    /// 呼叫端必須於 finally 呼叫 ReleaseRenderRef(lease)。
    /// </summary>
    public bool TryAcquireLatestForRender(out ZeroCopyRenderLease lease)
    {
        lease = default;
        lock (_lock)
        {
            if (_disposed || !_canvasAttached || _disabledCrossAdapter || _latestSlotIdx < 0)
                return false;

            var slot = _slots[_latestSlotIdx];
            if (slot.WriterActive || slot.Texture == null || slot.SharedHandle == IntPtr.Zero || slot.FrameVersion == 0)
                return false;

            slot.ReaderRefCount++;
            lease = new ZeroCopyRenderLease(
                _latestSlotIdx,
                slot.SharedHandle,
                slot.Width,
                slot.Height,
                slot.FrameVersion,
                slot.SlotEpoch,
                _canvasEpoch);
            return true;
        }
    }

    public void ReleaseRenderRef(in ZeroCopyRenderLease lease)
    {
        lock (_lock)
        {
            if ((uint)lease.SlotIndex >= SlotCount) return;
            var slot = _slots[lease.SlotIndex];
            if (slot.ReaderRefCount > 0)
                slot.ReaderRefCount--;

            if (_disposed && slot.ReaderRefCount == 0 && !slot.WriterActive)
            {
                DisposeSlotResourcesLocked(slot);
            }
        }
    }

    /// <summary>
    /// 同步按需將最新 GPU 共享紋理讀回至 CPU BGRA 緩衝區（供無頭渲染、GDI 後備、CreateThumbnail 與 GPU 後續 CPU 圖塊更新使用）。
    /// </summary>
    public bool TryReadbackLatestToCpu(byte* dstBgra, int dstStride, int expectedW, int expectedH, out uint frameVersion)
    {
        frameVersion = 0;
        if (dstBgra == null || expectedW <= 0 || expectedH <= 0) return false;

        int slotIdx;
        ID3D11Texture2D? srcTex;
        ID3D11Device? dev;
        ID3D11DeviceContext? ctx;
        int texW;
        int texH;

        lock (_lock)
        {
            if (_disposed || _latestSlotIdx < 0 || _producerDevice == null || _producerContext == null)
                return false;

            slotIdx = _latestSlotIdx;
            var slot = _slots[slotIdx];
            if (slot.WriterActive || slot.Texture == null || slot.FrameVersion == 0)
                return false;

            slot.ReaderRefCount++;
            srcTex = slot.Texture;
            dev = _producerDevice;
            ctx = _producerContext;
            texW = slot.Width;
            texH = slot.Height;
            frameVersion = slot.FrameVersion;
        }

        try
        {
            lock (_readbackLock)
            {
                if (Volatile.Read(ref _disposed)) return false;
                if (_readbackStaging == null || _readbackStagingW != texW || _readbackStagingH != texH)
                {
                    _readbackStaging?.Dispose();
                    _readbackStaging = null;
                    if (Volatile.Read(ref _disposed)) return false;
                    _readbackStaging = dev.CreateTexture2D(new Texture2DDescription
                    {
                        Width = (uint)texW,
                        Height = (uint)texH,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.B8G8R8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Staging,
                        BindFlags = BindFlags.None,
                        CPUAccessFlags = CpuAccessFlags.Read,
                    });
                    _readbackStagingW = texW;
                    _readbackStagingH = texH;
                }

                ctx.CopyResource(_readbackStaging, srcTex);
                var map = ctx.Map(_readbackStaging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    int copyW = Math.Min(expectedW, texW);
                    int copyH = Math.Min(expectedH, texH);
                    int copyRowBytes = copyW * 4;
                    byte* pSrc = (byte*)map.DataPointer;
                    if (map.RowPitch == dstStride && copyRowBytes == dstStride)
                    {
                        Buffer.MemoryCopy(pSrc, dstBgra, (long)dstStride * copyH, (long)dstStride * copyH);
                    }
                    else
                    {
                        for (int y = 0; y < copyH; y++)
                        {
                            Buffer.MemoryCopy(pSrc + (long)y * map.RowPitch, dstBgra + (long)y * dstStride, copyRowBytes, copyRowBytes);
                        }
                    }
                }
                finally
                {
                    ctx.Unmap(_readbackStaging, 0);
                }
            }

            Interlocked.Increment(ref _onDemandReadbackCount);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            lock (_lock)
            {
                if ((uint)slotIdx < SlotCount && _slots[slotIdx].ReaderRefCount > 0)
                    _slots[slotIdx].ReaderRefCount--;

                if (_disposed && (uint)slotIdx < SlotCount && _slots[slotIdx].ReaderRefCount == 0 && !_slots[slotIdx].WriterActive)
                {
                    DisposeSlotResourcesLocked(_slots[slotIdx]);
                }
            }
        }
    }

    private void ReleaseProducerResourcesLocked(bool forceImmediate)
    {
        for (int i = 0; i < SlotCount; i++)
        {
            var s = _slots[i];
            if (forceImmediate || (s.ReaderRefCount == 0 && !s.WriterActive))
            {
                DisposeSlotResourcesLocked(s);
            }
        }
        _latestSlotIdx = -1;
        _latestGpuFrameVersion = 0;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _canvasAttached = false;
            _canvasEpoch++;
            _producerEpoch++;
            ReleaseProducerResourcesLocked(forceImmediate: false);
            _producerDevice = null;
            _producerContext = null;
        }
        lock (_readbackLock)
        {
            _readbackStaging?.Dispose();
            _readbackStaging = null;
            _readbackStagingW = 0;
            _readbackStagingH = 0;
        }
    }
}
