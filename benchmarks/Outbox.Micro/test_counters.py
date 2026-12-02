#!/usr/bin/env python3
"""python benchmarks/Outbox.Micro/test_counters.py"""
import csv
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import counters  # noqa: E402

HEADER = ["class", "case", "arm", "block", "ns", "instructions", "cycles", "branch_misses", "bytes", "multiplexed"]


def write_csv(path, arms, blocks=40, instructions=True):
    """arms: {name: ns per op, or a function of the block giving it}."""
    with open(path, "w", newline="") as f:
        w = csv.writer(f)
        w.writerow(HEADER)
        for block in range(blocks):
            for arm, ns in arms.items():
                value = ns(block) if callable(ns) else ns
                w.writerow(["X01_Item", "-", arm, block, value, value * 3 if instructions else 0,
                            value * 2 if instructions else 0, 1 if instructions else 0, 0, 0])


def table_rows(text, title):
    """The rows of the table under a heading that contains title, as {arm: [cells]}."""
    lines = text.splitlines()
    start = next(i for i, l in enumerate(lines) if l.startswith("## ") and title in l)
    rows = {}
    for line in lines[start + 1:]:
        if line.startswith("## "):
            break
        if line.startswith("| ") and not line.startswith("| Arm") and not line.startswith("| ---"):
            cells = [c.strip() for c in line.strip("|").split("|")]
            rows[cells[0]] = cells
    return rows


class Report(unittest.TestCase):
    def run_report(self, arms, threshold=None, **kw):
        with tempfile.TemporaryDirectory() as d:
            src, out = Path(d, "a.csv"), Path(d, "out.md")
            write_csv(src, arms, **kw)
            args = [str(src), str(out)] if threshold is None else [str(src), str(out), "--threshold", str(threshold)]
            counters.main(["report", *args])
            return out.read_text()

    def test_a_clearly_faster_arm_is_faster(self):
        text = self.run_report({"Control": 100.0, "ControlAgain": lambda b: 100.0 + (b % 3 - 1), "Fast": 70.0})
        self.assertIn("faster", table_rows(text, "X01_Item")["Fast"][-1])

    def test_a_clearly_slower_arm_is_slower(self):
        text = self.run_report({"Control": 100.0, "ControlAgain": 100.0, "Slow": 130.0})
        self.assertIn("slower", table_rows(text, "X01_Item")["Slow"][-1])

    def test_a_gain_below_the_threshold_shows_no_difference(self):
        text = self.run_report({"Control": 100.0, "ControlAgain": 100.0, "Close": 97.0})
        self.assertIn("no difference shown", table_rows(text, "X01_Item")["Close"][-1])

    def test_the_threshold_can_be_lowered(self):
        text = self.run_report({"Control": 100.0, "ControlAgain": 100.0, "Close": 97.0}, threshold=0.01)
        self.assertIn("faster", table_rows(text, "X01_Item")["Close"][-1])

    def test_an_aa_arm_that_strays_raises_the_bar(self):
        # The A/A arm reads 8% apart, so a 10% gain is inside twice its spread.
        text = self.run_report({"Control": 100.0, "ControlAgain": 108.0, "Fast": 90.0})
        self.assertIn("no difference shown", table_rows(text, "X01_Item")["Fast"][-1])

    def test_an_arm_ahead_in_too_few_blocks_shows_no_difference(self):
        # Median 30% ahead, but behind in every third block.
        text = self.run_report({"Control": 100.0, "Mixed": lambda b: 130.0 if b % 3 == 0 else 70.0})
        self.assertIn("no difference shown", table_rows(text, "X01_Item")["Mixed"][-1])

    def test_a_time_only_csv_reports_time_and_no_counter_columns(self):
        text = self.run_report({"Control": 100.0, "Fast": 70.0}, instructions=False)
        self.assertNotIn("Instructions ratio", text)
        self.assertIn("Time ratio", text)
        self.assertIn("faster", table_rows(text, "X01_Item")["Fast"][-1])

    def test_counter_columns_stay_when_the_host_counts(self):
        text = self.run_report({"Control": 100.0, "Fast": 70.0})
        self.assertIn("Instructions ratio", text)

    def test_csvs_without_rows_fail_the_report(self):
        with tempfile.TemporaryDirectory() as d:
            empty, header_only, out = Path(d, "empty.csv"), Path(d, "header.csv"), Path(d, "out.md")
            empty.write_text("")
            header_only.write_text(",".join(HEADER) + "\n")
            self.assertEqual(1, counters.main(["report", str(empty), str(header_only), str(out)]))
            self.assertIn("No measurements", out.read_text())


if __name__ == "__main__":
    unittest.main()
