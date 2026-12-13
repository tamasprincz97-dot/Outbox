#!/usr/bin/env python3
"""Golden and invariant tests for the .NET 11 runtime-async analysis scripts (review backlog B3).

  python3 -B -m unittest benchmarks/net11-runtime-async/test_analysis.py
  (or, from this directory: python3 -B -m unittest test_analysis)

The data tests read the committed snapshot docs/performance/data/net11-runtime-async-2026-12-09/ and must never
write into it; the snapshot tests check that too.
"""
import json, statistics, subprocess, sys, unittest
from pathlib import Path

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import stats  # noqa: E402

ROOT = HERE.parents[1]
SNAPSHOT = ROOT / "docs/performance/data/net11-runtime-async-2026-12-09"
TABLES = ROOT / "docs/performance/net11-runtime-async-results-2026-12-09-tables.md"


class StatsTests(unittest.TestCase):
    def test_sign_exact_seven_same_signs(self):
        self.assertAlmostEqual(stats.sign_exact([1, 2, 3, 4, 5, 6, 7]), 1 / 64)
        self.assertEqual(stats.sign_exact([1, -1]), 1.0)
        self.assertEqual(stats.sign_exact([0, 0]), 1.0)

    def test_sign_exact_ignores_zeros(self):
        self.assertAlmostEqual(stats.sign_exact([0, 1, 2, 3, 4, 5, 6, 7]), 1 / 64)

    def test_signed_rank_seven_same_signs(self):
        w, p = stats.wilcoxon_signed_rank_exact([3.0, 1.0, 4.0, 1.5, 5.0, 9.0, 2.6])
        self.assertEqual(w, 28)
        self.assertAlmostEqual(p, 1 / 64)

    def test_signed_rank_balanced_is_not_significant(self):
        _, p = stats.wilcoxon_signed_rank_exact([1, -2, 3, -4, 5, -6, 7])
        self.assertGreater(p, 0.5)

    def test_signed_rank_drops_zeros_and_handles_ties(self):
        w, p = stats.wilcoxon_signed_rank_exact([0, 1, 1, 1, 1, 1, 1])
        self.assertEqual(w, 21)  # six tied ranks of 3.5
        self.assertAlmostEqual(p, 2 / 64)

    def test_signed_rank_refuses_more_than_twelve(self):
        with self.assertRaises(ValueError): stats.wilcoxon_signed_rank_exact(list(range(1, 14)))

    def test_hodges_lehmann_is_median_of_walsh_averages(self):
        xs = [1.0, 2.0, 10.0]
        walsh = sorted([1, 2, 10, 1.5, 5.5, 6.0])
        self.assertEqual(stats.hodges_lehmann(xs), statistics.median(walsh))

    def test_walsh_ci_n7_is_third_from_each_end_at_95_3(self):
        xs = [0.3, -1.2, 4.5, 2.2, 7.1, 3.3, 9.9]
        walsh = sorted((xs[i] + xs[j]) / 2 for i in range(7) for j in range(i, 7))
        lo, hi, level = stats.walsh_ci(xs)
        self.assertEqual((lo, hi), (walsh[2], walsh[25]))
        self.assertAlmostEqual(level, 1 - 6 / 128)

    def test_walsh_ci_n3_cannot_reach_95(self):
        lo, hi, level = stats.walsh_ci([1.0, 2.0, 3.0])
        self.assertEqual((lo, hi), (1.0, 3.0))
        self.assertAlmostEqual(level, 0.75)

    def test_order_stat_ci_n7_is_min_max_at_98_4(self):
        xs = [5, 1, 7, 3, 2, 6, 4]
        lo, hi, level = stats.order_stat_ci(xs)
        self.assertEqual((lo, hi), (1, 7))
        self.assertAlmostEqual(level, 1 - 2 / 128)

    def test_order_stat_ci_n20_narrows(self):
        lo, hi, level = stats.order_stat_ci(list(range(1, 21)))
        self.assertEqual((lo, hi), (6, 15))  # x(6), x(15): 95.9%
        self.assertGreaterEqual(level, 0.95)

    def test_ranksum_separated_groups_of_seven(self):
        self.assertAlmostEqual(stats.ranksum_exact([1, 2, 3, 4, 5, 6, 7], [8, 9, 10, 11, 12, 13, 14]), 2 / 3432)

    def test_ranksum_identical_groups(self):
        self.assertAlmostEqual(stats.ranksum_exact([1, 2, 3], [1, 2, 3]), 1.0)

    def test_t_quantile(self):
        self.assertAlmostEqual(stats.t_quantile(0.975, 10), 2.228139, places=5)
        self.assertAlmostEqual(stats.t_quantile(0.975, 1), 12.706205, places=4)
        self.assertAlmostEqual(stats.t_quantile(0.975, 1000), 1.962339, places=4)

    def test_ols_two_groups_is_difference_of_means_with_pooled_sd(self):
        rows = [{"arm": "a", "y": v} for v in (1.0, 2.0, 3.0)] + [{"arm": "b", "y": v} for v in (5.0, 6.0, 7.0, 8.0)]
        fit = stats.ols_contrasts(rows, "y", [("b", "a")])
        c = fit["contrasts"][("b", "a")]
        self.assertAlmostEqual(c["estimate"], 4.5)
        sd = ((2 + 5) / 5) ** 0.5  # pooled: SS 2 + 5, df 5
        self.assertAlmostEqual(fit["residualSd"], sd)
        self.assertEqual(fit["df"], 5)
        half = stats.t_quantile(0.975, 5) * sd * (1 / 3 + 1 / 4) ** 0.5
        self.assertAlmostEqual(c["lo"], 4.5 - half)
        self.assertAlmostEqual(c["hi"], 4.5 + half)

    def test_ols_round_terms_absorb_a_round_shift(self):
        rows = []
        for r, shift in enumerate((0.0, 10.0, -5.0, 3.0)):
            rows += [{"arm": "a", "round": r, "y": 1.0 + shift}, {"arm": "b", "y": 3.0 + shift, "round": r}]
        rows[0]["y"] += 0.5
        fit = stats.ols_contrasts(rows, "y", [("b", "a")], block="round")
        self.assertAlmostEqual(fit["contrasts"][("b", "a")]["estimate"], 2.0 - 0.5 / 4)
        self.assertLess(fit["residualSd"], 1.0)

    def test_ols_covariate(self):
        rows = [{"arm": a, "x": x, "y": (10.0 if a == "b" else 0.0) + 3 * x}
                for a in ("a", "b") for x in (1.0, 2.0, 4.0)]
        rows[0]["y"] += 0.01
        fit = stats.ols_contrasts(rows, "y", [("b", "a")], covariates=["x"])
        self.assertAlmostEqual(fit["contrasts"][("b", "a")]["estimate"], 10.0, places=1)
        self.assertAlmostEqual(fit["slopes"]["x"], 3.0, places=1)

    def test_runs_test_detects_clustering(self):
        clustered = [True] * 5 + [False] * 20 + [True] * 5 + [False] * 20
        alternating = [i % 5 == 0 for i in range(50)]
        self.assertLess(stats.runs_test(clustered)["p"], 0.01)
        self.assertGreater(stats.runs_test(alternating)["p"], 0.5)

    def test_runs_test_small_exact(self):
        # TTFF: 2 runs, n1 = n2 = 2; P(R <= 2) = 2 / C(4, 2)
        self.assertAlmostEqual(stats.runs_test([True, True, False, False])["p"], 2 / 6)

    def test_mad_sd(self):
        self.assertAlmostEqual(stats.mad_sd([1, 2, 3, 4, 100]), 1.4826)

    def test_lag1_autocorrelation(self):
        self.assertAlmostEqual(stats.lag1_autocorrelation([1, -1, 1, -1, 1, -1]), -5 / 6)


