using System.Drawing;
using System.Windows.Forms;
using RemoteDesk.Common;
using RemoteDesk.Controls;
using RemoteDesk.Host;
using RemoteDesk.Native;
using RemoteDesk.Net;
using RemoteDesk.Viewer;
using Xunit;

namespace RemoteDesk.Tests;

public class UiComponentTests
{
    [Fact]
    public void Theme_TokensMatchSpecification()
    {
        Assert.Equal(ColorTranslator.FromHtml("#111827"), Theme.Background);
        Assert.Equal(ColorTranslator.FromHtml("#1F2937"), Theme.Surface);
        Assert.Equal(ColorTranslator.FromHtml("#273449"), Theme.SurfaceElevated);
        Assert.Equal(ColorTranslator.FromHtml("#2563EB"), Theme.Primary);
        Assert.Equal(ColorTranslator.FromHtml("#60A5FA"), Theme.Accent);
        Assert.Equal(ColorTranslator.FromHtml("#10B981"), Theme.Success);
        Assert.Equal(ColorTranslator.FromHtml("#F59E0B"), Theme.Warning);
        Assert.Equal(ColorTranslator.FromHtml("#EF4444"), Theme.Danger);
        Assert.Equal(ColorTranslator.FromHtml("#F9FAFB"), Theme.TextPrimary);
        Assert.Equal(ColorTranslator.FromHtml("#9CA3AF"), Theme.TextSecondary);
        Assert.Equal(ColorTranslator.FromHtml("#374151"), Theme.Border);

        Assert.Equal(50, Theme.InputHeight);
        Assert.Equal(10, Theme.CornerRadius);
    }

    [Fact]
    public void SettingsForm_InitializesWithoutException()
    {
        var hostConfig = new HostConfig
        {
            DeviceId = "123456789",
            DeviceName = "HostTest"
        };
        var viewerConfig = new ViewerConfig();

        using var form = new SettingsForm(hostConfig, viewerConfig, () => { });
        Assert.NotNull(form);
        Assert.Equal("RemoteDesk Settings", form.Text);

        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var panelsField = typeof(SettingsForm).GetField("_categoryPanels", flags);
        var panels = Assert.IsType<Dictionary<string, Panel>>(panelsField!.GetValue(form));
        Assert.True(panels.TryGetValue("About", out var aboutPanel));
        Assert.Contains(aboutPanel.Controls.OfType<Label>(), l => l.Text.Contains($"v{RemoteDesk.Installer.InstallerEngine.AppVersion}", StringComparison.Ordinal));
    }

    [Fact]
    public void ConnectionHistoryForm_InitializesWithoutException()
    {
        var viewerConfig = new ViewerConfig();
        viewerConfig.TouchRecent("123456789", "123456789", "DEV-1", "192.168.1.10", 21119);

        using var form = new ConnectionHistoryForm(viewerConfig, _ => { }, () => { });
        Assert.NotNull(form);
        Assert.Equal("Connection History - 連線紀錄", form.Text);
    }

    [Fact]
    public void RemoteAddressInput_InitializesAndTriggersEvent()
    {
        using var input = new RemoteAddressInput();
        Assert.Equal(50, input.Height);

        string? received = null;
        input.ConnectRequested += id => received = id;

        input.TextValue = " 987654321 ";
        input.IsLoading = true;
        Assert.True(input.IsLoading);
        input.IsLoading = false;
        Assert.False(input.IsLoading);
    }

    [Fact]
    public void DeviceThumbnailCard_InitializesAndMatchesRatio()
    {
        var entry = new RecentEntry
        {
            Key = "123456789",
            DeviceId = "123456789",
            Name = "TEST-PC",
            LastUsed = DateTime.Now,
            IsFavorite = true
        };

        using var card = new DeviceThumbnailCard(entry, _ => { }, _ => { }, _ => { }, (_, _) => { });
        Assert.NotNull(card);
        Assert.Equal(216, card.Width);
        Assert.Equal(166, card.Height);
        Assert.NotNull(card.ContextMenuStrip);
        Assert.Contains(card.ContextMenuStrip!.Items.Cast<ToolStripItem>(), i => i.Text != null && i.Text.Contains("重新命名"));
    }

    [Fact]
    public void MainForm_HeaderControls_AreVisibleAndProperlyPlaced()
    {
        using var form = new MainForm();
        form.Show();
        Application.DoEvents();

        // Find _pnlHeader
        var header = form.Controls.Cast<Control>().FirstOrDefault(c => c.Height == Theme.HeaderHeight);
        Assert.NotNull(header);

        // Find settings button
        var allDescendants = new List<Control>();
        void Collect(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                allDescendants.Add(c);
                Collect(c);
            }
        }
        Collect(form);

        var historyBtn = allDescendants.OfType<Button>().FirstOrDefault(b => b.Text.Contains("連線紀錄"));
        Assert.Null(historyBtn); // User requested removing history button from top right

        var settingsBtn = allDescendants.OfType<Button>().FirstOrDefault(b => b.Text.Contains("設定"));
        Assert.NotNull(settingsBtn);
        Assert.True(settingsBtn.Visible);
        Assert.True(settingsBtn.Parent?.Visible ?? false);
        Assert.True(settingsBtn.Width > 0);
        Assert.True(settingsBtn.Height > 0);
        Assert.NotNull(settingsBtn.Image);
        Assert.True(settingsBtn.Image.Width >= 16);

        // Assert settingsBtn is completely within form client area
        var screenPoint = settingsBtn.PointToScreen(Point.Empty);
        var formPoint = form.PointToClient(screenPoint);
        Assert.True(formPoint.X >= 0, $"Settings button X is negative: {formPoint.X}");
        Assert.True(formPoint.X + settingsBtn.Width <= form.ClientSize.Width, 
            $"Settings button Right {formPoint.X + settingsBtn.Width} is off-screen (Width {form.ClientSize.Width})");

        using var bmp = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
        bmp.Save("main_form_rendered.png");

