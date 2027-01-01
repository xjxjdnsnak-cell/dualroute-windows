"""Offline audit, Python 3.10+ standard library. No client or network is started.

python -I -B checks/AnalyzeAdaptive.py --legacy bin/DualRoute-1.5.0-experiments.zip
python -I -B checks/AnalyzeAdaptive.py run1.csv run2.csv --count 20 --scenario all --out bin/checks/adaptive-report
"""

import argparse
import csv
import math
import random
from collections import defaultdict
from dataclasses import dataclass
from functools import lru_cache
from itertools import accumulate, product
from pathlib import Path
from statistics import mean
from zipfile import ZipFile


def require(condition, detail):
    if not condition:
        raise ValueError(detail)


def crossing(savings):
    """One-based first and sustained positive cumulative saving; ties are not wins."""
    first = next((i for i, value in enumerate(savings, 1) if value > 0), None)
    last_loss = max((i for i, value in enumerate(savings, 1) if value <= 0), default=0)
    return first, last_loss + 1 if last_loss < len(savings) else None


def legacy(archive):
    # 1.5 creates a fresh client for each negative round. Only the last such client
    # survives into training and holdout. Do not concatenate the other cold starts.
    names = ["WinHTTP", "curl-raw", "curl", "serial", "v1.4", "performance"]
    print("run reference N baseline_ms performance_ms saved_ms first sustained elapsed_at_first_ms")
    with ZipFile(archive) as z:
        for run in "AB":
            rows = {}
            for line in z.read(f"quality-{run}.txt").decode("utf-8-sig").splitlines():
                if not line.startswith("RAW two-routes "):
                    continue
                _, _, name, *fields = line.split()
                data = dict(s.split("=") for s in fields)
                key = name, int(data["round"])
                require(key not in rows and data["ok"] == "1" and data["gets"] == "2", line)
                # File precision is 0.01 ms. Use integer ticks when testing for ties.
                rows[key] = round(float(data["ms"]) * 100), int(data["v4"]) + int(data["v6"])
            require(set(rows) == {(n, i) for n in names for i in range(-3, 17)}, "1.5 matrix incomplete")
            series = range(-1, 17)
            for i in series:
                require(len({rows[n, i][1] for n in names}) == 1, f"unpaired 1.5 payload round {i}")
            perf = list(accumulate(rows["performance", i][0] for i in series))
            for name in names[:-1]:
                ref = list(accumulate(rows[name, i][0] for i in series))
                savings = [a - b for a, b in zip(ref, perf)]
                first, sustained = crossing(savings)
                print(run, name, len(series), f"{ref[-1]/100:.2f}", f"{perf[-1]/100:.2f}",
                      f"{savings[-1]/100:.2f}", first, sustained,
                      f"{perf[first-1]/100:.2f}" if first else "-")


FIELDS = ("seed split scenario reuse arm session task step service bytes ok status family ms ttfb_ms "
          "connect_ms conn_id new_conn rx4 rx6 tx4 tx6 cpu_ms peak_bytes interruptions explore reason env "
          "delay4_ms delay6_ms fault4 fault6 change_at order allowed reported_reuse").split()
STAGES = "context_ms prepare_ms transfer_ms finish_ms read_ms quick_context sha256".split()
PLAN = "service bytes env delay4_ms delay6_ms fault4 fault6 change_at sha256".split()
TEXT = set("split scenario arm service reason env fault4 fault6".split())
FLOATS = {"ms", "cpu_ms", "ttfb_ms", "connect_ms", "delay4_ms", "delay6_ms"}
OPTIONAL = {"ttfb_ms", "connect_ms", "reported_reuse", "peak_bytes"}
ARMS = {0: "ABCDEFGIJKNW", 1: "ADEFGIJKNW"}
FLOATS.update(STAGES[:5])
OPTIONAL.add("read_ms")
WINDOWS = {1, 3, 5, 10, 20, 50}
SCENARIOS = set("healthy pair reverse drift intermittent network noexplore sizes".split())
EXTRA = set("small fast4 fast6 subtle silent".split())


