using System;
using System.Drawing;
using System.Threading;
using Microsoft.Win32;

namespace LumaDock
{
    internal struct ThemeState
    {
        public bool AppsUseLightTheme;
        public bool SystemUsesLightTheme;

        public bool IsDarkForScope(ThemeScope scope)
        {
            switch (scope)
            {
                case ThemeScope.AppsOnly:
                    return !AppsUseLightTheme;
                case ThemeScope.SystemOnly:
                    return !SystemUsesLightTheme;
                default:
                    return !AppsUseLightTheme && !SystemUsesLightTheme;
            }
        }
    }

    internal static class ThemeManager
    {
        private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        private const string DwmKeyPath = @"Software\Microsoft\Windows\DWM";
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AutoStartValueName = "LumaDock";
        private const string LegacyAutoStartValueName = "QuickThemeDock";

        public static ThemeState GetThemeState()
        {
            var state = new ThemeState
            {
                AppsUseLightTheme = true,
                SystemUsesLightTheme = true
            };

            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath, false))
                {
                    if (key != null)
                    {
                        object appsVal = key.GetValue("AppsUseLightTheme");
                        if (appsVal is int)
                            state.AppsUseLightTheme = ((int)appsVal) != 0;

                        object sysVal = key.GetValue("SystemUsesLightTheme");
                        if (sysVal is int)
                            state.SystemUsesLightTheme = ((int)sysVal) != 0;
                    }
                }
            }
            catch { }

            return state;
        }

        public static bool ToggleTheme(ThemeScope scope)
        {
            ThemeState current = GetThemeState();
            bool targetDark = !current.IsDarkForScope(scope);
            SetDarkMode(targetDark, scope);
            return targetDark;
        }

        public static void SetDarkMode(bool darkMode, ThemeScope scope)
        {
            int regVal = darkMode ? 0 : 1;

            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(PersonalizeKeyPath))
                {
                    if (key != null)
                    {
                        if (scope == ThemeScope.Both || scope == ThemeScope.AppsOnly)
                        {
                            key.SetValue("AppsUseLightTheme", regVal, RegistryValueKind.DWord);
                        }
                        if (scope == ThemeScope.Both || scope == ThemeScope.SystemOnly)
                        {
                            key.SetValue("SystemUsesLightTheme", regVal, RegistryValueKind.DWord);
                        }
                    }
                }
            }
            catch { }

            BroadcastThemeChangeAsync();
        }

        private static void BroadcastThemeChangeAsync()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    IntPtr result;
                    NativeMethods.SendMessageTimeout(
                        NativeMethods.HWND_BROADCAST,
                        (uint)NativeMethods.WM_SETTINGCHANGE,
                        IntPtr.Zero,
                        "ImmersiveColorSet",
                        NativeMethods.SMTO_ABORTIFHUNG,
                        1000,
                        out result);
                }
                catch { }
            });
        }

        public static Color GetWindowsAccentColor(bool forDarkSurface)
        {
            Color baseColor = Color.FromArgb(0, 120, 212); // Windows Fluent Blue fallback

            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(DwmKeyPath, false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("AccentColor");
                        if (val is int)
                        {
                            // Registry AccentColor is stored as ABGR
                            uint abgr = unchecked((uint)(int)val);
                            int r = (int)(abgr & 0xFF);
                            int g = (int)((abgr >> 8) & 0xFF);
                            int b = (int)((abgr >> 16) & 0xFF);
                            baseColor = Color.FromArgb(255, r, g, b);
                        }
                        else
                        {
                            object colVal = key.GetValue("ColorizationColor");
                            if (colVal is int)
                            {
                                uint argb = unchecked((uint)(int)colVal);
                                int r = (int)((argb >> 16) & 0xFF);
                                int g = (int)((argb >> 8) & 0xFF);
                                int b = (int)(argb & 0xFF);
                                baseColor = Color.FromArgb(255, r, g, b);
                            }
                        }
                    }
                }
            }
            catch { }

            if (forDarkSurface)
            {
                // Lighten dark accent colors on dark surfaces so toggle switches stay vivid and accessible
                double lum = (0.299 * baseColor.R + 0.587 * baseColor.G + 0.114 * baseColor.B) / 255.0;
                if (lum < 0.42)
                {
                    float mix = 0.36f;
                    int r = Math.Min(255, (int)(baseColor.R + (255 - baseColor.R) * mix));
                    int g = Math.Min(255, (int)(baseColor.G + (255 - baseColor.G) * mix));
                    int b = Math.Min(255, (int)(baseColor.B + (255 - baseColor.B) * mix));
                    return Color.FromArgb(255, r, g, b);
                }
            }

            return baseColor;
        }

        public static bool IsAutoStartEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (key == null) return false;
                    object val = key.GetValue(AutoStartValueName);
                    return val is string && !string.IsNullOrWhiteSpace((string)val);
                }
            }
            catch
            {
                return false;
            }
        }

        public static void SetAutoStart(bool enable, string executablePath)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key == null) return;
                    // Remove legacy QuickThemeDock startup entry if present
                    if (key.GetValue(LegacyAutoStartValueName) != null)
                        key.DeleteValue(LegacyAutoStartValueName, false);

                    if (enable)
                    {
                        key.SetValue(AutoStartValueName, "\"" + executablePath + "\"", RegistryValueKind.String);
                    }
                    else
                    {
                        if (key.GetValue(AutoStartValueName) != null)
                            key.DeleteValue(AutoStartValueName, false);
                    }
                }
            }
            catch { }
        }
    }
}
