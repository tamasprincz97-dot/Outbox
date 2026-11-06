#!/usr/bin/env python3
"""Run database comparison cells sequentially in shuffled fresh processes."""

import argparse
import datetime
import hashlib
import itertools
import json
import os
from pathlib import Path
import random
import statistics
import subprocess
import time


def sha256(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def cells(lane, phase, entropy):
    variants = (["array", "copy", "two-trip-array", "one-trip-array"]
                if lane == "producer" else
                ["core", "paired-explicit", "paired-auto", "commandpool"])
    if phase == "initial":
        shapes = [(batch, chars, 1, False) for batch, chars in itertools.product([1, 100], [512, 8192])]
    elif phase == "empty" and lane == "dispatch":
        shapes = [(100, 512, 1, True)]
    elif phase == "concurrent" and lane == "dispatch":
        shapes = [(100, 8192, 4, False)]
    elif phase == "large":
        shapes = [(1, 131072, 1, False), (100, 131072, 1, False)]
    elif phase == "batch-extend" and lane == "producer":
        variants = ["array", "copy"]
        shapes = [(batch, chars, 1, False) for batch, chars in itertools.product([16, 1000], [512, 8192])]
    else:
        raise ValueError(f"Unsupported {lane}/{phase}")
    return [dict(variant=variant, batch=batch, chars=chars, concurrency=concurrency,
                 empty=empty, random=entropy)
            for batch, chars, concurrency, empty in shapes for variant in variants]


def summarize(records):
    groups = {}
    for record in records:
        if record["skipped"]:
            continue
        cell = record["cell"]
        key = tuple(cell.items())
        groups.setdefault(key, []).append(record)
    result = []
    for key, rows in groups.items():
        metrics = {}
        for name in ["messagesPerSecond", "cyclesPerSecond", "millisecondsPerTransaction",
                     "allocatedBytesPerMessage", "allocatedBytesPerCycle",
                     "p50Milliseconds", "p95Milliseconds", "p99Milliseconds",
                     "clientCpuMillisecondsPerMessage", "cpuMillisecondsPerMessage",
                     "serverGlobalWalBytesPerMessage", "walBytesPerMessage"]:
            values = [row["metrics"][name] for row in rows if row["metrics"].get(name) is not None]
            if values:
                metrics[name] = dict(median=statistics.median(values), minimum=min(values), maximum=max(values))
        result.append(dict(cell=dict(key), processes=len(rows), metrics=metrics,
                           resultFiles=[row["resultFile"] for row in rows]))
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--lane", required=True, choices=["producer", "dispatch"])
    parser.add_argument("--phase", default="initial", choices=["initial", "empty", "concurrent", "large", "batch-extend"])
    parser.add_argument("--binary", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--samples", default=3, type=int)
    parser.add_argument("--iterations", default=20, type=int)
    parser.add_argument("--warmups", default=5, type=int)
    parser.add_argument("--seed", default=1701, type=int)
    parser.add_argument("--random", action="store_true")
    parser.add_argument("--only-batches", help="Comma-separated batch sizes within the selected phase.")
    parser.add_argument("--only-chars", help="Comma-separated text lengths within the selected phase.")
    parser.add_argument("--only-variants", help="Comma-separated strategies within the selected phase.")
    parser.add_argument("--pool-retention-control", action="store_true",
                        help="Interleave default and 256-array-per-partition runtime controls.")
    args = parser.parse_args()
    if args.samples < 1 or args.iterations < 1 or args.warmups < 0:
        parser.error("Use positive samples/iterations and nonnegative warmups.")
    binary, output = args.binary.resolve(strict=True), args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    if (output / "manifest.json").exists():
        parser.error("Choose a fresh output directory; existing runs are not overwritten.")
    dotnet = Path(os.environ["DOTNET_ROOT"]) / "dotnet" if "DOTNET_ROOT" in os.environ else "dotnet"
    metadata = dict(startedUtc=datetime.datetime.now(datetime.timezone.utc).isoformat(),
                    lane=args.lane, phase=args.phase, samples=args.samples,
                    iterations=args.iterations, warmups=args.warmups, seed=args.seed,
                    entropy=args.random, sourceSha256=sha256(Path(__file__)),
                    filters=dict(batches=args.only_batches, chars=args.only_chars, variants=args.only_variants),
                    poolRetentionControl=args.pool_retention_control,
                    binaries={path.name: sha256(path) for path in sorted(binary.parent.glob("*.dll"))},
                    records=[], summary=[], completed=False,
                    scope="Fresh-process single cells in deterministic shuffled order within each repetition. No concurrent builds, tests or experiments. Cell throughput is timed operation work, not sustained producer arrival. Raw quantiles are short-run diagnostics; summary uses medians/ranges of process-level results, not pooled percentiles. No credentials or environment dumps are recorded.")

    def save():
        metadata["summary"] = summarize(metadata["records"])
        (output / "manifest.json").write_text(json.dumps(metadata, indent=2) + "\n")

    save()
    matrix = cells(args.lane, args.phase, args.random)
    for field, values, convert in [("batch", args.only_batches, int), ("chars", args.only_chars, int),
                                   ("variant", args.only_variants, str)]:
        if values:
            selected = {convert(value) for value in values.split(",")}
            matrix = [cell for cell in matrix if cell[field] in selected]
    if not matrix:
        parser.error("Filters selected no cells.")
    if args.pool_retention_control:
        matrix = [dict(cell, poolArraysPerPartition=capacity) for cell in matrix for capacity in [None, 256]]
    for sample in range(args.samples):
        order = matrix.copy()
        random.Random(args.seed + sample).shuffle(order)
        for cell in order:
            label = f"s{sample}-{cell['variant']}-b{cell['batch']}-c{cell['chars']}-j{cell['concurrency']}"
            if cell["empty"]:
                label += "-empty"
            if "poolArraysPerPartition" in cell:
                label += "-pool" + str(cell["poolArraysPerPartition"] or "default")
            result_path = output / (label + ".json")
            command = [str(dotnet), str(binary), "--writer" if args.lane == "producer" else "--mode", cell["variant"],
                       "--batch", str(cell["batch"]), "--chars", str(cell["chars"]),
                       "--warmups", str(args.warmups), "--iterations", str(args.iterations),
                       "--output", str(result_path)]
            if args.lane == "dispatch":
                command += ["--concurrency", str(cell["concurrency"]), "--sample", str(sample)]
            if cell["empty"]:
                command.append("--empty")
            if cell["random"]:
                command.append("--random")
            child_environment = os.environ.copy()
            if "poolArraysPerPartition" in cell:
                setting = "DOTNET_SYSTEM_BUFFERS_SHAREDARRAYPOOL_MAXARRAYSPERPARTITION"
                if cell["poolArraysPerPartition"] is None:
                    child_environment.pop(setting, None)
                else:
                    child_environment[setting] = str(cell["poolArraysPerPartition"])
            started = time.monotonic()
            with (output / (label + ".log")).open("w") as log:
                run = subprocess.run(command, stdout=log, stderr=subprocess.STDOUT,
                                     env=child_environment, timeout=300)
            if run.returncode:
                metadata["failure"] = dict(cell=cell, sample=sample, exitCode=run.returncode, logFile=label + ".log")
                save()
                raise RuntimeError(f"Cell failed: {label}; inspect its log.")
            data = json.loads(result_path.read_text())
            metrics = {key: data[key] for key in [
                "messagesPerSecond", "cyclesPerSecond", "millisecondsPerTransaction", "allocatedBytesPerMessage",
                "allocatedBytesPerCycle", "p50Milliseconds", "p95Milliseconds", "p99Milliseconds",
                "clientCpuMillisecondsPerMessage", "cpuMillisecondsPerMessage", "serverGlobalWalBytesPerMessage", "walBytesPerMessage"
            ] if key in data}
            metadata["records"].append(dict(cell=cell, sample=sample, command=command,
                processSeconds=time.monotonic() - started, resultFile=result_path.name,
                skipped=data.get("skipped", False), metrics=metrics))
            save()
            print(f"{args.lane}/{args.phase} {label}: {len(metadata['records'])}/{len(matrix) * args.samples}", flush=True)
    metadata["completed"] = True
    metadata["completedUtc"] = datetime.datetime.now(datetime.timezone.utc).isoformat()
    save()


if __name__ == "__main__":
    main()
