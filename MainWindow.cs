using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DualRoute
{
    internal class TcpDisplay : INotifyPropertyChanged
    {
        private Traffic total, last;
        private double seconds;
        public bool Measuring { get { return seconds > 0; } }
        public string Rate4 { get { return Rate(last.Total4); } }
        public string Rate6 { get { return Rate(last.Total6); } }
        public string Speed4 { get { return "↓ " + Rate(last.Received4) + "    ↑ " + Rate(last.Sent4); } }
        public string Speed6 { get { return "↓ " + Rate(last.Received6) + "    ↑ " + Rate(last.Sent6); } }
        public string Sum4 { get { return Measuring ? Traffic.Bytes(total.Total4) : "—"; } }
        public string Sum6 { get { return Measuring ? Traffic.Bytes(total.Total6) : "—"; } }
        public string Split4 { get { return Measuring ? "接收 " + Traffic.Bytes(total.Received4) + "    发送 " + Traffic.Bytes(total.Sent4) : "尚无采样"; } }
        public string Split6 { get { return Measuring ? "接收 " + Traffic.Bytes(total.Received6) + "    发送 " + Traffic.Bytes(total.Sent6) : "尚无采样"; } }
        protected Traffic Totals { get { return total; } }
        private string Rate(long bytes) { return Measuring ? Traffic.Bytes(bytes / seconds) + "/s" : "—"; }

        public void Record(Traffic value, double elapsed)
        {
            if (elapsed == 0) total = new Traffic();
            total.Add(value);
            last = value;
            seconds = elapsed;
            Notify("Measuring", "Rate4", "Rate6", "Speed4", "Speed6", "Sum4", "Sum6", "Split4", "Split6", "ConnectionNote");
        }
        protected int? Count4 { get; private set; }
        protected int? Count6 { get; private set; }
        public string Tcp4 { get { return Count4.HasValue ? Count4.ToString() : "—"; } }
        public string Tcp6 { get { return Count6.HasValue ? Count6.ToString() : "—"; } }
        public event PropertyChangedEventHandler PropertyChanged;

        protected void SetCounts(int? ipv4, int? ipv6)
        {
            if (Count4 == ipv4 && Count6 == ipv6) return;
            Count4 = ipv4;
            Count6 = ipv6;
            Notify("Tcp4", "Tcp6");
        }

        protected void Notify(params string[] names)
        {
            var notify = PropertyChanged;
            if (notify == null) return;
            foreach (string name in names) notify(this, new PropertyChangedEventArgs(name));
        }
    }

    internal sealed class RuleFile : TcpDisplay
    {
        public string Path { get; private set; }
        public string Label { get; private set; }
        public Visibility Missing { get; private set; }

        public RuleFile(string path, int index)
        {
            Path = path;
            string file = System.IO.Path.GetFileName(path);
            if (path.EndsWith(@"\module\BrowserEngine\baidunetdiskhost.exe", StringComparison.OrdinalIgnoreCase))
                file = @"BrowserEngine\" + file;
            Label = file + (index == 0 ? "  ·  主程序" : "  ·  辅助程序");
            Missing = Visibility.Collapsed;
        }

        public void ShowMissing(bool missing)
        {
            Visibility value = missing ? Visibility.Visible : Visibility.Collapsed;
            if (Missing == value) return;
            Missing = value;
            Notify("Missing");
        }

        public void ShowTcp(ProcessNetwork.TcpCounts counts)
        {
            if (counts == null) SetCounts(null, null);
            else SetCounts(counts.V4, counts.V6);
        }
    }

    internal sealed class RuleRow : TcpDisplay
    {
        internal readonly AppObservation Observation = new AppObservation();
        internal bool CloseUnconfirmed { get; set; }
        public string Diagnosis { get; private set; }
        public string Usage { get; private set; }

        public void DescribeUsage(UsageLedger ledger, bool monitoring)
        {
            string next = ledger.Summary(Path, DateTime.Now, monitoring);
            if (next == Usage) return;
            Usage = next;
            Notify("Usage");
        }

        public void Describe(ProbeHistory probes)
        {
            string next = CloseUnconfirmed ? EffectiveHelp :
                Observation.Describe(probes, Selected, AppliedFamily, DateTime.UtcNow);
            if (next == Diagnosis) return;
            Diagnosis = next;
            Notify("Diagnosis");
        }

        public Profile Profile { get; private set; }
        public Family AppliedFamily { get; set; }
        public string Path { get { return Profile.Path; } }
        public string Name { get; private set; }
        public string DetailLabel { get { return Files.Length + " 个程序" + (MissingCount == 0 ? " · 查看详情" : " · " + MissingCount + " 个文件不可用"); } }
        public string DetailName { get { return "查看 " + Name + " 的程序文件"; } }
        private int MissingCount { get; set; }
        public Mode Selected { get { return Profile.Mode; } }
        public string PolicyName { get { return Name + " 的策略"; } }
        public string RemoveName { get { return "移除 " + Name; } }
        public string PolicyHelp { get { return Choices.Single(choice => choice.Value == Selected).Help; } }
        public PolicyChoice[] Choices { get { return PolicyChoice.All; } }
        public BitmapSource Icon { get; private set; }
        public Visibility FallbackIconVisibility { get { return Icon == null ? Visibility.Visible : Visibility.Collapsed; } }
        public string Effective { get; private set; }
        public Brush EffectiveBrush { get; private set; }
        public Brush EffectiveBackground { get; private set; }
        public string EffectiveHelp { get; private set; }
        public RuleFile[] Files { get; private set; }
        public string ConnectionNote
        {
            get
            {
                if (Measuring && ((AppliedFamily == Family.IPv4 && Totals.Total6 > 0) || (AppliedFamily == Family.IPv6 && Totals.Total4 > 0)))
                    return "本轮观察到另一种协议的流量。请核对下方程序及收发方向，入站流量也会计入。";
                if ((AppliedFamily == Family.IPv4 && Count6 > 0) || (AppliedFamily == Family.IPv6 && Count4 > 0))
                    return "仍列出另一种协议的连接，可能是入站或空闲连接。已有出站连接会在下次收发时复查。";
                if (Count4 > 0 && Count6 > 0 && AppliedFamily == Family.Any)
                    return "当前未限制出站协议，应用可以同时使用 IPv4 和 IPv6。";
                return "空闲和入站连接也会计入。连接数不代表实时流量。";
            }
        }

        public RuleRow(Profile profile)
        {
            Profile = profile;
            Name = profile.Name ?? ProgramIdentity.Read(profile.Path).Name;
            Icon = ProcessNetwork.ReadIcon(profile.Path);
            Files = profile.ProgramPaths.Select((path, index) => new RuleFile(path, index)).ToArray();
        }

        public void SetProfile(Profile profile)
        {
            Observation.Reset();
            if (Profile.Mode != profile.Mode) AppliedFamily = Family.Any;
            if (!Profile.ProgramPaths.SequenceEqual(profile.ProgramPaths, StringComparer.OrdinalIgnoreCase))
                Files = profile.ProgramPaths.Select((path, index) => new RuleFile(path, index)).ToArray();
            Profile = profile;
            Name = profile.Name ?? Name;
            Notify("Name", "Selected", "PolicyName", "PolicyHelp", "RemoveName", "DetailName", "DetailLabel", "Files");
        }

        public void ShowMissing(HashSet<string> missing)
        {
            foreach (RuleFile file in Files) file.ShowMissing(missing.Contains(file.Path));
            int count = Files.Count(file => file.Missing == Visibility.Visible);
            if (MissingCount == count) return;
            MissingCount = count;
            Notify("DetailLabel");
        }

        public void ShowEffective(string label, string tooltip, Brush ink, Brush background)
        {
            if (Effective == label && EffectiveHelp == tooltip) return;
            Effective = label;
            EffectiveHelp = tooltip;
            EffectiveBrush = ink;
            EffectiveBackground = background;
            Notify("Effective", "EffectiveHelp", "EffectiveBrush", "EffectiveBackground", "ConnectionNote");
        }

        public void ShowTcp(Dictionary<string, ProcessNetwork.TcpCounts> counts)
        {
            var components = new List<ProcessNetwork.TcpCounts>();
            int v4 = 0, v6 = 0;
            bool complete = true;
            foreach (RuleFile file in Files)
            {
                ProcessNetwork.TcpCounts entry = null;
                if (counts != null) counts.TryGetValue(file.Path, out entry);
                file.ShowTcp(entry);
                if (entry == null) { complete = false; continue; }
                components.Add(entry);
                v4 += entry.V4;
                v6 += entry.V6;
            }
            string oldNote = ConnectionNote;
            Observation.Tcp(complete ? components : null, DateTime.UtcNow);
            if (complete) SetCounts(v4, v6);
            else SetCounts(null, null);
            if (oldNote != ConnectionNote) Notify("ConnectionNote");
        }

        public bool Matches(string term)
        {
            return Name.IndexOf(term, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
                Files.Any(file => System.IO.Path.GetFileName(file.Path).IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        public Traffic RecordTraffic(Dictionary<string, Traffic> values, double seconds, bool lost = false)
        {
            var sum = new Traffic();
            foreach (var file in Files)
            {
                Traffic value = new Traffic();
                if (values != null) values.TryGetValue(file.Path, out value);
                file.Record(value, seconds);
                sum.Add(value);
            }
            Record(sum, seconds);
            if (seconds == 0) Observation.Reset();
            else Observation.Observe(sum, DateTime.UtcNow, lost);
            return sum;
        }
    }

    internal sealed class MainWindow
    {
        private const string DefaultNotice = "切换限制可能中断传输。撤销规则后，已中断的连接仍需应用重连。";
        private readonly ProfileStore store;
        private readonly UsageLedger usage;
        private readonly TransferEngine downloads = new TransferEngine();
        private readonly HashSet<string> warned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool probeConsent;
        private readonly bool elevated;
        private readonly DispatcherTimer probeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        private readonly DispatcherTimer tcpTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        private readonly DispatcherTimer trafficTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private readonly Stopwatch interval = new Stopwatch();
        private TrafficMonitor monitor;
        private string measuredFrom;
        private readonly ObservableCollection<RuleRow> rows = new ObservableCollection<RuleRow>();
        private readonly ToggleButton toggle, monitorSwitch;
        private bool syncingSwitch;
        private readonly ListBox sideApps;
        private readonly List<string> history = new List<string> { "Overview" };
        private int position;
        private RuleRow selectedApp;
        private readonly Button add;
        private readonly Button probeButton;
        private readonly Button undo;
        private Profile removed;
        private int removedIndex;
        private readonly ItemsControl ruleList;
        private readonly TextBox search;
        private readonly ICollectionView visibleRules;
        private readonly Brush mint, lilac, warn, muted, quiet, greenBadge, purpleBadge, neutralBadge, warningBadge;
        private bool readable = true;
        private bool closed;
        private bool measuring;
        private bool readingTcp;
        private readonly ProbeHistory probes = new ProbeHistory();
        private readonly Dictionary<string, string> fileStamps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private RuleSession session;
        private bool closeUnconfirmed;
        private int generation;
        private int networkRevision;
        private bool readingDns;

        public Window Window { get; private set; }

        public MainWindow(ProfileStore store, bool elevated, bool startEnabled, bool monitorOnly = false)
        {
            this.store = store;
            usage = new UsageLedger(Path.GetDirectoryName(store.Path));
            this.elevated = elevated;
            Window = Launcher.Load<Window>("MainWindow.xaml");
            toggle = Find<ToggleButton>("Toggle");
            monitorSwitch = Find<ToggleButton>("Monitor");
            sideApps = Find<ListBox>("SideApps");
            add = Find<Button>("AddProgram");
            undo = Find<Button>("UndoRemove");
            probeButton = Find<Button>("ProbeButton");
            probeButton.IsEnabled = false;
            ruleList = Find<ItemsControl>("RuleList");
            search = Find<TextBox>("RuleSearch");
            visibleRules = CollectionViewSource.GetDefaultView(rows);
            visibleRules.Filter = item => ((RuleRow)item).Matches(search.Text.Trim());
            ruleList.ItemsSource = visibleRules;
            sideApps.ItemsSource = visibleRules;
            search.TextChanged += (sender, args) =>
            {
                if (selectedApp != null) Navigate("Overview");
                visibleRules.Refresh();
                Find<ScrollViewer>("RuleScroll").ScrollToTop();
                UpdateRuleList();
            };
            Find<Button>("ClearSearch").Click += (sender, args) => { search.Clear(); search.Focus(); };
            Window.PreviewKeyDown += (sender, args) =>
            {
                if (args.Key == Key.System && (args.SystemKey == Key.Left || args.SystemKey == Key.Right))
                {
                    Travel(args.SystemKey == Key.Left ? -1 : 1);
                    args.Handled = true;
                }
                else if (args.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
                {
                    search.Focus();
                    search.SelectAll();
                    args.Handled = true;
                }
                else if (args.Key == Key.Escape && search.IsKeyboardFocused)
                {
                    search.Clear();
                    args.Handled = true;
                }
                else if (args.Key == Key.N && Keyboard.Modifiers == ModifierKeys.Control && add.IsEnabled)
                {
                    args.Handled = true;
                    AddProgram();
                }
                else if (args.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control && removed != null && !search.IsKeyboardFocused)
                {
                    args.Handled = true;
                    UndoRemove();
                }
                else if (args.Key == Key.F5 && probeButton.IsEnabled)
                {
                    args.Handled = true;
                    probeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
            };
            mint = (Brush)Window.FindResource("Mint");
            lilac = (Brush)Window.FindResource("Lilac");
            warn = (Brush)Window.FindResource("Warn");
            muted = (Brush)Window.FindResource("Muted");
            quiet = (Brush)Window.FindResource("Quiet");
            greenBadge = (Brush)Window.FindResource("MintWash");
            purpleBadge = (Brush)Window.FindResource("LilacWash");
            neutralBadge = (Brush)Window.FindResource("Control");
            warningBadge = (Brush)Window.FindResource("WarnWash");
            ShowProbe("4", null);
            ShowProbe("6", null);

            try
            {
                foreach (var profile in BaiduNetdisk.Expand(store.Load(), ProgramIdentity.Read))
                    rows.Add(new RuleRow(profile));
            }
            catch (Exception ex)
            {
                rows.Clear();
                readable = false;
                SetNotice("无法读取已保存的规则。" + ex.Message + "  文件位于 " + store.Path, true);
            }

            Find<Button>("Overview").Click += (sender, args) => Navigate("Overview");
            Find<Button>("TrafficPage").Click += (sender, args) => Navigate("TrafficPage");
            Find<Button>("Downloads").Click += (sender, args) =>
            {
                if (elevated)
                {
                    SetNotice("智能下载仅在普通权限下运行。请先核对正在使用的规则，避免退出后失去限制。", true);
                    return;
                }
                new DownloadWindow(Window, downloads).Window.ShowDialog();
            };
            Find<Button>("UsageSettings").Click += (sender, args) =>
            {
                var row = selectedApp;
                if (row == null) return;
                usage.Configure(Window, row.Path, row.Name);
                row.DescribeUsage(usage, monitor != null);
            };
            Find<Button>("Back").Click += (sender, args) => Travel(-1);
            Find<Button>("Forward").Click += (sender, args) => Travel(1);
            sideApps.SelectionChanged += (sender, args) =>
            {
                var app = sideApps.SelectedItem as RuleRow;
                if (app != null && app != selectedApp) Navigate(app.Path);
            };
            ShowPage();
            BindSwitch(toggle, () => session != null, Toggle);
            add.Click += (sender, args) => AddProgram();
            Find<Button>("AddHere").Click += (sender, args) => AddProgram();
            undo.Click += (sender, args) => UndoRemove();
            BindSwitch(monitorSwitch, () => monitor != null, ToggleMonitor);
            Find<Button>("ResetTraffic").Click += (sender, args) => ResetTraffic();
            Find<Button>("TaskCompleted").Click += (sender, args) => ReportTask(true);
            Find<Button>("TaskFailed").Click += (sender, args) => ReportTask(false);
            trafficTimer.Tick += (sender, args) => ReadTraffic();
            Find<Button>("ResetSearch").Click += (sender, args) => { search.Clear(); search.Focus(); };
            Find<Button>("FirstApp").Click += (sender, args) => AddProgram();
            Window.PreviewMouseWheel += ScrollPastPolicy;
            probeButton.Click += async (sender, args) => await Probe();
            var consent = Find<CheckBox>("PublicProbes");
            consent.Checked += async (sender, args) =>
            {
                int revision = networkRevision;
                if (MessageBox.Show(Window, "本次运行期间每 30 秒直连两组公共 IPv4 和 IPv6 地址，可能计费。换网后会关闭。是否开启？",
                    "开启公网探测", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes ||
                    closed || consent.IsChecked != true || revision != networkRevision)
                {
                    consent.IsChecked = false;
                    return;
                }
                probeConsent = true;
                probeTimer.Start();
                await Probe();
            };
            consent.Unchecked += (sender, args) =>
            {
                if (!probeConsent) return;
                DisableProbes();
                networkRevision++;
                probes.Reset(probes.Context);
                ClearProbe("已关闭");
                Reconcile();
            };
            Find<Button>("HelpButton").Click += (sender, args) => ShowHelp();
            ruleList.AddHandler(ComboBox.SelectionChangedEvent, new SelectionChangedEventHandler(PolicyChanged));
            ruleList.AddHandler(Button.ClickEvent, new RoutedEventHandler(RuleButtonClick));
            probeTimer.Tick += async (sender, args) => await Probe();
            tcpTimer.Tick += async (sender, args) =>
            {
                if (probes.Expire(DateTime.UtcNow)) Invalidate("探测过期");
                if (selectedApp != null) selectedApp.Describe(probes);
                await RefreshTcp();
            };

            Window.Loaded += async (sender, args) =>
            {
                NetworkChange.NetworkAddressChanged += NetworkChanged;
                NetworkChange.NetworkAvailabilityChanged += NetworkChanged;
                Reconcile();
                if (startEnabled && toggle.IsEnabled) Toggle();
                else if (monitorOnly && rows.Count > 0) ToggleMonitor();
                tcpTimer.Start();
                await RefreshTcp();
            };
            Window.Closed += (sender, args) =>
            {
                closed = true;
                NetworkChange.NetworkAddressChanged -= NetworkChanged;
                NetworkChange.NetworkAvailabilityChanged -= NetworkChanged;
                probeTimer.Stop();
                tcpTimer.Stop();
                StopSession();
                StopMonitor();
                downloads.Dispose();
                usage.Flush();
            };
        }

        private T Find<T>(string name) where T : class { return (T)Window.FindName(name); }

        private void ReportTask(bool success)
        {
            if (selectedApp == null) return;
            selectedApp.Observation.ReportTask(success, DateTime.UtcNow);
            selectedApp.Describe(probes);
        }

        // A request for elevation can be cancelled. Only animate a confirmed state change.
        private void BindSwitch(ToggleButton control, Func<bool> current, Action request)
        {
            RoutedEventHandler change = (sender, args) =>
            {
                if (syncingSwitch) return;
                SetSwitch(control, current(), false);
                request();
            };
            control.Checked += change;
            control.Unchecked += change;
        }

        private void SetSwitch(ToggleButton control, bool enabled, bool animate = true)
        {
            if (control.IsChecked == enabled) return;
            syncingSwitch = true;
            try { control.IsChecked = enabled; }
            finally { syncingSwitch = false; }
            if (!animate || !control.IsVisible || !SystemParameters.ClientAreaAnimation) return;
            var knob = control.Template.FindName("Knob", control) as FrameworkElement;
            if (knob == null) return;
            var offset = new TranslateTransform();
            knob.RenderTransform = offset;
            offset.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(enabled ? -16 : 16, 0, TimeSpan.FromMilliseconds(160))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }

        // Entries are the two built-in pages or a normalized executable path.
        private void Navigate(string destination)
        {
            if (history[position] == destination) return;
            history.RemoveRange(position + 1, history.Count - position - 1);
            history.Add(destination);
            position++;
            ShowPage();
        }

        private void Travel(int delta)
        {
            int next = position + delta;
            if (next < 0 || next >= history.Count) return;
            position = next;
            ShowPage();
        }

        private void ShowPage()
        {
            string page = history[position];
            selectedApp = rows.FirstOrDefault(row => row.Path == page);
            if (selectedApp != null)
            {
                selectedApp.Describe(probes);
                selectedApp.DescribeUsage(usage, monitor != null);
            }
            if (selectedApp != null && !visibleRules.Contains(selectedApp))
            {
                selectedApp = null;
                search.Clear();
                selectedApp = rows.First(row => row.Path == page);
            }
            sideApps.SelectedItem = selectedApp;
            if (selectedApp != null) sideApps.ScrollIntoView(selectedApp);
            bool overview = page == "Overview";
            bool traffic = page == "TrafficPage";
            Find<Button>("Overview").Tag = overview ? "Selected" : null;
            Find<Button>("TrafficPage").Tag = traffic ? "Selected" : null;
            Find<Button>("Back").IsEnabled = position > 0;
            Find<Button>("Forward").IsEnabled = position + 1 < history.Count;
            Find<TextBlock>("PageTitle").Text = selectedApp != null ? selectedApp.Name : traffic ? "流量监测" : "网络概览";
            Find<TextBlock>("SectionLabel").Text = selectedApp != null ? "联网策略" : traffic ? "应用流量" : "应用规则";
            Find<FrameworkElement>("Connections").Visibility = overview ? Visibility.Visible : Visibility.Collapsed;
            Find<FrameworkElement>("FileGroup").DataContext = selectedApp;
            Find<FrameworkElement>("FileGroup").Visibility = selectedApp == null ? Visibility.Collapsed : Visibility.Visible;
            Find<FrameworkElement>("RateHeading").Visibility = traffic ? Visibility.Collapsed : Visibility.Visible;
            ruleList.ItemsSource = selectedApp == null ? (System.Collections.IEnumerable)visibleRules : new[] { selectedApp };
            Find<ItemsControl>("Rates").ItemsSource = overview ? null : ruleList.ItemsSource;
            UpdateRuleList();
            Find<ScrollViewer>("RuleScroll").ScrollToTop();
        }

        private void Elevate(string argument)
        {
            try
            {
                using (Process.Start(new ProcessStartInfo(Launcher.ExePath, argument)
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = Path.GetDirectoryName(Launcher.ExePath),
                })) { }
                Window.Close();
            }
            catch (Win32Exception ex)
            {
                SetNotice(ex.NativeErrorCode == 1223 ? "已取消管理员授权，当前状态未变。" : "无法以管理员身份启动。" + ex.Message, true);
            }
        }

        private IEnumerable<string> TrackedPaths() { return rows.SelectMany(row => row.Profile.ProgramPaths); }

        private void ToggleMonitor()
        {
            if (monitor != null) { StopMonitor(); return; }
            if (!elevated) { Elevate("--monitor"); return; }
            try
            {
                monitor = new TrafficMonitor(TrackedPaths());
                SetSwitch(monitorSwitch, true);
                Find<Button>("ResetTraffic").Visibility = Visibility.Visible;
                ResetTraffic();
                trafficTimer.Start();
            }
            catch (Win32Exception ex) { MonitorFailed(ex); }
        }

        private void ResetTraffic()
        {
            if (monitor == null) return;
            monitor.Reset(TrackedPaths());
            foreach (var row in rows) row.RecordTraffic(null, 0);
            interval.Restart();
            measuredFrom = DateTime.Now.ToString("HH:mm:ss");
            Find<TextBlock>("Monitoring").Text = "正在采样…";
            Find<TextBlock>("Monitoring").Foreground = mint;
        }

        private void ReadTraffic()
        {
            if (monitor == null || interval.ElapsedMilliseconds < 500) return;
            try
            {
                var sample = monitor.Take();
                double seconds = interval.Elapsed.TotalSeconds;
                interval.Restart();
                var now = DateTime.Now;
                foreach (var row in rows)
                {
                    Traffic delta = row.RecordTraffic(sample, seconds, monitor.Incomplete);
                    usage.Observe(row.Path, delta, monitor.Incomplete, now);
                    if (row == selectedApp) row.DescribeUsage(usage, true);
                    if (!usage.OverBudget(row.Path, now)) warned.Remove(row.Path);
                    else if (warned.Add(row.Path))
                        SetNotice("「" + row.Name + "」本月观测的 IPv4 用量已达到预算。仅提醒，不会中断连接。", true);
                }
                if (selectedApp != null) selectedApp.Describe(probes);
                var label = Find<TextBlock>("Monitoring");
                label.Text = monitor.Incomplete ? "部分数据丢失" : measuredFrom + " 起";
                label.Foreground = monitor.Incomplete ? warn : mint;
            }
            catch (Win32Exception ex) { MonitorFailed(ex); }
            catch (InvalidOperationException ex) { MonitorFailed(ex); }
        }

        private void MonitorFailed(Exception error)
        {
            StopMonitor();
            var native = error as Win32Exception;
            SetNotice(native != null && native.NativeErrorCode == 183
                ? "存在同名监测会话，可能来自上次异常退出。未接管该会话，当前仅显示 TCP 快照。"
                : "无法监测流量，未更改联网策略。" + error.Message, true);
        }

        private void StopMonitor()
        {
            trafficTimer.Stop();
            if (monitor != null) monitor.Dispose();
            monitor = null;
            if (selectedApp != null) selectedApp.DescribeUsage(usage, false);
            foreach (var row in rows) row.RecordTraffic(null, 0);
            SetSwitch(monitorSwitch, false);
            Find<Button>("ResetTraffic").Visibility = Visibility.Collapsed;
            Find<TextBlock>("Monitoring").Text = "未开启";
            Find<TextBlock>("Monitoring").Foreground = quiet;
        }

        private async void Toggle()
        {
            SetNotice(DefaultNotice, false);
            if (session != null)
            {
                StopSession();
                Reconcile(true);
                if (!closeUnconfirmed) SetNotice("已撤销规则。已中断的连接需由应用重新建立。", false);
                return;
            }

            if (!elevated)
            {
                Elevate("--enable");
                return;
            }

            try
            {
                session = new RuleSession(new WfpSession());
                Reconcile();
            }
            catch (WfpException ex)
            {
                SetNotice(ex.Message, true);
                Reconcile();
            }
            if (session != null && monitor == null) ToggleMonitor();
            if (session != null && probes.Current == null) await Probe();
        }

        private void StopSession()
        {
            if (session == null) return;
            session.Dispose();
            closeUnconfirmed = !session.ClosedCleanly;
            session = null;
        }

        private void Reconcile(bool changed = false, Dictionary<string, string> observed = null)
        {
            if (probes.Expire(DateTime.UtcNow)) ClearProbe("探测过期");
            var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Never wait for a slow file share to revoke expired preferences.
            // Use the exact poll result, including transient absences.
            var currentPaths = new HashSet<string>(TrackedPaths(), StringComparer.OrdinalIgnoreCase);
            var starting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (session != null)
                foreach (var row in rows)
                {
                    Family next = probes.Restriction(row.Selected);
                    if (next != Family.Any && next != row.AppliedFamily) starting.UnionWith(row.Profile.ProgramPaths);
                }
            foreach (var stale in fileStamps.Keys.Where(path => !currentPaths.Contains(path)).ToArray()) fileStamps.Remove(stale);
            foreach (var path in currentPaths)
            {
                string stamp;
                if (observed != null) stamp = observed[path];
                else if (!fileStamps.TryGetValue(path, out stamp)) stamp = ProgramStamp.Read(path);
                if (starting.Contains(path) && session.Accept(path, stamp))
                {
                    var latest = ProgramStamp.Read(path);
                    if (latest != stamp) changed = true;
                    stamp = latest;
                }
                fileStamps[path] = stamp;
                if (session != null && !session.Accept(path, stamp) && stamp != null) replaced.Add(path);
                if (stamp == null || replaced.Contains(path)) missing.Add(path);
            }
            if (replaced.Count != 0) SetNotice("程序文件发生变化，已暂停对应文件。请核对路径，确认后暂停再启用规则。", true);
            Dictionary<string, Family> decisions = null;
            if (session != null)
            {
                decisions = ChooseRules(rows, probes, missing);
                try { session.Apply(decisions); }
                catch (Exception ex)
                {
                    StopSession();
                    decisions.Clear();
                    SetNotice((closeUnconfirmed ? "更新失败且无法确认旧规则已撤销。" : "更新失败，已关闭规则会话。已中断的连接仍需重连。") + ex.Message, true);
                }
            }

            foreach (var row in rows)
            {
                Family family = Family.Any;
                row.ShowMissing(missing);
                string availablePath = row.Profile.ProgramPaths.FirstOrDefault(path => !missing.Contains(path));
                if (availablePath != null && decisions != null) decisions.TryGetValue(availablePath, out family);
                if (family != row.AppliedFamily) changed = true;
                row.AppliedFamily = family;
                row.CloseUnconfirmed = closeUnconfirmed;
                bool preference = row.Selected == Mode.Prefer4 || row.Selected == Mode.Prefer6;
                string note = preference ? probes.PreferenceNote(row.Selected) + probes.Explain() : row.PolicyHelp;
                if (closeUnconfirmed) row.ShowEffective("撤销未确认", "请退出双栈后核对连接。", warn, warningBadge);
                else if (availablePath == null) row.ShowEffective("文件不可用", "应用可能已更新或迁移，请核对路径。", warn, warningBadge);
                else if (row.Selected == Mode.Windows) row.ShowEffective("跟随 Windows", row.PolicyHelp, muted, neutralBadge);
                else if (row.Selected == Mode.Automatic) row.ShowEffective("跟随 Windows", row.PolicyHelp + probes.Explain(), muted, neutralBadge);
                else if (session == null) row.ShowEffective("已暂停", "策略已保存。启用规则后才会限制出站协议。", muted, neutralBadge);
                else if (family == Family.IPv4) row.ShowEffective("仅 IPv4", note, mint, greenBadge);
                else if (family == Family.IPv6) row.ShowEffective("仅 IPv6", note, lilac, purpleBadge);
                else row.ShowEffective("跟随 Windows", note, muted, neutralBadge);
            }

            bool eligible = rows.Any(row => row.Selected != Mode.Windows && row.Selected != Mode.Automatic &&
                row.Profile.ProgramPaths.Any(path => !missing.Contains(path)));
            ShowState(session != null, eligible, decisions == null ? 0 : decisions.Count);
            if (changed)
            {
                generation++;
                foreach (var row in rows) { row.ShowTcp(null); row.Observation.Reset(); }
                ResetTraffic();
            }
            foreach (var row in rows) row.Describe(probes);
            UpdateRuleList();
        }

        private void ShowState(bool active, bool eligible, int coveredFiles)
        {
            bool paused = !active && eligible;
            int limited = rows.Count(row => row.AppliedFamily != Family.Any);
            string label, hint;
            if (closeUnconfirmed)
            {
                label = "无法确认规则已撤销";
                hint = "Windows 未确认关闭规则会话，请退出双栈后核对连接。";
            }
            else if (!readable)
            {
                label = "无法读取规则";
                hint = "请检查窗口下方的提示。原有配置已保留。";
            }
            else if (active)
            {
                label = coveredFiles > 0 ? "全部规则已启用" : "已启用，暂无限制";
                hint = coveredFiles > 0 ? "已限制 " + limited + " 个应用，覆盖 " + coveredFiles + " 个程序。"
                    : eligible ? "探测依据尚不充分，暂不限制协议。" : "当前没有可执行的限制。";
            }
            else if (paused)
            {
                label = "全部规则已暂停";
                hint = "已保存 " + rows.Count + " 条规则，当前不限制协议。";
            }
            else
            {
                label = rows.Count == 0 ? "开始设置应用规则" : "当前不限制协议";
                hint = rows.Count == 0 ? "选择一个应用，为它指定联网方式。" :
                    rows.All(row => row.Selected == Mode.Windows || row.Selected == Mode.Automatic) ? "自动建议和跟随 Windows 均不阻断连接。点应用查看诊断。" : "请检查程序文件是否可用。";
            }
            if (rows.Any(row => row.Selected == Mode.Only6))
                hint += " 仅 IPv6 依赖动态规则，退出、更新失败或文件变化可能失去限制。";
            if (!probeConsent && rows.Any(row => row.Selected == Mode.Prefer4 || row.Selected == Mode.Prefer6))
                hint += " 优先策略需开启公网探测。";
            Find<TextBlock>("StateLabel").Text = label;
            Find<TextBlock>("StateHint").Text = hint;
            SetSwitch(toggle, active);
            Find<TextBlock>("StateCaption").Text = active ? "暂停后将解除限制" : elevated ? "对全部规则生效" : "需要管理员权限";
            toggle.IsEnabled = readable && !closeUnconfirmed && (active || eligible);
            toggle.ToolTip = toggle.IsEnabled ? "启用需要管理员权限。暂停会撤销已启用的规则。" : "先添加应用并选择一项联网策略。";
            Find<FrameworkElement>("ToggleArea").Visibility = toggle.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            Find<Button>("FirstApp").Visibility = !toggle.IsEnabled && readable ? Visibility.Visible : Visibility.Collapsed;
            add.IsEnabled = readable;
            Find<Button>("AddHere").IsEnabled = readable;
        }

        // A focused, closed ComboBox otherwise changes the live rule while scrolling.
        private void ScrollPastPolicy(object sender, MouseWheelEventArgs args)
        {
            var combo = Keyboard.FocusedElement as ComboBox;
            if (combo == null || combo.IsDropDownOpen || !combo.IsMouseOver) return;
            args.Handled = true;
            var viewer = Find<ScrollViewer>("RuleScroll");
            if (args.Delta > 0) viewer.LineUp();
            else viewer.LineDown();
        }

        private void UpdateRuleList()
        {
            bool filtering = search.Text.Trim().Length != 0;
            Find<FrameworkElement>("TrafficBar").Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            Find<FrameworkElement>("EmptyRules").Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            search.IsEnabled = rows.Count > 0;
            Find<Button>("AddHere").Visibility = selectedApp == null && rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            Find<FrameworkElement>("NoMatches").Visibility = rows.Count > 0 && visibleRules.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
            Find<FrameworkElement>("RuleTable").Visibility = visibleRules.IsEmpty || history[position] == "TrafficPage" ? Visibility.Collapsed : Visibility.Visible;
            Find<FrameworkElement>("TrafficSummary").Visibility = visibleRules.IsEmpty || history[position] == "Overview" ? Visibility.Collapsed : Visibility.Visible;
            Find<TextBlock>("RuleCount").Text = selectedApp != null ? "" : filtering ? ruleList.Items.Count + " / " + rows.Count : rows.Count.ToString();
            Find<Button>("ClearSearch").Visibility = search.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            Find<TextBlock>("SearchHint").Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        internal static Dictionary<string, Family> ChooseRules(IEnumerable<RuleRow> rows, ProbeHistory probes, HashSet<string> missing)
        {
            if (probes == null) probes = new ProbeHistory();
            var decisions = new Dictionary<string, Family>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                Family family = probes.Restriction(row.Selected);
                if (family == Family.Any) continue;
                foreach (string path in row.Profile.ProgramPaths)
                {
                    if (!missing.Contains(path)) decisions.Add(path, family);
                }
            }
            return decisions;
        }

        private void NetworkChanged(object sender, EventArgs args)
        {
            // Invalidate queued transfer consent even while the UI is busy.
            downloads.Invalidate();
            Window.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (closed) return;
                Invalidate("网络已变化", null, true);
            }));
        }

        private void DisableProbes()
        {
            probeConsent = false;
            probeTimer.Stop();
            probeButton.IsEnabled = false;
            Find<CheckBox>("PublicProbes").IsChecked = false;
        }

        private void ClearProbe(string label)
        {
            ShowProbe("4", null);
            ShowProbe("6", null);
            Find<TextBlock>("ProbeTime").Text = label;
        }

        private void Invalidate(string label, ObservationContext next = null, bool downloadsInvalidated = false)
        {
            if (!downloadsInvalidated) downloads.Invalidate();
            DisableProbes();
            networkRevision++;
            probes.Reset(next);
            ClearProbe(label);
            Reconcile(true);
        }

        private async Task Probe()
        {
            if (closed || measuring || !probeConsent) return;
            measuring = true;
            probeButton.IsEnabled = false;
            Find<TextBlock>("ProbeTime").Text = "正在探测…";
            var rotation = Find<RotateTransform>("RefreshRotation");
            if (SystemParameters.ClientAreaAnimation)
                rotation.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1))
                    { RepeatBehavior = RepeatBehavior.Forever });
            try
            {
                int revision = networkRevision;
                var before = await Task.Run(() => ObservationContext.Read());
                if (closed || revision != networkRevision) return;
                if (probes.Context == null) probes.Reset(before);
                else if (!before.Matches(probes.Context)) { Invalidate("网络环境已变化", before); return; }
                revision = networkRevision;
                var snapshot = await NetworkProbe.Measure();
                var after = await Task.Run(() => ObservationContext.Read());
                if (closed || revision != networkRevision) return;
                if (!after.Matches(before))
                {
                    Invalidate("网络变化，结果已丢弃", after);
                    return;
                }
                probes.Record(snapshot);
                ShowProbe("4", snapshot.Samples4);
                ShowProbe("6", snapshot.Samples6);
                Find<TextBlock>("ProbeTime").Text = "上次探测 " + snapshot.Time.ToString("HH:mm:ss");
                Reconcile();
            }
            catch (Exception ex)
            {
                if (closed) return;
                probes.Reset(probes.Context);
                ShowProbe("4", new int?[0]);
                ShowProbe("6", new int?[0]);
                Find<TextBlock>("ProbeTime").Text = "探测失败";
                SetNotice("无法完成网络探测。" + ex.Message, true);
                Reconcile();
            }
            finally
            {
                rotation.BeginAnimation(RotateTransform.AngleProperty, null);
                measuring = false;
                if (!closed) probeButton.IsEnabled = probeConsent;
            }
        }

        private void ShowProbe(string protocol, int?[] samples)
        {
            bool pending = samples == null;
            if (pending) samples = new int?[0];
            int[] times = samples.Where(ms => ms.HasValue).Select(ms => ms.Value).ToArray();
            Find<ContentControl>("Probe" + protocol).Content = new
            {
                Protocol = "IPv" + protocol,
                Latency = times.Length == 0 ? "—" : Math.Round(times.Average()) + " ms",
                Reach = pending ? (probeConsent ? "等待探测" : "未开启探测") : samples.Length == 0 ? "探测失败" : times.Length + " / " + samples.Length + " 连通",
                Status = pending ? Brushes.LightGray : times.Length == 0 ? Brushes.OrangeRed :
                    times.Length == samples.Length ? Brushes.MediumSeaGreen : Brushes.Orange,
                Ali = SampleTime(samples, 0),
                Cloudflare = SampleTime(samples, 1)
            };
        }

        private static string SampleTime(int?[] samples, int index)
        {
            if (samples.Length <= index) return "—";
            return samples[index].HasValue ? samples[index] + " ms" : "未连通";
        }

        private async Task RefreshTcp()
        {
            if (readingTcp || closed || rows.Count == 0) return;
            readingTcp = true;
            int epoch = generation;
            string[] paths = rows.SelectMany(row => row.Profile.ProgramPaths).ToArray();
            try
            {
                var environment = await Task.Run(() => ObservationContext.Read());
                if (closed || epoch != generation) return;
                if (probes.Context == null) probes.Reset(environment);
                else if (!environment.Matches(probes.Context))
                {
                    Invalidate("网络或代理已变化", environment);
                    return;
                }
                var files = await Task.Run(() => paths.ToDictionary(path => path, ProgramStamp.Read, StringComparer.OrdinalIgnoreCase));
                if (closed || epoch != generation) return;
                if (paths.Any(path => !fileStamps.ContainsKey(path) || fileStamps[path] != files[path]))
                {
                    Reconcile(true, files);
                    return;
                }
                var counts = await Task.Run(() => ProcessNetwork.ReadConnections(paths));
                if (closed || epoch != generation) return;
                foreach (var row in rows)
                {
                    row.ShowTcp(counts);
                    row.Describe(probes);
                }
                if (selectedApp != null && !readingDns && selectedApp.Observation.NeedsDns(DateTime.UtcNow))
                    RefreshDns(selectedApp);
            }
            catch (Exception)
            {
                if (closed || epoch != generation) return;
                foreach (var row in rows) { row.ShowTcp(null); row.Describe(probes); }
            }
            finally { readingTcp = false; }
        }

        private async void RefreshDns(RuleRow row)
        {
            readingDns = true;
            int revision = row.Observation.Revision;
            var paths = row.Profile.ProgramPaths;
            DateTime started = DateTime.UtcNow;
            try
            {
                var evidence = await Task.Run(() => DnsEvidence.Read(ProcessNetwork.ServiceEndpoints(paths)));
                if (closed || selectedApp != row) return;
                row.Observation.Dns(evidence, revision, started);
                row.Describe(probes);
            }
            catch (Exception) { /* Optional system cache. A failed lookup conveys no service identity. */ }
            finally { readingDns = false; }
        }

        private async void AddProgram()
        {
            try
            {
                var picker = new ProgramPicker(Window, rows.Select(row => row.Profile), session != null, () => closeUnconfirmed);
                AppCandidate choice = picker.Choose();
                if (choice == null) return;
                string path = Profile.NormalizePath(choice.MainPath);
                if (!File.Exists(path)) throw new FileNotFoundException("所选应用的主程序已找不到，请重新选择。");
                var existing = rows.FirstOrDefault(row => row.Profile.ProgramPaths.Contains(path, StringComparer.OrdinalIgnoreCase));
                if (existing != null && !String.Equals(existing.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    SetNotice("所选程序已由「" + existing.Name + "」的规则管理。", true);
                    return;
                }

                var otherPaths = new HashSet<string>(rows.Where(row => row != existing).SelectMany(row => row.Profile.ProgramPaths), StringComparer.OrdinalIgnoreCase);
                var related = choice.Programs.Skip(1).Select(program => Profile.NormalizePath(program.Path)).Where(File.Exists).ToArray();
                int alreadyConfigured = related.Count(otherPaths.Contains);
                var companions = related.Where(program => !otherPaths.Contains(program));
                var existingPaths = existing == null ? new string[0] : existing.Profile.ProgramPaths.Skip(1);
                var profile = new Profile(path, existing == null ? picker.ChosenMode : existing.Selected, choice.Name, existingPaths.Concat(companions));

                if (existing != null && profile.ProgramPaths.Count == existing.Profile.ProgramPaths.Count)
                {
                    SetNotice("「" + existing.Name + "」已经在列表中。" + ExistingRulesNote(alreadyConfigured), true);
                    return;
                }

                var added = existing == null ? new RuleRow(profile) : null;
                var updated = existing == null ? rows.Select(row => row.Profile).Concat(new[] { profile })
                    : rows.Select(row => row == existing ? profile : row.Profile);
                if (!Save(updated)) return;
                if (added != null) rows.Add(added);
                else existing.SetProfile(profile);
                Navigate("Overview");
                search.Clear();
                if (added != null) Find<ScrollViewer>("RuleScroll").ScrollToEnd();
                SetNotice((added == null ? "已更新「" : "已添加「") + profile.Name + "」，对应 " + profile.ProgramPaths.Count
                    + " 个程序文件。" + ExistingRulesNote(alreadyConfigured), false);
                Reconcile(true);
                await RefreshTcp();
            }
            catch (Exception ex) { SetNotice("无法添加该程序。" + ex.Message, true); }
        }

        private static string ExistingRulesNote(int count) { return count > 0 ? " 另有 " + count + " 个程序文件已有独立规则。" : ""; }

        private void PolicyChanged(object sender, SelectionChangedEventArgs args)
        {
            var combo = args.OriginalSource as ComboBox;
            if (combo == null || combo.Name != "ChoosePolicy" || !(combo.SelectedValue is Mode)) return;
            var row = (RuleRow)combo.DataContext;
            var mode = (Mode)combo.SelectedValue;
            if (row == null || mode == row.Selected) return;
            var profile = row.Profile.WithMode(mode);
            if (!Save(rows.Select(item => item == row ? profile : item.Profile)))
            {
                combo.Dispatcher.BeginInvoke(new System.Action(() => combo.GetBindingExpression(ComboBox.SelectedValueProperty).UpdateTarget()));
                return;
            }
            row.SetProfile(profile);
            SetNotice("已保存「" + row.Name + "」的策略" + (session == null && mode != Mode.Windows && mode != Mode.Automatic
                ? "，启用规则后生效。" : "。"), false);
            Reconcile(true);
        }

        private void RuleButtonClick(object sender, RoutedEventArgs args)
        {
            var button = args.OriginalSource as Button;
            if (button == null) return;
            var row = (RuleRow)button.DataContext;
            if (row == null) return;
            if (button.Name == "RuleDetails")
            {
                ShowRuleDetails(row);
                return;
            }
            if (button.Name != "RemoveRule" || !Save(rows.Where(item => item != row).Select(item => item.Profile))) return;
            removed = row.Profile;
            removedIndex = rows.IndexOf(row);
            if (selectedApp == row) Navigate("Overview");
            position -= history.Take(position).Count(page => page == row.Path);
            history.RemoveAll(page => page == row.Path);
            rows.Remove(row);
            ShowPage();
            if (rows.Count == 0) search.Clear();
            undo.Visibility = Visibility.Visible;
            undo.ToolTip = "恢复「" + row.Name + "」及原策略 (Ctrl+Z)";
            SetNotice("已移除「" + row.Name + "」的规则。", false);
            Reconcile(true);
            if (rows.Count == 0) StopMonitor();
        }

        private async void UndoRemove()
        {
            if (removed == null) return;
            var restored = new RuleRow(removed);
            var profiles = rows.Select(item => item.Profile).ToList();
            profiles.Insert(removedIndex, removed);
            if (!Save(profiles)) return;
            rows.Insert(removedIndex, restored);
            Navigate("Overview");
            search.Clear();
            SetNotice("已恢复「" + restored.Name + "」及原策略。", false);
            Reconcile(true);
            await RefreshTcp();
        }

        private void ShowRuleDetails(RuleRow row)
        {
            var details = Launcher.Load<Window>("RuleDetails.xaml");
            details.Owner = Window;
            details.DataContext = row;
            details.ShowDialog();
        }

        private bool Save(IEnumerable<Profile> profiles)
        {
            try { store.Save(profiles); }
            catch (Exception ex) { SetNotice("规则未能保存。" + ex.Message, true); return false; }
            removed = null;
            undo.Visibility = Visibility.Collapsed;
            SetNotice(DefaultNotice, false);
            return true;
        }

        private void SetNotice(string text, bool attention)
        {
            var notice = Find<TextBlock>("Notice");
            notice.Text = text;
            notice.Foreground = attention ? warn : quiet;
        }

        private void ShowHelp()
        {
            var help = Launcher.Load<Window>("PolicyHelp.xaml");
            help.Owner = Window;
            ((ItemsControl)help.FindName("Policies")).ItemsSource = PolicyChoice.All;
            help.ShowDialog();
        }
    }
}
