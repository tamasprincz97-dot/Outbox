#!/usr/bin/env python3
"""Driver of the .NET 11 runtime-async benchmark (docs/performance/net11-runtime-async-plan-2026-12-09.md), on WSL2.

Builds the seven arms into OUT/arms/<arm> (one artifacts path, so one restore, per arm), checks every build with
--arm-check against the plan's arm table (census, TFM, MVID, load gaps, third-party assemblies; review backlog B5/B19) and
copies each host's *.deps.json next to the check. Then it runs the procedure: per transport, lane A (Outbox.Comparisons, the
-confirmed-raw-p16 row) and lane B (Outbox.EndToEnd, the Stage 1 command): one discarded warm-up, then seven rounds whose
order comes from the seed (best of N random Latin squares, scored by the comparisons' pair-order imbalance; B13). The
reference runs twice in every round (pseudo-arm n10-shared#2), which replaces the back-to-back A/A phase. Lane C runs the
micro benchmarks per arm.

Lane B defers a disturbed run or failed pre-run gate to the end of its round. The fsync gate uses 200 single-row commits
through psql and waits for ms/commit within 1.15x the rolling median of clean runs, up to 120 s. Attempts without a clean
gate stay in the ledger for diagnostics. Two reference cells with a drop or a failed screen trigger a rate step-down
when their pre-run gates were clean and the report shows no checkpoint or other Postgres disturbance. A run that leaves
no report is classified from the harness's <report>.incomplete.json (analyze.incomplete_outcome, PR 40 review P1b) and the
class is stored with the attempt as "workload": "overload" (the harness's workload deadline expired with measured messages
unfinished after settlement had started) counts as a reference capacity failure like a failed screen; "unresolved" (exit
124, a partial report without incompleteReason, a deadline with no settlement progress) and "infrastructure" (a crash,
an error the harness recorded, no partial report) do not. session.json rateSearch records per transport the rate whose
rounds finished, or that the reference failed down to the floor (outcome "no sustained rate"; PR 40 review P1a).
The host sampler (hostprobe.py, B22) records its maxima for each run.

Every run goes to OUT/runs.jsonl and OUT/matrix.log. Touch OUT/STOP to stop after the current run; start again with the
same --date to resume (finished cells are read back from runs.jsonl; the seed, the schedule and the session options from
OUT/session.json).

Provenance (independent review 2026-12-09, finding 5 and H7): every build arm and lane gets OUT/arms/<arm>/provenance-<lane>.json
with its inputs (source commit from `git rev-parse HEAD`, a digest of `git status --porcelain`, `git diff HEAD --binary`
and the untracked files' contents, `dotnet --version` and NETCoreSdkVersion resolved from the source directory so its
global.json applies, the project and the build properties) and its outputs (sha256 of every DLL under the output
directory, which covers resolved dependencies such as NATS.Client.*, of the deps.json and of the runtimeconfig.json,
and of copied schema and native-library files).
A DLL is kept only when its recorded inputs equal the current ones; otherwise it is rebuilt (--force-reuse keeps it and
says so). A kept DLL whose output hashes differ from its record stops the driver. session.json stores every arm's
provenance. A session with runs but no stored provenance requires a fresh session. With --force-resume, a change to
recorded inputs or outputs starts a new provenance segment; the arm checks of the segment it ends are kept in
OUT/arms/<arm>/forced-<n>/ (n: its index in session.json's provenanceForced). Every runs.jsonl line carries its arm's provenance id and the realized runtime
(environment.json, report.runtime, or BenchmarkDotNet's HostEnvironmentInfo.RuntimeVersion for lane C).

  python3 matrix.py --dry-run          the schedule, no build, no run
  python3 matrix.py --build-only       build and arm-check the arms, no run
  python3 matrix.py [--lanes A,B,C] [--transports amqp10,dekaf,nats] [--date YYYY-MM-DD] [--src ~/net11-src]
                    [--arms default|n10-shared,n11-shared,n10-shared@11,...] [--null-session] [--env KEY=VALUE ...]
                    [--inbox-linger-ms N] [--soak N]

Arms: the seven build arms of the plan, n10-shared#2 (the reference again, in every round), and the roll-forward arms
n10-shared@11 / n10-bcl@11 (the n10 DLLs on the .NET 11 runtime via DOTNET_ROLL_FORWARD=LatestMajor; only with --arms).
--null-session maps every arm label to the reference build, to measure the decision rule's false-positive rate.
--soak N runs the reference arm N times back to back in lane B per transport, with no step-down (host-stall study, B22).
"""
import argparse, hashlib, json, math, os, random, re, shutil, statistics, subprocess, sys, time
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import analyze  # noqa: E402  (incomplete_outcome: one classification of a run without a report, for runner and analysis)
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
ROLL_FORWARD = {"DOTNET_ROLL_FORWARD": "LatestMajor"}
# Arms that reuse a build: name -> (build arm, extra environment, framework prefix or None for the build arm's).
DERIVED = {
    "n10-shared#2": ("n10-shared", {}, None),
    "n10-shared@11": ("n10-shared", ROLL_FORWARD, ".NET 11."),
    "n10-bcl@11": ("n10-bcl", ROLL_FORWARD, ".NET 11."),
}
BUILDERS = {"Bcl": "PoolingAsyncValueTaskMethodBuilder`1", "Shared": "SharedPoolValueTaskMethodBuilder`1"}
REFERENCE = "n10-shared"
REFERENCE_ARMS = (REFERENCE, "n10-shared#2")
DEFAULT_ARMS = list(ARMS) + ["n10-shared#2"]
# Arm pairs whose run order the schedule balances: C1-C5 (analyze.py), the in-round A/A pair and the roll-forward splits.
COMPARISON_PAIRS = [("n11-shared", "n11-bcl"), ("n11-shared", "n10-shared"), ("ra-keep", "n11-shared"), ("ra-all", "n11-shared"),
                    ("ra-keep-pubra", "ra-keep"), ("n10-shared#2", "n10-shared"),
                    ("n10-shared@11", "n10-shared"), ("n11-shared", "n10-shared@11"), ("n10-bcl@11", "n10-bcl")]
# Benchmark hosts whose own lowering must not change with the arm (B19): their pooled methods stay state machines.
HOSTS = ("Outbox.Comparisons", "Outbox.EndToEnd")
TRANSPORTS = {  # name: (lane A row, lane B broker, Stage 1 rate)
    "amqp10": ("RabbitMQ.AMQP.Client-confirmed-raw-p16", "rabbitmq-amqp10", 3000),
    "dekaf": ("Dekaf-confirmed-raw-p16", "kafka-dekaf", 1500),
    "nats": ("NATS.JetStream-confirmed-raw-p16", "jetstream", 3000),
}
ROUNDS, ATTEMPTS, STEP, FLOOR, BUDGET_MS, GAP_S = 7, 3, 500, 500, 100, 5
PRODUCER_BATCH, QUEUE_SECONDS = 10, 0.5
SCHEDULE_TRIES = 200
S2C_P99_MS = 20.0                       # B2 disturbance rule: scheduled-to-producer-commit p99 above this, or any drop
STEPDOWN_FAILURES = 2                   # eligible reference cells with capacity failures before a step-down
GATE_COMMITS, GATE_FACTOR, GATE_LIMIT_S, GATE_PAUSE_S, GATE_WINDOW, GATE_MIN = 200, 1.15, 120, 10, 8, 3
PROJECTS = {"A": "benchmarks/Outbox.Comparisons", "B": "benchmarks/Outbox.EndToEnd", "C": "Princz.Outbox.Benchmark"}
DLLS = {"A": "Outbox.Comparisons", "B": "Outbox.EndToEnd", "C": "Princz.Outbox.Benchmark"}
MICRO_FILTER = ["*RuntimeAsyncBenchmarks*", "*P01_PublishStateMachine.ControlGeneric*", "*P01_PublishStateMachine.SharedPoolGeneric*",
                "*P04_CrossThreadCompletion.ControlGeneric*", "*P04_CrossThreadCompletion.SharedPoolGeneric*", "*P07_ResumeCost*"]
