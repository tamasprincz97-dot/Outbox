#!/usr/bin/env python3
# Usage, from the repository root: python3 docs/performance/data/protopromise/build.py docs/performance/data/protopromise/protopromise-all-runs.csv
# Also writes the run metadata, protopromise-runs.csv, into the output file's directory.
# Collects every ProtoPromise (P01-P06) measurement into one CSV. Hand-transcribed runs come from
# docs/performance/protopromise-evaluation-2026-11-22.md at 23d66ab; the 2026-11-27 run is read from micro-items.csv.
import csv, os, statistics, sys
rows = []
def add(run, item, case, arm, ratio=None, lo=None, hi=None, ahead=None, rounds=None, verdict="", ctrl_ns=None, arm_ns=None,
        ctrl_b=None, arm_b=None, instr_lo=None, instr_hi=None, ctime_lo=None, ctime_hi=None, note=""):
    rows.append(dict(id=f"{run}|{item}|{case}|{arm}", run=run, item=item, case=case, arm=arm, time_ratio=ratio, ratio_lo=lo, ratio_hi=hi, rounds_ahead=ahead,
                     rounds=rounds, verdict=verdict, control_ns=ctrl_ns, arm_ns=arm_ns, control_bytes=ctrl_b, arm_bytes=arm_b,
                     instr_ratio_lo=instr_lo, instr_ratio_hi=instr_hi, counter_time_lo=ctime_lo, counter_time_hi=ctime_hi, note=note))

# 1. Smoke: workstation, in-process ShortRun. Ratios computed from ns; the flowing switch leaked into later cases.
S = "smoke"
for case, ctrl, arms in [
    ("InFlight=1, Pending=True", (71, 0), {"DefaultValueTask": (69, 152), "PlainTask": (67, 152), "AsyncPromise": (81, 0), "PromiseFlowingContext": (77, 0), "PromiseAsValueTask": (89, 0)}),
    ("InFlight=16, Pending=True", (94, 133), {"DefaultValueTask": (77, 152), "PlainTask": (71, 152), "AsyncPromise": (68, 0)}),
    ("InFlight=16, Pending=False", (19, 0), {"DefaultValueTask": (17, 0), "PlainTask": (18, 0), "AsyncPromise": (17, 0), "PromiseFlowingContext": (16, 0), "PromiseAsValueTask": (19, 0)}),
]:
    for arm, (ns, b) in arms.items():
        add(S, "P01", case, arm, round(ns / ctrl[0], 3), rounds=1, ctrl_ns=ctrl[0], arm_ns=ns, ctrl_b=ctrl[1], arm_b=b, note="in-process; switch leaked")
for arm, ns, b in [("CancelationSourceToBcl", 494, 86), ("ProtoTokenOnly", 197, 0)]:
    add(S, "P02", "one case", arm, round(ns / 53, 3), rounds=1, ctrl_ns=53, arm_ns=ns, ctrl_b=0, arm_b=b)

# 2. Out-of-process, one round, workstation.
O = "oop1"
arms = ["DefaultValueTask", "PlainTask", "AsyncPromise", "PromiseFlowingContext", "PromiseAsValueTask"]
for case, ctrl, vals in [
    ("InFlight=1, Pending=False", (19.1, 0), [(17.8, 0), (15.5, 0), (18.5, 0), (28.4, 0), (17.8, 0)]),
    ("InFlight=1, Pending=True", (48.1, 0), [(52.5, 152), (52.0, 152), (49.0, 0), (49.4, 0), (64.7, 0)]),
    ("InFlight=16, Pending=False", (14.3, 0), [(14.2, 0), (15.8, 0), (20.5, 0), (14.4, 0), (13.7, 0)]),
    ("InFlight=16, Pending=True", (54.7, 133), [(55.6, 152), (54.1, 152), (58.8, 0), (50.6, 0), (61.8, 0)]),
]:
    for arm, (ns, b) in zip(arms, vals):
        add(O, "P01", case, arm, round(ns / ctrl[0], 3), rounds=1, ctrl_ns=ctrl[0], arm_ns=ns, ctrl_b=ctrl[1], arm_b=b)
for arm, ns, b in [("CancelationSourceToBcl", 325.0, 86), ("ProtoTokenOnly", 152.1, 0)]:
    add(O, "P02", "one case", arm, round(ns / 37.5, 3), rounds=1, ctrl_ns=37.5, arm_ns=ns, ctrl_b=0, arm_b=b)

