#!/usr/bin/env python3
"""Arm-integrity verifier for a .NET 11 runtime-async session (review backlog B20). Read only.

  python3 -B verify_arms.py <session-dir> [--skip-lane-c] [--tree PATH]

Checks, each printed with its count; the exit code is 1 on any mismatch:
  1. every arms/<arm>/arm-check-{A,B,C}.json against the arm table (matrix.ARMS, through matrix.verify_arm)
  2. every lane A/B line of runs.jsonl: the run's own arm record (laneA/.../arm.json, or report.arm for lane B) equals
     the build-time arm check (up to list order) and passes verify_arm; the runtime string (environment.json or
     report.runtime) equals the build's framework; lane B's report.sourceCommit carries "arm=<arm>"; the file or
     directory name carries the run's sequence number (its line in runs.jsonl), phase, slot, arm and attempt
  3. matrix.log: the seeded round orders re-derived from session.json's seed (random.Random(f"{seed}|{lane}|{t}|{rate}")
     and f"{seed}|C"), the runs of each round in that order in runs.jsonl, and one log line per runs.jsonl line
  4. builds: one "build <arm> <project>" line per arm and lane, and no "present, kept" (a reused DLL)
  5. the pooled-method lists against the working tree: [AsyncMethodBuilder] methods in the library source per
     assembly, against the methods the arm checks saw; differences explained by a later commit are listed in
     KNOWN_TREE_CHANGES and do not fail, assemblies no lane loads are reported as not covered
"""
import argparse, json, random, re, sys
from collections import Counter
from pathlib import Path

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import matrix  # noqa: E402
from analyze import local_path  # noqa: E402

LANES = {"A": "benchmarks/Outbox.Comparisons", "B": "benchmarks/Outbox.EndToEnd", "C": "Princz.Outbox.Benchmark"}
# (assembly, method): why the working tree differs from the session's arm checks.
KNOWN_TREE_CHANGES = {
    ("Princz.Outbox", "WaitAsync"): "155fb1f removed the pooled builder from OutboxNotifier.WaitAsync after the session",
}


def canon(arm_record):
    """An arm record with its lists sorted, so the process's assembly load order does not matter."""
    out = {}
    for k, v in arm_record.items():
        out[k] = sorted(v, key=lambda x: json.dumps(x, sort_keys=True)) if isinstance(v, list) else v
    return out


def legacy(data):
    """Arm checks without the B5 census (the 2026-12-09 snapshot): verify with require_census=False, and host_off=False
    because those sessions still built the benchmark hosts with the arm's lowering (review N9, fixed by B19)."""
    assemblies = (data or {}).get("assemblies", [])
    old = not any(a.get("mvid") for a in assemblies)
    return {"require_census": not old, "host_off": not old}


def check_arm_files(out):
    problems, checked, frameworks = [], 0, {}
    for arm in matrix.ARMS:
        for lane in "ABC":
            p = Path(out) / "arms" / arm / f"arm-check-{lane}.json"
            if not p.exists():
                problems.append(f"{p.relative_to(out)} missing"); continue
            data = json.loads(p.read_text())
            try:
                if lane == "C": matrix.verify_arm(arm, data["arm"], data["cases"], **legacy(data["arm"]))
                else: matrix.verify_arm(arm, data, **legacy(data))
            except matrix.ArmMismatch as e:
                problems.append(f"arm check {arm} lane {lane}: {e}")
            frameworks[(arm, lane)] = (data["arm"] if lane == "C" else data).get("framework")
            checked += 1
    return problems, checked, frameworks


def check_runs(out, frameworks, skip_c=False):
    problems, checked = [], 0
    builds = {(arm, lane): json.loads((Path(out) / "arms" / arm / f"arm-check-{lane}.json").read_text())
              for arm in matrix.ARMS for lane in "AB" if (Path(out) / "arms" / arm / f"arm-check-{lane}.json").exists()}
    for seq, line in enumerate(open(Path(out) / "runs.jsonl"), 1):
        e = json.loads(line)
        arm, lane, key = e["arm"], e["lane"], e["key"]
        name = Path(e["path"]).name
        if lane == "C":
            if not skip_c and not local_path(out, e["path"]).exists(): problems.append(f"{key}: lane C results missing")
            continue
        want = f"{seq:04d}-{e['phase']}{e['slot']}-{arm}-a{e['attempt']}"
        if not name.startswith(want): problems.append(f"line {seq} {key}: path {name} is not {want}*")
        if key != matrix.key_of(lane, e["transport"], e["rate"], e["phase"], e["slot"], arm):
            problems.append(f"line {seq}: key {key} does not match its fields")
        p = local_path(out, e["path"])
        if lane == "A":
            if not (p / "arm.json").exists():
                problems.append(f"{key}: arm.json missing"); continue
            record = json.loads((p / "arm.json").read_text())
            runtime = json.loads((p / "environment.json").read_text()).get("runtime")
            commit = None
        else:
            if not p.exists():
                problems.append(f"{key}: report missing"); continue
            rep = json.loads(p.read_text())["report"]
            record, runtime, commit = rep.get("arm") or {}, rep.get("runtime"), rep.get("sourceCommit") or ""
        build = builds.get((arm, lane))
        if build is None: problems.append(f"{key}: no build-time arm check")
        elif canon(record) != canon(build): problems.append(f"line {seq} {key}: run arm record differs from arms/{arm}/arm-check-{lane}.json")
        try:
            matrix.verify_arm(arm, record, **legacy(record))
        except matrix.ArmMismatch as ex:
            problems.append(f"line {seq} {key}: {ex}")
        if runtime != frameworks.get((arm, lane)): problems.append(f"line {seq} {key}: runtime {runtime} is not the build's {frameworks.get((arm, lane))}")
        if lane == "B" and not commit.endswith(f"arm={arm}"): problems.append(f"line {seq} {key}: sourceCommit '{commit}' lacks arm={arm}")
        checked += 1
    return problems, checked