def run_script(*args):
    """Runs a script of this folder; returns (exit code, stdout, stderr)."""
    p = subprocess.run([sys.executable, "-B", *map(str, args)], cwd=HERE, capture_output=True, text=True, timeout=600)
    return p.returncode, p.stdout, p.stderr


def snapshot_state():
    """Bytes of every file in the snapshot's top level, plus the git status of the snapshot."""
    files = {p.name: p.read_bytes() for p in SNAPSHOT.iterdir() if p.is_file()}
    status = subprocess.run(["git", "status", "--porcelain", "--", str(SNAPSHOT)], cwd=ROOT, capture_output=True, text=True).stdout
    return files, status


def runs():
    return [json.loads(line) for line in open(SNAPSHOT / "runs.jsonl")]


@unittest.skipUnless(SNAPSHOT.exists(), "snapshot not present")
class SnapshotInvariantTests(unittest.TestCase):
    """Facts of the committed data that the analysis relies on (review §3, N3, F3)."""

    def test_lane_a_summary_is_median_of_batch_100_rows(self):
        import analyze
        checked = mismatched = 0
        for e in runs():
            if e["lane"] != "A" or not e.get("raw"): continue
            d = analyze.local_path(SNAPSHOT, e["path"])
            rows = [r for r in json.loads((d / "samples.json").read_text()) if r["BatchSize"] == 100 and r["PayloadBytes"] == 8192]
            want = statistics.median(r["AllocatedBytesPerOperation"] / 100 for r in rows)
            cpu = statistics.median(r["CpuMicrosecondsPerOperation"] / 100 for r in rows)
            checked += 1
            mismatched += abs(want - e["raw"]["allocBytesPerMsg"]) > 1e-9 or abs(cpu - e["raw"]["cpuMicrosecondsPerMsg"]) > 1e-9
        self.assertEqual((checked, mismatched), (174, 0))

    def test_lane_b_summaries_equal_their_reports(self):
        import analyze
        checked = 0
        for e in runs():
            if e["lane"] != "B": continue
            rep = json.loads(analyze.local_path(SNAPSHOT, e["path"]).read_text())["report"]
            s = e["raw"]
            self.assertEqual(s["p99"], rep["producerCommitToFirstHandlerMs"]["p99"])
            self.assertEqual(s["screen"], rep["sustainableScreen"])
            self.assertEqual(s["allocBytesPerMsg"], rep["cpu"]["allocatedBytesPerMessage"])
            self.assertEqual(s["cpuMicrosecondsPerMsg"], rep["cpu"]["cpuMicrosecondsPerMessage"])
            self.assertEqual(s["gen0"], rep["gc"]["gen0"])
            checked += 1
        self.assertEqual(checked, 197)

    def test_lane_b_disturbance_counts(self):
        import analyze
        bs = analyze.b_runs(SNAPSHOT)
        self.assertEqual(len(bs), 197)
        self.assertEqual(sum(1 for r in bs if r["screen"] is False), 18)
        flagged = [r for r in bs if analyze.disturbed(r, "s2c")]
        self.assertEqual(len(flagged), 52)
        gap = [r["producerCommitP99"] for r in bs if 10.5 < r["producerCommitP99"] < 25.05]  # review: 145 runs <= 10.5 ms, 52 >= 25.1 ms (rounded)
        self.assertEqual(gap, [])
        self.assertEqual(sum(1 for r in bs if r["msPerWalSync"] > 1.0), 46)
        self.assertEqual(sum(1 for r in bs if analyze.disturbed(r, "p99")), 48)

    def test_seeded_shuffle_reproduces_matrix_log_orders(self):
        import verify_arms
        problems, checked = verify_arms.check_orders(SNAPSHOT)
        self.assertEqual(problems, [])
        self.assertEqual(checked, 3 * 7 + 3 * 7 + 2 + 1)  # lane A 3x7, lane B 3x7 at the final rates + round 1 before each step-down, lane C


