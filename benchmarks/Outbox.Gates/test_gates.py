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

    def test_unpaired_arms_need_ranges_apart_and_more_than_the_noise_floor(self):
        a = rounds(100, 101, 99, 100, 102)
        self.assertEqual(gates.MET, gates.judge(check("faster"), a, rounds(120, 121, 119, 122, 120), SHARED, paired=False).state)
        self.assertEqual(gates.NOT_SHOWN, gates.judge(check("faster"), a, rounds(120, 121, 101, 122, 120), SHARED, paired=False).state)
        noisy = rounds(100, 92, 96, 98, 94)  # its runs lie 8% apart
        verdict = gates.judge(check("faster"), noisy, rounds(101, 107, 103, 105, 102), SHARED, paired=False)  # ranges apart, 7% ahead
        self.assertEqual(gates.NOT_SHOWN, verdict.state)
        self.assertIn("below what is needed", verdict.text)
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


class ReportFixture(unittest.TestCase):
    """Writes harness results the way run does, under the sample items and checks."""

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


class ReportTests(ReportFixture):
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


SAMPLE_STEPS = [
    gates.Step("process", "comparisons", ["--process"], "process", [gates.Arm("base", None), gates.Arm("head", None)]),
    gates.Step("chain", "tuning", ["--stage", "chain"], "chain", [gates.Arm("head", "drain-unchained-cb1"), gates.Arm("head", "drain-chained-cb1"),
                                                                 gates.Arm("head", "drain-unchained-cb4"), gates.Arm("head", "drain-chained-cb4")],
               delay="database"),
]


class PendingTests(unittest.TestCase):
    def pending(self, items=""):
        import contextlib
        import io

        class Args:
            pass

        Args.items = items
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            gates.pending(Args)
        return out.getvalue().split()

    def test_nothing_is_pending_without_steps_or_checks(self):
        with mock.patch.object(gates, "ITEMS", {}), mock.patch.object(gates, "STEPS", []), mock.patch.object(gates, "CHECKS", []):
            self.assertEqual(["lanes=false", "bdn=false", "base=false"], self.pending())

    def test_steps_and_benchmark_checks_are_reported(self):
        with mock.patch.object(gates, "ITEMS", SAMPLE_ITEMS), mock.patch.object(gates, "STEPS", SAMPLE_STEPS), mock.patch.object(gates, "CHECKS", SAMPLE_CHECKS):
            self.assertEqual(["lanes=true", "bdn=true", "base=true"], self.pending())
            # C2 reads only the chain stage of this build: no BenchmarkDotNet session, no base commit to build.
            self.assertEqual(["lanes=true", "bdn=false", "base=false"], self.pending("C2"))

    def test_the_real_items_each_select_something(self):
        for item in gates.ITEMS:
            self.assertEqual("lanes=true", self.pending(item)[0], item)


class SelectionTests(unittest.TestCase):
    def plan(self, items):
        return {s.name: [gates.arm_name(a) for a in s.arms] for s in gates.plan_steps(gates.checks_of(gates.select_items(items)))}

    def test_empty_selects_every_item(self):
        self.assertEqual(list(gates.ITEMS), gates.select_items(""))
        self.assertEqual(list(gates.ITEMS), gates.select_items(None))

    def test_a_list_selects_in_items_order_and_ignores_spaces(self):
        self.assertEqual(["T1", "C2"], gates.select_items(" C2 ,T1,"))

    def test_an_unknown_item_is_an_error(self):
        with self.assertRaises(SystemExit) as raised:
            gates.select_items("T1,Z9")
        self.assertIn("Z9", str(raised.exception))

    def test_an_item_runs_only_the_arms_its_checks_read(self):
        self.assertEqual({"process": ["base", "head"]}, self.plan("T1"))
        # P1 reads the head arm's rows only, so no base commit is measured.
        self.assertEqual({"process": ["head"]}, self.plan("P1"))
        self.assertEqual({"process": ["base", "head"], "endtoend": ["base-PrinczDispatcher-p64", "head-PrinczDispatcher-p64"]}, self.plan("B1"))
        self.assertEqual({"endtoend-remote": ["head-PrinczDispatcher-p16", "head-PrinczDispatcher-p16-batch", "head-PrinczDispatcher-p64",
                                              "head-PrinczDispatcher-p64-batch"]}, self.plan("C1"))
        self.assertEqual({"readbuffer": ["head-Princz", "head+rb64k-Princz"]}, self.plan("D1"))
        self.assertEqual({"storage": ["head-Princz-delete", "head-EricksonLopez", "head-Wolverine", "head-Princz"]}, self.plan("A1H"))

    def test_items_share_a_step_without_running_it_twice(self):
        self.assertEqual({"process": ["base", "head"]}, self.plan("T1,P1"))

    def test_every_arm_of_every_step_is_read_by_some_check(self):
        planned = gates.plan_steps(gates.CHECKS)
        self.assertEqual([(s.name, len(s.arms)) for s in gates.STEPS], [(s.name, len(s.arms)) for s in planned])

    def test_steps_narrow_the_plan(self):
        self.assertEqual(["endtoend"], [s.name for s in gates.plan_steps(gates.checks_of(["B1"]), "endtoend")])

    def test_the_remote_broker_keeps_user_and_path(self):
        self.assertEqual("amqp://compare:compare@127.0.0.1:55441/", gates.delayed_amqp("amqp://compare:compare@localhost:55672/", 55441))
        self.assertEqual("rabbitmq://127.0.0.1:55441/", gates.delayed_amqp("rabbitmq://localhost:55672/", 55441))


