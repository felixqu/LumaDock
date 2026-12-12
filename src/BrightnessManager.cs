using System;
using System.Collections.Generic;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;

namespace LumaDock
{
    internal enum BrightnessControlMethod
    {
        None = 0,
        Wmi = 1,
        DdcCi = 2,
        SoftwareGamma = 3,
        HdrSdrWhiteLevel = 4
    }

    internal sealed class DisplayTargetInfo
    {
        public string Id { get; set; }
        public string DisplayName { get; set; }
        public int BrightnessPercent { get; set; }
        public BrightnessControlMethod Method { get; set; }
        public bool IsPrimary { get; set; }
        public bool IsHdrSupported { get; set; }
        public bool IsHdrEnabled { get; set; }
    }

    internal sealed class BrightnessSnapshot
    {
        public DisplayTargetInfo[] Monitors { get; set; }
        public bool IsScanning { get; set; }
        public bool HasHardwareSupport { get; set; }
        public bool UsingSoftwareFallback { get; set; }
        public bool AnyHdrSupported { get; set; }
        public bool AnyHdrEnabled { get; set; }

        public BrightnessSnapshot()
        {
            Monitors = new DisplayTargetInfo[0];
        }
    }

    internal sealed class BrightnessManager : IDisposable
    {
        private const byte VcpLuminanceCode = 0x10;
        private const uint MonitorInfoPrimaryFlag = 0x00000001;

        private sealed class CcdDisplayInfo
        {
            public string GdiDeviceName;
            public string FriendlyName;
            public NativeMethods.LUID AdapterId;
            public uint TargetId;
            public bool IsInternalPanel;
            public bool IsHdrSupported;
            public bool IsHdrActive;
            public int SdrWhitePercent;
        }

        private sealed class ManagedMonitor
        {
            public string Id;
            public string DisplayName;
            public string DeviceName;
            public BrightnessControlMethod Method;
            public bool IsPrimary;
            public bool IsHdrSupported;
            public bool IsHdrEnabled;

            // WMI fields
            public string WmiInstanceName;

            // DDC/CI fields
            public NativeMethods.PHYSICAL_MONITOR PhysicalMonitor;
            public uint MinValue;
            public uint MaxValue;
            public bool UseRawVcp;

            // HDR / CCD fields
            public IntPtr HMonitor;
            public NativeMethods.LUID AdapterId;
            public uint TargetId;

            // Software Gamma fields
            public bool HasOriginalRamp;
            public NativeMethods.GAMMA_RAMP OriginalRamp;

            public int CurrentPercent;
        }

        private readonly object _lock = new object();
        private readonly AutoResetEvent _wakeEvent = new AutoResetEvent(false);
        private readonly Thread _workerThread;

        private readonly List<ManagedMonitor> _monitors = new List<ManagedMonitor>();
        private readonly List<CcdDisplayInfo> _hdrCapableDisplays = new List<CcdDisplayInfo>();
        private BrightnessSnapshot _latestSnapshot = new BrightnessSnapshot { IsScanning = true };

        private bool _useSoftwareFallback;
        private bool _pendingRefresh = true;
        private bool _pendingQuickSync;
        private bool _hasPendingSet;
        private string _pendingSetMonitorId = string.Empty;
        private int _pendingSetPercent = 50;
        private bool _hasPendingHdrToggle;
        private string _pendingHdrMonitorId = string.Empty;
        private DateTime _lastSyncUtc = DateTime.MinValue;
        private volatile bool _stopRequested;
        private bool _disposed;

        public event Action<BrightnessSnapshot> SnapshotUpdated;

        public BrightnessManager(bool useSoftwareFallback)
        {
            _useSoftwareFallback = useSoftwareFallback;
            _workerThread = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "LumaDock.BrightnessWorker"
            };
            _workerThread.Start();
            _wakeEvent.Set();
        }

        public BrightnessSnapshot GetSnapshot()
        {
            lock (_lock)
            {
                return _latestSnapshot;
            }
        }

        public void SetUseSoftwareFallback(bool enabled)
        {
            lock (_lock)
            {
                if (_useSoftwareFallback == enabled)
                    return;
                _useSoftwareFallback = enabled;
                _pendingRefresh = true;
            }
            _wakeEvent.Set();
        }

        public void RequestRefresh()
        {
            lock (_lock)
            {
                _pendingRefresh = true;
            }
            _wakeEvent.Set();
        }

        public void RequestQuickSyncIfStale(int staleSeconds)
        {
            lock (_lock)
            {
                if (_hasPendingSet)
                    return;
                if ((DateTime.UtcNow - _lastSyncUtc).TotalSeconds < staleSeconds)
                    return;
                _pendingQuickSync = true;
            }
            _wakeEvent.Set();
        }

        public void SetBrightnessAsync(string monitorIdOrEmptyForAll, int percent)
        {
            if (percent < 0) percent = 0;
            if (percent > 100) percent = 100;

            lock (_lock)
            {
                _pendingSetMonitorId = monitorIdOrEmptyForAll ?? string.Empty;
                _pendingSetPercent = percent;
                _hasPendingSet = true;
            }
            _wakeEvent.Set();
        }

        public void ToggleHdrAsync(string monitorIdOrEmptyForAll)
        {
            lock (_lock)
            {
                _pendingHdrMonitorId = monitorIdOrEmptyForAll ?? string.Empty;
                _hasPendingHdrToggle = true;
            }
            _wakeEvent.Set();
        }

