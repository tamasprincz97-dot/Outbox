#!/usr/bin/env python3
"""Checks for gates.py. Run with: python3 benchmarks/Outbox.Gates/test_gates.py"""
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import gates  # noqa: E402

SHARED = gates.HOST_CLASSES["shared"]


def _cell(step, lane=None):
    return lambda build, row, payload=512, batch=100: (step, build, lane or step, row, payload, batch)


_process, _endtoend, _publishers, _complete, _chain = _cell("process"), _cell("endtoend"), _cell("publishers"), _cell("storage", "complete"), _cell("chain")


def _inbox(build, lane, row):
    return ("inbox", build, lane, row, None, 1)


# The items the report tests judge. They are the checks of plan 2026-11-11 as they stood before its items were decided,
# kept here so the report is tested on checks of every kind while gates.CHECKS is empty.
SAMPLE_ITEMS = {
    "B1": "The dispatcher's own in-flight window instead of Parallel.ForAsync",
    "C1": "Batch publish path",
    "C2": "Save and next claim in one round trip",
    "E1": "Inbox duplicate returns before its rollback finishes",
    "A1": "Delete on complete as the like-for-like completion row",
}
Check = gates.Check
SAMPLE_CHECKS = [
    Check("B1", "Process lane: this build against the base commit", "rate", "faster", _process("base", "Princz"), _process("head", "Princz"), ahead_share=0.9),
    Check("B1", "Process lane: past the Wolverine row", "rate", "faster", _process("head", "Wolverine-envelope"), _process("head", "Princz")),
    Check("B1", "Process lane: allocation per batch not above the base commit's", "alloc", "alloc_not_above", _process("base", "Princz"), _process("head", "Princz")),
    Check("B1", "End to end, parallelism 64: not below the base commit", "rate", "not_slower",
          _endtoend("base", "PrinczDispatcher-p64"), _endtoend("head", "PrinczDispatcher-p64")),
    Check("B1", "BenchmarkDotNet, publishes that complete later: not slower than the base commit", "ns", "not_slower",
          ("bdn", "base", "AsynchronousPublish"), ("bdn", "head", "AsynchronousPublish")),
    Check("B1", "BenchmarkDotNet, publishes that complete at once: against the base commit", "ns", "faster",
          ("bdn", "base", "SynchronousPublish"), ("bdn", "head", "SynchronousPublish"), required=False),
    Check("C1", "Publisher lane: the batch path at 16 reaches the per-message rate at 64", "rate", "not_slower",
          _publishers("head", "RabbitMQ.Client-confirmed-raw-p64"), _publishers("head", "RabbitMQ.Client-confirmed-raw-batch-p16")),
    Check("C1", "Publisher lane: no more allocation than per message at 16", "alloc", "alloc_not_above",
          _publishers("head", "RabbitMQ.Client-confirmed-raw-p16"), _publishers("head", "RabbitMQ.Client-confirmed-raw-batch-p16")),
    Check("C1", "End to end, parallelism 16: batch path against its per-message twin", "rate", "not_slower",
          _endtoend("head", "PrinczDispatcher-p16"), _endtoend("head", "PrinczDispatcher-p16-batch")),
    Check("C2", "Drain, one lane, delayed database: chained at least 10% above unchained", "rate", "faster",
          _chain("head", "drain-unchained-cb1"), _chain("head", "drain-chained-cb1"), min_gain=0.10),
    Check("C2", "Drain, four lanes, delayed database: chained against unchained", "rate", "faster",
          _chain("head", "drain-unchained-cb4"), _chain("head", "drain-chained-cb4"), required=False, min_gain=0.10),
    Check("E1", "Inbox duplicate: at or below Wolverine-store in the same round", "time", "not_slower",
          _inbox("head", "inbox-duplicate", "Wolverine-store"), _inbox("head", "inbox-duplicate", "Princz-repository")),
    Check("E1", "Inbox first delivery: not slower than the base commit", "time", "not_slower",
          _inbox("base", "inbox-first", "Princz-repository"), _inbox("head", "inbox-first", "Princz-repository"), required=False),
    Check("A1", "Complete: Princz-delete at or below Wolverine", "time", "not_slower", _complete("head", "Wolverine"), _complete("head", "Princz-delete")),
    Check("A1", "Complete: Princz-delete at or below Erickson", "time", "not_slower", _complete("head", "EricksonLopez"), _complete("head", "Princz-delete")),
]


