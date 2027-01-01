using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DualRoute
{
    internal static class TransferTests
    {
        private static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        private static void Rejected(Action action)
        {
            try { action(); }
            catch (ArgumentException) { return; }
            throw new InvalidOperationException("Unsafe transfer accepted");
        }

        private static void Add(ServiceQuality q, Family family, DateTime now, params double[] rates)
        {
            foreach (double mbps in rates)
                q.Record(new TransferResult { Used = family, Success = mbps > 0, Bytes = 1000000,
                    ElapsedMs = mbps > 0 ? 1000 / mbps : 1000 }, now);
        }

        private static void AdaptiveChoices()
        {
            var t = DateTime.UtcNow;
            var q = new AdaptiveQuality(TransferVariant.Adaptive);
            var request = new TransferRequest { Mode = TransferMode.Performance, AllowPaid4 = true };
            Action<Family, double> record = (family, ms) => q.Record(new TransferResult {
                Used = family, Bytes = 1000000, ElapsedMs = ms, Success = ms > 0 }, t);
            string why;
            Check(q.Choose(request, 0, t, out why) == Family.Any, "adaptive cold");
            for (int i = 0; i < 30; ++i)
            {
                record(Family.IPv6, 100);
                Check(q.Choose(request, 0, t, out why) == Family.Any && !q.Explored, "no passive forced sample");
            }
            record(Family.IPv4, 20); // A legitimate alternate connection, without an exploratory GET.
            Check(q.Choose(request, 0, t, out why) == Family.IPv4 && !q.Explored, "learn from natural pair");
            record(Family.IPv4, 110);
            Check(q.Choose(request, 0, t, out why) == Family.IPv4 && !q.Explored, "no change probe without grant");
            request.Explore = true;
            Check(q.Choose(request, 0, t, out why) == Family.IPv6 && q.Explored, "authorized change check");
            record(Family.IPv6, 25);
            Check(q.Choose(request, 0, t, out why) == Family.IPv6 && !q.Explored, "old average retired");
            record(Family.IPv6, 0);
            Check(q.Choose(request, 0, t, out why) == Family.IPv4, "recent failure");
            record(Family.IPv4, 0);
            Check(q.Choose(request, 0, t, out why) == Family.Any, "both failed");
            Check(q.Choose(request, 0, t.AddMinutes(10), out why) == Family.Any && !q.Explored, "adaptive expiry");
            record(Family.IPv6, 40);
            Check(q.Choose(request, 0, t.AddSeconds(-1), out why) == Family.Any && !q.Explored, "clock rollback");
        }

        private static void SelectiveChoices()
        {
            var now = DateTime.UtcNow;
            var q = new AdaptiveQuality(TransferVariant.Selective);
            var request = new TransferRequest { Mode = TransferMode.Performance, Explore = true, AllowPaid4 = true };
            string why;
            Action<Family, double, double> completed = (family, wall, read) => q.Record(new TransferResult {
                Used = family, Bytes = 524288, ElapsedMs = wall, ReadMs = read, Success = read >= 0 }, now);
            for (int i = 0; i < 60; i++)
            {
                completed(Family.IPv6, i % 2 == 0 ? 10 : 190, 4);
                q.Choose(request, 0, now, out why);
                Check(!q.Explored, "healthy response or local overhead caused exploration");
            }
            completed(Family.IPv6, 95, 85);
            request.Explore = false;
            Check(q.Choose(request, 0, now, out why) == Family.Any && !q.Explored, "no grant");
            request.Explore = true;
            Check(q.Choose(request, 0, now, out why) == Family.IPv4 && q.Explored, "real body stall");
            completed(Family.IPv4, 180, 5);
            Check(q.Choose(request, 0, now, out why) == Family.IPv4, "ignore local latency on alternate");
            for (int i = 0; i < 55; i++)
            {
                completed(Family.IPv4, i % 2 == 0 ? 80 : 10, 4);
                Check(q.Choose(request, 0, now, out why) == Family.IPv4 && !q.Explored, "fixed interval resampling");
            }
            completed(Family.IPv4, 110, 100);
            Check(q.Choose(request, 0, now, out why) == Family.IPv6 && q.Explored, "reverse on read degradation");
            completed(Family.IPv6, 22, 6);
            Check(q.Choose(request, 0, now, out why) == Family.IPv6, "reverse confirmed");
            completed(Family.IPv6, 5, -1);
            Check(q.Choose(request, 0, now, out why) == Family.IPv4, "avoid recently failed path");
            Check(q.Choose(request, 0, now.AddMinutes(10), out why) == Family.Any, "stale result forgotten");
            q = new AdaptiveQuality(TransferVariant.Selective);
            for (int i = 1; i <= 4; i++)
            {
                completed(Family.IPv6, 25, 11);
                q.Choose(request, 0, now, out why);
                Check(q.Explored == (i == 4), "bounded review of sustained moderate wait");
            }
            Check(q.Choose(request, 0, now, out why, false) == Family.Any && !q.Explored, "no single-stack probe");
            Check(NetworkWindow.CanReuse(1, 1, 4999, false, true, true) &&
                !NetworkWindow.CanReuse(1, 1, 5000, false, true, true) &&
                !NetworkWindow.CanReuse(1, 2, 100, false, true, true) &&
                !NetworkWindow.CanReuse(1, 1, 100, true, true, true) &&
                !NetworkWindow.CanReuse(1, 1, 100, false, false, true) &&
                !NetworkWindow.CanReuse(1, 1, 100, false, true, false), "network window invalidation");
        }

        internal static void Run(string dir)
        {
            AdaptiveChoices();
            SelectiveChoices();
            var now = DateTime.UtcNow;
            var q = new ServiceQuality();
            var r = new TransferRequest { ExpectedBytes = 1000000000, Budget4 = 3000000000L,
                Mode = TransferMode.Performance, MinimumBytesPerSecond = 1000000, UnitPrice4 = 3,
                MaximumFallbackCost = 3, AllowPaid4 = true, Service = "images" };
            string why;
            Check(q.Choose(r, 0, now, out why) == Family.Any, "cold default");
            Add(q, Family.IPv4, now, 100, 100, 0.1);
            Check(q.Choose(r, 0, now, out why) == Family.Any, "no unauthorized exploration");
            Add(q, Family.IPv6, now, 80, 80, 1000);
            Check(q.Choose(r, 0, now, out why) == Family.IPv4, "median removes outliers");
            r.Mode = TransferMode.Economy;
            Check(q.Choose(r, 0, now, out why) == Family.IPv6, "80 free over 100 paid");
            Add(q, Family.IPv6, now, 0.1);
            Check(q.Choose(r, 0, now, out why) == Family.IPv6, "one dip");
            Add(q, Family.IPv6, now, 0);
            Check(q.Choose(r, 0, now, out why) == Family.IPv4, "two dips and prior consent");
            r.AllowPaid4 = false;
            Check(q.Choose(r, 0, now, out why) == Family.IPv6, "no authorization");
            r.AllowPaid4 = true;
            r.MaximumFallbackCost = 2.99m;
            Check(q.Choose(r, 0, now, out why) == Family.IPv6, "cost ceiling");
            r.MaximumFallbackCost = 3;
            Check(q.Choose(r, 2000000001, now, out why) == Family.IPv6, "whole file reservation");
            q.ReserveFallback(); // Cancelled after reserving. No reliable quality observation.
            Check(q.Choose(r, 1000000000, now, out why) == Family.IPv4, "second attempt");
            q.ReserveFallback(); // HTTP 403. May carry billable bytes, excluded from learning.
            Check(q.Choose(r, 2000000000, now, out why) == Family.IPv6, "review after two attempts");
            Add(q, Family.IPv6, now, 0);
            Check(q.Choose(r, 2000000000, now, out why) == Family.IPv4, "review completed");
            r.Mode = TransferMode.Strict6;
            Check(q.Choose(r, 0, now, out why) == Family.IPv6, "strict beats budget");
            r.Mode = TransferMode.Performance;
            Check(q.Choose(r, 0, now.AddMinutes(10), out why) == Family.Any, "stale evidence");
            Add(q, Family.IPv4, now, 100, 100, 100);
            Add(q, Family.IPv6, now, 79, 79, 79);
            Check(q.Choose(r, 0, now, out why) == Family.IPv4, "select fast family");
            Add(q, Family.IPv6, now, 130, 130, 130, 130);
            Check(q.Choose(r, 0, now, out why) == Family.IPv4, "hysteresis");
            Add(q, Family.IPv6, now, 150, 150, 150, 150);
            Check(q.Choose(r, 0, now, out why) == Family.IPv6, "material reversal");
            Add(q, Family.IPv6, now, 0);
            Check(q.Choose(r, 0, now, out why) == Family.Any, "recent failure releases preference");

            r.Target = new Uri("https://service.invalid/test");
            r.Output = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".bin");
            Rejected(() => TransferEngine.Validate(r));
            r.DirectConfirmed = true;
            Rejected(() => TransferEngine.Validate(r));
            r.DnsConfirmed = true;
            r.AllowPaid4 = false;
            Rejected(() => TransferEngine.Validate(r));
            r.Mode = TransferMode.Strict6;
            Rejected(() => TransferEngine.Validate(r));
            r.Pin6 = "::ffff:127.0.0.1";
            Rejected(() => TransferEngine.Validate(r));
            r.Pin6 = "::1";
            TransferEngine.Validate(r);
            var engine = new TransferEngine();
            engine.Invalidate();
            Rejected(() => engine.Run(r)); // stale consent, no connection
            r.Pin6 = "";
            r.Target = new Uri("https://[::ffff:127.0.0.1]/");
            Rejected(() => TransferEngine.Validate(r));
            r.Target = new Uri("https://[::1]/");
            r.Output = @"\\host\share\test";
            Rejected(() => TransferEngine.Validate(r));
            VerifyGet(dir, 200, true);
            VerifyGet(dir, 200, false);
            VerifyGet(dir, 302, true);
            CheckLocalFailure(dir);
            CheckJobClose();
        }

        private static void CheckLocalFailure(string directory)
        {
            var request = new TransferRequest { ExpectedBytes = 3 };
            var body = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\nabc");
            string path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".part");
            var result = new TransferResult();
            using (var response = new MemoryStream(body))
            {
                try { new FileResponse(response, result, Stopwatch.StartNew()).Read(request, path, CancellationToken.None); }
                catch (InvalidOperationException ex)
                {
                    Check(ex.InnerException is IOException && !result.Success, "storage failure misclassified");
                    return;
                }
            }
            throw new InvalidOperationException("missing file accepted");
        }

        private static void CheckJobClose()
        {
            // This child has no URL. It waits on its own stdin, just as it does
            // before the real downloader has attached it to the job.
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "curl.exe"), "-q --config -")
            {
                WorkingDirectory = Environment.SystemDirectory, RedirectStandardInput = true,
                UseShellExecute = false, CreateNoWindow = true
            };
            using (var child = Process.Start(info))
            {
                try
                {
                    using (var job = new TransferJob())
                    {
                        job.Attach(child);
                        Check(!child.WaitForExit(150), "worker must wait for input");
                    }
                    Check(child.WaitForExit(3000), "job close must terminate pending worker");
                }
                finally { child.StandardInput.Close(); }
            }
        }

        private static void VerifyGet(string directory, int status, bool correctHash)
        {
            var server = new TcpListener(IPAddress.IPv6Loopback, 0);
            server.Start();
            int port = ((IPEndPoint)server.LocalEndpoint).Port;
            var uri = new Uri("http://localhost:" + port + "/file?x=1&y=2");
            string output = Path.Combine(directory, "验证 " + Guid.NewGuid().ToString("N") + ".bin");
            try
            {
                var serve = Task.Run(() =>
                {
                    using (var client = server.AcceptTcpClient())
                    using (var stream = client.GetStream())
                    {
                        stream.ReadTimeout = 3000;
                        var reader = new StreamReader(stream);
                        Check(reader.ReadLine() == "GET /file?x=1&y=2 HTTP/1.1", "one exact GET");
                        while (!String.IsNullOrEmpty(reader.ReadLine())) { }
                        var data = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + " Test\r\nContent-Length: 3\r\n" +
                            "Connection: close\r\nLocation: /other\r\n\r\nabc");
                        stream.Write(data, 0, data.Length);
                    }
                });
                var r = new TransferRequest { Lab = true, Mode = TransferMode.Strict6, Target = uri,
                    Pin6 = "::1", Service = "test", ExpectedBytes = 3, Output = output, Sha256 = correctHash ?
                    "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad" : new string('0', 64) };
                var engine = new TransferEngine();
                try { engine.Run(r, new CancellationToken(true)); throw new Exception("ignored cancel"); }
                catch (OperationCanceledException) { }
                using (var timeout = new CancellationTokenSource(5000))
                {
                    var result = engine.Run(r, timeout.Token);
                    Check(serve.Wait(2000) && !server.Pending(), "redirect or duplicate");
                    Check(result.Status == status && result.Used == Family.IPv6 &&
                        result.Success == (status == 200 && correctHash) && result.Success == File.Exists(output), "pin, status and digest");
                    if (result.Success) Check(TransferEngine.HasInternetMark(output), "saved file missing Internet zone");
                }
            }
            finally { server.Stop(); File.Delete(output); }
        }
    }
}
