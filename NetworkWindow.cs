using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DualRoute
{
    // Only for an explicit performance GET with both families authorized.
    // The engine gate serializes Read/Dispose. Never cache DNS answers, grants,
    // reservations, proxy settings or the allowed IP list.
    internal sealed class NetworkWindow : IDisposable
    {
        private readonly Stopwatch age = new Stopwatch();
        private readonly List<RegistryKey> watched = new List<RegistryKey>();
        private ManualResetEvent dirty;
        private string[] routes;
        private ObservationContext proxy, baseline;
        private int epoch;
        private bool unavailable;

        [DllImport("advapi32.dll")]
        private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, bool subtree,
            uint filter, SafeWaitHandle signal, bool asynchronous);

        private bool Subscribe()
        {
            dirty = new ManualResetEvent(false);
            foreach (string service in new[] { "Tcpip", "Tcpip6", "Dnscache" })
            {
                var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + service + @"\Parameters");
                if (key == null) return false;
                watched.Add(key);
                // THREAD_AGNOSTIC (Windows 8+), NAME, LAST_SET. One shot.
                if (RegNotifyChangeKeyValue(key.Handle, true, 0x10000005, dirty.SafeWaitHandle, true) != 0)
                    return false;
            }
            return true;
        }

        internal static bool CanReuse(int previous, int current, long milliseconds, bool signalled,
            bool tablesMatch, bool proxyMatches)
        {
            return previous == current && milliseconds >= 0 && milliseconds < 5000 &&
                !signalled && tablesMatch && proxyMatches;
        }

        internal ObservationContext Read(int revision, out bool hit, out bool changed)
        {
            hit = changed = false;
            if (unavailable) return ObservationContext.Read(true);
            try
            {
                if (dirty != null && dirty.WaitOne(0))
                {
                    Dispose();
                    changed = true;
                }
                if (dirty == null && !Subscribe()) throw new InvalidOperationException();
                var now = LiveTables();
                var currentProxy = ObservationContext.WithProxy(new List<string>());
                bool sameRoutes = routes != null && now.SequenceEqual(routes);
                bool sameProxy = currentProxy.Known && currentProxy.Matches(proxy);
                if (baseline != null && baseline.Known && CanReuse(epoch, revision, age.ElapsedMilliseconds,
                    dirty.WaitOne(0), sameRoutes, sameProxy))
                {
                    hit = true;
                    return baseline;
                }
                changed |= baseline != null && (!sameRoutes || !sameProxy || epoch != revision);
                age.Restart();
                var full = ObservationContext.Read(true);
                if (!full.Known || !currentProxy.Known || dirty.WaitOne(0))
                {
                    Dispose();
                    changed = true;
                    return new ObservationContext(0, false, false);
                }
                epoch = revision;
                routes = now;
                proxy = currentProxy;
                baseline = full;
                return full;
            }
            catch (Exception)
            {
                Dispose();
                unavailable = changed = true;
                return ObservationContext.Read(true);
            }
        }

        public void Dispose()
        {
            foreach (var key in watched) key.Dispose();
            watched.Clear();
            if (dirty != null) dirty.Dispose();
            dirty = null;
            proxy = baseline = null;
            routes = null;
            age.Reset();
        }

        [DllImport("iphlpapi.dll")] private static extern uint GetUnicastIpAddressTable(ushort family, out IntPtr table);
        [DllImport("iphlpapi.dll")] private static extern uint GetIpForwardTable2(ushort family, out IntPtr table);
        [DllImport("iphlpapi.dll")] private static extern void FreeMibTable(IntPtr table);

        // Windows x64 netioapi.h. Both tables start with a count and four
        // alignment bytes. Ignore age, lifetime counters and alignment padding.
        private static string[] LiveTables()
        {
            if (IntPtr.Size != 8) throw new PlatformNotSupportedException();
            var parts = new List<string>();
            ReadTable(parts, false);
            ReadTable(parts, true);
            parts.Sort(StringComparer.Ordinal);
            return parts.ToArray();
        }

        private static string Address(IntPtr p, int offset)
        {
            int family = Marshal.ReadInt16(p, offset);
            if (family == 2) return "4/" + Marshal.ReadInt32(p, offset + 4);
            if (family != 23) throw new InvalidOperationException();
            return "6/" + Marshal.ReadInt64(p, offset + 8) + "/" + Marshal.ReadInt64(p, offset + 16) +
                "/" + Marshal.ReadInt32(p, offset + 24);
        }

        private static void ReadTable(List<string> parts, bool forwarding)
        {
            IntPtr table;
            uint status = forwarding ? GetIpForwardTable2(0, out table) : GetUnicastIpAddressTable(0, out table);
            if (status != 0 || table == IntPtr.Zero) throw new InvalidOperationException();
            try
            {
                int count = Marshal.ReadInt32(table);
                if (count < 1 || count > 4096) throw new InvalidOperationException();
                for (int i = 0; i < count; i++)
                {
                    var row = IntPtr.Add(table, 8 + i * (forwarding ? 104 : 80));
                    // MIB_IPFORWARD_ROW2: LUID, destination, prefix length, next hop, metric.
                    if (forwarding)
                        parts.Add("r/" + Marshal.ReadInt64(row) + "/" + Address(row, 12) + "/" +
                            Marshal.ReadByte(row, 40) + "/" + Address(row, 44) + "/" + Marshal.ReadInt32(row, 84));
                    // MIB_UNICASTIPADDRESS_ROW: LUID, address, prefix, skip-as-source and DAD state.
                    else
                        parts.Add("u/" + Marshal.ReadInt64(row, 32) + "/" + Address(row, 0) + "/" +
                            Marshal.ReadByte(row, 60) + "/" + Marshal.ReadByte(row, 61) + "/" + Marshal.ReadInt32(row, 64));
                }
            }
            finally { FreeMibTable(table); }
        }
    }
}
