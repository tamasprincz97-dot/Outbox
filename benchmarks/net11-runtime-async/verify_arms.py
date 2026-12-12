#!/usr/bin/env python3
"""Arm-integrity verifier for a .NET 11 runtime-async session (review backlog B20). Read only.

  python3 -B verify_arms.py <session-dir> [--skip-lane-c] [--tree PATH]

The session's shape comes from its session.json: the arm labels (options.arms: the seven build arms, the in-round
reference copy n10-shared#2, an --arms subset, the roll-forward arms n10-shared@11 / n10-bcl@11), a null session
(options.nullSession: every label runs the reference build), a soak session (options.soak) and the stored round orders
(schedules, B13). A session.json without options and schedules is a legacy session (the 2026-12-09 snapshot: the seven
arms, A/A phases, one seeded shuffle per round) and is checked as before. Lanes built: A and B always, C when any sitting
of matrix.log ran lane C (or a lane C arm check exists).

Checks, each printed with its count; the exit code is 1 on any mismatch:
  1. every arms/<label>/arm-check-{A,B[,C]}.json of a label that has its own arm check (each build arm, and the derived
     arms that change the runtime: n10-shared@11 and n10-bcl@11; a null session only the reference) against the arm
     table (matrix.ARMS / matrix.DERIVED, through matrix.verify_arm), the pooled count against the reference's per lane,
     and for a roll-forward arm the assembly MVIDs against its build arm's (the same DLLs on another runtime)
  2. every lane A/B line of runs.jsonl: the run's own arm record (laneA/.../arm.json, or report.arm for lane B) equals
     the build-time arm check of its label (n10-shared#2 uses n10-shared's, a roll-forward arm its own, every label of
     a null session the reference's; up to list order) and passes verify_arm; the runtime string (environment.json or
     report.runtime) equals that check's framework; the record's "build" field names the build arm; lane B's
     report.sourceCommit carries "arm=<label>"; the file or directory name carries the run's sequence number (its line in
     runs.jsonl), phase, slot, arm and attempt
  3. matrix.log and the round orders. Legacy: the seeded orders re-derived from session.json's seed
     (random.Random(f"{seed}|{lane}|{t}|{rate}") and f"{seed}|C"). Otherwise: every stored schedule re-derived from the
     seed and the session's arms (matrix.best_schedule, the B13 Latin squares), every logged round order equal to its
     stored row, every round of runs.jsonl logged and run in that order (retries repeat an arm in place or at the end
     of the round), the lane C order, warm-ups and soak runs on the reference arm only
  4. one log line per runs.jsonl lane A/B line ("attempt" lines, in the same order and with the same status)
  5. builds: one "build <arm> <project>" line per build arm and lane, and no "present, kept" (a reused DLL) unless the
     same log built that DLL earlier (a resumed session)
  6. the pooled-method lists against the working tree: [AsyncMethodBuilder] methods in the library source per
     assembly, against the methods the arm checks saw; differences explained by a later commit are listed in
     KNOWN_TREE_CHANGES and do not fail, assemblies no lane loads are reported as not covered
  7. realized runtime and TFM per run, lanes A, B and C (review H7), against the arm table (matrix.spec), not against
     the build's arm check: the runtime the process reported (environment.json, report.runtime, BenchmarkDotNet's
     HostEnvironmentInfo.RuntimeVersion; runs.jsonl's own "runtime" must agree) has the arm's major version, and the
     host and library assemblies' TargetFrameworkAttribute, where the arm record has it, is the arm's TFM
  8. provenance (review finding 5, H7), for sessions whose session.json stores it: every arms/<arm>/provenance-<lane>.json
     carries the stored id, the binaries still in the session hash to its outputs, and every run line carries the id
     of its build arm and lane (or one a --force-resume replaced); older sessions report it as not recorded
"""
import argparse, ast, json, random, re, sys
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
RUN_LINE = re.compile(r"  ([AB]) (\S+) @(\d+) (\D+)(\d+) (\S+) attempt (\d+): exit (-?\d+), (\w+)(?:,| \[)")
LANE_HEADER = re.compile(r"== lane ([AB]) (\S+)(?: at (\d+) messages/s)?$")
SOAK_HEADER = re.compile(r"== soak lane B (\S+) at (\d+) messages/s, (\d+) runs of (\S+)$")
ROUND_LINE = re.compile(r"round (\d+) order (\[.*?\]) \(seed (\d+)\)")
LANE_C_LINE = re.compile(r"== lane C order (\[.*?\]) \(seed (\d+)\)")
SESSION_LINE = re.compile(r" session .*?, seed \d+, lanes (\[.*?\]), ")


