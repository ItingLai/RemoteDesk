using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using RemoteDesk.Common;
using RemoteDesk.Native;

namespace RemoteDesk.Controls;

/// <summary>
/// 自訂雙緩衝旋轉載入指示器控制項，透過 GDI+ VectorIcons.DrawSpinner 繪製，不使用任何原生 ProgressBar。
/// </summary>
internal sealed class ConnectingSpinnerControl : Control
{
    private readonly System.Windows.Forms.Timer _timer;
    private float _angle;

    internal float CurrentAngle => _angle;
    internal bool IsAnimating => _timer.Enabled;

    public ConnectingSpinnerControl()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.SupportsTransparentBackColor |
                 ControlStyles.ResizeRedraw, true);
        DoubleBuffered = true;
        BackColor = Color.Transparent;
        Size = new Size(44, 44);

        _timer = new System.Windows.Forms.Timer { Interval = 16 };
        _timer.Tick += (_, _) => AdvanceStep();
    }

    internal void Start()
    {
        if (!IsDisposed && !Disposing)
        {
            _timer.Start();
        }
    }

    internal void Stop()
    {
        _timer.Stop();
    }

    internal void AdvanceAnimationStepForTest()
    {
        AdvanceStep();
    }

    private void AdvanceStep()
    {
        _angle = (_angle + 7f) % 360f;
        if (!IsDisposed && !Disposing)
        {
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        VectorIcons.DrawSpinner(e.Graphics, ClientRectangle, _angle, Theme.Accent, thickness: 3.5f);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Stop();
            _timer.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// 自訂深色無邊框「連線中」等待對話框，顯示旋轉載入指示、目標裝置、即時連線階段與取消按鈕。
/// </summary>
internal sealed class ConnectingDialog : Form
{
    private readonly ConnectingSpinnerControl _spinner;
    private readonly Label _lblTitle;
    private readonly Label _lblTarget;
    private readonly Label _lblPhase;
    private readonly Button _btnCancel;
    private bool _cancelRequested;
    private bool _allowProgrammaticClose;

    public event Action? CancelRequested;

    internal ConnectingSpinnerControl Spinner => _spinner;
    internal string TitleText => _lblTitle.Text;
    internal string TargetText => _lblTarget.Text;
    internal string PhaseText => _lblPhase.Text;
    internal Button CancelButtonControl => _btnCancel;
    internal bool IsCancelRequested => _cancelRequested;

    public ConnectingDialog(string target, string initialPhase = "正在建立安全連線…")
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw, true);

        ClientSize = new Size(360, 210);
        MinimumSize = new Size(360, 210);
        MaximumSize = new Size(360, 210);
        BackColor = Theme.Surface;
        ForeColor = Theme.TextPrimary;
        Font = Theme.BodyFont;
        ShowInTaskbar = true;
        KeyPreview = true;
        Text = "連線中";
        AccessibleName = "連線中";
        AppBranding.ApplyToForm(this);

        _spinner = new ConnectingSpinnerControl
        {
            Location = new Point((ClientSize.Width - 44) / 2, 20),
            Size = new Size(44, 44),
            AccessibleName = "連線載入旋轉指示"
        };

        _lblTitle = new Label
        {
            Text = "連線中",
            AccessibleName = "連線中",
            Font = Theme.PageTitleFont,
            ForeColor = Theme.TextPrimary,
            BackColor = Color.Transparent,
            Location = new Point(20, 68),
            Size = new Size(320, 32),
            TextAlign = ContentAlignment.MiddleCenter
        };

        _lblTarget = new Label
        {
            Text = FormatTargetDisplay(target),
            Font = Theme.BodyFont,
            ForeColor = Theme.TextSecondary,
            BackColor = Theme.SurfaceElevated,
            Location = new Point(34, 108),
            Size = new Size(292, 20),
            TextAlign = ContentAlignment.MiddleCenter,
            AutoEllipsis = true
        };

        _lblPhase = new Label
        {
            Text = string.IsNullOrWhiteSpace(initialPhase) ? "正在建立安全連線…" : initialPhase,
            Font = Theme.SmallFont,
            ForeColor = Theme.Accent,
            BackColor = Theme.SurfaceElevated,
            Location = new Point(34, 128),
            Size = new Size(292, 18),
            TextAlign = ContentAlignment.MiddleCenter,
            AutoEllipsis = true
        };

        _btnCancel = new Button
        {
            Text = "取消連線",
            AccessibleName = "取消連線",
            Font = Theme.ButtonFont,
            Size = new Size(128, 34),
            Location = new Point((ClientSize.Width - 128) / 2, 160),
            BackColor = Theme.SurfaceElevated,
            ForeColor = Theme.TextPrimary,
            FlatStyle = FlatStyle.Flat,
            Cursor = Cursors.Hand
        };
        _btnCancel.FlatAppearance.BorderColor = Theme.Border;
        _btnCancel.FlatAppearance.BorderSize = 1;
        _btnCancel.MouseEnter += (_, _) =>
        {
            if (_btnCancel.Enabled)
            {
                _btnCancel.BackColor = Color.FromArgb(64, 28, 34);
                _btnCancel.ForeColor = Color.White;
                _btnCancel.FlatAppearance.BorderColor = Theme.Danger;
            }
        };
        _btnCancel.MouseLeave += (_, _) =>
        {
            _btnCancel.BackColor = Theme.SurfaceElevated;
            _btnCancel.ForeColor = Theme.TextPrimary;
            _btnCancel.FlatAppearance.BorderColor = Theme.Border;
        };
        _btnCancel.Click += (_, _) => RequestCancel();

        Controls.AddRange(new Control[] { _spinner, _lblTitle, _lblTarget, _lblPhase, _btnCancel });

        MouseDown += OnDragMouseDown;
        _spinner.MouseDown += OnDragMouseDown;
        _lblTitle.MouseDown += OnDragMouseDown;
        _lblTarget.MouseDown += OnDragMouseDown;
        _lblPhase.MouseDown += OnDragMouseDown;
    }

    private static string FormatTargetDisplay(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return "";
        string trimmed = target.Trim();
        string digitsOnly = trimmed.Replace(" ", "");
        return digitsOnly.Length == 9 && digitsOnly.All(char.IsDigit)
            ? AppConfig.FormatId(digitsOnly)
            : trimmed;
    }

    public void UpdateTarget(string target)
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            if (IsHandleCreated)
            {
                try { BeginInvoke(() => UpdateTarget(target)); } catch { }
            }
            return;
        }
        _lblTarget.Text = FormatTargetDisplay(target);
    }

    public void UpdatePhase(string phase)
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            if (IsHandleCreated)
            {
                try { BeginInvoke(() => UpdatePhase(phase)); } catch { }
            }
            return;
        }
        if (_cancelRequested || string.IsNullOrWhiteSpace(phase)) return;
        _lblPhase.Text = phase;
    }

    public void RequestCancel()
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            if (IsHandleCreated)
            {
                try { BeginInvoke((Action)RequestCancel); } catch { }
            }
            return;
        }
        if (_cancelRequested) return;
        _cancelRequested = true;
        _lblPhase.ForeColor = Theme.Warning;
        _lblPhase.Text = "正在取消連線…";
        _btnCancel.Enabled = false;
        CancelRequested?.Invoke();
    }

    public void CloseAndDispose()
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            if (IsHandleCreated)
            {
                try { BeginInvoke((Action)CloseAndDispose); } catch { }
            }
            return;
        }

        _allowProgrammaticClose = true;
        _spinner.Stop();
        try { if (Visible) Hide(); } catch { }
        try { Close(); } catch { }
        try { Dispose(); } catch { }
    }

    public new void Show(IWin32Window? owner)
    {
        if (owner is Form ownerForm && !ownerForm.IsDisposed)
        {
            if (!IsHandleCreated)
            {
                Owner = ownerForm;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.CenterParent;
            }
        }
        else if (!IsHandleCreated)
        {
            ShowInTaskbar = true;
            StartPosition = FormStartPosition.CenterScreen;
        }
        base.Show(owner);
        CenterOnOwnerIfNeeded();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Win32.EnableImmersiveDarkMode(Handle);
        try
        {
            int pref = Win32.DWMWCP_ROUND;
            Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
        }
        catch { }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        CenterOnOwnerIfNeeded();
        _spinner.Start();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible)
        {
            CenterOnOwnerIfNeeded();
            _spinner.Start();
        }
        else
        {
            _spinner.Stop();
        }
    }

    private void CenterOnOwnerIfNeeded()
    {
        if (Owner == null || Owner.IsDisposed) return;
        int x = Owner.Left + (Owner.Width - Width) / 2;
        int y = Owner.Top + (Owner.Height - Height) / 2;
        var workArea = Screen.FromControl(Owner).WorkingArea;
        x = Math.Clamp(x, workArea.Left, Math.Max(workArea.Left, workArea.Right - Width));
        y = Math.Clamp(y, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - Height));
        Location = new Point(x, y);
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            RequestCancel();
            return true;
        }
        return base.ProcessDialogKey(keyData);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var outerRect = new Rectangle(0, 0, Width - 1, Height - 1);
        using var outerPath = RoundedRectangle.Create(outerRect, Theme.CornerRadius);
        using (var bgBrush = new SolidBrush(Theme.Surface))
        {
            g.FillPath(bgBrush, outerPath);
        }

        // 頂部微光指示條 (Primary -> Accent)
        var topAccentRect = new Rectangle(24, 6, Width - 48, 3);
        using (var accentBrush = new LinearGradientBrush(topAccentRect, Theme.Primary, Theme.Accent, LinearGradientMode.Horizontal))
        using (var accentPath = RoundedRectangle.Create(topAccentRect, 2))
        {
            g.FillPath(accentBrush, accentPath);
        }

        // 目標與階段資訊膠囊底板 (SurfaceElevated)
        var pillRect = new Rectangle(24, 104, Width - 48, 46);
        using (var pillPath = RoundedRectangle.Create(pillRect, 8))
        using (var pillBrush = new SolidBrush(Theme.SurfaceElevated))
        using (var pillPen = new Pen(Theme.Border, 1f))
        {
            g.FillPath(pillBrush, pillPath);
            g.DrawPath(pillPen, pillPath);
        }

        using var borderPen = new Pen(Theme.Border, 1f);
        g.DrawPath(borderPen, outerPath);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _spinner.Stop();
        if (!_allowProgrammaticClose && e.CloseReason == CloseReason.UserClosing && !_cancelRequested)
        {
            RequestCancel();
        }
        base.OnFormClosing(e);
    }

    private void OnDragMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && IsHandleCreated)
        {
            Win32.ReleaseCapture();
            Win32.SendMessage(Handle, Win32.WM_NCLBUTTONDOWN, (IntPtr)Win32.HT_CAPTION, IntPtr.Zero);
        }
    }
}

