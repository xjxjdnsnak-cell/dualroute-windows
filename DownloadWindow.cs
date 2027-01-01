using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;

namespace DualRoute
{
    // One user-initiated download at a time. Only the running process owns the
    // quality history and reservation total. Never persist URLs or credentials.
    internal sealed class DownloadWindow
    {
        public readonly Window Window;
        private readonly TransferEngine engine;
        private readonly StackPanel fields = new StackPanel();
        private readonly TextBox url, size, hash, service, pin, rate4, rate6, budget, floor, cap;
        private readonly RadioButton performance, economy, strict;
        private readonly CheckBox allow4, explore, compatibility;
        private readonly TextBlock state;
        private readonly Button start, cancel;
        private CancellationTokenSource active;
        private bool closing;

        public DownloadWindow(Window owner, TransferEngine engine)
        {
            this.engine = engine;
            Window = new Window
            {
                Title = "智能下载 · 双栈", Owner = owner, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = 750,
                Height = Math.Min(815, SystemParameters.WorkArea.Height - 32), MinHeight = 460, MinWidth = 605,
                FontSize = 13, FontFamily = owner.FontFamily, Background = owner.Background
            };
            var panel = new DockPanel { Margin = new Thickness(22, 14, 22, 16) };
            Window.Content = panel;
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            DockPanel.SetDock(actions, Dock.Bottom);
            panel.Children.Add(actions);
            cancel = new Button { Content = "取消下载", IsEnabled = false, Padding = new Thickness(12, 5, 12, 5) };
            start = new Button { Name = "SaveDownload", Content = "选择保存位置并确认", Margin = new Thickness(8,0,0,0),
                Padding = cancel.Padding };
            actions.Children.Add(cancel);
            actions.Children.Add(start);
            state = Note("本次运行经济模式已预留 IPv4 正文 " + Traffic.Bytes(engine.Reserved4) + "。");
            DockPanel.SetDock(state, Dock.Bottom);
            panel.Children.Add(state);
            panel.Children.Add(new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            fields.Children.Add(Note("仅下载公开 HTTPS 直链，绕过代理。默认复用已核对地址族的连接，不跟随跳转或重发请求。切换引擎会重置学习历史。"));
            url = Field(fields, "HTTPS 直链", 0);
            var line = Row();
            size = Field(line, "准确文件大小（字节）", 176);
            service = Field(line, "服务标签（必填，同名共享历史）", 200);
            pin = Field(line, "指定 IPv6 地址（保留域名校验）", 222);
            hash = Field(fields, "SHA-256（可选，不填时仅核对 HTTP 200 和长度）", 0);
            var modes = Row();
            performance = Choice(modes, "智能性能 · 允许双族");
            economy = Choice(modes, "IPv6 经济优先");
            strict = Choice(modes, "严格 IPv6");
            strict.IsChecked = true;
            explore = new CheckBox { Content = "允许用本次任务补充另一族样本，不额外发请求", Margin = new Thickness(0,7,0,2) };
            allow4 = new CheckBox { Content = "授权本次经济下载在达到回退条件时使用 IPv4", Margin = explore.Margin };
            fields.Children.Add(explore);
            fields.Children.Add(allow4);
            compatibility = new CheckBox { Content = "使用 1.5 兼容模式（系统 curl，每次独立传输）", Margin = explore.Margin };
            fields.Children.Add(compatibility);
            var costs = Row();
            rate4 = Field(costs, "IPv4 单价（元/GB）", 146);
            rate6 = Field(costs, "IPv6 单价（元/GB）", 146);
            floor = Field(costs, "最低速度（MB/s）", 144);
            budget = Field(costs, "本次运行 IPv4 额度（GB）", 165);
            cap = Field(Row(), "单次 IPv4 正文费上限（元）", 196);
            fields.Children.Add(Note("按实际资费填写，免费填 0。经济模式需 3 个 IPv6 样本，最近两次失败或低于最低速度，且本次授权和两项限额都满足，才会切换。先预留整个文件大小，失败不返还，连续两次后复核 IPv6。"));
            fields.Children.Add(Note("严格模式请填写 IPv6 目标或指定地址，不自动查 DNS。仅约束本工具的目标连接，不能保证零扣费。系统证书查询、隧道和地址转换可能另行计费。下载费用按正文估算，独立于各应用的月度提醒。"));
            Action update = () =>
            {
                explore.IsEnabled = performance.IsChecked == true;
                allow4.IsEnabled = economy.IsChecked == true;
                floor.IsEnabled = budget.IsEnabled = cap.IsEnabled = allow4.IsEnabled && allow4.IsChecked == true;
            };
            Action reset = () => { allow4.IsChecked = false; explore.IsChecked = false; update(); };
            compatibility.Click += (s, e) => reset();
            foreach (var radio in new[] { performance, economy, strict }) radio.Checked += (s, e) => reset();
            foreach (var input in new[] { url, service, size, pin, hash }) input.TextChanged += (s, e) => reset();
            allow4.Checked += (s, e) => update();
            allow4.Unchecked += (s, e) => update();
            update();
            start.Click += async (s, e) => await Download();
            cancel.Click += (s, e) => { if (active != null) active.Cancel(); };
            Window.Closing += (s, e) =>
            {
                if (active == null) return;
                e.Cancel = true;
                closing = true;
                active.Cancel();
            };
        }

        private WrapPanel Row()
        {
            var panel = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            fields.Children.Add(panel);
            return panel;
        }

        private static RadioButton Choice(Panel panel, string text)
        {
            var radio = new RadioButton { Content = text, GroupName = "Goal", Margin = new Thickness(0, 8, 20, 6) };
            panel.Children.Add(radio);
            return radio;
        }

        private static TextBlock Note(string text)
        {
            return new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 19, Margin = new Thickness(0,6,0,6) };
        }