class Session:
    """What session.json and matrix.log say the session ran."""

    def __init__(self, out):
        self.out = Path(out)
        meta = json.loads((self.out / "session.json").read_text())
        self.seed = meta["seed"]
        self.legacy = "options" not in meta and "schedules" not in meta
        opts = meta.get("options") or {}
        self.arms = list(opts.get("arms") or (matrix.ARMS if self.legacy else matrix.DEFAULT_ARMS))
        self.null = bool(opts.get("nullSession"))
        self.soak = int(opts.get("soak") or 0)
        self.schedules = meta.get("schedules") or {}
        self.unknown = [a for a in self.arms if a not in matrix.ARMS and a not in matrix.DERIVED]
        self.arms = [a for a in self.arms if a not in self.unknown]
        log = self.out / "matrix.log"
        self.log = log.read_text().splitlines() if log.exists() else []
        lanes = set()
        for line in self.log:
            m = SESSION_LINE.search(line)
            if m: lanes |= set(literal(m.group(1)) or [])
        c_check = any((self.out / "arms" / label / "arm-check-C.json").exists() for label in self.checked_labels())
        self.build_lanes = "ABC" if ("C" in lanes or c_check) else "AB"

    def build_arms(self):
        """The arms built from source."""
        if self.null: return [matrix.REFERENCE]
        return list(dict.fromkeys(matrix.spec(a, null=False)["build"] for a in self.arms))

    def checked_labels(self):
        """The labels with their own arm-check files: the builds and the derived arms that change the runtime."""
        if self.null: return [matrix.REFERENCE]
        return self.build_arms() + [a for a in self.arms if a in matrix.DERIVED and matrix.spec(a, null=False)["env"]]

    def check_label(self, arm):
        """The label whose arm-table row a run of `arm` must match (a null session runs the reference everywhere)."""
        return matrix.REFERENCE if self.null else arm

    def build_label(self, arm):
        """The label whose build-time arm check a run of `arm` must equal."""
        if self.null: return matrix.REFERENCE
        s = matrix.spec(arm, null=False)
        return arm if arm in matrix.DERIVED and s["env"] else s["build"]

    def describe(self):
        return (f"arms {self.arms}, null session {'yes' if self.null else 'no'}, soak {self.soak or 'no'}, "
                f"lanes built {','.join(self.build_lanes)}, {len(self.schedules)} stored schedule(s)")


def literal(text):
    try:
        return ast.literal_eval(text)
    except (ValueError, SyntaxError):
        return None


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


def session_of(out):
    return out if isinstance(out, Session) else Session(out)


def runs_of(s):
    return [json.loads(line) for line in (s.out / "runs.jsonl").read_text().splitlines() if line.strip()]


def check_arm_files(out):
    s = session_of(out)
    problems, checked, frameworks, reports = [], 0, {}, {}
    if s.unknown: problems.append(f"session.json names unknown arms {s.unknown}")
    for label in s.checked_labels():
        for lane in s.build_lanes:
            p = s.out / "arms" / label / f"arm-check-{lane}.json"
            if not p.exists():
                problems.append(f"{p.relative_to(s.out)} missing"); continue
            data = json.loads(p.read_text())
            report = data["arm"] if lane == "C" else data
            try:
                if lane == "C": matrix.verify_arm(s.check_label(label), data["arm"], data["cases"], **legacy(data["arm"]))
                else: matrix.verify_arm(s.check_label(label), data, **legacy(data))
            except matrix.ArmMismatch as e:
                problems.append(f"arm check {label} lane {lane}: {e}")
            frameworks[(label, lane)] = report.get("framework")
            reports[(label, lane)] = report
            checked += 1
    for (label, lane), report in reports.items():
        ref = reports.get((matrix.REFERENCE, lane))
        if ref is not None and ref is not report and matrix.pooled_total(report) != matrix.pooled_total(ref):
            problems.append(f"arm check {label} lane {lane}: {matrix.pooled_total(report)} pooled methods, "
                            f"the reference build has {matrix.pooled_total(ref)}")
        base = matrix.spec(label, null=False)["build"]
        if label != base and (base, lane) in reports:  # a roll-forward arm: the build arm's DLLs on another runtime
            mine = {a.get("name"): a.get("mvid") for a in report.get("assemblies", [])}
            theirs = {a.get("name"): a.get("mvid") for a in reports[(base, lane)].get("assemblies", [])}
            if any(mine.values()) and mine != theirs:
                diff = sorted(n for n in set(mine) | set(theirs) if mine.get(n) != theirs.get(n))
                problems.append(f"arm check {label} lane {lane}: assemblies differ from the {base} build ({', '.join(map(str, diff[:5]))}); "
                                "a roll-forward arm must load the same DLLs")
    return problems, checked, frameworks


