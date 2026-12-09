#!/usr/bin/env python3
"""Driver of the .NET 11 runtime-async benchmark (docs/performance/net11-runtime-async-plan-2026-12-09.md), on WSL2.

Builds the seven arms into OUT/arms/<arm> (one artifacts path, so one restore, per arm), checks every build with
--arm-check against the plan's arm table, then runs the procedure: per transport, lane A (Outbox.Comparisons, the
-confirmed-raw-p16 row) and lane B (Outbox.EndToEnd, the Stage 1 command): one discarded warm-up, an A/A pair of every
comparison arm, seven rounds of all seven arms in a seeded random permutation. Lane C runs the micro benchmarks per arm.
Every run goes to OUT/runs.jsonl and OUT/matrix.log. Touch OUT/STOP to stop after the current run; start again with the
same --date to resume (finished cells are read back from runs.jsonl, the seed from OUT/session.json).

  python3 matrix.py --dry-run          the schedule, no build, no run
  python3 matrix.py --build-only       build and arm-check the seven arms, no run
  python3 matrix.py [--lanes A,B,C] [--transports amqp10,dekaf,nats] [--date YYYY-MM-DD] [--src ~/net11-src]
"""
import argparse, json, os, random, statistics, subprocess, sys, time
from pathlib import Path

HOME = Path.home()
# name: (OutboxTargetFramework, OutboxRuntimeAsync, OutboxPublisherBuilder, framework prefix,
#        pooled lowering, publisher lowering, lowering of a method without attributes)
ARMS = {
    "n10-bcl": ("net10.0", "off", "Bcl", ".NET 10.", "stateMachine", "stateMachine", "stateMachine"),
    "n10-shared": ("net10.0", "off", "Shared", ".NET 10.", "stateMachine", "stateMachine", "stateMachine"),
    "n11-bcl": ("net11.0", "off", "Bcl", ".NET 11.", "stateMachine", "stateMachine", "stateMachine"),
    "n11-shared": ("net11.0", "off", "Shared", ".NET 11.", "stateMachine", "stateMachine", "stateMachine"),
    "ra-all": ("net11.0", "all", "Shared", ".NET 11.", "runtimeAsync", "runtimeAsync", "runtimeAsync"),
    "ra-keep": ("net11.0", "keepPooled", "Shared", ".NET 11.", "stateMachine", "stateMachine", "runtimeAsync"),
    "ra-keep-pubra": ("net11.0", "keepPooledButPublishers", "Shared", ".NET 11.", "stateMachine", "runtimeAsync", "runtimeAsync"),
}
BUILDERS = {"Bcl": "PoolingAsyncValueTaskMethodBuilder`1", "Shared": "SharedPoolValueTaskMethodBuilder`1"}
REFERENCE = "n10-shared"
# The arms the comparisons are read against (C1 n11-bcl, C2 n10-shared, C3/C4 n11-shared, C5 ra-keep): one A/A pair each.
AA_ARMS = ["n11-bcl", "n10-shared", "n11-shared", "ra-keep"]
TRANSPORTS = {  # name: (lane A row, lane B broker, Stage 1 rate)
    "amqp10": ("RabbitMQ.AMQP.Client-confirmed-raw-p16", "rabbitmq-amqp10", 3000),
    "dekaf": ("Dekaf-confirmed-raw-p16", "kafka-dekaf", 1500),
    "nats": ("NATS.JetStream-confirmed-raw-p16", "jetstream", 3000),
}
ROUNDS, ATTEMPTS, STEP, FLOOR, BUDGET_MS, GAP_S = 7, 3, 500, 500, 100, 5
PROJECTS = {"A": "benchmarks/Outbox.Comparisons", "B": "benchmarks/Outbox.EndToEnd", "C": "Princz.Outbox.Benchmark"}
DLLS = {"A": "Outbox.Comparisons", "B": "Outbox.EndToEnd", "C": "Princz.Outbox.Benchmark"}
MICRO_FILTER = ["*RuntimeAsyncBenchmarks*", "*P01_PublishStateMachine.ControlGeneric*", "*P01_PublishStateMachine.SharedPoolGeneric*",
                "*P04_CrossThreadCompletion.ControlGeneric*", "*P04_CrossThreadCompletion.SharedPoolGeneric*", "*P07_ResumeCost*"]