CONTAINERS = ["outbox-comparisons-pg", "outbox-comparisons-rabbit", "outbox-comparisons-kafka", "outbox-comparisons-nats"]
ENV = dict(os.environ, PATH=f"{HOME}/.dotnet:{os.environ.get('PATH', '')}", DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1")

OUT: Path = Path()
SRC: Path = Path()
COMMIT = "unknown"
DONE: dict = {}       # cell key -> final record, read back from runs.jsonl
ATTEMPTED: dict = {}  # cell key -> attempts already made
ENTRIES: list = []    # every record of the session, in order
GATE_HISTORY: list = []  # gate values before clean lane B runs (rolling baseline of the gate)
SESSION: dict = {}    # session.json
BUILD_CHECKS: dict = {}  # (arm, lane) -> arm-check data of the build
DRY = False
NULL_SESSION = False
EXTRA_ENV: dict = {}
LINGER_MS = 0
HOSTPROBE = True
FORCE_REUSE = False   # keep a DLL whose recorded inputs differ from the current source (or that has no record)
FORCE_RESUME = False  # append to a session whose stored provenance differs from the current build
PROVENANCE: dict = {}  # (build arm, lane) -> provenance record of the binaries this sitting runs


class ArmMismatch(Exception): pass
class StepDown(Exception): pass


def log(msg):
    line = f"{time.strftime('%Y-%m-%dT%H:%M:%S')} {msg}"
    print(line, flush=True)
    if not DRY:
        with open(OUT / "matrix.log", "a") as f: f.write(line + "\n")


def record(entry):
    ENTRIES.append(entry)
    with open(OUT / "runs.jsonl", "a") as f: f.write(json.dumps(entry) + "\n")


def save_session():
    if not DRY: (OUT / "session.json").write_text(json.dumps(SESSION, indent=2))


def check_stop():
    if (OUT / "STOP").exists():
        log("STOP file found; stopping"); sys.exit(3)


# ---------- arms ----------
def spec(arm, null=None):
    """What an arm label runs and what its arm check must show. A null session maps every label to the reference."""
    null = NULL_SESSION if null is None else null
    if null: arm = REFERENCE
    build, env, fw = (arm, {}, None) if arm in ARMS else DERIVED[arm]
    tfm, mode, builder, build_fw, pooled, pub, plain = ARMS[build]
    return {"build": build, "env": dict(env), "tfm": tfm, "mode": mode, "builder": builder, "framework": fw or build_fw,
            "pooled": pooled, "pub": pub, "plain": plain}


def parse_arms(text):
    """--arms value -> the arm labels of the session (the reference and its second copy are always in)."""
    if text in (None, "", "default"): return list(DEFAULT_ARMS)
    arms = [a.strip() for a in text.split(",") if a.strip()]
    unknown = [a for a in arms if a not in ARMS and a not in DERIVED]
    if unknown: raise ValueError(f"unknown arms {unknown}; known: {list(ARMS) + list(DERIVED)}")
    for a in REFERENCE_ARMS:
        if a not in arms: arms.append(a)
    return list(dict.fromkeys(arms))


def parse_env(pairs):
    env = {}
    for p in pairs or []:
        k, sep, v = p.partition("=")
        if not sep or not k: raise ValueError(f"--env takes KEY=VALUE, got {p!r}")
        env[k] = v
    return env


def arm_dir(arm): return OUT / "arms" / arm


def dll(arm, lane):
    b = spec(arm)["build"]
    return arm_dir(b) / "bin" / DLLS[lane] / "release" / f"{DLLS[lane]}.dll"


def run_env(arm, **extra):
    return dict(ENV, **EXTRA_ENV, **spec(arm)["env"], **extra)


# ---------- arm check ----------
def _count(a, *names):
    """A per-assembly count from the arm check, under any of its names or inside a "census" object; None when absent."""
    for n in names:
        v = a.get(n)
        if isinstance(v, (int, float)) and not isinstance(v, bool): return v
    census = a.get("census") or {}
    for n in names:
        key = n.replace("Methods", "").replace("Count", "")
        if isinstance(census.get(key), (int, float)): return census[key]
    return None


def runtime_async_count(a): return _count(a, "runtimeAsyncMethods", "runtimeAsyncCount", "runtimeAsync")


def state_machine_count(a): return _count(a, "stateMachineMethods", "stateMachineCount", "asyncStateMachineCount", "stateMachine")


def load_gaps(a):
    """Types that failed to load (count), or None when the arm check does not report it."""
    for n in ("unloadableTypes", "loadGaps"):
        v = a.get(n)
        if isinstance(v, list): return len(v)
        if isinstance(v, (int, float)) and not isinstance(v, bool): return int(v)
    return None


def tfm_matches(tfm, target_framework):
    """net10.0 against ".NETCoreApp,Version=v10.0"."""
    return bool(target_framework) and target_framework.endswith(f"Version=v{tfm[3:]}")


def third_party(data):
    return data.get("thirdParty") or data.get("thirdPartyAssemblies") or []


def verify_arm(arm, data, plain_cases=None, expected_pooled=None, require_census=True, host_off=True):
    """Raises ArmMismatch unless the --arm-check JSON (or report.arm) matches the arm's row of the plan.

    Checks: runtime FrameworkDescription; per assembly the build switches, the TargetFrameworkAttribute (separately from the
    runtime, so roll-forward arms pass), load gaps (also for third-party assemblies) and the runtime-async census (0 in every
    assembly for mode off, > 0 in Princz.Outbox for the ra modes); the three publishers and three dispatcher methods; the
    pooled methods' lowering and, when given, their count; the benchmark hosts' own pooled methods stay state machines
    (host_off, B19); the micro cases by name. require_census=False accepts arm checks that predate the census (the
    2026-12-09 snapshot). Returns a one-line description."""
    s = spec(arm)
    tfm, mode, builder, fw, pooled, pub, plain = s["tfm"], s["mode"], s["builder"], s["framework"], s["pooled"], s["pub"], s["plain"]
    problems = []
    if not (data.get("framework") or "").startswith(fw): problems.append(f"framework {data.get('framework')} is not {fw}*")
    assemblies = data.get("assemblies", [])
    hosts = set(HOSTS) if host_off else set()
    for a in assemblies:
        name = a.get("name")
        if name in hosts:
            if a.get("publisherBuilder") not in (builder, None):
                problems.append(f"{name} built with builder {a.get('publisherBuilder')}, not {builder}")
        elif (a.get("runtimeAsync"), a.get("publisherBuilder")) != (mode, builder):
            problems.append(f"{name} built with {a.get('runtimeAsync')}/{a.get('publisherBuilder')}, not {mode}/{builder}")
        target = a.get("targetFramework") or a.get("tfm")
        if target is not None and not tfm_matches(tfm, target): problems.append(f"{name} targets {target}, not {tfm}")
        elif target is None and require_census: problems.append(f"{name} has no targetFramework (arm check predates B5)")
        if require_census and not a.get("mvid"): problems.append(f"{name} has no mvid (arm check predates B5)")
        gaps = load_gaps(a)
        if gaps: problems.append(f"{name} has {gaps} types that failed to load")
        elif gaps is None and require_census: problems.append(f"{name} reports no load gaps field (arm check predates B5)")
        ra = runtime_async_count(a)  # the "runtimeAsync" string is the switch echo; _count skips non-numbers
        if ra is None:
            if require_census: problems.append(f"{name} has no runtime-async census (arm check predates B5)")
        elif mode == "off" and ra != 0: problems.append(f"{name} has {ra} runtime-async methods with the feature off")
    if mode != "off" and require_census:
        core = next((a for a in assemblies if a.get("name") == "Princz.Outbox"), None)
        ra = runtime_async_count(core) if core else None
        if core is None: problems.append("Princz.Outbox not in the arm check")
        elif not ra: problems.append(f"Princz.Outbox has {ra} runtime-async methods in mode {mode}: the feature did not reach the compiler")
    for t in third_party(data):
        gaps = load_gaps(t)
        if gaps: problems.append(f"third-party {t.get('name')} has {gaps} types that failed to load")
    names = sorted(p["method"] for p in data.get("publishers", []))
    if names != ["PublishAsync", "PublishCoreAsync", "SendAsync"]: problems.append(f"publishers found: {names}")
    for p in data.get("publishers", []):
        if p["lowering"] != pub: problems.append(f"{p['type']}.{p['method']} is {p['lowering']}, not {pub}")
        if p["builder"] != BUILDERS[builder]: problems.append(f"{p['type']}.{p['method']} has {p['builder']}, not {BUILDERS[builder]}")
    if len(data.get("dispatcher", [])) != 3: problems.append(f"dispatcher methods found: {len(data.get('dispatcher', []))}")
    for p in data.get("dispatcher", []):
        if p["lowering"] != pooled: problems.append(f"OutboxDispatcher.{p['method']} is {p['lowering']}, not {pooled}")
    # The micro cases carry builders but follow the publishers' lowering; they are checked below, by name.
    counts, host_counts, total = {}, {}, 0
    for m in data.get("pooled", []):
        if "RuntimeAsyncBenchmarks" in m["type"]: continue
        total += 1
        bucket = host_counts if m.get("assembly") in hosts else counts
        bucket[m["lowering"]] = bucket.get(m["lowering"], 0) + 1
    if set(counts) != {pooled}: problems.append(f"pooled methods {counts}, expected only {pooled}")
    if host_counts and set(host_counts) != {"stateMachine"}:
        problems.append(f"benchmark host pooled methods {host_counts}, expected only stateMachine (B19)")
    if expected_pooled is not None and total != expected_pooled:
        problems.append(f"{total} pooled methods, expected {expected_pooled} (as in the build's arm check)")
    for name, lowering in (plain_cases or {}).items():
        want = pub if ("Bcl" in name or "Shared" in name) and (name.startswith("Case") or name.startswith("Layer")) else plain
        if lowering != want: problems.append(f"micro case {name} is {lowering}, not {want}")
    if problems: raise ArmMismatch(f"{arm}: " + "; ".join(problems[:10]) + (f" (+{len(problems) - 10} more)" if len(problems) > 10 else ""))
    tp = ", ".join(f"{t.get('name')} {t.get('version', '?')} {t.get('targetFramework', '?')}" for t in third_party(data))
    return f"{data['framework']}, pooled {counts}" + (f" host {host_counts}" if host_counts else "") + \
        f", publishers {pub}/{BUILDERS[builder]}" + (f"; third party: {tp}" if tp else "")


def pooled_total(data):
    return sum(1 for m in data.get("pooled", []) if "RuntimeAsyncBenchmarks" not in m["type"])


def third_party_mvid_diffs(a, b):
    """Third-party assemblies present in both arm checks whose MVIDs differ: [(name, mvid a, mvid b)]."""
    ma = {t.get("name"): t.get("mvid") for t in third_party(a)}
    mb = {t.get("name"): t.get("mvid") for t in third_party(b)}
    return [(n, ma[n], mb[n]) for n in sorted(set(ma) & set(mb), key=str) if ma[n] != mb[n]]


def arm_check(arm, lane):
    out = subprocess.run(["dotnet", str(dll(arm, lane)), "arm-check" if lane == "C" else "--arm-check"],
                         env=run_env(arm), capture_output=True, text=True, timeout=300)
    if out.returncode != 0: raise ArmMismatch(f"{arm} lane {lane}: --arm-check exited {out.returncode}: {out.stderr[-500:]}")
    data = json.loads(out.stdout)
    arm_dir(arm).mkdir(parents=True, exist_ok=True)
    (arm_dir(arm) / f"arm-check-{lane}.json").write_text(json.dumps(data, indent=2))
    report = data["arm"] if lane == "C" else data
    if lane == "C" and not data["cases"]: raise ArmMismatch(f"{arm}: no micro case lowering")
    BUILD_CHECKS[(arm, lane)] = report
    ref = BUILD_CHECKS.get((spec(REFERENCE)["build"], lane))
    expected = pooled_total(ref) if ref is not None and ref is not report else None
    return verify_arm(arm, report, data["cases"] if lane == "C" else None, expected_pooled=expected)


def copy_deps(arm, lane):
    deps = dll(arm, lane).parent / f"{DLLS[lane]}.deps.json"
    if deps.exists(): shutil.copy2(deps, arm_dir(spec(arm)["build"]) / deps.name)


def checked_arms(arms):
    """The labels that need their own arm check: every build plus the derived arms that change the runtime."""
    if NULL_SESSION: return [REFERENCE]
    builds = list(dict.fromkeys(spec(a)["build"] for a in arms))
    if REFERENCE in builds: builds.remove(REFERENCE); builds.insert(0, REFERENCE)  # the reference sets the pooled count
    return builds + [a for a in arms if a in DERIVED and spec(a)["env"]]


# ---------- provenance (review finding 5, H7) ----------
def sha256_text(text): return hashlib.sha256(text.encode()).hexdigest()


def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""): h.update(chunk)
    return h.hexdigest()


