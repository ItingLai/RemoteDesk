namespace RemoteDesk.Net;

internal readonly record struct CoalescedMouseMove(int X, int Y, int DeltaX, int DeltaY, bool HasRelativeDelta);

/// <summary>
/// 純 C# 零等待輸入合併調度器：
/// - 當 Lane 0 輸入排程閒置 (inflight == 0) 時，立即零延遲送出滑鼠移動（支援 500–1000Hz 事件率）。
/// - 當前一筆 Lane 0 傳送尚未完成時，將後續移動合併為最新 (X, Y) 與累積相對位移 (DeltaX, DeltaY)，於完成瞬間立刻補送。
/// - 鍵盤、滑鼠按鍵、滾輪與 IME 事件絕不合併遺失，嚴格 FIFO 順序派送。
/// </summary>
internal sealed class InputCoalescer : IDisposable
{
    private readonly Func<CoalescedMouseMove, CancellationToken, ValueTask> _dispatchMoveAsync;
    private readonly object _lock = new();
    private readonly Queue<OrderedWorkItem> _orderedQueue = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private int _inflight;
    private bool _hasPendingMove;
    private int _pendingX;
    private int _pendingY;
    private int _pendingDx;
    private int _pendingDy;
    private bool _pendingHasDelta;
    private bool _disposed;

    private long _totalMovesSubmitted;
    private long _totalMovesDispatched;
    private long _totalMovesCoalesced;
    private long _totalOrderedSubmitted;
    private long _totalOrderedDispatched;

    private readonly record struct OrderedWorkItem(
        bool IsMove,
        CoalescedMouseMove Move,
        Func<CancellationToken, ValueTask>? Action);

    public InputCoalescer(Func<CoalescedMouseMove, CancellationToken, ValueTask> dispatchMoveAsync)
    {
        _dispatchMoveAsync = dispatchMoveAsync ?? throw new ArgumentNullException(nameof(dispatchMoveAsync));
    }

    public int InflightCount => Volatile.Read(ref _inflight);
    public long TotalMovesSubmitted => Interlocked.Read(ref _totalMovesSubmitted);
    public long TotalMovesDispatched => Interlocked.Read(ref _totalMovesDispatched);
    public long TotalMovesCoalesced => Interlocked.Read(ref _totalMovesCoalesced);
    public long TotalOrderedSubmitted => Interlocked.Read(ref _totalOrderedSubmitted);
    public long TotalOrderedDispatched => Interlocked.Read(ref _totalOrderedDispatched);
    public bool HasPendingMove { get { lock (_lock) return _hasPendingMove; } }

    public void SubmitMouseMove(int x, int y, int deltaX = 0, int deltaY = 0, bool hasRelativeDelta = false)
    {
        Interlocked.Increment(ref _totalMovesSubmitted);

        bool dispatchNow = false;
        CoalescedMouseMove immediateMove = default;

        lock (_lock)
        {
            if (_disposed) return;

            if (_inflight == 0 && _orderedQueue.Count == 0 && !_hasPendingMove)
            {
                _inflight = 1;
                dispatchNow = true;
                immediateMove = new CoalescedMouseMove(x, y, deltaX, deltaY, hasRelativeDelta);
            }
            else
            {
                if (_hasPendingMove)
                {
                    Interlocked.Increment(ref _totalMovesCoalesced);
                }
                _hasPendingMove = true;
                _pendingX = x;
                _pendingY = y;
                if (hasRelativeDelta)
                {
                    _pendingDx += deltaX;
                    _pendingDy += deltaY;
                    _pendingHasDelta = true;
                }
            }
        }

        if (dispatchNow)
        {
            StartMoveDispatch(immediateMove);
        }
    }

    public void SubmitOrdered(Func<CancellationToken, ValueTask> sendOrderedAsync)
    {
        ArgumentNullException.ThrowIfNull(sendOrderedAsync);
        Interlocked.Increment(ref _totalOrderedSubmitted);

        bool dispatchNow = false;

        lock (_lock)
        {
            if (_disposed) return;

            if (_inflight == 0 && _orderedQueue.Count == 0 && !_hasPendingMove)
            {
                _inflight = 1;
                dispatchNow = true;
            }
            else
            {
                // 若有待送滑鼠移動，先將其鎖定於點擊/按鍵之前，維持游標與按鍵的因果順序
                if (_hasPendingMove)
                {
                    var move = TakePendingMoveLocked();
                    _orderedQueue.Enqueue(new OrderedWorkItem(IsMove: true, move, Action: null));
                }
                _orderedQueue.Enqueue(new OrderedWorkItem(IsMove: false, default, sendOrderedAsync));
            }
        }

        if (dispatchNow)
        {
            StartOrderedDispatch(sendOrderedAsync);
        }
    }

