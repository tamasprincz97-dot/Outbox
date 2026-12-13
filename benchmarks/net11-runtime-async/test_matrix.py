#!/usr/bin/env python3
"""Unit tests of the pure parts of matrix.py and hostprobe.py (review backlog B13, B14, B5, B2, B8, B22).

  cd benchmarks/net11-runtime-async && python3 -B -m unittest test_matrix -v

The snapshot tests read docs/performance/data/net11-runtime-async-2026-12-09 and never write into it; they are skipped when
the snapshot is absent. No Docker, no dotnet.
"""
import copy, csv, json, os, random, re, signal, statistics, subprocess, sys, tempfile, threading, time, types, unittest
from pathlib import Path
from unittest import mock

import hostprobe
import matrix

HERE = Path(__file__).resolve().parent
SNAP = HERE.parent.parent / "docs" / "performance" / "data" / "net11-runtime-async-2026-12-09"
SNAP_PREFIX = "/home/tamas/net11-runs/2026-12-09/"


def snap_path(p): return SNAP / p[len(SNAP_PREFIX):] if p.startswith(SNAP_PREFIX) else Path(p)


def runs():
    return [json.loads(l) for l in (SNAP / "runs.jsonl").read_text().splitlines()]


class Reset(unittest.TestCase):
    """Every test starts from an empty module state."""

    def setUp(self):
        self._saved = {k: copy.copy(getattr(matrix, k)) for k in
                       ("DONE", "ATTEMPTED", "ENTRIES", "GATE_HISTORY", "SESSION", "BUILD_CHECKS", "DRY", "NULL_SESSION",
                        "EXTRA_ENV", "LINGER_MS", "OUT")}
        for k in ("DONE", "ATTEMPTED", "SESSION", "BUILD_CHECKS"): getattr(matrix, k).clear()
        matrix.ENTRIES.clear(); matrix.GATE_HISTORY.clear()
        matrix.DRY, matrix.NULL_SESSION, matrix.EXTRA_ENV, matrix.LINGER_MS = True, False, {}, 0

    def tearDown(self):
        for k, v in self._saved.items(): setattr(matrix, k, v)


# ---------- schedule ----------
class ScheduleTests(Reset):
    def test_latin_rows_are_permutations_with_distinct_columns(self):
        import random
        items = matrix.DEFAULT_ARMS
        rows = matrix.latin_rows(items, 7, random.Random(1))
        self.assertEqual(len(rows), 7)
        for row in rows: self.assertEqual(sorted(row), sorted(items))
        for j in range(len(items)): self.assertEqual(len({row[j] for row in rows}), 7)

    def test_best_schedule_is_deterministic_and_balanced(self):
        a = matrix.best_schedule(2136893452, "B|nats|3000", matrix.DEFAULT_ARMS)
        b = matrix.best_schedule(2136893452, "B|nats|3000", matrix.DEFAULT_ARMS)
        self.assertEqual(a, b)
        self.assertNotEqual(a, matrix.best_schedule(2136893452, "B|nats|2500", matrix.DEFAULT_ARMS))
        # six pairs are present (C1-C5 and the in-round A/A); with 7 rounds each pair's imbalance is at least 1
        present = [p for p in matrix.COMPARISON_PAIRS if p[0] in a[0] and p[1] in a[0]]
        self.assertEqual(len(present), 6)
        self.assertEqual(matrix.pair_imbalance(a), 6)
        for x, y in present:
            before = sum(1 for row in a if row.index(x) < row.index(y))
            self.assertIn(before, (3, 4), (x, y))

    def test_best_schedule_beats_the_legacy_orders(self):
        legacy = matrix.legacy_round_orders(2136893452, "A", "amqp10", 3000)
        new = matrix.best_schedule(2136893452, "A|amqp10|3000", list(matrix.ARMS))
        self.assertLess(matrix.pair_imbalance(new), matrix.pair_imbalance(legacy))
        # the C5 confound of the snapshot: ra-keep-pubra after ra-keep in 7/7 lane A AMQP rounds
        self.assertEqual(sum(1 for r in legacy if r.index("ra-keep-pubra") > r.index("ra-keep")), 7)
        self.assertIn(sum(1 for r in new if r.index("ra-keep-pubra") > r.index("ra-keep")), (3, 4))

    def test_imbalance_counts_only_present_pairs(self):
        rows = [["a", "b"], ["b", "a"]]
        self.assertEqual(matrix.pair_imbalance(rows, [("a", "b"), ("a", "zzz")]), 0)
        self.assertEqual(matrix.pair_imbalance([["a", "b"]] * 3, [("a", "b")]), 3)

    def test_schedule_is_stored_and_read_back(self):
        rows = matrix.schedule_for("B", "nats", 3000, 7, matrix.DEFAULT_ARMS)
        self.assertEqual(matrix.SESSION["schedules"]["B|nats|3000"], rows)
        matrix.SESSION["schedules"]["B|nats|3000"] = [["stored"]]
        self.assertEqual(matrix.schedule_for("B", "nats", 3000, 7, matrix.DEFAULT_ARMS), [["stored"]])

    @unittest.skipUnless((SNAP / "matrix.log").exists(), "snapshot absent")
    def test_legacy_orders_reproduce_the_snapshot_log(self):
        seed = json.loads((SNAP / "session.json").read_text())["seed"]
        lane = t = rate = None
        orders, checked = {}, 0
        for line in (SNAP / "matrix.log").read_text().splitlines():
            m = re.search(r"== lane ([AB]) (\w+)(?: at (\d+) messages/s)?", line)
            if m:
                lane, t = m.group(1), m.group(2)
                rate = int(m.group(3)) if m.group(3) else matrix.TRANSPORTS[t][2]
                continue
            m = re.search(r"round (\d+) order (\[.*\])", line)
            if m and lane:
                orders.setdefault((lane, t, rate), {})[int(m.group(1))] = eval(m.group(2))
        for (lane, t, rate), by_round in orders.items():
            legacy = matrix.legacy_round_orders(seed, lane, t, rate)
            for r, order in by_round.items():
                self.assertEqual(order, legacy[r - 1], (lane, t, rate, r)); checked += 1
        self.assertEqual(checked, sum(1 for l in (SNAP / "matrix.log").read_text().splitlines() if re.search(r"round \d+ order", l)))
        self.assertGreater(checked, 40)


