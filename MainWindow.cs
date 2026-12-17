using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Ellipse = System.Windows.Shapes.Ellipse;

namespace DualRoute
{
    internal class TcpDisplay : INotifyPropertyChanged
    {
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
        public Profile Profile { get; private set; }
        public Family AppliedFamily { get; set; }
        public string Path { get { return Profile.Path; } }
        public string Name { get; private set; }
        public string DetailLabel { get { return Files.Length + " 个程序文件" + (MissingCount == 0 ? "" : " · " + MissingCount + " 个找不到"); } }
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
            if (Profile.Mode != profile.Mode) AppliedFamily = Family.Any;
            if (!Profile.ProgramPaths.SequenceEqual(profile.ProgramPaths, StringComparer.OrdinalIgnoreCase))
                Files = profile.ProgramPaths.Select((path, index) => new RuleFile(path, index)).ToArray();
            Profile = profile;
            Name = profile.Name ?? Name;
            Notify("Name", "Selected", "PolicyName", "PolicyHelp", "RemoveName", "DetailName", "DetailLabel");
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
            int v4 = 0, v6 = 0;
            bool complete = true;
            foreach (RuleFile file in Files)
            {
                ProcessNetwork.TcpCounts entry = null;
                if (counts != null) counts.TryGetValue(file.Path, out entry);
                file.ShowTcp(entry);
                if (entry == null) { complete = false; continue; }
                v4 += entry.V4;
                v6 += entry.V6;
            }
            string oldNote = ConnectionNote;
            if (complete) SetCounts(v4, v6);
            else SetCounts(null, null);
            if (oldNote != ConnectionNote) Notify("ConnectionNote");
        }

        public bool Matches(string term)
        {
            return Name.IndexOf(term, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
                Files.Any(file => System.IO.Path.GetFileName(file.Path).IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0);
        }
    }

    internal sealed class MainWindow
    {
        private const string DefaultNotice = "切换协议可能中断原有传输。暂停或退出会撤销规则。";
        private readonly ProfileStore store;
        private readonly bool elevated;
        private readonly DispatcherTimer probeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        private readonly DispatcherTimer tcpTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        private readonly ObservableCollection<RuleRow> rows = new ObservableCollection<RuleRow>();
        private readonly Button toggle;
        private readonly Button add;
        private readonly Button probeButton;
        private readonly ItemsControl ruleList;
        private readonly TextBox search;
        private readonly ICollectionView visibleRules;
        private readonly Brush mint, lilac, warn, muted, quiet, greenBadge, purpleBadge, neutralBadge;
        private bool readable = true;
        private bool closed;
        private bool measuring;
        private bool readingTcp;
        private ProbeSnapshot snapshot;
        private WfpSession session;

        public Window Window { get; private set; }

