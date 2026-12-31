using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media.Imaging;
using Microsoft.Win32.SafeHandles;

namespace DualRoute
{
    internal sealed class ProgramIdentity
    {
        private static readonly StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;
        private readonly string product;
        private readonly string description;
        public string Path { get; private set; }
        public string FileName { get { return System.IO.Path.GetFileName(Path); } }
        public string Publisher { get; private set; }
        internal bool IsNetdiskMain
        {
            get { return FileName.Equals("BaiduNetdisk.exe", IgnoreCase) && Publisher.Equals("Baidu.com, Inc.", IgnoreCase)
                && product.Equals("BaiduYunGuanjia Application", IgnoreCase); }
        }
        public string Name
        {
            get
            {
                if (IsNetdiskMain) return "百度网盘";
                if (IsWindowsComponent || product.Length == 0 || product.StartsWith("Microsoft Office", IgnoreCase))
                    return description.Length == 0 ? System.IO.Path.GetFileNameWithoutExtension(Path) : description;
                return product;
            }
        }

        private bool IsWindowsComponent
        {
            get { return product.IndexOf("Operating System", IgnoreCase) >= 0 || product.IndexOf("操作系统", IgnoreCase) >= 0; }
        }

        internal ProgramIdentity(string path, string product, string description, string publisher)
        {
            Path = path;
            this.product = (product ?? "").Trim();
            this.description = (description ?? "").Trim();
            Publisher = (publisher ?? "").Trim();
        }

        public static ProgramIdentity Read(string path)
        {
            try
            {
                var metadata = FileVersionInfo.GetVersionInfo(path);
                return new ProgramIdentity(path, metadata.ProductName, metadata.FileDescription, metadata.CompanyName);
            }
            catch (IOException) { return new ProgramIdentity(path, null, null, null); }
            catch (UnauthorizedAccessException) { return new ProgramIdentity(path, null, null, null); }
            catch (Win32Exception) { return new ProgramIdentity(path, null, null, null); }
        }

        public bool CouldBelongTo(ProgramIdentity owner, bool hasWindow, bool ownerHasWindow)
        {
            if (IsWindowsComponent || owner.IsWindowsComponent || product.Length == 0 || owner.product.Length == 0
                || Publisher.Length == 0 || !String.Equals(Publisher, owner.Publisher, IgnoreCase)) return false;

            string folder = System.IO.Path.GetDirectoryName(owner.Path);
            if (String.IsNullOrEmpty(folder) || folder == System.IO.Path.GetPathRoot(owner.Path)
                || !Path.StartsWith(folder.TrimEnd('\\') + "\\", IgnoreCase)) return false;

            bool helper = FileName.IndexOf("helper", IgnoreCase) >= 0 || FileName.IndexOf("subprocess", IgnoreCase) >= 0;
            if (hasWindow && ownerHasWindow && !helper) return false;
            return String.Equals(product, owner.product, IgnoreCase) || (helper && product.StartsWith(owner.product + " ", IgnoreCase));
        }
    }

    internal sealed class DiscoveredProcess
    {
        public readonly int ProcessId, ParentId;
        public readonly long Created;
        public readonly string Path;

        public DiscoveredProcess(int processId, int parentId, long created, string path)
        {
            ProcessId = processId;
            ParentId = parentId;
            Created = created;
            Path = path;
        }
    }

    internal sealed class AppWindow
    {
        public readonly string Path, Title;
        public AppWindow(string path, string title) { Path = path; Title = title; }
    }

    internal sealed class AppCandidate
    {
        private readonly ProgramIdentity main;
        private readonly string[] titles;
        public string Name { get { return main.Name; } }
        public string MainPath { get { return main.Path; } }
        public string Title { get { return titles.FirstOrDefault() ?? ""; } }
        public bool HasWindow { get { return titles.Length > 0; } }
        public string Subtitle
        {
            get
            {
                if (String.Equals(Title, "dummyLayeredWnd", StringComparison.OrdinalIgnoreCase)) return main.FileName;
                if (HasWindow && !String.Equals(Name, Title, StringComparison.CurrentCultureIgnoreCase)) return Title;
                return main.Publisher.Length > 0 ? main.Publisher : main.FileName;
            }
        }
        public ProgramIdentity[] Programs { get; private set; }
        public BitmapSource Icon { get; private set; }
        public string Initial { get { return Name.Substring(0, 1).ToUpperInvariant(); } }

