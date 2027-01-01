using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DualRoute
{
    // Explicit single-file GETs. One engine owns the connection pool, short-lived
    // quality observations and economic reservations across download windows.
    internal sealed class TransferEngine : IDisposable
    {
        private static readonly string Curl = Path.Combine(Environment.SystemDirectory, "curl.exe");
        private readonly Dictionary<string, AdaptiveQuality> services = new Dictionary<string, AdaptiveQuality>();
        private readonly TransferVariant variant;
        private readonly DirectPool pool;
        private readonly bool observeHostInLab;
        private readonly bool labV4First;
        private readonly bool immediateCheck;
        private readonly NetworkWindow network;
        private PendingSample pending;

        // A completed file is available immediately. The short-lived observation
        // cannot influence any choice until a fresh environment read after it.
        private sealed class PendingSample
        {
            internal AdaptiveQuality History;
            internal TransferResult Metrics;
            internal DateTime Completed;
        }
        private bool disposed;
        private readonly Dictionary<string, string> resolutions = new Dictionary<string, string>();
        private ObservationContext environment;
        private string generation;
        private int revision;
        private long reserved;
        // The UI has one active download. Concurrent callers share this cancellable
        // queue so that selection, reservation and socket checkout remain atomic.
        private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);

        public TransferEngine() : this(TransferVariant.Selective, true, false, false, true) { }

        internal TransferEngine(TransferVariant variant, bool reuse, bool observeHostInLab = false,
            bool immediateCheck = false, bool fastContext = false, bool labV4First = false)
        {
            this.variant = variant;
            this.observeHostInLab = observeHostInLab;
            this.labV4First = labV4First;
            this.immediateCheck = immediateCheck;
            if (fastContext) network = new NetworkWindow();
            pool = new DirectPool(reuse);
        }

        public void Dispose()
        {
            gate.Wait();
            try
            {
                disposed = true;
                pending = null;
                pool.Dispose();
                if (network != null) network.Dispose();
                services.Clear();
                resolutions.Clear();
            }
            finally { gate.Release(); }
        }

        public long Reserved4 { get { return Interlocked.Read(ref reserved); } }
        public int Revision { get { return Volatile.Read(ref revision); } }
        public void Invalidate() { Interlocked.Increment(ref revision); }

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
            uint disposition, uint attributes, IntPtr template);

        private static readonly byte[] Zone = Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");

        private static bool MatchesZone(Stream file)
        {
            if (file.Length != Zone.Length) return false;
            var data = new byte[Zone.Length];
            int position = 0;
            while (position < data.Length)
            {
                int n = file.Read(data, position, data.Length - position);
                if (n == 0) return false;
                position += n;
            }
            return data.SequenceEqual(Zone);
        }

        internal static bool HasInternetMark(string path)
        {
            using (var handle = CreateFileW(path + ":Zone.Identifier", 0x80000000, 0, IntPtr.Zero, 3, 128, IntPtr.Zero))
            {
                if (handle.IsInvalid) return false;
                using (var file = new FileStream(handle, FileAccess.Read)) return MatchesZone(file);
            }
        }

        // Preflight before the GET. Recheck the full alternate stream after
        // closing the writer and restore a missing/altered mark before publishing.
        internal static void MarkInternet(string path)
        {
            using (var handle = CreateFileW(path + ":Zone.Identifier", 0xc0000000, 0, IntPtr.Zero, 2, 128, IntPtr.Zero))
            {
                if (handle.IsInvalid) throw new IOException("此目录不支持来源标记，请使用本地 NTFS 目录。");
                using (var file = new FileStream(handle, FileAccess.ReadWrite))
                {
                    file.Write(Zone, 0, Zone.Length);
                    file.Position = 0;
                    if (!MatchesZone(file)) throw new IOException("未能验证文件来源标记。");
                }
            }
        }

        public TransferResult Run(TransferRequest request)
        {
            return Run(request, CancellationToken.None);
        }

        public TransferResult Run(TransferRequest request, CancellationToken cancel)
        {
            gate.Wait(cancel);
            try
            {
                if (disposed) throw new ObjectDisposedException("TransferEngine");
                Validate(request);
                cancel.ThrowIfCancellationRequested();
                var start = Stopwatch.StartNew();
                int epoch = Volatile.Read(ref revision);
                if (!request.Lab && request.AuthorizedRevision != epoch)
                    throw new ArgumentException("网络已变化，请重新确认。");
                bool legacy = variant == TransferVariant.Legacy || request.Compatibility;
                if (legacy)
                {
                    var version = FileVersionInfo.GetVersionInfo(Curl);
                    if (version.FileMajorPart < 8 || (version.FileMajorPart == 8 && version.FileMinorPart < 4))
                        throw new ArgumentException("兼容模式需要系统 curl 8.4.0 或更新版本。");
                }
                bool simulated = request.Lab && !observeHostInLab;
                bool quick = false, changed = false;
                double beforeContext = start.Elapsed.TotalMilliseconds;
                ObservationContext context;
                if (simulated) context = new ObservationContext(0, false);
                else if (!legacy && network != null && request.Mode == TransferMode.Performance && request.AllowPaid4)
                    context = network.Read(epoch, out quick, out changed);
                else
                {
                    if (network != null) network.Dispose();
                    context = ObservationContext.Read(!legacy);
                }
                double contextMs = start.Elapsed.TotalMilliseconds - beforeContext;
                string stamp = epoch + "|" + request.EnvironmentId + "|" + (legacy ? "curl/" + ProgramStamp.Read(Curl) : "direct") + "|" + ProgramStamp.Read(Launcher.ExePath);
                if (changed || stamp != generation || !context.Matches(environment) || !context.Known)
                {
                    pool.Dispose();
                    services.Clear();
                    resolutions.Clear();
                    environment = context;
                    generation = stamp;
                }
                else if (pending != null && epoch == Revision)
                {
                    // Under the same gate, the snapshot before this job is also
                    // the verification after its predecessor. The performance
                    // shortcut still samples current routes, addresses and proxy.
                    pending.History.Record(pending.Metrics, pending.Completed);
                }
                pending = null;

                string host = request.Target.IdnHost.Trim('[', ']');
                string authority = request.Target.GetLeftPart(UriPartial.Authority);
                IPAddress literal;
                bool numeric = IPAddress.TryParse(host, out literal);
                IPAddress[] addresses;
                if (request.Pin6.Length != 0) addresses = new[] { IPAddress.Parse(request.Pin6) };
                else if (request.Lab) addresses = labV4First
                    ? new[] { IPAddress.Loopback, IPAddress.IPv6Loopback }
                    : new[] { IPAddress.IPv6Loopback, IPAddress.Loopback };
                else if (numeric) addresses = new[] { literal };
                else addresses = Dns.GetHostAddresses(host);
                addresses = addresses.Where(ip => !ip.IsIPv4MappedToIPv6).Distinct().Take(32).ToArray();
                if (addresses.Length == 0) throw new InvalidOperationException("没有可用地址。");
                string candidates = String.Join(",", addresses.Select(ip => ip.ToString()).OrderBy(ip => ip));
                string old;
                if (resolutions.TryGetValue(authority, out old) && old != candidates)
                {
                    pool.Dispose();
                    foreach (var id in services.Keys.Where(entry => entry.StartsWith(authority + "|", StringComparison.Ordinal)).ToArray())
                        services.Remove(id);
                }
                if (resolutions.Count >= 64 && !resolutions.ContainsKey(authority)) { services.Clear(); resolutions.Clear(); pool.Dispose(); }
                resolutions[authority] = candidates;
                string key = authority + "|" + request.Service + "|" + (request.ExpectedBytes < 131072 ? "small" :
                    request.ExpectedBytes < 4194304 ? "medium" : "large");
                AdaptiveQuality quality;
                if (!services.TryGetValue(key, out quality))
                {
                    if (services.Count >= 128) services.Clear();
                    services[key] = quality = new AdaptiveQuality(legacy ? TransferVariant.Legacy : variant);
                }
                string why;
                bool dual = addresses.Any(ip => ip.AddressFamily != addresses[0].AddressFamily);
                var family = quality.Choose(request, reserved, DateTime.UtcNow, out why, dual);
                if (request.Mode == TransferMode.Performance && !context.Known)
                {
                    family = Family.Any;
                    why = "网络环境无法确认，不使用历史。";
                }
                if (request.Mode == TransferMode.Economy && family == Family.IPv4)
                {
                    if (request.Pin6.Length != 0 || !context.Known || !addresses.Any(ip => ip.AddressFamily == AddressFamily.InterNetwork))
                    {
                        family = Family.IPv6;
                        why = "地址固定为 IPv6 或环境不可确认，不开启 IPv4。";
                    }
                }

                string part = Path.Combine(Path.GetDirectoryName(request.Output), Guid.NewGuid().ToString("N") + ".part");
                try
                {
                    cancel.ThrowIfCancellationRequested();
                    using (File.Open(part, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                    MarkInternet(part);
                    if (epoch != Volatile.Read(ref revision)) throw new InvalidOperationException("网络已变化，请重新确认。");
                    if (request.Mode == TransferMode.Economy && family == Family.IPv4)
                    {
                        Interlocked.Add(ref reserved, request.ExpectedBytes);
                        quality.ReserveFallback();
                    }
                    Func<Family, TransferResult> transfer = selected => legacy ?
                        Fetch(request, part, selected, addresses, numeric, cancel) :
                        pool.Get(request, part, selected, addresses, cancel, () => epoch == Revision,
                            context.Known && selected == Family.Any ? quality.PreferIdle : Family.Any);
                    double beforeTransfer = start.Elapsed.TotalMilliseconds;
                    var result = transfer(family);
                    // Only switch before a request: never replay a sent GET,
                    // partial response, TLS failure or redirect.
                    if (result.BeforeRequest && result.Bytes == 0 && result.Status == 0 && family != Family.Any &&
                        (request.Mode == TransferMode.Performance || request.Mode == TransferMode.Serial) &&
                        epoch == Volatile.Read(ref revision))
                    {
                        if (context.Known) quality.Record(result, DateTime.UtcNow);
                        Family other = family == Family.IPv4 ? Family.IPv6 : Family.IPv4;
                        var retry = transfer(other);
                        retry.CpuMs += result.CpuMs;
                        retry.PeakBytes = Math.Max(result.PeakBytes, retry.PeakBytes);
                        why += "首族未建连，改用另一族。";
                        result = retry;
                    }

                    double afterTransfer = start.Elapsed.TotalMilliseconds;
                    cancel.ThrowIfCancellationRequested();
                    if (result.Success && request.Sha256.Length != 0)
                    {
                        using (var hash = SHA256.Create())
                        using (var stream = File.OpenRead(part))
                        {
                            var actual = BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "");
                            result.Success = actual.Equals(request.Sha256, StringComparison.OrdinalIgnoreCase);
                            if (!result.Success) why += "文件摘要不符。";
                        }
                    }
                    cancel.ThrowIfCancellationRequested();
                    if (result.Success)
                    {
                        if (legacy || network == null || !HasInternetMark(part)) MarkInternet(part);
                        File.Move(part, request.Output);
                    }
                    result.ElapsedMs = start.Elapsed.TotalMilliseconds;
                    result.ContextMs = contextMs;
                    result.QuickContext = quick;
                    result.PrepareMs = beforeTransfer - contextMs;
                    result.TransferMs = afterTransfer - beforeTransfer;
                    result.FinishMs = result.ElapsedMs - afterTransfer;
                    result.Explored = quality.Explored;
                    result.Reason = why + (legacy ? "兼容传输。" : result.Reused ? "复用连接。" : "未复用连接。") +
                        (result.Success ? "" : "未完成，HTTP " + result.Status + "，传输代码 " + result.ExitCode + "。");
                    bool immediate = legacy || immediateCheck;
                    bool same = epoch == Revision && context.Known &&
                        (!immediate || simulated || context.Matches(ObservationContext.Read(!legacy)));
                    if (same && (result.Success || result.ExitCode == 7 || result.ExitCode == 18 || result.ExitCode == 28 ||
                        result.ExitCode == 52 || result.ExitCode == 56 || result.Status >= 500))
                    {
                        if (immediate) quality.Record(result, DateTime.UtcNow);
                        else pending = new PendingSample
                        {
                            History = quality, Completed = DateTime.UtcNow,
                            Metrics = new TransferResult { Success = result.Success, Used = result.Used,
                                Bytes = result.Bytes, ElapsedMs = result.ElapsedMs, ReadMs = result.ReadMs }
                        };
                    }
                    if (!same) { Invalidate(); result.Reason += "环境变化或未知，未采纳本次样本。"; }
                    return result;
                }
                finally { if (File.Exists(part)) File.Delete(part); }
            }
            finally { gate.Release(); }
        }

        internal static void Validate(TransferRequest request)
        {
            Uri uri = request.Target;
            if (uri == null || !uri.IsAbsoluteUri || !String.IsNullOrEmpty(uri.UserInfo) || uri.Fragment.Length != 0 ||
                (uri.HostNameType != UriHostNameType.Dns && uri.HostNameType != UriHostNameType.IPv4 && uri.HostNameType != UriHostNameType.IPv6) ||
                uri.IdnHost.Contains("%") || uri.OriginalString.Any(c => Char.IsControl(c) || c == '"' || c == '\\'))
                throw new ArgumentException("请使用不含登录信息和片段的完整地址。");
            if (request.Lab ? uri.Scheme != "http" || uri.Host != "localhost" : uri.Scheme != "https")
                throw new ArgumentException("仅支持 HTTPS，本机实验限定 localhost。");
            if (!Enum.IsDefined(typeof(TransferMode), request.Mode) || (!request.Lab &&
                (request.Mode == TransferMode.Serial || request.Mode == TransferMode.SystemDefault)))
                throw new ArgumentException("策略无效。");
            if (request.ExpectedBytes <= 0 || request.Budget4 < 0 || request.MinimumBytesPerSecond < 0 ||
                request.UnitPrice4 < 0 || request.UnitPrice6 < 0 || request.UnitPrice4 > 1000000 ||
                request.UnitPrice6 > 1000000 || request.MaximumFallbackCost < 0 || (request.Sha256.Length != 0 &&
                (request.Sha256.Length != 64 || !request.Sha256.All(Uri.IsHexDigit))))
                throw new ArgumentException("请核对字节数、预算、费率及可选 SHA-256。");
            IPAddress pin;
            if (request.Pin6.Length != 0 && (uri.HostNameType != UriHostNameType.Dns ||
                !IPAddress.TryParse(request.Pin6, out pin) || pin.AddressFamily != AddressFamily.InterNetworkV6 ||
                pin.IsIPv4MappedToIPv6 || pin.ScopeId != 0 || pin.IsIPv6Multicast || pin.Equals(IPAddress.IPv6Any) ||
                (request.Lab && !pin.Equals(IPAddress.IPv6Loopback))))
                throw new ArgumentException("请为域名输入有效的 IPv6 直连地址。");
            if (!request.Lab && request.Mode == TransferMode.Strict6 && request.Pin6.Length == 0 &&
                (uri.HostNameType != UriHostNameType.IPv6 || IPAddress.Parse(uri.IdnHost.Trim('[',']')).IsIPv4MappedToIPv6))
                throw new ArgumentException("严格模式需要 IPv6 地址或域名与指定 IPv6 地址，避免自动查询 DNS。");
            if (!request.Lab && (!request.DirectConfirmed ||
                (request.Mode == TransferMode.Performance && !request.AllowPaid4) ||
                (uri.HostNameType == UriHostNameType.Dns && request.Pin6.Length == 0 && !request.DnsConfirmed)))
                throw new ArgumentException("没有取得本次直连、地址族或 DNS 查询授权。");
            if (String.IsNullOrWhiteSpace(request.Service) || request.Service.Length > 80)
                throw new ArgumentException("请填写服务标签，同一网站的不同业务请分别命名，最多 80 字。");
            if (String.IsNullOrEmpty(request.Output) || !Path.IsPathRooted(request.Output) ||
                request.Output.Length < 4 || request.Output[1] != ':' || request.Output[2] != '\\' ||
                request.Output.Substring(2).Contains(":") || request.Output.Any(c => c == '"' || Char.IsControl(c)))
                throw new ArgumentException("请选用本地新文件。");
            string full = Path.GetFullPath(request.Output);
            var drive = new DriveInfo(Path.GetPathRoot(full));
            if (drive.DriveType != DriveType.Fixed)
                throw new ArgumentException("请使用本地固定磁盘。");
            string current = drive.RootDirectory.FullName;
            foreach (string entry in Path.GetDirectoryName(full).Substring(current.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, entry);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("保存目录不能是链接或重定向目录。");
            }
            if (File.Exists(full) || Directory.Exists(full))
                throw new ArgumentException("请选用本地新文件，已有文件不会被覆盖。");
            request.Output = full;
        }

        private static double Time(string value)
        {
            return Double.Parse(value, CultureInfo.InvariantCulture) * 1000;
        }

        private static TransferResult Fetch(TransferRequest request, string part, Family family,
            IPAddress[] addresses, bool numeric, CancellationToken cancel)
        {
            var allowed = addresses.Where(ip => family == Family.Any ||
                ip.AddressFamily == (family == Family.IPv4 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6)).ToArray();
            if (allowed.Length == 0) return new TransferResult { Used = family, ExitCode = 7, BeforeRequest = true };
            var start = new ProcessStartInfo(Curl)
            {
                WorkingDirectory = Environment.SystemDirectory,
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                Arguments = "-q --config - --silent --globoff --noproxy * --retry 0 --connect-timeout 6 --max-time 600 " +
                    "--max-filesize " + request.ExpectedBytes.ToString(CultureInfo.InvariantCulture) +
                    (family == Family.Any ? "" : family == Family.IPv4 ? " -4" : " -6") +
                    " --write-out \"%{remote_ip}|%{response_code}|%{time_namelookup}|%{time_connect}|%{time_appconnect}|%{time_starttransfer}|%{size_request}|%{num_connects}\""
            };
            // Keep URL, query parameters and file path out of command lines. No
            // curlrc, automatic redirects, debug logs or exported TLS secrets.
            start.EnvironmentVariables.Remove("SSLKEYLOGFILE");
            var config = new StringBuilder();
            if (!numeric && (!request.Lab || request.Pin6.Length != 0))
            {
                string list = String.Join(",", allowed.Select(ip => ip.AddressFamily == AddressFamily.InterNetworkV6 ?
                    "[" + ip + "]" : ip.ToString()));
                config.AppendLine("resolve = \"" + request.Target.IdnHost + ":" + request.Target.Port + ":" + list + "\"");
            }
            config.AppendLine("output = \"" + part.Replace('\\', '/') + "\"");
            var uri = request.Target;
            string authority = uri.HostNameType == UriHostNameType.IPv6 ? "[" + uri.IdnHost.Trim('[', ']') + "]" : uri.IdnHost;
            string url = uri.Scheme + "://" + authority + (uri.IsDefaultPort ? "" : ":" + uri.Port) + uri.PathAndQuery;
            config.AppendLine("url = \"" + url + "\"");
            var result = new TransferResult { Used = family };
            cancel.ThrowIfCancellationRequested();
            using (var job = new TransferJob())
            using (var process = Process.Start(start))
            {
                try
                {
                    job.Attach(process);
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    byte[] input = Encoding.UTF8.GetBytes(config.ToString());
                    process.StandardInput.BaseStream.Write(input, 0, input.Length);
                    process.StandardInput.Close();
                    var watch = Stopwatch.StartNew();
                    long lastChange = 0, size = 0;
                    do
                    {
                        if (cancel.IsCancellationRequested) { if (!process.HasExited) process.Kill(); cancel.ThrowIfCancellationRequested(); }
                        var file = new FileInfo(part);
                        long bytes = file.Exists ? file.Length : 0;
                        if (size != 0) result.LongestPauseMs = Math.Max(result.LongestPauseMs, watch.ElapsedMilliseconds - lastChange);
                        if (size != bytes)
                        {
                            lastChange = watch.ElapsedMilliseconds;
                            size = bytes;
                            if (request.Progress != null) request.Progress.Report(bytes);
                        }
                        try { process.Refresh(); result.PeakBytes = Math.Max(result.PeakBytes, process.PeakWorkingSet64); }
                        catch (InvalidOperationException) { }
                    } while (!process.WaitForExit(50));
                    result.ExitCode = process.ExitCode;
                    result.CpuMs = process.TotalProcessorTime.TotalMilliseconds;
                    string[] values = stdout.GetAwaiter().GetResult().Trim().Split('|');
                    stderr.GetAwaiter().GetResult();
                    if (values.Length != 8) throw new InvalidOperationException("系统 curl 未返回完整指标。");
                    IPAddress remote;
                    if (IPAddress.TryParse(values[0], out remote))
                        result.Used = remote.AddressFamily == AddressFamily.InterNetworkV6 && !remote.IsIPv4MappedToIPv6 ? Family.IPv6 : Family.IPv4;
                    result.Status = Int32.Parse(values[1], CultureInfo.InvariantCulture);
                    double connect = Time(values[3]), handshake = Time(values[4]), first = Time(values[5]);
                    result.BeforeRequest = (result.ExitCode == 7 || result.ExitCode == 28) &&
                        remote == null && connect == 0 && handshake == 0 && first == 0 && values[6] == "0" && values[7] == "0";
                    if (connect > 0) result.ConnectMs = Math.Max(0, connect - Time(values[2]));
                    if (handshake > 0) result.TlsMs = Math.Max(0, handshake - connect);
                    if (first > 0) result.FirstByteMs = first;
                    result.Bytes = File.Exists(part) ? new FileInfo(part).Length : 0;
                    result.Success = result.ExitCode == 0 && result.Status == 200 && result.Bytes == request.ExpectedBytes &&
                        remote != null && (family == Family.Any || result.Used == family);
                    return result;
                }
                finally
                {
                    if (!process.HasExited) { process.Kill(); process.WaitForExit(); }
                }
            }
        }
    }
}
