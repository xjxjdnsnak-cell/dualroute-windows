using System;
using System.Net;

namespace DualRoute
{
    internal static class DnsTests
    {
        private static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException("DNS evidence: " + message);
        }

        public static void Run()
        {
            var v4 = IPAddress.Parse("192.0.2.4");
            var v6 = IPAddress.Parse("2001:db8::6");
            var both = IPAddress.Parse("192.0.2.5");
            var other = IPAddress.Parse("2001:db8::5");
            var peers = new[] { new IPEndPoint(v4, 443), new IPEndPoint(v6, 443),
                new IPEndPoint(both, 443), new IPEndPoint(both, 443), new IPEndPoint(both, 80) };
            var login = new DnsAnswer("login.test", v4, 90);
            var update = new DnsAnswer("update.test", v6, 90);
            var service = new DnsAnswer("cdn.test", both, 90);
            var alternative = new DnsAnswer("CDN.TEST.", other, 8);
            var mixed = DnsEvidence.Classify(peers, new[] { login, update, service, alternative }, 1);
            Check(mixed.Mixed && mixed.Summary.Contains("仅见 A 1，仅见 AAAA 1，两者都有 2"),
                "service counts include other family answers and distinct ports");
            Check(mixed.LifetimeSeconds == 7, "shortest relevant answer limits evidence");
            Check(!mixed.Summary.Contains(".test") && !mixed.Summary.Contains("192.0.") && !mixed.Summary.Contains("2001:"),
                "summary contains no names or addresses");

            var alias = new DnsAnswer("shared.test", v6, 90);
            var shared = DnsEvidence.Classify(peers, new[] { login, update, alias }, 0);
            Check(!shared.Mixed && shared.Summary.Contains("共享地址 1") && shared.Summary.Contains("未匹配 2"),
                "shared and unmatched IPs do not establish dependencies");
            Check(shared.LifetimeSeconds == 30, "long answer capped");
            var changed = DnsEvidence.Classify(peers, new[] { login, new DnsAnswer("LOGIN.test.", v6, 20) }, 0);
            Check(!changed.Mixed && changed.Summary.Contains("两者都有 1"), "new cache replaces old mapping");
            var expired = DnsEvidence.Classify(peers, new[] { login, new DnsAnswer("old.test", v6, 1) }, 1);
            Check(!expired.Mixed && expired.Summary.Contains("未匹配 3"), "expired answer cannot establish a mixed dependency");
            var partial = DnsEvidence.Classify(peers, null, 0);
            Check(!partial.Mixed && partial.Summary.Contains("未归类"), "incomplete cache unavailable");
            Check(!DnsEvidence.Read(new IPEndPoint[0]).Mixed, "no TCP peers need no cache query");
        }
    }
}
