#!/usr/bin/env python3
"""python docs/performance/data/protopromise/test_build.py"""
import os
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import build  # noqa: E402


class Verdict(unittest.TestCase):
    def test_a_large_gain_in_too_few_rounds_is_no_difference(self):
        self.assertEqual("no difference (ahead in 8 of 10 rounds)", build.epyc_verdict(0.712, 8))

    def test_a_large_gain_in_nine_rounds_is_faster(self):
        self.assertEqual("faster", build.epyc_verdict(0.712, 9))

    def test_a_large_loss_behind_in_every_round_is_slower(self):
        self.assertEqual("slower", build.epyc_verdict(3.1, 0))

    def test_p04_at_16_in_flight_keeps_the_sources_no_difference(self):
        row = next(r for r in build.rows if r["id"] == "epyc10|P04|InFlight=16|AsyncPromise")
        self.assertTrue(row["verdict"].startswith("no difference"))


class Paths(unittest.TestCase):
    def test_metadata_goes_beside_the_output(self):
        with tempfile.TemporaryDirectory() as d:
            out = os.path.join(d, "scratch.csv")
            build.main(out)
            self.assertIn("epyc10|", Path(out).read_text())
            self.assertIn("run,order,label", Path(d, "protopromise-runs.csv").read_text())

    def test_the_default_name_keeps_its_metadata_name(self):
        meta = build.runs_path(os.path.join("x", "protopromise-all-runs.csv"))
        self.assertEqual("protopromise-runs.csv", os.path.basename(meta))

    def test_an_output_named_like_the_metadata_is_refused(self):
        with self.assertRaises(SystemExit):
            build.runs_path(os.path.join("x", "protopromise-runs.csv"))


if __name__ == "__main__":
    unittest.main()
