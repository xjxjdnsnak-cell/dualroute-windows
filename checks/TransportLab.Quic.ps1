#requires -Version 7.4
# A real QUIC client against an intentional UDP sink. No certificate, server
# handshake, HTTP/3, or path-loss estimate. No DNS or application payload.
$ErrorActionPreference = 'Stop'
if (-not [System.Net.Quic.QuicConnection]::IsSupported) {
    throw 'System.Net.Quic is not available on this host.'
}

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

public static class DualRouteQuicSink
{
    static void Ping(TcpClient client, TcpClient server)
    {
        client.GetStream().WriteByte(42);
        if (server.GetStream().ReadByte() != 42) throw new Exception("TCP request");
        server.GetStream().WriteByte(43);
        if (client.GetStream().ReadByte() != 43) throw new Exception("TCP response");
    }

    public static async Task Run()
    {
        foreach (var host in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        for (int n = 1; n <= 3; n++)
        {
            using var sink = new UdpClient(new IPEndPoint(host, 0));
            var address = (IPEndPoint)sink.Client.LocalEndPoint;
            using var listener = new TcpListener(address);
            listener.Start();
            using var client = new TcpClient(host.AddressFamily);
            client.Connect(address);
            using var server = listener.AcceptTcpClient();
            client.ReceiveTimeout = server.ReceiveTimeout = 2000;
            Ping(client, server);
            var options = new QuicClientConnectionOptions {
                RemoteEndPoint = address,
                LocalEndPoint = new IPEndPoint(host, 0),
                DefaultStreamErrorCode = 1, DefaultCloseErrorCode = 1,
                ClientAuthenticationOptions = new SslClientAuthenticationOptions {
                    TargetHost = host.ToString(),
                    ApplicationProtocols = new List<SslApplicationProtocol> {
                        new SslApplicationProtocol("dualroute-test")
                    }
                }
            };
            var watch = Stopwatch.StartNew();
            using var deadline = new CancellationTokenSource(750);
            long cancelled = -1;
            using var marker = deadline.Token.Register(() => Interlocked.Exchange(ref cancelled, watch.ElapsedMilliseconds));
            var pending = QuicConnection.ConnectAsync(options, deadline.Token).AsTask();
            int received = 0;
            try
            {
                while (!pending.IsCompleted)
                {
                    var packet = await sink.ReceiveAsync(deadline.Token);
                    if (packet.RemoteEndPoint.Address.Equals(host)) received++;
                }
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            Ping(client, server);
            var echo = watch.ElapsedMilliseconds;
            try
            {
                await using var connection = await pending;
                throw new Exception("QUIC connected to silent sink");
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            watch.Stop();
            if (received == 0 || Interlocked.Read(ref cancelled) < 0) throw new Exception("Unverified QUIC cancellation");
            Ping(client, server);
            Console.WriteLine($"{host} run {n}: {received} datagrams before cutoff, 0 replies, 750 ms deadline, cancel callback {cancelled} ms, existing TCP echo {echo} ms, QUIC task ended {watch.ElapsedMilliseconds} ms");
        }
    }
}
'@

[void][DualRouteQuicSink]::Run().GetAwaiter().GetResult()
