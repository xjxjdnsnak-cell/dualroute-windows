using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Markup;

[assembly: AssemblyTitle("双栈")]
[assembly: AssemblyProduct("双栈 · 应用网络")]
[assembly: AssemblyDescription("按应用管理 IPv4 和 IPv6")]
[assembly: AssemblyVersion("1.3.0.0")]
[assembly: AssemblyFileVersion("1.3.0.0")]
[assembly: TargetFramework(".NETFramework,Version=v4.8")]
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace DualRoute
{
    internal static class Launcher
    {
        internal static readonly string ExePath = Assembly.GetExecutingAssembly().Location;

        [STAThread]
        private static int Main(string[] args)
        {
            bool elevated;
            string account;
            using (var identity = WindowsIdentity.GetCurrent())
            {
                elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
                account = identity.User.Value;
            }
            bool autostart = elevated && args.Contains("--enable");
            bool monitorOnly = elevated && args.Contains("--monitor");

            try
            {
                if (args.Length > 1 && args[0] == "--trial")
                {
                    if (!elevated) return TrialWindow.Failed;
                    var trialApp = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                    trialApp.Resources.MergedDictionaries.Add(Load<ResourceDictionary>("Theme.xaml"));
                    var trial = new TrialWindow(args.Skip(1).Select(Profile.NormalizePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
                    trialApp.Run(trial.Window);
                    return trial.Result;
                }
                using (var instance = new Mutex(false, @"Local\DualRoute." + account))
                {
                    bool owns;
                    try { owns = instance.WaitOne(autostart || monitorOnly ? 8000 : 0); }
                    catch (AbandonedMutexException) { owns = true; }
                    if (!owns)
                    {
                        MessageBox.Show("双栈已经打开，可以在任务栏找到它。", "双栈", MessageBoxButton.OK, MessageBoxImage.Information);
                        return 1;
                    }

                    try
                    {
                        var store = new ProfileStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DualRoute", "profiles.xml"));
                        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                        app.Resources.MergedDictionaries.Add(Load<ResourceDictionary>("Theme.xaml"));
                        return app.Run(new MainWindow(store, elevated, autostart, monitorOnly).Window);
                    }
                    finally { instance.ReleaseMutex(); }
                }
            }
            catch (UnauthorizedAccessException)
            {
                MessageBox.Show("双栈已由管理员打开，或 Windows 拒绝读取应用配置。", "双栈", MessageBoxButton.OK, MessageBoxImage.Warning);
                return 1;
            }
            catch (Exception ex)
            {
                MessageBox.Show("双栈无法启动。\n\n" + ex.Message, "双栈", MessageBoxButton.OK, MessageBoxImage.Error);
                return 1;
            }
        }

        internal static T Load<T>(string resource)
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
                return (T)XamlReader.Load(stream);
        }

        internal static void DarkTitlebar(Window window)
        {
            window.SourceInitialized += (sender, args) =>
            {
                IntPtr handle = new WindowInteropHelper(window).Handle;
                int enabled = 1;
                if (DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int)) != 0)
                    DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
            };
        }

        [DllImport("dwmapi.dll", ExactSpelling = true)]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    }
}
