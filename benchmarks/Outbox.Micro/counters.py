#!/usr/bin/env python3
"""Reports the counter runner's CSV (Princz.Outbox.Benchmark `counters`, Benchmarks/Micro/CounterRunner.cs).

Every arm is paired with its control block by block (the same process, alternating blocks), and the per-block ratios
give a median and a 10th to 90th percentile range per metric. The control is Control, or a second control Control<Suffix>
for a candidate whose name ends in <Suffix> (N09's ThreadSlotAlternating against ControlAlternating): the rule of
micro.py's control_named, imported from there. The A/A arm (ControlAgain) shows how far identical code reads
apart on this host; a candidate whose range lies wholly outside 1 +/- that spread differs.

Usage: python counters.py report <csv> [<csv> ...] <out.md> [--threshold 0.05]
The CSVs may come from a host without CPU counters (`counters --time-only`): their counter columns are 0, and the report
then shows time alone. Exits 1 when the CSVs hold no row. Each candidate gets a time verdict against the threshold and the A/A arm (see verdict()).
Several CSVs (e.g. the normal and the --flowing process) are read together; rows keep the file they came from, so the
flowing process's Control is paired only with its own arms.

Usage: python counters.py etw <results-dir> <out.md>
Reads BenchmarkDotNet's hardware counters (a run with --counters, ETW on Windows) from the *-report-full.json files under
the directory and pairs every arm with its control within each round. Exits 1 when no counter value is found.
"""
import csv
import json
import re
import statistics
import sys
from collections import defaultdict
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from micro import CALIBRATION, CONTROL, _parameters, control_named, is_control  # noqa: E402  (one rule for both reports)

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


def _uncandidate(arm):
    """Control, a second control or the A/A arm: reported, never judged."""
    return is_control(arm) or arm == CALIBRATION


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
    # Runners from 2026-12-02 on write the gen0 collections that fell inside each block; older CSVs have no such column.
    gc = any(row.get("gen0") not in (None, "")
             for arms in cases.values() for rows in arms.values() for row in rows.values())
    lines = [
        "# Micro items: arms interleaved in one process"
        + (", with hardware counters" if counted else " (time only: this host exposes no CPU counters)"),
        "",
        "Per arm: the median of the per-block ratio arm / its control, with the 10th to 90th percentile in brackets. "
        "The control is Control unless the row names a second control (\"against ControlX\"); a second control's own row "
        "is against Control and gets no verdict. Below 1 is less than the control. Per-operation absolute medians follow the ratios. "
        + ("Instructions, cycles and branch misses are user mode, benchmark thread only. " if counted else "")
        + "Bytes are the process's."
        + (" Gen0/block is the mean number of gen0 collections inside a measured block (the runner collects fully "
           "between blocks, so each block starts from an empty gen0; with a large gen0 budget a block may hold none, and the "
           "time then leaves out allocation's GC cost)." if gc else ""),
        "",
        f"Verdict, on time: faster or slower when ahead (behind) in at least 90% of the blocks by a median of at least "
        f"{threshold:.0%} or twice the A/A arm's (ControlAgain, against Control) median distance from 1, whichever is "
        "larger; that bar applies to the candidates of a second control too. Every arm "
        "runs in the same process, so a process's speed mode and the host's drift fall on all of them alike.",
        "",
    ]
    names = [p for p in paths]
    for (source, cls, case) in sorted(cases, key=lambda k: (k[1], k[2], k[0])):
        arms = cases[(source, cls, case)]
        if CONTROL not in arms:
            continue
        control = arms[CONTROL]
        flowing = any("FlowingContext" in a for a in arms)
        aa = ratios(arms[CALIBRATION], control, "ns") if CALIBRATION in arms else None
        aa_median = statistics.median(aa) if aa else None
        title = f"## {cls} {case}" + (" (flowing-context process)" if flowing else "")
        lines += [title, "", f"Source: `{names[source]}`, {len(control)} blocks.", ""]
        lines.append("| Arm | " + " | ".join(m[1] + " ratio" for m in metrics) + (" | Instr/op" if counted else "")
                     + " | ns/op | B/op" + (" | Gen0/block" if gc else "") + " | Verdict |")
        lines.append("| --- |" + " --- |" * (len(metrics) + (4 if counted else 3) + (1 if gc else 0)))
        order = ([CONTROL, CALIBRATION] + sorted(a for a in arms if is_control(a) and a != CONTROL)
                 + sorted(a for a in arms if not _uncandidate(a)))
        for arm in order:
            if arm not in arms:
                continue
            rows = arms[arm]
            against = CONTROL if _uncandidate(arm) else control_named(arm, arms)
            base = arms[against]
            cells = ["1" if arm == CONTROL else fmt_range(ratios(rows, base, m)) for m, _ in metrics]
            if counted:
                cells.append(f"{statistics.median(float(r['instructions']) for r in rows.values()):,.1f}")
            ns = statistics.median(float(r["ns"]) for r in rows.values())
            b = statistics.median(float(r["bytes"]) for r in rows.values())
            gen0 = f" | {statistics.mean(int(r.get('gen0') or 0) for r in rows.values()):.2f}" if gc else ""
            mux = any(r["multiplexed"] == "1" for r in rows.values())
            judged = "" if _uncandidate(arm) else verdict(ratios(rows, base, "ns"), aa_median, threshold)
            label = arm if against == CONTROL else f"{arm} (against {against})"
            lines.append(f"| {label}{' (multiplexed)' if mux else ''} | " + " | ".join(cells)
                         + f" | {ns:,.1f} | {b:,.1f}{gen0} | {judged} |")
        lines.append("")
    with open(out, "w") as f:
        f.write("\n".join(lines) + "\n")
    return True


