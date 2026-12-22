using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using RemoteDesk.Common;
using RemoteDesk.Native;

namespace RemoteDesk.Viewer;

/// <summary>
/// 全域低階鍵盤攔截器 (WH_KEYBOARD_LL)：
/// 以 Channel 非同步卸載網路發送，確保 HookCallback 於微秒內返回不觸發 Windows LowLevelHooksTimeout 逾時卸載。
/// </summary>
internal sealed class KeyboardHook : IDisposable
{
    private IntPtr _hHook = IntPtr.Zero;
    private Win32.LowLevelProc? _proc;
    private readonly Func<bool> _isViewerActive;
    private readonly Action<ushort, ushort, KeyFlags> _onKeyEvent;
    private readonly Func<bool>? _isFullscreen;
    private readonly Action? _onExitFullscreen;
    private readonly Channel<(ushort Vk, ushort Scan, KeyFlags Flags)> _channel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _consumerTask;
    private bool _disposed;

    public KeyboardHook(
        Func<bool> isViewerActive,
        Action<ushort, ushort, KeyFlags> onKeyEvent,
        Func<bool>? isFullscreen = null,
        Action? onExitFullscreen = null)
        : this(isViewerActive, onKeyEvent, isFullscreen, onExitFullscreen, installHook: true)
    {
    }

    internal KeyboardHook(
        Func<bool> isViewerActive,
        Action<ushort, ushort, KeyFlags> onKeyEvent,
        Func<bool>? isFullscreen,
        Action? onExitFullscreen,
        bool installHook)
    {
        _isViewerActive = isViewerActive;
        _onKeyEvent = onKeyEvent;
        _isFullscreen = isFullscreen;
        _onExitFullscreen = onExitFullscreen;
        _channel = Channel.CreateBounded<(ushort, ushort, KeyFlags)>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _consumerTask = Task.Run(ConsumeLoopAsync);
        if (installHook)
        {
            Install();
        }
    }

    internal bool EnqueueKeyEventForTest(ushort vk, ushort scan, KeyFlags flags) =>
        _channel.Writer.TryWrite((vk, scan, flags));

    internal Task WaitConsumerDrainForTestAsync()
    {
        _channel.Writer.TryComplete();
        return _consumerTask;
    }

    private void Install()
    {
        _proc = HookCallback;
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        var hMod = Win32.GetModuleHandle(curModule?.ModuleName);
        _hHook = Win32.SetWindowsHookEx(Win32.WH_KEYBOARD_LL, _proc, hMod, 0);
        if (_hHook == IntPtr.Zero)
        {
            Log.Warn($"無法安裝低階鍵盤 Hook，錯誤代碼: {Marshal.GetLastWin32Error()}");
        }
    }

    private async Task ConsumeLoopAsync()
    {
        try
        {
            while (await _channel.Reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                while (_channel.Reader.TryRead(out var item))
                {
                    try
                    {
                        _onKeyEvent(item.Vk, item.Scan, item.Flags);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"[KeyboardHook] 非同步轉發按鍵失敗: {ex.Message}");
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private unsafe IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && lParam != IntPtr.Zero && _isViewerActive())
        {
            var kbd = *(Win32.KBDLLHOOKSTRUCT*)lParam;

            if (kbd.dwExtraInfo == Protocol.InjectedMarker)
            {
                return Win32.CallNextHookEx(_hHook, nCode, wParam, lParam);
            }

            int msg = (int)wParam;
            bool isUp = msg == Win32.WM_KEYUP || msg == Win32.WM_SYSKEYUP;
            bool isExt = (kbd.flags & Win32.LLKHF_EXTENDED) != 0;

            var flags = KeyFlags.None;
            if (isUp) flags |= KeyFlags.Up;
            if (isExt) flags |= KeyFlags.Extended;

            ushort vk = (ushort)kbd.vkCode;
            ushort scan = (ushort)kbd.scanCode;

            if (vk == 0x1B && _isFullscreen?.Invoke() == true)
            {
                if (!isUp)
                {
                    _onExitFullscreen?.Invoke();
                }
                return (IntPtr)1;
            }

            bool isWinKey = vk == 0x5B || vk == 0x5C;
            bool isTabKey = vk == 0x09;
            bool isAltDown = (Win32.GetAsyncKeyState(0x12) & 0x8000) != 0;

            _channel.Writer.TryWrite((vk, scan, flags));

            if (isWinKey || (isAltDown && isTabKey))
            {
                return (IntPtr)1;
            }
        }

        return Win32.CallNextHookEx(_hHook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hHook != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_hHook);
            _hHook = IntPtr.Zero;
        }
        _channel.Writer.TryComplete();
        try { _cts.Cancel(); } catch { }
        try { _consumerTask.Wait(100); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}