        public MainWindow(ProfileStore store, bool elevated, bool startEnabled)
        {
            this.store = store;
            this.elevated = elevated;
            Window = Launcher.Load<Window>("MainWindow.xaml");
            Launcher.DarkTitlebar(Window);
            toggle = Find<Button>("Toggle");
            add = Find<Button>("AddProgram");
            probeButton = Find<Button>("ProbeButton");
            ruleList = Find<ItemsControl>("RuleList");
            search = Find<TextBox>("RuleSearch");
            visibleRules = CollectionViewSource.GetDefaultView(rows);
            visibleRules.Filter = item => ((RuleRow)item).Matches(search.Text.Trim());
            ruleList.ItemsSource = visibleRules;
            search.TextChanged += (sender, args) =>
            {
                visibleRules.Refresh();
                Find<ScrollViewer>("RuleScroll").ScrollToTop();
                UpdateRuleList();
            };
            Find<Button>("ClearSearch").Click += (sender, args) => { search.Clear(); search.Focus(); };
            Window.PreviewKeyDown += (sender, args) =>
            {
                if (args.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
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
            };
            mint = (Brush)Window.FindResource("Mint");
            lilac = (Brush)Window.FindResource("Lilac");
            warn = (Brush)Window.FindResource("Warn");
            muted = (Brush)Window.FindResource("Muted");
            quiet = (Brush)Window.FindResource("Quiet");
            greenBadge = BrushFrom("#203A37");
            purpleBadge = BrushFrom("#302D48");
            neutralBadge = BrushFrom("#263545");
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

            toggle.Click += (sender, args) => Toggle();
            add.Click += (sender, args) => AddProgram();
            probeButton.Click += async (sender, args) => await Probe();
            Find<Button>("HelpButton").Click += (sender, args) => ShowHelp();
            ruleList.AddHandler(ComboBox.SelectionChangedEvent, new SelectionChangedEventHandler(PolicyChanged));
            ruleList.AddHandler(Button.ClickEvent, new RoutedEventHandler(RuleButtonClick));
            probeTimer.Tick += async (sender, args) => await Probe();
            tcpTimer.Tick += async (sender, args) => await RefreshTcp();

            Window.Loaded += async (sender, args) =>
            {
                Reconcile();
                if (startEnabled && toggle.IsEnabled) Toggle();
                probeTimer.Start();
                tcpTimer.Start();
                await Task.WhenAll(Probe(), RefreshTcp());
            };
            Window.Closed += (sender, args) =>
            {
                closed = true;
                probeTimer.Stop();
                tcpTimer.Stop();
                StopSession();
            };
        }

        private T Find<T>(string name) where T : class { return (T)Window.FindName(name); }

        private static Brush BrushFrom(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        private async void Toggle()
        {
            SetNotice(DefaultNotice, false);
            if (session != null)
            {
                StopSession();
                Reconcile();
                SetNotice("已撤销规则。启用时会重新检查所选程序。", false);
                return;
            }

            if (!elevated)
            {
                try
                {
                    using (Process.Start(new ProcessStartInfo(Launcher.ExePath, "--enable")
                    {
                        UseShellExecute = true,
                        Verb = "runas",
                        WorkingDirectory = Path.GetDirectoryName(Launcher.ExePath),
                    })) { }
                    Window.Close();
                }
                catch (Win32Exception ex)
                {
                    SetNotice(ex.NativeErrorCode == 1223 ? "已取消管理员授权，规则仍处于暂停状态。" : "无法以管理员身份启动。" + ex.Message, true);
                }
                return;
            }

            try
            {
                session = new WfpSession();
                if (snapshot != null && DateTime.Now - snapshot.Time > TimeSpan.FromMinutes(1)) snapshot = null;
                Reconcile();
            }
            catch (WfpException ex)
            {
                SetNotice(ex.Message, true);
                Reconcile();
            }
            if (session != null && snapshot == null) await Probe();
        }

        private void StopSession()
        {
            if (session == null) return;
            session.Dispose();
            session = null;
        }

        private void Reconcile()
        {
            var missing = new HashSet<string>(rows.SelectMany(row => row.Profile.ProgramPaths).Where(path => !File.Exists(path)), StringComparer.OrdinalIgnoreCase);
            Dictionary<string, Family> decisions = null;
            if (session != null)
            {
                decisions = ChooseRules(rows, snapshot, missing);
                try { session.Apply(decisions); }
                catch (WfpException ex)
                {
                    StopSession();
                    decisions.Clear();
                    SetNotice("本次更新未能生效，已暂停全部规则。" + ex.Message, true);
                }
            }

            foreach (var row in rows)
            {
                Family family = Family.Any;
                row.ShowMissing(missing);
                string availablePath = row.Profile.ProgramPaths.FirstOrDefault(path => !missing.Contains(path));
                if (availablePath != null && decisions != null) decisions.TryGetValue(availablePath, out family);
                row.AppliedFamily = family;
                if (availablePath == null) row.ShowEffective("找不到文件", "应用可能已更新或迁移，请从新窗口重新添加。", warn, neutralBadge);
                else if (row.Selected == Mode.Windows) row.ShowEffective("跟随 Windows", row.PolicyHelp, muted, neutralBadge);
                else if (session == null) row.ShowEffective("未启用", "点击启用规则后，此策略才会生效。", muted, neutralBadge);
                else if (family == Family.IPv4) row.ShowEffective("仅 IPv4", "阻止 IPv6 出站连接。已建立的连接在下一次收发时复查，保留本机回环。", mint, greenBadge);
                else if (family == Family.IPv6) row.ShowEffective("仅 IPv6", "阻止 IPv4 出站连接。已建立的连接在下一次收发时复查，保留本机回环。", lilac, purpleBadge);
                else if (snapshot == null) row.ShowEffective("等待探测", "探测结束前跟随 Windows。", muted, neutralBadge);
                else row.ShowEffective("跟随 Windows", "两种协议的探测点均未连通，当前允许两种协议。", warn, neutralBadge);
            }

            bool active = session != null;
            Find<TextBlock>("StateLabel").Text = active ? "规则已启用" : "已暂停";
            Find<Ellipse>("StateDot").Fill = active ? mint : quiet;
            Find<TextBlock>("ToggleLabel").Text = active ? "暂停规则" : "启用规则";
            toggle.Style = (Style)Window.FindResource(active ? typeof(Button) : (object)"PrimaryButton");
            toggle.IsEnabled = readable && (active || rows.Any(row => row.Selected != Mode.Windows && row.Profile.ProgramPaths.Any(path => !missing.Contains(path))));
            toggle.ToolTip = toggle.IsEnabled ? "启用需要管理员权限。暂停会撤销已启用的规则。" : "先添加应用并选择一项联网策略。";
            add.IsEnabled = readable;
            UpdateRuleList();
        }

        private void UpdateRuleList()
        {
            bool filtering = search.Text.Trim().Length != 0;
            Find<FrameworkElement>("EmptyRules").Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Find<FrameworkElement>("NoMatches").Visibility = rows.Count > 0 && visibleRules.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
            Find<FrameworkElement>("RuleTable").Visibility = visibleRules.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
            Find<TextBlock>("RuleCount").Text = filtering ? ruleList.Items.Count + " / " + rows.Count : rows.Count.ToString();
            Find<Button>("ClearSearch").Visibility = search.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            Find<TextBlock>("SearchHint").Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        internal static Dictionary<string, Family> ChooseRules(IEnumerable<RuleRow> rows, ProbeSnapshot snapshot, HashSet<string> missing)
        {
            var decisions = new Dictionary<string, Family>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                Family family = Policy.Select(row.Selected, snapshot, row.AppliedFamily);
                if (family == Family.Any) continue;
                foreach (string path in row.Profile.ProgramPaths)
                {
                    if (!missing.Contains(path)) decisions.Add(path, family);
                }
            }
            return decisions;
        }

        private async Task Probe()
        {
            if (closed || measuring) return;
            measuring = true;
            probeButton.IsEnabled = false;
            Find<TextBlock>("ProbeTime").Text = "正在探测…";
            try
            {
                snapshot = await NetworkProbe.Measure();
                if (closed) return;
                ShowProbe("4", snapshot.Samples4);
                ShowProbe("6", snapshot.Samples6);
                Find<TextBlock>("ProbeTime").Text = "上次探测 " + snapshot.Time.ToString("HH:mm:ss");
                Reconcile();
            }
            catch (Exception ex)
            {
                if (closed) return;
                snapshot = null;
                ShowProbe("4", new int?[0]);
                ShowProbe("6", new int?[0]);
                Find<TextBlock>("ProbeTime").Text = "探测失败";
                SetNotice("无法完成网络探测。" + ex.Message, true);
                Reconcile();
            }
            finally
            {
                measuring = false;
                if (!closed) probeButton.IsEnabled = true;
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
                Latency = times.Length == 0 ? "—" : Math.Round(times.Average()).ToString(),
                Reach = pending ? "等待探测" : samples.Length == 0 ? "探测失败" : times.Length + " / " + samples.Length + " 连通",
                Status = pending ? quiet : times.Length == 0 ? warn : (protocol == "4" ? mint : lilac),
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
            string[] paths = rows.SelectMany(row => row.Profile.ProgramPaths).ToArray();
            try
            {
                var counts = await Task.Run(() => ProcessNetwork.ReadConnections(paths));
                if (closed) return;
                foreach (var row in rows) row.ShowTcp(counts);
            }
            catch (Win32Exception) { if (!closed) foreach (var row in rows) row.ShowTcp(null); }
            catch (InvalidDataException) { if (!closed) foreach (var row in rows) row.ShowTcp(null); }
            finally { readingTcp = false; }
        }

        private async void AddProgram()
        {
            try
            {
                AppCandidate choice = new ProgramPicker(Window).Choose();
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
                var profile = new Profile(path, existing == null ? Mode.Automatic : existing.Selected, choice.Name, existingPaths.Concat(companions));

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
                search.Clear();
                if (added != null) Find<ScrollViewer>("RuleScroll").ScrollToEnd();
                SetNotice((added == null ? "已更新「" : "已添加「") + profile.Name + "」，对应 " + profile.ProgramPaths.Count
                    + " 个程序文件。" + ExistingRulesNote(alreadyConfigured), false);
                Reconcile();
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
            Reconcile();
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
            rows.Remove(row);
            Reconcile();
        }

        private void ShowRuleDetails(RuleRow row)
        {
            var details = Launcher.Load<Window>("RuleDetails.xaml");
            details.Owner = Window;
            Launcher.DarkTitlebar(details);
            details.DataContext = row;
            details.ShowDialog();
        }

        private bool Save(IEnumerable<Profile> profiles)
        {
            try { store.Save(profiles); }
            catch (Exception ex) { SetNotice("规则未能保存。" + ex.Message, true); return false; }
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
            Launcher.DarkTitlebar(help);
            ((ItemsControl)help.FindName("Policies")).ItemsSource = PolicyChoice.All;
            help.ShowDialog();
        }
    }
}
