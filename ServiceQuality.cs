using System;
using System.Collections.Generic;
using System.Linq;

namespace DualRoute
{
    internal enum TransferMode { SystemDefault, Serial, Performance, Economy, Strict6 }

    internal sealed class TransferRequest
    {
        public Uri Target;
        public string Service = "", EnvironmentId = "", Output, Pin6 = "", Sha256 = "";
        public TransferMode Mode;
        public long ExpectedBytes, Budget4, MinimumBytesPerSecond;
        public decimal UnitPrice4, UnitPrice6;
        public decimal MaximumFallbackCost = Decimal.MaxValue;
        public IProgress<long> Progress = null;
        public bool AllowPaid4, Explore, Lab = false;
        public bool DirectConfirmed = false, DnsConfirmed = false;
        public int AuthorizedRevision;
        public bool Compatibility = false;
    }

    internal sealed class TransferResult
    {
        public bool Success;
        public Family Used;
        public long Bytes, PeakBytes;
        public double ConnectMs = -1, TlsMs = -1, FirstByteMs = -1, ElapsedMs, CpuMs, LongestPauseMs;
        public string Reason;
        internal int ExitCode, Status;
        internal bool BeforeRequest, Reused, Explored;
        // Aggregate timing only. ReadMs measures time inside socket/TLS reads,
        // never a substitute for the end-to-end result or a billable byte count.
        internal double ReadMs = -1, ContextMs, PrepareMs, TransferMs, FinishMs;
        internal bool QuickContext;
        public decimal Estimate(TransferRequest request)
        {
            return Bytes / 1000000000m * (Used == Family.IPv4 ? request.UnitPrice4 : request.UnitPrice6);
        }
        public double Speed { get { return Success && ElapsedMs > 0 ? Bytes * 1000.0 / ElapsedMs : 0; } }
    }

    // Each sample is one requested task. No synthetic background transfers.
    // Only summaries live here. No URLs, filenames, headers or body data.
    internal sealed class ServiceQuality
    {
        private sealed class Sample
        {
            internal DateTime Time;
            internal bool Success;
            internal double Rate;
        }

        private readonly List<Sample> four = new List<Sample>(), six = new List<Sample>();
        private Family incumbent;
        private int paidRun, selectedRun;
        internal bool Exploring { get; private set; }
        private const int Minimum = 3;

        private void Trim(DateTime now)
        {
            Predicate<Sample> stale = s => s.Time > now || now - s.Time >= TimeSpan.FromMinutes(10);
            four.RemoveAll(stale);
            six.RemoveAll(stale);
            if (four.Count < Minimum || six.Count < Minimum) incumbent = Family.Any;
            if (six.Count == 0) paidRun = 0;
        }

        internal void Record(TransferResult result, DateTime now)
        {
            Trim(now);
            if (result.Used == Family.Any) return;
            var bucket = result.Used == Family.IPv4 ? four : six;
            if (bucket.Count == 7) bucket.RemoveAt(0);
            bucket.Add(new Sample { Time = now, Success = result.Success, Rate = result.Speed });
            if (result.Used == Family.IPv6) paidRun = 0;
            selectedRun = result.Used == incumbent && result.Success ? selectedRun + 1 : 0;
        }

        // A rejected, cancelled or unverifiable response can still cost money.
        internal void ReserveFallback() { paidRun++; }

        private static double Median(IEnumerable<double> source)
        {
            var values = source.OrderBy(n => n).ToArray();
            if (values.Length == 0) return 0;
            return (values[values.Length / 2] + values[(values.Length - 1) / 2]) / 2;
        }

        private static double Rate(List<Sample> samples)
        {
            return Median(samples.Where(s => s.Success).Select(s => s.Rate));
        }

        private static double Completion(List<Sample> samples)
        {
            return samples.Count == 0 ? 0 : (double)samples.Count(s => s.Success) / samples.Count;
        }

        private static string Describe(List<Sample> samples)
        {
            return samples.Count(s => s.Success) + "/" + samples.Count + " 完成，中位 " +
                (Rate(samples) / 1000000).ToString("0.##") + " MB/s";
        }

        internal Family Choose(TransferRequest request, long reserved, DateTime now, out string why)
        {
            Exploring = false;
            Trim(now);
            if (request.Mode == TransferMode.Strict6)
            {
                why = "仅允许 IPv6 目标连接，无 IPv4 回退。";
                return Family.IPv6;
            }
            if (request.Mode == TransferMode.Economy)
            {
                string evidence = "可用样本 IPv6 " + Describe(six) + "。";
                if (!request.AllowPaid4 || request.ExpectedBytes <= 0 || reserved < 0 ||
                    reserved > request.Budget4 || request.Budget4 - reserved < request.ExpectedBytes ||
                    request.ExpectedBytes / 1000000000m * request.UnitPrice4 > request.MaximumFallbackCost)
                {
                    why = evidence + "未授权 IPv4 或剩余额度不足。";
                    return Family.IPv6;
                }
                // A single outage or fast handshake cannot authorize a paid path.
                if (six.Count >= Minimum && paidRun < 2 &&
                    six.Skip(six.Count - 2).All(s => !s.Success || s.Rate < request.MinimumBytesPerSecond))
                {
                    why = evidence + "最近两次低于最低要求，本次按授权使用 IPv4。";
                    return Family.IPv4;
                }
                why = evidence + (paidRun >= 2 ? "回到 IPv6 复核。" : "经济优先，保留 IPv6。");
                return Family.IPv6;
            }
            if (request.Mode != TransferMode.Performance)
            {
                why = "对照客户端";
                return request.Mode == TransferMode.Serial ? Family.IPv6 : Family.Any;
            }

            string stats = "可用样本 IPv4 " + Describe(four) + "，IPv6 " + Describe(six) + "。";
            if (four.Count < Minimum || six.Count < Minimum)
            {
                if (request.Explore && four.Count + six.Count > 0)
                {
                    Exploring = true;
                    why = stats + "本次按授权补充样本。";
                    return four.Count < six.Count ? Family.IPv4 : Family.IPv6;
                }
                why = stats + "样本不足，沿用客户端默认选择。";
                return Family.Any;
            }

            // Reliability precedes speed. Require a material gap; a reversal
            // needs more evidence than first selection. Forget failed incumbents.
            double successGap = Completion(four) - Completion(six);
            Family next = incumbent;
            if (Math.Abs(successGap) >= 0.25) next = successGap > 0 ? Family.IPv4 : Family.IPv6;
            else if (Completion(four) >= 0.8 && Completion(six) >= 0.8)
            {
                double rate4 = Rate(four), rate6 = Rate(six);
                if (rate4 > rate6 * (incumbent == Family.IPv6 ? 1.4 : 1.2)) next = Family.IPv4;
                else if (rate6 > rate4 * (incumbent == Family.IPv4 ? 1.4 : 1.2)) next = Family.IPv6;
            }
            else next = Family.Any;
            if (next != Family.Any)
            {
                var current = next == Family.IPv4 ? four : six;
                if (Completion(current) < 0.6 || !current.Last().Success) next = Family.Any;
            }
            if (next != incumbent) selectedRun = 0;
            incumbent = next;
            if (request.Explore && selectedRun >= 12 && next != Family.Any)
            {
                Exploring = true;
                why = stats + "按授权用本次任务复核备选路径。";
                return next == Family.IPv4 ? Family.IPv6 : Family.IPv4;
            }
            why = stats + (next == Family.Any ? "证据不足，保留默认回退。" : "按完成率与有效速度优先 " + next + "。");
            return next;
        }
    }
}
