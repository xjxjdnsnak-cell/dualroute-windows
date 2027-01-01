using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;

namespace DualRoute
{
    // Owned by a serialized TransferEngine. Only idle connections are pooled.
    // HTTP/1.1, one GET at a time, no automatic retries or redirects.
    internal sealed class DirectPool : IDisposable
    {
        private sealed class Connection : IDisposable
        {
            internal readonly TcpClient Client;
            internal readonly string Origin;
            internal readonly IPAddress Address;
            internal readonly Stopwatch Age = Stopwatch.StartNew();
            internal Stream Wire;
            internal Connection(TcpClient client, string origin)
            {
                Client = client;
                Origin = origin;
                Address = ((IPEndPoint)client.Client.RemoteEndPoint).Address;
            }
            public void Dispose()
            {
                Client.Close();
                if (Wire != null) Wire.Dispose();
            }
        }

        private readonly List<Connection> idle = new List<Connection>();
        private readonly bool reuse;
        internal DirectPool(bool reuse) { this.reuse = reuse; }

        public void Dispose()
        {
            foreach (var c in idle) c.Dispose();
            idle.Clear();
        }

        private Connection Take(string origin, IPAddress[] allowed, Family preferIdle)
        {
            foreach (var c in idle.ToArray())
            {
                bool stale;
                try { stale = c.Age.Elapsed.TotalSeconds >= 90 || c.Client.Client.Poll(0, SelectMode.SelectRead); }
                catch (SocketException) { stale = true; }
                if (stale) { idle.Remove(c); c.Dispose(); }
            }
            var eligible = idle.Where(c => c.Origin == origin && allowed.Contains(c.Address));
            var match = preferIdle == Family.Any ? null : eligible.LastOrDefault(c => FamilyOf(c.Address) == preferIdle);
            if (match == null) match = eligible.LastOrDefault();
            if (match != null) idle.Remove(match);
            return match;
        }

        private static Family FamilyOf(IPAddress ip)
        {
            return ip.AddressFamily == AddressFamily.InterNetwork ? Family.IPv4 : Family.IPv6;
        }

        // Interleave the two address lists. Only TCP connects can overlap.
        // The winning socket alone gets TLS and an application request.
        private static TcpClient Dial(IPAddress[] allowed, int port, CancellationToken cancel, Func<bool> current)
        {
            var first = new Queue<IPAddress>(allowed.Where(ip => ip.AddressFamily == allowed[0].AddressFamily));
            var second = new Queue<IPAddress>(allowed.Where(ip => ip.AddressFamily != allowed[0].AddressFamily));
            var attempts = new List<TcpClient>();
            var pending = new List<IAsyncResult>();
            var watch = Stopwatch.StartNew();
            long next = 0;
            try
            {
                while (watch.ElapsedMilliseconds < 6000)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (!current()) throw new ArgumentException("网络已变化，请重新确认。");
                    if (first.Count == 0 && second.Count == 0 && attempts.Count == 0) break;
                    if ((first.Count > 0 || second.Count > 0) && (attempts.Count == 0 || watch.ElapsedMilliseconds >= next))
                    {
                        var ip = first.Count > 0 ? first.Dequeue() : second.Dequeue();
                        var temp = first; first = second; second = temp;
                        TcpClient client = null;
                        try
                        {
                            client = new TcpClient(ip.AddressFamily) { NoDelay = true };
                            var async = client.BeginConnect(ip, port, null, null);
                            pending.Add(async);
                            attempts.Add(client);
                            next = watch.ElapsedMilliseconds + 250;
                        }
                        catch (SocketException) { if (client != null) client.Close(); continue; }
                    }
                    var handles = pending.Select(p => p.AsyncWaitHandle).Concat(new[] { cancel.WaitHandle }).ToArray();
                    long end = first.Count + second.Count == 0 ? 6000 : Math.Min(next, 6000);
                    int i = WaitHandle.WaitAny(handles, (int)Math.Max(0, end - watch.ElapsedMilliseconds));
                    if (i >= attempts.Count) continue;
                    var done = attempts[i];
                    try
                    {
                        done.EndConnect(pending[i]);
                        attempts.RemoveAt(i);
                        return done;
                    }
                    catch (SocketException)
                    {
                        done.Close();
                        attempts.RemoveAt(i);
                        pending[i].AsyncWaitHandle.Close();
                        pending.RemoveAt(i);
                        next = 0;
                    }
                }
                return null;
            }
            finally
            {
                foreach (var client in attempts) client.Close();
                foreach (var async in pending) if (async.IsCompleted) async.AsyncWaitHandle.Close();
            }
        }

