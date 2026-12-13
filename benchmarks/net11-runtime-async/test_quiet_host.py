#!/usr/bin/env python3
"""Tests of benchmarks/run-quiet-host.sh's resume binding and verdict withholding (PR 40 review, P2 and the second P1).

  cd benchmarks/net11-runtime-async && python3 -B -m unittest test_quiet_host -v

The script runs for real in a temporary results folder: --dry-run --resume for the source binding (nothing measured),
--only analysis on matrix.py sessions written by FakeHost (test_sessions) for the verdict, and --only package for the
manifest. No Docker or dotnet run is needed.
"""
import json, os, shutil, subprocess, sys, tempfile, unittest
from pathlib import Path

sys.dont_write_bytecode = True
HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
SCRIPT = REPO / "benchmarks" / "run-quiet-host.sh"
sys.path.insert(0, str(HERE))
import matrix  # noqa: E402
import test_sessions  # noqa: E402


def script(*args):
    env = dict(os.environ, PYTHONDONTWRITEBYTECODE="1")
    p = subprocess.run(["bash", str(SCRIPT), *args], cwd=REPO, env=env, capture_output=True, text=True, timeout=600)
    return p.returncode, p.stdout, p.stderr


def source_id():
    s = matrix.source_state(REPO)
    return s["commit"] or "unknown", s["dirtyDigest"] or "unknown"


@unittest.skipUnless(shutil.which("bash") and shutil.which("git") and (REPO / ".git").exists(), "needs bash and a git checkout")
class ResumeSourceTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.out = Path(self.tmp.name) / "run"
        self.out.mkdir()
        (self.out / "options.env").write_text("smoke=0\nshort=0\nmicro_rounds=10\nhost_class=dedicated\nseed=\nprobe_seconds=60\n")
        (self.out / "status.tsv").write_text("micro-p09-srv\tdone\t2026-12-10 23:42:33\t2026-12-10 23:54:37\t724\t0\n")

    def tearDown(self):
        self.tmp.cleanup()

    def resume(self):
        return script("--out", str(self.out), "--resume", "--dry-run", "--only", "micro-p09-srv")

    def test_a_done_step_from_another_source_is_not_skipped(self):
        commit, digest = source_id()
        (self.out / "sources.tsv").write_text(f"micro-p09-srv\t{'0' * 40}\t{digest}\t2026-12-10 23:42:33\n")
        code, out, err = self.resume()
        self.assertEqual(code, 2, out + err)
        self.assertIn("--resume: these done steps were measured from another source than this checkout", err)
        self.assertIn(f"micro-p09-srv: {'0' * 12} dirty {digest[:12]}", err)
        # the same commit with another uncommitted state is another source too
        (self.out / "sources.tsv").write_text(f"micro-p09-srv\t{commit}\t{'f' * 64}\t2026-12-10 23:42:33\n")
        code, out, err = self.resume()
        self.assertEqual(code, 2, out + err)

    def test_filtered_measurement_checks_the_whole_folder_but_reporting_can_resume(self):
        commit, digest = source_id()
        sources = self.out / "sources.tsv"
        for previous, state in (("0" * 40, digest), (commit, "f" * 64)):
            sources.write_text(f"micro-p09-srv\t{previous}\t{state}\t2026-12-10 23:42:33\n")
            for filters in (("--only", "matrix-main"), ("--skip", "micro")):
                with self.subTest(previous=previous, filters=filters):
                    code, out, err = script("--out", str(self.out), "--resume", "--dry-run", *filters)
                    self.assertEqual(code, 2, out + err)
                    self.assertIn("micro-p09-srv:", err)
                    self.assertNotIn("== [matrix-main]", out)
        code, out, err = script("--out", str(self.out), "--resume", "--dry-run", "--only", "analysis,package")
        self.assertEqual(code, 0, out + err)
        sources.write_text(f"micro-p09-srv\t{commit}\t{digest}\t2026-12-10 23:42:33\n")
        code, out, err = script("--out", str(self.out), "--resume", "--dry-run", "--only", "matrix-main")
        self.assertEqual(code, 0, out + err)
        self.assertIn("== [matrix-main]", out)

    def test_a_done_step_from_this_source_is_skipped(self):
        commit, digest = source_id()
        (self.out / "sources.tsv").write_text(f"micro-p09-srv\t{'0' * 40}\t{digest}\t2026-12-10 22:00:00\n"
                                              f"micro-p09-srv\t{commit}\t{digest}\t2026-12-10 23:42:33\n")  # the last line counts
        code, out, err = self.resume()
        self.assertEqual(code, 0, out + err)
        self.assertIn(f"skip micro-p09-srv (done, from {commit[:12]} dirty {digest[:12]})", out)

    def test_a_run_from_before_sources_tsv_is_named(self):
        code, out, err = self.resume()
        self.assertEqual(code, 0, out + err)
        self.assertIn("WARNING: done step(s) without a recorded source (a run from before sources.tsv): micro-p09-srv", out)
        self.assertIn("skip micro-p09-srv (done, from a source not recorded)", out)


