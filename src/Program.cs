using System;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

namespace LumaDock
{
    internal static class Program
    {
        private const string SingleInstanceMutexName = "Local\\LumaDock_SingleInstance_v1";

        public static string AppVersion
        {
            get
            {
                try
                {
                    var asm = Assembly.GetExecutingAssembly();
                    var attrs = asm.GetCustomAttributes(typeof(AssemblyInformationalVersionAttribute), false);
                    if (attrs != null && attrs.Length > 0)
                    {
                        string v = ((AssemblyInformationalVersionAttribute)attrs[0]).InformationalVersion;
                        if (!string.IsNullOrWhiteSpace(v))
                            return v.Trim();
                    }
                    Version ver = asm.GetName().Version;
                    if (ver != null)
                        return string.Format("{0}.{1}.{2}", ver.Major, ver.Minor, ver.Build);
                }
                catch { }
                return "1.0.0";
            }
        }

        [STAThread]
        private static void Main()
        {
            NativeMethods.EnablePerMonitorDpiAwareness();
            NativeMethods.EnableDarkContextMenuSupport();

            bool createdNew;
            using (var mutex = new Mutex(true, SingleInstanceMutexName, out createdNew))
            {
                if (!createdNew)
                {
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                using (var context = new TrayAppContext())
                {
                    Application.Run(context);
                }
            }
        }
    }
}
