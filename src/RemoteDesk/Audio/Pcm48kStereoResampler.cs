using System.Buffers.Binary;

namespace RemoteDesk.Audio;

internal delegate void PcmFrameHandler(ReadOnlySpan<short> pcmInterleaved);

/// <summary>
/// 零配置連續串流音訊轉換器：將任意 Windows WASAPI 混音格式（Float32 / PCM16、1~8 聲道、任意取樣率）
/// 轉換為 Opus 標準 48,000 Hz / 2 聲道 / 16-bit PCM，並以精準 20 ms（1920 shorts）幀輸出。
/// </summary>
internal sealed class Pcm48kStereoResampler
{
    private readonly int _srcSampleRate;
    private readonly int _srcChannels;
    private readonly bool _isFloat32;
    private readonly int _bytesPerSample;
    private readonly int _srcBlockAlign;
    private readonly double _stepRatio; // srcSampleRate / 48000.0

    private readonly short[] _frameAccum = new short[AudioFormatSpec.FrameTotalSamples];
    private int _accumPos;

    // 跨緩衝區線性重採樣狀態
    private double _srcPhase;
    private float _prevL;
    private float _prevR;
    private bool _hasPrev;

    public Pcm48kStereoResampler(int sourceSampleRate, int sourceChannels, int bitsPerSample, bool isFloat32)
    {
        if (sourceSampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sourceSampleRate));
        if (sourceChannels <= 0) throw new ArgumentOutOfRangeException(nameof(sourceChannels));
        if (bitsPerSample != 16 && bitsPerSample != 32)
            throw new NotSupportedException($"不支援的取樣位元深度: {bitsPerSample}");