@unittest.skipUnless(shutil.which("bash") and shutil.which("git") and (REPO / ".git").exists()
                     and (test_sessions.SNAP / "arms").exists(), "needs bash, a git checkout and the snapshot")
class AnalysisVerdictTests(unittest.TestCase):
    def test_rejected_rate_deadlines_do_not_withhold_the_lower_rate_verdict(self):
        def fail(label, rate, name):
            if label in matrix.REFERENCE_ARMS and rate == 3000 and "-round1-" in name:
                return 1, test_sessions.OVERLOAD

        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "run"
            session = out / "2-matrix" / "main"
            code, log = test_sessions.run_matrix(session, test_sessions.DECISION_ARGS,
                                                 test_sessions.DecisionHost(session, fail=fail))
            self.assertEqual(code, 0, log[-2000:])
            code, stdout, err = script("--out", str(out), "--only", "analysis")
            self.assertEqual(code, 0, stdout + err)
            analysis = out / "4-analysis" / "main"
            self.assertFalse((analysis / "analyze-exact.UNVERIFIED.md").exists())
            verdict = (analysis / "analyze-exact.md").read_text()
            self.assertIn("Lane B amqp10: rate 2500", verdict)
            self.assertIn("amqp10: **adopt**", verdict)

    def test_a_session_that_fails_verification_gets_no_verdict(self):
        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "run"
            for name in ("good", "bad"):
                session = out / "2-matrix" / name
                code, log = test_sessions.run_matrix(session, test_sessions.VARIANTS["lane-a-single"])
                self.assertEqual(code, 0, log)
            bad = out / "2-matrix" / "bad"
            e = next(e for e in test_sessions.runs_of(bad) if e["phase"] == "round")
            arm = Path(e["path"]) / "arm.json"
            d = json.loads(arm.read_text()); d["publishers"][0]["builder"] = "PoolingAsyncValueTaskMethodBuilder`1"
            arm.write_text(json.dumps(d))
            (out / "4-analysis" / "bad").mkdir(parents=True)
            (out / "4-analysis" / "bad" / "analyze-exact.md").write_text("an earlier sitting's verdict\n")

            code, stdout, err = script("--out", str(out), "--only", "analysis")
            self.assertEqual(code, 1, stdout + err)
            self.assertIn("verdicts WITHHELD (verify_arms failed): bad;", stdout)
            self.assertIn("analyze.py: verdict WITHHELD (verify_arms failed); diagnostic report only:", stdout)
            analysis = out / "4-analysis"
            self.assertTrue((analysis / "good" / "analyze-exact.md").exists())
            self.assertFalse((analysis / "good" / "analyze-exact.UNVERIFIED.md").exists())
            self.assertFalse((analysis / "bad" / "analyze-exact.md").exists())
            text = (analysis / "bad" / "analyze-exact.UNVERIFIED.md").read_text()
            self.assertTrue(text.startswith("> **NOT A VALID VERDICT.** verify_arms.py failed on this session"), text[:200])
            self.assertIn("FAILED", (analysis / "bad" / "verify-arms.txt").read_text())

            commit, digest = source_id()
            sources = (out / "sources.tsv").read_text().splitlines()
            self.assertEqual([line.split("\t")[:3] for line in sources], [["analysis", commit, digest]])
            code, stdout, err = script("--out", str(out), "--resume", "--only", "package")
            self.assertEqual(code, 0, stdout + err)
            manifest = (out / "MANIFEST.md").read_text()
            self.assertIn("| Step | State | Started | Ended | Seconds | Exit | Source |", manifest)
            self.assertRegex(manifest, rf"\| analysis \| failed \|.*\| 1 \| {commit[:12]} dirty {digest[:12]} \|")
            self.assertIn("- Script (the packaging checkout): ", manifest)
            self.assertIn("- Measured from 0 distinct source(s)", manifest)  # analysis and package measure nothing


if __name__ == "__main__":
    unittest.main()
