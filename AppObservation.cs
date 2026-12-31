using System;
using System.Collections.Generic;
using System.Linq;

namespace DualRoute
{
    // Per group, in memory only. An application outcome is a separate user
    // observation. It never credits a protocol, peer or program with success.
    internal sealed class AppObservation
    {
        private readonly Queue<Tuple<DateTime, Traffic>> samples = new Queue<Tuple<DateTime, Traffic>>();
        private bool incomplete;
        private DateTime tcpTime, dnsUntil, outcomeTime;
        private int v4, v6, waiting4, waiting6, peers;
        private DnsEvidence dns;
        private bool? completed;

        public int Revision { get; private set; }

        public void Reset()
        {
            Revision++;
            samples.Clear();
            incomplete = false;
            completed = null;
            dns = null;
            tcpTime = DateTime.MinValue;
            v4 = v6 = waiting4 = waiting6 = peers = 0;
        }

        public void Tcp(IList<ProcessNetwork.TcpCounts> counts, DateTime now)
        {
            int next = counts == null ? 0 : counts.Aggregate(17, (hash, c) => unchecked(hash * 31 + c.Peers));
            if (counts == null || next != peers)
            {
                Revision++;
                dns = null;
            }
            peers = next;
            tcpTime = counts == null ? DateTime.MinValue : now;
            v4 = counts == null ? 0 : counts.Sum(c => c.V4);
            v6 = counts == null ? 0 : counts.Sum(c => c.V6);
            waiting4 = counts == null ? 0 : counts.Sum(c => c.Pending4);
            waiting6 = counts == null ? 0 : counts.Sum(c => c.Pending6);
        }

        public bool NeedsDns(DateTime now)
        {
            return v4 + v6 > 0 && Fresh(tcpTime, now, 7) && (dns == null || now >= dnsUntil);
        }

        public void Dns(DnsEvidence evidence, int revision, DateTime started)
        {
            if (revision != Revision || evidence == null) return;
            dns = evidence;
            dnsUntil = started.AddSeconds(evidence.LifetimeSeconds);
        }

        public void Observe(Traffic traffic, DateTime now, bool lost)
        {
            incomplete = lost;
            samples.Enqueue(Tuple.Create(now, traffic));
            Trim(now);
        }

        public void ReportTask(bool success, DateTime now)
        {
            completed = success;
            outcomeTime = now;
        }

        private static bool Fresh(DateTime start, DateTime now, int seconds)
        {
            return now >= start && now - start < TimeSpan.FromSeconds(seconds);
        }

        private void Trim(DateTime now)
        {
            while (samples.Count > 12 || (samples.Count > 0 && !Fresh(samples.Peek().Item1, now, 10))) samples.Dequeue();
            if (!Fresh(outcomeTime, now, 30)) completed = null;
            if (!Fresh(tcpTime, now, 7) || now >= dnsUntil) dns = null;
        }

        public string Describe(ProbeHistory probes, Mode mode, Family applied, DateTime now)
        {
            Trim(now);
            var total = new Traffic();
            foreach (var sample in samples) total.Add(sample.Item2);
            bool tcp = Fresh(tcpTime, now, 7);
            bool four = (tcp && v4 > 0) || total.Total4 > 0;
            bool six = (tcp && v6 > 0) || total.Total6 > 0;
            bool datagrams = total.Udp4 + total.Udp6 > 0;
            string connections = tcp ? "TCP 已建立 " + v4 + " / " + v6 + "，正在连接 " + waiting4 + " / " + waiting6 +
                "（IPv4 / IPv6）。" : "暂无有效 TCP 采样。";
            string activity = samples.Count == 0 ? "暂无流量采样。" :
                incomplete ? "ETW 采样不完整。" :
                "近 10 秒采样合计 " + Traffic.Bytes(total.Total4 + total.Total6) + "，其中 UDP " +
                Traffic.Bytes(total.Udp4 + total.Udp6) + "。";
            string service = dns == null ? "" : dns.Summary + "（至 " + dnsUntil.ToLocalTime().ToString("HH:mm:ss") + "）";
            string task = completed.HasValue ? "你标记本次任务" + (completed.Value ? "已完成" : "失败") +
                "，不推断原因（至 " + outcomeTime.ToLocalTime().AddSeconds(30).ToString("HH:mm:ss") + "）。" :
                "任务结果未知，心跳、收发量和握手都不能证明任务完成。";
            string advice;
            if (completed == false) advice = applied == Family.Any ? "请分开检查登录、下载等服务。" : "建议先解除限制，再由应用重新连接。";
            else if (probes.Context == null || !probes.Context.Known || probes.Context.Proxy)
                advice = "环境不明或存在代理设置，公共直连结果可能不适用。";
            else if ((dns != null && dns.Mixed) || (four && six)) advice = "可能存在混合依赖，建议保留双栈。";
            else if (datagrams) advice = "已见 UDP，TCP 探测无法判断 UDP 或 QUIC 是否可用。";
            else if (tcp && waiting4 + waiting6 > 0) advice = "有连接仍在建立，单次快照无法确认故障。";
            else if ((four && probes.Candidate == Family.IPv6) || (six && probes.Candidate == Family.IPv4))
                advice = "应用已使用公共探测未选中的协议，建议保留双栈。";
            else if (mode != Mode.Automatic) advice = "";
            else if (!tcp || incomplete || probes.Candidate == Family.Any || (!four && !six) ||
                (probes.Current.Reachable4 == probes.Current.Reachable6 && Math.Abs(probes.Current.PairedDifference.Value) < 15))
                advice = "证据不足，建议跟随 Windows。";
            else advice = "可优先核对 " + probes.Candidate + " 上的目标服务，保留另一族回退。";

            string state = mode == Mode.Automatic ? "自动建议，跟随 Windows。" :
                mode == Mode.Windows ? "仅观察，跟随 Windows。" :
                applied == Family.Any ? "当前未施加限制。" : "已按手动策略限制为 " + applied + "。";
            return state + advice + "\n" + task + "\n" + connections + activity +
                (service.Length == 0 ? "" : "\n" + service) + "\n" + probes.Explain();
        }
    }
}
