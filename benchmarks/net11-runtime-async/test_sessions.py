#!/usr/bin/env python3
"""Session-level tests of verify_arms.py and reanalyze.py on sessions written by matrix.py itself.

  cd benchmarks/net11-runtime-async && python3 -B -m unittest test_sessions -v

FakeHost stands in for dotnet, docker and pgrep (subprocess.run inside matrix.py): `dotnet build` drops a DLL file,
`--arm-check` answers with the committed snapshot's arm check of the build arm plus the B5 census fields (the framework
string follows DOTNET_ROLL_FORWARD), lane A writes samples.json, arm.json and environment.json, lane B writes a report,
lane C copies the snapshot's BenchmarkDotNet reports. matrix.main() then runs the real schedule, deferral, step-down,
soak, null-session and resume logic and writes session.json, runs.jsonl, matrix.log and the arm checks the way a host
session does. Everything goes to a temporary directory; the snapshot is only read. No Docker, no dotnet.
"""
import copy, hashlib, io, json, random, shutil, sys, tempfile, types, unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from unittest import mock

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import analyze  # noqa: E402
import matrix  # noqa: E402
import reanalyze  # noqa: E402
import verify_arms  # noqa: E402

SNAP = HERE.parents[1] / "docs" / "performance" / "data" / "net11-runtime-async-2026-12-09"
SECTIONS = ["## 1. ", "## 2. ", "## 2b. ", "## 3. ", "## 4. ", "## 4b. ", "## 4c. ", "## 5. "]
STATE = ("DONE", "ATTEMPTED", "ENTRIES", "GATE_HISTORY", "SESSION", "BUILD_CHECKS", "DRY", "NULL_SESSION", "EXTRA_ENV",
         "LINGER_MS", "OUT", "SRC", "COMMIT", "HOSTPROBE", "PROVENANCE", "FORCE_REUSE", "FORCE_RESUME")
BASE_ALLOC = {"n10-bcl": 400.0, "n10-shared": 300.0, "n11-bcl": 380.0, "n11-shared": 290.0, "ra-all": 900.0, "ra-keep": 310.0,
              "ra-keep-pubra": 330.0}
DLL_LANE = {v: k for k, v in matrix.DLLS.items()}
PROJECT_LANE = {v: k for k, v in matrix.PROJECTS.items()}


def result(code=0, stdout="", stderr=""):
    return types.SimpleNamespace(returncode=code, stdout=stdout, stderr=stderr)


class FakeHost:
    """subprocess.run for matrix.py. screen_fail(t, rate, arm) and disturb(t, rate, arm, attempt) shape lane B;
    stop_after makes the session find OUT/STOP after that many lane runs; crash(name) makes the lane A or B run whose
    output directory or report is `name` exit 134 before it writes anything; mvid_tag changes every assembly id the
    arm checks and runs report (another build of the same arms)."""

    def __init__(self, out, screen_fail=None, disturb=None, stop_after=None, durable=True, commit="1" * 40, sdk="11.0.100",
                 diff="", schema="SELECT 1;", crash=None, mvid_tag=""):
        self.crash, self.mvid_tag = crash or (lambda name: False), mvid_tag
        self.out, self.runs, self.durable = Path(out), 0, durable
        self.commit, self.sdk, self.diff = commit, sdk, diff  # what git and the SDK report for the source directory
        self.screen_fail = screen_fail or (lambda t, rate, arm: False)
        self.disturb = disturb or (lambda t, rate, arm, attempt: False)
        self.stop_after = stop_after
        self.schema = schema

    # ----- arm checks -----
    def arm_check(self, build, lane, roll_forward):
        d = json.loads((SNAP / "arms" / build / f"arm-check-{lane}.json").read_text())
        report = d["arm"] if lane == "C" else d
        tfm, mode = matrix.ARMS[build][0], matrix.ARMS[build][1]
        for a in report["assemblies"]:
            a.update(targetFramework=f".NETCoreApp,Version=v{tfm[3:]}", mvid=f"{build}-{lane}-{a['name']}{self.mvid_tag}", stateMachineMethods=10,
                     runtimeAsyncMethods=44 if (a["name"] == "Princz.Outbox" and mode != "off") else 0, unloadableTypes=0)
            if a["name"] in matrix.HOSTS: a["runtimeAsync"] = "off"  # B19: the hosts keep their own lowering
        for m in report["pooled"]:
            if m["assembly"] in matrix.HOSTS: m["lowering"] = "stateMachine"
        report["thirdParty"] = [{"name": "NATS.Client.Core", "version": "3.3.2", "targetFramework": ".NETCoreApp,Version=v8.0",
                                 "mvid": "nats", "stateMachineMethods": 300, "runtimeAsyncMethods": 0, "unloadableTypes": 0}]
        if roll_forward: report["framework"] = ".NET 11.0.0"
        return d

    @staticmethod
    def where(dll):
        parts = Path(dll).parts
        return parts[parts.index("arms") + 1], DLL_LANE[Path(dll).stem]

    # ----- subprocess.run -----
    def run(self, cmd, **kw):
        cmd, env = [str(c) for c in cmd], kw.get("env") or {}
        if cmd[0] == "pgrep": return result(1)
        if cmd[0] == "git":
            if cmd[1:3] == ["rev-parse", "HEAD"]: return result(0, self.commit + "\n")
            if cmd[1] == "status": return result(0, " M Princz.Outbox/x.cs\n" if self.diff else "")
            if cmd[1] == "diff": return result(0, self.diff)
            return result(0, "")
        if cmd[:2] in (["dotnet", "--version"], ["dotnet", "msbuild"]): return result(0, self.sdk + "\n")
        if cmd[0] == "docker":
            if "inspect" in cmd: return result(0, "true\n")
            if kw.get("input"): return result(0, "0.5000\n")  # the fsync gate
            return result(0, "CHECKPOINT\n")
        if cmd[:2] == ["dotnet", "build"]:
            lane, artifacts = PROJECT_LANE[cmd[2]], Path(cmd[cmd.index("--artifacts-path") + 1])
            dll = artifacts / "bin" / matrix.DLLS[lane] / "release" / f"{matrix.DLLS[lane]}.dll"
            dll.parent.mkdir(parents=True, exist_ok=True)
            dll.write_bytes(b"MZ"); dll.with_name(f"{matrix.DLLS[lane]}.deps.json").write_text("{}")
            if lane == "B":
                dll.with_name("outbox.sql").write_text(self.schema)
                dll.with_name("outbox-split.sql").write_text("SELECT 2;")
            return result(0)
        if cmd[:2] == ["dotnet", "build-server"]: return result(0)
        if cmd[0] == "timeout": cmd = cmd[2:]
        rf = env.get("DOTNET_ROLL_FORWARD") == "LatestMajor"
        build, lane = self.where(cmd[1])
        if cmd[2] in ("--arm-check", "arm-check"): return result(0, json.dumps(self.arm_check(build, lane, rf)))
        self.runs += 1
        if self.stop_after is not None and self.runs >= self.stop_after: (self.out / "STOP").touch()
        label = env.get("OUTBOX_BENCHMARK_SOURCE_COMMIT", "").rpartition("arm=")[2]
        check = self.arm_check(build, lane, rf)
        if lane in "AB" and self.crash(Path(cmd[cmd.index("--output") + 1]).name): return result(134)
        if lane == "A": return self.lane_a(Path(cmd[cmd.index("--output") + 1]), build, check, env)
        if lane == "B": return self.lane_b(cmd, build, label, check, env)
        return self.lane_c(Path(cmd[cmd.index("--artifacts") + 1]), build, rf)

    def lane_a(self, out, build, check, env):
        rng = random.Random(f"{out.name}")
        rows = []
        for i in range(1, 6):
            alloc = BASE_ALLOC[build] + rng.uniform(0, 5)
            cpu = (60.0 if build.startswith("n10") else 66.0) + rng.uniform(0, 2)
            rows.append({"Library": env["OUTBOX_COMPARISON_PUBLISHERS"], "PayloadBytes": 8192, "BatchSize": 100, "SampleNumber": i,
                         "AllocatedBytesPerOperation": alloc * 100, "CpuMicrosecondsPerOperation": cpu * 100,
                         "MessagesPerSecond": 20000 + rng.uniform(0, 500), "MeanMilliseconds": 4.0, "P95Milliseconds": 5.0})
            rows.append({"Library": env["OUTBOX_COMPARISON_PUBLISHERS"], "PayloadBytes": 8192, "BatchSize": 1, "SampleNumber": i,
                         "AllocatedBytesPerOperation": alloc + 1000, "CpuMicrosecondsPerOperation": cpu + 40,
                         "MessagesPerSecond": 3000.0, "MeanMilliseconds": 0.3 + rng.uniform(0, 0.01), "P95Milliseconds": 0.4})
        (out / "samples.json").write_text(json.dumps(rows))
        (out / "arm.json").write_text(json.dumps(check))
        (out / "environment.json").write_text(json.dumps({"runtime": check["framework"], "samples": 5}))
        return result(0)

    def lane_b(self, cmd, build, label, check, env):
        report = Path(cmd[cmd.index("--output") + 1])
        rate = int(cmd[cmd.index("--offered-rate") + 1])
        t = next(name for name, (_, broker, _) in matrix.TRANSPORTS.items() if broker == cmd[cmd.index("--broker") + 1])
        attempt = int(report.stem.rpartition("-a")[2])
        rng = random.Random(report.name)
        fail, dist = self.screen_fail(t, rate, label), self.disturb(t, rate, label, attempt)
        half = {"entryLatencyByCommitCohort": {"p99": 7.0 + rng.random()}}
        data = {"arm": check, "runtime": check["framework"], "sourceCommit": env["OUTBOX_BENCHMARK_SOURCE_COMMIT"],
                "sustainableScreen": not fail, "admittedMessages": 20000, "firstBusinessHandlerMessagesPerSecond": rate * 0.99,
                "producerCommitToFirstHandlerMs": {"p99": (40.0 if fail else 8.0) + rng.random()},
                "scheduledToProducerCommitMs": {"p99": (30.0 if dist else 5.0) + rng.random()}, "droppedBeforeCommit": 0,
                "gc": {"gen0": 10, "gen1": 2, "gen2": 0, "pauseMs": 5.0 + rng.random()},
                "cpu": {"cpuMicrosecondsPerMessage": 50.0 + rng.random(), "allocatedBytesPerMessage": 9000 + BASE_ALLOC[build] + rng.uniform(0, 20)},
                "postgresDisk": {"checkpointsInWindow": 0, "disturbed": False, "msPerWalSync": 0.4 + 0.2 * rng.random(), "walSyncs": 1000,
                                 "walSyncMs": 450.0, "commits": 2100 + rng.randrange(50)},
                "measuredFirstHalf": half, "measuredSecondHalf": half, "committedToEntryBacklogSlopeInFirstHalf": 0.0,
                "committedToEntryBacklogSlopeInSecondHalf": 0.0, "inboxGroupHistogram": [{"size": 4, "count": 400}, {"size": 8, "count": 100}],
                "commitsPerMessage": 0.105, "producerScheduleLagMs": {"p99": 1.0}, "stallFlag": False}
        if self.durable:  # the harness after review findings 2 and 4: durable gate, measurement scope, WAL ratio
            data["postgresDisk"]["walSyncTimeRatio"] = 0.42
            data.update(measurementScope="load+drain", processScopes={"load": {}, "drain": {}, "verification": {}},
                        durableScreen=not fail, durableScreenBudgetMs=100,
                        sustainableScreenReasons=["handler p99 40 ms > budget"] if fail else [],
                        durableScreenReasons=["business commit p99 1171.0 ms > 100 ms"] if fail else [],
                        scheduledToBusinessCommitMs={"p50": 4.0, "p95": 9.0, "p99": 1171.0 if fail else 12.0, "max": 2000.0},
                        scheduledToSettlementMs={"p50": 5.0, "p95": 10.0, "p99": 1250.0 if fail else 14.0, "max": 2100.0},
                        windowBusinessCommits=19000 if fail else 20000, windowSettlements=18990 if fail else 20000)
        report.write_text(json.dumps({"report": data, "dispatchTrace": None}))
        return result(0)

    def lane_c(self, artifacts, build, roll_forward=False):
        dest = artifacts / "results"
        dest.mkdir(parents=True, exist_ok=True)
        for f in (SNAP / "laneC" / build / "BenchmarkDotNet.Artifacts" / "results").glob("*-report-full.json"):
            d = json.loads(f.read_text())
            if roll_forward: d["HostEnvironmentInfo"]["RuntimeVersion"] = ".NET 11.0.0 (11.0.0, 11.0.26.53018)"
            (dest / f.name).write_text(json.dumps(d))
        return result(0)