# ---------- arms and options ----------
class ArmTests(Reset):
    def test_parse_arms(self):
        self.assertEqual(matrix.parse_arms("default"), matrix.DEFAULT_ARMS)
        self.assertEqual(matrix.parse_arms("n11-shared,n10-shared@11"), ["n11-shared", "n10-shared@11", "n10-shared", "n10-shared#2"])
        with self.assertRaises(ValueError): matrix.parse_arms("n12-shared")

    def test_parse_env(self):
        self.assertEqual(matrix.parse_env(["DOTNET_TieredPGO=0", "A=b=c"]), {"DOTNET_TieredPGO": "0", "A": "b=c"})
        with self.assertRaises(ValueError): matrix.parse_env(["novalue"])

    def test_spec_of_derived_and_null_arms(self):
        rf = matrix.spec("n10-shared@11")
        self.assertEqual((rf["build"], rf["tfm"], rf["framework"], rf["env"]), ("n10-shared", "net10.0", ".NET 11.", matrix.ROLL_FORWARD))
        self.assertEqual(matrix.spec("n10-shared#2")["build"], "n10-shared")
        self.assertEqual(matrix.spec("n10-shared#2")["framework"], ".NET 10.")
        self.assertEqual(matrix.spec("ra-all", null=True), matrix.spec("n10-shared"))
        matrix.NULL_SESSION = True
        self.assertEqual(matrix.spec("ra-keep")["build"], "n10-shared")
        self.assertEqual(matrix.checked_arms(matrix.DEFAULT_ARMS), ["n10-shared"])

    def test_checked_arms_puts_the_reference_first_and_adds_roll_forward(self):
        arms = matrix.parse_arms("n11-shared,n10-bcl@11")
        self.assertEqual(matrix.checked_arms(arms), ["n10-shared", "n11-shared", "n10-bcl", "n10-bcl@11"])

    def test_run_env_layers_session_and_arm_env(self):
        matrix.EXTRA_ENV = {"DOTNET_TieredPGO": "0"}
        env = matrix.run_env("n10-shared@11", X="1")
        self.assertEqual((env["DOTNET_TieredPGO"], env["DOTNET_ROLL_FORWARD"], env["X"]), ("0", "LatestMajor", "1"))
        self.assertNotIn("DOTNET_ROLL_FORWARD", matrix.run_env("n10-shared"))

    def test_lane_b_command(self):
        matrix.OUT = Path("/nonexistent")
        cmd = matrix.lane_b_command("n10-shared", "jetstream", 3000, Path("r.json"))
        self.assertEqual(cmd[cmd.index("--producer-queue") + 1], "150")
        self.assertNotIn("--inbox-linger-ms", cmd)
        self.assertEqual(cmd[-2:], ["--output", "r.json"])
        matrix.LINGER_MS = 2
        cmd = matrix.lane_b_command("n10-shared", "jetstream", 1500, Path("r.json"))
        self.assertEqual(cmd[cmd.index("--inbox-linger-ms") + 1], "2")
        self.assertEqual(cmd[cmd.index("--producer-queue") + 1], "75")
        self.assertEqual(cmd[-2:], ["--output", "r.json"])

    def test_producer_queue(self):
        self.assertEqual([matrix.producer_queue(r) for r in (3000, 2500, 1500, 1000, 500, 10)], [150, 125, 75, 50, 25, 1])


# ---------- verify_arm ----------
def census(data, mode, tfm="v10.0", gaps=0, third=None):
    """A copy of an old arm check with the B5 fields added as an up-to-date ArmCheck would report them."""
    d = copy.deepcopy(data)
    for i, a in enumerate(d["assemblies"]):
        ra = 44 if (a["name"] == "Princz.Outbox" and mode != "off") else 0
        a.update(targetFramework=f".NETCoreApp,Version={tfm}", mvid=f"mvid-{i}", stateMachineMethods=10,
                 runtimeAsyncMethods=ra, unloadableTypes=gaps)
    d["thirdParty"] = third if third is not None else [
        {"name": "NATS.Client.Core", "version": "3.3.2", "targetFramework": ".NETCoreApp,Version=v8.0", "mvid": "n",
         "stateMachineMethods": 300, "runtimeAsyncMethods": 0, "unloadableTypes": 0}]
    return d


