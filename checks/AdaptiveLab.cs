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
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace DualRoute
{
    // Isolated sequential GETs, with fresh and persistent HTTP/1.1 arms interleaved.
    // Only the fixture knows the potential delay and failure outcome of BOTH routes.
    internal static partial class AdaptiveLab
    {
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly string[] Scenarios = { "healthy", "pair", "reverse", "drift", "intermittent", "network", "noexplore", "sizes" };
        private static readonly string[] Extra = { "small", "fast4", "fast6", "subtle", "silent" };
        private const string Stages = ",context_ms,prepare_ms,transfer_ms,finish_ms,read_ms,quick_context,sha256";
        private static readonly Dictionary<int, string> Digests = new Dictionary<int, string>();
        private static readonly byte[] Payload = Enumerable.Range(0, 5 * 1048576).Select(i => (byte)(i % 251)).ToArray();
        private static readonly byte[] VerifyBuffer = new byte[65536];
        private const string Header = "seed,split,scenario,reuse,arm,session,task,step,service,bytes,ok,status,family,ms,ttfb_ms,connect_ms,conn_id,new_conn,rx4,rx6,tx4,tx6,cpu_ms,peak_bytes,interruptions,explore,reason,env,delay4_ms,delay6_ms,fault4,fault6,change_at,order,allowed,reported_reuse";

        private static void Require(bool test, string message)
        {
            if (!test) throw new InvalidOperationException("Adaptive lab: " + message);
        }

        private sealed class Options
        {
            public int Seed, Count, Session, IdleMs;
            public bool ObserveHost, Immediate, LegacyPair, Hash, V4First;
            public string Csv, Arms, Reuse, Split;
            public string[] Cases;

            public Options(string[] args, string root)
            {
                bool quick = args.Contains("--quick");
                Seed = 71; Count = quick ? 4 : 20; Session = 1;
                Split = "dev"; Arms = "ABCDEFG"; Reuse = "both";
                Cases = quick ? new[] { "healthy", "pair" } : Scenarios;
                for (int i = 0; i < args.Length; i++)
                {
                    string key = args[i];
                    if (key == "--host-context") { ObserveHost = true; continue; }
                    if (key == "--v4-first") { V4First = true; continue; }
                    if (key == "--sha") { Hash = true; continue; }
                    if (key == "--legacy-pair") { LegacyPair = true; continue; }
                    if (key == "--immediate-check") { ObserveHost = Immediate = true; continue; }
                    if (key == "--adaptive-lab" || key == "--quick") continue;
                    if (++i == args.Length) throw new ArgumentException("Missing value for " + key);
                    string value = args[i];
                    switch (key)
                    {
                        case "--seed": Seed = Int32.Parse(value, Invariant); break;
                        case "--count": Count = Int32.Parse(value, Invariant); break;
                        case "--idle-ms": IdleMs = Int32.Parse(value, Invariant); break;
                        case "--session": Session = Int32.Parse(value, Invariant); break;
                        case "--csv": Csv = Path.GetFullPath(value); break;
                        case "--split": Split = value; break;
                        case "--scenario": Cases = value.Split(','); break;
                        case "--arm": Arms = value.Replace(",", ""); break;
                        case "--reuse": Reuse = value; break;
                        default: throw new ArgumentException("Unknown argument " + key);
                    }
                }
                if (LegacyPair)
                {
                    Require(Split == "dev", "the published 1.5 schedule is not an unseen trace");
                    Count = 18;
                    Cases = new[] { "pair" };
                }
                Require(Seed >= 0 && Count >= 1 && Count <= 1000 && Session >= 1, "seed/count/session");
                Require(IdleMs >= 0 && IdleMs <= 60000, "idle delay out of range");
                Require(Split == "dev" || Split == "holdout", "split must be dev or holdout");
                Require(Arms.Length != 0 && Arms.All(c => "ABCDEFGIJKNW".Contains(c)) && Arms.Distinct().Count() == Arms.Length, "unknown arms");
                if (Arms.Any(c => "IJKN".Contains(c))) ObserveHost = true;
                Require(Cases.All(c => Scenarios.Contains(c) || Extra.Contains(c)) && Cases.Distinct().Count() == Cases.Length, "unknown or repeated scenario");
                Require(Reuse == "0" || Reuse == "1" || Reuse == "both", "reuse must be 0, 1 or both");
                if (Csv == null) Csv = Path.Combine(root, "adaptive-" + Split + "-" + Seed + "-" + Session + ".csv");
                Require(Csv.Length > 3 && Csv[1] == ':' && Csv.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                    && !Csv.Substring(2).Contains(":") && new DriveInfo(Path.GetPathRoot(Csv)).DriveType == DriveType.Fixed,
                    "use a new local CSV on a fixed disk");
                for (var folder = Directory.GetParent(Csv); folder != null; folder = folder.Parent)
                    Require(folder.Exists && (folder.Attributes & FileAttributes.ReparsePoint) == 0, "choose an existing local CSV directory");
            }
        }

        // The RNG is independent of client order, success and selected family.
        private sealed class Work
        {
            public int Task, Step, Size, ChangeAt, Delay4, Delay6;
            public bool LegacyPacing;
            public string Service, EnvironmentId = "A", Fault4 = "none", Fault6 = "none";
        }

        private static IEnumerable<Work> Trace(Options options, string scenario)
        {
            int n = options.Count;
            int key = unchecked(options.Seed * 7907 + ScenarioIndex(scenario) * 2179);
            var random = new Random(options.Split == "dev" ? key : key ^ 0x4a9365);
            bool flip = random.Next(2) == 0;
            int change = 1 + Math.Max(1, (int)(n * (0.4 + 0.2 * random.NextDouble())));
            int gap = random.Next(56, 83);
            int failure = random.Next(2, 5), failures = 0;
            for (int task = 1; task <= n; task++)
            for (int step = 1; step <= (scenario == "pair" ? 2 : 1); step++)
            {
                var item = new Work
                {
                    Task = task, Step = step, Size = random.Next(5, 12) * 65536,
                    Service = scenario == "pair" ? (step == 1 ? "config" : "assets") : "object"
                };
                if (options.LegacyPair)
                {
                    item.LegacyPacing = true;
                    QualityLab.PairSchedule(task - 2, step - 1, out item.Size, out item.Delay4, out item.Delay6);
                    yield return item;
                    continue;
                }
                int slow = gap + random.Next(-12, 13), fast = 0;
                bool slow4 = flip;
                switch (scenario)
                {
                    case "healthy": slow = 0; break;
                    case "small": slow = 0; item.Size = random.Next(1, 5) * 16384; break;
                    case "fast4": slow4 = false; break;
                    case "fast6": slow4 = true; break;
                    case "subtle": slow4 = false; slow = random.Next(5, 16); break;
                    case "silent":
                        item.ChangeAt = change;
                        fast = 32;
                        slow4 = true;
                        if (task >= change) slow = 0;
                        break;
                    case "pair": slow4 ^= step == 2; break;
                    case "reverse":
                    case "network":
                        item.ChangeAt = change;
                        if (task >= change)
                        {
                            slow4 = !slow4;
                            if (scenario == "network") item.EnvironmentId = "B";
                        }
                        break;
                    case "drift":
                        item.ChangeAt = n / 2 + 1;
                        fast = (int)(slow * (task - 1.0) / Math.Max(n - 1, 1));
                        slow -= fast;
                        break;
                    case "intermittent":
                        slow = 0;
                        if (task == failure)
                        {
                            string fault = failures++ % 2 == 0 ? "503" : "cut";
                            if (slow4) item.Fault4 = fault; else item.Fault6 = fault;
                            failure += random.Next(2, 5);
                        }
                        break;
                    case "sizes":
                        bool large = task % 2 == 0;
                        item.Size = large ? random.Next(64, 77) * 65536 : random.Next(2, 7) * 16384;
                        slow4 ^= large;
                        break;
                    case "noexplore": break;
                    default: throw new ArgumentException(scenario);
                }
                item.Delay4 = slow4 ? slow : fast;
                item.Delay6 = slow4 ? fast : slow;
                yield return item;
            }
        }

        private sealed class Exchange
        {
            public Work Work;
            public string Path, Fault;
            public int Count, Id, Status, Sent;
            public bool Fresh, KeepAlive;
            public Family Used;
        }

        private sealed class Origin : IDisposable
        {
            private readonly List<TcpListener> listeners = new List<TcpListener>();
            private readonly List<Thread> workers = new List<Thread>();
            private readonly HashSet<TcpClient> live = new HashSet<TcpClient>();
            private volatile bool stopping;
            private volatile Exception error;
            private volatile Exchange current;
            private int nextId, gets;
            private readonly string prefix = "/" + Guid.NewGuid().ToString("N") + "/";
            public int Port { get; private set; }

            public Origin()
            {
                try
                {
                    foreach (var ip in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
                    {
                        var listener = new TcpListener(ip, Port) { ExclusiveAddressUse = true };
                        if (ip.Equals(IPAddress.IPv6Loopback)) listener.Server.DualMode = false;
                        listener.Start();
                        listeners.Add(listener);
                        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                        var worker = new Thread(() => Serve(listener, ip.Equals(IPAddress.Loopback) ? Family.IPv4 : Family.IPv6))
                            { IsBackground = true };
                        workers.Add(worker);
                        worker.Start();
                    }
                }
                catch { Dispose(); throw; }
            }

            public Uri Arm(Exchange exchange, int previous)
            {
                Check(previous);
                exchange.Path = prefix + exchange.Work.Service + "/" + previous;
                current = exchange;
                return new Uri("http://localhost:" + Port + exchange.Path);
            }

            public void Check(int expected)
            {
                if (error != null) throw new InvalidOperationException("Fixture failed", error);
                Require(Volatile.Read(ref gets) == expected, "duplicate or missing HTTP GET");
            }

            private void Serve(TcpListener listener, Family family)
            {
                try
                {
                    while (!stopping)
                    {
                        var client = listener.AcceptTcpClient();
                        lock (live) live.Add(client);
                        ReadRequests(client, family, Interlocked.Increment(ref nextId));
                    }
                }
                catch (Exception ex) { if (!stopping) error = ex; }
            }

            // Idle pooled sockets must not occupy worker threads. A competing
            // connection that closes without a GET is not counted as a request.
            private async void ReadRequests(TcpClient client, Family family, int id)
            {
                try
                {
                    client.SendTimeout = 3000;
                    client.NoDelay = true;
                    var stream = client.GetStream();
                    var header = new byte[8192];
                    bool fresh = true;
                    while (!stopping)
                    {
                        int size = 0;
                        string request;
                        do
                        {
                            int count = await stream.ReadAsync(header, size, header.Length - size).ConfigureAwait(false);
                            if (count == 0) return;
                            size += count;
                            request = Encoding.ASCII.GetString(header, 0, size);
                        } while (!request.EndsWith("\r\n\r\n", StringComparison.Ordinal));
                        var job = current;
                        if (job == null || !request.StartsWith("GET " + prefix, StringComparison.Ordinal)) return;
                        Interlocked.Increment(ref gets);
                        Require(request.StartsWith("GET " + job.Path + " HTTP/1.", StringComparison.Ordinal), "stale request");
                        lock (job)
                        {
                            Require(++job.Count == 1, "duplicate GET");
                            job.Id = id; job.Fresh = fresh; job.Used = family;
                            job.KeepAlive &= request.IndexOf("\r\nConnection: close", StringComparison.OrdinalIgnoreCase) < 0;
                            Respond(stream, job);
                        }
                        if (!job.KeepAlive) return;
                        fresh = false;
                    }
                }
                catch (IOException) { /* Failed body is checked by the client against the fixture. */ }
                catch (Exception ex) { if (!stopping) error = ex; }
                finally
                {
                    client.Close();
                    lock (live) live.Remove(client);
                }
            }

            private static void Respond(NetworkStream stream, Exchange job)
            {
                var item = job.Work;
                bool four = job.Used == Family.IPv4;
                int delay = four ? item.Delay4 : item.Delay6;
                job.Fault = four ? item.Fault4 : item.Fault6;
                job.Status = job.Fault == "503" ? 503 : 200;
                int length = job.Status == 503 ? 0 : item.Size;
                if (job.Fault == "cut") job.KeepAlive = false;
                string header = "HTTP/1.1 " + (length == 0 ? "503 Unavailable" : "200 OK")
                    + "\r\nConnection: " + (job.KeepAlive ? "keep-alive" : "close")
                    + "\r\nCache-Control: no-store\r\nContent-Length: " + length + "\r\n\r\n";
                var data = Encoding.ASCII.GetBytes(header);
                if (item.LegacyPacing)
                {
                    // Reproduce 1.5: the faster path has a later first byte.
                    if (delay == 12) Thread.Sleep(12);
                    stream.Write(data, 0, data.Length);
                    for (int part = 0; part < 4; ++part)
                    {
                        if (part > 0 && delay != 12) Thread.Sleep(delay / 3);
                        stream.Write(Payload, part * length / 4, length / 4);
                    }
                    job.Sent = length;
                    return;
                }
                stream.Write(data, 0, data.Length);
                if (length == 0) return;
                // Both routes deliver headers and the first block immediately.
                stream.Write(Payload, 0, length / 4);
                job.Sent = length / 4;
                if (job.Fault == "cut") return;
                if (delay != 0) Thread.Sleep(delay);
                stream.Write(Payload, job.Sent, length - job.Sent);
                job.Sent = length;
            }

            public void Dispose()
            {
                stopping = true;
                foreach (var listener in listeners) listener.Stop();
                foreach (var worker in workers) if (worker.IsAlive) worker.Join(3500);
                TcpClient[] clients;
                lock (live) clients = live.ToArray();
                foreach (var client in clients) client.Close();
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

        // Direct WinHTTP with native address ordering. A keepalive session is
        // shared only within its own arm. Never reuse a request handle.
        private sealed class NativeHttp : IDisposable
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
            private static extern bool WinHttpSetOption(IntPtr session, int option, ref int value, int length);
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

            private IntPtr session, connection;
            private readonly byte[] buffer = new byte[65536];

            public void Download(Uri target, string output, TransferResult result, bool prepared)
            {
                var started = Stopwatch.StartNew();
                IntPtr request = IntPtr.Zero;
                try
                {
                    if (session == IntPtr.Zero)
                    {
                        session = WinHttpOpen("DualRouteFixture", 1, null, null, 0);
                        // WinHTTP can otherwise reuse the warm arm's socket in the fresh arm.
                        int disableGlobalPool = 1;
                        if (session == IntPtr.Zero || !WinHttpSetOption(session, 195, ref disableGlobalPool, 4) ||
                            !WinHttpSetTimeouts(session, 3000, 3000, 3000, 3000))
                            throw new Win32Exception();
                        connection = WinHttpConnect(session, "localhost", (ushort)target.Port, 0);
                        if (connection == IntPtr.Zero) throw new Win32Exception();
                    }
                    request = WinHttpOpenRequest(connection, "GET", target.AbsolutePath, null, null, IntPtr.Zero, 0);
                    if (request == IntPtr.Zero ||
                        !WinHttpSendRequest(request, IntPtr.Zero, 0, IntPtr.Zero, 0, 0, UIntPtr.Zero) ||
                        !WinHttpReceiveResponse(request, IntPtr.Zero)) throw new Win32Exception();
                    result.FirstByteMs = started.Elapsed.TotalMilliseconds;
                    uint length = 4, status;
                    if (!WinHttpQueryHeaders(request, 0x20000013, IntPtr.Zero, out status, ref length, IntPtr.Zero))
                        throw new Win32Exception();
                    result.Status = (int)status;
                    using (var file = new FileStream(output, prepared ? FileMode.Truncate : FileMode.CreateNew, FileAccess.Write))
                    {
                        int n;
                        while (WinHttpReadData(request, buffer, buffer.Length, out n))
                        {
                            if (n == 0) { result.Success = status == 200; return; }
                            file.Write(buffer, 0, n);
                            result.Bytes += n;
                        }
                    }
                }
                finally { if (request != IntPtr.Zero) WinHttpCloseHandle(request); }
            }

            public void Dispose()
            {
                if (connection != IntPtr.Zero) WinHttpCloseHandle(connection);
                if (session != IntPtr.Zero) WinHttpCloseHandle(session);
                session = connection = IntPtr.Zero;
            }
        }

        // Only synthetic, alphanumeric local filenames and loopback URLs.
        private static void RawCurl(Uri url, string file, TransferResult result)
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "curl.exe"))
            {
                WorkingDirectory = Path.GetDirectoryName(file),
                Arguments = "-q --silent --noproxy * --max-time 6 --output " + Path.GetFileName(file) +
                    " --write-out \"%{time_namelookup}|%{time_connect}|%{time_starttransfer}|%{response_code}\" " + url.AbsoluteUri,
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true
            };
            start.EnvironmentVariables.Remove("SSLKEYLOGFILE");
            using (var child = Process.Start(start))
            {
                do
                {
                    try { child.Refresh(); result.PeakBytes = Math.Max(result.PeakBytes, child.PeakWorkingSet64); }
                    catch (InvalidOperationException) { }
                } while (!child.WaitForExit(50));
                result.CpuMs = child.TotalProcessorTime.TotalMilliseconds;
                string[] info = child.StandardOutput.ReadToEnd().Trim().Split('|');
                Require(info.Length == 4, "system curl returned no metrics");
                result.ConnectMs = Math.Max(0, Double.Parse(info[1], Invariant) - Double.Parse(info[0], Invariant)) * 1000;
                result.FirstByteMs = Double.Parse(info[2], Invariant) * 1000;
                result.Status = Int32.Parse(info[3], Invariant);
                result.Bytes = File.Exists(file) ? new FileInfo(file).Length : 0;
                result.Success = child.ExitCode == 0 && result.Status == 200;
            }
        }

        private static int ScenarioIndex(string scenario)
        {
            int i = Array.IndexOf(Scenarios, scenario);
            return i >= 0 ? i : Scenarios.Length + Array.IndexOf(Extra, scenario);
        }

        private static string Digest(int size)
        {
            string value;
            if (!Digests.TryGetValue(size, out value))
                using (var hash = SHA256.Create())
                    Digests[size] = value = BitConverter.ToString(hash.ComputeHash(Payload, 0, size)).Replace("-", "");
            return value;
        }

        private sealed class Client : IDisposable
        {
            public readonly char Name;
            public readonly bool Reuse;
            private NativeHttp native;
            private TransferEngine engine;
            public bool Engine { get { return Name != 'A' && Name != 'B' && Name != 'W'; } }
            private static readonly Dictionary<char, TransferVariant> Variants = new Dictionary<char, TransferVariant>
            {
                {'C', TransferVariant.Legacy}, {'D', TransferVariant.Default}, {'E', TransferVariant.Classic},
                {'F', TransferVariant.Fixed}, {'G', TransferVariant.Adaptive}, {'I', TransferVariant.Default},
                {'J', TransferVariant.Adaptive}, {'K', TransferVariant.Fixed}, {'N', TransferVariant.Selective}
            };

            private readonly Options options;
            public Client(char name, bool reuse, Options options) { Name = name; Reuse = reuse; this.options = options; }

            public TransferResult Fetch(TransferRequest request)
            {
                if (Engine)
                {
                    if (engine == null) engine = new TransferEngine(Variants[Name], Reuse, options.ObserveHost,
                        options.Immediate, "IJKN".Contains(Name), options.V4First);
                    return engine.Run(request);
                }
                var result = new TransferResult();
                bool protectedFile = Name == 'W';
                string file = protectedFile ? Path.ChangeExtension(request.Output, ".part") : request.Output;
                var watch = Stopwatch.StartNew();
                try
                {
                    if (protectedFile)
                    {
                        TransferEngine.Validate(request);
                        using (File.Open(file, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                        TransferEngine.MarkInternet(file);
                    }
                    result.PrepareMs = watch.Elapsed.TotalMilliseconds;
                    if (Name == 'B') RawCurl(request.Target, file, result);
                    else
                    {
                        if (native == null) native = new NativeHttp();
                        native.Download(request.Target, file, result, protectedFile);
                        if (!Reuse) native.Dispose();
                    }
                    result.TransferMs = watch.Elapsed.TotalMilliseconds - result.PrepareMs;
                    result.Success &= result.Bytes == request.ExpectedBytes;
                    if (result.Success && request.Sha256.Length != 0)
                        using (var hash = SHA256.Create())
                        using (var input = File.OpenRead(file))
                            result.Success = BitConverter.ToString(hash.ComputeHash(input)).Replace("-", "") == request.Sha256;
                    if (protectedFile && result.Success)
                    {
                        if (!TransferEngine.HasInternetMark(file)) TransferEngine.MarkInternet(file);
                        File.Move(file, request.Output);
                    }
                    result.FinishMs = watch.Elapsed.TotalMilliseconds - result.PrepareMs - result.TransferMs;
                    return result;
                }
                finally { if (protectedFile && File.Exists(file)) File.Delete(file); }
            }

            public void Dispose()
            {
                if (native != null) native.Dispose();
                if (engine != null) engine.Dispose();
            }
        }

        // Compare every byte outside every client timer. Engine arms must
        // discard rejected bodies, including partial 200 responses.
        private static void VerifyFile(string file, long size)
        {
            using (var stream = File.OpenRead(file))
            {
                Require(stream.Length == size, "file length mismatch");
                int n, offset = 0;
                while ((n = stream.Read(VerifyBuffer, 0, VerifyBuffer.Length)) > 0)
                    for (int i = 0; i < n; i++)
                        if (VerifyBuffer[i] != Payload[offset++]) throw new InvalidDataException("Synthetic body mismatch");
            }
        }

        private static string Metric(double value)
        {
            return value < 0 ? "" : value.ToString("F4", Invariant);
        }

        private static string Measure(Options options, string scenario, Work work, Client client, int order,
            Origin origin, int completed, string directory, Process host)
        {
            var exchange = new Exchange { Work = work, KeepAlive = client.Reuse };
            var request = new TransferRequest
            {
                Target = origin.Arm(exchange, completed), Mode = TransferMode.Performance, AllowPaid4 = true,
                Lab = true, EnvironmentId = work.EnvironmentId, Service = work.Service, ExpectedBytes = work.Size,
                Sha256 = options.Hash ? Digest(work.Size) : "",
                Explore = scenario != "noexplore" && "CEFGJKN".Contains(client.Name) &&
                    (!options.LegacyPair || work.Task >= 2 && work.Task <= 8),
                Output = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".dat")
            };
            try
            {
                var before = host.TotalProcessorTime;
                var clock = Stopwatch.StartNew();
                var result = client.Fetch(request);
                double ms = clock.Elapsed.TotalMilliseconds;
                double cpu = (host.TotalProcessorTime - before).TotalMilliseconds + result.CpuMs;
                origin.Check(completed + 1);
                lock (exchange)
                {
                    bool engine = client.Engine;
                    Require(exchange.Count == 1 && result.Status == exchange.Status, "request or HTTP status mismatch");
                    Require(exchange.Fresh || client.Reuse, "unexpected reuse in fresh arm");
                    Require(!engine || exchange.Fresh != result.Reused, "reported reuse differs from origin");
                    Require(!engine || result.Used == exchange.Used, "reported family differs from origin");
                    Require(!result.Explored || request.Explore, "unauthorized exploration");
                    Require(result.Bytes == exchange.Sent, "client bytes differ from origin");
                    Require(result.Success == (exchange.Fault == "none"), "unexpected task outcome");
                    bool guarded = engine || client.Name == 'W';
                    if (result.Success || !guarded && result.Bytes != 0) VerifyFile(request.Output, result.Bytes);
                    if (guarded && !result.Success) Require(!File.Exists(request.Output), "failed body published");
                    if (guarded && result.Success) Require(TransferEngine.HasInternetMark(request.Output), "lost Internet zone");

                    bool four = exchange.Used == Family.IPv4;
                    // No free-text fields. tx4/tx6 count request body only, always zero for these GETs.
                    object[] fields = {
                        options.Seed, options.Split, scenario, client.Reuse ? 1 : 0, client.Name, options.Session,
                        work.Task, work.Step, work.Service, work.Size, result.Success ? 1 : 0, exchange.Status, four ? 4 : 6,
                        Metric(ms), Metric(result.FirstByteMs), Metric(result.ConnectMs), exchange.Id, exchange.Fresh ? 1 : 0,
                        four ? result.Bytes : 0, four ? 0 : result.Bytes, 0, 0, Metric(cpu),
                        result.PeakBytes == 0 ? "" : result.PeakBytes.ToString(Invariant),
                        0, result.Explored ? 1 : 0, result.Success ? "ok" : exchange.Fault,
                        work.EnvironmentId, work.Delay4, work.Delay6, work.Fault4, work.Fault6,
                        work.ChangeAt, order, request.Explore ? 1 : 0, engine ? (result.Reused ? "1" : "0") : "",
                        Metric(result.ContextMs), Metric(result.PrepareMs), Metric(result.TransferMs), Metric(result.FinishMs),
                        Metric(result.ReadMs), result.QuickContext ? 1 : 0, options.Hash ? 1 : 0
                    };
                    return String.Join(",", fields.Select(value => Convert.ToString(value, Invariant)));
                }
            }
            finally { File.Delete(request.Output); }
        }

        public static void Run(TextWriter log, string[] args)
        {
            string root = Path.Combine(Path.GetDirectoryName(Launcher.ExePath), "checks");
            var options = new Options(args, root);
            var addresses = Dns.GetHostAddresses("localhost");
            Require(addresses.All(ip => ip.Equals(IPAddress.Loopback) || ip.Equals(IPAddress.IPv6Loopback)) &&
                addresses.Distinct().Count() == 2, "localhost must resolve exclusively to both loopbacks");
            string directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            int completed = 0;
            var timer = Stopwatch.StartNew();
            try
            {
                using (var csv = new StreamWriter(new FileStream(options.Csv, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)))
                using (var origin = new Origin())
                using (var four = new Sentinel(IPAddress.Loopback))
                using (var six = new Sentinel(IPAddress.IPv6Loopback))
                using (var host = Process.GetCurrentProcess())
                {
                    log.WriteLine("Local HTTP/1.1; wall ms per GET; CPU includes fixture and child; peak_bytes sampled child only.");
                    log.WriteLine("A WinHTTP, B system curl, C legacy, D default, E classic, F fixed, G adaptive.");
                    log.WriteLine("W WinHTTP with guarded save. Fast context I default, J adaptive 1.6, K fixed, N selective 1.7. Timed SHA-256 " + options.Hash);
                    log.WriteLine("B/C fresh only. Delays are requested sleeps, not measured times. Bytes are body only.");
                    log.WriteLine("CSV " + options.Csv);
                    if (options.IdleMs > 0) log.WriteLine("Between-task idle ms (outside timers) " + options.IdleMs);
                    if (options.V4First) log.WriteLine("Engine loopback order IPv4 first. Native client order unchanged.");
                    if (options.LegacyPair) log.WriteLine("Published 1.5 two-routes rounds -1 to 16; seed varies arm order only.");
                    if (options.ObserveHost)
                    {
                        // Keep synthetic destinations and payloads but time real host snapshots.
                        log.WriteLine("Immediate post-check " + options.Immediate);
                        // Compare the native fields with the Framework reference without logging identifiers.
                        AdapterSnapshot.Read();
                        for (int trial = 0; trial < 3; ++trial)
                        {
                            var watch = Stopwatch.StartNew();
                            var standard = ObservationContext.Read();
                            double first = watch.Elapsed.TotalMilliseconds;
                            watch.Restart();
                            var direct = ObservationContext.Read(true);
                            double second = watch.Elapsed.TotalMilliseconds;
                            Require(standard.Known && standard.Matches(direct), "different host snapshots");
                            log.WriteLine(String.Format(Invariant, "Host context matched, reference_ms={0:F3}, direct_ms={1:F3}", first, second));
                        }
                    }
                    csv.WriteLine(Header + Stages);
                    foreach (string scenario in options.Cases)
                    {
                        var clients = new List<Client>();
                        foreach (char arm in options.Arms)
                        {
                            if (options.Reuse != "1") clients.Add(new Client(arm, false, options));
                            if (options.Reuse != "0" && arm != 'B' && arm != 'C') clients.Add(new Client(arm, true, options));
                        }
                        Require(clients.Count > 0, "B/C have no pooled variant");
                        var random = new Random(options.Seed ^ (ScenarioIndex(scenario) * 7901));
                        try
                        {
                            foreach (var task in Trace(options, scenario).GroupBy(work => work.Task))
                            {
                                if (task.Key > 1 && options.IdleMs > 0) Thread.Sleep(options.IdleMs);
                                // Each client receives the same task before the next
                                // task begins. Randomize the order, never the trace.
                                for (int i = clients.Count - 1; i > 0; i--)
                                {
                                    int j = random.Next(i + 1);
                                    var first = clients[i]; clients[i] = clients[j]; clients[j] = first;
                                }
                                for (int order = 1; order <= clients.Count; order++)
                                foreach (var work in task)
                                {
                                    var client = clients[order - 1];
                                    try
                                    {
                                        string row = Measure(options, scenario, work, client, order, origin, completed, directory, host);
                                        four.Verify();
                                        six.Verify();
                                        csv.WriteLine(row);
                                        completed++;
                                    }
                                    catch (Exception ex)
                                    {
                                        throw new InvalidOperationException(String.Format(Invariant,
                                            "{0} arm {1} reuse={2} task={3} step={4}", scenario, client.Name, client.Reuse, work.Task, work.Step), ex);
                                    }
                                }
                                csv.Flush();
                            }
                        }
                        finally { foreach (var client in clients) client.Dispose(); }
                        origin.Check(completed);
                        string line = String.Format(Invariant, "{0}/{1} {2} complete, {3} total GETs in {4:F1}s",
                            options.Split, options.Seed, scenario, completed, timer.Elapsed.TotalSeconds);
                        Console.WriteLine(line);
                        log.WriteLine(line);
                    }
                    host.Refresh();
                    log.WriteLine("PASS " + completed + " GETs, two sentinel checks per GET. Host + fixture peak bytes " + host.PeakWorkingSet64);
                }
            }
            finally { if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory); }
        }
    }
}
