#!/usr/bin/env python3
"""Summarize durable, uninstrumented runs; Python standard library only."""
import argparse
import json
from collections import defaultdict
from pathlib import Path
from statistics import median


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directories", nargs="+", type=Path)
    args = parser.parse_args()
    print("| Run / case | Text bytes | Random | Batch × groups | Samples | Median msg/s (min–max) | Median save / dispatch ms | P50 / P95 / P99 ms | Alloc B/msg | Client CPU ms/msg | WAL B/msg |")
    print("|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|")
    for directory in args.directories:
        if (directory / "INVALIDATED.txt").exists():
            raise SystemExit(f"Refusing invalidated results: {directory}")
        env = json.loads((directory / "environment.json").read_text())
        if not env.get("durableQueues") or "profile" in directory.name:
            raise SystemExit(f"Expected durable, uninstrumented results: {directory}")
        rows = json.loads((directory / "samples.json").read_text())
        grouped = defaultdict(list)
        for row in rows:
            grouped[(row["name"], row["payloadBytes"], row["randomPayload"], row["batch"], row["workBatches"])].append(row)
        for (name, payload, random, batch, groups), samples in sorted(grouped.items()):
            def m(key):
                return median(s[key] for s in samples)
            rates = [s["messagesPerSecond"] for s in samples]
            latency = " / ".join(f"{m(k):.2f}" for k in ("p50Milliseconds", "p95Milliseconds", "p99Milliseconds"))
            print(f"| {directory.name}/{name} | {payload} | {random} | {batch} × {groups} | {len(samples)} | "
                  f"{median(rates):.0f} ({min(rates):.0f}–{max(rates):.0f}) | "
                  f"{m('saveMilliseconds'):.2f} / {m('dispatchMilliseconds'):.2f} | {latency} | "
                  f"{m('allocatedBytesPerMessage'):.0f} | {m('cpuMillisecondsPerMessage'):.3f} | {m('walBytesPerMessage'):.0f} |")


if __name__ == "__main__":
    main()
