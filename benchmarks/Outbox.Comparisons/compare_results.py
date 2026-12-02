#!/usr/bin/env python3
"""Reports one CI comparison run and checks it against the same run of the base commit.

Usage: compare_results.py CURRENT_DIR OUTPUT_MD [--baseline BASELINE_DIR] [--recheck RECHECK_DIR] [--baseline-recheck DIR]
                          [--allocation-accepted]

Exit codes: 0 clean, 1 this repository's allocations regressed, 2 the current run is incomplete or invalid.

--allocation-accepted (ci/comparison-report.sh passes it when a commit message of the pull request carries the marker
[benchmark-allocation-accepted]) reports allocation regressions as warnings and exits 0 for them: a known, intended
increase. An incomplete or invalid run still exits 2.

A lane counts as complete only once the harness has written its environment.json, its last step. Allocation is the
only gate, on each cell's lowest sample: a one-off buffer allocation only ever pushes a sample up. One cell still rose
in all three samples on identical code (Princz producer 8192B/batch100, +46 KB/op), so a failure has to reproduce:
the caller measures both commits again and passes those runs as --recheck and --baseline-recheck, and each cell on
either side keeps its lower reading, so a second chance helps neither side more than the other.

The lowest sample is only a floor when another sample of the base commit confirms it. Where the base's two lowest
samples are further apart than the limit, a rise is a warning and not a failure. The case: read/Princz/8192B/batch100
and its asynccommit row read 7,317 to 30,237 B/op as the lowest of three samples on one base commit, because Npgsql
allocates three state machines for every payload read that has to wait for the socket, and how many wait is timing.
A spike above two agreeing low samples leaves the cell judged.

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
    ("read", "Princz-single"), ("complete", "Princz-single"), ("endtoend", "PrinczDispatcher-p64-single"),
    # Renamed to Dekaf-confirmed-raw-linger5-fsync-batch-p16 when it got the linger of its Confluent pair.
    ("publishers", "Dekaf-confirmed-raw-fsync-batch-p16"),
}


def is_ours(lane, library):
    # The publisher lane holds only this repository's own publishers (RabbitMQ, MassTransit, Kafka, NATS).
    return lane == "publishers" or library.startswith("Princz")


def load(root):
    """Returns ({(lane, library, payload, batch): statistics}, [problems])."""
    cells, problems = {}, []
    for lane in LANES:
        samples_path = os.path.join(root, lane, "samples.json")
        if not os.path.isfile(samples_path):
            problems.append(f"lane {lane} did not run (no samples.json)")
            continue
        if not os.path.isfile(os.path.join(root, lane, "environment.json")):
            problems.append(f"{lane}: lane incomplete (no environment.json), not compared")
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
                boundaries = {row.get("Boundary") for row in group}
                if len(boundaries) > 1:
                    problems.append(f"{name(key)} mixes measurement boundaries")
                    continue
                rates = [row["MessagesPerSecond"] for row in group]
                allocated = [row["AllocatedBytesPerOperation"] for row in group]
                if not all(math.isfinite(x) and x > 0 for x in rates) or not all(math.isfinite(x) and x >= 0 for x in allocated):
                    problems.append(f"{name(key)} has an invalid measurement")
                    continue
                cells[key] = {
                    "boundary": boundaries.pop(),
                    "rate": statistics.median(rates),
                    "min": min(rates),
                    "max": max(rates),
                    "p95": statistics.median(row["P95Milliseconds"] for row in group),
                    "allocated": min(allocated),
                    "allocated_max": max(allocated),
                    "allocations": sorted(allocated),
                }
        except (KeyError, TypeError, ValueError) as error:
            problems.append(f"lane {lane} has unreadable samples: {error!r}")
    return cells, problems


def name(key):
    return f"{key[0]}/{key[1]}/{key[2]}B/batch{key[3]}"


def read_complete(cells):
    """Read plus complete as one rate per (library, payload, batch): a read only counts once its rows are completed, and the
    libraries split the work between the two calls differently (some lease in the read, Princz commits only in the save)."""
    combined = {}
    for (lane, library, payload, batch), read in cells.items():
        complete = cells.get(("complete", library, payload, batch)) if lane == "read" else None
        if complete:
            combined[(library, payload, batch)] = 1.0 / (1.0 / read["rate"] + 1.0 / complete["rate"])
    return combined


def keep_lower(cells, recheck):
    """Each cell keeps the lower allocation of its run and the recheck run, and the samples of both."""
    if recheck and os.path.isdir(recheck):
        for key, cell in load(recheck)[0].items():
            if key in cells and cells[key]["boundary"] == cell["boundary"]:
                cells[key]["allocated"] = min(cells[key]["allocated"], cell["allocated"])
                cells[key]["allocations"] = sorted(cells[key]["allocations"] + cell["allocations"])


def allocation_limit(allocated):
    return max(ALLOCATION_LIMIT_BYTES, ALLOCATION_LIMIT_RATIO * allocated)


def unconfirmed_floor(cell):
    """The second-lowest sample when it is further above the lowest than the limit, so nothing confirms the lowest."""
    samples = cell["allocations"]
    return samples[1] if len(samples) > 1 and samples[1] - samples[0] > allocation_limit(samples[0]) else None


def compare(current, baseline):
    """Returns (report rows, regressions, warnings, retired cell counts by row)."""
    rows, regressions, warnings = [], [], []
    retired = Counter()
    for key in sorted(current):
        cell, old = current[key], baseline.get(key)
        change = ""
        if old is not None and cell["boundary"] != old["boundary"]:
            if is_ours(key[0], key[1]):
                warnings.append(f"{name(key)}: measurement boundary changed; allocation gate skipped")
        elif old is not None:
            diff = cell["allocated"] - old["allocated"]
            change = f"{diff:+,.0f}"
            if is_ours(key[0], key[1]):
                if diff > allocation_limit(old["allocated"]):
                    rise = f"{name(key)}: allocations {old['allocated']:,.0f} -> {cell['allocated']:,.0f} B/op"
                    second = unconfirmed_floor(old)
                    if second is None:
                        regressions.append(rise)
                    else:
                        warnings.append(f"{rise}, not judged: the base commit's next sample is {second:,.0f} B/op")
        rows.append((key, cell, change))
    for key in sorted(baseline.keys() - current.keys()):
        if key[:2] in RETIRED_LEASE_ROWS:
            retired[key[:2]] += 1
        elif is_ours(key[0], key[1]):
            warnings.append(f"{name(key)}: measured on the base commit but not now")
    return rows, regressions, warnings, retired


def render(rows, regressions, warnings, retired, problems, has_baseline, combined=None):
    lines = ["# Outbox library comparison", ""]
    lines.append("Throughput and p95 are medians of each cell's samples on a shared runner, so compare within this report. "
                 "B/op is per transaction or batch, the lowest sample and then the highest. The lanes do not measure identical "
                 "work and the libraries do not give the same guarantees, so no ratio against another library is shown: see each lane's "
                 "`environment.json` and `benchmarks/Outbox.Comparisons/README.md`.")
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
                  "| Library | JSON bytes | Batch | msg/s | min-max msg/s | p95 ms | B/op low-high | low vs base |",
                  "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |"]
        for (_, library, payload, batch), cell, change in lane_rows:
            lines.append(f"| {library} | {payload} | {batch} | {cell['rate']:,.0f} | {cell['min']:,.0f}-{cell['max']:,.0f} | "
                         f"{cell['p95']:,.3f} | {cell['allocated']:,.0f}-{cell['allocated_max']:,.0f} | {change} |")
        lines.append("")
    if combined:
        lines += ["## read+complete", "", "One rate for reading and completing the same rows: 1 / (1/read + 1/complete).", "",
                  "| Library | JSON bytes | Batch | msg/s |", "| --- | ---: | ---: | ---: |"]
        lines += [f"| {library} | {payload} | {batch} | {rate:,.0f} |" for (library, payload, batch), rate in sorted(combined.items())]
        lines.append("")
    return "\n".join(lines)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("current")
    parser.add_argument("output")
    parser.add_argument("--baseline")
    parser.add_argument("--recheck")
    parser.add_argument("--baseline-recheck")
    parser.add_argument("--allocation-accepted", action="store_true",
                        help="report allocation regressions as warnings ([benchmark-allocation-accepted])")
    args = parser.parse_args()

    current, problems = load(args.current)
    # A base commit can predate a lane, so only cells present on both sides are compared.
    baseline = load(args.baseline)[0] if args.baseline and os.path.isdir(args.baseline) else {}
    # A lane that failed stays out; the lanes that finished are still compared, and the run still exits 2.
    keep_lower(current, args.recheck)
    keep_lower(baseline, args.baseline_recheck)
    lanes = {key[0] for key in current}
    rows, regressions, warnings, retired = compare(current, {k: v for k, v in baseline.items() if k[0] in lanes})
    if args.allocation_accepted:
        warnings = [f"{r} (accepted by [benchmark-allocation-accepted])" for r in regressions] + warnings
        regressions = []
    with open(args.output, "w", encoding="utf-8") as f:
        f.write(render(rows, regressions, warnings, retired, problems, bool(baseline), read_complete(current)))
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
