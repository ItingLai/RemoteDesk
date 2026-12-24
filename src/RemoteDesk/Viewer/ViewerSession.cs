using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using RemoteDesk.Audio;
using RemoteDesk.Common;
using RemoteDesk.Native;
using RemoteDesk.Net;

namespace RemoteDesk.Viewer;

internal static class CursorHandleManager
{
    private static readonly object SyncRoot = new();
    private static readonly HashSet<IntPtr> OwnedHandles = new();
    private static readonly Dictionary<IntPtr, int> CanvasPins = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Cursor, object> DestroyedCursors = new();
    private static readonly object DestroyedSentinel = new();

    public static void RegisterOwned(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        lock (SyncRoot)
        {
            OwnedHandles.Add(handle);
        }
    }

    public static bool IsOwned(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return false;
        lock (SyncRoot)
        {
            return OwnedHandles.Contains(handle);
        }
    }

    public static bool IsDestroyed(Cursor? cursor)
    {
        if (cursor == null) return false;
        lock (SyncRoot)
        {
            return DestroyedCursors.TryGetValue(cursor, out _);
        }
    }

    public static void PinForCanvas(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        lock (SyncRoot)
        {
            CanvasPins[handle] = CanvasPins.TryGetValue(handle, out int c) ? c + 1 : 1;
        }
    }

    public static void UnpinForCanvas(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        lock (SyncRoot)
        {
            if (CanvasPins.TryGetValue(handle, out int count))
            {
                if (count <= 1)
                {
                    CanvasPins.Remove(handle);
                }
                else
                {
                    CanvasPins[handle] = count - 1;
                }
            }
        }
    }

    public static bool IsPinnedByCanvas(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return false;
        lock (SyncRoot)
        {
            return CanvasPins.TryGetValue(handle, out int c) && c > 0;
        }
    }

    public static bool TrySanitizeAndPin(Cursor? cursor, out Cursor sanitized, out IntPtr pinnedHandle)
    {
        sanitized = Cursors.Default;
        pinnedHandle = IntPtr.Zero;
        if (cursor == null) return false;

        lock (SyncRoot)
        {
            if (DestroyedCursors.TryGetValue(cursor, out _))
                return false;

            IntPtr handle;
            try
            {
                handle = cursor.Handle;
            }
            catch
            {
                return false;
            }

            if (handle == IntPtr.Zero)
                return false;

            if (OwnedHandles.Contains(handle))
            {
                CanvasPins[handle] = CanvasPins.TryGetValue(handle, out int count) ? count + 1 : 1;
                sanitized = cursor;
                pinnedHandle = handle;
                return true;
            }

            if (ReferenceEquals(cursor, Cursors.Default) || ReferenceEquals(cursor, Cursors.Arrow))
            {
                sanitized = cursor;
                return false;
            }

            if (Win32.GetIconInfo(handle, out var info))
            {
                if (info.hbmColor != IntPtr.Zero) Win32.DeleteObject(info.hbmColor);
                if (info.hbmMask != IntPtr.Zero) Win32.DeleteObject(info.hbmMask);
                sanitized = cursor;
                return false;
            }

            return false;
        }
    }

    public static void UnpinAndDisposeIfOwned(Cursor? cursor, IntPtr knownHandle = default)
    {
        if (cursor == null && knownHandle == IntPtr.Zero) return;
        bool shouldDestroy = false;
        IntPtr handleToDestroy = IntPtr.Zero;

        lock (SyncRoot)
        {
            IntPtr handle = knownHandle;
            if (handle == IntPtr.Zero && cursor != null && !DestroyedCursors.TryGetValue(cursor, out _))
            {
                try { handle = cursor.Handle; } catch { handle = IntPtr.Zero; }
            }

            if (handle != IntPtr.Zero)
            {
                if (CanvasPins.TryGetValue(handle, out int count))
                {
                    if (count <= 1) CanvasPins.Remove(handle);
                    else CanvasPins[handle] = count - 1;
                }

                if ((!CanvasPins.TryGetValue(handle, out int remaining) || remaining <= 0) &&
                    OwnedHandles.Remove(handle))
                {
                    if (cursor != null)
                        DestroyedCursors.AddOrUpdate(cursor, DestroyedSentinel);
                    shouldDestroy = true;
                    handleToDestroy = handle;
                }
            }
        }

        if (shouldDestroy)
        {
            if (cursor != null) { try { cursor.Dispose(); } catch { } }
            try { Win32.DestroyIcon(handleToDestroy); } catch { }
        }
    }

    public static void DisposeIfOwned(Cursor? cursor)
    {
        if (cursor == null) return;
        bool shouldDestroy = false;
        IntPtr handleToDestroy = IntPtr.Zero;

        lock (SyncRoot)
        {
            if (DestroyedCursors.TryGetValue(cursor, out _))
                return;

            IntPtr handle;
            try
            {
                handle = cursor.Handle;
            }
            catch
            {
                return;
            }

            if (handle != IntPtr.Zero &&
                (!CanvasPins.TryGetValue(handle, out int pins) || pins <= 0) &&
                OwnedHandles.Remove(handle))
            {
                DestroyedCursors.AddOrUpdate(cursor, DestroyedSentinel);
                shouldDestroy = true;
                handleToDestroy = handle;
            }
        }

        if (shouldDestroy)
        {
            try { cursor.Dispose(); } catch { }
            try { Win32.DestroyIcon(handleToDestroy); } catch { }
        }
    }
}

/// <summary>
/// 當目標遠端設備已啟用密碼保護，但控制端尚未提供密碼時拋出之例外。
/// 繼承自 UnauthorizedAccessException 以保持相容。
/// </summary>
public class NeedPasswordException : UnauthorizedAccessException
{
    public bool AllowInteractive { get; }

    public NeedPasswordException(bool allowInteractive, string message = "此主機已設定連線密碼保護，請輸入連線密碼。")
        : base(message)
    {
        AllowInteractive = allowInteractive;
    }
}

internal sealed class ViewerSession : IDisposable, IAsyncDisposable
{
    private readonly ViewerConfig _config;
    private readonly LanDiscovery _discovery;
    private FrameDecoder _decoder;
    private readonly CancellationTokenSource _sessionCts = new();
    private CancellationTokenSource _connCts;

    private TcpClient? _tcp;
    private Stream? _underlyingStream;
    private SecureChannel? _channel;
    private Task? _recvTask;
    private Task? _decodeTask;
    private Task? _pingTask;
    private Channel<DecodeWorkItem>? _decodeChannel;
    private P2PPathSessionContext? _pathContext;
    private P2PPathMonitor? _pathMonitor;
    private P2PPathMonitorOptions? _pathMonitorOptionsForTest;
    private string? _activeSignalingSessionId;
    private volatile bool _peerClosedCleanly;
    private volatile bool _hasConnectedOnce;
    private string? _lastPassword;
    private bool _lastForceInteractive;
    private int _disposed;
    private int _disconnectedFired;
    private int _isReconnecting;
    private int _reconnectInProgress;
    private int _reconnectAttemptCount;
    private long _lastInboundActivityTicks;
    private long _lastPongTicks;
    private const int MaxEmittedCursors = 64;
    private readonly ConcurrentQueue<(Cursor Cursor, IntPtr Handle)> _emittedCustomCursors = new();
    private readonly InputCoalescer _inputCoalescer;
    internal InputCoalescer InputCoalescerForTest => _inputCoalescer;
    internal Action<CoalescedMouseMove>? MouseMoveDispatchedForTest { get; set; }

    private readonly record struct DecodeWorkItem(HostMsg MsgType, PooledPacket Packet);

    private void FireDisconnected(string reason)
    {
        if (Interlocked.Exchange(ref _disconnectedFired, 1) == 0)
        {
            Disconnected?.Invoke(reason);
        }
    }

    public FrameDecoder Decoder => Volatile.Read(ref _decoder);
    public bool IsConnected => Volatile.Read(ref _channel) != null && !_sessionCts.IsCancellationRequested && Volatile.Read(ref _disposed) == 0;
    public int PingIntervalMs { get; set; } = 2000;
    public int PongTimeoutMs { get; set; } = 8000;
    public bool AutoReconnectEnabled { get; set; } = true;
    public int MaxReconnectAttempts { get; set; } = 3;
    public int ReconnectBaseDelayMs { get; set; } = 1000;
    public bool IsReconnecting => Volatile.Read(ref _isReconnecting) != 0;
    public int ReconnectAttemptCount => Volatile.Read(ref _reconnectAttemptCount);

    public string TargetIdOrHost { get; }
    public string HostDeviceId { get; private set; } = "";
    public string HostDeviceName { get; private set; } = "";
    public List<MonitorInfo> Monitors { get; private set; } = new();
    public string SelectedMonitor { get; private set; } = "";
    public int OriginalWidth { get; private set; }
    public int OriginalHeight { get; private set; }
    public int StreamWidth => _decoder.Width;
    public int StreamHeight => _decoder.Height;
    public int RemoteWidth => OriginalWidth > 0 ? OriginalWidth : _decoder.Width;
    public int RemoteHeight => OriginalHeight > 0 ? OriginalHeight : _decoder.Height;
    public uint StreamConfigVersion { get; private set; }
    public ResolutionLevel CurrentResolutionLevel { get; private set; } = ResolutionLevel.Level0;
    public ResolutionMode CurrentResolutionMode { get; private set; } = ResolutionMode.Auto;
    public int CurrentQuality { get; private set; }
    public int CurrentMaxFps { get; private set; }
    public bool CurrentLossless { get; private set; }
    public bool IsUdpTransport => TransportModeOverrideForTest ?? (_underlyingStream is ReliableUdpStream || (CurrentTelemetry?.IsUdpTransport ?? false));
    public string TransportTypeLabel => IsUdpTransport ? "WAN UDP P2P" : "LAN TCP 直連";
    public string LastSwitchReason { get; private set; } = "";
    public HostStreamTelemetry? CurrentTelemetry { get; private set; }
    public int CurrentRttMs { get; private set; }

    public bool SupportsFrameSeqAck { get; private set; } = true;
    public P2PPathMetrics? CurrentPathMetrics => _pathMonitor?.GetMetrics();
    internal P2PPathMonitor? PathMonitorForTest => _pathMonitor;
    internal void ConfigurePathMonitorForTest(P2PPathMonitorOptions options) => _pathMonitorOptionsForTest = options;
    internal bool? TransportModeOverrideForTest { get; set; }
    internal int FrameAckCountForTest => Volatile.Read(ref _frameAckCount);
    internal uint LastAckedFrameSeqForTest { get; private set; }
    internal int KeyframeRequestCountForTest => Volatile.Read(ref _keyframeRequestCount);
    internal (int Quality, int MaxFps, bool Lossless, ResolutionMode Mode)? LastSentVideoSettingsForTest { get; private set; }
    internal FrameDecodeStatus LastDecodeStatusForTest { get; private set; }
    internal void SetFrameAckCapabilityForTest(bool supported) => SupportsFrameSeqAck = supported;
    public long LastKeyframeRequestedTicks { get; private set; }

