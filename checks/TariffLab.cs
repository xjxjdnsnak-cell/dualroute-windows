using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace DualRoute
{
    // Same HTTP server, saved files and byte verification as the quality experiment.
    // Independent service-side accounting: never assume the requested family was used.
    internal static partial class AdaptiveLab
    {
        private const int TariffBytes = 512 * 1024, TariffTasks = 12;
        private const decimal Price4 = 3m, Price6 = 0.2m;
        private static readonly string[] Plans = { "strict", "denied", "cap", "two", "open", "failures", "performance" };

        private sealed class Account : IDisposable
        {
            internal readonly TransferEngine Engine = new TransferEngine();
            internal readonly string Name;
            private readonly List<bool> poor6 = new List<bool>();
            private int attempts;
            private long received4, received6;
            private int done, reused;
            private double elapsed;
            private readonly List<double> times = new List<double>();

            internal Account(string name) { Name = name; }
            public void Dispose() { Engine.Dispose(); }

            internal void Download(int seed, int task, Origin origin, int previous, Work workload,
                string directory, string digest, TextWriter csv)
            {
                var hit = new Exchange { Work = workload, KeepAlive = true };
                bool fast = Name == "performance";
                var r = new TransferRequest
                {
                    Lab = true, Target = origin.Arm(hit, previous), Output = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".dat"),
                    Mode = fast ? TransferMode.Performance : Name == "strict" ? TransferMode.Strict6 : TransferMode.Economy,
                    Service = workload.Service, ExpectedBytes = workload.Size, Sha256 = digest, Explore = fast,
                    AllowPaid4 = Name != "denied" && Name != "strict", Budget4 = (Name == "two" ? 2 : TariffTasks) * TariffBytes,
                    UnitPrice4 = Price4, UnitPrice6 = Price6, MaximumFallbackCost = Name == "cap" ? 0.001m : 0.002m,
                    MinimumBytesPerSecond = Name == "failures" ? 0 : 20000000
                };
                // Compute eligibility from prior wire outcomes and the explicit contract.
                bool eligible = r.Mode == TransferMode.Economy && r.AllowPaid4 && poor6.Count >= 3 &&
                    poor6[poor6.Count - 1] && poor6[poor6.Count - 2] && attempts < 2 &&
                    received4 + workload.Size <= r.Budget4 && workload.Size * Price4 / 1000000000m <= r.MaximumFallbackCost;
                try
                {
                    var timer = Stopwatch.StartNew();
                    var result = Engine.Run(r);
                    double ms = timer.Elapsed.TotalMilliseconds;
                    origin.Check(previous + 1);
                    lock (hit)
                    {
                        bool v4 = hit.Used == Family.IPv4;
                        Require(hit.Count == 1 && result.Used == hit.Used && result.Reused != hit.Fresh &&
                            result.Bytes == hit.Sent && result.Status == hit.Status, "tariff transport mismatch");
                        Require(fast || eligible == v4, "paid fallback eligibility mismatch");
                        Require(result.Success == (hit.Fault == "none") && File.Exists(r.Output) == result.Success,
                            "tariff task outcome mismatch");
                        if (result.Success) { VerifyFile(r.Output, workload.Size); done++; times.Add(ms); }
                        if (v4) { received4 += hit.Sent; attempts++; }
                        else
                        {
                            received6 += hit.Sent;
                            attempts = 0;
                            poor6.Add(!result.Success || 1000.0 * hit.Sent < result.ElapsedMs * r.MinimumBytesPerSecond);
                        }
                        if (!hit.Fresh) reused++;
                        elapsed += ms;
                        Require(Engine.Reserved4 == (fast ? 0 : received4) && Engine.Reserved4 <= r.Budget4,
                            "tariff reservation mismatch");
                        csv.WriteLine(String.Format(Invariant, "{0},{1},{2},{3},{4},{5},{6},{7},{8},{9},{10},{11},{12:F4},{13},{14},{15},{16}",
                            seed, task, Name, workload.Delay6, workload.Fault6, hit.Id, hit.Fresh ? 1 : 0, v4 ? 4 : 6,
                            hit.Status, result.Success ? 1 : 0, v4 ? hit.Sent : 0, v4 ? 0 : hit.Sent, ms,
                            r.Budget4, r.MaximumFallbackCost, Engine.Reserved4, result.Estimate(r)));
                    }
                }
                finally { File.Delete(r.Output); }
            }

            internal void Report(int seed, TextWriter log)
            {
                times.Sort();
                log.WriteLine(String.Format(Invariant, "{0} {1,-12} {2}/12 {3:F2} {4:F2} {5:F2} {6} {7} {8:F7} {9}",
                    seed, Name, done, elapsed, times[(done - 1) / 2], times[(int)Math.Ceiling(done * .95) - 1],
                    received4, received6, (Price4 * received4 + Price6 * received6) / 1000000000m, reused));
            }
        }

        internal static void Tariffs(TextWriter log)
        {
            string root = Path.Combine(Path.GetDirectoryName(Launcher.ExePath), "checks");
            string directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string digest;
            using (var hash = SHA256.Create())
                digest = BitConverter.ToString(hash.ComputeHash(Payload, 0, TariffBytes)).Replace("-", "");
            int count = 0;
            try
            {
                using (var origin = new Origin())
                using (var csv = new StreamWriter(Path.Combine(root, "tariffs.csv")))
                {
                    csv.WriteLine("seed,task,plan,delay6_ms,fault6,connection,new_conn,family,status,ok,rx4,rx6,ms,budget_bytes,cap_yuan,reserved4,estimate_yuan");
                    log.WriteLine("IPv4 3.0 and IPv6 0.2 CNY/decimal GB. 512 KiB each. 20 MB/s floor unless failures-only.");
                    log.WriteLine("seed plan completed total_ms p50_ms p95_ms rx4 rx6 CNY reuses");
                    foreach (int seed in new[] { 7711, 8221, 9121 })
                    {
                        var accounts = Plans.Select(name => new Account(name)).ToArray();
                        var rng = new Random(seed);
                        var order = new Random(seed + 1);
                        try
                        {
                            for (int i = 1; i <= TariffTasks; i++)
                            {
                                var workload = new Work { Task = i, Service = "tariff", Size = TariffBytes, Delay6 = rng.Next(45, 70) };
                                if (i > 3 && rng.Next(3) == 0) workload.Fault6 = rng.Next(2) == 0 ? "503" : "cut";
                                foreach (var account in accounts.OrderBy(a => order.Next()))
                                    account.Download(seed, i, origin, count++, workload, directory, digest, csv);
                            }
                            foreach (var account in accounts) account.Report(seed, log);
                        }
                        finally { foreach (var account in accounts) account.Dispose(); }
                    }
                    origin.Check(count);
                    log.WriteLine("PASS {0} GETs, wire family, length, hash, reservation and reuse checked", count);
                }
            }
            finally { Directory.Delete(directory); }
        }
    }
}