def check_orders(out):
    """Re-derives every round order from the seed and compares it with matrix.log and with the runs.jsonl sequence.
    Returns (problems, orders checked)."""
    seed = json.loads((Path(out) / "session.json").read_text())["seed"]
    runs = [json.loads(line) for line in open(Path(out) / "runs.jsonl")]
    problems, checked = [], 0
    lane = t = rate = None
    rngs = {}
    for line in open(Path(out) / "matrix.log"):
        m = re.search(r"== lane ([AB]) (\S+)(?: at (\d+) messages/s)?$", line.rstrip())
        if m:
            lane, t = m.group(1), m.group(2)
            rate = int(m.group(3)) if m.group(3) else matrix.TRANSPORTS[t][2]
            rngs[(lane, t, rate)] = random.Random(f"{seed}|{lane}|{t}|{rate}")
            continue
        m = re.search(r"round (\d+) order (\[.*?\]) \(seed (\d+)\)", line)
        if m:
            r, logged = int(m.group(1)), eval(m.group(2), {"__builtins__": {}})
            if int(m.group(3)) != seed: problems.append(f"lane {lane} {t} round {r}: logged seed {m.group(3)} is not {seed}")
            order = list(matrix.ARMS); rngs[(lane, t, rate)].shuffle(order)
            if order != logged: problems.append(f"lane {lane} {t} @{rate} round {r}: log {logged}, seed gives {order}")
            ran = [e["arm"] for e in runs if e["lane"] == lane and e["transport"] == t and e["rate"] == rate
                   and e["phase"] == "round" and e["slot"] == r]
            ran = list(dict.fromkeys(ran))  # retries repeat an arm in place
            if ran != order[:len(ran)]: problems.append(f"lane {lane} {t} @{rate} round {r}: runs.jsonl order {ran}, seed gives {order}")
            checked += 1
            continue
        m = re.search(r"== lane C order (\[.*?\]) \(seed (\d+)\)", line)
        if m:
            order = list(matrix.ARMS); random.Random(f"{seed}|C").shuffle(order)
            logged = eval(m.group(1), {"__builtins__": {}})
            if order != logged: problems.append(f"lane C: log {logged}, seed gives {order}")
            ran = [e["arm"] for e in runs if e["lane"] == "C"]
            if ran != order[:len(ran)]: problems.append(f"lane C: runs.jsonl order {ran}, seed gives {order}")
            checked += 1
    return problems, checked


def check_log_lines(out):
    """One 'attempt' log line per lane A/B runs.jsonl line, in the same order, with the same status."""
    runs = [json.loads(line) for line in open(Path(out) / "runs.jsonl") if json.loads(line)["lane"] in "AB"]
    logged = []
    for line in open(Path(out) / "matrix.log"):
        m = re.search(r"  ([AB]) (\S+) @(\d+) (\D+)(\d+) (\S+) attempt (\d+): exit (-?\d+), (\w+),", line)
        if m: logged.append(m.groups())
    want = [(e["lane"], e["transport"], str(e["rate"]), e["phase"], str(e["slot"]), e["arm"], str(e["attempt"]), str(e["exit"]), e["status"]) for e in runs]
    problems = [] if logged == want else [f"matrix.log has {len(logged)} run lines that differ from runs.jsonl's {len(want)}"
                                         + next((f" (first at {i}: {a} vs {b})" for i, (a, b) in enumerate(zip(logged, want)) if a != b), "")]
    return problems, len(logged)