def run_matrix(out, args, host=None, seed=4242):
    """matrix.main() in this process against FakeHost; returns (exit code, stdout). Module state is restored after."""
    saved = {k: copy.copy(getattr(matrix, k)) for k in STATE}
    for k in ("DONE", "ATTEMPTED", "SESSION", "BUILD_CHECKS"): getattr(matrix, k).clear()
    matrix.ENTRIES.clear(); matrix.GATE_HISTORY.clear()
    host = host or FakeHost(out)
    code, buf = 0, io.StringIO()
    try:
        with mock.patch.object(matrix.subprocess, "run", host.run), mock.patch.object(matrix.time, "sleep", lambda s: None), \
                redirect_stdout(buf):
            matrix.main(["--out", str(out), "--src", str(out), "--commit", "abc1234", "--no-hostprobe", "--seed", str(seed), *args])
    except SystemExit as e:
        code = e.code if isinstance(e.code, int) else 1
        if isinstance(e.code, str): buf.write(e.code + "\n")  # sys.exit(message): keep the message for the test
    finally:
        for k, v in saved.items(): setattr(matrix, k, v)
    return code, buf.getvalue()


def verify(out, *extra):
    buf = io.StringIO()
    with redirect_stdout(buf): code = verify_arms.main([str(out), *extra])
    return code, buf.getvalue()


def reanalyze_run(out, *extra):
    buf, err = io.StringIO(), io.StringIO()
    with redirect_stdout(buf), redirect_stderr(err): code = reanalyze.main([str(out), *extra])
    return code, buf.getvalue(), err.getvalue()


def runs_of(out): return [json.loads(l) for l in (Path(out) / "runs.jsonl").read_text().splitlines()]


# The sessions run-quiet-host.sh starts (full and --smoke sizes), at one transport where the step allows it.
VARIANTS = {
    "b13": ["--lanes", "A,B,C", "--transports", "amqp10"],
    "subset": ["--lanes", "A,B,C", "--transports", "nats", "--arms", "n11-shared,n11-bcl"],
    "rollforward": ["--lanes", "A,B,C", "--transports", "nats,dekaf", "--arms", "n10-shared,n10-shared@11,n11-shared,n10-bcl,n10-bcl@11,n11-bcl"],
    "lane-a-single": ["--lanes", "A", "--transports", "amqp10", "--arms", "n10-shared"],
    "lane-b-single": ["--lanes", "B", "--transports", "amqp10", "--arms", "n10-shared"],
    "null": ["--lanes", "A,B", "--transports", "amqp10", "--null-session"],
    "soak": ["--soak", "2", "--transports", "nats", "--arms", "n10-shared,n10-shared@11"],
    "soak-null": ["--soak", "1", "--transports", "amqp10", "--null-session"],
    "lane-a-env": ["--lanes", "A", "--transports", "nats", "--arms", "n10-shared,n10-shared@11,n11-shared", "--env", "DOTNET_TieredPGO=0"],
}