    private int _frameAckCount;
    private int _keyframeRequestCount;
    private ResolutionMode? _pendingMode;
    private long _pendingModeSetAtMs;
    private readonly object _audioPlayerLock = new();
    private WasapiAudioPlayer? _audioPlayer;
    private long _audioPacketsReceived;

    public bool SupportsAudioOpus { get; private set; }
    public bool AudioEnabled { get; private set; }
    public int AudioBitrateKbps { get; private set; }
    public int AudioVolumePercent { get; private set; }
    public long AudioPacketsReceived => Interlocked.Read(ref _audioPacketsReceived);
    public AudioJitterStats? CurrentAudioStats => Volatile.Read(ref _audioPlayer)?.GetStats();
    internal bool EnableAudioPlaybackHardware { get; set; } = true;

    public event Action? Connected;
    public event Action<string>? ConnectionProgressChanged;
    public event Action<string>? Disconnected;
    public event Action<int, int, string>? Reconnecting;
    public event Action? Reconnected;
    public event Action<Rectangle, uint>? FrameReceived;
    public event Action<List<MonitorInfo>, string>? MonitorsUpdated;
    public event Action<Cursor?>? CursorShapeChanged;
    public event Action<ImeState>? ImeStateReceived;
    public event Action<int, int, int>? CaretReceived;
    public event Action<string>? ClipboardReceived;
    public event Action<int>? RttUpdated;
    public event Action<byte[]>? WallpaperReceived;
    public event Action<int, int>? ResolutionChanged;
    public event Action<int, int, int, int, ResolutionLevel, ResolutionMode, string>? StreamConfigChanged;
    public event Action<HostStreamTelemetry>? TelemetryUpdated;
    public event Action<bool>? AudioStateChanged;

    private readonly string? _selfDeviceId;
    private readonly DeviceIdentity _identity;
    private readonly bool _ownsIdentity;
    private readonly SignalingClient? _signalingClient;

    public string? HostPublicKeyFingerprint { get; private set; }
    internal bool ClearedStaleSavedPassword { get; private set; }
    public Func<PasswordPromptContext, Task>? PasswordPromptHandler { get; set; }

    // 影格時序診斷 (Frame Timing Telemetry)
    public long LastFrameReceivedTicks { get; private set; }
    public long LastFrameAckSentTicks { get; private set; }
    public long LastFrameDecodeCompletedTicks { get; private set; }
    public double LastFrameDecodeDurationMs { get; private set; }
    public double LastRenderDurationMs { get; private set; }
    public long CurrentDecodedFrameVersion => Interlocked.Read(ref _decodedFrameVersion);

    private readonly object _telLock = new();
    private long _decodedFrameVersion;
    private long _lastCountedRenderVersion;
    private long _decodedInWindow;
    private double _decodeMsSum;
    private long _renderedInWindow;
    private double _renderMsSum;
    private long _telWindowStartMs = Environment.TickCount64;
    private long _lastTelemetryLogAtMs = -10_000;
    private uint _lastLoggedTelemetryCfgVer;
    private ResolutionLevel _lastLoggedTelemetryLevel;
    private bool _lastLoggedCongestionWarning;

    private FrameDecoder CreateConfiguredDecoder()
    {
        var dec = new FrameDecoder();
        dec.DesyncDetected += () =>
        {
            Log.Warn("[ViewerSession] 偵測到畫面基準版本不一致 (Desync Detected)，立即發送高優先權 Keyframe 請求！");
            RequestKeyframe();
        };
        return dec;
    }

    public ViewerSession(
        string targetIdOrHost,
        ViewerConfig config,
        LanDiscovery discovery,
        string? selfDeviceId = null,
        DeviceIdentity? identity = null,
        SignalingClient? signalingClient = null)
    {
        TargetIdOrHost = targetIdOrHost;
        _config = config;
        CurrentQuality = Math.Clamp(config.Quality, 10, 100);
        CurrentMaxFps = Math.Clamp(config.MaxFps, 1, 120);
        CurrentLossless = config.Lossless;
        CurrentResolutionMode = config.ResolutionMode;
        AudioEnabled = config.EnableAudio;
        AudioBitrateKbps = AudioFormatSpec.ClampBitrateKbps(config.AudioBitrateKbps);
        AudioVolumePercent = Math.Clamp(config.AudioVolumePercent, 0, 100);
        _discovery = discovery;
        _selfDeviceId = selfDeviceId;
        _signalingClient = signalingClient;
        _connCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
        _decoder = CreateConfiguredDecoder();
        _inputCoalescer = new InputCoalescer(DispatchCoalescedMouseMoveAsync);

        if (identity != null)
        {
            _identity = identity;
            _ownsIdentity = false;
        }
        else if (signalingClient != null)
        {
            _identity = signalingClient.Identity;
            _ownsIdentity = false;
        }
        else if (!string.IsNullOrWhiteSpace(selfDeviceId))
        {
            _identity = DeviceIdentity.LoadOrCreate(AppConfig.IdentityDirectory, selfDeviceId, Environment.MachineName);
            _ownsIdentity = true;
        }
        else
        {
            _identity = DeviceIdentity.LoadOrCreate(AppConfig.DataDirectory, config.ViewerId, Environment.MachineName);
            _ownsIdentity = true;
        }
    }

    private static void ParseHostAndPort(string cleanTarget, out string host, out int port)
    {
        host = cleanTarget;
        port = Protocol.DefaultTcpPort;

        if (cleanTarget.StartsWith('['))
        {
            int closeIdx = cleanTarget.IndexOf(']');
            if (closeIdx <= 1)
                throw new ArgumentException($"無效的 IPv6 位址格式: {cleanTarget}");

            host = cleanTarget.Substring(1, closeIdx - 1);
            if (closeIdx + 1 < cleanTarget.Length)
            {
                if (cleanTarget[closeIdx + 1] != ':' ||
                    !int.TryParse(cleanTarget[(closeIdx + 2)..], out port) ||
                    port < 1 ||
                    port > 65535)
                {
                    throw new ArgumentException($"無效的連線連接埠格式: {cleanTarget}");
                }
            }
            return;
        }

        if (IPAddress.TryParse(cleanTarget, out _))
        {
            host = cleanTarget;
            return;
        }

        int colonIdx = cleanTarget.LastIndexOf(':');
        if (colonIdx > 0 && cleanTarget.IndexOf(':') == colonIdx)
        {
            host = cleanTarget[..colonIdx];
            if (!int.TryParse(cleanTarget[(colonIdx + 1)..], out port) || port < 1 || port > 65535)
            {
                throw new ArgumentException($"無效的連線連接埠格式: {cleanTarget}");
            }
        }
        else if (colonIdx >= 0)
        {
            string maybeHost = cleanTarget[..colonIdx];
            if (IPAddress.TryParse(maybeHost, out _) &&
                int.TryParse(cleanTarget[(colonIdx + 1)..], out int parsedPort) &&
                parsedPort >= 1 &&
                parsedPort <= 65535)
            {
                host = maybeHost;
                port = parsedPort;
            }
            else
            {
                throw new ArgumentException($"無效的連線目標格式: {cleanTarget}");
            }
        }
    }

    private async Task<(TcpClient Tcp, Stream Stream, SecureChannel Channel, ServerHello Hello)?> TryProbeLanEndpointAsync(
        IPAddress ip,
        int port,
        string expectedHostId,
        ProtocolCapabilities offeredCapabilities,
        CancellationToken ct)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (!RemoteDesk.Host.HostServer.IsPermittedLanDirectAddress(ip))
            return null;
        if (!IPAddress.IsLoopback(ip) && NetworkHelper.IsLocalAddress(ip))
            return null;

