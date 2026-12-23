using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using RemoteDesk.Common;

namespace RemoteDesk.Audio;

/// <summary>
/// 主機端 Windows 原生 WASAPI Loopback 系統音訊擷取器：
/// - 無須安裝任何虛擬音效卡驅動，直接擷取系統預設輸出裝置之混音音訊。
/// - 自動偵測預設播放裝置切換（例如插入耳機／切換喇叭）並無縫重啟擷取。
/// - 無音效裝置（如無頭伺服器／虛擬機）時優雅降級且絕不拋出致命例外。
/// </summary>
internal sealed class WasapiAudioCapturer : IDisposable
{
    private sealed class DeviceNotificationSink : IMMNotificationClient
    {
        private readonly Action _onRenderDeviceChanged;
        public DeviceNotificationSink(Action onRenderDeviceChanged) => _onRenderDeviceChanged = onRenderDeviceChanged;

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (flow == DataFlow.Render && (role == Role.Multimedia || role == Role.Console))
                _onRenderDeviceChanged();
        }

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
        public void OnDeviceAdded(string pwstrDeviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }

    private readonly PcmFrameHandler _onPcmFrame;
    private readonly Action? _onDeviceRestarted;
    private readonly object _lock = new();
    private MMDeviceEnumerator? _enumerator;
    private DeviceNotificationSink? _notifySink;
    private WasapiLoopbackCapture? _capture;
    private Pcm48kStereoResampler? _resampler;
    private bool _running;
    private bool _disposed;
    private int _restartScheduled;
    private bool _loggedUnavailable;

    public bool IsRunning => Volatile.Read(ref _running);

    public WasapiAudioCapturer(PcmFrameHandler onPcmFrame, Action? onDeviceRestarted = null)
    {
        _onPcmFrame = onPcmFrame ?? throw new ArgumentNullException(nameof(onPcmFrame));
        _onDeviceRestarted = onDeviceRestarted;

        try
        {
            _enumerator = new MMDeviceEnumerator();
            _notifySink = new DeviceNotificationSink(ScheduleDeviceRestart);
            _enumerator.RegisterEndpointNotificationCallback(_notifySink);
        }
        catch (Exception ex)
        {
            Log.Warn($"[AudioCapture] 無法註冊音訊裝置切換通知: {ex.Message}");
        }
    }

    public bool Start()
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (_running && _capture != null) return true;
            return StartCaptureLocked();
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _running = false;
            StopCaptureLocked();
        }
    }

    private bool StartCaptureLocked()
    {
        StopCaptureLocked();
        try
        {
            var device = _enumerator?.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                         ?? WasapiLoopbackCapture.GetDefaultLoopbackCaptureDevice();
            if (device == null)
            {
                LogUnavailableOnce("系統無可用的預設音訊輸出裝置");
                return false;
            }

            var cap = new WasapiLoopbackCapture(device);
            var wf = cap.WaveFormat;
            bool isFloat = wf.Encoding == WaveFormatEncoding.IeeeFloat ||
                           (wf is WaveFormatExtensible ext && ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71"));

            var resampler = new Pcm48kStereoResampler(
                wf.SampleRate,
                wf.Channels,
                wf.BitsPerSample,
                isFloat);

            cap.DataAvailable += (_, e) =>
            {
                if (e.BytesRecorded <= 0 || !Volatile.Read(ref _running)) return;
                try
                {
                    resampler.Process(e.Buffer.AsSpan(0, e.BytesRecorded), _onPcmFrame);
                }
                catch { }
            };

            cap.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null && Volatile.Read(ref _running) && !_disposed)
                {
                    Log.Warn($"[AudioCapture] WASAPI 擷取中斷，將嘗試切換裝置復原: {e.Exception.Message}");
                    ScheduleDeviceRestart();
                }
            };

            _capture = cap;
            _resampler = resampler;
            _running = true;
            _loggedUnavailable = false;
            cap.StartRecording();
            Log.Info($"[AudioCapture] WASAPI Loopback 啟動成功 ({device.FriendlyName}, {wf.SampleRate}Hz/{wf.Channels}ch/{wf.BitsPerSample}bit, float={isFloat})");
            return true;
        }
        catch (Exception ex)
        {
            _running = false;
            StopCaptureLocked();
            LogUnavailableOnce(ex.Message);
            return false;
        }
    }

    private void StopCaptureLocked()
    {
        var cap = _capture;
        _capture = null;
        _resampler = null;
        if (cap != null)
        {
            try { cap.StopRecording(); } catch { }
            try { cap.Dispose(); } catch { }
        }
    }

    private void ScheduleDeviceRestart()
    {
        if (_disposed || !Volatile.Read(ref _running)) return;
        if (Interlocked.CompareExchange(ref _restartScheduled, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250).ConfigureAwait(false);
                bool restarted = false;
                lock (_lock)
                {
                    if (!_disposed && _running)
                    {
                        restarted = StartCaptureLocked();
                    }
                }
                if (restarted)
                {
                    try { _onDeviceRestarted?.Invoke(); } catch { }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _restartScheduled, 0);
            }
        });
    }

    private void LogUnavailableOnce(string reason)
    {
        if (!_loggedUnavailable)
        {
            _loggedUnavailable = true;
            Log.Info($"[AudioCapture] 本機無法啟動系統音效擷取（將維持純畫面模式）: {reason}");
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _running = false;
            StopCaptureLocked();
            if (_enumerator != null && _notifySink != null)
            {
                try { _enumerator.UnregisterEndpointNotificationCallback(_notifySink); } catch { }
            }
            try { _enumerator?.Dispose(); } catch { }
            _enumerator = null;
            _notifySink = null;
        }
    }
}