        public AppCandidate(ProgramIdentity main, IEnumerable<ProgramIdentity> companions, IEnumerable<string> titles, bool loadIcon)
        {
            this.main = main;
            this.titles = titles.Where(title => title.Length > 0).Distinct(StringComparer.CurrentCultureIgnoreCase).ToArray();
            Programs = new[] { main }.Concat(companions).ToArray();
            if (loadIcon) Icon = ProcessNetwork.ReadIcon(main.Path);
        }

        public bool Matches(string term)
        {
            return Name.IndexOf(term, StringComparison.CurrentCultureIgnoreCase) >= 0
                || titles.Any(title => title.IndexOf(term, StringComparison.CurrentCultureIgnoreCase) >= 0)
                || Programs.Any(program => program.Path.IndexOf(term, StringComparison.CurrentCultureIgnoreCase) >= 0);
        }

        public static AppCandidate ForFile(string path)
        {
            var netdisk = BaiduNetdisk.Find(new[] { path }, ProgramIdentity.Read).FirstOrDefault();
            if (netdisk != null) return new AppCandidate(netdisk[0], netdisk.Skip(1), new string[0], true);
            return new AppCandidate(ProgramIdentity.Read(path), new ProgramIdentity[0], new string[0], true);
        }
    }

    internal static class ApplicationDiscovery
    {
        private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

        public static AppCandidate[] Read(string excludePath)
        {
            var processes = ReadProcesses(excludePath);
            var paths = processes.ToDictionary(process => process.ProcessId, process => process.Path);
            var windows = new List<AppWindow>();
            EnumWindows((hwnd, unused) =>
            {
                var window = DescribeWindow(hwnd, id => { string path; return paths.TryGetValue(id, out path) ? path : null; });
                if (window != null) windows.Add(window);
                return true;
            }, IntPtr.Zero);

            return Group(processes, windows, ProgramIdentity.Read, true);
        }