        internal TransferResult Get(TransferRequest request, string part, Family family, IPAddress[] addresses,
            CancellationToken cancel, Func<bool> current, Family preferIdle)
        {
            var allowed = addresses.Where(ip => !ip.IsIPv4MappedToIPv6 && (family == Family.Any || FamilyOf(ip) == family)).ToArray();
            var result = new TransferResult { Used = family, ExitCode = 7, BeforeRequest = true };
            if (allowed.Length == 0) return result;
            var uri = request.Target;
            string host = uri.IdnHost.Trim('[', ']');
            string authority = (uri.HostNameType == UriHostNameType.IPv6 ? "[" + host + "]" : host) +
                (uri.IsDefaultPort ? "" : ":" + uri.Port);
            string origin = uri.Scheme + "://" + authority;
            var watch = Stopwatch.StartNew();
            var connection = Take(origin, allowed, preferIdle);
            result.Reused = connection != null;
            if (connection == null)
            {
                var client = Dial(allowed, uri.Port, cancel, current);
                if (client == null) return result;
                connection = new Connection(client, origin);
                result.ConnectMs = watch.Elapsed.TotalMilliseconds;
            }
            result.BeforeRequest = false;
            bool retain = false;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                deadline.CancelAfter(TimeSpan.FromMinutes(10));
                try
                {
                    result.Used = FamilyOf(connection.Address);
                    if (!allowed.Contains(connection.Address) || (family != Family.Any && family != result.Used))
                        throw new InvalidOperationException("连接目标与本次授权不符。");
                    var socket = connection.Client;
                    using (deadline.Token.Register(socket.Close))
                    {
                        if (!current()) throw new ArgumentException("网络已变化，请重新确认。");
                        if (!result.Reused)
                        {
                            socket.SendTimeout = socket.ReceiveTimeout = 6000;
                            connection.Wire = socket.GetStream();
                            if (uri.Scheme == "https")
                            {
                                var tls = new SslStream(connection.Wire, false);
                                connection.Wire = tls;
                                PlatformTls.Authenticate(tls, host);
                                result.TlsMs = watch.Elapsed.TotalMilliseconds - result.ConnectMs;
                            }
                        }
                        socket.ReceiveTimeout = 60000;
                        var bytes = Encoding.ASCII.GetBytes("GET " + uri.PathAndQuery + " HTTP/1.1\r\nHost: " + authority +
                            "\r\nAccept-Encoding: identity\r\nConnection: " + (reuse ? "keep-alive" : "close") + "\r\n\r\n");
                        deadline.Token.ThrowIfCancellationRequested();
                        if (!current()) throw new ArgumentException("网络已变化，请重新确认。");
                        connection.Wire.Write(bytes, 0, bytes.Length);
                        var response = new FileResponse(connection.Wire, result, watch);
                        bool keep = response.Read(request, part, deadline.Token);
                        retain = reuse && keep && result.Success && current() && !deadline.IsCancellationRequested;
                    }
                    return result;
                }
                catch (AuthenticationException) { result.ExitCode = 60; return result; }
                catch (InvalidDataException) { result.ExitCode = 8; return result; }
                catch (EndOfStreamException) { result.ExitCode = 18; return result; }
                catch (IOException ex)
                {
                    var socket = ex.InnerException as SocketException;
                    result.ExitCode = socket != null && socket.SocketErrorCode == SocketError.TimedOut ? 28 : 56;
                    return result;
                }
                catch (ObjectDisposedException)
                {
                    if (!deadline.IsCancellationRequested) throw;
                    result.ExitCode = 28;
                    return result;
                }
                catch (OperationCanceledException)
                {
                    result.ExitCode = 28;
                    return result;
                }
                finally
                {
                    if (deadline.IsCancellationRequested)
                    {
                        result.Success = false;
                        result.ExitCode = 28;
                        retain = false;
                    }
                    if (retain && idle.Count < 12) idle.Add(connection);
                    else connection.Dispose();
                    cancel.ThrowIfCancellationRequested();
                }
            }
        }
    }
}