class RunTests(unittest.TestCase):
    """What run hands each harness process, without starting one."""

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.calls = []

        def fake_arm(command, env, arm_dir, meta, perf, cpus):
            self.calls.append((command, env, meta))
            return 0

        patches = [mock.patch.object(gates, "_run_arm", fake_arm), mock.patch.object(gates, "_perf_available", lambda: False),
                   mock.patch.object(gates, "_start_proxy", lambda *a: mock.Mock()), mock.patch.object(gates.time, "sleep", lambda s: None)]
        for patch in patches:
            patch.start()
            self.addCleanup(patch.stop)

    def run_items(self, items, **extra):
        class Args:
            output, rounds, steps, delay_ms, broker_delay_ms, proxy_port, broker_proxy_port, read_split = str(self.root), 2, "", 0.25, 0.25, 55440, 55441, 0
            head_comparisons, base_comparisons, head_tuning = "head.dll", "base.dll", "tuning.dll"

        Args.items = items
        for name, value in extra.items():
            setattr(Args, name, value)
        with mock.patch.dict(os.environ, {"OUTBOX_COMPARISON_CONNECTION": "Host=127.0.0.1;Port=55432;Database=x"}, clear=False):
            gates.run(Args)
        return self.calls

    def test_the_read_buffer_arm_adds_to_the_connection_string(self):
        calls = self.run_items("D1")
        self.assertEqual(4, len(calls))
        by_build = {meta["build"]: env["OUTBOX_COMPARISON_CONNECTION"] for _, env, meta in calls}
        self.assertEqual("Host=127.0.0.1;Port=55432;Database=x", by_build["head"])
        self.assertEqual("Host=127.0.0.1;Port=55432;Database=x;Read Buffer Size=65536", by_build["head+rb64k"])
        self.assertTrue(all(env["OUTBOX_COMPARISON_LIBRARIES"] == "Princz" for _, env, _ in calls))

    def test_the_remote_broker_step_goes_through_the_proxy(self):
        for _, env, meta in self.run_items("C1"):
            self.assertEqual("endtoend-remote", meta["step"])
            self.assertEqual("amqp://compare:compare@127.0.0.1:55441/", env["OUTBOX_COMPARISON_AMQP"])
            self.assertEqual("rabbitmq://127.0.0.1:55441/", env["OUTBOX_COMPARISON_RABBITMQ"])
            self.assertEqual("Host=127.0.0.1;Port=55432;Database=x", env["OUTBOX_COMPARISON_CONNECTION"])

    def test_a_run_without_the_base_harness_refuses_items_that_need_it(self):
        with self.assertRaises(SystemExit) as raised:
            self.run_items("B1", base_comparisons=None)
        self.assertIn("--base-comparisons", str(raised.exception))
        self.assertEqual(2, len(self.run_items("P1", base_comparisons=None)))

    def test_host_json_records_the_selection(self):
        self.run_items("P1")
        host = json.loads((self.root / "host.json").read_text(encoding="utf-8"))
        self.assertEqual(["P1"], host["items"])
        self.assertEqual(["process"], host["steps"])
        # P1 reads no base arm, so no base commit is claimed; B1 records the one it measured.
        self.assertEqual("", host["base_commit"])
        self.run_items("B1", base_commit="07a1aab" + "0" * 33)
        host = json.loads((self.root / "host.json").read_text(encoding="utf-8"))
        self.assertEqual("07a1aab" + "0" * 33, host["base_commit"])


