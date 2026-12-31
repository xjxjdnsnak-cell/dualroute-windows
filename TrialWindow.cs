using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace DualRoute
{
    internal sealed class TrialWindow
    {
        public const int Failed = 80;
        public const int CloseUnconfirmed = 85;
        private const int Received = 81, OneWay = 82, Idle = 83, Cancelled = 84;
        // One trial across sessions. The normal rules use a separate sublayer.
        private static readonly Guid TrialSublayer = new Guid("dd5a1190-3283-4254-8655-9d0351dd5281");
        private readonly string[] files, stamps;
        private readonly TextBlock status, stats;
        private readonly Button start, stop;
        private CancellationTokenSource cancel;
        private bool closing;
        public Window Window { get; private set; }
        public int Result { get; private set; }

        public TrialWindow(string[] paths)
        {
            files = paths;
            stamps = paths.Select(ProgramStamp.Read).ToArray();
            Result = Cancelled;
            Window = Launcher.Load<Window>("Trial.xaml");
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
                case Received: return "观察到 IPv6 收发，可能包含后台心跳。请核对登录或下载是否完成。";
                case OneWay: return "只观察到单向 IPv6 流量，暂不能确认服务可用。";
                case Idle: return "未观察到 IPv6 流量。请在试用时刷新应用或开始传输。";
                case Cancelled: return "试用已取消，可以重新测试。";
                case CloseUnconfirmed: return "未确认临时规则已撤销，请核对连接后再试用。";
                default: return "未能完成试用，请检查权限或现有规则。";
            }
        }

        private async Task Run()
        {
            if (cancel != null || Result == CloseUnconfirmed) return;
            start.IsEnabled = false;
            stop.Content = "提前结束";
            status.Text = "正在准备临时规则…";
            stats.Text = "";
            cancel = new CancellationTokenSource();
            Result = Failed;
            var token = cancel.Token;
            var progress = new Progress<string>(text =>
            {
                if (cancel == null || token != cancel.Token || token.IsCancellationRequested) return;
                status.Text = "请切换到目标应用，刷新内容或启动一次下载。";
                stats.Text = text;
            });
            try
            {
                var sum = await Task.Run(() => Measure(files, 30, token, progress, stamps));
                Result = token.IsCancellationRequested ? Cancelled :
                    sum.Received6 > 0 && sum.Sent6 > 0 ? Received : sum.Total6 > 0 ? OneWay : Idle;
                stats.Text = "试用已结束  ·  " + Describe(sum);
                status.Text = Outcome(Result);
            }
            catch (Exception ex)
            {
                if (ex is TrialCloseException) Result = CloseUnconfirmed;
                status.Text = "试用未完成。" + ex.Message;
                stats.Text = "";
            }
            finally
            {
                cancel.Dispose();
                cancel = null;
                start.IsEnabled = Result != CloseUnconfirmed;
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
        internal static Traffic Measure(string[] paths, int seconds, CancellationToken token, IProgress<string> progress, string[] stamps = null)
        {
            var sum = new Traffic();
            if (token.IsCancellationRequested) return sum;
            if (paths.Length == 0) throw new IOException("请重新选择有效的应用。");
            if (seconds <= 0 || seconds > 30) throw new ArgumentOutOfRangeException("seconds");
            var checkFiles = TrialSafety.Watch(paths, stamps ?? paths.Select(ProgramStamp.Read).ToArray(),
                ApplicationDiscovery.ReadProcesses(null), TrialSafety.StillRunning);
            checkFiles();
            var network = ObservationContext.Read();
            Action check = () =>
            {
                checkFiles();
                TrialSafety.CheckNetwork(network, ObservationContext.Read());
            };
            using (var changed = new CancellationTokenSource())
            {
                // Notifications already queued can arrive after unsubscribe.
                Action invalidate = () => { try { changed.Cancel(); } catch (ObjectDisposedException) { } };
                NetworkAddressChangedEventHandler address = (sender, args) => invalidate();
                NetworkAvailabilityChangedEventHandler availability = (sender, args) => invalidate();
                try
                {
                    NetworkChange.NetworkAddressChanged += address;
                    NetworkChange.NetworkAvailabilityChanged += availability;
                    using (var meter = new TrafficMonitor(paths, false, true))
                    {
                        var rules = paths.ToDictionary(path => path, path => Family.IPv6, StringComparer.OrdinalIgnoreCase);
                        check();
                        var policy = new WfpSession(TrialSublayer, false);
                        TrialSafety.RunChecked(policy, seconds * 1000, token, changed.Token, () => policy.Apply(rules), (limit, watch) =>
                        {
                            meter.Reset(paths);
                            while (!limit.IsCancellationRequested)
                            {
                                int remaining = seconds * 1000 - (int)watch.ElapsedMilliseconds;
                                if (remaining <= 0) break;
                                progress.Report("剩余 " + (int)Math.Ceiling(remaining / 1000.0) + " 秒  ·  " + Describe(sum));
                                if (limit.WaitHandle.WaitOne(Math.Min(1000, remaining))) break;
                                check();
                                foreach (var item in meter.Take().Values) sum.Add(item);
                                if (meter.Incomplete) throw new InvalidOperationException("系统丢失了部分采样，请稍后重试。");
                            }
                        });
                    }
                    if (changed.IsCancellationRequested) throw new InvalidOperationException("网络已变化，请在稳定后重新试用。");
                }
                catch (Win32Exception ex)
                {
                    if (ex.NativeErrorCode != 183) throw;
                    throw new InvalidOperationException("已有试用监测会话，请先结束其他试用。", ex);
                }
                finally
                {
                    NetworkChange.NetworkAddressChanged -= address;
                    NetworkChange.NetworkAvailabilityChanged -= availability;
                }
            }
            return sum;
        }
    }
}