        private void WorkerLoop()
        {
            while (!_stopRequested)
            {
                _wakeEvent.WaitOne(1000);
                if (_stopRequested)
                    break;

                bool doRefresh;
                bool doQuickSync;
                bool doSet;
                string setId;
                int setPercent;
                bool doHdrToggle;
                string hdrId;
                bool useSoft;

                lock (_lock)
                {
                    doRefresh = _pendingRefresh;
                    _pendingRefresh = false;

                    doQuickSync = _pendingQuickSync && !doRefresh;
                    _pendingQuickSync = false;

                    doSet = _hasPendingSet;
                    setId = _pendingSetMonitorId;
                    setPercent = _pendingSetPercent;
                    _hasPendingSet = false;

                    doHdrToggle = _hasPendingHdrToggle;
                    hdrId = _pendingHdrMonitorId;
                    _hasPendingHdrToggle = false;

                    useSoft = _useSoftwareFallback;
                }

                if (doRefresh)
                {
                    RefreshMonitorsInternal(useSoft);
                }
                else if (doQuickSync)
                {
                    QuickSyncCurrentBrightnessInternal();
                }

                if (doHdrToggle)
                {
                    ToggleHdrInternal(hdrId, useSoft);
                }

                if (doSet)
                {
                    ApplyBrightnessInternal(setId, setPercent);
                }
            }

            RestoreAllSoftwareRampsInternal();
            ReleaseDdcHandlesInternal();
        }

        private void RefreshMonitorsInternal(bool useSoftwareFallback)
        {
            PublishSnapshot(BuildSnapshot(true));

            RestoreAllSoftwareRampsInternal();
            ReleaseDdcHandlesInternal();
            _monitors.Clear();
            _hdrCapableDisplays.Clear();

            Dictionary<string, CcdDisplayInfo> ccdMap = QueryCcdDisplayMap();
            foreach (var kv in ccdMap)
            {
                if (kv.Value.IsHdrSupported)
                    _hdrCapableDisplays.Add(kv.Value);
            }

            // 1. Detect laptop / internal eDP panels via WMI (works natively in both SDR and HDR)
            var wmiMonitors = EnumerateWmiMonitors(ccdMap);
            if (wmiMonitors.Count > 0)
            {
                _monitors.AddRange(wmiMonitors);
            }

            // 2. Enumerate display monitors for HDR SDR White Level, DDC/CI, or Software Gamma
            var externalMonitors = EnumerateDisplayMonitorsInternal(ccdMap, wmiMonitors.Count > 0, useSoftwareFallback);
            if (externalMonitors.Count > 0)
            {
                _monitors.AddRange(externalMonitors);
            }

            _lastSyncUtc = DateTime.UtcNow;
            PublishSnapshot(BuildSnapshot(false));
        }

        private void ToggleHdrInternal(string monitorIdOrEmptyForAll, bool useSoftwareFallback)
        {
            Dictionary<string, CcdDisplayInfo> ccdMap = QueryCcdDisplayMap();
            var targets = new List<CcdDisplayInfo>();

            if (!string.IsNullOrEmpty(monitorIdOrEmptyForAll))
            {
                string targetDevice = null;
                for (int i = 0; i < _monitors.Count; i++)
                {
                    if (string.Equals(_monitors[i].Id, monitorIdOrEmptyForAll, StringComparison.OrdinalIgnoreCase))
                    {
                        targetDevice = _monitors[i].DeviceName;
                        break;
                    }
                }

                if (!string.IsNullOrEmpty(targetDevice))
                {
                    CcdDisplayInfo ccd;
                    if (ccdMap.TryGetValue(targetDevice, out ccd) && ccd.IsHdrSupported)
                        targets.Add(ccd);
                }
            }

            if (targets.Count == 0)
            {
                foreach (var kv in ccdMap)
                {
                    if (kv.Value.IsHdrSupported)
                        targets.Add(kv.Value);
                }
            }

            if (targets.Count == 0)
                return;

            bool anyEnabled = false;
            for (int i = 0; i < targets.Count; i++)
            {
                if (targets[i].IsHdrActive)
                {
                    anyEnabled = true;
                    break;
                }
            }

            bool desiredEnable = !anyEnabled;
            bool anyChanged = false;
            for (int i = 0; i < targets.Count; i++)
            {
                if (TrySetTargetHdrState(targets[i].AdapterId, targets[i].TargetId, desiredEnable))
                {
                    targets[i].IsHdrActive = desiredEnable;
                    anyChanged = true;
                }
            }

            if (anyChanged)
            {
                // Give Windows display pipeline a brief moment to complete the HDR/SDR handshake,
                // then re-enumerate monitors so brightness method (DDC/CI <-> HDR SDR) syncs cleanly.
                Thread.Sleep(450);
                RefreshMonitorsInternal(useSoftwareFallback);
            }
        }

