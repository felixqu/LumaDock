using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Forms;

namespace LumaDock
{
    internal struct QuickSettingsInfo
    {
        public bool IsOpen;
        public IntPtr Handle;
        public NativeMethods.RECT Bounds;
        public NativeMethods.RECT WorkArea;
        public uint Dpi;
        public bool IsFullHeightSidePanel;
        public string DebugSummary;
    }

    internal sealed class QuickSettingsWatcher : IDisposable
    {
        private readonly NativeMethods.WinEventDelegate _winEventCallback;
        private IntPtr _hookForeground = IntPtr.Zero;
        private IntPtr _hookShowHide = IntPtr.Zero;
        private IntPtr _hookCloak = IntPtr.Zero;
        private readonly Timer _pollTimer;
        private readonly uint _ownPid;

        private IntPtr _cachedPanelHwnd = IntPtr.Zero;
        private QuickSettingsInfo _lastInfo;

        // Cached UIA visible card rect to avoid querying UIA on every 45ms poll tick
        private IntPtr _lastUiaHwnd = IntPtr.Zero;
        private IntPtr _firstSeenHwnd = IntPtr.Zero;
        private long _lastUiaTick;
        private long _panelFirstSeenTick;
        private bool _waitingForUia;
        private bool _hasLastUiaRect;
        private NativeMethods.RECT _lastUiaRect;
        private string _lastDebugSummary = string.Empty;

        private bool _disposed;

        public event Action<QuickSettingsInfo> StateChanged;

        public QuickSettingsWatcher()
        {
            _ownPid = (uint)Process.GetCurrentProcess().Id;
            _winEventCallback = OnWinEvent;

            _hookForeground = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                NativeMethods.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _winEventCallback,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);

            _hookShowHide = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_SHOW,
                NativeMethods.EVENT_OBJECT_HIDE,
                IntPtr.Zero,
                _winEventCallback,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);

            _hookCloak = NativeMethods.SetWinEventHook(
                NativeMethods.EVENT_OBJECT_CLOAKED,
                NativeMethods.EVENT_OBJECT_UNCLOAKED,
                IntPtr.Zero,
                _winEventCallback,
                0,
                0,
                NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);

