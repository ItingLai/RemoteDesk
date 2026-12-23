using System.Buffers.Binary;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using RemoteDesk.Common;

namespace RemoteDesk.Audio;

/// <summary>
/// 檢視端低延遲 WASAPI 音訊播放器：
/// - 內建自適應 40–60ms Jitter Buffer 與純託管 Opus 解碼器（支援 In-Band FEC 與 PLC）。
/// - 支援即時靜音（零爆音平滑淡出）與音量控制（0..100%）。
/// - 自動偵測本機預設播放裝置變更（耳機／喇叭熱切換）並無縫重啟。
/// </summary>
internal sealed class WasapiAudioPlayer : IDisposable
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

    /// <summary>
    /// 專供 WasapiOut 拉取的 48kHz / 16-bit / 立體聲 WaveProvider：
    /// 由於 WASAPI 共享模式單次請求常為 10ms（1920 bytes）而 Opus 每幀為 20ms（3840 bytes），
    /// 透過內部餘數緩衝區精準對齊，避免零散截斷與額外 GC。
    /// </summary>
    private sealed class JitterBufferWaveProvider : IWaveProvider
    {
        private readonly AudioJitterBuffer _jitter;
        private readonly OpusAudioDecoder _decoder;
        private readonly Func<float> _getGain;
        private readonly short[] _pcmFrame = new short[AudioFormatSpec.FrameTotalSamples];
        private readonly byte[] _frameBytes = new byte[AudioFormatSpec.FramePcmBytes];
        private int _remainderOffset;
        private int _remainderCount;
        private float _appliedGain = 1.0f;

        public WaveFormat WaveFormat { get; } = new(AudioFormatSpec.SampleRate, AudioFormatSpec.BitsPerSample, AudioFormatSpec.Channels);

        public JitterBufferWaveProvider(AudioJitterBuffer jitter, OpusAudioDecoder decoder, Func<float> getGain)
        {
            _jitter = jitter;
            _decoder = decoder;
            _getGain = getGain;
        }

        public void ResetRemainder()
        {
            _remainderOffset = 0;
            _remainderCount = 0;
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            int written = 0;
            while (written < count)
            {
                if (_remainderCount > 0)
                {
                    int toCopy = Math.Min(count - written, _remainderCount);
                    Buffer.BlockCopy(_frameBytes, _remainderOffset, buffer, offset + written, toCopy);
                    _remainderOffset += toCopy;
                    _remainderCount -= toCopy;
                    written += toCopy;
                    continue;
                }

                var outcome = _jitter.PullNextPcmFrame(_pcmFrame, _decoder);
                float targetGain = _getGain();

                if (outcome is AudioPullOutcome.SilenceIdle or AudioPullOutcome.SilenceBuffering)
                {
                    _appliedGain = targetGain;
                    Array.Clear(_frameBytes, 0, _frameBytes.Length);
                }
                else if (targetGain <= 0.0001f && _appliedGain <= 0.0001f)
                {
                    Array.Clear(_frameBytes, 0, _frameBytes.Length);
                }
                else
                {
                    // 平滑音量與靜音過渡，消除切換瞬間的 Click/Pop
                    float curGain = _appliedGain;
                    float step = (targetGain - curGain) / AudioFormatSpec.FrameSamplesPerChannel;
                    bool ramping = MathF.Abs(targetGain - curGain) > 0.0005f;

                    for (int i = 0; i < AudioFormatSpec.FrameSamplesPerChannel; i++)
                    {
                        float g = ramping ? (curGain + step * i) : targetGain;
                        int sIdx = i * 2;
                        short l = g >= 0.9995f ? _pcmFrame[sIdx] : ClampShort(_pcmFrame[sIdx] * g);
                        short r = g >= 0.9995f ? _pcmFrame[sIdx + 1] : ClampShort(_pcmFrame[sIdx + 1] * g);
                        int bIdx = sIdx * 2;
                        BinaryPrimitives.WriteInt16LittleEndian(_frameBytes.AsSpan(bIdx, 2), l);
                        BinaryPrimitives.WriteInt16LittleEndian(_frameBytes.AsSpan(bIdx + 2, 2), r);
                    }
                    _appliedGain = targetGain;
                }

                _remainderOffset = 0;
                _remainderCount = _frameBytes.Length;
            }
            return written;
        }

        private static short ClampShort(float v)
        {
            if (v > short.MaxValue) return short.MaxValue;
            if (v < short.MinValue) return short.MinValue;
            return (short)v;
        }
    }

    private readonly AudioJitterBuffer _jitter;
    private readonly OpusAudioDecoder _decoder;
    private readonly JitterBufferWaveProvider _provider;
    private readonly object _lock = new();
    private MMDeviceEnumerator? _enumerator;
    private DeviceNotificationSink? _notifySink;
    private WasapiOut? _wasapiOut;
    private bool _started;
    private bool _disposed;
    private int _muted;
    private float _volume = 1.0f;
    private int _restartScheduled;
    private bool _loggedUnavailable;

    public bool IsMuted
    {
        get => Volatile.Read(ref _muted) != 0;
        set => Volatile.Write(ref _muted, value ? 1 : 0);
    }

    public float Volume
    {
        get => Volatile.Read(ref _volume);
        set => Volatile.Write(ref _volume, Math.Clamp(value, 0f, 1f));
    }

    public AudioJitterStats GetStats() => _jitter.GetStats();

    public WasapiAudioPlayer(int targetJitterFrames = 3)
    {
        _jitter = new AudioJitterBuffer(targetDepthFrames: targetJitterFrames, maxDepthFrames: Math.Max(8, targetJitterFrames + 5));
        _decoder = new OpusAudioDecoder();
        _provider = new JitterBufferWaveProvider(_jitter, _decoder, () => IsMuted ? 0f : Volume);

        try
        {
            _enumerator = new MMDeviceEnumerator();
            _notifySink = new DeviceNotificationSink(ScheduleDeviceRestart);
            _enumerator.RegisterEndpointNotificationCallback(_notifySink);
        }
        catch (Exception ex)
        {
            Log.Warn($"[AudioPlayer] 無法註冊音訊輸出裝置切換通知: {ex.Message}");
        }
    }

    public bool Start()
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (_started && _wasapiOut != null) return true;
            return StartPlaybackLocked();
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            _started = false;
            StopPlaybackLocked();
            _jitter.Reset();
            _decoder.ResetState();
            _provider.ResetRemainder();
        }
    }

    public void EnqueuePacket(uint seq, ReadOnlySpan<byte> opusPayload, AudioPacketFlags flags)
    {
        if (_disposed) return;
        _jitter.Push(seq, opusPayload, flags);
    }

    public void ResetBuffer()
    {
        _jitter.Reset();
        _decoder.ResetState();
        _provider.ResetRemainder();
    }

    private bool StartPlaybackLocked()
    {
        StopPlaybackLocked();
        try
        {
            var device = _enumerator?.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var wasapi = device != null
                ? new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 40)
                : new WasapiOut(AudioClientShareMode.Shared, useEventSync: true, latency: 40);

            _provider.ResetRemainder();
            wasapi.Init(_provider);
            wasapi.PlaybackStopped += (_, e) =>
            {
                if (e.Exception != null && Volatile.Read(ref _started) && !_disposed)
                {
                    Log.Warn($"[AudioPlayer] WASAPI 播放中斷，將嘗試重啟裝置: {e.Exception.Message}");
                    ScheduleDeviceRestart();
                }
            };

            _wasapiOut = wasapi;
            _started = true;
            _loggedUnavailable = false;
            wasapi.Play();
            Log.Info($"[AudioPlayer] WASAPI 音訊播放啟動成功 ({device?.FriendlyName ?? "Default"}, latency=40ms)");
            return true;
        }
        catch (Exception ex)
        {
            _started = false;
            StopPlaybackLocked();
            if (!_loggedUnavailable)
            {
                _loggedUnavailable = true;
                Log.Info($"[AudioPlayer] 本機無法啟動音訊播放（將維持靜音模式）: {ex.Message}");
            }
            return false;
        }
    }

    private void StopPlaybackLocked()
    {
        var output = _wasapiOut;
        _wasapiOut = null;
        if (output != null)
        {
            try { output.Stop(); } catch { }
            try { output.Dispose(); } catch { }
        }
    }

    private void ScheduleDeviceRestart()
    {
        if (_disposed || !Volatile.Read(ref _started)) return;
        if (Interlocked.CompareExchange(ref _restartScheduled, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250).ConfigureAwait(false);
                lock (_lock)
                {
                    if (!_disposed && _started)
                    {
                        StartPlaybackLocked();
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _restartScheduled, 0);
            }
        });
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _started = false;
            StopPlaybackLocked();
            if (_enumerator != null && _notifySink != null)
            {
                try { _enumerator.UnregisterEndpointNotificationCallback(_notifySink); } catch { }
            }
            try { _enumerator?.Dispose(); } catch { }
            _enumerator = null;
            _notifySink = null;
            _jitter.Dispose();
            _decoder.Dispose();
        }
    }
}
