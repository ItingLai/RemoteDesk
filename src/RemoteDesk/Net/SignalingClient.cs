using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RemoteDesk.Common;

namespace RemoteDesk.Net;

internal sealed class DeviceEndpointInfo
{
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public string PublicKey { get; set; } = "";
    public string PublicIp { get; set; } = "";
    public int TcpPort { get; set; } = Protocol.DefaultTcpPort;
    public List<string> LocalIps { get; set; } = new();
    public bool IsOnline { get; set; }
    public DateTime? LastSeen { get; set; }
}

internal sealed record DeviceStatusQueryResult(bool Reachable, DeviceEndpointInfo? Endpoint);

internal sealed class IncomingSessionInfo
{
    public string SessionId { get; set; } = "";
    public string SourceDeviceId { get; set; } = "";
    public string TargetDeviceId { get; set; } = "";
    public string SessionToken { get; set; } = "";
    public string IceAuthKey { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}

internal sealed record CreateSessionResult(string SessionId, string SessionToken, string IceAuthKey);

internal sealed class SignalingMessageInfo
{
    public string SessionId { get; set; } = "";
    public string MessageId { get; set; } = "";
    public string SenderDeviceId { get; set; } = "";
    public string ReceiverDeviceId { get; set; } = "";
    public string FromDeviceId { get; set; } = "";
    public string ToDeviceId { get; set; } = "";
    public string MessageType { get; set; } = "signal";
    public long SequenceNumber { get; set; }
    public string Data { get; set; } = "";
    public long Timestamp { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpireAt { get; set; }

    public string EffectiveSenderId => !string.IsNullOrEmpty(SenderDeviceId) ? SenderDeviceId : FromDeviceId;
    public string EffectiveReceiverId => !string.IsNullOrEmpty(ReceiverDeviceId) ? ReceiverDeviceId : ToDeviceId;
    public bool IsExpired(DateTime utcNow) => ExpireAt != default && ExpireAt != DateTime.MinValue && ExpireAt <= utcNow;
}

internal enum SignalingCallStatus
{
    Ok = 0,
    TimedOutOrTransportError = 1,
    SessionExpired = 2,
    Rejected = 3,
    UpgradeRequired = 4
}

internal sealed record SignalingUpdateNotice(
    string CurrentVersion,
    string LatestVersion,
    string MinRequiredVersion,
    string DownloadUrl,
    string Message,
    string ReleaseNotes,
    bool IsMandatory);

internal readonly record struct SignalingPostResult(bool Succeeded, SignalingCallStatus Status, string ErrorDetail = "");
internal readonly record struct SignalingPollResult(List<SignalingMessageInfo> Messages, SignalingCallStatus Status, string ErrorDetail = "");
internal readonly record struct SignalingAckResult(bool Succeeded, SignalingCallStatus Status, string ErrorDetail = "");

internal sealed class SignalingClient : IDisposable
{
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _serverBaseUrl;
    private readonly DeviceIdentity _identity;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, long> _sessionSeqs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _sessionTokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _sessionIceAuthKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _sessionExpiresAtUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _authLock = new(1, 1);

    private readonly SemaphoreSlim _incomingWakeSignal = new(0, int.MaxValue);
    private readonly ConcurrentQueue<IncomingSessionInfo> _wsIncomingSessions = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<SignalingMessageInfo>> _wsSignalQueues = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (string Reason, string? Message)> _wsEndedSessions = new(StringComparer.OrdinalIgnoreCase);

    private Task? _heartbeatTask;
    private Task? _wsTask;
    private int _wsStarted;
    private int _wsConnected;
    private string? _authToken;
    private DateTime _authTokenExpiresAt = DateTime.MinValue;
    private volatile bool _authEndpointUnsupported;
    private TimeSpan _estimatedServerClockOffset = TimeSpan.Zero;
    private SignalingUpdateNotice? _lastUpgradeNotice;
    private int _disposed;
    private int _activeOps;

    public const string DefaultDownloadUrl = "https://github.com/ItingLai/RemoteDesk/releases/latest";

    internal string? ClientVersionOverrideForTest { get; set; }

    public string CurrentClientVersion =>
        !string.IsNullOrWhiteSpace(ClientVersionOverrideForTest)
            ? ClientVersionOverrideForTest!
            : (typeof(SignalingClient).Assembly.GetName().Version?.ToString(3) ?? "2.2.1");

    public SignalingUpdateNotice? LastUpgradeNotice => Volatile.Read(ref _lastUpgradeNotice);

    public event Action<SignalingUpdateNotice>? UpdateNoticeReceived;

    private bool TryEnterActiveOp()
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        Interlocked.Increment(ref _activeOps);
        if (Volatile.Read(ref _disposed) != 0)
        {
            Interlocked.Decrement(ref _activeOps);
            return false;
        }
        return true;
    }

    private void ExitActiveOp() => Interlocked.Decrement(ref _activeOps);

    public TimeSpan EstimatedServerClockOffset => _estimatedServerClockOffset;

    public int TcpPort { get; set; } = Protocol.DefaultTcpPort;

    public bool IsWebSocketConnected => Volatile.Read(ref _wsConnected) != 0;

    public event Action<IncomingSessionInfo>? IncomingSessionReceived;
    public event Action<SignalingMessageInfo>? SignalReceived;
    public event Action<string, string>? SessionEndedReceived;

    private static readonly HashSet<string> BannedSinkholeIps = new(StringComparer.OrdinalIgnoreCase)
    {
        "208.91.112.55", // Fortinet FortiGuard DNS Sinkhole Block Page
        "208.91.112.52",
        "208.91.112.53",
        "208.91.112.54",
        "0.0.0.0"
    };

    public static HttpClient CreateResilientHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (context, ct) =>
            {
                var host = context.DnsEndPoint.Host;
                var port = context.DnsEndPoint.Port;

                var ip = await ResolveHostAddressAsync(host, ct).ConfigureAwait(false);
                var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                socket.NoDelay = true;
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(ip, port), ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(8)
        };

        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
    }

