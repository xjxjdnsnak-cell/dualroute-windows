using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;

namespace DualRoute
{
    internal struct Traffic
    {
        public long Received4, Sent4, Received6, Sent6;
        public long Udp4, Udp6;
        public long Total4 { get { return Received4 + Sent4; } }
        public long Total6 { get { return Received6 + Sent6; } }

        public void Add(Traffic value)
        {
            Received4 += value.Received4;
            Sent4 += value.Sent4;
            Received6 += value.Received6;
            Sent6 += value.Sent6;
            Udp4 += value.Udp4;
            Udp6 += value.Udp6;
        }

        internal void Count(int id, bool ipv6, long size)
        {
            bool receive = (id & 1) != 0;
            bool udp = id >= 42;
            if (ipv6)
            {
                if (receive) Received6 += size; else Sent6 += size;
                if (udp) Udp6 += size;
            }
            else
            {
                if (receive) Received4 += size; else Sent4 += size;
                if (udp) Udp4 += size;
            }
        }

        public static string Bytes(double value)
        {
            if (value < 1024) return Math.Ceiling(value) + " B";
            if (value < 1048576) return (value / 1024).ToString("0.#") + " KB";
            if (value < 1073741824) return (value / 1048576).ToString("0.##") + " MB";
            return (value / 1073741824).ToString("0.##") + " GB";
        }
    }

    // Consume only the send/receive metadata from Microsoft-Windows-Kernel-Network.
    // No ETL file, payload capture, remote endpoint log or persistent system setting.
    internal sealed class TrafficMonitor : IDisposable
    {
        private static readonly Guid Network = new Guid("7dd42a49-5329-4832-8dfd-43d979153a88");
        private readonly object gate = new object();
        private readonly Dictionary<int, string> owners = new Dictionary<int, string>();
        private readonly HashSet<string> watched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Traffic> sample = new Dictionary<string, Traffic>(StringComparer.OrdinalIgnoreCase);
        private readonly EventCallback callback;
        private readonly bool includeLoopback;
        private readonly Thread reader;
        private long since;
        private ulong session;
        private ulong consumer = UInt64.MaxValue;
        private volatile bool stopped;
        public bool Incomplete { get; private set; }

