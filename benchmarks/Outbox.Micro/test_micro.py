#!/usr/bin/env python3
"""python benchmarks/Outbox.Micro/test_micro.py"""
import json
import re
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import micro  # noqa: E402

REPOSITORY = Path(__file__).resolve().parent.parent.parent


def benchmark(type_name, method, median, round_number, parameters="", allocated=0):
    # BenchmarkDotNet's full JSON joins parameters with an ampersand.
    text = "&".join(filter(None, [parameters, f"Round={round_number}"]))
    return {"Type": type_name, "Method": method, "Parameters": text, "Statistics": {"Median": median},
            "Memory": {"BytesAllocatedPerOperation": allocated}}


def write(directory, benchmarks):
    results = Path(directory) / "results"
    results.mkdir(parents=True, exist_ok=True)
    (results / "x-report-full.json").write_text(json.dumps({"Benchmarks": benchmarks}), encoding="utf-8")
    return directory


class MicroTests(unittest.TestCase):
    def rows(self, benchmarks):
        with tempfile.TemporaryDirectory() as directory:
            cells, failures = micro.load(write(directory, benchmarks))
        return micro.judge(cells, 0.05), failures

    def test_a_candidate_ahead_in_every_round_is_faster(self):
        rows, _ = self.rows([benchmark("M02_UuidTimestamp", m, v, r)
                             for r in range(1, 6) for m, v in (("Control", 1000 + r), ("InlineArray", 400 + r))])
        self.assertEqual([(row.item, row.arm, row.state) for row in rows], [("M02", "InlineArray", micro.FASTER)])

    def test_a_gain_below_the_host_threshold_is_not_shown(self):
        rows, _ = self.rows([benchmark("M07_DescriptorLayout", m, v, r)
                             for r in range(1, 6) for m, v in (("Control", 1000), ("Sequential", 980))])
        self.assertEqual(rows[0].state, micro.LEVEL)

    def test_a_candidate_behind_in_every_round_is_slower(self):
        rows, _ = self.rows([benchmark("M12_IdleCapBookkeeping", m, v, r)
                             for r in range(1, 6) for m, v in (("Control", 1000), ("CappedAndTracked", 1500))])
        self.assertEqual(rows[0].state, micro.SLOWER)

    def test_cases_are_paired_by_their_parameters_and_judged_apart(self):
        rows, _ = self.rows([benchmark("N01_OwnershipWithoutSort", m, v, r, f"Order={order}")
                             for r in range(1, 6)
                             for order, values in (("InBatchOrder", (2000, 300)), ("Shuffled", (2000, 2300)))
                             for m, v in zip(("Control", "MergeWalk"), values)])
        self.assertEqual({row.case: row.state for row in rows}, {"Order=InBatchOrder": micro.FASTER, "Order=Shuffled": micro.SLOWER})
        self.assertEqual(micro.item_state(rows), micro.FASTER)

    def test_fewer_than_five_rounds_is_not_measured(self):
        rows, _ = self.rows([benchmark("M04_PackedPublishResult", m, v, 1) for m, v in (("Control", 1000), ("Packed", 500))])
        self.assertEqual(rows[0].state, micro.MISSING)

    def test_allocation_is_the_lowest_sample_of_each_arm(self):
        rows, _ = self.rows([benchmark("M11_HeaderStateEmbedding", m, 1000, r, allocated=a + (r == 3) * 64)
                             for r in range(1, 6) for m, a in (("Control", 4096), ("Embedded", 2560))])
        self.assertEqual((rows[0].bytes_before, rows[0].bytes_after), (4096, 2560))

    def test_a_case_without_a_result_is_a_failure_and_the_report_exits_2(self):
        benchmarks = [benchmark("M02_UuidTimestamp", "Control", 1000, 1), {"Type": "M02_UuidTimestamp", "Method": "InlineArray", "Parameters": "Round=1"}]
        with tempfile.TemporaryDirectory() as directory:
            args = type("Args", (), {"results": write(directory, benchmarks), "output": str(Path(directory) / "report.md"),
                                     "host_class": "shared", "session": None})
            self.assertEqual(micro.report(args), 2)
            self.assertIn("produced no result", (Path(directory) / "report.md").read_text(encoding="utf-8"))

    def test_the_report_names_every_item_and_arm(self):
        rows, failures = self.rows([benchmark("M02_UuidTimestamp", m, v, r)
                                    for r in range(1, 6) for m, v in (("Control", 1000), ("InlineArray", 400), ("DirectRead", 300))])
        text = micro.render(rows, [], failures, "shared")
        self.assertIn("| M02 | Decode the id's timestamp without a big-endian copy | applied | DirectRead, InlineArray | **faster** |", text)
        self.assertIn("| M03 |", text)

    def test_the_recommendation_follows_the_audit_decision_and_the_verdict(self):
        for decision, speed, before, after, expected in (
                ("applied", micro.FASTER, 0, 0, "keep"),
                ("applied", micro.SLOWER, 0, 0, "revert"),
                ("applied", micro.LEVEL, 0, 0, "keep unless the old code reads better"),
                ("applied", micro.LEVEL, 64, 0, "keep"),
                ("applied", micro.LEVEL, 0, 64, "revert"),
                ("new", micro.FASTER, None, None, "apply"),
                ("follow-up", micro.LEVEL, 64, 0, "apply"),
                ("new", micro.SLOWER, 0, 0, "drop"),
                ("new", micro.LEVEL, 0, 0, "drop, or measure on a quieter host"),
                ("left out", micro.FASTER, 0, 0, "reconsider"),
                ("left out", micro.LEVEL, 0, 0, "stays left out"),
                ("new", micro.FASTER, 0, 64, ""),
                ("applied", micro.SLOWER, 64, 0, ""),
                ("new", micro.MISSING, None, None, "measure again")):
            self.assertEqual(micro.recommend(decision, speed, before, after), expected, (decision, speed, before, after))

    def test_an_arm_the_library_does_not_have_is_a_candidate_of_its_applied_item(self):
        rows, failures = self.rows([benchmark("M02_UuidTimestamp", m, v, r)
                                    for r in range(1, 6) for m, v in (("Control", 1000), ("InlineArray", 400), ("DirectRead", 300))])
        text = micro.render(rows, [], failures, "shared")
        self.assertRegex(text, r"\| M02 \| one case \| DirectRead \|.*\| apply \|")
        self.assertRegex(text, r"\| M02 \| one case \| InlineArray \|.*\| keep \|")

    def test_every_benchmark_class_has_an_item_and_every_item_a_class(self):
        sources = (REPOSITORY / "Princz.Outbox.Benchmark" / "Benchmarks" / "Micro").glob("*.cs")
        classes = {match for source in sources for match in re.findall(r"public class ([MN]\d+)_\w+ : MicroBenchmark", source.read_text(encoding="utf-8-sig"))}
        self.assertEqual(classes, set(micro.ITEMS))


if __name__ == "__main__":
    unittest.main()
