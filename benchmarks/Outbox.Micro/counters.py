#!/usr/bin/env python3
"""Reports the counter runner's CSV (Princz.Outbox.Benchmark `counters`, Benchmarks/Micro/CounterRunner.cs).

Every arm is paired with Control block by block (the same process, alternating blocks), and the per-block ratios give
a median and a 10th to 90th percentile range per metric. The A/A arm (ControlAgain) shows how far identical code reads
apart on this host; a candidate whose range lies wholly outside 1 +/- that spread differs.

Usage: python counters.py report <csv> [<csv> ...] <out.md>
Several CSVs (e.g. the normal and the --flowing process) are read together; rows keep the file they came from, so the
flowing process's Control is paired only with its own arms.
"""
import csv
import statistics
import sys
from collections import defaultdict

METRICS = [("instructions", "Instructions"), ("cycles", "Cycles"), ("ns", "Time"), ("branch_misses", "Branch misses")]


def pct(values, q):
    values = sorted(values)
    if not values:
        return float("nan")
    k = (len(values) - 1) * q
    lo, hi = int(k), min(int(k) + 1, len(values) - 1)
    return values[lo] + (values[hi] - values[lo]) * (k - lo)


def load(paths):
    # (source, class, case) -> arm -> block -> row
    cases = defaultdict(lambda: defaultdict(dict))
    for source, path in enumerate(paths):
        with open(path, newline="") as f:
            for row in csv.DictReader(f):
                cases[(source, row["class"], row["case"])][row["arm"]][int(row["block"])] = row
    return cases


def ratios(arm_rows, control_rows, metric):
    out = []
    for block, row in arm_rows.items():
        base = control_rows.get(block)
        if base is None:
            continue
        b = float(base[metric])
        if b > 0:
            out.append(float(row[metric]) / b)
    return out


def fmt_range(values):
    if not values:
        return "n/a"
    return f"{statistics.median(values):.3f} ({pct(values, 0.1):.3f} to {pct(values, 0.9):.3f})"


def report(paths, out):
    cases = load(paths)
    lines = [
        "# ProtoPromise items: hardware counters, arms interleaved in one process",
        "",
        "Per arm: the median of the per-block ratio arm / Control, with the 10th to 90th percentile in brackets. "
        "Below 1 is less than Control. Per-operation absolute medians follow the ratios. "
        "Instructions, cycles and branch misses are user mode, benchmark thread only. Bytes are the process's.",
        "",
    ]
    names = [p for p in paths]
    for (source, cls, case) in sorted(cases, key=lambda k: (k[1], k[2], k[0])):
        arms = cases[(source, cls, case)]
        if "Control" not in arms:
            continue
        control = arms["Control"]
        flowing = any("FlowingContext" in a for a in arms)
        title = f"## {cls} {case}" + (" (flowing-context process)" if flowing else "")
        lines += [title, "", f"Source: `{names[source]}`, {len(control)} blocks.", ""]
        lines.append("| Arm | " + " | ".join(m[1] + " ratio" for m in METRICS) + " | Instr/op | ns/op | B/op |")
        lines.append("| --- |" + " --- |" * (len(METRICS) + 3))
        order = ["Control", "ControlAgain"] + sorted(a for a in arms if a not in ("Control", "ControlAgain"))
        for arm in order:
            if arm not in arms:
                continue
            rows = arms[arm]
            cells = ["1" if arm == "Control" else fmt_range(ratios(rows, control, m)) for m, _ in METRICS]
            instr = statistics.median(float(r["instructions"]) for r in rows.values())
            ns = statistics.median(float(r["ns"]) for r in rows.values())
            b = statistics.median(float(r["bytes"]) for r in rows.values())
            mux = any(r["multiplexed"] == "1" for r in rows.values())
            lines.append(f"| {arm}{' (multiplexed)' if mux else ''} | " + " | ".join(cells)
                         + f" | {instr:,.1f} | {ns:,.1f} | {b:,.1f} |")
        lines.append("")
    with open(out, "w") as f:
        f.write("\n".join(lines) + "\n")


if __name__ == "__main__":
    if len(sys.argv) < 4 or sys.argv[1] != "report":
        print(__doc__)
        sys.exit(64)
    report(sys.argv[2:-1], sys.argv[-1])