    private CoalescedMouseMove TakePendingMoveLocked()
    {
        var move = new CoalescedMouseMove(_pendingX, _pendingY, _pendingDx, _pendingDy, _pendingHasDelta);
        _hasPendingMove = false;
        _pendingDx = 0;
        _pendingDy = 0;
        _pendingHasDelta = false;
        return move;
    }

    private void StartMoveDispatch(CoalescedMouseMove move)
    {
        Interlocked.Increment(ref _totalMovesDispatched);
        ValueTask vt;
        try
        {
            vt = _dispatchMoveAsync(move, _disposeCts.Token);
        }
        catch
        {
            ContinueDrainAfterStep();
            return;
        }

        if (vt.IsCompletedSuccessfully)
        {
            ContinueDrainAfterStep();
        }
        else
        {
            _ = AwaitAndDrainAsync(vt);
        }
    }

    private void StartOrderedDispatch(Func<CancellationToken, ValueTask> action)
    {
        Interlocked.Increment(ref _totalOrderedDispatched);
        ValueTask vt;
        try
        {
            vt = action(_disposeCts.Token);
        }
        catch
        {
            ContinueDrainAfterStep();
            return;
        }

        if (vt.IsCompletedSuccessfully)
        {
            ContinueDrainAfterStep();
        }
        else
        {
            _ = AwaitAndDrainAsync(vt);
        }
    }

    private async Task AwaitAndDrainAsync(ValueTask firstPending)
    {
        try
        {
            await firstPending.ConfigureAwait(false);
        }
        catch { }

        await DrainLoopAsync().ConfigureAwait(false);
    }

    private void ContinueDrainAfterStep()
    {
        while (true)
        {
            OrderedWorkItem? nextOrdered = null;
            CoalescedMouseMove? nextMove = null;

            lock (_lock)
            {
                if (_disposed || _disposeCts.IsCancellationRequested)
                {
                    _orderedQueue.Clear();
                    _hasPendingMove = false;
                    _inflight = 0;
                    return;
                }

                if (_orderedQueue.Count > 0)
                {
                    nextOrdered = _orderedQueue.Dequeue();
                }
                else if (_hasPendingMove)
                {
                    nextMove = TakePendingMoveLocked();
                }
                else
                {
                    _inflight = 0;
                    return;
                }
            }

            ValueTask vt;
            if (nextOrdered is { } item)
            {
                if (item.IsMove)
                {
                    Interlocked.Increment(ref _totalMovesDispatched);
                    try { vt = _dispatchMoveAsync(item.Move, _disposeCts.Token); }
                    catch { continue; }
                }
                else
                {
                    Interlocked.Increment(ref _totalOrderedDispatched);
                    try { vt = item.Action!(_disposeCts.Token); }
                    catch { continue; }
                }
            }
            else
            {
                Interlocked.Increment(ref _totalMovesDispatched);
                try { vt = _dispatchMoveAsync(nextMove!.Value, _disposeCts.Token); }
                catch { continue; }
            }

            if (!vt.IsCompletedSuccessfully)
            {
                _ = AwaitAndDrainAsync(vt);
                return;
            }
        }
    }

    private async Task DrainLoopAsync()
    {
        while (true)
        {
            OrderedWorkItem? nextOrdered = null;
            CoalescedMouseMove? nextMove = null;

            lock (_lock)
            {
                if (_disposed || _disposeCts.IsCancellationRequested)
                {
                    _orderedQueue.Clear();
                    _hasPendingMove = false;
                    _inflight = 0;
                    return;
                }

                if (_orderedQueue.Count > 0)
                {
                    nextOrdered = _orderedQueue.Dequeue();
                }
                else if (_hasPendingMove)
                {
                    nextMove = TakePendingMoveLocked();
                }
                else
                {
                    _inflight = 0;
                    return;
                }
            }

            if (nextOrdered is { } item)
            {
                if (item.IsMove)
                {
                    Interlocked.Increment(ref _totalMovesDispatched);
                    try { await _dispatchMoveAsync(item.Move, _disposeCts.Token).ConfigureAwait(false); }
                    catch { }
                }
                else
                {
                    Interlocked.Increment(ref _totalOrderedDispatched);
                    try { await item.Action!(_disposeCts.Token).ConfigureAwait(false); }
                    catch { }
                }
            }
            else
            {
                Interlocked.Increment(ref _totalMovesDispatched);
                try { await _dispatchMoveAsync(nextMove!.Value, _disposeCts.Token).ConfigureAwait(false); }
                catch { }
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _orderedQueue.Clear();
            _hasPendingMove = false;
        }
        try { _disposeCts.Cancel(); } catch { }
        try { _disposeCts.Dispose(); } catch { }
    }
}
