#!/usr/bin/env python3
"""Data-only regression tests for the Q1/Q2 verdict rules (independent review 2026-12-09, new finding 1, H1, first
action 1): the binary screen guard, minimum coverage of the guards a question needs, zero denominators, the durable
screen, the measurement scope and the effect-vector output. Synthetic sessions only; nothing is read from disk except
where a test names the committed snapshot.

  cd benchmarks/net11-runtime-async && python3 -B -m unittest test_verdicts -v
"""
import sys, unittest
from pathlib import Path

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import analyze  # noqa: E402

SNAPSHOT = HERE.parents[1] / "docs/performance/data/net11-runtime-async-2026-12-09"
RULES = (("plan", "none"), ("exact", "s2c"))


def session(**kw):
    return analyze.synthetic_session(**kw)


def verdicts(data, rule, clean):
    res = analyze.analyze(data, rule, clean)
    return res, {t: analyze.q1(res, t, rule)[0] for t in analyze.TRANSPORTS}, {t: analyze.q2(res, t)[0] for t in analyze.TRANSPORTS}


class BaselineTests(unittest.TestCase):
    def test_clean_synthetic_session_adopts_and_keeps_q2(self):
        for rule, clean in RULES:
            with self.subTest(rule=rule):
                _, q1s, q2s = verdicts(session(), rule, clean)
                self.assertEqual(set(q1s.values()), {"adopt"}, q1s)
                self.assertEqual(set(q2s.values()), {"at least as good"}, q2s)


class BinaryScreenTests(unittest.TestCase):
    """Finding 1: the control's A/A pair fails/passes (noise 1 for a 0/1 metric) and all seven candidate screens fail."""

    def data(self):
        d = session()
        for t in analyze.TRANSPORTS:
            b = d["B"][t]
            b["aa"]["n11-bcl"][1]["screen"] = False  # A/A 0070/0071: fail / pass
            for r in range(1, 8): b["rounds"]["n11-shared"][r]["screen"] = False
        return d

    def test_seven_newly_failed_screens_block_adoption(self):
        for rule, clean in RULES:
            with self.subTest(rule=rule):
                res, q1s, _ = verdicts(self.data(), rule, clean)
                self.assertTrue(res[("C1", "amqp10", "B.screenFail")]["regresses"])
                self.assertEqual(set(q1s.values()), {"do not adopt"}, q1s)
                why = analyze.q1(res, "amqp10", rule)[1]
                self.assertTrue(any("screen failures" in w for w in why), why)

    def test_one_extra_failure_blocks(self):
        d = session()
        d["B"]["nats"]["rounds"]["n11-shared"][4]["screen"] = False
        for rule, clean in RULES:
            with self.subTest(rule=rule):
                res, q1s, _ = verdicts(d, rule, clean)
                r = res[("C1", "nats", "B.screenFail")]
                self.assertEqual((r["failsArm"], r["failsAgainst"], r["n"]), (1, 0, 7))
                self.assertEqual(q1s["nats"], "do not adopt")
                self.assertEqual(q1s["amqp10"], "adopt")

    def test_equal_failures_do_not_block(self):
        d = session()
        d["B"]["nats"]["rounds"]["n11-shared"][4]["screen"] = False
        d["B"]["nats"]["rounds"]["n11-bcl"][2]["screen"] = False
        _, q1s, _ = verdicts(d, "plan", "none")
        self.assertEqual(q1s["nats"], "adopt")

    def test_screen_outcomes_are_never_filtered(self):
        """A screen failure with a disturbed s2c (the usual pairing) still counts under the s2c rule."""
        d = session()
        s = d["B"]["dekaf"]["rounds"]["n11-shared"][3]
        s.update(screen=False, producerCommitP99=900.0)
        res, q1s, _ = verdicts(d, "exact", "s2c")
        r = res[("C1", "dekaf", "B.screenFail")]
        self.assertEqual((r["failsArm"], r["n"]), (1, 7))
        self.assertEqual(q1s["dekaf"], "do not adopt")