        var fastTcp = new TcpClient(ip.AddressFamily);
        Stream? probeStream = null;
        SecureChannel? probeChannel = null;
        try
        {
            using (var quickCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                quickCts.CancelAfter(400);
                using var reg = quickCts.Token.Register(() => { try { fastTcp.Dispose(); } catch { } });
                await fastTcp.ConnectAsync(new IPEndPoint(ip, port), quickCts.Token).ConfigureAwait(false);
            }

            SecureChannel.TuneSocket(fastTcp.Client);
            probeStream = fastTcp.GetStream();

            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshakeCts.CancelAfter(3000);
            var (ch, probeHello) = await SecureChannel.ClientHandshakeAsync(
                probeStream, _identity.DeviceId, _identity.DeviceName, handshakeCts.Token, offeredCapabilities).ConfigureAwait(false);
            probeChannel = ch;

            if (!string.Equals(probeHello.HostId, expectedHostId, StringComparison.OrdinalIgnoreCase))
            {
                Log.Warn($"[內網探測略過] 內網 IP {ip}:{port} 回應裝置 ID ({probeHello.HostId}) 與目標 ({expectedHostId}) 不符，改嘗試其他端點或外網 P2P。");
                try { probeChannel.Dispose(); } catch { }
                try { probeStream.Dispose(); } catch { }
                try { fastTcp.Dispose(); } catch { }
                return null;
            }

            return (fastTcp, probeStream, probeChannel, probeHello);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try { probeChannel?.Dispose(); } catch { }
            try { probeStream?.Dispose(); } catch { }
            try { fastTcp.Dispose(); } catch { }
            throw;
        }
        catch
        {
            try { probeChannel?.Dispose(); } catch { }
            try { probeStream?.Dispose(); } catch { }
            try { fastTcp.Dispose(); } catch { }
            return null;
        }
    }

    /// <summary>
    /// 連線至被控端電腦（自動解析 9 位數 Device ID 或 IP 地址）。
    /// </summary>
    public async Task ConnectAsync(string? password, CancellationToken ct, bool forceInteractive = false)
    {
        _lastPassword = password;
        _lastForceInteractive = forceInteractive;
        await ConnectCoreAsync(password, ct, forceInteractive, isReconnect: false).ConfigureAwait(false);
        _hasConnectedOnce = true;
    }

    private async Task ConnectCoreAsync(string? password, CancellationToken ct, bool forceInteractive, bool isReconnect)
    {
        var connCts = Volatile.Read(ref _connCts);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, connCts.Token);
        var token = linkedCts.Token;

        string? activeSignalingSessionId = null;
        try
        {
            IPEndPoint? endpoint = null;
            Stream? stream = null;
            ProtocolCapabilities offeredCapabilities = ProtocolCapabilities.FrameSeqAck
                | ProtocolCapabilities.UdpFec
                | ProtocolCapabilities.AdaptiveLossTransport
                | ProtocolCapabilities.FastNackAndFrameBoundary
                | ProtocolCapabilities.HybridSharpTiles
                | ProtocolCapabilities.ColorBt709Synced;
            if (_config.EnableAudio)
                offeredCapabilities |= ProtocolCapabilities.AudioOpus;
            SecureChannel? preverifiedChannel = null;
            ServerHello? preverifiedHello = null;
            string cleanTarget = TargetIdOrHost.Replace(" ", "").Trim();
            bool isNineDigitId = cleanTarget.Length == 9 && cleanTarget.All(char.IsDigit);

            if (!string.IsNullOrEmpty(_selfDeviceId) && NetworkHelper.IsSelfTarget(cleanTarget, _selfDeviceId, _config.ViewerId))
            {
                throw new InvalidOperationException("禁止連線到本機自己的 IP 或 ID！");
            }
            if (cleanTarget == _config.ViewerId || (!string.IsNullOrEmpty(_selfDeviceId) && cleanTarget == _selfDeviceId))
            {
                throw new InvalidOperationException("禁止連線到本機自己的 IP 或 ID！");
            }

            // 判斷是否為 9 位數 ID
            if (isNineDigitId)
            {
                ReportConnectionProgress("正在探索區網主機…");
                Log.Info($"正在尋找裝置 ID: {cleanTarget}...");
                DiscoveredDevice? resolved = null;
                try
                {
                    // 1. 優先在區網廣播尋找 (1.5 秒超時)
                    resolved = await _discovery.ResolveAsync(cleanTarget, TimeSpan.FromMilliseconds(1500), token).ConfigureAwait(false);
                }
                catch { }

                if (resolved != null &&
                    !resolved.Address.Equals(IPAddress.None) &&
                    RemoteDesk.Host.HostServer.IsPermittedLanDirectAddress(resolved.Address) &&
                    !NetworkHelper.IsLocalAddress(resolved.Address))
                {
                    var verified = await TryProbeLanEndpointAsync(
                        resolved.Address, resolved.Port, cleanTarget, offeredCapabilities, token).ConfigureAwait(false);
                    if (verified != null)
                    {
                        _tcp = verified.Value.Tcp;
                        stream = verified.Value.Stream;
                        _underlyingStream = stream;
                        preverifiedChannel = verified.Value.Channel;
                        preverifiedHello = verified.Value.Hello;
                        Log.Info($"[區網探索成功] 找到裝置 {cleanTarget} -> {resolved.EndPoint} (採用內網高速直連並已驗證裝置 ID)");
                    }
                    else
                    {
                        Log.Warn($"[區網探索] {resolved.EndPoint} 無法完成探測或裝置 ID 不符，將改由中央伺服器協調連線。");
                    }
                }

                if (stream == null && _signalingClient != null)
                {
                    // 2. 區網未找到或探測失敗，向中央協調伺服器查詢目標裝置在線狀態並發起 P2P 打洞
                    ReportConnectionProgress("正在透過協調伺服器連線…");
                    Log.Info($"區網廣播未搜尋到，正在向中央伺服器查詢裝置 {cleanTarget}...");
                    DeviceEndpointInfo? dev = null;
                    try
                    {
                        dev = await _signalingClient.ResolveDeviceAsync(cleanTarget, token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn($"伺服器查詢發生錯誤: {ex.Message}");
                    }

                    if (dev == null && _signalingClient.LastUpgradeNotice is { IsMandatory: true } upgradeNotice)
                    {
                        throw new InvalidOperationException(upgradeNotice.Message);
                    }

                    if (dev != null && dev.IsOnline)
                    {
                        // 2a. 若對方回報有內網 IP 且與本機處於同一子網段，先嘗試高速內網 TCP 探測並驗證目標 HostId 相符，避免誤連本機或撞名私網主機
                        if (dev.LocalIps != null && dev.LocalIps.Count > 0)
                        {
                            int targetPort = dev.TcpPort > 0 ? dev.TcpPort : Protocol.DefaultTcpPort;
                            foreach (var lip in dev.LocalIps)
                            {
                                if (IPAddress.TryParse(lip, out var parsedLip) &&
                                    RemoteDesk.Host.HostServer.IsPermittedLanDirectAddress(parsedLip) &&
                                    (!NetworkHelper.IsLocalAddress(parsedLip) || IPAddress.IsLoopback(parsedLip)) &&
                                    NetworkHelper.IsInSameSubnet(parsedLip))
                                {
                                    var verified = await TryProbeLanEndpointAsync(
                                        parsedLip, targetPort, cleanTarget, offeredCapabilities, token).ConfigureAwait(false);
                                    if (verified != null)
                                    {
                                        _tcp = verified.Value.Tcp;
                                        stream = verified.Value.Stream;
                                        _underlyingStream = stream;
                                        preverifiedChannel = verified.Value.Channel;
                                        preverifiedHello = verified.Value.Hello;
                                        Log.Info($"[內網直連成功] 透過目標回報之同網段內網 IP {parsedLip}:{targetPort} 建立 TCP 連線並驗證目標裝置 ID={cleanTarget} (SelectedProtocol=LAN_TCP, Remote={parsedLip}:{targetPort})");
                                        break;
                                    }
                                }
                            }
                        }

                        // 2b. 若非同網段（內網直連失敗），則發起外網 P2P STUN 打洞連線
                        if (stream == null)
                        {
                            Log.Info($"[中央伺服器] 目標裝置 {cleanTarget} 在線，正在發起外網 P2P 連線工作階段...");
                            string? sessionId = await _signalingClient.CreateSessionAsync(cleanTarget, token).ConfigureAwait(false);
                            if (string.IsNullOrEmpty(sessionId))
                            {
                                if (_signalingClient.LastUpgradeNotice is { IsMandatory: true } sessionUpgradeNotice)
                                {
                                    throw new InvalidOperationException(sessionUpgradeNotice.Message);
                                }
                                throw new InvalidOperationException($"向中央伺服器建立工作階段失敗，請確認與 Signaling Server 通訊正常。");
                            }
                            activeSignalingSessionId = sessionId;
                            _activeSignalingSessionId = sessionId;

                            Log.Info($"[P2P/ICE] 正在執行 STUN 候選端點收集、UDP Hole Punching 與失敗分類自動重試 (Session: {sessionId})...");
                            ReportConnectionProgress("正在建立 P2P 直接通道…");
                            var retryOpts = UdpHolePuncher.BuildRetryOptionsFromTimeout(
                                timeoutMs: 22000,
                                retainStandbyBindingsForMonitoring: true);
                            var punchResult = await UdpHolePuncher.PunchHoleWithRetryAsync(
                                _signalingClient, sessionId, _signalingClient.Identity.DeviceId, cleanTarget,
                                isInitiator: true, retryOptions: retryOpts, ct: token).ConfigureAwait(false);
                            var udpStream = punchResult.Stream;

                            if (udpStream == null)
                            {
                                try { await _signalingClient.EndSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false); } catch { }
                                activeSignalingSessionId = null;
                                _activeSignalingSessionId = null;
                                Log.Warn($"[P2P/ICE] 外網 P2P 直連失敗 (Attempt={punchResult.ConnectionAttemptId}, Session={sessionId}, SelectedProtocol=UDP, ConnectionEstablishmentTime={punchResult.Elapsed.TotalMilliseconds:F0}ms, TotalRetryCount={Math.Max(0, punchResult.TotalRoundsAttempted - 1)}, FinalFailureReason={punchResult.FinalFailureReason})");
                                if (punchResult.FinalFailureReason == P2PFailureReason.Cancelled && token.IsCancellationRequested)
                                {
                                    throw new OperationCanceledException("已取消 P2P 連線作業。", token);
                                }
                                throw new InvalidOperationException($"無法建立外網 P2P 直連穿透（原因：{punchResult.FinalFailureReason}，重試輪數：{punchResult.TotalRoundsAttempted}，詳情：{punchResult.FinalFailureDetail}）。");
                            }

                            stream = udpStream;
                            _underlyingStream = udpStream;
                            _pathContext = punchResult.PathContext;
                            Log.Info($"[P2P/ICE] ★ 外網 P2P 直連通道建立成功 (Attempt={punchResult.ConnectionAttemptId}, Session={sessionId}, SelectedProtocol=UDP, ConnectionEstablishmentTime={punchResult.Elapsed.TotalMilliseconds:F0}ms, Rounds={punchResult.TotalRoundsAttempted})！端點: {udpStream.RemoteEndPoint}");
                        }
                    }
                    else if (dev != null && !dev.IsOnline)
                    {
                        throw new InvalidOperationException($"目標裝置 {cleanTarget} 目前處於離線狀態。\n請確認對方電腦已開啟 RemoteDesk 並連上網際網路。");
                    }
                    else
                    {
                        throw new InvalidOperationException($"在中央伺服器與區域網路中皆找不到裝置 ID {cleanTarget}。\n請確認 ID 是否輸入正確，且被控端電腦已開啟 RemoteDesk。");
                    }
                }
                else if (stream == null)
                {
                    throw new InvalidOperationException($"在區網內找不到裝置 ID {cleanTarget}。\n請確認被控端已啟動並連上同一網路；若為跨網段/外網連線，請於設定中開啟中央協調伺服器。");
                }
            }
            else
            {
                // 視為主機名稱或 IP 地址 (支援 IPv4/IPv6/host:port 格式，並嚴格執行 R4 邊界檢查)
                ParseHostAndPort(cleanTarget, out string host, out int port);

                bool isLiteralIp = IPAddress.TryParse(host, out var literalIp);
                if (_signalingClient != null && !isLiteralIp)
                {
                    throw new InvalidOperationException("已啟用中央協調伺服器，禁止使用主機名稱直接連線；請輸入 9 位數裝置 ID 透過中央伺服器協調連線 (R4)。");
                }

                if (isLiteralIp && literalIp != null)
                {
                    if (literalIp.IsIPv4MappedToIPv6) literalIp = literalIp.MapToIPv4();
                    if (!RemoteDesk.Host.HostServer.IsPermittedLanDirectAddress(literalIp))
                    {
                        throw new InvalidOperationException("禁止繞過中央協調伺服器直接連線至外部 IP 位址 (R4)；跨網段／外網連線請輸入 9 位數裝置 ID。");
                    }
                    endpoint = new IPEndPoint(literalIp, port);
                }
                else
                {
                    var addresses = await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
                    var ip = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && RemoteDesk.Host.HostServer.IsPermittedLanDirectAddress(a))
                             ?? addresses.FirstOrDefault(RemoteDesk.Host.HostServer.IsPermittedLanDirectAddress);
                    if (ip == null)
                    {
                        throw new InvalidOperationException($"目標主機名稱 {host} 解析結果非本機區域網路位址；外網連線必須透過中央協調伺服器 (R4)。");
                    }
                    if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
                    endpoint = new IPEndPoint(ip, port);
                }
            }

            // 若尚未透過 UDP P2P 建立連線，則透過 TCP 連線
            if (stream == null)
            {
                if (endpoint == null) throw new InvalidOperationException("無有效之連線端點位址");
                if (!RemoteDesk.Host.HostServer.IsPermittedLanDirectAddress(endpoint.Address))
                {
                    throw new InvalidOperationException("禁止繞過中央協調伺服器直接連線至外部 IP 位址 (R4)。");
                }
                if (!string.IsNullOrEmpty(_selfDeviceId) && NetworkHelper.IsLocalAddress(endpoint.Address))
                {
                    throw new InvalidOperationException("禁止連線到本機自己的 IP 或 ID！");
                }

                var tcp = new TcpClient(endpoint.AddressFamily);
                _tcp = tcp;
                SecureChannel.TuneSocket(tcp.Client);

                var tcpSw = System.Diagnostics.Stopwatch.StartNew();
                Log.Info($"正在連線至 {endpoint} (TCP)...");
                await tcp.ConnectAsync(endpoint, token).ConfigureAwait(false);
                tcpSw.Stop();
                stream = tcp.GetStream();
                _underlyingStream = stream;
                Log.Info($"[LAN/TCP] 內網直連建立完成 (SelectedProtocol=LAN_TCP, Remote={endpoint}, ConnectionEstablishmentTime={tcpSw.ElapsedMilliseconds}ms)");
            }

            // 1. 金鑰協商（保留 activeSignalingSessionId 供 Phase 5 連線期間路徑異常時重新交換候選與判斷 SessionExpired）
            if (preverifiedChannel == null)
            {
                ReportConnectionProgress("正在進行加密安全交握…");
            }
            var (channel, hello) = preverifiedChannel != null && preverifiedHello != null
                ? (preverifiedChannel, preverifiedHello)
                : await SecureChannel.ClientHandshakeAsync(
                    stream, _identity.DeviceId, _identity.DeviceName, token, offeredCapabilities).ConfigureAwait(false);
            _activeSignalingSessionId = activeSignalingSessionId;
            SupportsFrameSeqAck = (offeredCapabilities & hello.Capabilities & ProtocolCapabilities.FrameSeqAck) != 0;
            SupportsAudioOpus = (offeredCapabilities & hello.Capabilities & ProtocolCapabilities.AudioOpus) != 0;
            _channel = channel;
            channel.SetAudioPacketHandler(OnAudioDatagramReceived);
            HostDeviceId = hello.HostId;
            HostDeviceName = hello.HostName;

            if (isNineDigitId && !string.Equals(hello.HostId, cleanTarget, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"遠端主機回應的裝置 ID ({hello.HostId}) 與目標 ({cleanTarget}) 不符！");
            }

            if (hello.HostId == _identity.DeviceId || hello.HostId == _config.ViewerId || (!string.IsNullOrEmpty(_selfDeviceId) && hello.HostId == _selfDeviceId))
            {
                throw new InvalidOperationException("禁止連線到本機自己的 IP 或 ID！");
            }

            if (hello.Busy)
            {
                string busyMsg = $"主機 {hello.HostName} 目前忙碌中（已有其他連線進行中）。";
                if (isReconnect) throw new IOException(busyMsg);
                throw new InvalidOperationException(busyMsg);
            }

        // 2. 身份驗證
        ReportConnectionProgress("正在驗證連線密碼…");
        if (!string.IsNullOrEmpty(password) && !hello.HasPassword)
        {
            Log.Info($"[Auth] 目標主機 {hello.HostName} ({hello.HostId}) 未啟用密碼保護，略過舊快取密碼並改採一般授權驗證流程。");
            ClearStaleSavedPassword(cleanTarget, hello.HostId);
            password = null;
        }

        byte[] sentNonce = Array.Empty<byte>();
        long sentTimestamp = 0;

        if (!string.IsNullOrEmpty(password) && hello.HasPassword)
        {
            var key = Crypto.DerivePasswordKey(password, hello.Salt, hello.Iterations);
            var proof = Crypto.PasswordProof(key, channel.Transcript);
            var authMsg = new PacketWriter((byte)AuthMethod.Password).Bytes(proof).ToArray();
            await channel.SendAsync(authMsg, token).ConfigureAwait(false);
        }
        else if (forceInteractive)
        {
            if (!hello.AllowInteractive)
            {
                throw new InvalidOperationException("此主機未啟用互動授權連線。");
            }
            Log.Info($"使用者選擇發起互動授權，安全驗證碼: {channel.VerificationCode}，等待對方按「允許」...");
            var authMsg = new PacketWriter((byte)AuthMethod.RequestAccess).ToArray();
            await channel.SendAsync(authMsg, token).ConfigureAwait(false);
        }
        else
        {
            // 預設採用 Device Identity 公私鑰數位簽章驗證（支援無人值守與首次配對）
            sentNonce = RandomNumberGenerator.GetBytes(16);
            sentTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            byte[] dataToSign = Crypto.Concat(channel.Transcript, sentNonce, BitConverter.GetBytes(sentTimestamp), Encoding.UTF8.GetBytes(hello.HostId));
            byte[] sig = _identity.SignData(dataToSign);

            var authMsg = new PacketWriter((byte)AuthMethod.DeviceIdentity)
                .Str(_identity.DeviceId)
                .Str(_identity.DeviceName)
                .Bytes(_identity.PublicKeySpki)
                .Bytes(sentNonce)
                .I64(sentTimestamp)
                .Bytes(sig)
                .ToArray();
            await channel.SendAsync(authMsg, token).ConfigureAwait(false);
        }

        var resp = await channel.ReceiveAsync(token).ConfigureAwait(false);

        // 處理主機端雙軌並行 (0x02: 主機已自動在被控端螢幕彈出連線確認對話盒，同時控制端亦可直接輸入密碼)
        if (resp.Length > 0 && resp[0] == 0x02 && PasswordPromptHandler != null)
        {
            var ctx = new PasswordPromptContext
            {
                HostDisplayName = HostDeviceName,
                HostDeviceId = HostDeviceId,
                SubmitPasswordAsync = async (enteredPwd, remember) =>
                {
                    var key = Crypto.DerivePasswordKey(enteredPwd, hello.Salt, hello.Iterations);
                    var proof = Crypto.PasswordProof(key, channel.Transcript);
                    var authMsg = new PacketWriter((byte)AuthMethod.Password).Bytes(proof).ToArray();
                    await channel.SendAsync(authMsg, token).ConfigureAwait(false);
                    if (remember)
                    {
                        _config.RememberPassword(cleanTarget, enteredPwd);
                        _config.Save();
                    }
                    return true;
                }
            };

            var promptTask = PasswordPromptHandler(ctx);

            while (!token.IsCancellationRequested)
            {
                resp = await channel.ReceiveAsync(token).ConfigureAwait(false);
                if (resp.Length > 0 && resp[0] == 0x00)
                {
                    // 驗證成功（被控端按下接受 或 控制端輸入之密碼正確）
                    ctx.CloseDialogOnRemoteAccepted?.Invoke();
                    break;
                }
                else if (resp.Length > 0 && resp[0] == 0x03)
                {
                    // 密碼錯誤通知
                    var r = new PacketReader(resp.AsSpan(1));
                    string errMsg = r.Remaining > 0 ? r.Str() : "連線密碼錯誤";
                    ctx.ShowErrorMessage?.Invoke(errMsg);
                    // 繼續在迴圈等待下一次輸入密碼或遠端使用者接受
                }
                else
                {
                    // 拒絕或其他錯誤
                    var r = new PacketReader(resp.AsSpan(1));
                    string rejectReason = r.Remaining > 0 ? r.Str() : "連線已被主機拒絕";
                    ctx.CloseDialogOnRemoteAccepted?.Invoke();
                    throw new UnauthorizedAccessException(rejectReason);
                }
            }
        }
        else if (resp.Length < 1 || resp[0] != 0x00)
        {
            var r = new PacketReader(resp.AsSpan(1));
            string reason = r.Remaining > 0 ? r.Str() : "驗證被主機拒絕";
            if (resp[0] == 0x02 ||
                (hello.HasPassword && (reason.StartsWith("NEED_PASSWORD:") || reason.Contains("連線密碼") || reason.Contains("密碼") || reason.Contains("PASSWORD"))))
            {
                string cleanReason = reason.StartsWith("NEED_PASSWORD:") ? reason["NEED_PASSWORD:".Length..] : reason;
                throw new NeedPasswordException(hello.AllowInteractive, cleanReason);
            }
            throw new UnauthorizedAccessException(reason);
        }

        // 若主機回覆公鑰與數位簽章，驗證主機身分
        var respReader = new PacketReader(resp.AsSpan(1));
        if (respReader.Remaining > 0)
        {
            var okMsg = respReader.Str();
            if (respReader.Remaining > 0)
            {
                var hostPub = respReader.Bytes().ToArray();
                var hostSig = respReader.Bytes().ToArray();
                byte[] hostProofData = Crypto.Concat(channel.Transcript, sentNonce, BitConverter.GetBytes(sentTimestamp), Encoding.UTF8.GetBytes(_identity.DeviceId));
                if (!DeviceIdentity.VerifySignature(hostProofData, hostSig, hostPub))
                {
                    throw new InvalidOperationException("主機端數位簽章無效，可能遭遇偽冒主機！");
                }
                HostPublicKeyFingerprint = DeviceIdentity.ComputeFingerprint(hostPub);
                Log.Info($"遠端主機身分已驗證，公鑰指紋: {HostPublicKeyFingerprint}");
            }
        }

        Log.Info($"成功連線至 {HostDeviceName} ({HostDeviceId})！");

        // 3. 送出初始視訊品質設定、輸入法模式、編解碼能力宣告與音訊串流初始化
        SendVideoSettings(_config.Quality, _config.MaxFps, _config.Lossless, _config.ResolutionMode);
        SendImeMode(_config.ImeMode);
        SendCodecCapabilities(MfCodecProbe.ProbeViewerSupportedCodecs());
        InitializeAudioForSession();

        // 4. 若為 WAN UDP P2P 連線，啟動 Phase 5 P2P 路徑健康監控與自動重連協作
        if (_underlyingStream is ReliableUdpStream udpPathStream && _pathContext != null)
        {
            _pathMonitor = new P2PPathMonitor(
                udpPathStream,
                _pathContext,
                _signalingClient,
                _pathMonitorOptionsForTest,
                () => _peerClosedCleanly || Volatile.Read(ref _disposed) != 0);
            _pathMonitor.PathRecoveryStarted += _ =>
            {
                Decoder.BeginPathReconnection();
                Volatile.Read(ref _audioPlayer)?.ResetBuffer();
            };
            _pathMonitor.PathRecoveryCompleted += report =>
            {
                if (report.Succeeded)
                {
                    Decoder.CompletePathReconnection();
                    if (IsConnected) RequestKeyframe();
                }
            };
            _pathMonitor.PathClosedNormally += (reason, detail) =>
            {
                _peerClosedCleanly = true;
                string? policyMsg = SignalingClient.TryExtractPolicyMessageFromDetail(detail)
                    ?? _signalingClient?.TryGetPolicyDisconnectMessage(_activeSignalingSessionId);
                FireDisconnected(!string.IsNullOrWhiteSpace(policyMsg)
                    ? policyMsg!
                    : (reason == P2PPathFailureType.PeerSessionTerminated
                        ? "遠端工作階段已正常結束"
                        : "遠端主機已主動結束連線"));
                try { _sessionCts.Cancel(); } catch { }
            };
            _pathMonitor.PathPermanentlyFailed += (reason, detail) =>
            {
                TriggerConnectionLoss($"P2P 連線中斷且無法自動恢復 ({reason}): {detail}", channel);
            };
        }

        long initialTicks = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref _lastInboundActivityTicks, initialTicks);
        Interlocked.Exchange(ref _lastPongTicks, initialTicks);

        if (!isReconnect)
        {
            Connected?.Invoke();
        }
        var activeConnCt = connCts.Token;
        var decChan = Channel.CreateBounded<DecodeWorkItem>(new BoundedChannelOptions(8)
        {
            SingleReader = false,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });
        _decodeChannel = decChan;
        _decodeTask = Task.Run(() => DecodeLoopAsync(decChan, channel, activeConnCt));
        _recvTask = Task.Run(() => ReceiveLoopAsync(channel, decChan, activeConnCt));
        _pingTask = Task.Run(() => PingLoopAsync(channel, activeConnCt));
    }
    catch
    {
        await EndActiveSignalingSessionAsync(timeoutMs: 350).ConfigureAwait(false);
        CleanupActiveTransport();
        throw;
    }
}

    private void CleanupActiveTransport()
    {
        var decChan = Interlocked.Exchange(ref _decodeChannel, null);
        if (decChan != null)
        {
            decChan.Writer.TryComplete();
            while (decChan.Reader.TryRead(out var leftover))
            {
                try { leftover.Packet.Dispose(); } catch { }
            }
        }
        try { _pathMonitor?.Dispose(); } catch { }
        _pathMonitor = null;
        try { _pathContext?.Dispose(); } catch { }
        _pathContext = null;
        DisposeAudioPlayer();
        try { _tcp?.Client?.Shutdown(SocketShutdown.Both); } catch { }
        var ch = Interlocked.Exchange(ref _channel, null);
        try { ch?.SetAudioPacketHandler(null); } catch { }
        try { ch?.Dispose(); } catch { }
        try { _underlyingStream?.Dispose(); } catch { }
        _underlyingStream = null;
        try { _tcp?.Dispose(); } catch { }
        _tcp = null;
    }

    private void TriggerConnectionLoss(string reason, SecureChannel? lostChannel)
    {
        if (lostChannel != null && !ReferenceEquals(Volatile.Read(ref _channel), lostChannel))
        {
            return;
        }

        if (_peerClosedCleanly || _sessionCts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            if (_peerClosedCleanly)
            {
                FireDisconnected(reason);
            }
            Dispose();
            return;
        }

        bool canReconnect = AutoReconnectEnabled &&
                            MaxReconnectAttempts > 0 &&
                            _hasConnectedOnce &&
                            !_peerClosedCleanly &&
                            !_sessionCts.IsCancellationRequested &&
                            Volatile.Read(ref _disposed) == 0;

        if (!canReconnect)
        {
            FireDisconnected(reason);
            Dispose();
            return;
        }

        if (Interlocked.CompareExchange(ref _reconnectInProgress, 1, 0) != 0)
        {
            return;
        }

        Volatile.Write(ref _isReconnecting, 1);
        _ = Task.Run(() => RunReconnectLoopAsync(reason));
    }

    private async Task RunReconnectLoopAsync(string initialReason)
    {
        string lastReason = initialReason;
        bool reconnected = false;
        try
        {
            CancellationTokenSource oldConnCts;
            lock (_telLock)
            {
                oldConnCts = _connCts;
            }
            try { oldConnCts.Cancel(); } catch { }
            await EndActiveSignalingSessionAsync(timeoutMs: 350).ConfigureAwait(false);
            CleanupActiveTransport();
            try { oldConnCts.Dispose(); } catch { }

            int maxAttempts = Math.Max(0, MaxReconnectAttempts);
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                if (_sessionCts.IsCancellationRequested || _peerClosedCleanly || Volatile.Read(ref _disposed) != 0)
                {
                    break;
                }

                Volatile.Write(ref _reconnectAttemptCount, attempt);
                try { Reconnecting?.Invoke(attempt, maxAttempts, lastReason); } catch { }

                int delayMs = ReconnectBaseDelayMs <= 0
                    ? 0
                    : (int)Math.Min(30_000L, (long)ReconnectBaseDelayMs << Math.Min(10, attempt - 1));
                if (delayMs > 0)
                {
                    await Task.Delay(delayMs, _sessionCts.Token).ConfigureAwait(false);
                }

                if (_sessionCts.IsCancellationRequested || _peerClosedCleanly || Volatile.Read(ref _disposed) != 0)
                {
                    break;
                }

                var freshDecoder = CreateConfiguredDecoder();
                var prevDecoder = Interlocked.Exchange(ref _decoder, freshDecoder);
                try { prevDecoder.Dispose(); } catch { }

                var newConnCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
                var prevConnCts = Interlocked.Exchange(ref _connCts, newConnCts);
                if (prevConnCts != null && !ReferenceEquals(prevConnCts, newConnCts))
                {
                    try { prevConnCts.Cancel(); } catch { }
                    try { prevConnCts.Dispose(); } catch { }
                }

                using var attemptTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
                attemptTimeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

                try
                {
                    await ConnectCoreAsync(_lastPassword, attemptTimeoutCts.Token, _lastForceInteractive, isReconnect: true)
                        .ConfigureAwait(false);
                    reconnected = true;
                    break;
                }
                catch (UnauthorizedAccessException ex)
                {
                    lastReason = ex.Message;
                    try { newConnCts.Cancel(); } catch { }
                    try { newConnCts.Dispose(); } catch { }
                    break;
                }
                catch (OperationCanceledException) when (_sessionCts.IsCancellationRequested || _peerClosedCleanly || Volatile.Read(ref _disposed) != 0)
                {
                    try { newConnCts.Cancel(); } catch { }
                    try { newConnCts.Dispose(); } catch { }
                    break;
                }
                catch (Exception ex)
                {
                    lastReason = ex.Message;
                    try { newConnCts.Cancel(); } catch { }
                    try { newConnCts.Dispose(); } catch { }
                    Log.Warn($"[ViewerSession] 自動重連第 {attempt}/{maxAttempts} 次失敗: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            lastReason = ex.Message;
        }
        finally
        {
            Volatile.Write(ref _isReconnecting, 0);
            Interlocked.Exchange(ref _reconnectInProgress, 0);
        }

        if (reconnected)
        {
            try { Reconnected?.Invoke(); } catch { }
            return;
        }

        if (!_peerClosedCleanly && Volatile.Read(ref _disposed) == 0)
        {
            FireDisconnected(lastReason);
        }
        Dispose();
    }

    private async Task ReceiveLoopAsync(SecureChannel channel, Channel<DecodeWorkItem> decChan, CancellationToken connCt)
    {
        try
        {
            while (!connCt.IsCancellationRequested && ReferenceEquals(Volatile.Read(ref _channel), channel))
            {
                var pkt = await channel.ReceivePooledAsync(connCt).ConfigureAwait(false);
                if (pkt.Length == 0)
                {
                    pkt.Dispose();
                    continue;
                }

                Interlocked.Exchange(ref _lastInboundActivityTicks, Stopwatch.GetTimestamp());
                var msgType = (HostMsg)pkt.Span[0];
                if (msgType == HostMsg.FrameEpochSkip)
                {
                    using (pkt)
                    {
                        if (pkt.Length >= 9)
                        {
                            var rSkip = new PacketReader(pkt.Span[1..]);
                            var (minValidSeq, newKeyframeSeq) = MessageCodec.ReadFrameEpochSkip(ref rSkip);
                            _decoder.ApplyFrameEpochSkip(minValidSeq, newKeyframeSeq);
                            PurgeDecodeChannelBeforeSeq(decChan, minValidSeq);
                        }
                    }
                    continue;
                }
                if (msgType is HostMsg.VideoFrame or HostMsg.VideoCodecFrame or HostMsg.StreamConfig or HostMsg.StreamInfo)
                {
                    var item = new DecodeWorkItem(msgType, pkt);
                    bool enqueued = false;
                    try
                    {
                        await decChan.Writer.WriteAsync(item, connCt).ConfigureAwait(false);
                        enqueued = true;
                    }
                    finally
                    {
                        if (!enqueued) pkt.Dispose();
                    }
                }
                else
                {
                    using (pkt)
                    {
                        DispatchNonMedia(msgType, pkt.Span[1..]);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (_peerClosedCleanly && Volatile.Read(ref _isReconnecting) == 0 && ReferenceEquals(Volatile.Read(ref _channel), channel))
            {
                Dispose();
            }
        }
        catch (Exception ex)
        {
            Log.Info($"與遠端主機的連線中斷: {ex.Message}");
            TriggerConnectionLoss(ex.Message, channel);
        }
        finally
        {
            decChan.Writer.TryComplete();
        }
    }

    private async Task DecodeLoopAsync(Channel<DecodeWorkItem> decChan, SecureChannel channel, CancellationToken connCt)
    {
        try
        {
            while (await decChan.Reader.WaitToReadAsync(connCt).ConfigureAwait(false))
            {
                while (decChan.Reader.TryRead(out var item))
                {
                    using (item.Packet)
                    {
                        if (connCt.IsCancellationRequested || !ReferenceEquals(Volatile.Read(ref _channel), channel))
                            continue;
                        var span = item.Packet.Span;
                        if (span.Length < 1) continue;
                        DispatchMedia(item.MsgType, span[1..]);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Warn($"[ViewerSession] DecodeLoop 結束: {ex.Message}");
        }
        finally
        {
            while (decChan.Reader.TryRead(out var leftover))
            {
                try { leftover.Packet.Dispose(); } catch { }
            }
        }
    }

    private static void PurgeDecodeChannelBeforeSeq(Channel<DecodeWorkItem> decChan, uint minValidSeq)
    {
        List<DecodeWorkItem>? kept = null;
        while (decChan.Reader.TryRead(out var item))
        {
            bool drop = false;
            if (item.MsgType == HostMsg.VideoFrame && item.Packet.Length >= 5)
            {
                uint seq = BinaryPrimitives.ReadUInt32LittleEndian(item.Packet.Span.Slice(1, 4));
                if (unchecked((int)(seq - minValidSeq)) < 0) drop = true;
            }
            else if (item.MsgType == HostMsg.VideoCodecFrame && item.Packet.Length >= 7)
            {
                uint seq = BinaryPrimitives.ReadUInt32LittleEndian(item.Packet.Span.Slice(3, 4));
                if (unchecked((int)(seq - minValidSeq)) < 0) drop = true;
            }

            if (drop)
            {
                try { item.Packet.Dispose(); } catch { }
            }
            else
            {
                kept ??= new List<DecodeWorkItem>(4);
                kept.Add(item);
            }
        }

        if (kept != null)
        {
            for (int i = 0; i < kept.Count; i++)
            {
                if (!decChan.Writer.TryWrite(kept[i]))
                {
                    try { kept[i].Packet.Dispose(); } catch { }
                }
            }
        }
    }

    private void ReportConnectionProgress(string phase)
    {
        try { ConnectionProgressChanged?.Invoke(phase); } catch { }
    }

    internal void DispatchForTest(byte[] msg) => Dispatch(msg.AsSpan());

    private void Dispatch(ReadOnlySpan<byte> msg)
    {
        if (msg.Length == 0) return;
        Interlocked.Exchange(ref _lastInboundActivityTicks, Stopwatch.GetTimestamp());
        var msgType = (HostMsg)msg[0];
        var payload = msg[1..];
        if (msgType is HostMsg.VideoFrame or HostMsg.VideoCodecFrame or HostMsg.StreamConfig or HostMsg.StreamInfo or HostMsg.FrameEpochSkip)
        {
            DispatchMedia(msgType, payload);
        }
        else
        {
            DispatchNonMedia(msgType, payload);
        }
    }

    private void DispatchMedia(HostMsg msgType, ReadOnlySpan<byte> payload)
    {
        var r = new PacketReader(payload);
        switch (msgType)
        {
            case HostMsg.StreamInfo:
            {
                SelectedMonitor = r.Str();
                int w = r.I32();
                int h = r.I32();
                OriginalWidth = w;
                OriginalHeight = h;
                _decoder.Resize(w, h);
                ResolutionChanged?.Invoke(w, h);
                break;
            }
            case HostMsg.StreamConfig:
            {
                var (cfgVer, origW, origH, streamW, streamH, level, mode, reason) = MessageCodec.ReadStreamConfig(ref r);
                OriginalWidth = origW;
                OriginalHeight = origH;
                StreamConfigVersion = cfgVer;
                CurrentResolutionLevel = level;
                if (_pendingMode is { } pendingMode && mode != pendingMode && (Environment.TickCount64 - _pendingModeSetAtMs) < 1500)
                {
                    CurrentResolutionMode = pendingMode;
                }
                else
                {
                    _pendingMode = null;
                    CurrentResolutionMode = mode;
                }
                LastSwitchReason = reason;

                _decoder.ConfigureStream(cfgVer, streamW, streamH);
                SendStreamConfigAck(cfgVer, streamW, streamH);
                StreamConfigChanged?.Invoke(origW, origH, streamW, streamH, level, CurrentResolutionMode, reason);
                ResolutionChanged?.Invoke(origW, origH);
                break;
            }
            case HostMsg.VideoFrame:
            {
                LastFrameReceivedTicks = DateTime.UtcNow.Ticks;

                var sw = Stopwatch.StartNew();
                var dirty = _decoder.DecodeFrame(
                    payload,
                    out var seq,
                    out _,
                    out _,
                    out _,
                    out var pktCfgVer,
                    out var decodeStatus);
                sw.Stop();

                if (decodeStatus == FrameDecodeStatus.Applied && pktCfgVer > StreamConfigVersion)
                    StreamConfigVersion = pktCfgVer;
                CompleteDecodedFrame(dirty, seq, decodeStatus, sw.Elapsed.TotalMilliseconds);
                break;
            }
            case HostMsg.VideoCodecFrame:
            {
                LastFrameReceivedTicks = DateTime.UtcNow.Ticks;

                var sw = Stopwatch.StartNew();
                var dirty = _decoder.DecodeCodecFrame(
                    payload,
                    out var seq,
                    out _,
                    out _,
                    out _,
                    out var pktCfgVer,
                    out var decodeStatus);
                sw.Stop();

                if (decodeStatus == FrameDecodeStatus.Applied && pktCfgVer > StreamConfigVersion)
                    StreamConfigVersion = pktCfgVer;
                CompleteDecodedFrame(dirty, seq, decodeStatus, sw.Elapsed.TotalMilliseconds);
                break;
            }
            case HostMsg.FrameEpochSkip:
            {
                var (minValidSeq, newKeyframeSeq) = MessageCodec.ReadFrameEpochSkip(ref r);
                _decoder.ApplyFrameEpochSkip(minValidSeq, newKeyframeSeq);
                var decChan = Volatile.Read(ref _decodeChannel);
                if (decChan != null) PurgeDecodeChannelBeforeSeq(decChan, minValidSeq);
                break;
            }
        }
    }

    private void CompleteDecodedFrame(Rectangle dirty, uint seq, FrameDecodeStatus decodeStatus, double decodeMs)
    {
        LastDecodeStatusForTest = decodeStatus;
        LastFrameDecodeCompletedTicks = DateTime.UtcNow.Ticks;
        LastFrameDecodeDurationMs = decodeMs;

        if (decodeStatus is FrameDecodeStatus.Applied or FrameDecodeStatus.EmptyNoChange or FrameDecodeStatus.StaleConfigVersion)
        {
            SendFrameAck(seq);
        }

        if (decodeStatus == FrameDecodeStatus.Applied && !dirty.IsEmpty)
        {
            Interlocked.Increment(ref _decodedFrameVersion);
            lock (_telLock)
            {
                _decodedInWindow++;
                _decodeMsSum += LastFrameDecodeDurationMs;
            }
            FrameReceived?.Invoke(dirty, seq);
        }
    }

    private void DispatchNonMedia(HostMsg msgType, ReadOnlySpan<byte> payload)
    {
        var r = new PacketReader(payload);
        switch (msgType)
        {
            case HostMsg.Disconnect:
            {
                Log.Info("遠端主機已結束連線");
                _peerClosedCleanly = true;
                _pathMonitor?.NotifyPeerClosedNormally("HostMsg.Disconnect received");
                string? policyMsg = _signalingClient?.TryGetPolicyDisconnectMessage(_activeSignalingSessionId);
                FireDisconnected(!string.IsNullOrWhiteSpace(policyMsg)
                    ? policyMsg!
                    : "遠端主機已主動結束連線");
                try { _sessionCts.Cancel(); } catch { }
                break;
            }
            case HostMsg.MonitorList:
            {
                var (list, selected) = MessageCodec.ReadMonitorList(ref r);
                Monitors = list;
                SelectedMonitor = selected;
                MonitorsUpdated?.Invoke(list, selected);
                break;
            }
            case HostMsg.StreamTelemetry:
            {
                var telemetry = MessageCodec.ReadStreamTelemetry(ref r);
                CurrentTelemetry = telemetry;
                CurrentResolutionLevel = telemetry.Level;
                if (_pendingMode is { } pendingMode && telemetry.Mode != pendingMode && (Environment.TickCount64 - _pendingModeSetAtMs) < 1500)
                {
                    CurrentResolutionMode = pendingMode;
                }
                else
                {
                    _pendingMode = null;
                    CurrentResolutionMode = telemetry.Mode;
                }
                if (!string.IsNullOrEmpty(telemetry.LastSwitchReason))
                    LastSwitchReason = telemetry.LastSwitchReason;
                LogTelemetryIfDue(telemetry);
                TelemetryUpdated?.Invoke(telemetry);
                break;
            }
            case HostMsg.CursorShape:
            {
                bool visible = r.Bool();
                if (!visible)
                {
                    CursorShapeChanged?.Invoke(null);
                    break;
                }
                int stdId = r.I32();
                if (stdId != 0)
                {
                    var hCur = Win32.LoadCursor(IntPtr.Zero, stdId);
                    var cur = hCur != IntPtr.Zero ? new Cursor(hCur) : Cursors.Default;
                    CursorShapeChanged?.Invoke(cur);
                }
                else
                {
                    int hx = r.I32(), hy = r.I32(), cw = r.I32(), ch = r.I32();
                    var bgra = r.Bytes();
                    var cur = CreateCustomCursor(cw, ch, hx, hy, bgra);
                    if (CursorShapeChanged != null)
                    {
                        CursorShapeChanged.Invoke(cur);
                    }
                    else
                    {
                        CursorHandleManager.DisposeIfOwned(cur);
                    }
                }
                break;
            }
            case HostMsg.Wallpaper:
            {
                var wp = MessageCodec.ReadWallpaper(ref r);
                WallpaperReceived?.Invoke(wp);
                break;
            }
            case HostMsg.ImeState:
            {
                var ime = MessageCodec.ReadIme(ref r);
                ImeStateReceived?.Invoke(ime);
                break;
            }
            case HostMsg.Caret:
            {
                bool hasCaret = r.Bool();
                int cx = r.I32(), cy = r.I32(), ch = r.I32();
                if (hasCaret) CaretReceived?.Invoke(cx, cy, ch);
                break;
            }
            case HostMsg.Clipboard:
            {
                string text = r.Str();
                ClipboardReceived?.Invoke(text);
                break;
            }
            case HostMsg.Pong:
            {
                long sentTime = r.I64();
                long nowTicks = Stopwatch.GetTimestamp();
                Interlocked.Exchange(ref _lastPongTicks, nowTicks);
                int rttMs = Math.Max(0, (int)Stopwatch.GetElapsedTime(sentTime, nowTicks).TotalMilliseconds);
                CurrentRttMs = rttMs;
                RttUpdated?.Invoke(rttMs);
                break;
            }
            case HostMsg.AudioPacket:
            {
                HandleIncomingAudioPayload(payload);
                break;
            }
        }
    }

    private void InitializeAudioForSession()
    {
        if (!SupportsAudioOpus)
        {
            DisposeAudioPlayer();
            AudioStateChanged?.Invoke(false);
            return;
        }

        int targetJitterFrames = _underlyingStream is ReliableUdpStream ? 3 : 2;
        lock (_audioPlayerLock)
        {
            var prev = Interlocked.Exchange(ref _audioPlayer, null);
            try { prev?.Dispose(); } catch { }

            var player = new WasapiAudioPlayer(targetJitterFrames)
            {
                Volume = AudioVolumePercent / 100f,
                IsMuted = !AudioEnabled
            };
            Volatile.Write(ref _audioPlayer, player);
            if (AudioEnabled && EnableAudioPlaybackHardware)
            {
                player.Start();
            }
        }

        SendAudioControl(AudioEnabled, AudioBitrateKbps * 1000);
        AudioStateChanged?.Invoke(AudioEnabled);
    }

    private void DisposeAudioPlayer()
    {
        lock (_audioPlayerLock)
        {
            var prev = Interlocked.Exchange(ref _audioPlayer, null);
            if (prev != null)
            {
                try { prev.Dispose(); } catch { }
            }
        }
    }

    private void OnAudioDatagramReceived(ReadOnlySpan<byte> plain)
    {
        if (plain.Length <= 1 || plain[0] != (byte)HostMsg.AudioPacket) return;
        Interlocked.Exchange(ref _lastInboundActivityTicks, Stopwatch.GetTimestamp());
        HandleIncomingAudioPayload(plain[1..]);
    }

    private void HandleIncomingAudioPayload(ReadOnlySpan<byte> payload)
    {
        if (!MessageCodec.TryReadAudioPacket(payload, out uint seq, out _, out var flags, out byte codec, out var opusPayload))
            return;
        if (codec != 1) return;

        Interlocked.Increment(ref _audioPacketsReceived);
        Volatile.Read(ref _audioPlayer)?.EnqueuePacket(seq, opusPayload, flags);
    }

    public void SendAudioControl(bool enabled, int targetBitrateBps)
    {
        var ch = _channel;
        if (ch == null) return;
        int clamped = AudioFormatSpec.ClampBitrateBps(targetBitrateBps);
        var w = PacketWriter.Rent((byte)ViewerMsg.AudioControl, 8)
            .Bool(enabled)
            .I32(clamped);
        _ = ch.TrySendAsync(w.DetachOwner(out int len), len, highPriority: true);
    }

    public void SetAudioEnabled(bool enabled)
    {
        AudioEnabled = enabled;
        _config.EnableAudio = enabled;
        try { _config.Save(); } catch { }

        lock (_audioPlayerLock)
        {
            var player = _audioPlayer;
            if (player != null)
            {
                player.IsMuted = !enabled;
                if (enabled && EnableAudioPlaybackHardware)
                {
                    player.Start();
                }
            }
        }

        if (SupportsAudioOpus)
        {
            SendAudioControl(enabled, AudioBitrateKbps * 1000);
        }
        AudioStateChanged?.Invoke(enabled);
    }

    public void SetAudioBitrateKbps(int kbps)
    {
        int clamped = AudioFormatSpec.ClampBitrateKbps(kbps);
        AudioBitrateKbps = clamped;
        _config.AudioBitrateKbps = clamped;
        try { _config.Save(); } catch { }

        if (SupportsAudioOpus)
        {
            SendAudioControl(AudioEnabled, clamped * 1000);
        }
        AudioStateChanged?.Invoke(AudioEnabled);
    }

    public void SetAudioVolumePercent(int percent, bool saveConfig = true)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        AudioVolumePercent = clamped;
        _config.AudioVolumePercent = clamped;
        if (saveConfig)
        {
            try { _config.Save(); } catch { }
        }

        var player = Volatile.Read(ref _audioPlayer);
        if (player != null)
        {
            player.Volume = clamped / 100f;
        }
        AudioStateChanged?.Invoke(AudioEnabled);
    }

    private unsafe Cursor? CreateCustomCursor(int w, int h, int hx, int hy, ReadOnlySpan<byte> bgra)
    {
        if (w <= 0 || h <= 0 || bgra.Length < w * h * 4) return Cursors.Default;
        try
        {
            using var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var bd = bmp.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.WriteOnly, bmp.PixelFormat);
            try
            {
                int rowBytes = w * 4;
                fixed (byte* pSrc = bgra)
                {
                    if (bd.Stride == rowBytes)
                    {
                        Buffer.MemoryCopy(pSrc, (void*)bd.Scan0, (long)rowBytes * h, (long)rowBytes * h);
                    }
                    else
                    {
                        byte* dst = (byte*)bd.Scan0;
                        for (int y = 0; y < h; y++)
                            Buffer.MemoryCopy(pSrc + (long)y * rowBytes, dst + (long)y * bd.Stride, rowBytes, rowBytes);
                    }
                }
            }
            finally { bmp.UnlockBits(bd); }

            IntPtr iconHandle = bmp.GetHicon();
            if (iconHandle == IntPtr.Zero) return Cursors.Default;
            try
            {
                if (Win32.GetIconInfo(iconHandle, out var iconInfo))
                {
                    try
                    {
                        iconInfo.xHotspot = hx;
                        iconInfo.yHotspot = hy;
                        iconInfo.fIcon = false;
                        var cursorHandle = Win32.CreateIconIndirect(ref iconInfo);
                        if (cursorHandle != IntPtr.Zero)
                        {
                            CursorHandleManager.RegisterOwned(cursorHandle);
                            var cursor = new Cursor(cursorHandle);
                            while (_emittedCustomCursors.TryPeek(out var head) && !CursorHandleManager.IsOwned(head.Handle))
                            {
                                _emittedCustomCursors.TryDequeue(out _);
                            }
                            _emittedCustomCursors.Enqueue((cursor, cursorHandle));
                            while (_emittedCustomCursors.Count > MaxEmittedCursors && _emittedCustomCursors.TryDequeue(out var excess))
                            {
                                CursorHandleManager.DisposeIfOwned(excess.Cursor);
                            }
                            return cursor;
                        }
                    }
                    finally
                    {
                        if (iconInfo.hbmColor != IntPtr.Zero) Win32.DeleteObject(iconInfo.hbmColor);
                        if (iconInfo.hbmMask != IntPtr.Zero) Win32.DeleteObject(iconInfo.hbmMask);
                    }
                }
            }
            finally
            {
                Win32.DestroyIcon(iconHandle);
            }
        }
        catch { }
        return Cursors.Default;
    }

    public void ReportFrameRendered(double renderMs) =>
        ReportFrameRendered(renderMs, decodedFrameVersion: 0);

    /// <summary>
    /// 回報畫面已實際繪製到視窗。當提供 decodedFrameVersion (> 0) 時，會對相同影格版本去重，
    /// 避免滑鼠經過、視窗重疊或尺寸調整觸發的多餘 WM_PAINT 重繪虛增 ViewerRenderFps。
    /// </summary>
    public bool ReportFrameRendered(double renderMs, long decodedFrameVersion)
    {
        LastRenderDurationMs = renderMs;
        lock (_telLock)
        {
            if (decodedFrameVersion > 0)
            {
                if (decodedFrameVersion <= _lastCountedRenderVersion)
                    return false;
                _lastCountedRenderVersion = decodedFrameVersion;
            }
            _renderedInWindow++;
            _renderMsSum += renderMs;
            return true;
        }
    }

    internal ViewerTelemetrySnapshot CollectViewerTelemetrySnapshotForTest() =>
        CollectViewerTelemetrySnapshot();

    private ViewerTelemetrySnapshot CollectViewerTelemetrySnapshot()
    {
        long nowMs = Environment.TickCount64;
        long rendered, decoded;
        double renderSum, decodeSum;
        double elapsedSec;
        lock (_telLock)
        {
            elapsedSec = Math.Max(0.1, (nowMs - _telWindowStartMs) / 1000.0);
            rendered = _renderedInWindow;
            decoded = _decodedInWindow;
            renderSum = _renderMsSum;
            decodeSum = _decodeMsSum;

            _renderedInWindow = 0;
            _decodedInWindow = 0;
            _renderMsSum = 0;
            _decodeMsSum = 0;
            _telWindowStartMs = nowMs;
        }

        // P1-04: RenderFps 嚴格僅計算視窗內實際繪製的新影格，不以 decoded 或重複 WM_PAINT 充數；靜態桌面閒置時明確歸零，不永久鎖存上一幀耗時。
        float fps = (float)(rendered / elapsedSec);
        float avgDec = decoded > 0 ? (float)(decodeSum / decoded) : 0f;
        float avgRen = rendered > 0 ? (float)(renderSum / rendered) : 0f;
        bool isIdle = decoded == 0 && rendered == 0;
        float e2e = isIdle ? 0f : (CurrentRttMs * 0.5f) + avgDec + avgRen;

        return new ViewerTelemetrySnapshot
        {
            ConfigVersion = _decoder.StreamConfigVersion,
            RenderFps = fps,
            AvgDecodeDurationMs = avgDec,
            AvgRenderDurationMs = avgRen,
            EndToEndDelayMs = e2e,
            DecodeFailureCount = _decoder.DecodeFailureCount,
            TelemetryWindowMs = 500,
            IsIdle = isIdle
        };
    }

    private async Task PingLoopAsync(SecureChannel channel, CancellationToken connCt)
    {
        int stepMs = Math.Clamp(Math.Min(500, Math.Max(25, PingIntervalMs / 4)), 25, 500);
        long lastTelemetrySentTicks = Stopwatch.GetTimestamp();
        long lastPingSentTicks = lastTelemetrySentTicks;

        while (!connCt.IsCancellationRequested && ReferenceEquals(Volatile.Read(ref _channel), channel))
        {
            try
            {
                await Task.Delay(stepMs, connCt).ConfigureAwait(false);

                double inactiveMs = Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastInboundActivityTicks)).TotalMilliseconds;
                if (inactiveMs >= PongTimeoutMs && !(_pathMonitor?.IsRecovering ?? false))
                {
                    Log.Warn($"[ViewerSession] Ping/Pong 逾時無回應 ({inactiveMs:F0}ms >= {PongTimeoutMs}ms)");
                    TriggerConnectionLoss($"連線逾時：超過 {PongTimeoutMs}ms 未收到主機回應", channel);
                    break;
                }

                if (Stopwatch.GetElapsedTime(lastTelemetrySentTicks).TotalMilliseconds >= 500)
                {
                    lastTelemetrySentTicks = Stopwatch.GetTimestamp();
                    var vt = CollectViewerTelemetrySnapshot();
                    var (owner, len) = MessageCodec.ViewerTelemetryRent(vt);
                    await channel.SendAsync(owner, len, highPriority: true, connCt).ConfigureAwait(false);
                }

                if (Stopwatch.GetElapsedTime(lastPingSentTicks).TotalMilliseconds >= PingIntervalMs)
                {
                    lastPingSentTicks = Stopwatch.GetTimestamp();
                    var w = PacketWriter.Rent((byte)ViewerMsg.Ping, 16).I64(lastPingSentTicks);
                    var owner = w.DetachOwner(out int len);
                    await channel.SendAsync(owner, len, highPriority: true, connCt).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                if (!connCt.IsCancellationRequested && !_sessionCts.IsCancellationRequested && !_peerClosedCleanly)
                {
                    TriggerConnectionLoss($"心跳傳送失敗: {ex.Message}", channel);
                }
                break;
            }
        }
    }

    public void SendCodecCapabilities(ProtocolCapabilities caps)
    {
        var ch = _channel;
        if (ch == null) return;
        var (owner, len) = MessageCodec.CodecCapabilitiesRent(caps);
        _ = ch.TrySendAsync(owner, len, highPriority: true);
    }

    public void SelectMonitor(string deviceName)
    {
        SelectedMonitor = deviceName;
        var ch = _channel;
        if (ch == null) return;
        var w = PacketWriter.Rent((byte)ViewerMsg.SelectMonitor, 64).Str(deviceName);
        _ = ch.TrySendAsync(w.DetachOwner(out int len), len, highPriority: true);
    }

    private ValueTask DispatchCoalescedMouseMoveAsync(CoalescedMouseMove move, CancellationToken ct)
    {
        MouseMoveDispatchedForTest?.Invoke(move);
        var ch = _channel;
        if (ch == null) return ValueTask.CompletedTask;
        var w = PacketWriter.Rent((byte)ViewerMsg.MouseMove, 16).I32(move.X).I32(move.Y);
        var task = ch.TrySendAsync(w.DetachOwner(out int len), len, highPriority: true, ct);
        return task.IsCompleted ? ValueTask.CompletedTask : new ValueTask(task);
    }

    private ValueTask DispatchOrderedPacketAsync(IMemoryOwner<byte> owner, int len, CancellationToken ct)
    {
        var ch = _channel;
        if (ch == null)
        {
            owner.Dispose();
            return ValueTask.CompletedTask;
        }
        var task = ch.TrySendAsync(owner, len, highPriority: true, ct);
        return task.IsCompleted ? ValueTask.CompletedTask : new ValueTask(task);
    }

    public void SendMouseMove(int x, int y)
    {
        _inputCoalescer.SubmitMouseMove(x, y);
    }

    public void SendMouseButton(MouseButtonId btn, bool down, int x, int y)
    {
        _inputCoalescer.SubmitOrdered(ct =>
        {
            var w = PacketWriter.Rent((byte)ViewerMsg.MouseButton, 16).U8((byte)btn).Bool(down).I32(x).I32(y);
            return DispatchOrderedPacketAsync(w.DetachOwner(out int len), len, ct);
        });
    }

    public void SendMouseWheel(int delta, bool horizontal, int x, int y)
    {
        _inputCoalescer.SubmitOrdered(ct =>
        {
            var w = PacketWriter.Rent((byte)ViewerMsg.MouseWheel, 16).I32(delta).Bool(horizontal).I32(x).I32(y);
            return DispatchOrderedPacketAsync(w.DetachOwner(out int len), len, ct);
        });
    }

    public void SendKey(ushort vk, ushort scan, KeyFlags flags)
    {
        _inputCoalescer.SubmitOrdered(ct =>
        {
            var w = PacketWriter.Rent((byte)ViewerMsg.Key, 16).U16(vk).U16(scan).U8((byte)flags);
            return DispatchOrderedPacketAsync(w.DetachOwner(out int len), len, ct);
        });
    }

    public void SendText(string text)
    {
        _inputCoalescer.SubmitOrdered(ct =>
        {
            var w = PacketWriter.Rent((byte)ViewerMsg.Text, 16 + (text?.Length ?? 0) * 3).Str(text);
            return DispatchOrderedPacketAsync(w.DetachOwner(out int len), len, ct);
        });
    }

    public void SendImeSet(ImeState state)
    {
        _inputCoalescer.SubmitOrdered(ct =>
        {
            var (owner, len) = MessageCodec.ImeRent((byte)ViewerMsg.ImeSet, state);
            return DispatchOrderedPacketAsync(owner, len, ct);
        });
    }

    public void SendImeMode(ImeSyncMode mode)
    {
        _inputCoalescer.SubmitOrdered(ct =>
        {
            var w = PacketWriter.Rent((byte)ViewerMsg.ImeMode, 4).U8((byte)mode);
            return DispatchOrderedPacketAsync(w.DetachOwner(out int len), len, ct);
        });
    }

    public void SendLockKeys(byte state)
    {
        _inputCoalescer.SubmitOrdered(ct =>
        {
            var w = PacketWriter.Rent((byte)ViewerMsg.LockKeys, 4).U8(state);
            return DispatchOrderedPacketAsync(w.DetachOwner(out int len), len, ct);
        });
    }

    public void SendSpecial(SpecialAction action)
    {
        _inputCoalescer.SubmitOrdered(ct =>
        {
            var w = PacketWriter.Rent((byte)ViewerMsg.Special, 4).U8((byte)action);
            return DispatchOrderedPacketAsync(w.DetachOwner(out int len), len, ct);
        });
    }

    public void SetResolutionMode(ResolutionMode mode) =>
        SendVideoSettings(CurrentQuality, CurrentMaxFps, CurrentLossless, mode);

    public void SendVideoSettings(int quality, int maxFps, bool lossless) =>
        SendVideoSettings(quality, maxFps, lossless, CurrentResolutionMode);

    public void SendVideoSettings(int quality, int maxFps, bool lossless, ResolutionMode mode)
    {
        quality = Math.Clamp(quality, 10, 100);
        maxFps = Math.Clamp(maxFps, 1, 120);
        CurrentQuality = quality;
        CurrentMaxFps = maxFps;
        CurrentLossless = lossless;
        CurrentResolutionMode = mode;
        _config.Quality = quality;
        _config.MaxFps = maxFps;
        _config.Lossless = lossless;
        _config.ResolutionMode = mode;
        _pendingMode = mode;
        _pendingModeSetAtMs = Environment.TickCount64;
        LastSentVideoSettingsForTest = (quality, maxFps, lossless, mode);
        var ch = _channel;
        if (ch == null) return;
        var w = PacketWriter.Rent((byte)ViewerMsg.VideoSettings, 8)
            .U8((byte)quality).U8((byte)maxFps).Bool(lossless).U8((byte)mode);
        _ = ch.TrySendAsync(w.DetachOwner(out int len), len, highPriority: true);
    }

    public void SendStreamConfigAck(uint configVersion, int streamWidth, int streamHeight)
    {
        var ch = _channel;
        if (ch == null) return;
        var (owner, len) = MessageCodec.StreamConfigAckRent(configVersion, streamWidth, streamHeight);
        _ = ch.TrySendAsync(owner, len, highPriority: true);
    }

    public void SendClipboard(string text)
    {
        var ch = _channel;
        if (ch == null) return;
        var w = PacketWriter.Rent((byte)ViewerMsg.Clipboard, 16 + (text?.Length ?? 0) * 3).Str(text);
        _ = ch.TrySendAsync(w.DetachOwner(out int len), len, highPriority: true);
    }

    public void SendFrameAck(uint frameSeq)
    {
        Interlocked.Increment(ref _frameAckCount);
        LastAckedFrameSeqForTest = frameSeq;
        LastFrameAckSentTicks = DateTime.UtcNow.Ticks;
        var ch = _channel;
        if (ch == null) return;
        var (owner, len) = SupportsFrameSeqAck
            ? MessageCodec.FrameAckRent(frameSeq)
            : MessageCodec.LegacyFrameAckRent();
        _ = ch.TrySendAsync(owner, len, highPriority: true);
    }

    public void RequestKeyframe()
    {
        Interlocked.Increment(ref _keyframeRequestCount);
        LastKeyframeRequestedTicks = DateTime.UtcNow.Ticks;
        var ch = _channel;
        if (ch == null) return;
        var w = PacketWriter.Rent((byte)ViewerMsg.RequestKeyframe, 4);
        _ = ch.TrySendAsync(w.DetachOwner(out int len), len, highPriority: true);
    }

    public void SendDisconnect()
    {
        _peerClosedCleanly = true;
        _pathMonitor?.NotifyPeerClosedNormally("Viewer initiated disconnect");
        try
        {
            var ch = Volatile.Read(ref _channel);
            if (ch != null && Volatile.Read(ref _disposed) == 0)
            {
                var pkt = new PacketWriter((byte)ViewerMsg.Disconnect, 1).ToArray();
                ch.SendSync(pkt, timeoutMs: 300);
            }
        }
        catch { }
        finally
        {
            EndActiveSignalingSessionInBackground();
            try { _tcp?.Client?.Shutdown(SocketShutdown.Send); } catch { }
            try { _sessionCts.Cancel(); } catch { }
            try { _connCts.Cancel(); } catch { }
        }
    }

    private void EndActiveSignalingSessionInBackground()
    {
        string? sid = Interlocked.Exchange(ref _activeSignalingSessionId, null);
        if (sid != null && _signalingClient != null)
        {
            var client = _signalingClient;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var endCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1000));
                    await client.EndSessionAsync(sid, endCts.Token).ConfigureAwait(false);
                }
                catch { }
            });
        }
    }

    private async Task EndActiveSignalingSessionAsync(int timeoutMs = 500)
    {
        string? sid = Interlocked.Exchange(ref _activeSignalingSessionId, null);
        if (sid != null && _signalingClient != null)
        {
            try
            {
                using var endCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs));
                await _signalingClient.EndSessionAsync(sid, endCts.Token).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private void ClearStaleSavedPassword(string cleanTarget, string hostId)
    {
        bool changed = false;
        if (!string.IsNullOrEmpty(cleanTarget) && _config.SavedPasswords.Remove(cleanTarget))
            changed = true;
        if (!string.IsNullOrEmpty(TargetIdOrHost) && _config.SavedPasswords.Remove(TargetIdOrHost))
            changed = true;
        if (!string.IsNullOrEmpty(hostId) && _config.SavedPasswords.Remove(hostId))
            changed = true;

        if (changed)
            ClearedStaleSavedPassword = true;
    }

    private void LogTelemetryIfDue(HostStreamTelemetry telemetry)
    {
        long now = Environment.TickCount64;
        bool stateChanged = telemetry.ConfigVersion != _lastLoggedTelemetryCfgVer
                         || telemetry.Level != _lastLoggedTelemetryLevel
                         || telemetry.CongestionWarning != _lastLoggedCongestionWarning;
        if (!stateChanged && (telemetry.IsStreamIdle || now - _lastTelemetryLogAtMs < 5000))
        {
            return;
        }

        _lastTelemetryLogAtMs = now;
        _lastLoggedTelemetryCfgVer = telemetry.ConfigVersion;
        _lastLoggedTelemetryLevel = telemetry.Level;
        _lastLoggedCongestionWarning = telemetry.CongestionWarning;
        Log.Info($"[ViewerTelemetry] {telemetry.FormatLogSummary()}");
    }

    private void DisposeEmittedCursors()
    {
        while (_emittedCustomCursors.TryDequeue(out var entry))
        {
            CursorHandleManager.DisposeIfOwned(entry.Cursor);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _peerClosedCleanly = true;
        _pathMonitor?.NotifyPeerClosedNormally("ViewerSession disposed");
        try { _inputCoalescer.Dispose(); } catch { }
        try { _sessionCts.Cancel(); } catch { }
        try { _connCts.Cancel(); } catch { }
        EndActiveSignalingSessionInBackground();
        CleanupActiveTransport();
        DisposeEmittedCursors();
        try { Volatile.Read(ref _decoder).Dispose(); } catch { }
        try { _connCts.Dispose(); } catch { }
        try { _sessionCts.Dispose(); } catch { }
        if (_ownsIdentity)
        {
            try { _identity.Dispose(); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _peerClosedCleanly = true;
        _pathMonitor?.NotifyPeerClosedNormally("ViewerSession disposed");
        try { _inputCoalescer.Dispose(); } catch { }
        try { _sessionCts.Cancel(); } catch { }
        try { _connCts.Cancel(); } catch { }
        await EndActiveSignalingSessionAsync(timeoutMs: 500).ConfigureAwait(false);
        CleanupActiveTransport();
        DisposeEmittedCursors();
        try { Volatile.Read(ref _decoder).Dispose(); } catch { }
        try { _connCts.Dispose(); } catch { }
        try { _sessionCts.Dispose(); } catch { }
        if (_ownsIdentity)
        {
            try { _identity.Dispose(); } catch { }
        }
    }
}

/// <summary>
/// 雙軌並行連線時，控制端密碼對話盒的上下文回呼介面。
/// </summary>
public sealed class PasswordPromptContext
{
    public string HostDisplayName { get; init; } = "";
    public string HostDeviceId { get; init; } = "";
    public string? InitialError { get; init; }
    public Func<string, bool, Task<bool>> SubmitPasswordAsync { get; init; } = (_, _) => Task.FromResult(false);
    public Action? CloseDialogOnRemoteAccepted { get; set; }
    public Action<string>? ShowErrorMessage { get; set; }
}
