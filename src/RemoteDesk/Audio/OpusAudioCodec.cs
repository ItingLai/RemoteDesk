using Concentus;
using Concentus.Enums;

namespace RemoteDesk.Audio;

/// <summary>
/// 純託管 Opus 編碼器（48 kHz 立體聲 / 20 ms / In-Band FEC / 智慧靜音門檻偵測）。
/// </summary>
internal sealed class OpusAudioEncoder : IDisposable
{
    private readonly IOpusEncoder _encoder;
    private readonly object _lock = new();
    private int _bitrateBps;
    private int _consecutiveSilentFrames;
    private bool _inSilenceState = true;
    private bool _disposed;

    static OpusAudioEncoder()
    {
        // 強制使用純託管實作，避免重複嘗試載入不存在的原生 opus.dll
        OpusCodecFactory.AttemptToUseNativeLibrary = false;
    }

    public int BitrateBps => Volatile.Read(ref _bitrateBps);
    public bool IsInSilenceState => Volatile.Read(ref _inSilenceState);

    public OpusAudioEncoder(int bitrateBps = AudioFormatSpec.DefaultBitrateBps, int complexity = 5)
    {
        _bitrateBps = AudioFormatSpec.ClampBitrateBps(bitrateBps);
        _encoder = OpusCodecFactory.CreateEncoder(
            AudioFormatSpec.SampleRate,
            AudioFormatSpec.Channels,
            OpusApplication.OPUS_APPLICATION_AUDIO);

        _encoder.Bitrate = _bitrateBps;
        _encoder.Complexity = Math.Clamp(complexity, 0, 10);
        _encoder.UseVBR = true;
        _encoder.UseConstrainedVBR = true;
        _encoder.UseInbandFEC = true;
        _encoder.PacketLossPercent = 5;
        _encoder.UseDTX = false; // 由內建 400ms Hangover 靜音閘門精準控制停發與 ResetStream 喚醒
    }

    public void SetBitrate(int bitrateBps)
    {
        int clamped = AudioFormatSpec.ClampBitrateBps(bitrateBps);
        lock (_lock)
        {
            if (_disposed || _bitrateBps == clamped) return;
            _bitrateBps = clamped;
            _encoder.Bitrate = clamped;
        }
    }

    public void ResetState()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _encoder.ResetState();
            _consecutiveSilentFrames = 0;
            _inSilenceState = true;
        }
    }

    /// <summary>判斷一個 20ms PCM 幀是否為靜音（所有取樣絕對值 <= 門檻）。</summary>
    public static bool IsSilentFrame(ReadOnlySpan<short> pcmInterleaved)
    {
        int peak = 0;
        for (int i = 0; i < pcmInterleaved.Length; i++)
        {
            int v = pcmInterleaved[i];
            int abs = v == short.MinValue ? 32768 : Math.Abs(v);
            if (abs > peak)
            {
                peak = abs;
                if (peak > AudioFormatSpec.SilencePeakThreshold)
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// 嘗試編碼一個 20ms（1920 shorts）交錯立體聲 PCM 幀。
    /// 若處於連續靜音狀態則回傳 false（零封包、零流量）；
    /// 喚醒首幀會設定 <paramref name="isWakeFromSilence"/> = true 供接收端平滑重同步。
    /// </summary>
    public bool TryEncodeFrame(
        ReadOnlySpan<short> pcmInterleaved,
        Span<byte> outputBuffer,
        out int encodedBytes,
        out bool isWakeFromSilence,
        bool bypassSilenceGate = false)
    {
        encodedBytes = 0;
        isWakeFromSilence = false;

        if (pcmInterleaved.Length != AudioFormatSpec.FrameTotalSamples)
            throw new ArgumentException($"PCM 幀長度必須為 {AudioFormatSpec.FrameTotalSamples} shorts", nameof(pcmInterleaved));

        lock (_lock)
        {
            if (_disposed) return false;

            if (!bypassSilenceGate)
            {
                bool silent = IsSilentFrame(pcmInterleaved);
                if (silent)
                {
                    if (_inSilenceState)
                        return false;

                    _consecutiveSilentFrames++;
                    if (_consecutiveSilentFrames > AudioFormatSpec.SilenceHangoverFrames)
                    {
                        _inSilenceState = true;
                        return false;
                    }
                }
                else
                {
                    _consecutiveSilentFrames = 0;
                    if (_inSilenceState)
                    {
                        _inSilenceState = false;
                        isWakeFromSilence = true;
                        _encoder.ResetState();
                    }
                }
            }
            else if (_inSilenceState)
            {
                _inSilenceState = false;
                isWakeFromSilence = true;
            }

            int maxOut = Math.Min(outputBuffer.Length, AudioFormatSpec.MaxOpusPacketBytes);
            encodedBytes = _encoder.Encode(
                pcmInterleaved,
                AudioFormatSpec.FrameSamplesPerChannel,
                outputBuffer,
                maxOut);
            return encodedBytes > 0;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            (_encoder as IDisposable)?.Dispose();
        }
    }
}

/// <summary>
/// 純託管 Opus 解碼器（支援正常解碼、In-Band FEC 掉包復原與原生 PLC 補音）。
/// </summary>
internal sealed class OpusAudioDecoder : IDisposable
{
    private readonly IOpusDecoder _decoder;
    private readonly object _lock = new();
    private bool _disposed;

    static OpusAudioDecoder()
    {
        OpusCodecFactory.AttemptToUseNativeLibrary = false;
    }

    public OpusAudioDecoder()
    {
        _decoder = OpusCodecFactory.CreateDecoder(
            AudioFormatSpec.SampleRate,
            AudioFormatSpec.Channels);
    }

    public void ResetState()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _decoder.ResetState();
        }
    }

    public int Decode(ReadOnlySpan<byte> opusPacket, Span<short> pcmOut, bool decodeFec = false)
    {
        if (pcmOut.Length < AudioFormatSpec.FrameTotalSamples)
            throw new ArgumentException($"輸出緩衝區至少需要 {AudioFormatSpec.FrameTotalSamples} shorts", nameof(pcmOut));

        lock (_lock)
        {
            if (_disposed)
            {
                pcmOut[..AudioFormatSpec.FrameTotalSamples].Clear();
                return 0;
            }

            return _decoder.Decode(
                opusPacket,
                pcmOut,
                AudioFormatSpec.FrameSamplesPerChannel,
                decodeFec);
        }
    }

    public int DecodePlc(Span<short> pcmOut)
    {
        if (pcmOut.Length < AudioFormatSpec.FrameTotalSamples)
            throw new ArgumentException($"輸出緩衝區至少需要 {AudioFormatSpec.FrameTotalSamples} shorts", nameof(pcmOut));

        lock (_lock)
        {
            if (_disposed)
            {
                pcmOut[..AudioFormatSpec.FrameTotalSamples].Clear();
                return 0;
            }

            return _decoder.Decode(
                ReadOnlySpan<byte>.Empty,
                pcmOut,
                AudioFormatSpec.FrameSamplesPerChannel,
                false);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            (_decoder as IDisposable)?.Dispose();
        }
    }
}