def b13_host(out, stop_after=None):
    """Lane B: the reference fails the screen at amqp10 3000 (two clean failures step the rate down to 2500); every
    first attempt of ra-all is disturbed (s2c), so it is deferred to the end of its round."""
    return FakeHost(out, screen_fail=lambda t, rate, arm: arm in matrix.REFERENCE_ARMS and rate == 3000 and t == "amqp10",
                    disturb=lambda t, rate, arm, attempt: arm == "ra-all" and attempt == 1, stop_after=stop_after)


@unittest.skipUnless((SNAP / "arms").exists(), "snapshot absent")
class SessionTests(unittest.TestCase):
    tmp = None
    sessions = {}

    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        root = Path(cls.tmp.name)
        for name, args in VARIANTS.items():
            out = root / name
            host = b13_host(out) if name == "b13" else FakeHost(out)
            code, log = run_matrix(out, args, host)
            assert code == 0, (name, code, log[-2000:])
            cls.sessions[name] = out
        # b13 interrupted by a STOP file after 30 lane runs, then resumed with the same options (as --resume does)
        out = root / "b13-resumed"
        code, _ = run_matrix(out, VARIANTS["b13"], b13_host(out, stop_after=30))
        assert code == 3, code
        (out / "STOP").unlink()
        code, log = run_matrix(out, VARIANTS["b13"], b13_host(out))
        assert code == 0, log[-2000:]
        cls.sessions["b13-resumed"] = out

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def copy(self, name):
        dest = Path(self.tmp.name) / f"{name}-copy-{self._testMethodName}"
        shutil.copytree(self.sessions[name], dest)
        return dest

    # ----- the sessions are what the review describes -----
    def test_sessions_have_the_shapes_of_the_variants(self):
        b13 = runs_of(self.sessions["b13"])
        self.assertIn("n10-shared#2", {e["arm"] for e in b13 if e.get("phase") == "round"})
        self.assertEqual({e["rate"] for e in b13 if e["lane"] == "B"}, {3000, 2500})  # stepped down
        self.assertTrue(any(e["status"] == "disturbed" for e in b13))
        meta = json.loads((self.sessions["b13"] / "session.json").read_text())
        self.assertEqual(sorted(meta["schedules"]), ["A|amqp10|3000", "B|amqp10|2500", "B|amqp10|3000", "C"])
        self.assertEqual(len(meta["stepDowns"]), 1)
        self.assertFalse((self.sessions["b13"] / "arms" / "n10-shared#2").exists())
        rf = self.sessions["rollforward"]
        self.assertTrue((rf / "arms" / "n10-shared@11" / "arm-check-C.json").exists())
        self.assertFalse((rf / "arms" / "n10-shared@11" / "bin").exists())
        self.assertEqual(sorted(p.name for p in (self.sessions["null"] / "arms").iterdir()), ["n10-shared"])
        soak = runs_of(self.sessions["soak"])
        self.assertEqual([(e["phase"], e["slot"], e["arm"]) for e in soak], [("soak", 1, "n10-shared"), ("soak", 2, "n10-shared")])
        self.assertEqual({e["lane"] for e in runs_of(self.sessions["lane-a-single"])}, {"A"})
        log = (self.sessions["b13-resumed"] / "matrix.log").read_text()
        self.assertIn("present, kept", log)
        self.assertIn("STOP file found", log)

    # ----- verify_arms -----
    def test_every_variant_verifies(self):
        for name, out in self.sessions.items():
            with self.subTest(name):
                code, text = verify(out)
                self.assertEqual(code, 0, f"{name}:\n{text}")
                self.assertTrue(text.startswith("- session: "), text)
                self.assertNotIn("MISMATCH", text)

    def test_b13_counts(self):
        code, text = verify(self.sessions["b13"])
        # lane A 7 rounds; lane B one round at 3000 (both reference copies fail the screen in it), then 7 at 2500
        self.assertIn("3 stored schedule(s) re-derived from the seed and the arms, 15 logged round orders match", text)
        self.assertIn("- builds: 21 builds, 0 'present, kept'", text)
        code, text = verify(self.sessions["b13-resumed"])
        self.assertIn("kept on resume", text)

    def test_roll_forward_runs_on_net11_with_net10_assemblies(self):
        out = self.sessions["rollforward"]
        rf = [e for e in runs_of(out) if e["arm"] == "n10-bcl@11" and e["lane"] == "A"]
        self.assertTrue(rf)
        env = json.loads((verify_arms.local_path(out, rf[0]["path"]) / "environment.json").read_text())
        self.assertTrue(env["runtime"].startswith(".NET 11."))
        check = json.loads((out / "arms" / "n10-bcl@11" / "arm-check-A.json").read_text())
        self.assertTrue(all(a["targetFramework"].endswith("v10.0") for a in check["assemblies"]))
        self.assertEqual(rf[0]["build"], "n10-bcl")

    def test_null_session_maps_every_label_to_the_reference(self):
        runs = runs_of(self.sessions["null"])
        self.assertEqual({e["build"] for e in runs}, {"n10-shared"})
        self.assertEqual({e["arm"] for e in runs if e.get("phase") == "round"}, set(matrix.DEFAULT_ARMS))

    def test_tampered_round_order_fails(self):
        out = self.copy("b13")
        log = (out / "matrix.log").read_text().splitlines()
        i = next(i for i, l in enumerate(log) if " round 3 order " in l)
        order = verify_arms.literal(log[i][log[i].index("["):log[i].index("]") + 1])
        log[i] = log[i].replace(str(order), str(order[::-1]))
        (out / "matrix.log").write_text("\n".join(log) + "\n")
        code, text = verify(out)
        self.assertEqual(code, 1)
        self.assertIn("round 3: log", text)

    def test_tampered_stored_schedule_fails(self):
        out = self.copy("subset")
        meta = json.loads((out / "session.json").read_text())
        key = next(k for k in meta["schedules"] if k != "C")
        meta["schedules"][key][0], meta["schedules"][key][1] = meta["schedules"][key][1], meta["schedules"][key][0]
        (out / "session.json").write_text(json.dumps(meta))
        code, text = verify(out)
        self.assertEqual(code, 1)
        self.assertIn(f"stored schedule {key} is not the one the seed", text)

    def test_roll_forward_check_must_load_the_build_arms_dlls(self):
        out = self.copy("rollforward")
        p = out / "arms" / "n10-shared@11" / "arm-check-B.json"
        d = json.loads(p.read_text())
        d["assemblies"][1]["mvid"] = "rebuilt"
        p.write_text(json.dumps(d))
        code, text = verify(out)
        self.assertEqual(code, 1)
        self.assertIn("arm check n10-shared@11 lane B: assemblies differ from the n10-shared build", text)

    def test_reference_copy_run_must_match_the_reference_build(self):
        out = self.copy("b13")
        e = next(e for e in runs_of(out) if e["arm"] == "n10-shared#2" and e["lane"] == "A")
        p = verify_arms.local_path(out, e["path"]) / "arm.json"
        d = json.loads(p.read_text())
        d["publishers"][0]["builder"] = "PoolingAsyncValueTaskMethodBuilder`1"
        p.write_text(json.dumps(d))
        code, text = verify(out)
        self.assertEqual(code, 1)
        self.assertIn("run arm record differs from arms/n10-shared/arm-check-A.json", text)

    def prebuilt(self, name):
        out = Path(self.tmp.name) / name
        for lane in "AB":  # a DLL left over in the arm directory before the session started, without a provenance record
            dll = out / "arms" / "n10-shared" / "bin" / matrix.DLLS[lane] / "release" / f"{matrix.DLLS[lane]}.dll"
            dll.parent.mkdir(parents=True); dll.write_bytes(b"MZ old")
        return out

    def test_dll_without_provenance_is_rebuilt(self):
        out = self.prebuilt("prebuilt")
        code, log = run_matrix(out, VARIANTS["lane-a-single"])
        self.assertEqual(code, 0, log)
        self.assertIn("n10-shared benchmarks/Outbox.Comparisons: present but not reusable (no provenance record); rebuilding", log)
        self.assertNotIn("present, kept", log)
        code, text = verify(out)
        self.assertEqual(code, 0, text)

    def test_reused_dll_from_outside_the_session_fails(self):
        out = self.prebuilt("prebuilt-forced")
        code, log = run_matrix(out, VARIANTS["lane-a-single"] + ["--force-reuse"])
        self.assertEqual(code, 0, log)
        self.assertIn("kept by --force-reuse (no provenance record)", log)
        rec = json.loads((out / "arms" / "n10-shared" / "provenance-A.json").read_text())
        self.assertIsNone(rec["inputDigest"]); self.assertIn("forcedReuse", rec)
        code, text = verify(out)
        self.assertEqual(code, 1)
        self.assertIn("reused a DLL ('present, kept')", text)

    # ----- provenance (review finding 5, H7) -----
    def test_provenance_is_recorded_per_arm_lane_and_run(self):
        out = self.sessions["b13"]
        meta = json.loads((out / "session.json").read_text())
        self.assertEqual(len(meta["provenance"]), 7 * 3)
        self.assertEqual((meta["source"]["commit"], meta["source"]["sdk"], meta["source"]["dirty"]), ("1" * 40, "11.0.100", False))
        rec = json.loads((out / "arms" / "n11-shared" / "provenance-B.json").read_text())
        self.assertEqual(rec["inputs"]["netCoreSdkVersion"], "11.0.100")
        self.assertIn("-p:OutboxTargetFramework=net11.0", rec["inputs"]["properties"])
        self.assertIn("Outbox.EndToEnd.dll", rec["outputs"]["dlls"])
        self.assertIsNotNone(rec["outputs"]["depsJson"])
        self.assertEqual(meta["provenance"]["n11-shared|B"]["id"], rec["id"])
        for e in runs_of(out):
            self.assertEqual(e["provenance"], meta["provenance"][f"{e['build']}|{e['lane']}"]["id"], e["key"])
            if e["status"] != "incomplete": self.assertTrue(e["runtime"] and e["runtimeVersion"], e["key"])
        c = next(e for e in runs_of(out) if e["lane"] == "C" and e["arm"] == "n11-shared")
        self.assertEqual(c["runtimeVersion"], "11.0.0")
        _, text = verify(out)
        self.assertIn("- provenance: 21 provenance file(s) match session.json, 21 rehashed against the binaries", text)
        self.assertIn("- realized runtime and TFM: ", text)

    def test_resume_with_changed_source_is_refused(self):
        out = self.copy("b13")
        before = (out / "arms" / "ra-all" / "provenance-A.json").read_text()
        code, log = run_matrix(out, VARIANTS["b13"], FakeHost(out, commit="2" * 40, diff="diff --git a/x b/x"))
        self.assertEqual(code, 1, log)
        self.assertIn("refusing to append to a session built from different inputs", log)
        self.assertIn("ra-all|A: inputs differ from the session's (commit, dirtyDigest)", log)
        self.assertEqual((out / "arms" / "ra-all" / "provenance-A.json").read_text(), before)  # nothing rebuilt
        code, log = run_matrix(out, VARIANTS["b13"] + ["--force-resume"], FakeHost(out, commit="2" * 40))
        self.assertEqual(code, 0, log)
        self.assertIn("WARNING provenance (--force-resume)", log)
        self.assertIn("present but not reusable (inputs differ: commit)", log)
        meta = json.loads((out / "session.json").read_text())
        self.assertEqual(len(meta["provenanceForced"]), 1)
        code, text = verify(out)  # earlier runs keep their (replaced) ids; the rebuilds start a second build generation
        self.assertEqual(code, 0, text)
        self.assertIn("- builds: 42 builds, 0 'present, kept', 2 build generations (--force-resume)", text)
        self.assertIn("135/135 runs carry their build's id; 1 forced resume(s) recorded", text)

    # ----- build generations across --force-resume (PR 40 review, P2 "a forced rebuild invalidates earlier runs") -----
    def forced_rebuild(self, name):
        """A subset session stopped after four lane runs, resumed with --force-resume from another commit whose builds
        report other assembly ids."""
        out = Path(self.tmp.name) / name
        code, _ = run_matrix(out, VARIANTS["subset"], FakeHost(out, stop_after=4))
        self.assertEqual(code, 3)
        (out / "STOP").unlink()
        code, log = run_matrix(out, VARIANTS["subset"], FakeHost(out, commit="2" * 40, mvid_tag="-v2"))
        self.assertEqual(code, 1, log)
        self.assertIn("refusing to append to a session built from different inputs", log)
        code, log = run_matrix(out, VARIANTS["subset"] + ["--force-resume"], FakeHost(out, commit="2" * 40, mvid_tag="-v2"))
        self.assertEqual(code, 0, log)
        return out

    def test_force_resume_across_a_rebuild_verifies(self):
        out = self.forced_rebuild("forced-rebuild")
        runs = runs_of(out)
        meta = json.loads((out / "session.json").read_text())
        boundary, = meta["provenanceForced"]
        self.assertEqual((boundary["throughRun"], boundary["armChecks"]), (4, "forced-0"))
        old = json.loads((out / "arms" / "n11-shared" / "forced-0" / "arm-check-A.json").read_text())
        new = json.loads((out / "arms" / "n11-shared" / "arm-check-A.json").read_text())
        self.assertNotEqual(old["assemblies"][0]["mvid"], new["assemblies"][0]["mvid"])
        before = next(e for e in runs[:4] if e["arm"] == "n11-shared" and e["lane"] == "A")
        first = json.loads((verify_arms.local_path(out, before["path"]) / "arm.json").read_text())
        self.assertEqual(verify_arms.canon(first), verify_arms.canon(old))
        code, text = verify(out)
        self.assertEqual(code, 0, text)
        self.assertIn(", 2 build generations (--force-resume)", text)
        self.assertIn(f"{len([e for e in runs if e['lane'] in 'AB'])}/{len([e for e in runs if e['lane'] in 'AB'])} carry the arm", text)
        # without the kept arm checks the earlier runs cannot be matched with their build
        shutil.rmtree(out / "arms" / "n11-shared" / "forced-0")
        code, text = verify(out)
        self.assertEqual(code, 1)
        self.assertIn("run arm record differs from arms/n11-shared/arm-check-A.json", text)

    def test_unexplained_rebuild_is_still_rejected(self):
        out = self.copy("lane-a-single")  # a DLL removed and rebuilt from the same inputs: no forced resume, no new generation
        (out / "arms" / "n10-shared" / "bin" / "Outbox.Comparisons" / "release" / "Outbox.Comparisons.dll").unlink()
        code, log = run_matrix(out, VARIANTS["lane-a-single"])
        self.assertEqual(code, 0, log)
        self.assertNotIn("--force-resume", log)
        code, text = verify(out)
        self.assertEqual(code, 1, text)
        self.assertIn("an arm and project was built more than once", text)

    def test_forced_generation_may_rebuild_only_what_changed(self):
        out = self.forced_rebuild("forced-rebuild-unchanged")
        meta = json.loads((out / "session.json").read_text())
        boundary = meta["provenanceForced"][0]
        boundary["previous"]["n11-bcl|B"] = dict(meta["provenance"]["n11-bcl|B"])  # as if n11-bcl lane B had not changed
        (out / "session.json").write_text(json.dumps(meta))
        problems, *_ = verify_arms.check_builds(out)
        self.assertEqual(problems, [f"n11-bcl benchmarks/Outbox.EndToEnd rebuilt in build generation 1 without a provenance change "
                                    f"({meta['provenance']['n11-bcl|B']['id']})"])

    # ----- retries after a crash (PR 40 review, P2 "a successful retry still fails the artifact check") -----
    CRASH_ARGS = ["--lanes", "A,B", "--transports", "amqp10", "--arms", "n10-shared"]

    def crashed(self, name, crash):
        out = Path(self.tmp.name) / name
        code, log = run_matrix(out, self.CRASH_ARGS, FakeHost(out, crash=crash))
        self.assertEqual(code, 0, log)
        return out

    def test_crash_followed_by_a_successful_retry_verifies(self):
        out = self.crashed("crash-retry", lambda name: name.startswith(tuple(f"{n:04d}-round3-n10-shared-a1" for n in range(1, 99))))
        runs = runs_of(out)
        crashes = [(i, e) for i, e in enumerate(runs, 1) if e["exit"] != 0]
        self.assertEqual({e["lane"] for _, e in crashes}, {"A", "B"})
        for i, e in crashes:
            retry = next(j for j, x in enumerate(runs, 1) if j > i and x["key"] == e["key"])
            self.assertEqual((e["final"], e["status"], runs[retry - 1]["attempt"], runs[retry - 1]["status"]), (False, "incomplete", 2, "complete"))
        code, text = verify(out)
        self.assertEqual(code, 0, text)
        self.assertIn("(2 superseded crash(es) without output)", text)
        i, e = crashes[0]
        self.assertIn(f"note: line {i} {e['key']}: attempt 1 exited 134 without output; superseded by line", text)

    def test_crash_diagnostic_keeps_sequence_exit_and_retry_checks(self):
        out = self.crashed("crash-retry-tampered", lambda name: "-round3-n10-shared-a1" in name)
        runs = runs_of(out)
        i = next(i for i, e in enumerate(runs) if e["exit"] != 0 and e["lane"] == "A")
        j = next(j for j, e in enumerate(runs) if j > i and e["key"] == runs[i]["key"])
        for change, want in ((lambda r: r[i].update(exit=0), "arm.json missing"),
                             (lambda r: r[j].update(attempt=3), "attempt 3, expected 2"),
                             (lambda r: r[i].update(final=True), "an attempt after the final one")):
            tampered = copy.deepcopy(runs); change(tampered)
            (out / "runs.jsonl").write_text("".join(json.dumps(e) + "\n" for e in tampered))
            problems, _ = verify_arms.check_runs(out, verify_arms.check_arm_files(out)[2])
            self.assertTrue(any(want in p for p in problems), (want, problems))

    def test_crash_without_a_retry_still_fails(self):
        out = self.crashed("crash-final", lambda name: "-round3-n10-shared-a" in name)  # every attempt crashes
        runs = [e for e in runs_of(out) if e["exit"] != 0]
        self.assertEqual(len(runs), 2 * matrix.ATTEMPTS)
        code, text = verify(out)
        self.assertEqual(code, 1, text)
        self.assertIn("(4 superseded crash(es) without output)", text)  # attempts 1 and 2 of each lane
        self.assertIn(f"{runs[-1]['key']}: report missing", text)

    def test_sdk_change_is_an_input_change(self):
        out = self.copy("lane-a-single")
        code, log = run_matrix(out, VARIANTS["lane-a-single"], FakeHost(out, sdk="11.0.101"))
        self.assertEqual(code, 1, log)
        self.assertIn("inputs differ from the session's (netCoreSdkVersion, sdk)", log)

    def test_changed_binary_is_refused(self):
        out = self.copy("lane-a-single")
        dll = out / "arms" / "n10-shared" / "bin" / "Outbox.Comparisons" / "release" / "Outbox.Comparisons.dll"
        dll.write_bytes(b"MZ patched")
        code, text = verify(out)
        self.assertEqual(code, 1)
        self.assertIn("arms/n10-shared lane A: the binaries no longer hash to their provenance record", text)
        code, log = run_matrix(out, VARIANTS["lane-a-single"])
        self.assertEqual(code, 1, log)
        self.assertIn("output hashes differ from", log)
        self.assertIn("refusing to reuse it", log)

    def test_changed_schema_asset_is_refused(self):
        out = self.copy("lane-b-single")
        artifacts = out / "arms" / "n10-shared"
        schema = artifacts / "bin" / "Outbox.EndToEnd" / "release" / "outbox.sql"
        self.assertIn("outbox.sql", json.loads((artifacts / "provenance-B.json").read_text())["outputs"]["runtimeAssets"])
        schema.write_text("SELECT 42;")
        problems, _ = verify_arms.check_provenance(out)
        self.assertTrue(any("no longer hash" in p for p in problems), problems)
        code, log = run_matrix(out, VARIANTS["lane-b-single"])
        self.assertEqual(code, 1, log)
        self.assertIn("outbox.sql); refusing to reuse it", log)

    def test_forced_change_of_outputs_binds_runs_to_their_generation(self):
        import analyze
        out = self.copy("lane-b-single")
        entries = runs_of(out)
        artifact = out / "arms" / "n10-shared" / "bin" / "Outbox.EndToEnd" / "release" / "Outbox.EndToEnd.dll"
        artifact.unlink()  # a rebuilt artifact can have identical build inputs and different outputs
        code, log = run_matrix(out, VARIANTS["lane-b-single"] + ["--force-resume"], FakeHost(out, schema="SELECT 42;"))
        self.assertEqual(code, 0, log)
        meta = json.loads((out / "session.json").read_text())
        boundary, = meta["provenanceForced"]
        self.assertEqual(boundary["throughRun"], len(entries))
        old = boundary["previous"]["n10-shared|B"]["id"]
        new = meta["provenance"]["n10-shared|B"]["id"]
        self.assertNotEqual(old, new)
        self.assertEqual(verify_arms.check_provenance(out)[0], [])
        rounds = analyze.load(out)["B"]["amqp10"]["rounds"]
        self.assertTrue(rounds["n10-shared"])
        self.assertTrue(all(s is None for s in rounds["n10-shared"].values()))
        ledger = out / "runs.jsonl"
        with ledger.open("a", encoding="utf-8") as f:
            f.write(json.dumps(dict(entries[-1], provenance=old)) + "\n")
        self.assertIn(f"line {len(entries) + 1}", "\n".join(verify_arms.check_provenance(out)[0]))

    def test_session_without_provenance_is_not_resumed(self):
        out = self.copy("lane-a-single")
        meta = json.loads((out / "session.json").read_text()); meta.pop("provenance"); (out / "session.json").write_text(json.dumps(meta))
        for flags in ([], ["--force-resume"]):
            code, log = run_matrix(out, VARIANTS["lane-a-single"] + flags)
            self.assertEqual(code, 1, log)
            self.assertIn("the session has runs but session.json stores no provenance", log)
        code, text = verify(out)
        self.assertEqual(code, 1)  # its runs carry ids that session.json no longer explains
        self.assertIn("carry a provenance id, but session.json stores none", text)

    def test_realized_runtime_and_tfm_are_checked_against_the_arm_table(self):
        out = self.copy("rollforward")
        e = next(e for e in runs_of(out) if e["arm"] == "n10-bcl@11" and e["lane"] == "A" and e["status"] == "complete")
        d = verify_arms.local_path(out, e["path"])
        env = json.loads((d / "environment.json").read_text()); env["runtime"] = ".NET 10.0.15"
        (d / "environment.json").write_text(json.dumps(env))
        rec = json.loads((d / "arm.json").read_text())
        next(a for a in rec["assemblies"] if a["name"] == "Princz.Outbox")["targetFramework"] = ".NETCoreApp,Version=v11.0"
        (d / "arm.json").write_text(json.dumps(rec))
        problems, n = verify_arms.check_runtime_and_tfm(out)
        text = "\n".join(problems)
        self.assertIn("realized runtime .NET 10.0.15 (major 10), the arm table says .NET 11", text)
        self.assertIn("runs.jsonl says runtime .NET 11.0.0, the run's own output says .NET 10.0.15", text)
        self.assertIn("Princz.Outbox targets .NETCoreApp,Version=v11.0, the arm table says net10.0", text)
        self.assertEqual(n["noTfm"], 0)

    def test_soak_cells_outside_a_soak_session_fail(self):
        out = self.copy("lane-b-single")
        meta = json.loads((out / "session.json").read_text())
        meta["options"]["soak"] = 3
        (out / "session.json").write_text(json.dumps(meta))
        code, text = verify(out)
        self.assertEqual(code, 1)
        self.assertIn("a soak session runs only soak cells", text)

    def test_disturbed_lines_with_flags_are_counted(self):
        out = self.sessions["b13"]
        flagged = [l for l in (out / "matrix.log").read_text().splitlines() if "disturbed [" in l]
        self.assertTrue(flagged)
        problems, n = verify_arms.check_log_lines(out)
        self.assertEqual(problems, [])
        self.assertEqual(n, sum(1 for e in runs_of(out) if e["lane"] in "AB"))

    # ----- reanalyze -----
    def test_reanalyze_prints_every_section_on_every_variant(self):
        for name, out in self.sessions.items():
            with self.subTest(name):
                code, text, err = reanalyze_run(out)
                self.assertEqual(code, 0, f"{name}: {err}")
                for head in SECTIONS: self.assertIn(head, text, name)
                self.assertNotIn("failed on this session", text)
                for section in ("1", "2", "2b", "3", "4", "4b", "4c", "5"):
                    code, text, err = reanalyze_run(out, "--only", section)
                    self.assertEqual(code, 0, f"{name} section {section}: {err}")

    def test_reanalyze_says_what_does_not_apply(self):
        _, text, _ = reanalyze_run(self.sessions["lane-a-single"])
        for reason in ("## 1. Lane B disturbances, screen failures and WAL sync\n\nnot applicable: no lane B runs",
                       "## 4c. Lane C launch-to-launch spread over identical-code pairs\n\nnot applicable: no lane C results",
                       "not applicable: n11-shared has no rounds in this session",
                       "| n11-shared - n10-shared | not applicable: n11-shared has no lane A rounds |",
                       "not applicable: no contrast has both arms in lane A rounds with batch-1 rows",
                       "## 5. Step-down events (matrix.log)\n\nnot applicable: no lane B runs"):
            self.assertIn(reason, text)
        _, text, _ = reanalyze_run(self.sessions["lane-b-single"])
        self.assertIn("not applicable: every run undisturbed", text)
        self.assertIn("the split is not applicable", text)
        self.assertIn("not applicable: no lane A rounds in this session", text)
        _, text, _ = reanalyze_run(self.sessions["soak"])
        self.assertIn("not applicable: no lane B rounds in this session", text)
        self.assertIn("not applicable: no lane B rounds (soak or warm-up runs only)", text)
        self.assertNotIn("| None |", text)

    def test_reanalyze_reads_the_b14_step_down_line(self):
        _, text, _ = reanalyze_run(self.sessions["b13"], "--only", "5")
        rows = [l for l in text.splitlines() if l.startswith("| 20") and "| amqp10 | 3000 | 2500 |" in l]
        self.assertEqual(len(rows), 2, text)  # the two reference failures that triggered it
        self.assertTrue(all("round" in r for r in rows))

    def test_reanalyze_prints_screen_failure_reasons(self):
        _, text, _ = reanalyze_run(self.sessions["b13"], "--only", "1")
        self.assertIn("### Screen failures with their reasons (reports with the durable gate)", text)
        rows = [l for l in text.splitlines() if "business commit p99 1171.0 ms > 100 ms" in l]
        self.assertTrue(rows and all("| FAIL | FAIL | 1171.0 | 1250.0 | 19000 / 18990 |" in r for r in rows), rows)

    def test_analyze_reads_the_new_harness_fields(self):
        import analyze
        data = analyze.load(self.sessions["b13"])
        s = data["B"]["amqp10"]["rounds"]["n11-shared"][1]
        self.assertEqual((s["measurementScope"], s["durableScreen"], s["durableP99"], s["walSyncTimeRatio"]), ("load+drain", True, 12.0, 0.42))
        res = analyze.analyze(data, "exact", "s2c")
        r = res[("C1", "amqp10", "B.durableScreenFail")]
        self.assertEqual((r["failsArm"], r["failsAgainst"], r["n"]), (0, 0, 7))
        text = analyze.report(self.sessions["b13"], data, res, "exact", "s2c")
        self.assertIn("- Lane B measurement scope: amqp10 load+drain", text)
        self.assertIn("A alloc B/dispatch, batch 1 (info)", text)

    def test_analyze_refuses_a_session_mixing_scopes(self):
        import analyze
        out = self.copy("b13")
        runs = runs_of(out)
        e = next(e for e in runs if e["lane"] == "B" and e["arm"] == "n11-shared" and e["phase"] == "round" and e["rate"] == 2500 and e["final"])
        p = verify_arms.local_path(out, e["path"])  # one run from a harness before the scope change
        d = json.loads(p.read_text()); d["report"].pop("measurementScope"); p.write_text(json.dumps(d))
        for x in (e["summary"], e["raw"]): x.pop("measurementScope")
        (out / "runs.jsonl").write_text("".join(json.dumps(x) + "\n" for x in runs))
        res = analyze.analyze(analyze.load(out), "plan", "none")
        self.assertEqual(res[("C1", "amqp10", "B.p99")]["verdict"], "scope mismatch")
        self.assertEqual(analyze.q1(res, "amqp10", "plan")[0], "inconclusive")

    def test_reanalyze_lane_c_pairs_with_roll_forward_and_null_labels(self):
        pairs = reanalyze.lane_c_pairs(self.sessions["rollforward"])
        self.assertTrue(pairs)
        # n10-shared@11 runs the n10 DLLs on .NET 11: never identical code with the .NET 10 launch of the same build
        self.assertFalse([p for p in pairs if set(p["arms"]) == {"n10-shared", "n10-shared@11"}])


