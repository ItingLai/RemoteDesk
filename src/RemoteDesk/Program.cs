using RemoteDesk.Common;
using RemoteDesk.Host;
using RemoteDesk.Native;
using RemoteDesk.Net;
using RemoteDesk.Viewer;

namespace RemoteDesk;

internal static class Program
{
    private sealed class HeadlessHostUi : IHostUi
    {
        public Task<bool> ConfirmAccessAsync(string viewerName, string viewerId, string address, string code, CancellationToken ct) =>
            Task.FromResult(false);

        public Task<AccessConfirmationResult> ConfirmAccessExtendedAsync(
            string viewerName,
            string viewerId,
            string address,
            string code,
            string fingerprint,
            bool keyMismatch,
            CancellationToken ct) =>
            Task.FromResult(new AccessConfirmationResult(false, false));

        public void SessionStarted(HostSession session) =>
            Log.Info($"[Headless] 遠端工作階段已啟動: {session.ViewerName} ({session.ViewerId})");

        public void SessionEnded(HostSession session) =>
            Log.Info($"[Headless] 遠端工作階段已結束: {session.ViewerName} ({session.ViewerId})");

        public void SetClipboardText(string text)
        {
            // Headless 背景模式沒有 WinForms STA 訊息迴圈，略過剪貼簿寫入避免 COM 例外
        }
    }

    private const string HelpText =
        "RemoteDesk 遠端桌面\n\n" +
        "用法：\n" +
        "  RemoteDesk.exe                                  啟動圖形介面主程式\n" +
        "  RemoteDesk.exe --connect <ID/IP>                 直接連線至指定遠端主機\n" +
        "  RemoteDesk.exe --profile <名稱> --port <連接埠>   多開獨立實例 (單機測試必備)\n" +
        "  RemoteDesk.exe --headless                        無介面背景服務模式\n";

