using System;

namespace DualRoute
{
    internal enum TransferVariant { Legacy, Default, Classic, Fixed, Decay, Adaptive, Selective }

    // One learner per (authority, user service, size band, environment).
    // Only completed observations enter here; no access to unchosen outcomes.
    internal sealed class AdaptiveQuality
    {
        // A single small wait rarely justifies another path. Allow moderate
        // waits to accumulate over actual files, never synthetic requests.
        private const double ReviewFloorMs = 25;
        private sealed class PathState
        {
            public int Count, Failures, Healthy;
            public double Cost, Best, LastCost, LastMs, Reliability;
            public double BestMs, RecentWait;
            public DateTime Time, Start;
            public bool Failed;

            public void Observe(TransferResult result, DateTime now, bool selective)
            {
                if (Count++ == 0) Start = now;
                Time = now;
                Failed = !result.Success;
                Healthy = Failed ? 0 : Healthy + 1;
                Reliability = (Count == 1 ? 0.5 : Reliability) * 0.65 + (Failed ? 0 : 0.35);
                if (Failed) { Failures++; return; }
                LastMs = selective && result.ReadMs >= 0 ? result.ReadMs : result.ElapsedMs;
                if (selective)
                {
                    BestMs = Healthy == 1 ? LastMs : Math.Min(BestMs * 1.015, LastMs);
                    RecentWait = Healthy == 1 ? LastMs : 0.5 * (RecentWait + LastMs);
                }
                LastCost = Math.Max(0.01, LastMs) * 1000000 / Math.Max(1, result.Bytes);
                Cost = Cost == 0 ? LastCost : Cost * 0.6 + LastCost * 0.4;
                Best = Best == 0 ? LastCost : Math.Min(Best * 1.015, LastCost);
            }

            public bool Slowed
            {
                get { return !Failed && Count > 1 && LastCost > Best * 1.65 && LastMs > 8; }
            }
        }

        private readonly TransferVariant variant;
        private readonly ServiceQuality classic = new ServiceQuality();
        private PathState four = new PathState(), six = new PathState();
        private Family incumbent, last, checkFrom;
        private int run;
        internal bool Explored { get; private set; }

        public AdaptiveQuality(TransferVariant variant) { this.variant = variant; }
        internal Family PreferIdle { get; private set; }
        public void ReserveFallback() { classic.ReserveFallback(); }
        private PathState Get(Family family) { return family == Family.IPv4 ? four : six; }
        private static Family Other(Family family) { return family == Family.IPv4 ? Family.IPv6 : Family.IPv4; }

        private void Expire(DateTime now)
        {
            if (Expired(four, now) || Expired(six, now))
            {
                if (Expired(four, now)) four = new PathState();
                if (Expired(six, now)) six = new PathState();
                last = checkFrom = incumbent = Family.Any;
                run = 0;
            }
        }

        private static bool Expired(PathState path, DateTime now)
        {
            return path.Count > 0 && (now < path.Time || now - path.Start >= TimeSpan.FromMinutes(10));
        }

        public void Record(TransferResult result, DateTime now)
        {
            classic.Record(result, now);
            if (result.Used == Family.Any || variant == TransferVariant.Legacy || variant == TransferVariant.Classic ||
                variant == TransferVariant.Default) return;
            Expire(now);
            var route = Get(result.Used);
            route.Observe(result, now, variant == TransferVariant.Selective);
            if (checkFrom != Family.Any && result.Used == Other(checkFrom))
            {
                // The old incumbent slowed down. Compare the two recent tasks
                // instead of keeping the old fast period in the average.
                var prior = Get(checkFrom);
                if (!route.Failed && (prior.Failed || route.LastCost * 1.15 < prior.LastCost))
                {
                    incumbent = result.Used;
                    route.Cost = route.Best = route.LastCost;
                    prior.Cost = prior.Best = prior.LastCost;
                    route.BestMs = route.LastMs;
                    prior.BestMs = prior.LastMs;
                }
                else if (!prior.Failed) { prior.Best = prior.LastCost; prior.BestMs = prior.LastMs; }
            }
            checkFrom = Family.Any;
            run = result.Used == last ? run + 1 : 1;
            last = result.Used;
        }

