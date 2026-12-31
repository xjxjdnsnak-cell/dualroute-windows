using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace DualRoute
{
    internal static class TrialSafetyTests
    {
        private sealed class FakeSession : IDisposable
        {
            public int Releases;
            public void Dispose() { Interlocked.Increment(ref Releases); }
        }

        private static void Check(bool ok, string message)
        {
            if (!ok) throw new Exception("Trial: " + message);
        }

        private static void Expect<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T) { return; }
            throw new Exception("Trial expected " + typeof(T).Name);
        }

        public static void Run()
        {
            foreach (string cause in new[] { "before", "stop", "network", "during apply", "update failure", "meter failure", "deadline" })
            using (var stop = new CancellationTokenSource())
            using (var network = new CancellationTokenSource())
            {
                var session = new FakeSession();
                bool applied = false, observed = false;
                if (cause == "before") stop.Cancel();
                Action run = () => TrialSafety.Run(session, cause == "deadline" ? 100 : 30000, stop.Token, network.Token,
                    () =>
                    {
                        applied = true;
                        if (cause == "update failure") throw new IOException();
                        if (cause == "during apply") network.Cancel();
                    },
                    (limit, elapsed) =>
                    {
                        observed = true;
                        if (cause == "meter failure") throw new IOException();
                        if (cause == "stop") stop.Cancel();
                        if (cause == "network") network.Cancel();
                        // Simulate an observer that cannot return on time.
                        Check(SpinWait.SpinUntil(() => Volatile.Read(ref session.Releases) == 1, 3000),
                            "session remained active during a stalled sample: " + cause);
                        Check(limit.IsCancellationRequested, "observer was not cancelled");
                    });
                if (cause.EndsWith("failure", StringComparison.Ordinal)) Expect<IOException>(run);
                else run();
                Check(applied == (cause != "before"), "unexpected apply: " + cause);
                Check(observed == (applied && cause != "during apply" && cause != "update failure"), "unexpected sample: " + cause);
                Check(session.Releases == 1, "session not closed exactly once: " + cause);
            }

            string path = Launcher.ExePath;
            string[] files = { path };
            string[] stamps = { ProgramStamp.Read(path) };
            int id;
            using (var self = Process.GetCurrentProcess()) id = self.Id;
            long created;
            Check(String.Equals(ProcessNetwork.ImagePath(id, out created, true), path, StringComparison.OrdinalIgnoreCase)
                && created != 0, "own process identity");
            var owner = new DiscoveredProcess(id, 0, created, path);
            var reused = new DiscoveredProcess(id, 0, created - 1, path);
            TrialSafety.Watch(files, stamps, new[] { reused, owner }, TrialSafety.StillRunning)();
            Expect<InvalidOperationException>(TrialSafety.Watch(files, stamps, new[] { reused }, TrialSafety.StillRunning));
            Expect<InvalidOperationException>(TrialSafety.Watch(files, stamps, new DiscoveredProcess[0], TrialSafety.StillRunning));
            Expect<IOException>(TrialSafety.Watch(files, new[] { "old stamp" }, new[] { owner }, TrialSafety.StillRunning));

            var baseline = new ObservationContext(1, false);
            TrialSafety.CheckNetwork(baseline, new ObservationContext(1, false));
            foreach (var changed in new[] { new ObservationContext(2, false), new ObservationContext(1, true),
                new ObservationContext(1, false, false) })
            {
                var session = new FakeSession();
                Expect<InvalidOperationException>(() => TrialSafety.Run(session, 30000,
                    CancellationToken.None, CancellationToken.None, () => { },
                    (limit, elapsed) => TrialSafety.CheckNetwork(baseline, changed)));
                Check(session.Releases == 1, "network change retained trial rules");
            }
        }
    }
}