    [STAThread]
    private static int Main(string[] args)
    {
        // 設定應用程式專屬 AppUserModelID 與捷徑圖標關聯
        try
        {
            AppBranding.EnsureShortcutAndIdentity();
        }
        catch { }

        string? profile = null;
        int? customPort = null;
        bool isHelp = false;
        bool isHeadless = false;
        string? connectTarget = null;

        if (args.Length > 0)
        {
            if (args.Contains("--help") || args.Contains("-h"))
            {
                isHelp = true;
            }

            if (isHelp)
            {
                Console.WriteLine(HelpText);
                return 0;
            }

            int profileIdx = Array.IndexOf(args, "--profile");
            if (profileIdx >= 0)
            {
                if (profileIdx + 1 >= args.Length || string.IsNullOrWhiteSpace(args[profileIdx + 1]))
                {
                    Console.Error.WriteLine("參數錯誤：--profile 需要指定設定檔名稱。");
                    return 1;
                }
                profile = args[profileIdx + 1];
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RemoteDesk", "Profiles", profile);
                AppConfig.OverrideDataDirectory(dir);
            }

            int portIdx = Array.IndexOf(args, "--port");
            if (portIdx >= 0)
            {
                if (portIdx + 1 >= args.Length ||
                    !int.TryParse(args[portIdx + 1], out int parsedPort) ||
                    parsedPort < 0 ||
                    parsedPort > 65535)
                {
                    string err = "參數錯誤：--port 必須為 0 到 65535 之間的整數。";
                    Log.Error(err);
                    Console.Error.WriteLine(err);
                    return 1;
                }
                customPort = parsedPort;
            }

            isHeadless = args.Contains("--headless");

            int connectIdx = Array.IndexOf(args, "--connect");
            if (connectIdx >= 0)
            {
                if (connectIdx + 1 >= args.Length || string.IsNullOrWhiteSpace(args[connectIdx + 1]))
                {
                    string err = "參數錯誤：--connect 需要指定目標裝置 ID 或內網 IP。";
                    Log.Error(err);
                    Console.Error.WriteLine(err);
                    return 1;
                }
                connectTarget = args[connectIdx + 1];
            }
        }

        if (connectTarget != null)
        {
            return RunConnectCli(connectTarget);
        }

        // 先載入既有 HostConfig 以取得穩定的 DeviceId，再進行單一主程式實例鎖定
        var initialHostCfg = HostConfig.Load();
        if (customPort.HasValue)
        {
            initialHostCfg.TcpPort = customPort.Value;
        }
        if (!string.IsNullOrEmpty(profile))
        {
            initialHostCfg.DeviceName = $"{Environment.MachineName} [{profile}]";
        }
        if (customPort.HasValue || !string.IsNullOrEmpty(profile))
        {
            initialHostCfg.TrySave();
        }

        using var singleInstance = SingleInstanceGuard.TryAcquire(profile, initialHostCfg.DeviceId);
        if (singleInstance == null)
        {
            Log.Info($"[Startup] 偵測到相同 Profile/DeviceId 主程式實例已在執行，略過重複啟動 (Profile={profile ?? "default"}, DeviceId={initialHostCfg.DeviceId})。");
            if (isHeadless)
            {
                Console.Error.WriteLine($"RemoteDesk 已在執行中（裝置 ID：{AppConfig.FormatId(initialHostCfg.DeviceId)}）。");
                return 1;
            }

            ApplicationConfiguration.Initialize();
            bool activated = SingleInstanceGuard.NotifyExistingInstance(profile, initialHostCfg.DeviceId);
            if (!activated)
            {
                MessageBox.Show(
                    $"RemoteDesk 已在執行中（裝置 ID：{AppConfig.FormatId(initialHostCfg.DeviceId)}）。\n為避免重複註冊與工作階段競爭，同一裝置 ID 僅允許一個主程式實例。",
                    "RemoteDesk 已在執行",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            return 0;
        }

        string appVersion = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "2.2.0";
        Log.Info($"[Startup] 已取得單一主程式實例鎖 (Version={appVersion}, Headless={isHeadless}, Profile={profile ?? "default"}, DeviceId={initialHostCfg.DeviceId}, Mutex={singleInstance.MutexName})。");

        if (isHeadless)
        {
            return RunHeadlessHost(initialHostCfg);
        }

        ApplicationConfiguration.Initialize();

        // 預設啟動完整圖形主介面 (包含被控服務與控制端功能)
        using var mainForm = new MainForm();
        RegisteredWaitHandle? waitHandle = ThreadPool.RegisterWaitForSingleObject(
            singleInstance.ActivationEvent,
            static (state, timedOut) =>
            {
                if (timedOut || state is not Form form || form.IsDisposed) return;
                try
                {
                    if (!form.IsHandleCreated) return;
                    form.BeginInvoke(() =>
                    {
                        if (form.IsDisposed) return;
                        if (form.WindowState == FormWindowState.Minimized)
                        {
                            form.WindowState = FormWindowState.Normal;
                        }
                        form.Show();
                        form.Activate();
                        form.BringToFront();
                        Win32.SetForegroundWindow(form.Handle);
                    });
                }
                catch { }
            },
            mainForm,
            Timeout.Infinite,
            executeOnlyOnce: false);

        try
        {
            Application.Run(mainForm);
        }
        finally
        {
            waitHandle?.Unregister(null);
        }

        return 0;
    }

    private static int RunConnectCli(string target)
    {
        var viewerCfg = ViewerConfig.Load();
        var hostCfgForViewer = HostConfig.Load();
        using var identity = DeviceIdentity.LoadOrCreate(
            AppConfig.IdentityDirectory,
            hostCfgForViewer.DeviceId,
            hostCfgForViewer.DeviceName);

        using var discovery = new LanDiscovery(identity.DeviceId);
        discovery.Start();

        SignalingClient? signalingClient = null;
        if (!string.IsNullOrWhiteSpace(hostCfgForViewer.SignalingServerUrl))
        {
            signalingClient = new SignalingClient(hostCfgForViewer.SignalingServerUrl, identity)
            {
                TcpPort = hostCfgForViewer.TcpPort
            };
            try
            {
                using var regCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                bool regOk = signalingClient.RegisterAsync(regCts.Token).GetAwaiter().GetResult();
                if (!regOk)
                {
                    Log.Warn($"[--connect] 註冊至 Signaling Server 失敗，將視目標類型嘗試區網或連線流程。");
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"[--connect] 註冊 Signaling Server 發生例外: {ex.Message}");
            }
        }

        try
        {
            using var session = new ViewerSession(
                target,
                viewerCfg,
                discovery,
                selfDeviceId: identity.DeviceId,
                identity: identity,
                signalingClient: signalingClient);

            string? pwd = viewerCfg.GetSavedPassword(target);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            session.ConnectAsync(pwd, cts.Token).GetAwaiter().GetResult();
            if (session.ClearedStaleSavedPassword)
            {
                viewerCfg.Save();
            }

            ApplicationConfiguration.Initialize();
            Application.Run(new ViewerForm(session));
            return 0;
        }
        catch (Exception ex)
        {
            string msg = $"無法連線至 {target}：{ex.Message}";
            Log.Error(msg, ex);
            Console.Error.WriteLine(msg);
            return 1;
        }
        finally
        {
            signalingClient?.Dispose();
        }
    }

    private static int RunHeadlessHost(HostConfig hostCfg)
    {
        using var identity = DeviceIdentity.LoadOrCreate(
            AppConfig.IdentityDirectory,
            hostCfg.DeviceId,
            hostCfg.DeviceName);
        using var discovery = new LanDiscovery(identity.DeviceId);
        var trustStore = new TrustStore();
        using var hostServer = new HostServer(hostCfg, discovery, new HeadlessHostUi(), trustStore, identity);

        discovery.Start();
        hostServer.Start();

        SignalingClient? signalingClient = null;
        if (!string.IsNullOrWhiteSpace(hostCfg.SignalingServerUrl))
        {
            signalingClient = new SignalingClient(hostCfg.SignalingServerUrl, identity)
            {
                TcpPort = hostServer.BoundPort > 0 ? hostServer.BoundPort : hostCfg.TcpPort
            };
            _ = Task.Run(async () =>
            {
                try
                {
                    bool registered = await signalingClient.RegisterAsync().ConfigureAwait(false);
                    if (!registered)
                    {
                        await Task.Delay(1500).ConfigureAwait(false);
                        await signalingClient.RegisterAsync().ConfigureAwait(false);
                    }
                    signalingClient.StartHeartbeatLoop();
                    hostServer.SetSignalingClient(signalingClient);
                }
                catch (Exception ex)
                {
                    Log.Warn($"[Headless] 無法註冊至 Signaling Server: {ex.Message}");
                }
            });
        }

        using var stopEvent = new ManualResetEventSlim(false);
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            stopEvent.Set();
        };
        EventHandler processExitHandler = (_, _) => stopEvent.Set();

        Console.CancelKeyPress += cancelHandler;
        AppDomain.CurrentDomain.ProcessExit += processExitHandler;
        try
        {
            Log.Info($"[Headless] 背景服務已就緒 (DeviceId={identity.DeviceId}, Port={(hostServer.BoundPort > 0 ? hostServer.BoundPort : hostCfg.TcpPort)})");
            stopEvent.Wait();
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            AppDomain.CurrentDomain.ProcessExit -= processExitHandler;
            hostServer.SetSignalingClient(null);
            signalingClient?.Dispose();
        }

        return 0;
    }
}