def check_runs(out, frameworks, skip_c=False):
    s = session_of(out)
    problems, checked = [], 0
    builds = {}
    for label in s.checked_labels():
        for lane in "AB":
            p = s.out / "arms" / label / f"arm-check-{lane}.json"
            if p.exists(): builds[(label, lane)] = json.loads(p.read_text())
    for seq, e in enumerate(runs_of(s), 1):
        arm, lane, key = e["arm"], e["lane"], e["key"]
        name = Path(e["path"]).name
        if arm not in s.arms or (lane == "C" and arm in matrix.REFERENCE_ARMS[1:]):
            problems.append(f"line {seq} {key}: arm {arm} is not a lane {lane} arm of this session"); continue
        if "build" in e and e["build"] != matrix.spec(arm, null=s.null)["build"]:
            problems.append(f"line {seq} {key}: build {e['build']}, the arm table says {matrix.spec(arm, null=s.null)['build']}")
        if lane == "C":
            if not skip_c and not local_path(s.out, e["path"]).exists(): problems.append(f"{key}: lane C results missing")
            continue
        want = f"{seq:04d}-{e['phase']}{e['slot']}-{arm}-a{e['attempt']}"
        if not name.startswith(want): problems.append(f"line {seq} {key}: path {name} is not {want}*")
        if key != matrix.key_of(lane, e["transport"], e["rate"], e["phase"], e["slot"], arm):
            problems.append(f"line {seq}: key {key} does not match its fields")
        p = local_path(s.out, e["path"])
        if lane == "A":
            if not (p / "arm.json").exists():
                problems.append(f"{key}: arm.json missing"); continue
            record = json.loads((p / "arm.json").read_text())
            env = p / "environment.json"
            runtime = json.loads(env.read_text()).get("runtime") if env.exists() else None
            commit = None
        else:
            if not p.exists():
                problems.append(f"{key}: report missing"); continue
            rep = json.loads(p.read_text())["report"]
            record, runtime, commit = rep.get("arm") or {}, rep.get("runtime"), rep.get("sourceCommit") or ""
        label = s.build_label(arm)
        build = builds.get((label, lane))
        if build is None: problems.append(f"{key}: no build-time arm check")
        elif canon(record) != canon(build): problems.append(f"line {seq} {key}: run arm record differs from arms/{label}/arm-check-{lane}.json")
        try:
            matrix.verify_arm(s.check_label(arm), record, **legacy(record))
        except matrix.ArmMismatch as ex:
            problems.append(f"line {seq} {key}: {ex}")
        if runtime != frameworks.get((label, lane)): problems.append(f"line {seq} {key}: runtime {runtime} is not the build's {frameworks.get((label, lane))}")
        if lane == "B" and not commit.endswith(f"arm={arm}"): problems.append(f"line {seq} {key}: sourceCommit '{commit}' lacks arm={arm}")
        checked += 1
    return problems, checked