        private static TextBox Field(Panel panel, string name, int width)
        {
            var stack = new StackPanel { Margin = new Thickness(0,0,10,0) };
            if (width > 0) stack.Width = width;
            stack.Children.Add(Note(name));
            var box = new TextBox { Padding = new Thickness(6,3,6,3), MaxLength = 4096 };
            AutomationProperties.SetName(box, name);
            stack.Children.Add(box);
            panel.Children.Add(stack);
            return box;
        }

        private static decimal Number(TextBox input)
        {
            decimal value;
            if (!UsageWindow.Number(input.Text, out value))
                throw new ArgumentException("请填写单价及已启用的费用条件，免费或不限最低速度请填 0。");
            return value;
        }

        private TransferRequest Read()
        {
            Uri uri;
            long bytes;
            if (String.IsNullOrWhiteSpace(service.Text)) throw new ArgumentException("请为本项服务命名，例如“游戏更新”。不同用途请分开。");
            if (!Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out uri) || uri.Scheme != "https")
                throw new ArgumentException("请填写完整 HTTPS 文件直链。");
            if (!Int64.TryParse(size.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out bytes) || bytes < 1)
                throw new ArgumentException("请填写准确的文件字节数。");
            bool paid = economy.IsChecked == true && allow4.IsChecked == true;
            bool fast = performance.IsChecked == true;
            return new TransferRequest
            {
                Target = uri, Service = service.Text.Trim(), ExpectedBytes = bytes, Pin6 = pin.Text.Trim(), Sha256 = hash.Text.Trim(),
                Mode = fast ? TransferMode.Performance : paid || economy.IsChecked == true ? TransferMode.Economy : TransferMode.Strict6,
                Explore = fast && explore.IsChecked == true, AllowPaid4 = fast || paid,
                Compatibility = compatibility.IsChecked == true,
                Budget4 = paid ? (long)(Number(budget) * 1000000000m) : 0,
                MaximumFallbackCost = paid ? Number(cap) : 0,
                MinimumBytesPerSecond = paid ? (long)(Number(floor) * 1000000m) : 0,
                UnitPrice4 = Number(rate4), UnitPrice6 = Number(rate6)
            };
        }

