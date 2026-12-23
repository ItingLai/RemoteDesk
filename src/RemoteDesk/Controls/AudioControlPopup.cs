using System.Drawing;
using System.Drawing.Drawing2D;
using RemoteDesk.Common;
using RemoteDesk.Native;

namespace RemoteDesk.Controls;

/// <summary>
/// 現代化深色遠端音效浮動控制面板：
/// - 以自繪圓角滑桿控制播放音量（0–100%，支援拖曳與滾輪即時調整）。
/// - 以分段膠囊按鈕切換 Opus 位元率（48k 省流 / 64k 平衡 / 96k 高清），無傳統 WinForms 打勾邊欄。
/// - 內建現代化膠囊開關，一鍵靜音／開啟遠端音效。
/// </summary>
internal sealed class AudioControlPopup : ToolStripDropDown
{
    private const int PopupWidth = 286;
    private const int PopupHeight = 208;

    private readonly Panel _contentPanel;
    private readonly SpeakerBadgeButton _speakerBadge;
    private readonly Label _lblTitle;
    private readonly Label _lblStatePill;
    private readonly ModernToggleSwitch _toggleEnabled;
    private readonly Label _lblVolumeValue;
    private readonly ModernVolumeSlider _sliderVolume;
    private readonly Label _lblBitrateHint;
    private readonly BitrateSegmentedControl _bitrateSelector;
    private readonly Label _lblFooter;

    private bool _audioEnabled = true;
    private int _volumePercent = 100;
    private int _bitrateKbps = 64;
    private bool _suppressEvents;

    public event Action<bool>? AudioEnabledChanged;
    public event Action<int, bool>? VolumeChanged; // (percent, commitToDisk)
    public event Action<int>? BitrateSelected;

    public int VolumePercent => _volumePercent;
    public int BitrateKbps => _bitrateKbps;
    public bool AudioEnabled => _audioEnabled;

    internal ModernVolumeSlider VolumeSliderForTest => _sliderVolume;
    internal ModernToggleSwitch ToggleSwitchForTest => _toggleEnabled;
    internal BitrateSegmentedControl BitrateSelectorForTest => _bitrateSelector;