class CoverageTests(unittest.TestCase):
    def test_no_lane_b_is_inconclusive(self):
        d = session()
        del d["B"]
        for rule, clean in RULES:
            with self.subTest(rule=rule):
                _, q1s, q2s = verdicts(d, rule, clean)
                self.assertEqual(set(q1s.values()), {"inconclusive"}, q1s)
                self.assertEqual(set(q2s.values()), {"inconclusive"}, q2s)

    def test_one_transport_without_lane_b(self):
        d = session()
        del d["B"]["dekaf"]
        _, q1s, q2s = verdicts(d, "plan", "none")
        self.assertEqual((q1s["dekaf"], q1s["nats"]), ("inconclusive", "adopt"))
        self.assertEqual((q2s["dekaf"], q2s["nats"]), ("inconclusive", "at least as good"))

    def test_sparse_lane_b_is_inconclusive(self):
        """Six lane A pairs and one lane B pair (review: Q2 said at least as good)."""
        d = session()
        for t in analyze.TRANSPORTS:
            for arm in d["A"][t]["rounds"]: d["A"][t]["rounds"][arm].pop(7)
            for arm in d["B"][t]["rounds"]:
                for r in range(2, 8): d["B"][t]["rounds"][arm].pop(r)
        for rule, clean in RULES:
            with self.subTest(rule=rule):
                res, q1s, q2s = verdicts(d, rule, clean)
                self.assertEqual(set(q2s.values()), {"inconclusive"}, q2s)
                self.assertEqual(set(q1s.values()), {"inconclusive"}, q1s)
                why = analyze.q2(res, "nats")[1]
                self.assertTrue(any("1 usable pair" in w and "B p99" in w for w in why), why)

    def test_filtered_lane_b_below_the_minimum_is_inconclusive(self):
        """Under s2c three of the seven lane B rounds of the candidate are disturbed: 4 pairs < 6."""
        d = session()
        for r in (1, 2, 3): d["B"]["amqp10"]["rounds"]["n11-shared"][r]["producerCommitP99"] = 50.0
        _, q1s, _ = verdicts(d, "exact", "s2c")
        self.assertEqual(q1s["amqp10"], "inconclusive")
        _, q1s, _ = verdicts(d, "plan", "none")
        self.assertEqual(q1s["amqp10"], "adopt")

    def test_minimum_is_where_a_signed_rank_p_can_reach_alpha(self):
        self.assertEqual(analyze.MIN_PAIRS, 6)
        self.assertLessEqual(analyze.min_signed_rank_p(analyze.MIN_PAIRS), analyze.ALPHA)
        self.assertGreater(analyze.min_signed_rank_p(analyze.MIN_PAIRS - 1), analyze.ALPHA)

    def test_p99_rule_leaves_the_p99_guard_uncovered(self):
        _, q1s, q2s = verdicts(session(), "exact", "p99")
        self.assertEqual(set(q1s.values()), {"inconclusive"})
        self.assertEqual(set(q2s.values()), {"inconclusive"})


class DenominatorTests(unittest.TestCase):
    def test_zero_reference_p99_does_not_crash(self):
        d = session()
        for t in analyze.TRANSPORTS:
            for arm in ("ra-keep", "ra-keep-pubra"):  # both C5 arms: no regression, only an undefined relative effect
                for s in d["B"][t]["rounds"][arm].values(): s["p99"] = 0.0
        for rule, clean in RULES:
            with self.subTest(rule=rule):
                res, _, q2s = verdicts(d, rule, clean)
                self.assertEqual(set(q2s.values()), {"inconclusive"}, q2s)
                self.assertTrue(any("n/a" in w for w in analyze.q2(res, "amqp10")[1]))
                text = analyze.report("synthetic", d, res, rule, clean)
                self.assertIn("n/a", text)

    def test_none_values_do_not_crash(self):
        d = session()
        for s in d["B"]["nats"]["rounds"]["ra-keep"].values(): s["p99"] = None
        d["A"]["nats"]["rounds"]["ra-keep"][1]["cpuMicrosecondsPerMsg"] = 0.0
        for rule, clean in RULES:
            res = analyze.analyze(d, rule, clean)
            analyze.report("synthetic", d, res, rule, clean)
            self.assertEqual(analyze.q2(res, "nats")[0], "inconclusive")


