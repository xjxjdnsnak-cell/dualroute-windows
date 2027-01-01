using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;

namespace DualRoute
{
    internal enum Family { Any, IPv4, IPv6 }
    internal static class Launcher { internal static string ExePath => Environment.ProcessPath; }

    // This file is compiled only by TlsPool.ps1. Do not install a root or
    // override name validation. Trust the test's temporary self-signed leaf
    // as the only root for this SslStream on the modern test runtime.
    internal static class PlatformTls
    {
        internal static X509Certificate2 Root;

        internal static void Authenticate(SslStream stream, string host)
        {
            var policy = new X509ChainPolicy {
                TrustMode = X509ChainTrustMode.CustomRootTrust, DisableCertificateDownloads = true,
                RevocationMode = X509RevocationMode.Online, RevocationFlag = X509RevocationFlag.ExcludeRoot
            };
            policy.CustomTrustStore.Add(Root);
            stream.AuthenticateAsClient(new SslClientAuthenticationOptions {
                TargetHost = host, CertificateChainPolicy = policy, AllowTlsResume = false
            });
        }
    }

    public static class PrivateTls
    {
        private static readonly byte[] Body = new byte[131072];

        private static int Serve(TcpListener server, X509Certificate2 cert, int expected, bool negative)
        {
            int gets = 0;
            while (gets < expected || negative)
            {
                using var socket = server.AcceptTcpClient();
                socket.ReceiveTimeout = socket.SendTimeout = 6000;
                socket.NoDelay = true;
                using var tls = new SslStream(socket.GetStream(), false);
                try
                {
                    tls.AuthenticateAsServer(new SslServerAuthenticationOptions {
                        ServerCertificate = cert, EnabledSslProtocols = SslProtocols.Tls12, AllowTlsResume = false
                    });
                    using var reader = new StreamReader(tls, Encoding.ASCII, false, 1024, true);
                    while (reader.ReadLine() is string first)
                    {
                        ++gets;
                        if (negative || first != "GET /file HTTP/1.1") throw new InvalidOperationException(first);
                        bool close = false;
                        while (reader.ReadLine() is string line && line.Length > 0)
                            if (line == "Connection: close") close = true;
                        tls.Write(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: " + Body.Length +
                            "\r\nConnection: " + (close ? "close" : "keep-alive") + "\r\n\r\n"));
                        tls.Write(Body);
                        if (close || gets == expected) break;
                    }
                }
                catch (Exception e) when (negative && (e is AuthenticationException || e is IOException)) { }
                if (negative) break;
            }
            return gets;
        }

        private static string Batch(string folder, X509Certificate2 leaf, bool reuse, string host, bool negative, int count)
        {
            using var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
            listener.Start();
            var server = Task.Run(() => Serve(listener, leaf, count, negative));
            var url = new Uri("https://" + host + ":" + ((IPEndPoint)listener.LocalEndpoint).Port + "/file");
            var hash = Convert.ToHexString(SHA256.HashData(Body));
            int reused = 0;
            double elapsed = 0, tls = 0;
            using (var engine = new TransferEngine(TransferVariant.Selective, reuse, false, false, true))
            for (int i = 0; i < count; ++i)
            {
                string file = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".dat");
                try
                {
                    var request = new TransferRequest {
                        Target = url, Pin6 = "::1", Service = "tls", Mode = TransferMode.Strict6, DirectConfirmed = true,
                        Output = file, ExpectedBytes = Body.Length, Sha256 = hash
                    };
                    var clock = Stopwatch.StartNew();
                    var result = engine.Run(request);
                    elapsed += clock.Elapsed.TotalMilliseconds;
                    if (result.Reused) reused++;
                    else tls += Math.Max(0, result.TlsMs);
                    if (negative)
                    {
                        if (result.Success || result.ExitCode != 60 || File.Exists(file))
                            throw new InvalidOperationException("Expected certificate rejection: " + result.Reason);
                    }
                    else if (!result.Success || result.Used != Family.IPv6 || !Body.SequenceEqual(File.ReadAllBytes(file)))
                        throw new InvalidOperationException("TLS transfer failed: " + result.Reason);
                }
                finally { File.Delete(file); }
            }
            if (!server.Wait(10000) || server.Result != (negative ? 0 : count) || reused != (reuse ? count - 1 : 0))
                throw new InvalidOperationException("GET count or reuse mismatch");
            return FormattableString.Invariant($"GETs={server.Result} reused={reused} total_ms={elapsed:F2} tls_ms={tls:F2}");
        }

        public static string Run(string folder)
        {
            RandomNumberGenerator.Fill(Body);
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName("localhost");
            req.CertificateExtensions.Add(san.Build());
            // Windows Schannel needs an addressable server key. Load the PFX
            // from memory without PersistKeySet, dispose it after the test.
            using var created = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
            using var leaf = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
            PlatformTls.Root = leaf;
            var log = new StringBuilder();
            log.AppendLine("IPv6 loopback, .NET " + Environment.Version + ", private trust, TLS 1.2, no session resumption, 128 KiB + SHA-256.");
            log.AppendLine("warmup " + Batch(folder, leaf, false, "localhost", false, 1));
            for (int k = 0; k < 4; k++)
            foreach (bool reuse in new[] { k % 2 == 0, k % 2 != 0 })
                log.AppendLine("pair=" + (k+1) + " pool=" + reuse + " " + Batch(folder, leaf, reuse, "localhost", false, 10));
            log.AppendLine("PASS name mismatch " + Batch(folder, leaf, true, "wrong.invalid", true, 1));
            using var other = RSA.Create(2048);
            var alt = new CertificateRequest("CN=unrelated", other, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var unrelated = alt.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-2), DateTimeOffset.UtcNow.AddMinutes(5));
            PlatformTls.Root = unrelated;
            log.AppendLine("PASS untrusted issuer " + Batch(folder, leaf, true, "localhost", true, 1));
            return log.ToString().TrimEnd();
        }
    }
}