        internal Family Choose(TransferRequest request, long reserved, DateTime now, out string why, bool dual = true)
        {
            PreferIdle = Family.Any;
            Explored = false;
            checkFrom = Family.Any;
            if (request.Mode != TransferMode.Performance || variant == TransferVariant.Legacy || variant == TransferVariant.Classic)
            {
                var choice = classic.Choose(request, reserved, now, out why);
                Explored = classic.Exploring;
                return choice;
            }
            Expire(now);
            if (variant == TransferVariant.Selective && !dual)
            {
                why = "候选仅有一族，按当前地址连接，不补样。";
                return Family.Any;
            }
            if (variant == TransferVariant.Default || four.Count + six.Count == 0)
            {
                why = "沿用默认地址顺序，未限制地址族。";
                return Family.Any;
            }
            string stats = "近 10 分钟内样本 IPv4 " + (four.Count - four.Failures) + "/" + four.Count +
                "、IPv6 " + (six.Count - six.Failures) + "/" + six.Count + " 完成。";
            if (four.Count == 0 || six.Count == 0)
            {
                var seen = four.Count == 0 ? six : four;
                bool continued = seen.Healthy >= 4 && seen.RecentWait >= 8 && seen.LastMs >= 5;
                if (variant == TransferVariant.Selective && !seen.Failed && seen.LastMs < ReviewFloorMs && !continued)
                {
                    // If several services share an authority, first look for the
                    // idle route that worked here. Never force a new connection.
                    if (request.Explore) PreferIdle = four.Count == 0 ? Family.IPv6 : Family.IPv4;
                    why = stats + "读取等待短，不主动补样，保留双族回退。";
                    return Family.Any;
                }
                Explored = request.Explore;
                if (Explored && variant == TransferVariant.Selective) checkFrom = last;
                why = stats + (Explored ? "用本次已授权任务核对另一族。" : "没有配对观测，保持默认。");
                return Explored ? (four.Count == 0 ? Family.IPv4 : Family.IPv6) : Family.Any;
            }
            if (variant == TransferVariant.Fixed)
            {
                if (incumbent == Family.Any)
                    incumbent = four.Failed != six.Failed ? (four.Failed ? Family.IPv6 : Family.IPv4) :
                        four.Cost < six.Cost ? Family.IPv4 : Family.IPv6;
                why = stats + "预热后固定。";
                return incumbent;
            }

            bool selective = variant == TransferVariant.Selective;
            bool adaptive = variant == TransferVariant.Adaptive || selective;
            if (adaptive && request.Explore && last != Family.Any && Get(last).Slowed && run >= 2 &&
                !Get(Other(last)).Failed && (!selective ||
                    (Get(last).LastMs >= ReviewFloorMs && Get(last).LastMs >= Get(last).BestMs + 15)))
            {
                checkFrom = last;
                Explored = true;
                why = stats + (selective ? "近期单位数据读取等待明显升高，按授权复核另一族。" :
                    "近期单位文件耗时明显升高，按授权复核另一族。");
                return Other(last);
            }
            if (four.Failed && six.Failed) incumbent = Family.Any;
            else if (four.Failed || six.Failed) incumbent = four.Failed ? Family.IPv6 : Family.IPv4;
            else if (adaptive && four.Failures > 0 && four.Healthy < 2 && six.Failures == 0) incumbent = Family.IPv6;
            else if (adaptive && six.Failures > 0 && six.Healthy < 2 && four.Failures == 0) incumbent = Family.IPv4;
            else if (!adaptive && Math.Abs(four.Reliability - six.Reliability) > 0.35)
                incumbent = four.Reliability > six.Reliability ? Family.IPv4 : Family.IPv6;
            else
            {
                double advantage = incumbent == Family.Any ? 1.15 : 1.25;
                if (four.Cost * advantage < six.Cost) incumbent = Family.IPv4;
                else if (six.Cost * advantage < four.Cost) incumbent = Family.IPv6;
            }
            if (!selective && request.Explore && last != Family.Any && run >= (adaptive ? 24 : 8))
            {
                Explored = true;
                why = stats + "按授权定期复核备选路径。";
                return Other(last);
            }
            why = stats + (incumbent == Family.Any ? "差异不足或均失败，保持默认。" :
                (four.Failed || six.Failed ? "另一族最近失败，选择 " :
                    selective ? "按已完成文件的读取等待选择 " : "按近期完整任务耗时选择 ") + incumbent + "。");
            return incumbent;
        }
    }
}
