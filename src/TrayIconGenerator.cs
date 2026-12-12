using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace LumaDock
{
    internal static class TrayIconGenerator
    {
        /// <summary>
        /// Renders a crisp high-DPI vector tray icon representing the current mode
        /// (Sun for Light Mode, Crescent Moon for Dark Mode), colored for high contrast
        /// against the current Windows taskbar theme.
        /// </summary>
        public static Icon CreateThemeIcon(bool isDarkMode, bool taskbarIsLight)
        {
            const int size = 32;
            using (var bmp = new Bitmap(size, size))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);

                Color fg = taskbarIsLight
                    ? Color.FromArgb(255, 28, 28, 28)
                    : Color.FromArgb(255, 245, 245, 245);

                if (isDarkMode)
                {
                    DrawMoon(g, size, fg);
                }
                else
                {
                    DrawSun(g, size, fg);
                }

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (Icon temp = Icon.FromHandle(hIcon))
                    {
                        return (Icon)temp.Clone();
                    }
                }
                finally
                {
                    NativeMethods.DestroyIcon(hIcon);
                }
            }
        }

        public static void DrawSun(Graphics g, float size, Color color)
        {
            float cx = size * 0.5f;
            float cy = size * 0.5f;
            float coreR = size * 0.21f;
            float rayInner = size * 0.31f;
            float rayOuter = size * 0.43f;
            float stroke = Math.Max(1.6f, size * 0.075f);

            using (var pen = new Pen(color, stroke))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;

                g.DrawEllipse(pen, cx - coreR, cy - coreR, coreR * 2f, coreR * 2f);

                for (int i = 0; i < 8; i++)
                {
                    double angle = i * Math.PI / 4.0;
                    float cos = (float)Math.Cos(angle);
                    float sin = (float)Math.Sin(angle);
                    g.DrawLine(
                        pen,
                        cx + cos * rayInner,
                        cy + sin * rayInner,
                        cx + cos * rayOuter,
                        cy + sin * rayOuter);
                }
            }
        }

        public static void DrawMoon(Graphics g, float size, Color color)
        {
            float cx = size * 0.50f;
            float cy = size * 0.50f;
            float outerR = size * 0.37f;

            // Exact analytic crescent built from two arcs for 100% anti-aliased rendering
            const double R = 1.0;
            const double r = 0.86;
            const double d = 0.52;
            double ix = (R * R - r * r + d * d) / (2.0 * d);
            double iy = Math.Sqrt(Math.Max(0.0, R * R - ix * ix));

            float a1 = (float)(Math.Atan2(iy, ix) * 180.0 / Math.PI);
            float a2 = (float)(Math.Atan2(iy, ix - d) * 180.0 / Math.PI);

            using (var path = new GraphicsPath())
            {
                // Outer arc from bottom-right (ix, +iy) clockwise around left to top-right (ix, -iy)
                path.AddArc((float)-R, (float)-R, (float)(2.0 * R), (float)(2.0 * R), a1, 360f - 2f * a1);
                // Inner cutout arc from top-right (ix, -iy) counter-clockwise back to bottom-right (ix, +iy)
                path.AddArc((float)(d - r), (float)-r, (float)(2.0 * r), (float)(2.0 * r), -a2, -(360f - 2f * a2));
                path.CloseFigure();

                using (var matrix = new Matrix())
                {
                    matrix.Translate(cx, cy);
                    matrix.Rotate(-32f);
                    matrix.Scale(outerR, outerR);
                    path.Transform(matrix);
                }

                using (var brush = new SolidBrush(color))
                {
                    g.FillPath(brush, path);
                }
            }

            // Tiny 4-point sparkle accent on top right
            float sx = size * 0.75f;
            float sy = size * 0.25f;
            float sr = size * 0.085f;
            using (var pen = new Pen(color, Math.Max(1.3f, size * 0.055f)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawLine(pen, sx - sr, sy, sx + sr, sy);
                g.DrawLine(pen, sx, sy - sr, sx, sy + sr);
            }
        }
    }
}