DECISION_ARGS = ["--lanes", "A,B", "--transports", "amqp10", "--arms", "n11-shared,n11-bcl"]
OVERLOAD = {"status": "incomplete", "incompleteReason": "workloadDeadline", "error": "The operation was canceled.",
            "errorType": "System.OperationCanceledException", "producerCommitted": 20000, "pendingSettlement": 10000,
            "workloadDeadline": {"phase": "run", "seconds": 1800, "settled": 10000, "unfinished": 10000}}
LEGACY_TIMEOUT = {"status": "incomplete", "error": "The operation was canceled.", "producerCommitted": 20000,
                  "pendingSettlement": 10000}  # the PR 40 review's repro: a partial report from before incompleteReason
BROKER_DOWN = {"status": "incomplete", "incompleteReason": "error", "workloadDeadline": None,
               "error": "None of the specified endpoints were reachable", "errorType": "RabbitMQ.AMQP.Client.ConnectionException"}


class DecisionHost(FakeHost):
    """FakeHost whose lane B run `fail(label, rate, report name)` returns (exit code, partial report or None) for a run
    that leaves no report (the harness's <report>.incomplete.json), or None for an ordinary run; `fail_screen(label, rate,
    report name)` fails the screen of a run by its name (the round is in it); `on_report` sees every written report."""

    def __init__(self, out, fail=None, fail_screen=None, on_report=None, **kw):
        super().__init__(out, **kw)
        self.fail, self.fail_screen, self.on_report = fail or (lambda label, rate, name: None), fail_screen, on_report

    def lane_b(self, cmd, build, label, check, env):
        report = Path(cmd[cmd.index("--output") + 1])
        rate = int(cmd[cmd.index("--offered-rate") + 1])
        if self.fail_screen: self.screen_fail = lambda t, r, arm: self.fail_screen(arm, r, report.name)
        failure = self.fail(label, rate, report.name)
        if failure is not None:
            code, partial = failure
            if partial is not None:
                if partial.get("incompleteReason") == "workloadDeadline":
                    partial = dict(partial, arm=check, runtime=check["framework"], sourceCommit=env["OUTBOX_BENCHMARK_SOURCE_COMMIT"])
                Path(str(report) + ".incomplete.json").write_text(json.dumps({"report": partial, "results": []}))
            return result(code)
        outcome = super().lane_b(cmd, build, label, check, env)
        if self.on_report: self.on_report(label, rate, report)
        return outcome


