using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace DualRoute
{
    // Test-only. Both ends of every socket belong to this process. No WFP or proxy.
    internal static class LoopbackLab
    {
        private const int StallMs = 750;
        private const int StaggerMs = 250;
        private static readonly byte[] Body = Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray();

        public static void Run() { Run(TextWriter.Null); }

        public static void Run(TextWriter log)
        {
            CompareLocalClients(log);
            var four = new TcpListener(IPAddress.Loopback, 0);
            var six = new TcpListener(IPAddress.IPv6Loopback, 0);
            try
            {
                four.Start();
                six.Start();
                using (var heartbeat = Connect(six))
                {
                    heartbeat.Ping();
                    using (var v4 = Connect(four)) Check(v4.Download(false), "IPv4 body");
                    using (var v6 = Connect(six)) Check(v6.Download(false), "IPv6 body");
                    Report(log, "PASS dual-stack downloads 2/2 (length + content checked)");

                    // Two different services with only one offered endpoint each.
                    using (var login = Connect(four)) login.Ping();
                    using (var data = Connect(six)) Check(data.Download(false), "mixed task");
                    Report(log, "PASS mixed task 1/1 (IPv4-only login + IPv6-only download)");

                    using (var broken = Connect(six)) Check(!broken.Download(true), "must reject truncated body");
                    heartbeat.Ping();
                    var recovery = Stopwatch.StartNew();
                    // Explicit new read of our synthetic object. Never replay an arbitrary request.
                    using (var retry = Connect(four)) Check(retry.Download(false), "explicit retry");
                    Report(log, "PASS IPv6 TCP + heartbeat OK, download 0/1 (512/4096 bytes), new IPv4 read 1/1 in "
                        + recovery.Elapsed.TotalMilliseconds.ToString("F2") + " ms");

                    Check(!Datagram(IPAddress.IPv6Loopback, true), "dropped IPv6 reply");
                    Check(Datagram(IPAddress.IPv6Loopback, false) && Datagram(IPAddress.Loopback, false), "UDP replies");
                    Report(log, "PASS UDP dropped reply 0/1, fresh UDP requests 2/2 (no QUIC inference)");

                    using (var winner = Select(six, four, true, false).GetAwaiter().GetResult())
                        Check(winner != null && !winner.Download(true), "winning handshake cannot guarantee delivery");
                    Report(log, "PASS healthy connection race, truncated response 0/1, no automatic request replay");
                    long serial = TimedDownload(six, four, false);
                    long raced = TimedDownload(six, four, true);
                    heartbeat.Ping();
                    Report(log, String.Format("PASS injected IPv6 connect timeout {0} ms, serial {1} ms, stagger {2} ms: {3} ms, "
                        + "downloads 2/2, existing IPv6 socket interruptions 0/1 (no filters)", StallMs, serial, StaggerMs, raced));
                }
            }
            finally { four.Stop(); six.Stop(); }
        }

        // Exercise the system's localhost address order with a real .NET dual-mode
        // socket. Restrict only this fixture's address list, never the machine.
        private static void CompareLocalClients(TextWriter log)
        {
            var local = Dns.GetHostAddresses("localhost").Where(ip =>
                ip.Equals(IPAddress.Loopback) || ip.Equals(IPAddress.IPv6Loopback)).Distinct().ToArray();
            if (local.Length != 2)
            {
                Report(log, "SKIP OS localhost order: both loopback families were not returned");
                return;
            }
            var probe = new ProbeSnapshot(new int?[] { 55, 60 }, new int?[] { 10, 11 });
            var history = new ProbeHistory();
            history.Reset(new ObservationContext(1, false));
            history.Record(probe);
            var four = new TcpListener(IPAddress.Loopback, 0);
            TcpListener six = null;
            try
            {
                four.Start();
                int port = ((IPEndPoint)four.LocalEndpoint).Port;
                six = new TcpListener(IPAddress.IPv6Loopback, port);
                six.Start();
                foreach (string strategy in new[] { "OS + .NET", "Legacy131", "Automatic" })
                {
                    Family restriction = strategy == "OS + .NET" ? Family.Any : strategy == "Legacy131" ?
                        PolicyScenarios.Legacy(probe, Family.Any) : history.Restriction(Mode.Automatic);
                    var available = local.Where(ip => restriction == Family.Any ||
                        (ip.Equals(IPAddress.Loopback) ? restriction == Family.IPv4 : restriction == Family.IPv6)).ToArray();
                    using (var client = new TcpClient(AddressFamily.InterNetworkV6))
                    {
                        client.Client.DualMode = true;
                        client.Client.Connect(available, port);
                        var remote = ((IPEndPoint)client.Client.RemoteEndPoint).Address;
                        bool v4 = remote.IsIPv4MappedToIPv6 || remote.Equals(IPAddress.Loopback);
                        using (var pair = new Pair(client, (v4 ? four : six).AcceptTcpClient()))
                            Check(pair.Download(false), "dual-mode download");
                    }
                    bool login = available.Contains(IPAddress.Loopback);
                    if (login) using (var session = Connect(four)) session.Ping();
                    bool mixed = login && available.Contains(IPAddress.IPv6Loopback);
                    if (mixed) using (var data = Connect(six)) mixed = data.Download(false);
                    Check(mixed == (strategy != "Legacy131"), "family restriction vs mixed service");
                    Report(log, strategy + " loopback tasks (address lists only, no WFP): dual 1/1, mixed " + (mixed ? 1 : 0) + "/1");
                }
            }
            finally { if (six != null) six.Stop(); four.Stop(); }
        }

        private static long TimedDownload(TcpListener six, TcpListener four, bool race)
        {
            var timer = Stopwatch.StartNew();
            using (var winner = Select(six, four, race, true).GetAwaiter().GetResult())
                Check(winner != null && winner.Download(false), "first working connection must deliver the object");
            return timer.ElapsedMilliseconds;
        }

        // Race connects only. Both the delay and the pending first connect are injected.
        // A real loopback accept delay would not delay the kernel's TCP handshake.
        private static async Task<Pair> Select(TcpListener six, TcpListener four, bool race, bool stallSix)
        {
            using (var stop = new CancellationTokenSource())
            {
                var primary = Dial(six, stallSix, stop.Token);
                if (!race || await Task.WhenAny(primary, Task.Delay(StaggerMs)).ConfigureAwait(false) == primary)
                    return await primary.ConfigureAwait(false) ?? await Dial(four, false, stop.Token).ConfigureAwait(false);

                var alternate = Dial(four, false, stop.Token);
                var first = await Task.WhenAny(primary, alternate).ConfigureAwait(false);
                var other = first == primary ? alternate : primary;
                var winner = await first.ConfigureAwait(false);
                if (winner == null) return await other.ConfigureAwait(false);
                stop.Cancel();
                var loser = await other.ConfigureAwait(false);
                if (loser != null) loser.Dispose();
                return winner;
            }
        }

        private static Pair Connect(TcpListener listener)
        {
            var pair = Dial(listener, false, CancellationToken.None).GetAwaiter().GetResult();
            Check(pair != null, "local connection failed");
            return pair;
        }

        private static async Task<Pair> Dial(TcpListener listener, bool stall, CancellationToken token)
        {
            if (stall)
            {
                try { await Task.Delay(StallMs, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                return null;
            }
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            var client = new TcpClient(endpoint.AddressFamily);
            try
            {
                await client.ConnectAsync(endpoint.Address, endpoint.Port).ConfigureAwait(false);
                return new Pair(client, listener.AcceptTcpClient());
            }
            catch (SocketException) { client.Close(); return null; }
            catch { client.Close(); throw; }
        }

        private sealed class Pair : IDisposable
        {
            private readonly TcpClient client, server;

            public Pair(TcpClient client, TcpClient server)
            {
                this.client = client;
                this.server = server;
                client.SendTimeout = client.ReceiveTimeout = server.SendTimeout = server.ReceiveTimeout = 3000;
            }

            public void Ping()
            {
                client.GetStream().WriteByte(1);
                Check(server.GetStream().ReadByte() == 1, "request");
                server.GetStream().WriteByte(2);
                Check(client.GetStream().ReadByte() == 2, "reply");
            }

            public bool Download(bool truncate)
            {
                client.GetStream().WriteByte(3);
                Check(server.GetStream().ReadByte() == 3, "read request");
                server.GetStream().Write(Body, 0, truncate ? 512 : Body.Length);
                server.Client.Shutdown(SocketShutdown.Send);
                using (var result = new MemoryStream())
                {
                    client.GetStream().CopyTo(result);
                    Check(result.Length == (truncate ? 512 : Body.Length), "unexpected response size");
                    return Body.SequenceEqual(result.ToArray());
                }
            }

            public void Dispose() { client.Close(); server.Close(); }
        }

        private static bool Datagram(IPAddress address, bool drop)
        {
            using (var server = new UdpClient(new IPEndPoint(address, 0)))
            using (var client = new UdpClient(new IPEndPoint(address, 0)))
            {
                client.Connect((IPEndPoint)server.Client.LocalEndPoint);
                server.Connect((IPEndPoint)client.Client.LocalEndPoint);
                server.Client.ReceiveTimeout = client.Client.ReceiveTimeout = 3000;
                IPEndPoint source = null;
                client.Send(Body, 16);
                var request = server.Receive(ref source);
                Check(request.SequenceEqual(Body.Take(16)), "UDP request");
                if (drop) return client.Client.Poll(50000, SelectMode.SelectRead);
                server.Send(request, request.Length);
                return client.Receive(ref source).SequenceEqual(request);
            }
        }

        private static void Report(TextWriter log, string message)
        {
            Console.WriteLine(message);
            log.WriteLine(message);
        }

        private static void Check(bool value, string reason)
        {
            if (!value) throw new InvalidOperationException("Loopback lab: " + reason);
        }
    }
}
