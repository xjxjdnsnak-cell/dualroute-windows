"""Independent offline audit of the 1.7 loopback package. No network or client imports."""
import csv
import math
import sys
from collections import Counter, defaultdict
from itertools import accumulate, product
from pathlib import Path
from statistics import mean

# Only client order is randomized in 'old'. Keep it separate from unknown traces.
PLAN = {
    "core": ([2341, 2473, 2557, 2687, 2797, 2887], 20, "AWGIJKN", "1",
             "healthy small pair fast4 fast6 reverse drift intermittent noexplore network"),
    "old": ([3067, 3181, 3253, 3391], 18, "AWGIJKN", "1", "pair"),
    "sha": ([3547, 3677, 3797], 10, "AWGIN", "01", "healthy pair sizes"),
    "long": ([4127, 4261, 4373], 60, "GJKN", "1", "healthy fast6 reverse subtle silent"),
    "idle": ([5003, 5021, 5101], 3, "AWGN", "1", "healthy"),
    "mirror": ([2341, 2473, 2557, 2687, 2797, 2887], 5, "AWIJKN", "1",
               "healthy pair fast4 fast6 noexplore"),
}


def check(ok, where):
    if not ok:
        raise ValueError("Inconsistent evidence in " + str(where))


def rows(path):
    with path.open(encoding="utf-8-sig", newline="") as f:
        return list(csv.DictReader(f))


def close(a, b):
    check(abs(float(a) - float(b)) < 1e-6, (a, b))


def quantile(data, p):
    return sorted(data)[math.ceil(len(data)*p)-1]