    public AudioControlPopup()
    {
        AutoClose = true;
        DropShadowEnabled = true;
        Padding = Padding.Empty;
        Margin = Padding.Empty;
        BackColor = Theme.Surface;
        Renderer = new FlatPopupRenderer();

        _contentPanel = new DoubleBufferedPanel
        {
            Size = new Size(PopupWidth, PopupHeight),
            BackColor = Theme.Surface,
            ForeColor = Theme.TextPrimary,
            Font = Theme.BodyFont
        };
        _contentPanel.Paint += OnContentPanelPaint;

        // 1. Header：喇叭向量圖標 + 標題 + 狀態文字 + 現代化膠囊開關
        _speakerBadge = new SpeakerBadgeButton
        {
            Location = new Point(14, 13),
            Size = new Size(28, 28),
            Cursor = Cursors.Hand
        };
        _speakerBadge.Click += (_, _) => SetEnabledFromUser(!_audioEnabled);

        _lblTitle = new Label
        {
            Text = "遠端系統音效",
            Font = Theme.CreateFont(9.5f, FontStyle.Bold),
            ForeColor = Theme.TextPrimary,
            BackColor = Color.Transparent,
            Location = new Point(46, 17),
            AutoSize = true
        };

        _toggleEnabled = new ModernToggleSwitch
        {
            Location = new Point(PopupWidth - 16 - 42, 16),
            Size = new Size(42, 22),
            Cursor = Cursors.Hand
        };
        _toggleEnabled.CheckedChanged += checkedState => SetEnabledFromUser(checkedState);

        _lblStatePill = new Label
        {
            Text = "開啟",
            Font = Theme.CreateFont(8.5f, FontStyle.Bold),
            ForeColor = Theme.Success,
            BackColor = Color.Transparent,
            Size = new Size(42, 18),
            TextAlign = ContentAlignment.MiddleRight,
            Location = new Point(_toggleEnabled.Left - 46, 18)
        };

        // 2. Volume Slider 區塊
        var lblVolTitle = new Label
        {
            Text = "播放音量",
            Font = Theme.SmallFont,
            ForeColor = Theme.TextSecondary,
            BackColor = Color.Transparent,
            Location = new Point(16, 62),
            AutoSize = true
        };

        _lblVolumeValue = new Label
        {
            Text = "100%",
            Font = Theme.CreateMonoFont(9.5f, FontStyle.Bold),
            ForeColor = Theme.Accent,
            BackColor = Color.Transparent,
            Size = new Size(64, 18),
            TextAlign = ContentAlignment.MiddleRight,
            Location = new Point(PopupWidth - 16 - 64, 60)
        };

        _sliderVolume = new ModernVolumeSlider
        {
            Location = new Point(16, 82),
            Size = new Size(PopupWidth - 32, 28)
        };
        _sliderVolume.ValueChanged += (val, isCommit) =>
        {
            if (_suppressEvents) return;
            _volumePercent = val;
            if (!_audioEnabled && val > 0)
            {
                _audioEnabled = true;
                UpdateVisualState();
                AudioEnabledChanged?.Invoke(true);
            }
            else
            {
                UpdateVisualState();
            }
            VolumeChanged?.Invoke(val, isCommit);
        };

        // 3. Opus 位元率現代分段膠囊選擇器（完全取代傳統打勾選單）
        var lblBitrateTitle = new Label
        {
            Text = "音質與頻寬 (Opus)",
            Font = Theme.SmallFont,
            ForeColor = Theme.TextSecondary,
            BackColor = Color.Transparent,
            Location = new Point(16, 118),
            AutoSize = true
        };

        _lblBitrateHint = new Label
        {
            Text = "約 8 KB/s",
            Font = Theme.CreateMonoFont(8.5f, FontStyle.Regular),
            ForeColor = Theme.TextSecondary,
            BackColor = Color.Transparent,
            Size = new Size(92, 18),
            TextAlign = ContentAlignment.MiddleRight,
            Location = new Point(PopupWidth - 16 - 92, 118)
        };

        _bitrateSelector = new BitrateSegmentedControl
        {
            Location = new Point(16, 140),
            Size = new Size(PopupWidth - 32, 34)
        };
        _bitrateSelector.BitrateChanged += kbps =>
        {
            if (_suppressEvents) return;
            _bitrateKbps = kbps;
            UpdateVisualState();
            BitrateSelected?.Invoke(kbps);
        };

        // 4. Footer 精簡狀態提示
        _lblFooter = new Label
        {
            Text = "WASAPI + Opus 加密直傳 · 無聲自動 0 流量",
            Font = Theme.CreateFont(7.8f),
            ForeColor = Color.FromArgb(120, 134, 154),
            BackColor = Color.Transparent,
            Location = new Point(16, 182),
            Size = new Size(PopupWidth - 32, 18),
            TextAlign = ContentAlignment.MiddleCenter
        };

        _contentPanel.Controls.AddRange(new Control[]
        {
            _speakerBadge, _lblTitle, _lblStatePill, _toggleEnabled,
            lblVolTitle, _lblVolumeValue, _sliderVolume,
            lblBitrateTitle, _lblBitrateHint, _bitrateSelector,
            _lblFooter
        });

        var host = new ToolStripControlHost(_contentPanel)
        {
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            AutoSize = false,
            Size = _contentPanel.Size
        };
        Items.Add(host);

        UpdateVisualState();
    }

