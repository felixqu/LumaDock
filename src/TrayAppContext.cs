using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace LumaDock
{
    internal sealed class TrayAppContext : ApplicationContext
    {
        private const int HotkeyIdToggle = 0x5154;
        private const uint VkD = 0x44;

        private readonly AppConfig _config;
        private readonly NotifyIcon _trayIcon;
        private readonly ContextMenuStrip _menu;
        private readonly DockBarForm _dockBar;
        private readonly QuickSettingsWatcher _watcher;
        private readonly BrightnessManager _brightness;
        private readonly MessageSinkForm _messageSink;

        private readonly ToolStripMenuItem _miToggleNow;
        private readonly ToolStripMenuItem _miToggleHdr;
        private readonly ToolStripMenuItem _miPreview;
        private readonly ToolStripMenuItem _miScopeBoth;
        private readonly ToolStripMenuItem _miScopeApps;
        private readonly ToolStripMenuItem _miScopeSystem;
        private readonly ToolStripMenuItem _miBrightnessRoot;
        private readonly ToolStripMenuItem _miDockTop;
        private readonly ToolStripMenuItem _miDockLeft;
        private readonly ToolStripMenuItem _miDockOff;
        private readonly ToolStripMenuItem _miHotkey;
        private readonly ToolStripMenuItem _miAutoStart;

        private Icon _currentTrayIcon;
        private QuickSettingsInfo _latestPanelInfo;
        private BrightnessSnapshot _latestBrightness = new BrightnessSnapshot { IsScanning = true };
        private bool _hotkeyRegistered;
        private bool _disposed;

        public TrayAppContext()
        {
            _config = AppConfig.Load();

            _messageSink = new MessageSinkForm();
            _messageSink.HotkeyPressed += () => PerformToggle();
            _messageSink.SystemThemeChanged += () => SyncAllUi(false);
            _messageSink.DisplayTopologyChanged += () => _brightness.RequestRefresh();

            _brightness = new BrightnessManager(_config.UseSoftwareBrightness);
            _brightness.SnapshotUpdated += OnBrightnessSnapshotUpdated;

            _dockBar = new DockBarForm();
            _dockBar.SetShowBrightnessRow(_config.ShowBrightnessSlider);
            _dockBar.ToggleRequested += () => PerformToggle();
            _dockBar.BrightnessChanged += OnDockBarBrightnessChanged;
            _dockBar.CycleMonitorRequested += OnCycleMonitorRequested;
            _dockBar.EnableSoftwareBrightnessRequested += OnEnableSoftwareBrightnessRequested;
            _dockBar.ToggleHdrRequested += OnToggleHdrRequested;

            // Build context menu
            _menu = new ContextMenuStrip();
            _menu.ShowImageMargin = true;
            _menu.ShowCheckMargin = false;
            _menu.Font = new Font("Microsoft YaHei UI", 9f);

            _miToggleNow = new ToolStripMenuItem("切换浅色 / 深色模式");
            _miToggleNow.Font = new Font(_menu.Font, FontStyle.Bold);
            _miToggleNow.Click += (s, e) => PerformToggle();

            _miToggleHdr = new ToolStripMenuItem("开启 HDR");
            _miToggleHdr.Visible = false;
            _miToggleHdr.Click += (s, e) => _brightness.ToggleHdrAsync(_config.SelectedMonitorId);

            _miPreview = new ToolStripMenuItem("预览悬浮控制条");
            _miPreview.Click += (s, e) =>
            {
                _brightness.RequestQuickSyncIfStale(5);
                _dockBar.SyncThemeState(ThemeManager.GetThemeState(), _config.Scope, false);
                _dockBar.SyncBrightnessState(_latestBrightness, _config.SelectedMonitorId);
                _dockBar.ShowPreview();
            };

            // Scope submenu
            var miScope = new ToolStripMenuItem("主题切换范围");
            _miScopeBoth = new ToolStripMenuItem("系统与应用（默认）");
            _miScopeBoth.Click += (s, e) => SetScope(ThemeScope.Both);
            _miScopeApps = new ToolStripMenuItem("仅应用主题");
            _miScopeApps.Click += (s, e) => SetScope(ThemeScope.AppsOnly);
            _miScopeSystem = new ToolStripMenuItem("仅系统主题（任务栏/开始菜单）");
            _miScopeSystem.Click += (s, e) => SetScope(ThemeScope.SystemOnly);
            miScope.DropDownItems.AddRange(new ToolStripItem[] { _miScopeBoth, _miScopeApps, _miScopeSystem });

            // Brightness submenu (rebuilt dynamically on Opening so live monitors appear)
            _miBrightnessRoot = new ToolStripMenuItem("显示器亮度");

            // Dock position submenu
            var miDock = new ToolStripMenuItem("快速设置面板吸附");
            _miDockTop = new ToolStripMenuItem("吸附在面板上方（推荐）");
            _miDockTop.Click += (s, e) => SetDockMode(DockPositionMode.Top);
            _miDockLeft = new ToolStripMenuItem("吸附在面板左侧");
            _miDockLeft.Click += (s, e) => SetDockMode(DockPositionMode.Left);
            _miDockOff = new ToolStripMenuItem("关闭吸附（仅使用托盘图标）");
            _miDockOff.Click += (s, e) => SetDockMode(DockPositionMode.Disabled);
            miDock.DropDownItems.AddRange(new ToolStripItem[] { _miDockTop, _miDockLeft, _miDockOff });

            _miHotkey = new ToolStripMenuItem("全局快捷键 (Win + Shift + D)");
            _miHotkey.Click += (s, e) => ToggleHotkeyOption();

            _miAutoStart = new ToolStripMenuItem("开机自动启动");
            _miAutoStart.Click += (s, e) => ToggleAutoStartOption();

            var miVersion = new ToolStripMenuItem("LumaDock v" + Program.AppVersion)
            {
                Enabled = false
            };

            var miExit = new ToolStripMenuItem("退出");
            miExit.Click += (s, e) => ExitThread();

            _menu.Items.AddRange(new ToolStripItem[]
            {
                _miToggleNow,
                _miToggleHdr,
                _miPreview,
                new ToolStripSeparator(),
                miScope,
                _miBrightnessRoot,
                miDock,
                _miHotkey,
                _miAutoStart,
                new ToolStripSeparator(),
                miVersion,
                miExit
            });

            _menu.Opening += (s, e) => UpdateMenuItemsState();

            _trayIcon = new NotifyIcon
            {
                ContextMenuStrip = _menu,
                Visible = true
            };
            _trayIcon.MouseClick += OnTrayMouseClick;

            ApplyHotkeyRegistration();
            SyncAllUi(false);

            _watcher = new QuickSettingsWatcher();
            _watcher.StateChanged += OnQuickSettingsStateChanged;
            _watcher.RefreshState();
        }

        private void OnBrightnessSnapshotUpdated(BrightnessSnapshot snapshot)
        {
            if (_disposed || !_messageSink.IsHandleCreated)
                return;

            try
            {
                _messageSink.BeginInvoke((Action)(() =>
                {
                    if (_disposed) return;
                    _latestBrightness = snapshot;

                    // Reset selected monitor if that display was unplugged
                    if (!string.IsNullOrEmpty(_config.SelectedMonitorId) && snapshot.Monitors != null)
                    {
                        bool exists = false;
                        for (int i = 0; i < snapshot.Monitors.Length; i++)
                        {
                            if (string.Equals(snapshot.Monitors[i].Id, _config.SelectedMonitorId, StringComparison.OrdinalIgnoreCase))
                            {
                                exists = true;
                                break;
                            }
                        }
                        if (!exists)
                        {
                            _config.SelectedMonitorId = string.Empty;
                            _config.Save();
                        }
                    }

                    _dockBar.SyncBrightnessState(_latestBrightness, _config.SelectedMonitorId);
                }));
            }
            catch { }
        }

        private void OnDockBarBrightnessChanged(string monitorId, int percent)
        {
            _brightness.SetBrightnessAsync(monitorId, percent);
        }

        private void OnCycleMonitorRequested()
        {
            if (_latestBrightness == null || _latestBrightness.Monitors == null || _latestBrightness.Monitors.Length <= 1)
                return;

            var list = _latestBrightness.Monitors;
            if (string.IsNullOrEmpty(_config.SelectedMonitorId))
            {
                _config.SelectedMonitorId = list[0].Id;
            }
            else
            {
                int idx = -1;
                for (int i = 0; i < list.Length; i++)
                {
                    if (string.Equals(list[i].Id, _config.SelectedMonitorId, StringComparison.OrdinalIgnoreCase))
                    {
                        idx = i;
                        break;
                    }
                }

                if (idx < 0 || idx >= list.Length - 1)
                    _config.SelectedMonitorId = string.Empty; // Back to All Monitors
                else
                    _config.SelectedMonitorId = list[idx + 1].Id;
            }

            _config.Save();
            _dockBar.SyncBrightnessState(_latestBrightness, _config.SelectedMonitorId);
        }

        private void OnEnableSoftwareBrightnessRequested()
        {
            SetUseSoftwareBrightness(true);
        }

        private void OnToggleHdrRequested(string monitorId)
        {
            _brightness.ToggleHdrAsync(monitorId);
        }

        private void SetShowBrightnessSlider(bool show)
        {
            _config.ShowBrightnessSlider = show;
            _config.Save();
            _dockBar.SetShowBrightnessRow(show);

            if (_latestPanelInfo.IsOpen && _config.DockMode != DockPositionMode.Disabled)
            {
                _dockBar.ShowDockedTo(_latestPanelInfo, _config.DockMode);
            }
        }

        private void SetUseSoftwareBrightness(bool useSoftware)
        {
            _config.UseSoftwareBrightness = useSoftware;
            _config.SelectedMonitorId = string.Empty;
            _config.Save();
            _brightness.SetUseSoftwareFallback(useSoftware);
        }

        private void SetSelectedMonitor(string monitorId)
        {
            _config.SelectedMonitorId = monitorId ?? string.Empty;
            _config.Save();
            _dockBar.SyncBrightnessState(_latestBrightness, _config.SelectedMonitorId);
        }

        private void OnTrayMouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                PerformToggle();
            }
            else if (e.Button == MouseButtons.Middle)
            {
                _brightness.RequestQuickSyncIfStale(5);
                _dockBar.SyncThemeState(ThemeManager.GetThemeState(), _config.Scope, false);
                _dockBar.SyncBrightnessState(_latestBrightness, _config.SelectedMonitorId);
                _dockBar.ShowPreview();
            }
        }

        private void OnQuickSettingsStateChanged(QuickSettingsInfo info)
        {
            _latestPanelInfo = info;
            if (info.IsOpen && _config.DockMode != DockPositionMode.Disabled)
            {
                if (_config.ShowBrightnessSlider)
                {
                    _brightness.RequestQuickSyncIfStale(5);
                }
                _dockBar.SyncThemeState(ThemeManager.GetThemeState(), _config.Scope, false);
                _dockBar.SyncBrightnessState(_latestBrightness, _config.SelectedMonitorId);
                _dockBar.ShowDockedTo(info, _config.DockMode);
            }
            else
            {
                _dockBar.HideBar();
            }
        }

        private void PerformToggle()
        {
            ThemeManager.ToggleTheme(_config.Scope);
            SyncAllUi(true);
        }

        private void SetScope(ThemeScope scope)
        {
            _config.Scope = scope;
            _config.Save();
            SyncAllUi(false);
        }

        private void SetDockMode(DockPositionMode mode)
        {
            _config.DockMode = mode;
            _config.Save();

            if (mode == DockPositionMode.Disabled)
            {
                _dockBar.HideBar();
            }
            else if (_latestPanelInfo.IsOpen)
            {
                _dockBar.ShowDockedTo(_latestPanelInfo, mode);
            }
        }

        private void ToggleHotkeyOption()
        {
            _config.HotkeyEnabled = !_config.HotkeyEnabled;
            _config.Save();
            ApplyHotkeyRegistration();
        }

        private void ToggleAutoStartOption()
        {
            bool next = !ThemeManager.IsAutoStartEnabled();
            ThemeManager.SetAutoStart(next, Application.ExecutablePath);
        }

        private void ApplyHotkeyRegistration()
        {
            if (_hotkeyRegistered)
            {
                NativeMethods.UnregisterHotKey(_messageSink.Handle, HotkeyIdToggle);
                _hotkeyRegistered = false;
            }

            if (_config.HotkeyEnabled)
            {
                _hotkeyRegistered = NativeMethods.RegisterHotKey(
                    _messageSink.Handle,
                    HotkeyIdToggle,
                    NativeMethods.MOD_WIN | NativeMethods.MOD_SHIFT | NativeMethods.MOD_NOREPEAT,
                    VkD);
            }
        }

        private void SyncAllUi(bool animateDockBar)
        {
            ThemeState state = ThemeManager.GetThemeState();
            bool isDark = state.IsDarkForScope(_config.Scope);

            Icon nextIcon = TrayIconGenerator.CreateThemeIcon(isDark, state.SystemUsesLightTheme);
            _trayIcon.Icon = nextIcon;
            if (_currentTrayIcon != null)
            {
                _currentTrayIcon.Dispose();
            }
            _currentTrayIcon = nextIcon;

            _trayIcon.Text = isDark
                ? ("LumaDock v" + Program.AppVersion + " · 深色（左键切换）")
                : ("LumaDock v" + Program.AppVersion + " · 浅色（左键切换）");

            bool menuDark = !state.SystemUsesLightTheme;
            _menu.Renderer = new FluentMenuRenderer(menuDark);
            ApplyMenuColors(_menu, menuDark);

            _dockBar.SyncThemeState(state, _config.Scope, animateDockBar);
        }

        private void UpdateMenuItemsState()
        {
            ThemeState state = ThemeManager.GetThemeState();
            bool isDark = state.IsDarkForScope(_config.Scope);

            _miToggleNow.Text = isDark ? "切换到浅色模式" : "切换到深色模式";

            bool hdrSupported = _latestBrightness != null && _latestBrightness.AnyHdrSupported;
            bool hdrEnabled = _latestBrightness != null && _latestBrightness.AnyHdrEnabled;
            _miToggleHdr.Visible = hdrSupported;
            _miToggleHdr.Text = hdrEnabled ? "关闭 HDR" : "开启 HDR";

            _miScopeBoth.Checked = _config.Scope == ThemeScope.Both;
            _miScopeApps.Checked = _config.Scope == ThemeScope.AppsOnly;
            _miScopeSystem.Checked = _config.Scope == ThemeScope.SystemOnly;

            _miDockTop.Checked = _config.DockMode == DockPositionMode.Top;
            _miDockLeft.Checked = _config.DockMode == DockPositionMode.Left;
            _miDockOff.Checked = _config.DockMode == DockPositionMode.Disabled;

            _miHotkey.Checked = _config.HotkeyEnabled && _hotkeyRegistered;
            _miHotkey.Text = (_config.HotkeyEnabled && !_hotkeyRegistered)
                ? "全局快捷键 (Win + Shift + D 已被占用)"
                : "全局快捷键 (Win + Shift + D)";

            _miAutoStart.Checked = ThemeManager.IsAutoStartEnabled();

            RebuildBrightnessSubmenu(!state.SystemUsesLightTheme);
        }

        private void RebuildBrightnessSubmenu(bool menuDark)
        {
            _miBrightnessRoot.DropDownItems.Clear();

            var miShowSlider = new ToolStripMenuItem("在悬浮条中显示亮度滑块")
            {
                Checked = _config.ShowBrightnessSlider
            };
            miShowSlider.Click += (s, e) => SetShowBrightnessSlider(!_config.ShowBrightnessSlider);
            _miBrightnessRoot.DropDownItems.Add(miShowSlider);

            _miBrightnessRoot.DropDownItems.Add(new ToolStripSeparator());

            var monitors = _latestBrightness != null ? _latestBrightness.Monitors : null;
            if (monitors != null && monitors.Length > 0)
            {
                if (monitors.Length > 1)
                {
                    var miAll = new ToolStripMenuItem("全部显示器（联动）")
                    {
                        Checked = string.IsNullOrEmpty(_config.SelectedMonitorId)
                    };
                    miAll.Click += (s, e) => SetSelectedMonitor(string.Empty);
                    _miBrightnessRoot.DropDownItems.Add(miAll);
                }

                for (int i = 0; i < monitors.Length; i++)
                {
                    DisplayTargetInfo mon = monitors[i];
                    string methodTag;
                    switch (mon.Method)
                    {
                        case BrightnessControlMethod.Wmi:
                            methodTag = "WMI";
                            break;
                        case BrightnessControlMethod.HdrSdrWhiteLevel:
                            methodTag = "HDR · SDR亮度";
                            break;
                        case BrightnessControlMethod.DdcCi:
                            methodTag = "DDC/CI";
                            break;
                        default:
                            methodTag = "软件";
                            break;
                    }

                    var miMon = new ToolStripMenuItem(string.Format("{0} ({1} · {2}%)", mon.DisplayName, methodTag, mon.BrightnessPercent))
                    {
                        Checked = monitors.Length == 1 || string.Equals(_config.SelectedMonitorId, mon.Id, StringComparison.OrdinalIgnoreCase)
                    };
                    string capturedId = mon.Id;
                    miMon.Click += (s, e) => SetSelectedMonitor(monitors.Length == 1 ? string.Empty : capturedId);
                    _miBrightnessRoot.DropDownItems.Add(miMon);
                }

                _miBrightnessRoot.DropDownItems.Add(new ToolStripSeparator());
            }

            var miHwMode = new ToolStripMenuItem("自动硬件/HDR 调光（DDC/CI · WMI · HDR）")
            {
                Checked = !_config.UseSoftwareBrightness
            };
            miHwMode.Click += (s, e) => SetUseSoftwareBrightness(false);

            var miSwMode = new ToolStripMenuItem("软件调光模式（Gamma 回退）")
            {
                Checked = _config.UseSoftwareBrightness
            };
            miSwMode.Click += (s, e) => SetUseSoftwareBrightness(true);

            var miRefresh = new ToolStripMenuItem("刷新显示器列表");
            miRefresh.Click += (s, e) => _brightness.RequestRefresh();

            _miBrightnessRoot.DropDownItems.Add(miHwMode);
            _miBrightnessRoot.DropDownItems.Add(miSwMode);
            _miBrightnessRoot.DropDownItems.Add(new ToolStripSeparator());
            _miBrightnessRoot.DropDownItems.Add(miRefresh);

            _miBrightnessRoot.DropDown.Renderer = _menu.Renderer;
            ApplyMenuColors(_miBrightnessRoot.DropDown, menuDark);
        }

        private static void ApplyMenuColors(ToolStrip menu, bool dark)
        {
            Color bg = dark ? Color.FromArgb(40, 40, 40) : Color.FromArgb(249, 249, 249);
            Color fg = dark ? Color.FromArgb(244, 244, 244) : Color.FromArgb(26, 26, 26);

            menu.BackColor = bg;
            menu.ForeColor = fg;

            foreach (ToolStripItem item in menu.Items)
            {
                item.ForeColor = fg;
                var dd = item as ToolStripMenuItem;
                if (dd != null && dd.HasDropDownItems)
                {
                    dd.DropDown.Renderer = menu.Renderer;
                    ApplyMenuColors(dd.DropDown, dark);
                }
            }
        }

        protected override void ExitThreadCore()
        {
            Cleanup();
            base.ExitThreadCore();
        }

        private void Cleanup()
        {
            if (_disposed) return;
            _disposed = true;

            if (_hotkeyRegistered)
            {
                NativeMethods.UnregisterHotKey(_messageSink.Handle, HotkeyIdToggle);
                _hotkeyRegistered = false;
            }

            _watcher.Dispose();
            _brightness.Dispose();
            _dockBar.Dispose();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            if (_currentTrayIcon != null) _currentTrayIcon.Dispose();
            _menu.Dispose();
            _messageSink.Dispose();
        }

        private sealed class MessageSinkForm : Form
        {
            public event Action HotkeyPressed;
            public event Action SystemThemeChanged;
            public event Action DisplayTopologyChanged;

            public MessageSinkForm()
            {
                ShowInTaskbar = false;
                WindowState = FormWindowState.Minimized;
                FormBorderStyle = FormBorderStyle.None;
                Size = new Size(0, 0);
                CreateHandle();
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == NativeMethods.WM_HOTKEY && m.WParam.ToInt32() == HotkeyIdToggle)
                {
                    var handler = HotkeyPressed;
                    if (handler != null) handler();
                    return;
                }

                if (m.Msg == NativeMethods.WM_SETTINGCHANGE)
                {
                    string area = m.LParam != IntPtr.Zero ? Marshal.PtrToStringUni(m.LParam) : null;
                    if (string.IsNullOrEmpty(area) ||
                        area.Equals("ImmersiveColorSet", StringComparison.OrdinalIgnoreCase) ||
                        area.Equals("WindowsThemeElement", StringComparison.OrdinalIgnoreCase))
                    {
                        var handler = SystemThemeChanged;
                        if (handler != null) handler();
                    }
                }
                else if (m.Msg == NativeMethods.WM_DISPLAYCHANGE)
                {
                    var handler = DisplayTopologyChanged;
                    if (handler != null) handler();
                }
                else if (m.Msg == NativeMethods.WM_POWERBROADCAST)
                {
                    int wp = m.WParam.ToInt32();
                    if (wp == NativeMethods.PBT_APMRESUMEAUTOMATIC || wp == NativeMethods.PBT_APMRESUMESUSPEND)
                    {
                        var handler = DisplayTopologyChanged;
                        if (handler != null) handler();
                    }
                }

                base.WndProc(ref m);
            }
        }

        private sealed class FluentMenuRenderer : ToolStripProfessionalRenderer
        {
            private readonly bool _dark;

            public FluentMenuRenderer(bool dark)
                : base(new FluentMenuColorTable(dark))
            {
                _dark = dark;
                RoundedEdges = true;
            }

            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
            {
                if (e.Item.Selected)
                {
                    Color hover = _dark ? Color.FromArgb(62, 62, 62) : Color.FromArgb(232, 232, 232);
                    Rectangle rect = new Rectangle(4, 1, e.Item.Width - 8, e.Item.Height - 2);
                    e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var brush = new SolidBrush(hover))
                    using (var path = CreateRoundedRect(rect, 4))
                    {
                        e.Graphics.FillPath(brush, path);
                    }
                }
            }

            protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color checkColor = _dark ? Color.FromArgb(245, 245, 245) : Color.FromArgb(28, 28, 28);
                Rectangle r = e.ImageRectangle;
                using (var pen = new Pen(checkColor, 1.8f))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    pen.LineJoin = LineJoin.Round;
                    e.Graphics.DrawLines(pen, new[]
                    {
                        new PointF(r.Left + r.Width * 0.22f, r.Top + r.Height * 0.52f),
                        new PointF(r.Left + r.Width * 0.42f, r.Top + r.Height * 0.72f),
                        new PointF(r.Left + r.Width * 0.78f, r.Top + r.Height * 0.30f)
                    });
                }
            }

            private static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
            {
                int d = radius * 2;
                var path = new GraphicsPath();
                path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
                path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
                path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
                path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                return path;
            }
        }

        private sealed class FluentMenuColorTable : ProfessionalColorTable
        {
            private readonly bool _dark;

            public FluentMenuColorTable(bool dark) { _dark = dark; }

            public override Color ToolStripDropDownBackground
            {
                get { return _dark ? Color.FromArgb(40, 40, 40) : Color.FromArgb(249, 249, 249); }
            }

            public override Color MenuBorder
            {
                get { return _dark ? Color.FromArgb(68, 68, 68) : Color.FromArgb(212, 212, 212); }
            }

            public override Color ImageMarginGradientBegin { get { return ToolStripDropDownBackground; } }
            public override Color ImageMarginGradientMiddle { get { return ToolStripDropDownBackground; } }
            public override Color ImageMarginGradientEnd { get { return ToolStripDropDownBackground; } }

            public override Color SeparatorDark
            {
                get { return _dark ? Color.FromArgb(64, 64, 64) : Color.FromArgb(224, 224, 224); }
            }

            public override Color SeparatorLight
            {
                get { return ToolStripDropDownBackground; }
            }
        }
    }
}