        internal static AppCandidate[] Group(DiscoveredProcess[] processes, IEnumerable<AppWindow> windows,
            Func<string, ProgramIdentity> readIdentity, bool loadIcons)
        {
            var byId = processes.ToDictionary(process => process.ProcessId);
            var byPath = processes.GroupBy(process => process.Path, PathComparer).ToArray();
            var identity = byPath.ToDictionary(group => group.Key, group => readIdentity(group.Key), PathComparer);
            var titles = windows.ToLookup(window => window.Path, window => window.Title, PathComparer);
            var ownerByPath = byPath.ToDictionary(group => group.Key, group =>
            {
                var owners = group.Select(process => FindOwner(process, byId, identity, titles)).Distinct(PathComparer).ToArray();
                return owners.Length == 1 ? owners[0] : group.Key;
            }, PathComparer);

            foreach (var files in BaiduNetdisk.Find(identity.Keys, readIdentity))
            {
                foreach (var file in files)
                {
                    identity[file.Path] = file;
                    ownerByPath[file.Path] = files[0].Path;
                }
            }

            return ownerByPath.Keys.GroupBy(path => RootForPath(path, ownerByPath), PathComparer)
                .Select(group => new AppCandidate(identity[group.Key], group.Where(path => !PathComparer.Equals(path, group.Key))
                    .Select(path => identity[path]).OrderBy(program => program.FileName, StringComparer.CurrentCultureIgnoreCase),
                    new[] { group.Key }.Concat(group).SelectMany(path => titles[path]), loadIcons))
                .OrderBy(candidate => candidate.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(candidate => candidate.MainPath, PathComparer).ToArray();
        }

        private static string RootForPath(string path, Dictionary<string, string> owners)
        {
            var seen = new HashSet<string>(PathComparer);
            while (!PathComparer.Equals(path, owners[path]))
            {
                if (!seen.Add(path)) return seen.OrderBy(candidate => candidate, PathComparer).First();
                path = owners[path];
            }
            return path;
        }

        private static string FindOwner(DiscoveredProcess process, Dictionary<int, DiscoveredProcess> byId,
            Dictionary<string, ProgramIdentity> identity, ILookup<string, string> titles)
        {
            string owner = process.Path;
            var current = process;
            DiscoveredProcess parent;
            var seen = new HashSet<int> { current.ProcessId };
            while (byId.TryGetValue(current.ParentId, out parent) && seen.Add(parent.ProcessId)
                && parent.Created > 0 && current.Created >= parent.Created)
            {
                if (!PathComparer.Equals(process.Path, parent.Path) && identity[process.Path].CouldBelongTo(identity[parent.Path],
                    titles.Contains(process.Path), titles.Contains(parent.Path))) owner = parent.Path;
                current = parent;
            }
            return owner;
        }

        internal static AppWindow AtPoint(int x, int y, string excludePath)
        {
            IntPtr hwnd = WindowFromPoint(new ScreenPoint { X = x, Y = y });
            if (hwnd == IntPtr.Zero) return null;
            return DescribeWindow(GetAncestor(hwnd, 2), id =>
            {
                string path = ProcessNetwork.ImagePath(id);
                return path == null || PathComparer.Equals(path, excludePath) ? null : path;
            });
        }

        internal static AppWindow AtCursor(string excludePath)
        {
            ScreenPoint position;
            return GetCursorPos(out position) ? AtPoint(position.X, position.Y, excludePath) : null;
        }

        private static AppWindow DescribeWindow(IntPtr hwnd, Func<int, string> findPath)
        {
            if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || hwnd == GetShellWindow()) return null;
            int cloaked;
            if (DwmGetWindowAttribute(hwnd, 14, out cloaked, sizeof(int)) == 0 && cloaked != 0) return null;
            var title = new StringBuilder(512);
            if (GetWindowTextW(hwnd, title, title.Capacity) == 0) return null;

            int process;
            GetWindowThreadProcessId(hwnd, out process);
            string path = findPath(process);
            if (path == null) return null;
            if (PathComparer.Equals(Path.GetFileName(path), "ApplicationFrameHost.exe"))
            {
                string childPath = null;
                EnumChildWindows(hwnd, (child, unused) =>
                {
                    if (!IsWindowVisible(child)) return true;
                    int childId;
                    GetWindowThreadProcessId(child, out childId);
                    if (childId == process) return true;
                    var className = new StringBuilder(64);
                    GetClassNameW(child, className, className.Capacity);
                    if (!String.Equals(className.ToString(), "Windows.UI.Core.CoreWindow", StringComparison.Ordinal)) return true;
                    childPath = findPath(childId);
                    return childPath == null;
                }, IntPtr.Zero);
                if (childPath == null) return null;
                path = childPath;
            }

            return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? new AppWindow(path, title.ToString().Trim()) : null;
        }

        internal static DiscoveredProcess[] ReadProcesses(string excludePath)
        {
            var processes = new List<DiscoveredProcess>();
            uint session;
            using (var current = Process.GetCurrentProcess()) session = (uint)current.SessionId;
            using (var snapshot = CreateToolhelp32Snapshot(2, 0))
            {
                if (snapshot.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf(typeof(ProcessEntry)) };
                if (!Process32FirstW(snapshot, ref entry)) throw new Win32Exception(Marshal.GetLastWin32Error());
                do
                {
                    uint processSession;
                    if (!ProcessIdToSessionId(entry.Id, out processSession) || processSession != session) continue;
                    long created;
                    string path = ProcessNetwork.ImagePath((int)entry.Id, out created, true);
                    if (path != null && !PathComparer.Equals(path, excludePath) && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        processes.Add(new DiscoveredProcess((int)entry.Id, (int)entry.ParentId, created, path));
                } while (Process32NextW(snapshot, ref entry));
            }
            return processes.ToArray();
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry
        {
            public uint Size, Usage, Id;
            public UIntPtr Heap;
            public uint Module, Threads, ParentId;
            public int Priority;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ScreenPoint { public int X, Y; }
        private delegate bool WindowCallback(IntPtr hwnd, IntPtr parameter);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint process);
        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool ProcessIdToSessionId(uint process, out uint session);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool EnumChildWindows(IntPtr parent, WindowCallback callback, IntPtr parameter);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr GetShellWindow();
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int process);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetWindowTextW(IntPtr hwnd, StringBuilder title, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int GetClassNameW(IntPtr hwnd, StringBuilder className, int size);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr WindowFromPoint(ScreenPoint point);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool GetCursorPos(out ScreenPoint point);
        [DllImport("dwmapi.dll", ExactSpelling = true)]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
    }
}
