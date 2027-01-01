using System;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Security;
using Microsoft.Win32;

namespace DualRoute
{
    internal static class ProgramStamp
    {
        public static string Read(string path)
        {
            try
            {
                var file = new FileInfo(path);
                return !file.Exists ? null : file.CreationTimeUtc.Ticks + "/" + file.LastWriteTimeUtc.Ticks + "/" + file.Length;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (SecurityException) { return null; }
        }
    }

    // Short-lived change detector, not a network identity. Never log adapter, proxy or DNS values.
    internal sealed class ObservationContext
    {
        public readonly bool Proxy, Known;
        private readonly int signature;

        internal ObservationContext(int signature, bool proxy, bool known = true)
        {
            this.signature = signature;
            Proxy = proxy;
            Known = known;
        }

        public bool Matches(ObservationContext other)
        {
            return other != null && other.Known == Known && other.Proxy == Proxy && other.signature == signature;
        }

        public static ObservationContext Read()
        {
            return Read(false);
        }

        internal static ObservationContext Read(bool direct)
        {
            try
            {
                var parts = direct ? AdapterSnapshot.Read() : NetworkInterface.GetAllNetworkInterfaces()
                    .Where(item => item.OperationalStatus == OperationalStatus.Up && item.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    .Select(item =>
                    {
                        var ip = item.GetIPProperties();
                        return item.Id + "/" + String.Join(",", ip.UnicastAddresses.Select(a => a.Address.ToString()).OrderBy(a => a))
                            + "/" + String.Join(",", ip.GatewayAddresses.Select(a => a.Address)) + "/" + String.Join(",", ip.DnsAddresses);
                    }).OrderBy(value => value).ToList();
                return WithProxy(parts);
            }
            catch (Exception) { return direct ? Read(false) : new ObservationContext(0, false, false); }
        }

        internal static ObservationContext WithProxy(System.Collections.Generic.List<string> parts)
        {
            bool proxy = false;
            using (var settings = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
            {
                if (settings == null) return new ObservationContext(0, false, false);
                var script = settings.GetValue("AutoConfigURL") as string;
                proxy = !Object.Equals(settings.GetValue("ProxyEnable", 0), 0) || !String.IsNullOrWhiteSpace(script);
                parts.Add(script);
                parts.Add(settings.GetValue("ProxyServer") as string);
                parts.Add(settings.GetValue("ProxyOverride") as string);
                using (var connections = settings.OpenSubKey("Connections"))
                {
                    var config = connections == null ? null : connections.GetValue("DefaultConnectionSettings") as byte[];
                    if (config != null) parts.Add(Convert.ToBase64String(config));
                }
            }
            foreach (string name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" })
            {
                string value = Environment.GetEnvironmentVariable(name);
                if (!String.IsNullOrWhiteSpace(value)) proxy = true;
                parts.Add(value);
            }
            return new ObservationContext(String.Join("|", parts).GetHashCode(), proxy);
        }
    }
}
