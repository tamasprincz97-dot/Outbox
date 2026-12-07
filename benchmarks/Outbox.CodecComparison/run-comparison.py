#!/usr/bin/env python3
"""Run isolated, shuffled serializer or confirmed RabbitMQ codec comparisons."""
import argparse
import csv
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
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--binary", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--mode", choices=["micro", "broker"], default="micro")
    parser.add_argument("--samples", type=int, default=3)
    size = parser.add_mutually_exclusive_group()
    size.add_argument("--json-bytes", help="comma-separated reference JSON sizes (512–16384 bytes)")
    size.add_argument("--chars", help="legacy comma-separated text lengths")
    parser.add_argument("--codecs", default="json,json-generated,memorypack,messagepack,messagepack-lz4,contractless,contractless-lz4,contractless-lz4-pooled,rabbitmq-default,rabbitmq-lz4")
    parser.add_argument("--entropy", choices=["both", "repeated", "random"], default="both")
    parser.add_argument("--iterations", type=int)
    parser.add_argument("--minimum-ms", type=int, default=200)
    parser.add_argument("--concurrency", type=int, default=32)
    parser.add_argument("--seed", type=int, default=99017)
    args = parser.parse_args()
    if args.samples < 1:
        parser.error("samples must be positive")
    binary = args.binary.resolve(strict=True)
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    if (output / "manifest.json").exists():
        parser.error("Choose a new output directory")
    entropy = [False, True] if args.entropy == "both" else [args.entropy == "random"]
    exact_bytes = args.chars is None
    axis = "json-bytes" if exact_bytes else "chars"
    sizes = [int(n) for n in (args.chars or args.json_bytes or "512,1024,2048,4096,8192,12288,16384").split(",")]
    if exact_bytes and any(n < 512 or n > 16384 for n in sizes):
        parser.error("--json-bytes sizes must be between 512 and 16384")
    matrix = [dict(codec=c, size=n, entropy=e) for c, n, e in itertools.product(args.codecs.split(","), sizes, entropy)]
    dotnet = str(Path(os.environ["DOTNET_ROOT"]) / "dotnet") if "DOTNET_ROOT" in os.environ else "dotnet"
    manifest = dict(startedUtc=datetime.datetime.now(datetime.timezone.utc).isoformat(),
                    mode=args.mode, sizeAxis=axis, samples=args.samples, seed=args.seed,
                    concurrency=args.concurrency, minimumMilliseconds=args.minimum_ms,
                    binaries={p.name: sha256(p) for p in sorted(binary.parent.glob("*.dll"))},
                    sources={p.name: sha256(p) for p in sorted(Path(__file__).parent.iterdir()) if p.suffix in [".cs", ".csproj", ".py"]},
                    records=[], summary=[], completed=False,
                    scope="Fresh process per codec/payload/sample, shuffled within repetition. No concurrent builds/tests/experiments. Process samples are independent measurement units; no pooled quantile or cross-repetition allocation trimming.")

    def save():
        groups = {}
        for row in manifest["records"]:
            key = (row["cell"]["codec"], row["cell"]["size"], row["cell"]["entropy"])
            groups.setdefault(key, []).append(row)
        summary = []
        for (codec, size, ent), rows in sorted(groups.items()):
            cell = dict(codec=codec, size=size, entropy=ent, samples=len(rows), jsonBytes=rows[0]["jsonBytes"], payloadBytes=rows[0]["payloadBytes"],
                        encoding=rows[0].get("encoding"))
            for metric in rows[0]["metrics"]:
                values = [r["metrics"][metric] for r in rows]
                cell[metric] = dict(median=statistics.median(values), min=min(values), max=max(values))
            summary.append(cell)
        manifest["summary"] = summary
        (output / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n")
        if summary:
            with (output / "summary.csv").open("w", newline="") as f:
                writer = csv.writer(f)
                keys = list(summary[0])[:7]
                metrics = list(manifest["records"][0]["metrics"])
                writer.writerow(keys + [m + "_" + s for m in metrics for s in ["median", "min", "max"]])
                for row in summary:
                    writer.writerow([row[k] for k in keys] + [row[m][s] for m in metrics for s in ["median", "min", "max"]])
    save()
    for sample in range(args.samples):
        shuffled = matrix.copy()
        random.Random(args.seed + sample).shuffle(shuffled)
        for cell in shuffled:
            label = f"s{sample}-{cell['codec']}-{axis}{cell['size']}-{'entropy' if cell['entropy'] else 'repeat'}"
            result = output / (label + ".json")
            command = [dotnet, str(binary), "--mode", args.mode, "--codec", cell["codec"],
                       "--" + axis, str(cell["size"]), "--sample", str(sample), "--concurrency", str(args.concurrency),
                       "--minimum-ms", str(args.minimum_ms), "--output", str(result)]
            if cell["entropy"]:
                command.append("--entropy")
            if args.iterations is not None:
                command += ["--iterations", str(args.iterations)]
            elif args.mode == "broker":
                command += ["--iterations", str(4096 if cell["size"] <= 8192 else 1024)]
            start = time.monotonic()
            with (output / (label + ".log")).open("w") as log:
                child = subprocess.run(command, stdout=log, stderr=subprocess.STDOUT, timeout=240)
            if child.returncode:
                manifest["failure"] = dict(cell=cell, sample=sample, code=child.returncode, logFile=label + ".log")
                save()
                raise RuntimeError("Codec cell failed: " + label)
            row = json.loads(result.read_text())
            metrics = row["metrics"]
            if args.mode == "micro":
                metrics = {phase + "_" + name: metrics[phase][name]
                           for phase in ["encode", "decode", "roundtrip"]
                           for name in ["nanosecondsPerMessage", "allocatedBytesPerMessage"]}
            else:
                metrics = {name: metrics[name] for name in ["messagesPerSecond", "allocatedBytesPerMessage", "cpuMillisecondsPerMessage"]}
            manifest["records"].append(dict(cell=cell, sample=sample, jsonBytes=row["jsonBytes"], payloadBytes=row["payloadBytes"], encoding=row["encoding"],
                                            metrics=metrics, resultFile=result.name,
                                            processSeconds=time.monotonic() - start))
            save()
            print(f"codec {label}: {len(manifest['records'])}/{len(matrix) * args.samples}", flush=True)
    manifest["completed"] = True
    manifest["completedUtc"] = datetime.datetime.now(datetime.timezone.utc).isoformat()
    save()


if __name__ == "__main__":
    main()