def decisions(out):
    """{rule: (Q1 verdict, reasons, C1 screen guard)} for amqp10 under both rules."""
    data = analyze.load(out)
    out_ = {}
    for rule, clean in (("plan", "none"), ("exact", "s2c")):
        res = analyze.analyze(data, rule, clean)
        verdict, why = analyze.q1(res, "amqp10", rule)
        out_[rule] = (verdict, why, res[("C1", "amqp10", "B.screenFail")])
    return out_


@unittest.skipUnless((SNAP / "arms").exists(), "snapshot absent")
class DecisionRegressionTests(unittest.TestCase):
    """PR 40 review (2026-12-13), P1a and P1b: the reviewer's floor, timeout and control sessions, run through matrix.main()
    on FakeHost, then analyze.load() and Q1 under both rules."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)

    def session(self, host_factory, name="s"):
        out = Path(self.tmp.name) / name
        code, log = run_matrix(out, DECISION_ARGS, host_factory(out))
        return out, code, log

    def assert_q1(self, out, expected, reason=None):
        for rule, (verdict, why, _) in decisions(out).items():
            with self.subTest(rule=rule):
                self.assertEqual(verdict, expected, why)
                if reason: self.assertTrue(any(reason in w for w in why), why)

    # ----- the review's control: an ordinary session still adopts -----
    def test_control_adopts(self):
        out, code, log = self.session(lambda o: FakeHost(o))
        self.assertEqual(code, 0, log[-2000:])
        self.assert_q1(out, "adopt")
        self.assertEqual(json.loads((out / "session.json").read_text())["rateSearch"]["amqp10"]["rate"], 3000)

    # ----- P1a: the reference fails down to the floor -----
    def test_reference_failing_at_the_floor_does_not_adopt(self):
        """The review's floor case: the reference fails at every rate above 500 and in round 7 at 500."""
        fail_screen = lambda arm, rate, name: arm in matrix.REFERENCE_ARMS and (rate > 500 or "-round7-" in name)
        out, code, log = self.session(lambda o: DecisionHost(o, fail_screen=fail_screen))
        self.assertEqual(code, 0, log[-2000:])
        self.assertIn("no sustained rate at or above 500", log)
        meta = json.loads((out / "session.json").read_text())
        self.assertEqual(meta["rateSearch"]["amqp10"]["outcome"], "no sustained rate")
        self.assertIn(500, {d["fromRate"] for d in meta["stepDowns"]})
        self.assert_q1(out, "inconclusive", "no sustained rate at or above 500")
        for rule, (_, _, guard) in decisions(out).items():
            self.assertEqual(guard["verdict"], "no rate", rule)
        # a session without rateSearch (runner before the review) is still read through stepDowns
        del meta["rateSearch"]
        (out / "session.json").write_text(json.dumps(meta))
        self.assert_q1(out, "inconclusive", "stepped down from 3000, 2500, 2000, 1500, 1000, 500")
        self.assertIn("no rate:", analyze.report(out, analyze.load(out), analyze.analyze(analyze.load(out), "exact", "s2c"), "exact", "s2c"))

    def test_stop_between_a_step_down_and_the_next_rate(self):
        """STOP lands on the run that triggers the step-down from 3000: the session holds seven arms' worth of 3000 cells
        and none at 2500. The rejected rate must not be analysed; resuming then finishes at 2500 and adopts."""
        def factory(o, stop=True):
            fails = []
            def on_report(label, rate, report):
                if label in matrix.REFERENCE_ARMS and rate == 3000 and "-round" in report.name:
                    fails.append(report.name)
                    if stop and len(fails) == matrix.STEPDOWN_FAILURES: (o / "STOP").touch()
            return DecisionHost(o, on_report=on_report,
                                screen_fail=lambda t, rate, arm: arm in matrix.REFERENCE_ARMS and rate == 3000)
        out, code, log = self.session(factory)
        self.assertEqual(code, 3, log[-2000:])
        meta = json.loads((out / "session.json").read_text())
        self.assertEqual([(d["fromRate"], d["toRate"]) for d in meta["stepDowns"]], [(3000, 2500)])
        self.assertNotIn("amqp10", meta.get("rateSearch", {}))
        self.assertEqual({e["rate"] for e in runs_of(out) if e["lane"] == "B"}, {3000})
        self.assert_q1(out, "inconclusive", "stepped down from 3000; no rounds at 2500")
        (out / "STOP").unlink()
        code, log = run_matrix(out, DECISION_ARGS, factory(out, stop=False))
        self.assertEqual(code, 0, log[-2000:])
        self.assertEqual(json.loads((out / "session.json").read_text())["rateSearch"]["amqp10"]["rate"], 2500)
        self.assertEqual(analyze.load(out)["B"]["amqp10"]["rate"], 2500)
        self.assert_q1(out, "adopt")

    # ----- P1b: an exhausted workload deadline -----
    @staticmethod
    def round7(partial, code=1, arm="n11-shared"):
        return lambda o: DecisionHost(o, fail=lambda label, rate, name: (code, partial) if label == arm and "-round7-" in name else None)

    def test_unattributable_timeout_withholds_adoption(self):
        """The review's timeout case: three attempts end in a partial report without incompleteReason."""
        out, code, log = self.session(self.round7(LEGACY_TIMEOUT))
        self.assertEqual(code, 0, log[-2000:])
        final = [e for e in runs_of(out) if e["key"] == "B|amqp10|3000|round|7|n11-shared"]
        self.assertEqual([e["workload"]["kind"] for e in final], ["unresolved"] * 3)
        self.assert_q1(out, "inconclusive", "unresolved terminal timeout")
        for rule, (_, _, guard) in decisions(out).items():
            self.assertEqual((guard["failsArm"], guard["n"]), (0, 6), rule)
        self.assertIn("Unresolved terminal timeouts", "\n".join(analyze.screen_rows(analyze.load(out))))

    def test_outer_timeout_kill_withholds_adoption(self):
        out, code, log = self.session(self.round7(None, code=124))
        self.assertEqual(code, 0, log[-2000:])
        self.assert_q1(out, "inconclusive", "exit 124")

    def test_confirmed_overload_is_a_screen_failure(self):
        out, code, log = self.session(self.round7(OVERLOAD))
        self.assertEqual(code, 0, log[-2000:])
        for rule, (verdict, why, guard) in decisions(out).items():
            with self.subTest(rule=rule):
                self.assertEqual((guard["failsArm"], guard["failsAgainst"], guard["n"]), (1, 0, 7))
                self.assertEqual(verdict, "do not adopt", why)
        # A partial report cannot replace an accepted rate's full report.
        status, text = verify(out)
        self.assertEqual(status, 1, text)
        self.assertIn("B|amqp10|3000|round|7|n11-shared: report missing", text)
        rows = "\n".join(analyze.screen_rows(analyze.load(out)))
        self.assertIn("workload deadline (run, 1800 s): 10000 unfinished, 10000 settled", rows)

    def test_overload_behind_an_unclean_gate_is_unresolved(self):
        out, code, log = self.session(self.round7(OVERLOAD))
        lines = runs_of(out)
        for e in lines:
            if e["key"] == "B|amqp10|3000|round|7|n11-shared": e["gate"] = dict(e["gate"], clean=False)
        (out / "runs.jsonl").write_text("".join(json.dumps(e) + "\n" for e in lines))
        self.assert_q1(out, "inconclusive", "pre-run fsync gate not clean")

    def test_infrastructure_failures_are_missing_runs_not_screen_failures(self):
        for name, partial, exit_code in (("broker-down", BROKER_DOWN, 1), ("crash", None, 134)):
            with self.subTest(name):
                out, code, log = self.session(self.round7(partial, exit_code), name)
                self.assertEqual(code, 0, log[-2000:])
                self.assertEqual({e["workload"]["kind"] for e in runs_of(out) if e.get("workload")}, {"infrastructure"})
                for rule, (verdict, why, guard) in decisions(out).items():
                    self.assertEqual((guard["failsArm"], guard["failsAgainst"], guard["n"]), (0, 0, 6), rule)
                    self.assertEqual(verdict, "adopt", why)  # six usable pairs still meet the coverage minimum

    def test_reference_overload_steps_the_rate_down(self):
        def fail(label, rate, name):
            # A retried warm-up at the same rate is separate from the two round attempts that reject it.
            if label in matrix.REFERENCE_ARMS and rate == 3000 and ("-round" in name or name.endswith("-a1.json")):
                return 1, OVERLOAD

        out, code, log = self.session(lambda o: DecisionHost(o, fail=fail))
        self.assertEqual(code, 0, log[-2000:])
        meta = json.loads((out / "session.json").read_text())
        self.assertEqual([(d["fromRate"], d["toRate"]) for d in meta["stepDowns"]], [(3000, 2500)])
        self.assertEqual({t["workload"]["kind"] for t in meta["stepDowns"][0]["trigger"]}, {"overload"})
        self.assertEqual(meta["rateSearch"]["amqp10"]["rate"], 2500)
        self.assert_q1(out, "adopt")

        status, text = verify(out)
        self.assertEqual(status, 0, text)
        # A partial report is evidence for the rejected rate only. Keep the normal identity checks.
        trigger = meta["stepDowns"][0]["trigger"][0]
        partial = Path(trigger["path"] + ".incomplete.json")
        original = partial.read_text()
        for field, problem in (("arm", "run arm record differs"), ("runtime", "runtime None"),
                               ("sourceCommit", "lacks arm="), ("workloadDeadline", "inconsistent deadline evidence")):
            with self.subTest(field=field):
                report = json.loads(original)
                del report["report"][field]
                partial.write_text(json.dumps(report))
                status, text = verify(out)
                self.assertEqual(status, 1, text)
                self.assertIn(problem, text)
        partial.unlink()
        self.assertEqual(verify(out)[0], 1)
        partial.write_text(original)
        meta["stepDowns"][0]["trigger"].pop()
        (out / "session.json").write_text(json.dumps(meta))
        self.assertEqual(verify(out)[0], 1)

    def test_unresolved_reference_timeout_withholds(self):
        out, code, log = self.session(self.round7(None, code=124, arm="n10-shared"))
        self.assertEqual(code, 0, log[-2000:])
        self.assert_q1(out, "inconclusive", "n10-shared round7")