def check_builds(out):
    built, kept = Counter(), Counter()
    for line in open(Path(out) / "matrix.log"):
        m = re.search(r" build (\S+) (\S+?)(: present, kept)?$", line.rstrip())
        if m and m.group(1) in matrix.ARMS:
            (kept if m.group(3) else built)[(m.group(1), m.group(2))] += 1
    want = {(arm, LANES[l]) for arm in matrix.ARMS for l in "ABC"}
    problems = []
    if set(built) | set(kept) != want: problems.append(f"build lines cover {sorted(set(built) | set(kept))}, expected {len(want)} arm x project pairs")
    if any(v > 1 for v in built.values()): problems.append("an arm and project was built more than once")
    if kept: problems.append(f"{sum(kept.values())} build(s) reused a DLL ('present, kept'): {sorted(kept)}")
    return problems, sum(built.values()), sum(kept.values())


def tree_methods(tree):
    """Counter of (assembly, method) for every method with an [AsyncMethodBuilder] attribute in the library source;
    a method under #if/#else with two builder attributes counts once."""
    found = Counter()
    for project in sorted(Path(tree).glob("Princz.Outbox*")):
        if not project.is_dir() or project.name in ("Princz.Outbox.Test", "Princz.Outbox.Benchmark"): continue
        for f in project.rglob("*.cs"):
            if "obj" in f.parts or "bin" in f.parts: continue
            pending = False
            for line in f.read_text(errors="replace").splitlines():
                s = line.strip()
                if "[AsyncMethodBuilder(" in s and not s.startswith("//"):
                    pending = True; continue
                if not pending or not s or s.startswith(("#", "[", "//")): continue
                m = re.search(r"(\w+)\s*(?:<[^>()]*>)?\s*\(", s)
                if m: found[(project.name, m.group(1))] += 1
                pending = False
    return found


def check_tree(out, tree):
    seen = Counter()  # (assembly, type, method) -> overloads, the most any one arm check saw
    loaded = set()
    for arm in matrix.ARMS:
        for lane in "AB":
            p = Path(out) / "arms" / arm / f"arm-check-{lane}.json"
            if not p.exists(): continue
            d = json.loads(p.read_text())
            loaded |= {a["name"] for a in d["assemblies"]}
            here = Counter((m["assembly"], m["type"], m["method"]) for m in d["pooled"] + d["publishers"]
                           if m["assembly"].startswith("Princz.Outbox"))
            seen |= here
    snap = Counter()
    for (a, _, m), n in seen.items(): snap[(a, m)] += n
    tree_c = tree_methods(tree)
    problems, notes = [], []
    for key in sorted(set(snap) | set(tree_c)):
        s, w = snap.get(key, 0), tree_c.get(key, 0)
        if s == w: continue
        if key in KNOWN_TREE_CHANGES and s - w == 1:
            notes.append(f"{key[0]}.{key[1]}: session {s}, tree {w} ({KNOWN_TREE_CHANGES[key]})")
        elif s == 0 and key[0] not in loaded:
            notes.append(f"{key[0]}.{key[1]}: not covered (no lane loads {key[0]})")
        else:
            problems.append(f"{key[0]}.{key[1]}: session arm checks saw {s}, working tree has {w}")
    return problems, notes, sum(snap.values()), sum(tree_c.values())


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("session")
    ap.add_argument("--skip-lane-c", action="store_true", help="do not require lane C result directories")
    ap.add_argument("--tree", default=str(HERE.parents[1]), help="working tree for check 5 (default: this repository)")
    a = ap.parse_args(argv)
    out = Path(a.session).expanduser()
    failed = []

    def report(title, problems, summary):
        print(f"- {title}: {summary}" + ("" if not problems else f"; {len(problems)} MISMATCH(ES)"))
        for p in problems[:20]: print(f"    {p}")
        failed.extend(problems)

    p, n, frameworks = check_arm_files(out)
    report("arm-check files", p, f"{n - len([x for x in p if x.startswith('arm check')])}/{n} match the arm table")
    p, n = check_runs(out, frameworks, a.skip_lane_c)
    total = sum(1 for line in open(out / "runs.jsonl") if json.loads(line)["lane"] in "AB")
    report("runs (lanes A and B)", p, f"{total - len({x.split(':')[0] for x in p})}/{total} carry the arm, runtime, commit tag and sequence number of their build")
    p, n = check_orders(out)
    report("seeded orders", p, f"{n} orders re-derived from the seed")
    p, n = check_log_lines(out)
    report("matrix.log run lines", p, f"{n} lines")
    p, built, kept = check_builds(out)
    report("builds", p, f"{built} builds, {kept} 'present, kept'")
    p, notes, s, w = check_tree(out, a.tree)
    report("working tree", p, f"session arm checks saw {s} library pooled/publisher methods, the tree has {w}")
    for x in notes: print(f"    note: {x}")
    print("OK" if not failed else f"FAILED: {len(failed)} mismatch(es)")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