/// <summary>
/// 自訂深色無邊框訊息提示對話框（與 ConnectingDialog 採用完全一致之深色卡片、頂部微光條與圓角膠囊視覺風格，取代頂部橫幅與原生 MessageBox）。
/// </summary>
internal sealed class DarkNoticeDialog : Form
{
    private readonly bool _isError;
    private readonly Label _lblTitle;
    private readonly Label _lblMsg;
    private readonly Button _btnOk;
    private readonly ToolTip? _detailTip;
    private bool _allowProgrammaticClose;

    internal string TitleText => _lblTitle.Text;
    internal string MessageText => _lblMsg.Text;
    internal Button OkButtonControl => _btnOk;

    public DarkNoticeDialog(string title, string message, bool isError = false, string? detailToolTip = null)
    {
        _isError = isError;

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw, true);

        ClientSize = new Size(360, 214);
        MinimumSize = new Size(360, 214);
        MaximumSize = new Size(360, 214);
        BackColor = Theme.Surface;
        ForeColor = Theme.TextPrimary;
        Font = Theme.BodyFont;
        ShowInTaskbar = false;
        KeyPreview = true;
        Text = title;
        AccessibleName = title;
        AppBranding.ApplyToForm(this);

        _lblTitle = new Label
        {
            Text = title,
            AccessibleName = title,
            Font = Theme.PageTitleFont,
            ForeColor = Theme.TextPrimary,
            BackColor = Color.Transparent,
            Location = new Point(20, 68),
            Size = new Size(320, 30),
            TextAlign = ContentAlignment.MiddleCenter,
            AutoEllipsis = true,
            UseMnemonic = false
        };

