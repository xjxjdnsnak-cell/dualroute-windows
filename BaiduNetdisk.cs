using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DualRoute
{
    // Netdisk's window and network host have different product names. The host
    // under BrowserEngine even has a blank product name on the 8.11 client.
    internal static class BaiduNetdisk
    {
        private const string Main = "BaiduNetdisk.exe";
        private const string Browser = @"module\BrowserEngine\";
        private const string Unite = Browser + "BaiduNetdiskUnite.exe";
        private static readonly string[] Components =
        {
            Main, Unite, Browser + "baidunetdiskhost.exe", "BaiduNetdiskHost.exe",
            "BaiduNetdiskRender.exe", "YunDetectService.exe"
        };
        private static readonly StringComparer SamePath = StringComparer.OrdinalIgnoreCase;

        private static string InstallFolder(string path)
        {
            foreach (string component in Components)
            {
                if (path.EndsWith("\\" + component, StringComparison.OrdinalIgnoreCase))
                    return path.Substring(0, path.Length - component.Length);
            }
            return null;
        }

        public static IEnumerable<ProgramIdentity[]> Find(IEnumerable<string> paths, Func<string, ProgramIdentity> read)
        {
            var candidates = new HashSet<string>(paths, SamePath);
            foreach (string root in candidates.Select(InstallFolder).Where(folder => folder != null).Distinct(SamePath))
            {
                var main = read(Path.Combine(root, Main));
                if (main == null || !main.IsNetdiskMain) continue;
                // Include installed helpers even if no process exists yet. Never
                // apply a directory-wide rule or match a bare name on another path.
                var files = new[] { main }.Concat(Components.Skip(1).Select(name => read(Path.Combine(root, name)))
                    .Where(file => file != null && SamePath.Equals(file.Publisher, main.Publisher))).ToArray();
                if (files.Any(file => candidates.Contains(file.Path))) yield return files;
            }
        }

        public static List<Profile> Expand(List<Profile> profiles, Func<string, ProgramIdentity> read)
        {
            var claimed = new HashSet<string>(profiles.SelectMany(profile => profile.ProgramPaths), SamePath);
            foreach (var files in Find(profiles.Select(profile => profile.Path), read))
            {
                var main = files[0];
                string root = Path.GetDirectoryName(main.Path);
                string browserFolder = Path.Combine(root, Browser);
                string windowPath = Path.Combine(root, Unite);
                var primary = profiles.FirstOrDefault(profile => SamePath.Equals(profile.Path, main.Path));
                var window = files.Any(file => SamePath.Equals(file.Path, windowPath))
                    ? profiles.FirstOrDefault(profile => SamePath.Equals(profile.Path, windowPath)) : null;
                if (primary == null && window == null) continue;

                // Unify legacy entries only when the two policies agree. Explicit
                // standalone helper rules always take precedence over discovery.
                if (primary != null && window != null && primary.Mode == window.Mode)
                {
                    var merged = new Profile(primary.Path, primary.Mode, main.Name,
                        primary.ProgramPaths.Concat(window.ProgramPaths));
                    profiles.Remove(window);
                    profiles[profiles.IndexOf(primary)] = merged;
                    primary = merged;
                    window = null;
                }
                foreach (var owner in new[] { primary, window }.Where(item => item != null))
                {
                    var paths = owner.ProgramPaths.ToList();
                    foreach (var file in files)
                    {
                        bool browser = file.Path.StartsWith(browserFolder, StringComparison.OrdinalIgnoreCase);
                        if (primary != null && window != null && browser != (owner == window)) continue;
                        if (claimed.Add(file.Path)) paths.Add(file.Path);
                    }
                    string anchor = paths.Contains(main.Path, SamePath) ? main.Path : owner.Path;
                    string name = SamePath.Equals(anchor, main.Path) ? main.Name : "百度网盘 · 浏览器";
                    profiles[profiles.IndexOf(owner)] = new Profile(anchor, owner.Mode, name, paths);
                }
            }
            return profiles;
        }
    }
}
