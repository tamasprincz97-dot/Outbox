#!/usr/bin/env python3
"""Reports the counter runner's CSV (Princz.Outbox.Benchmark `counters`, Benchmarks/Micro/CounterRunner.cs).

Every arm is paired with Control block by block (the same process, alternating blocks), and the per-block ratios give
a median and a 10th to 90th percentile range per metric. The A/A arm (ControlAgain) shows how far identical code reads
apart on this host; a candidate whose range lies wholly outside 1 +/- that spread differs.

Usage: python counters.py report <csv> [<csv> ...] <out.md> [--threshold 0.05]
The CSVs may come from a host without CPU counters (`counters --time-only`): their counter columns are 0, and the report
then shows time alone. Exits 1 when the CSVs hold no row. Each candidate gets a time verdict against the threshold and the A/A arm (see verdict()).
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


def verdict(ratios, aa_median, threshold):
    """faster or slower when the arm is ahead (behind) in at least 90% of its blocks and its median gain is at least the
    larger of the threshold and twice the A/A arm's median distance from 1 (as micro.py suggests per host); else no
    difference shown. The blocks are interleaved in one process, so a process speed mode or drift falls on every arm."""
    if not ratios:
        return "not measured"
    need = max(threshold, 2 * abs(aa_median - 1)) if aa_median is not None else threshold
    median = statistics.median(ratios)
    ahead = sum(r < 1 for r in ratios) / len(ratios)
    behind = sum(r > 1 for r in ratios) / len(ratios)
    bar = f"needs {need:.1%}" + ("" if aa_median is not None else ", no A/A arm")
    if ahead >= 0.9 and median <= 1 - need:
        return f"faster ({1 - median:.1%}, ahead in {ahead:.0%} of blocks; {bar})"
    if behind >= 0.9 and median >= 1 + need:
        return f"slower ({median - 1:.1%}, behind in {behind:.0%} of blocks; {bar})"
    return f"no difference shown ({median - 1:+.1%}, ahead in {ahead:.0%} of blocks; {bar})"


def report(paths, out, threshold=0.05):
    """Writes the report; False when the CSVs hold no row (a runner that could not start or count)."""
    cases = load(paths)
    if not cases:
        with open(out, "w") as f:
            f.write("# Micro items: arms interleaved in one process\n\nNo measurements: the CSVs hold no rows.\n")
        return False
    counted = any(float(row["instructions"]) > 0
                  for arms in cases.values() for rows in arms.values() for row in rows.values())
    metrics = METRICS if counted else [m for m in METRICS if m[0] == "ns"]
    lines = [
        "# Micro items: arms interleaved in one process"
        + (", with hardware counters" if counted else " (time only: this host exposes no CPU counters)"),
        "",
        "Per arm: the median of the per-block ratio arm / Control, with the 10th to 90th percentile in brackets. "
        "Below 1 is less than Control. Per-operation absolute medians follow the ratios. "
        + ("Instructions, cycles and branch misses are user mode, benchmark thread only. " if counted else "")
        + "Bytes are the process's.",
        "",
        f"Verdict, on time: faster or slower when ahead (behind) in at least 90% of the blocks by a median of at least "
        f"{threshold:.0%} or twice the A/A arm's (ControlAgain) median distance from 1, whichever is larger. Every arm "
        "runs in the same process, so a process's speed mode and the host's drift fall on all of them alike.",
        "",
    ]
    names = [p for p in paths]
    for (source, cls, case) in sorted(cases, key=lambda k: (k[1], k[2], k[0])):
        arms = cases[(source, cls, case)]
        if "Control" not in arms:
            continue
        control = arms["Control"]
        flowing = any("FlowingContext" in a for a in arms)
        aa = ratios(arms["ControlAgain"], control, "ns") if "ControlAgain" in arms else None
        aa_median = statistics.median(aa) if aa else None
        title = f"## {cls} {case}" + (" (flowing-context process)" if flowing else "")
        lines += [title, "", f"Source: `{names[source]}`, {len(control)} blocks.", ""]
        lines.append("| Arm | " + " | ".join(m[1] + " ratio" for m in metrics) + (" | Instr/op" if counted else "")
                     + " | ns/op | B/op | Verdict |")
        lines.append("| --- |" + " --- |" * (len(metrics) + (4 if counted else 3)))
        order = ["Control", "ControlAgain"] + sorted(a for a in arms if a not in ("Control", "ControlAgain"))
        for arm in order:
            if arm not in arms:
                continue
            rows = arms[arm]
            cells = ["1" if arm == "Control" else fmt_range(ratios(rows, control, m)) for m, _ in metrics]
            if counted:
                cells.append(f"{statistics.median(float(r['instructions']) for r in rows.values()):,.1f}")
            ns = statistics.median(float(r["ns"]) for r in rows.values())
            b = statistics.median(float(r["bytes"]) for r in rows.values())
            mux = any(r["multiplexed"] == "1" for r in rows.values())
            judged = "" if arm in ("Control", "ControlAgain") else verdict(ratios(rows, control, "ns"), aa_median, threshold)
            lines.append(f"| {arm}{' (multiplexed)' if mux else ''} | " + " | ".join(cells)
                         + f" | {ns:,.1f} | {b:,.1f} | {judged} |")
        lines.append("")
    with open(out, "w") as f:
        f.write("\n".join(lines) + "\n")
    return True


def main(argv):
    threshold = 0.05
    if "--threshold" in argv:
        i = argv.index("--threshold")
        threshold = float(argv[i + 1])
        argv = argv[:i] + argv[i + 2:]
    if len(argv) < 3 or argv[0] != "report":
        print(__doc__)
        return 64
    if not report(argv[1:-1], argv[-1], threshold):
        print("counters.py: no measurements in " + " ".join(argv[1:-1]), file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