def command_output(cmd, cwd=None):
    """A command's stripped stdout, or None when it cannot run or exits non-zero."""
    try:
        out = subprocess.run(cmd, cwd=cwd, env=ENV, capture_output=True, text=True, timeout=600)
    except (OSError, subprocess.SubprocessError):
        return None
    return out.stdout.strip() if out.returncode == 0 and out.stdout is not None else None


def source_state(src=None):
    """The source tree's identity: commit, a digest of its uncommitted state and the SDK it resolves (global.json)."""
    src = SRC if src is None else src
    commit = command_output(["git", "rev-parse", "HEAD"], src)
    status = command_output(["git", "status", "--porcelain=v1", "--untracked-files=all"], src)
    diff = command_output(["git", "diff", "HEAD", "--binary"], src)
    untracked = {}
    for name in (command_output(["git", "ls-files", "--others", "--exclude-standard", "-z"], src) or "").split("\0"):
        f = Path(src) / name
        if name and f.is_file(): untracked[name] = sha256_file(f)
    dirty = None if commit is None else sha256_text(json.dumps({"status": status, "diff": diff, "untracked": untracked}, sort_keys=True))
    return {"commit": commit, "dirty": bool(status) if status is not None else None, "dirtyDigest": dirty,
            "sdk": command_output(["dotnet", "--version"], src)}


def build_properties(arm):
    s = spec(arm)
    return ["-c", "Release", f"-p:OutboxTargetFramework={s['tfm']}", f"-p:OutboxRuntimeAsync={s['mode']}",
            f"-p:OutboxPublisherBuilder={s['builder']}", "-p:OutboxAllowRuntimeAsync=true", "-p:UseSharedCompilation=false",
            "-nodeReuse:false"]


def netcore_sdk_version(lane):
    """NETCoreSdkVersion as MSBuild evaluates it for the lane's project from the source directory."""
    return command_output(["dotnet", "msbuild", PROJECTS[lane], "-nologo", "-getProperty:NETCoreSdkVersion"], SRC)


def build_inputs(arm, lane, source, sdk_versions):
    inputs = {"commit": source["commit"], "dirtyDigest": source["dirtyDigest"], "sdk": source["sdk"],
              "netCoreSdkVersion": sdk_versions.get(lane), "project": PROJECTS[lane], "properties": build_properties(arm)}
    return inputs, sha256_text(json.dumps(inputs, sort_keys=True))


def hash_outputs(directory, name, include_runtime_assets=True):
    """Hash the build outputs that can affect a run, including packaged schema and native libraries."""
    d = Path(directory)
    dlls = {f.relative_to(d).as_posix(): sha256_file(f) for f in sorted(d.rglob("*.dll"))}
    side = lambda suffix: sha256_file(d / f"{name}{suffix}") if (d / f"{name}{suffix}").exists() else None
    out = {"dlls": dlls, "depsJson": side(".deps.json"), "runtimeConfig": side(".runtimeconfig.json")}
    if include_runtime_assets:
        out["runtimeAssets"] = {f.relative_to(d).as_posix(): sha256_file(f) for f in sorted(d.rglob("*"))
                                if f.is_file() and (f.suffix in (".sql", ".so", ".dylib") or ".so." in f.name)}
    return out, sha256_text(json.dumps(out, sort_keys=True))


def output_hashes(arm, lane): return hash_outputs(dll(arm, lane).parent, DLLS[lane])


def provenance_path(arm, lane): return arm_dir(arm) / f"provenance-{lane}.json"