def host_state_machine(d):
    for m in d["pooled"]:
        if m["assembly"] in matrix.HOSTS: m["lowering"] = "stateMachine"
    for a in d["assemblies"]:
        if a["name"] in matrix.HOSTS: a["runtimeAsync"] = "off"
    return d


@unittest.skipUnless((SNAP / "arms").exists(), "snapshot absent")
class VerifyArmTests(Reset):
    def load(self, arm, lane):
        d = json.loads((SNAP / "arms" / arm / f"arm-check-{lane}.json").read_text())
        return (d["arm"], d["cases"]) if lane == "C" else (d, None)

    def test_snapshot_arm_checks_pass_under_the_old_rules(self):
        for arm in matrix.ARMS:
            for lane in "ABC":
                data, cases = self.load(arm, lane)
                matrix.verify_arm(arm, data, cases, require_census=False, host_off=False)

    def test_snapshot_arm_checks_fail_the_census_requirement(self):
        data, _ = self.load("n10-shared", "A")
        with self.assertRaisesRegex(matrix.ArmMismatch, "predates B5"): matrix.verify_arm("n10-shared", data)

    def test_census_passes_for_every_arm_and_lane(self):
        for arm, row in matrix.ARMS.items():
            for lane in "ABC":
                data, cases = self.load(arm, lane)
                d = host_state_machine(census(data, row[1], "v" + row[0][3:]))
                matrix.verify_arm(arm, d, cases, expected_pooled=matrix.pooled_total(d))

    def test_host_lowering_must_stay_constant(self):
        data, _ = self.load("ra-all", "A")  # the snapshot's Outbox.Comparisons is runtime async in ra-all (N9)
        d = census(data, "all", "v11.0")
        with self.assertRaisesRegex(matrix.ArmMismatch, "B19"): matrix.verify_arm("ra-all", d)
        matrix.verify_arm("ra-all", host_state_machine(d))

    def test_load_gaps_fail(self):
        data, _ = self.load("n11-shared", "B")
        with self.assertRaisesRegex(matrix.ArmMismatch, "failed to load"):
            matrix.verify_arm("n11-shared", census(data, "off", "v11.0", gaps=2))
        third = [{"name": "Dekaf", "version": "1.29.0", "mvid": "d", "unloadableTypes": ["X"]}]
        with self.assertRaisesRegex(matrix.ArmMismatch, "third-party Dekaf"):
            matrix.verify_arm("n11-shared", census(data, "off", "v11.0", third=third))

    def test_runtime_async_count_per_mode(self):
        data, _ = self.load("n11-shared", "B")
        d = census(data, "off", "v11.0")
        d["assemblies"][1]["runtimeAsyncMethods"] = 3
        with self.assertRaisesRegex(matrix.ArmMismatch, "runtime-async methods with the feature off"): matrix.verify_arm("n11-shared", d)
        data, _ = self.load("ra-keep", "B")
        d = host_state_machine(census(data, "off", "v11.0"))  # Princz.Outbox reports 0: the feature never reached the compiler
        with self.assertRaisesRegex(matrix.ArmMismatch, "did not reach the compiler"): matrix.verify_arm("ra-keep", d)
        d = host_state_machine(census(data, "keepPooled", "v11.0"))
        matrix.verify_arm("ra-keep", d)
        # the census may also come as a nested object
        for a in d["assemblies"]:
            a["census"] = {"stateMachine": a.pop("stateMachineMethods"), "runtimeAsync": a.pop("runtimeAsyncMethods")}
        matrix.verify_arm("ra-keep", d)

    def test_tfm_is_checked_separately_from_the_runtime(self):
        data, _ = self.load("n10-shared", "B")
        rf = census(data, "off", "v10.0")
        rf["framework"] = ".NET 11.0.0"
        matrix.verify_arm("n10-shared@11", rf)  # n10 DLLs on the .NET 11 runtime
        with self.assertRaisesRegex(matrix.ArmMismatch, "framework"): matrix.verify_arm("n10-shared", rf)
        with self.assertRaisesRegex(matrix.ArmMismatch, "targets"): matrix.verify_arm("n11-shared", census(data, "off", "v10.0") | {"framework": ".NET 11.0.0"})

    def test_pooled_count(self):
        data, _ = self.load("n10-shared", "B")
        d = census(data, "off")
        self.assertEqual(matrix.pooled_total(d), 74)
        matrix.verify_arm("n10-shared", d, expected_pooled=74)
        with self.assertRaisesRegex(matrix.ArmMismatch, "74 pooled methods, expected 75"): matrix.verify_arm("n10-shared", d, expected_pooled=75)

    def test_third_party_mvid_diffs_and_warnings(self):
        a = {"thirdParty": [{"name": "Dekaf", "mvid": "x"}, {"name": "NATS.Client.Core", "mvid": "n"}]}
        b = {"thirdParty": [{"name": "Dekaf", "mvid": "y"}, {"name": "NATS.Client.Core", "mvid": "n"}, {"name": "Only", "mvid": "o"}]}
        self.assertEqual(matrix.third_party_mvid_diffs(a, b), [("Dekaf", "x", "y")])
        matrix.BUILD_CHECKS.update({("n11-shared", "B"): a, ("n10-shared", "B"): b, ("n11-bcl", "B"): a})
        w = matrix.mvid_warnings(matrix.DEFAULT_ARMS, ["B"])
        self.assertEqual(len(w), 1)
        self.assertIn("n11-shared vs n10-shared lane B: third-party Dekaf", w[0])


