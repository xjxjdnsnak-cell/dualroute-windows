using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DualRoute
{
    internal static class ReliabilityTests
    {
        private sealed class Fake : IRuleSession
        {
            public Dictionary<string, Family> Active = new Dictionary<string, Family>();
            public bool Fail, CloseFails;
            public int Releases;
            public bool ClosedCleanly { get { return Releases == 1 && !CloseFails; } }

            public void Apply(Dictionary<string, Family> rules)
            {
                if (Fail) throw new WfpException("simulated transaction", 5);
                Active = rules;
            }

            public void Dispose()
            {
                Releases++;
                if (!CloseFails) Active.Clear();
            }
        }

        private static void Check(bool test, string what)
        {
            if (!test) throw new InvalidOperationException("Reliability: " + what);
        }

        public static void Run()
        {
            var utc = DateTime.UtcNow.AddMinutes(-2);
            Func<int, ProbeSnapshot> four = t => new ProbeSnapshot(new int?[] { 10, 12 }, new int?[] { 35, 37 }, utc.AddSeconds(t));
            var history = new ProbeHistory();
            var context = new ObservationContext(1, false);
            history.Reset(context);
            history.Record(four(0));
            history.Record(four(9));
            Check(history.Candidate == Family.IPv4 && history.Restriction(Mode.Prefer4) == Family.Any, "rapid refresh does not confirm");
            history.Record(four(10));
            Check(history.Restriction(Mode.Prefer4) == Family.IPv4 && history.Restriction(Mode.Prefer6) == Family.IPv6,
                "independent explicit preferences");
            var six = new ProbeSnapshot(new int?[] { null, null }, new int?[] { 40, 23 }, utc.AddSeconds(12));
            history.Record(six);
            Check(history.Restriction(Mode.Prefer4) == Family.Any && history.Restriction(Mode.Prefer6) == Family.IPv6, "release before switching");
            history.Record(new ProbeSnapshot(six.Samples4, six.Samples6, utc.AddSeconds(22)));
            Check(history.Restriction(Mode.Prefer4) == Family.IPv6, "stable fallback");
            Check(!history.Expire(utc.AddSeconds(66)) && history.Expire(utc.AddSeconds(67)) && history.Restriction(Mode.Prefer6) == Family.Any,
                "45 second expiry");
            history.Record(four(70));
            Check(history.Expire(utc) && history.Current == null, "clock reversal");
            foreach (var environment in new[] { new ObservationContext(2, true), new ObservationContext(3, false, false) })
            {
                history.Reset(environment);
                history.Record(four(0));
                history.Record(four(30));
                Check(history.Restriction(Mode.Prefer4) == Family.Any && history.Restriction(Mode.Only4) == Family.IPv4,
                    "proxy or unknown environment never overrides explicit force");
            }
            history.Reset(context);
            history.Record(four(0));
            history.Record(four(30));
            Check(history.Restriction(Mode.Prefer4) == Family.IPv4, "before network change");
            history.Reset(new ObservationContext(2, false));
            Check(history.Candidate == Family.Any && history.Restriction(Mode.Prefer4) == Family.Any, "network invalidation");

            var samples = new Queue<int?>(new int?[] { 19, null, null, 155 });
            var crossed = NetworkProbe.Measure((ip, port, timeout) => Task.FromResult(samples.Dequeue())).GetAwaiter().GetResult();
            history.Record(crossed);
            Check(samples.Count == 0 && history.Explain().Contains("没有共同") && history.Candidate == Family.Any, "injected crossed probes");
            Check(Policy.Select(Mode.Automatic, new ProbeSnapshot(new int?[] { 1, 2, null }, new int?[] { null, null, 3 }), Family.IPv4)
                == Family.Any, "even unequal coverage cannot turn disjoint targets into a pair");
            Check(Policy.Select(Mode.Automatic, new ProbeSnapshot(new int?[] { 1, null }, new int?[] { 16, null }), Family.Any)
                == Family.IPv4, "15 ms threshold");

            var empty = new HashSet<string>();
            foreach (Mode force in new[] { Mode.Only4, Mode.Only6 })
            {
                var fake = new Fake();
                var row = new RuleRow(new Profile(Launcher.ExePath, force, "Fixture", new[] { Launcher.ExePath + ".helper.exe" }));
                using (var session = new RuleSession(fake))
                {
                    session.Apply(MainWindow.ChooseRules(new[] { row }, history, empty));
                    Check(fake.Active.Count == 2, "both components forced");
                    row.AppliedFamily = fake.Active[row.Path];
                    row.SetProfile(row.Profile.WithMode(Mode.Automatic));
                    session.Apply(MainWindow.ChooseRules(new[] { row }, history, empty));
                    Check(fake.Active.Count == 0 && fake.Releases == 0, "old filters actually removed in same session");
                    Check(session.Accept(row.Path, "A") && !session.Accept(row.Path, null) && !session.Accept(row.Path, "A"),
                        "transient file loss remains latched");
                    Check(session.Accept("other", "A") && !session.Accept("other", "B"), "replacement at same path suspended");
                    row.SetProfile(row.Profile.WithMode(force));
                    session.Apply(MainWindow.ChooseRules(new[] { row }, history, empty));
                    fake.Fail = true;
                    try { session.Apply(new Dictionary<string, Family>()); throw new Exception("expected failure"); }
                    catch (WfpException) { }
                    Check(fake.Active.Count == 0 && session.ClosedCleanly, "abort followed by dynamic close");
                    try { session.Apply(fake.Active); throw new Exception("expected closed session"); }
                    catch (ObjectDisposedException) { }
                }
                Check(fake.Releases == 1, "dispose idempotent");
            }
            var failedClose = new Fake { CloseFails = true };
            try
            {
                TrialSafety.RunChecked(failedClose, 100, CancellationToken.None, CancellationToken.None, () => { }, (token, watch) => { });
                throw new Exception("missing close error");
            }
            catch (InvalidOperationException ex) { Check(ex.Message.Contains("无法确认"), "failed close visible"); }

            var app = new AppObservation();
            history.Reset(context);
            history.Record(four(0));
            Func<int, string> describe = seconds => app.Describe(history, Mode.Automatic, Family.Any, utc.AddSeconds(seconds));
            app.Tcp(new[] { new ProcessNetwork.TcpCounts { V4 = 1, Peers = 1 }, new ProcessNetwork.TcpCounts { V6 = 1 } }, utc);
            Check(describe(0).Contains("混合依赖"), "components have different families");
            int old = app.Revision;
            app.Tcp(new[] { new ProcessNetwork.TcpCounts { V4 = 1, Peers = 2 } }, utc);
            var dns = new DnsEvidence { Mixed = true, Summary = "fixture", LifetimeSeconds = 2 };
            app.Dns(dns, old, utc);
            Check(!describe(0).Contains("fixture") && describe(0).Contains("优先核对 IPv4"), "discard late association");
            Check(!app.Describe(history, Mode.Windows, Family.Any, utc).Contains("优先核对"), "observation only");
            app.Dns(dns, app.Revision, utc);
            Check(describe(1).Contains("混合依赖") && !describe(2).Contains("fixture"), "DNS TTL");
            var packet = new Traffic();
            packet.Count(10, false, 100);
            packet.Count(43, false, 20);
            packet.Count(58, true, 10);
            Check(packet.Total4 == 120 && packet.Udp4 == 20 && packet.Udp6 == 10, "UDP is a subset of total ETW bytes");
            app.Observe(packet, utc.AddSeconds(3), false);
            Check(describe(3).Contains("任务结果未知"), "traffic never marks a task complete");
            app.ReportTask(false, utc.AddSeconds(3));
            Check(describe(4).Contains("任务失败") && describe(33).Contains("任务结果未知"), "heartbeat does not override failure, feedback expires");
            Check(describe(33).Contains("暂无流量") && describe(33).Contains("暂无有效 TCP"), "stale TCP and ETW");
            app.ReportTask(true, utc);
            app.Reset();
            Check(describe(1).Contains("任务结果未知"), "no feedback across reset");
        }
    }
}