def provenance_id(input_digest, output_digest): return sha256_text(f"{input_digest}|{output_digest}")[:16]


def provenance_key(arm, lane): return f"{arm}|{lane}"


def differing(a, b):
    return sorted(k for k in set(a or {}) | set(b or {}) if (a or {}).get(k) != (b or {}).get(k))


def check_session_provenance(planned):
    """Refuses (unless --force-resume) to go on with a session whose stored provenance differs from the planned
    inputs: {key: (inputs, input digest)}. Returns the problems found (logged as warnings when forced)."""
    stored = SESSION.get("provenance")
    problems = []
    if not stored and ENTRIES:
        sys.exit("the session has runs but session.json stores no provenance (it predates provenance); use a new --date")
    for key, (inputs, digest) in planned.items():
        rec = (stored or {}).get(key)
        if rec is not None and rec.get("inputDigest") != digest:
            problems.append(f"{key}: inputs differ from the session's ({', '.join(differing(rec.get('inputs'), inputs)) or 'digest'})")
    if problems and not FORCE_RESUME:
        sys.exit("refusing to append to a session built from different inputs:\n  " + "\n  ".join(problems)
                 + f"\nuse a new --date, or --force-resume to append anyway (recorded in {OUT / 'session.json'})")
    for p in problems: log(f"  WARNING provenance (--force-resume): {p}")
    return problems


def build(lanes, arms):
    lane_set = sorted({"A", "B"} | ({"C"} & set(lanes)))
    source = source_state()
    if source["commit"] is None: log(f"  WARNING {SRC} is not a git work tree: the build inputs carry no commit or diff digest")
    sdk_versions = {lane: netcore_sdk_version(lane) for lane in lane_set}
    log(f"provenance: source {source['commit']} dirty {source['dirty']} ({source['dirtyDigest']}), sdk {source['sdk']}, "
        f"NETCoreSdkVersion {sdk_versions}")
    targets = [(arm, lane) for arm in checked_arms(arms) if arm == spec(arm)["build"] for lane in lane_set]
    planned = {provenance_key(arm, lane): build_inputs(arm, lane, source, sdk_versions) for arm, lane in targets}
    forced = check_session_provenance(planned)
    earlier_checks = {(arm, lane): (arm_dir(arm) / f"arm-check-{lane}.json").read_text()
                      for arm in checked_arms(arms) for lane in lane_set if (arm_dir(arm) / f"arm-check-{lane}.json").exists()}
    for arm in checked_arms(arms):
        s = spec(arm)
        for lane in lane_set:
            if arm == s["build"]:
                inputs, digest = planned[provenance_key(arm, lane)]
                build_one(arm, lane, inputs, digest)
                copy_deps(arm, lane)
            log(f"  arm check {arm} lane {lane}: {arm_check(arm, lane)}")
    subprocess.run(["dotnet", "build-server", "shutdown"], env=ENV, capture_output=True)
    for line in mvid_warnings(arms, lane_set): log("  WARNING " + line)
    stored = SESSION.get("provenance") or {}
    for arm, lane in targets:  # a kept binary must also be the one the session's earlier runs used
        rec, prev = PROVENANCE[(arm, lane)], stored.get(provenance_key(arm, lane))
        if prev is not None and prev.get("outputDigest") != rec["outputDigest"]:
            problem = f"{arm} lane {lane}: output hashes differ from the session's ({prev.get('id')} -> {rec['id']})"
            if not FORCE_RESUME:
                sys.exit(problem + "; use a new --date, or --force-resume")
            log(f"  WARNING provenance (--force-resume): {problem}")
            forced.append(problem)
    if forced:
        # The arm checks the runs up to this boundary were verified against, kept for verify_arms (one directory per revision).
        archive = f"forced-{len(SESSION.get('provenanceForced') or [])}"
        for (arm, lane), text in earlier_checks.items():
            (arm_dir(arm) / archive).mkdir(parents=True, exist_ok=True)
            (arm_dir(arm) / archive / f"arm-check-{lane}.json").write_text(text)
        SESSION.setdefault("provenanceForced", []).append({"at": time.strftime("%Y-%m-%dT%H:%M:%S"), "problems": forced,
                                                           "throughRun": len(ENTRIES), "previous": stored,
                                                           "armChecks": archive if earlier_checks else None})
    SESSION["source"] = dict(source, netCoreSdkVersion=sdk_versions)
    SESSION["provenance"] = dict(stored, **{provenance_key(a, l): {k: PROVENANCE[(a, l)][k] for k in ("id", "inputDigest", "outputDigest", "inputs")}
                                            for a, l in targets})
    save_session()


def build_one(arm, lane, inputs, digest):
    """Builds one arm and lane, or keeps its DLL when the recorded inputs match; writes or checks the provenance file."""
    path, recorded = provenance_path(arm, lane), None
    if path.exists(): recorded = json.loads(path.read_text())
    keep = False
    if dll(arm, lane).exists():
        if recorded is not None and "runtimeAssets" not in (recorded.get("outputs") or {}):
            log(f"  {arm} {PROJECTS[lane]}: provenance predates runtime asset hashing; rebuilding")
        elif recorded is not None and recorded.get("inputDigest") == digest: keep = True
        elif FORCE_REUSE:
            keep = True
            why = "no provenance record" if recorded is None else "inputs differ: " + ", ".join(differing(recorded.get("inputs"), inputs))
            log(f"  WARNING {arm} {PROJECTS[lane]}: kept by --force-reuse ({why})")
        else:
            why = "no provenance record" if recorded is None else "inputs differ: " + ", ".join(differing(recorded.get("inputs"), inputs))
            log(f"  {arm} {PROJECTS[lane]}: present but not reusable ({why}); rebuilding")
    if keep:
        outputs, out_digest = output_hashes(arm, lane)
        if recorded is not None and recorded.get("outputDigest") != out_digest:
            changed = [path for group in ("dlls", "runtimeAssets")
                       for path in differing(recorded["outputs"].get(group), outputs[group])]
            sys.exit(f"{arm} {PROJECTS[lane]}: output hashes differ from {path} ({', '.join(changed[:5]) or 'deps/runtimeconfig'}); "
                     f"refusing to reuse it. Remove {arm_dir(arm)} to rebuild")
        log(f"build {arm} {PROJECTS[lane]}: present, kept")
        if recorded is None or recorded.get("inputDigest") != digest:  # forced: the record says what is known
            recorded = dict(recorded or {"inputs": None, "inputDigest": None}, outputs=outputs, outputDigest=out_digest,
                            forcedReuse={"at": time.strftime("%Y-%m-%dT%H:%M:%S"), "currentInputs": inputs, "currentInputDigest": digest})
            recorded["id"] = provenance_id(recorded["inputDigest"], out_digest)
            path.write_text(json.dumps(recorded, indent=2))
        PROVENANCE[(arm, lane)] = recorded
        log(f"  provenance {arm} lane {lane}: {recorded['id']} (kept)")
        return
    log(f"build {arm} {PROJECTS[lane]}")
    cmd = ["dotnet", "build", PROJECTS[lane], *build_properties(arm), "--artifacts-path", str(arm_dir(arm))]
    arm_dir(arm).mkdir(parents=True, exist_ok=True)
    with open(arm_dir(arm) / f"build-{lane}.log", "w") as console:
        code = subprocess.run(cmd, cwd=SRC, env=ENV, stdout=console, stderr=subprocess.STDOUT).returncode
    if code != 0: sys.exit(f"build of {arm} {PROJECTS[lane]} failed; see {arm_dir(arm)}/build-{lane}.log")
    outputs, out_digest = output_hashes(arm, lane)
    rec = {"arm": arm, "lane": lane, "builtAt": time.strftime("%Y-%m-%dT%H:%M:%S"), "inputs": inputs, "inputDigest": digest,
           "outputs": outputs, "outputDigest": out_digest, "id": provenance_id(digest, out_digest)}
    path.write_text(json.dumps(rec, indent=2))
    PROVENANCE[(arm, lane)] = rec
    log(f"  provenance {arm} lane {lane}: {rec['id']} ({len(outputs['dlls'])} DLLs hashed)")


VERSION = re.compile(r"(\d+)\.(\d+)\.(\d+)")