def check_orders(out):
    """Legacy sessions: re-derives every round order from the seed and compares it with matrix.log and with the runs.jsonl
    sequence. Other sessions: check_schedules. Returns (problems, orders checked)."""
    s = session_of(out)
    if not s.legacy:
        problems, schedules, rounds = check_schedules(s)
        return problems, (schedules, rounds)
    seed = s.seed
    runs = runs_of(s)
    problems, checked = [], 0
    lane = t = rate = None
    rngs = {}
    for line in s.log:
        m = LANE_HEADER.search(line.rstrip())
        if m:
            lane, t = m.group(1), m.group(2)
            rate = int(m.group(3)) if m.group(3) else matrix.TRANSPORTS[t][2]
            rngs[(lane, t, rate)] = random.Random(f"{seed}|{lane}|{t}|{rate}")
            continue
        m = ROUND_LINE.search(line)
        if m:
            r, logged = int(m.group(1)), literal(m.group(2))
            if int(m.group(3)) != seed: problems.append(f"lane {lane} {t} round {r}: logged seed {m.group(3)} is not {seed}")
            order = list(matrix.ARMS); rngs[(lane, t, rate)].shuffle(order)
            if order != logged: problems.append(f"lane {lane} {t} @{rate} round {r}: log {logged}, seed gives {order}")
            ran = [e["arm"] for e in runs if e["lane"] == lane and e["transport"] == t and e["rate"] == rate
                   and e["phase"] == "round" and e["slot"] == r]
            ran = list(dict.fromkeys(ran))  # retries repeat an arm in place
            if ran != order[:len(ran)]: problems.append(f"lane {lane} {t} @{rate} round {r}: runs.jsonl order {ran}, seed gives {order}")
            checked += 1
            continue
        m = LANE_C_LINE.search(line)
        if m:
            order = list(matrix.ARMS); random.Random(f"{seed}|C").shuffle(order)
            logged = literal(m.group(1))
            if order != logged: problems.append(f"lane C: log {logged}, seed gives {order}")
            ran = [e["arm"] for e in runs if e["lane"] == "C"]
            if ran != order[:len(ran)]: problems.append(f"lane C: runs.jsonl order {ran}, seed gives {order}")
            checked += 1
    return problems, checked


def lane_c_order(s):
    """The lane C order matrix.lane_c draws: the session's arms without the reference copy, shuffled by f"{seed}|C"."""
    order = [a for a in s.arms if a not in matrix.REFERENCE_ARMS[1:]]
    random.Random(f"{s.seed}|C").shuffle(order)
    return order


def check_schedules(s):
    """B13 sessions: (problems, stored schedules re-derived, logged round orders checked)."""
    runs = runs_of(s)
    problems, derived, rounds = [], set(), 0
    logged_rounds = set()  # (key, round) seen in matrix.log
    for key, rows in sorted(s.schedules.items()):
        if key == "C":
            if rows != lane_c_order(s): problems.append(f"stored lane C order {rows}, the seed gives {lane_c_order(s)}")
            continue
        want = matrix.best_schedule(s.seed, key, list(s.arms))
        if rows != want:
            problems.append(f"stored schedule {key} is not the one the seed and the arms {s.arms} give")
        if len(rows) != matrix.ROUNDS or any(sorted(r) != sorted(s.arms) for r in rows):
            problems.append(f"stored schedule {key}: {len(rows)} rounds, not {matrix.ROUNDS} permutations of the session's arms")
        derived.add(key)
    lane = t = rate = None
    for line in s.log:
        m = LANE_HEADER.search(line.rstrip())
        if m:
            lane, t = m.group(1), m.group(2)
            rate = int(m.group(3)) if m.group(3) else matrix.TRANSPORTS.get(t, (None, None, None))[2]
            continue
        m = SOAK_HEADER.search(line.rstrip())
        if m:
            lane = t = rate = None
            if m.group(4) != matrix.REFERENCE: problems.append(f"soak {m.group(1)}: runs {m.group(4)}, not {matrix.REFERENCE}")
            if int(m.group(3)) != s.soak: problems.append(f"soak {m.group(1)}: {m.group(3)} runs logged, session.json says {s.soak}")
            continue
        m = ROUND_LINE.search(line)
        if m:
            r, logged = int(m.group(1)), literal(m.group(2))
            if int(m.group(3)) != s.seed: problems.append(f"lane {lane} {t} round {r}: logged seed {m.group(3)} is not {s.seed}")
            key = f"{lane}|{t}|{rate}"
            rows = s.schedules.get(key)
            if rows is None:
                problems.append(f"lane {lane} {t} @{rate} round {r}: no stored schedule {key} in session.json"); continue
            if not 1 <= r <= len(rows) or logged != rows[r - 1]:
                problems.append(f"lane {lane} {t} @{rate} round {r}: log {logged}, session.json {rows[r - 1] if 1 <= r <= len(rows) else None}")
                continue
            ran = [e["arm"] for e in runs if e["lane"] == lane and e["transport"] == t and e["rate"] == rate
                   and e["phase"] == "round" and e["slot"] == r]
            ran = list(dict.fromkeys(ran))  # a deferred retry repeats an arm at the end of its round
            if ran != rows[r - 1][:len(ran)]: problems.append(f"lane {lane} {t} @{rate} round {r}: runs.jsonl order {ran}, schedule {rows[r - 1]}")
            if (key, r) not in logged_rounds: rounds += 1
            logged_rounds.add((key, r))
            continue
        m = LANE_C_LINE.search(line)
        if m:
            logged, stored = literal(m.group(1)), s.schedules.get("C")
            if int(m.group(2)) != s.seed: problems.append(f"lane C: logged seed {m.group(2)} is not {s.seed}")
            if logged != stored: problems.append(f"lane C: log {logged}, session.json {stored}")
            ran = [e["arm"] for e in runs if e["lane"] == "C"]
            if stored is not None and ran != stored[:len(ran)]: problems.append(f"lane C: runs.jsonl order {ran}, schedule {stored}")
    # every run of runs.jsonl belongs to the schedule it claims
    unlogged = sorted({(e["lane"], e["transport"], e["rate"], e["slot"]) for e in runs
                       if e["lane"] in "AB" and e["phase"] == "round"
                       and (f"{e['lane']}|{e['transport']}|{e['rate']}", e["slot"]) not in logged_rounds}, key=str)
    for lane_, t_, rate_, r_ in unlogged[:10]:
        problems.append(f"lane {lane_} {t_} @{rate_} round {r_}: runs in runs.jsonl, but no logged order")
    for e in runs:
        if e["lane"] not in "AB": continue
        if e["phase"] == "warmup" and (e["arm"] != matrix.REFERENCE or e["slot"] != 0):
            problems.append(f"{e['key']}: a warm-up runs {matrix.REFERENCE} in slot 0")
        if e["phase"] == "soak" and (not s.soak or e["arm"] != matrix.REFERENCE or e["lane"] != "B" or not 1 <= e["slot"] <= s.soak):
            problems.append(f"{e['key']}: soak run outside the session's soak ({s.soak} runs of {matrix.REFERENCE}, lane B)")
        if e["phase"] not in ("warmup", "round", "soak"):
            problems.append(f"{e['key']}: phase {e['phase']} is not warmup, round or soak")
        if s.soak and e["phase"] != "soak":
            problems.append(f"{e['key']}: a soak session runs only soak cells")
    if any(e["lane"] == "C" for e in runs) and "C" not in s.schedules:
        problems.append("lane C runs, but no stored lane C order")
    soak_slots = {}
    for e in runs:
        if e.get("phase") == "soak": soak_slots.setdefault((e["transport"], e["rate"]), []).append(e["slot"])
    for (t_, rate_), slots in soak_slots.items():
        if slots != list(range(1, len(slots) + 1)): problems.append(f"soak {t_} @{rate_}: slots {slots} are not 1..{len(slots)} in order")
    return problems, len(derived), rounds


