#!/usr/bin/env python3
"""Run randomized fresh-process streaming cells. Build once before starting this runner."""
import argparse
import datetime
import hashlib
import itertools
import json
import os
from pathlib import Path
import random
import subprocess
import sys
import time


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--repetitions", type=int, default=3)
    parser.add_argument("--batches", default="100")
    parser.add_argument("--bytes", default="8192,131072")
    parser.add_argument("--publishers", default="noop,rabbitmq")
    parser.add_argument("--modes", default="batch,paired-full,incremental")
    parser.add_argument("--retentions", default="default,256")
    parser.add_argument("--iterations", type=int, default=20)
    parser.add_argument("--warmups", type=int, default=10)
    parser.add_argument("--seed", type=int, default=20261105)
    parser.add_argument("--output", default="artifacts/streaming-comparison")
    args = parser.parse_args()
    if args.repetitions < 1 or args.iterations < 1 or args.warmups < 0:
        parser.error("invalid repetition/iteration/warmup count")
    root = Path(__file__).resolve().parents[2]
    binary = root / "benchmarks/Outbox.StreamingComparison/bin/Release/net10.0/Outbox.Tuning.dll"
    if not binary.is_file():
        parser.error("build the standalone Release project before starting the runner")
    output = (root / args.output).resolve()
    output.mkdir(parents=True, exist_ok=True)
    all_sources = sorted(set((root / "Princz.Outbox").rglob("*.cs")) | set((root / "benchmarks/Outbox.StreamingComparison").glob("*.cs")))
    all_sources = [p for p in all_sources if not {"obj", "bin"}.intersection(p.relative_to(root).parts)]
    source_hashes = {str(p.relative_to(root)): sha(p) for p in all_sources}
    source_hashes["benchmarks/Outbox.StreamingComparison/run-comparison.py"] = sha(Path(__file__))
    binary_hashes = {p.name: sha(p) for p in sorted(binary.parent.glob("*.dll"))}
    metadata = dict(startedUtc=datetime.datetime.now(datetime.timezone.utc).isoformat(),
                    configuration=vars(args), sourceHashes=source_hashes, binaryHashes=binary_hashes,
                    note="One fresh child per cell; shuffled within each repetition; no build/test overlap is permitted by the operator.")
    (output / "manifest.json").write_text(json.dumps(metadata, indent=2) + "\n")
    cells = list(itertools.product(args.modes.split(","), args.publishers.split(","),
                                  map(int, args.batches.split(",")), map(int, args.bytes.split(",")), args.retentions.split(",")))
    if any(m not in ("batch", "paired-full", "incremental") or p not in ("noop", "rabbitmq") or r not in ("default", "256")
           for m, p, _, _, r in cells):
        parser.error("invalid mode, publisher or retention")
    rng = random.Random(args.seed)
    runs = []
    for repetition in range(args.repetitions):
        order = cells.copy()
        rng.shuffle(order)
        for mode, publisher, batch, size, retention in order:
            name = f"{mode}-{publisher}-b{batch}-bytes{size}-pool{retention}-r{repetition}"
            result_path = output / (name + ".json")
            command = ["dotnet", str(binary), "--mode", mode, "--publisher", publisher,
                       "--batch", str(batch), "--bytes", str(size), "--iterations", str(args.iterations),
                       "--warmups", str(args.warmups), "--sample", str(repetition), "--output", str(result_path)]
            env = os.environ.copy()
            setting = "DOTNET_SYSTEM_BUFFERS_SHAREDARRAYPOOL_MAXARRAYSPERPARTITION"
            env.pop(setting, None)
            if retention != "default":
                env[setting] = retention
            started = time.monotonic()
            with (output / (name + ".log")).open("w") as log:
                completed = subprocess.run(command, cwd=root, env=env, stdout=log, stderr=subprocess.STDOUT, timeout=300)
            row = dict(name=name, repetition=repetition, mode=mode, publisher=publisher, batch=batch,
                       payloadBytes=size, poolRetention=retention, seconds=time.monotonic() - started,
                       exitCode=completed.returncode, result=result_path.name)
            runs.append(row)
            (output / "runs.json").write_text(json.dumps(runs, indent=2) + "\n")
            print(f"{len(runs)}/{len(cells) * args.repetitions} {name}: exit {completed.returncode}", flush=True)
            if completed.returncode:
                print(f"Failed cell log: {output / (name + '.log')}", file=sys.stderr)
                return completed.returncode
            result = json.loads(result_path.read_text())
            if len(result["observations"]) != args.iterations or result["assemblyHashes"]["Outbox.Tuning.dll"] != binary_hashes["Outbox.Tuning.dll"]:
                raise RuntimeError("measurement count or binary changed")
    metadata["completedUtc"] = datetime.datetime.now(datetime.timezone.utc).isoformat()
    metadata["completedRuns"] = len(runs)
    (output / "manifest.json").write_text(json.dumps(metadata, indent=2) + "\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
