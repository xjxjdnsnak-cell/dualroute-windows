using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;

namespace DualRoute
{
    // Windows x64 IP_ADAPTER_ADDRESSES_LH through FirstGatewayAddress.
    // Read the same fields as ObservationContext without per-adapter metadata
    // queries. NetworkWindow controls when an authorized performance task
    // may use a previous full snapshot after checking current network state.
    internal static class AdapterSnapshot
    {
        [StructLayout(LayoutKind.Explicit, Size = 216)]
        private struct Adapter
        {
            [FieldOffset(0)] public uint Length;
            [FieldOffset(8)] public IntPtr Next;
            [FieldOffset(16)] public IntPtr Name;
            [FieldOffset(24)] public IntPtr Unicast;
            [FieldOffset(48)] public IntPtr Dns;
            [FieldOffset(100)] public uint Type;
            [FieldOffset(104)] public uint Status;
            [FieldOffset(208)] public IntPtr Gateways;
        }

        // Common prefix of IP_ADAPTER_{UNICAST,DNS_SERVER,GATEWAY}_ADDRESS.
        [StructLayout(LayoutKind.Sequential)]
        private struct Address
        {
            public uint Length, Flags;
            public IntPtr Next, SocketAddress;
            public int Size;
        }

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern uint GetAdaptersAddresses(uint family, uint flags, IntPtr reserved, IntPtr data, ref uint size);

        private static IEnumerable<string> Addresses(IntPtr node)
        {
            while (node != IntPtr.Zero)
            {
                var a = (Address)Marshal.PtrToStructure(node, typeof(Address));
                if (a.Length < 32 || a.Size < 16 || a.SocketAddress == IntPtr.Zero) throw new InvalidOperationException();
                short family = Marshal.ReadInt16(a.SocketAddress);
                bool v6 = family == 23; // AF_INET6
                if (v6 ? a.Size < 28 : family != 2) throw new InvalidOperationException();
                var bytes = new byte[v6 ? 16 : 4];
                Marshal.Copy(IntPtr.Add(a.SocketAddress, v6 ? 8 : 4), bytes, 0, bytes.Length);
                yield return (v6 ? new IPAddress(bytes, (uint)Marshal.ReadInt32(a.SocketAddress, 24)) :
                    new IPAddress(bytes)).ToString();
                node = a.Next;
            }
        }

        internal static List<string> Read()
        {
            if (IntPtr.Size != 8) throw new PlatformNotSupportedException();
            const uint flags = 2 | 4 | 32 | 128; // omit anycast, multicast and friendly names, include gateways
            uint size = 32768;
            for (int i = 0; i < 3 && size <= 4194304; i++)
            {
                IntPtr buffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    uint status = GetAdaptersAddresses(0, flags, IntPtr.Zero, buffer, ref size);
                    if (status == 111) continue; // ERROR_BUFFER_OVERFLOW, size now holds the requirement
                    if (status != 0) break;
                    var parts = new List<string>();
                    for (var p = buffer; p != IntPtr.Zero;)
                    {
                        if (Marshal.ReadInt32(p) < 216) throw new InvalidOperationException();
                        var a = (Adapter)Marshal.PtrToStructure(p, typeof(Adapter));
                        if (a.Status == 1 && a.Type != 24) // Up, not software loopback
                            parts.Add(Marshal.PtrToStringAnsi(a.Name) + "/" +
                                String.Join(",", Addresses(a.Unicast).OrderBy(s => s)) + "/" +
                                String.Join(",", Addresses(a.Gateways)) + "/" + String.Join(",", Addresses(a.Dns)));
                        p = a.Next;
                    }
                    parts.Sort();
                    return parts;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            throw new InvalidOperationException("无法读取当前网络环境。");
        }
    }
}