class DurableScreenTests(unittest.TestCase):
    def test_not_recorded_in_the_session_is_reported_not_missing(self):
        res, q1s, _ = verdicts(session(), "plan", "none")
        self.assertEqual(res[("C1", "amqp10", "B.durableScreenFail")]["verdict"], "not recorded")
        self.assertEqual(q1s["amqp10"], "adopt")
        self.assertTrue(any("not recorded" in w for w in analyze.q1(res, "amqp10")[1]))

    def test_durable_failures_block(self):
        d = session(durable=True)
        for r in (2, 5): d["B"]["nats"]["rounds"]["n11-shared"][r]["durableScreen"] = False
        res, q1s, _ = verdicts(d, "plan", "none")
        self.assertTrue(res[("C1", "nats", "B.durableScreenFail")]["regresses"])
        self.assertEqual(q1s["nats"], "do not adopt")
        self.assertEqual(q1s["amqp10"], "adopt")

    def test_recorded_elsewhere_but_missing_here_is_inconclusive(self):
        d = session(durable=True)
        for s in d["B"]["dekaf"]["rounds"]["n11-shared"].values(): s["durableScreen"] = None
        _, q1s, _ = verdicts(d, "plan", "none")
        self.assertEqual(q1s["dekaf"], "inconclusive")
        self.assertEqual(q1s["nats"], "adopt")

    def test_b_fields_read_the_durable_gate_and_both_wal_names(self):
        rep = {"durableScreen": False, "durableScreenReasons": ["settlement p99 1200 ms > 100"], "sustainableScreenReasons": [],
               "scheduledToBusinessCommitMs": {"p50": 3, "p95": 9, "p99": 1171.0, "max": 2000},
               "scheduledToSettlementMs": {"p99": 1300.0}, "windowBusinessCommits": 19000, "windowSettlements": 18990,
               "durableScreenBudgetMs": 100, "measurementScope": "load+drain", "processScopes": {"load": {"cpuMs": 1}},
               "postgresDisk": {"walSyncTimeRatio": 0.8}}
        f = analyze.b_fields(rep)
        self.assertEqual((f["durableScreen"], f["durableP99"], f["settlementP99"], f["walSyncTimeRatio"], f["measurementScope"]),
                         (False, 1171.0, 1300.0, 0.8, "load+drain"))
        self.assertEqual(analyze.b_fields({"postgresDisk": {"walSyncTimeShare": 1.0445}})["walSyncTimeRatio"], 1.0445)
        self.assertEqual(analyze.b_fields({})["measurementScope"], analyze.LEGACY_SCOPE)
        self.assertIsNone(analyze.b_fields({})["durableScreen"])
        self.assertEqual(analyze.value({"durableScreen": False}, "durableScreenFail"), 1)
        self.assertIsNone(analyze.value({"screen": True}, "durableScreenFail"))

    def test_failure_reasons_are_printed(self):
        d = session(durable=True)
        s = d["B"]["nats"]["rounds"]["n11-shared"][2]
        s.update(durableScreen=False, durableScreenReasons=["business commit p99 1171 ms > 100 ms"], run="0220")
        res = analyze.analyze(d, "plan", "none")
        text = analyze.report("synthetic", d, res, "plan", "none")
        self.assertIn("business commit p99 1171 ms > 100 ms", text)


class ScopeTests(unittest.TestCase):
    def test_mixed_scopes_are_refused(self):
        d = session()
        for s in d["B"]["amqp10"]["rounds"]["n11-shared"].values(): s["measurementScope"] = "load+drain"
        for rule, clean in RULES:
            with self.subTest(rule=rule):
                res, q1s, _ = verdicts(d, rule, clean)
                r = res[("C1", "amqp10", "B.p99")]
                self.assertEqual(r["verdict"], "scope mismatch")
                self.assertIn("load+drain+verification", r["scopeError"])
                self.assertEqual(q1s["amqp10"], "inconclusive")
                self.assertEqual(q1s["nats"], "adopt")
                self.assertIn("measurement scope differs", analyze.report("synthetic", d, res, rule, clean))

    def test_one_new_scope_throughout_is_fine(self):
        d = session()
        for t in analyze.TRANSPORTS:
            for part in ("rounds", "aa"):
                for per in d["B"][t][part].values():
                    for s in per.values(): s["measurementScope"] = "load+drain"
        _, q1s, _ = verdicts(d, "plan", "none")
        self.assertEqual(set(q1s.values()), {"adopt"})


class OutputTests(unittest.TestCase):
    def test_vectors_and_counts_are_printed(self):
        d = session()
        d["B"]["nats"]["rounds"]["n11-shared"][1]["producerCommitP99"] = 50.0
        res = analyze.analyze(d, "exact", "s2c")
        text = analyze.report("synthetic", d, res, "exact", "s2c")
        self.assertIn("## Effect vectors", text)
        line = next(l for l in text.splitlines() if l.startswith("| C1 | nats | B p99 ms |"))
        self.assertIn("all: n 7 (n11-shared 7, n11-bcl 7)", line)
        self.assertIn("s2c: n 6 (n11-shared 6, n11-bcl 7)", line)
        self.assertIn("A alloc B/dispatch, batch 1", text)

    def test_self_test_runs_these_cases(self):
        analyze.self_test()


@unittest.skipUnless(SNAPSHOT.exists(), "snapshot not present")
class SnapshotVerdictTests(unittest.TestCase):
    def test_amqp_c1_screen_failures_block_q1(self):
        data = analyze.load(SNAPSHOT)
        for rule, clean in RULES:
            res = analyze.analyze(data, rule, clean)
            r = res[("C1", "amqp10", "B.screenFail")]
            self.assertEqual((r["failsArm"], r["failsAgainst"], r["n"]), (3, 0, 7))
            self.assertEqual(analyze.q1(res, "amqp10", rule)[0], "do not adopt")

    def test_batch_1_rows_are_kept(self):
        data = analyze.load(SNAPSHOT)
        res = analyze.analyze(data, "exact", "s2c")
        r = res[("C1", "amqp10", "b1AllocBytesPerMsg")]
        self.assertEqual(r["n"], 7)
        self.assertLess(abs(r["median"]), 50)  # D1: below the 50 B/msg floor at batch 1

    def test_snapshot_scope_is_legacy(self):
        data = analyze.load(SNAPSHOT)
        self.assertEqual({s["measurementScope"] for rounds in data["B"]["nats"]["rounds"].values() for s in rounds.values()},
                         {analyze.LEGACY_SCOPE})


if __name__ == "__main__":
    unittest.main()