    public static async Task<IPAddress> ResolveHostAddressAsync(string host, CancellationToken ct = default)
    {
        if (IPAddress.TryParse(host, out var parsedIp))
        {
            return parsedIp;
        }

        // 1. 先嘗試系統預設 DNS 解析 (若未受路由器攔截污染)
        try
        {
            var systemAddrs = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            var ipv4 = systemAddrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (ipv4 != null && !BannedSinkholeIps.Contains(ipv4.ToString()))
            {
                if (!IPAddress.IsLoopback(ipv4) || host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                {
                    return ipv4;
                }
            }
        }
        catch { }

        // 2. 若系統 DNS 被企業防火牆 (例如 Fortinet 208.91.112.55) 污染或攔截，改以 DoH (DNS-over-HTTPS) 查詢
        try
        {
            var dohIp = await QueryDoHAsync(host, ct).ConfigureAwait(false);
            if (dohIp != null && !BannedSinkholeIps.Contains(dohIp.ToString()))
            {
                return dohIp;
            }
        }
        catch { }

        throw new SocketException((int)SocketError.HostNotFound);
    }

    private static async Task<IPAddress?> QueryDoHAsync(string host, CancellationToken ct)
    {
        var dohUrls = new[]
        {
            $"https://1.1.1.1/dns-query?name={Uri.EscapeDataString(host)}",
            $"https://1.0.0.1/dns-query?name={Uri.EscapeDataString(host)}"
        };

        using var dohClient = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        dohClient.DefaultRequestHeaders.Add("Accept", "application/dns-json");

        foreach (var url in dohUrls)
        {
            try
            {
                using var resp = await dohClient.GetAsync(url, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) continue;
                using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("Answer", out var answer) && answer.ValueKind == JsonValueKind.Array)
                {
                    foreach (var elem in answer.EnumerateArray())
                    {
                        if (elem.TryGetProperty("type", out var typeProp) && typeProp.GetInt32() == 1 &&
                            elem.TryGetProperty("data", out var dataProp))
                        {
                            string ipStr = dataProp.GetString() ?? "";
                            if (IPAddress.TryParse(ipStr, out var ip) && !BannedSinkholeIps.Contains(ipStr))
                            {
                                Log.Info($"[DoH] 透過加密 DNS 成功解析 {host} -> {ipStr}");
                                return ip;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        return null;
    }

    public SignalingClient(string serverBaseUrl, DeviceIdentity identity, HttpClient? http = null)
    {
        _serverBaseUrl = serverBaseUrl.TrimEnd('/');
        _identity = identity;
        _http = http ?? CreateResilientHttpClient();
    }

    public bool IsRegistered { get; private set; }
    public bool IsOnline { get; private set; }

    internal string? GetSessionToken(string sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) && _sessionTokens.TryGetValue(sessionId, out var tok) ? tok : null;

    internal string? GetIceAuthKey(string sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) && _sessionIceAuthKeys.TryGetValue(sessionId, out var key) ? key : null;

    internal bool TryGetIceAuthKey(string sessionId, out byte[] keyBytes) =>
        TryGetIceAuthKeyBytes(sessionId, out keyBytes);

    internal bool TryGetIceAuthKeyBytes(string sessionId, out byte[] keyBytes)
    {
        keyBytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(sessionId) ||
            !_sessionIceAuthKeys.TryGetValue(sessionId, out var b64) ||
            string.IsNullOrWhiteSpace(b64))
        {
            return false;
        }

        try
        {
            keyBytes = Convert.FromBase64String(b64);
            return keyBytes.Length > 0;
        }
        catch
        {
            keyBytes = Array.Empty<byte>();
            return false;
        }
    }

    internal void RegisterSessionCredentialsForTest(string sessionId, string sessionToken, string? iceAuthKey = null)
    {
        if (!string.IsNullOrWhiteSpace(sessionId) && !string.IsNullOrWhiteSpace(sessionToken))
        {
            _sessionTokens[sessionId] = sessionToken;
        }
        if (!string.IsNullOrWhiteSpace(sessionId) && !string.IsNullOrWhiteSpace(iceAuthKey))
        {
            _sessionIceAuthKeys[sessionId] = iceAuthKey;
        }
    }

    private void CacheAuthToken(string? token, DateTime? expiresAt = null)
    {
        if (!string.IsNullOrWhiteSpace(token))
        {
            Volatile.Write(ref _authToken, token);
            _authTokenExpiresAt = expiresAt ?? DateTime.UtcNow.AddHours(2);
        }
    }

    public static bool TryValidateSafeDownloadUrl(string? rawUrl, out string safeUrl)
    {
        safeUrl = DefaultDownloadUrl;
        if (string.IsNullOrWhiteSpace(rawUrl)) return false;

        string trimmed = rawUrl.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(uri.Host))
        {
            safeUrl = uri.AbsoluteUri;
            return true;
        }
        return false;
    }

    public static bool TryParseSemVer(string? raw, out Version parsed)
    {
        parsed = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
            s = s[1..];

        int suffixIdx = s.IndexOfAny(new[] { '-', '+' });
        if (suffixIdx >= 0)
            s = s[..suffixIdx];

        if (string.IsNullOrWhiteSpace(s)) return false;

        string[] parts = s.Split('.');
        if (parts.Length < 2 || parts.Length > 4) return false;

        if (!int.TryParse(parts[0], out int major) || major < 0) return false;
        if (!int.TryParse(parts[1], out int minor) || minor < 0) return false;
        int build = 0;
        if (parts.Length >= 3 && (!int.TryParse(parts[2], out build) || build < 0)) return false;
        int revision = 0;
        if (parts.Length == 4 && (!int.TryParse(parts[3], out revision) || revision < 0)) return false;

        parsed = parts.Length == 4
            ? new Version(major, minor, build, revision)
            : new Version(major, minor, build);
        return true;
    }

    public static bool IsVersionOlder(string? currentVersion, string? targetVersion)
    {
        if (!TryParseSemVer(currentVersion, out var cur) || !TryParseSemVer(targetVersion, out var target))
            return false;
        return cur < target;
    }

    private void AttachClientVersionHeader(HttpRequestMessage req)
    {
        req.Headers.TryAddWithoutValidation("X-Client-Version", CurrentClientVersion);
    }

    private void PublishUpdateNotice(SignalingUpdateNotice notice)
    {
        if (notice.IsMandatory)
        {
            Volatile.Write(ref _lastUpgradeNotice, notice);
        }
        else if (Volatile.Read(ref _lastUpgradeNotice) == null)
        {
            Interlocked.CompareExchange(ref _lastUpgradeNotice, notice, null);
        }

        try
        {
            UpdateNoticeReceived?.Invoke(notice);
        }
        catch { }
    }

    private SignalingUpdateNotice ParseUpgradeRequiredNotice(HttpResponseMessage resp, string? body)
    {
        string minVer = "";
        string latestVer = "";
        string downloadUrl = DefaultDownloadUrl;
        string releaseNotes = "";
        string errMsg = "";

        if (resp.Headers.TryGetValues("X-Min-Client-Version", out var minVals))
            minVer = minVals.FirstOrDefault() ?? "";
        if (resp.Headers.TryGetValues("X-Latest-Client-Version", out var latVals))
            latestVer = latVals.FirstOrDefault() ?? "";

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.TryGetProperty("minVersion", out var mp) && mp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(mp.GetString()))
                    minVer = mp.GetString()!;
                if (root.TryGetProperty("latestVersion", out var lp) && lp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(lp.GetString()))
                    latestVer = lp.GetString()!;
                if (root.TryGetProperty("downloadUrl", out var dp) && dp.ValueKind == JsonValueKind.String)
                {
                    TryValidateSafeDownloadUrl(dp.GetString(), out downloadUrl);
                }
                if (root.TryGetProperty("releaseNotes", out var rp) && rp.ValueKind == JsonValueKind.String)
                    releaseNotes = rp.GetString() ?? "";
                if (root.TryGetProperty("error", out var ep) && ep.ValueKind == JsonValueKind.String)
                    errMsg = ep.GetString() ?? "";
            }
            catch { }
        }

        string targetDisplay = !string.IsNullOrWhiteSpace(latestVer) ? latestVer : (!string.IsNullOrWhiteSpace(minVer) ? minVer : "最新版");
        if (string.IsNullOrWhiteSpace(errMsg))
        {
            errMsg = $"目前 RemoteDesk 版本（v{CurrentClientVersion}）過舊，無法與伺服器相容，請下載並更新至 v{targetDisplay} 以上版本。";
        }

        var notice = new SignalingUpdateNotice(
            CurrentVersion: CurrentClientVersion,
            LatestVersion: string.IsNullOrWhiteSpace(latestVer) ? minVer : latestVer,
            MinRequiredVersion: minVer,
            DownloadUrl: downloadUrl,
            Message: errMsg,
            ReleaseNotes: releaseNotes,
            IsMandatory: true);

        Log.Warn($"[SignalingClient] 伺服器要求強制更新 (HTTP 426): {notice.Message}");
        PublishUpdateNotice(notice);
        return notice;
    }

    private async Task<bool> HandleUpgradeRequiredIfPresentAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if ((int)resp.StatusCode != 426) return false;
        string body = "";
        try { body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false); } catch { }
        ParseUpgradeRequiredNotice(resp, body);
        return true;
    }

    /// <summary>
    /// 向中央 Signaling Server 查詢最新版本與最低相容版本（GET /api/version）。
    /// 若偵測到必須更新或有新版本可下載，會回傳通知並觸發 UpdateNoticeReceived 事件。
    /// </summary>
    public async Task<SignalingUpdateNotice?> CheckServerVersionAsync(CancellationToken ct = default)
    {
        if (!TryEnterActiveOp()) return null;
        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Get,
                $"{_serverBaseUrl}/api/version?clientVersion={Uri.EscapeDataString(CurrentClientVersion)}");
            AttachClientVersionHeader(req);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if ((int)resp.StatusCode == 426)
            {
                string errBody = "";
                try { errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false); } catch { }
                return ParseUpgradeRequiredNotice(resp, errBody);
            }
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body)) return null;

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            string latestVer = root.TryGetProperty("latestVersion", out var lp) && lp.ValueKind == JsonValueKind.String ? lp.GetString() ?? "" : "";
            string minVer = root.TryGetProperty("minVersion", out var mp) && mp.ValueKind == JsonValueKind.String ? mp.GetString() ?? "" : "";
            string rawUrl = root.TryGetProperty("downloadUrl", out var dp) && dp.ValueKind == JsonValueKind.String ? dp.GetString() ?? "" : "";
            string releaseNotes = root.TryGetProperty("releaseNotes", out var rp) && rp.ValueKind == JsonValueKind.String ? rp.GetString() ?? "" : "";
            TryValidateSafeDownloadUrl(rawUrl, out string downloadUrl);

            bool mandatory = IsVersionOlder(CurrentClientVersion, minVer);
            bool available = mandatory || IsVersionOlder(CurrentClientVersion, latestVer);
            if (!available)
            {
                return null;
            }

            string targetVer = !string.IsNullOrWhiteSpace(latestVer) ? latestVer : minVer;
            string message = mandatory
                ? $"目前 RemoteDesk 版本（v{CurrentClientVersion}）低於伺服器最低相容版本（v{minVer}），請下載並更新至 v{targetVer}。"
                : $"發現 RemoteDesk 新版本 v{targetVer}（目前為 v{CurrentClientVersion}），建議下載更新以獲得最佳效能與連線穩定度。";

            var notice = new SignalingUpdateNotice(
                CurrentVersion: CurrentClientVersion,
                LatestVersion: targetVer,
                MinRequiredVersion: minVer,
                DownloadUrl: downloadUrl,
                Message: message,
                ReleaseNotes: releaseNotes,
                IsMandatory: mandatory);

            PublishUpdateNotice(notice);
            return notice;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }
        catch (Exception ex)
        {
            Log.Warn($"[SignalingClient] 檢查伺服器版本失敗: {ex.Message}");
            return null;
        }
        finally
        {
            ExitActiveOp();
        }
    }

    private void AttachAuthHeaders(HttpRequestMessage req, string? sessionId = null)
    {
        AttachClientVersionHeader(req);
        req.Headers.TryAddWithoutValidation("X-Device-Id", _identity.DeviceId);
        string? token = Volatile.Read(ref _authToken);
        if (!string.IsNullOrEmpty(token))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        if (!string.IsNullOrWhiteSpace(sessionId) &&
            _sessionTokens.TryGetValue(sessionId, out var sessionToken) &&
            !string.IsNullOrWhiteSpace(sessionToken))
        {
            req.Headers.TryAddWithoutValidation("X-Session-Token", sessionToken);
        }
    }

    private async Task<HttpResponseMessage> SendWithAutoAuthRetryAsync(
        Func<HttpRequestMessage> buildRequest,
        string? sessionId,
        CancellationToken ct)
    {
        if (!TryEnterActiveOp())
            throw new ObjectDisposedException(nameof(SignalingClient));
        try
        {
            CancellationTokenSource? linkedCts = null;
            CancellationToken opCt;
            try
            {
                linkedCts = ct.CanBeCanceled && !ct.Equals(_cts.Token)
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token)
                    : null;
                opCt = linkedCts?.Token ?? _cts.Token;
            }
            catch (ObjectDisposedException ex)
            {
                throw new ObjectDisposedException(nameof(SignalingClient), ex);
            }

            try
            {
                using var req1 = buildRequest();
                AttachAuthHeaders(req1, sessionId);
                var resp = await _http.SendAsync(req1, opCt).ConfigureAwait(false);

                if (resp.StatusCode == HttpStatusCode.Unauthorized && !_authEndpointUnsupported && Volatile.Read(ref _disposed) == 0)
                {
                    string? previousToken = Volatile.Read(ref _authToken);
                    string? refreshedToken = await EnsureAuthenticatedLockedAsync(previousToken, opCt).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(refreshedToken) && Volatile.Read(ref _disposed) == 0)
                    {
                        resp.Dispose();
                        using var req2 = buildRequest();
                        AttachAuthHeaders(req2, sessionId);
                        resp = await _http.SendAsync(req2, opCt).ConfigureAwait(false);
                    }
                }

                return resp;
            }
            finally
            {
                linkedCts?.Dispose();
            }
        }
        finally
        {
            ExitActiveOp();
        }
    }

    private async Task<string?> EnsureAuthenticatedLockedAsync(string? failedToken, CancellationToken ct)
    {
        if (!TryEnterActiveOp()) return null;
        CancellationTokenSource? linkedCts = null;
        try
        {
            CancellationToken opCt;
            try
            {
                linkedCts = ct.CanBeCanceled && !ct.Equals(_cts.Token)
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token)
                    : null;
                opCt = linkedCts?.Token ?? _cts.Token;
            }
            catch (ObjectDisposedException)
            {
                return null;
            }

            await _authLock.WaitAsync(opCt).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) != 0) return null;

                string? current = Volatile.Read(ref _authToken);
                if (!string.IsNullOrEmpty(current) &&
                    !string.Equals(current, failedToken, StringComparison.Ordinal) &&
                    DateTime.UtcNow < _authTokenExpiresAt.AddMinutes(-1))
                {
                    return current;
                }

                if (_authEndpointUnsupported) return null;
                return await AuthenticateAsync(opCt).ConfigureAwait(false);
            }
            finally
            {
                try { _authLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0 || !ct.IsCancellationRequested)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        finally
        {
            linkedCts?.Dispose();
            ExitActiveOp();
        }
    }

    /// <summary>
    /// 向 Signaling Server 註冊新裝置（帶 ECDSA 數位簽章）。
    /// </summary>
    public async Task<bool> RegisterAsync(CancellationToken ct = default)
    {
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        string version = CurrentClientVersion;
        var localIps = LanDiscovery.LocalIPv4().Select(x => x.ip.ToString()).ToList();

        string msg = $"REGISTER:{_identity.DeviceId}:{_identity.DeviceName}:{_identity.PublicKeyBase64}:{version}:{timestamp}:{nonce}";
        byte[] sig = _identity.SignData(Encoding.UTF8.GetBytes(msg));

        var req = new
        {
            deviceId = _identity.DeviceId,
            deviceName = _identity.DeviceName,
            publicKey = _identity.PublicKeyBase64,
            version,
            tcpPort = TcpPort,
            localIps,
            timestamp,
            nonce,
            signature = Convert.ToBase64String(sig)
        };

        try
        {
            using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{_serverBaseUrl}/api/devices/register")
            {
                Content = JsonContent.Create(req)
            };
            AttachClientVersionHeader(httpReq);
            using var resp = await _http.SendAsync(httpReq, ct).ConfigureAwait(false);
            if ((int)resp.StatusCode == 426)
            {
                await HandleUpgradeRequiredIfPresentAsync(resp, ct).ConfigureAwait(false);
                IsRegistered = false;
                IsOnline = false;
                return false;
            }
            if (resp.IsSuccessStatusCode)
            {
                try
                {
                    var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("token", out var tokProp) &&
                            tokProp.ValueKind == JsonValueKind.String)
                        {
                            DateTime? exp = null;
                            if (doc.RootElement.TryGetProperty("expiresAt", out var expProp) &&
                                expProp.TryGetDateTime(out var parsedExp))
                            {
                                exp = parsedExp.ToUniversalTime();
                            }
                            CacheAuthToken(tokProp.GetString(), exp);
                        }

                        if (doc.RootElement.TryGetProperty("latestVersion", out var latestProp) &&
                            latestProp.ValueKind == JsonValueKind.String)
                        {
                            string latestVer = latestProp.GetString() ?? "";
                            string minVer = doc.RootElement.TryGetProperty("minVersion", out var minProp) && minProp.ValueKind == JsonValueKind.String
                                ? minProp.GetString() ?? ""
                                : "";
                            string rawUrl = doc.RootElement.TryGetProperty("downloadUrl", out var urlProp) && urlProp.ValueKind == JsonValueKind.String
                                ? urlProp.GetString() ?? ""
                                : "";
                            TryValidateSafeDownloadUrl(rawUrl, out string downloadUrl);

                            bool mandatory = IsVersionOlder(version, minVer);
                            if (mandatory || IsVersionOlder(version, latestVer))
                            {
                                string targetVer = !string.IsNullOrWhiteSpace(latestVer) ? latestVer : minVer;
                                PublishUpdateNotice(new SignalingUpdateNotice(
                                    CurrentVersion: version,
                                    LatestVersion: targetVer,
                                    MinRequiredVersion: minVer,
                                    DownloadUrl: downloadUrl,
                                    Message: mandatory
                                        ? $"目前 RemoteDesk 版本（v{version}）低於伺服器最低相容版本（v{minVer}），請下載並更新至 v{targetVer}。"
                                        : $"發現 RemoteDesk 新版本 v{targetVer}（目前為 v{version}），建議下載更新以獲得最佳效能與連線穩定度。",
                                    ReleaseNotes: "",
                                    IsMandatory: mandatory));
                            }
                        }
                    }
                }
                catch { }

                IsRegistered = true;
                IsOnline = true;
                Log.Info($"裝置 {_identity.DeviceId} 成功於 Signaling Server 註冊！");
                return true;
            }
            var err = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            Log.Warn($"裝置註冊失敗 ({resp.StatusCode}): {err}");
            return false;
        }
        catch (Exception ex)
        {
            Log.Warn($"連線至 Signaling Server 註冊失敗: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 裝置驗證身分，取得短效授權 Token。
    /// </summary>
    public async Task<string?> AuthenticateAsync(CancellationToken ct = default)
    {
        if (!TryEnterActiveOp()) return null;
        CancellationTokenSource? linkedCts = null;
        try
        {
            CancellationToken opCt;
            try
            {
                linkedCts = ct.CanBeCanceled && !ct.Equals(_cts.Token)
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token)
                    : null;
                opCt = linkedCts?.Token ?? _cts.Token;
            }
            catch (ObjectDisposedException)
            {
                return null;
            }

            long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

            string msg = $"AUTH:{_identity.DeviceId}:{timestamp}:{nonce}";
            byte[] sig = _identity.SignData(Encoding.UTF8.GetBytes(msg));

            var req = new
            {
                deviceId = _identity.DeviceId,
                timestamp,
                nonce,
                signature = Convert.ToBase64String(sig)
            };

            try
            {
                using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{_serverBaseUrl}/api/devices/authenticate")
                {
                    Content = JsonContent.Create(req)
                };
                AttachClientVersionHeader(httpReq);
                using var resp = await _http.SendAsync(httpReq, opCt).ConfigureAwait(false);
                if (await HandleUpgradeRequiredIfPresentAsync(resp, opCt).ConfigureAwait(false))
                {
                    return null;
                }
                if (resp.StatusCode == HttpStatusCode.NotFound)
                {
                    _authEndpointUnsupported = true;
                    return null;
                }
                if (resp.IsSuccessStatusCode)
                {
                    var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(opCt).ConfigureAwait(false);
                    string? token = doc.TryGetProperty("token", out var tokProp) ? tokProp.GetString() : null;
                    DateTime? exp = null;
                    if (doc.TryGetProperty("expiresAt", out var expProp) && expProp.TryGetDateTime(out var parsedExp))
                    {
                        exp = parsedExp.ToUniversalTime();
                    }
                    CacheAuthToken(token, exp);
                    IsOnline = true;
                    return token;
                }
                return null;
            }
            catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0)
            {
                return null;
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
            catch (Exception ex)
            {
                Log.Warn($"向 Signaling Server 身分驗證失敗: {ex.Message}");
                return null;
            }
        }
        finally
        {
            linkedCts?.Dispose();
            ExitActiveOp();
        }
    }

    /// <summary>
    /// 查詢目標裝置公開資訊。
    /// </summary>
    public async Task<JsonElement?> GetDeviceAsync(string targetDeviceId, CancellationToken ct = default)
    {
        try
        {
            using var httpReq = new HttpRequestMessage(HttpMethod.Get, $"{_serverBaseUrl}/api/devices/{targetDeviceId}");
            AttachClientVersionHeader(httpReq);
            using var resp = await _http.SendAsync(httpReq, ct).ConfigureAwait(false);
            if (await HandleUpgradeRequiredIfPresentAsync(resp, ct).ConfigureAwait(false))
            {
                return null;
            }
            if (resp.IsSuccessStatusCode)
            {
                return await resp.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
            }
            return null;
        }
        catch (Exception ex)
        {
            Log.Warn($"查詢裝置 {targetDeviceId} 失敗: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 發起端對端連線 Session 請求。
    /// </summary>
    public async Task<string?> CreateSessionAsync(string targetDeviceId, CancellationToken ct = default)
    {
        var detailed = await CreateSessionDetailedAsync(targetDeviceId, ct).ConfigureAwait(false);
        return detailed?.SessionId;
    }

    internal async Task<CreateSessionResult?> CreateSessionDetailedAsync(string targetDeviceId, CancellationToken ct = default)
    {
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

        string msg = $"SESSION:{_identity.DeviceId}:{targetDeviceId}:{timestamp}:{nonce}";
        byte[] sig = _identity.SignData(Encoding.UTF8.GetBytes(msg));

        var req = new
        {
            sourceDeviceId = _identity.DeviceId,
            targetDeviceId,
            timestamp,
            nonce,
            signature = Convert.ToBase64String(sig)
        };

        try
        {
            using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{_serverBaseUrl}/api/sessions")
            {
                Content = JsonContent.Create(req)
            };
            AttachClientVersionHeader(httpReq);
            using var resp = await _http.SendAsync(httpReq, ct).ConfigureAwait(false);
            if (await HandleUpgradeRequiredIfPresentAsync(resp, ct).ConfigureAwait(false))
            {
                return null;
            }
            if (resp.IsSuccessStatusCode)
            {
                var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
                string? sessionId = doc.TryGetProperty("sessionId", out var sidProp) ? sidProp.GetString() : null;
                if (string.IsNullOrWhiteSpace(sessionId)) return null;

                string sessionToken = doc.TryGetProperty("sessionToken", out var stProp) ? stProp.GetString() ?? "" : "";
                string iceAuthKey = doc.TryGetProperty("iceAuthKey", out var iceProp) ? iceProp.GetString() ?? "" : "";

                if (!string.IsNullOrEmpty(sessionToken))
                {
                    _sessionTokens[sessionId] = sessionToken;
                }
                if (!string.IsNullOrEmpty(iceAuthKey))
                {
                    _sessionIceAuthKeys[sessionId] = iceAuthKey;
                }
                if (doc.TryGetProperty("expiresAt", out var expProp) && expProp.TryGetDateTime(out var expDt))
                {
                    _sessionExpiresAtUtc[sessionId] = expDt.Kind == DateTimeKind.Utc ? expDt : expDt.ToUniversalTime();
                }

                return new CreateSessionResult(sessionId, sessionToken, iceAuthKey);
            }
            return null;
        }
        catch (Exception ex)
        {
            Log.Warn($"建立工作階段失敗: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 結束連線工作階段。
    /// </summary>
    public async Task<bool> EndSessionAsync(string sessionId, CancellationToken ct = default)
    {
        try
        {
            using var resp = await SendWithAutoAuthRetryAsync(
                () => new HttpRequestMessage(HttpMethod.Delete, $"{_serverBaseUrl}/api/sessions/{sessionId}"),
                sessionId,
                ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                _sessionExpiresAtUtc.TryRemove(sessionId, out _);
                _wsEndedSessions.TryRemove(sessionId, out _);
            }
        }
    }

    /// <summary>
    /// 撤銷本機裝置身分。
    /// </summary>
    public async Task<bool> RevokeAsync(CancellationToken ct = default)
    {
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

        string msg = $"REVOKE:{_identity.DeviceId}:{timestamp}:{nonce}";
        byte[] sig = _identity.SignData(Encoding.UTF8.GetBytes(msg));

        var req = new
        {
            deviceId = _identity.DeviceId,
            timestamp,
            nonce,
            signature = Convert.ToBase64String(sig)
        };

        try
        {
            using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{_serverBaseUrl}/api/devices/{_identity.DeviceId}/revoke")
            {
                Content = JsonContent.Create(req)
            };
            AttachClientVersionHeader(httpReq);
            using var resp = await _http.SendAsync(httpReq, ct).ConfigureAwait(false);
            if (await HandleUpgradeRequiredIfPresentAsync(resp, ct).ConfigureAwait(false))
            {
                return false;
            }
            if (resp.IsSuccessStatusCode)
            {
                Volatile.Write(ref _authToken, null);
                IsRegistered = false;
                IsOnline = false;
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 發送單次心跳。
    /// </summary>
    public async Task<bool> SendHeartbeatAsync(CancellationToken ct = default)
    {
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var localIps = LanDiscovery.LocalIPv4().Select(x => x.ip.ToString()).ToList();

        string msg = $"HEARTBEAT:{_identity.DeviceId}:{timestamp}:{nonce}";
        byte[] sig = _identity.SignData(Encoding.UTF8.GetBytes(msg));

        var req = new
        {
            deviceId = _identity.DeviceId,
            tcpPort = TcpPort,
            localIps,
            timestamp,
            nonce,
            signature = Convert.ToBase64String(sig)
        };

        try
        {
            using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{_serverBaseUrl}/api/devices/heartbeat")
            {
                Content = JsonContent.Create(req)
            };
            AttachClientVersionHeader(httpReq);
            using var resp = await _http.SendAsync(httpReq, ct).ConfigureAwait(false);
            if (await HandleUpgradeRequiredIfPresentAsync(resp, ct).ConfigureAwait(false))
            {
                IsOnline = false;
                return false;
            }
            if (resp.IsSuccessStatusCode)
            {
                IsOnline = true;
                return true;
            }

            if (resp.StatusCode == HttpStatusCode.BadRequest || resp.StatusCode == HttpStatusCode.NotFound)
            {
                Log.Info("[SignalingClient] 伺服器回報無此裝置（可能伺服器重啟），正在自動重新註冊...");
                bool reReg = await RegisterAsync(ct).ConfigureAwait(false);
                if (reReg)
                {
                    IsOnline = true;
                    return true;
                }
            }

            return false;
        }
        catch
        {
            IsOnline = false;
            return false;
        }
    }

    /// <summary>
    /// 向 Signaling Server 查詢目標裝置連線端點 (公網 IP, 連接埠, 內網 IP, 在線狀態)。
    /// </summary>
    public async Task<DeviceEndpointInfo?> ResolveDeviceAsync(string targetDeviceId, CancellationToken ct = default)
    {
        var result = await ResolveDeviceStatusAsync(targetDeviceId, ct).ConfigureAwait(false);
        return result.Endpoint;
    }

    /// <summary>
    /// 向 Signaling Server 查詢目標裝置公開端點與連線狀態，同時區分「伺服器不可達」與「裝置未註冊/離線」。
    /// </summary>
    public async Task<DeviceStatusQueryResult> ResolveDeviceStatusAsync(string targetDeviceId, CancellationToken ct = default)
    {
        try
        {
            using var httpReq = new HttpRequestMessage(HttpMethod.Get, $"{_serverBaseUrl}/api/devices/{targetDeviceId}");
            AttachClientVersionHeader(httpReq);
            using var resp = await _http.SendAsync(httpReq, ct).ConfigureAwait(false);
            if (await HandleUpgradeRequiredIfPresentAsync(resp, ct).ConfigureAwait(false))
            {
                return new DeviceStatusQueryResult(false, null);
            }
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return new DeviceStatusQueryResult(true, null);
            }

            if (resp.IsSuccessStatusCode)
            {
                var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
                DateTime? lastSeenUtc = null;
                if (doc.TryGetProperty("lastSeen", out var dLastSeen) && dLastSeen.TryGetDateTime(out var parsedLastSeen))
                {
                    lastSeenUtc = parsedLastSeen.Kind == DateTimeKind.Unspecified
                        ? DateTime.SpecifyKind(parsedLastSeen, DateTimeKind.Utc)
                        : parsedLastSeen.ToUniversalTime();
                }

                var info = new DeviceEndpointInfo
                {
                    DeviceId = doc.TryGetProperty("deviceId", out var dId) ? dId.GetString() ?? "" : "",
                    DeviceName = doc.TryGetProperty("deviceName", out var dName) ? dName.GetString() ?? "" : "",
                    PublicKey = doc.TryGetProperty("publicKey", out var dPub) ? dPub.GetString() ?? "" : "",
                    PublicIp = doc.TryGetProperty("publicIp", out var dIp) ? dIp.GetString() ?? "" : "",
                    TcpPort = doc.TryGetProperty("tcpPort", out var dPort) ? dPort.GetInt32() : Protocol.DefaultTcpPort,
                    IsOnline = doc.TryGetProperty("onlineStatus", out var dOn) && dOn.GetBoolean(),
                    LastSeen = lastSeenUtc
                };
                if (doc.TryGetProperty("localIps", out var dLips) && dLips.ValueKind == JsonValueKind.Array)
                {
                    foreach (var elem in dLips.EnumerateArray())
                    {
                        var s = elem.GetString();
                        if (!string.IsNullOrEmpty(s)) info.LocalIps.Add(s);
                    }
                }
                return new DeviceStatusQueryResult(true, info);
            }
            return new DeviceStatusQueryResult(false, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new DeviceStatusQueryResult(false, null);
        }
        catch (Exception ex)
        {
            Log.Warn($"向伺服器查詢裝置 {targetDeviceId} 失敗: {ex.Message}");
            return new DeviceStatusQueryResult(false, null);
        }
    }

    public DeviceIdentity Identity => _identity;

    private void CacheIncomingSessionCredentials(IncomingSessionInfo sess)
    {
        if (string.IsNullOrWhiteSpace(sess.SessionId)) return;
        if (!string.IsNullOrWhiteSpace(sess.SessionToken))
        {
            _sessionTokens[sess.SessionId] = sess.SessionToken;
        }
        if (!string.IsNullOrWhiteSpace(sess.IceAuthKey))
        {
            _sessionIceAuthKeys[sess.SessionId] = sess.IceAuthKey;
        }
        if (sess.ExpiresAt != default && sess.ExpiresAt != DateTime.MinValue)
        {
            _sessionExpiresAtUtc[sess.SessionId] = sess.ExpiresAt.Kind == DateTimeKind.Utc
                ? sess.ExpiresAt
                : sess.ExpiresAt.ToUniversalTime();
        }
    }

    internal async Task WaitForIncomingSessionActivityAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (!TryEnterActiveOp())
            throw new ObjectDisposedException(nameof(SignalingClient));
        try
        {
            if (!_wsIncomingSessions.IsEmpty) return;
            CancellationTokenSource? linkedCts = null;
            try
            {
                CancellationToken waitToken;
                try
                {
                    linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
                    waitToken = linkedCts.Token;
                }
                catch (ObjectDisposedException ex)
                {
                    throw new ObjectDisposedException(nameof(SignalingClient), ex);
                }

                await _incomingWakeSignal.WaitAsync(timeout, waitToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            }
            catch (ObjectDisposedException ex)
            {
                throw new ObjectDisposedException(nameof(SignalingClient), ex);
            }
            finally
            {
                linkedCts?.Dispose();
            }

            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        }
        finally
        {
            ExitActiveOp();
        }
    }

    /// <summary>
    /// 查詢是否有主控端發起給本機的連線請求。
    /// </summary>
    public async Task<List<IncomingSessionInfo>> GetIncomingSessionsAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var merged = new List<IncomingSessionInfo>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (_wsIncomingSessions.TryDequeue(out var pushed))
        {
            CacheIncomingSessionCredentials(pushed);
            if (!string.IsNullOrWhiteSpace(pushed.SessionId) && seenIds.Add(pushed.SessionId))
            {
                merged.Add(pushed);
            }
        }

        // If WebSocket push already delivered fresh session(s), return immediately without blocking on REST
        if (merged.Count > 0 && IsWebSocketConnected)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return merged;
        }

        try
        {
            using var resp = await SendWithAutoAuthRetryAsync(
                () => new HttpRequestMessage(HttpMethod.Get, $"{_serverBaseUrl}/api/devices/{_identity.DeviceId}/incoming-sessions"),
                sessionId: null,
                ct).ConfigureAwait(false);

            if (await HandleUpgradeRequiredIfPresentAsync(resp, ct).ConfigureAwait(false))
            {
                return merged;
            }

            if (resp.IsSuccessStatusCode)
            {
                var list = await resp.Content.ReadFromJsonAsync<List<IncomingSessionInfo>>(ct).ConfigureAwait(false);
                if (list != null)
                {
                    foreach (var s in list)
                    {
                        CacheIncomingSessionCredentials(s);
                        if (!string.IsNullOrWhiteSpace(s.SessionId) && seenIds.Add(s.SessionId))
                        {
                            merged.Add(s);
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(SignalingClient), ex);
            }
            Log.Warn($"查詢待處理連線失敗: {ex.Message}");
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return merged;
    }

    /// <summary>
    /// 發送端對端 ICE 訊號或加密中繼訊息至 Signaling Server。
    /// </summary>
    public Task<bool> PostSignalAsync(string sessionId, string toDeviceId, string data, CancellationToken ct = default) =>
        PostSignalAsync(sessionId, toDeviceId, data, "signal", ct);

    /// <summary>
    /// 發送具備完整 Session 隔離與訊息識別欄位之訊號至 Signaling Server。
    /// </summary>
    public async Task<bool> PostSignalAsync(
        string sessionId,
        string toDeviceId,
        string data,
        string messageType,
        CancellationToken ct = default,
        string? messageId = null,
        DateTime? expireAt = null)
    {
        var detailed = await PostSignalDetailedAsync(sessionId, toDeviceId, data, messageType, ct, messageId, expireAt).ConfigureAwait(false);
        return detailed.Succeeded;
    }

    internal async Task<SignalingPostResult> PostSignalDetailedAsync(
        string sessionId,
        string toDeviceId,
        string data,
        string messageType,
        CancellationToken ct = default,
        string? messageId = null,
        DateTime? expireAt = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return new SignalingPostResult(false, SignalingCallStatus.Rejected, "SessionId cannot be empty");
        }

        var now = DateTime.UtcNow;
        string resolvedMessageId = string.IsNullOrWhiteSpace(messageId) ? Guid.NewGuid().ToString("N") : messageId;
        long seq = _sessionSeqs.AddOrUpdate(sessionId, 1L, (_, prev) => prev + 1);
        DateTime resolvedExpireAt = expireAt ?? now.AddMinutes(2);

        var msg = new
        {
            sessionId,
            messageId = resolvedMessageId,
            senderDeviceId = _identity.DeviceId,
            receiverDeviceId = toDeviceId,
            fromDeviceId = _identity.DeviceId,
            toDeviceId,
            messageType = string.IsNullOrWhiteSpace(messageType) ? "signal" : messageType,
            sequenceNumber = seq,
            data,
            timestamp = new DateTimeOffset(now).ToUnixTimeSeconds(),
            createdAt = now,
            expireAt = resolvedExpireAt
        };

        try
        {
            using var resp = await SendWithAutoAuthRetryAsync(
                () => new HttpRequestMessage(HttpMethod.Post, $"{_serverBaseUrl}/api/sessions/{sessionId}/signal")
                {
                    Content = JsonContent.Create(msg)
                },
                sessionId,
                ct).ConfigureAwait(false);

            if (resp.IsSuccessStatusCode)
            {
                return new SignalingPostResult(true, SignalingCallStatus.Ok);
            }

            string errBody = "";
            try { errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false); } catch { }
            if ((int)resp.StatusCode == 426)
            {
                var notice = ParseUpgradeRequiredNotice(resp, errBody);
                return new SignalingPostResult(false, SignalingCallStatus.UpgradeRequired, notice.Message);
            }
            var status = ClassifyHttpFailureStatus(resp.StatusCode, errBody);
            string detail = status == SignalingCallStatus.SessionExpired
                ? FormatSessionEndDetail(sessionId, string.IsNullOrWhiteSpace(errBody) ? $"HTTP {(int)resp.StatusCode}" : errBody, resp)
                : errBody;
            Log.Warn($"發送訊號遭拒或失敗 (Session={sessionId}, Status={(int)resp.StatusCode}, Classified={status}): {detail}");
            return new SignalingPostResult(false, status, detail);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn($"發送訊號失敗 (Session={sessionId}, MessageId={resolvedMessageId}, Seq={seq}): {ex.Message}");
            return new SignalingPostResult(false, SignalingCallStatus.TimedOutOrTransportError, ex.Message);
        }
    }

    /// <summary>
    /// 獲取指定工作階段中尚未 ACK 且未過期之訊號訊息。
    /// </summary>
    public async Task<List<SignalingMessageInfo>> GetSignalsAsync(string sessionId, CancellationToken ct = default)
    {
        var detailed = await GetSignalsDetailedAsync(sessionId, ct).ConfigureAwait(false);
        return detailed.Messages;
    }

    internal async Task<SignalingPollResult> GetSignalsDetailedAsync(string sessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return new SignalingPollResult(new(), SignalingCallStatus.Rejected, "SessionId cannot be empty");
        }

        if (_wsSignalQueues.TryGetValue(sessionId, out var wsQueue) && !wsQueue.IsEmpty)
        {
            var pushed = new List<SignalingMessageInfo>();
            while (wsQueue.TryDequeue(out var m))
            {
                pushed.Add(m);
            }
            if (pushed.Count > 0)
            {
                return new SignalingPollResult(pushed, SignalingCallStatus.Ok);
            }
        }

        if (_wsEndedSessions.TryGetValue(sessionId, out var wsEnd))
        {
            string wsDetail = string.IsNullOrWhiteSpace(wsEnd.Message)
                ? $"WebSocket received session-ended ({wsEnd.Reason})"
                : $"WebSocket received session-ended ({wsEnd.Reason}) | Message={wsEnd.Message}";
            return new SignalingPollResult(
                new(),
                SignalingCallStatus.SessionExpired,
                wsDetail);
        }

        try
        {
            using var resp = await SendWithAutoAuthRetryAsync(
                () => new HttpRequestMessage(HttpMethod.Get, $"{_serverBaseUrl}/api/sessions/{sessionId}/signal?deviceId={_identity.DeviceId}"),
                sessionId,
                ct).ConfigureAwait(false);

            if (resp.Headers.Date.HasValue)
            {
                _estimatedServerClockOffset = resp.Headers.Date.Value.UtcDateTime - DateTime.UtcNow;
            }
            if (resp.Headers.TryGetValues("X-Session-Active", out var activeVals))
            {
                string? activeVal = activeVals.FirstOrDefault();
                if (string.Equals(activeVal, "false", StringComparison.OrdinalIgnoreCase))
                {
                    return new SignalingPollResult(
                        new(),
                        SignalingCallStatus.SessionExpired,
                        FormatSessionEndDetail(sessionId, "Server marked X-Session-Active=false", resp));
                }
            }
            if (resp.IsSuccessStatusCode)
            {
                var list = await resp.Content.ReadFromJsonAsync<List<SignalingMessageInfo>>(ct).ConfigureAwait(false);
                return new SignalingPollResult(list ?? new(), SignalingCallStatus.Ok);
            }

            string errBody = "";
            try { errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false); } catch { }
            if ((int)resp.StatusCode == 426)
            {
                var notice = ParseUpgradeRequiredNotice(resp, errBody);
                return new SignalingPollResult(new(), SignalingCallStatus.UpgradeRequired, notice.Message);
            }
            var pollStatus = ClassifyHttpFailureStatus(resp.StatusCode, errBody);
            string pollDetail = pollStatus == SignalingCallStatus.SessionExpired
                ? FormatSessionEndDetail(sessionId, string.IsNullOrWhiteSpace(errBody) ? $"HTTP {(int)resp.StatusCode}" : errBody, resp)
                : errBody;
            return new SignalingPollResult(new(), pollStatus, pollDetail);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn($"接收訊號失敗 (Session={sessionId}): {ex.Message}");
            return new SignalingPollResult(new(), SignalingCallStatus.TimedOutOrTransportError, ex.Message);
        }
    }

    /// <summary>
    /// 向 Signaling Server 回報已完成驗證並處理之訊息 ACK，避免讀取後尚未處理即遺失。
    /// </summary>
    public async Task<bool> AckSignalsAsync(string sessionId, IEnumerable<string> messageIds, CancellationToken ct = default)
    {
        var detailed = await AckSignalsDetailedAsync(sessionId, messageIds, ct).ConfigureAwait(false);
        return detailed.Succeeded;
    }

    internal async Task<SignalingAckResult> AckSignalsDetailedAsync(string sessionId, IEnumerable<string> messageIds, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return new SignalingAckResult(false, SignalingCallStatus.Rejected, "SessionId cannot be empty");
        }

        var ids = messageIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (ids.Count == 0)
            return new SignalingAckResult(true, SignalingCallStatus.Ok);

        var payload = new
        {
            deviceId = _identity.DeviceId,
            messageIds = ids
        };

        try
        {
            using var resp = await SendWithAutoAuthRetryAsync(
                () => new HttpRequestMessage(HttpMethod.Post, $"{_serverBaseUrl}/api/sessions/{sessionId}/signal/ack")
                {
                    Content = JsonContent.Create(payload)
                },
                sessionId,
                ct).ConfigureAwait(false);

            if (resp.IsSuccessStatusCode)
            {
                return new SignalingAckResult(true, SignalingCallStatus.Ok);
            }

            string errBody = "";
            try { errBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false); } catch { }
            if ((int)resp.StatusCode == 426)
            {
                var notice = ParseUpgradeRequiredNotice(resp, errBody);
                return new SignalingAckResult(false, SignalingCallStatus.UpgradeRequired, notice.Message);
            }
            var ackStatus = ClassifyHttpFailureStatus(resp.StatusCode, errBody);
            string ackDetail = ackStatus == SignalingCallStatus.SessionExpired
                ? FormatSessionEndDetail(sessionId, string.IsNullOrWhiteSpace(errBody) ? $"HTTP {(int)resp.StatusCode}" : errBody, resp)
                : errBody;
            return new SignalingAckResult(false, ackStatus, ackDetail);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warn($"回報訊號 ACK 失敗 (Session={sessionId}, Count={ids.Count}): {ex.Message}");
            return new SignalingAckResult(false, SignalingCallStatus.TimedOutOrTransportError, ex.Message);
        }
    }

    internal static bool IsServerPolicyDisconnectReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return false;
        return reason.Contains("PolicyLimitReached", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("PolicyTerminated", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("QuotaExceeded", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("SubscriptionExpired", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("ForceDisconnect", StringComparison.OrdinalIgnoreCase);
    }

    internal string? TryGetPolicyDisconnectMessage(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        if (_wsEndedSessions.TryGetValue(sessionId, out var info) &&
            IsServerPolicyDisconnectReason(info.Reason))
        {
            return string.IsNullOrWhiteSpace(info.Message)
                ? "已達伺服器設定之單次連線時間上限，連線已自動結束"
                : info.Message;
        }
        return null;
    }

    internal static string? TryExtractPolicyMessageFromDetail(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return null;
        int idx = detail.IndexOf("| Message=", StringComparison.Ordinal);
        if (idx >= 0)
        {
            string msg = detail[(idx + "| Message=".Length)..].Trim();
            if (!string.IsNullOrWhiteSpace(msg))
                return msg;
        }
        if (IsServerPolicyDisconnectReason(detail))
            return "已達伺服器設定之單次連線時間上限，連線已自動結束";
        return null;
    }

    private string FormatSessionEndDetail(string sessionId, string baseDetail, HttpResponseMessage? resp = null)
    {
        if (resp != null && resp.Headers.TryGetValues("X-Session-End-Reason", out var reasonVals))
        {
            string? hdrReason = reasonVals.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(hdrReason))
            {
                string trimmedReason = hdrReason.Trim();
                string? hdrMessage = null;
                if (resp.Headers.TryGetValues("X-Session-End-Message", out var msgVals))
                {
                    string? rawMsg = msgVals.FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(rawMsg))
                    {
                        try { hdrMessage = Uri.UnescapeDataString(rawMsg.Trim()); }
                        catch { hdrMessage = rawMsg.Trim(); }
                    }
                }
                if (IsServerPolicyDisconnectReason(trimmedReason))
                {
                    _wsEndedSessions[sessionId] = (trimmedReason, hdrMessage);
                }
                return string.IsNullOrWhiteSpace(hdrMessage)
                    ? $"{baseDetail} ({trimmedReason})"
                    : $"{baseDetail} ({trimmedReason}) | Message={hdrMessage}";
            }
        }
        if (_wsEndedSessions.TryGetValue(sessionId, out var wsEnd) && !string.IsNullOrWhiteSpace(wsEnd.Reason))
        {
            return string.IsNullOrWhiteSpace(wsEnd.Message)
                ? $"{baseDetail} ({wsEnd.Reason})"
                : $"{baseDetail} ({wsEnd.Reason}) | Message={wsEnd.Message}";
        }
        if (_sessionExpiresAtUtc.TryGetValue(sessionId, out var expUtc) &&
            (DateTime.UtcNow + _estimatedServerClockOffset) >= expUtc.AddSeconds(-30))
        {
            return $"{baseDetail} (TTL Expired)";
        }
        return baseDetail;
    }

    internal void ProcessWsFrameForTest(string json) => HandleWsFrame(json);

    private static SignalingCallStatus ClassifyHttpFailureStatus(HttpStatusCode code, string? body)
    {
        if ((int)code == 426)
            return SignalingCallStatus.UpgradeRequired;

        if (code == HttpStatusCode.NotFound || code == HttpStatusCode.Gone)
            return SignalingCallStatus.SessionExpired;

        if (!string.IsNullOrWhiteSpace(body) &&
            (body.Contains("Session 不存在", StringComparison.OrdinalIgnoreCase) ||
             body.Contains("已結束", StringComparison.OrdinalIgnoreCase) ||
             body.Contains("expired", StringComparison.OrdinalIgnoreCase) ||
             body.Contains("closed", StringComparison.OrdinalIgnoreCase) ||
             body.Contains("工作階段不存在", StringComparison.OrdinalIgnoreCase)))
        {
            return SignalingCallStatus.SessionExpired;
        }

        if (code == HttpStatusCode.RequestTimeout ||
            code == HttpStatusCode.BadGateway ||
            code == HttpStatusCode.ServiceUnavailable ||
            code == HttpStatusCode.GatewayTimeout ||
            (int)code >= 500)
        {
            return SignalingCallStatus.TimedOutOrTransportError;
        }

        return SignalingCallStatus.Rejected;
    }

    public void StartWebSocketLoop()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.CompareExchange(ref _wsStarted, 1, 0) != 0) return;

        CancellationToken ct;
        try
        {
            ct = _cts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _wsTask = Task.Run(() => WebSocketLoopAsync(ct));
    }

    private Uri BuildWebSocketUri()
    {
        var baseUri = new Uri(_serverBaseUrl.TrimEnd('/') + "/");
        var ub = new UriBuilder(baseUri)
        {
            Scheme = baseUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws",
            Path = baseUri.AbsolutePath.TrimEnd('/') + "/ws/signaling"
        };
        return ub.Uri;
    }

    private async Task WebSocketLoopAsync(CancellationToken ct)
    {
        var backoffMs = new[] { 1000, 2000, 5000, 15000, 30000 };
        int attempt = 0;

        while (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            if (LastUpgradeNotice?.IsMandatory == true)
            {
                break;
            }

            try
            {
                var wsUri = BuildWebSocketUri();
                using var ws = new ClientWebSocket();
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
                ws.Options.SetRequestHeader("X-Client-Version", CurrentClientVersion);

                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(10));

                await ws.ConnectAsync(wsUri, _http, connectCts.Token).ConfigureAwait(false);

                // 1. Receive auth-challenge
                string? challengeRaw = await ReceiveWsTextAsync(ws, connectCts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(challengeRaw))
                    throw new IOException("WebSocket closed before auth-challenge");

                using var chDoc = JsonDocument.Parse(challengeRaw);
                string challenge = chDoc.RootElement.TryGetProperty("challenge", out var chProp)
                    ? chProp.GetString() ?? ""
                    : "";
                if (string.IsNullOrWhiteSpace(challenge))
                    throw new InvalidDataException("Missing WebSocket auth challenge");

                // 2. Sign WS_AUTH:{deviceId}:{challenge}:{timestamp} and send auth
                long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                string payloadToSign = $"WS_AUTH:{_identity.DeviceId}:{challenge}:{ts}";
                string sig = Convert.ToBase64String(_identity.SignData(Encoding.UTF8.GetBytes(payloadToSign)));
                string authMsg = JsonSerializer.Serialize(new
                {
                    type = "auth",
                    deviceId = _identity.DeviceId,
                    timestamp = ts,
                    signature = sig
                }, WebJsonOptions);
                await SendWsTextAsync(ws, authMsg, connectCts.Token).ConfigureAwait(false);

                // 3. Receive auth-ok
                string? okRaw = await ReceiveWsTextAsync(ws, connectCts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(okRaw))
                    throw new IOException("WebSocket closed before auth-ok");

                using var okDoc = JsonDocument.Parse(okRaw);
                string okType = okDoc.RootElement.TryGetProperty("type", out var tProp) ? tProp.GetString() ?? "" : "";
                if (!string.Equals(okType, "auth-ok", StringComparison.OrdinalIgnoreCase))
                {
                    string err = okDoc.RootElement.TryGetProperty("error", out var eProp) ? eProp.GetString() ?? "auth failed" : "auth failed";
                    throw new UnauthorizedAccessException(err);
                }

                Volatile.Write(ref _wsConnected, 1);
                attempt = 0;

                // 4. Receive + keepalive loop
                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var pingTask = RunWsKeepaliveAsync(ws, connCts.Token);
                try
                {
                    while (!connCts.IsCancellationRequested && ws.State == WebSocketState.Open)
                    {
                        string? frame = await ReceiveWsTextAsync(ws, connCts.Token).ConfigureAwait(false);
                        if (frame == null) break;
                        HandleWsFrame(frame);
                    }
                }
                finally
                {
                    Volatile.Write(ref _wsConnected, 0);
                    connCts.Cancel();
                    try { await pingTask.ConfigureAwait(false); } catch { }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _wsConnected, 0);
                Log.Warn($"[SignalingWS] 推播通道中斷或降級 REST ({ex.Message})");
            }

            if (ct.IsCancellationRequested) break;
            int delay = backoffMs[Math.Min(attempt, backoffMs.Length - 1)];
            attempt++;
            try { await Task.Delay(delay, ct).ConfigureAwait(false); } catch { break; }
        }
    }

    private void HandleWsFrame(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var tProp) ? tProp.GetString() ?? "" : "";

            if (string.Equals(type, "incoming-session", StringComparison.OrdinalIgnoreCase) &&
                root.TryGetProperty("session", out var sessProp))
            {
                var sess = JsonSerializer.Deserialize<IncomingSessionInfo>(sessProp.GetRawText(), WebJsonOptions);
                if (sess != null && !string.IsNullOrWhiteSpace(sess.SessionId))
                {
                    CacheIncomingSessionCredentials(sess);
                    _wsIncomingSessions.Enqueue(sess);
                    try { _incomingWakeSignal.Release(); } catch { }
                    IncomingSessionReceived?.Invoke(sess);
                }
            }
            else if (string.Equals(type, "signal", StringComparison.OrdinalIgnoreCase) &&
                     root.TryGetProperty("signal", out var sigProp))
            {
                var msg = JsonSerializer.Deserialize<SignalingMessageInfo>(sigProp.GetRawText(), WebJsonOptions);
                if (msg != null && !string.IsNullOrWhiteSpace(msg.SessionId))
                {
                    var q = _wsSignalQueues.GetOrAdd(msg.SessionId, _ => new ConcurrentQueue<SignalingMessageInfo>());
                    q.Enqueue(msg);
                    SignalReceived?.Invoke(msg);
                }
            }
            else if (string.Equals(type, "session-ended", StringComparison.OrdinalIgnoreCase))
            {
                string sid = root.TryGetProperty("sessionId", out var sProp) ? sProp.GetString() ?? "" : "";
                string reason = root.TryGetProperty("reason", out var rProp) ? rProp.GetString() ?? "Closed" : "Closed";
                string? endMessage = root.TryGetProperty("message", out var mProp) ? mProp.GetString() : null;
                if (!string.IsNullOrWhiteSpace(sid))
                {
                    _wsEndedSessions[sid] = (
                        string.IsNullOrWhiteSpace(reason) ? "Closed" : reason.Trim(),
                        string.IsNullOrWhiteSpace(endMessage) ? null : endMessage.Trim());
                    SessionEndedReceived?.Invoke(sid, reason);
                }
            }
        }
        catch { }
    }

    private static async Task RunWsKeepaliveAsync(ClientWebSocket ws, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                await Task.Delay(TimeSpan.FromSeconds(25), ct).ConfigureAwait(false);
                if (ws.State != WebSocketState.Open) break;
                string ping = JsonSerializer.Serialize(new { type = "ping", ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }, WebJsonOptions);
                await SendWsTextAsync(ws, ping, ct).ConfigureAwait(false);
            }
        }
        catch { }
    }

    private static Task SendWsTextAsync(ClientWebSocket ws, string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    private static async Task<string?> ReceiveWsTextAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        while (!ct.IsCancellationRequested)
        {
            var res = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (res.MessageType == WebSocketMessageType.Close) return null;
            if (res.Count > 0) ms.Write(buffer, 0, res.Count);
            if (res.EndOfMessage)
            {
                return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            }
        }
        return null;
    }

    /// <summary>
    /// 啟動背景定期心跳迴路（每 30 秒發送一次），並啟動 WebSocket 推播通道（含自動降級 REST）。
    /// </summary>
    public void StartHeartbeatLoop(TimeSpan? interval = null)
    {
        StartWebSocketLoop();
        if (_heartbeatTask != null) return;
        if (Volatile.Read(ref _disposed) != 0) return;

        CancellationToken ct;
        try
        {
            ct = _cts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        var step = interval ?? TimeSpan.FromSeconds(30);

        _heartbeatTask = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                try
                {
                    await SendHeartbeatAsync(ct).ConfigureAwait(false);
                    await Task.Delay(step, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (Exception ex)
                {
                    Log.Warn($"心跳發送失敗: {ex.Message}");
                    try { await Task.Delay(step, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        try { _incomingWakeSignal.Release(); } catch { }
        try { _http.CancelPendingRequests(); } catch { }

        var bgTasks = new List<Task>(2);
        if (_wsTask != null) bgTasks.Add(_wsTask);
        if (_heartbeatTask != null) bgTasks.Add(_heartbeatTask);
        if (bgTasks.Count > 0)
        {
            foreach (var t in bgTasks)
            {
                if (!t.IsCompleted)
                {
                    t.ContinueWith(static x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                }
            }
            try { Task.WaitAll(bgTasks.ToArray(), 300); } catch { }
        }

        if (Volatile.Read(ref _activeOps) > 0)
        {
            var sw = new SpinWait();
            long deadlineTicks = Environment.TickCount64 + 500;
            while (Volatile.Read(ref _activeOps) > 0 && Environment.TickCount64 < deadlineTicks)
            {
                if (sw.NextSpinWillYield)
                    Thread.Sleep(1);
                else
                    sw.SpinOnce();
            }
        }

        if (Volatile.Read(ref _activeOps) == 0)
        {
            try { _cts.Dispose(); } catch { }
            try { _authLock.Dispose(); } catch { }
            try { _incomingWakeSignal.Dispose(); } catch { }
            try { _http.Dispose(); } catch { }
        }
        else
        {
            try { _http.Dispose(); } catch { }
        }
    }
}