def check_log_lines(out):
    """One 'attempt' log line per lane A/B runs.jsonl line, in the same order, with the same status."""
    s = session_of(out)
    runs = [e for e in runs_of(s) if e["lane"] in "AB"]
    logged = []
    for line in s.log:
        m = RUN_LINE.search(line)
        if m: logged.append(m.groups())
    want = [(e["lane"], e["transport"], str(e["rate"]), e["phase"], str(e["slot"]), e["arm"], str(e["attempt"]), str(e["exit"]), e["status"]) for e in runs]
    problems = [] if logged == want else [f"matrix.log has {len(logged)} run lines that differ from runs.jsonl's {len(want)}"
                                         + next((f" (first at {i}: {a} vs {b})" for i, (a, b) in enumerate(zip(logged, want)) if a != b), "")]
    return problems, len(logged)


def check_builds(out):
    """(problems, builds, reused DLLs, DLLs kept on a resume)."""
    s = session_of(out)
    built, kept, resumed = Counter(), Counter(), Counter()
    for line in s.log:
        m = re.search(r" build (\S+) (\S+?)(: present, kept)?$", line.rstrip())
        if m and m.group(1) in matrix.ARMS:
            pair = (m.group(1), m.group(2))
            if not m.group(3): built[pair] += 1
            elif built[pair]: resumed[pair] += 1  # built earlier in this session, kept when it resumed
            else: kept[pair] += 1
    want = {(arm, LANES[l]) for arm in s.build_arms() for l in s.build_lanes}
    problems = []
    if set(built) | set(kept) != want: problems.append(f"build lines cover {sorted(set(built) | set(kept))}, expected {len(want)} arm x project pairs")
    if any(v > 1 for v in built.values()): problems.append("an arm and project was built more than once")
    if kept: problems.append(f"{sum(kept.values())} build(s) reused a DLL ('present, kept'): {sorted(kept)}")
    return problems, sum(built.values()), sum(kept.values()), sum(resumed.values())


