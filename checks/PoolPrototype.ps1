#requires -Version 7.4
# Transport microbenchmark. Only a private numeric loopback HTTP/1.1 origin.
param([ValidateRange(5,200)] [int]$Runs = 20, [switch]$GitLibcurl)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'WinHTTP and system curl require Windows.' }
$folder = Join-Path $PSScriptRoot '../bin/proto-pool'
[void][IO.Directory]::CreateDirectory($folder)
$dll = ''
if ($GitLibcurl) {
    $root = Split-Path -Parent (Split-Path -Parent (Get-Command git.exe).Source)
    $dll = (Resolve-Path -LiteralPath (Join-Path $root 'mingw64/bin/libcurl-4.dll')).Path
}
Add-Type -TypeDefinition @'
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
public static class PoolPrototype
{
    sealed class Origin : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly bool keep;
        readonly byte[] header;
        public readonly byte[] Body;
        public readonly Uri Url;
        public int Connections, Requests;
        public Origin(bool keep, int length)
        {
            this.keep = keep;
            Body = new byte[length];
            new Random(17).NextBytes(Body);
            header = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: " + length +
                "\r\nCache-Control: no-store\r\nConnection: " + (keep ? "keep-alive" : "close") + "\r\n\r\n");
            listener.Start();
            Url = new Uri("http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/fixture");
            _ = Accept();
        }
        async Task Accept()
        {
            try {
                while (true) {
                    var client = await listener.AcceptTcpClientAsync();
                    Interlocked.Increment(ref Connections);
                    _ = Serve(client);
                }
            } catch (ObjectDisposedException) { } catch (SocketException) { }
        }
        async Task Serve(TcpClient client)
        {
            using (client) {
                client.NoDelay = true;
                using var socket = client.GetStream();
                using var reader = new StreamReader(socket, Encoding.ASCII);
                do {
                    using var timeout = new CancellationTokenSource(10000);
                    var token = timeout.Token;
                    if (await reader.ReadLineAsync(token) != "GET /fixture HTTP/1.1") return;
                    string line;
                    do { line = await reader.ReadLineAsync(token); if (line == null) return; } while (line != "");
                    Interlocked.Increment(ref Requests);
                    await socket.WriteAsync(header, token);
                    await socket.WriteAsync(Body, token);
                } while (keep);
            }
        }
        public void Dispose() { listener.Stop(); }
    }

    sealed class Native : IDisposable
    {
        [DllImport("winhttp.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
        static extern IntPtr WinHttpOpen(string agent, int access, string proxy, string bypass, int flags);
        [DllImport("winhttp.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
        static extern IntPtr WinHttpConnect(IntPtr session, string server, ushort port, int reserved);
        [DllImport("winhttp.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
        static extern IntPtr WinHttpOpenRequest(IntPtr con, string method, string url, string version, string referer, IntPtr types, int flags);
        [DllImport("winhttp.dll")] static extern bool WinHttpSetTimeouts(IntPtr h, int dns, int connect, int send, int read);
        [DllImport("winhttp.dll")] static extern bool WinHttpSendRequest(IntPtr h, IntPtr headers, int size, IntPtr data, int bytes, int total, UIntPtr ctx);
        [DllImport("winhttp.dll")] static extern bool WinHttpReceiveResponse(IntPtr h, IntPtr reserved);
        [DllImport("winhttp.dll")] static extern bool WinHttpQueryHeaders(IntPtr h, uint info, IntPtr name, out uint v, ref uint size, IntPtr index);
        [DllImport("winhttp.dll")] static extern bool WinHttpReadData(IntPtr h, [Out] byte[] data, int n, out int got);
        [DllImport("winhttp.dll")] static extern bool WinHttpCloseHandle(IntPtr h);
        readonly IntPtr session, connection;
        public Native(Uri uri)
        {
            session = WinHttpOpen("DualRouteLoopback", 1, null, null, 0);
            connection = WinHttpConnect(session, uri.Host, (ushort)uri.Port, 0);
            if (connection == IntPtr.Zero || !WinHttpSetTimeouts(session, 4000,4000,4000,4000)) {
                Dispose();
                throw new IOException("WinHTTP session");
            }
        }
        public void Get(Uri uri, string path)
        {
            IntPtr h = WinHttpOpenRequest(connection,"GET",uri.AbsolutePath,null,null,IntPtr.Zero,0);
            if (h == IntPtr.Zero) throw new IOException("WinHTTP request");
            try {
                uint size = 4;
                if (!WinHttpSendRequest(h, IntPtr.Zero,0,IntPtr.Zero,0,0,UIntPtr.Zero) ||
                    !WinHttpReceiveResponse(h, IntPtr.Zero) ||
                    !WinHttpQueryHeaders(h,0x20000013,IntPtr.Zero,out uint status,ref size,IntPtr.Zero) || status != 200)
                    throw new IOException("WinHTTP response");
                using var file = File.Open(path, FileMode.CreateNew);
                var buffer = new byte[81920];
                while (true) {
                    if (!WinHttpReadData(h, buffer, buffer.Length, out int n)) throw new IOException("WinHTTP read");
                    if (n == 0) break;
                    file.Write(buffer,0,n);
                }
            } finally { WinHttpCloseHandle(h); }
        }
        public void Dispose()
        {
            if (connection != IntPtr.Zero) WinHttpCloseHandle(connection);
            if (session != IntPtr.Zero) WinHttpCloseHandle(session);
        }
    }

    // Only for our fixed, length-framed fixtures. Not a general HTTP parser.
    sealed class FixedLength : IDisposable
    {
        TcpClient client;
        public void Get(Uri url, string path, bool keep, int length)
        {
            if (client == null) {
                client = new TcpClient(AddressFamily.InterNetwork) { NoDelay=true, ReceiveTimeout=5000, SendTimeout=5000 };
                client.Connect(IPAddress.Loopback, url.Port);
            }
            var stream = client.GetStream();
            byte[] get = Encoding.ASCII.GetBytes($"GET {url.AbsolutePath} HTTP/1.1\r\nHost: {url.Authority}\r\n\r\n");
            stream.Write(get,0,get.Length);
            byte[] buf = new byte[81920];
            int used = 0, end = -1;
            while (end < 0 && used < 4096) {
                int n = stream.Read(buf,used,4096-used);
                if (n == 0) throw new EndOfStreamException();
                used += n;
                end = Encoding.ASCII.GetString(buf,0,used).IndexOf("\r\n\r\n",StringComparison.Ordinal);
            }
            if (end < 0 || Encoding.ASCII.GetString(buf,0,end) !=
                $"HTTP/1.1 200 OK\r\nContent-Length: {length}\r\nCache-Control: no-store\r\nConnection: " +
                (keep ? "keep-alive" : "close")) throw new IOException("Unexpected framing");
            using var output = File.Open(path,FileMode.CreateNew);
            int received = used-end-4;
            if (received > length) throw new IOException("Unexpected response length");
            output.Write(buf,end+4,received);
            while (received < length) {
                int n = stream.Read(buf,0,Math.Min(buf.Length,length-received));
                if (n == 0) throw new EndOfStreamException();
                output.Write(buf,0,n);
                received += n;
            }
            if (!keep) Dispose();
        }
        public void Dispose() { client?.Dispose(); client=null; }
    }

    // Optional Git for Windows development dependency. Resolve it only from
    // the chosen install directory. Keep one easy handle per test origin.
    sealed class Easy : IDisposable
    {
        const string Dll = "fixture-libcurl";
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate nuint Sink(IntPtr data, nuint size, nuint count, IntPtr extra);
        [DllImport(Dll)] static extern IntPtr curl_version();
        [DllImport(Dll)] static extern IntPtr curl_easy_init();
        [DllImport(Dll)] static extern int curl_easy_setopt(IntPtr h, int option, string value);
        [DllImport(Dll)] static extern int curl_easy_setopt(IntPtr h, int option, int value);
        [DllImport(Dll)] static extern int curl_easy_setopt(IntPtr h, int option, Sink fn);
        [DllImport(Dll)] static extern int curl_easy_perform(IntPtr h);
        [DllImport(Dll)] static extern int curl_easy_getinfo(IntPtr h, int option, out int status);
        [DllImport(Dll)] static extern void curl_easy_cleanup(IntPtr h);
        static IntPtr dll;
        readonly IntPtr handle;
        readonly Sink callback;
        FileStream output;
        readonly byte[] buffer = new byte[81920];
        public static void Load(string path)
        {
            if (dll != IntPtr.Zero) return;
            var assembly = typeof(Easy).Assembly;
            dll = NativeLibrary.Load(path,assembly,DllImportSearchPath.System32 | DllImportSearchPath.UseDllDirectoryForDependencies);
            NativeLibrary.SetDllImportResolver(assembly,(name,_,_)=> name == Dll ? dll : IntPtr.Zero);
            Console.WriteLine(Marshal.PtrToStringAnsi(curl_version()));
        }
        public Easy(Uri target)
        {
            handle = curl_easy_init();
            callback = Write;
            if (handle == IntPtr.Zero || curl_easy_setopt(handle,10002,target.AbsoluteUri)!=0 ||
                curl_easy_setopt(handle,10004,"")!=0 || curl_easy_setopt(handle,10177,"*")!=0 ||
                curl_easy_setopt(handle,155,5000)!=0 || curl_easy_setopt(handle,20011,callback)!=0) {
                Dispose();
                throw new IOException("libcurl options");
            }
        }
        nuint Write(IntPtr data, nuint size, nuint count, IntPtr ignored)
        {
            try {
                int n = checked((int)(size*count));
                Marshal.Copy(data,buffer,0,n);
                output.Write(buffer,0,n);
                return (nuint)n;
            } catch { return 0; }
        }
        public void Get(string path)
        {
            using (output = File.Open(path,FileMode.CreateNew))
                if (curl_easy_perform(handle)!=0 || curl_easy_getinfo(handle,0x200002,out int status)!=0 || status!=200)
                    throw new IOException("libcurl response");
        }
        public void Dispose() { if (handle!=IntPtr.Zero) curl_easy_cleanup(handle); GC.KeepAlive(callback); }
    }

    static void Curl(Uri url, string file)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "curl.exe")) {
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-q", "--silent", "--fail", "--noproxy", "*", "--max-time", "5",
                "--http1.1", "--output", file, url.AbsoluteUri }
        };
        using var child = Process.Start(start);
        child.WaitForExit();
        if (child.ExitCode != 0) throw new IOException("curl " + child.ExitCode);
    }

    public static async Task Run(string folder, int runs, string gitLibcurl)
    {
        bool useEasy = !String.IsNullOrEmpty(gitLibcurl);
        if (useEasy) Easy.Load(gitLibcurl);
        Console.WriteLine($"HTTP/1.1 127.0.0.1 .NET {Environment.Version}, wall time includes GET, disk write, close, length and full read-back verification. Warm-up excluded.");
        Console.WriteLine("bytes keepalive client           jobs newTCP p50_ms p95_ms MB/s");
        foreach (int bytes in new[]{32768,1048576})
        foreach (bool keep in new[]{false,true})
        {
            using var origin = new Origin(keep, bytes);
            using var native = new Native(origin.Url);
            using var tcp = new FixedLength();
            using var easy = useEasy ? new Easy(origin.Url) : null;
            using var http = new HttpClient(new SocketsHttpHandler {
                UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
                ConnectCallback = async (ctx, ct) => {
                    var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay=true };
                    try {
                        await s.ConnectAsync(IPAddress.Loopback, origin.Url.Port, ct);
                        return new NetworkStream(s, ownsSocket:true);
                    } catch { s.Dispose(); throw; }
                }
            }) { Timeout = TimeSpan.FromSeconds(5) };
            string[] names = { "WinHTTP", "ConnectCallback", "system-curl", "TcpClient" };
            if (useEasy) names = names.Append("libcurl").ToArray();
            var times = names.Select(_ => new double[runs]).ToArray();
            var opens = new int[names.Length];
            for (int round = -1; round < runs; round++)
            for (int j = 0; j < names.Length; j++)
            {
                int i = (round+j+names.Length)%names.Length;
                string path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".bin");
                int previous = origin.Connections;
                var timer = Stopwatch.StartNew();
                try {
                    if (i == 0) native.Get(origin.Url,path);
                    else if (i == 1) {
                        using var response = await http.GetAsync(origin.Url, HttpCompletionOption.ResponseHeadersRead);
                        if (response.StatusCode != HttpStatusCode.OK) throw new IOException("HTTP status");
                        using var file = File.Open(path,FileMode.CreateNew);
                        using var timeout = new CancellationTokenSource(5000);
                        await response.Content.CopyToAsync(file, timeout.Token);
                    } else if (i == 2) Curl(origin.Url, path);
                    else if (i == 3) tcp.Get(origin.Url,path,keep,bytes);
                    else easy.Get(path);
                    if (new FileInfo(path).Length != bytes || !File.ReadAllBytes(path).AsSpan().SequenceEqual(origin.Body))
                        throw new IOException("Invalid payload");
                    timer.Stop();
                } finally { File.Delete(path); }
                if (round >= 0) {
                    opens[i] += origin.Connections - previous;
                    times[i][round] = timer.Elapsed.TotalMilliseconds;
                }
            }
            if (origin.Requests != (runs+1)*names.Length) throw new IOException("Duplicate or missing requests");
            for (int i=0; i<names.Length; i++) {
                var a = times[i];
                Array.Sort(a);
                Console.WriteLine($"{bytes,7} {keep,5} {names[i],16} {runs,4} {opens[i],5} {a[(runs-1)/2],6:F2} {a[(int)Math.Ceiling(0.95*runs)-1],6:F2} {bytes*runs/a.Sum()/1000,6:F1}");
            }
        }
    }
}
'@
[void][PoolPrototype]::Run($folder, $Runs, $dll).GetAwaiter().GetResult()