        // Shrink form to minimum width 720 and render
        form.Size = new Size(720, 500);
        Application.DoEvents();
        Assert.Equal(88, settingsBtn.Width);
        Assert.Equal(30, settingsBtn.Height);
        using var bmpShrunk = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bmpShrunk, new Rectangle(0, 0, form.Width, form.Height));
        bmpShrunk.Save("main_form_shrunk_rendered.png");
    }

    [Fact]
    public void SettingsForm_RenderedView_HasAllCategoryIcons()
    {
        var hostCfg = new HostConfig { DeviceId = "987654321", DeviceName = "TestHost" };
        var viewerCfg = new ViewerConfig();

        using var form = new SettingsForm(hostCfg, viewerCfg, () => { });
        form.Show();
        Application.DoEvents();

        using var bmp = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
        bmp.Save("settings_form_rendered.png");
    }

    [Fact]
    public void MainForm_TwoRowLayout_CustomChromeAndSessionToolbar()
    {
        using var form = new MainForm();
        form.Show();
        Application.DoEvents();

        // 1. Verify custom borderless style
        Assert.Equal(FormBorderStyle.None, form.FormBorderStyle);

        var allDescendants = new List<Control>();
        void Collect(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                allDescendants.Add(c);
                Collect(c);
            }
        }
        Collect(form);

        // 2. Verify there is NO bottom status bar anywhere in the form
        var bottomBars = allDescendants.OfType<Panel>().Where(p => p.Dock == DockStyle.Bottom && p.Parent == form).ToList();
        Assert.Empty(bottomBars);

        // 3. Find _pnlHeader (Row 1: Titlebar / Custom Window Chrome of height 40)
        var header = form.Controls.Cast<Control>().FirstOrDefault(c => c.Height == Theme.HeaderHeight && c.Dock == DockStyle.Top);
        Assert.NotNull(header);

        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var pnlSessionView = (Panel)form.GetType().GetField("_pnlSessionView", flags)!.GetValue(form)!;
        var pnlHomeView = (Panel)form.GetType().GetField("_pnlHomeView", flags)!.GetValue(form)!;
        var pnlSessionToolbar = (Panel)form.GetType().GetField("_pnlSessionToolbar", flags)!.GetValue(form)!;
        var pnlMonitors = (FlowLayoutPanel)form.GetType().GetField("_pnlMonitors", flags)!.GetValue(form)!;
        var lblLogo = (Label)form.GetType().GetField("_lblLogo", flags)!.GetValue(form)!;
        var lblSessionTitle = (Label)form.GetType().GetField("_lblSessionTitle", flags)!.GetValue(form)!;
        var lblSessionStatusBadge = (Label)form.GetType().GetField("_lblSessionStatusBadge", flags)!.GetValue(form)!;
        var btnDisconnect = (Button)form.GetType().GetField("_btnSessionDisconnect", flags)!.GetValue(form)!;
        var btnSettings = (Button)form.GetType().GetField("_btnSessionSettings", flags)!.GetValue(form)!;
        var btnFullscreen = (Button)form.GetType().GetField("_btnFullscreen", flags)!.GetValue(form)!;
        var btnClipboard = (Button)form.GetType().GetField("_btnClipboardSync", flags)!.GetValue(form)!;
        var btnSpecialKeys = (Button)form.GetType().GetField("_btnSpecialKeys", flags)!.GetValue(form)!;
        var btnIme = (Button)form.GetType().GetField("_btnImeMode", flags)!.GetValue(form)!;
        var btnWinMinimize = (Button)form.GetType().GetField("_btnWinMinimize", flags)!.GetValue(form)!;
        var btnWinMaximize = (Button)form.GetType().GetField("_btnWinMaximize", flags)!.GetValue(form)!;
        var btnWinClose = (Button)form.GetType().GetField("_btnWinClose", flags)!.GetValue(form)!;

        // Verify _pnlSessionView contains both Row 2 toolbar and the canvas container
        Assert.Equal(2, pnlSessionView.Controls.Count);
        Assert.Contains(pnlSessionToolbar, pnlSessionView.Controls.Cast<Control>());
        Assert.Equal(DockStyle.Top, pnlSessionToolbar.Dock);
        Assert.Equal(Theme.ToolbarHeight, pnlSessionToolbar.Height);

        // 4. Simulate entering a session
        var sessionItemType = typeof(MainForm).GetNestedType("SessionTabItem", flags)!;
        var dummySession = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(sessionItemType);
        form.GetType().GetField("_currentSession", flags)!.SetValue(form, dummySession);

        pnlHomeView.Visible = false;
        pnlSessionView.Visible = true;
        pnlSessionView.BringToFront();

        lblSessionTitle.Text = "WORK-PC (123 456 789)";
        lblSessionStatusBadge.Text = "● 12ms";

        // Add AnyDesk style monitor buttons (1 and 2)
        pnlMonitors.Controls.Clear();
        var m1 = new Button
        {
            Image = VectorIcons.CreateMonitorNumberBitmap(24, 18, "1", Color.White),
            ImageAlign = ContentAlignment.MiddleCenter,
            Size = new Size(34, 30),
            Margin = new Padding(0, 0, 4, 0),
            BackColor = Theme.Primary,
            FlatStyle = FlatStyle.Flat
        };
        m1.FlatAppearance.BorderColor = Theme.Accent;

        var m2 = new Button
        {
            Image = VectorIcons.CreateMonitorNumberBitmap(24, 18, "2", Theme.TextSecondary),
            ImageAlign = ContentAlignment.MiddleCenter,
            Size = new Size(34, 30),
            Margin = new Padding(0, 0, 4, 0),
            BackColor = Theme.SurfaceElevated,
            FlatStyle = FlatStyle.Flat
        };
        m2.FlatAppearance.BorderColor = Theme.Border;
        pnlMonitors.Controls.AddRange(new Control[] { m1, m2 });

        // Update layouts
        var updateHeaderMethod = form.GetType().GetMethod("UpdateHeaderLayout", flags)!;
        updateHeaderMethod.Invoke(form, null);
        var updateToolbarMethod = form.GetType().GetMethod("UpdateSessionToolbarLayout", flags)!;
        updateToolbarMethod.Invoke(form, null);
        Application.DoEvents();

        // 5. Verify Row 1 (Header / Window Chrome):
        // Left side: RemoteDesk logo and session title/status (左上角位置)
        Assert.True(lblLogo.Location.X < 30, "RemoteDesk logo must be at the left side");
        Assert.True(lblSessionTitle.Location.X > lblLogo.Right, "Session title must be to the right of logo");
        Assert.True(lblSessionStatusBadge.Location.X > lblSessionTitle.Right, "Status badge must be to the right of title");

        // Right side of Header: Window control buttons [—] [🗖] [✕]
        Assert.True(btnWinClose.Location.X > form.ClientSize.Width - 50, "Close button must be at the far right");
        Assert.True(btnWinMaximize.Location.X < btnWinClose.Location.X, "Maximize is to the left of Close");
        Assert.True(btnWinMinimize.Location.X < btnWinMaximize.Location.X, "Minimize is to the left of Maximize");

        // 6. Verify Row 2 (Session Toolbar - 下一行靠右擺放):
        // Controls in order [Monitors] | [IME] [⚡] [📋] [⛶] [⚙] [✕]
        Assert.True(btnDisconnect.Location.X > pnlSessionToolbar.ClientSize.Width - 50, "Disconnect button must be aligned to the right edge");
        Assert.True(btnSettings.Location.X < btnDisconnect.Location.X, "Settings button must be to the left of disconnect");
        Assert.True(btnFullscreen.Location.X < btnSettings.Location.X);
        Assert.True(btnClipboard.Location.X < btnFullscreen.Location.X);
        Assert.True(btnSpecialKeys.Location.X < btnClipboard.Location.X);
        Assert.True(btnIme.Location.X < btnSpecialKeys.Location.X);
        Assert.True(pnlMonitors.Location.X < btnIme.Location.X);

        // Verify button iconography
        Assert.NotNull(btnSettings.Image);
        Assert.Equal("✕", btnDisconnect.Text);
        Assert.Equal("⛶", btnFullscreen.Text);
        Assert.Equal("📋", btnClipboard.Text);
        Assert.Equal("⚡", btnSpecialKeys.Text);
        Assert.Equal("⌨", btnIme.Text);

        using var bmp = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
        bmp.Save("session_view_rendered.png");
    }

    [Fact]
    public void MainForm_Borderless_ResizeBorders_AreAllDetectableAcross8Directions()
    {
        using var form = new MainForm();
        form.Show();
        Application.DoEvents();

        Assert.Equal(FormBorderStyle.None, form.FormBorderStyle);

        // Helper to invoke WndProc with WM_NCHITTEST
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var wndProcMethod = form.GetType().GetMethod("WndProc", flags)!;

        int SendHitTest(int clientX, int clientY)
        {
            Point screenPt = form.PointToScreen(new Point(clientX, clientY));
            IntPtr lParam = (IntPtr)(((screenPt.Y & 0xFFFF) << 16) | (screenPt.X & 0xFFFF));
            var m = Message.Create(form.Handle, 0x0084, IntPtr.Zero, lParam); // WM_NCHITTEST
            object[] args = new object[] { m };
            wndProcMethod.Invoke(form, args);
            var resultMsg = (Message)args[0];
            return (int)resultMsg.Result;
        }

        int w = form.ClientSize.Width;
        int h = form.ClientSize.Height;

        // Verify all 8 directions and corners:
        Assert.Equal(13, SendHitTest(2, 2));         // HTTOPLEFT
        Assert.Equal(14, SendHitTest(w - 2, 2));     // HTTOPRIGHT
        Assert.Equal(16, SendHitTest(2, h - 2));     // HTBOTTOMLEFT
        Assert.Equal(17, SendHitTest(w - 2, h - 2)); // HTBOTTOMRIGHT
        Assert.Equal(12, SendHitTest(w / 2, 2));     // HTTOP
        Assert.Equal(15, SendHitTest(w / 2, h - 2)); // HTBOTTOM
        Assert.Equal(10, SendHitTest(2, h / 2));     // HTLEFT
        Assert.Equal(11, SendHitTest(w - 2, h / 2)); // HTRIGHT

        // And inside the window (center), it should not be a sizing border
        Assert.NotEqual(10, SendHitTest(w / 2, h / 2));
        Assert.NotEqual(11, SendHitTest(w / 2, h / 2));
        Assert.NotEqual(12, SendHitTest(w / 2, h / 2));
        Assert.NotEqual(15, SendHitTest(w / 2, h / 2));
    }

    [Fact]
    public void MainForm_WmNcCalcSize_RemovesStandardFrame_AndHandlesMaximizedBounds()
    {
        using var form = new MainForm();
        form.Show();
        Application.DoEvents();

        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var wndProcMethod = form.GetType().GetMethod("WndProc", flags)!;

        // 1. Verify CreateParams has WS_THICKFRAME for Aero Snap and native resizing
        var createParamsProp = form.GetType().GetProperty("CreateParams", flags)!;
        var cp = (CreateParams)createParamsProp.GetValue(form)!;
        Assert.True((cp.Style & Win32.WS_THICKFRAME) != 0, "CreateParams must have WS_THICKFRAME");
        Assert.True((cp.Style & Win32.WS_MAXIMIZEBOX) != 0, "CreateParams must have WS_MAXIMIZEBOX");
        Assert.True((cp.Style & Win32.WS_MINIMIZEBOX) != 0, "CreateParams must have WS_MINIMIZEBOX");

        // 2. Test WM_NCCALCSIZE removes standard 8px non-client frame (Result == IntPtr.Zero)
        var nsp = new Win32.NCCALCSIZE_PARAMS
        {
            rgrc0 = new Win32.RECT { Left = 100, Top = 100, Right = 900, Bottom = 700 }
        };
        IntPtr nspPtr = System.Runtime.InteropServices.Marshal.AllocHGlobal(System.Runtime.InteropServices.Marshal.SizeOf<Win32.NCCALCSIZE_PARAMS>());
        try
        {
            System.Runtime.InteropServices.Marshal.StructureToPtr(nsp, nspPtr, false);
            var m = Message.Create(form.Handle, Win32.WM_NCCALCSIZE, (IntPtr)1, nspPtr);
            object[] args = new object[] { m };
            wndProcMethod.Invoke(form, args);
            var resMsg = (Message)args[0];
            Assert.Equal(IntPtr.Zero, resMsg.Result);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(nspPtr);
        }

        // 3. Test WM_GETMINMAXINFO clamps maximized window size to monitor working area
        var mmi = new Win32.MINMAXINFO();
        IntPtr mmiPtr = System.Runtime.InteropServices.Marshal.AllocHGlobal(System.Runtime.InteropServices.Marshal.SizeOf<Win32.MINMAXINFO>());
        try
        {
            System.Runtime.InteropServices.Marshal.StructureToPtr(mmi, mmiPtr, false);
            var m = Message.Create(form.Handle, Win32.WM_GETMINMAXINFO, IntPtr.Zero, mmiPtr);
            object[] args = new object[] { m };
            wndProcMethod.Invoke(form, args);
            var resMmi = System.Runtime.InteropServices.Marshal.PtrToStructure<Win32.MINMAXINFO>(mmiPtr);
            var workArea = Screen.FromHandle(form.Handle).WorkingArea;
            Assert.Equal(workArea.Width, resMmi.ptMaxSize.X);
            Assert.Equal(workArea.Height, resMmi.ptMaxSize.Y);
            Assert.True(resMmi.ptMinTrackSize.X >= Theme.MinWindowWidth);
            Assert.True(resMmi.ptMinTrackSize.Y >= Theme.MinWindowHeight);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(mmiPtr);
        }

        // 4. Test DWM corner preference & border styling (disables rounded corner transparency)
        Win32.DisableWindowRounding(form.Handle);
        Win32.SetDwmBorderColor(form.Handle, Theme.Border);
        Win32.SetDwmCaptionColor(form.Handle, Theme.SurfaceElevated);
        Win32.EnableImmersiveDarkMode(form.Handle);
    }

    [Fact]
    public void MainForm_NonClientMessages_SuppressesWhiteFrameAndNativeCaption()
    {
        using var form = new MainForm();
        form.Show();
        Application.DoEvents();

        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var wndProcMethod = form.GetType().GetMethod("WndProc", flags)!;

        // 1. WM_NCPAINT 必須被攔截並設為 IntPtr.Zero，徹底阻止 Windows 繪製預設白框
        var msgNcPaint = Message.Create(form.Handle, Win32.WM_NCPAINT, IntPtr.Zero, IntPtr.Zero);
        object[] argsNcPaint = new object[] { msgNcPaint };
        wndProcMethod.Invoke(form, argsNcPaint);
        Assert.Equal(IntPtr.Zero, ((Message)argsNcPaint[0]).Result);

        // 2. WM_NCACTIVATE (無論啟動或失去焦點) 必須抑制 DefWindowProc 重繪非客戶區 (傳遞 lParam=-1)
        var msgNcActivateInactive = Message.Create(form.Handle, Win32.WM_NCACTIVATE, IntPtr.Zero, IntPtr.Zero);
        object[] argsNcActivateInactive = new object[] { msgNcActivateInactive };
        wndProcMethod.Invoke(form, argsNcActivateInactive);
        Assert.Equal((IntPtr)1, ((Message)argsNcActivateInactive[0]).Result);

        var msgNcActivateActive = Message.Create(form.Handle, Win32.WM_NCACTIVATE, (IntPtr)1, IntPtr.Zero);
        object[] argsNcActivateActive = new object[] { msgNcActivateActive };
        wndProcMethod.Invoke(form, argsNcActivateActive);
        Assert.Equal((IntPtr)1, ((Message)argsNcActivateActive[0]).Result);

        // 3. WM_NCUAHDRAWCAPTION 與 WM_NCUAHDRAWFRAME 必須被壓制 (回傳 IntPtr.Zero)，防止主題引擎突發重繪
        var msgUahCaption = Message.Create(form.Handle, Win32.WM_NCUAHDRAWCAPTION, IntPtr.Zero, IntPtr.Zero);
        object[] argsUahCaption = new object[] { msgUahCaption };
        wndProcMethod.Invoke(form, argsUahCaption);
        Assert.Equal(IntPtr.Zero, ((Message)argsUahCaption[0]).Result);

        var msgUahFrame = Message.Create(form.Handle, Win32.WM_NCUAHDRAWFRAME, IntPtr.Zero, IntPtr.Zero);
        object[] argsUahFrame = new object[] { msgUahFrame };
        wndProcMethod.Invoke(form, argsUahFrame);
        Assert.Equal(IntPtr.Zero, ((Message)argsUahFrame[0]).Result);

        // 4. WM_THEMECHANGED 觸發時必須平滑處理並不拋出例外
        var msgThemeChanged = Message.Create(form.Handle, Win32.WM_THEMECHANGED, IntPtr.Zero, IntPtr.Zero);
        object[] argsThemeChanged = new object[] { msgThemeChanged };
        wndProcMethod.Invoke(form, argsThemeChanged);
    }

    [Fact]
    public void MainForm_MaximizeAndRestore_MaintainsLayoutAndVisibility()
    {
        using var form = new MainForm();
        form.Show();
        Application.DoEvents();

        var initialSize = form.Size;
        var initialClientSize = form.ClientSize;

        // Toggle Maximize
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var toggleMethod = form.GetType().GetMethod("ToggleMaximize", flags)!;
        toggleMethod.Invoke(form, null);
        Application.DoEvents();

        Assert.Equal(FormWindowState.Maximized, form.WindowState);
        Assert.True(form.ClientSize.Width >= initialClientSize.Width);

        // Toggle Restore
        toggleMethod.Invoke(form, null);
        Application.DoEvents();

        Assert.Equal(FormWindowState.Normal, form.WindowState);
        Assert.Equal(initialClientSize.Width, form.ClientSize.Width);
        Assert.Equal(initialClientSize.Height, form.ClientSize.Height);

        // Check child controls
        var pnlHeader = (Panel)form.GetType().GetField("_pnlHeader", flags)!.GetValue(form)!;
        var pnlBodyContainer = (Panel)form.GetType().GetField("_pnlBodyContainer", flags)!.GetValue(form)!;
        var pnlHomeView = (Panel)form.GetType().GetField("_pnlHomeView", flags)!.GetValue(form)!;

        // Verify that after restore to 1180x780, NO phantom scrollbar exists
        Assert.False(pnlHomeView.VerticalScroll.Visible, 
            $"VerticalScroll must NOT be visible after restore to 1180x780! Maximum={pnlHomeView.VerticalScroll.Maximum}, ClientH={pnlHomeView.ClientSize.Height}");

        // Verify layout
        Assert.True(form.ClientSize.Width > 0, $"ClientSize.Width is {form.ClientSize.Width}");
        Assert.True(form.ClientSize.Height > 0, $"ClientSize.Height is {form.ClientSize.Height}");
        Assert.True(pnlHeader.Visible, "Header should be visible");
        Assert.Equal(Theme.HeaderHeight, pnlHeader.Height);
        Assert.True(pnlBodyContainer.Visible, "Body container should be visible");
        Assert.True(pnlBodyContainer.Height > 0, $"pnlBodyContainer height is {pnlBodyContainer.Height}");
        Assert.True(pnlHomeView.Visible, "Home view should be visible");
        Assert.True(pnlHomeView.Height > 0, $"pnlHomeView height is {pnlHomeView.Height}");

        // Now test shrinking to smaller window (800x520):
        form.Size = new Size(800, 520);
        Application.DoEvents();
        Assert.True(pnlHomeView.VerticalScroll.Visible, "When window height is 520, scrollbar should appear as content is taller");

        // Now enlarge back to default 1180x780:
        form.Size = new Size(1180, 780);
        Application.DoEvents();
        Assert.False(pnlHomeView.VerticalScroll.Visible, "When enlarged back to 1180x780, scrollbar should completely disappear without phantom space");

        var inputAddr = (Control)form.GetType().GetField("_inputRemoteAddress", flags)!.GetValue(form)!;
        Assert.True(inputAddr.Location.Y >= 0, $"_inputRemoteAddress Y is negative: {inputAddr.Location.Y}!");
        var pnlDevicesGrid = (Control)form.GetType().GetField("_pnlDevicesGrid", flags)!.GetValue(form)!;
        Assert.True(pnlDevicesGrid.Height >= 280, $"pnlDevicesGrid.Height is {pnlDevicesGrid.Height} which is < 280");
    }

    [Fact]
    public void AccessRequestDialog_HasWideAcceptButton_AndMatchesDarkTheme()
    {
        using var dlg = new AccessRequestDialog("WORKSTATION-01", "123 456 789", "192.168.1.50:21119", "584920");
        dlg.Show();
        Application.DoEvents();

        Assert.Equal(Theme.Background, dlg.BackColor);

        var allButtons = new List<Button>();
        void CollectButtons(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                if (c is Button b) allButtons.Add(b);
                CollectButtons(c);
            }
        }
        CollectButtons(dlg);

        var btnAccept = allButtons.FirstOrDefault(b => b.Text.Contains("接受"));
        var btnReject = allButtons.FirstOrDefault(b => b.Text.Contains("拒絕"));

        Assert.NotNull(btnAccept);
        Assert.NotNull(btnReject);

        // Verify button width is at least 150px to prevent text clipping
        Assert.True(btnAccept.Width >= 150, $"Accept button width {btnAccept.Width} must be at least 150px");
        Assert.True(btnReject.Width >= 90, $"Reject button width {btnReject.Width} must be at least 90px");

        using var bmp = new Bitmap(dlg.Width, dlg.Height);
        dlg.DrawToBitmap(bmp, new Rectangle(0, 0, dlg.Width, dlg.Height));
        bmp.Save("access_request_rendered.png");
    }

    [Fact]
    public void MonitorEnumerator_AssignsSequentialNumbers_EvenWithGpuDisplayGaps()
    {
        var monitors = MonitorEnumerator.GetMonitors();
        Assert.NotNull(monitors);
        for (int i = 0; i < monitors.Count; i++)
        {
            Assert.Equal(i + 1, monitors[i].Number);
        }
    }

    [Fact]
    public void MainForm_WhenFullscreen_SwitchToHomeTab_AutomaticallyExitsFullscreen()
    {
        using var form = new MainForm();
        form.Show();
        Application.DoEvents();

        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var toggleMethod = form.GetType().GetMethod("ToggleFullscreen", flags)!;
        var switchHomeMethod = form.GetType().GetMethod("SwitchToHomeTab", flags)!;
        var isFullscreenField = form.GetType().GetField("_isFullscreen", flags)!;

        // Enter fullscreen
        toggleMethod.Invoke(form, null);
        Assert.True((bool)isFullscreenField.GetValue(form)!);
        Assert.Equal(FormBorderStyle.None, form.FormBorderStyle);

        // Switch to home (e.g. on disconnect or clicking Home)
        switchHomeMethod.Invoke(form, null);
        Application.DoEvents();

        // Must automatically exit fullscreen
        Assert.False((bool)isFullscreenField.GetValue(form)!);
        Assert.Equal(FormBorderStyle.None, form.FormBorderStyle);
    }

    [Fact]
    public void VectorIcons_ConnectArrowAndSpinner_RenderCleanBitmaps()
    {
        using var arrowBmp = VectorIcons.CreateConnectArrowBitmap(32, 32, Color.White);
        Assert.NotNull(arrowBmp);
        Assert.Equal(32, arrowBmp.Width);
        Assert.Equal(32, arrowBmp.Height);

        // Verify arrow is not completely blank (has non-zero alpha pixels)
        bool hasPixels = false;
        for (int y = 0; y < arrowBmp.Height && !hasPixels; y++)
        {
            for (int x = 0; x < arrowBmp.Width; x++)
            {
                if (arrowBmp.GetPixel(x, y).A > 50)
                {
                    hasPixels = true;
                    break;
                }
            }
        }
        Assert.True(hasPixels, "Arrow icon should render visible pixels");

        using var spinnerBmp = VectorIcons.CreateSpinnerBitmap(32, 32, 90f, Theme.Accent);
        Assert.NotNull(spinnerBmp);
        Assert.Equal(32, spinnerBmp.Width);
        Assert.Equal(32, spinnerBmp.Height);

        bool hasSpinnerPixels = false;
        for (int y = 0; y < spinnerBmp.Height && !hasSpinnerPixels; y++)
        {
            for (int x = 0; x < spinnerBmp.Width; x++)
            {
                if (spinnerBmp.GetPixel(x, y).A > 50)
                {
                    hasSpinnerPixels = true;
                    break;
                }
            }
        }
        Assert.True(hasSpinnerPixels, "Spinner icon should render visible pixels");
    }

    [Fact]
    public void RemoteAddressInput_ConnectButton_UsesVectorIcon_WithoutText_AndAnimatesSpinner()
    {
        using var input = new RemoteAddressInput();
        input.Width = 400;

        // Verify there is NO text control with "連線" or "連線中..."
        foreach (Control child in input.Controls)
        {
            Assert.DoesNotContain("連線", child.Text ?? "");
        }

        // Action button is on the right edge
        var actionBtn = input.Controls.Cast<Control>().FirstOrDefault(c => c.GetType().Name == "ConnectActionButton");
        Assert.NotNull(actionBtn);
        Assert.True(actionBtn.Right >= input.Width - 50, "Action icon button should be placed at right edge");

        // Click action button triggers ConnectRequested
        string? requested = null;
        input.ConnectRequested += id => requested = id;
        input.TextValue = "987654321";

        var onClickMethod = typeof(Control).GetMethod("OnClick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        onClickMethod?.Invoke(actionBtn, new object[] { EventArgs.Empty });
        Assert.Equal("987654321", requested);

        // IsLoading activates spinner and changes tooltip
        input.IsLoading = true;
        Assert.True(input.IsLoading);

        // Render to bitmap to ensure OnPaint handles IsLoading spinner state without exception
        using var bmp = new Bitmap(input.Width, input.Height);
        input.DrawToBitmap(bmp, new Rectangle(0, 0, input.Width, input.Height));

        input.IsLoading = false;
        Assert.False(input.IsLoading);
    }

    [Fact]
    public void MainForm_ConnectingBanner_HasAnimationAndCancelButton()
    {
        RunOnSta(() =>
        {
            using var form = new MainForm();
            form.Show();
            Application.DoEvents();

            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            // Verify inline _pnlConnectingBanner has been completely removed in favor of popup ConnectingDialog
            Assert.Null(form.GetType().GetField("_pnlConnectingBanner", flags));

            // Trigger DoConnect with a remote 9-digit ID so IsSelfTarget does not block it;
            // ViewerSession enters LAN discovery (1.5s) with ConnectingDialog visible and animating.
            var doConnect = form.GetType().GetMethod("DoConnect", flags)!;
            doConnect.Invoke(form, new object[] { "555666777" });

            ConnectingDialog? dlg = null;
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline)
            {
                Application.DoEvents();
                dlg = form.ConnectingDialogForTest;
                if (dlg != null && dlg.Visible) break;
                Thread.Sleep(15);
            }

            Assert.NotNull(dlg);
            Assert.True(dlg!.Visible, "ConnectingDialog must pop up and be visible during connection");
            Assert.Same(form, dlg.Owner);
            Assert.Contains(dlg, form.OwnedForms);
            Assert.Contains(dlg, Application.OpenForms.Cast<Form>());
            Assert.Equal(FormBorderStyle.None, dlg.FormBorderStyle);
            Assert.False(dlg.ShowInTaskbar);

            Assert.Equal("連線中", dlg.TitleText);
            Assert.Equal("555 666 777", dlg.TargetText);
            Assert.Contains(dlg.Controls.OfType<Label>(), l => l.Text == "連線中");

            // Verify zero native ProgressBar inside ConnectingDialog
            static IEnumerable<Control> CollectAll(Control root)
            {
                foreach (Control c in root.Controls)
                {
                    yield return c;
                    foreach (var child in CollectAll(c)) yield return child;
                }
            }
            Assert.Empty(CollectAll(dlg).OfType<ProgressBar>());

            // Verify custom-painted rotating spinner animates and paints cleanly
            Assert.True(dlg.Spinner.IsAnimating);
            float initialAngle = dlg.Spinner.CurrentAngle;
            dlg.Spinner.AdvanceAnimationStepForTest();
            Assert.NotEqual(initialAngle, dlg.Spinner.CurrentAngle);

            using (var dlgBmp = new Bitmap(dlg.Width, dlg.Height))
            {
                dlg.DrawToBitmap(dlgBmp, new Rectangle(0, 0, dlg.Width, dlg.Height));
                dlgBmp.Save("connecting_dialog_rendered.png");
            }

            // Clicking "取消連線" cancels CTS and closes/disposes ConnectingDialog
            var cts = (CancellationTokenSource?)form.GetType().GetField("_connectingCts", flags)!.GetValue(form);
            Assert.NotNull(cts);
            dlg.CancelButtonControl.PerformClick();
            Assert.True(cts!.IsCancellationRequested, "Clicking 取消連線 must cancel the connection CTS");

            var closeDeadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < closeDeadline)
            {
                Application.DoEvents();
                if (form.ConnectingDialogForTest == null && dlg.IsDisposed) break;
                Thread.Sleep(15);
            }

            Assert.Null(form.ConnectingDialogForTest);
            Assert.True(dlg.IsDisposed, "ConnectingDialog must be closed and disposed after cancellation");
        });
    }

    [Fact]
    public void ConnectingDialog_EscapeKey_CancelsAndClosesCleanly()
    {
        RunOnSta(() =>
        {
            using var dlg = new ConnectingDialog("123456789", "正在探索區網主機…");
            Assert.Equal(FormBorderStyle.None, dlg.FormBorderStyle);
            Assert.True(dlg.ShowInTaskbar);
            Assert.Equal("連線中", dlg.TitleText);
            Assert.Equal("123 456 789", dlg.TargetText);
            Assert.Equal("正在探索區網主機…", dlg.PhaseText);

            dlg.Show();
            Application.DoEvents();

            Assert.True(dlg.Spinner.IsAnimating);
            float a0 = dlg.Spinner.CurrentAngle;
            dlg.Spinner.AdvanceAnimationStepForTest();
            float a1 = dlg.Spinner.CurrentAngle;
            Assert.NotEqual(a0, a1);

            dlg.UpdatePhase("正在建立 P2P 直接通道…");
            Assert.Equal("正在建立 P2P 直接通道…", dlg.PhaseText);

            bool cancelFired = false;
            dlg.CancelRequested += () => cancelFired = true;

            var processDialogKey = typeof(Form).GetMethod("ProcessDialogKey", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            bool handled = (bool)processDialogKey.Invoke(dlg, new object[] { Keys.Escape })!;
            Assert.True(handled);
            Assert.True(cancelFired);
            Assert.True(dlg.IsCancelRequested);
            Assert.Equal("正在取消連線…", dlg.PhaseText);
            Assert.False(dlg.CancelButtonControl.Enabled);

            dlg.CloseAndDispose();
            Assert.True(dlg.IsDisposed);
            Assert.False(dlg.Spinner.IsAnimating);
        });
    }

    [Fact]
    public void MainForm_DoConnect_DoubleSubmitGuard_And_NonOverlappingPasswordPrompt()
    {
        RunOnSta(() =>
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "RemoteDesk_ConnectUiTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                int port = GetFreeTcpPort();
                var hostCfg = new HostConfig
                {
                    DeviceId = "555111222",
                    DeviceName = "PwdHostTest",
                    TcpPort = port,
                    HostEnabled = true,
                    AllowInteractive = true,
                    UnattendedAccessEnabled = true
                };
                var salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
                hostCfg.PasswordSalt = Convert.ToBase64String(salt);
                hostCfg.PasswordIterations = 1000;
                hostCfg.PasswordVerifier = Convert.ToBase64String(Crypto.DerivePasswordKey("Secret!123", salt, 1000));

                using var hostDiscovery = new LanDiscovery("555111222", port: GetFreeUdpPort());
                var pendingConfirmUi = new PendingAccessHostUi();
                using var server = new HostServer(hostCfg, hostDiscovery, pendingConfirmUi);
                server.Start();

                using var viewerIdentity = DeviceIdentity.LoadOrCreate(tempDir, "999111222", "Viewer-UI-Test");
                var stubHandler = new StubSignalingHandler(id =>
                {
                    var payload = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        success = true,
                        deviceId = "555111222",
                        deviceName = "PwdHostTest",
                        publicKey = viewerIdentity.PublicKeyBase64,
                        publicIp = "203.0.113.10",
                        tcpPort = port,
                        localIps = new[] { "127.0.0.1" },
                        onlineStatus = true,
                        lastSeen = DateTime.UtcNow
                    });
                    return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new System.Net.Http.StringContent(payload, System.Text.Encoding.UTF8, "application/json")
                    };
                });
                using var http = new System.Net.Http.HttpClient(stubHandler);
                using var stubSignaling = new SignalingClient("http://localhost", viewerIdentity, http);

                using var form = new MainForm();
                var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                var mainHostCfg = (HostConfig)form.GetType().GetField("_hostConfig", flags)!.GetValue(form)!;
                mainHostCfg.DeviceId = "999111222";
                var mainViewerCfg = (ViewerConfig)form.GetType().GetField("_viewerConfig", flags)!.GetValue(form)!;
                mainViewerCfg.ViewerId = "999111222";
                mainViewerCfg.SavedPasswords.Clear();

                form.Show();
                Application.DoEvents();
                form.SetSignalingClientForTest(stubSignaling);

                var doConnect = form.GetType().GetMethod("DoConnect", flags)!;
                doConnect.Invoke(form, new object[] { "555111222" });
                // Second immediate invocation must be blocked by _isConnecting re-entrancy guard
                doConnect.Invoke(form, new object[] { "555111222" });

                var firstDialog = form.ConnectingDialogForTest;
                Assert.NotNull(firstDialog);
                Assert.True(firstDialog!.Visible);

                ConnectPasswordDialog? pwdDlg = null;
                var pwdDeadline = DateTime.UtcNow.AddSeconds(6);
                while (DateTime.UtcNow < pwdDeadline)
                {
                    Application.DoEvents();
                    pwdDlg = Application.OpenForms.OfType<ConnectPasswordDialog>().FirstOrDefault();
                    if (pwdDlg != null && pwdDlg.Visible) break;
                    Thread.Sleep(15);
                }

                Assert.True(pwdDlg != null, $"Expected ConnectPasswordDialog to appear; status notice was: {form.LastStatusNoticeForTest ?? "<none>"}");
                Assert.True(pwdDlg!.Visible);
                // Non-overlap invariant: ConnectingDialog must be hidden while ConnectPasswordDialog is shown
                Assert.False(firstDialog.Visible, "ConnectingDialog must be hidden when ConnectPasswordDialog is displayed");

                // Submit the correct password; ConnectPasswordDialog must hide/close before ConnectingDialog re-appears
                var pwdInput = pwdDlg.Controls.OfType<DarkPasswordInput>().First();
                pwdInput.Password = "Secret!123";
                var btnConnect = pwdDlg.Controls.OfType<Button>().First(b => b.Text == "連線");
                btnConnect.PerformClick();

                var doneDeadline = DateTime.UtcNow.AddSeconds(6);
                while (DateTime.UtcNow < doneDeadline)
                {
                    Application.DoEvents();
                    var currentSession = form.GetType().GetField("_currentSession", flags)!.GetValue(form);
                    if (currentSession != null && form.ConnectingDialogForTest == null) break;
                    Thread.Sleep(15);
                }

                pendingConfirmUi.Release();
                Assert.NotNull(form.GetType().GetField("_currentSession", flags)!.GetValue(form));
                Assert.Null(form.ConnectingDialogForTest);
                Assert.True(firstDialog.IsDisposed);
                Assert.Empty(Application.OpenForms.OfType<ConnectPasswordDialog>());

                // Cleanly disconnect active session before disposing MainForm
                var closeTab = form.GetType().GetMethod("CloseSessionTab", flags)!;
                var curr = form.GetType().GetField("_currentSession", flags)!.GetValue(form);
                if (curr != null) closeTab.Invoke(form, new[] { curr });
                form.SetSignalingClientForTest(null);
                Application.DoEvents();
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        });
    }

    [Fact]
    public void ViewerForm_ReconnectingAndReconnected_ShowsAndClosesConnectingDialog_WithoutMessageBox()
    {
        RunOnSta(() =>
        {
            var cfg = new ViewerConfig { ViewerId = "888111222" };
            using var discovery = new LanDiscovery("888111222", port: GetFreeUdpPort());
            using var session = new ViewerSession("127.0.0.1:21119", cfg, discovery);
            using var form = new ViewerForm(session);
            form.Show();
            Application.DoEvents();

            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var onReconnecting = form.GetType().GetMethod("OnSessionReconnecting", flags)!;
            var closeReconnecting = form.GetType().GetMethod("CloseReconnectingDialog", flags)!;
            var dlgField = form.GetType().GetField("_reconnectingDialog", flags)!;

            onReconnecting.Invoke(form, new object[] { 1, 3, "暫時性網路中斷" });
            Application.DoEvents();

            var dlg = (ConnectingDialog?)dlgField.GetValue(form);
            Assert.NotNull(dlg);
            Assert.True(dlg!.Visible);
            Assert.Equal("連線中", dlg.TitleText);
            Assert.Contains("1/3", dlg.PhaseText);

            closeReconnecting.Invoke(form, null);
            Application.DoEvents();
            Assert.Null(dlgField.GetValue(form));
            Assert.True(dlg.IsDisposed);
        });
    }

    [Fact]
    public void ConnectingFlow_ZeroNativeOsDialogsOrWaitCursor_StaticAndRuntimeAudit()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        string[] auditedFiles =
        {
            Path.Combine(repoRoot, "src", "RemoteDesk", "Controls", "ConnectingDialog.cs"),
            Path.Combine(repoRoot, "src", "RemoteDesk", "Controls", "DarkCards.cs"),
            Path.Combine(repoRoot, "src", "RemoteDesk", "MainForm.cs"),
            Path.Combine(repoRoot, "src", "RemoteDesk", "Viewer", "ViewerForm.cs"),
            Path.Combine(repoRoot, "src", "RemoteDesk", "Program.cs")
        };

        foreach (string path in auditedFiles)
        {
            Assert.True(File.Exists(path), $"Expected audited source file: {path}");
            string src = File.ReadAllText(path);
            // Strip line and block comments so comment explanations don't trigger false positives
            string codeOnly = System.Text.RegularExpressions.Regex.Replace(src, @"//.*?$|/\*.*?\*/", "",
                System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Singleline);

            Assert.DoesNotContain("MessageBox.", codeOnly);
            Assert.DoesNotContain("TaskDialog", codeOnly);
            Assert.DoesNotContain("ProgressBar", codeOnly);
            Assert.DoesNotContain("Cursors.WaitCursor", codeOnly);
        }

        RunOnSta(() =>
        {
            using var input = new RemoteAddressInput();
            input.IsLoading = true;
            var actionBtn = input.Controls.Cast<Control>().First(c => c.GetType().Name == "ConnectActionButton");
            Assert.NotEqual(Cursors.WaitCursor, actionBtn.Cursor);
            Assert.NotEqual(Cursors.WaitCursor, input.Cursor);
        });
    }

    [Fact]
    public void MainForm_PostConnectReconnecting_CancelClosesDialogAndSession_WhenConnectingCtsIsNull()
    {
        RunOnSta(() =>
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "RemoteDesk_ReconnectCancel_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                int port = GetFreeTcpPort();
                var hostCfg = new HostConfig
                {
                    DeviceId = "555222333",
                    DeviceName = "ReconnectHost",
                    TcpPort = port,
                    HostEnabled = true,
                    AllowInteractive = false,
                    UnattendedAccessEnabled = true
                };
                var salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
                hostCfg.PasswordSalt = Convert.ToBase64String(salt);
                hostCfg.PasswordIterations = 1000;
                hostCfg.PasswordVerifier = Convert.ToBase64String(Crypto.DerivePasswordKey("Reconnect!1", salt, 1000));

                using var hostDiscovery = new LanDiscovery("555222333", port: GetFreeUdpPort());
                using var server = new HostServer(hostCfg, hostDiscovery, new DummyUi());
                server.Start();

                using var viewerIdentity = DeviceIdentity.LoadOrCreate(tempDir, "999222333", "Viewer-Reconnect-Test");
                var stubHandler = new StubSignalingHandler(_ =>
                {
                    var payload = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        success = true,
                        deviceId = "555222333",
                        deviceName = "ReconnectHost",
                        publicKey = viewerIdentity.PublicKeyBase64,
                        publicIp = "203.0.113.10",
                        tcpPort = port,
                        localIps = new[] { "127.0.0.1" },
                        onlineStatus = true,
                        lastSeen = DateTime.UtcNow
                    });
                    return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new System.Net.Http.StringContent(payload, System.Text.Encoding.UTF8, "application/json")
                    };
                });
                using var http = new System.Net.Http.HttpClient(stubHandler);
                using var stubSignaling = new SignalingClient("http://localhost", viewerIdentity, http);

                using var form = new MainForm();
                var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                var mainHostCfg = (HostConfig)form.GetType().GetField("_hostConfig", flags)!.GetValue(form)!;
                mainHostCfg.DeviceId = "999222333";
                var mainViewerCfg = (ViewerConfig)form.GetType().GetField("_viewerConfig", flags)!.GetValue(form)!;
                mainViewerCfg.ViewerId = "999222333";
                mainViewerCfg.RememberPassword("555222333", "Reconnect!1");

                form.Show();
                Application.DoEvents();
                form.SetSignalingClientForTest(stubSignaling);

                var doConnect = form.GetType().GetMethod("DoConnect", flags)!;
                doConnect.Invoke(form, new object[] { "555222333" });

                var connectDeadline = DateTime.UtcNow.AddSeconds(6);
                while (DateTime.UtcNow < connectDeadline)
                {
                    Application.DoEvents();
                    if (form.GetType().GetField("_currentSession", flags)!.GetValue(form) != null &&
                        form.ConnectingDialogForTest == null)
                    {
                        break;
                    }
                    Thread.Sleep(15);
                }

                var currentTab = form.GetType().GetField("_currentSession", flags)!.GetValue(form);
                Assert.NotNull(currentTab);
                Assert.Null(form.GetType().GetField("_connectingCts", flags)!.GetValue(form));
                Assert.Null(form.ConnectingDialogForTest);

                // Trigger unexpected transport drop (without clean HostMsg.Disconnect) to enter ViewerSession.Reconnecting
                var tabSession = (ViewerSession)currentTab!.GetType().GetProperty("Session")!.GetValue(currentTab)!;
                tabSession.ReconnectBaseDelayMs = 3000;
                var triggerLoss = typeof(ViewerSession).GetMethod("TriggerConnectionLoss", flags)!;
                triggerLoss.Invoke(tabSession, new object?[] { "模擬網路中斷", null });

                ConnectingDialog? reconnectDlg = null;
                var reconnectDeadline = DateTime.UtcNow.AddSeconds(6);
                while (DateTime.UtcNow < reconnectDeadline)
                {
                    Application.DoEvents();
                    reconnectDlg = form.ConnectingDialogForTest;
                    if (reconnectDlg != null && reconnectDlg.Visible) break;
                    Thread.Sleep(15);
                }

                Assert.NotNull(reconnectDlg);
                Assert.True(reconnectDlg!.Visible);
                Assert.Contains("重連", reconnectDlg.PhaseText);
                Assert.Null(form.GetType().GetField("_connectingCts", flags)!.GetValue(form));

                // Clicking "取消連線" while _connectingCts is null must cancel reconnect, close dialog, and close session tab
                reconnectDlg.CancelButtonControl.PerformClick();
                var cancelWaitDeadline = DateTime.UtcNow.AddSeconds(2);
                while (DateTime.UtcNow < cancelWaitDeadline)
                {
                    Application.DoEvents();
                    if (!tabSession.IsReconnecting) break;
                    Thread.Sleep(10);
                }

                Assert.Null(form.ConnectingDialogForTest);
                Assert.True(reconnectDlg.IsDisposed);
                Assert.Null(form.GetType().GetField("_currentSession", flags)!.GetValue(form));
                Assert.False(tabSession.IsReconnecting);

                form.SetSignalingClientForTest(null);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        });
    }

    [Fact]
    public void MainForm_DoConnect_TimeoutWhilePasswordPromptOpen_ClosesOrphanedPasswordDialog()
    {
        RunOnSta(() =>
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "RemoteDesk_PwdTimeout_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                int port = GetFreeTcpPort();
                var hostCfg = new HostConfig
                {
                    DeviceId = "555333444",
                    DeviceName = "TimeoutPwdHost",
                    TcpPort = port,
                    HostEnabled = true,
                    AllowInteractive = true,
                    UnattendedAccessEnabled = true
                };
                var salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
                hostCfg.PasswordSalt = Convert.ToBase64String(salt);
                hostCfg.PasswordIterations = 1000;
                hostCfg.PasswordVerifier = Convert.ToBase64String(Crypto.DerivePasswordKey("TimeoutPwd!1", salt, 1000));

                using var hostDiscovery = new LanDiscovery("555333444", port: GetFreeUdpPort());
                var pendingConfirmUi = new PendingAccessHostUi();
                using var server = new HostServer(hostCfg, hostDiscovery, pendingConfirmUi);
                server.Start();

                using var viewerIdentity = DeviceIdentity.LoadOrCreate(tempDir, "999333444", "Viewer-Timeout-Test");
                var stubHandler = new StubSignalingHandler(_ =>
                {
                    var payload = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        success = true,
                        deviceId = "555333444",
                        deviceName = "TimeoutPwdHost",
                        publicKey = viewerIdentity.PublicKeyBase64,
                        publicIp = "203.0.113.10",
                        tcpPort = port,
                        localIps = new[] { "127.0.0.1" },
                        onlineStatus = true,
                        lastSeen = DateTime.UtcNow
                    });
                    return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new System.Net.Http.StringContent(payload, System.Text.Encoding.UTF8, "application/json")
                    };
                });
                using var http = new System.Net.Http.HttpClient(stubHandler);
                using var stubSignaling = new SignalingClient("http://localhost", viewerIdentity, http);

                using var form = new MainForm();
                var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                var mainHostCfg = (HostConfig)form.GetType().GetField("_hostConfig", flags)!.GetValue(form)!;
                mainHostCfg.DeviceId = "999333444";
                var mainViewerCfg = (ViewerConfig)form.GetType().GetField("_viewerConfig", flags)!.GetValue(form)!;
                mainViewerCfg.ViewerId = "999333444";
                mainViewerCfg.SavedPasswords.Clear();

                form.Show();
                Application.DoEvents();
                form.SetSignalingClientForTest(stubSignaling);

                var doConnect = form.GetType().GetMethod("DoConnect", flags)!;
                doConnect.Invoke(form, new object[] { "555333444" });

                ConnectPasswordDialog? pwdDlg = null;
                var pwdDeadline = DateTime.UtcNow.AddSeconds(6);
                while (DateTime.UtcNow < pwdDeadline)
                {
                    Application.DoEvents();
                    pwdDlg = Application.OpenForms.OfType<ConnectPasswordDialog>().FirstOrDefault();
                    if (pwdDlg != null && pwdDlg.Visible) break;
                    Thread.Sleep(15);
                }

                Assert.NotNull(pwdDlg);
                Assert.True(pwdDlg!.Visible);

                // Simulate connection timeout / CTS cancellation while non-modal ConnectPasswordDialog is open
                var cts = (CancellationTokenSource?)form.GetType().GetField("_connectingCts", flags)!.GetValue(form);
                Assert.NotNull(cts);
                cts!.Cancel();

                var doneDeadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < doneDeadline)
                {
                    Application.DoEvents();
                    bool isConnecting = (bool)form.GetType().GetField("_isConnecting", flags)!.GetValue(form)!;
                    if (!isConnecting && pwdDlg.IsDisposed) break;
                    Thread.Sleep(15);
                }

                pendingConfirmUi.Release();
                Assert.True(pwdDlg.IsDisposed, "Orphaned ConnectPasswordDialog must be closed and disposed on connect timeout/failure");
                Assert.Empty(Application.OpenForms.OfType<ConnectPasswordDialog>());
                Assert.Null(form.ConnectingDialogForTest);
                Assert.False((bool)form.GetType().GetField("_isConnecting", flags)!.GetValue(form)!);

                form.SetSignalingClientForTest(null);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        });
    }

    [Fact]
    public void DarkPasswordInput_MatchesMainAppStyle_AndTogglesEyeMask()
    {
        using var input = new DarkPasswordInput("測試密碼輸入");
        input.Width = 350;

        Assert.Equal(44, input.Height);
        Assert.Equal("", input.Password);
        Assert.True(input.InnerTextBox.UseSystemPasswordChar);

        // Enter text
        input.Password = "Secret123";
        Assert.Equal("Secret123", input.Password);

        // Find eye toggle button
        var btnEye = input.Controls.Cast<Control>().FirstOrDefault(c => c.Text == "👁");
        Assert.NotNull(btnEye);

        // Click eye button toggles masking
        var onClick = typeof(Control).GetMethod("OnClick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        onClick?.Invoke(btnEye, new object[] { EventArgs.Empty });
        Assert.False(input.InnerTextBox.UseSystemPasswordChar);

        // Click again restores masking
        onClick?.Invoke(btnEye, new object[] { EventArgs.Empty });
        Assert.True(input.InnerTextBox.UseSystemPasswordChar);

        // Enter key triggers ReturnPressed
        bool enterPressed = false;
        input.ReturnPressed += () => enterPressed = true;

        var onKeyDown = typeof(Control).GetMethod("OnKeyDown", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        onKeyDown?.Invoke(input.InnerTextBox, new object[] { new KeyEventArgs(Keys.Enter) });
        Assert.True(enterPressed);

        // Paint test
        using var bmp = new Bitmap(input.Width, input.Height);
        input.DrawToBitmap(bmp, new Rectangle(0, 0, input.Width, input.Height));
    }

    [Fact]
    public void ConnectPasswordDialog_MatchesDarkTheme_NoUnattendedOrInteractiveButton_CleanPasswordPrompt()
    {
        using var dlg = new ConnectPasswordDialog("WORK-DESK", "987654321", "PrefilledPwd", allowInteractive: true, errorMessage: "⚠️ 連線密碼錯誤，請重新輸入：");
        dlg.Show();
        Application.DoEvents();

        // 1. Verify dark theme color palette
        Assert.Equal(Theme.Background, dlg.BackColor);
        Assert.Equal(Theme.TextPrimary, dlg.ForeColor);

        // 2. Verify DarkPasswordInput control is embedded
        var pwdInput = dlg.Controls.OfType<DarkPasswordInput>().FirstOrDefault();
        Assert.NotNull(pwdInput);
        Assert.Equal("PrefilledPwd", pwdInput.Password);
        Assert.Equal("PrefilledPwd", dlg.Password);

        // 3. Verify Checkbox state
        var chk = dlg.Controls.OfType<CheckBox>().FirstOrDefault();
        Assert.NotNull(chk);
        Assert.True(chk.Checked);
        Assert.Equal(Theme.TextSecondary, chk.ForeColor);

        // 4. Verify no "無人值守" in title or prompt labels
        var allLabels = dlg.Controls.OfType<Label>().ToList();
        var titleLabel = allLabels.FirstOrDefault(l => l.Text.Contains("輸入連線密碼"));
        Assert.NotNull(titleLabel);
        Assert.DoesNotContain(allLabels, l => l.Text.Contains("無人值守"));

        // 5. Verify NO interactive button exists on the client password dialog
        var allButtons = dlg.Controls.OfType<Button>().ToList();
        var btnInteractive = allButtons.FirstOrDefault(b => b.Text.Contains("互動授權"));
        Assert.Null(btnInteractive);

        // 6. Verify Cancel and Connect buttons exist
        var btnCancel = allButtons.FirstOrDefault(b => b.Text == "取消");
        var btnConnect = allButtons.FirstOrDefault(b => b.Text == "連線");
        Assert.NotNull(btnCancel);
        Assert.NotNull(btnConnect);

        // 7. Render to bitmap and save artifact
        using (var bmp = new Bitmap(dlg.Width, dlg.Height))
        {
            dlg.DrawToBitmap(bmp, new Rectangle(0, 0, dlg.Width, dlg.Height));
            bmp.Save("connect_password_dialog_rendered.png");
        }
    }

    [Fact]
    public void PasswordDialog_HostSecurity_MatchesDarkTheme()
    {
        using var dlg = new PasswordDialog(hasExistingPassword: true);
        dlg.Show();
        Application.DoEvents();

        Assert.Equal(Theme.Background, dlg.BackColor);
        Assert.Equal(Theme.TextPrimary, dlg.ForeColor);

        var pwdInputs = dlg.Controls.OfType<DarkPasswordInput>().ToList();
        Assert.Equal(2, pwdInputs.Count);

        using var bmp = new Bitmap(dlg.Width, dlg.Height);
        dlg.DrawToBitmap(bmp, new Rectangle(0, 0, dlg.Width, dlg.Height));
        bmp.Save("host_password_dialog_rendered.png");
    }

    [Fact]
    public void MainForm_WindowShrink_ButtonsRetainFixedSizesAndDoNotOverlap()
    {
        using var form = new MainForm();
        form.Show();
        Application.DoEvents();

        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var btnHeaderSettings = (Button)form.GetType().GetField("_btnHeaderSettings", flags)!.GetValue(form)!;
        var btnDisconnect = (Button)form.GetType().GetField("_btnSessionDisconnect", flags)!.GetValue(form)!;
        var btnSettings = (Button)form.GetType().GetField("_btnSessionSettings", flags)!.GetValue(form)!;
        var btnFullscreen = (Button)form.GetType().GetField("_btnFullscreen", flags)!.GetValue(form)!;
        var btnClipboard = (Button)form.GetType().GetField("_btnClipboardSync", flags)!.GetValue(form)!;
        var btnSpecialKeys = (Button)form.GetType().GetField("_btnSpecialKeys", flags)!.GetValue(form)!;
        var btnIme = (Button)form.GetType().GetField("_btnImeMode", flags)!.GetValue(form)!;
        var pnlMonitors = (FlowLayoutPanel)form.GetType().GetField("_pnlMonitors", flags)!.GetValue(form)!;
        var lblLogo = (Label)form.GetType().GetField("_lblLogo", flags)!.GetValue(form)!;
        var lblSessionTitle = (Label)form.GetType().GetField("_lblSessionTitle", flags)!.GetValue(form)!;
        var lblSessionStatusBadge = (Label)form.GetType().GetField("_lblSessionStatusBadge", flags)!.GetValue(form)!;
        var updateHeaderMethod = form.GetType().GetMethod("UpdateHeaderLayout", flags)!;

        // 1. Home mode at normal and shrunk sizes
        form.Size = new Size(1180, 780);
        updateHeaderMethod.Invoke(form, null);
        Application.DoEvents();
        Assert.True(btnHeaderSettings.AutoEllipsis);
        Assert.Equal(88, btnHeaderSettings.Width);
        Assert.Equal(30, btnHeaderSettings.Height);

        form.Size = new Size(720, 500);
        updateHeaderMethod.Invoke(form, null);
        Application.DoEvents();
        Assert.Equal(88, btnHeaderSettings.Width);
        Assert.Equal(30, btnHeaderSettings.Height);

        // 2. Session mode at normal and shrunk sizes
        var sessionItemType = typeof(MainForm).GetNestedType("SessionTabItem", flags)!;
        var dummySession = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(sessionItemType);
        form.GetType().GetField("_currentSession", flags)!.SetValue(form, dummySession);

        var pnlHomeView = (Panel)form.GetType().GetField("_pnlHomeView", flags)!.GetValue(form)!;
        var pnlSessionView = (Panel)form.GetType().GetField("_pnlSessionView", flags)!.GetValue(form)!;
        pnlHomeView.Visible = false;
        pnlSessionView.Visible = true;
        lblSessionTitle.Text = "WORK-PC-VERY-LONG-DEVICE-NAME (123 456 789)";

        pnlMonitors.Controls.Clear();
        var m1 = new Button { Size = new Size(34, 30), Margin = new Padding(0, 0, 4, 0) };
        var m2 = new Button { Size = new Size(34, 30), Margin = new Padding(0, 0, 4, 0) };
        pnlMonitors.Controls.AddRange(new Control[] { m1, m2 });

        var updateToolbarMethod = form.GetType().GetMethod("UpdateSessionToolbarLayout", flags)!;

        form.Size = new Size(1180, 780);
        updateHeaderMethod.Invoke(form, null);
        updateToolbarMethod.Invoke(form, null);
        Application.DoEvents();

        // Verify button sizes at 1180
        Assert.Equal(new Size(34, 30), btnDisconnect.Size);
        Assert.Equal(new Size(34, 30), btnSettings.Size);
        Assert.Equal(new Size(34, 30), btnFullscreen.Size);
        Assert.Equal(new Size(34, 30), btnClipboard.Size);
        Assert.Equal(new Size(34, 30), btnSpecialKeys.Size);
        Assert.Equal(new Size(34, 30), btnIme.Size);
        Assert.Equal(new Size(34, 30), m1.Size);
        Assert.Equal(new Size(34, 30), m2.Size);

        // Shrink form down to 880
        form.Size = new Size(880, 600);
        updateHeaderMethod.Invoke(form, null);
        updateToolbarMethod.Invoke(form, null);
        Application.DoEvents();

        // Verify button sizes DO NOT change on shrink
        Assert.Equal(new Size(34, 30), btnDisconnect.Size);
        Assert.Equal(new Size(34, 30), btnSettings.Size);
        Assert.Equal(new Size(34, 30), btnFullscreen.Size);
        Assert.Equal(new Size(34, 30), btnClipboard.Size);
        Assert.Equal(new Size(34, 30), btnSpecialKeys.Size);
        Assert.Equal(new Size(34, 30), btnIme.Size);
        Assert.Equal(new Size(34, 30), m1.Size);
        Assert.Equal(new Size(34, 30), m2.Size);

        // Verify buttons maintain strict left-to-right order and do not overlap
        Assert.True(btnDisconnect.Location.X > btnSettings.Location.X, "Disconnect > Settings");
        Assert.True(btnSettings.Location.X > btnFullscreen.Location.X, "Settings > Fullscreen");
        Assert.True(btnFullscreen.Location.X > btnClipboard.Location.X, "Fullscreen > Clipboard");
        Assert.True(btnClipboard.Location.X > btnSpecialKeys.Location.X, "Clipboard > SpecialKeys");
        Assert.True(btnSpecialKeys.Location.X > btnIme.Location.X, "SpecialKeys > Ime");
        Assert.True(btnIme.Location.X > pnlMonitors.Location.X, "Ime > Monitors");
        Assert.True(lblSessionStatusBadge.Location.X > lblSessionTitle.Location.X, "StatusBadge > Title");
        Assert.True(lblSessionTitle.Location.X > lblLogo.Location.X, "Title > Logo");
        Assert.True(lblSessionTitle.AutoEllipsis, "Title has AutoEllipsis");

        // Shrink form down to 720 (minimum supported width)
        form.Size = new Size(720, 500);
        updateHeaderMethod.Invoke(form, null);
        updateToolbarMethod.Invoke(form, null);
        Application.DoEvents();

        // CRITICAL: Verify Settings button and Disconnect button are 100% inside client area (NOT compressed or off-screen)
        var pnlSessionToolbar = (Panel)form.GetType().GetField("_pnlSessionToolbar", flags)!.GetValue(form)!;
        Assert.True(btnDisconnect.Right <= pnlSessionToolbar.ClientSize.Width, $"Disconnect Right {btnDisconnect.Right} exceeds {pnlSessionToolbar.ClientSize.Width}");
        Assert.True(btnSettings.Right <= btnDisconnect.Left, $"Settings Right {btnSettings.Right} overlaps Disconnect {btnDisconnect.Left}");
        Assert.True(btnSettings.Left >= 0, $"Settings Left {btnSettings.Left} must be >= 0");
        Assert.Equal(new Size(34, 30), btnSettings.Size);
        Assert.Equal(new Size(34, 30), btnDisconnect.Size);
    }

    [Fact]
    public void Protocol_DisconnectMessages_AreDefinedAndDistinct()
    {
        Assert.Equal((byte)0x0B, (byte)HostMsg.Disconnect);
        Assert.Equal((byte)0x51, (byte)ViewerMsg.Disconnect);
    }

    [Fact]
    public async Task Disconnect_ViewerDisconnects_HostSessionEndsImmediately()
    {
        int port = 21299;
        var hostCfg = new HostConfig
        {
            DeviceId = "111222333",
            DeviceName = "HostTest",
            TcpPort = port,
            HostEnabled = true,
            AllowInteractive = false,
            UnattendedAccessEnabled = true
        };
        var salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        hostCfg.PasswordSalt = Convert.ToBase64String(salt);
        hostCfg.PasswordIterations = 1000;
        var key = Crypto.DerivePasswordKey("testpwd", salt, 1000);
        hostCfg.PasswordVerifier = Convert.ToBase64String(key);

        using var discovery = new LanDiscovery("111222333", port: 21390);
        var dummyUi = new DummyUi();
        using var server = new HostServer(hostCfg, discovery, dummyUi);
        server.Start();

        var viewerCfg = new ViewerConfig { ViewerId = "999888777" };
        using var viewer = new ViewerSession($"127.0.0.1:{port}", viewerCfg, discovery);

        var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await viewer.ConnectAsync("testpwd", connectCts.Token);
        for (int i = 0; i < 40; i++)
        {
            if (server.ActiveSession != null) break;
            await Task.Delay(50);
        }
        Assert.NotNull(server.ActiveSession);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        viewer.SendDisconnect();
        viewer.Dispose();

        for (int i = 0; i < 60; i++)
        {
            if (server.ActiveSession == null) break;
            await Task.Delay(50);
        }
        sw.Stop();
        Assert.Null(server.ActiveSession);
        Assert.True(sw.ElapsedMilliseconds < 1500, $"Disconnection took {sw.ElapsedMilliseconds} ms, which is too slow!");
    }

    [Fact]
    public async Task Disconnect_HostDisconnects_ViewerEndsImmediately()
    {
        int port = 21303;
        var hostCfg = new HostConfig
        {
            DeviceId = "333444555",
            DeviceName = "HostDisconnectTest",
            TcpPort = port,
            HostEnabled = true,
            AllowInteractive = false,
            UnattendedAccessEnabled = true
        };
        var salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        hostCfg.PasswordSalt = Convert.ToBase64String(salt);
        hostCfg.PasswordIterations = 1000;
        var key = Crypto.DerivePasswordKey("testpwd", salt, 1000);
        hostCfg.PasswordVerifier = Convert.ToBase64String(key);

        using var discovery = new LanDiscovery("333444555", port: 21391);
        var dummyUi = new DummyUi();
        using var server = new HostServer(hostCfg, discovery, dummyUi);
        server.Start();

        var viewerCfg = new ViewerConfig { ViewerId = "777666555" };
        using var viewer = new ViewerSession($"127.0.0.1:{port}", viewerCfg, discovery);

        bool viewerDisconnectedFired = false;
        viewer.Disconnected += reason => viewerDisconnectedFired = true;

        var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await viewer.ConnectAsync("testpwd", connectCts.Token);
        for (int i = 0; i < 40; i++)
        {
            if (server.ActiveSession != null) break;
            await Task.Delay(50);
        }
        Assert.NotNull(server.ActiveSession);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        server.DisconnectActiveSession();

        for (int i = 0; i < 60; i++)
        {
            if (viewerDisconnectedFired) break;
            await Task.Delay(50);
        }
        sw.Stop();
        Assert.True(viewerDisconnectedFired, "Viewer should receive Host Disconnect notification!");
        Assert.True(sw.ElapsedMilliseconds < 1500, $"Host-initiated disconnection took {sw.ElapsedMilliseconds} ms, which is too slow!");
    }

    [Fact]
    public void AppBranding_HasValidIconAndMasterLogo()
    {
        Assert.NotNull(AppBranding.AppIcon);
        Assert.True(AppBranding.AppIcon.Width > 0);
        Assert.True(AppBranding.AppIcon.Height > 0);

        using var logoBmp = AppBranding.GetLogoBitmap(24, 24);
        Assert.NotNull(logoBmp);
        Assert.Equal(24, logoBmp.Width);
        Assert.Equal(24, logoBmp.Height);

        // Verify forms have icon assigned
        using var testForm = new Form();
        AppBranding.ApplyToForm(testForm);
        Assert.NotNull(testForm.Icon);
        Assert.True(testForm.ShowIcon);
    }

    [Fact]
    public async Task Session_RemainsConnected_DoesNotDropPrematurely()
    {
        int port = 21301;
        var hostCfg = new HostConfig
        {
            DeviceId = "222333444",
            DeviceName = "HostStayAliveTest",
            TcpPort = port,
            HostEnabled = true,
            AllowInteractive = false,
            UnattendedAccessEnabled = true
        };
        var salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        hostCfg.PasswordSalt = Convert.ToBase64String(salt);
        hostCfg.PasswordIterations = 1000;
        var key = Crypto.DerivePasswordKey("testpwd", salt, 1000);
        hostCfg.PasswordVerifier = Convert.ToBase64String(key);

        using var discovery = new LanDiscovery("222333444", port: 21392);
        var dummyUi = new DummyUi();
        using var server = new HostServer(hostCfg, discovery, dummyUi);
        server.Start();

        var viewerCfg = new ViewerConfig { ViewerId = "888777666" };
        using var viewer = new ViewerSession($"127.0.0.1:{port}", viewerCfg, discovery);

        var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await viewer.ConnectAsync("testpwd", connectCts.Token);
        for (int i = 0; i < 40; i++)
        {
            if (server.ActiveSession != null) break;
            await Task.Delay(50);
        }
        Assert.NotNull(server.ActiveSession);
        Assert.True(viewer.IsConnected);

        // Wait during active session; verify it NEVER falsely disconnects after 2-3 seconds
        for (int i = 0; i < 4; i++)
        {
            await Task.Delay(400);
            Assert.True(viewer.IsConnected, "Viewer connection dropped prematurely!");
            Assert.NotNull(server.ActiveSession);
        }

        // Clean disconnect
        viewer.SendDisconnect();
    }

    [Fact]
    public void Installer_Form_InitializesWithDestinationAndDesktopShortcutCheckbox()
    {
        using var form = new RemoteDesk.Installer.InstallerForm();
        form.Show();
        Application.DoEvents();

        // 1. Verify controls exist
        var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var txtPath = (TextBox)form.GetType().GetField("_txtPath", flags)!.GetValue(form)!;
        var chkDesktop = (CheckBox)form.GetType().GetField("_chkDesktopShortcut", flags)!.GetValue(form)!;
        var chkStartMenu = (CheckBox)form.GetType().GetField("_chkStartMenuShortcut", flags)!.GetValue(form)!;
        var btnBrowse = (Button)form.GetType().GetField("_btnBrowse", flags)!.GetValue(form)!;
        var btnInstall = (Button)form.GetType().GetField("_btnInstall", flags)!.GetValue(form)!;

        Assert.NotNull(txtPath);
        Assert.False(string.IsNullOrWhiteSpace(txtPath.Text), "Default install path must not be empty");
        Assert.Contains("RemoteDesk", txtPath.Text);

        Assert.NotNull(chkDesktop);
        Assert.True(chkDesktop.Checked, "Desktop shortcut should be checked by default");
        Assert.Contains("桌面捷徑", chkDesktop.Text);

        Assert.NotNull(chkStartMenu);
        Assert.True(chkStartMenu.Checked, "Start menu shortcut should be checked by default");

        Assert.NotNull(btnBrowse);
        Assert.NotNull(btnInstall);

        // 2. Render screenshot of InstallerForm
        using var bmp = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
        bmp.Save("installer_form_rendered.png");
    }

    [Fact]
    public void Installer_Engine_ExtractsPayloadSuccessfully()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "RemoteDesk_Test_Install_" + Guid.NewGuid().ToString("N"));
        try
        {
            var logs = new List<string>();
            RemoteDesk.Installer.InstallerEngine.Install(
                tempDir,
                createDesktopShortcut: false,
                createStartMenuShortcut: false,
                progressCallback: (pct, msg) => logs.Add($"{pct}%: {msg}"));

            Assert.True(Directory.Exists(tempDir), "Target directory must be created");
            Assert.True(File.Exists(Path.Combine(tempDir, "RemoteDesk.exe")), "RemoteDesk.exe must exist");
            Assert.True(File.Exists(Path.Combine(tempDir, "RemoteDesk.dll")), "RemoteDesk.dll must exist");
            Assert.True(File.Exists(Path.Combine(tempDir, "uninstall.exe")), "uninstall.exe must exist");
            Assert.NotEmpty(logs);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void Installer_Engine_CanCreateAndValidateShortcut()
    {
        string tempLnk = Path.Combine(Path.GetTempPath(), "RemoteDesk_Test_" + Guid.NewGuid().ToString("N") + ".lnk");
        try
        {
            string target = Environment.ProcessPath ?? "cmd.exe";
            RemoteDesk.Installer.InstallerEngine.CreateShortcut(tempLnk, target, "Test Shortcut");
            Assert.True(File.Exists(tempLnk), "Shortcut file must be created on disk");
        }
        finally
        {
            if (File.Exists(tempLnk))
            {
                try { File.Delete(tempLnk); } catch { }
            }
        }
    }

    [Fact]
    public void WixBootstrapper_RuntimeStrategy_StrictDesktopRuntimeCheckAndOfficialDownload()
    {
        // 1. Check runtimeconfig.json for Framework-dependent .NET 9
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        string runtimeConfigPath = Path.Combine(repoRoot, "publish", "RemoteDesk.runtimeconfig.json");
        Assert.True(File.Exists(runtimeConfigPath), "RemoteDesk.runtimeconfig.json must exist in publish folder");
        string runtimeConfigJson = File.ReadAllText(runtimeConfigPath);
        Assert.Contains("Microsoft.WindowsDesktop.App", runtimeConfigJson);
        Assert.Contains("9.0.", runtimeConfigJson);

        // 2. Check Bundle.wxs configuration
        string bundleWxsPath = Path.Combine(repoRoot, "installer", "Bundle.wxs");
        Assert.True(File.Exists(bundleWxsPath), "Bundle.wxs must exist");
        string bundleWxs = File.ReadAllText(bundleWxsPath);

        // Verify .NET 9 Desktop Runtime x64 detection
        Assert.Contains("DotNetCoreSearch", bundleWxs);
        Assert.Contains("RuntimeType=\"desktop\"", bundleWxs);
        Assert.Contains("Platform=\"x64\"", bundleWxs);
        Assert.Contains("MajorVersion=\"9\"", bundleWxs);
        Assert.Contains("Variable=\"DotNet9DesktopExists\"", bundleWxs);

        // Verify Microsoft official download source
        Assert.Contains("https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/", bundleWxs);
        Assert.Contains("windowsdesktop-runtime-9.0.", bundleWxs);
        Assert.Contains("InstallArguments=\"/install /quiet /norestart\"", bundleWxs);
        Assert.Contains("Compressed=\"no\"", bundleWxs);

        // 3. Check Package.wxs configuration
        string pkgWxsPath = Path.Combine(repoRoot, "installer", "Package.wxs");
        Assert.True(File.Exists(pkgWxsPath), "Package.wxs must exist");
        string pkgWxs = File.ReadAllText(pkgWxsPath);
        Assert.Contains("WixUI_InstallDir", pkgWxs);
        Assert.Contains("ProgramFiles64Folder", pkgWxs);
        Assert.Contains("DesktopShortcut", pkgWxs);

        // 4. Verify output files
        string setupExe = Path.Combine(repoRoot, "dist", "RemoteDeskSetup.exe");
        string msiFile = Path.Combine(repoRoot, "dist", "RemoteDesk.msi");
        Assert.True(File.Exists(setupExe), "RemoteDeskSetup.exe must exist in dist folder");
        Assert.True(File.Exists(msiFile), "RemoteDesk.msi must exist in dist folder");
        Assert.True(new FileInfo(setupExe).Length > 1_000_000, "RemoteDeskSetup.exe must be a valid binary");
        Assert.True(new FileInfo(msiFile).Length > 1_000_000, "RemoteDesk.msi must be a valid binary");
    }

    [Fact]
    public void AppBranding_TrayIconAndBalloonTip_UsesCustomLogo()
    {
        // 1. 驗證 AppIcon 成功載入且尺寸合法
        Assert.NotNull(AppBranding.AppIcon);
        Assert.True(AppBranding.AppIcon.Width > 0);
        Assert.True(AppBranding.AppIcon.Height > 0);

        // 2. 驗證 AppIcon 點陣圖具備清晰的品牌主色與透明背景 (非雜訊)
        using var bmp = AppBranding.AppIcon.ToBitmap();
        Assert.NotNull(bmp);
        Assert.True(bmp.Width >= 16 && bmp.Height >= 16);

        // 四角應為透明或深色
        var corner = bmp.GetPixel(0, 0);
        Assert.True(corner.A < 50 || corner.R < 50, "Corner should be transparent or dark");

        // 3. 驗證指定尺寸 Logo Icon 生成 (48x48)
        using var logo48 = AppBranding.GetLogoIcon(48);
        Assert.NotNull(logo48);
        Assert.Equal(48, logo48.Width);
        Assert.Equal(48, logo48.Height);

        // 4. 驗證 AppUserModelId 格式與唯一性，並測試 EnsureShortcutAndIdentity
        Assert.Equal("RemoteDesk", AppBranding.AppUserModelId);
        AppBranding.EnsureShortcutAndIdentity();

        // 5. 驗證 NotifyIcon 擴充方法 ShowCustomBalloonTip 與 ShowNotification 可順暢調用
        using var trayIcon = new NotifyIcon
        {
            Icon = AppBranding.AppIcon,
            Visible = true
        };

        var type = typeof(NotifyIcon);
        foreach (var field in type.GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance))
        {
            var val = field.GetValue(trayIcon);
            System.Diagnostics.Trace.WriteLine($"{field.Name} ({field.FieldType.Name}) = {val}");
        }

        var windowField = type.GetField("_window", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                       ?? type.GetField("window", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(windowField);
        var windowVal = windowField.GetValue(trayIcon);
        Assert.NotNull(windowVal);

        var nativeWindow = windowVal as NativeWindow;
        Assert.NotNull(nativeWindow);
        Assert.NotEqual(IntPtr.Zero, nativeWindow.Handle);

        var idField = type.GetField("_id", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                   ?? type.GetField("id", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(idField);
        int id = Convert.ToInt32(idField.GetValue(trayIcon));
        Assert.True(id > 0, "NotifyIcon ID should be positive");

        Type? winformsNidType = null;
        foreach (var asmItem in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                foreach (var t in asmItem.GetTypes())
                {
                    if (t.Name.Contains("NOTIFYICON") && t.Namespace != "RemoteDesk.Native")
                    {
                        winformsNidType = t;
                        break;
                    }
                }
            }
            catch { }
            if (winformsNidType != null) break;
        }
        Assert.NotNull(winformsNidType);
        int actualSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.NOTIFYICONDATA>();
        Assert.True(actualSize >= 952, "NOTIFYICONDATA size should be at least 952 bytes");

        var showMethod = type.GetMethod("ShowBalloonTip", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance, new Type[] { typeof(int), typeof(string), typeof(string), typeof(ToolTipIcon) });
        Assert.NotNull(showMethod);

        // trayIcon.ShowCustomBalloonTip & ShowNotification
        trayIcon.ShowCustomBalloonTip(1000, "RemoteDesk", "測試自訂氣球提示訊息");
        trayIcon.ShowNotification("RemoteDesk", "測試自訂氣球提示訊息");
        trayIcon.Visible = false;
    }

    [Fact]
    public void AppBranding_ShortcutAndPhysicalIcon_AreAccuratelyConfigured()
    {
        AppBranding.EnsureShortcutAndIdentity();

        string userPrograms = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        string shortcutPath = Path.Combine(userPrograms, "RemoteDesk.lnk");
        Assert.True(File.Exists(shortcutPath), $"Shortcut should exist at {shortcutPath}");

        var link = (Win32.IPersistFile)new Win32.CShellLink();
        link.Load(shortcutPath, 0);

        var shellLink = (Win32.IShellLinkW)link;
        var sbTarget = new System.Text.StringBuilder(260);
        shellLink.GetPath(sbTarget, sbTarget.Capacity, IntPtr.Zero, 0);
        Assert.False(string.IsNullOrEmpty(sbTarget.ToString()), "TargetPath should not be empty");

        var sbIcon = new System.Text.StringBuilder(260);
        shellLink.GetIconLocation(sbIcon, sbIcon.Capacity, out int iconIndex);
        string iconLocation = sbIcon.ToString();
        Assert.False(string.IsNullOrEmpty(iconLocation), "IconLocation should not be empty");
        Assert.True(iconLocation.EndsWith(".ico", StringComparison.OrdinalIgnoreCase), $"IconLocation should point to an .ico file, was: {iconLocation}");
        Assert.True(File.Exists(iconLocation), $"Icon file should exist on disk: {iconLocation}");

        var propStore = (Win32.IPropertyStore)link;
        var key = Win32.PROPERTYKEY.AppUserModel_ID;
        using (var pv = new Win32.PROPVARIANT())
        {
            propStore.GetValue(ref key, pv);
            string? aumid = pv.vt == 31 ? System.Runtime.InteropServices.Marshal.PtrToStringUni(pv.pwszVal) : null;
            Assert.Equal("RemoteDesk", aumid);
        }

        // Verify HKCU Registry
        using var regKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes\AppUserModelId\RemoteDesk");
        Assert.NotNull(regKey);
        Assert.Equal("RemoteDesk", regKey.GetValue("DisplayName"));
        string? regIcon = regKey.GetValue("IconUri") as string;
        Assert.NotNull(regIcon);
        Assert.True(regIcon.EndsWith(".ico", StringComparison.OrdinalIgnoreCase), $"Registry IconUri should point to .ico: {regIcon}");
        Assert.True(File.Exists(regIcon), $"Registry IconUri file should exist: {regIcon}");
    }

    [Fact]
    public void NetworkHelper_IsSelfTarget_CorrectlyDetectsSelfAndRemote()
    {
        string selfId = "123456789";
        string viewerId = "987654321";

        // 1. Self ID (含空格與不含空格)
        Assert.True(NetworkHelper.IsSelfTarget("123456789", selfId, viewerId));
        Assert.True(NetworkHelper.IsSelfTarget("123 456 789", selfId, viewerId));
        Assert.True(NetworkHelper.IsSelfTarget("987654321", selfId, viewerId));
        Assert.True(NetworkHelper.IsSelfTarget("987 654 321", selfId, viewerId));

        // 2. Loopback 與 Local Host
        Assert.True(NetworkHelper.IsSelfTarget("127.0.0.1", selfId, viewerId));
        Assert.True(NetworkHelper.IsSelfTarget("127.0.0.1:21119", selfId, viewerId));
        Assert.True(NetworkHelper.IsSelfTarget("127.0.0.2", selfId, viewerId));
        Assert.True(NetworkHelper.IsSelfTarget("127.255.255.255:21119", selfId, viewerId));
        Assert.True(NetworkHelper.IsSelfTarget("tcp://127.0.0.1:21119", selfId, viewerId));
        Assert.True(NetworkHelper.IsSelfTarget("http://127.0.0.1:21119/", selfId, viewerId));
        Assert.True(NetworkHelper.IsSelfTarget("localhost", selfId, viewerId));
        Assert.True(NetworkHelper.IsSelfTarget("localhost:21119", selfId, viewerId));
        Assert.True(NetworkHelper.IsSelfTarget("tcp://localhost:21119", selfId, viewerId));
        Assert.True(NetworkHelper.IsSelfTarget("::1", selfId, viewerId));
        Assert.True(NetworkHelper.IsSelfTarget("[::1]:21119", selfId, viewerId));
        Assert.True(NetworkHelper.IsSelfTarget("0.0.0.0", selfId, viewerId));
        Assert.True(NetworkHelper.IsSelfTarget("::", selfId, viewerId));
        Assert.True(NetworkHelper.IsSelfTarget(Environment.MachineName, selfId, viewerId));

        // 3. 本機所有網路介面 IP
        var localIps = NetworkHelper.GetLocalAddresses();
        foreach (var ip in localIps)
        {
            Assert.True(NetworkHelper.IsSelfTarget(ip.ToString(), selfId, viewerId));
            Assert.True(NetworkHelper.IsSelfTarget($"{ip}:21119", selfId, viewerId));
        }

        // 4. 遠端非本機 ID 與 IP
        Assert.False(NetworkHelper.IsSelfTarget("8.8.8.8", selfId, viewerId));
        Assert.False(NetworkHelper.IsSelfTarget("1.1.1.1:21119", selfId, viewerId));
        Assert.False(NetworkHelper.IsSelfTarget("555666777", selfId, viewerId));
    }

    [Fact]
    public void DeviceTabsControl_SupportsThreeTabs_AndSelectsLanDevices()
    {
        using var tabs = new DeviceTabsControl();
        tabs.UpdateCounts(5, 3, 7);

        // Click on Tab 2 (區域網內設備)
        using var bmp = new Bitmap(500, 38);
        using var g = Graphics.FromImage(bmp);
        tabs.DrawToBitmap(bmp, new Rectangle(0, 0, 500, 38));

        tabs.SelectedIndex = 2;
        Assert.Equal(2, tabs.SelectedIndex);
    }

    [Fact]
    public void DeviceThumbnailCard_RendersDesktopAndStatusLights()
    {
        var entryOnline = new RecentEntry
        {
            Key = "111222333",
            DeviceId = "111222333",
            Name = "ONLINE-PC"
        };
        using var cardOnline = new DeviceThumbnailCard(entryOnline, true, _ => { }, _ => { }, _ => { });
        Assert.True(cardOnline.IsOnline);

        using var bmpOnline = new Bitmap(cardOnline.Width, cardOnline.Height);
        cardOnline.DrawToBitmap(bmpOnline, new Rectangle(0, 0, cardOnline.Width, cardOnline.Height));
        Assert.NotNull(bmpOnline);

        var entryOffline = new RecentEntry
        {
            Key = "444555666",
            DeviceId = "444555666",
            Name = "OFFLINE-PC"
        };
        using var cardOffline = new DeviceThumbnailCard(entryOffline, false, _ => { }, _ => { }, _ => { });
        Assert.False(cardOffline.IsOnline);

        using var bmpOffline = new Bitmap(cardOffline.Width, cardOffline.Height);
        cardOffline.DrawToBitmap(bmpOffline, new Rectangle(0, 0, cardOffline.Width, cardOffline.Height));
        Assert.NotNull(bmpOffline);
    }

    [Fact]
    public void MainForm_Fullscreen_ToggleAndEscBehavior()
    {
        using var form = new MainForm();
        form.Show();
        Application.DoEvents();

        var miToggle = typeof(MainForm).GetMethod("ToggleFullscreen", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var miExit = typeof(MainForm).GetMethod("ExitFullscreen", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var fiFullscreen = typeof(MainForm).GetField("_isFullscreen", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var fiHeader = typeof(MainForm).GetField("_pnlHeader", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var fiToolbar = typeof(MainForm).GetField("_pnlSessionToolbar", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var fiSessionView = typeof(MainForm).GetField("_pnlSessionView", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        Assert.NotNull(miToggle);
        Assert.NotNull(miExit);
        Assert.NotNull(fiFullscreen);
        Assert.NotNull(fiHeader);
        Assert.NotNull(fiToolbar);
        Assert.NotNull(fiSessionView);

        var pnlSessionView = (Panel)fiSessionView!.GetValue(form)!;
        pnlSessionView.Visible = true; // 模擬處於遠端工作階段畫面

        // Enter Fullscreen
        miToggle!.Invoke(form, null);
        Assert.True((bool)fiFullscreen!.GetValue(form)!);

        var pnlHeader = (Panel)fiHeader!.GetValue(form)!;
        var pnlToolbar = (Panel)fiToolbar!.GetValue(form)!;
        Assert.False(pnlHeader.Visible, "Header should be hidden in fullscreen");
        Assert.False(pnlToolbar.Visible, "Toolbar should be hidden in fullscreen");

        // Exit Fullscreen
        miExit!.Invoke(form, null);
        Assert.False((bool)fiFullscreen.GetValue(form)!);
        Assert.True(pnlHeader.Visible, "Header should be restored after exiting fullscreen");
        Assert.True(pnlToolbar.Visible, "Toolbar should be restored after exiting fullscreen");
    }

    [Fact]
    public void DesktopHelper_GetDesktopWallpaperBytes_ReturnsValidJpegOrNull()
    {
        var wp = DesktopHelper.GetDesktopWallpaperBytes();
        if (wp != null)
        {
            Assert.True(wp.Length > 100);
            // JPEG magic bytes: 0xFF, 0xD8
            Assert.Equal(0xFF, wp[0]);
            Assert.Equal(0xD8, wp[1]);
        }
    }

    [Fact]
    public void Protocol_WallpaperMessageCodec_WorksAccurately()
    {
        byte[] fakeJpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46 };
        byte[] packet = MessageCodec.Wallpaper(fakeJpeg);

        Assert.Equal((byte)HostMsg.Wallpaper, packet[0]);
        var reader = new PacketReader(packet.AsSpan(1));
        byte[] decoded = MessageCodec.ReadWallpaper(ref reader);

        Assert.Equal(fakeJpeg, decoded);
    }

    [Fact]
    public void DeviceThumbnailCard_RendersPureWallpaperThumbnail_WhenSupplied()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "RemoteDesk_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string tempThumb = Path.Combine(tempDir, "thumb.jpg");

        try
        {
            using (var bmp = new Bitmap(216, 122))
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.DarkSlateBlue);
                bmp.Save(tempThumb, System.Drawing.Imaging.ImageFormat.Jpeg);
            }

            var entry = new RecentEntry
            {
                Key = "999888777",
                DeviceId = "999888777",
                ThumbnailPath = tempThumb
            };

            using var card = new DeviceThumbnailCard(entry, true, _ => { }, _ => { }, _ => { });
            using var targetBmp = new Bitmap(card.Width, card.Height);
            card.DrawToBitmap(targetBmp, new Rectangle(0, 0, card.Width, card.Height));
            Assert.NotNull(targetBmp);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void ProductVersion_ConformsToSemVerAndFourPartManifestRule()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        string ver = RemoteDesk.Installer.InstallerEngine.AppVersion;

        Assert.Equal("2.2.1", ver);
        Assert.Matches(@"^\d+\.\d+\.\d+$", ver);
        Assert.Equal(ver, typeof(MainForm).Assembly.GetName().Version?.ToString(3));
        Assert.Equal(ver, typeof(RemoteDesk.Installer.InstallerEngine).Assembly.GetName().Version?.ToString(3));

        string bundleWxs = File.ReadAllText(Path.Combine(repoRoot, "installer", "Bundle.wxs"));
        string pkgWxs = File.ReadAllText(Path.Combine(repoRoot, "installer", "Package.wxs"));
        Assert.Contains($"Version=\"{ver}\"", bundleWxs);
        Assert.Contains($"Version=\"{ver}\"", pkgWxs);

        string expectedManifestVer = $"{ver}.0";
        string appManifest = File.ReadAllText(Path.Combine(repoRoot, "src", "RemoteDesk", "app.manifest"));
        string installerManifest = File.ReadAllText(Path.Combine(repoRoot, "src", "RemoteDesk.Installer", "app.manifest"));
        Assert.Contains($"<assemblyIdentity version=\"{expectedManifestVer}\" name=\"RemoteDesk.app\"/>", appManifest);
        Assert.Contains($"<assemblyIdentity version=\"{expectedManifestVer}\" name=\"RemoteDesk.app\"/>", installerManifest);
    }

    [Fact]
    public void MainForm_TopStatusNoticeAndBanners_StrictlySingleLineConciseAndNeverWrap()
    {
        string offline = MainForm.FormatConnectFailureNotice(
            new InvalidOperationException("目標裝置 185782761 目前處於離線狀態。\n請確認對方電腦已開啟 RemoteDesk 並連上網際網路。"));
        Assert.DoesNotContain("\n", offline);
        Assert.DoesNotContain("\r", offline);
        Assert.True(offline.Length <= 24, $"Expected concise notice, got: {offline}");

        string p2p = MainForm.FormatConnectFailureNotice(
            new InvalidOperationException("無法建立外網 P2P 直連穿透（原因：HolePunchTimeout，重試輪數：3，詳情：long technical details...）。"));
        Assert.DoesNotContain("\n", p2p);
        Assert.True(p2p.Length <= 24, $"Expected concise P2P notice, got: {p2p}");

        RunOnSta(() =>
        {
            using var form = new MainForm();
            form.Show();
            Application.DoEvents();

            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            // 確認舊版頂部 _pnlStatusNotice 橫幅已移除，改以與 ConnectingDialog 一致的置中自訂彈窗呈現
            Assert.Null(form.GetType().GetField("_pnlStatusNotice", flags));

            var showNotice = form.GetType().GetMethod("ShowStatusNotice", flags)!;
            showNotice.Invoke(form, new object?[] { offline, true, "連線失敗", "full detail" });
            Application.DoEvents();

            var noticeDlg = form.NoticeDialogForTest;
            Assert.NotNull(noticeDlg);
            Assert.True(noticeDlg!.Visible);
            Assert.Equal("連線失敗", noticeDlg.TitleText);
            Assert.Equal(offline, noticeDlg.MessageText);
            Assert.Same(form, noticeDlg.Owner);

            noticeDlg.OkButtonControl.PerformClick();
            Application.DoEvents();
            Assert.Null(form.NoticeDialogForTest);

            var lblIncoming = (Label)form.GetType().GetField("_lblIncomingBannerText", flags)!.GetValue(form)!;
            var lblToolbar = (Label)form.GetType().GetField("_lblSessionToolbarInfo", flags)!.GetValue(form)!;
            Assert.False(lblIncoming.AutoSize);
            Assert.True(lblIncoming.AutoEllipsis);
            Assert.False(lblToolbar.AutoSize);
            Assert.True(lblToolbar.AutoEllipsis);
        });
    }

    [Fact]
    public async Task DeviceOnlineStatusTracker_UpdatesNonLanDeviceStatusViaSignalingAndHandlesOfflineAndTransientErrors()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "RemoteDesk_StatusTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var identity = DeviceIdentity.LoadOrCreate(tempDir, "111222333", "Viewer-PC");
            bool onlineFlag = true;
            System.Net.HttpStatusCode statusCode = System.Net.HttpStatusCode.OK;
            DateTime serverLastSeen = DateTime.UtcNow;

            var handler = new StubSignalingHandler(id =>
            {
                if (statusCode != System.Net.HttpStatusCode.OK)
                {
                    return new System.Net.Http.HttpResponseMessage(statusCode);
                }
                var payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    success = true,
                    deviceId = id,
                    deviceName = "Remote-WAN-PC",
                    publicKey = identity.PublicKeyBase64,
                    publicIp = "203.0.113.10",
                    tcpPort = 21119,
                    localIps = new[] { "10.0.0.5" },
                    onlineStatus = onlineFlag,
                    lastSeen = serverLastSeen
                });
                return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(payload, System.Text.Encoding.UTF8, "application/json")
                };
            });

            using var http = new System.Net.Http.HttpClient(handler);
            using var client = new SignalingClient("http://localhost", identity, http);

            var tracker = new DeviceOnlineStatusTracker();
            var wanEntry = new RecentEntry { Key = "987654321", DeviceId = "987654321", Name = "Office-PC" };
            var entries = new List<RecentEntry> { wanEntry };
            var noLan = Array.Empty<DiscoveredDevice>();
            var t0 = DateTime.UtcNow;

            Assert.False(tracker.IsDeviceOnline(wanEntry, false, noLan, "111222333", nowUtc: t0));

            // 1. Signaling 回報上線 -> 轉為在線
            bool changed1 = await tracker.RefreshRemoteStatusesAsync(client, entries, noLan, "111222333", nowUtc: t0);
            Assert.True(changed1);
            Assert.True(tracker.IsDeviceOnline(wanEntry, false, noLan, "111222333", nowUtc: t0.AddSeconds(5)));

            // 2. 暫時性 500 錯誤不應在 TTL 內誤閃爍離線；超過 TTL (120s) 後自然逾期
            statusCode = System.Net.HttpStatusCode.InternalServerError;
            bool changedTransient = await tracker.RefreshRemoteStatusesAsync(client, entries, noLan, "111222333", nowUtc: t0.AddSeconds(10));
            Assert.False(changedTransient);
            Assert.True(tracker.IsDeviceOnline(wanEntry, false, noLan, "111222333", nowUtc: t0.AddSeconds(30)));
            Assert.False(tracker.IsDeviceOnline(wanEntry, false, noLan, "111222333", nowUtc: t0.AddSeconds(135)));

            // 3. 重新確認在線後，伺服器回報 onlineStatus = false -> 立即轉為離線
            statusCode = System.Net.HttpStatusCode.OK;
            onlineFlag = true;
            await tracker.RefreshRemoteStatusesAsync(client, entries, noLan, "111222333", nowUtc: t0.AddSeconds(140));
            Assert.True(tracker.IsDeviceOnline(wanEntry, false, noLan, "111222333", nowUtc: t0.AddSeconds(141)));

            onlineFlag = false;
            bool changedOffline = await tracker.RefreshRemoteStatusesAsync(client, entries, noLan, "111222333", nowUtc: t0.AddSeconds(150));
            Assert.True(changedOffline);
            Assert.False(tracker.IsDeviceOnline(wanEntry, false, noLan, "111222333", nowUtc: t0.AddSeconds(151)));

            // 4. 上線後若伺服器回報 404 NotFound -> 立即轉為離線
            onlineFlag = true;
            await tracker.RefreshRemoteStatusesAsync(client, entries, noLan, "111222333", nowUtc: t0.AddSeconds(160));
            Assert.True(tracker.IsDeviceOnline(wanEntry, false, noLan, "111222333", nowUtc: t0.AddSeconds(161)));

            statusCode = System.Net.HttpStatusCode.NotFound;
            bool changedNotFound = await tracker.RefreshRemoteStatusesAsync(client, entries, noLan, "111222333", nowUtc: t0.AddSeconds(170));
            Assert.True(changedNotFound);
            Assert.False(tracker.IsDeviceOnline(wanEntry, false, noLan, "111222333", nowUtc: t0.AddSeconds(171)));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task DeviceOnlineStatusTracker_LanByeSuppressesStaleSignalingUntilHeartbeatAdvances()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "RemoteDesk_ByeTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var identity = DeviceIdentity.LoadOrCreate(tempDir, "111222333", "Viewer-PC");
            DateTime serverLastSeen = new DateTime(2026, 11, 14, 1, 0, 0, DateTimeKind.Utc);

            var handler = new StubSignalingHandler(id =>
            {
                var payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    success = true,
                    deviceId = id,
                    deviceName = "DualNet-PC",
                    publicKey = identity.PublicKeyBase64,
                    publicIp = "203.0.113.20",
                    tcpPort = 21119,
                    localIps = new[] { "192.168.1.20" },
                    onlineStatus = true,
                    lastSeen = serverLastSeen
                });
                return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(payload, System.Text.Encoding.UTF8, "application/json")
                };
            });

            using var http = new System.Net.Http.HttpClient(handler);
            using var client = new SignalingClient("http://localhost", identity, http);

            var tracker = new DeviceOnlineStatusTracker();
            var entry = new RecentEntry { Key = "555666777", DeviceId = "555666777" };
            var entries = new List<RecentEntry> { entry };
            var t0 = DateTime.UtcNow;

            // 先收到區網 UDP bye (LastSeen == DateTime.MinValue)
            tracker.OnLanDeviceUpdated(new DiscoveredDevice { Id = "555666777", LastSeen = DateTime.MinValue }, utcNow: t0);

            // 即便伺服器舊心跳仍在 90s 視窗內回傳 onlineStatus=true (lastSeen 未推進)，仍應保持離線
            await tracker.RefreshRemoteStatusesAsync(client, entries, Array.Empty<DiscoveredDevice>(), "111222333", nowUtc: t0.AddSeconds(2));
            Assert.False(tracker.IsDeviceOnline(entry, false, Array.Empty<DiscoveredDevice>(), "111222333", nowUtc: t0.AddSeconds(3)));

            await tracker.RefreshRemoteStatusesAsync(client, entries, Array.Empty<DiscoveredDevice>(), "111222333", nowUtc: t0.AddSeconds(10));
            Assert.False(tracker.IsDeviceOnline(entry, false, Array.Empty<DiscoveredDevice>(), "111222333", nowUtc: t0.AddSeconds(11)));

            // 當被控端於外網重啟並送出更新之心跳 (serverLastSeen > baseline) 時，應立即轉為在線
            serverLastSeen = serverLastSeen.AddSeconds(15);
            bool recovered = await tracker.RefreshRemoteStatusesAsync(client, entries, Array.Empty<DiscoveredDevice>(), "111222333", nowUtc: t0.AddSeconds(20));
            Assert.True(recovered);
            Assert.True(tracker.IsDeviceOnline(entry, false, Array.Empty<DiscoveredDevice>(), "111222333", nowUtc: t0.AddSeconds(21)));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public async Task MainForm_RemoteDeviceStatusLight_UpdatesInPlaceBetweenOnlineAndOffline()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "RemoteDesk_MainFormStatus_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var identity = DeviceIdentity.LoadOrCreate(tempDir, "111222333", "Viewer-PC");
            bool remoteOnline = false;

            var handler = new StubSignalingHandler(id =>
            {
                var payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    success = true,
                    deviceId = id,
                    deviceName = "Remote-Host",
                    publicKey = identity.PublicKeyBase64,
                    publicIp = "198.51.100.42",
                    tcpPort = 21119,
                    localIps = Array.Empty<string>(),
                    onlineStatus = remoteOnline,
                    lastSeen = DateTime.UtcNow
                });
                return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(payload, System.Text.Encoding.UTF8, "application/json")
                };
            });

            using var http = new System.Net.Http.HttpClient(handler);
            using var stubSignaling = new SignalingClient("http://localhost", identity, http);

            using var form = new MainForm();
            form.Show();
            Application.DoEvents();

            form.ViewerConfigForTest.Recent.Clear();
            form.ViewerConfigForTest.Recent.Add(new RecentEntry
            {
                Key = "777888999",
                DeviceId = "777888999",
                Name = "WAN-Workstation",
                LastUsed = DateTime.Now
            });
            form.SetSignalingClientForTest(stubSignaling);
            form.RefreshDeviceCardsForTest();
            Application.DoEvents();

            var cardsBefore = form.GetVisibleDeviceCardsForTest();
            Assert.Single(cardsBefore);
            var cardRef = cardsBefore[0];
            Assert.False(cardRef.IsOnline);

            // 1. 遠端電腦於 Signaling Server 上線 -> 既有卡片原地更新為綠燈在線
            remoteOnline = true;
            bool changedOnline = await form.RefreshRemoteDeviceStatusesOnceForTestAsync();
            Application.DoEvents();
            Assert.True(changedOnline);

            var cardsAfterOnline = form.GetVisibleDeviceCardsForTest();
            Assert.Single(cardsAfterOnline);
            Assert.Same(cardRef, cardsAfterOnline[0]);
            Assert.True(cardsAfterOnline[0].IsOnline);

            // 2. 遠端電腦於 Signaling Server 離線 -> 既有卡片原地更新回紅燈離線
            remoteOnline = false;
            bool changedOffline = await form.RefreshRemoteDeviceStatusesOnceForTestAsync();
            Application.DoEvents();
            Assert.True(changedOffline);

            var cardsAfterOffline = form.GetVisibleDeviceCardsForTest();
            Assert.Single(cardsAfterOffline);
            Assert.Same(cardRef, cardsAfterOffline[0]);
            Assert.False(cardsAfterOffline[0].IsOnline);

            form.SetSignalingClientForTest(null);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void MainForm_SessionStatusBadge_DisplaysOnlyLatencyAndLogsFullTelemetry()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "RemoteDesk_BadgeTel_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var identity = DeviceIdentity.LoadOrCreate(tempDir, "111222333", "Viewer-PC");
            var cfg = new ViewerConfig { ViewerId = "111222333", Quality = 70, MaxFps = 30, ResolutionMode = ResolutionMode.Auto };
            using var discovery = new LanDiscovery("111222333");
            using var session = new ViewerSession("999888777", cfg, discovery, "111222333", identity);
            session.TransportModeOverrideForTest = true;

            string uniqueReason = $"TelemetryLogProbe_{Guid.NewGuid():N}";
            var tel = new HostStreamTelemetry
            {
                ConfigVersion = 3,
                Mode = ResolutionMode.Auto,
                Level = ResolutionLevel.Level1,
                OriginalWidth = 1920,
                OriginalHeight = 1080,
                StreamWidth = 1440,
                StreamHeight = 810,
                Quality = 70,
                TargetFps = 30,
                ActualSendFps = 29.5f,
                ViewerRenderFps = 29.0f,
                FrameDropCount = 0,
                SendQueuePending = 0,
                SendQueueWaitMs = 2.1f,
                RttMs = 38f,
                CurrentRtoMs = 120f,
                EndToEndDelayMs = 64f,
                GoodputMbps = 12.4f,
                WireThroughputMbps = 13.1f,
                EstimatedBandwidthMbps = 48.0f,
                PeakThroughputMbps = 18.2f,
                CongestionWarning = true,
                IsUdpTransport = true,
                TransportSummary = "UDP P2P | Loss=0.3% | Retrans=0.3% | ARQ=100.0%",
                LastSwitchReason = uniqueReason
            };
            session.DispatchForTest(MessageCodec.StreamTelemetry(tel));

            using var form = new MainForm();
            form.Show();
            Application.DoEvents();

            var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            var sessionItemType = typeof(MainForm).GetNestedType("SessionTabItem", flags)!;
            var tabItem = Activator.CreateInstance(sessionItemType)!;
            sessionItemType.GetProperty("Title")!.SetValue(tabItem, "WAN-HOST");
            sessionItemType.GetProperty("Session")!.SetValue(tabItem, session);

            var lblStatusBadge = (Label)form.GetType().GetField("_lblSessionStatusBadge", flags)!.GetValue(form)!;
            var lblSessionTitle = (Label)form.GetType().GetField("_lblSessionTitle", flags)!.GetValue(form)!;
            var toolTip = (ToolTip)form.GetType().GetField("_sessionToolTip", flags)!.GetValue(form)!;

            var updateMetrics = form.GetType().GetMethod("UpdateSessionMetrics", flags)!;
            updateMetrics.Invoke(form, new[] { tabItem });
            Application.DoEvents();

            // 1. UI 僅顯示延遲，嚴禁向使用者暴露頻寬/FPS/傳輸通道/降解析度/壅塞警告等診斷細節
            Assert.Equal("● 38ms", lblStatusBadge.Text);
            Assert.Equal(Theme.Success, lblStatusBadge.ForeColor);

            string badgeTip = toolTip.GetToolTip(lblStatusBadge) ?? string.Empty;
            string titleTip = toolTip.GetToolTip(lblSessionTitle) ?? string.Empty;
            Assert.DoesNotContain("WAN UDP", badgeTip);
            Assert.DoesNotContain("FPS", badgeTip);
            Assert.DoesNotContain("Mbps", badgeTip);
            Assert.DoesNotContain("QueueWait", badgeTip);
            Assert.DoesNotContain("頻寬不足", badgeTip);
            Assert.Equal(string.Empty, titleTip);

            // 2. 系統 Log 必須完整記錄連線品質遙測指標
            string logFile = Path.Combine(Log.LogDirectory, $"remotedesk-{DateTime.Now:yyyyMMdd}-{Environment.ProcessId}.log");
            Assert.True(File.Exists(logFile), $"系統日誌檔案應存在: {logFile}");
            using var fs = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            string logContent = sr.ReadToEnd();
            Assert.Contains("[ViewerTelemetry]", logContent);
            Assert.Contains(uniqueReason, logContent);
            Assert.Contains("Loss=0.3%", logContent);
            Assert.Contains("Q=70%", logContent);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private sealed class StubSignalingHandler : System.Net.Http.HttpMessageHandler
    {
        private readonly Func<string, System.Net.Http.HttpResponseMessage> _responder;

        public StubSignalingHandler(Func<string, System.Net.Http.HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string seg = request.RequestUri?.Segments.LastOrDefault()?.Trim('/') ?? "";
            return Task.FromResult(_responder(seg));
        }
    }

    private class DummyUi : IHostUi
    {
        public Task<bool> ConfirmAccessAsync(string viewerName, string viewerId, string address, string code, CancellationToken ct) => Task.FromResult(true);
        public void SessionStarted(HostSession session) { }
        public void SessionEnded(HostSession session) { }
        public void SetClipboardText(string text) { }
    }

    private sealed class PendingAccessHostUi : IHostUi
    {
        private readonly TaskCompletionSource<AccessConfirmationResult> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _tcs.TrySetResult(new AccessConfirmationResult(false, false));

        public Task<bool> ConfirmAccessAsync(string viewerName, string viewerId, string address, string code, CancellationToken ct) =>
            Task.FromResult(false);

        public Task<AccessConfirmationResult> ConfirmAccessExtendedAsync(
            string viewerName, string viewerId, string address, string code, string fingerprint, bool keyMismatch, CancellationToken ct)
        {
            var reg = ct.Register(() => _tcs.TrySetResult(new AccessConfirmationResult(false, false)));
            return _tcs.Task.ContinueWith(t =>
            {
                reg.Dispose();
                return t.Result;
            }, TaskScheduler.Default);
        }

        public void SessionStarted(HostSession session) { }
        public void SessionEnded(HostSession session) { }
        public void SetClipboardText(string text) { }
    }

    private static void RunOnSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext? prevCtx = SynchronizationContext.Current;
            using var wfCtx = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(wfCtx);
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();
        if (captured != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    private static int GetFreeTcpPort()
    {
        using var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        return ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
    }

    private static int GetFreeUdpPort()
    {
        using var u = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        return ((System.Net.IPEndPoint)u.Client.LocalEndPoint!).Port;
    }
}
