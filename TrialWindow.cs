using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace DualRoute
{
    internal sealed class TrialWindow
    {
        public const int Failed = 80;
        private const int Received = 81, OneWay = 82, Idle = 83, Cancelled = 84;
        private readonly string[] files;
        private readonly TextBlock status, stats;
        private readonly Button start, stop;
        private CancellationTokenSource cancel;
        private bool closing;
        public Window Window { get; private set; }
        public int Result { get; private set; }

        public TrialWindow(string[] paths)
        {
            files = paths;
            Result = Cancelled;
            Window = Launcher.Load<Window>("Trial.xaml");
            Launcher.DarkTitlebar(Window);
            status = (TextBlock)Window.FindName("TrialStatus");
            stats = (TextBlock)Window.FindName("TrialStats");
            start = (Button)Window.FindName("StartTrial");
            stop = (Button)Window.FindName("EndTrial");
            ((TextBlock)Window.FindName("TrialTitle")).Text = ProgramIdentity.Read(paths[0]).Name;
            ((TextBlock)Window.FindName("TrialPaths")).Text = String.Join(Environment.NewLine, paths);
            start.Click += async (sender, args) => await Run();
            stop.Click += (sender, args) =>
            {
                if (cancel != null) cancel.Cancel();
                else Window.Close();
            };
            Window.Closing += (sender, args) =>
            {
                if (cancel == null) return;
                closing = true;
                args.Cancel = true;
                cancel.Cancel();
            };
        }

        public static string Outcome(int result)
        {
            switch (result)
            {
                case Received: return "已观察到应用通过 IPv6 收发数据。其他服务仍需分别验证。";
                case OneWay: return "只观察到单向 IPv6 流量，暂不能确认服务可用。";
                case Idle: return "未观察到 IPv6 流量。请在试用时刷新应用或开始传输。";
                case Cancelled: return "试用已取消，可以重新测试。";
                default: return "未能完成试用，请检查权限或现有规则。";
            }
        }

        private async Task Run()
        {
            if (cancel != null) return;
            start.IsEnabled = false;
            stop.Content = "提前结束";
            status.Text = "正在准备临时规则…";
            stats.Text = "";
            cancel = new CancellationTokenSource();
            Result = Failed;
            var progress = new Progress<string>(text => { if (cancel != null) stats.Text = text; });
            try
            {
                status.Text = "请切换到目标应用，刷新内容或启动一次下载。";
                var token = cancel.Token;
                var sum = await Task.Run(() => Measure(files, 30, token, progress));
                Result = sum.Received6 > 0 && sum.Sent6 > 0 ? Received : sum.Total6 > 0 ? OneWay : Idle;
                stats.Text = "试用已结束  ·  " + Describe(sum);
                status.Text = Outcome(Result);
            }
            catch (Exception ex)
            {
                status.Text = "试用未完成。" + ex.Message;
                stats.Text = "";
            }
            finally
            {
                cancel.Dispose();
                cancel = null;
                start.IsEnabled = true;
                start.Content = "重新试用";
                stop.Content = "关闭";
                if (closing) Window.Close();
            }
        }

        private static string Describe(Traffic sum)
        {
            return "IPv6  ↓ " + Traffic.Bytes(sum.Received6) + "   ↑ " + Traffic.Bytes(sum.Sent6) +
                "     IPv4  " + Traffic.Bytes(sum.Total4);
        }

        // Run off the UI thread so a busy window cannot extend the deadline.
        internal static Traffic Measure(string[] paths, int seconds, CancellationToken token, IProgress<string> progress)
        {
            var sum = new Traffic();
            if (paths.Length == 0 || paths.Any(path => !File.Exists(path))) throw new IOException("请重新选择有效的应用。");
            using (var meter = new TrafficMonitor(paths, false, true))
            {
                using (var policy = new WfpSession(Guid.NewGuid(), false))
                {
                    if (token.IsCancellationRequested) return sum;
                    policy.Apply(paths.ToDictionary(path => path, path => Family.IPv6, StringComparer.OrdinalIgnoreCase));
                    meter.Reset(paths);
                    var watch = Stopwatch.StartNew();
                    while (watch.Elapsed.TotalSeconds < seconds && !token.IsCancellationRequested)
                    {
                        int remaining = seconds * 1000 - (int)watch.ElapsedMilliseconds;
                        if (remaining <= 0) break;
                        progress.Report("剩余 " + (int)Math.Ceiling(remaining / 1000.0) + " 秒  ·  " + Describe(sum));
                        token.WaitHandle.WaitOne(Math.Min(1000, remaining));
                        if (token.IsCancellationRequested) break;
                        foreach (var item in meter.Take().Values) sum.Add(item);
                        if (meter.Incomplete) throw new InvalidOperationException("系统丢失了部分采样，请稍后重试。");
                    }
                }
            }
            return sum;
        }
    }
}