def major_of(version): return version.split(".")[0] if version else None


def run_record(s, e):
    """The arm record a run reported (lane A arm.json, lane B report.arm, lane C its label's arm-check-C.json)."""
    p = local_path(s.out, e["path"])
    try:
        if e["lane"] == "A": return json.loads((p / "arm.json").read_text())
        if e["lane"] == "B": return json.loads(p.read_text())["report"].get("arm") or {}
        return json.loads((s.out / "arms" / s.build_label(e["arm"]) / "arm-check-C.json").read_text())["arm"]
    except (OSError, ValueError, KeyError):
        return {}


def check_runtime_and_tfm(out, skip_c=False):
    """(problems, counts): realized runtime and TFM of every run against the arm table, independently of the build's
    arm check and of the runtime description alone (review H7)."""
    s = session_of(out)
    problems = []
    n = {"runs": 0, "runtime": 0, "noRuntime": 0, "tfm": 0, "noTfm": 0}
    for seq, e in enumerate(runs_of(s), 1):
        arm, lane, key = e["arm"], e["lane"], e["key"]
        if arm not in s.arms or (lane == "C" and skip_c): continue
        n["runs"] += 1
        sp = matrix.spec(arm, null=s.null)
        desc, version = matrix.realized_runtime(lane, local_path(s.out, e["path"]))
        if desc is not None and e.get("runtime") is not None and e["runtime"] != desc:
            problems.append(f"line {seq} {key}: runs.jsonl says runtime {e['runtime']}, the run's own output says {desc}")
        if desc is None: desc = e.get("runtime"); version = e.get("runtimeVersion") or matrix.runtime_version(desc)
        if desc is None:
            n["noRuntime"] += 1
        else:
            want = sp["framework"].split()[-1].rstrip(".")  # ".NET 11." -> "11"
            got = major_of(version)
            if got != want: problems.append(f"line {seq} {key}: realized runtime {desc} (major {got}), the arm table says .NET {want}")
            else: n["runtime"] += 1
        names = (matrix.DLLS.get(lane), "Princz.Outbox")
        tfms = [(a.get("name"), a.get("targetFramework") or a.get("tfm")) for a in run_record(s, e).get("assemblies", []) if a.get("name") in names]
        tfms = [(name, tf) for name, tf in tfms if tf]
        if not tfms: n["noTfm"] += 1; continue
        n["tfm"] += 1
        for name, tf in tfms:
            if not matrix.tfm_matches(sp["tfm"], tf): problems.append(f"line {seq} {key}: {name} targets {tf}, the arm table says {sp['tfm']}")
    return problems, n


