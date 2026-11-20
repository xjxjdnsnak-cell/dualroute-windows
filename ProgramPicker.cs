using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
        private AppCandidate[] available;
        private Dictionary<string, ProcessNetwork.TcpCounts> counts;
        private AppCandidate selected;
        private Cursor formerCursor;
        private bool targeting;
        private bool closed;

        public ProgramPicker(Window owner)
        {
            window = Launcher.Load<Window>("ProgramPicker.xaml");
            window.Owner = owner;
            Launcher.DarkTitlebar(window);
            programs = Find<ListBox>("Programs");
            confirm = Find<Button>("Confirm");
            target = Find<Button>("TargetWindow");
            search = Find<TextBox>("SearchText");
            windowApps = Find<RadioButton>("WindowApps");
            backgroundApps = Find<RadioButton>("BackgroundApps");
            noResults = Find<TextBlock>("NoResults");

            search.TextChanged += (sender, args) => Filter();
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
                if (args.Key != Key.Escape || !targeting) return;
                CancelTargeting();
                args.Handled = true;
            };
            window.Closed += (sender, args) => { closed = true; CancelTargeting(); };
            window.Loaded += async (sender, args) =>
            {
                search.Focus();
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
            if (available == null) return;
            bool showWindows = windowApps.IsChecked == true;
            var previous = programs.SelectedItem as AppCandidate;
            var matches = available.Where(app => app.HasWindow == showWindows && app.Matches(term)).ToArray();
            programs.ItemsSource = matches;
            if (previous != null && matches.Contains(previous)) programs.SelectedItem = previous;
            if (matches.Length == 0 && term.Length > 0 && available.Any(app => app.HasWindow != showWindows && app.Matches(term)))
                noResults.Text = showWindows ? "切到「后台应用」可以看到匹配项。" : "切到「窗口应用」可以看到匹配项。";
            else noResults.Text = term.Length > 0 ? "没有匹配的应用。" : (showWindows ? "没有识别到窗口应用。" : "没有识别到后台应用。");
            noResults.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Preview()
        {
            var app = programs.SelectedItem as AppCandidate;
            confirm.IsEnabled = app != null;
            Find<FrameworkElement>("SelectHint").Visibility = app == null ? Visibility.Visible : Visibility.Collapsed;
            Find<FrameworkElement>("AppPreview").Visibility = app == null ? Visibility.Collapsed : Visibility.Visible;
            if (app == null) return;

            Find<TextBlock>("PreviewName").Text = app.Name;
            var caption = Find<TextBlock>("PreviewTitle");
            caption.Text = app.Subtitle;
            caption.Visibility = String.Equals(app.Name, app.Subtitle, StringComparison.CurrentCultureIgnoreCase) ? Visibility.Collapsed : Visibility.Visible;
            Find<ItemsControl>("PreviewPrograms").ItemsSource = app.Programs.Select((program, index) => new
            {
                Label = program.FileName + (index == 0 && app.Programs.Length > 1 ? "  ·  主程序" : ""),
                Path = program.Path,
                Connections = DescribeConnections(program.Path),
            }).ToArray();
        }

        private string DescribeConnections(string path)
        {
            ProcessNetwork.TcpCounts value;
            if (counts == null || !counts.TryGetValue(path, out value)) return "TCP 连接 · 未读取";
            return value.V4 == 0 && value.V6 == 0 ? "暂无 TCP 连接" : "TCP 连接 · IPv4 " + value.V4 + "  ·  IPv6 " + value.V6;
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
            try { Finish(AppCandidate.ForFile(Profile.NormalizePath(dialog.FileName))); }
            catch (Exception ex) { Find<TextBlock>("TargetHint").Text = "无法识别该程序。" + ex.Message; }
        }

        private void Finish(AppCandidate app)
        {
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