def realized_runtime(lane, path):
    """(runtime description, version) of a finished run, from what the process itself reported: lane A
    environment.json, lane B report.runtime, lane C BenchmarkDotNet's HostEnvironmentInfo.RuntimeVersion."""
    desc = None
    try:
        p = Path(path)
        if lane == "A" and (p / "environment.json").exists(): desc = json.loads((p / "environment.json").read_text()).get("runtime")
        elif lane == "B":
            report = json.loads(p.read_text())["report"] if p.is_file() else analyze.partial_report(p)
            desc = (report or {}).get("runtime")
        elif lane == "C":
            for f in sorted(p.glob("BenchmarkDotNet.Artifacts/results/*-report-full.json")):
                desc = (json.loads(f.read_text()).get("HostEnvironmentInfo") or {}).get("RuntimeVersion"); break
    except (OSError, ValueError, KeyError, TypeError):
        desc = None
    return desc, runtime_version(desc)


def runtime_version(desc):
    """"11.0.0" from ".NET 11.0.0 (11.0.0, 11.0.26.53018)" or ".NET 10.0.15"; None when there is none."""
    m = VERSION.search(desc or "")
    return ".".join(m.groups()) if m else None


def run_identity(arm, lane, path):
    """What a runs.jsonl line records about the binaries and the runtime that produced it."""
    desc, version = realized_runtime(lane, path)
    rec = PROVENANCE.get((spec(arm)["build"], lane))
    return {"provenance": rec["id"] if rec else None, "runtime": desc, "runtimeVersion": version}


def mvid_warnings(arms, lanes):
    out = []
    for a, b in COMPARISON_PAIRS:
        if a not in arms or b not in arms: continue
        for lane in lanes:
            ca, cb = BUILD_CHECKS.get((a, lane)) or BUILD_CHECKS.get((spec(a)["build"], lane)), \
                BUILD_CHECKS.get((b, lane)) or BUILD_CHECKS.get((spec(b)["build"], lane))
            if ca is None or cb is None: continue
            for name, x, y in third_party_mvid_diffs(ca, cb):
                out.append(f"{a} vs {b} lane {lane}: third-party {name} differs ({x} / {y}); the comparison includes the client binary")
    return out


# ---------- schedule ----------
def latin_rows(items, rows, rng):
    """`rows` rows of a random Latin square over `items` (each row a permutation; no item twice in one position)."""
    n = len(items)
    r, c, sym = list(range(n)), list(range(n)), list(items)
    rng.shuffle(r); rng.shuffle(c); rng.shuffle(sym)
    return [[sym[(r[i] + c[j]) % n] for j in range(n)] for i in range(min(rows, n))] + \
        ([] if rows <= n else latin_rows(items, rows - n, rng))


def pair_imbalance(rows, pairs=COMPARISON_PAIRS):
    """Sum over the pairs present of |rounds where a runs before b - rounds where b runs before a|."""
    total = 0
    for a, b in pairs:
        if not rows or a not in rows[0] or b not in rows[0]: continue
        before = sum(1 for row in rows if row.index(a) < row.index(b))
        total += abs(2 * before - len(rows))
    return total


def best_schedule(seed, key, items, rounds=ROUNDS, tries=SCHEDULE_TRIES):
    """Best of `tries` random Latin squares (first found wins ties), deterministic in (seed, key, items)."""
    rng = random.Random(f"{seed}|{key}|schedule")
    best, score = None, None
    for _ in range(tries):
        rows = latin_rows(items, rounds, rng)
        s = pair_imbalance(rows)
        if score is None or s < score: best, score = rows, s
    return best


def legacy_round_orders(seed, lane, t, rate, rounds=ROUNDS):
    """The round orders of the 2026-12-09 session (one seeded shuffle per round), kept to re-derive matrix.log."""
    rng = random.Random(f"{seed}|{lane}|{t}|{rate}")
    out = []
    for _ in range(rounds):
        order = list(ARMS); rng.shuffle(order); out.append(order)
    return out


def schedule_for(lane, t, rate, seed, arms):
    """The round orders of a lane, transport and rate: read from session.json, or built from the seed and stored."""
    key = f"{lane}|{t}|{rate}"
    stored = SESSION.setdefault("schedules", {}).get(key)
    if stored is not None: return stored
    rows = best_schedule(seed, key, list(arms))
    SESSION["schedules"][key] = rows
    save_session()
    return rows


# ---------- lane B decisions ----------
def disturbance(summary):
    """Reasons a lane B run is flagged (B2 rule plus the Postgres cause signals); [] when clean."""
    if not summary: return []
    why = []
    s2c = summary.get("s2cP99")
    if s2c is not None and s2c > S2C_P99_MS: why.append(f"s2c p99 {s2c:.1f} ms > {S2C_P99_MS:g}")
    if (summary.get("dropped") or 0) > 0: why.append(f"{summary['dropped']} dropped before commit")
    if (summary.get("checkpointsInWindow") or 0) > 0: why.append("checkpoint in window")
    if summary.get("disturbed"): why.append(f"postgres: {summary.get('disturbedReason') or 'disturbed'}")
    if summary.get("stallFlag"): why.append("stall flag")
    return why


def classify(lane, summary):
    """(status, flags): complete | disturbed | incomplete."""
    if summary is None: return "incomplete", []
    if lane != "B": return "complete", []
    if summary.get("screen") is None: return "incomplete", []
    flags = disturbance(summary)
    return ("disturbed" if flags else "complete"), flags


def decide(status, attempt, attempts=ATTEMPTS):
    """"final" when the cell is finished (complete, or out of attempts), else "retry" (deferred to the end of the round)."""
    return "final" if status == "complete" or attempt >= attempts else "retry"


def step_down_trigger(entries, t, rate, needed=STEPDOWN_FAILURES):
    """Reference capacity failures in eligible round attempts, counted once per scheduled cell."""
    hits = []
    seen = set()
    for e in entries:
        overload = e.get("status") == "incomplete" and (e.get("workload") or {}).get("kind") == "overload"
        if (e.get("lane") != "B" or e.get("transport") != t or e.get("rate") != rate or e.get("arm") not in REFERENCE_ARMS
                or e.get("phase") != "round" or (e.get("status") not in ("complete", "disturbed") and not overload)
                or not (e.get("gate") or {}).get("clean") or e["key"] in seen):
            continue
        outcome = e.get("raw") or {}
        if outcome.get("disturbed") or outcome.get("checkpointsInWindow"):
            continue
        if overload or outcome.get("screen") is False or outcome.get("durableScreen") is False or (outcome.get("dropped") or 0) > 0:
            hits.append(e)
            seen.add(e["key"])
    return hits[:needed] if len(hits) >= needed else None


def gate_decision(value, history, factor=GATE_FACTOR, window=GATE_WINDOW, minimum=GATE_MIN):
    """(clean, median): clean when there is no baseline yet or value <= factor x the rolling clean median."""
    recent = history[-window:]
    if len(recent) < minimum: return True, None
    median = statistics.median(recent)
    return value <= factor * median, median


def gate(probe=None, history=None, sleep=time.sleep, clock=time.monotonic, limit=GATE_LIMIT_S, pause=GATE_PAUSE_S):
    """Probe until clean or `limit` seconds passed; returns {"value", "median", "clean", "waitedS", "probes"}."""
    probe = probe or gate_probe
    history = GATE_HISTORY if history is None else history
    started, n = clock(), 0
    while True:
        value = probe(); n += 1
        if not math.isfinite(value) or value <= 0:
            raise ValueError(f"invalid fsync probe: {value}")
        clean, median = gate_decision(value, history)
        waited = round(clock() - started, 1)
        if clean or waited >= limit:
            return {"value": value, "median": median, "clean": clean, "waitedS": waited, "probes": n}
        sleep(pause)


GATE_SQL = "\n".join(["\\set ON_ERROR_STOP on", "CREATE TABLE IF NOT EXISTS matrix_gate (id bigint);", "TRUNCATE matrix_gate;",
                      "SELECT extract(epoch FROM clock_timestamp()) AS t0 \\gset"]
                     + ["INSERT INTO matrix_gate VALUES (1);"] * GATE_COMMITS
                     + [f"SELECT round(((extract(epoch FROM clock_timestamp()) - :t0) * 1000 / {GATE_COMMITS})::numeric, 4);", ""])