def check(rule, metric="rate", required=True, min_gain=0.0, ahead_share=1.0):
    return gates.Check("X", "a check", metric, rule, None, None, required, min_gain, ahead_share)


def rounds(*values):
    return {i + 1: v for i, v in enumerate(values)}


class JudgeTests(unittest.TestCase):
    def test_faster_needs_every_round_ahead(self):
        a = rounds(100, 101, 99, 100, 102)
        self.assertEqual(gates.MET, gates.judge(check("faster"), a, rounds(120, 121, 119, 122, 120), SHARED).state)
        # One round where B lost: nothing is shown, however large the median gain.
        verdict = gates.judge(check("faster"), a, rounds(120, 121, 98, 122, 120), SHARED)
        self.assertEqual(gates.NOT_SHOWN, verdict.state)
        self.assertIn("ahead in 4 of 5 rounds", verdict.text)

    def test_a_check_can_allow_one_round_in_ten_behind(self):
        # B1 on the hosted runner: the process lane was ahead in 9 of 10 rounds with a median gain of 19%.
        a = rounds(*[100] * 10)
        nine = rounds(120, 121, 119, 122, 120, 118, 86, 121, 120, 119)
        eight = rounds(120, 121, 119, 122, 120, 118, 86, 90, 120, 119)
        relaxed = check("faster", ahead_share=0.9)
        verdict = gates.judge(relaxed, a, nine, SHARED)
        self.assertEqual(gates.MET, verdict.state)
        self.assertIn("ahead in 9 of 10 rounds", verdict.text)
        self.assertIn("9 are needed", verdict.text)
        self.assertEqual(gates.NOT_SHOWN, gates.judge(relaxed, a, eight, SHARED).state)
        self.assertEqual(gates.NOT_SHOWN, gates.judge(check("faster"), a, nine, SHARED).state)

    def test_the_allowed_share_decides_a_loss_as_well(self):
        a = rounds(*[100] * 10)
        nine_behind = rounds(80, 81, 79, 82, 80, 78, 120, 81, 80, 79)
        verdict = gates.judge(check("faster", ahead_share=0.9), a, nine_behind, SHARED)
        self.assertEqual(gates.WORSE, verdict.state)
        self.assertIn("behind in enough rounds (9 are needed)", verdict.text)
        # Every round, as before, where the check allows none behind.
        self.assertEqual(gates.NOT_SHOWN, gates.judge(check("faster"), a, nine_behind, SHARED).state)

    def test_nine_in_ten_still_means_every_round_of_five(self):
        a = rounds(100, 101, 99, 100, 102)
        self.assertEqual(gates.NOT_SHOWN, gates.judge(check("faster", ahead_share=0.9), a, rounds(120, 121, 98, 122, 120), SHARED).state)

    def test_a_drifting_host_does_not_hide_a_gain_every_round_shows(self):
        # The host slowed down between rounds, so the two ranges overlap widely, but B is 20% ahead in every round.
        a = rounds(100, 80, 60, 90, 70)
        b = rounds(120, 96, 72, 108, 84)
        self.assertEqual(gates.MET, gates.judge(check("faster"), a, b, SHARED).state)
        self.assertEqual(gates.NOT_SHOWN, gates.judge(check("faster"), a, b, SHARED, paired=False).state)

    def test_faster_needs_more_than_the_host_class_can_show(self):
        a = rounds(100, 100.5, 99.5, 100, 100.2)
        b = rounds(103, 103.5, 102.5, 103, 103.2)  # 3% ahead in every round
        verdict = gates.judge(check("faster"), a, b, SHARED)
        self.assertEqual(gates.NOT_SHOWN, verdict.state)
        self.assertIn("below what is needed", verdict.text)
        self.assertEqual(gates.MET, gates.judge(check("faster"), a, b, gates.HOST_CLASSES["bare-metal"]).state)

    def test_faster_with_a_required_gain(self):
        a = rounds(100, 101, 99, 100, 100)
        b = rounds(108, 109, 107, 108, 108)
        self.assertEqual(gates.MET, gates.judge(check("faster"), a, b, SHARED).state)
        self.assertEqual(gates.NOT_SHOWN, gates.judge(check("faster", min_gain=0.10), a, b, SHARED).state)

    def test_lower_is_better_for_times(self):
        a = rounds(10.0, 10.1, 9.9, 10.0, 10.2)
        self.assertEqual(gates.MET, gates.judge(check("faster", "time"), a, rounds(8.0, 8.1, 7.9, 8.0, 8.2), SHARED).state)
        self.assertEqual(gates.WORSE, gates.judge(check("faster", "time"), a, rounds(12.0, 12.1, 11.9, 12.0, 12.2), SHARED).state)

    def test_not_slower_passes_when_level_and_fails_only_when_every_round_is_behind(self):
        a = rounds(100, 101, 99, 100, 102)
        self.assertEqual(gates.MET, gates.judge(check("not_slower"), a, rounds(99, 100, 98, 101, 100), SHARED).state)
        self.assertEqual(gates.MET, gates.judge(check("not_slower"), a, rounds(130, 131, 129, 132, 130), SHARED).state)
        self.assertEqual(gates.WORSE, gates.judge(check("not_slower"), a, rounds(80, 81, 79, 82, 80), SHARED).state)

    def test_not_slower_is_unclear_when_behind_in_most_rounds_but_not_all(self):
        a = rounds(100, 80, 60, 90, 70)
        # Behind by 20% in four rounds and ahead in one: a noisy host must not turn that into "level", nor into "worse".
        self.assertEqual(gates.UNCLEAR, gates.judge(check("not_slower"), a, rounds(80, 64, 61, 72, 56), SHARED).state)
        # Within the host's 5% it is level, whichever side each round fell on.
        self.assertEqual(gates.MET, gates.judge(check("not_slower"), a, rounds(97, 78, 59, 88, 68), SHARED).state)

    def test_only_rounds_that_measured_both_arms_count(self):
        a = {1: 100, 2: 100, 3: 100, 4: 100, 5: 100, 6: 100}
        b = {2: 120, 3: 120, 4: 120, 5: 120, 7: 120}
        verdict = gates.judge(check("faster"), a, b, SHARED)
        self.assertEqual(gates.MISSING, verdict.state)
        self.assertIn("4 rounds measured both arms", verdict.text)

    def test_unpaired_arms_need_ranges_apart_by_the_threshold(self):
        a = rounds(100, 101, 99, 100, 102)
        self.assertEqual(gates.MET, gates.judge(check("faster"), a, rounds(120, 121, 119, 122, 120), SHARED, paired=False).state)
        self.assertEqual(gates.NOT_SHOWN, gates.judge(check("faster"), a, rounds(120, 121, 101, 122, 120), SHARED, paired=False).state)
        noisy = rounds(100, 92, 96, 98, 94)  # its runs lie 8% apart
        verdict = gates.judge(check("faster"), noisy, rounds(101, 107, 103, 105, 102), SHARED, paired=False)  # 7% ahead, ranges 1% apart
        self.assertEqual(gates.NOT_SHOWN, verdict.state)
        self.assertIn("below what is needed", verdict.text)
        # The Windows session of 2026-11-16: every head launch beat every base launch, the nearest by 5.9%. The ranges'
        # width is counted once, in that gap, not again as a noise floor of 12.8%.
        base, head = rounds(6540, 6542, 5802, 5797, 5818), rounds(5377, 5264, 5291, 5473, 5361)
        verdict = gates.judge(check("faster", "ns"), base, head, SHARED, paired=False)
        self.assertEqual(gates.MET, verdict.state)
        self.assertIn("ranges 5.9% apart", verdict.text)
        self.assertEqual(gates.NOT_SHOWN, gates.judge(check("faster", "ns", min_gain=0.10), base, head, SHARED, paired=False).state)
        self.assertEqual(gates.WORSE, gates.judge(check("faster", "ns"), head, base, SHARED, paired=False).state)
        # Behind with the ranges apart by less than the threshold: not worse, and the text does not say they overlap.
        verdict = gates.judge(check("faster"), rounds(100, 101, 99, 100, 102), rounds(97, 96, 95, 97, 96), SHARED, paired=False)
        self.assertEqual(gates.NOT_SHOWN, verdict.state)
        self.assertIn("behind, ranges apart, but by less than the threshold", verdict.text)
        verdict = gates.judge(check("not_slower"), rounds(100, 101, 99, 100, 102), rounds(95, 94, 93, 97, 94), SHARED, paired=False)
        self.assertEqual(gates.UNCLEAR, verdict.state)
        self.assertIn("apart by less than the threshold", verdict.text)
        self.assertEqual(gates.UNCLEAR, gates.judge(check("not_slower"), rounds(100, 80, 60, 90, 70), rounds(85, 68, 51, 76, 60), SHARED, paired=False).state)

    def test_allocation_compares_the_lowest_samples(self):
        a = rounds(1168, 1168, 1168, 5000, 1168)
        self.assertEqual(gates.MET, gates.judge(check("alloc_not_above", "alloc"), a, rounds(688, 9000, 688, 688, 688), SHARED).state)
        self.assertEqual(gates.MET, gates.judge(check("alloc_not_above", "alloc"), a, rounds(1176, 1176, 1176, 1176, 1176), SHARED).state)
        self.assertEqual(gates.WORSE, gates.judge(check("alloc_not_above", "alloc"), a, rounds(1300, 1300, 1300, 1300, 1300), SHARED).state)

    def test_fewer_than_five_samples_decide_nothing(self):
        verdict = gates.judge(check("faster"), rounds(100, 100, 100, 100), rounds(200, 200, 200, 200, 200), SHARED)
        self.assertEqual(gates.MISSING, verdict.state)

    def test_item_verdict(self):
        def verdicts(*states):
            return [(check("faster", required=required), gates.Verdict(state, "", {}, {})) for state, required in states]

        self.assertEqual("gate met", gates.item_verdict(verdicts((gates.MET, True), (gates.NOT_SHOWN, False))))
        self.assertEqual("gate not met", gates.item_verdict(verdicts((gates.MET, True), (gates.NOT_SHOWN, True))))
        self.assertEqual("gate not met", gates.item_verdict(verdicts((gates.MET, True), (gates.UNCLEAR, True))))
        self.assertEqual("worse", gates.item_verdict(verdicts((gates.MET, True), (gates.WORSE, True))))
        self.assertEqual("gate met", gates.item_verdict(verdicts((gates.MET, True), (gates.WORSE, False))))
        self.assertEqual("not measured", gates.item_verdict(verdicts((gates.WORSE, True), (gates.MISSING, True))))


class ReportTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        for name, value in (("ITEMS", SAMPLE_ITEMS), ("CHECKS", SAMPLE_CHECKS)):
            patch = mock.patch.object(gates, name, value)
            patch.start()
            self.addCleanup(patch.stop)

    def write_run(self, step, round_number, arm, build, lane, rows, exit_code=0):
        arm_dir = self.root / "rounds" / step / f"round-{round_number:02d}" / arm
        (arm_dir / lane).mkdir(parents=True)
        (arm_dir / lane / "samples.json").write_text(json.dumps(rows), encoding="utf-8")
        (arm_dir / "run.json").write_text(json.dumps({"step": step, "round": round_number, "arm": arm, "build": build, "exit": exit_code,
                                                       "seconds": 1.0, "steal_percent": 0.1, "pressure": 0.0, "tail": "boom"}), encoding="utf-8")

    @staticmethod
    def row(library, rate, allocated=1000.0, payload=512, batch=100):
        return {"Library": library, "PayloadBytes": payload, "BatchSize": batch, "MessagesPerSecond": rate, "MeanMilliseconds": 1000.0 / rate,
                "AllocatedBytesPerOperation": allocated}

    def write_every_step(self, head_rate=2000.0, rounds_count=5, failed_round=None):
        """Every cell the checks read, the pull request ahead of the base commit and of the other libraries everywhere."""
        for r in range(1, rounds_count + 1):
            wobble = 1 + r / 1000
            self.write_run("process", r, "base", "base", "process", [self.row("Princz", 1000.0 * wobble, 1168)])
            self.write_run("process", r, "head", "head", "process", [self.row("Princz", head_rate * wobble, 688), self.row("Wolverine-envelope", 1000.0 * wobble),
                                                                      self.row("SlimMessageBus-replica", 900.0 * wobble)], exit_code=1 if r == failed_round else 0)
            for build in ("base", "head"):
                for lane, rate in (("inbox-first", 800.0), ("inbox-duplicate", 1000.0 if build == "base" else 2000.0)):
                    self.write_run("inbox", r, f"{build}-{lane}", build, lane, [self.row("Princz-repository", rate * wobble, payload=441, batch=1),
                                                                                 self.row("Wolverine-store", 900.0 * wobble, payload=441, batch=1)])
            self.write_run("endtoend", r, "base-PrinczDispatcher-p64", "base", "endtoend", [self.row("PrinczDispatcher-p64", 1000.0 * wobble)])
            for name, rate in (("PrinczDispatcher-p64", 1000.0), ("PrinczDispatcher-p64-batch", 1500.0), ("PrinczDispatcher-p16", 700.0), ("PrinczDispatcher-p16-batch", 1400.0)):
                self.write_run("endtoend", r, f"head-{name}", "head", "endtoend", [self.row(name, rate * wobble)])
            self.write_run("publishers", r, "head", "head", "publishers", [self.row("RabbitMQ.Client-confirmed-raw-p16", 3000.0 * wobble, 200000),
                                                                           self.row("RabbitMQ.Client-confirmed-raw-p64", 4500.0 * wobble, 210000),
                                                                           self.row("RabbitMQ.Client-confirmed-raw-batch-p16", 5000.0 * wobble, 180000)])
            for name, rate in (("Princz-delete", 900.0), ("EricksonLopez", 500.0), ("Wolverine", 600.0), ("Princz", 300.0)):
                self.write_run("storage", r, f"head-{name}", "head", "complete", [self.row(name, rate * wobble)])
            for name, rate in (("drain-unchained-cb1", 1000.0), ("drain-chained-cb1", 1300.0), ("drain-unchained-cb4", 2000.0), ("drain-chained-cb4", 2100.0)):
                self.write_run("chain", r, f"head-{name}", "head", "chain", [{"name": name, "payloadBytes": 512, "batch": 100, "messagesPerSecond": rate * wobble,
                                                                             "dispatchMilliseconds": 1.0, "allocatedBytesPerMessage": 100.0}])

    def write_bdn(self, head_failed=False):
        def benchmark(method, job, ns):
            measurements = [{"IterationMode": "Workload", "IterationStage": "Result", "LaunchIndex": launch, "Operations": 10, "Nanoseconds": ns * 10 * (1 + launch / 1000)}
                            for launch in range(1, 6) for _ in range(3)]
            failed = head_failed and job == "head" and method == "AsynchronousPublish"
            return {"DisplayInfo": f"DispatchBenchmarks.{method}: {job}(LaunchCount=5) [PayloadBytes=512]", "Method": method,
                    "Statistics": None if failed else {"Median": ns}, "Measurements": [] if failed else measurements}

        directory = self.root / "bdn" / "results"
        directory.mkdir(parents=True)
        (directory / "Outbox.Gates.DispatchBenchmarks-report-full.json").write_text(json.dumps({"Benchmarks": [
            benchmark("SynchronousPublish", "base", 50000), benchmark("SynchronousPublish", "head", 16000),
            benchmark("AsynchronousPublish", "base", 80000), benchmark("AsynchronousPublish", "head", 70000)]}), encoding="utf-8")
        (directory / "Outbox.Gates.DispatchBenchmarks-report-github.md").write_text("| Method | Job | Ratio |\n", encoding="utf-8")

    def report(self):
        class Args:
            results, output, host_class, bdn = str(self.root), str(self.root / "report.md"), "shared", str(self.root / "bdn")

        code = gates.report(Args)
        return code, (self.root / "report.md").read_text(encoding="utf-8")

    def test_every_gate_met(self):
        self.write_every_step()
        self.write_bdn()
        code, text = self.report()
        self.assertEqual(0, code)
        for item in gates.ITEMS:
            self.assertIn(f"| {item} | {gates.ITEMS[item]} | **gate met** |", text)
        self.assertIn("| Method | Job | Ratio |", text)
        # C2's four lanes gain 5%, below the 10% the plan asks for, and that check only supports.
        self.assertIn("four lanes, delayed database: chained against unchained (supporting)", text)

    def test_a_gate_that_is_not_met_is_not_a_failure(self):
        self.write_every_step(head_rate=1010.0)
        self.write_bdn()
        code, text = self.report()
        self.assertEqual(0, code)
        self.assertIn("| B1 | The dispatcher's own in-flight window instead of Parallel.ForAsync | **gate not met** |", text)

    def test_nothing_waiting_is_a_clean_report(self):
        with mock.patch.object(gates, "ITEMS", {}), mock.patch.object(gates, "CHECKS", []):
            code, text = self.report()
        self.assertEqual(0, code)
        self.assertIn("Nothing waits for a decision", text)
        self.assertNotIn("| Item |", text)

    def test_a_crashed_benchmark_makes_its_item_not_measured(self):
        self.write_every_step()
        self.write_bdn(head_failed=True)
        code, text = self.report()
        self.assertEqual(2, code)
        self.assertIn("**not measured**", text)
        self.assertIn("BenchmarkDotNet AsynchronousPublish (head) produced no result", text)

    def test_a_failed_run_is_listed_and_its_samples_are_not_used(self):
        self.write_every_step(failed_round=3)
        self.write_bdn()
        code, text = self.report()
        self.assertEqual(2, code)
        self.assertIn("process round 3 head: exit 1. boom", text)
        self.assertIn("4 rounds measured both arms", text)

    def test_benchmarkdotnet_rounds_are_paired_and_gathered_across_entries(self):
        def benchmark(method, job, round_number, ns):
            measurements = [{"IterationMode": "Workload", "IterationStage": "Result", "LaunchIndex": 1, "Operations": 10, "Nanoseconds": ns * 10}] * 3
            return {"DisplayInfo": f"DispatchBenchmarks.{method}: {job}(LaunchCount=1) [PayloadBytes=512, Round={round_number}]", "Method": method,
                    "Parameters": f"PayloadBytes=512&Round={round_number}", "Statistics": {"Median": ns}, "Measurements": measurements}

        directory = self.root / "bdn" / "results"
        directory.mkdir(parents=True)
        (directory / "x-report-full.json").write_text(json.dumps({"Benchmarks": [
            benchmark("SynchronousPublish", job, r, ns + r) for r in range(1, 6) for job, ns in (("base", 6000), ("head", 5000))]}), encoding="utf-8")
        cells, failures = gates.load_bdn(str(self.root / "bdn"))
        self.assertEqual([], failures)
        self.assertEqual({r: 5000 + r for r in range(1, 6)}, cells[("bdn", "head", "SynchronousPublish")]["ns"])
        self.assertTrue(cells[("bdn", "base", "SynchronousPublish")]["paired"])

    def test_four_rounds_decide_nothing(self):
        self.write_every_step(rounds_count=4)
        self.write_bdn()
        code, _ = self.report()
        self.assertEqual(2, code)


class ExperimentTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def write_e3(self, name, runs):
        """runs: {parallelism: [(duplicates, retries charged)]}, plus one failed process that must not count."""
        directory = self.root / name
        directory.mkdir()
        rows = ["rep,parallelism,stall_retries_charged,stall_duplicates,error"]
        rows += [f"{rep},{parallelism},{charged},{duplicates}," for parallelism, values in runs.items() for rep, (duplicates, charged) in enumerate(values, 1)]
        rows.append("9,16,0,999,the child process failed")
        (directory / "runs.csv").write_text("\n".join(rows) + "\n", encoding="utf-8")
        return str(directory)

    def experiments(self, base, head, batch=None):
        class Args:
            output = str(self.root / "experiments.md")

        Args.e3_base, Args.e3, Args.e3_batch = base, head, batch
        return gates.experiments(Args), (self.root / "experiments.md").read_text(encoding="utf-8")

    def test_stall_duplicates_as_on_the_base_commit_are_met(self):
        # Run #6 and main: 16 without charged retries, 32 with them.
        base = self.write_e3("base", {16: [(16, 0), (32, 16), (32, 16), (16, 0), (32, 16)], 64: [(128, 64)] * 5})
        head = self.write_e3("head", {16: [(32, 16)] * 5, 64: [(100, 36), (128, 64), (121, 57), (128, 64), (128, 64)]})
        code, text = self.experiments(base, head)
        self.assertEqual(0, code)
        self.assertIn("| 16 | base commit | 5 | 16, 16, 32, 32, 32 | 3 | control |", text)
        self.assertIn("| 16 | pull request | 5 | 32, 32, 32, 32, 32 | 5 | **met**: highest 32, the base commit's is 32 |", text)
        self.assertIn("| 64 | pull request | 5 | 100, 121, 128, 128, 128 | 5 | **met**", text)

    def test_a_base_that_missed_the_charged_case_leaves_it_unclear(self):
        base = self.write_e3("base", {16: [(16, 0)] * 5})
        head = self.write_e3("head", {16: [(16, 0), (32, 16), (16, 0), (16, 0), (16, 0)]})
        code, text = self.experiments(base, head)
        self.assertEqual(0, code)
        self.assertIn("**unclear**: highest 32, the base commit's is 16", text)

    def test_more_than_twice_the_parallelism_is_worse(self):
        base = self.write_e3("base", {16: [(32, 16)] * 5})
        head = self.write_e3("head", {16: [(32, 16)] * 4 + [(48, 16)]})
        batch = self.write_e3("batch", {16: [(32, 16)] * 5})
        code, text = self.experiments(base, head, batch)
        self.assertEqual(0, code)
        self.assertIn("| 16 | pull request | 5 | 32, 32, 32, 32, 48 | 5 | **worse**", text)
        self.assertIn("| 16 | pull request, BatchPublish | 5 | 32, 32, 32, 32, 32 | 5 | **met**", text)

    def test_fewer_than_five_runs_or_a_missing_build_decide_nothing(self):
        base = self.write_e3("base", {16: [(32, 16)] * 5})
        code, text = self.experiments(base, self.write_e3("head", {16: [(32, 16)] * 4}))
        self.assertEqual(2, code)
        self.assertIn("**not measured**: 5 and 4 runs", text)
        code, _ = self.experiments(None, self.write_e3("head2", {16: [(32, 16)] * 5}))
        self.assertEqual(2, code)


