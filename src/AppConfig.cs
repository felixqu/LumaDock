using System;
using System.IO;

namespace LumaDock
{
    internal enum ThemeScope
    {
        Both = 0,
        AppsOnly = 1,
        SystemOnly = 2
    }

    internal enum DockPositionMode
    {
        Top = 0,
        Left = 1,
        Disabled = 2
    }

    internal sealed class AppConfig
    {
        public ThemeScope Scope { get; set; }
        public DockPositionMode DockMode { get; set; }
        public bool HotkeyEnabled { get; set; }
        public bool ShowBrightnessSlider { get; set; }
        public bool UseSoftwareBrightness { get; set; }
        public string SelectedMonitorId { get; set; }

        public AppConfig()
        {
            Scope = ThemeScope.Both;
            DockMode = DockPositionMode.Top;
            HotkeyEnabled = true;
            ShowBrightnessSlider = true;
            UseSoftwareBrightness = false;
            SelectedMonitorId = string.Empty; // Empty = All monitors
        }

        private static string GetConfigPath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string dir = Path.Combine(appData, "LumaDock");
            return Path.Combine(dir, "config.ini");
        }

        private static string GetLegacyConfigPath()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(Path.Combine(appData, "QuickThemeDock"), "config.ini");
        }

        public static AppConfig Load()
        {
            var cfg = new AppConfig();
            try
            {
                string path = GetConfigPath();
                bool migratedFromLegacy = false;
                if (!File.Exists(path))
                {
                    string legacyPath = GetLegacyConfigPath();
                    if (!File.Exists(legacyPath))
                        return cfg;
                    path = legacyPath;
                    migratedFromLegacy = true;
                }

                foreach (string rawLine in File.ReadAllLines(path))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";"))
                        continue;

                    int eq = line.IndexOf('=');
                    if (eq <= 0)
                        continue;

                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();

                    if (key.Equals("Scope", StringComparison.OrdinalIgnoreCase))
                    {
                        ThemeScope s;
                        if (Enum.TryParse(val, true, out s))
                            cfg.Scope = s;
                    }
                    else if (key.Equals("DockMode", StringComparison.OrdinalIgnoreCase))
                    {
                        DockPositionMode d;
                        if (Enum.TryParse(val, true, out d))
                            cfg.DockMode = d;
                    }
                    else if (key.Equals("HotkeyEnabled", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(val, out b))
                            cfg.HotkeyEnabled = b;
                    }
                    else if (key.Equals("ShowBrightnessSlider", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(val, out b))
                            cfg.ShowBrightnessSlider = b;
                    }
                    else if (key.Equals("UseSoftwareBrightness", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(val, out b))
                            cfg.UseSoftwareBrightness = b;
                    }
                    else if (key.Equals("SelectedMonitorId", StringComparison.OrdinalIgnoreCase))
                    {
                        cfg.SelectedMonitorId = val;
                    }
                }

                if (migratedFromLegacy)
                {
                    cfg.Save();
                }
            }
            catch { }

            return cfg;
        }

        public void Save()
        {
            try
            {
                string path = GetConfigPath();
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string content =
                    "# LumaDock Configuration\r\n" +
                    "Scope=" + Scope.ToString() + "\r\n" +
                    "DockMode=" + DockMode.ToString() + "\r\n" +
                    "HotkeyEnabled=" + HotkeyEnabled.ToString() + "\r\n" +
                    "ShowBrightnessSlider=" + ShowBrightnessSlider.ToString() + "\r\n" +
                    "UseSoftwareBrightness=" + UseSoftwareBrightness.ToString() + "\r\n" +
                    "SelectedMonitorId=" + (SelectedMonitorId ?? string.Empty) + "\r\n";

                File.WriteAllText(path, content);
            }
            catch { }
        }
    }
}