        private void QuickSyncCurrentBrightnessInternal()
        {
            if (_monitors.Count == 0)
            {
                RefreshMonitorsInternal(_useSoftwareFallback);
                return;
            }

            Dictionary<string, CcdDisplayInfo> ccdMap = QueryCcdDisplayMap();
            bool anyChanged = false;
            bool needFullRefresh = false;

            for (int i = 0; i < _monitors.Count; i++)
            {
                ManagedMonitor m = _monitors[i];

                // Check if HDR mode toggled on/off since last scan (e.g. Win+Alt+B)
                if (!string.IsNullOrEmpty(m.DeviceName) && m.Method != BrightnessControlMethod.Wmi)
                {
                    CcdDisplayInfo ccd;
                    if (ccdMap.TryGetValue(m.DeviceName, out ccd))
                    {
                        bool isCurrentlyHdrMethod = m.Method == BrightnessControlMethod.HdrSdrWhiteLevel;
                        if (ccd.IsHdrActive != isCurrentlyHdrMethod)
                        {
                            needFullRefresh = true;
                            break;
                        }
                    }
                }

                if (m.Method == BrightnessControlMethod.Wmi)
                {
                    int pct;
                    if (TryReadWmiBrightness(m.WmiInstanceName, out pct) && pct != m.CurrentPercent)
                    {
                        m.CurrentPercent = pct;
                        anyChanged = true;
                    }
                }
                else if (m.Method == BrightnessControlMethod.HdrSdrWhiteLevel)
                {
                    int pct;
                    if (TryReadSdrWhiteLevelPercent(m.AdapterId, m.TargetId, out pct))
                    {
                        if (pct != m.CurrentPercent)
                        {
                            m.CurrentPercent = pct;
                            anyChanged = true;
                        }
                    }
                    else
                    {
                        needFullRefresh = true;
                    }
                }
                else if (m.Method == BrightnessControlMethod.DdcCi)
                {
                    uint min, cur, max;
                    if (TryReadDdcBrightness(m.PhysicalMonitor.hPhysicalMonitor, m.UseRawVcp, out min, out cur, out max))
                    {
                        m.MinValue = min;
                        m.MaxValue = max;
                        int pct = RawToPercent(min, cur, max);
                        if (pct != m.CurrentPercent)
                        {
                            m.CurrentPercent = pct;
                            anyChanged = true;
                        }
                    }
                    else
                    {
                        needFullRefresh = true;
                    }
                }
            }

            _lastSyncUtc = DateTime.UtcNow;

            if (needFullRefresh)
            {
                RefreshMonitorsInternal(_useSoftwareFallback);
            }
            else if (anyChanged)
            {
                PublishSnapshot(BuildSnapshot(false));
            }
        }

        private void ApplyBrightnessInternal(string targetId, int percent)
        {
            if (_monitors.Count == 0)
                return;

            bool all = string.IsNullOrEmpty(targetId);
            bool anyFailed = false;

            for (int i = 0; i < _monitors.Count; i++)
            {
                ManagedMonitor m = _monitors[i];
                if (!all && !string.Equals(m.Id, targetId, StringComparison.OrdinalIgnoreCase))
                    continue;

                bool ok = false;
                if (m.Method == BrightnessControlMethod.Wmi)
                {
                    ok = TrySetWmiBrightness(m.WmiInstanceName, (byte)percent);
                }
                else if (m.Method == BrightnessControlMethod.HdrSdrWhiteLevel)
                {
                    ok = TrySetHdrSdrWhiteLevel(m, percent);
                    if (!ok)
                        anyFailed = true;
                }
                else if (m.Method == BrightnessControlMethod.DdcCi)
                {
                    uint raw = PercentToRaw(m.MinValue, m.MaxValue, percent);
                    ok = TrySetDdcBrightness(m.PhysicalMonitor.hPhysicalMonitor, m.UseRawVcp, raw);
                    if (!ok)
                    {
                        Thread.Sleep(25);
                        ok = TrySetDdcBrightness(m.PhysicalMonitor.hPhysicalMonitor, m.UseRawVcp, raw);
                    }
                    if (!ok)
                        anyFailed = true;
                }
                else if (m.Method == BrightnessControlMethod.SoftwareGamma)
                {
                    ok = TryApplySoftwareGamma(m, percent);
                }

                if (ok)
                {
                    m.CurrentPercent = percent;
                }
            }

            _lastSyncUtc = DateTime.UtcNow;
            PublishSnapshot(BuildSnapshot(false));

            if (anyFailed)
            {
                lock (_lock)
                {
                    _pendingRefresh = true;
                }
                _wakeEvent.Set();
            }
        }

