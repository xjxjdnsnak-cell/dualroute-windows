using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace DualRoute
{
    internal enum Mode { Windows, Automatic, Prefer4, Prefer6, Only4, Only6 }
    internal enum Family { Any, IPv4, IPv6 }

    internal sealed class PolicyChoice
    {
        public Mode Value { get; private set; }
        public string Label { get; private set; }
        public string Help { get; private set; }

        private PolicyChoice(Mode value, string label, string help)
        {
            Value = value;
            Label = label;
            Help = help;
        }

        public static readonly PolicyChoice[] All =
        {
            new PolicyChoice(Mode.Automatic, "自动建议", "结合公共探针和应用观测给出建议。保留 Windows 与应用的双栈回退，不自动阻断。"),
            new PolicyChoice(Mode.Prefer4, "IPv4 优先", "连续探测确认后限制为 IPv4，只有 IPv6 可达时限制为 IPv6。可能中断连接。"),
            new PolicyChoice(Mode.Prefer6, "IPv6 优先", "连续探测确认后限制为 IPv6，只有 IPv4 可达时限制为 IPv4。可能中断连接。"),
            new PolicyChoice(Mode.Only4, "仅 IPv4", "始终阻止该程序的 IPv6 出站连接，保留本机回环。"),
            new PolicyChoice(Mode.Only6, "仅 IPv6", "规则生效时阻止该程序的 IPv4 出站，保留回环。退出或规则失效将解除限制，代理及隧道可能另行计费。"),
            new PolicyChoice(Mode.Windows, "跟随 Windows", "由应用和 Windows 按平时的方式选择地址。"),
        };
    }

    internal sealed class Profile
    {
        public string Path { get; private set; }
        public Mode Mode { get; private set; }
        public string Name { get; private set; }
        public ReadOnlyCollection<string> ProgramPaths { get; private set; }

        public Profile(string path, Mode mode) : this(path, mode, null, new string[0]) { }

        public Profile(string path, Mode mode, string name, IEnumerable<string> additionalPaths)
        {
            Path = NormalizePath(path);
            if (!Enum.IsDefined(typeof(Mode), mode)) throw new ArgumentOutOfRangeException("mode");
            Mode = mode;
            Name = String.IsNullOrWhiteSpace(name) ? null : name.Trim();
            ProgramPaths = Array.AsReadOnly(new[] { Path }.Concat(additionalPaths.Select(NormalizePath)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        }

        public Profile WithMode(Mode mode) { return new Profile(Path, mode, Name, ProgramPaths.Skip(1)); }

        public static string NormalizePath(string candidate)
        {
            if (String.IsNullOrWhiteSpace(candidate)) throw new ArgumentException("请选择一个 .exe 文件。");
            string path = candidate.Replace('/', '\\');
            string root = System.IO.Path.GetPathRoot(path);
            if (String.IsNullOrEmpty(root) || root.Length < 3 || !root.EndsWith("\\", StringComparison.Ordinal) && !root.StartsWith("\\\\", StringComparison.Ordinal))
                throw new ArgumentException("请选择具有完整路径的 .exe 文件。");
            path = System.IO.Path.GetFullPath(path);
            if (!String.Equals(System.IO.Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请选择一个 .exe 文件。");
            return path;
        }
    }

    internal sealed class ProfileStore
    {
        public string Path { get; private set; }

        public ProfileStore(string path) { Path = path; }

        public List<Profile> Load()
        {
            try
            {
                using (var stream = File.OpenRead(Path))
                using (var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1048576 }))
                {
                    var root = XElement.Load(reader);
                    string version = (string)root.Attribute("version");
                    if (root.Name != "profiles" || (version != "1" && version != "2"))
                        throw new InvalidDataException("规则文件格式无法识别。");

                    var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var profiles = new List<Profile>();
                    foreach (var entry in root.Elements("app"))
                    {
                        Mode mode;
                        if (!Enum.TryParse((string)entry.Attribute("strategy"), out mode))
                            throw new InvalidDataException("规则文件含有未知策略。");
                        var profile = version == "1" ? new Profile((string)entry.Attribute("path"), mode)
                            : new Profile((string)entry.Attribute("path"), mode, (string)entry.Attribute("name"),
                                entry.Elements("program").Select(program => (string)program.Attribute("path")));
                        if (!profile.ProgramPaths.All(paths.Add)) throw new InvalidDataException("规则文件含有重复的程序路径。");
                        profiles.Add(profile);
                    }
                    return profiles;
                }
            }
            catch (FileNotFoundException) { return new List<Profile>(); }
            catch (DirectoryNotFoundException) { return new List<Profile>(); }
        }

        public void Save(IEnumerable<Profile> profiles)
        {
            string directory = System.IO.Path.GetDirectoryName(Path);
            Directory.CreateDirectory(directory);
            string temporary = System.IO.Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            var document = new XDocument(new XElement("profiles", new XAttribute("version", 2),
                profiles.Select(profile => new XElement("app", new XAttribute("path", profile.Path), new XAttribute("strategy", profile.Mode),
                    profile.Name == null ? null : new XAttribute("name", profile.Name),
                    profile.ProgramPaths.Skip(1).Select(path => new XElement("program", new XAttribute("path", path)))))));

            try
            {
                document.Save(temporary);
                if (!File.Exists(Path)) File.Move(temporary, Path);
                else
                {
                    // A concurrent reader can briefly deny the delete access ReplaceFile needs.
                    for (int attempt = 1; ; attempt++)
                    {
                        try { File.Replace(temporary, Path, null); break; }
                        catch (IOException ex)
                        {
                            int error = ex.HResult & 0xffff;
                            if (attempt > 3 || (error != 32 && error != 33 && error != 1175)
                                || !File.Exists(temporary) || !File.Exists(Path)) throw;
                            System.Threading.Thread.Sleep(20 * attempt);
                        }
                    }
                }
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    internal sealed class ProbeSnapshot
    {
        public DateTime Utc { get; private set; }
        public DateTime Time { get { return Utc.ToLocalTime(); } }
        public int?[] Samples4 { get; private set; }
        public int?[] Samples6 { get; private set; }
        public int Reachable4 { get { return Samples4.Count(ms => ms.HasValue); } }
        public int Reachable6 { get { return Samples6.Count(ms => ms.HasValue); } }

        public ProbeSnapshot(int?[] samples4, int?[] samples6) : this(samples4, samples6, DateTime.UtcNow) { }

        internal ProbeSnapshot(int?[] samples4, int?[] samples6, DateTime utc)
        {
            Utc = utc;
            Samples4 = samples4.ToArray();
            Samples6 = samples6.ToArray();
        }

        public double? PairedDifference
        {
            get { return Samples4.Zip(Samples6, (v4, v6) => (double?)v4 - v6).Average(); }
        }
    }

    internal static class Policy
    {
        public static Family Select(Mode mode, ProbeSnapshot snapshot, Family previous)
        {
            switch (mode)
            {
                case Mode.Windows: return Family.Any;
                case Mode.Only4: return Family.IPv4;
                case Mode.Only6: return Family.IPv6;
            }

            if (snapshot == null) return Family.Any;
            int reachable4 = snapshot.Reachable4;
            int reachable6 = snapshot.Reachable6;
            if (reachable4 == 0 && reachable6 == 0) return Family.Any;
            if (reachable4 == 0) return Family.IPv6;
            if (reachable6 == 0) return Family.IPv4;

            if (mode == Mode.Prefer4) return Family.IPv4;
            if (mode == Mode.Prefer6) return Family.IPv6;
            double? paired = snapshot.PairedDifference;
            if (!paired.HasValue) return Family.Any;
            if (reachable4 != reachable6) return reachable4 > reachable6 ? Family.IPv4 : Family.IPv6;
            double difference = paired.Value;
            if (Math.Abs(difference) >= 15) return difference > 0 ? Family.IPv6 : Family.IPv4;
            return previous == Family.Any ? Family.IPv6 : previous;
        }
    }

    internal static class NetworkProbe
    {
        private static readonly IPAddress[] Targets4 = { IPAddress.Parse("223.5.5.5"), IPAddress.Parse("1.1.1.1") };
        private static readonly IPAddress[] Targets6 = { IPAddress.Parse("2400:3200::1"), IPAddress.Parse("2606:4700:4700::1111") };

        public static Task<ProbeSnapshot> Measure() { return Measure(Connect); }

        internal static async Task<ProbeSnapshot> Measure(Func<IPAddress, int, int, Task<int?>> connect)
        {
            var ipv4 = Task.WhenAll(Targets4.Select(ip => connect(ip, 443, 2300)));
            var ipv6 = Task.WhenAll(Targets6.Select(ip => connect(ip, 443, 2300)));
            await Task.WhenAll(ipv4, ipv6).ConfigureAwait(false);
            return new ProbeSnapshot(ipv4.Result, ipv6.Result);
        }

        internal static async Task<int?> Connect(IPAddress ip, int port, int timeout)
        {
            try
            {
                using (var client = new TcpClient(ip.AddressFamily))
                {
                    var watch = Stopwatch.StartNew();
                    Task connect = client.ConnectAsync(ip, port);
                    if (await Task.WhenAny(connect, Task.Delay(timeout)).ConfigureAwait(false) != connect)
                    {
                        ObserveFailure(connect);
                        return null;
                    }
                    await connect.ConfigureAwait(false);
                    return Math.Max(1, (int)Math.Round(watch.Elapsed.TotalMilliseconds));
                }
            }
            catch (SocketException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        private static void ObserveFailure(Task connect)
        {
            connect.ContinueWith(failed => GC.KeepAlive(failed.Exception),
                TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnFaulted);
        }
    }
}
