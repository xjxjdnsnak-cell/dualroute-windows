using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace DualRoute
{
    internal sealed class TrialCloseException : InvalidOperationException
    {
        public TrialCloseException() : base("无法确认临时规则已撤销，请关闭试用窗口并核对连接。") { }
    }

    internal static class TrialSafety
    {
        // Bind to the original main processes, or the running components if the
        // group's main executable is not running. A reused PID is not a match.
        internal static Action Watch(string[] paths, string[] stamps, DiscoveredProcess[] running,
            Func<DiscoveredProcess, bool> stillRunning)
        {
            var selected = running.Where(p => p.Created != 0 && paths.Contains(p.Path, StringComparer.OrdinalIgnoreCase)).ToArray();
            var primary = selected.Where(p => String.Equals(p.Path, paths[0], StringComparison.OrdinalIgnoreCase)).ToArray();
            var owners = primary.Length != 0 ? primary : selected;
            return () =>
            {
                for (int i = 0; i < paths.Length; i++)
                    if (stamps[i] == null || stamps[i] != ProgramStamp.Read(paths[i]))
                        throw new IOException("程序文件已变更或无法读取，请重新选择应用。");
                if (!owners.Any(stillRunning))
                    throw new InvalidOperationException("原应用未运行或已退出，请打开应用后重新试用。");
            };
        }

        internal static bool StillRunning(DiscoveredProcess process)
        {
            long created;
            string path = ProcessNetwork.ImagePath(process.ProcessId, out created, true);
            return created == process.Created && String.Equals(path, process.Path, StringComparison.OrdinalIgnoreCase);
        }

        internal static void CheckNetwork(ObservationContext baseline, ObservationContext current)
        {
            if (!baseline.Known || !current.Known)
                throw new InvalidOperationException("无法确认当前网络环境，请稍后重试。");
            if (!baseline.Matches(current))
                throw new InvalidOperationException("网络、代理或 DNS 设置已变化，请重新试用。");
        }

        // The deadline and cancellation can close the dynamic WFP session even
        // when the observer is blocked. Never race a close against Apply itself.
        internal static void Run(IDisposable session, int milliseconds, CancellationToken stop,
            CancellationToken networkChanged, Action apply, Action<CancellationToken, Stopwatch> observe)
        {
            Action release = () =>
            {
                var current = Interlocked.Exchange(ref session, null);
                if (current != null) current.Dispose();
            };
            try
            {
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop, networkChanged))
                {
                    if (limit.IsCancellationRequested || milliseconds <= 0) return;
                    var watch = Stopwatch.StartNew();
                    apply();
                    long remaining = milliseconds - watch.ElapsedMilliseconds;
                    if (remaining <= 0) return;
                    using (limit.Token.Register(release))
                    {
                        limit.CancelAfter((int)remaining);
                        if (!limit.IsCancellationRequested) observe(limit.Token, watch);
                    }
                }
            }
            finally { release(); }
        }

        public static void RunChecked(IRuleSession policy, int milliseconds, CancellationToken stop,
            CancellationToken networkChanged, Action apply, Action<CancellationToken, Stopwatch> observe)
        {
            try { Run(policy, milliseconds, stop, networkChanged, apply, observe); }
            finally
            {
                if (!policy.ClosedCleanly) throw new TrialCloseException();
            }
        }
    }
}
