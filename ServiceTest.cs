using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace DualRoute
{
    // Keep the raw cache only for the duration of a single lookup. A partial
    // scan could make a shared address appear unique, so never return a prefix.
    internal sealed class DnsAnswer
    {
        public readonly string Host;
        public readonly IPAddress Address;
        public readonly uint Ttl;

        public DnsAnswer(string host, IPAddress address, uint ttl)
        {
            Host = host.TrimEnd('.');
            Address = address;
            Ttl = ttl;
        }

        internal static List<DnsAnswer> ReadCache()
        {
            var answers = new List<DnsAnswer>();
            var watch = Stopwatch.StartNew();
            int scanned = 0;
            try
            {
                using (var query = new ManagementObjectSearcher(@"root\StandardCimv2",
                    "SELECT Entry, Data, TimeToLive FROM MSFT_DNSClientCache WHERE (Type=1 OR Type=28) AND Status=0 AND Section=1"))
                {
                    query.Options.Timeout = TimeSpan.FromSeconds(2);
                    query.Options.Rewindable = false;
                    using (var entries = query.Get())
                    foreach (ManagementBaseObject entry in entries)
                    using (entry)
                    {
                        if (++scanned > 4096 || watch.ElapsedMilliseconds >= 2000) return null;
                        var host = entry["Entry"] as string;
                        var ttl = Convert.ToUInt32(entry["TimeToLive"]);
                        IPAddress ip;
                        if (ttl == 0 || Uri.CheckHostName(host) != UriHostNameType.Dns ||
                            !IPAddress.TryParse(entry["Data"] as string, out ip) || ip.IsIPv4MappedToIPv6) continue;
                        answers.Add(new DnsAnswer(host, ip, ttl));
                    }
                }
                return watch.ElapsedMilliseconds >= 2000 ? null : answers;
            }
            catch (ManagementException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (System.Runtime.InteropServices.COMException) { return null; }
        }
    }

    internal sealed class DnsEvidence
    {
        public string Summary;
        public bool Mixed;
        public int LifetimeSeconds;

        public static DnsEvidence Read(IEnumerable<IPEndPoint> endpoints)
        {
            var peers = endpoints.Distinct().Take(257).ToArray();
            if (peers.Length == 0) return Unknown("暂无 TCP 对端可核对 DNS。");
            if (peers.Length > 256) return Unknown("TCP 对端过多，本次跳过 DNS 归类。");
            var watch = Stopwatch.StartNew();
            var answers = DnsAnswer.ReadCache();
            return Classify(peers, answers, (int)Math.Ceiling(watch.Elapsed.TotalSeconds));
        }

        private static DnsEvidence Unknown(string message)
        {
            return new DnsEvidence { Summary = message, LifetimeSeconds = 5 };
        }

        // Only unique IP -> name matches contribute candidates. Determine
        // their families from all live answers, not just the connected IP.
        internal static DnsEvidence Classify(IEnumerable<IPEndPoint> peers, IEnumerable<DnsAnswer> answers, int elapsed)
        {
            if (answers == null) return Unknown("DNS 缓存不可用或读取不完整，未归类。");
            var live = answers.Where(a => a.Ttl > elapsed).ToList();
            var names = live.ToLookup(a => a.Address, a => a.Host);
            var addresses = live.ToLookup(a => a.Host, StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int four = 0, six = 0, dual = 0, shared = 0, missing = 0, lifetime = 30;
            foreach (var peer in peers.Distinct())
            {
                var matches = names[peer.Address].Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
                if (matches.Length == 0) { missing++; continue; }
                if (matches.Length > 1) { shared++; continue; }
                if (!seen.Add(matches[0] + "|" + peer.Port)) continue;
                var records = addresses[matches[0]];
                bool v4 = records.Any(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
                bool v6 = records.Any(a => a.Address.AddressFamily == AddressFamily.InterNetworkV6);
                if (v4 && v6) dual++;
                else if (v4) four++;
                else six++;
                lifetime = (int)Math.Min(lifetime, records.Min(a => a.Ttl) - elapsed);
            }
            string skipped = (shared > 0 ? "共享地址 " + shared + " 个对端。" : "") +
                (missing > 0 ? "未匹配 " + missing + " 个对端。" : "");
            if (seen.Count == 0) return Unknown("DNS 缓存无可归类候选。" + skipped);
            return new DnsEvidence
            {
                Summary = "DNS 候选（域名和端口）仅见 A " + four + "，仅见 AAAA " + six + "，两者都有 " + dual +
                    "。" + skipped + "缓存可能不全，无法确认服务归属或单栈依赖。",
                Mixed = four > 0 && six > 0,
                LifetimeSeconds = lifetime
            };
        }
    }

    // Only valid for the selected components and the network on which the
    // picker collected the candidate or completed a direct TCP handshake.
    internal sealed class ServiceScope
    {
        private readonly ObservationContext context;
        private readonly string[] paths, stamps;
        private readonly DateTime started = DateTime.UtcNow;

        internal ServiceScope(AppCandidate app)
        {
            context = ObservationContext.Read();
            paths = app.Programs.Select(file => file.Path).ToArray();
            stamps = paths.Select(ProgramStamp.Read).ToArray();
        }

        internal bool Valid()
        {
            return context.Known && context.Matches(ObservationContext.Read()) &&
                !stamps.Contains(null) && stamps.SequenceEqual(paths.Select(ProgramStamp.Read)) &&
                DateTime.UtcNow >= started && DateTime.UtcNow < started.AddSeconds(30);
        }
    }

    internal sealed class ServiceTarget
    {
        public readonly string Host, Source;
        public readonly int Port;

        public ServiceTarget(string host, int port, string source)
        {
            Host = host;
            Port = port;
            Source = source;
        }

        // DNS cache entries can share a CDN address. Offer suggestions for the
        // user to verify, never treat the mapping as proof of the requested host.
        public static List<ServiceTarget> Suggest(AppCandidate app)
        {
            var targets = new List<ServiceTarget>();
            try
            {
                var endpoints = ProcessNetwork.ServiceEndpoints(app.Programs.Select(file => file.Path))
                    .Distinct().OrderByDescending(item => item.Port == 443).ThenByDescending(item => item.Port == 80).Take(16).ToList();
                foreach (var item in endpoints.Where(item => item.Address.AddressFamily == AddressFamily.InterNetworkV6))
                    targets.Add(new ServiceTarget(item.Address.ToString(), item.Port, "来自该应用的 TCP 对端，可修改地址后测试。"));
                if (endpoints.Count != 0) AddCachedNames(endpoints, targets);
            }
            catch (Win32Exception) { }
            catch (InvalidDataException) { }

            if (app.Programs[0].IsNetdiskMain)
                targets.Add(new ServiceTarget("pan.baidu.com", 443, "百度网盘网站，下载服务器可能不同。"));
            if (Path.GetFileName(app.MainPath).Equals("steam.exe", StringComparison.OrdinalIgnoreCase))
                targets.Add(new ServiceTarget("store.steampowered.com", 443, "Steam 商店，游戏下载服务器可能不同。"));
            return targets.GroupBy(item => item.Host + "|" + item.Port, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First()).ToList();
        }

        private static void AddCachedNames(List<IPEndPoint> active, List<ServiceTarget> targets)
        {
            var cache = DnsAnswer.ReadCache();
            if (cache == null) return;
            foreach (var answer in cache)
                foreach (var item in active.Where(endpoint => endpoint.Address.Equals(answer.Address)))
                    targets.Add(new ServiceTarget(answer.Host, item.Port, "按应用对端与 DNS 缓存推测，请核对域名。"));
        }

        public static async Task<string> Test(string host, string portText)
        {
            int port;
            if (!Int32.TryParse(portText, out port) || port < 1 || port > 65535) return "请输入 1 至 65535 的端口。";
            host = host.Trim().Trim('[', ']');
            IPAddress literal;
            IPAddress[] addresses;
            if (IPAddress.TryParse(host, out literal)) addresses = new[] { literal };
            else
            {
                if (host.Length > 253 || Uri.CheckHostName(host) != UriHostNameType.Dns) return "请输入服务域名或 IPv6 地址，不含网址路径。";
                try
                {
                    var dns = Dns.GetHostAddressesAsync(host);
                    if (await Task.WhenAny(dns, Task.Delay(3500)) != dns)
                    {
                        Observe(dns);
                        return "域名解析超时，暂时无法判断。";
                    }
                    addresses = await dns;
                }
                catch (SocketException) { return "未能解析域名，请检查地址或 DNS。"; }
                catch (ArgumentException) { return "域名格式无效，请核对地址。"; }
            }
            var v6 = addresses.Where(ip => ip.AddressFamily == AddressFamily.InterNetworkV6 && !ip.IsIPv4MappedToIPv6 &&
                !ip.Equals(IPAddress.IPv6Any) && !ip.IsIPv6Multicast).Distinct().Take(3).ToArray();
            if (v6.Length == 0) return "未找到 IPv6 地址。仅用 IPv6 可能无法访问此服务。";
            var times = await Task.WhenAll(v6.Select(ip => NetworkProbe.Connect(ip, port, 2600)));
            var best = times.Min();
            return best.HasValue ? "IPv6 握手成功 · " + best + " ms。仅验证此 TCP 服务。"
                : "有 IPv6 地址，但本次未连通。请检查端口或试用后再决定。";
        }

        private static void Observe(Task task)
        {
            task.ContinueWith(failed => GC.KeepAlive(failed.Exception), TaskContinuationOptions.OnlyOnFaulted);
        }
    }
}
