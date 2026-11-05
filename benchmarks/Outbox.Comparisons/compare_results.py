#!/usr/bin/env python3
"""Reports one CI comparison run and checks it against the same run of the base commit.

Usage: compare_results.py CURRENT_DIR OUTPUT_MD [--baseline BASELINE_DIR] [--recheck RECHECK_DIR]

Exit codes: 0 clean, 1 this repository's allocations regressed, 2 the current run is incomplete or invalid.

A lane counts as complete only once the harness has written its environment.json, its last step. Allocation is the
only gate, on each cell's lowest sample: a one-off buffer allocation only ever pushes a sample up. One cell still rose
in all three samples on identical code (Princz producer 8192B/batch100, +46 KB/op), so a failure has to reproduce:
the caller measures the commit again and passes that run as --recheck, and each cell keeps its lower reading.

Throughput is reported, not judged. Four runs of identical code moved a library's throughput relative to the others
by a factor of 0.13 to 7.6, and a rule strict enough to stop false alarms missed a planted 3x slowdown.
"""
import argparse
from collections import Counter
import json
import math
import os
import statistics
import sys

LANES = ("producer", "read", "complete", "process", "publishers", "endtoend", "inbox-first", "inbox-duplicate")
ALLOCATION_LIMIT_RATIO = 0.10
ALLOCATION_LIMIT_BYTES = 2048.0
RETIRED_LEASE_ROWS = {
    ("read", "Princz-delete"), ("read", "Princz-single"),
    ("complete", "Princz-delete"), ("complete", "Princz-single"),
    ("endtoend", "PrinczDispatcher-p64-delete"), ("endtoend", "PrinczDispatcher-p64-single"),
}


def is_ours(lane, library):
    # The publisher lane compares two of this repository's own publishers.
    return lane == "publishers" or library.startswith("Princz")


def is_reference(lane, library):
    # MassTransit's publisher is mostly MassTransit, so it is the reference for the direct publisher.
    # The median takes one row per other library, the one the base commit also measures. Wolverine's extra native rows
    # would outvote the other libraries, and an asynccommit row gives up durability the other rows keep.
    return not library.startswith(("Princz", "RabbitMQ.Client", "Wolverine-native")) and not library.endswith("-asynccommit")


def load(root):
    """Returns ({(lane, library, payload, batch): statistics}, [problems])."""
    cells, problems = {}, []
    for lane in LANES:
        samples_path = os.path.join(root, lane, "samples.json")
        if not os.path.isfile(samples_path) or not os.path.isfile(os.path.join(root, lane, "environment.json")):
            problems.append(f"lane {lane} did not finish")
            continue
        try:
            with open(samples_path, encoding="utf-8") as f:
                rows = json.load(f)
            if not rows:
                problems.append(f"lane {lane} has no samples")
            groups = {}
            for row in rows:
                groups.setdefault((lane, row["Library"], row["PayloadBytes"], row["BatchSize"]), []).append(row)
            for key, group in groups.items():
                rates = [row["MessagesPerSecond"] for row in group]
                allocated = [row["AllocatedBytesPerOperation"] for row in group]
                if not all(math.isfinite(x) and x > 0 for x in rates) or not all(math.isfinite(x) and x >= 0 for x in allocated):
                    problems.append(f"{name(key)} has an invalid measurement")
                    continue
                cells[key] = {
                    "rate": statistics.median(rates),
                    "min": min(rates),
                    "max": max(rates),
                    "p95": statistics.median(row["P95Milliseconds"] for row in group),
                    "allocated": min(allocated),
                    "allocated_max": max(allocated),
                }
        except (KeyError, TypeError, ValueError) as error:
            problems.append(f"lane {lane} has unreadable samples: {error!r}")
    return cells, problems


def name(key):
    return f"{key[0]}/{key[1]}/{key[2]}B/batch{key[3]}"


def relative(cells, key):
    """This cell's throughput over the median of the other libraries in the same cell, or None if there are none."""
    lane, library, payload, batch = key
    if is_reference(lane, library):
        return None
    others = [c["rate"] for k, c in cells.items() if k[0] == lane and k[2:] == (payload, batch) and is_reference(k[0], k[1])]
    return cells[key]["rate"] / statistics.median(others) if others else None


