using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace DualRoute
{
    internal static class UsageWindow
    {
        public static Window Create(Window owner, UsageLedger ledger, string appPath, string title)
        {
            var plan = ledger.GetPlan(appPath);
            var window = new Window
            {
                Owner = owner, Title = "用量与费用 · " + title, Width = 770, Height = 620,
                MinWidth = 650, MinHeight = 420, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"), FontSize = 13
            };
            var panel = new StackPanel { Margin = new Thickness(22, 15, 22, 18) };
            window.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var heading = Text("用量与费用 · " + title);
            heading.FontSize = 17;
            heading.FontWeight = FontWeights.SemiBold;
            panel.Children.Add(heading);
            panel.Children.Add(Text("只在开启流量监测时累计这组程序的 ETW 收发量。仅在本机保留当月及前两个月的每日汇总，按采样结束日归类。"));

            var fields = new WrapPanel();
            panel.Children.Add(fields);
            var rate4 = Field(fields, "IPv4 单价（元 / GB）", plan == null ? "" : plan.Rate4.ToString());
            var rate6 = Field(fields, "IPv6 单价（元 / GB）", plan == null ? "" : plan.Rate6.ToString());
            var budget = Field(fields, "每月 IPv4 预算（GB，留空或 0 不提醒）",
                plan == null || plan.Budget4 == 0 ? "" : plan.Budget4.ToString());
            var options = new WrapPanel { Margin = new Thickness(0, 12, 0, 5) };
            options.Children.Add(new TextBlock { Text = "计费与预算依据", Margin = new Thickness(0, 0, 20, 0) });
            var directions = new[] { "收发合计", "仅接收", "仅发送" }.Select((label, i) => new RadioButton
            {
                GroupName = "UsageDirection", Content = label, VerticalContentAlignment = VerticalAlignment.Center,
                IsChecked = i == (plan == null ? 0 : (int)plan.Direction), Margin = new Thickness(0, 0, 20, 0)
            }).ToArray();
            foreach (var direction in directions) options.Children.Add(direction);
            panel.Children.Add(options);
            panel.Children.Add(Text("请按自己的资费填写，免费填 0。1 GB = 10 亿字节。历史费用按当前保存的单价与方向重算。预算仅提醒，不会阻止联网。"));
            var summary = Text("");
            summary.FontWeight = FontWeights.SemiBold;
            panel.Children.Add(summary);
            var view = new GridView { AllowsColumnReorder = false };
            var columns = new[] { "日期", "IPv4 收", "IPv4 发", "IPv6 收", "IPv6 发", "估算（元）", "采样次数" };
            for (int i = 0; i < columns.Length; i++)
                view.Columns.Add(new GridViewColumn { Header = columns[i], Width = i == 0 ? 118 : 96,
                    DisplayMemberBinding = new Binding("[" + i + "]") });
            var history = new ListView { View = view, Height = 172, Margin = new Thickness(0, 5, 0, 4) };
            panel.Children.Add(history);
            Action refresh = () =>
            {
                summary.Text = ledger.Summary(appPath, DateTime.Now);
                history.Items.Clear();
                foreach (var month in ledger.Days(appPath).GroupBy(day => day.Key.ToString("yyyy-MM", CultureInfo.InvariantCulture)))
                {
                    history.Items.Add(Line(month.Key + " 合计", UsageLedger.Combine(month), plan));
                    foreach (var day in month)
                        history.Items.Add(Line(day.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), day.Value, plan));
                }
            };
            refresh();
            panel.Children.Add(Text("未监测时段和丢失事件无法补计。局域网、代理、隧道和协议转换可能使观测地址族与校园网计费路径不同。请以运营商账单为准。"));
            var message = Text("");
            message.Foreground = Brushes.DarkRed;
            message.Visibility = Visibility.Collapsed;
            panel.Children.Add(message);
            var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
            var erase = ButtonFor(actions, "停用并清除");
            erase.IsEnabled = plan != null;
            var update = ButtonFor(actions, "刷新用量");
            var cancel = ButtonFor(actions, "取消");
            cancel.IsCancel = true;
            var save = ButtonFor(actions, plan == null ? "启用并保存" : "保存设置");
            panel.Children.Add(actions);
            update.Click += (sender, args) => refresh();
            erase.Click += (sender, args) =>
            {
                if (MessageBox.Show(window, "停用本应用的用量记录，并删除已保存的每日汇总和单价设置？",
                    "清除本地用量", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                    Commit(ledger, appPath, null, message, window);
            };
            save.Click += (sender, args) =>
            {
                decimal four, six, cap;
                if (!Number(rate4.Text, out four) || !Number(rate6.Text, out six) ||
                    !Number(String.IsNullOrWhiteSpace(budget.Text) ? "0" : budget.Text, out cap))
                {
                    message.Text = "两项单价都需要填写。请使用 0 到 1000000 之间的数字，不加千位分隔符。";
                    message.Visibility = Visibility.Visible;
                    return;
                }
                var direction = (UsageDirection)Array.FindIndex(directions, r => r.IsChecked == true);
                Commit(ledger, appPath, new UsagePlan(four, six, cap, direction), message, window);
            };
            return window;
        }

        private static void Commit(UsageLedger ledger, string path, UsagePlan plan, TextBlock error, Window window)
        {
            if (ledger.SetPlan(path, plan)) { window.Close(); return; }
            error.Text = "用量文件已变化或无法写入。设置未更改，请检查 usage.xml 后重试。";
            error.Visibility = Visibility.Visible;
        }

        internal static bool Number(string text, out decimal value)
        {
            return (Decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.CurrentCulture, out value) ||
                    Decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value))
                && value >= 0 && value <= 1000000;
        }

        private static string[] Line(string label, UsageLedger.Period period, UsagePlan plan)
        {
            var t = period.Bytes;
            return new[] { label, UsageLedger.Amount(t.Received4), UsageLedger.Amount(t.Sent4),
                UsageLedger.Amount(t.Received6), UsageLedger.Amount(t.Sent6), UsageLedger.Cost(plan.Estimate(t)),
                period.Samples + (period.Lost ? "（有丢失）" : "") };
        }

        private static TextBlock Text(string value)
        {
            return new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4), LineHeight = 21 };
        }

        private static TextBox Field(Panel owner, string label, string value)
        {
            var panel = new StackPanel { MinWidth = 155, Margin = new Thickness(0, 4, 18, 0) };
            var field = new TextBox { Text = value, Height = 29, MaxLength = 20 };
            AutomationProperties.SetName(field, label);
            panel.Children.Add(Text(label));
            panel.Children.Add(field);
            owner.Children.Add(panel);
            return field;
        }

        private static Button ButtonFor(Panel owner, string label)
        {
            var button = new Button { Content = label, Margin = new Thickness(8, 0, 0, 0) };
            owner.Children.Add(button);
            return button;
        }
    }
}