class PendingTests(unittest.TestCase):
    def pending(self):
        import contextlib
        import io
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            gates.pending(None)
        return out.getvalue().split()

    def test_the_overtake_lanes_are_pending_and_no_benchmark(self):
        self.assertEqual(["lanes=true", "bdn=false"], self.pending())

    def test_steps_and_benchmark_checks_are_reported(self):
        with mock.patch.object(gates, "STEPS", [object()]), mock.patch.object(gates, "CHECKS", SAMPLE_CHECKS):
            self.assertEqual(["lanes=true", "bdn=true"], self.pending())


class OvertakeStepTests(unittest.TestCase):
    """The steps and checks of decision O-3 (benchmarks/Outbox.Comparisons/README.md, What counts as overtaken)."""

    def test_every_check_reads_a_row_that_a_step_measures(self):
        arms = {(step.name, arm.build, arm.row) for step in gates.STEPS for arm in step.arms}
        for c in gates.CHECKS:
            self.assertIn(c.item, gates.ITEMS)
            for cell in (c.a, c.b):
                self.assertIn((cell[0], cell[1], cell[3]), arms, c.text)

    def test_no_check_is_against_a_row_that_gives_up_a_guarantee(self):
        by_design = {"Wolverine-native", "Wolverine-native-confirmed", "Wolverine-native-store-batch"}
        for c in gates.CHECKS:
            if c.item.startswith("O3-"):
                self.assertNotIn(c.a[3], by_design, c.text)
                self.assertNotIn("asynccommit", c.a[3], c.text)
                self.assertTrue(c.a[3].startswith("Wolverine") and c.b[3].startswith("Princz"), c.text)

    def test_each_lane_judges_every_cell_of_the_default_row(self):
        required = {(c.a[2], c.a[3], c.b[3], c.a[4], c.a[5]) for c in gates.CHECKS if c.required and c.item.startswith("O3-")}
        for payload in (512, 8192):
            for batch in (1, 100):
                for target in ("Wolverine", "Wolverine-native-publish", "Wolverine-native-publish-batched"):
                    self.assertIn(("producer", target, "PrinczArray", payload, batch), required)
                self.assertIn(("read", "Wolverine", "Princz", payload, batch), required)
                # The default completion mode (MarkProcessed) and the shipped end-to-end defaults decide.
                self.assertIn(("complete", "Wolverine", "Princz", payload, batch), required)
                self.assertIn(("endtoend", "Wolverine-native-pass", "PrinczDispatcher-p16", payload, batch), required)
        for lane in ("inbox-first", "inbox-duplicate"):
            self.assertIn((lane, "Wolverine-store", "Princz-repository", None, 1), required)

    def test_the_deletemessage_rows_support_and_decide_nothing(self):
        # "Princz-delete" and "PrinczDispatcher-p16-delete" pin DeleteMessage, the opt-in: measured, not required.
        for lane, row in (("complete", "Princz-delete"), ("endtoend", "PrinczDispatcher-p16-delete")):
            checks = [c for c in gates.CHECKS if c.item.startswith("O3-") and c.b[2:4] == (lane, row)]
            self.assertEqual({(p, b) for p in (512, 8192) for b in (1, 100)}, {c.b[4:] for c in checks}, row)
            self.assertFalse(any(c.required for c in checks), row)

    def test_the_completion_rows_are_measured(self):
        arms = {(step.name, arm.row) for step in gates.STEPS for arm in step.arms}
        for arm in (("storage", "Princz"), ("storage", "Princz-delete"), ("endtoend", "PrinczDispatcher-p16"),
                    ("endtoend", "PrinczDispatcher-p16-delete")):
            self.assertIn(arm, arms)

    def test_deleteinline_against_the_default_at_8192_bytes_supports(self):
        checks = [c for c in gates.CHECKS if c.item == "O1" and c.a[3] == "Princz"]
        self.assertEqual({(8192, 1), (8192, 100)}, {c.b[4:] for c in checks})
        for c in checks:
            self.assertEqual(("storage", "head", "complete", "Princz"), c.a[:4])
            self.assertEqual(("storage", "head", "complete", "Princz-deleteinline"), c.b[:4])
            self.assertEqual(("rate", "faster", False), (c.metric, c.rule, c.required))

    def test_deleteinline_has_its_own_paired_completion_checks(self):
        checks = [c for c in gates.CHECKS if c.item == "O1" and c.required]
        self.assertEqual({(p, b) for p in (512, 8192) for b in (1, 100)}, {c.b[4:] for c in checks})
        for c in checks:
            self.assertEqual(("complete", "Wolverine"), c.a[2:4])
            self.assertEqual(("complete", "Princz-deleteinline"), c.b[2:4])
            self.assertEqual(0.9, c.ahead_share)
            five = rounds(*[100] * 5)
            self.assertEqual(gates.MISSING, gates.judge(c, five, rounds(*[120] * 5), SHARED).state)
            ten = rounds(*[100] * 10)
            self.assertEqual(gates.MET, gates.judge(c, ten, rounds(*([120] * 9), 90), SHARED).state)

    def test_the_inbox_step_runs_through_the_delay_proxy(self):
        self.assertTrue(next(s for s in gates.STEPS if s.name == "inbox").delayed)


if __name__ == "__main__":
    unittest.main()
