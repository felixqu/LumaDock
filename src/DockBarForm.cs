using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace LumaDock
{
    internal sealed class DockBarForm : Form
    {
        private enum HoverZone
        {
            None = 0,
            ThemeRow = 1,
            SliderTrack = 2,
            MonitorPill = 3,
            BrightnessFallback = 4,
            HdrButton = 5
        }

        private bool _isDarkMode;
        private ThemeScope _scope = ThemeScope.Both;
        private Color _accentColor;
        private float _scale = 1.0f;
        private bool _isShown;

        // Brightness state
        private bool _showBrightnessRow = true;
        private BrightnessSnapshot _brightnessSnapshot = new BrightnessSnapshot { IsScanning = true };
        private string _selectedMonitorId = string.Empty;
        private int _displayedBrightness = 50;
        private bool _isDraggingSlider;

        // Interactive hit-testing state
        private HoverZone _hoveredZone = HoverZone.None;
        private HoverZone _pressedZone = HoverZone.None;
        private RectangleF _themeRowRect;
        private RectangleF _brightnessRowRect;
        private RectangleF _sliderHitRect;
        private RectangleF _sliderTrackRect;
        private RectangleF _monitorPillRect;
        private RectangleF _hdrBadgeRect;

        // Smooth toggle animation state (0f = Light / OFF, 1f = Dark / ON)
        private float _thumbProgress;
        private float _animStart;
        private float _animTarget;
        private long _animStartTick;
        private const int AnimDurationMs = 150;
        private readonly Timer _animTimer;

        // Optional preview auto-hide timer
        private readonly Timer _previewHideTimer;
        private readonly Timer _zOrderGuardTimer;
        private bool _inPreviewMode;
        private bool _mouseInside;

        public event Action ToggleRequested;
        public event Action<string, int> BrightnessChanged;
        public event Action CycleMonitorRequested;
        public event Action EnableSoftwareBrightnessRequested;
        public event Action<string> ToggleHdrRequested;

        public DockBarForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            Cursor = Cursors.Default;
            Opacity = 0.98;

            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.UserPaint |
                ControlStyles.ResizeRedraw,
                true);

            _animTimer = new Timer { Interval = 15 };
            _animTimer.Tick += OnAnimTick;

            _previewHideTimer = new Timer { Interval = 4500 };
            _previewHideTimer.Tick += (s, e) =>
            {
                if (_mouseInside || _isDraggingSlider)
                    return;
                _previewHideTimer.Stop();
                _inPreviewMode = false;
                HideBar();
            };

            _zOrderGuardTimer = new Timer { Interval = 80 };
            _zOrderGuardTimer.Tick += (s, e) =>
            {
                if (_isShown && IsHandleCreated)
                    EnsureTopMostZOrder();
            };

            SyncThemeState(ThemeManager.GetThemeState(), _scope, false);
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= NativeMethods.WS_EX_NOACTIVATE
                            | NativeMethods.WS_EX_TOOLWINDOW
                            | NativeMethods.WS_EX_TOPMOST;
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeMethods.WM_MOUSEACTIVATE)
            {
                // Never steal foreground focus from Windows Quick Settings when clicked/dragged
                m.Result = (IntPtr)NativeMethods.MA_NOACTIVATE;
                return;
            }
            base.WndProc(ref m);
        }

        public void SetShowBrightnessRow(bool show)
        {
            _showBrightnessRow = show;
            if (IsHandleCreated)
                Invalidate();
        }

        public void SyncBrightnessState(BrightnessSnapshot snapshot, string selectedMonitorId)
        {
            _brightnessSnapshot = snapshot ?? new BrightnessSnapshot();
            _selectedMonitorId = selectedMonitorId ?? string.Empty;

            if (!_isDraggingSlider)
            {
                _displayedBrightness = ComputeEffectiveBrightness(_brightnessSnapshot, _selectedMonitorId);
            }

            if (IsHandleCreated)
                Invalidate();
        }

        public void SyncThemeState(ThemeState state, ThemeScope scope, bool animate)
        {
            _scope = scope;
            bool dark = state.IsDarkForScope(scope);
            bool modeChanged = dark != _isDarkMode;
            _isDarkMode = dark;
            _accentColor = ThemeManager.GetWindowsAccentColor(dark);

            float target = dark ? 1.0f : 0.0f;
            if (animate && _isShown)
            {
                _animStart = _thumbProgress;
                _animTarget = target;
                _animStartTick = Environment.TickCount;
                _animTimer.Start();
            }
            else if (!_animTimer.Enabled || Math.Abs(_animTarget - target) > 0.01f)
            {
                _animTimer.Stop();
                _thumbProgress = target;
            }

            if (IsHandleCreated && (modeChanged || !_isShown))
            {
                ApplyDwmStyling();
            }

            if (IsHandleCreated)
            {
                Invalidate();
            }
        }

        private int GetLogicalHeight()
        {
            return _showBrightnessRow ? 104 : 56;
        }

        private void ApplyDwmStyling()
        {
            Color border = _isDarkMode
                ? Color.FromArgb(62, 62, 62)
                : Color.FromArgb(208, 208, 208);

            int bgr = (border.B << 16) | (border.G << 8) | border.R;
            NativeMethods.ApplyWindowDwmStyle(Handle, _isDarkMode, bgr);

            if (!NativeMethods.IsWindows11OrGreater() && Width > 0 && Height > 0)
            {
                int radius = (int)Math.Round(8 * _scale);
                using (GraphicsPath path = CreateRoundedRect(new RectangleF(0, 0, Width, Height), radius))
                {
                    Region oldRegion = Region;
                    Region = new Region(path);
                    if (oldRegion != null) oldRegion.Dispose();
                }
            }
        }

        public void ShowDockedTo(QuickSettingsInfo info, DockPositionMode mode)
        {
            if (mode == DockPositionMode.Disabled)
            {
                HideBar();
                return;
            }

            _inPreviewMode = false;
            _previewHideTimer.Stop();

            _scale = Math.Max(1.0f, info.Dpi / 96.0f);
            int gap = (int)Math.Round(8 * _scale);
            int barHeight = (int)Math.Round(GetLogicalHeight() * _scale);

            bool dockLeft = mode == DockPositionMode.Left || info.IsFullHeightSidePanel;

            int x, y, w;
            if (dockLeft)
            {
                w = (int)Math.Round(272 * _scale);
                x = info.Bounds.Left - w - gap;
                y = info.Bounds.Bottom - barHeight;
                if (x < info.WorkArea.Left + gap)
                    x = info.WorkArea.Left + gap;
            }
            else
            {
                w = info.Bounds.Width;
                int minW = (int)Math.Round(280 * _scale);
                int maxW = (int)Math.Round(520 * _scale);
                if (w < minW) w = minW;
                if (w > maxW) w = maxW;

                x = info.Bounds.Right - w;
                y = info.Bounds.Top - barHeight - gap;

                if (y < info.WorkArea.Top + gap)
                {
                    w = (int)Math.Round(272 * _scale);
                    x = info.Bounds.Left - w - gap;
                    y = info.Bounds.Bottom - barHeight;
                }
            }

            if (y < info.WorkArea.Top + gap) y = info.WorkArea.Top + gap;
            if (y + barHeight > info.WorkArea.Bottom - gap) y = info.WorkArea.Bottom - barHeight - gap;

            QuickSettingsWatcher.WriteDebugSnapshot(info, mode, x, y, w, barHeight);
            PositionAndShow(x, y, w, barHeight);
        }

        public void ShowPreview()
        {
            Screen primary = Screen.PrimaryScreen;
            Rectangle work = primary.WorkingArea;

            if (!IsHandleCreated)
                CreateHandle();

            uint dpi = NativeMethods.GetMonitorDpi(Handle);
            _scale = Math.Max(1.0f, dpi / 96.0f);

            int margin = (int)Math.Round(12 * _scale);
            int w = (int)Math.Round(360 * _scale);
            int h = (int)Math.Round(GetLogicalHeight() * _scale);
            int x = work.Right - w - margin;
            int y = work.Bottom - h - margin;

            _inPreviewMode = true;
            PositionAndShow(x, y, w, h);

            _previewHideTimer.Stop();
            _previewHideTimer.Start();
        }

        public void HideBar()
        {
            if (_inPreviewMode)
                return;

            if (_isShown || Visible)
            {
                _isShown = false;
                _zOrderGuardTimer.Stop();
                _mouseInside = false;
                _isDraggingSlider = false;
                _hoveredZone = HoverZone.None;
                _pressedZone = HoverZone.None;
                if (IsHandleCreated)
                {
                    NativeMethods.ShowWindow(Handle, NativeMethods.SW_HIDE);
                }
                Visible = false;
            }
        }

        private void PositionAndShow(int x, int y, int w, int h)
        {
            if (!IsHandleCreated)
                CreateHandle();

            bool wasShown = _isShown && Visible;

            // 1. Place bounds first while still hidden (avoids visual jump when becoming visible)
            if (!wasShown)
            {
                NativeMethods.SetWindowPos(
                    Handle,
                    NativeMethods.HWND_TOPMOST,
                    x,
                    y,
                    w,
                    h,
                    NativeMethods.SWP_NOACTIVATE);

                // 2. Sync WinForms Visible state BEFORE final HWND_TOPMOST promotion
                //    (WinForms SetVisibleCore can otherwise reset/demote Z-order behind other apps!)
                if (!Visible)
                    Visible = true;
            }

            ApplyDwmStyling();

            // 3. Guarantee WS_EX_TOPMOST and promote to the very top of the TOPMOST Z-order stack
            int exStyle = NativeMethods.GetWindowLong(Handle, NativeMethods.GWL_EXSTYLE);
            if ((exStyle & NativeMethods.WS_EX_TOPMOST) == 0)
            {
                NativeMethods.SetWindowPos(
                    Handle,
                    NativeMethods.HWND_NOTOPMOST,
                    x,
                    y,
                    w,
                    h,
                    NativeMethods.SWP_NOACTIVATE);
            }

            NativeMethods.SetWindowPos(
                Handle,
                NativeMethods.HWND_TOPMOST,
                x,
                y,
                w,
                h,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);

            _isShown = true;
            if (!_zOrderGuardTimer.Enabled)
                _zOrderGuardTimer.Start();
            Invalidate();
        }

        private void EnsureTopMostZOrder()
        {
            try
            {
                int exStyle = NativeMethods.GetWindowLong(Handle, NativeMethods.GWL_EXSTYLE);
                bool needPromote = (exStyle & NativeMethods.WS_EX_TOPMOST) == 0;

                if (!needPromote)
                {
                    // Check if any visible regular/topmost app window (e.g., QQMusic floating bar/lyrics, video player) slipped above us
                    IntPtr prev = NativeMethods.GetWindow(Handle, NativeMethods.GW_HWNDPREV);
                    int hops = 0;
                    while (prev != IntPtr.Zero && hops < 200)
                    {
                        hops++;
                        if (NativeMethods.IsWindowVisible(prev) && !NativeMethods.IsWindowCloaked(prev))
                        {
                            var clsSb = new System.Text.StringBuilder(64);
                            NativeMethods.GetClassName(prev, clsSb, clsSb.Capacity);
                            string cls = clsSb.ToString();
                            bool isShellFlyout =
                                cls.Equals("ControlCenterWindow", StringComparison.OrdinalIgnoreCase) ||
                                cls.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                                cls.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
                                cls.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase) ||
                                cls.Equals("ForegroundStaging", StringComparison.OrdinalIgnoreCase);

                            if (!isShellFlyout)
                            {
                                NativeMethods.RECT pr;
                                if (NativeMethods.GetWindowRect(prev, out pr) && pr.Width > 16 && pr.Height > 16)
                                {
                                    // Check if it overlaps our docked bar rectangle
                                    if (pr.Left < Right && pr.Right > Left && pr.Top < Bottom && pr.Bottom > Top)
                                    {
                                        needPromote = true;
                                        break;
                                    }
                                }
                            }
                        }
                        prev = NativeMethods.GetWindow(prev, NativeMethods.GW_HWNDPREV);
                    }
                }

                if (needPromote)
                {
                    NativeMethods.SetWindowPos(
                        Handle,
                        NativeMethods.HWND_TOPMOST,
                        0,
                        0,
                        0,
                        0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
                }
            }
            catch { }
        }

        private void OnAnimTick(object sender, EventArgs e)
        {
            long elapsed = unchecked((uint)(Environment.TickCount - _animStartTick));
            float t = Math.Min(1.0f, elapsed / (float)AnimDurationMs);
            float eased = 1.0f - (float)Math.Pow(1.0f - t, 3.0);
            _thumbProgress = _animStart + (_animTarget - _animStart) * eased;

            Invalidate();

            if (t >= 1.0f)
            {
                _thumbProgress = _animTarget;
                _animTimer.Stop();
            }
        }

        private void UpdateLayoutRects()
        {
            float s = _scale;
            int w = ClientSize.Width;
            int h = ClientSize.Height;

            if (!_showBrightnessRow)
            {
                _themeRowRect = new RectangleF(0, 0, w, h);
                _brightnessRowRect = RectangleF.Empty;
                _sliderHitRect = RectangleF.Empty;
                _sliderTrackRect = RectangleF.Empty;
                _monitorPillRect = RectangleF.Empty;
                _hdrBadgeRect = RectangleF.Empty;
                return;
            }

            float topH = 54f * s;
            _themeRowRect = new RectangleF(0, 0, w, topH);
            _brightnessRowRect = new RectangleF(0, topH, w, Math.Max(0, h - topH));

            bool hasMonitors = HasControllableMonitors();
            bool multiMonitor = hasMonitors && _brightnessSnapshot.Monitors.Length > 1;
            bool hdrSupported = IsActiveTargetHdrSupported();

            float leftPad = 16f * s;
            float iconSize = 18f * s;
            float cursorX = leftPad + iconSize + 8f * s;

            if (multiMonitor)
            {
                float pillW = 50f * s;
                float pillH = 22f * s;
                float pillY = _brightnessRowRect.Y + (_brightnessRowRect.Height - pillH) * 0.5f;
                _monitorPillRect = new RectangleF(cursorX, pillY, pillW, pillH);
                cursorX = _monitorPillRect.Right + 6f * s;
            }
            else
            {
                _monitorPillRect = RectangleF.Empty;
            }

            if (hdrSupported)
            {
                float badgeW = 38f * s;
                float badgeH = 22f * s;
                float badgeY = _brightnessRowRect.Y + (_brightnessRowRect.Height - badgeH) * 0.5f;
                _hdrBadgeRect = new RectangleF(cursorX, badgeY, badgeW, badgeH);
                cursorX = _hdrBadgeRect.Right + 10f * s;
            }
            else
            {
                _hdrBadgeRect = RectangleF.Empty;
                if (!multiMonitor)
                    cursorX = leftPad + iconSize + 12f * s;
                else
                    cursorX += 4f * s;
            }

            float sliderLeft = cursorX;

            float rightPad = 16f * s;
            float pctWidth = 36f * s;
            float sliderRight = w - rightPad - pctWidth - 8f * s;
            float trackH = 4f * s;
            float trackY = _brightnessRowRect.Y + (_brightnessRowRect.Height - trackH) * 0.5f;
            float trackW = Math.Max(40f * s, sliderRight - sliderLeft);

            _sliderTrackRect = new RectangleF(sliderLeft, trackY, trackW, trackH);
            _sliderHitRect = new RectangleF(
                sliderLeft - 10f * s,
                _brightnessRowRect.Y + 4f * s,
                trackW + 20f * s,
                _brightnessRowRect.Height - 8f * s);
        }

        private HoverZone HitTestZone(Point pt)
        {
            UpdateLayoutRects();

            if (_themeRowRect.Contains(pt))
                return HoverZone.ThemeRow;

            if (_showBrightnessRow && _brightnessRowRect.Contains(pt))
            {
                if (!_hdrBadgeRect.IsEmpty && _hdrBadgeRect.Contains(pt))
                    return HoverZone.HdrButton;

                if (HasControllableMonitors())
                {
                    if (!_monitorPillRect.IsEmpty && _monitorPillRect.Contains(pt))
                        return HoverZone.MonitorPill;

                    if (_sliderHitRect.Contains(pt))
                        return HoverZone.SliderTrack;

                    return HoverZone.None;
                }
                else if (!_brightnessSnapshot.IsScanning)
                {
                    return HoverZone.BrightnessFallback;
                }
            }

            return HoverZone.None;
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            _mouseInside = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _mouseInside = true;

            if (_isDraggingSlider)
            {
                ApplySliderFromX(e.X);
                return;
            }

            HoverZone next = HitTestZone(e.Location);
            if (next != _hoveredZone)
            {
                _hoveredZone = next;
                Cursor = (next != HoverZone.None) ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _mouseInside = false;

            if (!_isDraggingSlider)
            {
                _hoveredZone = HoverZone.None;
                _pressedZone = HoverZone.None;
                Cursor = Cursors.Default;
                Invalidate();

                if (_inPreviewMode)
                {
                    _previewHideTimer.Stop();
                    _previewHideTimer.Start();
                }
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left)
                return;

            HoverZone zone = HitTestZone(e.Location);
            _pressedZone = zone;

            if (zone == HoverZone.SliderTrack && HasControllableMonitors())
            {
                _isDraggingSlider = true;
                Capture = true;
                ApplySliderFromX(e.X);
                ResetPreviewTimerIfNeeded();
            }

            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left)
                return;

            if (_isDraggingSlider)
            {
                _isDraggingSlider = false;
                Capture = false;
                ApplySliderFromX(e.X);
                _pressedZone = HoverZone.None;
                _hoveredZone = HitTestZone(e.Location);
                ResetPreviewTimerIfNeeded();
                Invalidate();
                return;
            }

            HoverZone wasPressed = _pressedZone;
            _pressedZone = HoverZone.None;
            HoverZone current = HitTestZone(e.Location);
            _hoveredZone = current;
            Invalidate();

            if (wasPressed == current && current != HoverZone.None)
            {
                ResetPreviewTimerIfNeeded();

                if (current == HoverZone.ThemeRow)
                {
                    var handler = ToggleRequested;
                    if (handler != null) handler();
                }
                else if (current == HoverZone.MonitorPill)
                {
                    var handler = CycleMonitorRequested;
                    if (handler != null) handler();
                }
                else if (current == HoverZone.HdrButton)
                {
                    var handler = ToggleHdrRequested;
                    if (handler != null) handler(_selectedMonitorId);
                }
                else if (current == HoverZone.BrightnessFallback)
                {
                    var handler = EnableSoftwareBrightnessRequested;
                    if (handler != null) handler();
                }
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);

            if (!_showBrightnessRow || !HasControllableMonitors())
                return;

            // Allow scrolling anywhere over the brightness row (or the card) to nudge brightness by +/- 5%
            if (_brightnessRowRect.Contains(e.Location))
            {
                int delta = e.Delta > 0 ? 5 : -5;
                int next = Math.Max(0, Math.Min(100, _displayedBrightness + delta));
                if (next != _displayedBrightness)
                {
                    _displayedBrightness = next;
                    ResetPreviewTimerIfNeeded();
                    Invalidate();
                    var handler = BrightnessChanged;
                    if (handler != null)
                        handler(_selectedMonitorId, next);
                }
            }
        }

        private void ApplySliderFromX(int mouseX)
        {
            UpdateLayoutRects();
            if (_sliderTrackRect.Width <= 1f)
                return;

            float ratio = (mouseX - _sliderTrackRect.Left) / _sliderTrackRect.Width;
            if (ratio < 0f) ratio = 0f;
            if (ratio > 1f) ratio = 1f;

            int pct = (int)Math.Round(ratio * 100f);
            if (pct != _displayedBrightness)
            {
                _displayedBrightness = pct;
                Invalidate();

                var handler = BrightnessChanged;
                if (handler != null)
                    handler(_selectedMonitorId, pct);
            }
        }

        private void ResetPreviewTimerIfNeeded()
        {
            if (_inPreviewMode)
            {
                _previewHideTimer.Stop();
                _previewHideTimer.Start();
            }
        }

        private bool HasControllableMonitors()
        {
            return _brightnessSnapshot != null &&
                   _brightnessSnapshot.Monitors != null &&
                   _brightnessSnapshot.Monitors.Length > 0;
        }

        private static int ComputeEffectiveBrightness(BrightnessSnapshot snapshot, string selectedId)
        {
            if (snapshot == null || snapshot.Monitors == null || snapshot.Monitors.Length == 0)
                return 50;

            if (!string.IsNullOrEmpty(selectedId))
            {
                for (int i = 0; i < snapshot.Monitors.Length; i++)
                {
                    if (string.Equals(snapshot.Monitors[i].Id, selectedId, StringComparison.OrdinalIgnoreCase))
                        return snapshot.Monitors[i].BrightnessPercent;
                }
            }

            int sum = 0;
            for (int i = 0; i < snapshot.Monitors.Length; i++)
                sum += snapshot.Monitors[i].BrightnessPercent;
            return (int)Math.Round(sum / (double)snapshot.Monitors.Length);
        }

        private bool IsActiveTargetHdrSupported()
        {
            if (_brightnessSnapshot == null)
                return false;

            if (!string.IsNullOrEmpty(_selectedMonitorId) && HasControllableMonitors())
            {
                for (int i = 0; i < _brightnessSnapshot.Monitors.Length; i++)
                {
                    if (string.Equals(_brightnessSnapshot.Monitors[i].Id, _selectedMonitorId, StringComparison.OrdinalIgnoreCase))
                        return _brightnessSnapshot.Monitors[i].IsHdrSupported;
                }
            }

            return _brightnessSnapshot.AnyHdrSupported;
        }

        private bool IsActiveTargetHdrEnabled()
        {
            if (_brightnessSnapshot == null)
                return false;

            if (!string.IsNullOrEmpty(_selectedMonitorId) && HasControllableMonitors())
            {
                for (int i = 0; i < _brightnessSnapshot.Monitors.Length; i++)
                {
                    if (string.Equals(_brightnessSnapshot.Monitors[i].Id, _selectedMonitorId, StringComparison.OrdinalIgnoreCase))
                        return _brightnessSnapshot.Monitors[i].IsHdrEnabled;
                }
            }

            return _brightnessSnapshot.AnyHdrEnabled;
        }

        private string GetSelectedMonitorShortLabel()
        {
            if (!HasControllableMonitors() || string.IsNullOrEmpty(_selectedMonitorId))
                return "全部 ▾";

            for (int i = 0; i < _brightnessSnapshot.Monitors.Length; i++)
            {
                if (string.Equals(_brightnessSnapshot.Monitors[i].Id, _selectedMonitorId, StringComparison.OrdinalIgnoreCase))
                {
                    string name = _brightnessSnapshot.Monitors[i].DisplayName ?? ("屏 " + (i + 1));
                    if (name.Length > 4)
                        return "屏 " + (i + 1) + " ▾";
                    return name;
                }
            }

            return "全部 ▾";
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            UpdateLayoutRects();

            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            float s = _scale;
            int w = ClientSize.Width;
            int h = ClientSize.Height;

            Color bgSurface = _isDarkMode
                ? Color.FromArgb(36, 36, 36)
                : Color.FromArgb(243, 243, 243);

            Color hoverBg = _isDarkMode
                ? Color.FromArgb(46, 46, 46)
                : Color.FromArgb(234, 234, 234);

            Color pressBg = _isDarkMode
                ? Color.FromArgb(52, 52, 52)
                : Color.FromArgb(226, 226, 226);

            Color iconBadgeBg = _isDarkMode
                ? Color.FromArgb(51, 51, 51)
                : Color.FromArgb(255, 255, 255);

            Color iconBadgeBorder = _isDarkMode
                ? Color.FromArgb(66, 66, 66)
                : Color.FromArgb(224, 224, 224);

            Color primaryText = _isDarkMode
                ? Color.FromArgb(245, 245, 245)
                : Color.FromArgb(26, 26, 26);

            Color secondaryText = _isDarkMode
                ? Color.FromArgb(168, 168, 168)
                : Color.FromArgb(96, 96, 96);

            Color dividerColor = _isDarkMode
                ? Color.FromArgb(54, 54, 54)
                : Color.FromArgb(224, 224, 224);

            g.Clear(bgSurface);

            // Win10 crisp border fallback
            if (!NativeMethods.IsWindows11OrGreater())
            {
                Color win10Border = _isDarkMode ? Color.FromArgb(72, 72, 72) : Color.FromArgb(204, 204, 204);
                using (GraphicsPath borderPath = CreateRoundedRect(new RectangleF(0.5f, 0.5f, w - 1f, h - 1f), 8f * s))
                using (var pen = new Pen(win10Border, 1f))
                {
                    g.DrawPath(pen, borderPath);
                }
            }

            // =====================================================
            // Row 1: Theme Toggle Row
            // =====================================================
            if (_hoveredZone == HoverZone.ThemeRow || _pressedZone == HoverZone.ThemeRow)
            {
                float pad = 4f * s;
                Color fill = (_pressedZone == HoverZone.ThemeRow) ? pressBg : hoverBg;
                var highlightRect = new RectangleF(
                    pad,
                    pad,
                    _themeRowRect.Width - pad * 2f,
                    _themeRowRect.Height - pad * 2f);
                using (GraphicsPath inner = CreateRoundedRect(highlightRect, 6f * s))
                using (var brush = new SolidBrush(fill))
                {
                    g.FillPath(brush, inner);
                }
            }

            float leftPad = 14f * s;
            float badgeSize = 34f * s;
            float badgeY = _themeRowRect.Y + (_themeRowRect.Height - badgeSize) * 0.5f;
            var badgeRect = new RectangleF(leftPad, badgeY, badgeSize, badgeSize);

            using (GraphicsPath badgePath = CreateRoundedRect(badgeRect, 7f * s))
            using (var badgeBrush = new SolidBrush(iconBadgeBg))
            using (var badgePen = new Pen(iconBadgeBorder, Math.Max(1f, 1f * s)))
            {
                g.FillPath(badgeBrush, badgePath);
                g.DrawPath(badgePen, badgePath);
            }

            float iconSize = 20f * s;
            float iconOffsetX = badgeRect.X + (badgeSize - iconSize) * 0.5f;
            float iconOffsetY = badgeRect.Y + (badgeSize - iconSize) * 0.5f;
            GraphicsState state = g.Save();
            g.TranslateTransform(iconOffsetX, iconOffsetY);
            if (_isDarkMode)
                TrayIconGenerator.DrawMoon(g, iconSize, Color.FromArgb(245, 245, 245));
            else
                TrayIconGenerator.DrawSun(g, iconSize, Color.FromArgb(32, 32, 32));
            g.Restore(state);

            float rightPad = 16f * s;
            float trackW = 44f * s;
            float trackH = 22f * s;
            float trackX = w - rightPad - trackW;
            float trackY = _themeRowRect.Y + (_themeRowRect.Height - trackH) * 0.5f;
            var toggleRect = new RectangleF(trackX, trackY, trackW, trackH);

            DrawFluentToggleSwitch(g, toggleRect, _thumbProgress, s);

            float textLeft = badgeRect.Right + 11f * s;
            float textRight = toggleRect.Left - 10f * s;
            float textWidth = Math.Max(40f, textRight - textLeft);

            string title = "深色模式";
            string modeLabel = _isDarkMode ? "已开启" : "浅色模式";
            string scopeLabel = GetScopeShortLabel(_scope);
            string subtitle = modeLabel + " · " + scopeLabel;
            bool compact = textWidth < 110f * s;

            using (var titleFontPx = new Font("Microsoft YaHei UI", 13.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var subFontPx = new Font("Microsoft YaHei UI", 11.2f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var titleBrush = new SolidBrush(primaryText))
            using (var subBrush = new SolidBrush(secondaryText))
            using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                if (compact)
                {
                    sf.LineAlignment = StringAlignment.Center;
                    g.DrawString(title, titleFontPx, titleBrush, new RectangleF(textLeft, _themeRowRect.Y, textWidth, _themeRowRect.Height), sf);
                }
                else
                {
                    float midY = _themeRowRect.Y + _themeRowRect.Height * 0.5f;
                    g.DrawString(title, titleFontPx, titleBrush, new RectangleF(textLeft, midY - 17.5f * s, textWidth, 20f * s), sf);
                    g.DrawString(subtitle, subFontPx, subBrush, new RectangleF(textLeft, midY + 2.5f * s, textWidth, 17f * s), sf);
                }
            }

            if (!_showBrightnessRow)
                return;

            // =====================================================
            // Subtle Fluent Divider
            // =====================================================
            using (var divPen = new Pen(dividerColor, Math.Max(1f, 1f * s)))
            {
                float divY = _themeRowRect.Bottom;
                g.DrawLine(divPen, 14f * s, divY, w - 14f * s, divY);
            }

            // =====================================================
            // Row 2: Native-Style Fluent Monitor Brightness Slider
            // =====================================================
            DrawBrightnessRow(g, s, w, primaryText, secondaryText, hoverBg, pressBg, iconBadgeBorder);
        }

        private void DrawBrightnessRow(
            Graphics g,
            float s,
            int w,
            Color primaryText,
            Color secondaryText,
            Color hoverBg,
            Color pressBg,
            Color pillBorder)
        {
            float rowMidY = _brightnessRowRect.Y + _brightnessRowRect.Height * 0.5f;
            float leftPad = 16f * s;
            float iconSize = 18f * s;

            // 1. Brightness Icon (left)
            GraphicsState st = g.Save();
            g.TranslateTransform(leftPad, rowMidY - iconSize * 0.5f);
            Color iconColor = HasControllableMonitors() ? primaryText : secondaryText;
            TrayIconGenerator.DrawSun(g, iconSize, iconColor);
            g.Restore(st);

            // 2. If scanning or no hardware support
            if (!HasControllableMonitors())
            {
                if (!_hdrBadgeRect.IsEmpty)
                {
                    DrawHdrToggleButton(g, s, primaryText, secondaryText, hoverBg, pressBg, pillBorder);
                }

                if (_hoveredZone == HoverZone.BrightnessFallback || _pressedZone == HoverZone.BrightnessFallback)
                {
                    float pad = 4f * s;
                    Color fill = (_pressedZone == HoverZone.BrightnessFallback) ? pressBg : hoverBg;
                    float hlLeft = !_hdrBadgeRect.IsEmpty ? (_hdrBadgeRect.Right + 6f * s) : pad;
                    var hr = new RectangleF(
                        hlLeft,
                        _brightnessRowRect.Y + pad,
                        Math.Max(20f, _brightnessRowRect.Right - hlLeft - pad),
                        _brightnessRowRect.Height - pad * 2f);
                    using (GraphicsPath inner = CreateRoundedRect(hr, 6f * s))
                    using (var b = new SolidBrush(fill))
                    {
                        g.FillPath(b, inner);
                    }
                }

                string msg = _brightnessSnapshot.IsScanning
                    ? "正在检测显示器亮度支持..."
                    : "未检测到硬件 DDC/CI · 点击启用软件调光";

                using (var msgFont = new Font("Microsoft YaHei UI", 11.5f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var msgBrush = new SolidBrush(secondaryText))
                using (var sf = new StringFormat
                {
                    LineAlignment = StringAlignment.Center,
                    Trimming = StringTrimming.EllipsisCharacter,
                    FormatFlags = StringFormatFlags.NoWrap
                })
                {
                    float msgLeft = !_hdrBadgeRect.IsEmpty
                        ? (_hdrBadgeRect.Right + 10f * s)
                        : (leftPad + iconSize + 10f * s);
                    g.DrawString(msg, msgFont, msgBrush, new RectangleF(msgLeft, _brightnessRowRect.Y, w - msgLeft - 14f * s, _brightnessRowRect.Height), sf);
                }
                return;
            }

            // 3. Optional multi-monitor switcher pill AND interactive HDR toggle button
            if (!_monitorPillRect.IsEmpty)
            {
                Color pillBg = (_pressedZone == HoverZone.MonitorPill)
                    ? pressBg
                    : ((_hoveredZone == HoverZone.MonitorPill)
                        ? hoverBg
                        : (_isDarkMode ? Color.FromArgb(48, 48, 48) : Color.FromArgb(252, 252, 252)));

                using (GraphicsPath pPath = CreateRoundedRect(_monitorPillRect, 5f * s))
                using (var pBrush = new SolidBrush(pillBg))
                using (var pPen = new Pen(pillBorder, Math.Max(1f, 1f * s)))
                {
                    g.FillPath(pBrush, pPath);
                    g.DrawPath(pPen, pPath);
                }

                using (var pillFont = new Font("Microsoft YaHei UI", 10.2f * s, FontStyle.Regular, GraphicsUnit.Pixel))
                using (var pillBrush = new SolidBrush(primaryText))
                using (var sf = new StringFormat
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Center,
                    Trimming = StringTrimming.EllipsisCharacter,
                    FormatFlags = StringFormatFlags.NoWrap
                })
                {
                    g.DrawString(GetSelectedMonitorShortLabel(), pillFont, pillBrush, _monitorPillRect, sf);
                }
            }

            if (!_hdrBadgeRect.IsEmpty)
            {
                DrawHdrToggleButton(g, s, primaryText, secondaryText, hoverBg, pressBg, pillBorder);
            }

            // 4. Fluent Slider Track + Active Accent Fill + Win11 Ring Thumb
            float ratio = Math.Max(0f, Math.Min(1f, _displayedBrightness / 100f));
            float trackRadius = _sliderTrackRect.Height * 0.5f;

            Color inactiveTrack = _isDarkMode
                ? Color.FromArgb(105, 105, 105)
                : Color.FromArgb(152, 152, 152);

            using (GraphicsPath bgTrack = CreateRoundedRect(_sliderTrackRect, trackRadius))
            using (var bgBrush = new SolidBrush(inactiveTrack))
            {
                g.FillPath(bgBrush, bgTrack);
            }

            float activeW = _sliderTrackRect.Width * ratio;
            if (activeW > 1f)
            {
                var activeRect = new RectangleF(_sliderTrackRect.X, _sliderTrackRect.Y, activeW, _sliderTrackRect.Height);
                using (GraphicsPath activePath = CreateRoundedRect(activeRect, trackRadius))
                using (var activeBrush = new SolidBrush(_accentColor))
                {
                    g.FillPath(activeBrush, activePath);
                }
            }

            // Authentic Win11 Quick Settings circular thumb: outer white/dark ring + inner accent dot
            float thumbCenterX = _sliderTrackRect.X + activeW;
            float thumbCenterY = _sliderTrackRect.Y + _sliderTrackRect.Height * 0.5f;
            float outerD = 19.5f * s;
            float innerD = _isDraggingSlider
                ? 8.5f * s
                : ((_hoveredZone == HoverZone.SliderTrack) ? 12.0f * s : 10.2f * s);

            Color thumbOuterBg = _isDarkMode
                ? Color.FromArgb(68, 68, 68)
                : Color.FromArgb(255, 255, 255);

            Color thumbOuterBorder = _isDarkMode
                ? Color.FromArgb(92, 92, 92)
                : Color.FromArgb(204, 204, 204);

            var outerRect = new RectangleF(thumbCenterX - outerD * 0.5f, thumbCenterY - outerD * 0.5f, outerD, outerD);
            var innerRect = new RectangleF(thumbCenterX - innerD * 0.5f, thumbCenterY - innerD * 0.5f, innerD, innerD);

            // Subtle drop shadow under thumb
            var shadowRect = new RectangleF(outerRect.X, outerRect.Y + 1.0f * s, outerRect.Width, outerRect.Height);
            using (var shadowBrush = new SolidBrush(Color.FromArgb(_isDarkMode ? 55 : 28, 0, 0, 0)))
            {
                g.FillEllipse(shadowBrush, shadowRect);
            }

            using (var outerBrush = new SolidBrush(thumbOuterBg))
            using (var outerPen = new Pen(thumbOuterBorder, Math.Max(1f, 1f * s)))
            using (var innerBrush = new SolidBrush(_accentColor))
            {
                g.FillEllipse(outerBrush, outerRect);
                g.DrawEllipse(outerPen, outerRect);
                g.FillEllipse(innerBrush, innerRect);
            }

            // 5. Right Percentage Readout
            float pctRight = w - 16f * s;
            float pctW = 38f * s;
            var pctRect = new RectangleF(pctRight - pctW, _brightnessRowRect.Y, pctW, _brightnessRowRect.Height);

            using (var pctFont = new Font("Microsoft YaHei UI", 12.2f * s, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var pctBrush = new SolidBrush(primaryText))
            using (var sf = new StringFormat
            {
                Alignment = StringAlignment.Far,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            })
            {
                g.DrawString(_displayedBrightness.ToString() + "%", pctFont, pctBrush, pctRect, sf);
            }
        }

        private void DrawHdrToggleButton(
            Graphics g,
            float s,
            Color primaryText,
            Color secondaryText,
            Color hoverBg,
            Color pressBg,
            Color pillBorder)
        {
            bool hdrOn = IsActiveTargetHdrEnabled();
            bool hovered = _hoveredZone == HoverZone.HdrButton;
            bool pressed = _pressedZone == HoverZone.HdrButton;

            Color fill;
            Color border;
            Color textCol;

            if (hdrOn)
            {
                if (pressed)
                    fill = LerpColor(_accentColor, Color.Black, 0.16f);
                else if (hovered)
                    fill = LerpColor(_accentColor, Color.White, 0.12f);
                else
                    fill = _accentColor;

                border = fill;
                double lum = (0.299 * fill.R + 0.587 * fill.G + 0.114 * fill.B) / 255.0;
                textCol = lum > 0.56 ? Color.FromArgb(20, 20, 20) : Color.FromArgb(255, 255, 255);
            }
            else
            {
                if (pressed)
                    fill = pressBg;
                else if (hovered)
                    fill = hoverBg;
                else
                    fill = _isDarkMode ? Color.FromArgb(48, 48, 48) : Color.FromArgb(252, 252, 252);

                border = hovered ? (_isDarkMode ? Color.FromArgb(95, 95, 95) : Color.FromArgb(182, 182, 182)) : pillBorder;
                textCol = hovered ? primaryText : secondaryText;
            }

            using (GraphicsPath hPath = CreateRoundedRect(_hdrBadgeRect, 5f * s))
            using (var hBrush = new SolidBrush(fill))
            using (var hPen = new Pen(border, Math.Max(1f, 1f * s)))
            {
                g.FillPath(hBrush, hPath);
                g.DrawPath(hPen, hPath);
            }

            using (var hdrFont = new Font("Segoe UI", 10.2f * s, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var hdrBrush = new SolidBrush(textCol))
            using (var sf = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            })
            {
                g.DrawString("HDR", hdrFont, hdrBrush, _hdrBadgeRect, sf);
            }
        }

        private void DrawFluentToggleSwitch(Graphics g, RectangleF track, float progress, float s)
        {
            float radius = track.Height * 0.5f;

            Color offFill = _isDarkMode ? Color.FromArgb(44, 44, 44) : Color.FromArgb(248, 248, 248);
            Color onFill = _accentColor;
            Color trackFill = LerpColor(offFill, onFill, progress);

            Color offBorder = _isDarkMode ? Color.FromArgb(158, 158, 158) : Color.FromArgb(132, 132, 132);
            Color trackBorder = LerpColor(offBorder, onFill, progress);

            using (GraphicsPath trackPath = CreateRoundedRect(track, radius))
            using (var fillBrush = new SolidBrush(trackFill))
            using (var borderPen = new Pen(trackBorder, Math.Max(1.2f, 1.35f * s)))
            {
                g.FillPath(fillBrush, trackPath);
                g.DrawPath(borderPen, trackPath);
            }

            bool themeHovered = _hoveredZone == HoverZone.ThemeRow;
            float baseThumb = (themeHovered ? 13.5f : 12.2f) * s;
            float pad = (track.Height - baseThumb) * 0.5f;
            float thumbLeft = track.X + pad;
            float thumbRight = track.Right - pad - baseThumb;
            float thumbX = thumbLeft + (thumbRight - thumbLeft) * progress;
            float thumbY = track.Y + pad;

            double accentLum = (0.299 * _accentColor.R + 0.587 * _accentColor.G + 0.114 * _accentColor.B) / 255.0;
            Color onThumb = accentLum > 0.58 ? Color.FromArgb(20, 20, 20) : Color.FromArgb(255, 255, 255);
            Color offThumb = _isDarkMode ? Color.FromArgb(208, 208, 208) : Color.FromArgb(92, 92, 92);
            Color thumbColor = LerpColor(offThumb, onThumb, progress);

            using (var thumbBrush = new SolidBrush(thumbColor))
            {
                g.FillEllipse(thumbBrush, thumbX, thumbY, baseThumb, baseThumb);
            }
        }

        private static Color LerpColor(Color a, Color b, float t)
        {
            t = Math.Max(0f, Math.Min(1f, t));
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t),
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }

        private static string GetScopeShortLabel(ThemeScope scope)
        {
            switch (scope)
            {
                case ThemeScope.AppsOnly:
                    return "仅应用";
                case ThemeScope.SystemOnly:
                    return "仅系统";
                default:
                    return "系统与应用";
            }
        }

        private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
        {
            float d = radius * 2f;
            if (d > bounds.Width) d = bounds.Width;
            if (d > bounds.Height) d = bounds.Height;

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

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _animTimer.Stop();
                _animTimer.Dispose();
                _previewHideTimer.Stop();
                _previewHideTimer.Dispose();
                _zOrderGuardTimer.Stop();
                _zOrderGuardTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