        _lblMsg = new Label
        {
            Text = message,
            Font = Theme.BodyFont,
            ForeColor = Theme.TextSecondary,
            BackColor = Theme.SurfaceElevated,
            Location = new Point(34, 108),
            Size = new Size(292, 42),
            TextAlign = ContentAlignment.MiddleCenter,
            AutoEllipsis = true,
            UseMnemonic = false
        };

        if (!string.IsNullOrWhiteSpace(detailToolTip) && !string.Equals(detailToolTip, message, StringComparison.Ordinal))
        {
            _detailTip = new ToolTip { AutoPopDelay = 12000, InitialDelay = 300 };
            _detailTip.SetToolTip(_lblMsg, detailToolTip);
        }

        _btnOk = new Button
        {
            Text = "確定",
            AccessibleName = "確定",
            DialogResult = DialogResult.OK,
            Size = new Size(128, 34),
            Location = new Point((ClientSize.Width - 128) / 2, 164),
            BackColor = isError ? Theme.SurfaceElevated : Theme.Primary,
            ForeColor = isError ? Theme.TextPrimary : Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = Theme.ButtonFont,
            Cursor = Cursors.Hand
        };
        _btnOk.FlatAppearance.BorderColor = isError ? Theme.Border : Theme.Primary;
        _btnOk.FlatAppearance.BorderSize = isError ? 1 : 0;
        _btnOk.MouseEnter += (_, _) =>
        {
            _btnOk.BackColor = isError ? Color.FromArgb(51, 65, 85) : Theme.PrimaryHover;
            _btnOk.ForeColor = Color.White;
        };
        _btnOk.MouseLeave += (_, _) =>
        {
            _btnOk.BackColor = isError ? Theme.SurfaceElevated : Theme.Primary;
            _btnOk.ForeColor = isError ? Theme.TextPrimary : Color.White;
        };
        _btnOk.Click += (_, _) => Close();