            _pollTimer = new Timer();
            _pollTimer.Interval = 250;
            _pollTimer.Tick += (s, e) => RefreshState();
            _pollTimer.Start();
        }

        private void OnWinEvent(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            if (_disposed) return;

            if (eventType != NativeMethods.EVENT_SYSTEM_FOREGROUND && idObject != 0)
                return;

            RefreshState();
        }

        public void RefreshState()
        {
            if (_disposed) return;

            _waitingForUia = false;
            QuickSettingsInfo info = DetectQuickSettings();

            if (!info.IsOpen && !_waitingForUia)
            {
                _hasLastUiaRect = false;
                _lastUiaHwnd = IntPtr.Zero;
                _firstSeenHwnd = IntPtr.Zero;
                _panelFirstSeenTick = 0;
            }

            int desiredInterval = (info.IsOpen || _waitingForUia) ? 45 : 250;
            if (_pollTimer.Interval != desiredInterval)
                _pollTimer.Interval = desiredInterval;

            bool changed =
                info.IsOpen != _lastInfo.IsOpen ||
                (info.IsOpen && (
                    info.Handle != _lastInfo.Handle ||
                    info.Bounds.Left != _lastInfo.Bounds.Left ||
                    info.Bounds.Top != _lastInfo.Bounds.Top ||
                    info.Bounds.Right != _lastInfo.Bounds.Right ||
                    info.Bounds.Bottom != _lastInfo.Bounds.Bottom ||
                    info.Dpi != _lastInfo.Dpi ||
                    info.IsFullHeightSidePanel != _lastInfo.IsFullHeightSidePanel));

            if (changed)
            {
                _lastInfo = info;
                var handler = StateChanged;
                if (handler != null)
                    handler(info);
            }
        }

        private QuickSettingsInfo DetectQuickSettings()
        {
            IntPtr fg = NativeMethods.GetForegroundWindow();

            // 1. Fast path: check foreground window first
            if (fg != IntPtr.Zero && IsQuickSettingsWindow(fg))
            {
                _cachedPanelHwnd = fg;
                QuickSettingsInfo info;
                if (TryBuildVisibleInfo(fg, fg, out info))
                    return info;
            }

            // 2. Check cached HWND (important when user hovers/clicks our NOACTIVATE bar or a child popup inside Quick Settings)
            if (_cachedPanelHwnd != IntPtr.Zero && NativeMethods.IsWindow(_cachedPanelHwnd))
            {
                QuickSettingsInfo info;
                if (TryBuildVisibleInfo(_cachedPanelHwnd, fg, out info))
                    return info;
            }

            // 3. Fast Win11 lookup by ControlCenterWindow class
            IntPtr cc = NativeMethods.FindWindow("ControlCenterWindow", null);
            if (cc != IntPtr.Zero)
            {
                _cachedPanelHwnd = cc;
                QuickSettingsInfo info;
                if (TryBuildVisibleInfo(cc, fg, out info))
                    return info;
            }

            return new QuickSettingsInfo { IsOpen = false };
        }

        private bool TryBuildVisibleInfo(IntPtr hwnd, IntPtr fg, out QuickSettingsInfo info)
        {
            info = new QuickSettingsInfo { IsOpen = false };

            if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsWindowCloaked(hwnd))
                return false;

            uint panelPid;
            NativeMethods.GetWindowThreadProcessId(hwnd, out panelPid);

            if (fg != IntPtr.Zero && fg != hwnd)
            {
                uint fgPid;
                NativeMethods.GetWindowThreadProcessId(fg, out fgPid);
                if (fgPid != panelPid && fgPid != _ownPid)
                    return false;
            }

            NativeMethods.RECT rawRect;
            if (!NativeMethods.TryGetVisibleWindowRect(hwnd, out rawRect))
                return false;

            if (rawRect.Width < 200 || rawRect.Height < 140)
                return false;

            IntPtr mon = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf(typeof(NativeMethods.MONITORINFO)) };
            if (!NativeMethods.GetMonitorInfo(mon, ref mi))
                return false;

            bool onScreen =
                rawRect.Right > mi.rcMonitor.Left + 40 &&
                rawRect.Left < mi.rcMonitor.Right - 40 &&
                rawRect.Bottom > mi.rcMonitor.Top + 40 &&
                rawRect.Top < mi.rcMonitor.Bottom - 40;

            if (!onScreen)
                return false;

            uint dpi = NativeMethods.GetMonitorDpi(hwnd);
            float scale = Math.Max(1.0f, dpi / 96.0f);

            // Refine visible card bounds via UIA whenever the container looks tall/oversized
            // OR when rawRect.Top is too close to the top of the work area to fit our bar above it.
            NativeMethods.RECT cardRect = rawRect;
            bool looksLikeOversizedContainer =
                rawRect.Height > (int)(mi.rcWork.Height * 0.55) ||
                rawRect.Width > (int)(520 * scale) ||
                rawRect.Top <= mi.rcWork.Top + (int)(130 * scale);

            if (looksLikeOversizedContainer)
            {
                long now = Environment.TickCount;
                if (_panelFirstSeenTick == 0 || _firstSeenHwnd != hwnd)
                {
                    _firstSeenHwnd = hwnd;
                    _panelFirstSeenTick = now;
                }

                long elapsed = unchecked((uint)(now - _lastUiaTick));
                // Track rapidly (45ms) during the first 600ms so Win11 slide-up & media card animations settle cleanly
                long openDuration = unchecked((uint)(now - _panelFirstSeenTick));
                int uiaCooldownMs = (openDuration < 600) ? 45 : 140;
                bool needUiaQuery = !_hasLastUiaRect || _lastUiaHwnd != hwnd || elapsed >= uiaCooldownMs;

                if (needUiaQuery)
                {
                    NativeMethods.RECT refined;
                    string diag;
                    if (TryRefineVisibleCardRectViaUia(hwnd, panelPid, rawRect, mi.rcWork, scale, out refined, out diag))
                    {
                        // During the very first 180ms, ignore half-slid-in frames (< 280dp tall) to prevent popping behind the card
                        if (!_hasLastUiaRect && openDuration < 180 && refined.Height < (int)(280 * scale))
                        {
                            _waitingForUia = true;
                            return false;
                        }

                        _lastUiaHwnd = hwnd;
                        _lastUiaTick = now;
                        _lastUiaRect = refined;
                        _hasLastUiaRect = true;
                        _lastDebugSummary = diag;
                        cardRect = refined;
                    }
                    else
                    {
                        _lastDebugSummary = diag;
                        if (_hasLastUiaRect && _lastUiaHwnd == hwnd)
                        {
                            cardRect = _lastUiaRect;
                        }
                        else if (openDuration < 250)
                        {
                            _waitingForUia = true;
                            return false;
                        }
                    }
                }
                else
                {
                    cardRect = _lastUiaRect;
                }
            }
            else
            {
                _lastDebugSummary = string.Format(
                    "DirectRect raw=({0},{1},{2},{3}) work=({4},{5},{6},{7}) dpi={8}",
                    rawRect.Left, rawRect.Top, rawRect.Right, rawRect.Bottom,
                    mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom, dpi);
            }

            bool isFullHeight =
                cardRect.Top <= mi.rcWork.Top + (int)(48 * scale) &&
                cardRect.Bottom >= mi.rcWork.Bottom - (int)(48 * scale);

            info = new QuickSettingsInfo
            {
                IsOpen = true,
                Handle = hwnd,
                Bounds = cardRect,
                WorkArea = mi.rcWork,
                Dpi = dpi,
                IsFullHeightSidePanel = isFullHeight,
                DebugSummary = _lastDebugSummary
            };
            return true;
        }

        private static bool TryRefineVisibleCardRectViaUia(
            IntPtr hwnd,
            uint panelPid,
            NativeMethods.RECT rawRect,
            NativeMethods.RECT workArea,
            float scale,
            out NativeMethods.RECT refined,
            out string diag)
        {
            refined = rawRect;
            var sb = new StringBuilder();
            var clsSb = new StringBuilder(128);
            NativeMethods.GetClassName(hwnd, clsSb, clsSb.Capacity);

            sb.AppendFormat(
                "hwnd=0x{0:X} cls={1} pid={2} dpiScale={3:F2}\r\nraw=({4},{5},{6},{7}) [{8}x{9}]\r\nwork=({10},{11},{12},{13})\r\n",
                hwnd.ToInt64(), clsSb, panelPid, scale,
                rawRect.Left, rawRect.Top, rawRect.Right, rawRect.Bottom, rawRect.Width, rawRect.Height,
                workArea.Left, workArea.Top, workArea.Right, workArea.Bottom);

            try
            {
                // Collect root HWNDs: outer window + all child HWNDs (e.g. DesktopWindowContentBridge XAML Island)
                var roots = new List<AutomationElement>();
                var childHwnds = new List<IntPtr>();
                NativeMethods.EnumChildWindows(hwnd, (ch, lp) =>
                {
                    childHwnds.Add(ch);
                    return true;
                }, IntPtr.Zero);

                sb.AppendFormat("childHwnds={0}", childHwnds.Count);
                for (int i = 0; i < childHwnds.Count && i < 6; i++)
                {
                    var cCls = new StringBuilder(64);
                    NativeMethods.GetClassName(childHwnds[i], cCls, cCls.Capacity);
                    NativeMethods.RECT cr;
                    NativeMethods.GetWindowRect(childHwnds[i], out cr);
                    sb.AppendFormat(" [{0}:({1},{2},{3},{4})]", cCls, cr.Left, cr.Top, cr.Right, cr.Bottom);

                    try
                    {
                        AutomationElement chEl = AutomationElement.FromHandle(childHwnds[i]);
                        if (chEl != null) roots.Add(chEl);
                    }
                    catch { }
                }
                sb.AppendLine();

                try
                {
                    AutomationElement mainEl = AutomationElement.FromHandle(hwnd);
                    if (mainEl != null) roots.Add(mainEl);
                }
                catch { }

                // Also anchor via FocusedElement -> climb to highest node inside panelPid (crosses XAML Island cleanly!)
                try
                {
                    AutomationElement focused = AutomationElement.FocusedElement;
                    if (focused != null && focused.Current.ProcessId == (int)panelPid)
                    {
                        AutomationElement top = focused;
                        for (int hop = 0; hop < 18; hop++)
                        {
                            AutomationElement parent = TreeWalker.ControlViewWalker.GetParent(top);
                            if (parent == null || parent == AutomationElement.RootElement)
                                break;
                            int ppid = 0;
                            try { ppid = parent.Current.ProcessId; } catch { break; }
                            if (ppid != (int)panelPid)
                                break;
                            top = parent;
                        }
                        roots.Insert(0, top);
                        sb.AppendLine("focusedAnchor=OK");
                    }
                }
                catch { }

                var leafControls = new List<Rect>();
                var candidateContainers = new List<Rect>();
                int visited = 0;
                int rawH = rawRect.Height;

                // Walk using ControlViewWalker first, then RawViewWalker if few nodes were found
                WalkUiaRoots(roots, TreeWalker.ControlViewWalker, rawRect, workArea, scale, rawH, leafControls, candidateContainers, ref visited);
                if (leafControls.Count < 3)
                {
                    WalkUiaRoots(roots, TreeWalker.RawViewWalker, rawRect, workArea, scale, rawH, leafControls, candidateContainers, ref visited);
                }

                sb.AppendFormat("uiaVisited={0} leafCount={1} containerCount={2}\r\n", visited, leafControls.Count, candidateContainers.Count);

                if (leafControls.Count == 0)
                {
                    diag = sb.ToString();
                    return false;
                }

                // Bottom-up spatial clustering: start from lowest controls near the bottom edge
                // and merge upward while vertical gaps are reasonable (< 240dp), bridging Quick Settings
                // + Media Controls card (e.g. QQ Music SMTC card) while rejecting phantom nodes at Y=0.
                leafControls.Sort((a, b) => b.Bottom.CompareTo(a.Bottom));

                double clusterL = leafControls[0].Left;
                double clusterT = leafControls[0].Top;
                double clusterR = leafControls[0].Right;
                double clusterB = leafControls[0].Bottom;
                int clusteredCount = 1;
                double maxGapY = 240.0 * scale;

                for (int i = 1; i < leafControls.Count; i++)
                {
                    Rect r = leafControls[i];
                    if (r.Bottom >= clusterT - maxGapY)
                    {
                        if (r.Left < clusterL) clusterL = r.Left;
                        if (r.Top < clusterT) clusterT = r.Top;
                        if (r.Right > clusterR) clusterR = r.Right;
                        if (r.Bottom > clusterB) clusterB = r.Bottom;
                        clusteredCount++;
                    }
                }

                sb.AppendFormat(
                    "cluster({0}/{1})=({2:F0},{3:F0},{4:F0},{5:F0})\r\n",
                    clusteredCount, leafControls.Count, clusterL, clusterT, clusterR, clusterB);

                // Look for tightest enclosing XAML container around the visible control cluster
                Rect bestContainer = Rect.Empty;
                double bestArea = double.MaxValue;
                double tol = 6.0 * scale;
                double clusterH = clusterB - clusterT;

                for (int i = 0; i < candidateContainers.Count; i++)
                {
                    Rect c = candidateContainers[i];
                    if (c.Left <= clusterL + tol &&
                        c.Top <= clusterT + tol &&
                        c.Right >= clusterR - tol &&
                        c.Bottom >= clusterB - tol &&
                        c.Height <= clusterH + 110 * scale)
                    {
                        double area = c.Width * c.Height;
                        if (area < bestArea)
                        {
                            bestArea = area;
                            bestContainer = c;
                        }
                    }
                }

                int cardL, cardT, cardR, cardB;
                if (!bestContainer.IsEmpty)
                {
                    cardL = (int)Math.Round(bestContainer.Left);
                    cardT = (int)Math.Round(bestContainer.Top);
                    cardR = (int)Math.Round(bestContainer.Right);
                    cardB = (int)Math.Round(bestContainer.Bottom);
                    sb.AppendFormat("matchedContainer=({0},{1},{2},{3})\r\n", cardL, cardT, cardR, cardB);
                }
                else
                {
                    int padH = (int)Math.Round(16 * scale);
                    int padTop = (int)Math.Round(20 * scale);
                    int padBottom = (int)Math.Round(16 * scale);

                    cardL = (int)Math.Round(clusterL) - padH;
                    cardT = (int)Math.Round(clusterT) - padTop;
                    cardR = (int)Math.Round(clusterR) + padH;
                    cardB = (int)Math.Round(clusterB) + padBottom;

                    // Windows 11 ControlCenterWindow has a 384dp host width with 12dp outer margins
                    // around the 360dp visible Quick Settings card; align horizontally to exact card edges.
                    bool isWin11ControlCenter = clsSb.ToString().Equals("ControlCenterWindow", StringComparison.OrdinalIgnoreCase);
                    if (isWin11ControlCenter && rawRect.Width >= (int)(340 * scale) && rawRect.Width <= (int)(430 * scale))
                    {
                        int marginH = (int)Math.Round(12 * scale);
                        cardL = rawRect.Left + marginH;
                        cardR = rawRect.Right - marginH;
                    }

                    sb.AppendFormat("paddedCluster=({0},{1},{2},{3})\r\n", cardL, cardT, cardR, cardB);
                }

                if (cardL < workArea.Left) cardL = workArea.Left;
                if (cardR > workArea.Right) cardR = workArea.Right;
                if (cardT < workArea.Top) cardT = workArea.Top;
                if (cardB > workArea.Bottom) cardB = workArea.Bottom;

                if (cardR - cardL < (int)(200 * scale) || cardB - cardT < (int)(120 * scale))
                {
                    sb.AppendLine("rejected: refined rect too small");
                    diag = sb.ToString();
                    return false;
                }

                refined = new NativeMethods.RECT
                {
                    Left = cardL,
                    Top = cardT,
                    Right = cardR,
                    Bottom = cardB
                };
                sb.AppendFormat("finalCard=({0},{1},{2},{3}) [{4}x{5}]\r\n", cardL, cardT, cardR, cardB, cardR - cardL, cardB - cardT);
                diag = sb.ToString();
                return true;
            }
            catch (Exception ex)
            {
                sb.AppendLine("exception=" + ex.GetType().Name + ": " + ex.Message);
                diag = sb.ToString();
                return false;
            }
        }

        private static void WalkUiaRoots(
            List<AutomationElement> roots,
            TreeWalker walker,
            NativeMethods.RECT rawRect,
            NativeMethods.RECT workArea,
            float scale,
            int rawH,
            List<Rect> leafControls,
            List<Rect> candidateContainers,
            ref int visited)
        {
            var queue = new Queue<Tuple<AutomationElement, int>>();
            for (int i = 0; i < roots.Count; i++)
            {
                queue.Enqueue(Tuple.Create(roots[i], 0));
            }

            const int MaxVisited = 420;
            const int MaxDepth = 16;

            while (queue.Count > 0 && visited < MaxVisited)
            {
                var item = queue.Dequeue();
                AutomationElement el = item.Item1;
                int depth = item.Item2;
                visited++;

                Rect r = Rect.Empty;
                ControlType ct = null;
                bool offscreen = false;
                try
                {
                    offscreen = el.Current.IsOffscreen;
                    r = el.Current.BoundingRectangle;
                    ct = el.Current.ControlType;
                }
                catch { }

                if (!offscreen && !r.IsEmpty &&
                    !double.IsNaN(r.Left) && !double.IsInfinity(r.Left) &&
                    r.Width >= 8 && r.Height >= 8 &&
                    r.Right >= workArea.Left - 8 && r.Left <= workArea.Right + 8 &&
                    r.Bottom >= workArea.Top - 8 && r.Top <= workArea.Bottom + 48)
                {
                    bool isFullWrapper = r.Height >= rawH - 45 * scale || r.Height >= workArea.Height * 0.85;
                    bool withinHostX = r.Left >= rawRect.Left - 8 && r.Right <= rawRect.Right + 8;

                    if (!isFullWrapper && withinHostX && (
                        ct == ControlType.Button ||
                        ct == ControlType.Slider ||
                        ct == ControlType.CheckBox ||
                        ct == ControlType.ComboBox ||
                        ct == ControlType.ListItem ||
                        ct == ControlType.Thumb ||
                        ct == ControlType.SplitButton ||
                        ((ct == ControlType.Text || ct == ControlType.Image) && r.Top >= workArea.Top + 16 * scale)))
                    {
                        if (r.Width <= 380 * scale && r.Height <= 160 * scale)
                        {
                            leafControls.Add(r);
                        }
                    }
                    else if (!isFullWrapper &&
                             r.Width >= 240 * scale &&
                             r.Width <= 560 * scale &&
                             r.Height >= 140 * scale)
                    {
                        candidateContainers.Add(r);
                    }
                }

                if (depth >= MaxDepth)
                    continue;

                try
                {
                    AutomationElement child = walker.GetFirstChild(el);
                    int siblings = 0;
                    while (child != null && siblings < 40 && visited + queue.Count < MaxVisited)
                    {
                        queue.Enqueue(Tuple.Create(child, depth + 1));
                        siblings++;
                        child = walker.GetNextSibling(child);
                    }
                }
                catch { }
            }
        }

        public static void WriteDebugSnapshot(QuickSettingsInfo info, DockPositionMode mode, int barX, int barY, int barW, int barH)
        {
            try
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string dir = Path.Combine(appData, "LumaDock");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "last_dock_debug.txt");

                string text =
                    "Version=v" + Program.AppVersion + "\r\n" +
                    "Time=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "\r\n" +
                    "DockMode=" + mode + " IsFullHeight=" + info.IsFullHeightSidePanel + "\r\n" +
                    string.Format("FinalBar=({0},{1},{2},{3}) [{4}x{5}]\r\n", barX, barY, barX + barW, barY + barH, barW, barH) +
                    (info.DebugSummary ?? string.Empty);

                File.WriteAllText(path, text);
            }
            catch { }
        }

        private bool IsQuickSettingsWindow(IntPtr hwnd)
        {
            var clsSb = new StringBuilder(128);
            NativeMethods.GetClassName(hwnd, clsSb, clsSb.Capacity);
            string cls = clsSb.ToString();

            if (cls.Equals("ControlCenterWindow", StringComparison.OrdinalIgnoreCase))
            {
                string proc = GetProcessNameSafe(hwnd);
                return proc.Equals("ShellHost", StringComparison.OrdinalIgnoreCase) ||
                       proc.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase);
            }

            if (cls.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase))
            {
                string proc = GetProcessNameSafe(hwnd);
                if (!proc.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) &&
                    !proc.Equals("ShellHost", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                var titleSb = new StringBuilder(128);
                NativeMethods.GetWindowText(hwnd, titleSb, titleSb.Capacity);
                string title = titleSb.ToString();

                return ContainsAny(title,
                    "Quick settings",
                    "快速设置",
                    "Control Center",
                    "控制中心",
                    "Action Center",
                    "操作中心",
                    "Quick actions",
                    "快速操作");
            }

            return false;
        }

        private static bool ContainsAny(string text, params string[] keywords)
        {
            if (string.IsNullOrEmpty(text)) return false;
            foreach (string kw in keywords)
            {
                if (text.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static string GetProcessNameSafe(IntPtr hwnd)
        {
            try
            {
                uint pid;
                NativeMethods.GetWindowThreadProcessId(hwnd, out pid);
                if (pid == 0) return string.Empty;
                using (Process p = Process.GetProcessById((int)pid))
                {
                    return p.ProcessName;
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _pollTimer.Stop();
            _pollTimer.Dispose();

            if (_hookForeground != IntPtr.Zero) NativeMethods.UnhookWinEvent(_hookForeground);
            if (_hookShowHide != IntPtr.Zero) NativeMethods.UnhookWinEvent(_hookShowHide);
            if (_hookCloak != IntPtr.Zero) NativeMethods.UnhookWinEvent(_hookCloak);
        }
    }
}
