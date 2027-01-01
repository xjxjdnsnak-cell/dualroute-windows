using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;

namespace DualRoute
{
    internal static class Smoke
    {
        private static readonly string Output = Path.Combine(Path.GetDirectoryName(Launcher.ExePath), "checks");

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 4 && args[0] == "--wire") return Wire(args[1], args[2], args[3]);
            if (args.Length == 1 && args[0] == "--fixture-window") return FixtureWindow();
            if (args.Length == 4 && args[0] == "--pool-child")
                return PoolSafety.Child(UInt16.Parse(args[1]), Guid.ParseExact(args[2], "N"), Guid.ParseExact(args[3], "N"));
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Directory.CreateDirectory(Output);
            string suite = args.FirstOrDefault() ?? "--basic";
            string log = Path.Combine(Output, suite.TrimStart('-') + ".txt");
            using (var stream = new StreamWriter(log))
            {
                stream.AutoFlush = true;
                try
                {
                    if (suite == "--gui") return Gui(stream, args.Contains("--no-input"));
                    if (suite == "--lab") { PolicyScenarios.Run(stream); LoopbackLab.Run(stream); return 0; }
                    if (suite == "--quality-lab") { QualityLab.Run(stream); return 0; }
                    if (suite == "--simulation") { AdaptiveSimulation.Run(stream, args.Contains("--holdout")); return 0; }
                    if (suite == "--pool-safety") { PoolSafety.Run(stream); return 0; }
                    if (suite == "--adaptive-lab") { AdaptiveLab.Run(stream, args); return 0; }
                    if (suite == "--tariff-lab") { AdaptiveLab.Tariffs(stream); return 0; }
                    if (suite == "--traffic") { CheckTraffic(stream); return 0; }
                    if (suite == "--wfp") LiveWfp(stream);
                    else if (suite == "--basic" || suite == "--live-basic") Basic(stream, suite == "--live-basic");
                    else throw new ArgumentException("Unknown smoke suite");
                    return 0;
                }
                catch (Exception ex)
                {
                    Report(stream, "FAIL " + ex);
                    return 1;
                }
            }
        }

        private static void Basic(TextWriter log, bool live)
        {
            var dual = new ProbeSnapshot(new int?[] { 15, 30 }, new int?[] { 45, 60 });
            var partial = new ProbeSnapshot(new int?[] { 15, 30 }, new int?[] { 2, null });
            var near = new ProbeSnapshot(new int?[] { 10, 15 }, new int?[] { 8, 13 });
            var six = new ProbeSnapshot(new int?[] { null, null }, new int?[] { 30, null });
            var four = new ProbeSnapshot(new int?[] { 30, null }, new int?[] { null, null });
            var down = new ProbeSnapshot(new int?[] { null, null }, new int?[] { null, null });
            var crossed = new ProbeSnapshot(new int?[] { 19, null }, new int?[] { null, 155 });
            var previousFamilies = new[] { Family.Any, Family.IPv4, Family.IPv6 };
            var choices = previousFamilies.Select(previous => Policy.Select(Mode.Automatic, crossed, previous)).ToArray();
            Report(log, "Crossed [19,-] / [-,155], previous Any/IPv4/IPv6 => " + String.Join("/", choices));
            Check(choices.All(family => family == Family.Any), "disjoint successes must release all previous restrictions");
            Check(Policy.Select(Mode.Automatic, four, Family.IPv6) == Family.IPv4 &&
                Policy.Select(Mode.Automatic, six, Family.IPv4) == Family.IPv6, "single-family public reachability");
            Check(Policy.Select(Mode.Only4, crossed, Family.Any) == Family.IPv4 &&
                Policy.Select(Mode.Only6, crossed, Family.Any) == Family.IPv6, "manual restrictions survive disjoint successes");
            Check(Policy.Select(Mode.Automatic, dual, Family.IPv6) == Family.IPv4, "automatic compares paired latency");
            Check(Policy.Select(Mode.Automatic, partial, Family.IPv6) == Family.IPv4, "automatic values probe coverage");
            Check(Policy.Select(Mode.Automatic, near, Family.IPv4) == Family.IPv4, "automatic has hysteresis");
            Check(Policy.Select(Mode.Automatic, near, Family.Any) == Family.IPv6, "automatic tie default");
            Check(Policy.Select(Mode.Prefer4, six, Family.IPv4) == Family.IPv6, "IPv4 preference falls back");
            Check(Policy.Select(Mode.Prefer6, four, Family.IPv6) == Family.IPv4, "IPv6 preference falls back");
            Check(Policy.Select(Mode.Prefer6, partial, Family.IPv4) == Family.IPv6, "explicit preference ranks availability above latency");
            Check(Policy.Select(Mode.Prefer4, dual, Family.IPv6) == Family.IPv4, "explicit IPv4 priority");
            Check(Policy.Select(Mode.Automatic, down, Family.IPv4) == Family.Any, "loss of both families releases restriction");
            Check(Policy.Select(Mode.Automatic, null, Family.Any) == Family.Any, "initial probe is fail-open");
            Check(Policy.Select(Mode.Only4, six, Family.Any) == Family.IPv4, "forced IPv4");
            Check(Policy.Select(Mode.Only6, four, Family.Any) == Family.IPv6, "forced IPv6");
            Check(Policy.Select(Mode.Windows, dual, Family.IPv4) == Family.Any, "follow Windows");
            Report(log, "PASS policy selection including disjoint targets");
            DnsTests.Run();
            TrialSafetyTests.Run();
            ReliabilityTests.Run();
            UsageTests.Run();
            TransferTests.Run(Output);
            Report(log, "PASS strict authorization, fallback accounting, quality history and verified loopback GET");
            Report(log, "PASS opt-in usage, rates, persistence and budget alert");
            Report(log, "PASS DNS and per-app evidence, expiry, preference stability, failed updates, replacement and trial lifecycle (fake sessions)");

            var exclusions = WfpSession.AppConditions(IntPtr.Zero, false)
                .Single(condition => condition.Match == Native.Match.FlagsNoneSet).Value.Data.ToInt64();
            Check((exclusions & 4) == 0, "established outbound flows must be checked on ALE reauthorization");
            Check((exclusions & Native.IsLoopback) != 0, "loopback remains exempt from the app policy");
            Report(log, "PASS filter conditions cover reauthorization and exempt loopback");

            string settings = Path.Combine(Output, "profiles-" + Guid.NewGuid().ToString("N") + ".xml");
            var store = new ProfileStore(settings);
            try
            {
                Check(store.Load().Count == 0, "missing profile file starts empty");
                string program = Path.Combine(Path.GetPathRoot(Launcher.ExePath), @"下载 软件\测试.ExE");
                new XElement("profiles", new XAttribute("version", 1),
                    new XElement("app", new XAttribute("path", program), new XAttribute("strategy", Mode.Prefer6))).Save(settings);
                Check(store.Load().Single().Mode == Mode.Prefer6 && store.Load().Single().ProgramPaths.SequenceEqual(new[] { program }), "read v1 single-program rules");
                store.Save(new[] { new Profile(program, Mode.Prefer6) });
                Check(store.Load().Single().Path == program && store.Load().Single().Mode == Mode.Prefer6, "Unicode profile roundtrip");
                store.Save(new[] { new Profile(program, Mode.Only4) });
                Check(store.Load().Single().Mode == Mode.Only4, "atomic replacement");
                Expect<ArgumentException>(() => new Profile("relative.exe", Mode.Only4), "relative path");
                Expect<ArgumentException>(() => new Profile(@"\relative.exe", Mode.Only4), "drive-relative path");
                Expect<ArgumentException>(() => new Profile(@"C:\sample.txt", Mode.Only4), "non-executable extension");
                store.Save(new[] { new Profile(program, Mode.Windows), new Profile(program.ToLowerInvariant(), Mode.Only4) });
                Expect<InvalidDataException>(() => store.Load(), "duplicate paths");
                store.Save(new Profile[0]);
                Check(store.Load().Count == 0, "removing final rule persists");
                string helper = Path.Combine(Path.GetDirectoryName(program), "testhelper.exe");
                var grouped = new Profile(program, Mode.Only6, "识图应用", new[] { helper });
                store.Save(new[] { grouped });
                var restored = store.Load().Single().WithMode(Mode.Only4);
                Check(restored.Name == "识图应用" && restored.ProgramPaths.SequenceEqual(new[] { program, helper }), "group and labels survive load and change");
                var appRules = new[] { new RuleRow(restored) };
                var row = appRules[0];
                Check(row.Matches("识图") && row.Matches("TESTHELPER") && !row.Matches("nonsense"), "rule search includes helper names");
                row.ShowTcp(new Dictionary<string, ProcessNetwork.TcpCounts>
                {
                    { program, new ProcessNetwork.TcpCounts { V4 = 2, V6 = 1 } },
                    { helper, new ProcessNetwork.TcpCounts { V4 = 0, V6 = 4 } }
                });
                Check(row.Tcp4 == "2" && row.Tcp6 == "5" && row.Files[1].Tcp4 == "0" && row.Files[1].Tcp6 == "4", "IPv4/IPv6 are summed separately by app");
                string unrestricted = row.ConnectionNote;
                row.AppliedFamily = Family.IPv4;
                Check(unrestricted != row.ConnectionNote && row.ConnectionNote.Contains("入站"), "explain opposite-family TCP counts when restricted");
                row.ShowTcp(null);
                Check(row.Tcp4 == "—" && row.Files[1].Tcp6 == "—", "unavailable counts are distinct from zero");
                var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var decisions = MainWindow.ChooseRules(appRules, null, missing);
                Check(decisions.Count == 2 && decisions.Values.All(value => value == Family.IPv4), "the app rule applies to both executables");
                missing.Add(program);
                decisions = MainWindow.ChooseRules(appRules, null, missing);
                Check(decisions.Count == 1 && decisions.ContainsKey(helper), "an unavailable file does not block applying the group to the remaining executables");
                store.Save(new[] { grouped, new Profile(helper.ToUpperInvariant(), Mode.Windows) });
                Expect<InvalidDataException>(() => store.Load(), "duplicate executable across two named rules");
            }
            finally { File.Delete(settings); }
            Report(log, "PASS v1/v2 settings, persistence, duplicates, per-file policy mapping, helper search and protocol totals");

            Check(Marshal.SizeOf(typeof(Native.Session)) == 72, "FWPM_SESSION0 size");
            Check(Marshal.SizeOf(typeof(Native.Sublayer)) == 72, "FWPM_SUBLAYER0 size");
            Check(Marshal.SizeOf(typeof(Native.Filter)) == 200, "FWPM_FILTER0 size");
            Check(Marshal.SizeOf(typeof(Native.Condition)) == 40, "FWPM_FILTER_CONDITION0 size");
            Check(Marshal.OffsetOf(typeof(Native.Filter), "Context").ToInt32() == 152, "FWPM_FILTER0 union alignment");
            IntPtr appId;
            uint result = Native.FwpmGetAppIdFromFileName0(Launcher.ExePath, out appId);
            Check(result == 0 && appId != IntPtr.Zero, "Windows resolves process ID blob");
            try
            {
                var blob = (Native.Blob)Marshal.PtrToStructure(appId, typeof(Native.Blob));
                string id = Marshal.PtrToStringUni(blob.Data, (int)blob.Size / 2).TrimEnd('\0');
                Check(id.EndsWith(Path.GetFileName(Launcher.ExePath), StringComparison.OrdinalIgnoreCase), "device path for executable");
            }
            finally { Native.FwpmFreeMemory0(ref appId); }
            var data = new Native.Session { Display = new Native.Display("DualRoute smoke", null), Flags = Native.Dynamic };
            Native.EngineHandle engine;
            result = Native.FwpmEngineOpen0(null, Native.AuthWinnt, IntPtr.Zero, ref data, out engine);
            Check(result == 0, "open Windows filtering platform " + result);
            using (engine) { Check(!engine.IsInvalid, "filter engine handle"); }
            Check(engine.ClosedCleanly, "native empty session close receipt");
            Report(log, "PASS WFP structure layout, empty engine open/close, native App ID resolution (no filters)");

            if (live)
            {
                var results = NetworkProbe.Measure().GetAwaiter().GetResult();
                Report(log, "Live TCP 443 probe: IPv4 " + Format(results.Samples4) + "; IPv6 " + Format(results.Samples6));
                if (results.Samples4[0].HasValue) CheckConnectionCount("223.5.5.5", false);
                if (results.Samples6[0].HasValue) CheckConnectionCount("2400:3200::1", true);
            }
            TestDiscovery(log);
            TestNetdisk(log);
            CheckServiceTest(log);
            Check(ProcessNetwork.ReadConnections(new[] { Launcher.ExePath }).ContainsKey(Launcher.ExePath), "read both TCP tables");
            Report(log, "PASS process picker source and both TCP tables" + (live ? " (public probes enabled)" : " (no public probes)"));
        }

        private static void CheckServiceTest(TextWriter log)
        {
            var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
            listener.Start();
            string port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString();
            try
            {
                string result = ServiceTarget.Test("[::1]", port).GetAwaiter().GetResult();
                Check(result.Contains("成功") && listener.Pending(), "active IPv6 handshake reaches the requested service");
                Check(ServiceTarget.Test("127.0.0.1", port).Result.Contains("未找到"), "no IPv4 fallback");
                Check(ServiceTarget.Test("::ffff:127.0.0.1", port).Result.Contains("未找到"), "no mapped IPv4 fallback");
                Check(ServiceTarget.Test("::1", "0").Result.Contains("端口"), "invalid test port");
            }
            finally { listener.Stop(); }
            Check(ServiceTarget.Test("::1", port).Result.Contains("未连通"), "detect unreachable IPv6 service");
            var row = new RuleRow(new Profile(Launcher.ExePath, Mode.Only6, "Test", new[] { Launcher.ExePath + ".other.exe" }));
            var sample = new Dictionary<string, Traffic>
            {
                { row.Path, new Traffic { Sent4 = 1024, Received6 = 512 } },
                { row.Files[1].Path, new Traffic { Sent6 = 512 } }
            };
            row.RecordTraffic(sample, 2);
            Check(row.Sum4 == "1 KB" && row.Rate6 == "512 B/s" && row.Files[1].Sum6 == "512 B", "file totals, duration and app aggregation");
            row.RecordTraffic(new Dictionary<string, Traffic>(), 1);
            Check(row.Sum6 == "1 KB" && row.Rate6 == "0 B/s", "idle period preserves cumulative bytes");
            row.RecordTraffic(null, 0);
            Check(row.Sum4 == "—" && row.Rate6 == "—", "unavailable is distinct from idle");
            Report(log, "PASS active IPv6 success, refusal, IPv4-only input, traffic aggregation and reset");
        }

        private static void TestDiscovery(TextWriter log)
        {
            const string main = @"C:\Games\Steam\steam.exe";
            const string helper = @"C:\Games\Steam\bin\steamwebhelper.exe";
            const string shared = @"C:\Shared\steamwebhelper.exe";
            const string sibling = @"C:\Games\Steam\Separate.exe";
            var definitions = new[]
            {
                new DiscoveredProcess(1, 0, 1, main),
                new DiscoveredProcess(2, 1, 2, helper),
                new DiscoveredProcess(3, 2, 3, helper),
                new DiscoveredProcess(4, 1, 4, shared),
                new DiscoveredProcess(5, 1, 5, sibling),
            };
            var windows = new[] { new AppWindow(helper, "Steam 游戏库"), new AppWindow(sibling, "独立窗口") };
            Func<string, ProgramIdentity> metadata = path => new ProgramIdentity(path, path == main ? "Steam"
                : (path == sibling ? "Separate App" : "Steam Client WebHelper"), null, "Valve Corporation");
            var apps = ApplicationDiscovery.Group(definitions, windows, metadata, false);
            var steam = apps.Single(app => app.MainPath == main);
            Check(steam.HasWindow && steam.Title == "Steam 游戏库" && steam.Name == "Steam", "helper's window is shown under the main product label");
            Check(steam.Programs.Select(program => program.Path).SequenceEqual(new[] { main, helper }), "related Steam helper bundled, shared and independent exe paths not included");
            Check(steam.Matches("游戏库") && steam.Matches("steamwebhelper"), "search matches visible window title and helper filename");
            Check(apps.Any(app => app.MainPath == sibling && app.HasWindow) && apps.Any(app => app.MainPath == shared && !app.HasWindow), "separate app and out-of-tree exe remain available");
            var mixed = definitions.Concat(new[] { new DiscoveredProcess(6, 0, 6, helper) }).ToArray();
            Check(ApplicationDiscovery.Group(mixed, windows, metadata, false).Single(app => app.MainPath == main).Programs.Length == 1,
                "ambiguous processes sharing an executable remain independent");
            var reusedParent = new[] { new DiscoveredProcess(1, 0, 9, main), new DiscoveredProcess(2, 1, 2, helper) };
            Check(ApplicationDiscovery.Group(reusedParent, windows, metadata, false).Length == 2, "reused parent ID does not cause auto-grouping");

            var live = ApplicationDiscovery.Read(Launcher.ExePath);
            Check(live.Length > 0 && live.Any(app => app.HasWindow && app.Icon != null), "live Windows catalog includes window applications with icons");
            var paths = live.SelectMany(app => app.Programs.Select(program => program.Path)).ToArray();
            Check(paths.Length == paths.Distinct(StringComparer.OrdinalIgnoreCase).Count(), "every live executable is in a single catalog row");
            Report(log, "PASS grouped app identity, window title search, conservative association, and live icon catalog");
        }

        private static void TestNetdisk(TextWriter log)
        {
            const string root = @"C:\Apps\网盘\";
            const string main = root + "BaiduNetdisk.exe";
            const string unite = root + @"module\BrowserEngine\BaiduNetdiskUnite.exe";
            const string host = root + @"module\BrowserEngine\baidunetdiskhost.exe";
            const string otherHost = root + "BaiduNetdiskHost.exe";
            const string unrelated = @"C:\Other\baidunetdiskhost.exe";
            Func<string, ProgramIdentity> metadata = path =>
            {
                string product = path == main ? "BaiduYunGuanjia Application" : path == unite ? "BaiduNetdiskUnite" : "";
                string publisher = new[] { main, unite, host, otherHost, unrelated }.Contains(path, StringComparer.OrdinalIgnoreCase)
                    ? "Baidu.com, Inc." : "Other";
                return new ProgramIdentity(path, product, null, publisher);
            };
            var processes = new[]
            {
                new DiscoveredProcess(1, 0, 1, main), new DiscoveredProcess(2, 1, 2, unite),
                new DiscoveredProcess(3, 2, 3, host), new DiscoveredProcess(4, 2, 4, unrelated)
            };
            var catalog = ApplicationDiscovery.Group(processes, new[] { new AppWindow(unite, "百度网盘") }, metadata, false);
            var app = catalog.Single(item => item.MainPath == main);
            Check(app.HasWindow && app.Name == "百度网盘" && app.Programs.Any(file => file.Path == host),
                "Netdisk window, main and BrowserEngine host with empty product metadata must share one rule");
            Check(app.Programs.Length == 4 && app.Programs.Any(file => file.Path == otherHost) &&
                catalog.Single(item => item.MainPath == unrelated).Programs.Length == 1, "both installed hosts, no unrelated executables");
            var oldMain = new Profile(main, Mode.Only6);
            var oldWindow = new Profile(unite, Mode.Only6);
            var legacy = new List<Profile> { oldWindow, new Profile(unrelated, Mode.Prefer4), oldMain };
            var updated = BaiduNetdisk.Expand(legacy, metadata);
            Check(updated.Count == 2 && updated.Single(rule => rule.Path == unrelated).Mode == Mode.Prefer4,
                "upgrade preserves unrelated settings");
            var upgraded = updated.Single(rule => rule.Path == main);
            Check(upgraded.Mode == Mode.Only6 && upgraded.ProgramPaths.Count == 4 && upgraded.ProgramPaths.Contains(host),
                "existing Only6 rules include BrowserEngine host at next startup");
            Check(BaiduNetdisk.Expand(updated, metadata).Single(rule => rule.Path == main).ProgramPaths.SequenceEqual(upgraded.ProgramPaths),
                "repeated upgrades preserve the same paths");
            var fromWindow = BaiduNetdisk.Expand(new List<Profile> { oldWindow }, metadata).Single();
            Check(fromWindow.Path == main && fromWindow.ProgramPaths.Contains(host) && fromWindow.ProgramPaths.Contains(unite),
                "old window-only selection covers the entire installation");
            var split = BaiduNetdisk.Expand(new List<Profile> { oldMain, oldWindow.WithMode(Mode.Only4), new Profile(otherHost, Mode.Windows) }, metadata);
            Check(split.Count == 3 && split.Single(rule => rule.ProgramPaths.Contains(host)).Mode == Mode.Only4 &&
                split.Single(rule => rule.ProgramPaths.Contains(otherHost)).Mode == Mode.Windows &&
                split.Single(rule => rule.ProgramPaths.Contains(main)).Mode == Mode.Only6, "conflicting and standalone policies stay separate");
            Report(log, "PASS Netdisk window, both helper paths, legacy profile upgrade and policy conflicts");
        }

        private static void CheckConnectionCount(string address, bool ipv6)
        {
            var ip = IPAddress.Parse(address);
            using (var client = new TcpClient(ip.AddressFamily))
            {
                Check(client.ConnectAsync(ip, 443).Wait(2500), "open observed TCP session " + ip);
                var count = ProcessNetwork.ReadConnections(new[] { Launcher.ExePath })[Launcher.ExePath];
                Check(ipv6 ? count.V6 > 0 : count.V4 > 0, "established TCP session is counted in its address family " + ip);
            }
        }

        private static int Gui(TextWriter log, bool noInput)
        {
            string path = Path.Combine(Output, "gui-" + Guid.NewGuid().ToString("N") + ".xml");
            string fixturePath = Path.Combine(Output, "PickerWindowFixture.exe");
            var store = new ProfileStore(path);
            Process fixture = null;
            try
            {
                File.Copy(Launcher.ExePath, fixturePath, true);
                fixture = Process.Start(new ProcessStartInfo(fixturePath, "--fixture-window") { UseShellExecute = false, CreateNoWindow = true });
                var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                app.Resources.MergedDictionaries.Add(Launcher.Load<ResourceDictionary>("Theme.xaml"));
                var main = new MainWindow(store, false, false).Window;
                main.Top = 80;
                main.Left = 80;
                main.WindowStartupLocation = WindowStartupLocation.Manual;
                main.Loaded += async (sender, args) =>
                {
                    try
                    {
                        await Task.Delay(2600);
                        Check(!((ToggleButton)main.FindName("Toggle")).IsEnabled, "empty rules prevent activation");
                        Capture(main, "01-empty.png");
                        Check(((CheckBox)main.FindName("PublicProbes")).IsChecked == false &&
                            !((Button)main.FindName("ProbeButton")).IsEnabled, "public probes off until consent");
                        var download = new DownloadWindow(main, new TransferEngine()).Window;
                        download.Show();
                        await Task.Delay(180);
                        Check(ChildControls<RadioButton>(download).Single(b => b.IsChecked == true).Content.ToString() == "严格 IPv6" &&
                            ChildControls<CheckBox>(download).All(b => b.IsChecked == false), "strict download by default");
                        Capture(download, "07-download.png");
                        download.Close();
                        var usage = UsageWindow.Create(main, new UsageLedger(Path.Combine(Output, Guid.NewGuid().ToString("N"))), fixturePath, "Fixture");
                        usage.Show();
                        await Task.Delay(180);
                        Capture(usage, "08-usage.png");
                        usage.Close();
                        await ChooseRunning(main, fixture, true, noInput);
                        Check(store.Load().Single().Path == fixturePath && store.Load().Single().Mode == Mode.Prefer6, "add app with the policy chosen in the picker");

                        var combo = ChildControls<ComboBox>(main).Single();
                        combo.IsDropDownOpen = true;
                        await Task.Delay(150);
                        Check(combo.Items.Count == 6 && combo.IsDropDownOpen, "strategy menu exposes six policies");
                        combo.IsDropDownOpen = false;
                        combo.SetCurrentValue(ComboBox.SelectedValueProperty, Mode.Automatic);
                        await Task.Delay(100);
                        Check(store.Load().Single().Mode == Mode.Automatic && !((ToggleButton)main.FindName("Toggle")).IsEnabled,
                            "automatic-only group is advisory without elevation or filters");
                        combo.SetCurrentValue(ComboBox.SelectedValueProperty, Mode.Only6);
                        await Task.Delay(180);
                        Check(store.Load().Single().Mode == Mode.Only6, "selection persists");
                        Check(((ToggleButton)main.FindName("Toggle")).IsEnabled, "configured strategy enables activation");
                        Capture(main, "03-rules.png");
                        var search = (TextBox)main.FindName("RuleSearch");
                        var rules = (ItemsControl)main.FindName("RuleList");
                        var apps = (ListBox)main.FindName("SideApps");
                        var rates = (ItemsControl)main.FindName("Rates");
                        apps.SelectedIndex = 0;
                        await Task.Delay(100);
                        Check(((FrameworkElement)main.FindName("FileGroup")).IsVisible && rates.Items.Count == 1, "sidebar shows the selected application's files and traffic");
                        var diagnosis = (TextBlock)main.FindName("Diagnosis");
                        Check(diagnosis.Text.Contains("任务结果未知"), "no inferred business success");
                        ((Button)main.FindName("TaskFailed")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Check(diagnosis.Text.Contains("任务失败"), "task outcome is independent of traffic");
                        ((Button)main.FindName("TaskCompleted")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Check(diagnosis.Text.Contains("任务已完成"), "explicit task success");
                        Capture(main, "03-app.png");
                        ((Button)main.FindName("TrafficPage")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await Task.Delay(100);
                        Check(rates.IsVisible && !rules.IsVisible && rates.Items.Count == 1, "traffic page follows the rule list");
                        Capture(main, "03-traffic.png");
                        ((Button)main.FindName("Back")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Check(apps.SelectedIndex == 0 && rules.IsVisible, "back restores the app page");
                        ((Button)main.FindName("Forward")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Check(apps.SelectedIndex < 0 && !rules.IsVisible, "forward restores the traffic page");
                        ((Button)main.FindName("Back")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        search.Text = "unmatched-" + Guid.NewGuid().ToString("N");
                        Check(rules.Items.Count == 0 && ((FrameworkElement)main.FindName("NoMatches")).IsVisible, "rule filter has a no-match view");
                        Check(((ToggleButton)main.FindName("Toggle")).IsEnabled && store.Load().Single().Mode == Mode.Only6, "hidden rules remain enabled and saved");
                        search.Text = Path.GetFileName(fixturePath).ToUpperInvariant();
                        Check(rules.Items.Count == 1, "find rule by executable");
                        ((Button)main.FindName("ClearSearch")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Check(search.Text == "" && rules.Items.Count == 1, "clear filter restores rules");
                        main.Width = main.MinWidth;
                        main.Height = main.MinHeight;
                        await Task.Delay(120);
                        Capture(main, "03-compact.png");
                        var scroller = (ScrollViewer)main.FindName("RuleScroll");
                        var first = (FrameworkElement)rules.ItemContainerGenerator.ContainerFromIndex(0);
                        double bottom = first.TranslatePoint(new Point(0, first.ActualHeight), scroller).Y;
                        Check(first.ActualHeight > 0 && bottom <= scroller.ActualHeight + 1, "one full rule fits at minimum window size");
                        Check(ChildControls<ComboBox>(main).Single().SelectedValue.Equals(Mode.Only6), "reloading a filtered rule preserves the policy");

                        await ChooseRunning(main, fixture, false);
                        Check(store.Load().Count == 1, "duplicate application is rejected");
                        await CheckDetails(main, fixturePath);
                        CheckHelp(main);
                        apps.SelectedIndex = 0;
                        await Task.Delay(100);
                        ChildControls<Button>(main).Single(button => button.Name == "RemoveRule").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Check(store.Load().Count == 0, "delete rule persists, status = " + ((TextBlock)main.FindName("Notice")).Text);
                        var undo = (Button)main.FindName("UndoRemove");
                        Check(undo.IsVisible, "offer undo after deleting last app");
                        undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Check(store.Load().Single().Mode == Mode.Only6 && !undo.IsVisible, "undo restores saved strategy");
                        Check(((TextBlock)main.FindName("StateLabel")).Text.Contains("暂停"), "saved is not active");
                        Check(!((ToggleButton)main.FindName("Toggle")).IsChecked.Value && !((ToggleButton)main.FindName("Monitor")).IsChecked.Value, "both switches stay off while browsing");
                        var controls = ChildControls<Button>((Grid)main.FindName("WindowControls")).ToArray();
                        Check(controls.Length == 3, "three window controls");
                        controls[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await Task.Delay(350);
                        Check(main.WindowState == WindowState.Maximized, "zoom maximizes");
                        controls[2].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await Task.Delay(350);
                        Check(main.WindowState == WindowState.Normal, "zoom restores");
                        var trial = new TrialWindow(new[] { fixturePath });
                        trial.Window.Show();
                        await Task.Delay(160);
                        Capture(trial.Window, "06-trial.png");
                        ChildControls<Button>((Grid)trial.Window.FindName("WindowControls")).First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await Task.Delay(120);
                        Check(!trial.Window.IsVisible, "red window button closes the trial");
                        Check(trial.Result != TrialWindow.Failed, "closing the trial before starting makes no changes");
                        Report(log, "PASS sidebar navigation, traffic view, window controls and switch state");
                        Report(log, "PASS live WPF picker, window search, " + (noInput ? "list selection (no mouse), " : "crosshair drag, ") +
                            "add, policy edit, app diagnosis, rule search, compact layout, file details, help, duplicates and removal");
                        main.Close();
                    }
                    catch (Exception ex)
                    {
                        Report(log, "FAIL " + ex);
                        app.Shutdown(1);
                    }
                };
                return app.Run(main);
            }
            finally
            {
                if (fixture != null)
                {
                    using (fixture) if (!fixture.HasExited) { fixture.Kill(); fixture.WaitForExit(); }
                }
                File.Delete(fixturePath);
                File.Delete(path);
            }
        }

        private static int FixtureWindow()
        {
            var workArea = SystemParameters.WorkArea;
            var fixture = new Window
            {
                Title = "双栈窗口识别测试",
                Width = 240, Height = 118,
                Left = workArea.Right - 250, Top = workArea.Top + 16,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Topmost = true,
                Content = new TextBlock { Text = "测试目标窗口", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            return new Application().Run(fixture);
        }

        private static async Task ChooseRunning(Window main, Process fixture, bool drag, bool noInput = false)
        {
            Exception error = null;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            int attempts = 0;
            timer.Tick += async (sender, args) =>
            {
                var picker = main.OwnedWindows.OfType<Window>().FirstOrDefault(window => window.IsVisible);
                try
                {
                    if (++attempts > 30) throw new TimeoutException("Running program picker did not populate");
                    if (picker == null) return;
                    var list = (ListBox)picker.FindName("Programs");
                    var target = (Button)picker.FindName("TargetWindow");
                    if (list.Items.Count == 0 || !target.IsEnabled) return;
                    fixture.Refresh();
                    string fixturePath = ProcessNetwork.ImagePath(fixture.Id);
                    var first = list.Items.OfType<AppCandidate>().Single(app => String.Equals(app.MainPath, fixturePath, StringComparison.OrdinalIgnoreCase));
                    var search = (TextBox)picker.FindName("SearchText");
                    search.Text = "there-is-no-such-program-" + Guid.NewGuid().ToString("N");
                    Check(list.Items.Count == 0, "search excludes unmatched processes");
                    search.Text = "窗口识别测试";
                    Check(list.Items.Count == 1 && list.Items[0] == first, "find fixture by visible window title");
                    timer.Stop();
                    if (drag && !noInput) await DragToWindow(picker, target, fixture);
                    else list.SelectedItem = first;
                    Check(list.SelectedItem == first, "select exact app (rather than using the visible window title as an executable)");
                    Check(((Button)picker.FindName("Confirm")).IsEnabled, "valid result enables confirmation");
                    if (!drag) Check((string)((Button)picker.FindName("Confirm")).Content == "完成", "existing app can be tested without adding a duplicate");
                    Check(((ItemsControl)picker.FindName("PreviewPrograms")).Items.Count == first.Programs.Length, "matched files are previewed before adding");
                    if (drag)
                    {
                        var steam = list.Items.OfType<AppCandidate>().FirstOrDefault(app => app.Name == "Steam" && app.Programs.Length > 1);
                        if (steam != null && !noInput)
                        {
                            search.Text = "Steam";
                            list.SelectedItem = steam;
                            Check(((ItemsControl)picker.FindName("PreviewPrograms")).Items.Count == steam.Programs.Length, "multiple Steam program files are visible in the preview");
                            Check(!((TextBlock)picker.FindName("TargetHint")).Text.StartsWith("已识别", StringComparison.Ordinal), "manual selection clears old crosshair feedback");
                            var serviceHost = (TextBox)picker.FindName("ServiceHost");
                            for (int retry = 0; retry < 40 && serviceHost.Text.Length == 0; retry++) await Task.Delay(100);
                            Check(serviceHost.Text.Length > 0, "suggest a test target for Steam");
                            search.Text = "窗口识别测试";
                            list.SelectedItem = first;
                        }
                        var service = new TcpListener(IPAddress.IPv6Loopback, 0);
                        service.Start();
                        try
                        {
                            var host = (TextBox)picker.FindName("ServiceHost");
                            var test = (Button)picker.FindName("TestService");
                            var status = (TextBlock)picker.FindName("ServiceResult");
                            host.Text = "::1";
                            ((TextBox)picker.FindName("ServicePort")).Text = ((IPEndPoint)service.LocalEndpoint).Port.ToString();
                            test.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            for (int i = 0; i < 30 && !test.IsEnabled; i++) await Task.Delay(100);
                            Check(status.Text.Contains("成功") && service.Pending(), "picker actively connects to selected IPv6 endpoint");
                            Capture(picker, "02-picker.png");
                            host.Text = "127.0.0.1";
                            Check(!status.Text.Contains("成功"), "old result cleared on change");
                        }
                        finally { service.Stop(); }
                        var policy = (ComboBox)picker.FindName("InitialPolicy");
                        Check(policy.Items.Count == 6 && policy.IsEnabled, "initial policy choices");
                        policy.SelectedValue = Mode.Prefer6;
                    }
                    ((Button)picker.FindName("Confirm")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                catch (Exception ex)
                {
                    timer.Stop();
                    error = ex;
                    if (picker != null) picker.Close();
                }
            };
            timer.Start();
            ((Button)main.FindName(drag ? "FirstApp" : "AddProgram")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            timer.Stop();
            if (error != null) throw error;
            await Task.Delay(160);
        }

        private static async Task DragToWindow(Window picker, Button target, Process fixture)
        {
            // Floating desktop widgets can obscure even an active picker. Keep the two
            // test windows above them during the drag and verify both hit targets.
            picker.Topmost = true;
            picker.Activate();
            await Task.Delay(150);
            var start = target.PointToScreen(new Point(target.ActualWidth / 2, target.ActualHeight / 2));
            WindowRect rectangle;
            Check(GetWindowRect(fixture.MainWindowHandle, out rectangle), "controlled fixture has native screen bounds");
            int x = (rectangle.Left + rectangle.Right) / 2;
            int y = (rectangle.Top + rectangle.Bottom) / 2;
            AppWindow hit = ApplicationDiscovery.AtPoint(x, y, Launcher.ExePath);
            Check(hit != null && hit.Title == "双栈窗口识别测试", "window hit resolves the controlled window under the cursor");
            AppWindow buttonWindow = ApplicationDiscovery.AtPoint((int)start.X, (int)start.Y, "");
            Check(buttonWindow != null && String.Equals(buttonWindow.Path, Launcher.ExePath, StringComparison.OrdinalIgnoreCase),
                "drag starts on our picker window at " + start + " (active=" + picker.IsActive + ", window=" +
                (buttonWindow == null ? "none" : Path.GetFileName(buttonWindow.Path)) + ")");
            ScreenPosition original;
            Check(GetCursorPos(out original), "remember user cursor");
            bool pressed = false;
            try
            {
                Check(SetCursorPos((int)start.X, (int)start.Y), "move to own crosshair button");
                await Task.Delay(80);
                mouse_event(2, 0, 0, 0, UIntPtr.Zero);
                pressed = true;
                await Task.Delay(110);
                Check(target.IsMouseCaptured, "drag button captures the mouse");
                Check(SetCursorPos(x, y), "drag to the controlled fixture window");
                await Task.Delay(80);
                mouse_event(4, 0, 0, 0, UIntPtr.Zero);
                pressed = false;
                await Task.Delay(180);
                Check(!target.IsMouseCaptured, "drag releases capture");
                Check(((TextBlock)picker.FindName("TargetHint")).Text.StartsWith("已识别", StringComparison.Ordinal), "drag reports the found app");
            }
            finally
            {
                if (pressed) mouse_event(4, 0, 0, 0, UIntPtr.Zero);
                SetCursorPos(original.X, original.Y);
                picker.Topmost = false;
            }
        }

        private static void CheckHelp(Window main)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            int count = 0;
            timer.Tick += (sender, args) =>
            {
                timer.Stop();
                var dialog = main.OwnedWindows.OfType<Window>().Single(window => window.IsVisible);
                count = ((ItemsControl)dialog.FindName("Policies")).Items.Count;
                Capture(dialog, "05-help.png");
                dialog.Close();
            };
            timer.Start();
            ((Button)main.FindName("HelpButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            timer.Stop();
            Check(count == PolicyChoice.All.Length, "help lists all available policies");
        }

        private static async Task CheckDetails(Window main, string path)
        {
            Exception error = null;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            timer.Tick += (sender, args) =>
            {
                timer.Stop();
                var dialog = main.OwnedWindows.OfType<Window>().Single(window => window.IsVisible);
                try
                {
                    Check(ChildControls<TextBox>(dialog).Any(input => input.Text == path && input.IsReadOnly), "full executable path is visible and copyable in details");
                    var file = (RuleFile)((ItemsControl)dialog.FindName("Paths")).Items[0];
                    var row = (RuleRow)dialog.DataContext;
                    var sample = new Dictionary<string, ProcessNetwork.TcpCounts> { { file.Path, new ProcessNetwork.TcpCounts { V4 = 12, V6 = 34 } } };
                    row.ShowTcp(sample);
                    dialog.UpdateLayout();
                    Check(ChildControls<TextBlock>(dialog).Any(block => block.Text == "12") && ChildControls<TextBlock>(dialog).Any(block => block.Text == "34"), "live updates of both counts reach the details view");
                    Check(ChildControls<TextBlock>(dialog).Any(block => block.Text.Contains("同时使用")), "detail note explains dual-stack connections while paused");
                    Capture(dialog, "04-details.png");
                }
                catch (Exception ex) { error = ex; }
                finally { dialog.Close(); }
            };
            timer.Start();
            ChildControls<Button>(main).Single(button => button.Name == "RuleDetails").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            timer.Stop();
            if (error != null) throw error;
            await Task.Delay(50);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowRect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct ScreenPosition { public int X, Y; }
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool GetWindowRect(IntPtr window, out WindowRect rectangle);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool GetCursorPos(out ScreenPosition point);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern void mouse_event(uint flags, uint dx, uint dy, uint buttons, UIntPtr extra);

        private static IEnumerable<T> ChildControls<T>(DependencyObject root) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T) yield return (T)child;
                foreach (T nested in ChildControls<T>(child)) yield return nested;
            }
        }

        private static void Capture(Window window, string file)
        {
            window.UpdateLayout();
            var content = (FrameworkElement)HwndSource.FromHwnd(new WindowInteropHelper(window).Handle).RootVisual;
            var bounds = new VisualBrush(content) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top };
            var visual = new DrawingVisual();
            using (var draw = visual.RenderOpen())
            {
                var rect = new Rect(0, 0, content.ActualWidth, content.ActualHeight);
                draw.DrawRectangle(window.Background, null, rect);
                draw.DrawRectangle(bounds, null, rect);
            }
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(Path.Combine(Output, file))) png.Save(stream);
        }

        private static void LiveWfp(TextWriter log)
        {
            using (var identity = WindowsIdentity.GetCurrent())
                Check(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator), "WFP integration requires administrator");

            CheckEstablishedFlows(log);

            string target = Path.Combine(Output, "WfpTarget.exe");
            string control = Path.Combine(Output, "WfpControl.exe");
            File.Copy(Launcher.ExePath, target, true);
            File.Copy(Launcher.ExePath, control, true);
            var ipv4 = new TcpListener(IPAddress.Loopback, 0);
            var ipv6 = new TcpListener(IPAddress.IPv6Loopback, 0);
            try
            {
                ipv4.Start();
                ipv6.Start();
                int port4 = ((IPEndPoint)ipv4.LocalEndpoint).Port;
                int port6 = ((IPEndPoint)ipv6.LocalEndpoint).Port;
                CheckNetdiskHost(log, port4, port6);
                int pass = 0;
                int deny = 13;
                CheckWire(target, "127.0.0.1", port4, false, pass);
                CheckWire(target, "::1", port6, false, pass);
                CheckWire(target, "::ffff:127.0.0.1", port4, true, pass);
                Report(log, "PASS baseline native IPv4, native IPv6, and dual-mode mapped IPv4");

                var rules = new Dictionary<string, Family>(StringComparer.OrdinalIgnoreCase);
                using (var session = new WfpSession(Guid.NewGuid(), true))
                {
                    rules[target] = Family.IPv4;
                    session.Apply(rules);
                    CheckWire(target, "127.0.0.1", port4, false, pass);
                    CheckWire(target, "::1", port6, false, deny);
                    CheckWire(target, "::ffff:127.0.0.1", port4, true, pass);
                    CheckWire(control, "::1", port6, false, pass);
                    Report(log, "PASS Only IPv4 and process isolation");

                    rules[target] = Family.IPv6;
                    session.Apply(rules);
                    CheckWire(target, "127.0.0.1", port4, false, deny);
                    CheckWire(target, "::1", port6, false, pass);
                    CheckWire(target, "::ffff:127.0.0.1", port4, true, deny);
                    CheckWire(control, "127.0.0.1", port4, false, pass);
                    Report(log, "PASS Atomic switch to Only IPv6 and process isolation");

                    rules[target] = Family.Any;
                    Expect<ArgumentOutOfRangeException>(() => session.Apply(rules), "invalid new rule aborts transaction");
                    CheckWire(target, "127.0.0.1", port4, false, deny);
                    rules.Clear();
                    session.Apply(rules);
                    CheckWire(target, "127.0.0.1", port4, false, pass);
                    rules[target] = Family.IPv6;
                    session.Apply(rules);
                }
                CheckWire(target, "127.0.0.1", port4, false, pass);
                Report(log, "PASS failed transaction rollback, rule removal and session cleanup");

                using (var session = new WfpSession(Guid.NewGuid(), false))
                {
                    session.Apply(rules);
                    session.Apply(rules);
                    CheckWire(target, "127.0.0.1", port4, false, pass);
                    CheckWire(target, "::ffff:127.0.0.1", port4, true, pass);
                    Report(log, "PASS product loopback exception and session health query");

                    const string probe4 = "223.5.5.5";
                    const string probe6 = "2400:3200::1";
                    var live4 = NetworkProbe.Connect(IPAddress.Parse(probe4), 443, 2300);
                    var live6 = NetworkProbe.Connect(IPAddress.Parse(probe6), 443, 2300);
                    Task.WaitAll(live4, live6);
                    if (!live4.Result.HasValue || !live6.Result.HasValue) Report(log, "SKIP public dual-stack probes unavailable");
                    else
                    {
                        CheckWire(target, probe4, 443, false, deny);
                        CheckWire(target, probe6, 443, false, pass);
                        CheckWire(control, probe4, 443, false, pass);
                        rules[target] = Family.IPv4;
                        session.Apply(rules);
                        CheckWire(target, probe4, 443, false, pass);
                        CheckWire(target, probe6, 443, false, deny);
                        CheckWire(control, probe6, 443, false, pass);
                        Report(log, "PASS selected-only outbound IPv4/IPv6 on public endpoints with product settings");
                    }
                }
            }
            finally
            {
                ipv4.Stop();
                ipv6.Stop();
                File.Delete(target);
                File.Delete(control);
            }
        }

        private static void CheckNetdiskHost(TextWriter log, int port4, int port6)
        {
            string folder = Path.Combine(Output, Guid.NewGuid().ToString("N"));
            string browser = Path.Combine(folder, @"module\BrowserEngine");
            string main = Path.Combine(folder, "BaiduNetdisk.exe");
            string host = Path.Combine(browser, "baidunetdiskhost.exe");
            Directory.CreateDirectory(browser);
            try
            {
                File.Copy(Launcher.ExePath, main);
                File.Copy(Launcher.ExePath, host);
                var profiles = new List<Profile> { new Profile(main, Mode.Only6) };
                BaiduNetdisk.Expand(profiles, path => File.Exists(path) ? new ProgramIdentity(path,
                    path == main ? "BaiduYunGuanjia Application" : "", null, "Baidu.com, Inc.") : null);
                var rules = MainWindow.ChooseRules(profiles.Select(profile => new RuleRow(profile)), null, new HashSet<string>());
                Check(rules.Count == 2 && rules[host] == Family.IPv6, "temporary helper inherits the application policy");
                CheckWire(host, "127.0.0.1", port4, false, 0);
                using (var session = new WfpSession(Guid.NewGuid(), true))
                {
                    session.Apply(rules);
                    CheckWire(host, "127.0.0.1", port4, false, 13);
                    CheckWire(host, "::ffff:127.0.0.1", port4, true, 13);
                    CheckWire(host, "::1", port6, false, 0);
                }
                CheckWire(host, "127.0.0.1", port4, false, 0);
                Report(log, "PASS Netdisk helper fixture blocks native and mapped IPv4, allows IPv6 and recovers after cleanup");
            }
            finally
            {
                File.Delete(host);
                File.Delete(main);
                Directory.Delete(browser);
                Directory.Delete(Path.Combine(folder, "module"));
                Directory.Delete(folder);
            }
        }

        private static void CheckTraffic(TextWriter log)
        {
            string[] target = { Launcher.ExePath };
            using (var monitor = new TrafficMonitor(target, true))
            {
                using (var tcp4 = new TestConnection(IPAddress.Loopback))
                using (var tcp6 = new TestConnection(IPAddress.IPv6Loopback))
                {
                    Check(tcp4.Transfers() && tcp6.Transfers(), "send TCP test data");
                    WaitTraffic(monitor, log, "TCP", 1);
                }
                monitor.Reset(target);
                foreach (var ip in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
                {
                    using (var receiver = new UdpClient(new IPEndPoint(ip, 0)))
                    using (var sender = new UdpClient(ip.AddressFamily))
                    {
                        receiver.Client.ReceiveTimeout = 2000;
                        IPEndPoint from = null;
                        sender.Send(new byte[100], 100, (IPEndPoint)receiver.Client.LocalEndPoint);
                        Check(receiver.Receive(ref from).Length == 100, "UDP delivered");
                    }
                }
                WaitTraffic(monitor, log, "UDP", 100);
                monitor.Reset(new string[0]);
                using (var ignored = new TestConnection(IPAddress.Loopback))
                    Check(ignored.Transfers(), "send untracked data");
                System.Threading.Thread.Sleep(1800);
                Check(monitor.Take().Count == 0, "don't count an unselected process");
            }
            using (var monitor = new TrafficMonitor(target))
            {
                using (var loop = new TestConnection(IPAddress.Loopback))
                    Check(loop.Transfers(), "loopback transfer");
                System.Threading.Thread.Sleep(1900);
                Check(monitor.Take().Count == 0, "exclude loopback in production mode");
            }
            Report(log, "PASS traffic session restart, target isolation and loopback exception");
            CheckTrial(log);
        }

        private static void CheckTrial(TextWriter log)
        {
            var paths = new[] { Launcher.ExePath };
            var v4 = IPAddress.Parse("223.5.5.5");
            var v6 = IPAddress.Parse("2400:3200::1");
            Check(NetworkProbe.Connect(v4, 443, 3000).Result.HasValue, "trial IPv4 baseline");
            foreach (bool early in new[] { true, false })
            {
                using (var cancel = new System.Threading.CancellationTokenSource())
                {
                    var signal = new TaskCompletionSource<bool>();
                    var progress = new Progress<string>(message => signal.TrySetResult(true));
                    var watch = Stopwatch.StartNew();
                    var task = Task.Run(() => TrialWindow.Measure(paths, early ? 30 : 5, cancel.Token, progress));
                    Traffic sum;
                    try
                    {
                        if (!signal.Task.Wait(5500)) throw new TimeoutException("trial start");
                        Check(!NetworkProbe.Connect(v4, 443, 1700).Result.HasValue, "IPv4 denied in trial");
                        if (early) cancel.Cancel();
                        else
                        using (var socket = new TcpClient(AddressFamily.InterNetworkV6))
                        {
                            Check(socket.ConnectAsync(v6, 443).Wait(2400), "trial permits IPv6");
                            socket.ReceiveTimeout = socket.SendTimeout = 2400;
                            using (var ssl = new System.Net.Security.SslStream(socket.GetStream()))
                            {
                                ssl.AuthenticateAsClient("dns.alidns.com", null, System.Security.Authentication.SslProtocols.Tls12, false);
                            }
                        }
                        sum = task.GetAwaiter().GetResult();
                    }
                    finally
                    {
                        cancel.Cancel();
                        task.GetAwaiter().GetResult();
                    }
                    Check(early ? watch.Elapsed.TotalSeconds < 15 : watch.Elapsed.TotalSeconds >= 5, "trial deadline");
                    if (!early) Check(sum.Sent6 > 0 && sum.Received6 > 0 && sum.Total4 == 0, "observe actual IPv6 TLS traffic only");
                    Check(NetworkProbe.Connect(v4, 443, 3000).Result.HasValue, "trial restores IPv4");
                    Report(log, "PASS trial " + (early ? "cancel" : "timeout") + ", IPv4 restored, IPv6 rx/tx " + sum.Received6 + "/" + sum.Sent6);
                }
            }
        }

        private static void WaitTraffic(TrafficMonitor monitor, TextWriter log, string protocol, int size)
        {
            Traffic sum = new Traffic();
            for (int i = 0; i < 10; i++)
            {
                System.Threading.Thread.Sleep(400);
                foreach (var value in monitor.Take().Values) sum.Add(value);
                if (sum.Received4 >= size && sum.Sent4 >= size && sum.Received6 >= size && sum.Sent6 >= size) break;
            }
            Report(log, protocol + " IPv4 rx/tx " + sum.Received4 + "/" + sum.Sent4 + ", IPv6 rx/tx " + sum.Received6 + "/" + sum.Sent6);
            Check(!monitor.Incomplete && sum.Received4 >= size && sum.Sent4 >= size && sum.Received6 >= size && sum.Sent6 >= size,
                protocol + " byte counters");
        }

        private static void CheckEstablishedFlows(TextWriter log)
        {
            var rules = new Dictionary<string, Family>(StringComparer.OrdinalIgnoreCase);
            using (var session = new WfpSession(Guid.NewGuid(), true))
            using (var ipv4 = new TestConnection(IPAddress.Loopback))
            using (var ipv6 = new TestConnection(IPAddress.IPv6Loopback))
            {
                Check(ipv4.Transfers() && ipv6.Transfers(), "test process uses both TCP families before activation");
                rules[Launcher.ExePath] = Family.IPv6;
                session.Apply(rules);
                Check(ipv6.Transfers(), "existing IPv6 connection survives IPv6 selection");
                Check(!ipv4.Transfers(), "existing IPv4 connection still transfers data under IPv6-only policy");
                Report(log, "PASS activating IPv6 blocks data on existing IPv4 while preserving IPv6");

                rules[Launcher.ExePath] = Family.IPv4;
                session.Apply(rules);
                using (var fresh4 = new TestConnection(IPAddress.Loopback))
                {
                    Check(fresh4.Transfers(), "new IPv4 connection works after switching");
                    Check(!ipv6.Transfers(), "existing IPv6 connection still transfers data after switching to IPv4");
                    Report(log, "PASS switching to IPv4 blocks data on existing IPv6 while allowing new IPv4");
                }
            }
        }

        // Exercise payload delivery, not the socket's cached Connected flag or a local send buffer.
        private sealed class TestConnection : IDisposable
        {
            private readonly Socket client;
            private readonly Socket server;

            public TestConnection(IPAddress address)
            {
                var listener = new TcpListener(address, 0);
                client = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    listener.Start();
                    client.Connect(listener.LocalEndpoint);
                    server = listener.AcceptSocket();
                    client.SendTimeout = server.ReceiveTimeout = 2000;
                }
                catch
                {
                    Dispose();
                    throw;
                }
                finally { listener.Stop(); }
            }

            public bool Transfers()
            {
                try
                {
                    var data = new byte[1];
                    return client.Send(new byte[] { 42 }) == 1 && server.Receive(data) == 1 && data[0] == 42;
                }
                catch (SocketException ex)
                {
                    if (ex.SocketErrorCode == SocketError.ConnectionReset || ex.SocketErrorCode == SocketError.ConnectionAborted
                        || ex.SocketErrorCode == SocketError.AccessDenied || ex.SocketErrorCode == SocketError.TimedOut) return false;
                    throw;
                }
            }

            public void Dispose()
            {
                if (server != null) server.Dispose();
                client.Dispose();
            }
        }

        private static void CheckWire(string program, string ip, int port, bool dual, int expected)
        {
            var request = new ProcessStartInfo(program, "--wire " + ip + " " + port + (dual ? " dual" : " native"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using (var process = Process.Start(request))
            {
                if (!process.WaitForExit(6000))
                {
                    process.Kill();
                    process.WaitForExit();
                    throw new TimeoutException("Wire client timeout");
                }
                Check(process.ExitCode == expected, Path.GetFileName(program) + " " + ip + " exit " + process.ExitCode + " expected " + expected);
            }
        }

        private static int Wire(string address, string port, string mode)
        {
            var ip = IPAddress.Parse(address);
            using (var socket = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp))
            {
                try
                {
                    if (mode == "dual") socket.DualMode = true;
                    socket.Connect(ip, Int32.Parse(port));
                    return 0;
                }
                catch (SocketException ex) { return ex.SocketErrorCode == SocketError.AccessDenied ? 13 : ex.ErrorCode; }
            }
        }

        private static void Expect<T>(System.Action act, string message) where T : Exception
        {
            try { act(); }
            catch (T) { return; }
            throw new InvalidOperationException("Expected " + typeof(T).Name + " from " + message);
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private static string Format(IEnumerable<int?> samples)
        {
            return String.Join(", ", samples.Select(ms => ms.HasValue ? ms + " ms" : "unreachable"));
        }

        private static void Report(TextWriter log, string text)
        {
            log.WriteLine(text);
            Console.WriteLine(text);
        }
    }
}
