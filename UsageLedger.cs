using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Xml;
using System.Xml.Linq;

namespace DualRoute
{
    internal enum UsageDirection { Both, Received, Sent }

    internal sealed class UsagePlan
    {
        public readonly decimal Rate4, Rate6, Budget4;
        public readonly UsageDirection Direction;

        public UsagePlan(decimal rate4, decimal rate6, decimal budget4, UsageDirection direction)
        {
            if (new[] { rate4, rate6, budget4 }.Any(x => x < 0 || x > 1000000) ||
                !Enum.IsDefined(typeof(UsageDirection), direction)) throw new ArgumentOutOfRangeException();
            Rate4 = rate4;
            Rate6 = rate6;
            Budget4 = budget4;
            Direction = direction;
        }

        private decimal Gigabytes(long received, long sent)
        {
            return ((Direction == UsageDirection.Sent ? 0M : received) +
                (Direction == UsageDirection.Received ? 0M : sent)) / 1000000000M;
        }

        public decimal Usage4(Traffic t) { return Gigabytes(t.Received4, t.Sent4); }
        public decimal Estimate(Traffic t) { return Usage4(t) * Rate4 + Gigabytes(t.Received6, t.Sent6) * Rate6; }
        public bool Reached(Traffic t) { return Budget4 > 0 && Usage4(t) >= Budget4; }
    }

    // UI-thread ledger. Only opted-in group totals are retained, keyed by main path digest.
    // Attribution follows the local time of Take(), including samples crossing midnight.
    internal sealed class UsageLedger
    {
        internal sealed class Period
        {
            public Traffic Bytes;
            public bool Lost;
            public long Samples;

            public void Add(Traffic t, bool lost, long samples = 1)
            {
                Bytes.Add(t);
                Lost |= lost;
                Samples += samples;
            }
        }

        private sealed class Account
        {
            public UsagePlan Plan;
            public bool SkipBoundary;
            public Dictionary<DateTime, Period> Days = new Dictionary<DateTime, Period>();
        }

        private const long MaxDailyBytes = 10000000000000000L;
        private readonly string path;
        private readonly Dictionary<string, Account> accounts = new Dictionary<string, Account>();
        private readonly Dictionary<string, string> ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Func<DateTime> now;
        private DateTime nextWrite, oldest;
        private DateTime? diskTime;
        private bool dirty, readOnly, saveError;

        public UsageLedger(string directory) : this(directory, () => DateTime.Now) { }

        internal UsageLedger(string directory, Func<DateTime> clock)
        {
            now = clock;
            path = Path.Combine(directory, "usage.xml");
            try
            {
                if (File.Exists(path)) Load();
                Prune(now());
                Flush();
            }
            catch (Exception)
            {
                accounts.Clear();
                readOnly = true;
            }
        }