        _srcSampleRate = sourceSampleRate;
        _srcChannels = sourceChannels;
        _isFloat32 = isFloat32;
        _bytesPerSample = bitsPerSample / 8;
        _srcBlockAlign = _srcChannels * _bytesPerSample;
        _stepRatio = (double)_srcSampleRate / AudioFormatSpec.SampleRate;
    }

    public void Reset()
    {
        _accumPos = 0;
        _srcPhase = 0;
        _prevL = 0;
        _prevR = 0;
        _hasPrev = false;
    }

    public void Process(ReadOnlySpan<byte> inputBytes, PcmFrameHandler onFrameReady)
    {
        int totalFrames = inputBytes.Length / _srcBlockAlign;
        if (totalFrames <= 0) return;

        if (_srcSampleRate == AudioFormatSpec.SampleRate)
        {
            ProcessDirect48k(inputBytes, totalFrames, onFrameReady);
            return;
        }

        ProcessResampled(inputBytes, totalFrames, onFrameReady);
    }

    private void ProcessDirect48k(ReadOnlySpan<byte> inputBytes, int totalFrames, PcmFrameHandler onFrameReady)
    {
        for (int i = 0; i < totalFrames; i++)
        {
            ReadStereoFloat(inputBytes.Slice(i * _srcBlockAlign, _srcBlockAlign), out float l, out float r);
            EmitSample(FloatToShort(l), FloatToShort(r), onFrameReady);
        }
    }

    private void ProcessResampled(ReadOnlySpan<byte> inputBytes, int totalFrames, PcmFrameHandler onFrameReady)
    {
        if (!_hasPrev)
        {
            ReadStereoFloat(inputBytes.Slice(0, _srcBlockAlign), out _prevL, out _prevR);
            _hasPrev = true;
            _srcPhase = 0.0;
        }

        // _srcPhase 位於 [-1, totalFrames - 1] 範圍內：
        // 當 _srcPhase < 0 時，在 _prev (-1) 與 frame[0] (0) 之間內插；
        // 當 _srcPhase >= 0 時，在 frame[idx] 與 frame[idx + 1] 之間內插。
        while (_srcPhase < totalFrames - 1)
        {
            float outL, outR;
            if (_srcPhase < 0.0)
            {
                float frac = (float)(_srcPhase + 1.0);
                ReadStereoFloat(inputBytes.Slice(0, _srcBlockAlign), out float curL, out float curR);
                outL = _prevL + (curL - _prevL) * frac;
                outR = _prevR + (curR - _prevR) * frac;
            }
            else
            {
                int idx = (int)_srcPhase;
                float frac = (float)(_srcPhase - idx);
                ReadStereoFloat(inputBytes.Slice(idx * _srcBlockAlign, _srcBlockAlign), out float l0, out float r0);
                ReadStereoFloat(inputBytes.Slice((idx + 1) * _srcBlockAlign, _srcBlockAlign), out float l1, out float r1);
                outL = l0 + (l1 - l0) * frac;
                outR = r0 + (r1 - r0) * frac;
            }

            EmitSample(FloatToShort(outL), FloatToShort(outR), onFrameReady);
            _srcPhase += _stepRatio;
        }

        // 保存最後一組取樣作為下一次回呼的 -1 索引點，確保跨區塊零爆音
        ReadStereoFloat(inputBytes.Slice((totalFrames - 1) * _srcBlockAlign, _srcBlockAlign), out _prevL, out _prevR);
        _srcPhase -= totalFrames;
    }

    private void EmitSample(short left, short right, PcmFrameHandler onFrameReady)
    {
        _frameAccum[_accumPos++] = left;
        _frameAccum[_accumPos++] = right;
        if (_accumPos == AudioFormatSpec.FrameTotalSamples)
        {
            _accumPos = 0;
            onFrameReady(_frameAccum);
        }
    }

    private void ReadStereoFloat(ReadOnlySpan<byte> frameBytes, out float left, out float right)
    {
        if (_srcChannels == 1)
        {
            float mono = ReadChannelSample(frameBytes, 0);
            left = mono;
            right = mono;
            return;
        }

        if (_srcChannels == 2)
        {
            left = ReadChannelSample(frameBytes, 0);
            right = ReadChannelSample(frameBytes, 1);
            return;
        }

        // 多聲道（5.1 / 7.1）標準 ITU-R BS.775 混音降為立體聲
        float fl = ReadChannelSample(frameBytes, 0);
        float fr = ReadChannelSample(frameBytes, 1);
        float fc = _srcChannels > 2 ? ReadChannelSample(frameBytes, 2) : 0f;
        float bl = _srcChannels > 4 ? ReadChannelSample(frameBytes, 4) : 0f;
        float br = _srcChannels > 5 ? ReadChannelSample(frameBytes, 5) : 0f;

        const float centerGain = 0.70710678f;
        const float surroundGain = 0.5f;
        left = Math.Clamp(fl + fc * centerGain + bl * surroundGain, -1f, 1f);
        right = Math.Clamp(fr + fc * centerGain + br * surroundGain, -1f, 1f);
    }

    private float ReadChannelSample(ReadOnlySpan<byte> frameBytes, int ch)
    {
        int offset = ch * _bytesPerSample;
        if (_isFloat32)
        {
            float v = BinaryPrimitives.ReadSingleLittleEndian(frameBytes.Slice(offset, 4));
            if (float.IsNaN(v) || float.IsInfinity(v)) return 0f;
            return Math.Clamp(v, -1f, 1f);
        }

        if (_bytesPerSample == 2)
        {
            short s = BinaryPrimitives.ReadInt16LittleEndian(frameBytes.Slice(offset, 2));
            return s / 32768f;
        }

        // 32-bit integer PCM fallback
        int i32 = BinaryPrimitives.ReadInt32LittleEndian(frameBytes.Slice(offset, 4));
        return Math.Clamp(i32 / 2147483648f, -1f, 1f);
    }

    private static short FloatToShort(float sample)
    {
        float clamped = Math.Clamp(sample, -1f, 1f);
        int scaled = (int)MathF.Round(clamped * 32767f);
        if (scaled > short.MaxValue) return short.MaxValue;
        if (scaled < short.MinValue) return short.MinValue;
        return (short)scaled;
    }
}