def audit(root, name, plan):
    seeds, length, arms, modes, scenes = plan
    steps = defaultdict(list)
    failures = Counter()
    logs = 0
    for seed in seeds:
        path = root / f"{name}-{seed}.csv"
        raw = rows(path)
        log = path.with_suffix(".txt").read_text(encoding="utf-8-sig")
        check(f"PASS {len(raw)} GETs, two sentinel checks per GET" in log, path)
        check(log.count("Host context matched") == 3 and "Immediate post-check False" in log, path)
        check(("Engine loopback order IPv4 first" in log) == (name == "mirror"), path)
        if name == "idle":
            check("Between-task idle ms (outside timers) 5200" in log, path)
        seen = set()
        sockets = {}
        loads = {}
        orders = defaultdict(set)
        shape_keys = "bytes service delay4_ms delay6_ms fault4 fault6 env change_at".split()
        if name == "mirror" and (root / f"core-{seed}.csv").exists():
            for source in rows(root / f"core-{seed}.csv"):
                if source["arm"] == "A" and source["scenario"] in scenes.split() and int(source["task"]) <= length:
                    k = source["scenario"], int(source["task"]), int(source["step"])
                    loads[k] = tuple(source[x] for x in shape_keys)
        for r in raw:
            arm, mode, scene = r["arm"], r["reuse"], r["scenario"]
            t, j = int(r["task"]), int(r["step"])
            point = (mode, scene, arm, t, j)
            check(point not in seen and int(r["seed"]) == seed and r["session"] == "1", point)
            seen.add(point)
            check(r["split"] == ("dev" if name == "old" else "holdout"), point)
            check(r["interruptions"] == "0" and r["sha256"] == str(int(name == "sha")), point)
            check(r["quick_context"] == "0" or (arm in "IJKN" and (t, j) != (1, 1)), point)
            if name == "idle":
                check(r["quick_context"] == "0", point)
            check(r["allowed"] == str(int(arm in "GJKN" and scene != "noexplore"
                  and (name != "old" or 2 <= t <= 8))) and int(r["explore"]) <= int(r["allowed"]), point)
            shape = tuple(r[k] for k in shape_keys)
            check(loads.setdefault((scene, t, j), shape) == shape, point)
            orders[scene, t, j].add(int(r["order"]))
            cid, family = r["conn_id"], r["family"]
            if name == "mirror" and arm not in "AW" and (t, j) == (1, 1):
                check(family == "4", point)
            check(family in ("4", "6") and int(r["new_conn"]) == (cid not in sockets), point)
            # Only the engine sees the injected environment change. The two
            # unmodified WinHTTP sessions see the same localhost throughout.
            owner = (mode, scene, arm, family, "" if arm in "AW" else r["env"])
            check(sockets.setdefault(cid, owner) == owner, point)
            check(mode == "1" or r["new_conn"] == "1", point)
            if arm not in "AW":
                check(int(r["reported_reuse"]) + int(r["new_conn"]) == 1, point)
            status, amount = int(r["status"]), int(r["bytes"])
            reason = r["fault"+family]
            check(int(r["ok"]) == (reason == "none") and status == (503 if reason == "503" else 200), point)
            expected = 0 if status == 503 else amount//4 if reason == "cut" else amount
            check(int(r["rx"+family]) == expected and int(r["rx"+str(10-int(family))]) == 0, point)
            if reason != "none":
                failures[reason] += 1
            steps[scene, mode, arm, seed, t].append(r)
        check(seen == {(m, s, a, t, j) for m in modes for s in scenes.split() for a in arms
                       for t in range(1, length+1) for j in range(1, 3 if s == "pair" else 2)}, path)
        check(all(v == set(range(1, 1+len(modes)*len(arms))) for v in orders.values()), path)
        logs += len(raw)

    report = root / (name+"-report")
    task_ms = {k: sum(float(r["ms"]) for r in v) for k, v in steps.items()}
    done = {k: all(r["ok"] == "1" for r in v) for k, v in steps.items()}
    horizons = {n for n in (1, 3, 5, 10, 20, 50, length) if n <= length}
    comparisons = "AG AI AN AW GJ GN IK IN JN KN WI WN".split()
    cells = {(scene, mode, arm, ref) for scene in scenes.split() for mode in modes
             for ref, arm in comparisons if arm in arms and ref in arms}
    first = {}
    for r in rows(report / "crossings.csv"):
        key = (r["scenario"], r["reuse"], r["arm"], int(r["seed"]))
        other = (key[0], r["ref_reuse"], r["ref"], key[3])
        savings = list(accumulate(round(task_ms[other+(t,)] - task_ms[key+(t,)], 6) for t in range(1, length+1)))
        start = next((str(i+1) for i, d in enumerate(savings) if d > 0), "")
        holds = next((str(i+1) for i in range(length) if min(savings[i:]) > 0), "")
        check((start, holds) == (r["first"], r["sustained"]), key)
        check((key, other) not in first, key)
        first[key, other] = savings
    check(set(first) == {((c, m, a, s), (c, m, b, s)) for c, m, a, b in cells for s in seeds}, report)
    pairs = rows(report / "paired.csv")
    check(len(pairs) == len(cells)*len(horizons) and
          {(r["scenario"], r["reuse"], r["arm"], r["ref"], int(r["n"])) for r in pairs}
          == {(*c, n) for c in cells for n in horizons}, report)
    for r in pairs:
        n = int(r["n"])
        diffs = [first[(r["scenario"], r["reuse"], r["arm"], s),
                       (r["scenario"], r["ref_reuse"], r["ref"], s)][n-1] for s in seeds]
        close(mean(diffs), r["saved_ms"])
        check(sum(d > 0 for d in diffs) == int(r["wins"]), r)
        # The main script samples 5000 draws when n>4. Enumerate all 6^6
        # resamples here for the principal comparisons, even for six repeats.
        if r["arm"] == "N" and n == length and r["ref"] in "AWGIJK":
            exact = sorted(sum(sample)/len(seeds) for sample in product(diffs, repeat=len(seeds)))
            print(name, r["scenario"], r["reuse"], "N vs", r["ref"], "saved_ms [paired exact 95%]",
                  *(round(x, 3) for x in (mean(diffs), quantile(exact, .025), quantile(exact, .975))))
    recovered = rows(report / "recovery.csv")
    expected = {k[:-1] for k, steps_at_t in steps.items() if int(steps_at_t[0]["change_at"])}
    check(len(recovered) == len(expected) and
          {(r["scenario"], r["reuse"], r["arm"], int(r["seed"])) for r in recovered} == expected, report)
    for r in recovered:
        key = (r["scenario"], r["reuse"], r["arm"], int(r["seed"]))
        check(r["change_at"] == steps[key+(1,)][0]["change_at"], key)
        tail = [steps[key+(t,)][0] for t in range(int(r["change_at"]), length+1)]
        best = [x["ok"] == "1" and int(x["delay"+x["family"]+"_ms"]) ==
                min(int(x["delay4_ms"]), int(x["delay6_ms"])) for x in tail]
        confirmed = next((i+2 for i, (a, b) in enumerate(zip(best, best[1:])) if a and b), None)
        check(r["confirmed"] == (str(confirmed) if confirmed else ""), key)
    summary = rows(report / "prefix.csv")
    check(len(summary) == len(arms)*len(modes)*len(scenes.split())*len(horizons) and
          {(r["scenario"], r["reuse"], r["arm"], int(r["n"])) for r in summary}
          == {(c, m, a, n) for c in scenes.split() for m in modes for a in arms for n in horizons}, report)
    for r in summary:
        keys = [(r["scenario"], r["reuse"], r["arm"], s, t) for s in seeds for t in range(1, int(r["n"])+1)]
        durations = [task_ms[k] for k in keys if done[k]]
        active = sum(task_ms[k] for k in keys)
        close(active, r["elapsed_ms"])
        close(len(durations), r["completed"])
        if durations:
            close(quantile(durations, .5), r["p50_ms"])
            close(quantile(durations, .95), r["p95_ms"])
        close(sum(int(x["bytes"]) for k in keys if done[k] for x in steps[k])/active/1000, r["goodput_MBps"])
        for field in ("rx4", "rx6", "quick_context", "cpu_ms", "context_ms", "prepare_ms", "transfer_ms", "finish_ms"):
            close(sum(float(x[field]) for k in keys for x in steps[k]), r[field])
        close(sum(int(x["explore"]) for k in keys for x in steps[k]), r["explore_gets"])
        close(sum(int(x["new_conn"]) == 0 for k in keys for x in steps[k]), r["reused"])
        close(sum(int(x["rx4"]) for k in keys for x in steps[k])/1e9, r["estimate_yuan"])
        check(r["interruptions"] == "0" and r["reuse_mismatches"] == "0", r)
    check(len(rows(report / "failures.csv")) == sum(failures.values()), report)
    print("PASS", name, "GETs", logs, "tasks", len(steps), "failures", dict(failures), "paired", len(pairs))


if __name__ == "__main__":
    for label in sys.argv[2:] or PLAN:
        audit(Path(sys.argv[1]), label, PLAN[label])