        private string Id(string appPath)
        {
            string id;
            if (!ids.TryGetValue(appPath, out id))
            {
                using (var sha = SHA256.Create())
                    id = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(appPath.ToUpperInvariant())));
                ids[appPath] = id;
            }
            return id;
        }

        private Account Find(string appPath)
        {
            Account app;
            return accounts.Count > 0 && accounts.TryGetValue(Id(appPath), out app) ? app : null;
        }

        public void Configure(Window owner, string appPath, string title)
        {
            if (readOnly)
            {
                MessageBox.Show(owner, Summary(appPath, now()), "本地统计不可用", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            UsageWindow.Create(owner, this, appPath, title).ShowDialog();
        }

        internal UsagePlan GetPlan(string appPath)
        {
            var app = Find(appPath);
            return app == null ? null : app.Plan;
        }

        // A null plan explicitly forgets this application's settings and all its counters.
        internal bool SetPlan(string appPath, UsagePlan plan)
        {
            if (readOnly) return false;
            string id = Id(appPath);
            var old = Find(appPath);
            if (plan == null) accounts.Remove(id);
            else accounts[id] = new Account
            {
                Plan = plan, Days = old == null ? new Dictionary<DateTime, Period>() : old.Days,
                SkipBoundary = old == null || old.SkipBoundary
            };
            dirty = true;
            Flush();
            if (!saveError) return true;
            if (old == null) accounts.Remove(id);
            else accounts[id] = old;
            return false;
        }

        public void Observe(string appPath, Traffic delta, bool incomplete, DateTime localTime)
        {
            if (accounts.Count == 0) return;
            Prune(localTime);
            var app = Find(appPath);
            if (app == null) return;
            // The first Take after opt-in may include bytes from before the user enabled history.
            if (app.SkipBoundary) { app.SkipBoundary = false; return; }
            Period day;
            if (!app.Days.TryGetValue(localTime.Date, out day)) app.Days.Add(localTime.Date, day = new Period());
            if (Valid(day.Bytes, delta)) day.Add(delta, incomplete);
            else day.Lost = true;
            dirty = true;
            if (localTime >= nextWrite) Flush();
        }

        private static bool Valid(Traffic current, Traffic delta)
        {
            return delta.Received4 >= 0 && delta.Received4 <= MaxDailyBytes - current.Received4 &&
                delta.Sent4 >= 0 && delta.Sent4 <= MaxDailyBytes - current.Sent4 &&
                delta.Received6 >= 0 && delta.Received6 <= MaxDailyBytes - current.Received6 &&
                delta.Sent6 >= 0 && delta.Sent6 <= MaxDailyBytes - current.Sent6;
        }

        internal IEnumerable<KeyValuePair<DateTime, Period>> Days(string appPath)
        {
            var app = Find(appPath);
            return app == null ? Enumerable.Empty<KeyValuePair<DateTime, Period>>() : app.Days.OrderByDescending(d => d.Key);
        }

        internal static Period Combine(IEnumerable<KeyValuePair<DateTime, Period>> days)
        {
            var total = new Period();
            foreach (var day in days) total.Add(day.Value.Bytes, day.Value.Lost, day.Value.Samples);
            return total;
        }

        private static Period Month(Account app, DateTime localTime)
        {
            return Combine(app.Days.Where(d => d.Key.Year == localTime.Year && d.Key.Month == localTime.Month));
        }

        internal bool OverBudget(string appPath, DateTime localTime)
        {
            var app = Find(appPath);
            return app != null && app.Plan.Reached(Month(app, localTime).Bytes);
        }

        public string Summary(string appPath, DateTime localTime, bool? monitoring = null)
        {
            if (readOnly) return "无法读取 usage.xml，已停用费用记录并保留原文件。请检查后重新打开双栈。";
            string error = saveError ? "统计未保存，请检查 usage.xml。" : "";
            var app = Find(appPath);
            if (app == null) return error + "未开启本地用量记录。";
            var month = Month(app, localTime);
            if (month.Samples == 0 && !month.Lost) return error + "本月尚无用量采样。" + (monitoring == false ? "请开启流量监测。" : "");
            var t = month.Bytes;
            return error + (monitoring == false ? "监测未开启。" : "") +
                (app.Plan.Reached(t) ? "⚠ IPv4 预算已达，未拦截。" : "") +
                "本月 ETW 收发 IPv4 " + Amount(t.Total4) + "，IPv6 " + Amount(t.Total6) + "。按设置估算 " +
                Cost(app.Plan.Estimate(t)) + " 元，仅含监测时段。" + (month.Lost ? "有丢失事件。" : "");
        }

        internal static string Amount(long bytes)
        {
            if (bytes < 1000) return bytes + " B";
            if (bytes < 1000000) return (bytes / 1000M).ToString("0.##") + " KB";
            if (bytes < 1000000000) return (bytes / 1000000M).ToString("0.##") + " MB";
            return (bytes / 1000000000M).ToString("0.###") + " GB";
        }

        internal static string Cost(decimal value)
        {
            return value > 0 && value < 0.0001M ? "<0.0001" : value.ToString("0.00##");
        }

        private void Prune(DateTime date)
        {
            var cutoff = new DateTime(date.Year, date.Month, 1).AddMonths(-2);
            if (oldest == cutoff) return;
            oldest = cutoff;
            foreach (var app in accounts.Values)
                foreach (var key in app.Days.Keys.Where(d => d < cutoff).ToArray())
                    dirty |= app.Days.Remove(key);
        }

        private void Load()
        {
            diskTime = File.GetLastWriteTimeUtc(path);
            XElement root;
            using (var input = XmlReader.Create(path, new XmlReaderSettings
                { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4194304 }))
                root = XElement.Load(input);
            if (root.Name != "usage" || (string)root.Attribute("version") != "1") throw new InvalidDataException();
            foreach (var node in root.Elements())
            {
                var id = (string)node.Attribute("id");
                if (node.Name != "app" || Convert.FromBase64String(id).Length != 32) throw new InvalidDataException();
                var app = new Account { Plan = new UsagePlan((decimal)node.Attribute("v4"), (decimal)node.Attribute("v6"),
                    (decimal)node.Attribute("budget"), (UsageDirection)(int)node.Attribute("direction")) };
                accounts.Add(id, app);
                foreach (var day in node.Elements())
                {
                    var date = DateTime.ParseExact((string)day.Attribute("date"), "yyyy-MM-dd", CultureInfo.InvariantCulture);
                    var t = new Traffic { Received4 = (long)day.Attribute("r4"), Sent4 = (long)day.Attribute("s4"),
                        Received6 = (long)day.Attribute("r6"), Sent6 = (long)day.Attribute("s6") };
                    if (day.Name != "day" || !Valid(new Traffic(), t)) throw new InvalidDataException();
                    long count = (long)day.Attribute("samples");
                    if (count < 0 || count > Int32.MaxValue) throw new InvalidDataException();
                    app.Days.Add(date, new Period { Bytes = t, Lost = (bool)day.Attribute("lost"), Samples = count });
                }
            }
        }

        public void Flush()
        {
            if (readOnly) return;
            Prune(now());
            if (!dirty) return;
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                nextWrite = now().AddSeconds(30);
                var data = new XElement("usage", new XAttribute("version", 1),
                    accounts.Select(a => new XElement("app", new XAttribute("id", a.Key),
                        new XAttribute("v4", a.Value.Plan.Rate4), new XAttribute("v6", a.Value.Plan.Rate6),
                        new XAttribute("budget", a.Value.Plan.Budget4), new XAttribute("direction", (int)a.Value.Plan.Direction),
                        a.Value.Days.Select(d => new XElement("day",
                            new XAttribute("date", d.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                            new XAttribute("r4", d.Value.Bytes.Received4), new XAttribute("s4", d.Value.Bytes.Sent4),
                            new XAttribute("r6", d.Value.Bytes.Received6), new XAttribute("s6", d.Value.Bytes.Sent6),
                            new XAttribute("samples", d.Value.Samples), new XAttribute("lost", d.Value.Lost))))));
                var document = data.ToString(SaveOptions.DisableFormatting);
                if (document.Length > 4194304) throw new InvalidDataException();
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(temporary, document);
                if (diskTime.HasValue)
                {
                    if (File.GetLastWriteTimeUtc(path) != diskTime.Value) throw new IOException();
                    File.Replace(temporary, path, null);
                }
                else File.Move(temporary, path);
                diskTime = File.GetLastWriteTimeUtc(path);
                dirty = saveError = false;
            }
            catch (Exception)
            {
                saveError = true;
                try { File.Delete(temporary); } catch (Exception) { }
            }
        }
    }
}
