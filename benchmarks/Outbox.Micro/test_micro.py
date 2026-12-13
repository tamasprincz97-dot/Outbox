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


def benchmark(type_name, method, median, round_number, parameters="", allocated=0, cv=None):
    # BenchmarkDotNet's full JSON joins parameters with an ampersand. cv: the within-process CV, written as StdDev and Mean.
    text = "&".join(filter(None, [parameters, f"Round={round_number}"]))
    statistics = {"Median": median} if cv is None else {"Median": median, "Mean": median, "StandardDeviation": median * cv}
    return {"Type": type_name, "Method": method, "Parameters": text, "Statistics": statistics,
            "Memory": {"BytesAllocatedPerOperation": allocated}}


def session_benchmark(method, job, launches, round_number=None):
    """One entry of an Outbox.Gates full JSON: launches maps a launch to its ns per operation."""
    parameters = "PayloadBytes=512" + (f"&Round={round_number}" if round_number else "")
    measurements = [{"IterationMode": "Workload", "IterationStage": "Result", "LaunchIndex": launch, "Operations": 10, "Nanoseconds": ns * 10}
                    for launch, ns in launches.items() for _ in range(3)]
    return {"DisplayInfo": f"DispatchBenchmarks.{method}: {job}(LaunchCount={len(launches)}) [{parameters.replace('&', ', ')}]",
            "Method": method, "Parameters": parameters, "Statistics": {"Median": 0}, "Measurements": measurements}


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
            self.assertEqual(micro.recommend(decision, speed, before, after, 10), expected, (decision, speed, before, after))
        # Five rounds need every round on one side, so one process in another speed mode decides them.
        self.assertEqual(micro.recommend('applied', micro.FASTER, 0, 0, 5), 'keep pending 10 rounds')
        self.assertEqual(micro.recommend('left out', micro.FASTER, 0, 0, 9), 'reconsider pending 10 rounds')
        self.assertEqual(micro.recommend('applied', micro.SLOWER, 0, 0, 5), 'revert')

    def test_an_arm_the_library_does_not_have_is_a_candidate_of_its_applied_item(self):
        rows, failures = self.rows([benchmark("M02_UuidTimestamp", m, v, r)
                                    for r in range(1, 11) for m, v in (("Control", 1000), ("InlineArray", 400), ("DirectRead", 300))])
        text = micro.render(rows, [], failures, "shared")
        self.assertRegex(text, r"\| M02 \| one case \| DirectRead \|.*\| apply \|")
        self.assertRegex(text, r"\| M02 \| one case \| InlineArray \|.*\| keep \|")

    def test_ten_rounds_allow_one_behind_for_faster(self):
        rows, _ = self.rows([benchmark("M02_UuidTimestamp", m, v, r)
                             for r in range(1, 11) for m, v in (("Control", 1000), ("InlineArray", 1010 if r == 4 else 900))])
        self.assertEqual(rows[0].state, micro.FASTER)
        self.assertIn("ahead in 9 of 10 rounds", rows[0].text)

    def test_ten_rounds_allow_one_ahead_for_slower_and_an_applied_item_is_reverted(self):
        rows, failures = self.rows([benchmark("M04_PackedPublishResult", m, v, r)
                                    for r in range(1, 11) for m, v in (("Control", 1000), ("Packed", 900 if r == 3 else 1200))])
        self.assertEqual(rows[0].state, micro.SLOWER)
        self.assertRegex(micro.render(rows, [], failures, "shared"), r"\| M04 \| one case \| Packed \|.*\| revert \|")

    def test_a_round_the_candidate_missed_leaves_the_shared_rounds_to_judge(self):
        rows, _ = self.rows([benchmark("M02_UuidTimestamp", "Control", 1000, r) for r in range(1, 11)]
                            + [benchmark("M02_UuidTimestamp", "InlineArray", 900, r) for r in range(1, 10)])
        self.assertEqual(rows[0].state, micro.FASTER)
        self.assertIn("ahead in 9 of 9 rounds", rows[0].text)

    def test_the_session_without_rounds_judges_the_ranges_of_its_launches(self):
        # The Windows session of 2026-11-16: every head launch beat every base launch, the nearest by 5.9%.
        base = dict(enumerate((6540, 6542, 5802, 5797, 5818), 1))
        head = dict(enumerate((5377, 5264, 5291, 5473, 5361), 1))
        with tempfile.TemporaryDirectory() as directory:
            rows, failures = micro.judge_session(write(directory, [session_benchmark("SynchronousPublish", "base", base),
                                                                   session_benchmark("SynchronousPublish", "head", head)]), 0.05)
        self.assertEqual(failures, [])
        self.assertEqual([(row.arm, row.state, row.paired) for row in rows], [("SynchronousPublish", micro.FASTER, False)])
        self.assertIn("ranges 5.9% apart", rows[0].text)
        self.assertIn("ranges are judged", micro.render([], rows, [], "shared"))

    def test_the_session_with_rounds_is_judged_paired(self):
        # The host slows down round by round, so the ranges overlap, but head is 8% ahead in every round.
        benchmarks = [session_benchmark("SynchronousPublish", job, {1: ns * (1 + r / 10)}, r)
                      for r in range(1, 6) for job, ns in (("base", 6000), ("head", 5520))]
        with tempfile.TemporaryDirectory() as directory:
            rows, failures = micro.judge_session(write(directory, benchmarks), 0.05)
        self.assertEqual(failures, [])
        self.assertEqual([(row.state, row.paired, len(row.candidate)) for row in rows], [(micro.FASTER, True, 5)])
        self.assertIn("ahead in every round", rows[0].text)
        self.assertIn("per-round ratios are judged", micro.render([], rows, [], "shared"))

    def test_launch_modes_are_left_to_the_owner(self):
        # M24 on the workstation: OutValues ran at about 1281 ns in five rounds and 1125 ns in the others, each process steady.
        modes = [benchmark("M24_DekafAppendResult", m, v, r, cv=0.005)
                 for r in range(1, 11) for m, v in (("Control", 1125), ("OutValues", 1281 if r in (1, 5, 6, 8, 9) else 1125))]
        rows, failures = self.rows(modes)
        self.assertEqual(rows[0].modes, ("OutValues",))
        text = micro.render(rows, [], failures, "shared")
        self.assertRegex(text, r"\| M24 \| one case \| OutValues \|.*\| launch modes: owner decides \|")
        self.assertIn("## Launch modes", text)
        self.assertIn("| M24 | one case | OutValues | 1: 1,281.0, 2: 1,125.0", text)
        # A Control in modes holds its candidate's recommendation back too.
        rows, _ = self.rows([benchmark("M18_TimestampSkipInit", m, v, r, cv=0.005)
                             for r in range(1, 11) for m, v in (("Control", 440 if r == 6 else 375), ("SkipInit", 373))])
        self.assertEqual(rows[0].modes, ("Control",))
        # A noisy process is noise, not a mode.
        rows, _ = self.rows([benchmark("M24_DekafAppendResult", m, v, r, cv=0.05)
                             for r in range(1, 11) for m, v in (("Control", 1125), ("OutValues", 1281 if r in (1, 5) else 1125))])
        self.assertEqual(rows[0].modes, ())
        # Modes that cannot move the verdict are not flagged: every round clears the threshold (M02 drifting 333 to 360 ns).
        rows, _ = self.rows([benchmark("M02_UuidTimestamp", m, v, r, cv=0.005)
                             for r in range(1, 11) for m, v in (("Control", 4000), ("InlineArray", 360 if r in (2, 7) else 333))])
        self.assertEqual(rows[0].modes, ())

    def test_the_a_a_arm_is_a_calibration_not_a_candidate(self):
        benchmarks = [benchmark("M06_RefReadonlyEnumeration", m, v, r)
                      for r in range(1, 11) for m, v in (("Control", 1000), ("ControlAgain", 1030 if r % 2 else 990), ("RefReadonly", 900))]
        with tempfile.TemporaryDirectory() as directory:
            cells, failures = micro.load(write(directory, benchmarks))
        rows, calibration = micro.judge(cells, 0.05), micro.judge(cells, 0.05, calibration=True)
        self.assertEqual([row.arm for row in rows], ["RefReadonly"])
        self.assertEqual([row.arm for row in calibration], ["ControlAgain"])
        text = micro.render(rows, [], failures, "shared", calibration)
        self.assertNotRegex(text, r"\| ControlAgain \|")
        self.assertIn("| M06 | one case | 0.990 to 1.030 | -1.0% | 5 of 10 |", text)
        self.assertIn("Suggested threshold for this host: 5.0%", text)
        worse = {**cells, micro.Arm("M06", "", "ControlAgain"): {"ns": {r: 1040 for r in range(1, 11)}, "alloc": {}}}
        text = micro.render(rows, [], failures, "shared", micro.judge(worse, 0.05, calibration=True))
        self.assertIn("Suggested threshold for this host: 8.0%", text)

    def test_an_item_whose_control_again_moves_more_than_its_arm_is_not_judged(self):
        # P01 on 2026-11-27: printed faster while its ControlAgain moved from 0.57x to 1.44x of Control in the same case.
        again = [570, 1440, 800, 1200, 900, 1100, 950, 1050, 1000, 1000]
        benchmarks = [benchmark("P01_PublishStateMachine", m, v, r)
                      for r in range(1, 11) for m, v in (("Control", 1000), ("ControlAgain", again[r - 1]), ("Collapsed", 910))]
        rows, _ = self.rows(benchmarks)
        self.assertEqual([(row.arm, row.state) for row in rows], [("Collapsed", micro.AA_WIDER)])
        self.assertEqual(rows[0].text, "not judged: the A/A arm moves more than the candidate")
        self.assertNotEqual(micro.item_state(rows), micro.FASTER)
        calm = [benchmark("P01_PublishStateMachine", m, v, r)
                for r in range(1, 11) for m, v in (("Control", 1000), ("ControlAgain", 1010), ("Collapsed", 910))]
        self.assertEqual(self.rows(calm)[0][0].state, micro.FASTER)

    def test_the_header_names_the_runtime_the_gc_and_the_environment(self):
        with tempfile.TemporaryDirectory() as directory:
            write(directory, [benchmark("M02_UuidTimestamp", "Control", 1000, 1)])
            full = Path(directory) / "results" / "x-report-full.json"
            report = json.loads(full.read_text(encoding="utf-8"))
            report["HostEnvironmentInfo"] = {"RuntimeVersion": ".NET 10.0.15", "ProcessorName": "AMD Ryzen 9 9900X"}
            full.write_text(json.dumps(report), encoding="utf-8")
            (Path(directory) / "BenchmarkRun.log").write_text("// Runtime=.NET 10.0.15\n// GC=Concurrent Workstation\n", encoding="utf-8")
            self.assertIn("DOTNET_ and COMPlus_ variables of the run: not recorded", micro.host_context(directory))
            (Path(directory) / "environment.txt").write_text("DOTNET_TieredPGO=0\n", encoding="utf-8")
            context = micro.host_context(directory)
        self.assertEqual(context, "Runtime: .NET 10.0.15. GC: Concurrent Workstation. CPU: AMD Ryzen 9 9900X. "
                                  "DOTNET_ and COMPlus_ variables of the run: `DOTNET_TieredPGO=0`.")

    def test_an_informational_item_never_recommends_apply(self):
        # N26: D1 shipped SemaphoreSlim and keeps the own lock as an arm to measure, so a faster arm is reported, not applied.
        self.assertEqual(micro.ITEMS["N26"][1], "informational")
        for speed in (micro.FASTER, micro.LEVEL, micro.SLOWER):
            self.assertEqual(micro.recommend("informational", speed, 64, 0, 10), "informational: the owner's decision stands")
        rows, failures = self.rows([benchmark("N26_RabbitMqSendLock", m, v, r, "Tasks=1")
                                    for r in range(1, 11) for m, v in (("Control", 1000), ("Semaphore", 500))])
        self.assertEqual(rows[0].state, micro.FASTER)
        self.assertNotRegex(micro.render(rows, [], failures, "shared"), r"\| N26 \|.*\| apply \|")

    def test_a_diagnostic_arm_of_a_new_item_never_recommends_apply(self):
        # Stage 1: SharedPoolGeneric of P01 and P04 is measured for the record; the item's other arms stay candidates.
        self.assertLessEqual({("P01", "SharedPoolGeneric"), ("P04", "SharedPoolGeneric")}, micro.INFORMATIONAL_ARMS)
        rows, failures = self.rows([benchmark("P01_PublishStateMachine", m, v, r)
                                    for r in range(1, 11) for m, v in (("Control", 1000), ("SharedPoolGeneric", 500), ("Promise", 500))])
        text = micro.render(rows, [], failures, "shared")
        self.assertRegex(text, r"\| P01 \| one case \| SharedPoolGeneric \|.*\| informational: the owner's decision stands \|")
        self.assertRegex(text, r"\| P01 \| one case \| Promise \|.*\| apply \|")

    def test_n25_judges_only_the_cases_the_runner_has_processors_for(self):
        benchmarks = [benchmark("N25_Amqp10SendGate", m, v, r, f"Threads={t}")
                      for r in range(1, 11) for t in (1, 4) for m, v in (("Control", 1000), ("CountThenCheck", 500))]
        with tempfile.TemporaryDirectory() as directory:
            cells, failures = micro.load(write(directory, benchmarks))
        rows = micro.judge(cells, 0.05, processors=2)
        self.assertEqual({row.case: row.state for row in rows}, {"Threads=1": micro.FASTER, "Threads=4": micro.OVERSUBSCRIBED})
        text = micro.render(rows, [], failures, "shared")
        # One thread shows no contention, so the item is not measured and the single-thread row recommends nothing.
        self.assertRegex(text, r"\| N25 \| Threads=1 \|.*\| uncontended cost only; no contended case judged \|")
        self.assertNotRegex(text, r"\| N25 \|.*\| apply \|")
        self.assertRegex(text, r"\| N25 \| Threads=4 \|.*\| not judged \|")
        self.assertRegex(text, r"\| N25 \| Threads=4 \|.*more threads than the runner's 2 cores minus one")
        # The runner has too few cores for any contended case: the summary says so, and the run does not fail for it.
        self.assertEqual(micro.item_state(rows), micro.OVERSUBSCRIBED)
        self.assertIn("| N25 |", text)
        self.assertRegex(text, r"\| N25 \| AMQP 1\.0[^|]*\| applied \| CountThenCheck \| \*\*oversubscribed: not judged\*\* \|")
        self.assertNotIn("N25", micro.unmeasured(rows))
        self.assertEqual(micro.item_state([r for r in rows if r.case == "Threads=4"]), micro.OVERSUBSCRIBED)
        # Four threads need five cores: one is left for the harness, the OS and the GC.
        self.assertEqual({row.case: row.state for row in micro.judge(cells, 0.05, processors=4)}, {"Threads=1": micro.FASTER, "Threads=4": micro.OVERSUBSCRIBED})
        judged = micro.judge(cells, 0.05, processors=5)
        self.assertEqual({row.state for row in judged}, {micro.FASTER})
        self.assertEqual(micro.item_state(judged), micro.FASTER)
        # Without a recorded processor count only the single-threaded case is judged.
        self.assertEqual({row.case: row.state for row in micro.judge(cells, 0.05)}, {"Threads=1": micro.FASTER, "Threads=4": micro.OVERSUBSCRIBED})

    def n25(self, rounds, processors):
        """N25 with Threads=1 faster in ten rounds and each Threads=2 arm at the given (control, candidate, rounds)."""
        benchmarks = [benchmark("N25_Amqp10SendGate", m, v, r, "Threads=1") for r in range(1, 11) for m, v in (("Control", 1000), ("CountThenCheck", 500))]
        control, candidate, count = rounds
        benchmarks += [benchmark("N25_Amqp10SendGate", m, v, r, "Threads=2") for r in range(1, count + 1) for m, v in (("Control", control), ("CountThenCheck", candidate))]
        with tempfile.TemporaryDirectory() as directory:
            cells, failures = micro.load(write(directory, benchmarks))
        rows = micro.judge(cells, 0.05, processors=processors)
        return rows, micro.render(rows, [], failures, "shared")

    def test_a_contended_case_not_measured_is_not_a_judged_one(self):
        # M-1: Threads=2 has three rounds, so it is not measured; Threads=1 alone must not recommend apply.
        rows, text = self.n25((1000, 500, 3), processors=4)
        self.assertEqual({row.case: row.state for row in rows}, {"Threads=1": micro.FASTER, "Threads=2": micro.MISSING})
        self.assertNotRegex(text, r"\| N25 \|.*\| apply \|")
        self.assertRegex(text, r"\| N25 \| Threads=1 \|.*\| uncontended cost only; no contended case judged \|")
        self.assertEqual(micro.item_state(rows), micro.MISSING)
        self.assertIn("N25", micro.unmeasured(rows))

    def test_a_contended_item_is_judged_by_its_contended_cases(self):
        # M-2: Threads=1 faster, Threads=2 level: the item is level, and the one-thread row recommends nothing.
        rows, text = self.n25((1000, 990, 10), processors=4)
        self.assertEqual({row.case: row.state for row in rows}, {"Threads=1": micro.FASTER, "Threads=2": micro.LEVEL})
        self.assertEqual(micro.item_state(rows), micro.LEVEL)
        self.assertNotRegex(text, r"\| N25 \|.*\| apply \|")
        self.assertRegex(text, r"\| N25 \| Threads=1 \|.*\| uncontended cost only \|")
        self.assertRegex(text, r"\| N25 \| Threads=2 \|.*\| keep unless the old code reads better \|")
        # Slower on two threads: the item is slower.
        rows, _ = self.n25((1000, 1500, 10), processors=4)
        self.assertEqual(micro.item_state(rows), micro.SLOWER)
        # Faster on two threads: the item is faster, and the two-thread row recommends keeping the shipped gate.
        rows, text = self.n25((1000, 500, 10), processors=4)
        self.assertEqual(micro.item_state(rows), micro.FASTER)
        self.assertRegex(text, r"\| N25 \| Threads=2 \|.*\| keep \|")
        self.assertNotIn("N25", micro.unmeasured(rows))

    def test_the_exit_code_follows_the_summary(self):
        # M-3: the report exits 2 for each item the summary shows as not measured, and only for those.
        rows, text = self.n25((1000, 500, 3), processors=4)
        for item in micro.ITEMS:
            shown = re.search(rf"^\| {item} \|.*\| \*\*(.+?)\*\* \|$", text, re.M).group(1)
            self.assertEqual(shown == micro.MISSING, item in micro.unmeasured(rows), item)

    def test_the_processor_count_comes_from_the_host_environment(self):
        with tempfile.TemporaryDirectory() as directory:
            write(directory, [benchmark("N25_Amqp10SendGate", "Control", 1000, 1, "Threads=1")])
            self.assertIsNone(micro.processor_count(directory))
            full = Path(directory) / "results" / "x-report-full.json"
            report = json.loads(full.read_text(encoding="utf-8"))
            report["HostEnvironmentInfo"] = {"LogicalCoreCount": 2}
            full.write_text(json.dumps(report), encoding="utf-8")
            self.assertEqual(micro.processor_count(directory), 2)
            report["HostEnvironmentInfo"] = {"LogicalCoreCount": 8, "PhysicalCoreCount": 4}
            full.write_text(json.dumps(report), encoding="utf-8")
            self.assertEqual(micro.processor_count(directory), 4)

    def test_a_second_control_judges_the_candidates_named_after_it(self):
        # N09 (B14): ThreadSlotAlternating is judged against ControlAlternating, ThreadSlot against Control, and
        # ControlAlternating is a control, not a candidate.
        rows, failures = self.rows([benchmark("N09_JsonWriterSlot", m, v, r, allocated=a)
                                    for r in range(1, 11) for m, v, a in (("Control", 100, 0), ("ThreadSlot", 90, 0),
                                                                           ("ControlAlternating", 200, 0),
                                                                           ("ThreadSlotAlternating", 260, 152))])
        self.assertEqual({(row.arm, row.against, row.state) for row in rows},
                         {("ThreadSlot", "Control", micro.FASTER),
                          ("ThreadSlotAlternating", "ControlAlternating", micro.SLOWER)})
        alternating = next(row for row in rows if row.arm == "ThreadSlotAlternating")
        self.assertEqual((alternating.bytes_before, alternating.bytes_after), (0, 152))
        text = micro.render(rows, [], failures, "shared")
        self.assertRegex(text, r"\| N09 \| one case \| ThreadSlotAlternating \(against ControlAlternating\) \| 200\.0 ns .*\| revert \|")
        self.assertRegex(text, r"\| N09 \| one case \| ThreadSlot \| 100\.0 ns .*\| keep \|")
        self.assertIn("| N09 | JSON writer in a thread slot instead of an object pool | applied | ThreadSlot, ThreadSlotAlternating |", text)
        # ControlAgain is still the A/A arm, not a second control.
        self.assertFalse(micro.is_control("ControlAgain"))
        self.assertTrue(micro.is_control("ControlAlternating"))

    def test_n27_is_contended_and_informational(self):
        # B10: Relayed against a notifier left pending, at 1, 4 and 16 producer threads; ControlAgain is the A/A arm.
        self.assertEqual(micro.CONTENDED["N27"], "Threads")
        self.assertEqual(micro.ITEMS["N27"][1], "informational")
        benchmarks = [benchmark("N27_SignalDuringRelayedDrain", m, v, r, f"Threads={t}", allocated=a)
                      for r in range(1, 11) for t in (1, 4, 16)
                      for m, v, a in (("Control", 1000, 0), ("Relayed", 1100, 64), ("ControlAgain", 1001, 0))]
        with tempfile.TemporaryDirectory() as directory:
            cells, failures = micro.load(write(directory, benchmarks))
        rows = micro.judge(cells, 0.05, processors=8)
        self.assertEqual({row.case: row.state for row in rows},
                         {"Threads=1": micro.SLOWER, "Threads=4": micro.SLOWER, "Threads=16": micro.OVERSUBSCRIBED})
        self.assertEqual(micro.item_state(rows), micro.SLOWER)
        self.assertEqual(len(micro.judge(cells, 0.05, calibration=True)), 3)
        text = micro.render(rows, [], failures, "shared")
        self.assertRegex(text, r"\| N27 \| Threads=4 \| Relayed \|.*\| 0 B to 64 B \|.*\| informational: the owner's decision stands \|")

    def test_p09_runs_the_thread_counts_of_the_linkedpool_decision_rule(self):
        # The LinkedPool brief reads 1, 2, 4 and 8 threads; a case above the runner's cores minus one is shown, not judged.
        source = (REPOSITORY / "Princz.Outbox.Benchmark" / "Benchmarks" / "Micro" / "ProtoPromiseAdoptionBenchmarks.cs").read_text(encoding="utf-8-sig")
        self.assertRegex(source, r"\[Params\(1, 2, 4, 8\)\]\s+public int Threads")
        self.assertEqual(micro.CONTENDED["P09"], "Threads")
        benchmarks = [benchmark("P09_IntrusivePool", m, v, r, f"Threads={t}")
                      for r in range(1, 11) for t in (1, 2, 4, 8) for m, v in (("Control", 1000), ("LinkedPool", 500))]
        with tempfile.TemporaryDirectory() as directory:
            cells, _ = micro.load(write(directory, benchmarks))
        self.assertEqual({row.case: row.state for row in micro.judge(cells, 0.05, processors=4)},
                         {"Threads=1": micro.FASTER, "Threads=2": micro.FASTER, "Threads=4": micro.OVERSUBSCRIBED, "Threads=8": micro.OVERSUBSCRIBED})
        self.assertEqual({row.case: row.state for row in micro.judge(cells, 0.05, processors=9)},
                         {f"Threads={t}": micro.FASTER for t in (1, 2, 4, 8)})

    def test_n29_judges_the_deadline_wait_and_reports_the_direct_floor(self):
        # B12: DeadlineWait (shipped) against WaitAsync and ContinueWith; Direct is the floor, never recommended.
        self.assertEqual(micro.ITEMS["N29"][1], "applied")
        self.assertIn(("N29", "Direct"), micro.INFORMATIONAL_ARMS)
        benchmarks = [benchmark("N29_DeadlineWait", m, v, r, f"RunContinuationsAsynchronously={flag}", allocated=a)
                      for r in range(1, 11) for flag in ("False", "True")
                      for m, v, a in (("Control", 1000, 300), ("ControlAgain", 1001, 300), ("DeadlineWait", 800, 196), ("Direct", 600, 196))]
        rows, failures = self.rows(benchmarks)
        self.assertEqual({(row.case, row.arm) for row in rows},
                         {(f"RunContinuationsAsynchronously={flag}", arm) for flag in ("False", "True") for arm in ("DeadlineWait", "Direct")})
        text = micro.render(rows, [], failures, "shared")
        self.assertRegex(text, r"\| N29 \| RunContinuationsAsynchronously=False \| DeadlineWait \|.*\| 300 B to 196 B \|.*\| keep \|")
        self.assertRegex(text, r"\| N29 \| RunContinuationsAsynchronously=False \| Direct \|.*\| informational: the owner's decision stands \|")
        # run-quiet-host.sh finds the B12 micro by a class named *DeadlineWait*, and filters it with '*DeadlineWait*'.
        source = (REPOSITORY / "Princz.Outbox.Benchmark" / "Benchmarks" / "Micro" / "DeadlineWaitBenchmarks.cs").read_text(encoding="utf-8-sig")
        self.assertRegex(source, r"class [A-Za-z0-9_]*DeadlineWait[A-Za-z0-9_]* : MicroBenchmark")

    def test_n30_judges_the_wake_event_against_the_channel_and_reports_dotnext(self):
        # The review's three arms: WakeEvent (shipped, P08) against the channel notifier; DotNext is the external control.
        self.assertEqual(micro.ITEMS["N30"][1], "applied")
        self.assertIn(("N30", "DotNext"), micro.INFORMATIONAL_ARMS)
        self.assertNotIn("N30", micro.CONTENDED)
        cases = [f"Lanes={lanes}&Mode={mode}" for lanes in (1, 4) for mode in ("Pending", "Suspended")]
        benchmarks = [benchmark("N30_NotifierArms", m, v, r, case, allocated=a)
                      for r in range(1, 11) for case in cases
                      for m, v, a in (("Control", 1000, 96), ("ControlAgain", 1002, 96), ("DotNext", 900, 0), ("WakeEvent", 850, 0))]
        rows, failures = self.rows(benchmarks)
        self.assertEqual({(row.case, row.arm) for row in rows},
                         {(case.replace("&", ", "), arm) for case in cases for arm in ("DotNext", "WakeEvent")})
        text = micro.render(rows, [], failures, "shared")
        self.assertRegex(text, r"\| N30 \| Lanes=4, Mode=Suspended \| WakeEvent \|.*\| 96 B to 0 B \|.*\| keep \|")
        self.assertRegex(text, r"\| N30 \| Lanes=1, Mode=Pending \| DotNext \|.*\| informational: the owner's decision stands \|")
        # A faster informational control cannot hide a slower WakeEvent.
        slower = [benchmark("N30_NotifierArms", m, v, r, "Lanes=1&Mode=Suspended", allocated=96)
                  for r in range(1, 11)
                  for m, v in (("Control", 1000), ("ControlAgain", 1002), ("WakeEvent", 1200), ("DotNext", 750))]
        rows, failures = self.rows(slower)
        text = micro.render(rows, [], failures, "shared")
        self.assertRegex(text, r"\| N30 \| .* \| applied \| .* \| \*\*slower\*\* \|")
        self.assertRegex(text, r"\| N30 \| Lanes=1, Mode=Suspended \| WakeEvent \|.*\| revert \|")
        # run-quiet-host.sh filters it with '*.N30_*'.
        source = (REPOSITORY / "Princz.Outbox.Benchmark" / "Benchmarks" / "Micro" / "NotifierArmsBenchmarks.cs").read_text(encoding="utf-8-sig")
        self.assertRegex(source, r"public class N30_NotifierArms : MicroBenchmark")
        self.assertRegex(source, r"\[Params\(1, 4\)\]\s+public int Lanes")

    def test_n30_withholds_advice_without_a_same_case_calibration(self):
        samples = [benchmark("N30_NotifierArms", m, v, r, "Lanes=1&Mode=Suspended", allocated=96)
                   for r in range(1, 11) for m, v in (("Control", 1000), ("WakeEvent", 850))]
        samples += [benchmark("N30_NotifierArms", "ControlAgain", 1002, r, "Lanes=4&Mode=Suspended", allocated=96)
                    for r in range(1, 11)]
        rows, failures = self.rows(samples)
        text = micro.render(rows, [], failures, "shared")
        self.assertEqual(rows[0].state, micro.AA_MISSING)
        self.assertRegex(text, r"\| N30 \| Lanes=1, Mode=Suspended \| WakeEvent \|.*\| not judged \|")

    def test_n28_snapshot_is_a_candidate_the_library_does_not_have(self):
        # 497df7a shipped GenericStatic and Direct; the snapshot was rejected, so it is judged as a candidate, never kept.
        self.assertEqual(micro.ITEMS["N28"][1], "applied")
        self.assertIn(("N28", "Snapshot"), micro.REFINEMENTS)
        rows, failures = self.rows([benchmark("N28_InboxConsumerIdLookup", m, v, r, "Types=1")
                                    for r in range(1, 11) for m, v in (("Control", 4.0), ("Snapshot", 1.5), ("GenericStatic", 1.4))])
        text = micro.render(rows, [], failures, "shared")
        self.assertRegex(text, r"\| N28 \| Types=1 \| GenericStatic \|.*\| keep \|")
        self.assertRegex(text, r"\| N28 \| Types=1 \| Snapshot \|.*\| apply \|")

    def test_shipped_items_are_applied_and_reverted_or_slower_ones_left_out(self):
        # Release notes of 0.1.0: these shipped; M03 was reverted, M12, M13 and M16 were slower and stay out.
        for item in ("M11", "M14", "M15", "M17", "M23", "N02", "N09", "N13", "N21", "N23", "N24", "N25"):
            self.assertEqual(micro.ITEMS[item][1], "applied", item)
        for item in ("M03", "M12", "M13", "M16", "M19", "M22", "M24"):
            self.assertEqual(micro.ITEMS[item][1], "left out", item)
        # Arms the library does not have stay candidates of their applied item.
        self.assertLessEqual({("M15", "ValueRows"), ("M23", "IdPerRow"), ("N23", "WhenAny")}, micro.REFINEMENTS)
        self.assertNotIn("new", {decision for item, (_, decision) in micro.ITEMS.items() if item[0] in "MN"})

    def test_every_benchmark_class_has_an_item_and_every_item_a_class(self):
        sources = (REPOSITORY / "Princz.Outbox.Benchmark" / "Benchmarks" / "Micro").glob("*.cs")
        classes = {match for source in sources for match in re.findall(r"public class ([IMNP]\d+)_\w+ : MicroBenchmark", source.read_text(encoding="utf-8-sig"))}
        self.assertEqual(classes, set(micro.ITEMS))


if __name__ == "__main__":
    unittest.main()