        private List<ManagedMonitor> EnumerateDisplayMonitorsInternal(
            Dictionary<string, CcdDisplayInfo> ccdMap,
            bool hasWmiInternalDisplay,
            bool useSoftwareFallback)
        {
            var result = new List<ManagedMonitor>();
            var hMonitors = new List<IntPtr>();

            NativeMethods.EnumDisplayMonitors(
                IntPtr.Zero,
                IntPtr.Zero,
                (IntPtr hMon, IntPtr hdc, ref NativeMethods.RECT rect, IntPtr data) =>
                {
                    hMonitors.Add(hMon);
                    return true;
                },
                IntPtr.Zero);

            int displayIndex = 0;
            foreach (IntPtr hMon in hMonitors)
            {
                displayIndex++;
                string deviceName;
                bool isPrimary;
                string gdiFriendly = GetFriendlyDisplayName(hMon, displayIndex, out deviceName, out isPrimary);

                CcdDisplayInfo ccd = null;
                if (!string.IsNullOrEmpty(deviceName))
                {
                    ccdMap.TryGetValue(deviceName, out ccd);
                }

                // Skip laptop built-in panel if already managed by WMI
                if (hasWmiInternalDisplay && ccd != null && ccd.IsInternalPanel)
                    continue;

                string displayName = ResolveBestDisplayName(ccd != null ? ccd.FriendlyName : null, gdiFriendly, displayIndex);

                // Priority 1 for external HDR displays: Windows native HDR SDR Content Brightness
                if (ccd != null && ccd.IsHdrActive)
                {
                    result.Add(new ManagedMonitor
                    {
                        Id = "hdr:" + deviceName,
                        DisplayName = displayName,
                        DeviceName = deviceName,
                        Method = BrightnessControlMethod.HdrSdrWhiteLevel,
                        IsPrimary = isPrimary && !hasWmiInternalDisplay,
                        IsHdrSupported = true,
                        IsHdrEnabled = true,
                        HMonitor = hMon,
                        AdapterId = ccd.AdapterId,
                        TargetId = ccd.TargetId,
                        CurrentPercent = ccd.SdrWhitePercent
                    });
                    continue;
                }

                // Priority 2 for SDR displays: Software Gamma if explicitly requested
                if (useSoftwareFallback)
                {
                    ManagedMonitor softMon = CreateSoftwareGammaMonitor(deviceName, displayName, isPrimary && !hasWmiInternalDisplay);
                    if (softMon != null)
                    {
                        if (ccd != null)
                        {
                            softMon.IsHdrSupported = ccd.IsHdrSupported;
                            softMon.IsHdrEnabled = ccd.IsHdrActive;
                            softMon.AdapterId = ccd.AdapterId;
                            softMon.TargetId = ccd.TargetId;
                        }
                        result.Add(softMon);
                    }
                    continue;
                }

                // Priority 3 for SDR displays: Hardware DDC/CI via dxva2.dll
                uint count;
                if (!NativeMethods.GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out count) || count == 0)
                    continue;

                var phys = new NativeMethods.PHYSICAL_MONITOR[count];
                if (!NativeMethods.GetPhysicalMonitorsFromHMONITOR(hMon, count, phys))
                    continue;

                for (int i = 0; i < phys.Length; i++)
                {
                    NativeMethods.PHYSICAL_MONITOR pm = phys[i];
                    uint min, cur, max;
                    bool useRawVcp = false;
                    bool readable = TryReadDdcBrightness(pm.hPhysicalMonitor, false, out min, out cur, out max);
                    if (!readable)
                    {
                        Thread.Sleep(20);
                        readable = TryReadDdcBrightness(pm.hPhysicalMonitor, true, out min, out cur, out max);
                        if (readable)
                            useRawVcp = true;
                    }

                    if (!readable)
                    {
                        NativeMethods.DestroyPhysicalMonitors(1, new[] { pm });
                        continue;
                    }

                    string label = ResolveBestDisplayName(
                        ccd != null ? ccd.FriendlyName : null,
                        !string.IsNullOrWhiteSpace(gdiFriendly) ? gdiFriendly : pm.szPhysicalMonitorDescription,
                        displayIndex);

                    result.Add(new ManagedMonitor
                    {
                        Id = "ddc:" + deviceName + "#" + i,
                        DisplayName = label,
                        DeviceName = deviceName,
                        Method = BrightnessControlMethod.DdcCi,
                        IsPrimary = isPrimary && !hasWmiInternalDisplay,
                        IsHdrSupported = ccd != null && ccd.IsHdrSupported,
                        IsHdrEnabled = ccd != null && ccd.IsHdrActive,
                        AdapterId = ccd != null ? ccd.AdapterId : default(NativeMethods.LUID),
                        TargetId = ccd != null ? ccd.TargetId : 0,
                        PhysicalMonitor = pm,
                        MinValue = min,
                        MaxValue = max,
                        UseRawVcp = useRawVcp,
                        CurrentPercent = RawToPercent(min, cur, max)
                    });
                }
            }

