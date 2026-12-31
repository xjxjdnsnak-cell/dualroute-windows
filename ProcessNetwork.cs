using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Microsoft.Win32.SafeHandles;

namespace DualRoute
{
    internal static class ProcessNetwork
    {
        public sealed class TcpCounts
        {
            public int V4;
            public int V6;
            public int Pending4, Pending6;
            public int Peers;
        }

        public static Dictionary<string, TcpCounts> ReadConnections(IEnumerable<string> paths)
        {
            var counts = paths.ToDictionary(path => path, path => new TcpCounts(), StringComparer.OrdinalIgnoreCase);
            if (counts.Count == 0) return counts;
            var byProcess = new Dictionary<int, TcpCounts>();
            ReadTcpTable(false, byProcess);
            ReadTcpTable(true, byProcess);

            foreach (var entry in byProcess)
            {
                string path = ImagePath(entry.Key);
                TcpCounts total;
                if (path != null && counts.TryGetValue(path, out total))
                {
                    total.V4 += entry.Value.V4;
                    total.V6 += entry.Value.V6;
                    total.Pending4 += entry.Value.Pending4;
                    total.Pending6 += entry.Value.Pending6;
                    total.Peers ^= entry.Value.Peers;
                }
            }
            return counts;
        }

        internal static string ImagePath(int id)
        {
            long unused;
            return ImagePath(id, out unused, false);
        }

        internal static string ImagePath(int id, out long created, bool readCreationTime)
        {
            created = 0;
            using (var process = OpenProcess(0x1000, false, id))
            {
                if (process.IsInvalid) return null;
                var path = new StringBuilder(1024);
                int length = path.Capacity;
                if (!QueryFullProcessImageNameW(process, 0, path, ref length))
                {
                    if (Marshal.GetLastWin32Error() != 122) return null;
                    length = path.EnsureCapacity(32768);
                    if (!QueryFullProcessImageNameW(process, 0, path, ref length)) return null;
                }
                if (readCreationTime)
                {
                    long exit, kernel, user;
                    if (!GetProcessTimes(process, out created, out exit, out kernel, out user)) created = 0;
                }
                return path.ToString();
            }
        }

        public static List<IPEndPoint> ServiceEndpoints(IEnumerable<string> paths)
        {
            var selected = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            var matched = new Dictionary<int, bool>();
            var endpoints = new List<IPEndPoint>();
            Action<int, IPAddress, int> collect = (pid, remote, port) =>
            {
                bool include;
                if (!matched.TryGetValue(pid, out include)) matched[pid] = include = selected.Contains(ImagePath(pid));
                if (include && port != 0) endpoints.Add(new IPEndPoint(remote, port));
            };
            ReadTcpTable(true, null, collect);
            ReadTcpTable(false, null, collect);
            return endpoints;
        }

        private static void ReadTcpTable(bool ipv6, Dictionary<int, TcpCounts> counts, Action<int, IPAddress, int> visit = null)
        {
            const int insufficientBuffer = 122;
            const int connectionsWithOwner = 4;
            const int established = 5;
            const int synSent = 3;
            int family = ipv6 ? 23 : 2;
            int size = 0;
            int result = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, connectionsWithOwner, 0);
            for (int attempt = 0; attempt < 4 && result == insufficientBuffer; attempt++)
            {
                int capacity = size;
                IntPtr table = Marshal.AllocHGlobal(capacity);
                try
                {
                    result = GetExtendedTcpTable(table, ref size, false, family, connectionsWithOwner, 0);
                    if (result != 0) continue;
                    // MIB_TCPROW_OWNER_PID and MIB_TCP6ROW_OWNER_PID contain only DWORD-aligned fields.
                    int rowSize = ipv6 ? 56 : 24;
                    int length = Marshal.ReadInt32(table);
                    if (length > (capacity - 4) / rowSize) throw new InvalidDataException("TCP 连接表长度无效。");

                    for (int i = 0; i < length; i++)
                    {
                        var row = IntPtr.Add(table, 4 + rowSize * i);
                        int state = Marshal.ReadInt32(row, ipv6 ? 48 : 0);
                        if (state != established && (state != synSent || visit != null)) continue;
                        var bytes = new byte[ipv6 ? 16 : 4];
                        Marshal.Copy(IntPtr.Add(row, ipv6 ? 24 : 12), bytes, 0, bytes.Length);
                        var remote = new IPAddress(bytes);
                        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
                        if (IPAddress.IsLoopback(remote)) continue;

                        int process = Marshal.ReadInt32(row, ipv6 ? 52 : 20);
                        int port = (ushort)IPAddress.NetworkToHostOrder(Marshal.ReadInt16(row, ipv6 ? 44 : 16));
                        if (visit != null)
                        {
                            visit(process, remote, port);
                            continue;
                        }
                        TcpCounts count;
                        if (!counts.TryGetValue(process, out count)) counts.Add(process, count = new TcpCounts());
                        bool six = remote.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
                        if (state == synSent)
                        {
                            if (six) count.Pending6++; else count.Pending4++;
                            continue;
                        }
                        if (six) count.V6++; else count.V4++;
                        // Only a short-lived change signal for invalidating DNS hints.
                        count.Peers = unchecked(count.Peers + (remote.GetHashCode() * 397 ^ port ^ process));
                    }
                    return;
                }
                finally { Marshal.FreeHGlobal(table); }
            }
            if (result != 0 && !(ipv6 && result == 50)) throw new Win32Exception(result);
        }

        public static BitmapSource ReadIcon(string path)
        {
            var handles = new IntPtr[1];
            if (ExtractIconExW(path, 0, handles, null, 1) != 1 || handles[0] == IntPtr.Zero) return null;
            try
            {
                var image = Imaging.CreateBitmapSourceFromHIcon(handles[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                image.Freeze();
                return image;
            }
            finally { DestroyIcon(handles[0]); }
        }

        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder image, ref int size);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int family, int tableClass, uint reserved);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint ExtractIconExW(string file, int index, [Out] IntPtr[] large, [Out] IntPtr[] small, uint count);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool DestroyIcon(IntPtr icon);
    }
}
