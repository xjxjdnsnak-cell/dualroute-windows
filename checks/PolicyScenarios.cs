using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DualRoute
{
    // Replay decisions without opening a WFP session. Each step lists the paths on
    // which the synthetic client can finish it, independent of public TCP probes.
    internal static class PolicyScenarios
    {
        private enum Strategy { WindowsModel, Legacy131, Automatic }
        private enum Paths { Neither = 0, V4 = 1, V6 = 2, Both = 3 }

        private sealed class SimulatedEngine : IRuleSession
        {
            public Family Allowed;
            public bool ClosedCleanly { get; private set; }
            public void Apply(Dictionary<string, Family> rules)
            {
                Allowed = rules.Count == 0 ? Family.Any : rules[Launcher.ExePath];
            }
            public void Dispose() { Allowed = Family.Any; ClosedCleanly = true; }
        }

        private sealed class Scenario
        {
            public readonly string Name;
            public readonly ProbeSnapshot First, Next;
            public readonly Family InFlight;
            private readonly Paths[] steps;
            public bool NetworkChanged;

            public Scenario(string name, ProbeSnapshot first, ProbeSnapshot next, Family inFlight, params Paths[] steps)
            {
                Name = name;
                First = first;
                Next = next;
                InFlight = inFlight;
                this.steps = steps;
            }

            // The fixture explicitly tries all permitted alternatives for each
            // read-only operation. Windows cannot retry an application's HTTP job.
            public bool CanComplete(Family allowed)
            {
                var routes = allowed == Family.Any ? Paths.Both : allowed == Family.IPv4 ? Paths.V4 : Paths.V6;
                return steps.All(step => (step & routes) != 0);
            }
        }

        // Frozen 342c275 Automatic branch. In particular, disjoint successes
        // incorrectly behaved like a close latency tie.
        internal static Family Legacy(ProbeSnapshot sample, Family previous)
        {
            if (sample.Reachable4 == 0 && sample.Reachable6 == 0) return Family.Any;
            if (sample.Reachable4 != sample.Reachable6)
                return sample.Reachable4 > sample.Reachable6 ? Family.IPv4 : Family.IPv6;
            var paired = sample.Samples4.Zip(sample.Samples6, (v4, v6) => v4 - v6)
                .Where(ms => ms.HasValue).Select(ms => (double)ms.Value).DefaultIfEmpty(0).Average();
            if (Math.Abs(paired) >= 15) return paired > 0 ? Family.IPv6 : Family.IPv4;
            return previous == Family.Any ? Family.IPv6 : previous;
        }

        private static void Apply(RuleSession session, Strategy strategy, RuleRow row, ProbeHistory history, ProbeSnapshot sample)
        {
            if (strategy == Strategy.Legacy131)
            {
                var old = new Dictionary<string, Family>();
                row.AppliedFamily = Legacy(sample, row.AppliedFamily);
                if (row.AppliedFamily != Family.Any) old.Add(row.Path, row.AppliedFamily);
                session.Apply(old);
                return;
            }
            if (sample != null) history.Record(sample);
            var rules = MainWindow.ChooseRules(new[] { row }, history, new HashSet<string>());
            session.Apply(rules);
            row.AppliedFamily = rules.Count == 0 ? Family.Any : rules[row.Path];
        }

        public static void Run(TextWriter log)
        {
            DateTime start = DateTime.UtcNow.AddSeconds(-30);
            var six = new ProbeSnapshot(new int?[] { 60, 63 }, new int?[] { 18, 22 }, start);
            var fourDown = new ProbeSnapshot(new int?[] { null, null }, new int?[] { 23, 44 }, start);
            var sixDown = new ProbeSnapshot(new int?[] { 20, 34 }, new int?[] { null, null }, start);
            var crossed = new ProbeSnapshot(new int?[] { 19, null }, new int?[] { null, 155 }, start);
            var outage = new ProbeSnapshot(new int?[] { null, null }, new int?[] { null, null }, start);
            var tests = new[]
            {
                new Scenario("dual", six, six, Family.IPv6, Paths.Both),
                new Scenario("dual-live-v4", six, six, Family.IPv4, Paths.Both),
                new Scenario("v4-down", fourDown, fourDown, Family.Any, Paths.V6),
                new Scenario("v6-down", sixDown, sixDown, Family.Any, Paths.V4),
                new Scenario("crossed", crossed, outage, Family.Any, Paths.V4),
                new Scenario("v6-tcp-only", six, six, Family.Any, Paths.V4),
                new Scenario("mixed-dependencies", six, six, Family.Any, Paths.V4, Paths.V6, Paths.Both),
                new Scenario("heartbeat6-download4", six, six, Family.IPv6, Paths.V6, Paths.V4),
                new Scenario("udp6-no-reply", six, six, Family.Any, Paths.V4),
                new Scenario("network-switch", six, sixDown, Family.Any, Paths.V4) { NetworkChanged = true },
                new Scenario("service-offline", outage, outage, Family.Any, Paths.Neither)
            };
            Report(log, "Synthetic fallback model, not actual Windows/WFP. First attempt at 0s, explicit retries at 1s, 31s (after probe), 61s (after pause).");
            Report(log, "Strategy / scenario | completed | interrupted | blocked required step | recovery | old rule removed/replaced at probe | pending at pause");
            foreach (Strategy strategy in Enum.GetValues(typeof(Strategy)))
            {
                int completed = 0, interrupted = 0, blocked = 0, removed = 0, pending = 0;
                foreach (var test in tests)
                {
                    var history = new ProbeHistory();
                    history.Reset(new ObservationContext(1, false));
                    Mode mode = strategy == Strategy.WindowsModel ? Mode.Windows : Mode.Automatic;
                    var row = new RuleRow(new Profile(Launcher.ExePath, mode, "Synthetic fixture", new string[0]));
                    var engine = new SimulatedEngine();
                    Family first, next;
                    using (var session = new RuleSession(engine))
                    {
                        Apply(session, strategy, row, history, test.First);
                        // A network change just after a poll leaves legacy rules in place until the next poll.
                        if (test.NetworkChanged && strategy != Strategy.Legacy131)
                        {
                            history.Reset(new ObservationContext(2, false));
                            Apply(session, strategy, row, history, null);
                        }
                        first = engine.Allowed;
                        Apply(session, strategy, row, history, new ProbeSnapshot(test.Next.Samples4, test.Next.Samples6, start.AddSeconds(30)));
                        next = engine.Allowed;
                    }
                    if (engine.Allowed != Family.Any) throw new InvalidOperationException("Pause left a synthetic rule active.");
                    bool possible = test.CanComplete(Family.Any);
                    bool cut = first != Family.Any && test.InFlight != Family.Any && first != test.InFlight;
                    bool wrong = possible && !test.CanComplete(first);
                    bool done = !cut && test.CanComplete(first);
                    bool released = first != Family.Any && next != first;
                    bool remains = next != Family.Any;
                    string recovery = done ? "none" : test.CanComplete(first) ? "1s" :
                        test.CanComplete(next) ? "31s" : test.CanComplete(engine.Allowed) ? "61s" : "unavailable";
                    int d = done ? 1 : 0, i = cut ? 1 : 0, b = wrong ? 1 : 0, r = released ? 1 : 0, p = remains ? 1 : 0;
                    completed += d;
                    interrupted += i;
                    blocked += b;
                    removed += r;
                    pending += p;
                    Report(log, strategy + "/" + test.Name + " | " + d + " | " + i + " | " + b + " | " + recovery + " | " + r + " | " + p);
                    if (strategy != Strategy.Legacy131 && (done != possible || cut || wrong || released || remains))
                        throw new InvalidOperationException("Unexpected restriction or task loss in " + test.Name);
                }
                Report(log, strategy + " first=" + completed + "/" + tests.Length + " interruptions=" + interrupted +
                    " false-blocks=" + blocked + " probe-removals/replacements=" + removed + " released-on-pause=" + pending);
                if (strategy == Strategy.Legacy131 && (completed != 3 || interrupted != 1 || blocked != 6 || removed != 2 || pending != 9))
                    throw new InvalidOperationException("Legacy fixture did not reproduce the expected failures.");
            }
        }

        private static void Report(TextWriter log, string text)
        {
            log.WriteLine(text);
            Console.WriteLine(text);
        }
    }
}
