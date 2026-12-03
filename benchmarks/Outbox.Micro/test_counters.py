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
# The runner's columns since 2026-12-02 (decision D7): the collections and the GC pause inside each block.
GC_HEADER = HEADER + ["gen0", "gen1", "gen2", "gc_pause_us"]


def write_csv(path, arms, blocks=40, instructions=True, gc=None):
    """arms: {name: ns per op, or a function of the block giving it}. gc: {name: gen0 per block} writes the GC columns."""
    with open(path, "w", newline="") as f:
        w = csv.writer(f)
        w.writerow(GC_HEADER if gc is not None else HEADER)
        for block in range(blocks):
            for arm, ns in arms.items():
                value = ns(block) if callable(ns) else ns
                row = ["X01_Item", "-", arm, block, value, value * 3 if instructions else 0,
                       value * 2 if instructions else 0, 1 if instructions else 0, 0, 0]
                if gc is not None:
                    row += [gc.get(arm, 0), 0, 0, 300 * gc.get(arm, 0)]
                w.writerow(row)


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

    def test_gen0_per_block_is_reported_when_the_runner_wrote_it(self):
        text = self.run_report({"Control": 100.0, "Fast": 70.0}, gc={"Control": 2, "Fast": 0})
        rows = table_rows(text, "X01_Item")
        self.assertIn("Gen0/block", text)
        self.assertEqual("2.00", rows["Control"][-2])
        self.assertEqual("0.00", rows["Fast"][-2])
        self.assertIn("faster", rows["Fast"][-1])

    def test_a_csv_from_before_the_gc_columns_still_reports(self):
        text = self.run_report({"Control": 100.0, "Fast": 70.0})
        self.assertNotIn("Gen0/block", text)
        self.assertIn("faster", table_rows(text, "X01_Item")["Fast"][-1])

    def test_a_second_control_judges_the_candidates_named_after_it(self):
        # N09's shape: ThreadSlot against Control, ThreadSlotAlternating against ControlAlternating. Against Control the
        # alternating candidate would read slower (150 against 100); against its own control (200) it is faster.
        text = self.run_report({"Control": 100.0, "ControlAgain": 100.0, "ControlAlternating": 200.0,
                                "ThreadSlot": 70.0, "ThreadSlotAlternating": 150.0})
        rows = table_rows(text, "X01_Item")
        self.assertIn("faster", rows["ThreadSlot"][-1])
        alternating = rows["ThreadSlotAlternating (against ControlAlternating)"]
        self.assertIn("faster", alternating[-1])
        self.assertTrue(alternating[3].startswith("0.750"))  # the time ratio, against ControlAlternating
        self.assertNotIn("ThreadSlotAlternating", rows)

    def test_a_second_control_is_reported_against_control_without_a_verdict(self):
        text = self.run_report({"Control": 100.0, "ControlAlternating": 200.0, "Fast": 70.0})
        rows = table_rows(text, "X01_Item")
        self.assertEqual("", rows["ControlAlternating"][-1])
        self.assertTrue(rows["ControlAlternating"][3].startswith("2.000"))
        self.assertIn("faster", rows["Fast"][-1])

    def test_control_again_is_the_aa_arm_not_a_second_control(self):
        # A candidate named ...Again stays against Control; ControlAgain is not judged.
        text = self.run_report({"Control": 100.0, "ControlAgain": 100.0, "TryAgain": 70.0})
        rows = table_rows(text, "X01_Item")
        self.assertEqual("", rows["ControlAgain"][-1])
        self.assertIn("faster", rows["TryAgain"][-1])

    def test_counters_and_micro_share_the_rule(self):
        import micro
        self.assertIs(micro.control_named, counters.control_named)

    def test_csvs_without_rows_fail_the_report(self):
        with tempfile.TemporaryDirectory() as d:
            empty, header_only, out = Path(d, "empty.csv"), Path(d, "header.csv"), Path(d, "out.md")
            empty.write_text("")
            header_only.write_text(",".join(HEADER) + "\n")
            self.assertEqual(1, counters.main(["report", str(empty), str(header_only), str(out)]))
            self.assertIn("No measurements", out.read_text())


if __name__ == "__main__":
    unittest.main()