        Controls.AddRange(new Control[] { _lblTitle, _lblMsg, _btnOk });
        AcceptButton = _btnOk;
        CancelButton = _btnOk;

        MouseDown += OnDragMouseDown;
        _lblTitle.MouseDown += OnDragMouseDown;
        _lblMsg.MouseDown += OnDragMouseDown;
    }

    public new void Show(IWin32Window? owner)
    {
        if (IsDisposed) return;

        if (owner is Form ownerForm && !ownerForm.IsDisposed)
        {
            Owner = ownerForm;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            CenterOnOwnerIfNeeded();
            if (!Visible)
            {
                base.Show(ownerForm);
            }
            CenterOnOwnerIfNeeded();
            BringToFront();
            return;
        }

        ShowInTaskbar = true;
        StartPosition = FormStartPosition.CenterScreen;
        if (!Visible)
        {
            base.Show();
        }
        BringToFront();
    }

    public void CloseAndDispose()
    {
        _allowProgrammaticClose = true;
        if (!IsDisposed)
        {
            try
            {
                if (Visible) Close();
            }
            catch { }
            try
            {
                Dispose();
            }
            catch { }
        }
    }

    public static void Show(IWin32Window? owner, string title, string message, bool isError = false)
    {
        using var dlg = new DarkNoticeDialog(title, message, isError);
        if (owner == null)
        {
            dlg.StartPosition = FormStartPosition.CenterScreen;
            dlg.ShowInTaskbar = true;
            dlg.ShowDialog();
        }
        else
        {
            dlg.StartPosition = FormStartPosition.CenterParent;
            dlg.ShowDialog(owner);
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Win32.EnableImmersiveDarkMode(Handle);
        try
        {
            int pref = Win32.DWMWCP_ROUND;
            Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
        }
        catch { }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        CenterOnOwnerIfNeeded();
        _btnOk.Focus();
    }

    private void CenterOnOwnerIfNeeded()
    {
        if (Owner == null || Owner.IsDisposed || !Owner.Visible) return;

        var ownerRect = Owner.Bounds;
        int x = ownerRect.Left + (ownerRect.Width - Width) / 2;
        int y = ownerRect.Top + (ownerRect.Height - Height) / 2;

        var workArea = Screen.FromControl(Owner).WorkingArea;
        x = Math.Clamp(x, workArea.Left, Math.Max(workArea.Left, workArea.Right - Width));
        y = Math.Clamp(y, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - Height));
        Location = new Point(x, y);
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData == Keys.Escape || keyData == Keys.Enter)
        {
            Close();
            return true;
        }
        return base.ProcessDialogKey(keyData);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var outerRect = new Rectangle(0, 0, Width - 1, Height - 1);
        using var outerPath = RoundedRectangle.Create(outerRect, Theme.CornerRadius);
        using (var bgBrush = new SolidBrush(Theme.Surface))
        {
            g.FillPath(bgBrush, outerPath);
        }

        Color accentStart = _isError ? Theme.Danger : Theme.Warning;
        Color accentEnd = _isError ? Color.FromArgb(248, 113, 113) : Color.FromArgb(251, 191, 36);

        // 頂部微光指示條（與 ConnectingDialog 同寬同位置）
        var topAccentRect = new Rectangle(24, 6, Width - 48, 3);
        using (var accentBrush = new LinearGradientBrush(topAccentRect, accentStart, accentEnd, LinearGradientMode.Horizontal))
        using (var accentPath = RoundedRectangle.Create(topAccentRect, 2))
        {
            g.FillPath(accentBrush, accentPath);
        }

        // 中央 44x44 向量狀態圓形圖示（對應 ConnectingDialog 轉圈位置）
        var badgeRect = new Rectangle((Width - 44) / 2, 20, 44, 44);
        using (var fillBrush = new SolidBrush(Color.FromArgb(34, accentStart)))
        using (var ringPen = new Pen(accentStart, 2.2f))
        {
            g.FillEllipse(fillBrush, badgeRect);
            g.DrawEllipse(ringPen, badgeRect);
        }

        float cx = badgeRect.Left + badgeRect.Width / 2f;
        float cy = badgeRect.Top + badgeRect.Height / 2f;
        using (var glyphPen = new Pen(accentEnd, 2.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        using (var dotBrush = new SolidBrush(accentEnd))
        {
            if (_isError)
            {
                // 驚嘆號 !
                g.DrawLine(glyphPen, cx, cy - 9f, cx, cy + 2f);
                g.FillEllipse(dotBrush, cx - 1.8f, cy + 6.5f, 3.6f, 3.6f);
            }
            else
            {
                // 資訊 i
                g.FillEllipse(dotBrush, cx - 1.8f, cy - 9.5f, 3.6f, 3.6f);
                g.DrawLine(glyphPen, cx, cy - 2.5f, cx, cy + 9f);
            }
        }

        // 訊息內容圓角膠囊底板 (SurfaceElevated)
        var pillRect = new Rectangle(24, 104, Width - 48, 50);
        using (var pillPath = RoundedRectangle.Create(pillRect, 8))
        using (var pillBrush = new SolidBrush(Theme.SurfaceElevated))
        using (var pillPen = new Pen(Theme.Border, 1f))
        {
            g.FillPath(pillBrush, pillPath);
            g.DrawPath(pillPen, pillPath);
        }

        using var borderPen = new Pen(Theme.Border, 1f);
        g.DrawPath(borderPen, outerPath);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _ = _allowProgrammaticClose;
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _detailTip?.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }

    private void OnDragMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && IsHandleCreated)
        {
            Win32.ReleaseCapture();
            Win32.SendMessage(Handle, Win32.WM_NCLBUTTONDOWN, (IntPtr)Win32.HT_CAPTION, IntPtr.Zero);
        }
    }
}