def gate_probe():
    """ms per single-row autocommit INSERT (one WAL flush each), over GATE_COMMITS commits in the Postgres container."""
    out = subprocess.run(["docker", "exec", "-i", CONTAINERS[0], "psql", "-q", "-At", "-U", "postgres"],
                         input=GATE_SQL, capture_output=True, text=True, timeout=300)
    lines = [l for l in out.stdout.splitlines() if l.strip()]
    if out.returncode != 0 or not lines: raise RuntimeError(f"gate probe failed: {out.stderr[-300:]}")
    return float(lines[-1])


# ---------- runs ----------
def process_state(pid, proc="/proc"):
    """The state letter of /proc/<pid>/stat (R, S, D, Z, ...), or None when the process is gone. The command name in
    parentheses may hold spaces and parentheses, so the state is the first field after the last ')'."""
    try:
        text = Path(proc, str(pid), "stat").read_text()
    except OSError:
        return None
    rest = text[text.rfind(")") + 1:].split()
    return rest[0] if rest else None


def live_dotnet(pgrep_output, proc="/proc"):
    """The lines of `pgrep -af dotnet` whose process still runs: zombies ("[dotnet] <defunct>": exited, not reaped yet,
    for example build nodes right after a build) and processes that are already gone are dropped."""
    out = []
    for line in pgrep_output.splitlines():
        pid = line.split(maxsplit=1)[0] if line.strip() else ""
        if not pid.isdigit(): continue
        state = process_state(pid, proc)
        if state not in (None, "Z", "X"): out.append(line)  # X: dead, being torn down
    return out


def preflight():
    others = live_dotnet(subprocess.run(["pgrep", "-af", "dotnet"], capture_output=True, text=True).stdout)
    if others: sys.exit("another dotnet process runs; stop it first:\n" + "\n".join(others))
    for c in CONTAINERS:
        state = subprocess.run(["docker", "inspect", "-f", "{{.State.Running}}", c], capture_output=True, text=True).stdout.strip()
        if state != "true": sys.exit(f"container {c} is not running; start the Stage 1 services first")


def key_of(lane, t, rate, phase, slot, arm):
    return f"{lane}|{t}|{rate}|{phase}|{slot}|{arm}"


def summarize_a(out, row):
    """Medians over the five samples of the batch-100 rows (per message) and, when present, the batch-1 rows (B8)."""
    rows = json.loads((out / "samples.json").read_text())
    rows = [r for r in rows if r["Library"] == row and r["PayloadBytes"] == 8192]
    b100 = [r for r in rows if r["BatchSize"] == 100]
    if len(b100) != 5: return None
    s = {"allocBytesPerMsg": statistics.median(r["AllocatedBytesPerOperation"] / 100 for r in b100),
         "messagesPerSecond": statistics.median(r["MessagesPerSecond"] for r in b100),
         "cpuMicrosecondsPerMsg": statistics.median(r["CpuMicrosecondsPerOperation"] / 100 for r in b100),
         "samples": [r["AllocatedBytesPerOperation"] / 100 for r in b100],
         "cpuSamples": [r["CpuMicrosecondsPerOperation"] / 100 for r in b100],
         "rateSamples": [r["MessagesPerSecond"] for r in b100],
         "meanMsSamples": [r.get("MeanMilliseconds") for r in b100]}
    b1 = [r for r in rows if r["BatchSize"] == 1]
    if len(b1) == 5:
        s.update(b1AllocBytesPerMsg=statistics.median(r["AllocatedBytesPerOperation"] for r in b1),
                 b1CpuMicrosecondsPerMsg=statistics.median(r["CpuMicrosecondsPerOperation"] for r in b1),
                 b1MessagesPerSecond=statistics.median(r["MessagesPerSecond"] for r in b1),
                 b1RoundTripMs=statistics.median(r["MeanMilliseconds"] for r in b1),
                 b1P95Ms=statistics.median(r["P95Milliseconds"] for r in b1),
                 b1Samples={"alloc": [r["AllocatedBytesPerOperation"] for r in b1],
                            "cpu": [r["CpuMicrosecondsPerOperation"] for r in b1],
                            "roundTripMs": [r["MeanMilliseconds"] for r in b1]})
    return s


def inbox_mean_group(data):
    if data.get("inboxMeanGroup") is not None: return data["inboxMeanGroup"]
    h = data.get("inboxGroupHistogram") or []
    n = sum(g.get("count", 0) for g in h)
    return sum(g.get("size", 0) * g.get("count", 0) for g in h) / n if n else None


def summarize_b(data):
    """The lane B summary of one report: the screen, the metrics and the disturbance evidence (B2)."""
    disk, gc, cpu = data.get("postgresDisk") or {}, data.get("gc") or {}, data.get("cpu") or {}
    half = lambda h: ((data.get(h) or {}).get("entryLatencyByCommitCohort") or {}).get("p99")
    stall = data.get("stall") or {}
    return {"screen": data.get("sustainableScreen"), "admitted": data.get("admittedMessages"),
            "rate": data.get("firstBusinessHandlerMessagesPerSecond"),
            "p99": (data.get("producerCommitToFirstHandlerMs") or {}).get("p99"),
            "s2cP99": (data.get("scheduledToProducerCommitMs") or {}).get("p99"),
            "dropped": data.get("droppedBeforeCommit"),
            "gen0": gc.get("gen0"), "gen1": gc.get("gen1"), "gen2": gc.get("gen2"), "pauseMs": gc.get("pauseMs"),
            "cpuMicrosecondsPerMsg": cpu.get("cpuMicrosecondsPerMessage"), "allocBytesPerMsg": cpu.get("allocatedBytesPerMessage"),
            "checkpointsInWindow": disk.get("checkpointsInWindow"), "disturbed": disk.get("disturbed"),
            "disturbedReason": disk.get("disturbedReason"),
            "msPerWalSync": disk.get("msPerWalSync"), "walSyncs": disk.get("walSyncs"), "walSyncMs": disk.get("walSyncMs"),
            "commits": disk.get("commits"),
            "p99FirstHalf": half("measuredFirstHalf"), "p99SecondHalf": half("measuredSecondHalf"),
            "backlogSlopeFirstHalf": data.get("committedToEntryBacklogSlopeInFirstHalf"),
            "backlogSlopeSecondHalf": data.get("committedToEntryBacklogSlopeInSecondHalf"),
            "inboxMeanGroup": inbox_mean_group(data), "commitsPerMessage": data.get("commitsPerMessage"),
            "stallFlag": data.get("stallFlag"),
            "stall": {k: v for k, v in stall.items() if not isinstance(v, (list, dict))} or None,
            "pools": ((data.get("boxPools") or {}).get("delta") or {}).get("pools"),
            # review finding 4: a ratio of cumulative WAL sync time to load time (walSyncTimeShare before the rename)
            "walSyncTimeRatio": disk["walSyncTimeRatio"] if "walSyncTimeRatio" in disk else disk.get("walSyncTimeShare"),
            # review finding 2: the durable capacity gate, beside the handler-entry screen (None on older reports)
            "durableScreen": data.get("durableScreen"), "durableScreenReasons": data.get("durableScreenReasons"),
            "durableScreenStatus": data.get("durableScreenStatus"),
            "sustainableScreenReasons": data.get("sustainableScreenReasons"),
            "durableP99": (data.get("scheduledToBusinessCommitMs") or {}).get("p99"),
            "settlementP99": (data.get("scheduledToSettlementMs") or {}).get("p99"),
            "windowBusinessCommits": data.get("windowBusinessCommits"), "windowSettlements": data.get("windowSettlements"),
            "durableScreenBudgetMs": data.get("durableScreenBudgetMs"),
            # review finding 4: what the CPU/alloc window covers; absent = load+drain+verification (analyze.LEGACY_SCOPE)
            "measurementScope": data.get("measurementScope")}


def producer_queue(rate, batch=PRODUCER_BATCH, seconds=QUEUE_SECONDS):
    """Producer queue groups holding `seconds` of offered load, so the screen's stall tolerance does not depend on the rate."""
    return max(1, round(rate * seconds / batch))