# ---------- lane B decisions ----------
CLEAN = {"screen": True, "s2cP99": 9.5, "dropped": 0, "checkpointsInWindow": 0, "disturbed": False}


class DecisionTests(Reset):
    def test_classify(self):
        self.assertEqual(matrix.classify("B", None), ("incomplete", []))
        self.assertEqual(matrix.classify("B", dict(CLEAN, screen=None)), ("incomplete", []))
        self.assertEqual(matrix.classify("B", CLEAN), ("complete", []))
        self.assertEqual(matrix.classify("B", dict(CLEAN, screen=False)), ("complete", []))  # a clean screen failure is data
        status, why = matrix.classify("B", dict(CLEAN, s2cP99=25.1))
        self.assertEqual(status, "disturbed"); self.assertIn("s2c p99", why[0])
        self.assertEqual(matrix.classify("B", dict(CLEAN, s2cP99=20.0))[0], "complete")
        self.assertEqual(matrix.classify("B", dict(CLEAN, dropped=3))[0], "disturbed")
        self.assertEqual(matrix.classify("B", dict(CLEAN, checkpointsInWindow=1))[0], "disturbed")
        self.assertEqual(matrix.classify("B", dict(CLEAN, disturbed=True, disturbedReason="other clients"))[1], ["postgres: other clients"])
        self.assertEqual(matrix.classify("B", dict(CLEAN, stallFlag=True))[0], "disturbed")
        self.assertEqual(matrix.classify("A", {"allocBytesPerMsg": 1}), ("complete", []))

    def test_decide(self):
        self.assertEqual(matrix.decide("complete", 1), "final")
        self.assertEqual(matrix.decide("disturbed", 1), "retry")
        self.assertEqual(matrix.decide("incomplete", 2), "retry")
        self.assertEqual(matrix.decide("disturbed", 3), "final")
        self.assertEqual(matrix.decide("disturbed", 1, attempts=1), "final")

    def entry(self, arm="n10-shared", screen=False, status="complete", clean=True, phase="round", t="nats", rate=3000, slot=1):
        return {"key": matrix.key_of("B", t, rate, phase, slot, arm), "lane": "B", "transport": t, "rate": rate, "phase": phase,
                "slot": slot, "arm": arm, "attempt": 1, "status": status, "gate": {"clean": clean, "value": 1.0},
                "path": "p", "raw": dict(CLEAN, screen=screen)}

    def test_step_down_needs_two_eligible_reference_cells(self):
        e = self.entry
        self.assertIsNone(matrix.step_down_trigger([e()], "nats", 3000))
        self.assertEqual(len(matrix.step_down_trigger([e(), e(arm="n10-shared#2", slot=2)], "nats", 3000)), 2)
        noise = [e(status="disturbed"), e(clean=False), e(phase="warmup"), e(arm="n11-shared"), e(screen=True),
                 e(t="dekaf"), e(rate=2500), e(screen=None)]
        self.assertIsNone(matrix.step_down_trigger([e()] + noise, "nats", 3000))
        self.assertIsNotNone(matrix.step_down_trigger([e()] + noise + [e(slot=3)], "nats", 3000))

    def test_step_down_counts_drops_and_durable_failures(self):
        dropped = self.entry(status="disturbed", slot=1)
        dropped["raw"]["dropped"] = 1
        durable = self.entry(screen=True, slot=2)
        durable["raw"]["durableScreen"] = False
        retry = dict(dropped, attempt=2)
        self.assertIsNone(matrix.step_down_trigger([dropped, retry], "nats", 3000))
        self.assertEqual(matrix.step_down_trigger([dropped, retry, durable], "nats", 3000), [dropped, durable])
        durable["raw"]["checkpointsInWindow"] = 1
        self.assertIsNone(matrix.step_down_trigger([dropped, retry, durable], "nats", 3000))

    def test_check_step_down_records_the_trigger_once(self):
        matrix.DRY = False
        matrix.ENTRIES.extend([self.entry(slot=1), self.entry(slot=2)])
        with mock.patch.object(matrix, "save_session") as save:
            for _ in range(2):
                with self.assertRaises(matrix.StepDown): matrix.check_step_down("B", "nats", 3000)
        downs = matrix.SESSION["stepDowns"]
        self.assertEqual(len(downs), 1)
        self.assertEqual((downs[0]["fromRate"], downs[0]["toRate"], len(downs[0]["trigger"])), (3000, 2500, 2))
        self.assertEqual(save.call_count, 1)
        matrix.check_step_down("A", "nats", 3000)  # lane A never steps down

    def test_gate_decision(self):
        self.assertEqual(matrix.gate_decision(5.0, [1.0, 1.0]), (True, None))  # no baseline yet
        self.assertEqual(matrix.gate_decision(1.15, [1.0, 1.0, 1.0]), (True, 1.0))
        self.assertEqual(matrix.gate_decision(1.16, [1.0, 1.0, 1.0]), (False, 1.0))
        self.assertEqual(matrix.gate_decision(1.0, [9.0] * 10 + [1.0] * 8)[1], 1.0)  # rolling window of 8

    def test_gate_waits_until_clean(self):
        values, now, sleeps = iter([2.0, 1.5, 1.1]), [0.0], []
        g = matrix.gate(probe=lambda: next(values), history=[1.0] * 5,
                        sleep=lambda s: (sleeps.append(s), now.__setitem__(0, now[0] + s)), clock=lambda: now[0])
        self.assertEqual((g["value"], g["clean"], g["probes"], g["waitedS"]), (1.1, True, 3, 20.0))

    def test_gate_gives_up_after_the_limit(self):
        now = [0.0]
        g = matrix.gate(probe=lambda: 3.0, history=[1.0] * 5, sleep=lambda s: now.__setitem__(0, now[0] + s),
                        clock=lambda: now[0], limit=120, pause=10)
        self.assertEqual((g["clean"], g["waitedS"], g["probes"]), (False, 120.0, 13))
        g = matrix.gate(probe=lambda: 3.0, history=[1.0] * 5, sleep=lambda s: self.fail("slept"), clock=lambda: 0.0, limit=0)
        self.assertFalse(g["clean"])

    def test_gate_sql_has_the_commits(self):
        self.assertEqual(matrix.GATE_SQL.count("INSERT INTO matrix_gate"), matrix.GATE_COMMITS)

    def test_round_defers_flagged_cells_to_its_end(self):
        outcomes = {"n11-bcl": ["retry", "retry", "done"], "ra-all": ["retry", "done"]}
        calls = []

        def fake_attempt(lane, t, rate, phase, slot, arm, gate_limit=None):
            calls.append(arm)
            return outcomes.get(arm, []).pop(0) if outcomes.get(arm) else "done"

        with mock.patch.object(matrix, "attempt", fake_attempt), mock.patch.object(matrix, "check_step_down") as sd:
            matrix.run_round("B", "nats", 3000, 1, ["n11-bcl", "n10-shared", "ra-all", "ra-keep"])
        self.assertEqual(calls, ["n11-bcl", "n10-shared", "ra-all", "ra-keep", "n11-bcl", "ra-all", "n11-bcl"])
        self.assertEqual(sd.call_count, len(calls))

    def test_round_stops_at_a_step_down(self):
        def fake_check(lane, t, rate):
            if len(calls) == 2: raise matrix.StepDown("x")
        calls = []
        with mock.patch.object(matrix, "attempt", lambda *a, **k: calls.append(a[5]) or "done"), \
                mock.patch.object(matrix, "check_step_down", fake_check):
            with self.assertRaises(matrix.StepDown): matrix.run_round("B", "nats", 3000, 1, ["a", "b", "c"])
        self.assertEqual(calls, ["a", "b"])

    def test_attempt_records_and_defers(self):
        """attempt() with run_once and the gate patched: a flagged run is a retry, the last attempt is final."""
        matrix.DRY = False
        with tempfile.TemporaryDirectory() as d:
            matrix.OUT = Path(d)
            results = [("disturbed", dict(CLEAN, s2cP99=40.0), ["s2c"]), ("complete", dict(CLEAN), [])]

            def fake_run_once(*a):
                status, summary, flags = results.pop(0)
                return status, summary, 0, "p", 1, flags

            with mock.patch.object(matrix, "run_once", fake_run_once), mock.patch.object(matrix, "preflight"), \
                    mock.patch.object(matrix, "pre_run", lambda lane, limit: {"value": 0.8, "clean": True, "median": None}):
                self.assertEqual(matrix.attempt("B", "nats", 3000, "round", 1, "ra-keep"), "retry")
                self.assertEqual(matrix.attempt("B", "nats", 3000, "round", 1, "ra-keep"), "done")
                self.assertEqual(matrix.attempt("B", "nats", 3000, "round", 1, "ra-keep"), "done")  # already finished
            lines = [json.loads(l) for l in (Path(d) / "runs.jsonl").read_text().splitlines()]
        self.assertEqual([(l["attempt"], l["status"], l["final"]) for l in lines], [(1, "disturbed", False), (2, "complete", True)])
        self.assertIsNone(lines[0]["summary"]); self.assertEqual(lines[0]["flags"], ["s2c"])
        self.assertEqual(matrix.GATE_HISTORY, [0.8])  # only the clean run feeds the gate baseline

    def test_unclean_gate_never_admits_a_passing_measurement(self):
        matrix.DRY = False
        with tempfile.TemporaryDirectory() as d:
            matrix.OUT = Path(d)
            result = ("complete", dict(CLEAN, durableScreen=True), 0, "p", 1, [])
            with mock.patch.object(matrix, "run_once", return_value=result), mock.patch.object(matrix, "preflight"), \
                    mock.patch.object(matrix, "pre_run", return_value={"clean": False, "value": 10.0, "median": 1.0}):
                self.assertEqual(matrix.attempt("B", "nats", 3000, "round", 1, "n10-shared", attempts=2), "retry")
                self.assertEqual(matrix.attempt("B", "nats", 3000, "round", 1, "n10-shared", attempts=2), "done")
            first, final = matrix.ENTRIES
        self.assertFalse(first["final"])
        self.assertTrue(final["final"])
        self.assertEqual(final["status"], "disturbed")
        self.assertIn("pre-run fsync gate not clean", final["flags"])
        self.assertTrue(final["raw"]["screen"])
        self.assertIsNone(final["summary"])
        self.assertEqual(matrix.GATE_HISTORY, [])