@unittest.skipUnless(SNAPSHOT.exists() and TABLES.exists(), "snapshot not present")
class AnalyzeTests(unittest.TestCase):
    def test_plan_rule_reproduces_committed_tables_from_line_2(self):
        """The committed tables, apart from the intentional changes of the independent review (finding 1, H1, first
        action 1): the binary screen rows, the new rows (durable screen, batch 1, scope), the rule text, the notes on
        the Q1/Q2 lines, Q1 amqp10 (blocked by n11-shared's 3/7 screen failures) and the sections after lane C."""
        code, out, err = run_script("analyze.py", "--rule", "plan", "--no-write", SNAPSHOT)
        self.assertEqual(code, 0, err)
        want = TABLES.read_text().splitlines()[1:]
        got = out.splitlines()[1:]
        got = got[:got.index("## Lane B screen outcomes (final rate, rounds and A/A; never filtered)") - 1]
        screen_got = [l for l in got if "| B screen failures |" in l]
        got = [l for l in got if "| B durable screen failures |" not in l and "batch 1 (info) |" not in l
               and not l.startswith("- Lane B measurement scope:")]
        notes = ("; not recorded in this session: B durable screen failures",)
        normalized = []
        for l in got:
            if l.startswith("Rule:"): l = l[:l.index(" Binary guards")]
            for n in notes: l = l.replace(n, "")
            if l.startswith("- ") and "; scope: batch 100;" in l:
                head, _, rest = l.partition("; scope: batch 100;")
                l = head + "".join("; " + part for part in rest.split("; ")[1:])
            normalized.append(l)
        amqp_q1 = next(l for l in normalized if l.startswith("- amqp10: **do not adopt**; median saving 262.2"))
        self.assertTrue(amqp_q1.endswith("; guard rails regress: B screen failures (n11-shared 3/7, n11-bcl 0/7 matched rounds)"), amqp_q1)
        normalized[normalized.index(amqp_q1)] = "- amqp10: **adopt**; median saving 262.2 B/msg (rule >= 50), noise 4.7, 7/7 pairs save"
        keep = lambda ls: [l for l in ls if "| B screen failures |" not in l]
        self.assertEqual(keep(normalized), keep(want))
        # the screen rows: failure counts over matched rounds instead of a median effect against an A/A noise floor
        self.assertEqual(len(screen_got), 15)
        self.assertEqual([l.split(" | ")[2] for l in screen_got][:3], ["fails 3/7 vs 0/7", "fails 0/7 vs 0/7", "fails 0/7 vs 1/7"])
        self.assertTrue(screen_got[0].endswith("| REGRESSES (blocks) |"))

    def test_title_names_the_directory_not_the_absolute_path(self):
        code, out, _ = run_script("analyze.py", "--no-write", SNAPSHOT)
        self.assertEqual(out.splitlines()[0], f"# .NET 11 runtime-async results ({SNAPSHOT.name})")

    def test_does_not_write_into_the_snapshot(self):
        before = snapshot_state()
        for args in (["--no-write"], [], ["--rule", "plan"]):
            code, _, err = run_script("analyze.py", *args, SNAPSHOT)
            self.assertEqual(code, 0, err)
        self.assertEqual(snapshot_state(), before)

    def test_out_writes_only_there(self):
        import tempfile
        with tempfile.TemporaryDirectory() as tmp:
            target = Path(tmp) / "r.md"
            code, out, err = run_script("analyze.py", "--out", target, SNAPSHOT)
            self.assertEqual(code, 0, err)
            self.assertEqual(target.read_text() + "\n", out)

    def test_self_test(self):
        code, out, err = run_script("analyze.py", "--self-test")
        self.assertEqual(code, 0, err)
        self.assertIn("self-test ok", out)

    def test_exact_rule_nats_cpu_c2_moves(self):
        import analyze
        data = analyze.load(SNAPSHOT)
        r = analyze.compare_exact(data["A"]["nats"], "n11-shared", "n10-shared", "cpuMicrosecondsPerMsg", True, "A", "s2c")
        self.assertEqual(r["verdict"], "REGRESSES")
        self.assertTrue(r["moves"])

    def test_exact_rule_amqp_c3_lane_b_alloc_is_inconclusive_at_n3(self):
        import analyze
        data = analyze.load(SNAPSHOT)
        r = analyze.compare_exact(data["B"]["amqp10"], "ra-keep", "n11-shared", "allocBytesPerMsg", True, "B", "s2c")
        self.assertEqual(r["n"], 3)
        self.assertEqual(r["verdict"], "inconclusive")
        self.assertEqual(len(r["dropped"]), 4)

    def test_p99_rule_refused_for_the_p99_metric(self):
        import analyze
        data = analyze.load(SNAPSHOT)
        r = analyze.compare_exact(data["B"]["nats"], "ra-keep", "n11-shared", "p99", True, "B", "p99")
        self.assertEqual(r["verdict"], "refused")

    def test_exact_intervals_match_the_review(self):
        import analyze
        data = analyze.load(SNAPSHOT)
        a = data["A"]
        # D1: [min, max] of the 7 C1 allocation effects is a 98.4% interval
        e = analyze.effects(a["amqp10"], "n11-shared", "n11-bcl", "allocBytesPerMsg")
        lo, hi, level = stats.order_stat_ci(e)
        self.assertEqual((round(lo, 1), round(hi, 1), round(level, 3)), (-265.3, -259.6, 0.984))
        # F1: NATS CPU n11 - n10, HL interval 95.3%
        for new, old, want in (("n11-bcl", "n10-bcl", (5.0, 10.7)), ("n11-shared", "n10-shared", (4.8, 35.9))):
            lo, hi, level = stats.walsh_ci(analyze.effects(a["nats"], new, old, "cpuMicrosecondsPerMsg"))
            self.assertEqual((round(lo, 1), round(hi, 1), round(level, 3)), want + (0.953,))


