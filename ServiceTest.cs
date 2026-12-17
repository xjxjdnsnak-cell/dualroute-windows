using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace DualRoute
{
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
            try
            {
                using (var query = new ManagementObjectSearcher(@"root\StandardCimv2",
                    "SELECT Entry, Data FROM MSFT_DNSClientCache WHERE Type=1 OR Type=28"))
                {
                    query.Options.Timeout = TimeSpan.FromSeconds(2);
                    using (var entries = query.Get())
                    foreach (ManagementBaseObject entry in entries)
                    {
                        IPAddress ip;
                        if (!IPAddress.TryParse(entry["Data"] as string, out ip)) continue;
                        string host = entry["Entry"] as string;
                        if (String.IsNullOrEmpty(host) || Uri.CheckHostName(host) != UriHostNameType.Dns) continue;
                        foreach (var item in active.Where(endpoint => endpoint.Address.Equals(ip)))
                            targets.Add(new ServiceTarget(host, item.Port, "按应用对端与 DNS 缓存推测，请核对域名。"));
                    }
                }
            }
            catch (ManagementException) { }
            catch (UnauthorizedAccessException) { }
            catch (System.Runtime.InteropServices.COMException) { }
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