# ---------- summaries ----------
@unittest.skipUnless((SNAP / "runs.jsonl").exists(), "snapshot absent")
class SummaryTests(unittest.TestCase):
    def test_summarize_a_keeps_the_old_fields_and_adds_batch_1(self):
        checked = 0
        for e in runs():
            if e["lane"] != "A" or e["status"] != "complete": continue
            out = snap_path(e["path"])
            s = matrix.summarize_a(out, matrix.TRANSPORTS[e["transport"]][0])
            for k, v in e["summary"].items(): self.assertEqual(s[k], v, (e["key"], k))
            rows = [r for r in json.loads((out / "samples.json").read_text()) if r["BatchSize"] == 1]
            self.assertEqual(s["b1AllocBytesPerMsg"], statistics.median(r["AllocatedBytesPerOperation"] for r in rows))
            self.assertEqual(s["b1RoundTripMs"], statistics.median(r["MeanMilliseconds"] for r in rows))
            self.assertEqual(len(s["cpuSamples"]), 5)
            checked += 1
            if checked >= 12: break
        self.assertEqual(checked, 12)

    def test_summarize_b_keeps_the_old_fields_and_adds_the_disturbance_evidence(self):
        checked = 0
        for e in runs():
            if e["lane"] != "B" or not e.get("raw"): continue
            report = json.loads(snap_path(e["path"]).read_text())["report"]
            s = matrix.summarize_b(report)
            for k, v in e["raw"].items(): self.assertEqual(s[k], v, (e["key"], k))
            self.assertEqual(s["s2cP99"], report["scheduledToProducerCommitMs"]["p99"])
            self.assertEqual(s["dropped"], report["droppedBeforeCommit"])
            self.assertEqual(s["msPerWalSync"], report["postgresDisk"]["msPerWalSync"])
            self.assertEqual(s["p99SecondHalf"], report["measuredSecondHalf"]["entryLatencyByCommitCohort"]["p99"])
            self.assertEqual(s["backlogSlopeFirstHalf"], report["committedToEntryBacklogSlopeInFirstHalf"])
            h = report["inboxGroupHistogram"]
            self.assertAlmostEqual(s["inboxMeanGroup"], sum(g["size"] * g["count"] for g in h) / sum(g["count"] for g in h))
            checked += 1
            if checked >= 20: break
        self.assertEqual(checked, 20)

    def test_the_b2_rule_matches_the_review_counts(self):
        """197 lane B runs; the s2c rule flags 52 of them with none between 10.5 and 25.1 ms (review N3)."""
        b = [e for e in runs() if e["lane"] == "B" and e.get("raw")]
        s2c = [matrix.summarize_b(json.loads(snap_path(e["path"]).read_text())["report"])["s2cP99"] for e in b]
        self.assertEqual(len(b), 197)
        self.assertEqual(sum(1 for v in s2c if v > matrix.S2C_P99_MS), 52)
        self.assertFalse([v for v in s2c if 10.5 < v < 25.0])  # the smallest is 25.06, "25.1" in the review


