using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DualRoute
{
    internal sealed class ProgramPicker
    {
        private const string DragHint = "也可以把准星拖到要管理的窗口。";
        private readonly Window window;
        private readonly ListBox programs;
        private readonly Button confirm;
        private readonly Button target;
        private readonly TextBox search;
        private readonly RadioButton windowApps;
        private readonly RadioButton backgroundApps;
        private readonly TextBlock noResults;
        private readonly ComboBox policy;
        private readonly Dictionary<string, Mode> configured;
        private readonly bool rulesActive;
        private readonly Func<bool> closeUnconfirmed;
        private readonly TextBox host, port;
        private readonly Button test, trial;
        private readonly TextBlock result, trialHint;
        private List<ServiceTarget> suggestions = new List<ServiceTarget>();
        private int suggestion, revision;
        private AppCandidate previewed;
        private ServiceScope scope;
        private bool filling, suggested, validating;
        private readonly DispatcherTimer expiry = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        public Mode ChosenMode { get { return (Mode)policy.SelectedValue; } }
        private AppCandidate[] available;
        private Dictionary<string, ProcessNetwork.TcpCounts> counts;
        private AppCandidate selected;
        private Cursor formerCursor;
        private bool targeting;
        private bool closed;

        public ProgramPicker(Window owner, IEnumerable<Profile> profiles, bool rulesActive, Func<bool> closeUnconfirmed)
        {
            this.rulesActive = rulesActive;
            this.closeUnconfirmed = closeUnconfirmed;
            window = Launcher.Load<Window>("ProgramPicker.xaml");
            window.Owner = owner;
            programs = Find<ListBox>("Programs");
            confirm = Find<Button>("Confirm");
            target = Find<Button>("TargetWindow");
            search = Find<TextBox>("SearchText");
            windowApps = Find<RadioButton>("WindowApps");
            backgroundApps = Find<RadioButton>("BackgroundApps");
            noResults = Find<TextBlock>("NoResults");
            policy = Find<ComboBox>("InitialPolicy");
            policy.ItemsSource = PolicyChoice.All;
            policy.SelectedValue = Mode.Automatic;
            host = Find<TextBox>("ServiceHost");
            port = Find<TextBox>("ServicePort");
            result = Find<TextBlock>("ServiceResult");
            trialHint = Find<TextBlock>("TrialHint");
            test = Find<Button>("TestService");
            trial = Find<Button>("TryIPv6");
            host.TextChanged += (sender, args) => ClearResult();
            port.TextChanged += (sender, args) => ClearResult(suggested);
            test.Click += async (sender, args) => await TestService();
            trial.Click += async (sender, args) => await RunTrial();
            Find<Button>("NextService").Click += (sender, args) =>
            {
                if (suggestions.Count == 0) return;
                suggestion = (suggestion + 1) % suggestions.Count;
                UseSuggestion();
            };
            configured = new Dictionary<string, Mode>(StringComparer.OrdinalIgnoreCase);
            foreach (var profile in profiles)
                foreach (string path in profile.ProgramPaths) configured[path] = profile.Mode;

            search.TextChanged += (sender, args) => Filter();
            Find<Button>("ClearPickerSearch").Click += (sender, args) => { search.Clear(); search.Focus(); };
            windowApps.Checked += (sender, args) => Filter();
            backgroundApps.Checked += (sender, args) => Filter();
            programs.SelectionChanged += (sender, args) =>
            {
                if (!targeting) Find<TextBlock>("TargetHint").Text = DragHint;
                Preview();
            };
            programs.MouseDoubleClick += (sender, args) =>
            {
                if (ItemsControl.ContainerFromElement(programs, (DependencyObject)args.OriginalSource) != null) SelectProgram();
            };
            confirm.Click += (sender, args) => SelectProgram();
            Find<Button>("Browse").Click += (sender, args) => Browse();
            target.PreviewMouseLeftButtonDown += BeginTargeting;
            target.PreviewMouseLeftButtonUp += EndTargeting;
            target.LostMouseCapture += (sender, args) => CancelTargeting();
            window.PreviewKeyDown += (sender, args) =>
            {
                if (args.Key == Key.Escape && targeting) CancelTargeting();
                else if (args.Key == Key.Escape && search.IsKeyboardFocused && search.Text.Length > 0) search.Clear();
                else if (args.Key == Key.Enter && (host.IsKeyboardFocused || port.IsKeyboardFocused))
                {
                    if (test.IsEnabled) test.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                else if (args.Key == Key.Down && search.IsKeyboardFocused && programs.Items.Count > 0)
                {
                    programs.SelectedIndex = 0;
                    programs.ScrollIntoView(programs.SelectedItem);
                    programs.Focus();
                }
                else return;
                args.Handled = true;
            };
            expiry.Tick += async (sender, args) =>
            {
                if (scope == null || validating) return;
                validating = true;
                try { await CheckScope(revision); }
                finally { validating = false; }
            };
            window.Closed += (sender, args) => { closed = true; revision++; expiry.Stop(); CancelTargeting(); };
            window.Loaded += async (sender, args) =>
            {
                search.Focus();
                expiry.Start();
                await LoadCatalog();
            };
        }

        public AppCandidate Choose() { return window.ShowDialog() == true ? selected : null; }

        private T Find<T>(string name) where T : class { return (T)window.FindName(name); }

        private async Task LoadCatalog()
        {
            target.IsEnabled = false;
            try
            {
                available = await Task.Run(() => ApplicationDiscovery.Read(Launcher.ExePath));
                if (closed) return;
                Filter();
                string[] paths = available.SelectMany(app => app.Programs.Select(program => program.Path)).ToArray();
                counts = await Task.Run(() => ProcessNetwork.ReadConnections(paths));
                if (!closed) Preview();
            }
            catch (Exception)
            {
                if (!closed && available == null) noResults.Text = "无法读取应用列表，可拖到窗口或浏览 .exe。";
            }
            finally { if (!closed) target.IsEnabled = true; }
        }

        private void Filter()
        {
            string term = search.Text.Trim();
            Find<TextBlock>("SearchPlaceholder").Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Find<Button>("ClearPickerSearch").Visibility = search.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            Find<FrameworkElement>("CategoryTabs").Visibility = term.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var results = Find<TextBlock>("SearchResults");
            results.Visibility = term.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (available == null) return;
            bool showWindows = windowApps.IsChecked == true;
            var previous = programs.SelectedItem as AppCandidate;
            var matches = term.Length == 0 ? available.Where(app => app.HasWindow == showWindows).ToArray()
                : available.Where(app => app.Matches(term)).OrderByDescending(app => app.HasWindow).ToArray();
            results.Text = "窗口和后台应用  ·  " + matches.Length + " 个结果";
            programs.ItemsSource = matches;
            if (previous != null && matches.Contains(previous)) programs.SelectedItem = previous;
            noResults.Text = term.Length > 0 ? "没有匹配的应用。也可以浏览 .exe 文件。" : (showWindows ? "没有识别到窗口应用。" : "没有识别到后台应用。");
            noResults.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Preview()
        {
            var app = programs.SelectedItem as AppCandidate;
            if (previewed != app)
            {
                previewed = app;
                scope = null;
                revision++;
                if (app != null) PrepareTests(app);
            }
            confirm.IsEnabled = app != null;
            confirm.Content = "添加应用";
            Find<FrameworkElement>("SelectHint").Visibility = app == null ? Visibility.Visible : Visibility.Collapsed;
            Find<FrameworkElement>("AppPreview").Visibility = app == null ? Visibility.Collapsed : Visibility.Visible;
            if (app == null) return;

            Mode existing;
            bool hasRule = configured.TryGetValue(app.MainPath, out existing);
            if (hasRule) confirm.Content = AlreadyIncluded(app) ? "完成" : "补全程序";
            if (hasRule || !policy.IsEnabled) policy.SelectedValue = hasRule ? existing : Mode.Automatic;
            policy.IsEnabled = !hasRule;
            Find<TextBlock>("PolicyLabel").Text = hasRule ? "已有策略" : "联网策略";
            Find<ScrollViewer>("AppPreview").ScrollToTop();
            Find<TextBlock>("PreviewName").Text = app.Name;
            Find<Image>("PreviewIcon").Source = app.Icon;
            Find<TextBlock>("PreviewCount").Text = "包含 " + app.Programs.Length + " 个程序文件";
            var caption = Find<TextBlock>("PreviewTitle");
            caption.Text = app.Subtitle;
            caption.Visibility = String.Equals(app.Name, app.Subtitle, StringComparison.CurrentCultureIgnoreCase) ? Visibility.Collapsed : Visibility.Visible;
            Find<ItemsControl>("PreviewPrograms").ItemsSource = app.Programs.Select((program, index) =>
            {
                var file = new RuleFile(program.Path, index);
                ProcessNetwork.TcpCounts value;
                if (counts != null && counts.TryGetValue(program.Path, out value)) file.ShowTcp(value);
                return file;
            }).ToArray();
        }

        private async void PrepareTests(AppCandidate app)
        {
            suggestions.Clear();
            Find<Button>("NextService").Visibility = Visibility.Collapsed;
            host.Clear();
            port.Text = "443";
            ClearResult();
            Find<TextBlock>("ServiceSource").Text = "可手动填写域名和端口，或使用应用的服务地址。";
            bool conflict = rulesActive && app.Programs.Any(file => configured.ContainsKey(file.Path)
                && configured[file.Path] != Mode.Only6 && configured[file.Path] != Mode.Windows && configured[file.Path] != Mode.Automatic);
            trial.IsEnabled = !conflict && !closeUnconfirmed();
            trialHint.Text = closeUnconfirmed() ? "尚未确认规则撤销，请退出双栈后核对。" :
                conflict ? "已有策略可能冲突，请先暂停规则再试用。" : "临时仅用 IPv6，操作目标应用以检查实际收发。可能中断传输。";
            int current = revision;
            await Task.Delay(250);
            if (closed || current != revision) return;
            List<ServiceTarget> targets;
            var source = await Task.Run(() => new ServiceScope(app));
            if (closed || current != revision) return;
            try { targets = await Task.Run(() => ServiceTarget.Suggest(app)); }
            catch (Exception) { targets = new List<ServiceTarget>(); }
            if (closed || current != revision) return;
            if (targets.Count == 0)
            {
                Find<TextBlock>("ServiceSource").Text = "未识别到服务地址，可手动输入或直接试用。";
                return;
            }
            scope = source;
            if (!await CheckScope(current)) return;
            suggestions = targets;
            suggestion = 0;
            Find<Button>("NextService").Visibility = targets.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            UseSuggestion();
        }

        private void UseSuggestion()
        {
            var target = suggestions[suggestion];
            filling = true;
            host.Text = target.Host;
            host.CaretIndex = 0;
            port.Text = target.Port.ToString();
            filling = false;
            suggested = true;
            Find<TextBlock>("ServiceSource").Text = target.Source;
        }

        private async Task<bool> CheckScope(int current)
        {
            var source = scope;
            bool valid = source == null || await Task.Run(() => source.Valid());
            if (closed || current != revision || source != scope) return false;
            if (valid) return true;
            if (suggested) host.Clear();
            ClearResult();
            result.Text = "候选或测试已过期，或网络及程序有变化。请重新选择或手动核对地址。";
            return false;
        }

        private void ClearResult(bool retainCandidate = false)
        {
            if (!filling && !retainCandidate)
            {
                suggested = false;
                scope = null;
                suggestions.Clear();
                Find<Button>("NextService").Visibility = Visibility.Collapsed;
            }
            revision++;
            test.IsEnabled = !String.IsNullOrWhiteSpace(host.Text);
            Find<TextBlock>("HostHint").Visibility = host.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!retainCandidate) Find<TextBlock>("ServiceSource").Text = "手动指定服务地址和 TCP 端口。";
            result.Text = "仅测试 IPv6 握手。域名解析可能产生 IPv4 费用，节费时请直接填 IPv6 地址。";
            result.Foreground = (System.Windows.Media.Brush)window.FindResource("Quiet");
        }

        private async Task TestService()
        {
            var app = previewed;
            if (app == null) return;
            int current = ++revision;
            test.IsEnabled = false;
            result.Text = "正在尝试 IPv6 连接…";
            if (scope == null)
            {
                var source = await Task.Run(() => new ServiceScope(app));
                if (closed || current != revision) return;
                scope = source;
            }
            if (!await CheckScope(current)) return;
            string message;
            try { message = await ServiceTarget.Test(host.Text, port.Text); }
            catch (Exception) { message = "测试未完成，请检查网络或换一个地址。"; }
            if (closed || current != revision || !await CheckScope(current)) return;
            result.Text = message;
            result.Foreground = (System.Windows.Media.Brush)window.FindResource(message.StartsWith("IPv6 握手成功") ? "Mint" : "Warn");
            test.IsEnabled = true;
        }

        private async Task RunTrial()
        {
            if (closeUnconfirmed())
            {
                trial.IsEnabled = false;
                trialHint.Text = "尚未确认规则撤销，请退出双栈后核对。";
                return;
            }
            var app = previewed;
            if (app == null) return;
            string[] files = app.Programs.Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (files.Any(path => path.Contains("\"") || !File.Exists(path)))
            {
                trialHint.Text = "应用文件已变化，请重新选择。";
                return;
            }
            var args = "--trial " + String.Join(" ", files.Select(path => "\"" + path + "\""));
            var request = new ProcessStartInfo(Launcher.ExePath, args)
            {
                UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(Launcher.ExePath)
            };
            window.IsEnabled = false;
            try
            {
                using (var process = Process.Start(request))
                {
                    await Task.Run(() => process.WaitForExit());
                    if (!closed && previewed == app)
                    {
                        trialHint.Text = TrialWindow.Outcome(process.ExitCode);
                        if (process.ExitCode == TrialWindow.CloseUnconfirmed) trial.IsEnabled = false;
                    }
                }
            }
            catch (Win32Exception ex)
            {
                trialHint.Text = ex.NativeErrorCode == 1223 ? "已取消管理员授权，未试用。" : "无法启动应用测试。" + ex.Message;
            }
            finally { if (!closed) { window.IsEnabled = true; window.Activate(); } }
        }

        private void BeginTargeting(object sender, MouseButtonEventArgs args)
        {
            if (targeting || !target.CaptureMouse()) return;
            target.Focus();
            targeting = true;
            formerCursor = Mouse.OverrideCursor;
            Mouse.OverrideCursor = Cursors.Cross;
            Find<TextBlock>("TargetHint").Text = "在要管理的窗口上松开准星。";
            args.Handled = true;
        }

        private async void EndTargeting(object sender, MouseButtonEventArgs args)
        {
            if (!targeting) return;
            args.Handled = true;
            AppWindow hit = ApplicationDiscovery.AtCursor(Launcher.ExePath);
            CancelTargeting();
            if (hit == null)
            {
                Find<TextBlock>("TargetHint").Text = "未识别到窗口，请拖到目标应用的窗口上再松开。";
                return;
            }

            if (SelectWindow(hit)) return;
            await LoadCatalog();
            if (!closed && !SelectWindow(hit))
                Find<TextBlock>("TargetHint").Text = "未找到对应的应用，可以尝试用名称搜索或浏览 .exe。";
        }

        private void CancelTargeting()
        {
            if (!targeting) return;
            targeting = false;
            Mouse.OverrideCursor = formerCursor;
            if (target.IsMouseCaptured) target.ReleaseMouseCapture();
            Find<TextBlock>("TargetHint").Text = DragHint;
        }

        private bool SelectWindow(AppWindow hit)
        {
            var app = available == null ? null : available.FirstOrDefault(candidate => candidate.Programs.Any(program =>
                String.Equals(program.Path, hit.Path, StringComparison.OrdinalIgnoreCase)));
            if (app == null) return false;
            search.Clear();
            if (app.HasWindow) windowApps.IsChecked = true;
            else backgroundApps.IsChecked = true;
            programs.SelectedItem = app;
            programs.ScrollIntoView(app);
            Find<TextBlock>("TargetHint").Text = "已识别「" + app.Name + "」。";
            return true;
        }

        private void SelectProgram()
        {
            var app = programs.SelectedItem as AppCandidate;
            if (app != null) Finish(app);
        }

        private void Browse()
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择应用的 .exe 文件",
                DefaultExt = ".exe",
                Filter = "Windows 应用程序 (*.exe)|*.exe",
                CheckFileExists = true,
                Multiselect = false,
            };
            if (dialog.ShowDialog(window) != true) return;
            try
            {
                var app = AppCandidate.ForFile(Profile.NormalizePath(dialog.FileName));
                var all = available ?? new AppCandidate[0];
                var existing = all.FirstOrDefault(item => item.Programs.Any(file => String.Equals(file.Path, app.MainPath, StringComparison.OrdinalIgnoreCase)));
                if (existing != null) app = existing;
                else available = new[] { app }.Concat(all).ToArray();
                search.Text = app.MainPath;
                Filter();
                programs.SelectedItem = app;
                programs.ScrollIntoView(app);
            }
            catch (Exception ex) { Find<TextBlock>("TargetHint").Text = "无法识别该程序。" + ex.Message; }
        }

        private bool AlreadyIncluded(AppCandidate app)
        {
            return app.Programs.All(file => configured.ContainsKey(file.Path));
        }

        private void Finish(AppCandidate app)
        {
            if (AlreadyIncluded(app))
            {
                window.DialogResult = false;
                return;
            }
            if (String.Equals(app.MainPath, Launcher.ExePath, StringComparison.OrdinalIgnoreCase))
            {
                Find<TextBlock>("TargetHint").Text = "请选择另一个应用。";
                return;
            }
            selected = app;
            window.DialogResult = true;
        }
    }
}