@unittest.skipUnless(SNAPSHOT.exists(), "snapshot not present")
class ReanalyzeTests(unittest.TestCase):
    out = {}

    @classmethod
    def setUpClass(cls):
        before = snapshot_state()
        for rule in ("s2c", "screen", "p99", "wal"):
            cls.out[rule] = run_script("reanalyze.py", SNAPSHOT, "--clean", rule)
        cls.unchanged = snapshot_state() == before

    def test_runs_under_every_rule_without_writing(self):
        for rule, (code, out, err) in self.out.items():
            self.assertEqual(code, 0, f"{rule}: {err}")
            self.assertIn("## 2b. Arm-effects model", out)
        self.assertTrue(self.unchanged)

    def test_no_bootstrap_left(self):
        self.assertNotIn("bootstrap", self.out["s2c"][1].lower())
        import reanalyze
        self.assertFalse(hasattr(reanalyze, "boot_ci"))

    def test_default_rule_is_s2c(self):
        code, out, err = run_script("reanalyze.py", SNAPSHOT, "--only", "1")
        self.assertEqual(code, 0, err)
        self.assertIn("stall rule for sections 2 and 3: **s2c**", out)

    def test_model_reproduces_d4_nats(self):
        import analyze, reanalyze
        fit = reanalyze.model_fit(analyze.load(SNAPSHOT)["B"]["nats"], "allocBytesPerMsg", "s2c")
        c = fit["contrasts"][("ra-keep", "n11-shared")]
        self.assertEqual((round(c["estimate"]), round(c["lo"]), round(c["hi"])), (90, 40, 140))

    def test_model_amqp_under_s2c(self):
        # The review's F5/D5 point estimates (C1 -477, C2 -190, C3 +75, C5 +530) reproduce. Its C4 +1,018 and F10 +412
        # keep run 0116 (ra-all round 6, producer-commit p99 30.2 ms), which s2c drops; without it they are +1,050 and
        # +444, and every AMQP interval is about 1-2% narrower (residual SD 124.7, not 126).
        import analyze, reanalyze
        fit = reanalyze.model_fit(analyze.load(SNAPSHOT)["B"]["amqp10"], "allocBytesPerMsg", "s2c")
        got = {k: tuple(round(v[f]) for f in ("estimate", "lo", "hi")) for k, v in fit["contrasts"].items()}
        self.assertEqual(got[("n11-shared", "n11-bcl")], (-477, -672, -281))
        self.assertEqual(got[("n11-shared", "n10-shared")], (-190, -371, -9))
        self.assertEqual(got[("ra-keep", "n11-shared")], (75, -101, 252))
        self.assertEqual(got[("ra-all", "n11-shared")], (1050, 869, 1231))
        self.assertEqual(got[("ra-keep-pubra", "ra-keep")], (530, 370, 691))
        self.assertEqual(got[("ra-all", "ra-keep-pubra")], (444, 279, 609))
        self.assertEqual(fit["contrasts"][("ra-all", "n11-shared")]["n"], 6)

    def test_episode_table_and_conditional_rate(self):
        import analyze, reanalyze
        eps = reanalyze.episodes(analyze.b_runs(SNAPSHOT), "s2c")
        self.assertEqual(len(eps), 21)
        self.assertTrue(all(1 <= len(e["runs"]) <= 3 for e in eps))

    def test_lane_c_identical_code_pairs(self):
        import reanalyze
        pairs = reanalyze.lane_c_pairs(SNAPSHOT)
        self.assertEqual(len(pairs), 151)
        self.assertTrue(all(p["allocEqual"] for p in pairs))

    def test_lane_a_outlier_samples(self):
        import reanalyze
        samples, outliers = reanalyze.lane_a_outliers(SNAPSHOT)
        self.assertEqual((samples, len(outliers)), (870, 18))

    def test_zero_effects_do_not_count_as_agreeing(self):
        self.assertIn("0+/0-", stats.format_paired([0.0, 0.0, 0.0]))


@unittest.skipUnless(SNAPSHOT.exists(), "snapshot not present")
class VerifyArmsTests(unittest.TestCase):
    def test_snapshot_verifies(self):
        code, out, err = run_script("verify_arms.py", SNAPSHOT)
        self.assertEqual(code, 0, out + err)
        self.assertIn("371/371", out)

    def test_tampered_copy_fails(self):
        import shutil, tempfile
        with tempfile.TemporaryDirectory() as tmp:
            copy = Path(tmp) / SNAPSHOT.name
            shutil.copytree(SNAPSHOT, copy, ignore=shutil.ignore_patterns("laneC", "*.pg-io.csv"))
            (copy / "laneC").mkdir()
            p = copy / "arms/ra-keep/arm-check-A.json"
            d = json.loads(p.read_text())
            d["publishers"][0]["lowering"] = "runtimeAsync"
            p.write_text(json.dumps(d))
            code, out, err = run_script("verify_arms.py", copy, "--skip-lane-c")
            self.assertNotEqual(code, 0)
            self.assertIn("ra-keep", out + err)


if __name__ == "__main__":
    unittest.main()