def check_provenance(out):
    """(problems, summary text)."""
    s = session_of(out)
    meta = json.loads((s.out / "session.json").read_text())
    stored, runs = meta.get("provenance"), runs_of(s)
    if stored is None:
        tagged = [e["key"] for e in runs if e.get("provenance")]
        return ([f"{len(tagged)} run(s) carry a provenance id, but session.json stores none"] if tagged else []), \
            "not recorded (the session predates provenance)"
    problems, files, rehashed = [], 0, 0
    accepted = {}  # key -> ids a run may carry: the stored one and those a --force-resume replaced
    for key, rec in stored.items():
        accepted.setdefault(key, set()).add(rec.get("id"))
    for forced in meta.get("provenanceForced") or []:
        for key, rec in (forced.get("previous") or {}).items(): accepted.setdefault(key, set()).add(rec.get("id"))
    for key, rec in sorted(stored.items()):
        arm, _, lane = key.partition("|")
        f = s.out / "arms" / arm / f"provenance-{lane}.json"
        if not f.exists():
            problems.append(f"arms/{arm}/provenance-{lane}.json missing"); continue
        d = json.loads(f.read_text()); files += 1
        if d.get("id") != rec.get("id"): problems.append(f"arms/{arm}/provenance-{lane}.json has id {d.get('id')}, session.json {rec.get('id')}")
        bindir = s.out / "arms" / arm / "bin" / matrix.DLLS[lane] / "release"
        if bindir.exists():
            rehashed += 1
            if matrix.hash_outputs(bindir, matrix.DLLS[lane])[1] != d.get("outputDigest"):
                problems.append(f"arms/{arm} lane {lane}: the binaries no longer hash to their provenance record (changed after the build)")
    tagged = 0
    for seq, e in enumerate(runs, 1):
        if e["arm"] not in s.arms: continue
        key = f"{matrix.spec(e['arm'], null=s.null)['build']}|{e['lane']}"
        if e.get("provenance") not in accepted.get(key, set()):
            problems.append(f"line {seq} {e['key']}: provenance {e.get('provenance')}, the session's {key} is {sorted(map(str, accepted.get(key, {None})))}")
        else: tagged += 1
    forced = len(meta.get("provenanceForced") or [])
    return problems, (f"{files} provenance file(s) match session.json, {rehashed} rehashed against the binaries, "
                      f"{tagged}/{len(runs)} runs carry their build's id" + (f"; {forced} forced resume(s) recorded" if forced else ""))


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
    s = session_of(out)
    seen = Counter()  # (assembly, type, method) -> overloads, the most any one arm check saw
    loaded = set()
    for arm in s.checked_labels():
        for lane in "AB":
            p = s.out / "arms" / arm / f"arm-check-{lane}.json"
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
        n_s, n_w = snap.get(key, 0), tree_c.get(key, 0)
        if n_s == n_w: continue
        if key in KNOWN_TREE_CHANGES and n_s - n_w == 1:
            notes.append(f"{key[0]}.{key[1]}: session {n_s}, tree {n_w} ({KNOWN_TREE_CHANGES[key]})")
        elif n_s == 0 and key[0] not in loaded:
            notes.append(f"{key[0]}.{key[1]}: not covered (no lane loads {key[0]})")
        else:
            problems.append(f"{key[0]}.{key[1]}: session arm checks saw {n_s}, working tree has {n_w}")
    return problems, notes, sum(snap.values()), sum(tree_c.values())


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("session")
    ap.add_argument("--skip-lane-c", action="store_true", help="do not require lane C result directories")
    ap.add_argument("--tree", default=str(HERE.parents[1]), help="working tree for the last check (default: this repository)")
    a = ap.parse_args(argv)
    s = Session(Path(a.session).expanduser())
    failed = []

    def report(title, problems, summary):
        print(f"- {title}: {summary}" + ("" if not problems else f"; {len(problems)} MISMATCH(ES)"))
        for p in problems[:20]: print(f"    {p}")
        failed.extend(problems)

    if not s.legacy: print(f"- session: {s.describe()}")
    p, n, frameworks = check_arm_files(s)
    report("arm-check files", p, f"{n - len({x.split(':')[0] for x in p if x.startswith('arm check')})}/{n} match the arm table")
    p, n = check_runs(s, frameworks, a.skip_lane_c)
    total = sum(1 for e in runs_of(s) if e["lane"] in "AB")
    report("runs (lanes A and B)", p, f"{total - len({x.split(':')[0] for x in p})}/{total} carry the arm, runtime, commit tag and sequence number of their build")
    p, n = check_orders(s)
    if s.legacy: report("seeded orders", p, f"{n} orders re-derived from the seed")
    else: report("schedules", p, f"{n[0]} stored schedule(s) re-derived from the seed and the arms, {n[1]} logged round orders match"
                 + (f", soak of {s.soak} run(s) per transport" if s.soak else ""))
    p, n = check_log_lines(s)
    report("matrix.log run lines", p, f"{n} lines")
    p, built, kept, resumed = check_builds(s)
    report("builds", p, f"{built} builds, {kept} 'present, kept'" + (f", {resumed} kept on resume" if resumed else ""))
    p, n = check_runtime_and_tfm(s, a.skip_lane_c)
    report("realized runtime and TFM", p, f"{n['runtime']}/{n['runs']} runs on the arm table's runtime major"
           + (f" ({n['noRuntime']} without a runtime record)" if n["noRuntime"] else "")
           + f"; TFM from assembly attributes in {n['tfm']} run(s), not recorded in {n['noTfm']}")
    p, text = check_provenance(s)
    report("provenance", p, text)
    p, notes, n_s, n_w = check_tree(s, a.tree)
    report("working tree", p, f"session arm checks saw {n_s} library pooled/publisher methods, the tree has {n_w}")
    for x in notes: print(f"    note: {x}")
    print("OK" if not failed else f"FAILED: {len(failed)} mismatch(es)")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
