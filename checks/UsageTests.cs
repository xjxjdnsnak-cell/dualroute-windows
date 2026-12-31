using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace DualRoute
{
    internal static class UsageTests
    {
        private static void Check(bool value, string detail)
        {
            if (!value) throw new InvalidOperationException("Usage ledger: " + detail);
        }

        public static void Run()
        {
            const string app = @"C:\Example\使用量.exe";
            const string other = @"C:\Other\使用量.exe";
            var t = new DateTime(2026, 12, 31, 23, 59, 45);
            var folder = Path.Combine(Path.GetTempPath(), "dualroute-usage-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(folder, "usage.xml");
            try
            {
                var book = new UsageLedger(folder, () => t);
                var sample = new Traffic { Received4 = 800000000, Sent4 = 200000000, Received6 = 1200000000, Sent6 = 800000000 };
                book.Observe(app, sample, false, t);
                book.Flush();
                Check(!File.Exists(path) && book.GetPlan(app) == null, "disabled until explicit opt-in");
                var both = new UsagePlan(3, 1, 1, UsageDirection.Both);
                var down = new UsagePlan(3, 1, 1, UsageDirection.Received);
                var up = new UsagePlan(3, 1, 0, UsageDirection.Sent);
                Check(both.Estimate(sample) == 5 && down.Estimate(sample) == 3.6M && up.Estimate(sample) == 1.4M,
                    "decimal GB tariff with two nonzero rates and separate directions");
                Check(both.Reached(sample) && !down.Reached(sample) && !up.Reached(sample), "inclusive threshold, direction, disabled budget");
                Check(book.SetPlan(app, both), "enable");
                book.Observe(app, sample, false, t);
                Check(!book.Days(app).Any(), "do not backfill a poll spanning opt-in");
                book.Observe(app.ToUpperInvariant(), sample, true, t);
                book.Observe(other, sample, false, t);
                Check(book.OverBudget(app, t) && !book.OverBudget(other, t) &&
                    book.Summary(app, t).Contains("预算已达") && book.Summary(app, t).Contains("丢失") &&
                    !book.Days(other).Any(), "group key isolation and incomplete ETW flag");
                book.Flush();
                string stored = File.ReadAllText(path);
                Check(!stored.Contains("使用量") && !stored.Contains("Example") && !stored.Contains("23:59"), "only daily counters and opaque key");
                t = t.AddSeconds(30);
                book = new UsageLedger(folder, () => t);
                Check(book.Days(app).Single().Value.Lost && book.Days(app).Single().Value.Samples == 1 &&
                    book.Summary(app, t).Contains("尚无"), "restore and new month");
                book.Observe(app, new Traffic { Received4 = 100000000 }, false, t);
                book.Observe(app, new Traffic { Sent4 = 50000000 }, false, t);
                Check(book.Days(app).Count() == 2 && book.Days(app).First().Value.Bytes.Total4 == 150000000 &&
                    book.Days(app).First().Value.Samples == 2 && book.Summary(app, t, false).Contains("监测未开启") &&
                    !book.OverBudget(app, t) && !book.Summary(app, t).Contains("预算已达"),
                    "aggregate by local day and reset monthly warning");
                Check(book.SetPlan(app, down) && book.Days(app).Count() == 2, "change tariff without losing observed bytes");
                Check(book.SetPlan(other, up), "opt in another application");
                t = t.AddMonths(2);
                book = new UsageLedger(folder, () => t);
                Check(book.Days(app).Single().Key.Month == 1 && book.GetPlan(app).Direction == UsageDirection.Received,
                    "retain current and preceding two calendar months");
                Check(book.SetPlan(app, null), "clear account");
                book = new UsageLedger(folder, () => t);
                Check(book.GetPlan(app) == null && !book.Days(app).Any() && book.GetPlan(other) != null, "isolated opt-out");
                decimal value;
                Check(UsageWindow.Number("0.5", out value) && value == 0.5M && !UsageWindow.Number("-3", out value)
                    && !UsageWindow.Number("", out value) && !UsageWindow.Number("1000001", out value), "explicit prices");
                var window = UsageWindow.Create(null, book, other, "Fixture");
                var panel = (StackPanel)((ScrollViewer)window.Content).Content;
                var controls = panel.Children.OfType<WrapPanel>().Last().Children.OfType<Button>().ToArray();
                Check(controls.First().IsEnabled && controls.Last().Content.Equals("保存设置"), "configured window");
                window.Close();

                const string bad = "<usage version='2'/>";
                File.WriteAllText(path, bad);
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
                Check(!book.SetPlan(other, null) && book.GetPlan(other) != null, "failed save restores in-memory configuration");
                book = new UsageLedger(folder, () => t);
                Check(!book.SetPlan(app, both) && book.Summary(app, t).Contains("保留原文件"), "unknown version is read only");
                book.Observe(app, sample, true, t);
                book.Flush();
                Check(File.ReadAllText(path) == bad, "no replacement of invalid settings");
                File.WriteAllText(path, "<usage version='1'><app/></usage>");
                Check(!new UsageLedger(folder, () => t).SetPlan(app, both), "malformed entry is not replaced");
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
                if (Directory.Exists(folder)) Directory.Delete(folder);
            }
        }
    }
}
