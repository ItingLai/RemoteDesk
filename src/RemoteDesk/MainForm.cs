using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using RemoteDesk.Common;
using RemoteDesk.Controls;
using RemoteDesk.Host;
using RemoteDesk.Native;
using RemoteDesk.Net;
using RemoteDesk.Viewer;

namespace RemoteDesk;

/// <summary>
/// RemoteDesk 現代化遠端桌面主介面 (依據規格第 1-5 節)：
/// 
/// ┌──────────────────────────────────────────────────────────────┐
/// │ Logo / RemoteDesk                       History   ⚙ Settings │
/// ├──────────────────────────────────────────────────────────────┤
/// │ Remote Address                                              │
/// │ ┌────────────────────────────────────────────────────────┐ │
/// │ │ Enter Remote Device ID or Alias                     ↵  │ │
/// │ └────────────────────────────────────────────────────────┘ │
/// │                                                              │
/// │ This Device                                                 │
/// │ ┌────────────────────────────────────────────────────────┐ │
/// │ │                   Your Device ID                       │ │
/// │ │                    123 456 789                         │ │
/// │ │                    [ Copy ID ]                         │ │
/// │ │                  ● Ready (21119)                       │ │
/// │ └────────────────────────────────────────────────────────┘ │
/// │                                                              │
/// │ [ Recent Sessions (3) ]   [ Favorites (1) ]                  │
/// │ ─────────────────────────────────────────────────────────── │
/// │  ┌──────────────┐  ┌──────────────┐  ┌──────────────┐       │
/// │  │  Thumbnail   │  │  Thumbnail   │  │  Thumbnail   │       │
/// │  │ 123 456 789  │  │ 987 654 321  │  │ 456 789 123  │       │
/// │  └──────────────┘  └──────────────┘  └──────────────┘       │
/// ├──────────────────────────────────────────────────────────────┤
/// │ ● Server Status: Online                 Version: 2.0.0      │
/// └──────────────────────────────────────────────────────────────┘
/// </summary>
internal sealed class MainForm : Form, IHostUi
{
    private readonly HostConfig _hostConfig;
    private readonly ViewerConfig _viewerConfig;
    private readonly LanDiscovery _discovery;
    private readonly HostServer _server;
    private SignalingClient? _signalingClient;
    private readonly object _updateNoticeLock = new();
    private SignalingUpdateNotice? _pendingUpdateNotice;
    private string _lastNotifiedUpdateKey = "";
    private bool _updateDialogOpen;

    // ---------------- 1. 頂部區域 (AppHeader / Custom Window Chrome - 規格 4.3) ----------------
    private Panel _pnlHeader = null!;
    private Label _lblLogo = null!;
    private Label _lblHomeStatusBadge = null!;
    private FlowLayoutPanel _pnlHeaderTabs = null!;
    private Button _btnHeaderSettings = null!;

    // Custom Window Chrome 控制按鈕 (最小化、最大化/還原、關閉)
    private Button _btnWinMinimize = null!;
    private Button _btnWinMaximize = null!;
    private Button _btnWinClose = null!;

    // ---------------- 遠端工作階段次行操作工具列 (規格：螢幕與設定等搬到下一行靠右擺放) ----------------
    private Panel _pnlSessionToolbar = null!;
    private Label _lblSessionToolbarInfo = null!;

    // 被控端連入警示橫幅
    private Panel _pnlIncomingBanner = null!;
    private Label _lblIncomingBannerText = null!;
    private Button _btnDisconnectIncoming = null!;

    // 連線中與連線訊息自訂跳出式深色對話框（統一採用置中自訂視窗，不佔用頂部橫幅）
    private ConnectingDialog? _connectingDialog;
    private DarkNoticeDialog? _noticeDialog;
    private CancellationTokenSource? _connectingCts;
    private Action? _connectingCancelAction;
    private SessionTabItem? _reconnectingTabItem;
    private bool _isConnecting;

    internal ConnectingDialog? ConnectingDialogForTest => _connectingDialog;
    internal DarkNoticeDialog? NoticeDialogForTest => _noticeDialog;
    internal string? LastStatusNoticeForTest { get; private set; }
    internal bool IsStatusNoticeVisibleForTest => _noticeDialog != null && !_noticeDialog.IsDisposed && _noticeDialog.Visible;

    // ---------------- 2. 主體內容視圖容器 ----------------
    private Panel _pnlBodyContainer = null!;
    private Panel _pnlHomeView = null!;
    private Panel _pnlSessionView = null!;

    // ---------------- 3. 首頁 Home 元件 (規格 4.1 - 4.6) ----------------
    // 3A. Remote Address (位於本機 ID 上方，規格 4.1 & 4.4)
    private RemoteAddressInput _inputRemoteAddress = null!;

    // 3B. This Device (本機 ID 獨立呈現，規格 4.5)
    private RoundedCardPanel _pnlThisDevice = null!;
    private Label _lblMyId = null!;
    private Button _btnCopyId = null!;
    private Label _lblMyStatus = null!;

    // 3C. Recent Sessions / Favorites 頁籤與縮圖網格 (規格 4.6)
    private DeviceTabsControl _tabsDevices = null!;
    private FlowLayoutPanel _pnlDevicesGrid = null!;
    private Label _lblDevicesEmpty = null!;

    // ---------------- 4. 遠端工作階段 Remote Session 操作元件 (集成於頂部列，最大化桌面視野) ----------------
    private Label _lblSessionTitle = null!;
    private Label _lblSessionStatusBadge = null!;
    private Panel _sepSession1 = null!;
    private FlowLayoutPanel _pnlMonitors = null!;
    private Button _btnImeMode = null!;
    private Button _btnSpecialKeys = null!;
    private Button _btnClipboardSync = null!;
    private Button _btnAudioToggle = null!;
    private AudioControlPopup? _audioPopup;
    private long _audioPopupClosedAtMs;
    private Button _btnFullscreen = null!;
    private Button _btnSessionSettings = null!;
    private Button _btnSessionDisconnect = null!;

    private Panel _pnlSessionCanvasContainer = null!;
    private readonly ToolTip _sessionToolTip = new()
    {
        InitialDelay = 150,
        ReshowDelay = 100,
        AutoPopDelay = 8000,
        ShowAlways = true
    };

    // ---------------- 工作階段管理 ----------------
    private sealed class SessionTabItem
    {
        public string Key { get; set; } = "";
        public string Title { get; set; } = "";
        public ViewerSession Session { get; set; } = null!;
        public DesktopCanvas Canvas { get; set; } = null!;
        public ImeSyncClient ImeClient { get; set; } = null!;
        public Button TabButton { get; set; } = null!;
        public int FrameCount { get; set; }
        public long LastFpsTime { get; set; }
        public int Fps { get; set; }
        public bool ThumbnailSaved { get; set; }
        public string SelectedMonitor { get; set; } = "";
        public List<MonitorInfo> Monitors { get; set; } = new();
    }

    /// <summary>
    /// 視窗邊緣命中穿透濾鏡：將滑鼠位於視窗外圍 8px 感應區的 WM_NCHITTEST 訊息轉發至母視窗 MainForm，
    /// 解決子控制項 (Panel) 阻擋非客戶區游標偵測，達成全視窗 8 方向自由拖曳縮放。
    /// </summary>
    private sealed class BorderHitTestFilter : NativeWindow
    {
        private readonly MainForm _form;