def read_rows(path, legacy_pair=False):
    seen = {}
    with path.open(encoding="utf-8-sig", newline="") as f:
        reader = csv.DictReader(f)
        require(reader.fieldnames in (FIELDS, FIELDS+STAGES), f"unknown schema: {path}")
        for index, row in enumerate(reader, 2):
            where = f"{path.name}:{index}"
            require(None not in row and None not in row.values(), f"{where}: malformed record")
            for key in reader.fieldnames:
                value = row[key]
                if key in TEXT:
                    require(value, f"{where}: empty {key}")
                elif not value and key in OPTIONAL:
                    row[key] = None
                else:
                    number = (float if key in FLOATS else int)(value)
                    require(math.isfinite(number) and number >= 0, f"{where}: invalid {key}")
                    row[key] = number
            if reader.fieldnames == FIELDS:
                require(row["arm"] in "ABCDEFG", f"{where}: missing stage metrics")
                row.update(dict.fromkeys(STAGES))
            else:
                require(row["quick_context"] in (0, 1) and row["sha256"] in (0, 1), where)
                require(not row["quick_context"] or row["arm"] in "IJKN", f"{where}: unexpected context reuse")
                require(sum(row[k] for k in STAGES[:4]) <= row["ms"] + .001, f"{where}: stage time overflow")
                require((row["read_ms"] or 0) <= row["transfer_ms"] + .001, f"{where}: read time overflow")
            for flag in ("ok", "new_conn", "explore", "allowed", "reuse"):
                require(row[flag] in (0, 1), f"{where}: invalid {flag}")
            require(row["arm"] in set(ARMS[row["reuse"]]) and row["family"] in (4, 6)
                    and row["split"] in ("dev", "holdout") and row["ms"] > 0
                    and row["scenario"] in (SCENARIOS | EXTRA) and row["env"] in ("A", "B")
                    and row["session"] and row["conn_id"] and row["bytes"] and 1 <= row["task"] <= 1000, where)
            expected = row["scenario"] != "noexplore" and row["arm"] in "CEFGJKN"
            if legacy_pair:
                i = row["task"] - 2
                q = abs(i) % 3 if i < 7 else i % 4
                size = (384 if i < 7 else 576) + 64*q
                delay = (115 + 14*q if i < 7 else 146 + 16*q) // 3 * 3
                require(row["scenario"] == "pair" and row["split"] == "dev" and row["bytes"] == 1024*size
                        and (row["delay4_ms"], row["delay6_ms"]) == ((12, delay) if row["step"] == 1 else (delay, 12)),
                        f"{where}: not the published 1.5 two-service trace")
                expected = expected and 0 <= i < 7
            require(row["allowed"] == expected, f"{where}: exploration authorization differs from plan")
            require(not row["explore"] or row["allowed"], f"{where}: unauthorized exploration")
            require(row["reuse"] or row["new_conn"], f"{where}: reused in fresh mode")
            require(row["reported_reuse"] in (None, 0, 1), f"{where}: invalid reuse report")
            require(row["reported_reuse"] != row["new_conn"], f"{where}: client/server reuse conflict")
            replies = {"none": (1, 200, "ok", row["bytes"]), "503": (0, 503, "503", 0),
                       "cut": (0, 200, "cut", row["bytes"] // 4)}
            require(all(row[k] in replies for k in ("fault4", "fault6")), f"{where}: unknown fault")
            response = row["ok"], row["status"], row["reason"], row["rx4"] + row["rx6"]
            require(response == replies[row[f"fault{row['family']}"]] and
                    row[f"rx{10-row['family']}"] == row["tx4"] == row["tx6"] == 0,
                    f"{where}: incoherent response or byte accounting")
            cid = row["conn_id"]
            owner = tuple(row[k] for k in ("seed", "split", "scenario", "reuse", "arm", "session", "family"))
            require(row["new_conn"] == (cid not in seen) and seen.setdefault(cid, owner) == owner,
                    f"{where}: duplicate or cross-arm connection")
            yield row


@dataclass
class Task:
    steps: list

    def __post_init__(self):
        self.ms = math.fsum(s["ms"] for s in self.steps)
        self.ok = all(s["ok"] for s in self.steps)
        self.useful = sum(s["bytes"] for s in self.steps) if self.ok else 0
        # The oracle knows only fixture faults and waits, never client overhead.
        self.optimal = self.ok
        for s in self.steps:
            waits = [s[f"delay{v}_ms"] for v in (4, 6) if s[f"fault{v}"] == "none"]
            s["ideal"] = min(waits) if waits else None
            s["excess"] = s[f"delay{s['family']}_ms"] - s["ideal"] if waits and s["ok"] else None
            self.optimal &= s["excess"] == 0


def load(paths, arms, modes, count=None, cases=None, legacy_pair=False):
    # One sequence per independently seeded scenario and session. Both steps of
    # a pair must be present and successful before *any* useful bytes are credited.
    sessions = defaultdict(lambda: defaultdict(dict))
    splits = {}
    for path in paths:
        for row in read_rows(path, legacy_pair):
            seed, split = row["seed"], row["split"]
            require(splits.setdefault(seed, split) == split, f"seed {seed} appears in both splits")
            trial = split, row["scenario"], seed, row["session"]
            key = row["task"], row["step"]
            items = sessions[trial][row["reuse"], row["arm"]]
            require(key not in items, f"duplicate observation: {trial} {key}")
            items[key] = row
    require(sessions, "no task rows")
    if cases:
        scenarios = defaultdict(set)
        for split, scene, seed, session in sessions:
            scenarios[split, seed, session].add(scene)
        for trial, scenes in scenarios.items():
            require(scenes == cases, f"{trial}: expected {cases}, found {scenes}")
    groups = defaultdict(dict)
    for trial, clients in sessions.items():
        split, scenario, seed, session = trial
        matrix = {(reuse, arm) for reuse in modes for arm in arms if arm in ARMS[reuse]}
        require(set(clients) == matrix, f"{trial}: unexpected or missing arms {matrix ^ set(clients)}")
        reference = next(iter(clients.values()))
        n = max(t for t, _ in reference)
        require(count is None or count == n, f"{trial}: expected {count} tasks, found {n}")
        steps = (1, 2) if scenario == "pair" else (1,)
        cells = {(t, s) for t in range(1, n+1) for s in steps}
        for (reuse, arm), rows in clients.items():
            require(set(rows) == cells, f"{trial} {reuse} {arm}: broken task sequence")
            for key, row in rows.items():
                if key == (1, 1):
                    require(not row["quick_context"] and row["new_conn"], f"{trial}: not cold")
                service = ("config", "assets")[key[1]-1] if scenario == "pair" else "object"
                require(row["service"] == service, f"{trial} {key}: incorrect service")
                require(all(row[k] == reference[key][k] for k in PLAN), f"{trial} {key}: workload mismatch")
                require(row["order"] == rows[key[0], 1]["order"], "order changed mid-task")
            runs = groups[split, scenario, reuse, arm, n]
            runs[seed, session] = [Task([rows[t, s] for s in steps]) for t in range(1, n+1)]
        for t in range(1, n+1):
            order = [r[t, 1]["order"] for r in clients.values()]
            require(sorted(order) == list(range(1, len(clients)+1)), f"{trial} {t}: incorrect order")
    return groups


def quantile(seq, p):
    return sorted(seq)[math.ceil(len(seq) * p) - 1] if seq else None


def elapsed(tasks):
    return math.fsum(t.ms for t in tasks)


def metrics(tasks, rates):
    steps = [s for t in tasks for s in t.steps]
    finished = [t.ms for t in tasks if t.ok]
    probes = [s for s in steps if s["explore"]]
    ttfb = [s["ttfb_ms"] for s in steps if s["ok"] and s["ttfb_ms"] is not None]
    connect = [s["connect_ms"] for s in steps if s["new_conn"] and s["connect_ms"] is not None]
    total = elapsed(tasks)
    traffic = {k: sum(s[k] for s in steps) for k in ("rx4", "rx6", "tx4", "tx6")}
    cost = sum((traffic[f"rx{v}"] + traffic[f"tx{v}"]) * rate for v, rate in zip((4, 6), rates)) / 1e9
    peaks = [s["peak_bytes"] for s in steps if s["peak_bytes"] is not None]
    return dict(tasks=len(tasks), completed=len(finished), complete_pct=100*len(finished)/len(tasks),
                elapsed_ms=total, p50_ms=quantile(finished, .5), p95_ms=quantile(finished, .95),
                ttfb_n=len(ttfb), ttfb_p50_ms=quantile(ttfb, .5),
                connect_n=len(connect), connect_p50_ms=quantile(connect, .5),
                goodput_MBps=sum(t.useful for t in tasks)/total/1000, **traffic, estimate_yuan=cost,
                cpu_ms=sum(s["cpu_ms"] for s in steps), child_peak_bytes=max(peaks, default=None),
                interruptions=sum(s["interruptions"] for s in steps), gets=len(steps),
                reused=sum(1-s["new_conn"] for s in steps), explore_gets=len(probes),
                reuse_mismatches=sum(s["reported_reuse"] == s["new_conn"] for s in steps),
                explore_rx4=sum(s["rx4"] for s in probes), explore_rx6=sum(s["rx6"] for s in probes),
                explore_failures=sum(not s["ok"] for s in probes), explore_ms=sum(s["ms"] for s in probes),
                explore_excess_ms=sum(s["excess"] or 0 for s in probes),
                h_injected_ms=sum(s["ideal"] or 0 for s in steps),
                h_completable=sum(all(s["ideal"] is not None for s in t.steps) for t in tasks),
                h_unavailable=sum(s["ideal"] is None for s in steps),
                excess_injected_ms=sum(s["excess"] or 0 for s in steps),
                failed_step_ms=sum(s["ms"] for s in steps if not s["ok"]),
                **{key: sum(s[key] for s in steps) if all(s[key] is not None for s in steps) else None
                   for key in STAGES[:-1]})


def recovery(tasks):
    change = tasks[0].steps[0]["change_at"]
    if not change or change > len(tasks):
        return {}
    tail = tasks[change-1:]
    first = next((i for i, t in enumerate(tail, 1) if t.optimal), None)
    confirmed = next((i+1 for i in range(1, len(tail)) if tail[i-1].optimal and tail[i].optimal), None)
    # Censor non-recoveries at the end of the trace instead of calling the last task a success.
    window = tail[:confirmed]
    return dict(change_at=change, first_best=first, confirmed=confirmed,
                recovery_ms=elapsed(window) if confirmed else None, observed_ms=elapsed(window),
                extra_wait_ms=sum(s["excess"] or 0 for t in window for s in t.steps),
                failed_steps_ms=sum(s["ms"] for t in window for s in t.steps if not s["ok"]),
                post_change_failures=sum(not t.ok for t in tail), post_change_ms=elapsed(tail))


@lru_cache(maxsize=None)
def resamples(n):
    # Independent units are whole seeds. Repeated sessions of one seed get one vote.
    if n <= 4:
        return tuple(product(range(n), repeat=n))
    rng = random.Random(1600)
    return tuple(tuple(rng.choices(range(n), k=n)) for _ in range(5000))


def paired_ci(values):
    by_seed = defaultdict(list)
    for (seed, _session), x in values.items():
        if x is not None:
            by_seed[seed].append(x)
    points = [mean(by_seed[k]) for k in sorted(by_seed)]
    n = len(points)
    if n < 2:
        return n, points[0] if n else None, None, None
    draws = sorted(sum(points[i] for i in sample)/n for sample in resamples(n))
    return n, mean(points), draws[math.ceil(.025*len(draws))-1], draws[math.ceil(.975*len(draws))-1]


def compare(base, candidate, ref, test, n):
    deltas, success, ratios, matched = {}, {}, {}, []
    changed = 0
    for run, rows in candidate.items():
        a, b = base[run][:n], rows[:n]
        deltas[run] = round(elapsed(a) - elapsed(b), 8)
        success[run] = 100 * sum(y.ok - x.ok for x, y in zip(a, b)) / n
        changed += sum(x.ok != y.ok for x, y in zip(a, b))
        matched.extend(x.ms-y.ms for x, y in zip(a, b) if x.ok and y.ok)
        p, q = (quantile([t.ms for t in series if t.ok], .5) for series in (a, b))
        ratios[run] = 100*(q/p-1) if p and q else None
    result = dict(pairs=len(deltas), wins=sum(v > 0 for v in deltas.values()),
                  changed_outcomes=changed, matched_successes=len(matched),
                  matched_saved_ms=mean(matched) if matched else None,
                  pooled_p50_overhead_pct=100*(test["p50_ms"]/ref["p50_ms"]-1)
                  if ref["p50_ms"] and test["p50_ms"] else None)
    for metric, observations in (("saved_ms", deltas), ("complete_pp", success), ("p50_overhead_pct", ratios)):
        for suffix, value in zip(("_seeds", "", "_lo", "_hi"), paired_ci(observations)):
            result[metric+suffix] = value
    return result


def cross_run(reference, candidate):
    saving = [round(d, 8) for d in accumulate(a.ms - b.ms for a, b in zip(reference, candidate))]
    first, sustained = crossing(saving)
    return dict(same_outcomes=all(x.ok == y.ok for x, y in zip(reference, candidate)),
                ref_ms=elapsed(reference), arm_ms=elapsed(candidate),
                first=first, sustained=sustained,
                time_to_first_ms=elapsed(candidate[:first]) if first else None,
                time_to_sustained_ms=elapsed(candidate[:sustained]) if sustained else None,
                max_deficit_ms=max(0, -min(saving)), saved_ms=saving[-1])


def analyze(groups, rates):
    tables = defaultdict(list)
    summary = {}
    for (split, scene, reuse, arm, length), runs in sorted(groups.items()):
        key = dict(split=split, scenario=scene, reuse=reuse, session_tasks=length, arm=arm)
        for (seed, session), tasks in sorted(runs.items()):
            row = dict(key, seed=seed, session=session)
            tables["sessions"].append(dict(row, **metrics(tasks, rates)))
            result = recovery(tasks)
            if result:
                tables["recovery"].append(dict(row, **result))
            for task in tasks:
                for s in task.steps:
                    if not s["ok"]:
                        tables["failures"].append({k: s[k] for k in FIELDS})
        for n in sorted(w for w in WINDOWS | {length} if w <= length):
            m = metrics([t for run in runs.values() for t in run[:n]], rates)
            summary[split, scene, reuse, length, arm, n] = m
            tables["prefix"].append(dict(key, n=n, seeds=len({seed for seed, _ in runs}),
                                         sessions=len(runs), mean_session_ms=m["elapsed_ms"]/len(runs), **m))
    for (split, scene, reuse, arm, length), runs in sorted(groups.items()):
        fresh = groups.get((split, scene, 0, arm, length))
        if reuse and fresh:
            require(fresh.keys() == runs.keys(), f"unpaired pooling seeds in {scene}, {arm}")
            for n in sorted(w for w in WINDOWS | {length} if w <= length):
                old = summary[split, scene, 0, length, arm, n]
                new = summary[split, scene, 1, length, arm, n]
                tables["reuse"].append(dict(split=split, scenario=scene, session_tasks=length, arm=arm, n=n,
                                            fresh_mean_ms=old["elapsed_ms"]/len(fresh), pooled_mean_ms=new["elapsed_ms"]/len(runs),
                                            reused=new["reused"], **compare(fresh, runs, old, new, n)))
        for ref in {"G": "ABCDEF", "E": "BCD", "D": "A", "F": "D", "N": "AWGIJK",
                    "I": "AW", "J": "G", "K": "I", "W": "A"}.get(arm, ""):
            # B/C cannot pool. Report their fresh-only cross-mode comparisons
            # explicitly, never label them as a matched keep-alive experiment.
            ref_reuse = 0 if ref in "BC" else reuse
            base = groups.get((split, scene, ref_reuse, ref, length))
            if not base:
                continue
            require(base.keys() == runs.keys(), f"unpaired seeds in {scene}, {arm} vs {ref}")
            key = dict(split=split, scenario=scene, reuse=reuse, session_tasks=length, arm=arm, ref=ref,
                       ref_reuse=ref_reuse, cross_mode=reuse != ref_reuse)
            for (seed, session), rows in sorted(runs.items()):
                tables["crossings"].append(dict(key, seed=seed, session=session,
                                                **cross_run(base[seed, session], rows)))
            for n in sorted(w for w in WINDOWS | {length} if w <= length):
                old = summary[split, scene, ref_reuse, length, ref, n]
                new = summary[split, scene, reuse, length, arm, n]
                result = compare(base, runs, old, new, n)
                tables["paired"].append(dict(key, n=n, ref_mean_ms=old["elapsed_ms"]/len(runs),
                                             arm_mean_ms=new["elapsed_ms"]/len(runs), **result))
    return tables


def write_csv(path, rows, fields):
    with path.open("w", encoding="utf-8-sig", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=fields)
        writer.writeheader()
        for row in rows:
            writer.writerow({k: round(v, 10) if isinstance(v, float) else v for k, v in row.items()})


def report(tables, rates):
    def fmt(v):
        return "—" if v is None else f"{v:.2f}"

    lines = [
        "# 本机隔离实验复算", "",
        "分开报告开发与留出种子。复用 0 表示关闭，1 表示允许。连接实际复用次数来自服务端 GET 记录。"
        "A 为 WinHTTP，B 为独立 curl，C 为旧引擎加旧策略，D 为新引擎默认，E 为新引擎加旧策略，"
        "F 为预热后固定，G 为 1.6 自适应。W 为加来源标记与临时文件的 WinHTTP。"
        "1.7 引擎中 I 为默认，J 为 1.6 自适应，K 为固定，N 为选择性探索。B、C 仅有关闭复用样本。复用标记按候选和对照顺序列出，"
        "跨组比较同时包含连接复用的影响，不宜单独归因于策略或引擎。",
        "", "## 双服务相比 WinHTTP 的累计转正", "",
        "每个组合任务包含两次 GET。前五项转正次数仅统计完成结果相同且至少观察 5 项的会话。", "",
        "|数据 / 组|复用|任务数|A 均时 ms|候选均时 ms|合格会话 / 全部|前 5 项首次转正|前 5 项持续转正|完结未领先|",
        "|---|---:|---:|---:|---:|---:|---:|---:|---:|"
    ]
    pairs = defaultdict(list)
    for r in tables["crossings"]:
        if r["scenario"] == "pair" and r["arm"] in ("G", "N") and r["ref"] == "A":
            pairs[r["split"]+" / "+r["arm"], r["reuse"], r["session_tasks"]].append(r)
    for (split, reuse, n), rows in sorted(pairs.items()):
        same = [r for r in rows if r["same_outcomes"] and n >= 5]
        first, sustained = [sum(r[key] is not None and r[key] <= 5 for r in same)
                            for key in ("first", "sustained")]
        lines.append(f"|{split}|{reuse}|{n}|{fmt(mean(r['ref_ms'] for r in rows))}|"
                     f"{fmt(mean(r['arm_ms'] for r in rows))}|{len(same)}/{len(rows)}|{first}|{sustained}|"
                     f"{sum(r['saved_ms'] <= 0 for r in same)}|")
    lines += [
        "", "## 主要对照的整段表现", "",
        "正常双栈看 G 对 D、N 对 I 的 P50 额外耗时。动态场景看 G 对 F、N 对 K 的配对差异。"
        "更快会话列仅计墙钟差，完成结果有变化时优先比较完成率。", "",
        "|数据|场景|复用|任务数|候选 / 对照|种子|整段更快会话|平均节省 ms [95% CI]|完成率差 pp|合并 P50 开销 %|结果不同任务|",
        "|---|---|---:|---:|---|---:|---:|---:|---:|---:|---:|"
    ]
    for r in tables["paired"]:
        if r["n"] != r["session_tasks"] or r["ref"] not in {"G": "ADFB", "E": "BC", "N": "AWGIJK", "J": "G"}.get(r["arm"], ""):
            continue
        lines.append(f"|{r['split']}|{r['scenario']}|{r['reuse']}/{r['ref_reuse']}|{r['n']}|{r['arm']}/{r['ref']}|"
                     f"{r['saved_ms_seeds']}|{r['wins']}/{r['pairs']}|{fmt(r['saved_ms'])} "
                     f"[{fmt(r['saved_ms_lo'])}, {fmt(r['saved_ms_hi'])}]|{fmt(r['complete_pp'])}|"
                     f"{fmt(r['pooled_p50_overhead_pct'])}|{r['changed_outcomes']}|")
    lines += [
        "", "## 指标与限制", "",
        "- prefix.csv 汇总每个整段前 1、3、5、10、20、50 项及全部任务。sessions.csv 逐种子和会话汇总。"
        "跨会话合计为 elapsed_ms，平均每会话为 mean_session_ms。双服务任务累加两步，全部成功才记有效字节。"
        "成功耗时分位数用最近秩。十进制 MB/s 分母含失败时间。failures.csv 保留原始失败步骤。"
        "首字节取成功 GET，建连计时仅纳入新连接。两者均忽略缺失值，各客户端计时起点可能不同。",
        "- 有开关两组时，reuse.csv 比较同一客户端开关复用的差异，以关闭为对照。策略会受实际耗时影响，D 最适合隔离连接复用。"
        "paired.csv 在相同负载、种子、任务位置配对。cross_mode 为真标示跨复用比较。"
        "节省为对照减候选的整段毫秒，正值更快。"
        "结果不同时不能以更早失败认定胜出，应先核对完成率及匹配成功任务的平均节省。"
        "P50 开销为候选除以对照减一的百分比，正值更慢。pooled 指合并全部成功任务，其他点估计先在每个种子内平均会话。",
        "- 95% 区间以配对种子为重采样单位，保留序列内依赖。2–4 个种子穷举有放回样本，更多时固定随机种子抽取 5000 次，"
        "取 2.5% 和 97.5% 分位。单个种子不报区间。少量种子的区间不稳定，很多前缀高度相关，未校正多重比较，不能外推公网表现。",
        "- crossings.csv 从第 1 项开始累计。first 为首次严格转正项号，sustained 为此后到实验结束一直严格为正的首项。"
        "空值表示未达到。时间只累加本臂活跃耗时。same_outcomes 为假时收益仅是原始计时差。",
        "- H 仅为离线注入等待下界。每步取无故障路径的最小注入毫秒，两族均故障时记入 h_unavailable。"
        "h_completable 为所有步骤都存在可用路径的任务数。"
        "excess_injected_ms 仅累计成功步骤比 H 多等的注入时间，失败步骤墙钟单列。探索总耗时包含正常下载，"
        "探索额外等待只统计已标示探索且成功步骤的非最优注入差，不能把总耗时当作探索代价。",
        "- recovery.csv 从变更首项计数，drift 以中点近似。first_best 表示首次成功且各步均命中当前最低注入等待。"
        "confirmed 要求连续两次，记录第二次结束时的项数和耗时。未恢复时留空，observed_ms 计至观测末端。"
        "extra_wait_ms 与 failed_steps_ms 分别统计此窗口中可避免的注入等待和失败步骤墙钟。",
        f"- 费用仅按源端正文收发量模拟，IPv4 每 GB {rates[0]:g} 元，IPv6 每 GB {rates[1]:g} 元。"
        "不含协议开销、DNS 和实际计费路径。CPU 包含夹具、宿主和子进程，子进程工作集峰值仅为采样值，空缺不作零。"
        "中断列只计实验哨兵连接，哨兵检查失败会终止实验。请结合完整的 PASS 日志核实覆盖范围。"
    ]
    return "\n".join(lines) + "\n"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--legacy", type=Path)
    parser.add_argument("--legacy-pair", action="store_true", help="verify the published 1.5 rounds -1 to 16")
    parser.add_argument("csv", nargs="*", type=Path)
    parser.add_argument("--out", type=Path)
    parser.add_argument("--arms", "--arm", default="ABCDEFG", help="expected arms, e.g. DEFG")
    parser.add_argument("--reuse", choices=["both", "0", "1"], default="both")
    parser.add_argument("--count", type=int, help="require this many tasks per scenario")
    parser.add_argument("--scenario", help="require all scenarios ('all') or a comma-separated subset")
    parser.add_argument("--rate4", type=float, default=1)
    parser.add_argument("--rate6", type=float, default=0)
    args = parser.parse_args()
    if args.legacy:
        legacy(args.legacy)
    if not args.csv:
        if args.legacy:
            return
        parser.error("supply CSV paths and --out, or --legacy ZIP")
    if not args.out:
        parser.error("--out DIR required for CSV reports")
    arms = args.arms.replace(",", "")
    modes = [0, 1] if args.reuse == "both" else [int(args.reuse)]
    rates = args.rate4, args.rate6
    if not arms or set(arms)-set(ARMS[0]) or not all(math.isfinite(r) and r >= 0 for r in rates):
        parser.error("invalid arms or tariffs")
    cases = SCENARIOS if args.scenario == "all" else set(args.scenario.split(",")) if args.scenario else None
    groups = load(args.csv, arms, modes, 18 if args.legacy_pair else args.count, cases, args.legacy_pair)
    tables = analyze(groups, rates)
    args.out.mkdir(parents=True, exist_ok=True)
    # Keep a header for empty exports, including when a previous run had failures.
    empty = {"failures": FIELDS,
             "recovery": ("split scenario reuse session_tasks arm seed session change_at first_best confirmed "
                          "recovery_ms observed_ms extra_wait_ms failed_steps_ms post_change_failures post_change_ms").split()}
    for name in empty:
        tables.setdefault(name, [])
    summary = report(tables, rates)
    for name, rows in tables.items():
        path = args.out / (name + ".csv")
        require(all(path.resolve() != source.resolve() for source in args.csv), "would overwrite input")
        write_csv(path, rows, list(rows[0]) if rows else empty.get(name, []))
        print(name, len(rows))
    (args.out / "report.md").write_text(summary, encoding="utf-8")


if __name__ == "__main__":
    main()