ETW_COUNTERS = ["InstructionRetired", "TotalCycles", "BranchMispredictions"]


def load_etw(directory):
    """(item, case) -> method -> round -> {counter id: value per operation}. A counter is one of ETW_COUNTERS or any
    metric BenchmarkDotNet shows per operation ('<Name>/Op'); GC, allocation and threading metrics are left out."""
    cases = defaultdict(lambda: defaultdict(dict))
    for report in sorted(Path(directory).glob("**/*-report-full.json")):
        for benchmark in json.loads(report.read_text(encoding="utf-8"))["Benchmarks"]:
            item = re.match(r"[IMNP]\d+", benchmark["Type"])
            if not item:
                continue
            case, round_number = _parameters(benchmark.get("Parameters"))
            counts = {m["Descriptor"]["Id"]: m["Value"] for m in benchmark.get("Metrics") or []
                      if m["Descriptor"]["Id"] in ETW_COUNTERS or str(m["Descriptor"].get("DisplayName", "")).endswith("/Op")}
            cases[(item.group(0), case)][benchmark["Method"]][round_number] = counts
    return cases


def etw(directory, out):
    """Writes the counter report; False when no arm carries a counter value."""
    cases = load_etw(directory)
    ids = {i for arms in cases.values() for rounds in arms.values() for counts in rounds.values() for i in counts}
    metrics = [i for i in ETW_COUNTERS if i in ids] + sorted(ids - set(ETW_COUNTERS))
    lines = ["# Micro items: hardware counters (BenchmarkDotNet, ETW)", ""]
    if not metrics:
        lines.append("No counter values: the reports hold no hardware counter metrics (a run without --counters?).")
        Path(out).write_text("\n".join(lines) + "\n")
        return False
    lines += [
        f"Source: `{directory}`. Per arm and counter: the median over rounds of arm / its control (both per operation, "
        "paired within one round), min to max over rounds in brackets, then the number of rounds paired. Below 1 is fewer "
        "than the control. The A/A arm (ControlAgain, against Control) shows how far identical code reads apart.", ""]
    skipped = []
    for (item, case) in sorted(cases):
        arms = cases[(item, case)]
        if CONTROL not in arms:
            continue
        lines += [f"## {item} {case or '-'}", "", "| Arm | " + " | ".join(metrics) + " |", "| --- |" + " --- |" * len(metrics)]
        order = ([CONTROL, CALIBRATION] + sorted(a for a in arms if is_control(a) and a != CONTROL)
                 + sorted(a for a in arms if not _uncandidate(a)))
        for arm in (a for a in order if a in arms):
            if not any(arms[arm].values()):
                skipped.append(f"{item} {case} {arm}")
                continue
            against = CONTROL if _uncandidate(arm) else control_named(arm, arms)
            cells = []
            for metric in metrics:
                values = [counts[metric] / arms[against][r][metric] for r, counts in arms[arm].items()
                          if metric in counts and arms[against].get(r, {}).get(metric)]
                cells.append("1" if arm == CONTROL else "n/a" if not values else
                             f"{statistics.median(values):.3f} ({min(values):.3f} to {max(values):.3f}), {len(values)}")
            label = arm if against == CONTROL else f"{arm} (against {against})"
            lines.append(f"| {label} | " + " | ".join(cells) + " |")
        lines.append("")
    if skipped:
        lines.append("No counter metrics, left out: " + "; ".join(skipped) + ".")
    Path(out).write_text("\n".join(lines) + "\n")
    return True


def main(argv):
    if argv[:1] == ["etw"]:
        if len(argv) != 3:
            print(__doc__)
            return 64
        if not etw(argv[1], argv[2]):
            print("counters.py: no hardware counter values in " + argv[1], file=sys.stderr)
            return 1
        return 0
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