# 3. Cloud VM (Intel Xeon), three rounds; per-round ratios. Threshold 61.6%: no time verdict possible.
V = "vm3"
vm = [
    ("P01", "InFlight=16, Pending=True", "PromiseFlowingContext", [0.85, 0.96, 0.77], 133, 0),
    ("P01", "InFlight=64, Pending=True", "PromiseFlowingContext", [0.83, 0.90, 0.70], 147, 0),
    ("P01", "InFlight=1, Pending=True", "PromiseFlowingContext", [1.21, 0.92, 1.36], 0, 0),
    ("P02", "one case", "CancelationSourceToBcl", [7.31, 6.33, 5.93], 0, 86),
    ("P02", "one case", "ProtoTokenOnly", [3.86, 3.37, 3.29], 0, 0),
    ("P03", "LockPending=True", "PromiseLayers", [0.78, 0.72, 0.69], 280, 0),
    ("P03", "LockPending=True", "PromiseFlowingContext", [1.10, 1.56, 0.82], 280, 0),
    ("P04", "InFlight=1", "PromiseFlowingContext", [1.23, 1.31, 1.25], 0, 0),
    ("P04", "InFlight=1", "PromiseAsValueTask", [1.14, 1.18, 1.21], 0, 0),
    ("P04", "InFlight=16", "PromiseFlowingContext", [0.91, 0.88, 0.97], 133, 0),
    ("P05", "Deliveries=16", "PromiseFlowingContext", [1.40, 1.27, 1.10], 410, 144),
    ("P06", "Waiters=0", "ProtoPromiseAsyncLock", [0.65, 0.60, 0.59], 1, 1),
    ("P06", "Waiters=0", "Semaphore", [0.69, 0.78, 0.66], 1, 1),
    ("P06", "Waiters=15", "ProtoPromiseAsyncLock", [0.60, 0.51, 0.33], 1, 1),
    ("P06", "Waiters=15", "Semaphore", [0.71, 0.63, 0.41], 1, 1321),
]
for item, case, arm, r, cb, ab in vm:
    add(V, item, case, arm, statistics.median(r), min(r), max(r), sum(x < 1 for x in r), 3, "not measured (3 rounds)", ctrl_b=cb, arm_b=ab)
for item, case, arm, cb, ab in [("P03", "LockPending=False", "PromiseLayers", 280, 0), ("P03", "LockPending=False", "PromiseFlowingContext", 280, 0),
        ("P03", "LockPending=False", "PromiseInnerLayer", 280, 210), ("P03", "LockPending=True", "PromiseInnerLayer", 280, 210),
        ("P04", "InFlight=16", "PlainTask", 133, 152), ("P04", "InFlight=1", "PlainTask", 0, 152), ("P05", "Deliveries=1", "PromiseFlowingContext", 144, 144)]:
    add(V, item, case, arm, ctrl_b=cb, arm_b=ab, rounds=3, note="allocation only")

# 4. Workstation, five rounds (2026-11-22), threshold 13.1%.
W = "ws5"
ws = [
    ("P01", "InFlight=1, Pending=True", "PromiseFlowingContext", 1.13, 1.09, 1.27, 0, 0, 0),
    ("P01", "InFlight=1, Pending=True", "PromiseAsValueTask", 1.37, 1.37, 1.39, None, 0, 0),
    ("P01", "InFlight=16, Pending=True", "PromiseFlowingContext", 0.94, 0.90, 1.08, 4, 133, 0),
    ("P01", "InFlight=16, Pending=True", "PromiseAsValueTask", 1.16, 1.15, 1.16, None, 133, 0),
    ("P01", "InFlight=64, Pending=True", "AsyncPromise", 0.90, 0.81, 0.91, 5, 147, 0),
    ("P01", "InFlight=64, Pending=True", "PromiseFlowingContext", 0.94, 0.84, 1.14, 4, 147, 0),
    ("P02", "one case", "CancelationSourceToBcl", 8.1, 7.8, 8.1, 0, 0, 86),
    ("P02", "one case", "ProtoTokenOnly", 4.1, 4.0, 4.2, 0, 0, 0),
    ("P03", "LockPending=True", "PromiseLayers", 1.04, 1.04, 1.05, None, 280, 0),
    ("P03", "LockPending=True", "PromiseFlowingContext", 1.15, 1.12, 1.17, None, 280, 0),
    ("P03", "LockPending=False", "PromiseFlowingContext", 1.20, 1.17, 1.23, None, 280, 0),
    ("P04", "InFlight=1", "PromiseFlowingContext", 1.05, 0.95, 1.12, 1, 0, 0),
    ("P04", "InFlight=16", "PromiseFlowingContext", 1.05, 1.01, 1.09, 0, 133, 0),
    ("P04", "InFlight=16", "PromiseAsValueTask", 1.15, 1.08, 1.20, None, 133, 0),
    ("P05", "Deliveries=1", "PromiseFlowingContext", 1.25, 1.19, 1.44, None, 144, 144),
    ("P05", "Deliveries=16", "PromiseFlowingContext", 1.17, 1.13, 1.19, None, 410, 144),
    ("P05", "Deliveries=16", "PromiseAsValueTask", 1.11, 1.06, 1.12, None, 410, 144),
    ("P06", "Waiters=0", "ProtoPromiseAsyncLock", 0.53, 0.53, 0.53, 5, 1, 1),
    ("P06", "Waiters=15", "ProtoPromiseAsyncLock", 0.49, 0.49, 0.50, 5, 1, 1),
    ("P06", "Waiters=15", "Semaphore", 0.48, 0.48, 0.48, 5, 1, 1321),
]
for item, case, arm, r, lo, hi, ahead, cb, ab in ws:
    v = "faster" if hi < 1 - 0.131 else "slower" if lo > 1 + 0.131 else "within noise (13.1%)"
    add(W, item, case, arm, r, lo, hi, ahead, 5, v, ctrl_b=cb, arm_b=ab)

