using System;

namespace DualRoute
{
    // Public reachability is a hint. Only explicit preferences can turn two
    // consistent public observations into a restriction. A veto needs no quorum.
    internal sealed class ProbeHistory
    {
        public const int LifetimeSeconds = 45;
        public ProbeSnapshot Current { get; private set; }
        public Family Candidate { get; private set; }
        public ObservationContext Context { get; private set; }
        private DateTime since4, since6;

        public void Reset(ObservationContext context = null)
        {
            Context = context;
            Current = null;
            Candidate = Family.Any;
        }

        public bool Expire(DateTime now)
        {
            if (Current == null || (now >= Current.Utc && now < Current.Utc.AddSeconds(LifetimeSeconds))) return false;
            Reset(Context);
            return true;
        }

        public void Record(ProbeSnapshot next)
        {
            Expire(next.Utc);
            if (Changed(Mode.Prefer4, next)) since4 = next.Utc;
            if (Changed(Mode.Prefer6, next)) since6 = next.Utc;
            Candidate = Policy.Select(Mode.Automatic, next, Candidate);
            Current = next;
        }

        private bool Changed(Mode mode, ProbeSnapshot next)
        {
            return Current == null || Policy.Select(mode, next, Family.Any) != Policy.Select(mode, Current, Family.Any);
        }

        public Family Restriction(Mode mode)
        {
            // There is no validated application transaction that warrants blocking
            // every other service and transport of the process in Automatic mode.
            if (mode == Mode.Automatic || mode == Mode.Windows) return Family.Any;
            if (mode == Mode.Only4 || mode == Mode.Only6) return Policy.Select(mode, null, Family.Any);
            if (Current == null || Context == null || !Context.Known || Context.Proxy) return Family.Any;
            var since = mode == Mode.Prefer4 ? since4 : since6;
            return Current.Utc - since < TimeSpan.FromSeconds(10) ? Family.Any : Policy.Select(mode, Current, Family.Any);
        }

        public string Explain()
        {
            if (Current == null) return "暂无有效公共探测。";
            string counts = "公共 TCP 443 连通数 IPv4 " + Current.Reachable4 + "/" + Current.Samples4.Length
                + "，IPv6 " + Current.Reachable6 + "/" + Current.Samples6.Length + "。";
            string reason;
            if (Candidate == Family.Any)
                reason = Current.Reachable4 == 0 ? "两族均未连通。" : "没有共同成功的探测点，无法比较。";
            else if (Current.Reachable4 != Current.Reachable6)
                reason = Candidate + " 连通点更多。";
            else
            {
                double gap = Math.Abs(Current.PairedDifference.Value);
                reason = gap < 15 ? "配对差小于 15 ms，未分出明显优势。" :
                    Candidate + " 在配对点平均快 " + gap.ToString("0.#") + " ms。";
            }
            return counts + reason + "有效至 " + Current.Time.AddSeconds(LifetimeSeconds).ToString("HH:mm:ss") + "，换网即失效。";
        }

        public string PreferenceNote(Mode mode)
        {
            if (Context == null || !Context.Known || Context.Proxy) return "环境不明或检测到代理设置，已保留双栈。";
            if (Current == null || Policy.Select(mode, Current, Family.Any) == Family.Any) return "无可用公共探测依据，已保留双栈。";
            if (Restriction(mode) == Family.Any) return "等待相隔至少 10 秒的第二次一致结果，暂时保留双栈。";
            return "已按手动优先顺序和连续可达结果限制。探测改变、过期或换网将解除当前限制。";
        }
    }
}