        private static string Ms(double value) { return value < 0 ? "未知" : value.ToString("0.0") + " ms"; }

        private async Task Download()
        {
            if (active != null) return;
            try
            {
                var request = Read();
                var picker = new SaveFileDialog { FileName = "download.bin", AddExtension = false, OverwritePrompt = true,
                    Title = "保存到本地新文件（不会覆盖）" };
                if (picker.ShowDialog(Window) != true) return;
                request.Output = picker.FileName;
                request.AuthorizedRevision = engine.Revision;
                bool dns = request.Target.HostNameType == UriHostNameType.Dns && request.Pin6.Length == 0;
                var body = request.ExpectedBytes / 1000000000m;
                string confirm = request.Target.IdnHost + "  ·  " + request.Service + "  ·  " + request.ExpectedBytes + " 字节\n" +
                    (request.AllowPaid4 ? "本次允许 IPv4。按正文估算 IPv4 约 " + UsageLedger.Cost(body * request.UnitPrice4) + " 元。" :
                    "目标连接仅 IPv6。") + "IPv6 约 " + UsageLedger.Cost(body * request.UnitPrice6) + " 元。\n" +
                    (dns ? "允许系统 DNS 查询，可能消耗 IPv4 流量。\n" : "") +
                    "确认绕过代理直连此服务？系统证书查询等额外流量不受预算约束。";
                if (MessageBox.Show(Window, confirm, "仅授权本次下载", MessageBoxButton.YesNo,
                    MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                request.DirectConfirmed = true;
                request.DnsConfirmed = dns;
                TransferEngine.Validate(request);
                active = new CancellationTokenSource();
                var token = active.Token;
                start.IsEnabled = fields.IsEnabled = false;
                cancel.IsEnabled = true;
                state.Text = "正在连接…";
                request.Progress = new Progress<long>(bytes =>
                {
                    if (active != null && active.Token == token)
                        state.Text = "已接收 " + Traffic.Bytes(bytes) + " / " + Traffic.Bytes(request.ExpectedBytes);
                });
                var result = await Task.Run(() => engine.Run(request, token));
                string family = result.Used == Family.Any ? "地址族未知" : result.Used.ToString();
                state.Text = (result.Success ? "已核对并保存" : "未保存") + " · " + family + " · " + Traffic.Bytes(result.Bytes) +
                    (result.Success ? " · " + (result.Speed / 1000000).ToString("0.##") + " MB/s" : "") +
                    (result.Success ? " · 正文估算 " + UsageLedger.Cost(result.Estimate(request)) + " 元\n" :
                        " · 仅显示已写入的字节，失败请求仍可能计费。\n") +
                    (result.Reused ? "沿用已建立的连接" : "建连 " + Ms(result.ConnectMs) + " · TLS " + Ms(result.TlsMs)) +
                    " · 首字节 " + Ms(result.FirstByteMs) +
                    " · 全程 " + Ms(result.ElapsedMs) +
                    (result.LongestPauseMs >= 250 ? "\n最长文件进度停顿约 " + Ms(result.LongestPauseMs) + "，可能包含磁盘或缓冲等待。" : "") +
                    "\n" + result.Reason;
            }
            catch (ArgumentException ex) { state.Text = ex.Message; }
            catch (OperationCanceledException) { state.Text = "已取消。已传输的流量仍可能计费。"; }
            catch (Exception) { state.Text = "下载未完成。请检查地址、网络、证书和保存目录权限。未自动重发请求。"; }
            finally
            {
                if (active != null)
                {
                    active.Dispose();
                    active = null;
                    start.IsEnabled = fields.IsEnabled = true;
                    cancel.IsEnabled = false;
                    allow4.IsChecked = explore.IsChecked = false;
                    state.Text += "\n本次运行经济模式已预留 IPv4 正文 " + Traffic.Bytes(engine.Reserved4) + "。";
                }
                if (closing) Window.Close();
            }
        }
    }
}
