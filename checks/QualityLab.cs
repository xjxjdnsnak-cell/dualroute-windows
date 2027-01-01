using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace DualRoute
{
    // Isolated plain HTTP. Real native WinHTTP and system curl select localhost addresses.
    // All impairments occur after the TCP handshake at the synthetic origin.
    internal static class QualityLab
    {
        private static readonly byte[] Payload = Enumerable.Range(0, 768 * 1024).Select(i => (byte)(i % 251)).ToArray();
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly string[] Clients = { "WinHTTP", "curl-raw", "curl", "serial", "v1.4", "performance" };

        private static void Require(bool value, string message)
        {
            if (!value) throw new InvalidOperationException("Quality lab: " + message);
        }

        private static void Report(TextWriter log, string line)
        {
            Console.WriteLine(line);
            log.WriteLine(line);
        }

        private sealed class Job
        {
            internal string Path;
            internal int Size, Delay, Requests;
            internal Family Impaired, Used;
            internal string Fault;
            internal long Bytes;
            internal int Status;
        }

        private sealed class Origin : IDisposable
        {
            private readonly List<TcpListener> listeners = new List<TcpListener>();
            private readonly List<Thread> workers = new List<Thread>();
            private volatile bool stopping;
            private volatile Job current;
            private volatile Exception error;
            public readonly string Prefix = "/" + Guid.NewGuid().ToString("N") + "/";
            public int Port { get; private set; }

            public Origin()
            {
                try
                {
                    foreach (var ip in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
                    {
                        var listener = new TcpListener(ip, Port) { ExclusiveAddressUse = true };
                        listeners.Add(listener);
                        if (ip.Equals(IPAddress.IPv6Loopback)) listener.Server.DualMode = false;
                        listener.Start();
                        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                        var worker = new Thread(() => Serve(listener, ip.Equals(IPAddress.Loopback) ? Family.IPv4 : Family.IPv6))
                            { IsBackground = true };
                        workers.Add(worker);
                        worker.Start();
                    }
                }
                catch { Dispose(); throw; }
            }

            public void Arm(Job job)
            {
                if (error != null) throw new InvalidOperationException("Fixture failed", error);
                current = job;
            }

            private void Serve(TcpListener listener, Family family)
            {
                try
                {
                    while (!stopping)
                    using (var client = listener.AcceptTcpClient())
                    {
                        client.ReceiveTimeout = client.SendTimeout = 3000;
                        client.NoDelay = true;
                        var job = current;
                        if (job == null) continue;
                        var stream = client.GetStream();
                        try
                        {
                            // Losing address attempts may close without issuing an HTTP request.
                            var header = new byte[4096];
                            int size = 0, received;
                            while (size < header.Length && (received = stream.Read(header, size, header.Length - size)) > 0)
                            {
                                size += received;
                                var request = Encoding.ASCII.GetString(header, 0, size);
                                if (!request.Contains("\r\n\r\n")) continue;
                                if (request.StartsWith("GET " + job.Path + " HTTP/1.", StringComparison.Ordinal))
                                    Respond(stream, job, family);
                                break;
                            }
                        }
                        catch (IOException) { /* Closed race loser or failed transfer. */ }
                    }
                }
                catch (Exception ex) { if (!stopping) error = ex; }
            }

            private static void Respond(NetworkStream stream, Job job, Family family)
            {
                Interlocked.Increment(ref job.Requests);
                job.Used = family;
                bool impaired = family == job.Impaired;
                bool unavailable = impaired && job.Fault == "unavailable";
                job.Status = unavailable ? 503 : 200;
                int size = unavailable ? 0 : job.Size;
                // In the slow-body trials the fast transfer has the *later* first byte.
                if (!impaired && job.Fault == "slow") Thread.Sleep(12);
                var header = Encoding.ASCII.GetBytes("HTTP/1.1 " + (unavailable ? "503 Unavailable" : "200 OK")
                    + "\r\nConnection: close\r\nCache-Control: no-store\r\nContent-Length: " + size + "\r\n\r\n");
                stream.Write(header, 0, header.Length);
                if (size == 0) return;
                if (impaired && job.Fault == "cut") size /= 4;
                job.Bytes = size;
                for (int part = 0; part < 4; part++)
                {
                    if (part != 0 && impaired && job.Fault == "slow") Thread.Sleep(job.Delay / 3);
                    if (part == 2 && impaired && job.Fault == "stall") Thread.Sleep(job.Delay);
                    stream.Write(Payload, part * size / 4, size / 4);
                }
            }

            public void Dispose()
            {
                stopping = true;
                foreach (var listener in listeners) listener.Stop();
                foreach (var worker in workers) if (worker.IsAlive) worker.Join(3500);
            }
        }

        // Direct WinHTTP, no proxy, fresh session and socket per job, native localhost ordering.
        private static class NativeHttp
        {
            [DllImport("winhttp.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
            private static extern IntPtr WinHttpOpen(string agent, int access, string proxy, string bypass, int flags);
            [DllImport("winhttp.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
            private static extern IntPtr WinHttpConnect(IntPtr session, string server, ushort port, int reserved);
            [DllImport("winhttp.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
            private static extern IntPtr WinHttpOpenRequest(IntPtr connection, string verb, string path,
                string version, string referer, IntPtr accept, int flags);
            [DllImport("winhttp.dll", SetLastError = true)]
            private static extern bool WinHttpSetTimeouts(IntPtr session, int resolve, int connect, int send, int receive);
            [DllImport("winhttp.dll", SetLastError = true)]
            private static extern bool WinHttpSendRequest(IntPtr request, IntPtr headers, int length, IntPtr body,
                int size, int total, UIntPtr context);
            [DllImport("winhttp.dll", SetLastError = true)]
            private static extern bool WinHttpReceiveResponse(IntPtr request, IntPtr reserved);
            [DllImport("winhttp.dll", SetLastError = true)]
            private static extern bool WinHttpQueryHeaders(IntPtr request, uint info, IntPtr name, out uint status,
                ref uint length, IntPtr index);
            [DllImport("winhttp.dll", SetLastError = true)]
            private static extern bool WinHttpReadData(IntPtr request, [Out] byte[] bytes, int size, out int received);
            [DllImport("winhttp.dll")]
            private static extern bool WinHttpCloseHandle(IntPtr handle);

            public static bool Download(Uri target, string output, int expected, out double headersMs)
            {
                headersMs = 0;
                var started = Stopwatch.StartNew();
                IntPtr session = WinHttpOpen("DualRouteFixture", 1, null, null, 0);
                IntPtr connection = IntPtr.Zero, request = IntPtr.Zero;
                try
                {
                    if (session == IntPtr.Zero || !WinHttpSetTimeouts(session, 3000, 3000, 3000, 3000))
                        throw new Win32Exception();
                    connection = WinHttpConnect(session, "localhost", (ushort)target.Port, 0);
                    if (connection == IntPtr.Zero) throw new Win32Exception();
                    request = WinHttpOpenRequest(connection, "GET", target.AbsolutePath, null, null, IntPtr.Zero, 0);
                    if (request == IntPtr.Zero) throw new Win32Exception();
                    if (!WinHttpSendRequest(request, IntPtr.Zero, 0, IntPtr.Zero, 0, 0, UIntPtr.Zero) ||
                        !WinHttpReceiveResponse(request, IntPtr.Zero)) return false;
                    headersMs = started.Elapsed.TotalMilliseconds;
                    uint length = 4, status;
                    if (!WinHttpQueryHeaders(request, 0x20000013, IntPtr.Zero, out status, ref length, IntPtr.Zero))
                        throw new Win32Exception();
                    if (status != 200) return false;
                    using (var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write))
                    {
                        byte[] buffer = new byte[65536];
                        while (file.Length <= expected)
                        {
                            int n;
                            if (!WinHttpReadData(request, buffer, buffer.Length, out n)) return false;
                            if (n == 0) return file.Length == expected;
                            file.Write(buffer, 0, n);
                        }
                        return false;
                    }
                }
                finally
                {
                    if (request != IntPtr.Zero) WinHttpCloseHandle(request);
                    if (connection != IntPtr.Zero) WinHttpCloseHandle(connection);
                    if (session != IntPtr.Zero) WinHttpCloseHandle(session);
                }
            }
        }

        // An independent already-established stream stays open throughout the matrix.
        private sealed class Sentinel : IDisposable
        {
            private readonly TcpClient client, server;

            public Sentinel(IPAddress address)
            {
                var listener = new TcpListener(address, 0);
                try
                {
                    listener.Start();
                    client = new TcpClient(address.AddressFamily) { NoDelay = true };
                    client.Connect((IPEndPoint)listener.LocalEndpoint);
                    server = listener.AcceptTcpClient();
                    client.SendTimeout = server.ReceiveTimeout = 2000;
                }
                finally { listener.Stop(); }
            }

            public void Verify()
            {
                client.GetStream().WriteByte(42);
                Require(server.GetStream().ReadByte() == 42, "existing loopback stream interrupted");
            }

            public void Dispose() { client.Close(); server.Close(); }
        }

        private sealed class TaskResult
        {
            public bool Success = true;
            public long V4, V6, Useful, ChildPeak;
            public int Requests;
            public double Ms, Cpu, First;
        }

        private sealed class Client
        {
            public readonly string Name;
            private readonly TransferEngine engine = new TransferEngine(TransferVariant.Legacy, false);
            private readonly ProbeHistory legacy = new ProbeHistory();

            public Client(string name)
            {
                Name = name;
                legacy.Reset(new ObservationContext(1, false));
                legacy.Record(new ProbeSnapshot(new int?[] { 40, 45 }, new int?[] { 10, 12 }));
            }

            // Independent CLI baseline. Avoid the downloader's resolve, policy, file
            // monitoring, rename and history overhead. Only a fresh local GET is sent.
            private static bool RawCurl(Uri url, string file, TaskResult task, out double first)
            {
                var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "curl.exe"))
                {
                    WorkingDirectory = Path.GetDirectoryName(file),
                    Arguments = "-q --silent --noproxy * --output " + Path.GetFileName(file) +
                        " --write-out \"%{time_starttransfer}|%{response_code}\" " + url.AbsoluteUri,
                    CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true
                };
                using (var child = Process.Start(start))
                {
                    do
                    {
                        try { child.Refresh(); task.ChildPeak = Math.Max(task.ChildPeak, child.PeakWorkingSet64); }
                        catch (InvalidOperationException) { }
                    } while (!child.WaitForExit(50));
                    task.Cpu += child.TotalProcessorTime.TotalMilliseconds;
                    string[] info = child.StandardOutput.ReadToEnd().Trim().Split('|');
                    Require(info.Length == 2, "system curl returned no metrics");
                    first = Double.Parse(info[0], Invariant) * 1000;
                    return child.ExitCode == 0 && info[1] == "200";
                }
            }

            public TaskResult Measure(Origin origin, string scenario, string environment, int round, string directory)
            {
                var trial = new TaskResult();
                bool mixed = scenario == "mixed" || scenario == "two-routes";
                for (int i = 0; i < (mixed ? 2 : 1); i++)
                {
                    // Both documents are independent and read-only. The composite task needs both.
                    var service = mixed ? (i == 0 ? "config" : "assets") : "object";
                    var job = MakeJob(scenario, round, i);
                    job.Path = origin.Prefix + service;
                    origin.Arm(job);
                    var url = new Uri("http://localhost:" + origin.Port + job.Path);
                    var file = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".dat");
                    try
                    {
                        bool success;
                        double first;
                        var clock = Stopwatch.StartNew();
                        if (Name == "WinHTTP") success = NativeHttp.Download(url, file, job.Size, out first);
                        else if (Name == "curl-raw") success = RawCurl(url, file, trial, out first);
                        else
                        {
                            var mode = TransferMode.SystemDefault;
                            if (Name == "v1.4") Require(legacy.Restriction(Mode.Automatic) == Family.Any, "v1.4 auto changed");
                            if (Name == "serial") mode = TransferMode.Serial;
                            if (Name == "performance") mode = TransferMode.Performance;
                            if (Name == "economy" || Name == "budget") mode = TransferMode.Economy;
                            if (Name == "strict") mode = TransferMode.Strict6;
                            var result = engine.Run(new TransferRequest
                            {
                                Target = url, ExpectedBytes = job.Size, Output = file, Mode = mode, Lab = true,
                                EnvironmentId = environment, Service = service, Explore = round >= 0 && round < 7,
                                AllowPaid4 = Name == "budget" || Name == "performance", Budget4 = Budget,
                                MinimumBytesPerSecond = 1024 * 1024, UnitPrice4 = 1m, UnitPrice6 = 0m
                            });
                            success = result.Success;
                            first = result.FirstByteMs;
                            trial.ChildPeak = Math.Max(trial.ChildPeak, result.PeakBytes);
                            trial.Cpu += result.CpuMs;
                            Require(job.Requests == 1, Name + " " + scenario + " request count " + job.Requests + " " + result.Reason);
                            Require(result.Used == job.Used, Name + " family does not match origin");
                            if (Name == "strict" || Name == "economy")
                                Require(job.Used == Family.IPv6, "unapproved IPv4 access");
                        }
                        trial.Ms += clock.Elapsed.TotalMilliseconds;
                        trial.First += first;
                        trial.Requests += job.Requests;
                        Require(job.Requests == 1, "unexpected duplicate or missing request");
                        Require(success == (job.Status == 200 && job.Bytes == job.Size), Name + " failed to detect fixture outcome");
                        if (success)
                        {
                            var bytes = File.ReadAllBytes(file);
                            Require(bytes.Length == job.Size, "download length");
                            for (int k = 0; k < bytes.Length; k++)
                                if (bytes[k] != Payload[k]) throw new InvalidDataException("Synthetic body mismatch");
                            trial.Useful += bytes.Length;
                        }
                        if (job.Used == Family.IPv4) trial.V4 += job.Bytes;
                        else trial.V6 += job.Bytes;
                        trial.Success &= success;
                    }
                    finally { File.Delete(file); }
                }
                return trial;
            }
        }

        private const long Budget = 1536 * 1024;

        internal static void PairSchedule(int round, int index, out int bytes, out int delay4, out int delay6)
        {
            var job = MakeJob("two-routes", round, index);
            bytes = job.Size;
            int paced = 3 * (job.Delay / 3);
            delay4 = job.Impaired == Family.IPv4 ? paced : 12;
            delay6 = job.Impaired == Family.IPv6 ? paced : 12;
        }

        private static Job MakeJob(string scenario, int round, int index)
        {
            // Held-out requests have larger bodies and a different pacing schedule.
            int size = round < 7 ? 384 + 64 * (Math.Abs(round) % 3) : 576 + 64 * (round % 4);
            int delay = round < 7 ? 115 + 14 * (Math.Abs(round) % 3) : 146 + 16 * (round % 4);
            var job = new Job { Size = size * 1024, Delay = delay };
            switch (scenario)
            {
                case "slow6": job.Fault = "slow"; job.Impaired = Family.IPv6; break;
                case "switch-slow4": job.Fault = "slow"; job.Impaired = Family.IPv4; break;
                case "stall4": job.Fault = "stall"; job.Impaired = Family.IPv4; break;
                case "cut6": job.Fault = "cut"; job.Impaired = Family.IPv6; break;
                case "mixed":
                case "two-routes":
                    job.Fault = scenario == "mixed" ? "unavailable" : "slow";
                    job.Impaired = index == 0 ? Family.IPv6 : Family.IPv4;
                    break;
                case "campus": job.Fault = "slow"; job.Impaired = Family.IPv6; job.Delay = 30; break;
                case "healthy": break;
                default: throw new ArgumentException(scenario);
            }
            return job;
        }

        private static double Percentile(IEnumerable<double> times, double quantile)
        {
            var sorted = times.OrderBy(time => time).ToArray();
            return sorted.Length == 0 ? Double.NaN : sorted[(int)Math.Ceiling(sorted.Length * quantile) - 1];
        }

        private static void Summarize(TextWriter log, string scenario, string name, List<TaskResult> rows)
        {
            // Negative rounds -3,-2,-1 are independent cold starts. Retain the last
            // engine, then give each arm seven training tasks and ten held-out tasks.
            var phases = new[] { rows.Take(3), rows.Skip(3).Take(7), rows.Skip(10), rows.AsEnumerable() };
            var titles = new[] { "cold", "train", "holdout", "all" };
            for (int i = 0; i < phases.Length; i++)
            {
                var tasks = phases[i].ToArray();
                var ok = tasks.Where(task => task.Success).ToArray();
                var times = ok.Select(task => task.Ms);
                string line = String.Format(Invariant, "{0,-12} {1,-12} {2,-7} {3,2}/{4,-2} {5,7:F1} {6,7:F1} {7,7:F1} {8,7:F2} {9,6} {10,6} {11,7:F2} {12,7:F2}",
                    scenario, name, titles[i], ok.Length, tasks.Length, Percentile(times, .5), Percentile(times, .95),
                    Percentile(ok.Select(task => task.First), .5), ok.Sum(task => task.Useful) / (1000 * tasks.Sum(task => task.Ms)),
                    tasks.Sum(t => t.V4) / 1024, tasks.Sum(t => t.V6) / 1024, tasks.Average(t => t.Cpu), tasks.Max(t => t.ChildPeak) / 1048576.0);
                if (i == 2) Report(log, line);
                else log.WriteLine(line);
            }
            if (name == "budget") Require(rows.Skip(2).Sum(x => x.V4) <= Budget, "budget exceeded");
            if (name == "budget" && scenario == "cut6")
                Require(rows.Take(5).All(x => x.V4 == 0) && rows.Skip(5).Any(x => x.V4 > 0), "fallback gate");
            if (scenario == "healthy") Require(rows.All(x => x.Success), "healthy task regression");
            // Time until the first later success, excluding unrelated clients. Not a retry.
            var contiguous = rows.Skip(2).ToArray();
            int failure = Array.FindIndex(contiguous, task => !task.Success);
            int next = failure < 0 ? -1 : Array.FindIndex(contiguous, failure + 1, task => task.Success);
            string recovery = failure < 0 ? "none" : next < 0 ? "unrecovered" : String.Format(Invariant, "{0} tasks / {1:F1} active ms",
                next - failure, contiguous.Skip(failure + 1).Take(next - failure).Sum(task => task.Ms));
            log.WriteLine("NEXT-SUCCESS " + scenario + " " + name + " " + recovery);
        }

        public static void Run(TextWriter log)
        {
            var addresses = Dns.GetHostAddresses("localhost");
            Require(addresses.All(ip => ip.Equals(IPAddress.Loopback) || ip.Equals(IPAddress.IPv6Loopback)) &&
                addresses.Distinct().Count() == 2, "localhost must resolve exclusively to both loopbacks");
            string directory = Path.Combine(Path.GetDirectoryName(Launcher.ExePath), "checks", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            int completed = 0;
            try
            {
                using (var origin = new Origin())
                using (var four = new Sentinel(IPAddress.Loopback))
                using (var six = new Sentinel(IPAddress.IPv6Loopback))
                using (var current = Process.GetCurrentProcess())
                {
                    Report(log, "localhost HTTP/1.1, 3 cold + 7 training + 10 held-out, rotating client order. Raw rows in log.");
                    Report(log, "curl-raw = independent system CLI; curl = same CLI via engine with default address choice.");
                    Report(log, "success-only ms; dual-service TTFB sums two GETs; WinHTTP headers vs curl time_starttransfer; effective MB/s includes failed time.");
                    Report(log, "scenario     client       phase   ok/n   P50ms   P95ms  first50    MB/s  v4KiB  v6KiB  CPUms childPeakMiB");
                    var clients = new Dictionary<string, Client>();
                    foreach (string scenario in new[] { "healthy", "slow6", "switch-slow4", "stall4", "cut6", "mixed", "two-routes", "campus" })
                    {
                        bool switching = scenario == "switch-slow4";
                        string environment = switching ? "B" : "A";
                        string[] names = scenario == "cut6" || scenario == "campus" ?
                            Clients.Concat(new[] { "economy", "budget", "strict" }).ToArray() : Clients;
                        var rows = names.ToDictionary(name => name, name => new List<TaskResult>());
                        for (int round = -3; round < 17; round++)
                        for (int slot = 0; slot < names.Length; slot++)
                        {
                            string name = names[(round + 3 + slot) % names.Length];
                            // First post-switch call reuses the warm client from slow6, but on B.
                            if (round < 0 && !(switching && round == -3)) clients[name] = new Client(name);
                            var before = current.TotalProcessorTime;
                            var task = clients[name].Measure(origin, scenario, environment, round, directory);
                            task.Cpu += (current.TotalProcessorTime - before).TotalMilliseconds;
                            rows[name].Add(task);
                            four.Verify();
                            six.Verify();
                            completed++;
                            log.WriteLine(String.Format(Invariant, "RAW {0} {1} round={2} ok={3} ms={4:F2} first={5:F3} v4={6} v6={7} cpu={8:F2} childpeak={9} gets={10}",
                                scenario, name, round, task.Success ? 1 : 0, task.Ms, task.First, task.V4, task.V6, task.Cpu, task.ChildPeak, task.Requests));
                        }
                        foreach (string name in names) Summarize(log, scenario, name, rows[name]);
                    }
                    current.Refresh();
                    Report(log, "PASS " + completed + " tasks, two sentinel sockets, interruptions=0; host + fixture peak MiB " +
                        (current.PeakWorkingSet64 / 1048576.0).ToString("F1", Invariant));
                }
            }
            finally { if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory); }
        }
    }
}