        public BorderHitTestFilter(Control control, MainForm form)
        {
            _form = form;
            if (control.IsHandleCreated) AssignHandle(control.Handle);
            control.HandleCreated += (_, _) =>
            {
                if (Handle == IntPtr.Zero) AssignHandle(control.Handle);
            };
            control.HandleDestroyed += (_, _) => ReleaseHandle();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Win32.WM_NCHITTEST && _form.WindowState == FormWindowState.Normal && !_form._isFullscreen)
            {
                int lParam = (int)m.LParam.ToInt64();
                short screenX = (short)(lParam & 0xFFFF);
                short screenY = (short)((lParam >> 16) & 0xFFFF);
                Point formPt = _form.PointToClient(new Point(screenX, screenY));
                int b = 8;

                bool isBorder = formPt.X <= b || formPt.X >= _form.ClientSize.Width - b ||
                                formPt.Y <= b || formPt.Y >= _form.ClientSize.Height - b;

                if (isBorder)
                {
                    m.Result = (IntPtr)(-1); // HTTRANSPARENT: 交由母視窗 MainForm 計算邊界拖曳
                    return;
                }
            }
            base.WndProc(ref m);
        }
    }

    private readonly List<SessionTabItem> _sessionTabs = new();
    private SessionTabItem? _currentSession;
    private KeyboardHook? _keyboardHook;
    private bool _clipboardUpdating;
    private byte[]? _lastRemoteClipboardSha256;
    private byte[]? _lastSentClipboardSha256;
    private NotifyIcon? _trayIcon;
    private bool _forceClose;
    private string? _lastBadgeText;
    private Color _lastBadgeColor;
    private string? _lastBadgeTip;
    private bool _titleTooltipCleared;
    private CancellationTokenSource? _signalingInitCts;
    private long _signalingInitEpoch;
    private readonly object _signalingInitLock = new();

    // 全螢幕切換暫存
    private bool _isFullscreen;
    private FormWindowState _prevWindowState;
    private FormBorderStyle _prevBorderStyle;
    private Rectangle _prevBounds;

    public MainForm()
    {
        _hostConfig = HostConfig.Load();
        _viewerConfig = ViewerConfig.Load();

        _discovery = new LanDiscovery(_hostConfig.DeviceId);
        _server = new HostServer(_hostConfig, _discovery, this);

        InitializeComponent();
        InitializeTrayIcon();

        _keyboardHook = new KeyboardHook(
            () => Form.ActiveForm == this && _currentSession != null && _currentSession.Canvas.Focused,
            (vk, scan, flags) => _currentSession?.Session.SendKey(vk, scan, flags),
            () => _isFullscreen,
            () => BeginInvoke(ExitFullscreen));
    }

    private System.Windows.Forms.Timer? _deviceRefreshTimer;
    private System.Windows.Forms.Timer? _coalesceRefreshTimer;
    private readonly DeviceOnlineStatusTracker _statusTracker = new();
    private CancellationTokenSource _statusPollCts = new();
    private DateTime _lastRemoteStatusPollUtc = DateTime.MinValue;
    private int _remotePollInFlight;

    private void ScheduleDeviceCardsRefresh()
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        void EnsureTimer()
        {
            if (IsDisposed) return;
            if (_coalesceRefreshTimer == null)
            {
                _coalesceRefreshTimer = new System.Windows.Forms.Timer { Interval = 200 };
                _coalesceRefreshTimer.Tick += (_, _) =>
                {
                    _coalesceRefreshTimer?.Stop();
                    if (!IsDisposed && _pnlHomeView.Visible) RefreshDeviceCards();
                };
            }
            _coalesceRefreshTimer.Stop();
            _coalesceRefreshTimer.Start();
        }
        if (InvokeRequired) BeginInvoke(EnsureTimer);
        else EnsureTimer();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);

        _discovery.Start();
        _discovery.DeviceUpdated += d =>
        {
            _statusTracker.OnLanDeviceUpdated(d);
            ScheduleDeviceCardsRefresh();
        };

        _deviceRefreshTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        _deviceRefreshTimer.Tick += (_, _) =>
        {
            if (!IsDisposed && _pnlHomeView.Visible)
            {
                RefreshDeviceCards();
                TriggerRemoteStatusRefreshIfDue(TimeSpan.FromSeconds(10));
            }
        };
        _deviceRefreshTimer.Start();

        try
        {
            _server.Start();
        }
        catch (Exception ex)
        {
            ShowStatusNotice($"被控服務啟動失敗：{FormatSingleLineNotice(ex.Message, 26)}", isError: false, title: "服務提醒", detailToolTip: ex.Message);
        }

        InitSignalingClient();

        Task.Run(() =>
        {
            try
            {
                var wp = DesktopHelper.GetDesktopWallpaperBytes();
                if (wp != null && wp.Length > 0)
                {
                    var thumbDir = Path.Combine(AppConfig.DataDirectory, "thumbnails");
                    Directory.CreateDirectory(thumbDir);
                    string selfThumb = Path.Combine(thumbDir, $"{_hostConfig.DeviceId}.jpg");
                    File.WriteAllBytes(selfThumb, wp);
                }
            }
            catch { }
        });

        UpdateLocalNetworkInfo();
        RefreshDeviceCards();
        UpdateHeaderLayout();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);

        SignalingUpdateNotice? queued;
        lock (_updateNoticeLock)
        {
            queued = _pendingUpdateNotice;
            _pendingUpdateNotice = null;
        }
        if (queued != null)
        {
            ShowUpdateNoticeOnUiThread(queued);
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Win32.AddClipboardFormatListener(Handle);

        try
        {
            // 1. 啟用 Windows 10/11 沉浸式深色模式
            Win32.EnableImmersiveDarkMode(Handle);

            // 2. Windows 11 強制停用系統圓角遮罩 (DWMWCP_DONOTROUND = 1)，
            // 徹底消除無邊框視窗在四個角落因 DWM 圓角裁剪與透明通道產生的「三角形透明外框縫隙」
            Win32.DisableWindowRounding(Handle);

            // 3. 設定 Windows 11 DWM 邊界外框色彩為深色邊界 Theme.Border，讓系統外框與主程式完美融合
            Win32.SetDwmBorderColor(Handle, Theme.Border);
            Win32.SetDwmCaptionColor(Handle, Theme.SurfaceElevated);

            // 4. 強制通知 Windows 立即刷新非客戶區 (SWP_FRAMECHANGED)，
            // 確保 WM_NCCALCSIZE 在視窗初始化階段即完全生效，避免初始非客戶區殘留預設白框 (bug.png)
            Win32.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
                Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED);
        }
        catch { }
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        Win32.RemoveClipboardFormatListener(Handle);
        base.OnHandleDestroyed(e);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.Style |= Win32.WS_MINIMIZEBOX | Win32.WS_MAXIMIZEBOX | Win32.WS_THICKFRAME;
            cp.ClassStyle |= Win32.CS_DROPSHADOW;
            return cp;
        }
    }

    protected override void WndProc(ref Message m)
    {
        // 1. 攔截 WM_NCCALCSIZE：消除 WS_THICKFRAME 預設產生的 ~8px 透明非客戶區邊框，
        // 將客戶區擴展至視窗 100% 範圍，徹底根除「周圍多了一圈透明外框」問題，同時保留原生邊界拖曳縮放與 Aero Snap
        if (m.Msg == Win32.WM_NCCALCSIZE)
        {
            m.Result = IntPtr.Zero;
            return;
        }

        // 2. 攔截 WM_NCPAINT：阻止 Windows DefWindowProc 在客戶區上方繪製預設原生非客戶區邊框 (徹底消除白框 bug.png)
        if (m.Msg == Win32.WM_NCPAINT)
        {
            m.Result = IntPtr.Zero;
            return;
        }

        // 3. 攔截 WM_NCACTIVATE：當視窗切換焦點 (啟動/失去焦點) 時，
        // 傳遞 lParam = -1 告知 DefWindowProc 更新內部狀態但「不要重繪」非客戶區，
        // 徹底根除失去/獲得焦點時邊框突然浮現白框與右上角原生按鈕的現象 (bug.png)
        if (m.Msg == Win32.WM_NCACTIVATE)
        {
            m.Result = Win32.DefWindowProc(m.HWnd, Win32.WM_NCACTIVATE, m.WParam, (IntPtr)(-1));
            return;
        }

        // 4. 攔截 WM_NCUAHDRAWCAPTION (0x00AE) 與 WM_NCUAHDRAWFRAME (0x00AF)：
        // 抑制 Windows Vista/10/11 主題引擎非同步強制重繪原生 Aero/Fluent 標題列與邊框 (Chromium / VS Code 核心防護機制)
        if (m.Msg == Win32.WM_NCUAHDRAWCAPTION || m.Msg == Win32.WM_NCUAHDRAWFRAME)
        {
            m.Result = IntPtr.Zero;
            return;
        }

        // 5. 攔截 WM_THEMECHANGED 與 WM_DWMCOLORIZATIONCOLORCHANGED：
        // 系統主題更換或 DWM 顏色調整時重新鎖定沉浸式深色模式、直角與深色邊框設定
        if (m.Msg == Win32.WM_THEMECHANGED || m.Msg == Win32.WM_DWMCOLORIZATIONCOLORCHANGED)
        {
            Win32.EnableImmersiveDarkMode(Handle);
            Win32.DisableWindowRounding(Handle);
            Win32.SetDwmBorderColor(Handle, Theme.Border);
            Win32.SetDwmCaptionColor(Handle, Theme.SurfaceElevated);
        }

        // 6. 攔截 WM_GETMINMAXINFO：當無邊框視窗最大化時，精確對齊當前螢幕工作區 (WorkingArea)，
        // 防止標準厚邊框視窗向外溢出 8 像素或遮蓋 Windows 工作列
        if (m.Msg == Win32.WM_GETMINMAXINFO)
        {
            base.WndProc(ref m);
            if (IsHandleCreated)
            {
                var mmi = Marshal.PtrToStructure<Win32.MINMAXINFO>(m.LParam);
                var screen = Screen.FromHandle(Handle);
                var workArea = screen.WorkingArea;
                var bounds = screen.Bounds;

                mmi.ptMaxPosition.X = Math.Abs(workArea.Left - bounds.Left);
                mmi.ptMaxPosition.Y = Math.Abs(workArea.Top - bounds.Top);
                mmi.ptMaxSize.X = workArea.Width;
                mmi.ptMaxSize.Y = workArea.Height;
                mmi.ptMinTrackSize.X = MinimumSize.Width > 0 ? MinimumSize.Width : Theme.MinWindowWidth;
                mmi.ptMinTrackSize.Y = MinimumSize.Height > 0 ? MinimumSize.Height : Theme.MinWindowHeight;

                Marshal.StructureToPtr(mmi, m.LParam, false);
                m.Result = IntPtr.Zero;
                return;
            }
        }

        // 7. 自訂視窗邊界命中測試 (WM_NCHITTEST)：
        // 自行計算邊緣 8px 感應區，不呼叫 base.WndProc，避免 DefWindowProc 誤回傳 HTCLOSE/HTCAPTION 導致 Windows 強制繪製原生標題列與白框
        if (m.Msg == Win32.WM_NCHITTEST && !_isFullscreen)
        {
            if (WindowState == FormWindowState.Normal)
            {
                int lParam = (int)m.LParam.ToInt64();
                short screenX = (short)(lParam & 0xFFFF);
                short screenY = (short)((lParam >> 16) & 0xFFFF);
                Point clientPt = PointToClient(new Point(screenX, screenY));
                int border = 8;

                bool isTop = clientPt.Y <= border;
                bool isBottom = clientPt.Y >= ClientSize.Height - border;
                bool isLeft = clientPt.X <= border;
                bool isRight = clientPt.X >= ClientSize.Width - border;

                if (isTop && isLeft) { m.Result = (IntPtr)Win32.HTTOPLEFT; return; }
                if (isTop && isRight) { m.Result = (IntPtr)Win32.HTTOPRIGHT; return; }
                if (isBottom && isLeft) { m.Result = (IntPtr)Win32.HTBOTTOMLEFT; return; }
                if (isBottom && isRight) { m.Result = (IntPtr)Win32.HTBOTTOMRIGHT; return; }
                if (isTop) { m.Result = (IntPtr)Win32.HTTOP; return; }
                if (isBottom) { m.Result = (IntPtr)Win32.HTBOTTOM; return; }
                if (isLeft) { m.Result = (IntPtr)Win32.HTLEFT; return; }
                if (isRight) { m.Result = (IntPtr)Win32.HTRIGHT; return; }
            }
            m.Result = (IntPtr)Win32.HTCLIENT;
            return;
        }

        if (m.Msg == Win32.WM_CLIPBOARDUPDATE)
        {
            if (!_clipboardUpdating && _currentSession != null && ContainsFocus && _viewerConfig.SyncClipboard)
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        var text = Clipboard.GetText();
                        if (!string.IsNullOrEmpty(text))
                        {
                            var hash = ComputeClipboardSha256(text);
                            if (!HashEquals(Volatile.Read(ref _lastRemoteClipboardSha256), hash) &&
                                !HashEquals(_lastSentClipboardSha256, hash))
                            {
                                _lastSentClipboardSha256 = hash;
                                _currentSession.Session.SendClipboard(text);
                            }
                        }
                    }
                }
                catch { }
            }
        }
        base.WndProc(ref m);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (WindowState == FormWindowState.Normal && !_isFullscreen)
        {
            using var pen = new Pen(Theme.Border, 1);
            e.Graphics.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState == FormWindowState.Normal)
        {
            MaximizedBounds = Rectangle.Empty;
            if (IsHandleCreated) Win32.DisableWindowRounding(Handle);
        }
        if (_pnlHomeView != null)
        {
            _pnlHomeView.AutoScroll = false;
            _pnlHomeView.AutoScroll = true;
        }
        if (_btnWinMaximize != null)
        {
            _btnWinMaximize.Text = WindowState == FormWindowState.Maximized ? "🗗" : "🗖";
            _sessionToolTip.SetToolTip(_btnWinMaximize, WindowState == FormWindowState.Maximized ? "向下還原" : "最大化");
        }
        Invalidate();
    }

    private void ToggleMaximize()
    {
        if (_isFullscreen) return;

        if (WindowState == FormWindowState.Maximized)
        {
            WindowState = FormWindowState.Normal;
            MaximizedBounds = Rectangle.Empty;
            if (_pnlHomeView != null)
            {
                _pnlHomeView.AutoScroll = false;
                _pnlHomeView.AutoScroll = true;
            }
            _btnWinMaximize.Text = "🗖";
            _sessionToolTip.SetToolTip(_btnWinMaximize, "最大化");
        }
        else
        {
            MaximizedBounds = Screen.FromHandle(Handle).WorkingArea;
            WindowState = FormWindowState.Maximized;
            _btnWinMaximize.Text = "🗗";
            _sessionToolTip.SetToolTip(_btnWinMaximize, "向下還原");
        }
        Invalidate();
    }

    private void InitializeComponent()
    {
        Text = "RemoteDesk";
        FormBorderStyle = FormBorderStyle.None;
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);
        Size = new Size(Theme.DefaultWindowWidth, Theme.DefaultWindowHeight);
        MinimumSize = new Size(Theme.MinWindowWidth, Theme.MinWindowHeight);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Theme.Background;
        ForeColor = Theme.TextPrimary;
        Font = Theme.BodyFont;
        KeyPreview = true;
        AppBranding.ApplyToForm(this);

        // =========================================================================
        // 1. 頂部區域 (Custom Window Chrome & 標題列 - 規格 4.3)
        // =========================================================================
        _pnlHeader = new Panel
        {
            Dock = DockStyle.Top,
            Height = Theme.TitleBarHeight,
            BackColor = Theme.Surface,
            Padding = new Padding(0)
        };
        _pnlHeader.MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && !_isFullscreen)
            {
                if (e.Clicks == 2)
                {
                    ToggleMaximize();
                }
                else
                {
                    Win32.ReleaseCapture();
                    Win32.SendMessage(Handle, Win32.WM_NCLBUTTONDOWN, (IntPtr)Win32.HT_CAPTION, IntPtr.Zero);
                }
            }
        };
        _pnlHeader.Paint += (_, e) =>
        {
            if (WindowState == FormWindowState.Normal && !_isFullscreen)
            {
                using var borderPen = new Pen(Theme.Border, 1);
                e.Graphics.DrawLine(borderPen, 0, 0, _pnlHeader.Width - 1, 0); // Top
                e.Graphics.DrawLine(borderPen, 0, 0, 0, _pnlHeader.Height);    // Left
                e.Graphics.DrawLine(borderPen, _pnlHeader.Width - 1, 0, _pnlHeader.Width - 1, _pnlHeader.Height); // Right
            }
            using var sepPen = new Pen(Theme.Border, 1);
            e.Graphics.DrawLine(sepPen, 0, _pnlHeader.Height - 1, _pnlHeader.Width, _pnlHeader.Height - 1);
        };

        // 左側品牌 Logo (套用去背透明之現代 RemoteDesk 向量圖標與標題)
        // 寬度動態根據文字測量 + 22x22 Logo + 間距，保證文字不被遮蔽截斷；高度 32 配合 Header (52px) 精準垂直置中
        int initialLogoW = 185;
        try
        {
            using var initFont = Theme.CreateFont(13.5f, FontStyle.Bold);
            var measured = TextRenderer.MeasureText("RemoteDesk", initFont, new Size(int.MaxValue, 32), TextFormatFlags.NoPadding);
            initialLogoW = Math.Max(180, 22 + 8 + measured.Width + 12);
        }
        catch { }

        _lblLogo = new Label
        {
            Location = new Point(14, (Theme.HeaderHeight - 32) / 2),
            Size = new Size(initialLogoW, 32),
            Cursor = Cursors.Hand,
            BackColor = Color.Transparent
        };
        _lblLogo.Paint += (_, pe) =>
        {
            var g = pe.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            int clientW = _lblLogo.ClientSize.Width;
            int clientH = _lblLogo.ClientSize.Height;

            int iconSize = 22;
            int gap = 8;
            int iconX = 0;
            int iconY = (clientH - iconSize) / 2;

            // 1. 繪製去背品牌 Logo (與標題精準垂直置中且視覺比例協調)
            var logo = AppBranding.GetLogoBitmap(iconSize, iconSize);
            g.DrawImage(logo, new Rectangle(iconX, iconY, iconSize, iconSize));

            // 2. 繪製品牌標題 "RemoteDesk" (精準垂直置中，文字完整不被遮蔽)
            using var font = Theme.CreateFont(13.5f, FontStyle.Bold);
            int textX = iconX + iconSize + gap;
            int textW = Math.Max(0, clientW - textX);
            var textRect = new Rectangle(textX, 0, textW, clientH);
            
            TextRenderer.DrawText(g, "RemoteDesk", font, textRect, Theme.TextPrimary,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding);
        };
        _lblLogo.Click += (_, _) => SwitchToHomeTab();
        _sessionToolTip.SetToolTip(_lblLogo, "點擊返回首頁 (連線在後台保持)");

        // 首頁服務就緒狀態標籤 (點擊或 Hover 顯示監聽 Port、本機 IP、伺服端狀態)
        _lblHomeStatusBadge = new Label
        {
            Text = "● 服務就緒",
            Font = Theme.CreateFont(8.5f, FontStyle.Bold),
            ForeColor = Theme.Success,
            BackColor = Color.FromArgb(20, 50, 35),
            Padding = new Padding(6, 2, 6, 2),
            AutoSize = true,
            Visible = true,
            Cursor = Cursors.Hand
        };
        _lblHomeStatusBadge.Click += (_, _) =>
        {
            string? tip = _sessionToolTip.GetToolTip(_lblHomeStatusBadge);
            if (!string.IsNullOrEmpty(tip))
            {
                _sessionToolTip.Show(tip, _lblHomeStatusBadge, 0, _lblHomeStatusBadge.Height + 4, 6000);
            }
        };
        _sessionToolTip.SetToolTip(_lblHomeStatusBadge, $"【本機伺服端狀態】\n• 監聽連接埠：Port {_hostConfig.TcpPort}\n• 服務狀態：已就緒 (等待遠端連入)\n\n※ 點擊可顯示即時伺服端狀態");

        // 遠端設備名稱 (連線時顯示於 Logo 右側)
        _lblSessionTitle = new Label
        {
            Text = "遠端連線",
            Font = Theme.CreateFont(9.5f, FontStyle.Bold),
            ForeColor = Theme.TextPrimary,
            MaximumSize = new Size(200, 24),
            AutoEllipsis = true,
            AutoSize = true,
            Visible = false,
            Cursor = Cursors.Default
        };

        // 連線延遲徽章 (僅面向使用者顯示延遲數值，詳細連線品質與診斷資訊記錄於系統 Log)
        _lblSessionStatusBadge = new Label
        {
            Text = "● 0ms",
            Font = Theme.CreateFont(8.5f, FontStyle.Bold),
            ForeColor = Theme.Success,
            BackColor = Color.FromArgb(20, 50, 35),
            Padding = new Padding(6, 2, 6, 2),
            AutoSize = true,
            Visible = false,
            Cursor = Cursors.Default
        };
        _sessionToolTip.SetToolTip(_lblSessionStatusBadge, "目前連線延遲");

        // 頂部多工作階段標籤列 (連線時動態顯示)
        _pnlHeaderTabs = new FlowLayoutPanel
        {
            Location = new Point(180, 5),
            Size = new Size(300, 32),
            AutoScroll = false,
            WrapContents = false,
            BackColor = Color.Transparent
        };

        // 首頁模式右側設定按鈕 (純單行防折行排版：AutoEllipsis 啟用，保證圖標與「設定」文字同在一行絕不上下換行成兩行)
        _btnHeaderSettings = new Button
        {
            Image = VectorIcons.CreateGearBitmap(16, 16, Theme.Accent),
            TextImageRelation = TextImageRelation.ImageBeforeText,
            ImageAlign = ContentAlignment.MiddleCenter,
            TextAlign = ContentAlignment.MiddleCenter,
            Text = "設定",
            Size = new Size(88, 30),
            MinimumSize = new Size(88, 30),
            MaximumSize = new Size(88, 30),
            BackColor = Theme.SurfaceElevated,
            ForeColor = Theme.TextPrimary,
            FlatStyle = FlatStyle.Flat,
            Font = Theme.CreateFont(9f, FontStyle.Bold),
            Cursor = Cursors.Hand,
            AutoEllipsis = true,
            Padding = new Padding(6, 0, 6, 0)
        };
        _btnHeaderSettings.FlatAppearance.BorderColor = Theme.Border;
        _btnHeaderSettings.Click += (_, _) => OpenSettingsDialog();
        _sessionToolTip.SetToolTip(_btnHeaderSettings, "設定 (連線、安全性與顯示品質)");

        // ---------------- Custom Window Chrome 控制按鈕 (最小化、最大化/還原、關閉) ----------------
        _btnWinClose = new Button
        {
            Text = "✕",
            Size = new Size(44, Theme.TitleBarHeight),
            BackColor = Color.Transparent,
            ForeColor = Theme.TextSecondary,
            FlatStyle = FlatStyle.Flat,
            Font = Theme.CreateFont(9f),
            Cursor = Cursors.Hand
        };
        _btnWinClose.FlatAppearance.BorderSize = 0;
        _btnWinClose.MouseEnter += (_, _) =>
        {
            _btnWinClose.BackColor = Color.FromArgb(232, 17, 35);
            _btnWinClose.ForeColor = Color.White;
        };
        _btnWinClose.MouseLeave += (_, _) =>
        {
            _btnWinClose.BackColor = Color.Transparent;
            _btnWinClose.ForeColor = Theme.TextSecondary;
        };
        _btnWinClose.Click += (_, _) => Close();
        _sessionToolTip.SetToolTip(_btnWinClose, "關閉");

        _btnWinMaximize = new Button
        {
            Text = "🗖",
            Size = new Size(44, Theme.TitleBarHeight),
            BackColor = Color.Transparent,
            ForeColor = Theme.TextSecondary,
            FlatStyle = FlatStyle.Flat,
            Font = Theme.CreateFont(8.5f),
            Cursor = Cursors.Hand
        };
        _btnWinMaximize.FlatAppearance.BorderSize = 0;
        _btnWinMaximize.MouseEnter += (_, _) =>
        {
            _btnWinMaximize.BackColor = Theme.SurfaceElevated;
            _btnWinMaximize.ForeColor = Theme.TextPrimary;
        };
        _btnWinMaximize.MouseLeave += (_, _) =>
        {
            _btnWinMaximize.BackColor = Color.Transparent;
            _btnWinMaximize.ForeColor = Theme.TextSecondary;
        };
        _btnWinMaximize.Click += (_, _) => ToggleMaximize();
        _sessionToolTip.SetToolTip(_btnWinMaximize, "最大化");

        _btnWinMinimize = new Button
        {
            Text = "—",
            Size = new Size(44, Theme.TitleBarHeight),
            BackColor = Color.Transparent,
            ForeColor = Theme.TextSecondary,
            FlatStyle = FlatStyle.Flat,
            Font = Theme.CreateFont(8.5f),
            Cursor = Cursors.Hand
        };
        _btnWinMinimize.FlatAppearance.BorderSize = 0;
        _btnWinMinimize.MouseEnter += (_, _) =>
        {
            _btnWinMinimize.BackColor = Theme.SurfaceElevated;
            _btnWinMinimize.ForeColor = Theme.TextPrimary;
        };
        _btnWinMinimize.MouseLeave += (_, _) =>
        {
            _btnWinMinimize.BackColor = Color.Transparent;
            _btnWinMinimize.ForeColor = Theme.TextSecondary;
        };
        _btnWinMinimize.Click += (_, _) => WindowState = FormWindowState.Minimized;
        _sessionToolTip.SetToolTip(_btnWinMinimize, "最小化");

        _pnlHeader.Controls.AddRange(new Control[]
        {
            _lblLogo, _lblHomeStatusBadge, _lblSessionTitle, _lblSessionStatusBadge, _pnlHeaderTabs,
            _btnHeaderSettings,
            _btnWinMinimize, _btnWinMaximize, _btnWinClose
        });
        _pnlHeader.Resize += (_, _) => UpdateHeaderLayout();

        // =========================================================================
        // 遠端工作階段次行操作工具列 (Row 2: 規格要求螢幕與設定等搬到下一行靠右擺放)
        // =========================================================================
        _pnlSessionToolbar = new Panel
        {
            Dock = DockStyle.Top,
            Height = Theme.ToolbarHeight,
            BackColor = Theme.Surface,
            Padding = new Padding(12, 0, 12, 0)
        };
        _pnlSessionToolbar.Paint += (_, pe) =>
        {
            using var borderPen = new Pen(Theme.Border, 1f);
            pe.Graphics.DrawLine(borderPen, 0, _pnlSessionToolbar.Height - 1, _pnlSessionToolbar.Width, _pnlSessionToolbar.Height - 1);
        };
        _pnlSessionToolbar.Resize += (_, _) => UpdateSessionToolbarLayout();

        _lblSessionToolbarInfo = new Label
        {
            Text = "● 端對端加密串流中",
            Font = Theme.CreateFont(8.5f),
            ForeColor = Theme.TextSecondary,
            Location = new Point(14, 0),
            Size = new Size(260, Theme.ToolbarHeight),
            TextAlign = ContentAlignment.MiddleLeft,
            AutoSize = false,
            AutoEllipsis = true,
            UseMnemonic = false
        };

        // AnyDesk 風格螢幕切換按鈕群 [ 1 ] [ 2 ] ...
        _pnlMonitors = new FlowLayoutPanel
        {
            Height = 30,
            AutoSize = false,
            WrapContents = false,
            BackColor = Color.Transparent,
            Margin = new Padding(0)
        };

        // 分隔線
        _sepSession1 = new Panel
        {
            Size = new Size(1, 20),
            BackColor = Theme.Border
        };

        // 雙向輸入法同步 (圖標 ⌨)
        _btnImeMode = new Button
        {
            Text = "⌨",
            Size = new Size(34, 30),
            BackColor = Theme.Primary,
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = Theme.CreateFont(9f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        _btnImeMode.FlatAppearance.BorderSize = 0;
        _btnImeMode.Click += OnToggleImeModeClick;
        _sessionToolTip.SetToolTip(_btnImeMode, "雙向輸入法同步 (點擊切換 雙向綁定 / 本機組字)");

        // 快捷指令 (圖標 ⚡)
        _btnSpecialKeys = new Button
        {
            Text = "⚡",
            Size = new Size(34, 30),
            BackColor = Theme.SurfaceElevated,
            ForeColor = Theme.TextPrimary,
            FlatStyle = FlatStyle.Flat,
            Font = Theme.CreateFont(9f),
            Cursor = Cursors.Hand
        };
        _btnSpecialKeys.FlatAppearance.BorderColor = Theme.Border;
        _btnSpecialKeys.Click += OnSpecialKeysMenuClick;
        _sessionToolTip.SetToolTip(_btnSpecialKeys, "發送系統快捷指令 (Ctrl+Alt+Del、Win+L、工作管理員)");

        // 剪貼簿同步 (圖標 📋)
        _btnClipboardSync = new Button
        {
            Text = "📋",
            Size = new Size(34, 30),
            BackColor = Theme.SurfaceElevated,
            ForeColor = Theme.Success,
            FlatStyle = FlatStyle.Flat,
            Font = Theme.CreateFont(9f),
            Cursor = Cursors.Hand
        };
        _btnClipboardSync.FlatAppearance.BorderColor = Theme.Border;
        _btnClipboardSync.Click += (_, _) =>
        {
            _viewerConfig.SyncClipboard = !_viewerConfig.SyncClipboard;
            _viewerConfig.Save();
            UpdateClipboardButtonState();
        };
        UpdateClipboardButtonState();

        // 遠端系統音效 (純向量喇叭圖標：點擊開啟現代化音量滑桿與音質面板)
        _btnAudioToggle = new Button
        {
            ImageAlign = ContentAlignment.MiddleCenter,
            Size = new Size(34, 30),
            BackColor = Theme.SurfaceElevated,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        _btnAudioToggle.FlatAppearance.BorderColor = Theme.Border;
        _btnAudioToggle.Click += OnAudioToggleClick;
        _btnAudioToggle.MouseUp += OnAudioToggleMouseUp;
        UpdateAudioButtonState(null);

        // 全螢幕切換 (圖標 ⛶)
        _btnFullscreen = new Button
        {
            Text = "⛶",
            Size = new Size(34, 30),
            BackColor = Theme.SurfaceElevated,
            ForeColor = Theme.TextPrimary,
            FlatStyle = FlatStyle.Flat,
            Font = Theme.CreateFont(9f),
            Cursor = Cursors.Hand
        };
        _btnFullscreen.FlatAppearance.BorderColor = Theme.Border;
        _btnFullscreen.Click += (_, _) => ToggleFullscreen();
        _sessionToolTip.SetToolTip(_btnFullscreen, "全螢幕 / 視窗化切換 (F11)");

        // 連線設定 (圖標 ⚙)
        _btnSessionSettings = new Button
        {
            Image = VectorIcons.CreateGearBitmap(15, 15, Theme.TextPrimary),
            ImageAlign = ContentAlignment.MiddleCenter,
            Size = new Size(34, 30),
            BackColor = Theme.SurfaceElevated,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        _btnSessionSettings.FlatAppearance.BorderColor = Theme.Border;
        _btnSessionSettings.Click += (_, _) => OpenSettingsDialog();
        _sessionToolTip.SetToolTip(_btnSessionSettings, "遠端連線與系統設定 (畫面品質、解析度、安全性)");

        // 中斷連線按鈕 (圖標 ✕，靠右對齊)
        _btnSessionDisconnect = new Button
        {
            Text = "✕",
            Size = new Size(34, 30),
            BackColor = Theme.Danger,
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = Theme.CreateFont(9.5f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        _btnSessionDisconnect.FlatAppearance.BorderSize = 0;
        _btnSessionDisconnect.Click += (_, _) =>
        {
            if (_currentSession != null) CloseSessionTab(_currentSession);
        };
        _sessionToolTip.SetToolTip(_btnSessionDisconnect, "中斷並結束目前遠端連線");

        _pnlSessionToolbar.Controls.AddRange(new Control[]
        {
            _lblSessionToolbarInfo,
            _pnlMonitors, _sepSession1,
            _btnImeMode, _btnSpecialKeys, _btnClipboardSync, _btnAudioToggle, _btnFullscreen, _btnSessionSettings,
            _btnSessionDisconnect
        });

        // ---------------- 被控端連入警示橫幅 ----------------
        _pnlIncomingBanner = new Panel
        {
            Dock = DockStyle.Top,
            Height = 38,
            BackColor = Color.FromArgb(20, 60, 40),
            Visible = false,
            Padding = new Padding(16, 4, 16, 4)
        };
        _lblIncomingBannerText = new Label
        {
            Text = "● 遠端已連入",
            Font = Theme.CreateFont(9.5f, FontStyle.Bold),
            ForeColor = Theme.Success,
            Location = new Point(16, 0),
            Size = new Size(Math.Max(60, _pnlIncomingBanner.ClientSize.Width - 142), _pnlIncomingBanner.Height),
            TextAlign = ContentAlignment.MiddleLeft,
            AutoSize = false,
            AutoEllipsis = true,
            UseMnemonic = false
        };
        _btnDisconnectIncoming = new Button
        {
            Text = "中斷此連線",
            Size = new Size(110, 28),
            Location = new Point(_pnlIncomingBanner.Width - 126, 5),
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
            BackColor = Theme.Danger,
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = Theme.CreateFont(8.5f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        _btnDisconnectIncoming.FlatAppearance.BorderSize = 0;
        _btnDisconnectIncoming.Click += (_, _) => _server.DisconnectActiveSession();
        _pnlIncomingBanner.Controls.AddRange(new Control[] { _lblIncomingBannerText, _btnDisconnectIncoming });
        _pnlIncomingBanner.Resize += (_, _) =>
        {
            _btnDisconnectIncoming.Location = new Point(_pnlIncomingBanner.ClientSize.Width - 126, 5);
            _lblIncomingBannerText.Bounds = new Rectangle(16, 0, Math.Max(60, _pnlIncomingBanner.ClientSize.Width - 148), _pnlIncomingBanner.ClientSize.Height);
        };

        // =========================================================================
        // 2. 主體內容視圖容器 (首頁 vs 遠端連線工作階段)
        // =========================================================================
        _pnlBodyContainer = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.Background
        };
        _pnlBodyContainer.Paint += (_, e) =>
        {
            if (WindowState == FormWindowState.Normal && !_isFullscreen)
            {
                using var borderPen = new Pen(Theme.Border, 1);
                e.Graphics.DrawLine(borderPen, 0, 0, 0, _pnlBodyContainer.Height - 1); // Left
                e.Graphics.DrawLine(borderPen, _pnlBodyContainer.Width - 1, 0, _pnlBodyContainer.Width - 1, _pnlBodyContainer.Height - 1); // Right
                e.Graphics.DrawLine(borderPen, 0, _pnlBodyContainer.Height - 1, _pnlBodyContainer.Width - 1, _pnlBodyContainer.Height - 1); // Bottom
            }
        };

        // ---------------- 3A. 首頁視圖 (Home View - 規格第 4 節) ----------------
        _pnlHomeView = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = Theme.Background,
            Padding = new Padding(32, 20, 32, 24)
        };

        // 1. Remote Address 遠端連線輸入框 (位於本機 ID 上方！規格 4.1 & 4.4)
        var lblRemoteAddressTitle = new Label
        {
            Text = "Remote Address 遠端設備連線",
            Font = Theme.SectionTitleFont,
            ForeColor = Theme.TextPrimary,
            Location = new Point(32, 18),
            Size = new Size(400, 26)
        };

        _inputRemoteAddress = new RemoteAddressInput
        {
            Location = new Point(32, 56),
            Width = _pnlHomeView.ClientSize.Width - 64,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        _inputRemoteAddress.ConnectRequested += id => DoConnect(id);

        // 2. This Device 本機設備 ID 獨立區塊 (位於 Remote Address 下方，規格 4.5)
        var lblThisDeviceTitle = new Label
        {
            Text = "This Device 本機設備資訊",
            Font = Theme.SectionTitleFont,
            ForeColor = Theme.TextPrimary,
            Location = new Point(32, 132),
            Size = new Size(400, 26)
        };

        _pnlThisDevice = new RoundedCardPanel
        {
            Location = new Point(32, 170),
            Width = _pnlHomeView.ClientSize.Width - 64,
            Height = 160,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            CornerRadius = Theme.CornerRadius,
            FillColor = Theme.Surface,
            BorderColor = Theme.Border,
            Padding = new Padding(20, 12, 20, 12)
        };

        var lblYourIdLabel = new Label
        {
            Text = "Your Device ID (本機連線識別碼)",
            Font = Theme.CreateFont(10f),
            ForeColor = Theme.TextSecondary,
            Dock = DockStyle.Top,
            Height = 22,
            TextAlign = ContentAlignment.MiddleCenter
        };

        _lblMyId = new Label
        {
            Text = AppConfig.FormatId(_hostConfig.DeviceId),
            Font = Theme.DeviceIdDisplayFont,
            ForeColor = Theme.TextPrimary,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            Cursor = Cursors.Hand
        };
        _lblMyId.Click += (_, _) => CopyMyId();

        var pnlIdActions = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 56,
            BackColor = Color.Transparent
        };

        _btnCopyId = new Button
        {
            Text = "📋 Copy ID",
            Size = new Size(110, 28),
            Location = new Point((_pnlThisDevice.Width - 110) / 2, 2),
            Anchor = AnchorStyles.Top,
            BackColor = Theme.SurfaceElevated,
            ForeColor = Theme.TextPrimary,
            FlatStyle = FlatStyle.Flat,
            Font = Theme.CreateFont(8.5f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        _btnCopyId.FlatAppearance.BorderColor = Theme.Border;
        _btnCopyId.Click += (_, _) => CopyMyId();

        _lblMyStatus = new Label
        {
            Text = "● Ready (Port " + _hostConfig.TcpPort + ")",
            Font = Theme.SmallFont,
            ForeColor = Theme.Success,
            Dock = DockStyle.Bottom,
            Height = 22,
            TextAlign = ContentAlignment.MiddleCenter
        };

        pnlIdActions.Controls.AddRange(new Control[] { _btnCopyId, _lblMyStatus });
        _pnlThisDevice.Controls.AddRange(new Control[] { _lblMyId, lblYourIdLabel, pnlIdActions });
        _pnlThisDevice.Resize += (_, _) =>
        {
            _btnCopyId.Location = new Point((_pnlThisDevice.ClientSize.Width - _btnCopyId.Width) / 2, 2);
        };

        // 3. Recent Sessions / Favorites 頁籤與設備縮圖網格 (規格 4.6)
        _tabsDevices = new DeviceTabsControl
        {
            Location = new Point(32, 356),
            Width = _pnlHomeView.ClientSize.Width - 64,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        _tabsDevices.TabChanged += _ => RefreshDeviceCards();

        _pnlDevicesGrid = new FlowLayoutPanel
        {
            Location = new Point(32, 408),
            Width = _pnlHomeView.ClientSize.Width - 64,
            Height = 280,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            AutoScroll = true,
            BackColor = Color.Transparent,
            Padding = new Padding(0, 4, 0, 16)
        };

        _lblDevicesEmpty = new Label
        {
            Text = "No recent connections yet. Enter a Remote Device ID above to connect.",
            ForeColor = Theme.TextSecondary,
            Font = Theme.BodyFont,
            AutoSize = false,
            Size = new Size(600, 36),
            Margin = new Padding(12, 24, 0, 0)
        };
        _pnlDevicesGrid.Controls.Add(_lblDevicesEmpty);

        _pnlHomeView.Controls.AddRange(new Control[]
        {
            lblRemoteAddressTitle, _inputRemoteAddress,
            lblThisDeviceTitle, _pnlThisDevice,
            _tabsDevices, _pnlDevicesGrid
        });

        _pnlHomeView.Resize += (_, _) =>
        {
            int contentW = Math.Max(200, _pnlHomeView.ClientSize.Width - 64);
            _inputRemoteAddress.Width = contentW;
            _pnlThisDevice.Width = contentW;
            _tabsDevices.Width = contentW;
            _pnlDevicesGrid.Width = contentW;
            _pnlHomeView.AutoScrollMinSize = Size.Empty;
        };

        // ---------------- 3B. 遠端連線工作階段視圖 (Remote Session View) ----------------
        _pnlSessionView = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Theme.Background,
            Visible = false
        };

        // 遠端桌面畫布容器 (填滿主要視野)
        _pnlSessionCanvasContainer = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Black
        };

        // 先加入畫布容器 Dock=Fill，再加入次行工具列 Dock=Top；在 WinForms 中 Dock=Top 需 SendToBack 才能正確優先佔據頂部空間
        _pnlSessionView.Controls.Add(_pnlSessionCanvasContainer);
        _pnlSessionView.Controls.Add(_pnlSessionToolbar);
        _pnlSessionToolbar.SendToBack();

        // 加入主要容器
        _pnlBodyContainer.Controls.Add(_pnlSessionView);
        _pnlBodyContainer.Controls.Add(_pnlHomeView);

        Controls.Add(_pnlBodyContainer);
        Controls.Add(_pnlIncomingBanner);
        Controls.Add(_pnlHeader);

        // 註冊邊界穿透濾鏡，確保子面板在視窗外圍 8px 感應區透明，讓 MainForm 接收 WM_NCHITTEST 達成 8 方向自由拉取縮放
        _ = new BorderHitTestFilter(_pnlHeader, this);
        _ = new BorderHitTestFilter(_pnlBodyContainer, this);
        _ = new BorderHitTestFilter(_pnlHomeView, this);
        _ = new BorderHitTestFilter(_pnlSessionView, this);
        _ = new BorderHitTestFilter(_pnlSessionToolbar, this);
        _ = new BorderHitTestFilter(_pnlSessionCanvasContainer, this);
        _ = new BorderHitTestFilter(_pnlIncomingBanner, this);

        UpdateHeaderLayout();
    }

    private void UpdateHeaderLayout()
    {
        if (_pnlHeader == null || _lblLogo == null || _btnHeaderSettings == null) return;

        int headerH = _pnlHeader.ClientSize.Height > 0 ? _pnlHeader.ClientSize.Height : Theme.TitleBarHeight;
        int headerW = _pnlHeader.ClientSize.Width > 0 ? _pnlHeader.ClientSize.Width : Width;

        // 1. 最右側：自訂視窗控制按鈕 [ — ] [ 🗖 ] [ ✕ ] (高 40，寬 44)
        if (_btnWinClose != null && _btnWinMaximize != null && _btnWinMinimize != null)
        {
            _btnWinClose.Size = new Size(44, headerH);
            _btnWinClose.Location = new Point(headerW - 44, 0);

            _btnWinMaximize.Size = new Size(44, headerH);
            _btnWinMaximize.Location = new Point(_btnWinClose.Left - 44, 0);

            _btnWinMinimize.Size = new Size(44, headerH);
            _btnWinMinimize.Location = new Point(_btnWinMaximize.Left - 44, 0);
        }

        int winControlsLeft = _btnWinMinimize?.Left ?? (headerW - 132);

        // 2. 左上角：品牌 Logo (頂部區域精準垂直置中)
        _lblLogo.Location = new Point(14, (headerH - _lblLogo.Height) / 2);

        if (_currentSession == null)
        {
            // ==================== 首頁模式 (Home Mode) ====================
            _lblSessionTitle.Visible = false;
            _lblSessionStatusBadge.Visible = false;

            // 首頁設定按鈕 (位於視窗控制按鈕左側，尺寸與單行圖標文字固定，視窗縮小時絕不折行)
            _btnHeaderSettings.Visible = true;
            _btnHeaderSettings.Size = new Size(88, 30);
            _btnHeaderSettings.Text = "設定";
            _btnHeaderSettings.Location = new Point(winControlsLeft - 10 - _btnHeaderSettings.Width, (headerH - _btnHeaderSettings.Height) / 2);

            // 左側服務就緒燈號與中間多標籤列
            int availHome = _btnHeaderSettings.Left - 12 - (_lblLogo.Right + 12);
            if (availHome >= 90)
            {
                _lblHomeStatusBadge.Visible = true;
                _lblHomeStatusBadge.Location = new Point(_lblLogo.Right + 12, (headerH - _lblHomeStatusBadge.Height) / 2);

                int tabsLeft = _lblHomeStatusBadge.Right + 14;
                int tabsWidth = (_btnHeaderSettings.Left - 12) - tabsLeft;
                _pnlHeaderTabs.Visible = _sessionTabs.Count > 0 && tabsWidth >= 120;
                _pnlHeaderTabs.Location = new Point(tabsLeft, (headerH - 30) / 2);
                _pnlHeaderTabs.Size = new Size(Math.Max(0, tabsWidth), 30);
            }
            else
            {
                _lblHomeStatusBadge.Visible = false;
                _pnlHeaderTabs.Visible = false;
            }
        }
        else
        {
            // ==================== 遠端連線模式 (Session Mode) ====================
            _lblHomeStatusBadge.Visible = false;
            _btnHeaderSettings.Visible = false;

            // 標題、Logo 還有連線資訊移到左上角位置 (規格要求)
            int rightBoundary = winControlsLeft - 12;
            int availableLeftSpace = rightBoundary - (_lblLogo.Right + 12);

            if (availableLeftSpace >= 180)
            {
                // 寬度充足：顯示完整 Logo + 電腦名稱 (省略號) + 延遲燈號 + 多連線標籤列
                int titleMaxW = Math.Min(220, availableLeftSpace - 80);
                _lblSessionTitle.MaximumSize = new Size(Math.Max(60, titleMaxW), 24);
                _lblSessionTitle.AutoEllipsis = true;
                _lblSessionTitle.Visible = true;
                _lblSessionTitle.Location = new Point(_lblLogo.Right + 12, (headerH - _lblSessionTitle.Height) / 2);

                _lblSessionStatusBadge.Visible = true;
                _lblSessionStatusBadge.Location = new Point(_lblSessionTitle.Right + 8, (headerH - _lblSessionStatusBadge.Height) / 2);

                int tabsLeft = _lblSessionStatusBadge.Right + 12;
                int tabsWidth = rightBoundary - tabsLeft;
                _pnlHeaderTabs.Visible = _sessionTabs.Count > 1 && tabsWidth >= 120;
                _pnlHeaderTabs.Location = new Point(tabsLeft, (headerH - 30) / 2);
                _pnlHeaderTabs.Size = new Size(Math.Max(0, tabsWidth), 30);
            }
            else if (availableLeftSpace >= 70)
            {
                // 寬度較緊湊：隱藏電腦名稱與多標籤，在 Logo 旁保留延遲圓點
                _lblSessionTitle.Visible = false;
                _pnlHeaderTabs.Visible = false;
                _lblSessionStatusBadge.Visible = true;
                _lblSessionStatusBadge.Location = new Point(_lblLogo.Right + 8, (headerH - _lblSessionStatusBadge.Height) / 2);
            }
            else
            {
                // 極度狹窄：只顯示 Logo
                _lblSessionTitle.Visible = false;
                _lblSessionStatusBadge.Visible = false;
                _pnlHeaderTabs.Visible = false;
            }

            UpdateSessionToolbarLayout();
        }
    }

    private void UpdateSessionToolbarLayout()
    {
        if (_pnlSessionToolbar == null) return;

        int toolbarH = _pnlSessionToolbar.ClientSize.Height > 0 ? _pnlSessionToolbar.ClientSize.Height : Theme.ToolbarHeight;
        int btnH = 30;
        int btnY = (toolbarH - btnH) / 2;

        int right = _pnlSessionToolbar.ClientSize.Width - 12;

        // 右側：操作功能選單 (嚴格從次行視窗右緣向左依序排布，靠右擺放)
        // [ ✕ ] 結束連線 (最右邊)
        _btnSessionDisconnect.Size = new Size(34, btnH);
        _btnSessionDisconnect.Location = new Point(right - _btnSessionDisconnect.Width, btnY);
        right -= _btnSessionDisconnect.Width + 8;

        // [ ⚙ ] 設定 (緊鄰結束連線左側)
        _btnSessionSettings.Size = new Size(34, btnH);
        _btnSessionSettings.Location = new Point(right - _btnSessionSettings.Width, btnY);
        right -= _btnSessionSettings.Width + 4;

        // [ ⛶ ] 全螢幕
        _btnFullscreen.Size = new Size(34, btnH);
        _btnFullscreen.Location = new Point(right - _btnFullscreen.Width, btnY);
        right -= _btnFullscreen.Width + 4;

        // [ 🔊 ] 遠端音效開關／右鍵位元率與音量選單
        _btnAudioToggle.Size = new Size(34, btnH);
        _btnAudioToggle.Location = new Point(right - _btnAudioToggle.Width, btnY);
        right -= _btnAudioToggle.Width + 4;

        // [ 📋 ] 剪貼簿同步
        _btnClipboardSync.Size = new Size(34, btnH);
        _btnClipboardSync.Location = new Point(right - _btnClipboardSync.Width, btnY);
        right -= _btnClipboardSync.Width + 4;

        // [ ⚡ ] 指令選單
        _btnSpecialKeys.Size = new Size(34, btnH);
        _btnSpecialKeys.Location = new Point(right - _btnSpecialKeys.Width, btnY);
        right -= _btnSpecialKeys.Width + 4;

        // [ ⌨ ] 雙向輸入法同步
        _btnImeMode.Size = new Size(34, btnH);
        _btnImeMode.Location = new Point(right - _btnImeMode.Width, btnY);
        right -= _btnImeMode.Width + 8;

        // 分隔線
        _sepSession1.Size = new Size(1, 20);
        _sepSession1.Location = new Point(right - _sepSession1.Width, (toolbarH - 20) / 2);
        right -= _sepSession1.Width + 8;

        // AnyDesk 螢幕切換按鈕群 [ 1 ] [ 2 ] ...
        int monWidth = 0;
        foreach (Control c in _pnlMonitors.Controls)
        {
            monWidth += c.Width + c.Margin.Horizontal;
        }
        if (monWidth == 0) monWidth = 40;

        _pnlMonitors.Size = new Size(monWidth, btnH);
        _pnlMonitors.Location = new Point(right - monWidth, btnY);
        right -= monWidth;

        // 左側：連線安全性與即時串流資訊（嚴格單行省略不換行）
        int availToolbarInfo = right - 14 - 10;
        if (availToolbarInfo >= 100)
        {
            _lblSessionToolbarInfo.Visible = true;
            _lblSessionToolbarInfo.Bounds = new Rectangle(14, 0, availToolbarInfo, toolbarH);
        }
        else
        {
            _lblSessionToolbarInfo.Visible = false;
        }
    }

    private Button CreateNavTabButton(string text, bool isActive)
    {
        var btn = new Button
        {
            Text = text,
            Size = new Size(130, 32),
            MinimumSize = new Size(110, 32),
            MaximumSize = new Size(150, 32),
            Margin = new Padding(0, 0, 4, 0),
            BackColor = isActive ? Theme.SurfaceElevated : Theme.Surface,
            ForeColor = isActive ? Theme.Accent : Theme.TextSecondary,
            FlatStyle = FlatStyle.Flat,
            Font = Theme.CreateFont(9f, isActive ? FontStyle.Bold : FontStyle.Regular),
            Cursor = Cursors.Hand,
            AutoEllipsis = true
        };
        btn.FlatAppearance.BorderColor = isActive ? Theme.Accent : Theme.Border;
        return btn;
    }

    private void UpdateClipboardButtonState()
    {
        _btnClipboardSync.Text = "📋";
        _btnClipboardSync.ForeColor = _viewerConfig.SyncClipboard ? Theme.Success : Theme.TextSecondary;
        _btnClipboardSync.BackColor = _viewerConfig.SyncClipboard ? Color.FromArgb(20, 50, 35) : Theme.SurfaceElevated;
        _sessionToolTip.SetToolTip(_btnClipboardSync, _viewerConfig.SyncClipboard ? "雙向剪貼簿同步：開啟 (點擊停用)" : "雙向剪貼簿同步：關閉 (點擊啟用)");
    }

    private void OnAudioToggleClick(object? sender, EventArgs e)
    {
        ShowOrToggleAudioPopup();
    }

    private void OnAudioToggleMouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            ShowOrToggleAudioPopup();
        }
    }

    private void ShowOrToggleAudioPopup()
    {
        if (_currentSession?.Session is not { } sess || !sess.SupportsAudioOpus) return;

        // 若使用者剛點擊同一個按鈕使彈窗自動收合（< 180ms），則維持關閉不重開
        if (_audioPopup != null && _audioPopup.Visible)
        {
            _audioPopup.Close();
            return;
        }
        if (Environment.TickCount64 - _audioPopupClosedAtMs < 180)
            return;

        if (_audioPopup == null)
        {
            _audioPopup = new AudioControlPopup();
            _audioPopup.Closed += (_, _) => _audioPopupClosedAtMs = Environment.TickCount64;
            _audioPopup.AudioEnabledChanged += enabled =>
            {
                if (_currentSession?.Session is { } s && s.SupportsAudioOpus)
                {
                    s.SetAudioEnabled(enabled);
                    UpdateAudioButtonState(_currentSession);
                }
            };
            _audioPopup.VolumeChanged += (percent, commit) =>
            {
                if (_currentSession?.Session is { } s && s.SupportsAudioOpus)
                {
                    s.SetAudioVolumePercent(percent, saveConfig: commit);
                    UpdateAudioButtonState(_currentSession);
                }
            };
            _audioPopup.BitrateSelected += kbps =>
            {
                if (_currentSession?.Session is { } s && s.SupportsAudioOpus)
                {
                    s.SetAudioBitrateKbps(kbps);
                    UpdateAudioButtonState(_currentSession);
                }
            };
        }

        _audioPopup.SyncState(sess.AudioEnabled, sess.AudioVolumePercent, sess.AudioBitrateKbps, sess.IsUdpTransport);
        _audioPopup.ShowAnchored(_btnAudioToggle);
    }

    private void UpdateAudioButtonState(SessionTabItem? item)
    {
        var sess = item?.Session;
        bool supported = sess?.SupportsAudioOpus ?? false;
        bool enabled = supported && sess!.AudioEnabled && sess.AudioVolumePercent > 0;

        Color iconColor = !supported
            ? Theme.TextSecondary
            : (enabled ? Theme.Success : Theme.TextSecondary);
        var prevImg = _btnAudioToggle.Image;
        _btnAudioToggle.Image = VectorIcons.CreateAudioBitmap(16, 16, iconColor, muted: !enabled);
        prevImg?.Dispose();

        _btnAudioToggle.Enabled = supported || sess == null;
        _btnAudioToggle.BackColor = enabled ? Color.FromArgb(20, 50, 35) : Theme.SurfaceElevated;

        if (sess == null)
        {
            _sessionToolTip.SetToolTip(_btnAudioToggle, "遠端系統音效（點擊開啟音量滑桿與音質控制）");
        }
        else if (!supported)
        {
            _sessionToolTip.SetToolTip(_btnAudioToggle, "遠端系統音效：對方主機尚未啟用或版本不支援音訊串流");
        }
        else if (enabled)
        {
            _sessionToolTip.SetToolTip(_btnAudioToggle, $"遠端系統音效：開啟 ({sess.AudioBitrateKbps} kbps · 音量 {sess.AudioVolumePercent}%)\n點擊開啟音量滑桿、靜音與音質面板");
        }
        else
        {
            _sessionToolTip.SetToolTip(_btnAudioToggle, "遠端系統音效：已靜音 (0 頻寬消耗)\n點擊開啟音量滑桿與音效開關");
        }
    }

    private void SwitchToHomeTab()
    {
        ExitFullscreen();
        if (!_isConnecting)
        {
            CloseConnectingDialog();
        }
        _currentSession = null;

        foreach (var item in _sessionTabs)
        {
            item.TabButton.BackColor = Theme.Surface;
            item.TabButton.ForeColor = Theme.TextSecondary;
            item.TabButton.FlatAppearance.BorderColor = Theme.Border;
        }

        _pnlHomeView.Visible = true;
        _pnlSessionView.Visible = false;
        _pnlHomeView.BringToFront();

        UpdateHeaderLayout();

        _inputRemoteAddress.FocusInput();
        RefreshDeviceCards();
        TriggerRemoteStatusRefreshIfDue(TimeSpan.FromSeconds(3));
    }

    private void SwitchToSessionTab(SessionTabItem item)
    {
        if (!_isConnecting && _reconnectingTabItem != null && !ReferenceEquals(_reconnectingTabItem, item))
        {
            CloseConnectingDialog();
        }
        _currentSession = item;

        foreach (var s in _sessionTabs)
        {
            bool active = s == item;
            s.TabButton.BackColor = active ? Theme.SurfaceElevated : Theme.Surface;
            s.TabButton.ForeColor = active ? Theme.Accent : Theme.TextSecondary;
            s.TabButton.FlatAppearance.BorderColor = active ? Theme.Accent : Theme.Border;
        }

        _lblSessionTitle.Text = $"{item.Title} ({AppConfig.FormatId(item.Session.HostDeviceId)})";
        _lblSessionToolbarInfo.Text = $"● 端對端加密 · {item.Title}";
        UpdateSessionMetrics(item);
        UpdateRemoteControlsBar(item);

        _pnlSessionCanvasContainer.Controls.Clear();
        _pnlSessionCanvasContainer.Controls.Add(item.Canvas);
        item.Canvas.Dock = DockStyle.Fill;

        _pnlSessionView.Visible = true;
        _pnlHomeView.Visible = false;
        _pnlSessionView.BringToFront();

        UpdateHeaderLayout();
        UpdateSessionToolbarLayout();

        item.Canvas.Focus();
    }

    private void UpdateSessionMetrics(SessionTabItem item)
    {
        var t = item.Session.CurrentTelemetry;
        int displayRtt = t != null
            ? Math.Max(0, (int)Math.Round(t.RttMs > 0 ? t.RttMs : item.Session.CurrentRttMs))
            : Math.Max(0, item.Session.CurrentRttMs);

        // 僅對使用者顯示延遲數值；解析度、FPS、頻寬、傳輸模式與品質統計只寫入系統 Log
        string badgeText = $"● {displayRtt}ms";
        Color badgeColor = displayRtt < 50 ? Theme.Success : (displayRtt < 100 ? Theme.Warning : Theme.Danger);
        string badgeTip = $"目前連線延遲：{displayRtt} ms";

        if (!string.Equals(_lastBadgeText, badgeText, StringComparison.Ordinal))
        {
            _lastBadgeText = badgeText;
            _lblSessionStatusBadge.Text = badgeText;
        }
        if (_lastBadgeColor != badgeColor)
        {
            _lastBadgeColor = badgeColor;
            _lblSessionStatusBadge.ForeColor = badgeColor;
        }
        if (!string.Equals(_lastBadgeTip, badgeTip, StringComparison.Ordinal))
        {
            _lastBadgeTip = badgeTip;
            _sessionToolTip.SetToolTip(_lblSessionStatusBadge, badgeTip);
        }
        if (!_titleTooltipCleared)
        {
            _titleTooltipCleared = true;
            _sessionToolTip.SetToolTip(_lblSessionTitle, string.Empty);
        }
    }

    private void UpdateRemoteControlsBar(SessionTabItem item)
    {
        _pnlMonitors.SuspendLayout();
        _pnlMonitors.Controls.Clear();

        var monitorList = item.Monitors.Count > 0 ? item.Monitors : (item.Session?.Monitors ?? new List<MonitorInfo>());
        if (monitorList.Count == 0)
        {
            var btn = CreateMonitorButton("1", true, "螢幕 1 (主顯示器)");
            _pnlMonitors.Controls.Add(btn);
        }
        else
        {
            for (int i = 0; i < monitorList.Count; i++)
            {
                var m = monitorList[i];
                int displayNumber = (m.Number > 0 && m.Number <= monitorList.Count) ? m.Number : (i + 1);
                bool isActive = (m.DeviceName == item.SelectedMonitor) || (string.IsNullOrEmpty(item.SelectedMonitor) && m.Primary);
                string tip = $"切換至螢幕 {displayNumber}{(m.Primary ? " [主螢幕]" : "")} ({m.Width}×{m.Height})";
                var btn = CreateMonitorButton(displayNumber.ToString(), isActive, tip);
                string devName = m.DeviceName;
                btn.Click += (_, _) =>
                {
                    if (_currentSession == null) return;
                    _currentSession.SelectedMonitor = devName;
                    _currentSession.Session.SelectMonitor(devName);
                    UpdateRemoteControlsBar(_currentSession);
                };
                _pnlMonitors.Controls.Add(btn);
            }

            if (monitorList.Count > 1)
            {
                bool isAllActive = item.SelectedMonitor == Protocol.AllMonitors;
                var btnAll = CreateMonitorButton("全", isAllActive, "所有螢幕 (合併檢視)");
                btnAll.Click += (_, _) =>
                {
                    if (_currentSession == null) return;
                    _currentSession.SelectedMonitor = Protocol.AllMonitors;
                    _currentSession.Session.SelectMonitor(Protocol.AllMonitors);
                    UpdateRemoteControlsBar(_currentSession);
                };
                _pnlMonitors.Controls.Add(btnAll);
            }
        }

        _pnlMonitors.ResumeLayout(true);
        UpdateImeButtonState(item.ImeClient.Mode);
        UpdateAudioButtonState(item);
        UpdateHeaderLayout();
        UpdateSessionToolbarLayout();
    }

    private Button CreateMonitorButton(string label, bool isActive, string tooltip)
    {
        Color iconColor = isActive ? Color.White : Theme.TextSecondary;
        var btn = new Button
        {
            Image = VectorIcons.CreateMonitorNumberBitmap(24, 18, label, iconColor),
            ImageAlign = ContentAlignment.MiddleCenter,
            Size = new Size(34, 30),
            MinimumSize = new Size(34, 30),
            MaximumSize = new Size(34, 30),
            Margin = new Padding(0, 0, 4, 0),
            BackColor = isActive ? Theme.Primary : Theme.SurfaceElevated,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        btn.FlatAppearance.BorderColor = isActive ? Theme.Accent : Theme.Border;
        _sessionToolTip.SetToolTip(btn, tooltip);
        return btn;
    }

    private void OnToggleImeModeClick(object? sender, EventArgs e)
    {
        if (_currentSession == null) return;
        if (_currentSession.ImeClient.Mode == ImeSyncMode.Bound)
        {
            _currentSession.ImeClient.Mode = ImeSyncMode.Local;
            _currentSession.Session.SendImeMode(ImeSyncMode.Local);
            UpdateImeButtonState(ImeSyncMode.Local);
        }
        else
        {
            _currentSession.ImeClient.Mode = ImeSyncMode.Bound;
            _currentSession.Session.SendImeMode(ImeSyncMode.Bound);
            UpdateImeButtonState(ImeSyncMode.Bound);
        }
    }

    private void UpdateImeButtonState(ImeSyncMode mode)
    {
        _btnImeMode.Text = "⌨";
        if (mode == ImeSyncMode.Bound)
        {
            _btnImeMode.BackColor = Theme.Primary;
            _btnImeMode.ForeColor = Color.White;
            _sessionToolTip.SetToolTip(_btnImeMode, "雙向輸入法同步：開啟 (點擊切換為本機組字)");
        }
        else
        {
            _btnImeMode.BackColor = Theme.SurfaceElevated;
            _btnImeMode.ForeColor = Theme.TextSecondary;
            _sessionToolTip.SetToolTip(_btnImeMode, "雙向輸入法同步：已關閉 (點擊切換為雙向綁定)");
        }
    }

    private void OnSpecialKeysMenuClick(object? sender, EventArgs e)
    {
        if (_currentSession == null) return;
        var menu = new ContextMenuStrip { BackColor = Theme.SurfaceElevated, ForeColor = Theme.TextPrimary };
        menu.Items.Add("傳送 Ctrl+Alt+Del", null, (_, _) => _currentSession?.Session.SendSpecial(SpecialAction.CtrlAltDel));
        menu.Items.Add("開啟工作管理員 (Ctrl+Shift+Esc)", null, (_, _) => _currentSession?.Session.SendSpecial(SpecialAction.TaskManager));
        menu.Items.Add("鎖定遠端電腦 (Win+L)", null, (_, _) => _currentSession?.Session.SendSpecial(SpecialAction.LockScreen));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("切換遠端中/英 (Shift)", null, (_, _) =>
        {
            _currentSession?.Session.SendKey(0x10, 0x2A, KeyFlags.None);
            _currentSession?.Session.SendKey(0x10, 0x2A, KeyFlags.Up);
        });
        menu.Show(_btnSpecialKeys, new Point(0, _btnSpecialKeys.Height));
    }

    private void CloseSessionTab(SessionTabItem item)
    {
        ExitFullscreen();
        if (!_isConnecting && (_currentSession == item || ReferenceEquals(_reconnectingTabItem, item)))
        {
            CloseConnectingDialog();
        }
        try { item.Session.SendDisconnect(); } catch { }
        item.ImeClient.Dispose();
        item.Session.Dispose();

        _sessionTabs.Remove(item);
        _pnlHeaderTabs.Controls.Remove(item.TabButton);

        if (_currentSession == item)
        {
            SwitchToHomeTab();
        }
        else
        {
            UpdateHeaderLayout();
            if (_pnlHomeView.Visible)
            {
                RefreshDeviceCards();
            }
        }
    }

    private void SaveThumbnail(SessionTabItem item)
    {
        // 依據需求 4：設備代表圖片改採用設備桌面，不儲存螢幕截圖
    }

    private void CopyMyId()
    {
        Clipboard.SetText(_hostConfig.DeviceId);
        _btnCopyId.Text = "✓ Copied!";
        _btnCopyId.ForeColor = Theme.Success;

        var t = new System.Windows.Forms.Timer { Interval = 1500 };
        t.Tick += (_, _) =>
        {
            _btnCopyId.Text = "📋 Copy ID";
            _btnCopyId.ForeColor = Theme.TextPrimary;
            t.Stop();
            t.Dispose();
        };
        t.Start();
    }

    private void OpenSettingsDialog()
    {
        using var dlg = new SettingsForm(_hostConfig, _viewerConfig, () =>
        {
            RefreshDeviceCards();
            UpdateLocalNetworkInfo();
            InitSignalingClient();
            foreach (var tab in _sessionTabs)
            {
                tab.Canvas.FitToWindow = _viewerConfig.FitToWindow;
                tab.Session.SendVideoSettings(
                    _viewerConfig.Quality,
                    _viewerConfig.MaxFps,
                    _viewerConfig.Lossless,
                    _viewerConfig.ResolutionMode);
                tab.Session.SetAudioBitrateKbps(_viewerConfig.AudioBitrateKbps);
                tab.Session.SetAudioEnabled(_viewerConfig.EnableAudio);
            }
            if (_currentSession != null)
            {
                UpdateSessionMetrics(_currentSession);
                UpdateAudioButtonState(_currentSession);
            }
        }, _server.TrustStore, _server.Identity);
        dlg.ShowDialog(this);
    }

    private void InitSignalingClient()
    {
        SignalingClient? prevClient;
        CancellationTokenSource? prevCts;
        SignalingClient? newClient = null;
        CancellationTokenSource? newCts = null;
        long epoch;

        lock (_signalingInitLock)
        {
            epoch = Interlocked.Increment(ref _signalingInitEpoch);
            prevCts = Interlocked.Exchange(ref _signalingInitCts, null);
            prevClient = Interlocked.Exchange(ref _signalingClient, null);

            if (!string.IsNullOrWhiteSpace(_hostConfig.SignalingServerUrl))
            {
                newCts = new CancellationTokenSource();
                newClient = new SignalingClient(_hostConfig.SignalingServerUrl, _server.Identity)
                {
                    TcpPort = _hostConfig.TcpPort
                };
                newClient.UpdateNoticeReceived += OnSignalingUpdateNoticeReceived;
                _signalingInitCts = newCts;
                _signalingClient = newClient;
            }
            else
            {
                _server.SetSignalingClient(null);
            }
        }

        if (prevCts != null)
        {
            try { prevCts.Cancel(); } catch { }
            try { prevCts.Dispose(); } catch { }
        }
        prevClient?.Dispose();

        if (newClient != null && newCts != null)
        {
            var ct = newCts.Token;
            var client = newClient;
            _ = Task.Run(async () =>
            {
                try
                {
                    if (ct.IsCancellationRequested || Volatile.Read(ref _signalingInitEpoch) != epoch || IsDisposed)
                        return;

                    await client.CheckServerVersionAsync(ct).ConfigureAwait(false);

                    if (ct.IsCancellationRequested || Volatile.Read(ref _signalingInitEpoch) != epoch || IsDisposed)
                        return;

                    bool registered = await client.RegisterAsync(ct).ConfigureAwait(false);
                    if (!registered && client.LastUpgradeNotice?.IsMandatory != true)
                    {
                        await Task.Delay(1500, ct).ConfigureAwait(false);
                        if (ct.IsCancellationRequested || Volatile.Read(ref _signalingInitEpoch) != epoch || IsDisposed)
                            return;
                        await client.RegisterAsync(ct).ConfigureAwait(false);
                    }

                    lock (_signalingInitLock)
                    {
                        if (ct.IsCancellationRequested ||
                            Volatile.Read(ref _signalingInitEpoch) != epoch ||
                            !ReferenceEquals(_signalingClient, client) ||
                            IsDisposed)
                        {
                            return;
                        }

                        client.StartHeartbeatLoop();
                        _server.SetSignalingClient(client);
                    }
                }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException) { }
                catch (Exception ex)
                {
                    Log.Warn($"無法註冊至 Signaling Server: {ex.Message}");
                }
            }, ct);
        }

        TriggerRemoteStatusRefreshIfDue(TimeSpan.Zero);
    }

    private void OpenHistoryDialog()
    {
        using var dlg = new ConnectionHistoryForm(_viewerConfig, id => DoConnect(id), () => RefreshDeviceCards());
        dlg.ShowDialog(this);
    }

    private void UpdateLocalNetworkInfo()
    {
        var ips = LanDiscovery.LocalIPv4().Select(x => x.ip.ToString()).ToList();
        string ipStr = ips.Count > 0 ? string.Join(", ", ips) : "127.0.0.1";
        string info = $"【本機伺服端狀態】\n• 監聽連接埠：Port {_hostConfig.TcpPort}\n• 本機 IP 位址：{ipStr}\n• 本機名稱：{Environment.MachineName}\n• 服務狀態：已就緒 (隨時可接受遠端連線)";
        _lblHomeStatusBadge.Text = "● 服務就緒";
        _lblMyStatus.Text = ips.Count > 0
            ? $"● 服務就緒  •  Port {_hostConfig.TcpPort}  •  IP: {string.Join(", ", ips)}"
            : $"● 服務就緒  •  Port {_hostConfig.TcpPort}";
        _sessionToolTip.SetToolTip(_lblHomeStatusBadge, info);
        _sessionToolTip.SetToolTip(_lblMyStatus, info);
    }

    internal DeviceOnlineStatusTracker StatusTrackerForTest => _statusTracker;
    internal ViewerConfig ViewerConfigForTest => _viewerConfig;
    internal void SetSignalingClientForTest(SignalingClient? client)
    {
        CancellationTokenSource? prevCts;
        SignalingClient? prevClient = null;
        lock (_signalingInitLock)
        {
            Interlocked.Increment(ref _signalingInitEpoch);
            prevCts = Interlocked.Exchange(ref _signalingInitCts, null);
            if (!ReferenceEquals(_signalingClient, client))
            {
                prevClient = _signalingClient;
                _signalingClient = client;
            }
        }
        if (prevCts != null)
        {
            try { prevCts.Cancel(); } catch { }
            try { prevCts.Dispose(); } catch { }
        }
        prevClient?.Dispose();
    }
    internal void RefreshDeviceCardsForTest() => RefreshDeviceCards();
    internal IReadOnlyList<DeviceThumbnailCard> GetVisibleDeviceCardsForTest() =>
        _pnlDevicesGrid.Controls.OfType<DeviceThumbnailCard>().ToList();

    internal async Task<bool> RefreshRemoteDeviceStatusesOnceForTestAsync(CancellationToken ct = default)
    {
        var entries = BuildTrackedEntriesSnapshot();
        var lanDevices = _discovery.Devices;
        bool changed = await _statusTracker.RefreshRemoteStatusesAsync(
            _signalingClient, entries, lanDevices, _hostConfig.DeviceId, ct: ct).ConfigureAwait(false);
        if (!IsDisposed && IsHandleCreated)
        {
            void UpdateUi()
            {
                if (!IsDisposed) RefreshDeviceCards();
            }
            if (InvokeRequired) Invoke(UpdateUi);
            else UpdateUi();
        }
        return changed;
    }

    private List<RecentEntry> BuildTrackedEntriesSnapshot() =>
        _viewerConfig.GetRecent()
            .Concat(_viewerConfig.GetFavorites())
            .Select(e => new RecentEntry
            {
                Key = e.Key,
                DeviceId = e.DeviceId,
                LastAddress = e.LastAddress
            })
            .ToList();

    private void TriggerRemoteStatusRefreshIfDue(TimeSpan minInterval)
    {
        if (Volatile.Read(ref _ownedResourcesDisposed) != 0 || IsDisposed || Disposing) return;
        bool cancelRequested;
        CancellationToken ct;
        try
        {
            cancelRequested = _statusPollCts.IsCancellationRequested;
            if (cancelRequested) return;
            ct = _statusPollCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        DateTime nowUtc = DateTime.UtcNow;
        if (nowUtc - _lastRemoteStatusPollUtc < minInterval) return;

        var client = _signalingClient;
        var entries = BuildTrackedEntriesSnapshot();
        if (client != null && entries.Count == 0) return;

        if (Interlocked.CompareExchange(ref _remotePollInFlight, 1, 0) != 0) return;
        _lastRemoteStatusPollUtc = nowUtc;

        var lanDevices = _discovery.Devices;

        _ = Task.Run(async () =>
        {
            try
            {
                bool changed = await _statusTracker.RefreshRemoteStatusesAsync(
                    client, entries, lanDevices, _hostConfig.DeviceId, ct: ct).ConfigureAwait(false);
                if (changed && !IsDisposed && IsHandleCreated)
                {
                    BeginInvoke(() =>
                    {
                        if (!IsDisposed && _pnlHomeView.Visible) RefreshDeviceCards();
                    });
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Warn($"[MainForm] 背景更新遠端設備在線狀態失敗: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _remotePollInFlight, 0);
            }
        });
    }

    private bool IsEntryInActiveSession(RecentEntry entry) =>
        _sessionTabs.Any(s =>
            s.Session.IsConnected &&
            (string.Equals(s.Key, entry.Key, StringComparison.OrdinalIgnoreCase) ||
             (!string.IsNullOrEmpty(entry.DeviceId) &&
              (string.Equals(s.Session.HostDeviceId, entry.DeviceId, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(s.Key, entry.DeviceId, StringComparison.OrdinalIgnoreCase))) ||
             (!string.IsNullOrEmpty(entry.LastAddress) &&
              string.Equals(s.Key, entry.LastAddress, StringComparison.OrdinalIgnoreCase))));

    private static bool CanUpdateCardsInPlace(Control.ControlCollection controls, IReadOnlyList<DeviceThumbnailCard> existingCards, IReadOnlyList<RecentEntry> entries)
    {
        if (entries.Count == 0 || existingCards.Count != entries.Count || controls.Count != existingCards.Count)
        {
            return false;
        }
        for (int i = 0; i < entries.Count; i++)
        {
            if (!existingCards[i].MatchesRenderedState(entries[i])) return false;
        }
        return true;
    }

    private void ClearDeviceCardsAndDispose()
    {
        var oldCards = _pnlDevicesGrid.Controls.OfType<DeviceThumbnailCard>().ToList();
        _pnlDevicesGrid.Controls.Clear();
        foreach (var card in oldCards)
        {
            card.Dispose();
        }
    }

    private void RefreshDeviceCards()
    {
        var recent = _viewerConfig.GetRecent();
        var favs = _viewerConfig.GetFavorites();

        var allLanDevices = _discovery.Devices;
        var lanDiscovered = allLanDevices
            .Where(d => d.LastSeen != DateTime.MinValue &&
                        !NetworkHelper.IsSelfTarget(d.Id, _hostConfig.DeviceId, _viewerConfig.ViewerId) &&
                        !NetworkHelper.IsSelfTarget(d.Address.ToString(), _hostConfig.DeviceId, _viewerConfig.ViewerId) &&
                        (DateTime.Now - d.LastSeen < TimeSpan.FromSeconds(30)))
            .OrderByDescending(d => d.LastSeen)
            .ToList();

        _tabsDevices.UpdateCounts(recent.Count, favs.Count, lanDiscovered.Count);

        List<RecentEntry> list;
        if (_tabsDevices.SelectedIndex == 0)
        {
            list = recent;
        }
        else if (_tabsDevices.SelectedIndex == 1)
        {
            list = favs;
        }
        else
        {
            list = lanDiscovered.Select(d =>
            {
                var existing = _viewerConfig.Recent.FirstOrDefault(r => r.DeviceId == d.Id || r.Key == d.Id);
                string? thumbPath = existing?.ThumbnailPath;
                if (string.IsNullOrEmpty(thumbPath) || !File.Exists(thumbPath))
                {
                    string candidate = Path.Combine(AppConfig.DataDirectory, "thumbnails", $"{d.Id}.jpg");
                    if (File.Exists(candidate)) thumbPath = candidate;
                }
                return new RecentEntry
                {
                    Key = d.Id,
                    DeviceId = d.Id,
                    Name = !string.IsNullOrEmpty(d.Name) ? d.Name : (!string.IsNullOrEmpty(d.User) ? d.User : d.Id),
                    LastAddress = d.Address.ToString(),
                    Port = d.Port,
                    LastUsed = d.LastSeen,
                    IsFavorite = existing?.IsFavorite ?? false,
                    ThumbnailPath = thumbPath
                };
            }).ToList();
        }

        if (list.Count == 0)
        {
            _lblDevicesEmpty.Text = _tabsDevices.SelectedIndex switch
            {
                0 => "尚無連線紀錄。請在上方輸入遠端設備 ID 或 IP 進行連線。",
                1 => "尚無我的最愛設備。可在連線紀錄或區域網設備卡片上按右鍵加入我的最愛。",
                _ => "區域網路內目前未發現其他 RemoteDesk 設備。\n請確認其他電腦已開啟 RemoteDesk 並連上同一網路。"
            };
            if (!_pnlDevicesGrid.Controls.Contains(_lblDevicesEmpty) || _pnlDevicesGrid.Controls.Count != 1)
            {
                ClearDeviceCardsAndDispose();
                _lblDevicesEmpty.Visible = true;
                _pnlDevicesGrid.Controls.Add(_lblDevicesEmpty);
            }
            else
            {
                _lblDevicesEmpty.Visible = true;
            }
            return;
        }

        DateTime nowLocal = DateTime.Now;
        DateTime nowUtc = DateTime.UtcNow;
        var statuses = list
            .Select(entry => _statusTracker.IsDeviceOnline(
                entry,
                IsEntryInActiveSession(entry),
                allLanDevices,
                _hostConfig.DeviceId,
                nowLocal,
                nowUtc))
            .ToArray();

        var existingCards = _pnlDevicesGrid.Controls.OfType<DeviceThumbnailCard>().ToList();
        if (CanUpdateCardsInPlace(_pnlDevicesGrid.Controls, existingCards, list))
        {
            for (int i = 0; i < existingCards.Count; i++)
            {
                existingCards[i].IsOnline = statuses[i];
            }
            return;
        }

        _pnlDevicesGrid.SuspendLayout();
        try
        {
            ClearDeviceCardsAndDispose();
            _lblDevicesEmpty.Visible = false;
            for (int i = 0; i < list.Count; i++)
            {
                var entry = list[i];
                var card = new DeviceThumbnailCard(
                    entry,
                    statuses[i],
                    id => DoConnect(id),
                    key =>
                    {
                        _viewerConfig.ToggleFavorite(key);
                        RefreshDeviceCards();
                    },
                    key =>
                    {
                        _viewerConfig.RemoveRecent(key);
                        RefreshDeviceCards();
                    },
                    (key, newName) =>
                    {
                        var item = _viewerConfig.Recent.FirstOrDefault(x => x.Key == key || x.DeviceId == key);
                        if (item != null)
                        {
                            item.Name = string.IsNullOrWhiteSpace(newName) ? null : newName.Trim();
                            _viewerConfig.Save();
                            RefreshDeviceCards();
                        }
                    });

                _pnlDevicesGrid.Controls.Add(card);
            }
        }
        finally
        {
            _pnlDevicesGrid.ResumeLayout(true);
        }
    }

    private async void DoConnect(string target)
    {
        if (_isConnecting)
        {
            return;
        }

        string clean = target.Replace(" ", "").Trim();
        if (string.IsNullOrEmpty(clean))
        {
            ShowStatusNotice("請輸入 9 位數裝置 ID 或 IP 位址", isError: false);
            return;
        }

        if (NetworkHelper.IsSelfTarget(clean, _hostConfig.DeviceId, _viewerConfig.ViewerId))
        {
            ShowStatusNotice("不可連線至本機自己", isError: false);
            return;
        }

        var existingSession = _sessionTabs.FirstOrDefault(s => s.Key == clean || s.Session.HostDeviceId == clean);
        if (existingSession != null)
        {
            SwitchToSessionTab(existingSession);
            return;
        }

        _isConnecting = true;
        HideStatusNotice();
        _inputRemoteAddress.IsLoading = true;

        _connectingCts = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = _connectingCts.Token;
        var connectingDlg = ShowConnectingDialog(clean, "正在準備連線…");

        ViewerSession? session = null;
        ConnectPasswordDialog? activePwdDlg = null;
        void CloseActivePwdDialog()
        {
            var pwdDlgToClose = activePwdDlg;
            activePwdDlg = null;
            if (pwdDlgToClose != null && !pwdDlgToClose.IsDisposed)
            {
                try { pwdDlgToClose.Close(); } catch { }
                try { pwdDlgToClose.Dispose(); } catch { }
            }
        }
        try
        {
            string? savedPwd = _viewerConfig.GetSavedPassword(clean);
            string? pwd = savedPwd;
            bool forceInteractive = false;
            string? errorHint = null;

            while (true)
            {
                CloseActivePwdDialog();
                session?.Dispose();
                session = new ViewerSession(clean, _viewerConfig, _discovery, _hostConfig.DeviceId, identity: null, signalingClient: _signalingClient);
                var currentSession = session;

                currentSession.ConnectionProgressChanged += phase => SafeUiInvoke(() =>
                {
                    if (!IsDisposed && ReferenceEquals(_connectingDialog, connectingDlg) && !connectingDlg.IsDisposed)
                    {
                        connectingDlg.UpdatePhase(phase);
                    }
                });

                bool promptAcceptedBeforeShow = false;
                object pwdDlgSync = new();
                currentSession.PasswordPromptHandler = ctx =>
                {
                    var tcs = new TaskCompletionSource();
                    ctx.CloseDialogOnRemoteAccepted = () =>
                    {
                        lock (pwdDlgSync) { promptAcceptedBeforeShow = true; }
                        activePwdDlg?.RemoteAccepted();
                    };

                    ctx.ShowErrorMessage = err =>
                    {
                        SafeUiInvoke(() =>
                        {
                            if (!connectingDlg.IsDisposed && connectingDlg.Visible)
                            {
                                connectingDlg.Hide();
                            }
                            if (activePwdDlg != null && !activePwdDlg.IsDisposed)
                            {
                                activePwdDlg.SetErrorMessage(err);
                                if (!activePwdDlg.Visible)
                                {
                                    activePwdDlg.Show(this);
                                }
                            }
                        });
                    };

                    BeginInvoke(() =>
                    {
                        lock (pwdDlgSync)
                        {
                            if (promptAcceptedBeforeShow || IsDisposed || token.IsCancellationRequested)
                            {
                                tcs.TrySetResult();
                                return;
                            }
                        }

                        // Non-overlap: hide ConnectingDialog BEFORE showing ConnectPasswordDialog
                        if (!connectingDlg.IsDisposed && connectingDlg.Visible)
                        {
                            connectingDlg.Hide();
                        }

                        string hostDisplayName = !string.IsNullOrEmpty(ctx.HostDisplayName) ? ctx.HostDisplayName : clean;
                        activePwdDlg = new ConnectPasswordDialog(hostDisplayName, ctx.HostDeviceId, prefilledPassword: null, allowInteractive: false, errorMessage: ctx.InitialError);

                        activePwdDlg.PasswordSubmitted += async (enteredPwd, remember) =>
                        {
                            var dlgToHide = activePwdDlg;
                            if (dlgToHide != null && !dlgToHide.IsDisposed && dlgToHide.Visible)
                            {
                                dlgToHide.Hide();
                            }
                            if (!connectingDlg.IsDisposed && (_connectingCts == null || !_connectingCts.IsCancellationRequested))
                            {
                                connectingDlg.UpdatePhase("正在驗證連線密碼…");
                                if (!connectingDlg.Visible && IsHandleCreated && !IsDisposed)
                                {
                                    connectingDlg.Show(this);
                                }
                            }
                            try
                            {
                                await ctx.SubmitPasswordAsync(enteredPwd, remember).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                Log.Warn($"[MainForm] 傳送連線密碼失敗: {ex.Message}");
                            }
                        };

                        activePwdDlg.FormClosed += (_, _) =>
                        {
                            if (activePwdDlg != null && !activePwdDlg.WasRemoteAccepted && activePwdDlg.DialogResult == DialogResult.Cancel)
                            {
                                _connectingCts?.Cancel();
                            }
                            activePwdDlg = null;
                            tcs.TrySetResult();
                        };

                        activePwdDlg.Show(this);
                    });
                    return tcs.Task;
                };

                try
                {
                    await currentSession.ConnectAsync(pwd, token, forceInteractive).ConfigureAwait(true);
                    CloseActivePwdDialog();
                    if (currentSession.HostDeviceId == _hostConfig.DeviceId || currentSession.HostDeviceId == _viewerConfig.ViewerId)
                    {
                        currentSession.Dispose();
                        CloseConnectingDialog();
                        ShowStatusNotice("不可連線至本機自己", isError: false);
                        return;
                    }
                    break; // 身份驗證通過，連線建立完成
                }
                catch (UnauthorizedAccessException ex)
                {
                    CloseActivePwdDialog();
                    if (!connectingDlg.IsDisposed && connectingDlg.Visible)
                    {
                        connectingDlg.Hide();
                    }
                    if (currentSession.ClearedStaleSavedPassword)
                    {
                        _viewerConfig.Save();
                    }

                    if (ex is NeedPasswordException)
                    {
                        string hostDisplayName = !string.IsNullOrEmpty(currentSession.HostDeviceName)
                            ? currentSession.HostDeviceName
                            : clean;

                        errorHint = ex.Message;

                        using var pwdDlg = new ConnectPasswordDialog(
                            hostDisplayName,
                            clean,
                            pwd,
                            allowInteractive: false,
                            errorHint);

                        if (pwdDlg.ShowDialog(this) == DialogResult.OK)
                        {
                            forceInteractive = false;
                            pwd = pwdDlg.Password;
                            if (pwdDlg.RememberPassword)
                            {
                                _viewerConfig.RememberPassword(clean, pwd);
                                _viewerConfig.Save();
                            }
                            else
                            {
                                _viewerConfig.RememberPassword(clean, null);
                                _viewerConfig.Save();
                            }

                            connectingDlg = ShowConnectingDialog(clean, "正在驗證連線密碼…");
                            continue;
                        }

                        currentSession.Dispose();
                        CloseConnectingDialog();
                        return;
                    }

                    currentSession.Dispose();
                    CloseConnectingDialog();
                    ShowStatusNotice($"連線未獲核准：{FormatSingleLineNotice(ex.Message, 24)}", isError: true, title: "連線遭拒", detailToolTip: ex.Message);
                    return;
                }
            }

            // 連線成功，先關閉連線等待視窗，再記錄到最近連線
            CloseConnectingDialog();
            string? directAddr = DeviceOnlineStatusTracker.IsValidDeviceId(clean) ? null : clean;
            _viewerConfig.TouchRecent(clean, session.HostDeviceId, session.HostDeviceName, directAddr, Protocol.DefaultTcpPort);
            _viewerConfig.Save();

            // 建立畫布與輸入法客戶端
            var canvas = new DesktopCanvas(session) { Dock = DockStyle.Fill };
            _ = new BorderHitTestFilter(canvas, this);
            var imeClient = new ImeSyncClient(canvas, s => session.SendImeSet(s), t => session.SendText(t));

            var tabItem = new SessionTabItem
            {
                Key = clean,
                Title = string.IsNullOrEmpty(session.HostDeviceName) ? clean : session.HostDeviceName,
                Session = session,
                Canvas = canvas,
                ImeClient = imeClient,
                SelectedMonitor = session.SelectedMonitor,
                Monitors = session.Monitors != null ? new List<MonitorInfo>(session.Monitors) : new List<MonitorInfo>(),
                LastFpsTime = Environment.TickCount64
            };

            // 建立頂部工作階段標籤
            var tabBtn = CreateNavTabButton($"🖥️ {tabItem.Title} ✕", isActive: false);
            tabBtn.Click += (_, _) =>
            {
                var pt = tabBtn.PointToClient(Cursor.Position);
                if (pt.X >= tabBtn.Width - 28)
                {
                    CloseSessionTab(tabItem);
                }
                else
                {
                    SwitchToSessionTab(tabItem);
                }
            };
            tabItem.TabButton = tabBtn;

            _sessionTabs.Add(tabItem);
            _pnlHeaderTabs.Controls.Add(tabBtn);

            // 註冊 Session 事件
            session.ResolutionChanged += (w, h) =>
            {
                BeginInvoke(() =>
                {
                    canvas.RecalculateLayout();
                    canvas.Invalidate();
                    if (_currentSession == tabItem) UpdateSessionMetrics(tabItem);
                });
            };

            session.StreamConfigChanged += (origW, origH, streamW, streamH, level, mode, reason) =>
            {
                BeginInvoke(() =>
                {
                    canvas.RecalculateLayout();
                    canvas.Invalidate();
                    if (_currentSession == tabItem) UpdateSessionMetrics(tabItem);
                });
            };

            session.TelemetryUpdated += _ =>
            {
                if (_currentSession == tabItem)
                {
                    BeginInvoke(() => UpdateSessionMetrics(tabItem));
                }
            };

            session.FrameReceived += (rect, seq) =>
            {
                tabItem.FrameCount++;
                long now = Environment.TickCount64;
                if (now - tabItem.LastFpsTime >= 1000)
                {
                    tabItem.Fps = (int)(tabItem.FrameCount * 1000.0f / (now - tabItem.LastFpsTime));
                    tabItem.FrameCount = 0;
                    tabItem.LastFpsTime = now;
                    if (_currentSession == tabItem)
                    {
                        BeginInvoke(() => UpdateSessionMetrics(tabItem));
                    }
                }

                if (!rect.IsEmpty)
                {
                    BeginInvoke(() => canvas.InvalidateRemoteRect(rect));
                }
            };

            session.MonitorsUpdated += (monitors, sel) =>
            {
                tabItem.Monitors = new List<MonitorInfo>(monitors);
                tabItem.SelectedMonitor = sel;
                if (_currentSession == tabItem)
                {
                    BeginInvoke(() => UpdateRemoteControlsBar(tabItem));
                }
            };

            if (session.Monitors != null && session.Monitors.Count > 0)
            {
                tabItem.Monitors = new List<MonitorInfo>(session.Monitors);
            }

            session.CursorShapeChanged += cur => BeginInvoke(() => canvas.SetRemoteCursor(cur));
            session.ImeStateReceived += state => imeClient.OnRemoteImeStateReceived(state);
            session.CaretReceived += (cx, cy, ch) => imeClient.UpdateCaretPosition(cx, cy, ch);
            session.ClipboardReceived += text =>
            {
                if (string.IsNullOrEmpty(text) || !_viewerConfig.SyncClipboard) return;
                var hash = ComputeClipboardSha256(text);
                Volatile.Write(ref _lastRemoteClipboardSha256, hash);
                BeginInvoke(() =>
                {
                    try
                    {
                        _clipboardUpdating = true;
                        _lastRemoteClipboardSha256 = hash;
                        Clipboard.SetText(text);
                    }
                    catch { }
                    finally { _clipboardUpdating = false; }
                });
            };

            session.RttUpdated += ms =>
            {
                if (_currentSession == tabItem)
                {
                    BeginInvoke(() => UpdateSessionMetrics(tabItem));
                }
            };

            session.AudioStateChanged += _ =>
            {
                if (_currentSession == tabItem && !IsDisposed && IsHandleCreated)
                {
                    BeginInvoke(() => UpdateAudioButtonState(tabItem));
                }
            };

            session.WallpaperReceived += bytes =>
            {
                try
                {
                    var thumbDir = Path.Combine(AppConfig.DataDirectory, "thumbnails");
                    Directory.CreateDirectory(thumbDir);
                    string hostId = !string.IsNullOrEmpty(session.HostDeviceId) ? session.HostDeviceId : clean;
                    string safeKey = hostId.Replace(":", "_").Replace("/", "_").Replace("\\", "_");
                    string thumbPath = Path.Combine(thumbDir, $"{safeKey}.jpg");
                    File.WriteAllBytes(thumbPath, bytes);
                    _viewerConfig.UpdateThumbnail(clean, session.HostDeviceId, thumbPath);
                    ScheduleDeviceCardsRefresh();
                }
                catch { }
            };

            session.Reconnecting += (attempt, maxAttempts, _) => SafeUiInvoke(() =>
            {
                if (_currentSession == tabItem && !_isConnecting && !IsDisposed && _sessionTabs.Contains(tabItem))
                {
                    ShowConnectingDialog(
                        tabItem.Title,
                        $"連線中斷，正在嘗試第 {attempt}/{maxAttempts} 次重連…",
                        onCancel: () =>
                        {
                            CloseConnectingDialog();
                            if (_sessionTabs.Contains(tabItem))
                            {
                                CloseSessionTab(tabItem);
                            }
                            else
                            {
                                try { tabItem.Session.Dispose(); } catch { }
                            }
                        },
                        reconnectTab: tabItem);
                }
            });

            session.Reconnected += () => SafeUiInvoke(() =>
            {
                if (!_isConnecting && ReferenceEquals(_reconnectingTabItem, tabItem))
                {
                    CloseConnectingDialog();
                }
            });

            session.Disconnected += reason => BeginInvoke(() =>
            {
                ExitFullscreen();
                if (_sessionTabs.Contains(tabItem))
                {
                    CloseSessionTab(tabItem);
                }
            });

            _inputRemoteAddress.TextValue = "";
            SwitchToSessionTab(tabItem);
        }
        catch (OperationCanceledException)
        {
            CloseActivePwdDialog();
            session?.Dispose();
            // 使用者手動取消連線，不彈出錯誤對話盒
        }
        catch (Exception ex)
        {
            CloseActivePwdDialog();
            session?.Dispose();
            if (_connectingCts == null || !_connectingCts.IsCancellationRequested)
            {
                CloseConnectingDialog();
                ShowStatusNotice(FormatConnectFailureNotice(ex), isError: true, title: "連線失敗", detailToolTip: ex.Message);
            }
        }
        finally
        {
            CloseActivePwdDialog();
            CloseConnectingDialog();
            _inputRemoteAddress.IsLoading = false;
            _isConnecting = false;
            _connectingCts?.Dispose();
            _connectingCts = null;
        }
    }

    private ConnectingDialog ShowConnectingDialog(
        string target,
        string initialPhase = "正在建立安全連線…",
        Action? onCancel = null,
        SessionTabItem? reconnectTab = null)
    {
        _connectingCancelAction = onCancel ?? (() => _connectingCts?.Cancel());
        _reconnectingTabItem = reconnectTab;

        if (_connectingDialog != null && !_connectingDialog.IsDisposed)
        {
            _connectingDialog.UpdateTarget(target);
            _connectingDialog.UpdatePhase(initialPhase);
            if (!_connectingDialog.Visible && IsHandleCreated && !IsDisposed)
            {
                _connectingDialog.Show(this);
            }
            return _connectingDialog;
        }

        var dlg = new ConnectingDialog(target, initialPhase);
        dlg.CancelRequested += () => _connectingCancelAction?.Invoke();
        _connectingDialog = dlg;
        if (IsHandleCreated && !IsDisposed)
        {
            dlg.Show(this);
        }
        return dlg;
    }

    private void CloseConnectingDialog()
    {
        _connectingCancelAction = null;
        _reconnectingTabItem = null;
        var dlg = _connectingDialog;
        _connectingDialog = null;
        dlg?.CloseAndDispose();
    }

    internal static string FormatSingleLineNotice(string? raw, int maxChars = 34)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string firstLine = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        while (firstLine.Contains("  ", StringComparison.Ordinal))
            firstLine = firstLine.Replace("  ", " ", StringComparison.Ordinal);
        if (firstLine.Length > maxChars && maxChars > 3)
            return firstLine[..(maxChars - 1)].TrimEnd('：', ':', '，', ',', '。', ' ') + "…";
        return firstLine;
    }

    internal static string FormatConnectFailureNotice(Exception ex)
    {
        if (ex is TimeoutException)
            return "連線逾時，請確認目標裝置已上線";

        string raw = ex.Message ?? "";
        if (raw.Contains("離線", StringComparison.Ordinal))
            return "對方裝置目前離線";
        if (raw.Contains("找不到裝置", StringComparison.Ordinal))
            return "找不到此裝置 ID，請確認後重試";
        if (raw.Contains("外網 P2P", StringComparison.Ordinal) || raw.Contains("打洞", StringComparison.Ordinal))
            return "外網 P2P 連線失敗，請檢查雙端網路";
        if (raw.Contains("建立工作階段失敗", StringComparison.Ordinal) || raw.Contains("Signaling", StringComparison.OrdinalIgnoreCase))
            return "無法連線至協調伺服器，請稍後再試";
        if (raw.Contains("本機自己", StringComparison.Ordinal))
            return "不可連線至本機自己";
        if (raw.Contains("禁止使用主機名稱", StringComparison.Ordinal))
            return "請輸入 9 位數裝置 ID 連線";
        if (raw.Contains("無效的", StringComparison.Ordinal))
            return "裝置 ID 或位址格式無效";
        if (raw.Contains("逾時", StringComparison.Ordinal) || raw.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            return "連線逾時，請確認目標裝置已上線";
        if (raw.Contains("忙碌中", StringComparison.Ordinal) || raw.Contains("拒絕", StringComparison.Ordinal))
            return "對方主機忙碌中或已拒絕連線";
        if (raw.Contains("版本", StringComparison.Ordinal) && raw.Contains("更新", StringComparison.Ordinal))
            return "軟體版本過舊，請更新至最新版本";

        string concise = FormatSingleLineNotice(raw, 28);
        return string.IsNullOrEmpty(concise) ? "無法連線至遠端設備" : $"連線失敗：{concise}";
    }

    private void ShowStatusNotice(string message, bool isError = true, string? title = null, string? detailToolTip = null)
    {
        string singleLine = FormatSingleLineNotice(message, 42);
        string resolvedTitle = !string.IsNullOrWhiteSpace(title)
            ? title!
            : (isError ? "連線失敗" : "連線提示");
        LastStatusNoticeForTest = singleLine;
        if (IsDisposed || Disposing) return;
        SafeUiInvoke(() =>
        {
            if (IsDisposed || Disposing) return;
            CloseConnectingDialog();
            HideStatusNotice();

            var dlg = new DarkNoticeDialog(resolvedTitle, singleLine, isError, detailToolTip);
            dlg.FormClosed += (_, _) =>
            {
                if (ReferenceEquals(_noticeDialog, dlg))
                    _noticeDialog = null;
                try { dlg.Dispose(); } catch { }
            };
            _noticeDialog = dlg;
            if (IsHandleCreated && !IsDisposed && Visible)
            {
                dlg.Show(this);
            }
        });
    }

    private void HideStatusNotice()
    {
        var dlg = _noticeDialog;
        _noticeDialog = null;
        dlg?.CloseAndDispose();
    }

    private void SafeUiInvoke(Action action)
    {
        if (IsDisposed || Disposing) return;
        try
        {
            if (!InvokeRequired)
            {
                action();
                return;
            }
            if (!IsHandleCreated) return;
            BeginInvoke(action);
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _prevWindowState = WindowState;
            _prevBorderStyle = FormBorderStyle;
            _prevBounds = Bounds;

            _pnlHeader.Visible = false;
            _pnlSessionToolbar.Visible = false;
            _pnlIncomingBanner.Visible = false;
            HideStatusNotice();

            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.None;
            Bounds = Screen.FromControl(this).Bounds;
            _btnFullscreen.Text = "⛶";
            _sessionToolTip.SetToolTip(_btnFullscreen, "離開全螢幕 (ESC / F11)");
            _isFullscreen = true;

            if (_currentSession != null)
            {
                _currentSession.Canvas.FitToWindow = true;
                _currentSession.Canvas.RecalculateLayout();
                _currentSession.Canvas.Focus();
            }
        }
        else
        {
            ExitFullscreen();
        }
    }

    private void ExitFullscreen()
    {
        if (_isFullscreen)
        {
            _pnlHeader.Visible = true;
            _pnlSessionToolbar.Visible = true;

            FormBorderStyle = FormBorderStyle.None;
            if (_prevWindowState == FormWindowState.Maximized)
            {
                MaximizedBounds = Screen.FromHandle(Handle).WorkingArea;
                WindowState = FormWindowState.Maximized;
            }
            else
            {
                WindowState = FormWindowState.Normal;
                if (!_prevBounds.IsEmpty && _prevBounds.Width > 200 && _prevBounds.Height > 200)
                {
                    Bounds = _prevBounds;
                }
            }
            _btnFullscreen.Text = "⛶";
            _sessionToolTip.SetToolTip(_btnFullscreen, "進入全螢幕 (F11)");
            _isFullscreen = false;
            _currentSession?.Canvas.RecalculateLayout();
            UpdateHeaderLayout();
            UpdateSessionToolbarLayout();
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_isFullscreen && (keyData == Keys.Escape || keyData == Keys.F11))
        {
            ExitFullscreen();
            return true;
        }
        if (keyData == Keys.F11 && _currentSession != null)
        {
            ToggleFullscreen();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ---------------- IHostUi 實作 ----------------
    public Task<bool> ConfirmAccessAsync(string viewerName, string viewerId, string address, string code, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>();
        BeginInvoke(() =>
        {
            using var dlg = new AccessRequestDialog(viewerName, viewerId, address, code);
            var reg = ct.Register(() => dlg.BeginInvoke(dlg.Close));
            dlg.ShowDialog(this);
            reg.Dispose();
            tcs.TrySetResult(dlg.IsAccepted);
        });
        return tcs.Task;
    }

    public Task<AccessConfirmationResult> ConfirmAccessExtendedAsync(
        string viewerName, string viewerId, string address, string code, string fingerprint, bool keyMismatch, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<AccessConfirmationResult>();
        BeginInvoke(() =>
        {
            using var dlg = new AccessRequestDialog(viewerName, viewerId, address, code, fingerprint, keyMismatch);
            var reg = ct.Register(() => dlg.BeginInvoke(dlg.Close));
            dlg.ShowDialog(this);
            reg.Dispose();
            tcs.TrySetResult(new AccessConfirmationResult(dlg.IsAccepted, dlg.TrustDevice));
        });
        return tcs.Task;
    }

    public void SessionStarted(HostSession session)
    {
        BeginInvoke(() =>
        {
            _lblIncomingBannerText.Text = $"● 遠端已連入：{session.ViewerName} ({AppConfig.FormatId(session.ViewerId)}) · {session.RemoteAddress}";
            _lblIncomingBannerText.Bounds = new Rectangle(16, 0, Math.Max(60, _pnlIncomingBanner.ClientSize.Width - 148), _pnlIncomingBanner.ClientSize.Height);
            _pnlIncomingBanner.Visible = true;
        });
    }

    public void SessionEnded(HostSession session)
    {
        BeginInvoke(() =>
        {
            _pnlIncomingBanner.Visible = false;
        });
    }

    private static byte[] ComputeClipboardSha256(string text) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(text));

    private static bool HashEquals(byte[]? a, byte[] b) =>
        a != null && a.AsSpan().SequenceEqual(b);

    public void SetClipboardText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var hash = ComputeClipboardSha256(text);
        Volatile.Write(ref _lastRemoteClipboardSha256, hash);
        BeginInvoke(() =>
        {
            try
            {
                _clipboardUpdating = true;
                _lastRemoteClipboardSha256 = hash;
                Clipboard.SetText(text);
            }
            catch { }
            finally { _clipboardUpdating = false; }
        });
    }

    private void InitializeTrayIcon()
    {
        try
        {
            _trayIcon = new NotifyIcon
            {
                Icon = AppBranding.AppIcon,
                Text = "RemoteDesk",
                Visible = true
            };
            var trayMenu = new ContextMenuStrip { BackColor = Theme.SurfaceElevated, ForeColor = Theme.TextPrimary };
            trayMenu.Items.Add("開啟 RemoteDesk", null, (_, _) =>
            {
                Show();
                WindowState = FormWindowState.Normal;
                BringToFront();
            });
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add("結束", null, (_, _) =>
            {
                _forceClose = true;
                _trayIcon.Visible = false;
                Close();
            });
            _trayIcon.ContextMenuStrip = trayMenu;
            _trayIcon.DoubleClick += (_, _) =>
            {
                Show();
                WindowState = FormWindowState.Normal;
                BringToFront();
            };
        }
        catch { }
    }

    private int _ownedResourcesDisposed;

    private void DisposeOwnedResources()
    {
        if (Interlocked.Exchange(ref _ownedResourcesDisposed, 1) != 0) return;

        if (_trayIcon != null)
        {
            try { _trayIcon.Visible = false; } catch { }
            try { _trayIcon.ContextMenuStrip?.Dispose(); } catch { }
            try { _trayIcon.Dispose(); } catch { }
            _trayIcon = null;
        }

        foreach (var s in _sessionTabs.ToList())
        {
            try { SaveThumbnail(s); } catch { }
            try { s.ImeClient.Dispose(); } catch { }
            try { s.Session.Dispose(); } catch { }
        }
        _sessionTabs.Clear();
        _currentSession = null;

        try { _keyboardHook?.Dispose(); } catch { }
        _keyboardHook = null;

        if (_deviceRefreshTimer != null)
        {
            try { _deviceRefreshTimer.Stop(); } catch { }
            try { _deviceRefreshTimer.Dispose(); } catch { }
            _deviceRefreshTimer = null;
        }

        if (_coalesceRefreshTimer != null)
        {
            try { _coalesceRefreshTimer.Stop(); } catch { }
            try { _coalesceRefreshTimer.Dispose(); } catch { }
            _coalesceRefreshTimer = null;
        }

        CancellationTokenSource? prevSigCts;
        SignalingClient? sig;
        lock (_signalingInitLock)
        {
            Interlocked.Increment(ref _signalingInitEpoch);
            prevSigCts = Interlocked.Exchange(ref _signalingInitCts, null);
            sig = Interlocked.Exchange(ref _signalingClient, null);
        }
        if (prevSigCts != null)
        {
            try { prevSigCts.Cancel(); } catch { }
            try { prevSigCts.Dispose(); } catch { }
        }

        try { _statusPollCts.Cancel(); } catch { }
        try { _statusPollCts.Dispose(); } catch { }

        HideStatusNotice();
        CloseConnectingDialog();
        var prevConnCts = Interlocked.Exchange(ref _connectingCts, null);
        if (prevConnCts != null)
        {
            try { prevConnCts.Cancel(); } catch { }
            try { prevConnCts.Dispose(); } catch { }
        }

        try { _audioPopup?.Dispose(); } catch { }
        _audioPopup = null;
        try { _sessionToolTip.Dispose(); } catch { }
        try { ClearDeviceCardsAndDispose(); } catch { }

        try { _discovery.Dispose(); } catch { }
        try { _server.Dispose(); } catch { }
        try { sig?.Dispose(); } catch { }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_forceClose && _viewerConfig.MinimizeToTray && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            _trayIcon?.ShowNotification("RemoteDesk", "已最小化至系統匣，雙擊可隨時重新開啟。");
            return;
        }

        DisposeOwnedResources();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            DisposeOwnedResources();
        }
        base.Dispose(disposing);
    }

    private void OnSignalingUpdateNoticeReceived(SignalingUpdateNotice notice)
    {
        if (IsDisposed) return;

        string key = $"{notice.IsMandatory}:{notice.LatestVersion}:{notice.MinRequiredVersion}";
        lock (_updateNoticeLock)
        {
            if (string.Equals(_lastNotifiedUpdateKey, key, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (!notice.IsMandatory && _lastNotifiedUpdateKey.StartsWith("True:", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            _lastNotifiedUpdateKey = key;

            if (!IsHandleCreated || !Visible)
            {
                _pendingUpdateNotice = notice;
                return;
            }
        }

        try
        {
            BeginInvoke(() => ShowUpdateNoticeOnUiThread(notice));
        }
        catch { }
    }

    private void ShowUpdateNoticeOnUiThread(SignalingUpdateNotice notice)
    {
        if (IsDisposed || !Visible) return;

        lock (_updateNoticeLock)
        {
            if (_updateDialogOpen) return;
            _updateDialogOpen = true;
        }

        try
        {
            using var dlg = new UpdateNoticeDialog(notice);
            dlg.ShowDialog(this);
        }
        finally
        {
            lock (_updateNoticeLock)
            {
                _updateDialogOpen = false;
            }
        }
    }

    private sealed record MonitorComboItem(string DeviceName, string Title)
    {
        public override string ToString() => Title;
    }

    internal sealed class UpdateNoticeDialog : Form
    {
        public SignalingUpdateNotice Notice { get; }
        public string SafeDownloadUrl { get; }

        public UpdateNoticeDialog(SignalingUpdateNotice notice)
        {
            Notice = notice;
            SignalingClient.TryValidateSafeDownloadUrl(notice.DownloadUrl, out string safeUrl);
            SafeDownloadUrl = safeUrl;

            Text = notice.IsMandatory ? "需要更新 RemoteDesk" : "發現新版本 RemoteDesk";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Background;
            ForeColor = Theme.TextPrimary;
            Font = Theme.BodyFont;
            ClientSize = new Size(470, string.IsNullOrWhiteSpace(notice.ReleaseNotes) ? 235 : 285);
            ShowInTaskbar = false;

            var accentColor = notice.IsMandatory ? Theme.Danger : Theme.Accent;

            var pnlTopBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 4,
                BackColor = accentColor
            };

            var lblTitle = new Label
            {
                Text = notice.IsMandatory ? "目前版本過舊，需要更新才能繼續使用外網連線" : "有新版本的 RemoteDesk 可供下載",
                Font = Theme.CreateFont(10.5f, FontStyle.Bold),
                ForeColor = notice.IsMandatory ? Theme.Danger : Theme.Accent,
                Location = new Point(22, 20),
                Size = new Size(426, 26)
            };

            string verLine = string.IsNullOrWhiteSpace(notice.MinRequiredVersion)
                ? $"目前版本：v{notice.CurrentVersion}　→　最新版本：v{notice.LatestVersion}"
                : $"目前版本：v{notice.CurrentVersion}　→　最新版本：v{notice.LatestVersion}（最低需求：v{notice.MinRequiredVersion}）";
            var lblVersions = new Label
            {
                Text = verLine,
                Font = Theme.CreateFont(9f, FontStyle.Bold),
                ForeColor = Theme.TextPrimary,
                Location = new Point(22, 52),
                Size = new Size(426, 22)
            };

            var lblMsg = new Label
            {
                Text = notice.Message,
                Font = Theme.BodyFont,
                ForeColor = Theme.TextSecondary,
                Location = new Point(22, 82),
                Size = new Size(426, 56)
            };

            int nextY = 144;
            if (!string.IsNullOrWhiteSpace(notice.ReleaseNotes))
            {
                var lblNotes = new Label
                {
                    Text = $"更新摘要：{notice.ReleaseNotes}",
                    Font = Theme.SmallFont,
                    ForeColor = Theme.TextPrimary,
                    Location = new Point(22, nextY),
                    Size = new Size(426, 44)
                };
                Controls.Add(lblNotes);
                nextY += 50;
            }

            var lblUrl = new Label
            {
                Text = $"下載頁面：{SafeDownloadUrl}",
                Font = Theme.SmallFont,
                ForeColor = Theme.TextSecondary,
                Location = new Point(22, nextY),
                Size = new Size(426, 20),
                AutoEllipsis = true
            };

            var btnDownload = new Button
            {
                Text = "前往下載最新版本",
                BackColor = accentColor,
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = Theme.CreateFont(9.5f, FontStyle.Bold),
                Size = new Size(168, 34),
                Location = new Point(156, ClientSize.Height - 50),
                Cursor = Cursors.Hand
            };
            btnDownload.FlatAppearance.BorderSize = 0;
            btnDownload.Click += (_, _) =>
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(SafeDownloadUrl) { UseShellExecute = true });
                    DialogResult = DialogResult.OK;
                    Close();
                }
                catch (Exception ex)
                {
                    lblMsg.ForeColor = Theme.Warning;
                    lblMsg.Text = $"無法自動開啟瀏覽器，請手動前往上方下載頁面。\n({ex.Message})";
                }
            };

            var btnClose = new Button
            {
                Text = notice.IsMandatory ? "關閉" : "稍後提醒",
                BackColor = Theme.SurfaceElevated,
                ForeColor = Theme.TextPrimary,
                FlatStyle = FlatStyle.Flat,
                Font = Theme.BodyFont,
                Size = new Size(112, 34),
                Location = new Point(336, ClientSize.Height - 50),
                Cursor = Cursors.Hand
            };
            btnClose.FlatAppearance.BorderColor = Theme.Border;
            btnClose.FlatAppearance.BorderSize = 1;
            btnClose.Click += (_, _) =>
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };

            Controls.AddRange(new Control[] { pnlTopBar, lblTitle, lblVersions, lblMsg, lblUrl, btnDownload, btnClose });
            AcceptButton = btnDownload;
            CancelButton = btnClose;
        }
    }
}