class NewRuleTests(unittest.TestCase):
    def test_steadier_allocation(self):
        unsteady = rounds(7317, 30237, 12000, 9000, 25000)
        steady = rounds(7000, 7100, 7050, 7020, 7300)
        self.assertEqual(gates.MET, gates.judge(check("alloc_steadier", "alloc"), unsteady, steady, SHARED).state)
        self.assertEqual(gates.WORSE, gates.judge(check("alloc_steadier", "alloc"), steady, unsteady, SHARED).state)
        # Steadier than the default but still beyond what the comparison gate can judge.
        verdict = gates.judge(check("alloc_steadier", "alloc"), unsteady, rounds(7000, 9000, 8000, 7500, 8500), SHARED)
        self.assertEqual(gates.NOT_SHOWN, verdict.state)
        self.assertIn("not steady enough", verdict.text)
        # Both steady, B a little less so: no gain shown, no harm.
        self.assertEqual(gates.NOT_SHOWN, gates.judge(check("alloc_steadier", "alloc"), rounds(7000, 7010, 7020, 7005, 7015), steady, SHARED).state)
        self.assertEqual(gates.MISSING, gates.judge(check("alloc_steadier", "alloc"), unsteady, rounds(1, 2, 3, 4), SHARED).state)

    def test_an_item_without_required_checks_is_measured_not_gated(self):
        def verdicts(*states):
            return [(check("faster", required=False), gates.Verdict(state, "", {}, {})) for state in states]

        self.assertEqual("measured", gates.item_verdict(verdicts(gates.NOT_SHOWN, gates.WORSE, gates.MET)))
        self.assertEqual("not measured", gates.item_verdict(verdicts(gates.MET, gates.MISSING)))
        self.assertEqual("not measured", gates.item_verdict([]))

    def test_dedicated_holds_only_on_the_pinned_xlarge_runner_with_little_steal(self):
        quiet = [{"steal_percent": 0.1}, {"steal_percent": 0.3}]
        pinned = {"runner": "xlarge", "harness_cpus": "4-7,12-15"}
        self.assertEqual("dedicated", gates.host_class("dedicated", pinned, quiet)[0])
        for host, runs, reason in ((dict(pinned, runner="large"), quiet, "large"), (dict(pinned, harness_cpus=""), quiet, "not pinned"),
                                   (pinned, [{"steal_percent": 2.0}, {"steal_percent": 1.0}], "1.50%"), (pinned, [], "no steal")):
            kept, note = gates.host_class("dedicated", host, runs)
            self.assertEqual("shared", kept)
            self.assertIn(reason, note)
        # Off CI (no runner recorded) the owner's word stands, and shared is never questioned.
        self.assertEqual(("dedicated", ""), gates.host_class("dedicated", {}, []))
        self.assertEqual(("shared", ""), gates.host_class("shared", {"runner": "small"}, quiet))