@unittest.skipUnless((SNAP / "arms").exists(), "snapshot absent")
class LegacySnapshotTests(unittest.TestCase):
    def test_snapshot_still_verifies_as_before(self):
        code, text = verify(SNAP)
        self.assertEqual(code, 0, text)
        self.assertEqual(text.splitlines()[:5], [
            "- arm-check files: 21/21 match the arm table",
            "- runs (lanes A and B): 371/371 carry the arm, runtime, commit tag and sequence number of their build",
            "- seeded orders: 45 orders re-derived from the seed",
            "- matrix.log run lines: 371 lines",
            "- builds: 21 builds, 0 'present, kept'"])
        self.assertEqual(text.splitlines()[-1], "OK")

    def test_reanalyze_output_is_unchanged(self):
        code, text, err = reanalyze_run(SNAP, "--clean", "s2c")
        self.assertEqual(code, 0, err)
        self.assertNotIn("not applicable", text)
        self.assertEqual(hashlib.sha256(text.encode()).hexdigest(), GOLDEN_S2C, "reanalyze output on the snapshot changed")


# sha256 of the stdout of `reanalyze.py docs/performance/data/net11-runtime-async-2026-12-09 --clean s2c` as it was before
# the not-applicable guards (the commit before them), so the guards are proven not to move a byte of the snapshot's output.
GOLDEN_S2C = "6e8f495f50a656e26c93b498839bcfe9a1771ca4420cf3a905f1e1a5d6818f94"