# ---------- hostprobe ----------
class HostProbeTests(unittest.TestCase):
    def test_parsers(self):
        p = hostprobe.parse_pressure("some avg10=1.50 avg60=0.20 avg300=0.00 total=1000\nfull avg10=0.50 avg60=0.10 avg300=0.00 total=400\n")
        self.assertEqual((p["some"]["avg10"], p["full"]["total"]), (1.5, 400.0))
        m = hostprobe.parse_meminfo("MemTotal:       16000 kB\nDirty:             136 kB\nWriteback:           8 kB\n")
        self.assertEqual((m["Dirty"], m["Writeback"]), (136, 8))
        self.assertEqual(hostprobe.parse_vmstat("nr_dirty 34\npgpgout 900\n"), {"nr_dirty": 34, "pgpgout": 900})
        s = hostprobe.parse_stat("cpu  100 0 50 800 40 0 0 10 0 0\ncpu0 1 2 3\nprocs_running 3\nprocs_blocked 1\n")
        self.assertEqual((s["cpu"][4], s["procs_blocked"]), (40, 1))
        disk = ("   8       0 sda 10 0 80 5 200 3 1600 70 0 90 75 0 0 0 0 33 12\n"
                "   8       1 sda1 1 0 8 1 20 0 160 7 0 9 8 0 0 0 0 0 0\n"
                "   7       0 loop0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0\n"
                "   8      16 sdb 10 0 80 5 200 3 1600 70 0 90 75\n")
        d = hostprobe.parse_diskstats(disk, whole={"sda", "sdb", "loop0"})
        self.assertEqual(d, {"sda": {"writes": 200, "flushes": 33, "flush_ms": 12}, "sdb": {"writes": 200, "flushes": 0, "flush_ms": 0}})
        self.assertIn("sda1", hostprobe.parse_diskstats(disk))

    def test_cpu_shares_and_row(self):
        self.assertEqual(hostprobe.cpu_shares([0] * 8, [10, 0, 10, 60, 10, 0, 0, 10]), (10.0, 10.0))
        self.assertEqual(hostprobe.cpu_shares([1] * 8, [1] * 8), (0.0, 0.0))
        snap = lambda total, dirty, flushes: {"pressure": {"some": {"avg10": 2.0, "total": total}}, "mem": {"Dirty": dirty, "Writeback": 0},
                                             "vm": {"pgpgout": total}, "stat": {"cpu": [total] * 8, "procs_blocked": 2},
                                             "disk": {"sda": {"writes": total, "flushes": flushes, "flush_ms": 0}}}
        row = hostprobe.row_of(snap(100, 5, 1), snap(350, 9, 4), ([1.0, 3.0, 2.0], 0.0), 11.0, 10.0)
        self.assertEqual(set(row), set(hostprobe.COLUMNS))
        self.assertEqual((row["io_some_delta_us"], row["io_full_delta_us"], row["dirty_kb"], row["disk_flushes_delta"]), (250, "", 9, 3))
        self.assertEqual((row["fsync_n"], row["fsync_p50_ms"], row["fsync_max_ms"], row["elapsed_s"]), (3, 2.0, 3.0, 1.0))

    def test_summarize(self):
        with tempfile.TemporaryDirectory() as d:
            path = Path(d) / "x.host.csv"
            with open(path, "w", newline="") as f:
                w = csv.DictWriter(f, fieldnames=hostprobe.COLUMNS); w.writeheader()
                base = {c: 0 for c in hostprobe.COLUMNS}
                w.writerow(dict(base, elapsed_s=1, fsync_n=4, fsync_p50_ms=0.4, fsync_max_ms=0.9, dirty_kb=100))
                w.writerow(dict(base, elapsed_s=2, fsync_n=0, fsync_p50_ms="", fsync_max_ms="", fsync_pending_ms=1500.0, dirty_kb=900))
                w.writerow(dict(base, elapsed_s=3, fsync_n=3, fsync_p50_ms=0.6, fsync_max_ms=1700.0, steal_pct=3.5))
            s = hostprobe.summarize(path)
            self.assertEqual((s["rows"], s["fsyncMaxMs"], s["fsyncP50MedianMs"], s["fsyncCount"], s["dirtyMaxKb"], s["stealMaxPct"]),
                             (3, 1700.0, 0.5, 7, 900.0, 3.5))
            empty = Path(d) / "e.csv"; empty.write_text(",".join(hostprobe.COLUMNS) + "\n")
            self.assertIsNone(hostprobe.summarize(empty))

    @unittest.skipUnless(os.path.exists("/proc/stat"), "Linux only")
    def test_sampler_writes_rows_and_removes_its_probe_file(self):
        with tempfile.TemporaryDirectory() as d:
            out = Path(d) / "run.host.csv"
            hostprobe.sample(out, d, interval=0.5, every=0.1, duration=1.0)
            s = hostprobe.summarize(out)
            self.assertGreaterEqual(s["rows"], 2)
            self.assertGreater(s["fsyncCount"], 3)
            self.assertEqual(sorted(p.name for p in Path(d).iterdir()), ["run.host.csv"])


