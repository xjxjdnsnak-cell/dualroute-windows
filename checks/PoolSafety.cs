using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DualRoute
{
    // An independent wire oracle. A connection attempt isn't a GET and a
    // successful result isn't proof that the requested family was used.
    internal static class PoolSafety
    {
        private const int Size = 3;

        private static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException("Pool safety: " + message);
        }

        private sealed class Hit
        {
            internal string Path;
            internal Family Used;
            internal int SocketId;
        }

        private sealed class Origin : IDisposable
        {
            private readonly List<TcpListener> listeners = new List<TcpListener>();
            private readonly List<Thread> acceptors = new List<Thread>();
            private readonly List<Thread> workers = new List<Thread>();
            private readonly List<TcpClient> clients = new List<TcpClient>();
            private readonly List<Hit> hits = new List<Hit>();
            private readonly string prefix = "/" + Guid.NewGuid().ToString("N") + "/";
            private volatile bool stopping;
            private volatile Exception error;
            private int port;
            internal readonly ManualResetEventSlim Waiting = new ManualResetEventSlim();
            internal readonly ManualResetEventSlim Disconnected = new ManualResetEventSlim();

            internal Origin()
            {
                try
                {
                    foreach (var ip in new[] { IPAddress.IPv6Loopback, IPAddress.Loopback })
                    {
                        var listener = new TcpListener(ip, port) { ExclusiveAddressUse = true };
                        listeners.Add(listener);
                        if (ip.Equals(IPAddress.IPv6Loopback)) listener.Server.DualMode = false;
                        listener.Start();
                        port = ((IPEndPoint)listener.LocalEndpoint).Port;
                        var thread = new Thread(() => Accept(listener)) { IsBackground = true };
                        acceptors.Add(thread);
                        thread.Start();
                    }
                }
                catch { Dispose(); throw; }
            }

            internal Uri Target(string name)
            {
                return new Uri("http://localhost:" + port + prefix + name);
            }

            private void Accept(TcpListener listener)
            {
                try
                {
                    while (!stopping)
                    {
                        var client = listener.AcceptTcpClient();
                        lock (clients)
                        {
                            clients.Add(client);
                            int id = clients.Count;
                            var thread = new Thread(() => Serve(client, id)) { IsBackground = true };
                            workers.Add(thread);
                            thread.Start();
                        }
                    }
                }
                catch (Exception ex) { if (!stopping) error = ex; }
            }

            private void Serve(TcpClient client, int id)
            {
                bool holding = false;
                try
                {
                    using (client)
                    {
                        client.NoDelay = true;
                        client.ReceiveTimeout = client.SendTimeout = 8000;
                        var family = client.Client.AddressFamily == AddressFamily.InterNetwork ? Family.IPv4 : Family.IPv6;
                        var stream = client.GetStream();
                        var reader = new StreamReader(stream, Encoding.ASCII);
                        string line;
                        while (!stopping && (line = reader.ReadLine()) != null)
                        {
                            var parts = line.Split(' ');
                            Check(parts.Length == 3 && parts[0] == "GET" && parts[2] == "HTTP/1.1" &&
                                parts[1].StartsWith(prefix, StringComparison.Ordinal), "unexpected request or redirect");
                            string path = parts[1].Substring(prefix.Length);
                            while ((line = reader.ReadLine()) != "") Check(line != null, "incomplete request headers");
                            lock (hits) hits.Add(new Hit { Path = path, Used = family, SocketId = id });
                            if (path == "drop") return; // No status line after a fully received request.
                            string response = "200 OK\r\nContent-Length: 3\r\n\r\nabc";
                            bool close = false;
                            if (family == Family.IPv6 && path.StartsWith("bad", StringComparison.Ordinal))
                                response = "503 Unavailable\r\nContent-Length: 0\r\n\r\n";
                            if (path == "redirect")
                                response = "302 Found\r\nLocation: " + prefix + "unexpected\r\nContent-Length: 0\r\n\r\n";
                            if (path == "forbidden")
                                response = "403 Forbidden\r\nContent-Length: 3\r\n\r\nabc";
                            if (path == "hold" || path == "short")
                            {
                                response = "200 OK\r\nContent-Length: 3\r\n\r\na";
                                close = path == "short";
                            }
                            if (path.StartsWith("chunk", StringComparison.Ordinal))
                            {
                                close = path != "chunk";
                                response = "200 OK\r\nTransfer-Encoding: chunked\r\n" +
                                    (path == "chunk-conflict" ? "Content-Length: 3\r\n" : "") + "\r\n" +
                                    (path == "chunk-big" ? "4\r\nabcd\r\n" : "1\r\na\r\n2\r\nbc\r\n") +
                                    (path == "chunk-incomplete" ? "" : "0\r\n\r\n");
                            }
                            byte[] bytes = Encoding.ASCII.GetBytes("HTTP/1.1 " + response);
                            stream.Write(bytes, 0, bytes.Length);
                            if (close) return;
                            if (path == "hold") { holding = true; Waiting.Set(); }
                        }
                    }
                }
                catch (IOException) { } // Closed losing socket, cancelled read, or client rejected framing.
                catch (Exception ex) { if (!stopping) error = ex; }
                finally { if (holding) Disconnected.Set(); }
            }

            internal Hit[] Snapshot()
            {
                if (error != null) throw new InvalidOperationException("Pool origin failed", error);
                lock (hits) return hits.ToArray();
            }

            public void Dispose()
            {
                stopping = true;
                foreach (var listener in listeners) listener.Stop();
                foreach (var thread in acceptors) thread.Join(2000);
                foreach (var client in clients) client.Close();
                foreach (var thread in workers) thread.Join(2000);
                Waiting.Dispose();
            }
        }

        private sealed class Session
        {
            internal readonly Origin Server;
            internal readonly TransferEngine Engine;
            private readonly string directory;
            private int count;

            internal Session(Origin server, TransferEngine engine, string directory)
            {
                Server = server;
                Engine = engine;
                this.directory = directory;
            }

            internal TransferRequest Request(string path, TransferMode mode = TransferMode.Economy)
            {
                Interlocked.Increment(ref count);
                return new TransferRequest
                {
                    Target = Server.Target(path), Service = "files", Lab = true, Mode = mode,
                    Output = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".bin"),
                    AuthorizedRevision = Engine.Revision, ExpectedBytes = Size, Budget4 = Size * 10,
                    AllowPaid4 = mode != TransferMode.Strict6, UnitPrice4 = 1, MaximumFallbackCost = 1
                };
            }

            internal Hit Send(TransferRequest request, Family expected, bool success)
            {
                using (var limit = new CancellationTokenSource(5000))
                {
                    var result = Engine.Run(request, limit.Token);
                    Check(request.Mode == TransferMode.Performance || !result.QuickContext, "shortcut on protected policy");
                    string name = request.Target.Segments.Last();
                    var hits = Server.Snapshot();
                    var actual = hits.Where(h => h.Path == name).ToArray();
                    Check(actual.Length == 1, name + " must issue exactly one GET");
                    var hit = actual[0];
                    Check((expected == Family.Any || hit.Used == expected) && result.Used == hit.Used,
                        name + " wire=" + hit.Used + " reported=" + result.Used + " expected=" + expected);
                    Check(result.Success == success && File.Exists(request.Output) == success,
                        name + " completion or file mismatch: " + result.Reason);
                    if (success)
                    {
                        bool reused = hits.TakeWhile(h => h != hit).Any(h => h.SocketId == hit.SocketId);
                        Check(result.Reused == reused, name + " reuse mismatch");
                        Check(File.ReadAllText(request.Output) == "abc", name + " incorrect payload");
                        File.Delete(request.Output);
                    }
                    return hit;
                }
            }

            internal void Seed()
            {
                for (int i = 0; i < 3; i++) Send(Request("bad-seed-" + i), Family.IPv6, false);
                Check(Engine.Reserved4 == 0, "unauthorized reservation during cold start");
            }

            internal void Verify(TextWriter log, string label)
            {
                var hits = Server.Snapshot();
                Check(hits.Length == count, label + " unexpected additional requests");
                Check(!Directory.EnumerateFileSystemEntries(directory).Any(), label + " leaked output or part");
                log.WriteLine("pool {0}: GET={1}, IPv4={2}, IPv6={3}, sockets with requests={4}, reserved4={5}",
                    label, hits.Length, hits.Count(h => h.Used == Family.IPv4), hits.Count(h => h.Used == Family.IPv6),
                    hits.Select(h => h.SocketId).Distinct().Count(), Engine.Reserved4);
            }
        }

        private static void Restrictions(Session s)
        {
            s.Seed();
            s.Send(s.Request("paid"), Family.IPv4, true);
            s.Send(s.Request("bad-strict", TransferMode.Strict6), Family.IPv6, false);
            var denied = s.Request("bad-denied");
            denied.AllowPaid4 = false;
            s.Send(denied, Family.IPv6, false);
            var exhausted = s.Request("bad-budget");
            exhausted.Budget4 = 2 * Size - 1;
            s.Send(exhausted, Family.IPv6, false);
            var capped = s.Request("bad-cap");
            capped.MaximumFallbackCost = 0;
            s.Send(capped, Family.IPv6, false);
            Check(s.Engine.Reserved4 == Size, "disallowed attempts consumed budget");
            var first = s.Send(s.Request("paid-again"), Family.IPv4, true);
            var second = s.Send(s.Request("paid-reuse"), Family.IPv4, true);
            Check(first.SocketId == second.SocketId, "no actual IPv4 keepalive");
            s.Send(s.Request("review"), Family.IPv6, true);
            Check(s.Engine.Reserved4 == 3 * Size, "unexpected reserve after IPv6 review");
        }

        private static void Contention(Session s)
        {
            s.Seed();
            using (var ready = new CountdownEvent(4))
            using (var start = new ManualResetEventSlim())
            {
                var tasks = Enumerable.Range(0, 4).Select(i => Task.Factory.StartNew(() =>
                {
                    var request = s.Request("race-" + i);
                    request.Budget4 = Size;
                    ready.Signal();
                    start.Wait();
                    s.Send(request, Family.Any, true);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
                bool concurrent = ready.Wait(3000);
                start.Set();
                Task.WaitAll(tasks);
                Check(concurrent, "workers did not reach the shared budget barrier");
            }
            Check(s.Server.Snapshot().Count(h => h.Used == Family.IPv4) == 1 &&
                s.Engine.Reserved4 == Size, "one shared reservation must permit exactly one IPv4 GET");
        }

        private static void HostContext(Session s)
        {
            s.Seed();
            var paid = s.Send(s.Request("paid"), Family.IPv4, true);
            var p = s.Send(s.Request("allowed", TransferMode.Performance), Family.IPv4, true);
            var again = s.Send(s.Request("allowed-again", TransferMode.Performance), Family.IPv4, true);
            Check(paid.SocketId == p.SocketId && p.SocketId == again.SocketId, "missing actual IPv4 reuse");
            s.Send(s.Request("strict", TransferMode.Strict6), Family.IPv6, true);
            var denied = s.Request("denied");
            denied.AllowPaid4 = false;
            s.Send(denied, Family.IPv6, true);
            var exhausted = s.Request("exhausted");
            exhausted.Budget4 = Size;
            s.Send(exhausted, Family.IPv6, true);
            var active = s.Send(s.Request("before", TransferMode.Performance), Family.Any, true);
            s.Engine.Invalidate();
            var fresh = s.Send(s.Request("after", TransferMode.Performance), Family.Any, true);
            Check(active.SocketId != fresh.SocketId && s.Engine.Reserved4 == Size, "host reset or reservation");

            // Only this smoke process sees the dummy setting. Requests are
            // always explicit loopback sockets, never routed to the proxy.
            const string name = "HTTPS_PROXY";
            string previous = Environment.GetEnvironmentVariable(name);
            Hit changed;
            try
            {
                Environment.SetEnvironmentVariable(name, "http://127.0.0.1:1/" + Guid.NewGuid().ToString("N"));
                changed = s.Send(s.Request("proxy-on", TransferMode.Performance), Family.Any, true);
                Check(fresh.SocketId != changed.SocketId, "process proxy change retained connection");
            }
            finally { Environment.SetEnvironmentVariable(name, previous); }
            var restored = s.Send(s.Request("proxy-restored", TransferMode.Performance), Family.Any, true);
            Check(restored.SocketId != changed.SocketId && s.Engine.Reserved4 == Size, "proxy restore or reservation");
        }

        private static void Invalidation(Session s)
        {
            s.Seed();
            s.Send(s.Request("paid"), Family.IPv4, true);
            s.Engine.Invalidate();
            var first = s.Send(s.Request("fresh"), Family.IPv6, true);
            var second = s.Send(s.Request("reuse"), Family.IPv6, true);
            Check(first.SocketId == second.SocketId, "no actual IPv6 keepalive");
            s.Engine.Invalidate();
            var third = s.Send(s.Request("new-network"), Family.IPv6, true);
            Check(third.SocketId != second.SocketId && s.Engine.Reserved4 == Size, "stale pool or budget reset");
            var changed = s.Request("changed-context");
            changed.EnvironmentId = "isolated-environment-B";
            var next = s.Send(changed, Family.IPv6, true);
            Check(next.SocketId != third.SocketId, "previous environment reused");
            var pinned = s.Request("changed-candidates", TransferMode.Strict6);
            pinned.EnvironmentId = changed.EnvironmentId;
            pinned.Pin6 = "::1";
            Check(s.Send(pinned, Family.IPv6, true).SocketId != next.SocketId, "previous candidate set reused");
        }

        private static void Faults(Session s)
        {
            s.Send(s.Request("chunk", TransferMode.Strict6), Family.IPv6, true);
            s.Send(s.Request("after-chunk", TransferMode.Strict6), Family.IPv6, true);
            foreach (string path in new[] { "redirect", "drop", "short", "chunk-incomplete", "chunk-conflict", "chunk-big" })
                s.Send(s.Request(path, TransferMode.Performance), Family.Any, false);
            var wrong = s.Request("hash", TransferMode.Strict6);
            wrong.Sha256 = new string('0', 64);
            s.Send(wrong, Family.IPv6, false);
            var hit = CancelOne(s, TransferMode.Strict6);
            var after = s.Send(s.Request("after-cancel", TransferMode.Strict6), Family.IPv6, true);
            Check(hit.Used == Family.IPv6 && hit.SocketId != after.SocketId, "reused an incomplete response");
        }

        private static Hit CancelOne(Session s, TransferMode mode)
        {
            var hold = s.Request("hold", mode);
            using (var cts = new CancellationTokenSource(5000))
            {
                var task = Task.Run(() =>
                {
                    try { return !s.Engine.Run(hold, cts.Token).Success; }
                    catch (OperationCanceledException) { return true; }
                });
                bool issued = s.Server.Waiting.Wait(3000);
                cts.Cancel();
                Check(task.Wait(2000) && task.Result && issued && !File.Exists(hold.Output), "in-flight cancellation");
            }
            return s.Server.Snapshot().Single(h => h.Path == "hold");
        }

        private static void PaidFailures(Session s)
        {
            s.Seed();
            var cancelled = CancelOne(s, TransferMode.Economy);
            Check(cancelled.Used == Family.IPv4 && s.Engine.Reserved4 == Size, "cancelled paid reservation");
            var forbidden = s.Send(s.Request("forbidden"), Family.IPv4, false);
            Check(cancelled.SocketId != forbidden.SocketId, "cancelled IPv4 socket reused");
            s.Send(s.Request("review"), Family.IPv6, true);
            Check(s.Engine.Reserved4 == 2 * Size, "cancel/403 must count toward mandatory IPv6 review");
        }

        private static string Folder(Guid id)
        {
            return Path.Combine(Path.GetDirectoryName(Launcher.ExePath), "checks", "pool-" + id.ToString("N"));
        }

        // Isolated worker. No path or arbitrary target is accepted from the command line.
        internal static int Child(ushort port, Guid nonce, Guid id)
        {
            using (var engine = new TransferEngine())
            {
                foreach (string path in new[] { "bad-one", "bad-two", "bad-three", "paid", "hold" })
                {
                    var r = new TransferRequest
                    {
                        Target = new Uri("http://localhost:" + port + "/" + nonce.ToString("N") + "/" + path),
                        Lab = true, Mode = TransferMode.Economy, Service = "test", ExpectedBytes = Size,
                        Budget4 = Size * 2, UnitPrice4 = 1, AllowPaid4 = true,
                        Output = Path.Combine(Folder(id), path + ".bin")
                    };
                    engine.Run(r);
                }
            }
            return 1; // This worker should be stopped while blocked on the final response.
        }

        private static void CheckExit(Guid id, TextWriter log)
        {
            using (var origin = new Origin())
            {
                var target = origin.Target("hold");
                string nonce = target.Segments[1].Trim('/');
                var options = new ProcessStartInfo(Launcher.ExePath, "--pool-child " + target.Port + " " +
                    nonce + " " + id.ToString("N")) { UseShellExecute = false, CreateNoWindow = true };
                using (var child = Process.Start(options))
                {
                    bool requested;
                    try { requested = origin.Waiting.Wait(8000); }
                    finally { if (!child.HasExited) child.Kill(); }
                    Check(requested && child.WaitForExit(3000) && origin.Disconnected.Wait(3000),
                        "abrupt exit left a connected worker");
                }
                var hits = origin.Snapshot();
                Check(hits.Length == 5 && hits[3].Used == Family.IPv4 && hits[4].SocketId == hits[3].SocketId,
                    "exit fixture did not interrupt a reused test connection");
                Check(!File.Exists(Path.Combine(Folder(id), "hold.bin")) &&
                    File.ReadAllText(Path.Combine(Folder(id), "paid.bin")) == "abc", "partial publication");
                using (var fresh = new TransferEngine())
                {
                    var session = new Session(origin, fresh, Folder(id));
                    session.Send(session.Request("after-exit", TransferMode.Strict6), Family.IPv6, true);
                    Check(fresh.Reserved4 == 0 && origin.Snapshot().Length == 6, "unexpected restart state");
                }
                log.WriteLine("PASS forced exit on reused local IPv4 connection, no published partial file, " +
                    Directory.GetFiles(Folder(id), "*.part").Length + " abandoned part(s), fresh strict GET on IPv6");
            }
        }

        internal static void Run(TextWriter log)
        {
            var id = Guid.NewGuid();
            string directory = Folder(id);
            Directory.CreateDirectory(directory);
            try
            {
                foreach (Action<Session> test in new Action<Session>[] { Restrictions, Contention, Invalidation, Faults, PaidFailures })
                using (var origin = new Origin())
                using (var engine = new TransferEngine())
                {
                    var session = new Session(origin, engine, directory);
                    test(session);
                    session.Verify(log, test.Method.Name);
                }
                using (var origin = new Origin())
                using (var engine = new TransferEngine(TransferVariant.Selective, true, true, false, true))
                {
                    var session = new Session(origin, engine, directory);
                    HostContext(session);
                    session.Verify(log, "HostContext");
                }
                CheckExit(id, log);
            }
            finally
            {
                foreach (var file in Directory.GetFiles(directory)) File.Delete(file);
                Directory.Delete(directory);
            }
        }
    }
}
