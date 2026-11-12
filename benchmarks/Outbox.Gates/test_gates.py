#!/usr/bin/env python3
"""Checks for gates.py. Run with: python3 benchmarks/Outbox.Gates/test_gates.py"""
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import gates  # noqa: E402

SHARED = gates.HOST_CLASSES["shared"]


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

    def test_only_b1_speed_checks_allow_a_round_behind(self):
        relaxed = [c for c in gates.CHECKS if c.ahead_share < 1.0]
        self.assertEqual({"B1"}, {c.item for c in relaxed})
        self.assertEqual({"faster"}, {c.rule for c in relaxed})
        self.assertEqual(3, len(relaxed))
        self.assertTrue(all(c.a[0] != "bdn" for c in relaxed))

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


class ReportTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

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
            for name, rate in (("PrinczDispatcher-p64-permessage", 1000.0), ("PrinczDispatcher-p64", 1500.0), ("PrinczDispatcher-p16-permessage", 700.0), ("PrinczDispatcher-p16", 1400.0)):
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

    def experiments(self, e12=None, e3=None):
        class Args:
            output = str(self.root / "experiments.md")

        Args.e12, Args.e3 = e12, e3
        return gates.experiments(Args), (self.root / "experiments.md").read_text(encoding="utf-8")

    def write_e12(self, wal):
        """wal: {arm: WAL bytes per message}; five repetitions per arm at 256 B and 1 KiB."""
        directory = self.root / "e12"
        directory.mkdir()
        lines, records = ["run,arm,payload,retry,cb,wal_bytes_per_msg,claim_p99_ms,size_end_bytes,run_error"], ["run,record,count,record_bytes,fpi_bytes,combined_bytes"]
        for arm, value in wal.items():
            for payload in ("256", "1k"):
                for rep in range(1, 6):
                    run = f"rep{rep}-{arm}-{payload}"
                    lines.append(f"{run},{arm},{payload},0,1,{value + rep},2.0,{1000000 if arm == 'L1-U' else 1200000},")
                    records += [f'"{run}","Heap/UPDATE",100,{60000 if arm == "L1-U" else 14000},0,0', f'"{run}","Heap/LOCK",{200 if arm == "L1-U" else 105},5400,0,0']
        # A cell of another shape and a failed run must not count.
        lines += ["rep1-L1-U-256-cb4,L1-U,256,0,4,1,1,1,", "rep9-L1-UF-256,L1-UF,256,0,1,1,1,1,timeout"]
        (directory / "runs.csv").write_text("\n".join(lines) + "\n", encoding="utf-8")
        (directory / "wal_records.csv").write_text("\n".join(records) + "\n", encoding="utf-8")
        return str(directory)

    def test_a2_ships_the_arm_that_saves_a_quarter_of_the_wal(self):
        code, text = self.experiments(e12=self.write_e12({"L1-U": 1000, "L1-UF": 700, "L1-UF70": 900}))
        self.assertEqual(0, code)
        self.assertIn("**A2: gate met by L1-UF.**", text)
        self.assertIn("| L1-UF70 | 256 |", text)
        self.assertIn("| 140 | 1.05 |", text)  # the UPDATE record size and the locks per update of L1-UF

    def test_a2_not_met_when_no_arm_saves_enough(self):
        code, text = self.experiments(e12=self.write_e12({"L1-U": 1000, "L1-UF": 970}))
        self.assertEqual(0, code)
        self.assertIn("**A2: gate not met.**", text)

    def test_stall_duplicates_must_stay_within_the_window(self):
        directory = self.root / "e3"
        directory.mkdir()
        rows = ["rep,parallelism,stall_duplicates,error"] + [f"{rep},16,{12 + rep}," for rep in range(1, 6)] + [f"{rep},64,{60 + rep}," for rep in range(1, 6)]
        (directory / "runs.csv").write_text("\n".join(rows) + "\n", encoding="utf-8")
        code, text = self.experiments(e3=str(directory))
        self.assertEqual(0, code)
        self.assertIn("| 16 | 5 | 17 | **worse** |", text)
        self.assertIn("| 64 | 5 | 65 | **worse** |", text)


if __name__ == "__main__":
    unittest.main()