class SelectedReportTests(ReportFixture):
    """report --items judges and lists only the selected items, so a run for one item does not fail on the others."""

    def report_items(self, items, host=None):
        if host:
            (self.root / "host.json").write_text(json.dumps(host), encoding="utf-8")

        class Args:
            results, output, host_class, bdn = str(self.root), str(self.root / "report.md"), "dedicated", None

        Args.items = items
        code = gates.report(Args)
        return code, (self.root / "report.md").read_text(encoding="utf-8")

    def test_only_the_selected_item_is_judged(self):
        self.write_every_step()
        # No BenchmarkDotNet session: B1 would be "not measured" and fail the run, but only C2 is asked for.
        code, text = self.report_items("C2", {"runner": "large", "harness_cpus": "2-3,6-7"})
        self.assertEqual(0, code)
        self.assertIn("| C2 |", text)
        self.assertNotIn("| B1 |", text)
        self.assertNotIn("## A1", text)
        self.assertIn("`dedicated` was asked for and `shared` is used, because the runner is large", text)
        # The absolute numbers of the cells the item reads, every payload the lane measured.
        self.assertIn("| drain-chained-cb1 (head) | chain | 512 B x 100 |", text)

    def test_an_item_of_supporting_checks_reports_measured(self):
        self.write_every_step()
        with mock.patch.object(gates, "ITEMS", dict(SAMPLE_ITEMS, P1="numbers")), \
                mock.patch.object(gates, "CHECKS", SAMPLE_CHECKS + [Check("P1", "Princz against Wolverine", "rate", "faster", _process("head", "Wolverine-envelope"),
                                                                          _process("head", "Princz"), required=False)]):
            code, text = self.report_items("P1")
        self.assertEqual(0, code)
        self.assertIn("| P1 | numbers | **measured** | no gate: 1 supporting comparisons", text)
        self.assertIn("| Princz (head) | process | 512 B x 100 | 2,006 msg/s (2,002 to 2,010, n=5)", text)

    def test_a_run_against_another_base_commit_does_not_answer_the_item(self):
        self.write_every_step()
        self.write_bdn()
        merge_base = "ea2feda" + "0" * 33
        code, text = self.report_items("B1", {"base_commit": merge_base})
        self.assertEqual(2, code)
        self.assertIn("| B1 |", text)
        self.assertIn("**not measured**", text)
        self.assertIn(f"Base commit `{merge_base}`", text)
        self.assertIn("B1 compares against 07a1aab", text)
        # The right base is judged as before (here without the BenchmarkDotNet session), and the report names it.
        code, text = self.report_items("B1", {"base_commit": "07a1aab" + "0" * 33})
        self.assertNotIn("measured against base commit", text)
        self.assertIn("**met**", text)
        self.assertIn("Base: measured against `07a1aab00000`; B1 compares against `07a1aab`.", text)

    def test_c2_at_a_shorter_delay_does_not_answer_the_item(self):
        self.write_every_step()
        code, text = self.report_items("C2", {"delay_ms": 0.25})
        self.assertEqual(2, code)
        self.assertIn("delay 0.25 ms each way, C2 needs at least 0.5 ms", text)
        self.assertEqual(0, self.report_items("C2", {"delay_ms": 0.5})[0])


class ItemConditionTests(unittest.TestCase):
    """The real items' bases, delay and sample counts, as the decide job checks them before a runner is paid for."""

    T1_BASE = "d7bc78e" + "1" * 33
    B1_BASE = "07a1aab" + "2" * 33

    def test_each_item_needs_its_own_base_commit(self):
        self.assertEqual([], gates.input_problems(["T1"], self.T1_BASE, 0.25, 10))
        self.assertEqual([], gates.input_problems(["B1"], self.B1_BASE, 0.25, 10))
        problems = gates.input_problems(["B1"], "ea2feda" + "3" * 33, 0.25, 10)
        self.assertEqual(1, len(problems))
        self.assertIn("set the input base to 07a1aab", problems[0])
        self.assertIn("base commit is empty", gates.input_problems(["T1"], "", 0.25, 10)[0])
        # Items without a base arm take any base.
        self.assertEqual([], gates.input_problems(["C1", "P1", "A1H"], "", 0.25, 10))

    def test_items_with_different_bases_cannot_share_a_run(self):
        problems = gates.input_problems(gates.select_items(""), self.B1_BASE, 1.0, 20)
        self.assertEqual(1, len(problems))
        self.assertIn("T1 and B1 compare against different base commits", problems[0])

    def test_c2_needs_its_delay_and_d1_its_twenty_rounds(self):
        self.assertIn("C2 needs delay_ms of at least 0.5", gates.input_problems(["C2"], "", 0.25, 10)[0])
        self.assertEqual([], gates.input_problems(["C2"], "", 0.5, 10))
        self.assertIn("D1 needs rounds of at least 20, not 10", gates.input_problems(["D1"], "", 0.25, 10)[0])
        self.assertEqual([], gates.input_problems(["D1"], "", 0.25, 20))

    def test_d1_decides_nothing_on_fewer_than_twenty_samples(self):
        d1 = [c for c in gates.CHECKS if c.item == "D1"]
        self.assertTrue(d1 and all(c.min_samples == gates.D1_SAMPLES == 20 for c in d1))
        ten = rounds(*[7000 + i for i in range(10)])
        twenty = rounds(*[7000 + i for i in range(20)])
        for c in d1:
            self.assertEqual(gates.MISSING, gates.judge(c, ten, ten, SHARED).state, c.text)
            self.assertNotEqual(gates.MISSING, gates.judge(c, twenty, twenty, SHARED).state, c.text)

    def test_the_inputs_command_exits_1_on_a_problem(self):
        class Args:
            items, base, delay_ms, rounds = "B1", "", 0.25, 10

        with mock.patch("sys.stderr"):
            self.assertEqual(1, gates.inputs(Args))
        Args.base = self.B1_BASE
        self.assertEqual(0, gates.inputs(Args))


if __name__ == "__main__":
    unittest.main()