# 5. Reserved cores (AMD EPYC), ten rounds, threshold 20.2%; plus hardware counters (instructions ratio vs Control).
E = "epyc10"
ep = [  # item, case, arm, BDN median gain %, ahead, instr lo/hi, counter-time lo/hi, ctrl B, arm B
    ("P01", "InFlight=16, Pending=True", "AsyncPromise", 42.3, 10, .70, .70, .54, .57, 133, 0),
    ("P01", "InFlight=16, Pending=True", "PromiseFlowingContext", 37.7, 10, .82, .82, .63, .65, 133, 0),
    ("P01", "InFlight=16, Pending=True", "PromiseAsValueTask", 31.7, 10, .93, .93, .73, .76, 133, 0),
    ("P01", "InFlight=64, Pending=True", "AsyncPromise", 47.2, 10, .67, .67, .51, .55, 147, 0),
    ("P01", "InFlight=64, Pending=True", "PromiseFlowingContext", 36.4, 10, .82, .82, .62, .64, 147, 0),
    ("P01", "InFlight=64, Pending=True", "PromiseAsValueTask", 31.0, 10, .88, .88, .70, .73, 147, 0),
    ("P01", "InFlight=1, Pending=True", "AsyncPromise", 28.2, 10, .76, .76, .73, .73, 0, 0),
    ("P01", "InFlight=1, Pending=True", "PromiseFlowingContext", 12.6, 9, .87, .88, .77, .87, 0, 0),
    ("P01", "InFlight=1, Pending=True", "PromiseAsValueTask", 6.7, 8, 1.00, 1.00, .90, 1.00, 0, 0),
    ("P01", "InFlight=1, Pending=True", "DefaultValueTask", -20, 0, 1.02, 1.2, 1.18, 1.29, 0, 152),
    ("P01", "InFlight=1, Pending=True", "PlainTask", -23, 0, 1.02, 1.2, 1.18, 1.29, 0, 152),
    ("P02", "one case", "ProtoTokenOnly", None, 0, 2.65, 2.69, 3.07, 3.27, 0, 0),
    ("P02", "one case", "CancelationSourceToBcl", None, 0, 4.8, 6.4, 6.9, 11.4, 0, 86),
    ("P03", "both lock cases", "PromiseLayers", 36.3, 10, None, None, None, None, 280, 0),
    ("P03", "both lock cases", "PromiseFlowingContext", 22.9, 10, .89, .90, .76, .83, 280, 0),
    ("P03", "both lock cases", "PromiseInnerLayer", 16.0, 10, None, None, None, None, 280, 210),
    ("P04", "InFlight=1", "PromiseFlowingContext", -7.3, 4, .96, 1.04, 1.01, 1.20, 0, 0),
    ("P04", "InFlight=1", "PromiseAsValueTask", -5.8, 3, 1.00, 1.04, 1.02, 1.17, 0, 0),
    ("P04", "InFlight=1", "AsyncPromise", 2.8, 5, .90, .95, .88, 1.00, 0, 0),
    ("P04", "InFlight=16", "AsyncPromise", 28.8, 8, .77, .82, .66, .73, 133, 0),
    ("P04", "InFlight=16", "PromiseFlowingContext", 11.3, 7, .86, .94, .73, .93, 133, 0),
    ("P05", "Deliveries=16", "PromiseAsValueTask", 21.4, 10, .90, .97, .80, .86, 410, 144),
    ("P05", "Deliveries=16", "PromiseFlowingContext", 15.9, 10, 1.013, 1.013, .87, .92, 410, 144),
    ("P05", "Deliveries=1", "PromiseFlowingContext", -5.8, 3, 1.06, 1.06, 1.00, 1.04, 144, 144),
    ("P06", "Waiters=0", "ProtoPromiseAsyncLock", 52.7, 10, .36, .36, .46, .48, 1, 1),
    ("P06", "Waiters=15", "ProtoPromiseAsyncLock", 51.5, 10, .60, .60, .63, .67, 1, 1),
    ("P06", "Waiters=15", "Semaphore", 33.3, 10, .49, .49, .58, .58, 1, 1321),
]
def epyc_verdict(r, ahead, rounds=10):
    """The 20.2% threshold plus the round rule of micro.py: ahead (behind) in nine of ten rounds."""
    if r < 1 - 0.202:
        return "faster" if ahead >= rounds - 1 else f"no difference (ahead in {ahead} of {rounds} rounds)"
    if r > 1 + 0.202:
        return "slower" if rounds - ahead >= rounds - 1 else f"no difference (behind in {rounds - ahead} of {rounds} rounds)"
    return "within noise (20.2%)"