    public void SyncState(bool enabled, int volumePercent, int bitrateKbps, bool isUdpTransport)
    {
        _suppressEvents = true;
        try
        {
            _audioEnabled = enabled;
            _volumePercent = Math.Clamp(volumePercent, 0, 100);
            _bitrateKbps = bitrateKbps <= 52 ? 48 : (bitrateKbps >= 80 ? 96 : 64);
            _lblFooter.Text = isUdpTransport
                ? "WAN UDP 獨立加密通道 · 無聲自動 0 流量"
                : "LAN TCP 高速加密直連 · 無聲自動 0 流量";
            UpdateVisualState();
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    /// <summary>在指定錨點按鈕下方靠右對齊顯示浮動面板（自動防超出螢幕邊界）。</summary>
    public void ShowAnchored(Control anchor)
    {
        Point screenBottomRight = anchor.PointToScreen(new Point(anchor.Width, anchor.Height + 6));
        int x = screenBottomRight.X - PopupWidth;
        int y = screenBottomRight.Y;

        Rectangle workArea = Screen.FromControl(anchor).WorkingArea;
        if (x < workArea.Left + 8) x = workArea.Left + 8;
        if (x + PopupWidth > workArea.Right - 8) x = workArea.Right - PopupWidth - 8;
        if (y + PopupHeight > workArea.Bottom - 8)
        {
            Point screenTopRight = anchor.PointToScreen(new Point(anchor.Width, -PopupHeight - 6));
            y = Math.Max(workArea.Top + 8, screenTopRight.Y);
        }

        Show(new Point(x, y));
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            Win32.EnableImmersiveDarkMode(Handle);
            Win32.SetDwmBorderColor(Handle, Theme.Border);
            // Windows 11 原生圓角 (DWMWCP_ROUND = 2)，Windows 10 上靜默忽略
            int round = 2;
            Win32.DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));
        }
        catch { }
    }

    private void SetEnabledFromUser(bool enabled)
    {
        if (_suppressEvents) return;
        _audioEnabled = enabled;
        UpdateVisualState();
        AudioEnabledChanged?.Invoke(enabled);
    }

    private void UpdateVisualState()
    {
        bool audible = _audioEnabled && _volumePercent > 0;
        _speakerBadge.IsMuted = !audible;
        _toggleEnabled.Checked = _audioEnabled;

        _lblStatePill.Text = _audioEnabled ? "開啟" : "靜音";
        _lblStatePill.ForeColor = _audioEnabled ? Theme.Success : Theme.TextSecondary;

        _sliderVolume.IsMutedStyle = !_audioEnabled;
        _sliderVolume.Value = _volumePercent;
        _lblVolumeValue.Text = _audioEnabled ? $"{_volumePercent}%" : "靜音";
        _lblVolumeValue.ForeColor = audible ? Theme.Accent : Theme.TextSecondary;

        _bitrateSelector.SelectedBitrateKbps = _bitrateKbps;
        _bitrateSelector.IsDimmed = !_audioEnabled;
        _lblBitrateHint.Text = _bitrateKbps switch
        {
            <= 52 => "約 6 KB/s",
            >= 80 => "約 12 KB/s",
            _ => "約 8 KB/s"
        };
    }

    private void OnContentPanelPaint(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // 外框 1px 細邊線
        using (var borderPen = new Pen(Theme.Border, 1f))
        {
            g.DrawRectangle(borderPen, 0, 0, _contentPanel.Width - 1, _contentPanel.Height - 1);
        }

        // Header 下方微妙分隔線
        using var divPen = new Pen(Color.FromArgb(46, 58, 76), 1f);
        g.DrawLine(divPen, 16, 50, _contentPanel.Width - 16, 50);
    }

    private sealed class DoubleBufferedPanel : Panel
    {
        public DoubleBufferedPanel()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }
    }

    private sealed class FlatPopupRenderer : ToolStripRenderer
    {
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using var b = new SolidBrush(Theme.Surface);
            e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            // 由內層 Panel 繪製 1px 現代化邊框，完全移除預設淺灰邊框
        }
    }

    internal sealed class SpeakerBadgeButton : Control
    {
        private bool _isMuted;
        private bool _hovered;

        public bool IsMuted
        {
            get => _isMuted;
            set { if (_isMuted != value) { _isMuted = value; Invalidate(); } }
        }

        public SpeakerBadgeButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
        }

        protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hovered = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Color bg = _isMuted
                ? (_hovered ? Color.FromArgb(52, 62, 78) : Theme.SurfaceElevated)
                : (_hovered ? Color.FromArgb(24, 78, 56) : Color.FromArgb(20, 56, 40));

            using (var path = CreateRoundedRect(new RectangleF(1, 1, Width - 2, Height - 2), 7f))
            using (var bgBrush = new SolidBrush(bg))
            {
                g.FillPath(bgBrush, path);
            }

            Color iconColor = _isMuted ? Theme.TextSecondary : Theme.Success;
            var iconRect = new Rectangle(6, 6, Width - 12, Height - 12);
            if (_isMuted) VectorIcons.DrawAudioMuted(g, iconRect, iconColor);
            else VectorIcons.DrawAudio(g, iconRect, iconColor);
        }
    }

    internal sealed class ModernToggleSwitch : Control
    {
        private bool _checked;
        private bool _hovered;

        public bool Checked
        {
            get => _checked;
            set { if (_checked != value) { _checked = value; Invalidate(); } }
        }

        public event Action<bool>? CheckedChanged;

        public ModernToggleSwitch()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
        }

        protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hovered = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            _checked = !_checked;
            Invalidate();
            CheckedChanged?.Invoke(_checked);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            float pad = 1f;
            float h = Height - pad * 2f;
            float w = Width - pad * 2f;

            Color trackColor = _checked
                ? (_hovered ? Color.FromArgb(22, 196, 138) : Theme.Success)
                : (_hovered ? Color.FromArgb(75, 85, 99) : Theme.Border);

            using (var trackPath = CreateRoundedRect(new RectangleF(pad, pad, w, h), h / 2f))
            using (var trackBrush = new SolidBrush(trackColor))
            {
                g.FillPath(trackBrush, trackPath);
            }

            float thumbSize = h - 4f;
            float thumbX = _checked ? (Width - pad - 2f - thumbSize) : (pad + 2f);
            float thumbY = pad + 2f;

            using var thumbBrush = new SolidBrush(Color.White);
            g.FillEllipse(thumbBrush, thumbX, thumbY, thumbSize, thumbSize);
        }
    }

    internal sealed class ModernVolumeSlider : Control
    {
        private int _value = 100;
        private bool _isMutedStyle;
        private bool _dragging;
        private bool _hovered;

        public int Value
        {
            get => _value;
            set
            {
                int clamped = Math.Clamp(value, 0, 100);
                if (_value != clamped)
                {
                    _value = clamped;
                    Invalidate();
                }
            }
        }

        public bool IsMutedStyle
        {
            get => _isMutedStyle;
            set { if (_isMutedStyle != value) { _isMutedStyle = value; Invalidate(); } }
        }

        public event Action<int, bool>? ValueChanged;

        public ModernVolumeSlider()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { _hovered = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hovered = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            _dragging = true;
            Capture = true;
            UpdateFromX(e.X, commit: false);
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging) return;
            UpdateFromX(e.X, commit: false);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!_dragging) return;
            _dragging = false;
            Capture = false;
            UpdateFromX(e.X, commit: true);
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            int delta = e.Delta > 0 ? 5 : -5;
            SetValueInteractive(_value + delta, commit: true);
        }

        internal void SetValueInteractive(int newValue, bool commit)
        {
            int clamped = Math.Clamp(newValue, 0, 100);
            bool changed = clamped != _value;
            _value = clamped;
            if (changed) Invalidate();
            if (changed || commit)
                ValueChanged?.Invoke(_value, commit);
        }

        private void UpdateFromX(int x, bool commit)
        {
            float margin = 9f;
            float usable = Math.Max(1f, Width - margin * 2f);
            float ratio = Math.Clamp((x - margin) / usable, 0f, 1f);
            int val = (int)MathF.Round(ratio * 100f);
            SetValueInteractive(val, commit);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            float margin = 9f;
            float trackH = 6f;
            float trackY = (Height - trackH) / 2f;
            float trackW = Math.Max(4f, Width - margin * 2f);

            // 底軌
            var trackRect = new RectangleF(margin, trackY, trackW, trackH);
            using (var trackPath = CreateRoundedRect(trackRect, trackH / 2f))
            using (var trackBrush = new SolidBrush(Theme.Background))
            using (var trackBorder = new Pen(Theme.Border, 1f))
            {
                g.FillPath(trackBrush, trackPath);
                g.DrawPath(trackBorder, trackPath);
            }

            // 已填充進度軌
            float ratio = _value / 100f;
            float fillW = trackW * ratio;
            if (fillW > 1.5f)
            {
                var fillRect = new RectangleF(margin, trackY, Math.Max(trackH, fillW), trackH);
                using var fillPath = CreateRoundedRect(fillRect, trackH / 2f);
                if (_isMutedStyle)
                {
                    using var mutedBrush = new SolidBrush(Color.FromArgb(90, 100, 115));
                    g.FillPath(mutedBrush, fillPath);
                }
                else
                {
                    using var gradBrush = new LinearGradientBrush(
                        new PointF(margin, trackY),
                        new PointF(margin + trackW, trackY),
                        Theme.Primary,
                        Theme.Accent);
                    g.FillPath(gradBrush, fillPath);
                }
            }

            // 圓形拖曳滑塊 (Thumb) + Hover/Drag 光暈
            float cx = margin + fillW;
            float cy = Height / 2f;
            float thumbR = (_dragging || _hovered) ? 7.5f : 6.5f;

            if (_dragging || _hovered)
            {
                Color halo = _isMutedStyle
                    ? Color.FromArgb(45, 156, 163, 175)
                    : Color.FromArgb(_dragging ? 85 : 55, 96, 165, 250);
                using var haloBrush = new SolidBrush(halo);
                float haloR = thumbR + 4.5f;
                g.FillEllipse(haloBrush, cx - haloR, cy - haloR, haloR * 2f, haloR * 2f);
            }

            using (var thumbBrush = new SolidBrush(_isMutedStyle ? Color.FromArgb(203, 213, 225) : Color.White))
            using (var thumbPen = new Pen(_isMutedStyle ? Theme.Border : Theme.Primary, 2f))
            {
                g.FillEllipse(thumbBrush, cx - thumbR, cy - thumbR, thumbR * 2f, thumbR * 2f);
                g.DrawEllipse(thumbPen, cx - thumbR, cy - thumbR, thumbR * 2f, thumbR * 2f);
            }
        }
    }

    internal sealed class BitrateSegmentedControl : Control
    {
        private readonly (int Kbps, string Label)[] _options =
        [
            (48, "48k 省流"),
            (64, "64k 平衡"),
            (96, "96k 高清")
        ];

        private int _selectedKbps = 64;
        private int _hoverIndex = -1;
        private bool _isDimmed;

        public int SelectedBitrateKbps
        {
            get => _selectedKbps;
            set { if (_selectedKbps != value) { _selectedKbps = value; Invalidate(); } }
        }

        public bool IsDimmed
        {
            get => _isDimmed;
            set { if (_isDimmed != value) { _isDimmed = value; Invalidate(); } }
        }

        public event Action<int>? BitrateChanged;

        public BitrateSegmentedControl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        public void SelectBitrate(int kbps)
        {
            int normalized = kbps <= 52 ? 48 : (kbps >= 80 ? 96 : 64);
            if (_selectedKbps != normalized)
            {
                _selectedKbps = normalized;
                Invalidate();
            }
            BitrateChanged?.Invoke(normalized);
        }

        private int HitTestSegment(int x)
        {
            if (Width <= 0) return -1;
            int idx = (int)((long)x * _options.Length / Width);
            return Math.Clamp(idx, 0, _options.Length - 1);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int idx = HitTestSegment(e.X);
            if (idx != _hoverIndex)
            {
                _hoverIndex = idx;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverIndex != -1)
            {
                _hoverIndex = -1;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            int idx = HitTestSegment(e.X);
            if (idx >= 0 && idx < _options.Length)
            {
                SelectBitrate(_options[idx].Kbps);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            // 外層深色膠囊容器
            using (var outerPath = CreateRoundedRect(new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), 8f))
            using (var bgBrush = new SolidBrush(Theme.Background))
            using (var borderPen = new Pen(Theme.Border, 1f))
            {
                g.FillPath(bgBrush, outerPath);
                g.DrawPath(borderPen, outerPath);
            }

            float innerPad = 3f;
            float segW = (Width - innerPad * 2f) / _options.Length;
            float segH = Height - innerPad * 2f;

            for (int i = 0; i < _options.Length; i++)
            {
                var (kbps, label) = _options[i];
                bool isSelected = kbps == _selectedKbps;
                bool isHovered = i == _hoverIndex;
                var segRect = new RectangleF(innerPad + i * segW, innerPad, segW, segH);

                if (isSelected)
                {
                    Color activeFill = _isDimmed ? Color.FromArgb(62, 74, 92) : Theme.Primary;
                    using var pillPath = CreateRoundedRect(segRect, 6f);
                    using var pillBrush = new SolidBrush(activeFill);
                    g.FillPath(pillBrush, pillPath);
                }
                else if (isHovered)
                {
                    using var hoverPath = CreateRoundedRect(segRect, 6f);
                    using var hoverBrush = new SolidBrush(Theme.SurfaceElevated);
                    g.FillPath(hoverBrush, hoverPath);
                }

                Color textColor = isSelected
                    ? Color.White
                    : (isHovered ? Theme.TextPrimary : Theme.TextSecondary);

                using var font = Theme.CreateFont(8.5f, isSelected ? FontStyle.Bold : FontStyle.Regular);
                TextRenderer.DrawText(
                    g,
                    label,
                    font,
                    Rectangle.Round(segRect),
                    textColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }
    }

    private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        float d = Math.Min(radius * 2f, Math.Min(bounds.Width, bounds.Height));
        var path = new GraphicsPath();
        if (d <= 0.5f)
        {
            path.AddRectangle(bounds);
            return path;
        }
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