def compare(current, baseline):
    """Returns (report rows, regressions, warnings, retired cell counts by row)."""
    rows, regressions, warnings = [], [], []
    retired = Counter()
    for key in sorted(current):
        cell, old = current[key], baseline.get(key)
        ratio = relative(current, key)
        change = ""
        if old is not None:
            diff = cell["allocated"] - old["allocated"]
            change = f"{diff:+,.0f}"
            if is_ours(key[0], key[1]):
                if diff > max(ALLOCATION_LIMIT_BYTES, ALLOCATION_LIMIT_RATIO * old["allocated"]):
                    regressions.append(f"{name(key)}: allocations {old['allocated']:,.0f} -> {cell['allocated']:,.0f} B/op")
        rows.append((key, cell, ratio, relative(baseline, key) if old is not None else None, change))
    for key in sorted(baseline.keys() - current.keys()):
        if key[:2] in RETIRED_LEASE_ROWS:
            retired[key[:2]] += 1
        elif is_ours(key[0], key[1]):
            warnings.append(f"{name(key)}: measured on the base commit but not now")
    return rows, regressions, warnings, retired


def render(rows, regressions, warnings, retired, problems, has_baseline):
    lines = ["# Outbox library comparison", ""]
    lines.append("Throughput and p95 are medians of each cell's samples on a shared runner, so compare within this report. "
                 "B/op is per transaction or batch, the lowest sample and then the highest. The lanes do not measure identical "
                 "work: see each lane's `environment.json` and `benchmarks/Outbox.Comparisons/README.md`.")
    lines.append("")
    if problems:
        lines += ["**The run is incomplete or invalid:**", ""] + [f"- {p}" for p in problems] + [""]
    if regressions:
        lines += ["**Allocation regressions:**", ""] + [f"- {r}" for r in regressions] + [""]
    if warnings:
        lines += ["Warnings:", ""] + [f"- {w}" for w in warnings] + [""]
    if retired:
        lines += ["**Retired lease-based benchmark rows**", ""] + [
            f"- `{lane}/{library}` ({count} baseline {'cell' if count == 1 else 'cells'})"
            for (lane, library), count in sorted(retired.items())
        ] + [""]
    if not has_baseline:
        lines += ["Nothing was compared: no base commit measurement.", ""]
    elif not problems and not regressions and not warnings:
        lines += ["No regressions against the base commit.", ""]
    for lane in LANES:
        lane_rows = [r for r in rows if r[0][0] == lane]
        if not lane_rows:
            continue
        lines += [f"## {lane}", "",
                  "| Library | JSON bytes | Batch | msg/s | min-max msg/s | vs others | on base | p95 ms | B/op low-high | low vs base |",
                  "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |"]
        for (_, library, payload, batch), cell, ratio, old_ratio, change in lane_rows:
            versus = "" if ratio is None else f"{ratio:.2f}x"
            on_base = "" if old_ratio is None else f"{old_ratio:.2f}x"
            lines.append(f"| {library} | {payload} | {batch} | {cell['rate']:,.0f} | {cell['min']:,.0f}-{cell['max']:,.0f} | "
                         f"{versus} | {on_base} | {cell['p95']:,.3f} | {cell['allocated']:,.0f}-{cell['allocated_max']:,.0f} | {change} |")
        lines.append("")
    return "\n".join(lines)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("current")
    parser.add_argument("output")
    parser.add_argument("--baseline")
    parser.add_argument("--recheck")
    args = parser.parse_args()

    current, problems = load(args.current)
    # A base commit can predate a lane, so only cells present on both sides are compared.
    baseline = load(args.baseline)[0] if args.baseline and os.path.isdir(args.baseline) else {}
    if args.recheck and not problems:
        for key, cell in load(args.recheck)[0].items():
            if key in current:
                current[key]["allocated"] = min(current[key]["allocated"], cell["allocated"])
    rows, regressions, warnings, retired = ([], [], [], {}) if problems else compare(current, baseline)
    with open(args.output, "w", encoding="utf-8") as f:
        f.write(render(rows, regressions, warnings, retired, problems, bool(baseline)))
    for problem in problems:
        print(f"::error::{problem}")
    for regression in regressions:
        print(f"::error::{regression}")
    for warning in warnings:
        print(f"::warning::{warning}")
    print(f"{len(current)} cells, {len(problems)} problems, {len(regressions)} regressions, {len(warnings)} warnings")
    return 2 if problems else 1 if regressions else 0


if __name__ == "__main__":
    sys.exit(main())