p02_ratio = {"ProtoTokenOnly": 3.1, "CancelationSourceToBcl": 8.9}
for item, case, arm, gain, ahead, il, ih, tl, th, cb, ab in ep:
    r = p02_ratio[arm] if gain is None else round(1 - gain / 100, 3)
    v = epyc_verdict(r, ahead)
    add(E, item, case, arm, r, ahead=ahead, rounds=10, verdict=v, ctrl_b=cb, arm_b=ab, instr_lo=il, instr_hi=ih, ctime_lo=tl, ctime_hi=th)

# 6. Workstation, ten rounds (2026-11-27), threshold 5%; every arm including the A/A arm.
for r in csv.DictReader(open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "unmeasured-items-2026-11-27", "micro-items.csv"))):
    if not r["item"].startswith("P0"):
        continue
    v = {"faster shown": "faster", "slower shown": "slower"}.get(r["label"], "no difference shown")
    if r["item"] == "P01" and v != "no difference shown":
        v += " (P01 unresolvable on this host)"
    add("ws10", r["item"], r["case"], r["arm"], float(r["ratio_median"]), float(r["ratio_min"]), float(r["ratio_max"]),
        int(r["rounds_ahead"]), int(r["rounds"]), v, float(r["control_median_ns"]), float(r["arm_median_ns"]),
        int(float(r["control_bytes"])), int(float(r["arm_bytes"])))

ids=[r["id"] for r in rows]; assert len(ids)==len(set(ids)), "duplicate ids"
runs=[
 dict(run="smoke",order=1,label="Smoke (in-process)",date="2026-11-22",host="Ryzen 9 9900X workstation",os="Windows 11",rounds=1,threshold_pct="",timing="unusable",note="ShortRun, 3 iterations, in-process: the flowing switch leaked into later cases"),
 dict(run="oop1",order=2,label="Out-of-process, 1 round",date="2026-11-22",host="Ryzen 9 9900X workstation",os="Windows 11",rounds=1,threshold_pct="",timing="unusable",note="one launch per case; launch modes dominate"),
 dict(run="vm3",order=3,label="Cloud VM, 3 rounds",date="2026-11-22",host="Intel Xeon 2.10 GHz, 4 vCPU",os="Linux 6.18",rounds=3,threshold_pct=61.6,timing="cannot decide time",note="A/A ratios 0.63 to 1.45; below the 5 rounds a verdict needs"),
 dict(run="ws5",order=4,label="Workstation, 5 rounds",date="2026-11-22",host="Ryzen 9 9900X, pinned to 2 logical CPUs",os="Windows 11",rounds=5,threshold_pct=13.1,timing="lead",note="boost on, desktop busy; selected rows only"),
 dict(run="epyc10",order=5,label="Reserved cores, 10 rounds + counters",date="2026-11-22",host="AMD EPYC (KVM, PMU exposed), 2 reserved cores",os="Linux 6.8",rounds=10,threshold_pct=20.2,timing="lead",note="only run with hardware counters; P03 gains are the midpoint of two lock cases"),
 dict(run="ws10",order=6,label="Workstation, 10 rounds",date="2026-11-27",host="Ryzen 9 9900X workstation",os="Windows 11",rounds=10,threshold_pct=5,timing="lead; P01 unresolvable",note="every arm including the A/A arm; P01 A/A 0.57 to 1.44"),
]


def runs_path(out):
    """The metadata file sits beside the measurement file; refuses a measurement file that would be overwritten by it."""
    path = os.path.join(os.path.dirname(os.path.abspath(out)), "protopromise-runs.csv")
    if os.path.normcase(path) == os.path.normcase(os.path.abspath(out)):
        sys.exit(f"build.py: {out} is the run metadata file's name; give the measurements another file name.")
    return path


def main(out):
    meta = runs_path(out)
    with open(out, "w", newline="") as f:
        w = csv.DictWriter(f, fieldnames=list(rows[0]))
        w.writeheader()
        w.writerows(rows)
    print(len(rows), "rows")
    with open(meta, "w", newline="") as f:
        w = csv.DictWriter(f, fieldnames=list(runs[0])); w.writeheader(); w.writerows(runs)


if __name__ == "__main__":
    main(sys.argv[1])