class DryRunTests(unittest.TestCase):
    """matrix.py --dry-run with every option set run-quiet-host.sh passes (full and --smoke sizes): no build, no run,
    nothing written."""
    ARGS = [[], ["--lanes", "A", "--transports", "amqp10", "--arms", "n10-shared"], ["--soak", "1", "--transports", "amqp10", "--null-session"],
            ["--soak", "1", "--transports", "nats", "--arms", "n10-shared,n10-shared@11", "--env", "OUTBOX_COMPARISON_MIN_WARMUP_SECONDS=10"],
            ["--lanes", "A,B,C"], ["--lanes", "A,B", "--null-session"],
            ["--lanes", "A,B", "--transports", "nats,dekaf", "--arms", "n10-shared,n10-shared@11,n11-shared,n10-bcl,n10-bcl@11,n11-bcl"],
            ["--lanes", "A", "--transports", "nats,dekaf", "--arms", "n10-shared,n10-shared@11,n11-shared,n10-bcl,n10-bcl@11,n11-bcl",
             "--env", "OUTBOX_COMPARISON_MIN_WARMUP_SECONDS=10", "--env", "DOTNET_TieredCompilation=0"],
            ["--lanes", "A,B", "--env", "DOTNET_gcServer=1"], ["--lanes", "B", "--transports", "amqp10,dekaf,nats", "--arms", "n10-shared"]]

    def test_dry_runs(self):
        for args in self.ARGS:
            with self.subTest(args=args), tempfile.TemporaryDirectory() as d:
                out = Path(d) / "s"
                code, log = run_matrix(out, ["--dry-run", *args], FakeHost(out))
                self.assertEqual(code, 0, log)
                self.assertIn("[dry] build:", log)
                self.assertFalse(out.exists(), "a dry run wrote the session directory")
                if "--soak" in args: self.assertIn("|soak|1|n10-shared", log)
                else: self.assertIn("round 7 order", log)


if __name__ == "__main__":
    unittest.main()
