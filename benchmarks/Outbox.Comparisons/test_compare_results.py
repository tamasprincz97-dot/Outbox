#!/usr/bin/env python3
"""Checks for compare_results.py. Run with: python3 benchmarks/Outbox.Comparisons/test_compare_results.py"""
import json
import os
import subprocess
import sys
import tempfile
import unittest

SCRIPT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "compare_results.py")


LANES = ("producer", "read", "complete", "process", "publishers", "endtoend", "inbox-first", "inbox-duplicate")


def rows(library, rate=1000.0, allocated=10000.0, payload=512, batch=100, samples=5):
    return [{"Library": library, "PayloadBytes": payload, "BatchSize": batch, "MessagesPerSecond": rate,
             "P95Milliseconds": 2.0, "AllocatedBytesPerOperation": allocated} for _ in range(samples)]


def sampled(library, *allocations):
    """One cell whose samples allocated differently."""
    return [row for allocated in allocations for row in rows(library, allocated=allocated, samples=1)]


def read_at(allocated):
    """A run whose Princz read cell alone allocates differently."""
    lanes = run_rows()
    lanes["read"] = rows("Princz", allocated=allocated)
    return lanes


def run_rows(**ours):
    """Princz and one other library in the producer and broker lanes, one publisher in the publisher lane."""
    lanes = {lane: rows("Princz", **ours) + rows("Wolverine") for lane in LANES}
    lanes["publishers"] = rows("RabbitMQ.Client-confirmed-raw")
    return lanes


class CompareResultsTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = temp.name

    def write(self, name, lanes, finished=True):
        for lane, samples in lanes.items():
            directory = os.path.join(self.root, name, lane)
            os.makedirs(directory)
            with open(os.path.join(directory, "samples.json"), "w", encoding="utf-8") as f:
                json.dump(samples, f)
            if finished:
                with open(os.path.join(directory, "environment.json"), "w", encoding="utf-8") as f:
                    f.write("{}")
        return os.path.join(self.root, name)

    def compare(self, current, baseline=None, *extra):
        self.report = os.path.join(self.root, "report.md")
        command = [sys.executable, SCRIPT, current, self.report]
        if baseline:
            command += ["--baseline", baseline]
        command += extra
        result = subprocess.run(command, capture_output=True, text=True, check=False)
        self.output = result.stdout
        return result.returncode

    def test_identical_runs_pass(self):
        self.assertEqual(0, self.compare(self.write("now", run_rows()), self.write("base", run_rows())))
        self.assertNotIn("::", self.output)

    def test_no_baseline_passes_and_says_so(self):
        self.assertEqual(0, self.compare(self.write("now", run_rows()), os.path.join(self.root, "none")))
        with open(self.report, encoding="utf-8") as f:
            self.assertIn("Nothing was compared", f.read())

    def test_allocation_regression_fails(self):
        self.assertEqual(1, self.compare(self.write("now", run_rows(allocated=13000.0)), self.write("base", run_rows())))
        self.assertIn("::error::producer/Princz/512B/batch100", self.output)

    def test_allocation_rise_within_the_limit_passes(self):
        self.assertEqual(0, self.compare(self.write("now", run_rows(allocated=11900.0)), self.write("base", run_rows())))

    def test_small_cells_are_protected_by_the_byte_limit(self):
        base = self.write("base", run_rows(allocated=3000.0))
        self.assertEqual(0, self.compare(self.write("now", run_rows(allocated=4500.0)), base))

    def test_other_libraries_allocating_more_does_not_fail(self):
        now = run_rows()
        now["producer"] = rows("Princz") + rows("Wolverine", allocated=90000.0)
        self.assertEqual(0, self.compare(self.write("now", now), self.write("base", run_rows())))

    def test_changed_publisher_boundary_skips_the_old_allocation_gate(self):
        now, baseline = run_rows(), run_rows()
        for row in now["publishers"]:
            row["Boundary"] = "with-dispatcher"
            row["AllocatedBytesPerOperation"] = 90000.0
        for row in baseline["publishers"]:
            row["Boundary"] = "publisher-only"
        self.assertEqual(0, self.compare(self.write("now", now), self.write("base", baseline)))
        self.assertIn("measurement boundary changed", self.output)

    def test_publisher_lane_is_gated(self):
        now = run_rows()
        now["publishers"] = rows("RabbitMQ.Client-confirmed-raw", allocated=90000.0)
        self.assertEqual(1, self.compare(self.write("now", now), self.write("base", run_rows())))

    def test_row_new_in_this_run_is_reported_without_a_warning_or_a_gate(self):
        # A pull request that adds a row (the Kafka and NATS publishers did) has no base cell to compare against.
        now = run_rows()
        now["publishers"] += rows("Confluent.Kafka-confirmed-raw-p16", allocated=90000.0)
        self.assertEqual(0, self.compare(self.write("now", now), self.write("base", run_rows())))
        self.assertNotIn("::warning::", self.output)
        with open(self.report, encoding="utf-8") as f:
            self.assertIn("Confluent.Kafka-confirmed-raw-p16", f.read())

    def test_allocation_spikes_in_most_samples_do_not_fail_identical_code(self):
        # Princz producer 8192B/batch100 on unchanged code: 137,659, then 183,270, then 229,135 B/op.
        now = run_rows()
        now["producer"] = rows("Princz", samples=1) + rows("Princz", allocated=90000.0, samples=2) + rows("Wolverine")
        self.assertEqual(0, self.compare(self.write("now", now), self.write("base", run_rows())))

    def test_regression_in_every_sample_fails(self):
        now = run_rows()
        now["producer"] = rows("Princz", allocated=90000.0, samples=3) + rows("Wolverine")
        self.assertEqual(1, self.compare(self.write("now", now), self.write("base", run_rows())))

    def test_unreadable_current_samples_are_invalid_and_still_report(self):
        now = run_rows()
        del now["read"][0]["AllocatedBytesPerOperation"]
        self.assertEqual(2, self.compare(self.write("now", now)))
        with open(self.report, encoding="utf-8") as f:
            self.assertIn("unreadable samples", f.read())

    def test_baseline_of_an_older_shape_does_not_crash(self):
        base = run_rows()
        del base["read"][0]["AllocatedBytesPerOperation"]
        self.assertEqual(0, self.compare(self.write("now", run_rows()), self.write("base", base)))

    def test_throughput_is_reported_but_never_judged(self):
        self.assertEqual(0, self.compare(self.write("now", run_rows(rate=100.0)), self.write("base", run_rows())))
        self.assertNotIn("::warning::", self.output)
        with open(self.report, encoding="utf-8") as f:
            report = f.read()
        self.assertIn("| Princz | 512 | 100 | 100 | 100-100 |", report)
        self.assertNotIn("vs others", report)

    def test_read_and_complete_are_reported_as_one_rate(self):
        lanes = run_rows()
        lanes["read"] = rows("Princz", rate=3000.0)
        lanes["complete"] = rows("Princz", rate=1500.0)
        self.compare(self.write("now", lanes))
        with open(self.report, encoding="utf-8") as f:
            self.assertIn("## read+complete", f.read())
        with open(self.report, encoding="utf-8") as f:
            self.assertIn("| Princz | 512 | 100 | 1,000 |", f.read())

    def test_accepted_allocation_regression_warns_and_passes(self):
        code = self.compare(self.write("now", run_rows(allocated=13000.0)), self.write("base", run_rows()),
                            "--allocation-accepted")
        self.assertEqual(0, code)
        self.assertNotIn("::error::", self.output)
        self.assertIn("::warning::producer/Princz/512B/batch100: allocations 10,000 -> 13,000 B/op", self.output)
        self.assertIn("accepted by [benchmark-allocation-accepted]", self.output)
        with open(self.report, encoding="utf-8") as f:
            report = f.read()
        self.assertNotIn("Allocation regressions", report)
        self.assertIn("accepted by [benchmark-allocation-accepted]", report)

    def test_accepted_allocation_does_not_hide_an_invalid_run(self):
        now = run_rows(allocated=13000.0)
        del now["read"][0]["AllocatedBytesPerOperation"]
        self.assertEqual(2, self.compare(self.write("now", now), self.write("base", run_rows()), "--allocation-accepted"))

    def test_accepted_marker_changes_nothing_without_a_regression(self):
        self.assertEqual(0, self.compare(self.write("now", run_rows()), self.write("base", run_rows()),
                                         "--allocation-accepted"))
        self.assertNotIn("::", self.output)

    def test_regression_that_does_not_reproduce_passes(self):
        now = self.write("now", run_rows(allocated=13000.0))
        self.assertEqual(1, self.compare(now, self.write("base", run_rows())))
        self.assertEqual(0, self.compare(now, os.path.join(self.root, "base"), "--recheck", self.write("again", run_rows())))

    def test_base_recheck_lowers_the_baseline_too(self):
        now = self.write("now", run_rows(allocated=20000.0))
        base = self.write("base", run_rows(allocated=20000.0))
        base_again = self.write("base-again", run_rows(allocated=16000.0))
        self.assertEqual(1, self.compare(now, base, "--recheck", self.write("again", run_rows(allocated=20000.0)),
                                         "--baseline-recheck", base_again))

    def test_regression_that_reproduces_fails(self):
        now = self.write("now", run_rows(allocated=13000.0))
        again = self.write("again", run_rows(allocated=13100.0))
        self.assertEqual(1, self.compare(now, self.write("base", run_rows()), "--recheck", again))

    def test_rise_over_a_base_whose_lowest_sample_stands_alone_warns_and_passes(self):
        # read/Princz-asynccommit/8192B/batch100 on unchanged code: the base read 23,781, 39,734, 29,797 and then
        # 35,565, 34,690, 7,317 B/op. Npgsql allocates per payload read that waits for the socket.
        base, now = run_rows(), run_rows()
        base["read"] = sampled("Princz", 7317.0, 23781.0, 29797.0)
        now["read"] = sampled("Princz", 20682.0, 27594.0, 33804.0)
        self.assertEqual(0, self.compare(self.write("now", now), self.write("base", base)))
        self.assertNotIn("::error::", self.output)
        self.assertIn("::warning::read/Princz/512B/batch100: allocations 7,317 -> 20,682 B/op, not judged", self.output)
        with open(self.report, encoding="utf-8") as f:
            report = f.read()
        self.assertIn("not judged", report)
        self.assertNotIn("No regressions", report)

    def test_base_spike_above_two_agreeing_low_samples_still_fails(self):
        base = run_rows()
        base["read"] = sampled("Princz", 10000.0, 10100.0, 90000.0)
        self.assertEqual(1, self.compare(self.write("now", read_at(13000.0)), self.write("base", base)))
        self.assertIn("::error::read/Princz/512B/batch100", self.output)

    def test_base_low_that_the_recheck_reproduces_is_judged(self):
        base, base_again = run_rows(), run_rows()
        base["read"] = sampled("Princz", 7317.0, 23781.0, 29797.0)
        base_again["read"] = sampled("Princz", 7400.0, 34690.0, 35565.0)
        now = self.write("now", read_at(20000.0))
        self.assertEqual(0, self.compare(now, self.write("base", base)))
        self.assertEqual(1, self.compare(now, os.path.join(self.root, "base"), "--recheck", self.write("again", read_at(20000.0)),
                                         "--baseline-recheck", self.write("base-again", base_again)))
        self.assertIn("::error::read/Princz/512B/batch100: allocations 7,317 -> 20,000 B/op", self.output)

    def test_single_base_sample_is_judged_as_before(self):
        base = run_rows()
        base["read"] = sampled("Princz", 10000.0)
        self.assertEqual(1, self.compare(self.write("now", read_at(13000.0)), self.write("base", base)))

    def test_unfinished_lane_is_invalid(self):
        now = self.write("now", {k: v for k, v in run_rows().items() if k != "publishers"})
        os.makedirs(os.path.join(now, "publishers"))
        with open(os.path.join(now, "publishers", "samples.json"), "w", encoding="utf-8") as f:
            json.dump(rows("RabbitMQ.Client-confirmed-raw"), f)
        self.assertEqual(2, self.compare(now, self.write("base", run_rows())))

    def test_report_names_a_lane_without_environment_and_compares_the_rest(self):
        lanes = run_rows(allocated=13000.0)
        del lanes["publishers"]
        now = self.write("now", lanes)
        os.makedirs(os.path.join(now, "publishers"))
        with open(os.path.join(now, "publishers", "samples.json"), "w", encoding="utf-8") as f:
            json.dump(rows("RabbitMQ.Client-confirmed-raw"), f)
        self.assertEqual(2, self.compare(now, self.write("base", run_rows())))
        with open(self.report, encoding="utf-8") as f:
            report = f.read()
        self.assertIn("publishers: lane incomplete (no environment.json), not compared", report)
        self.assertIn("producer/Princz/512B/batch100: allocations", report)
        self.assertNotIn("publishers/RabbitMQ.Client-confirmed-raw: measured on the base commit", report)

    def test_missing_lane_is_invalid_even_without_baseline(self):
        self.assertEqual(2, self.compare(self.write("now", {"producer": rows("Princz")})))

    def test_empty_lane_is_invalid(self):
        now = run_rows()
        now["endtoend"] = []
        self.assertEqual(2, self.compare(self.write("now", now)))

    def test_invalid_measurement_is_invalid(self):
        self.assertEqual(2, self.compare(self.write("now", run_rows(rate=0.0))))

    def test_invalid_run_never_reports_a_pass(self):
        self.compare(self.write("now", {"producer": rows("Princz")}), self.write("base", run_rows()))
        with open(self.report, encoding="utf-8") as f:
            report = f.read()
        self.assertIn("incomplete or invalid", report)
        self.assertNotIn("No regressions", report)

    def test_base_commit_without_a_lane_compares_the_rest(self):
        base = self.write("base", {"producer": rows("Princz") + rows("Wolverine")})
        self.assertEqual(1, self.compare(self.write("now", run_rows(allocated=13000.0)), base))

    def test_retired_rows_are_reported_separately_from_missing_cells(self):
        base = run_rows()
        for lane in ("read", "complete"):
            base[lane] += rows("Princz-single")
        base["endtoend"] += rows("PrinczDispatcher-p64-single")
        base["complete"] += rows("Princz-single", payload=8192)
        base["read"] += rows("Princz-asynccommit")
        self.assertEqual(0, self.compare(self.write("now", run_rows()), self.write("base", base)))
        self.assertEqual(1, self.output.count("::warning::"))
        self.assertIn("::warning::read/Princz-asynccommit", self.output)
        with open(self.report, encoding="utf-8") as f:
            report = f.read()
        self.assertIn("Retired lease-based benchmark rows", report)
        self.assertIn("`read/Princz-single` (1 baseline cell)", report)
        self.assertIn("`complete/Princz-single` (2 baseline cells)", report)
        self.assertIn("`endtoend/PrinczDispatcher-p64-single` (1 baseline cell)", report)

    def test_delete_rows_are_measured_again_so_losing_one_warns(self):
        base = run_rows()
        base["complete"] += rows("Princz-delete")
        self.assertEqual(0, self.compare(self.write("now", run_rows()), self.write("base", base)))
        self.assertIn("::warning::complete/Princz-delete", self.output)

    def test_case_dropped_since_the_base_commit_warns(self):
        base = run_rows()
        base["producer"] = base["producer"] + rows("PrinczCopy")
        self.assertEqual(0, self.compare(self.write("now", run_rows()), self.write("base", base)))
        self.assertIn("::warning::producer/PrinczCopy", self.output)


if __name__ == "__main__":
    unittest.main()