            return result;
        }

        private static Dictionary<string, CcdDisplayInfo> QueryCcdDisplayMap()
        {
            var map = new Dictionary<string, CcdDisplayInfo>(StringComparer.OrdinalIgnoreCase);

            try
            {
                uint pathCount, modeCount;
                int err = NativeMethods.GetDisplayConfigBufferSizes(NativeMethods.QDC_ONLY_ACTIVE_PATHS, out pathCount, out modeCount);
                if (err != 0 || pathCount == 0)
                    return map;

                var paths = new NativeMethods.DISPLAYCONFIG_PATH_INFO[pathCount];
                var modes = new NativeMethods.DISPLAYCONFIG_MODE_INFO[modeCount];
                err = NativeMethods.QueryDisplayConfig(
                    NativeMethods.QDC_ONLY_ACTIVE_PATHS,
                    ref pathCount,
                    paths,
                    ref modeCount,
                    modes,
                    IntPtr.Zero);

                if (err != 0)
                    return map;

                for (int i = 0; i < pathCount; i++)
                {
                    var p = paths[i];

                    // 1. Source GDI device name (e.g. \\.\DISPLAY1)
                    var srcName = new NativeMethods.DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                    srcName.header.type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                    srcName.header.size = (uint)Marshal.SizeOf(typeof(NativeMethods.DISPLAYCONFIG_SOURCE_DEVICE_NAME));
                    srcName.header.adapterId = p.sourceInfo.adapterId;
                    srcName.header.id = p.sourceInfo.id;

                    if (NativeMethods.DisplayConfigGetDeviceInfo(ref srcName) != 0 || string.IsNullOrWhiteSpace(srcName.viewGdiDeviceName))
                        continue;

                    string gdiName = srcName.viewGdiDeviceName.Trim();

                    // 2. Target friendly monitor name (from EDID) & output technology
                    string friendlyName = null;
                    uint tech = p.targetInfo.outputTechnology;
                    var tgtName = new NativeMethods.DISPLAYCONFIG_TARGET_DEVICE_NAME();
                    tgtName.header.type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
                    tgtName.header.size = (uint)Marshal.SizeOf(typeof(NativeMethods.DISPLAYCONFIG_TARGET_DEVICE_NAME));
                    tgtName.header.adapterId = p.targetInfo.adapterId;
                    tgtName.header.id = p.targetInfo.id;

                    if (NativeMethods.DisplayConfigGetDeviceInfo(ref tgtName) == 0)
                    {
                        if (!string.IsNullOrWhiteSpace(tgtName.monitorFriendlyDeviceName))
                            friendlyName = tgtName.monitorFriendlyDeviceName.Trim();
                        tech = tgtName.outputTechnology;
                    }

                    bool isInternal =
                        tech == NativeMethods.DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INTERNAL ||
                        tech == NativeMethods.DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_EMBEDDED ||
                        tech == NativeMethods.DISPLAYCONFIG_OUTPUT_TECHNOLOGY_LVDS ||
                        tech == NativeMethods.DISPLAYCONFIG_OUTPUT_TECHNOLOGY_UDI_EMBEDDED;

                    // 3. Detect HDR capability and active state (prefer Win11 24H2+ v2 API)
                    bool isHdrSupported, isHdrActive;
                    QueryTargetHdrState(p.targetInfo.adapterId, p.targetInfo.id, out isHdrSupported, out isHdrActive);

                    // 4. Read current SDR White Level (0..100%)
                    int sdrPercent = 50;
                    if (isHdrActive)
                    {
                        int readPct;
                        if (TryReadSdrWhiteLevelPercent(p.targetInfo.adapterId, p.targetInfo.id, out readPct))
                            sdrPercent = readPct;
                    }

                    map[gdiName] = new CcdDisplayInfo
                    {
                        GdiDeviceName = gdiName,
                        FriendlyName = friendlyName,
                        AdapterId = p.targetInfo.adapterId,
                        TargetId = p.targetInfo.id,
                        IsInternalPanel = isInternal,
                        IsHdrSupported = isHdrSupported,
                        IsHdrActive = isHdrActive,
                        SdrWhitePercent = sdrPercent
                    };
                }
            }
            catch { }

            return map;
        }

        private static void QueryTargetHdrState(NativeMethods.LUID adapterId, uint targetId, out bool supported, out bool active)
        {
            supported = false;
            active = false;

            // Try Win11 24H2+ GET_ADVANCED_COLOR_INFO_2 first
            try
            {
                var info2 = new NativeMethods.DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2();
                info2.header.type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO_2;
                info2.header.size = (uint)Marshal.SizeOf(typeof(NativeMethods.DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2));
                info2.header.adapterId = adapterId;
                info2.header.id = targetId;

                if (NativeMethods.DisplayConfigGetDeviceInfo(ref info2) == 0)
                {
                    // bit 4 (0x10) = highDynamicRangeSupported; activeColorMode == 2 means HDR
                    supported = (info2.value & 0x10) != 0;
                    active = info2.activeColorMode == NativeMethods.DISPLAYCONFIG_ADVANCED_COLOR_MODE_HDR;
                    if (active) supported = true;
                    return;
                }
            }
            catch { }

            // Fallback for Win10 / Win11 21H2-23H2
            try
            {
                var info = new NativeMethods.DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO();
                info.header.type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO;
                info.header.size = (uint)Marshal.SizeOf(typeof(NativeMethods.DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO));
                info.header.adapterId = adapterId;
                info.header.id = targetId;

                if (NativeMethods.DisplayConfigGetDeviceInfo(ref info) == 0)
                {
                    bool advancedSupported = (info.value & 0x1) != 0;
                    bool advancedEnabled = (info.value & 0x2) != 0;
                    bool wideColorEnforced = (info.value & 0x4) != 0;
                    bool forceDisabled = (info.value & 0x8) != 0;
                    supported = advancedSupported && !forceDisabled && !wideColorEnforced;
                    active = advancedEnabled && !wideColorEnforced;
                }
            }
            catch { }
        }

        private static bool TrySetTargetHdrState(NativeMethods.LUID adapterId, uint targetId, bool enable)
        {
            // Prefer Win11 24H2+ SET_HDR_STATE (type 16) so ACM/WCG stays undisturbed
            if (Environment.OSVersion.Version.Major > 10 ||
                (Environment.OSVersion.Version.Major == 10 && Environment.OSVersion.Version.Build >= 26100))
            {
                try
                {
                    var hdrState = new NativeMethods.DISPLAYCONFIG_SET_HDR_STATE();
                    hdrState.header.type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_SET_HDR_STATE;
                    hdrState.header.size = (uint)Marshal.SizeOf(typeof(NativeMethods.DISPLAYCONFIG_SET_HDR_STATE));
                    hdrState.header.adapterId = adapterId;
                    hdrState.header.id = targetId;
                    hdrState.value = enable ? 1u : 0u;

                    if (NativeMethods.DisplayConfigSetDeviceInfo(ref hdrState) == 0)
                        return true;
                }
                catch { }
            }

            // Fallback for Win10 / Win11 21H2-23H2 (SET_ADVANCED_COLOR_STATE, type 10)
            try
            {
                var advState = new NativeMethods.DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE();
                advState.header.type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_SET_ADVANCED_COLOR_STATE;
                advState.header.size = (uint)Marshal.SizeOf(typeof(NativeMethods.DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE));
                advState.header.adapterId = adapterId;
                advState.header.id = targetId;
                advState.value = enable ? 1u : 0u;

                if (NativeMethods.DisplayConfigSetDeviceInfo(ref advState) == 0)
                    return true;
            }
            catch { }

            return false;
        }

        private static bool TryReadSdrWhiteLevelPercent(NativeMethods.LUID adapterId, uint targetId, out int percent)
        {
            percent = 50;
            try
            {
                var sdr = new NativeMethods.DISPLAYCONFIG_SDR_WHITE_LEVEL();
                sdr.header.type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL;
                sdr.header.size = (uint)Marshal.SizeOf(typeof(NativeMethods.DISPLAYCONFIG_SDR_WHITE_LEVEL));
                sdr.header.adapterId = adapterId;
                sdr.header.id = targetId;

                if (NativeMethods.DisplayConfigGetDeviceInfo(ref sdr) == 0 && sdr.SDRWhiteLevel >= 1000)
                {
                    // Windows Settings HDR SDR slider: 0% = 80 nits (1000), 100% = 480 nits (6000)
                    percent = ClampPercent((int)Math.Round((sdr.SDRWhiteLevel - 1000.0) / 50.0));
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static bool TrySetHdrSdrWhiteLevel(ManagedMonitor m, int percent)
        {
            int p = ClampPercent(percent);
            uint whiteLevel = (uint)(1000 + p * 50); // 1000 (80 nits) .. 6000 (480 nits)

            // Primary: Windows DisplayConfig internal setter (syncs both DWM and Windows Settings slider)
            try
            {
                var pkt = new NativeMethods.DISPLAYCONFIG_SET_SDR_WHITE_LEVEL();
                pkt.header.type = NativeMethods.DISPLAYCONFIG_DEVICE_INFO_SET_SDR_WHITE_LEVEL;
                pkt.header.size = (uint)Marshal.SizeOf(typeof(NativeMethods.DISPLAYCONFIG_SET_SDR_WHITE_LEVEL));
                pkt.header.adapterId = m.AdapterId;
                pkt.header.id = m.TargetId;
                pkt.SDRWhiteLevel = whiteLevel;
                pkt.finalValue = 1;

                if (NativeMethods.DisplayConfigSetDeviceInfo(ref pkt) == 0)
                    return true;
            }
            catch { }

            // Fallback: DWM internal SDR-to-HDR boost (dwmapi ordinal #171)
            if (m.HMonitor != IntPtr.Zero)
            {
                try
                {
                    double multiplier = whiteLevel / 1000.0;
                    if (NativeMethods.DwmpSDRToHDRBoost(m.HMonitor, multiplier) == 0)
                        return true;
                }
                catch { }
            }

            return false;
        }

        private List<ManagedMonitor> EnumerateWmiMonitors(Dictionary<string, CcdDisplayInfo> ccdMap)
        {
            var result = new List<ManagedMonitor>();

            // Find internal panel CCD info if available so laptop HDR panels also show HDR toggle state
            CcdDisplayInfo internalCcd = null;
            foreach (var kv in ccdMap)
            {
                if (kv.Value.IsInternalPanel)
                {
                    internalCcd = kv.Value;
                    break;
                }
            }

            try
            {
                var scope = new ManagementScope(@"\\.\root\wmi");
                scope.Connect();

                using (var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness")))
                using (ManagementObjectCollection collection = searcher.Get())
                {
                    int idx = 0;
                    foreach (ManagementObject obj in collection)
                    {
                        using (obj)
                        {
                            string inst = Convert.ToString(obj["InstanceName"]);
                            int current = Convert.ToInt32(obj["CurrentBrightness"]);
                            idx++;

                            result.Add(new ManagedMonitor
                            {
                                Id = "wmi:" + inst,
                                DisplayName = idx == 1 ? "内置显示器" : ("内置显示器 " + idx),
                                DeviceName = (idx == 1 && internalCcd != null) ? internalCcd.GdiDeviceName : string.Empty,
                                Method = BrightnessControlMethod.Wmi,
                                IsPrimary = idx == 1,
                                IsHdrSupported = idx == 1 && internalCcd != null && internalCcd.IsHdrSupported,
                                IsHdrEnabled = idx == 1 && internalCcd != null && internalCcd.IsHdrActive,
                                AdapterId = (idx == 1 && internalCcd != null) ? internalCcd.AdapterId : default(NativeMethods.LUID),
                                TargetId = (idx == 1 && internalCcd != null) ? internalCcd.TargetId : 0,
                                WmiInstanceName = inst,
                                CurrentPercent = ClampPercent(current)
                            });
                        }
                    }
                }
            }
            catch { }

            return result;
        }

        private static bool TryReadWmiBrightness(string instanceName, out int percent)
        {
            percent = 50;
            try
            {
                var scope = new ManagementScope(@"\\.\root\wmi");
                scope.Connect();
                using (var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness")))
                using (ManagementObjectCollection collection = searcher.Get())
                {
                    foreach (ManagementObject obj in collection)
                    {
                        using (obj)
                        {
                            string inst = Convert.ToString(obj["InstanceName"]);
                            if (string.Equals(inst, instanceName, StringComparison.OrdinalIgnoreCase))
                            {
                                percent = ClampPercent(Convert.ToInt32(obj["CurrentBrightness"]));
                                return true;
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool TrySetWmiBrightness(string instanceName, byte percent)
        {
            try
            {
                var scope = new ManagementScope(@"\\.\root\wmi");
                scope.Connect();
                using (var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT InstanceName FROM WmiMonitorBrightnessMethods")))
                using (ManagementObjectCollection collection = searcher.Get())
                {
                    foreach (ManagementObject obj in collection)
                    {
                        using (obj)
                        {
                            string inst = Convert.ToString(obj["InstanceName"]);
                            if (string.Equals(inst, instanceName, StringComparison.OrdinalIgnoreCase))
                            {
                                obj.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, percent });
                                return true;
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static ManagedMonitor CreateSoftwareGammaMonitor(string deviceName, string displayName, bool isPrimary)
        {
            if (string.IsNullOrWhiteSpace(deviceName))
                return null;

            var m = new ManagedMonitor
            {
                Id = "gamma:" + deviceName,
                DisplayName = displayName + " (软件)",
                DeviceName = deviceName,
                Method = BrightnessControlMethod.SoftwareGamma,
                IsPrimary = isPrimary,
                CurrentPercent = 100
            };

            IntPtr hdc = NativeMethods.CreateDC("DISPLAY", deviceName, null, IntPtr.Zero);
            if (hdc != IntPtr.Zero)
            {
                try
                {
                    var ramp = new NativeMethods.GAMMA_RAMP
                    {
                        Red = new ushort[256],
                        Green = new ushort[256],
                        Blue = new ushort[256]
                    };
                    if (NativeMethods.GetDeviceGammaRamp(hdc, ref ramp))
                    {
                        m.OriginalRamp = ramp;
                        m.HasOriginalRamp = true;
                    }
                }
                finally
                {
                    NativeMethods.DeleteDC(hdc);
                }
            }

            return m;
        }

        private static bool TryApplySoftwareGamma(ManagedMonitor m, int percent)
        {
            if (string.IsNullOrEmpty(m.DeviceName))
                return false;

            IntPtr hdc = NativeMethods.CreateDC("DISPLAY", m.DeviceName, null, IntPtr.Zero);
            if (hdc == IntPtr.Zero)
                return false;

            try
            {
                double factor = 0.25 + (ClampPercent(percent) / 100.0) * 0.75;

                var ramp = new NativeMethods.GAMMA_RAMP
                {
                    Red = new ushort[256],
                    Green = new ushort[256],
                    Blue = new ushort[256]
                };

                for (int i = 0; i < 256; i++)
                {
                    int baseR = m.HasOriginalRamp ? m.OriginalRamp.Red[i] : (i * 256);
                    int baseG = m.HasOriginalRamp ? m.OriginalRamp.Green[i] : (i * 256);
                    int baseB = m.HasOriginalRamp ? m.OriginalRamp.Blue[i] : (i * 256);

                    ramp.Red[i] = (ushort)Math.Min(65535, Math.Max(0, (int)Math.Round(baseR * factor)));
                    ramp.Green[i] = (ushort)Math.Min(65535, Math.Max(0, (int)Math.Round(baseG * factor)));
                    ramp.Blue[i] = (ushort)Math.Min(65535, Math.Max(0, (int)Math.Round(baseB * factor)));
                }

                return NativeMethods.SetDeviceGammaRamp(hdc, ref ramp);
            }
            finally
            {
                NativeMethods.DeleteDC(hdc);
            }
        }

        private void RestoreAllSoftwareRampsInternal()
        {
            for (int i = 0; i < _monitors.Count; i++)
            {
                ManagedMonitor m = _monitors[i];
                if (m.Method == BrightnessControlMethod.SoftwareGamma && m.HasOriginalRamp && !string.IsNullOrEmpty(m.DeviceName))
                {
                    IntPtr hdc = NativeMethods.CreateDC("DISPLAY", m.DeviceName, null, IntPtr.Zero);
                    if (hdc != IntPtr.Zero)
                    {
                        try
                        {
                            var ramp = m.OriginalRamp;
                            NativeMethods.SetDeviceGammaRamp(hdc, ref ramp);
                        }
                        finally
                        {
                            NativeMethods.DeleteDC(hdc);
                        }
                    }
                }
            }
        }

        private void ReleaseDdcHandlesInternal()
        {
            for (int i = 0; i < _monitors.Count; i++)
            {
                ManagedMonitor m = _monitors[i];
                if (m.Method == BrightnessControlMethod.DdcCi && m.PhysicalMonitor.hPhysicalMonitor != IntPtr.Zero)
                {
                    try
                    {
                        NativeMethods.DestroyPhysicalMonitors(1, new[] { m.PhysicalMonitor });
                    }
                    catch { }
                    m.PhysicalMonitor.hPhysicalMonitor = IntPtr.Zero;
                }
            }
        }

        private static bool TryReadDdcBrightness(IntPtr hPhysicalMonitor, bool rawVcp, out uint min, out uint cur, out uint max)
        {
            min = 0;
            cur = 0;
            max = 100;

            if (!rawVcp)
            {
                if (NativeMethods.GetMonitorBrightness(hPhysicalMonitor, out min, out cur, out max) && max > min)
                    return true;
                return false;
            }
            else
            {
                min = 0;
                if (NativeMethods.GetVCPFeatureAndVCPFeatureReply(hPhysicalMonitor, VcpLuminanceCode, IntPtr.Zero, out cur, out max) && max > 0)
                    return true;
                return false;
            }
        }

        private static bool TrySetDdcBrightness(IntPtr hPhysicalMonitor, bool rawVcp, uint rawValue)
        {
            if (!rawVcp)
            {
                if (NativeMethods.SetMonitorBrightness(hPhysicalMonitor, rawValue))
                    return true;
                return NativeMethods.SetVCPFeature(hPhysicalMonitor, VcpLuminanceCode, rawValue);
            }
            else
            {
                return NativeMethods.SetVCPFeature(hPhysicalMonitor, VcpLuminanceCode, rawValue);
            }
        }

        private static string GetFriendlyDisplayName(IntPtr hMon, int index, out string deviceName, out bool isPrimary)
        {
            deviceName = string.Empty;
            isPrimary = false;

            var mi = new NativeMethods.MONITORINFOEX { cbSize = Marshal.SizeOf(typeof(NativeMethods.MONITORINFOEX)) };
            if (!NativeMethods.GetMonitorInfo(hMon, ref mi))
                return "显示器 " + index;

            deviceName = mi.szDevice ?? string.Empty;
            isPrimary = (mi.dwFlags & MonitorInfoPrimaryFlag) != 0;

            var dd = new NativeMethods.DISPLAY_DEVICE { cb = Marshal.SizeOf(typeof(NativeMethods.DISPLAY_DEVICE)) };
            if (NativeMethods.EnumDisplayDevices(deviceName, 0, ref dd, 0) && !string.IsNullOrWhiteSpace(dd.DeviceString))
            {
                return dd.DeviceString.Trim();
            }

            return "显示器 " + index;
        }

        private static string ResolveBestDisplayName(string edidFriendly, string fallbackName, int index)
        {
            if (!string.IsNullOrWhiteSpace(edidFriendly) && !IsGenericMonitorName(edidFriendly))
                return edidFriendly.Trim();

            if (!string.IsNullOrWhiteSpace(fallbackName) && !IsGenericMonitorName(fallbackName))
                return fallbackName.Trim();

            return "显示器 " + index;
        }

        private static bool IsGenericMonitorName(string name)
        {
            return name.IndexOf("Generic PnP Monitor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("Generic Monitor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("通用即插即用监视器", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("通用监视器", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private BrightnessSnapshot BuildSnapshot(bool scanning)
        {
            var arr = new DisplayTargetInfo[_monitors.Count];
            bool hasHardware = false;
            bool usingSoftware = false;
            bool anyHdrSupported = _hdrCapableDisplays.Count > 0;
            bool anyHdrEnabled = false;

            for (int i = 0; i < _hdrCapableDisplays.Count; i++)
            {
                if (_hdrCapableDisplays[i].IsHdrActive)
                {
                    anyHdrEnabled = true;
                    break;
                }
            }

            for (int i = 0; i < _monitors.Count; i++)
            {
                ManagedMonitor m = _monitors[i];
                if (m.Method == BrightnessControlMethod.Wmi ||
                    m.Method == BrightnessControlMethod.DdcCi ||
                    m.Method == BrightnessControlMethod.HdrSdrWhiteLevel)
                {
                    hasHardware = true;
                }
                else if (m.Method == BrightnessControlMethod.SoftwareGamma)
                {
                    usingSoftware = true;
                }

                if (m.IsHdrSupported) anyHdrSupported = true;
                if (m.IsHdrEnabled) anyHdrEnabled = true;

                arr[i] = new DisplayTargetInfo
                {
                    Id = m.Id,
                    DisplayName = m.DisplayName,
                    BrightnessPercent = m.CurrentPercent,
                    Method = m.Method,
                    IsPrimary = m.IsPrimary,
                    IsHdrSupported = m.IsHdrSupported,
                    IsHdrEnabled = m.IsHdrEnabled
                };
            }

            return new BrightnessSnapshot
            {
                Monitors = arr,
                IsScanning = scanning,
                HasHardwareSupport = hasHardware,
                UsingSoftwareFallback = usingSoftware,
                AnyHdrSupported = anyHdrSupported,
                AnyHdrEnabled = anyHdrEnabled
            };
        }

        private void PublishSnapshot(BrightnessSnapshot snapshot)
        {
            lock (_lock)
            {
                _latestSnapshot = snapshot;
            }

            var handler = SnapshotUpdated;
            if (handler != null)
            {
                try { handler(snapshot); }
                catch { }
            }
        }

        private static int RawToPercent(uint min, uint cur, uint max)
        {
            if (max <= min) return 50;
            if (cur <= min) return 0;
            if (cur >= max) return 100;
            return ClampPercent((int)Math.Round((cur - min) * 100.0 / (max - min)));
        }

        private static uint PercentToRaw(uint min, uint max, int percent)
        {
            if (max <= min) return min;
            int p = ClampPercent(percent);
            return min + (uint)Math.Round(p * (max - min) / 100.0);
        }

        private static int ClampPercent(int value)
        {
            if (value < 0) return 0;
            if (value > 100) return 100;
            return value;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _stopRequested = true;
            _wakeEvent.Set();

            try
            {
                _workerThread.Join(1200);
            }
            catch { }

            _wakeEvent.Dispose();
        }
    }
}