        public TrafficMonitor(IEnumerable<string> paths, bool includeLoopback = false, bool trial = false)
        {
            this.includeLoopback = includeLoopback;
            Reset(paths);
            callback = OnEvent;
            string name;
            using (var user = WindowsIdentity.GetCurrent()) name = "DualRoute." + (trial ? "Trial." : "Traffic.") + user.User.Value;
            var props = Properties.Create();
            props.ClientContext = 1; // QPC. ProcessTrace converts timestamps to FILETIME.
            props.Flags = 0x20000; // WNODE_FLAG_TRACED_GUID
            props.Mode = 0x100; // EVENT_TRACE_REAL_TIME_MODE
            props.BufferSize = 64;
            props.FlushTimer = 1;
            Check(StartTraceW(out session, name, ref props));
            try
            {
                var provider = Network;
                Check(EnableTraceEx2(session, ref provider, 1, 5, 0x30, 0, 0, IntPtr.Zero));
                var log = new LogFile
                {
                    LoggerName = Marshal.StringToHGlobalUni(name),
                    Mode = 0x10000100, // EVENT_RECORD | REAL_TIME
                    Callback = Marshal.GetFunctionPointerForDelegate(callback)
                };
                try
                {
                    consumer = OpenTraceW(ref log);
                    if (consumer == UInt64.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                finally { Marshal.FreeHGlobal(log.LoggerName); }
                reader = new Thread(Consume) { IsBackground = true, Name = "DualRoute traffic" };
                reader.Start();
            }
            catch { Dispose(); throw; }
        }

        public void Reset(IEnumerable<string> paths)
        {
            lock (gate)
            {
                watched.Clear();
                watched.UnionWith(paths);
                owners.Clear();
                sample.Clear();
                // Reject buffered events that predate a policy change or a manual reset.
                since = DateTime.UtcNow.ToFileTimeUtc();
            }
        }

        private void Consume()
        {
            ulong handle = consumer;
            ProcessTrace(ref handle, 1, IntPtr.Zero, IntPtr.Zero);
            stopped = true;
        }

        private void OnEvent(ref EventRecord record)
        {
            if (record.Provider != Network || record.Version != 0) return;
            int id = record.Id;
            if (id != 10 && id != 11 && id != 26 && id != 27 && id != 42 && id != 43 && id != 58 && id != 59) return;
            bool ipv6 = (id & 16) != 0;
            if (record.Length < (ipv6 ? 40 : 16) || record.Data == IntPtr.Zero) return;
            int pid = Marshal.ReadInt32(record.Data);
            long size = (uint)Marshal.ReadInt32(record.Data, 4);
            if (pid <= 0 || size == 0) return;
            lock (gate)
            {
                if (record.Timestamp < since) return;
                string path;
                if (!owners.TryGetValue(pid, out path))
                {
                    long created;
                    path = ProcessNetwork.ImagePath(pid, out created, true);
                    if (created > record.Timestamp) return; // PID reused before delivery
                    if (path == null || !watched.Contains(path)) path = null;
                    owners[pid] = path;
                }
                if (path == null) return;

                // The first two endpoints follow the PID and size. Test both, so
                // receive events work regardless of the provider's endpoint order.
                int address = 8;
                if (ipv6 && Mapped(record.Data, 8) && Mapped(record.Data, 24))
                {
                    ipv6 = false;
                    address = 20;
                }
                if (!includeLoopback)
                {
                    if (ipv6 && (Loop6(record.Data, 8) || Loop6(record.Data, 24))) return;
                    if (!ipv6 && (Marshal.ReadByte(record.Data, address) == 127 ||
                        Marshal.ReadByte(record.Data, address == 8 ? 12 : 36) == 127)) return;
                }

                Traffic value;
                sample.TryGetValue(path, out value);
                value.Count(id, ipv6, size);
                sample[path] = value;
            }
        }

        private static bool Mapped(IntPtr data, int offset)
        {
            return Marshal.ReadInt64(data, offset) == 0 && Marshal.ReadInt32(data, offset + 8) == unchecked((int)0xFFFF0000);
        }

        private static bool Loop6(IntPtr data, int offset)
        {
            return Marshal.ReadInt64(data, offset) == 0 && Marshal.ReadInt64(data, offset + 8) == 0x0100000000000000L;
        }

        public Dictionary<string, Traffic> Take()
        {
            if (stopped) throw new InvalidOperationException("系统流量监测已停止，请重新开启。");
            var status = Properties.Create();
            Check(ControlTraceW(session, null, ref status, 0));
            Incomplete = status.EventsLost != 0 || status.BuffersLost != 0;
            lock (gate)
            {
                var values = new Dictionary<string, Traffic>(sample, StringComparer.OrdinalIgnoreCase);
                owners.Clear();
                sample.Clear();
                return values;
            }
        }

        public void Dispose()
        {
            if (session == 0) return;
            var props = Properties.Create();
            ControlTraceW(session, null, ref props, 1);
            session = 0;
            if (consumer != UInt64.MaxValue) CloseTrace(consumer);
            if (reader != null && reader.IsAlive) reader.Join(1500);
            GC.KeepAlive(callback);
        }

        private static void Check(uint result)
        {
            if (result != 0) throw new Win32Exception((int)result);
        }

        // Offsets from the x64 Windows SDK evntrace.h and evntcons.h. Reserve
        // another 2048 bytes after EVENT_TRACE_PROPERTIES for the session name.
        [StructLayout(LayoutKind.Explicit, Size = 2168)]
        private struct Properties
        {
            [FieldOffset(0)] public uint Size;
            [FieldOffset(40)] public uint ClientContext;
            [FieldOffset(44)] public uint Flags;
            [FieldOffset(48)] public uint BufferSize;
            [FieldOffset(64)] public uint Mode;
            [FieldOffset(68)] public uint FlushTimer;
            [FieldOffset(88)] public uint EventsLost;
            [FieldOffset(100)] public uint BuffersLost;
            [FieldOffset(116)] public uint NameOffset;
            public static Properties Create() { return new Properties { Size = 2168, NameOffset = 120 }; }
        }

        [StructLayout(LayoutKind.Explicit, Size = 448)]
        private struct LogFile
        {
            [FieldOffset(8)] public IntPtr LoggerName;
            [FieldOffset(28)] public uint Mode;
            [FieldOffset(424)] public IntPtr Callback;
        }

        [StructLayout(LayoutKind.Explicit, Size = 112)]
        private struct EventRecord
        {
            [FieldOffset(16)] public long Timestamp;
            [FieldOffset(24)] public Guid Provider;
            [FieldOffset(40)] public ushort Id;
            [FieldOffset(42)] public byte Version;
            [FieldOffset(86)] public ushort Length;
            [FieldOffset(96)] public IntPtr Data;
        }

        private delegate void EventCallback(ref EventRecord record);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint StartTraceW(out ulong handle, string name, ref Properties properties);
        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern uint EnableTraceEx2(ulong handle, ref Guid provider, uint control, byte level,
            ulong any, ulong all, uint timeout, IntPtr parameters);
        [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern ulong OpenTraceW(ref LogFile log);
        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern uint ProcessTrace(ref ulong handle, uint count, IntPtr start, IntPtr end);
        [DllImport("advapi32.dll", ExactSpelling = true)]
        private static extern uint CloseTrace(ulong handle);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint ControlTraceW(ulong handle, string name, ref Properties properties, uint control);
    }
}