# ---------- preflight (zombie dotnet processes) ----------
class PreflightTests(unittest.TestCase):
    def test_live_dotnet_drops_zombies_and_gone_processes(self):
        with tempfile.TemporaryDirectory() as d:
            for pid, stat in ((101, "101 (dotnet) S 1 101 101 0"), (102, "102 (dotnet) Z 1 102 102 0"),
                              (103, "103 (dot) net) R 1 103 103 0"), (105, "105 (dotnet) X 1 105 105 0")):
                (Path(d) / str(pid)).mkdir(); (Path(d) / str(pid) / "stat").write_text(stat)
            pgrep = "101 dotnet build -nodeReuse:false\n102 [dotnet] <defunct>\n103 dotnet x.dll\n104 dotnet gone\n105 dotnet dying\n\n"
            self.assertEqual(matrix.live_dotnet(pgrep, d), ["101 dotnet build -nodeReuse:false", "103 dotnet x.dll"])
            self.assertEqual(matrix.process_state(103, d), "R")
            self.assertIsNone(matrix.process_state(104, d))

    @unittest.skipUnless(os.path.exists("/proc/self/stat"), "Linux only")
    def test_preflight_ignores_a_real_zombie_and_stops_on_a_live_process(self):
        child = subprocess.Popen(["true"])
        try:
            deadline = time.monotonic() + 10
            while matrix.process_state(child.pid) != "Z" and time.monotonic() < deadline: time.sleep(0.01)
            self.assertEqual(matrix.process_state(child.pid), "Z")

            def fake(listing):
                def run(cmd, **kw):
                    if cmd[0] == "pgrep": return types.SimpleNamespace(returncode=0, stdout=listing, stderr="")
                    return types.SimpleNamespace(returncode=0, stdout="true\n", stderr="")
                return run
            with mock.patch.object(matrix.subprocess, "run", fake(f"{child.pid} [dotnet] <defunct>\n")):
                matrix.preflight()  # only a zombie: no exit
            with mock.patch.object(matrix.subprocess, "run", fake(f"{child.pid} [dotnet] <defunct>\n{os.getpid()} dotnet run\n")):
                with self.assertRaises(SystemExit) as e: matrix.preflight()
                self.assertIn(f"{os.getpid()} dotnet run", str(e.exception.code))
                self.assertNotIn("defunct", str(e.exception.code))
        finally:
            child.wait()


