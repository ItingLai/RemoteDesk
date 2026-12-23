namespace RemoteDesk.Audio;

/// <summary>RemoteDesk 統一音訊管線規格常數（Opus 48 kHz 立體聲 / 20 ms 影格）。</summary>
internal static class AudioFormatSpec
{
    public const int SampleRate = 48_000;
    public const int Channels = 2;
    public const int BitsPerSample = 16;
    public const int FrameDurationMs = 20;
    public const int FrameSamplesPerChannel = SampleRate * FrameDurationMs / 1000; // 960
    public const int FrameTotalSamples = FrameSamplesPerChannel * Channels;        // 1920 shorts
    public const int FramePcmBytes = FrameTotalSamples * sizeof(short);            // 3840 bytes
    public const int MaxOpusPacketBytes = 1000; // 遠小於 1200 bytes MTU，不切片

    public const int MinBitrateBps = 32_000;
    public const int DefaultBitrateBps = 64_000;
    public const int MaxBitrateBps = 128_000;

    /// <summary>靜音偵測門檻（16-bit PCM 峰值 <= 16，約 -66 dBFS）。</summary>
    public const short SilencePeakThreshold = 16;

    /// <summary>連續靜音超過 20 幀（400 ms）後進入靜音停發狀態，實現閒置 0 bps。</summary>
    public const int SilenceHangoverFrames = 20;

    public static int ClampBitrateBps(int bitrateBps) =>
        Math.Clamp(bitrateBps, MinBitrateBps, MaxBitrateBps);

    public static int ClampBitrateKbps(int kbps) =>
        Math.Clamp(kbps, MinBitrateBps / 1000, MaxBitrateBps / 1000);
}

internal enum AudioPullOutcome : byte
{
    SilenceIdle = 0,
    SilenceBuffering = 1,
    Normal = 2,
    FecRecovered = 3,
    PlcConcealed = 4,
}

internal readonly record struct AudioJitterStats(
    long PacketsReceived,
    long PacketsPlayed,
    long FecRecoveredCount,
    long PlcConcealedCount,
    long LateDroppedCount,
    long OverflowDroppedCount,
    int CurrentBufferedFrames,
    int TargetDepthFrames,
    bool IsBuffering);
