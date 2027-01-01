using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace DualRoute
{
    // One selected outcome per task. The controller never sees the other route.
    // H is a separate dynamic program with both potential outcomes, including
    // switching costs. No networking, retries, parallel requests or user data.
    internal static class AdaptiveSimulation
    {
        private const int Deadline = 5000, Tasks = 100;
        private const long Size = 1024 * 1024;
        private static readonly int[] Horizons = { 1, 3, 5, 10, 20, 50, 100 };
        private static readonly TransferVariant[] Arms = { TransferVariant.Default, TransferVariant.Classic,
            TransferVariant.Fixed, TransferVariant.Decay, TransferVariant.Adaptive, TransferVariant.Selective };
        private static readonly string[] Scenarios = { "equal", "fast4", "fast6", "reverse", "drift",
            "timeout", "503", "truncate", "quick-connect-slow-body", "slow-connect-quick-body",
            "reuse", "passive-sticky", "passive-natural" };
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // Failure is never a fast completion. Compare success counts first and
        // show actual elapsed and deadline-charged elapsed as separate metrics.
        private struct Score
        {
            public int Done, Swaps, Explores, Warm, Streak, Recovery, Four;
            public double Wall, Charged, After;
            public Family Last;

            public Score Add(TransferResult result, bool explored, int task, int change, Family newBest)
            {
                var next = this;
                if (result.Success) next.Done++;
                if (Last != Family.Any && Last != result.Used) next.Swaps++;
                if (explored) next.Explores++;
                if (result.Reused) next.Warm++;
                if (result.Used == Family.IPv4) next.Four++;
                next.Last = result.Success ? result.Used : Family.Any;
                next.Wall += result.ElapsedMs;
                double cost = result.Success ? result.ElapsedMs : Deadline;
                next.Charged += cost;
                if (task > change)
                {
                    next.After += cost;
                    next.Streak = result.Success && result.Used == newBest ? Streak + 1 : 0;
                    if (next.Streak == 3 && Recovery == 0) next.Recovery = task - change;
                }
                return next;
            }

            public static Score Best(Score a, Score b)
            {
                return a.Done != b.Done ? (a.Done > b.Done ? a : b) : (a.Charged <= b.Charged ? a : b);
            }
        }

        private struct Route
        {
            public double Setup, Body;
            public int Fault;

            public TransferResult Result(Family family, bool reuse)
            {
                double setup = reuse ? 0 : Setup;
                double first = setup + 12;
                bool timeout = Fault == 28, rejected = Fault == 22, cut = Fault == 18;
                return new TransferResult
                {
                    Used = family, Success = Fault == 0, Status = rejected ? 503 : 200, ExitCode = Fault, Reused = reuse,
                    Bytes = rejected ? 0 : timeout || cut ? Size / 2 : Size,
                    ConnectMs = setup * 0.4, TlsMs = setup * 0.6, FirstByteMs = first,
                    ReadMs = timeout ? Deadline - setup : 12 + (rejected ? 0 : cut ? Body / 2 : Body),
                    ElapsedMs = timeout ? Deadline : first + (rejected ? 0 : cut ? Body / 2 : Body),
                    LongestPauseMs = timeout ? Deadline - first - Body / 2 : 0
                };
            }
        }

        private static Route Generate(string scene, bool v4, bool favored, int task, int change,
            double common, double jitter, double fault, double scale)
        {
            bool quick = favored;
            double body = 190, setup = 48;
            switch (scene)
            {
                case "equal": jitter = 1; break;
                case "fast4": body = v4 ? 95 : 340; break;
                case "fast6": body = v4 ? 340 : 95; break;
                case "reverse":
                    if (task > change) quick = !quick;
                    body = quick ? 85 : 360;
                    break;
                case "drift":
                    double phase = Math.Min(1, Math.Max(0, (task - change + 30) / 60.0));
                    body = 85 + 280 * (favored ? phase : 1 - phase);
                    break;
                case "quick-connect-slow-body":
                case "slow-connect-quick-body":
                    bool cheapSetup = (scene == "quick-connect-slow-body") == v4;
                    setup = cheapSetup ? 8 : 110;
                    body = cheapSetup ? 485 : 95;
                    break;
                case "reuse":
                    setup = 180;
                    body = favored ? 60 : 115;
                    break;
                default: body = favored ? 75 : 295; break;
            }
            int code = scene == "timeout" ? 28 : scene == "503" ? 22 : scene == "truncate" ? 18 : 0;
            return new Route { Setup = setup * common, Body = body * jitter * common * scale,
                Fault = favored && fault < 0.23 ? code : 0 };
        }

        private static void Simulate(string scene, int seed, Score[,,] rows, int index)
        {
            var rng = new Random(seed);
            var initial = rng.Next(2) == 0 ? Family.IPv4 : Family.IPv6;
            var favored = rng.Next(2) == 0 ? Family.IPv4 : Family.IPv6;
            var alternate = favored == Family.IPv4 ? Family.IPv6 : Family.IPv4;
            int change = scene == "reverse" || scene == "drift" ? rng.Next(34, 55) : Tasks;
            bool reuse = scene == "reuse";
            var request = new TransferRequest { Mode = TransferMode.Performance, ExpectedBytes = Size, AllowPaid4 = true,
                Budget4 = Size * Tasks, Explore = !scene.StartsWith("passive", StringComparison.Ordinal) };
            var controllers = Arms.Select(a => new AdaptiveQuality(a)).ToArray();
            var totals = new Score[Arms.Length];
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var opt4 = new Score();
            var opt6 = new Score();
            double scale = 0.8 + rng.NextDouble() * 0.4;
            int horizon = 0;
            for (int task = 1; task <= Tasks; task++)
            {
                double common = 0.9 + rng.NextDouble() * 0.2;
                var four = Generate(scene, true, favored == Family.IPv4, task, change, common,
                    0.83 + 0.34 * rng.NextDouble(), rng.NextDouble(), scale);
                var six = Generate(scene, false, favored == Family.IPv6, task, change, common,
                    0.83 + 0.34 * rng.NextDouble(), rng.NextDouble(), scale);
                Family natural = scene == "passive-natural" && ((task - 1) / 8) % 2 != 0
                    ? (initial == Family.IPv4 ? Family.IPv6 : Family.IPv4) : initial;
                for (int arm = 0; arm < controllers.Length; arm++)
                {
                    var q = controllers[arm];
                    string why;
                    Family selected = q.Choose(request, 0, now, out why);
                    if (!request.Explore && q.Explored) throw new InvalidOperationException("Unauthorized exploration");
                    if (selected == Family.Any) selected = natural;
                    var route = selected == Family.IPv4 ? four : six;
                    var result = route.Result(selected, reuse && totals[arm].Last == selected);
                    result.Explored = q.Explored;
                    totals[arm] = totals[arm].Add(result, q.Explored, task, change, alternate);
                    q.Record(result, now.AddMilliseconds(result.ElapsedMs));
                    if (task == Horizons[horizon]) rows[horizon, arm, index] = totals[arm];
                }
                var best4 = Score.Best(
                    opt4.Add(four.Result(Family.IPv4, reuse && opt4.Last == Family.IPv4), false, task, change, alternate),
                    opt6.Add(four.Result(Family.IPv4, false), false, task, change, alternate));
                var best6 = Score.Best(
                    opt6.Add(six.Result(Family.IPv6, reuse && opt6.Last == Family.IPv6), false, task, change, alternate),
                    opt4.Add(six.Result(Family.IPv6, false), false, task, change, alternate));
                opt4 = best4;
                opt6 = best6;
                if (task == Horizons[horizon]) rows[horizon++, Arms.Length, index] = Score.Best(opt4, opt6);
                now = now.AddSeconds(6);
            }
        }

        // Each independent observation is a whole paired seed, never a task
        // within a seed. Intervals are marginal, without multiple-test correction.
        private static string Paired(Score[] a, Score[] b, Func<Score, double> metric)
        {
            var diff = a.Zip(b, (x, y) => metric(x) - metric(y)).ToArray();
            double mean = diff.Average();
            double width = 1.99 * Math.Sqrt(diff.Sum(x => (x - mean) * (x - mean)) / ((diff.Length - 1) * diff.Length));
            return String.Format(Inv, "{0:F3},{1:F3},{2:F3}", mean, mean - width, mean + width);
        }

        private static void Summary(string scene, int n, int h, Score[,,] rows, TextWriter csv, TextWriter log)
        {
            int count = rows.GetLength(2);
            Func<int, Score[]> select = a => Enumerable.Range(0, count).Select(s => rows[h, a, s]).ToArray();
            Func<Score, double> charge = r => r.Charged;
            Func<Score, double> rate = r => 100.0 * r.Done / n;
            var baseline = select(0);
            var classic = select(1);
            var ideal = select(Arms.Length);
            for (int a = 0; a <= Arms.Length; a++)
            {
                var scores = select(a);
                string arm = a == Arms.Length ? "H" : Arms[a].ToString();
                bool reversal = (scene == "reverse" || scene == "drift") && n == Tasks;
                double gap = scores.Average(charge) - ideal.Average(charge);
                if (gap < -0.001 || scores.Where((r, i) => r.Done > ideal[i].Done).Any())
                    throw new InvalidOperationException("Inconsistent offline bound");
                string recovery = ",,";
                if (reversal)
                {
                    var delays = scores.Where(s => s.Recovery > 0).Select(s => s.Recovery).ToArray();
                    recovery = String.Format(Inv, "{0},{1},{2:F2}", count - delays.Length,
                        delays.Length == 0 ? "" : delays.Average().ToString("F2", Inv),
                        scores.Average(s => s.After) - ideal.Average(s => s.After));
                }
                csv.WriteLine(String.Format(Inv,
                    "{0},{1},{2},{3},{4:F3},{5:F2},{6:F2},{7:F2},{8:F2},{9:F2},{10:F2},{11:F2},{12},{13},{14},{15},{16}",
                    scene, n, arm, count, scores.Average(rate), scores.Average(s => s.Wall), scores.Average(charge), gap,
                    scores.Average(s => s.Explores), scores.Average(s => s.Swaps), scores.Average(s => s.Four), scores.Average(s => s.Warm),
                    Paired(scores, baseline, rate), Paired(scores, baseline, charge), Paired(scores, classic, rate),
                    Paired(scores, classic, charge), recovery));
                if (n == Tasks && a < Arms.Length)
                    log.WriteLine(String.Format(Inv, "{0,-24} {1,-8} {2,6:F2}% wall={3,8:F0} charged={4,8:F0} gapH={5,7:F0} dClassic95={6}{7}",
                        scene, arm, scores.Average(rate), scores.Average(s => s.Wall), scores.Average(charge), gap,
                        Paired(scores, classic, charge), reversal ? " unrecovered/recovery/postGapH=" + recovery : ""));
            }
        }

        public static void Run(TextWriter log, bool holdout)
        {
            int count = holdout ? 160 : 96;
            string split = holdout ? "holdout" : "development";
            string dir = Path.Combine(Path.GetDirectoryName(Launcher.ExePath), "checks");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "adaptive-" + split + ".csv");
            log.WriteLine("Synthetic " + split + ", seeds per scenario " + count + ". Fixed 1 MiB per task. No replay. Units ms.");
            log.WriteLine("Completion first. Failed tasks cost 5000 ms INSTEAD of actual duration in charged totals; wall uses raw duration.");
            log.WriteLine("H maximizes completions then minimizes charged ms offline. Delta = arm minus reference; approximate paired 95% CI by seed.");
            log.WriteLine("Recovery = tasks through 3 consecutive new-best completions after switch or drift midpoint. Mean excludes unrecovered.");
            using (var csv = new StreamWriter(file))
            {
                csv.WriteLine("scenario,n,arm,seeds,success_pct,raw_ms,charged_ms,gap_H_ms,explores,swaps,ipv4,reuses," +
                    "d_default_pp,lo_pp,hi_pp,d_default_ms,lo_ms,hi_ms,d_classic_pp,lo_classic_pp,hi_classic_pp," +
                    "d_classic_ms,lo_classic_ms,hi_classic_ms,unrecovered,recovery_tasks_recovered_only,post_change_gap_H_ms");
                var seeds = new Random(holdout ? 173000001 : 977001);
                var used = new HashSet<int>();
                for (int j = 0; j < Scenarios.Length; j++)
                {
                    var rows = new Score[Horizons.Length, Arms.Length + 1, count];
                    for (int s = 0; s < count; s++)
                    {
                        int seed;
                        do { seed = 2 * seeds.Next(Int32.MaxValue / 2) + (holdout ? 1 : 0); } while (!used.Add(seed));
                        Simulate(Scenarios[j], seed, rows, s);
                    }
                    for (int h = 0; h < Horizons.Length; h++) Summary(Scenarios[j], Horizons[h], h, rows, csv, log);
                }
            }
            string message = "PASS synthetic " + split + " " + (count * Scenarios.Length * Tasks * Arms.Length)
                + " online decisions. See checks/" + Path.GetFileName(file);
            log.WriteLine(message);
            Console.WriteLine(message);
        }
    }
}