CONTAINERS = ["outbox-comparisons-pg", "outbox-comparisons-rabbit", "outbox-comparisons-kafka", "outbox-comparisons-nats"]
ENV = dict(os.environ, PATH=f"{HOME}/.dotnet:{os.environ['PATH']}", DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1")

OUT: Path = Path()
SRC: Path = Path()
COMMIT = "unknown"
DONE: dict = {}      # cell key -> final record, read back from runs.jsonl
ATTEMPTED: dict = {}  # cell key -> attempts already made
DRY = False


class ArmMismatch(Exception): pass
class StepDown(Exception): pass


def log(msg):
    line = f"{time.strftime('%Y-%m-%dT%H:%M:%S')} {msg}"
    print(line, flush=True)
    if not DRY:
        with open(OUT / "matrix.log", "a") as f: f.write(line + "\n")


def record(entry):
    with open(OUT / "runs.jsonl", "a") as f: f.write(json.dumps(entry) + "\n")


def check_stop():
    if (OUT / "STOP").exists():
        log("STOP file found; stopping"); sys.exit(3)


def arm_dir(arm): return OUT / "arms" / arm


def dll(arm, lane): return arm_dir(arm) / "bin" / DLLS[lane] / "release" / f"{DLLS[lane]}.dll"


# ---------- arm check ----------
def verify_arm(arm, data, plain_cases=None):
    """Raises ArmMismatch unless the --arm-check JSON (or report.arm) matches the arm's row of the plan."""
    tfm, mode, builder, fw, pooled, pub, plain = ARMS[arm]
    problems = []
    if not data.get("framework", "").startswith(fw): problems.append(f"framework {data.get('framework')} is not {fw}*")
    for a in data.get("assemblies", []):
        if (a.get("runtimeAsync"), a.get("publisherBuilder")) != (mode, builder):
            problems.append(f"{a['name']} built with {a.get('runtimeAsync')}/{a.get('publisherBuilder')}, not {mode}/{builder}")
    names = sorted(p["method"] for p in data.get("publishers", []))
    if names != ["PublishAsync", "PublishCoreAsync", "SendAsync"]: problems.append(f"publishers found: {names}")
    for p in data.get("publishers", []):
        if p["lowering"] != pub: problems.append(f"{p['type']}.{p['method']} is {p['lowering']}, not {pub}")
        if p["builder"] != BUILDERS[builder]: problems.append(f"{p['type']}.{p['method']} has {p['builder']}, not {BUILDERS[builder]}")
    if len(data.get("dispatcher", [])) != 3: problems.append(f"dispatcher methods found: {len(data.get('dispatcher', []))}")
    for p in data.get("dispatcher", []):
        if p["lowering"] != pooled: problems.append(f"OutboxDispatcher.{p['method']} is {p['lowering']}, not {pooled}")
    # The micro cases carry builders but follow the publishers' lowering; they are checked below, by name.
    counts = {}
    for m in data.get("pooled", []):
        if "RuntimeAsyncBenchmarks" not in m["type"]: counts[m["lowering"]] = counts.get(m["lowering"], 0) + 1
    if set(counts) != {pooled}: problems.append(f"pooled methods {counts}, expected only {pooled}")
    for name, lowering in (plain_cases or {}).items():
        want = pub if ("Bcl" in name or "Shared" in name) and (name.startswith("Case") or name.startswith("Layer")) else plain
        if lowering != want: problems.append(f"micro case {name} is {lowering}, not {want}")
    if problems: raise ArmMismatch(f"{arm}: " + "; ".join(problems[:10]))
    return f"{data['framework']}, pooled {counts}, publishers {pub}/{BUILDERS[builder]}"


def arm_check(arm, lane):
    out = subprocess.run(["dotnet", str(dll(arm, lane)), "arm-check" if lane == "C" else "--arm-check"],
                         env=ENV, capture_output=True, text=True, timeout=300)
    if out.returncode != 0: raise ArmMismatch(f"{arm} lane {lane}: --arm-check exited {out.returncode}: {out.stderr[-500:]}")
    data = json.loads(out.stdout)
    (arm_dir(arm) / f"arm-check-{lane}.json").write_text(json.dumps(data, indent=2))
    if lane == "C":
        if not data["cases"]: raise ArmMismatch(f"{arm}: no micro case lowering")
        return verify_arm(arm, data["arm"], data["cases"])
    return verify_arm(arm, data)


def build(lanes):
    for arm, (tfm, mode, builder, *_) in ARMS.items():
        for lane in sorted({"A", "B"} | ({"C"} & set(lanes))):
            if dll(arm, lane).exists():
                log(f"build {arm} {PROJECTS[lane]}: present, kept")
            else:
                log(f"build {arm} {PROJECTS[lane]}")
                cmd = ["dotnet", "build", PROJECTS[lane], "-c", "Release", f"-p:OutboxTargetFramework={tfm}",
                       f"-p:OutboxRuntimeAsync={mode}", f"-p:OutboxPublisherBuilder={builder}", "-p:UseSharedCompilation=false",
                       "-nodeReuse:false", "--artifacts-path", str(arm_dir(arm))]
                arm_dir(arm).mkdir(parents=True, exist_ok=True)
                with open(arm_dir(arm) / f"build-{lane}.log", "w") as console:
                    code = subprocess.run(cmd, cwd=SRC, env=ENV, stdout=console, stderr=subprocess.STDOUT).returncode
                if code != 0: sys.exit(f"build of {arm} {PROJECTS[lane]} failed; see {arm_dir(arm)}/build-{lane}.log")
            log(f"  arm check {arm} lane {lane}: {arm_check(arm, lane)}")
    subprocess.run(["dotnet", "build-server", "shutdown"], env=ENV, capture_output=True)


# ---------- runs ----------
def preflight():
    others = subprocess.run(["pgrep", "-af", "dotnet"], capture_output=True, text=True).stdout.strip()
    if others: sys.exit(f"another dotnet process runs; stop it first:\n{others}")
    for c in CONTAINERS:
        state = subprocess.run(["docker", "inspect", "-f", "{{.State.Running}}", c], capture_output=True, text=True).stdout.strip()
        if state != "true": sys.exit(f"container {c} is not running; start the Stage 1 services first")


def key_of(lane, t, rate, phase, slot, arm):
    return f"{lane}|{t}|{rate}|{phase}|{slot}|{arm}"


def summarize_a(out, row):
    rows = json.loads((out / "samples.json").read_text())
    rows = [r for r in rows if r["Library"] == row and r["PayloadBytes"] == 8192 and r["BatchSize"] == 100]
    if len(rows) != 5: return None
    return {"allocBytesPerMsg": statistics.median(r["AllocatedBytesPerOperation"] / 100 for r in rows),
            "messagesPerSecond": statistics.median(r["MessagesPerSecond"] for r in rows),
            "cpuMicrosecondsPerMsg": statistics.median(r["CpuMicrosecondsPerOperation"] / 100 for r in rows),
            "samples": [r["AllocatedBytesPerOperation"] / 100 for r in rows]}


def summarize_b(data):
    disk, gc, cpu = data.get("postgresDisk") or {}, data.get("gc") or {}, data.get("cpu") or {}
    return {"screen": data.get("sustainableScreen"), "admitted": data.get("admittedMessages"),
            "rate": data.get("firstBusinessHandlerMessagesPerSecond"),
            "p99": (data.get("producerCommitToFirstHandlerMs") or {}).get("p99"),
            "gen0": gc.get("gen0"), "gen1": gc.get("gen1"), "gen2": gc.get("gen2"), "pauseMs": gc.get("pauseMs"),
            "cpuMicrosecondsPerMsg": cpu.get("cpuMicrosecondsPerMessage"), "allocBytesPerMsg": cpu.get("allocatedBytesPerMessage"),
            "checkpointsInWindow": disk.get("checkpointsInWindow"), "disturbed": disk.get("disturbed"),
            "pools": ((data.get("boxPools") or {}).get("delta") or {}).get("pools")}


def run_once(lane, t, rate, phase, slot, arm, attempt, seq):
    """One process run; returns (status, summary). status: complete | disturbed | incomplete."""
    row, broker, _ = TRANSPORTS[t]
    env = dict(ENV, OUTBOX_BENCHMARK_SOURCE_COMMIT=f"{COMMIT} arm={arm}")
    if lane == "A":
        out = OUT / "laneA" / t / f"{seq:04d}-{phase}{slot}-{arm}-a{attempt}"
        out.mkdir(parents=True, exist_ok=True)
        env.update(OUTBOX_COMPARISON_PAYLOADS="8192", OUTBOX_COMPARISON_PUBLISHERS=row)
        cmd = ["timeout", "900", "dotnet", str(dll(arm, "A")), "--publishers", "--samples", "5", "--iterations", "20", "--output", str(out)]
        console = out / "console.log"
    else:
        out = OUT / "laneB" / t / str(rate)
        out.mkdir(parents=True, exist_ok=True)
        report = out / f"{seq:04d}-{phase}{slot}-{arm}-a{attempt}.json"
        subprocess.run(["docker", "exec", "outbox-comparisons-pg", "psql", "-U", "postgres", "-c", "CHECKPOINT"], capture_output=True)
        time.sleep(GAP_S)
        cmd = ["timeout", "2400", "dotnet", str(dll(arm, "B")),
               "--broker", broker, "--codec", "json", "--bytes", "8192", "--messages", "20000", "--warmup", "500",
               "--consumers", "8", "--inbox-batch", "16", "--concurrent-batches", "4", "--producer-batch", "10", "--producers", "4",
               "--offered-rate", str(rate), "--p99-budget-ms", str(BUDGET_MS), "--publish-parallelism", "16",
               "--batch-publish", "0", "--run-timeout-seconds", "1800", "--drain-timeout-seconds", "1800", "--output", str(report)]
        console = report.with_suffix(".console.log")
    started = time.time()
    with open(console, "w") as f:
        code = subprocess.run(cmd, cwd=out, env=env, stdout=f, stderr=subprocess.STDOUT).returncode
    summary, arm_data, status = None, None, "incomplete"
    try:
        if lane == "A" and code == 0:
            summary = summarize_a(out, row)
            arm_data = json.loads((out / "arm.json").read_text())
        elif lane == "B" and code == 0 and report.exists():
            data = json.loads(report.read_text())["report"]
            summary, arm_data = summarize_b(data), data.get("arm")
    except Exception as e:
        log(f"    output unreadable: {e}")
    if summary is not None:
        verify_arm(arm, arm_data or {})  # a mismatch stops the session
        status = "complete"
        if lane == "B" and (summary["screen"] is None or (summary["checkpointsInWindow"] or 0) > 0 or summary["disturbed"]):
            status = "disturbed" if summary["screen"] is not None else "incomplete"
    return status, summary, code, str(out if lane == "A" else report), round(time.time() - started)


def cell(lane, t, rate, phase, slot, arm):
    """A cell: up to ATTEMPTS runs until one is complete. Returns the summary or None (inconclusive)."""
    key = key_of(lane, t, rate, phase, slot, arm)
    if key in DONE: return DONE[key]["summary"]
    if DRY:
        log(f"  [dry] {key}"); return {"screen": True}
    for attempt in range(ATTEMPTED.get(key, 0) + 1, ATTEMPTS + 1):
        check_stop(); preflight()
        seq = sum(1 for _ in open(OUT / "runs.jsonl")) + 1 if (OUT / "runs.jsonl").exists() else 1
        status, summary, code, path, seconds = run_once(lane, t, rate, phase, slot, arm, attempt, seq)
        final = status == "complete" or attempt == ATTEMPTS
        entry = {"key": key, "lane": lane, "transport": t, "rate": rate, "phase": phase, "slot": slot, "arm": arm,
                 "attempt": attempt, "status": status, "final": final, "exit": code, "path": path, "seconds": seconds,
                 "summary": summary if status == "complete" else None, "raw": summary}
        record(entry)
        brief = {k: summary.get(k) for k in ("allocBytesPerMsg", "cpuMicrosecondsPerMsg", "p99", "screen", "gen0")} if summary else None
        log(f"  {lane} {t} @{rate} {phase}{slot} {arm} attempt {attempt}: exit {code}, {status}, {brief}")
        if final:
            DONE[key] = entry
            if status != "complete": log(f"  {key}: inconclusive after {ATTEMPTS} attempts")
            return entry["summary"]
    return None


def lane_rounds(lane, t, rate, seed):
    """Warm-up, A/A pairs, seven rounds. Lane B raises StepDown when the reference arm fails the screen."""
    def run(phase, slot, arm):
        s = cell(lane, t, rate, phase, slot, arm)
        if lane == "B" and arm == REFERENCE and phase in ("aa", "round") and s is not None and s.get("screen") is False:
            raise StepDown(f"{REFERENCE} fails the screen at {rate} ({phase}{slot})")
        return s

    log(f"== lane {lane} {t}" + (f" at {rate} messages/s" if lane == "B" else ""))
    run("warmup", 0, REFERENCE)
    for arm in AA_ARMS:
        run("aa", 1, arm); run("aa", 2, arm)
    rng = random.Random(f"{seed}|{lane}|{t}|{rate}")
    for r in range(1, ROUNDS + 1):
        order = list(ARMS); rng.shuffle(order)
        log(f"  round {r} order {order} (seed {seed})")
        for arm in order: run("round", r, arm)


def lane_c(seed):
    rng = random.Random(f"{seed}|C")
    order = list(ARMS); rng.shuffle(order)
    log(f"== lane C order {order} (seed {seed})")
    for arm in order:
        key = key_of("C", "-", 0, "micro", 1, arm)
        if key in DONE: continue
        if DRY:
            log(f"  [dry] {key}: dotnet {dll(arm, 'C')} --filter {' '.join(MICRO_FILTER)} --inProcess"); continue
        check_stop(); preflight()
        out = OUT / "laneC" / arm
        out.mkdir(parents=True, exist_ok=True)
        started = time.time()
        with open(out / "console.log", "w") as f:
            code = subprocess.run(["timeout", "14400", "dotnet", str(dll(arm, "C")), "--filter", *MICRO_FILTER, "--inProcess",
                                   "--artifacts", str(out / "BenchmarkDotNet.Artifacts")],
                                  cwd=out, env=ENV, stdout=f, stderr=subprocess.STDOUT).returncode
        entry = {"key": key, "lane": "C", "arm": arm, "attempt": 1, "status": "complete" if code == 0 else "incomplete",
                 "final": True, "exit": code, "path": str(out), "seconds": round(time.time() - started)}
        record(entry); DONE[key] = entry
        log(f"  C {arm}: exit {code}, {entry['seconds']} s")


def load_state(seed_arg):
    if (OUT / "runs.jsonl").exists():
        for line in open(OUT / "runs.jsonl"):
            e = json.loads(line)
            ATTEMPTED[e["key"]] = max(ATTEMPTED.get(e["key"], 0), e["attempt"])
            if e["final"]: DONE[e["key"]] = e
    state = OUT / "session.json"
    if state.exists():
        return json.loads(state.read_text())["seed"]
    seed = seed_arg if seed_arg is not None else random.SystemRandom().randrange(1 << 31)
    if not DRY: state.write_text(json.dumps({"seed": seed, "commit": COMMIT, "started": time.strftime("%Y-%m-%dT%H:%M:%S")}))
    return seed


def main():
    global OUT, SRC, COMMIT, DRY
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--date", default=time.strftime("%Y-%m-%d"))
    p.add_argument("--src", default=str(HOME / "net11-src"))
    p.add_argument("--commit", default="unknown", help="source commit recorded with every run")
    p.add_argument("--lanes", default="A,B,C")
    p.add_argument("--transports", default=",".join(TRANSPORTS))
    p.add_argument("--seed", type=int)
    p.add_argument("--dry-run", action="store_true")
    p.add_argument("--build-only", action="store_true")
    a = p.parse_args()
    OUT, SRC, COMMIT, DRY = HOME / "net11-runs" / a.date, Path(a.src).expanduser(), a.commit, a.dry_run
    lanes, transports = a.lanes.split(","), a.transports.split(",")
    if not DRY: OUT.mkdir(parents=True, exist_ok=True)
    seed = load_state(a.seed if a.seed is not None else (12345 if DRY else None))
    log(f"session {OUT}, seed {seed}, lanes {lanes}, transports {transports}, src {SRC}, commit {COMMIT}")
    if DRY:
        log(f"[dry] build: {len(ARMS)} arms x {len({'A', 'B'} | ({'C'} & set(lanes)))} projects into {OUT}/arms/<arm>, then --arm-check each")
    else:
        build(lanes)
        if a.build_only: log("build and arm check done"); return
    for t in transports:
        if "A" in lanes: lane_rounds("A", t, TRANSPORTS[t][2], seed)
        if "B" in lanes:
            rate = TRANSPORTS[t][2]
            while True:
                try:
                    lane_rounds("B", t, rate, seed); break
                except StepDown as e:
                    log(f"  {e}; stepping down by {STEP}"); rate -= STEP
                    if rate < FLOOR: log(f"  lane B {t}: no sustained rate at or above {FLOOR}; inconclusive"); break
    if "C" in lanes: lane_c(seed)
    log("session done; run analyze.py " + str(OUT))


if __name__ == "__main__":
    try:
        main()
    except ArmMismatch as e:
        log(f"ARM MISMATCH, session stopped: {e}"); sys.exit(2)
