using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DualRoute
{
    internal sealed class WfpException : Exception
    {
        public uint Code { get; private set; }

        public WfpException(string operation, uint code)
            : base(Describe(operation, code)) { Code = code; }

        private static string Describe(string operation, uint code)
        {
            if (code == 5 || code == 0x80070005) return "Windows 拒绝写入网络规则，请用管理员身份启用。";
            if (code == 0x80320009) return "另一实例正在使用规则，请先暂停或退出该实例。";
            return operation + "失败（0x" + code.ToString("X8") + "）。";
        }
    }

    internal interface IRuleSession : IDisposable
    {
        bool ClosedCleanly { get; }
        void Apply(Dictionary<string, Family> rules);
    }

    internal sealed class WfpSession : IRuleSession
    {
        private static readonly Guid ProductSublayer = new Guid("62cf0372-5bb3-4088-8e27-4b1316e18ade");
        private static readonly Guid Connect4 = new Guid("c38d57d1-05a7-4c33-904f-7fbceee60e82");
        private static readonly Guid Connect6 = new Guid("4a72393b-319f-44bc-84c3-ba54dcb3b6b4");
        private static readonly Guid AppIdField = new Guid("d78e1e87-8644-4ea5-9437-d809ecefc971");
        private static readonly Guid FlagsField = new Guid("632ce23b-5167-435c-86d7-e903684aa80c");
        private static readonly Guid RemoteAddressField = new Guid("b235ae9a-1d64-49b8-a44c-5ff3d9095045");
        private static readonly byte[] V4MappedPrefix = IPAddress.Parse("::ffff:0:0").GetAddressBytes();
        private static readonly int ConditionSize = Marshal.SizeOf(typeof(Native.Condition));

        private sealed class InstalledRule
        {
            public readonly Family Family;
            public readonly ulong[] Filters;

            public InstalledRule(Family family, params ulong[] filters)
            {
                Family = family;
                Filters = filters;
            }
        }

        private readonly Native.EngineHandle engine;
        private Guid sublayer;
        private readonly bool includeLoopback;
        private Dictionary<string, InstalledRule> installed = new Dictionary<string, InstalledRule>(StringComparer.OrdinalIgnoreCase);

        public WfpSession() : this(ProductSublayer, false) { }

        internal WfpSession(Guid sublayer, bool includeLoopback)
        {
            this.sublayer = sublayer;
            this.includeLoopback = includeLoopback;

            var session = new Native.Session
            {
                Display = new Native.Display("DualRoute", "Temporary per-application IP family rules"),
                Flags = Native.Dynamic,
                TransactionTimeoutMs = 2500,
            };
            Check("连接 Windows 过滤平台", Native.FwpmEngineOpen0(null, Native.AuthWinnt, IntPtr.Zero, ref session, out engine));

            try
            {
                var data = new Native.Sublayer
                {
                    Key = sublayer,
                    Display = new Native.Display("DualRoute IP family", "Dynamic outbound rules"),
                    Weight = 0x0800,
                };
                Check("开启规则会话", Native.FwpmSubLayerAdd0(engine, ref data, IntPtr.Zero));
            }
            catch
            {
                engine.Dispose();
                throw;
            }
        }

        public void Apply(Dictionary<string, Family> rules)
        {
            var remove = installed.Keys.Where(path => !rules.ContainsKey(path) || rules[path] != installed[path].Family).ToArray();
            var add = rules.Where(rule => !installed.ContainsKey(rule.Key) || installed[rule.Key].Family != rule.Value).ToArray();
            if (remove.Length == 0 && add.Length == 0)
            {
                IntPtr value;
                Check("检查规则会话", Native.FwpmSubLayerGetByKey0(engine, ref sublayer, out value));
                Native.FwpmFreeMemory0(ref value);
                return;
            }

            var next = new Dictionary<string, InstalledRule>(installed, StringComparer.OrdinalIgnoreCase);
            Check("开始更新规则", Native.FwpmTransactionBegin0(engine, 0));
            try
            {
                foreach (string path in remove)
                {
                    foreach (ulong filter in installed[path].Filters)
                        Check("移除旧规则", Native.FwpmFilterDeleteById0(engine, filter));
                    next.Remove(path);
                }

                foreach (var rule in add) next.Add(rule.Key, AddRule(rule.Key, rule.Value));
                Check("提交更新", Native.FwpmTransactionCommit0(engine));
                installed = next;
            }
            catch
            {
                Native.FwpmTransactionAbort0(engine);
                throw;
            }
        }

        private InstalledRule AddRule(string path, Family family)
        {
            if (family != Family.IPv4 && family != Family.IPv6) throw new ArgumentOutOfRangeException("family");
            string name = Path.GetFileName(path);
            IntPtr appId = IntPtr.Zero;
            IntPtr addressMask = IntPtr.Zero;
            try
            {
                Check("识别 " + name, Native.FwpmGetAppIdFromFileName0(path, out appId));
                addressMask = Marshal.AllocHGlobal(17);
                Marshal.Copy(V4MappedPrefix, 0, addressMask, 16);
                Marshal.WriteByte(addressMask, 16, 96);

                var conditions = AppConditions(appId, includeLoopback);

                if (family == Family.IPv4)
                {
                    conditions.Add(new Native.Condition(RemoteAddressField, Native.Match.NotEqual, Native.DataType.V6AddressMask, addressMask));
                    return new InstalledRule(family, AddFilter(Connect6, name, conditions));
                }

                ulong ipv4 = AddFilter(Connect4, name, conditions);
                // A dual-mode socket can classify IPv4 traffic at the IPv6 layer.
                conditions.Add(new Native.Condition(RemoteAddressField, Native.Match.Equal, Native.DataType.V6AddressMask, addressMask));
                return new InstalledRule(family, ipv4, AddFilter(Connect6, name, conditions));
            }
            finally
            {
                if (appId != IntPtr.Zero) Native.FwpmFreeMemory0(ref appId);
                if (addressMask != IntPtr.Zero) Marshal.FreeHGlobal(addressMask);
            }
        }

        internal static List<Native.Condition> AppConditions(IntPtr appId, bool includeLoopback)
        {
            var conditions = new List<Native.Condition>
            {
                new Native.Condition(AppIdField, Native.Match.Equal, Native.DataType.ByteBlob, appId),
            };
            // A policy change reauthorizes existing outbound flows on the next packet.
            // Exempting reauthorization here would leave the previous family usable.
            if (!includeLoopback)
                conditions.Add(new Native.Condition(FlagsField, Native.Match.FlagsNoneSet, Native.DataType.UInt32, new IntPtr(Native.IsLoopback)));
            return conditions;
        }

        private ulong AddFilter(Guid layer, string name, List<Native.Condition> conditions)
        {
            IntPtr data = Marshal.AllocHGlobal(checked(ConditionSize * conditions.Count));
            try
            {
                for (int i = 0; i < conditions.Count; i++)
                    Marshal.StructureToPtr(conditions[i], IntPtr.Add(data, i * ConditionSize), false);

                var filter = new Native.Filter
                {
                    Display = new Native.Display("DualRoute • " + name, "Outbound IP family policy"),
                    Layer = layer,
                    Sublayer = sublayer,
                    Count = (uint)conditions.Count,
                    Conditions = data,
                    Action = new Native.Action { Type = Native.Block },
                };
                ulong id;
                Check("设置 " + name + " 的规则", Native.FwpmFilterAdd0(engine, ref filter, IntPtr.Zero, out id));
                return id;
            }
            finally { Marshal.FreeHGlobal(data); }
        }

        private static void Check(string operation, uint result)
        {
            if (result != 0) throw new WfpException(operation, result);
        }

        public bool ClosedCleanly { get { return engine.ClosedCleanly; } }
        public void Dispose() { engine.Dispose(); }
    }

    internal static class Native
    {
        public const uint AuthWinnt = 10;
        public const uint Dynamic = 1;
        public const uint Block = 0x1001;
        public const uint IsLoopback = 1;

        public enum Match : uint { Equal = 0, FlagsNoneSet = 8, NotEqual = 10 }
        public enum DataType : uint { Empty = 0, UInt32 = 3, ByteBlob = 12, V6AddressMask = 0x101 }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct Display
        {
            public string Name;
            public string Description;
            public Display(string name, string description) { Name = name; Description = description; }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Session
        {
            public Guid Key;
            public Display Display;
            public uint Flags;
            public uint TransactionTimeoutMs;
            public uint ProcessId;
            public IntPtr Sid;
            public IntPtr Username;
            public int KernelMode;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Blob
        {
            public uint Size;
            public IntPtr Data;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Sublayer
        {
            public Guid Key;
            public Display Display;
            public uint Flags;
            public IntPtr Provider;
            public Blob ProviderData;
            public ushort Weight;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Value
        {
            public DataType Type;
            public IntPtr Data;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Condition
        {
            public Guid Key;
            public Match Match;
            public Value Value;

            public Condition(Guid key, Match match, DataType type, IntPtr data)
            {
                Key = key;
                Match = match;
                Value = new Value { Type = type, Data = data };
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Action
        {
            public uint Type;
            public Guid FilterOrCallout;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct Context
        {
            [FieldOffset(0)] public ulong Raw;
            [FieldOffset(0)] public Guid ProviderKey;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Filter
        {
            public Guid Key;
            public Display Display;
            public uint Flags;
            public IntPtr Provider;
            public Blob ProviderData;
            public Guid Layer;
            public Guid Sublayer;
            public Value Weight;
            public uint Count;
            public IntPtr Conditions;
            public Action Action;
            public Context Context;
            public IntPtr Reserved;
            public ulong Id;
            public Value EffectiveWeight;
        }

        public sealed class EngineHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public EngineHandle() : base(true) { }
            public bool ClosedCleanly { get; private set; }
            protected override bool ReleaseHandle()
            {
                ClosedCleanly = FwpmEngineClose0(handle) == 0;
                return ClosedCleanly;
            }
        }

        [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern uint FwpmEngineOpen0(string server, uint auth, IntPtr identity, ref Session session, out EngineHandle engine);
        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        private static extern uint FwpmEngineClose0(IntPtr engine);
        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        public static extern uint FwpmSubLayerAdd0(EngineHandle engine, ref Sublayer sublayer, IntPtr security);
        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        public static extern uint FwpmSubLayerGetByKey0(EngineHandle engine, ref Guid key, out IntPtr sublayer);
        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        public static extern uint FwpmTransactionBegin0(EngineHandle engine, uint flags);
        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        public static extern uint FwpmTransactionCommit0(EngineHandle engine);
        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        public static extern uint FwpmTransactionAbort0(EngineHandle engine);
        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        public static extern uint FwpmFilterAdd0(EngineHandle engine, ref Filter filter, IntPtr security, out ulong id);
        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        public static extern uint FwpmFilterDeleteById0(EngineHandle engine, ulong id);
        [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern uint FwpmGetAppIdFromFileName0(string path, out IntPtr appId);
        [DllImport("fwpuclnt.dll", ExactSpelling = true)]
        public static extern void FwpmFreeMemory0(ref IntPtr pointer);
    }
}