def lane_b_command(arm, broker, rate, report):
    cmd = ["timeout", "2400", "dotnet", str(dll(arm, "B")),
           "--broker", broker, "--codec", "json", "--bytes", "8192", "--messages", "20000", "--warmup", "500",
           "--consumers", "8", "--inbox-batch", "16", "--concurrent-batches", "4", "--producer-batch", str(PRODUCER_BATCH),
           "--producers", "4", "--producer-queue", str(producer_queue(rate)),
           "--offered-rate", str(rate), "--p99-budget-ms", str(BUDGET_MS), "--publish-parallelism", "16",
           "--batch-publish", "0", "--run-timeout-seconds", "1800", "--drain-timeout-seconds", "1800", "--output", str(report)]
    if LINGER_MS > 0: cmd[-2:-2] = ["--inbox-linger-ms", str(LINGER_MS)]
    return cmd


def start_hostprobe(csv_path):
    if not HOSTPROBE: return None
    (OUT / "probe").mkdir(parents=True, exist_ok=True)
    return subprocess.Popen([sys.executable, str(HERE / "hostprobe.py"), "--out", str(csv_path), "--probe-dir", str(OUT / "probe")],
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def stop_hostprobe(proc, csv_path):
    if proc is None: return None
    proc.terminate()
    try: proc.wait(timeout=10)
    except subprocess.TimeoutExpired: proc.kill()
    try:
        sys.path.insert(0, str(HERE))
        import hostprobe
        return hostprobe.summarize(csv_path)
    except Exception as e:
        log(f"    host probe unreadable: {e}"); return None


def run_once(lane, t, rate, phase, slot, arm, attempt, seq):
    """One process run; returns (status, summary, exit code, path, seconds, flags)."""
    row, broker, _ = TRANSPORTS[t]
    env = run_env(arm, OUTBOX_BENCHMARK_SOURCE_COMMIT=f"{COMMIT} arm={arm}")
    probe = host_csv = None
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
        cmd = lane_b_command(arm, broker, rate, report)
        console = report.with_suffix(".console.log")
        host_csv = report.with_suffix(".host.csv")
        probe = start_hostprobe(host_csv)
    started = time.time()
    with open(console, "w") as f:
        code = subprocess.run(cmd, cwd=out, env=env, stdout=f, stderr=subprocess.STDOUT).returncode
    host = stop_hostprobe(probe, host_csv)
    summary, arm_data = None, None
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
        build_check = BUILD_CHECKS.get((spec(arm)["build"], lane))
        verify_arm(arm, arm_data or {}, expected_pooled=pooled_total(build_check) if build_check else None)  # a mismatch stops the session
        if host is not None: summary["host"] = host
    status, flags = classify(lane, summary)
    return status, summary, code, str(out if lane == "A" else report), round(time.time() - started), flags


def pre_run(lane, gate_limit=GATE_LIMIT_S):
    """Lane B: CHECKPOINT, the gap, then the fsync gate. Returns the gate record (None for lane A)."""
    if lane != "B": return None
    try:
        subprocess.run(["docker", "exec", CONTAINERS[0], "psql", "-U", "postgres", "-c", "CHECKPOINT"],
                       capture_output=True, check=True, timeout=300)
        time.sleep(GAP_S)
        g = gate(limit=gate_limit)
    except Exception as e:
        log(f"    gate probe failed: {e}")
        return {"value": None, "median": None, "clean": False, "waitedS": 0, "probes": 0, "error": str(e)}
    log(f"    gate {g['value']} ms/commit (clean median {g['median']}), {'clean' if g['clean'] else 'NOT clean'} after {g['waitedS']} s")
    return g


def attempt(lane, t, rate, phase, slot, arm, gate_limit=GATE_LIMIT_S, attempts=ATTEMPTS):
    """One attempt of a cell. Returns "done" (finished now or earlier) or "retry"."""
    key = key_of(lane, t, rate, phase, slot, arm)
    if key in DONE: return "done"
    if DRY:
        log(f"  [dry] {key}"); DONE[key] = {"summary": {"screen": True}}; return "done"
    n = ATTEMPTED.get(key, 0) + 1
    check_stop(); preflight()
    g = pre_run(lane, gate_limit)
    seq = len(ENTRIES) + 1
    status, summary, code, path, seconds, flags = run_once(lane, t, rate, phase, slot, arm, n, seq)
    workload = None
    if lane == "B" and status == "incomplete" and summary is None:
        workload = analyze.incomplete_outcome(code, analyze.partial_report(path))
        flags = [*flags, f"{workload['kind']}: {workload['reason']}"]
    if lane == "B" and not (g or {}).get("clean"):
        if status == "complete": status = "disturbed"
        flags = [*flags, "pre-run fsync gate not clean"]
    final = decide(status, n, attempts) == "final"
    entry = {"key": key, "lane": lane, "transport": t, "rate": rate, "phase": phase, "slot": slot, "arm": arm,
             "build": spec(arm)["build"], "attempt": n, "status": status, "flags": flags, "gate": g, "final": final,
             "exit": code, "path": path, "seconds": seconds, **run_identity(arm, lane, path),
             "summary": summary if status == "complete" else None, "raw": summary}
    if workload is not None: entry["workload"] = workload
    record(entry); ATTEMPTED[key] = n
    if g and g.get("value") is not None and g.get("clean") and status == "complete": GATE_HISTORY.append(g["value"])
    brief = {k: summary.get(k) for k in ("allocBytesPerMsg", "cpuMicrosecondsPerMsg", "p99", "s2cP99", "screen", "gen0")} if summary else None
    log(f"  {lane} {t} @{rate} {phase}{slot} {arm} attempt {n}: exit {code}, {status}{' ' + str(flags) if flags else ''}, {brief}")
    if final:
        DONE[key] = entry
        if status != "complete": log(f"  {key}: inconclusive after {attempts} attempts")
        return "done"
    return "retry"


def cell(lane, t, rate, phase, slot, arm):
    """A cell run to completion now (warm-up, soak): attempts back to back. Returns the summary or None."""
    while attempt(lane, t, rate, phase, slot, arm) == "retry": pass
    return DONE[key_of(lane, t, rate, phase, slot, arm)].get("summary")


def check_step_down(lane, t, rate):
    if lane != "B" or DRY: return
    hits = step_down_trigger(ENTRIES, t, rate)
    if not hits: return
    downs = SESSION.setdefault("stepDowns", [])
    if not any(d["transport"] == t and d["fromRate"] == rate for d in downs):
        downs.append({"transport": t, "fromRate": rate, "toRate": rate - STEP, "at": time.strftime("%Y-%m-%dT%H:%M:%S"),
                      "criterion": f"{STEPDOWN_FAILURES} reference capacity failures in eligible cells with a clean fsync gate",
                      "trigger": [{"key": e["key"], "path": e["path"], "attempt": e["attempt"], "gate": e["gate"],
                                   "p99": raw.get("p99"), "s2cP99": raw.get("s2cP99"), "rate": raw.get("rate"),
                                   "dropped": raw.get("dropped"), "screen": raw.get("screen"),
                                   "durableScreen": raw.get("durableScreen"), "workload": e.get("workload")}
                                  for e in hits for raw in [e.get("raw") or {}]]})
        save_session()
    raise StepDown(f"{REFERENCE} fails the screen at {rate} on {len(hits)} clean attempts ({', '.join(e['key'] for e in hits)})")


def record_rate_search(t, outcome):
    """session.json rateSearch[t]: the lane B rate whose rounds finished, or that none did down to the floor (P1a). The
    analysis also rejects every rate in stepDowns, so a session stopped between a step-down and the next rate's first
    round (no rateSearch entry yet) has no decision rate rather than the rejected one."""
    if DRY: return
    SESSION.setdefault("rateSearch", {})[t] = dict(outcome, at=time.strftime("%Y-%m-%dT%H:%M:%S"))
    save_session()


def run_round(lane, t, rate, r, order, gate_limit=GATE_LIMIT_S):
    """One round: every arm once in order, then the deferred (flagged or incomplete) cells again, behind the gate."""
    deferred = []
    for arm in order:
        if attempt(lane, t, rate, "round", r, arm, gate_limit) == "retry": deferred.append(arm)
        check_step_down(lane, t, rate)
    while deferred:
        arm = deferred.pop(0)
        log(f"  retry {lane} {t} @{rate} round{r} {arm} (deferred to the end of the round)")
        if attempt(lane, t, rate, "round", r, arm, gate_limit) == "retry": deferred.append(arm)
        check_step_down(lane, t, rate)


def lane_rounds(lane, t, rate, seed, arms):
    """Warm-up and the rounds. Lane B raises StepDown on capacity evidence (step_down_trigger)."""
    log(f"== lane {lane} {t}" + (f" at {rate} messages/s" if lane == "B" else ""))
    cell(lane, t, rate, "warmup", 0, REFERENCE)
    for r, order in enumerate(schedule_for(lane, t, rate, seed, arms), 1):
        log(f"  round {r} order {order} (seed {seed})")
        run_round(lane, t, rate, r, order)


def soak(t, n):
    """--soak: the reference arm n times back to back in lane B, no step-down, the gate only measured (B22, N3)."""
    rate = TRANSPORTS[t][2]
    log(f"== soak lane B {t} at {rate} messages/s, {n} runs of {REFERENCE}")
    for i in range(1, n + 1):
        key = key_of("B", t, rate, "soak", i, REFERENCE)
        if key in DONE: continue
        if DRY: log(f"  [dry] {key}"); continue
        attempt("B", t, rate, "soak", i, REFERENCE, gate_limit=0, attempts=1)


def lane_c(seed, arms):
    arms = [a for a in arms if a not in REFERENCE_ARMS[1:]]
    stored = SESSION.setdefault("schedules", {}).get("C")
    if stored is None:
        rng = random.Random(f"{seed}|C")
        stored = list(arms); rng.shuffle(stored)
        SESSION["schedules"]["C"] = stored; save_session()
    log(f"== lane C order {stored} (seed {seed})")
    for arm in stored:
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
                                  cwd=out, env=run_env(arm), stdout=f, stderr=subprocess.STDOUT).returncode
        entry = {"key": key, "lane": "C", "arm": arm, "build": spec(arm)["build"], "attempt": 1,
                 "status": "complete" if code == 0 else "incomplete",
                 "final": True, "exit": code, "path": str(out), "seconds": round(time.time() - started), **run_identity(arm, "C", out)}
        record(entry); DONE[key] = entry
        log(f"  C {arm}: exit {code}, {entry['seconds']} s")