# ---------- hostprobe shutdown ----------
@unittest.skipUnless(os.path.exists("/proc/stat") and hasattr(signal, "SIGALRM"), "Linux only")
class HostProbeShutdownTests(unittest.TestCase):
    def start(self, d):
        out = Path(d) / "run.host.csv"
        p = subprocess.Popen([sys.executable, "-B", str(HERE / "hostprobe.py"), "--out", str(out), "--probe-dir", d,
                              "--interval", "0.2", "--fsync-every", "0.05"], stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)
        deadline = time.monotonic() + 15
        while time.monotonic() < deadline and not (out.exists() and out.read_text().count("\n") >= 2): time.sleep(0.02)
        self.assertTrue(out.exists(), "the sampler did not start")
        return p, out

    def stop(self, p, sig, limit=5.0):
        t0 = time.monotonic()
        p.send_signal(sig)
        try:
            rc = p.wait(timeout=limit + 5)
        except subprocess.TimeoutExpired:
            p.kill(); p.wait(); self.fail(f"hostprobe did not exit after {sig!r}")
        took = time.monotonic() - t0
        err = p.stderr.read().decode(); p.stderr.close()
        return rc, took, err

    def test_sigterm_and_sigint_exit_within_seconds_and_clean_up(self):
        for sig in (signal.SIGTERM, signal.SIGINT):
            with self.subTest(sig=sig), tempfile.TemporaryDirectory() as d:
                p, out = self.start(d)
                rc, took, err = self.stop(p, sig)
                self.assertEqual(rc, 0, err)
                self.assertLess(took, 3.0)
                self.assertEqual(sorted(x.name for x in Path(d).iterdir()), ["run.host.csv"])  # the fsync probe file is gone
                self.assertGreaterEqual(hostprobe.summarize(out)["rows"], 1)

    def test_signals_at_random_moments(self):
        rng = random.Random(7)
        with tempfile.TemporaryDirectory() as d:
            procs = []
            for i in range(6):
                sub = Path(d) / str(i); sub.mkdir()
                procs.append(self.start(str(sub)))
            for p, _ in procs:
                time.sleep(rng.uniform(0, 0.25))
                p.send_signal(rng.choice((signal.SIGTERM, signal.SIGINT)))
            for p, _ in procs:
                try:
                    rc = p.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    p.kill(); p.wait(); self.fail("a sampler hung after its signal")
                err = p.stderr.read().decode(); p.stderr.close()
                self.assertEqual(rc, 0, err)

    def test_handler_only_sets_a_flag_and_the_sleep_returns(self):
        sd = hostprobe.Shutdown(grace=0)
        sd.handler(signal.SIGTERM, None)
        self.assertTrue(sd.requested)
        t0 = time.monotonic(); sd.sleep_until(time.monotonic() + 10)
        self.assertLess(time.monotonic() - t0, 0.2)

    def test_in_process_signal_stops_sample_and_restores_handlers(self):
        before = signal.getsignal(signal.SIGTERM)
        with tempfile.TemporaryDirectory() as d:
            out = Path(d) / "run.host.csv"
            timer = threading.Timer(0.6, os.kill, (os.getpid(), signal.SIGTERM))
            timer.start()
            t0 = time.monotonic()
            hostprobe.sample(out, d, interval=0.2, every=0.05)  # no duration: only the signal ends it
            self.assertLess(time.monotonic() - t0, 3.0)
            timer.join()
            self.assertGreaterEqual(hostprobe.summarize(out)["rows"], 1)
        self.assertIs(signal.getsignal(signal.SIGTERM), before)
        self.assertEqual(signal.alarm(0), 0)  # the watchdog was cancelled


if __name__ == "__main__":
    unittest.main()
