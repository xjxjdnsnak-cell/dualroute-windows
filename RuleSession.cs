using System;
using System.Collections.Generic;

namespace DualRoute
{
    internal sealed class RuleSession : IDisposable
    {
        private readonly IRuleSession engine;
        private readonly Dictionary<string, string> stamps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool closed;

        public RuleSession(IRuleSession engine) { this.engine = engine; }
        public bool ClosedCleanly { get { return closed && engine.ClosedCleanly; } }

        // A replacement at the same path must not silently inherit a live filter.
        // Keep it suspended even if the original metadata reappears.
        public bool Accept(string path, string stamp)
        {
            string original;
            if (!stamps.TryGetValue(path, out original)) stamps.Add(path, stamp);
            else if (original != stamp) changed.Add(path);
            return stamp != null && !changed.Contains(path);
        }

        public void Apply(Dictionary<string, Family> rules)
        {
            if (closed) throw new ObjectDisposedException("RuleSession");
            try { engine.Apply(rules); }
            catch
            {
                // Transaction abort restores old rules. End the dynamic session
                // as well so a failed removal cannot leave those rules active.
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (closed) return;
            closed = true;
            engine.Dispose();
        }
    }
}