def load_state(seed_arg, options):
    """Reads runs.jsonl and session.json. Returns the seed. Exits when the session's options differ from the stored ones."""
    global SESSION
    if (OUT / "runs.jsonl").exists():
        for line in (OUT / "runs.jsonl").read_text().splitlines():
            if not line.strip(): continue
            e = json.loads(line)
            ENTRIES.append(e)
            ATTEMPTED[e["key"]] = max(ATTEMPTED.get(e["key"], 0), e["attempt"])
            if e["final"]: DONE[e["key"]] = e
            g = e.get("gate") or {}
            if g.get("value") is not None and g.get("clean") and e.get("status") == "complete": GATE_HISTORY.append(g["value"])
    state = OUT / "session.json"
    if state.exists():
        SESSION = json.loads(state.read_text())
        stored = SESSION.get("options")
        if stored is not None and stored != options:
            sys.exit(f"session options differ from {state}: stored {stored}, given {options}; use a new --date")
        SESSION.setdefault("options", options)
        return SESSION["seed"]
    seed = seed_arg if seed_arg is not None else random.SystemRandom().randrange(1 << 31)
    SESSION = {"seed": seed, "commit": COMMIT, "started": time.strftime("%Y-%m-%dT%H:%M:%S"), "options": options,
               "schedules": {}, "stepDowns": [], "provenance": {}}
    save_session()
    return seed


def main(argv=None):
    global OUT, SRC, COMMIT, DRY, NULL_SESSION, EXTRA_ENV, LINGER_MS, HOSTPROBE, FORCE_REUSE, FORCE_RESUME
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--date", default=time.strftime("%Y-%m-%d"))
    p.add_argument("--out", help="session directory (default ~/net11-runs/<date>)")
    p.add_argument("--src", default=str(HOME / "net11-src"))
    p.add_argument("--commit", default="unknown", help="source commit recorded with every run")
    p.add_argument("--lanes", default="A,B,C")
    p.add_argument("--transports", default=",".join(TRANSPORTS))
    p.add_argument("--arms", default="default", help="comma-separated arm labels (default: the seven arms and n10-shared#2)")
    p.add_argument("--null-session", action="store_true", help="every arm label runs the reference build")
    p.add_argument("--env", action="append", default=[], metavar="KEY=VALUE", help="extra environment for every run")
    p.add_argument("--inbox-linger-ms", type=int, default=0, help="lane B --inbox-linger-ms (0: not passed)")
    p.add_argument("--soak", type=int, default=0, metavar="N", help="lane B only: N back-to-back reference runs per transport")
    p.add_argument("--no-hostprobe", action="store_true")
    p.add_argument("--seed", type=int)
    p.add_argument("--dry-run", action="store_true")
    p.add_argument("--build-only", action="store_true")
    p.add_argument("--force-reuse", action="store_true", help="keep an existing DLL whose recorded build inputs differ from the "
                   "current source or that has no provenance record (logged, and recorded in its provenance file)")
    p.add_argument("--force-resume", action="store_true", help="append to a session whose stored provenance differs from the "
                   "current build (logged, and recorded in session.json)")
    a = p.parse_args(argv)
    OUT = Path(a.out).expanduser() if a.out else HOME / "net11-runs" / a.date
    SRC, COMMIT, DRY = Path(a.src).expanduser(), a.commit, a.dry_run
    NULL_SESSION, LINGER_MS, HOSTPROBE = a.null_session, a.inbox_linger_ms, not a.no_hostprobe
    FORCE_REUSE, FORCE_RESUME = a.force_reuse, a.force_resume
    PROVENANCE.clear()
    try:
        arms, EXTRA_ENV = parse_arms(a.arms), parse_env(a.env)
    except ValueError as e:
        p.error(str(e))
    lanes, transports = a.lanes.split(","), a.transports.split(",")
    if a.soak: lanes = ["B"]
    options = {"arms": arms, "nullSession": NULL_SESSION, "env": EXTRA_ENV, "inboxLingerMs": LINGER_MS, "soak": a.soak}
    if not DRY: OUT.mkdir(parents=True, exist_ok=True)
    seed = load_state(a.seed if a.seed is not None else (12345 if DRY else None), options)
    log(f"session {OUT}, seed {seed}, lanes {lanes}, transports {transports}, arms {arms}, null {NULL_SESSION}, "
        f"env {EXTRA_ENV}, linger {LINGER_MS}, src {SRC}, commit {COMMIT}")
    if DRY:
        log(f"[dry] build: {checked_arms(arms)} x {len({'A', 'B'} | ({'C'} & set(lanes)))} projects into {OUT}/arms/<arm>, then --arm-check each")
    else:
        build(lanes, arms)
        if a.build_only: log("build and arm check done"); return
    if a.soak:
        for t in transports: soak(t, a.soak)
        log("soak done"); return
    for t in transports:
        if "A" in lanes: lane_rounds("A", t, TRANSPORTS[t][2], seed, arms)
        if "B" in lanes:
            rate = TRANSPORTS[t][2]
            while True:
                try:
                    lane_rounds("B", t, rate, seed, arms)
                    record_rate_search(t, {"rate": rate, "outcome": "accepted"}); break
                except StepDown as e:
                    log(f"  {e}; stepping down by {STEP}"); rate -= STEP
                    if rate < FLOOR:
                        log(f"  lane B {t}: no sustained rate at or above {FLOOR}; inconclusive")
                        record_rate_search(t, {"rate": None, "outcome": "no sustained rate", "floor": FLOOR}); break
    if "C" in lanes: lane_c(seed, arms)
    log("session done; run analyze.py " + str(OUT))


if __name__ == "__main__":
    try:
        main()
    except ArmMismatch as e:
        log(f"ARM MISMATCH, session stopped: {e}"); sys.exit(2)
