#!/usr/bin/env python3
"""Run one verified confirmed-delivery case per fresh process."""

import argparse
import datetime
import itertools
import json
import os
from pathlib import Path
import random
import runpy
import subprocess
import time


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--binary", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--samples", default=3, type=int)
    parser.add_argument("--iterations", default=40, type=int)
    parser.add_argument("--seed", default=1701, type=int)
    parser.add_argument("--random", action="store_true")
    parser.add_argument("--overlap-pool-control", action="store_true",
                        help="Compare default/256 retention with the existing four-batch pipeline case.")
    args = parser.parse_args()
    if args.samples < 1 or args.iterations < 1:
        parser.error("Use positive samples and iterations.")
    binary, output = args.binary.resolve(strict=True), args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    if (output / "manifest.json").exists():
        parser.error("Choose a fresh output directory.")
    helpers = runpy.run_path(str(Path(__file__).with_name("run-database-comparison.py")))
    sha256, summarize = helpers["sha256"], helpers["summarize"]
    dotnet = Path(os.environ["DOTNET_ROOT"]) / "dotnet" if "DOTNET_ROOT" in os.environ else "dotnet"
    matrix = [dict(variant=variant, batch=batch, chars=chars, concurrency=1,
                   empty=False, random=args.random)
              for batch, chars, variant in itertools.product(
                  [1, 100], [512, 8192],
                  ["db-current", "db-explicit", "db-auto", "db-command-pool"])]
    if args.overlap_pool_control:
        matrix = [dict(variant="group-p32-overlap", batch=100, chars=8192, concurrency=4,
                       empty=False, random=args.random, fullCaseName=True,
                       workBatches=4, poolArraysPerPartition=capacity) for capacity in [None, 256]]
    metadata = dict(startedUtc=datetime.datetime.now(datetime.timezone.utc).isoformat(),
                    samples=args.samples, iterations=args.iterations, warmups=10,
                    seed=args.seed, entropy=args.random,
                    overlapPoolControl=args.overlap_pool_control,
                    sourceSha256={path.name: sha256(path) for path in
                        [Path(__file__), Path(__file__).with_name("run-database-comparison.py")]},
                    binaries={path.name: sha256(path) for path in sorted(binary.parent.glob("*.dll"))},
                    records=[], summary=[], completed=False,
                    producer="compatibility" if args.overlap_pool_control else "array",
                    scope="One existing verified tuning case per fresh process, shuffled within each repetition. JSON, durable classic queue, persistent mandatory confirmed RabbitMQ publication, decoded exact receipt and SQL completion checks. Metrics include producer/driver/publisher/receiver/harness work. Quantile summary is median/range of short-run process statistics, not pooled tails. No concurrent build/test/experiment and no credential/environment dump.")

    def save():
        metadata["summary"] = summarize(metadata["records"])
        (output / "manifest.json").write_text(json.dumps(metadata, indent=2) + "\n")

    save()
    for sample in range(args.samples):
        order = matrix.copy()
        random.Random(args.seed + sample).shuffle(order)
        for cell in order:
            label = f"s{sample}-{cell['variant']}-b{cell['batch']}-c{cell['chars']}"
            if "poolArraysPerPartition" in cell:
                label += "-pool" + str(cell["poolArraysPerPartition"] or "default")
            directory = output / label
            case_name = cell["variant"] if cell.get("fullCaseName") else f"{cell['variant']}-b{cell['batch']}"
            command = [str(dotnet), str(binary), "--stage", "finalists" if args.overlap_pool_control else "database-dispatch",
                       "--only", case_name,
                       "--payloads", str(cell["chars"]), "--samples", "1",
                       "--iterations", str(args.iterations), "--output", str(directory)]
            if args.random:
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
                raise RuntimeError(f"Confirmed-delivery cell failed: {label}")
            result_path = directory / "samples.json"
            results = json.loads(result_path.read_text())
            if len(results) != 1:
                raise RuntimeError("Expected exactly one verified case per process.")
            row = results[0]
            metrics = {name: row[name] for name in ["messagesPerSecond", "allocatedBytesPerMessage",
                "p50Milliseconds", "p95Milliseconds", "p99Milliseconds", "cpuMillisecondsPerMessage",
                "walBytesPerMessage"]}
            metadata["records"].append(dict(cell=cell, sample=sample, command=command,
                processSeconds=time.monotonic() - started, resultFile=str(result_path.relative_to(output)),
                skipped=False, metrics=metrics,
                retainedPreparedConnections=row["retainedPreparedConnections"],
                databaseSessionsAfterRun=row["databaseSessionsAfterRun"]))
            save()
            print(f"confirmed {label}: {len(metadata['records'])}/{len(matrix) * args.samples}", flush=True)
    metadata["completed"] = True
    metadata["completedUtc"] = datetime.datetime.now(datetime.timezone.utc).isoformat()
    save()


if __name__ == "__main__":
    main()
