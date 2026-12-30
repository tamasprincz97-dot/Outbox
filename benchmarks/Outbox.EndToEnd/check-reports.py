"""Run against disposable PostgreSQL and RabbitMQ services. CounterTests needs neither. See README.md."""
import csv
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest


DLL = Path(__file__).resolve().parent / "bin/Release/net10.0/Outbox.EndToEnd.dll"
# The header of each file --producer-diagnostics 1 writes beside result.json.
DIAGNOSTICS = {
    ".producer-ops.csv": ["operationId", "scheduledMs", "offeredMs", "startedMs", "acquiredMs", "preparedMs", "businessMs",
                          "committedMs", "releasedMs"],
    ".producer-samples.csv": ["sample", "beforeMs", "afterMs", "serverEpochMs", "insertLsn", "flushLsn", "walSyncs",
                              "walSyncMs", "gcPauseMs", "pendingWorkItems", "threadPoolThreads"],
    ".producer-waits.csv": ["sample", "role", "statement", "state", "wait", "old", "backends"],
}


def setUpModule():
    if not DLL.is_file():
        raise RuntimeError("Build Outbox.EndToEnd in Release first")


class CounterTests(unittest.TestCase):
    def test_counters_stop_at_the_last_settlement(self):
        result = subprocess.run(["dotnet", str(DLL), "--check-counters"], timeout=90, capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stderr[-1000:])

    def test_paced_event_ids_carry_the_admission_time(self):
        result = subprocess.run(["dotnet", str(DLL), "--check-event-ids"], timeout=90, capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stderr[-1000:])


    def test_the_allocation_counter_sees_a_known_amount(self):
        env = dict(os.environ, DOTNET_GCDynamicAdaptationMode="0", DOTNET_gcServer="1")
        result = subprocess.run(["dotnet", str(DLL), "--check-allocations"], env=env, timeout=90, capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stdout[-1000:] + result.stderr[-1000:])

    def test_options_that_do_not_fit_are_refused(self):
        for options in (["--path", "direct", "--broker", "kafka"], ["--path", "direct", "--cleanup", "1"], ["--plant-delay-ms", "5"],
                        ["--seed-rows", "10", "--offered-rate", "10"],
                        ["--destination-timeout-ms", "1000", "--batch-publish", "1"],
                        ["--destination-timeout-ms", "1000", "--broker", "kafka"],
                        ["--destination-timeout-ms", "1000", "--broker", "rabbitmq-amqp10"],
                        ["--destination-timeout-ms", "1000", "--path", "direct"],
                        ["--destination-timeout-ms", "50"],
                        ["--hang-duration-seconds", "10", "--offered-rate", "50", "--messages", "2000", "--rabbit-queue", "quorum",
                         "--hang-share-percent", "10", "--hang-node", "qr-r3"],
                        ["--destination-timeout-ms", "1000", "--hang-duration-seconds", "10", "--messages", "100",
                         "--rabbit-queue", "quorum", "--hang-share-percent", "10", "--hang-node", "qr-r3"],
                        ["--destination-timeout-ms", "1000", "--hang-duration-seconds", "30", "--hang-after-seconds", "10",
                         "--offered-rate", "50", "--messages", "1000", "--rabbit-queue", "quorum", "--hang-share-percent", "10",
                         "--hang-node", "qr-r3"],
                        ["--destination-timeout-ms", "1000", "--hang-duration-seconds", "10", "--offered-rate", "50",
                         "--messages", "2000", "--rabbit-queue", "classic", "--hang-share-percent", "10", "--hang-node", "qr-r3"]):
            with self.subTest(options=options):
                result = subprocess.run(["dotnet", str(DLL), *options], timeout=90, capture_output=True, text=True)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("ArgumentException", result.stderr)


def need_services():
    if not all(os.getenv(key) for key in ("OUTBOX_COMPARISON_CONNECTION", "OUTBOX_COMPARISON_AMQP")):
        raise RuntimeError("Explicitly select disposable PostgreSQL and AMQP services")


class PathTests(unittest.TestCase):
    """The two arms of the comparison with and without the outbox, the planted faults and the cleanup under load."""
    @classmethod
    def setUpClass(cls):
        need_services()

    def run_case(self, *extra, messages=100, rate=50, batch=1):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "result.json"
            command = ["dotnet", str(DLL), "--messages", str(messages), "--warmup", "20", "--producer-batch", str(batch),
                       "--inbox-batch", str(batch), "--producers", "8",
                       "--offered-rate", str(rate), "--rabbit-queue", "quorum", "--output", str(output), *extra]
            result = subprocess.run(command, cwd=directory, timeout=110, capture_output=True, text=True)
            self.assertEqual(result.returncode, 0, result.stderr[-1500:])
            return json.loads(output.read_text(encoding="utf-8")), result.stdout

    def test_the_direct_arm_has_no_outbox_and_says_it_is_not_crash_safe(self):
        for batch in (1, 5):
            with self.subTest(batch=batch):
                data, _ = self.run_case("--path", "direct", batch=batch)
                report = data["report"]
                self.assertEqual((report["path"], report["crashSafe"]), ("direct", False))
                self.assertIn("loses the event", report["pathNote"])
                self.assertEqual(report["businessCommitted"], 100)
                self.assertEqual(report["dispatchBatchSizes"]["batches"], 0)
                self.assertGreater(report["scheduledToBusinessCommitMs"]["mean"], 0)

    def test_the_outbox_arm_names_its_settings_and_the_window(self):
        data, text = self.run_case()
        report = data["report"]
        self.assertEqual((report["path"], report["crashSafe"], report["pathNote"]), ("outbox", True, None))
        self.assertIn("Outbox settings:", text)
        latency = report["scheduledToBusinessCommitMs"]
        self.assertLessEqual(latency["p99"], latency["p999"])
        self.assertLessEqual(latency["p999"], latency["max"])
        rows = [r["businessCommitAtMs"] - r["scheduledAtMs"] for r in data["results"]]
        self.assertAlmostEqual(latency["mean"], sum(rows) / len(rows), places=3)
        window = report["postgresWindow"]
        self.assertGreater(window["firstHalf"]["walBytes"], 0)
        self.assertGreater(window["secondHalf"]["walBytes"], 0)
        self.assertTrue(window["maxWalSize"] and window["checkpointTimeout"] and window["checkpointCompletionTarget"])
        for half in ("measuredFirstHalf", "measuredSecondHalf"):
            self.assertEqual(report[half]["scheduledToProducerCommit"]["samples"], 50)
        self.assertIs(report["allocationCounterPlausible"], True)

    def test_a_checkpoint_is_counted_and_is_no_disturbance(self):
        # The window opens only seconds after the start, so ask for checkpoints until the run ends.
        name = os.environ.get("OUTBOX_CHECK_PSQL")
        if not name:
            self.skipTest("OUTBOX_CHECK_PSQL names no command that runs SQL on the server")
        asking = subprocess.Popen(["bash", "-c", f"while sleep 0.5; do {name} -c CHECKPOINT; done"], stdout=subprocess.DEVNULL,
                                  start_new_session=True)
        try:
            report = self.run_case(messages=300)[0]["report"]
        finally:
            os.killpg(asking.pid, 15)
            asking.wait()
        window = report["postgresWindow"]
        self.assertGreater(window["firstHalf"]["checkpointsRequested"], 0)
        self.assertGreater(window["secondHalf"]["checkpointsRequested"], 0)
        self.assertGreater(report["postgresDisk"]["checkpointsInWindow"], 0)
        self.assertNotIn("checkpoint", report["postgresDisk"]["disturbedReason"] or "")

    def test_planted_faults_show(self):
        for path in ("outbox", "direct"):
            with self.subTest(path=path):
                report = self.run_case("--path", path, "--plant-delay-ms", "35", rate=10, messages=30)[0]["report"]
                self.assertGreaterEqual(report["scheduledToProducerCommitMs"]["min"], 35)
        # 750 events come while the producer stands still, and the queue holds 256.
        report = self.run_case("--plant-stall-ms", "1500", messages=3000, rate=500)[0]["report"]
        self.assertGreater(report["droppedBeforeCommit"], 300)
        self.assertIs(report["durableScreen"], False)
        self.assertTrue(any("droppedBeforeCommit" in reason for reason in report["durableScreenReasons"]))

    def test_the_cleanup_removes_old_rows_during_the_run(self):
        data, _ = self.run_case("--cleanup", "1", "--cleanup-interval-ms", "2000", "--seed-rows", "1000", "--seed-lead-seconds", "20",
                                "--result-rows", "0", messages=500)
        report = data["report"]
        self.assertIsNone(data["results"])
        inside = [run for run in report["cleanups"] if run["startedAtMs"] >= 0]
        self.assertGreater(len(inside), 2)
        self.assertGreater(sum(run["processed"] for run in inside), 300)
        self.assertGreater(sum(run["inbox"] for run in inside), 300)
        self.assertLessEqual(sum(run["processed"] for run in report["cleanups"]), 1000)
        self.assertTrue(all(run["error"] is None for run in inside))
        for memory in (report["memoryBefore"], report["memoryAfter"]):
            self.assertGreater(memory["residentBytes"], memory["liveBytes"])

    def test_isolation_is_active_and_recorded_when_destination_timeout_is_set(self):
        data, _ = self.run_case("--destination-timeout-ms", "1000")
        report = data["report"]
        isolation = report["isolation"]
        self.assertIsNotNone(isolation)
        self.assertIs(isolation["active"], True)
        self.assertEqual(isolation["destinationTimeoutMs"], 1000)
        self.assertGreaterEqual(isolation["connectionsOpened"], 1)
        self.assertFalse(isolation["healthyDestinationEverPaused"])
        self.assertEqual(isolation["pausedDestinationsAtEnd"], [])
        self.assertEqual(isolation["retriedRowsAtEnd"], 0)
        self.assertEqual(isolation["deadLettersAtEnd"], 0)
        self.assertEqual(isolation["messagesRetried"], 0)
        self.assertEqual(isolation["messagesFailedPermanently"], 0)


class ReportTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        need_services()

    def run_case(self, messages=16, asynchronous=False, unavailable=False, inbox="npgsql", extra=(), files=None):
        """files, when given, receives each producer diagnostics file's rows (header first), or None when it is missing."""
        env = dict(os.environ, OUTBOX_BENCHMARK_SOURCE_COMMIT="smoke")
        if unavailable:
            env["OUTBOX_COMPARISON_AMQP"] = "amqp://127.0.0.1:1/"
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "result.json"
            # Two full batches settle. An optional last message waits longer than the drain deadline.
            command = ["dotnet", str(DLL), "--broker", "rabbitmq-amqp10", "--messages", str(messages),
                       "--warmup", "8", "--producer-batch", "8", "--inbox-batch", "8", "--consumers", "1",
                       "--inbox-linger-ms", "10000", "--drain-timeout-seconds", "4", "--offered-rate", "50",
                       "--p99-budget-ms", "100", "--async-commit", str(int(asynchronous)), "--output", str(output), *extra]
            if inbox != "npgsql" or "per-group" in extra:
                command.extend(["--inbox", inbox, "--probe-inbox-replay", "1"])
            result = subprocess.run(command, cwd=directory, env=env, timeout=90, capture_output=True, text=True)
            partial = unavailable or messages == 17 or "--run-timeout-seconds" in extra
            self.assertEqual(result.returncode != 0, partial, result.stderr[-1000:])
            # quiet_run.py reads this marker: unfinished events are lost effects, an unreachable broker is not.
            self.assertEqual("EFFECT FAILURE" in result.stderr, partial and not unavailable, result.stderr[-1000:])
            if partial:
                self.assertFalse(output.exists())
                output = Path(str(output) + ".incomplete.json")
            self.assertTrue(output.exists(), result.stderr[-1000:])
            data = json.loads(output.read_text(encoding="utf-8"))
            report = data["report"]
            if not partial:
                for row in data["results"]:
                    self.assertLessEqual(row["offeredAtMs"], row["producerStartedAtMs"])
                    self.assertLessEqual(row["decodeFinishedAtMs"], row["workerDequeuedAtMs"])
                    self.assertLessEqual(row["workerDequeuedAtMs"], row["firstHandlerAtMs"])
            self.assertEqual(report["sourceCommit"], "smoke")
            if files is not None:
                for suffix in DIAGNOSTICS:
                    path = output.with_name("result" + suffix)
                    files[suffix] = list(csv.reader(path.read_text(encoding="utf-8").splitlines())) if path.exists() else None
            return report

    def test_producer_diagnostics(self):
        files = {}
        report = self.run_case(extra=("--producer-diagnostics", "1"), files=files)
        for suffix, header in DIAGNOSTICS.items():
            self.assertIsNotNone(files[suffix], suffix)
            self.assertEqual(files[suffix][0], header)
        summary = report["producerDiagnostics"]
        operations = files[".producer-ops.csv"][1:]
        # Per-message mode leaves producerOperationId empty in the JSON; the file still names the first event.
        self.assertEqual(len(operations), report["producerTransactions"])
        self.assertEqual(len(operations), summary["operations"])
        for row in operations:
            stages = [float(value) for value in row[3:]]
            self.assertEqual(stages, sorted(stages), row)
        self.assertGreater(summary["samples"], 0)
        self.assertEqual(len(files[".producer-samples.csv"]) - 1, summary["samples"])
        self.assertIsNone(summary["error"])

        files = {}
        report = self.run_case(files=files)
        self.assertEqual(files, dict.fromkeys(DIAGNOSTICS))
        self.assertIsNone(report["producerDiagnostics"])

    def test_grouped_sql_replay_and_rollback(self):
        for mode in ("npgsql", "ef-raw", "ef-pooled-raw"):
            with self.subTest(mode=mode):
                report = self.run_case(inbox=mode, extra=("--inbox-business-mode", "per-group"))
                self.assertEqual(report["inboxBusinessMode"], "per-group")
                self.assertTrue(report["inboxReplayProbePassed"])
                self.assertEqual(report["inboxGroupHistogram"], [{"size": 8, "count": 2}])

    def test_completed(self):
        report = self.run_case()
        self.assertEqual(report["measurementScope"], "load+drain")
        scopes = report["processScopes"]
        self.assertIn("verification", scopes)
        self.assertEqual(report["cpu"]["allocatedBytes"],
                         scopes["load"]["allocatedBytes"] + scopes["drain"]["allocatedBytes"])
        validation = report["payloadValidation"]
        self.assertEqual(validation["calls"], 16 + validation["repeats"])
        self.assertEqual(validation["decodedBodyBytes"], validation["calls"] * report["encodedBodyBytes"])
        # Decoding allocates at least the message text, and the process total contains it.
        self.assertGreater(validation["allocatedBytes"], validation["decodedBodyBytes"])
        self.assertLess(validation["allocatedBytes"], report["cpu"]["allocatedBytes"])
        self.assertTrue(report["scheduledToBusinessCommitMs"])
        self.assertTrue(report["scheduledToSettlementMs"])
        self.assertEqual(report["durableScreenStatus"], "evaluated")
        self.assertIs(report["durableScreen"], not report["durableScreenReasons"])

    def test_one_business_write_per_inbox_group(self):
        # The harness fails the run itself unless every admitted message left exactly one business row.
        report = self.run_case(extra=("--inbox-business-mode", "per-group"))
        self.assertEqual(report["inboxBusinessMode"], "per-group")
        self.assertEqual(report["businessCommitted"], 16)
        # Two producer transactions, two inbox groups and at least one dispatcher batch. Session resets are commits only.
        disk = report["postgresDisk"]
        self.assertGreaterEqual(disk["writeTransactions"], 5)
        self.assertGreater(disk["commits"], disk["writeTransactions"])

    def test_ef_controls_and_same_group_replay(self):
        for mode in ("ef", "ef-pooled", "ef-raw", "ef-pooled-raw", "ef-empty", "ef-pooled-empty"):
            with self.subTest(mode=mode):
                report = self.run_case(inbox=mode)
                self.assertEqual(report["inbox"], mode)
                self.assertIs(report["includedInboxBusinessWrite"], not mode.endswith("-empty"))
                self.assertTrue(report["inboxReplayProbePassed"])
                self.assertEqual(report["businessCommitted"], 16)
                self.assertEqual(report["handlerAttempts"], 16)

    def test_asynchronous_commit(self):
        report = self.run_case(asynchronous=True)
        self.assertEqual(report["durableScreenStatus"], "not-applicable-async-commit")
        self.assertIsNone(report.get("durableScreen"))

    def test_partial_drain(self):
        report = self.run_case(messages=17)
        self.assertEqual(report["incompleteReason"], "workloadDeadline")
        self.assertEqual(report["workloadDeadline"], {"phase": "drain", "seconds": 4, "settled": 16, "unfinished": 1})

    def test_the_run_deadline_with_unfinished_events(self):
        # 10 s of load, and the last half batch waits 10 s more: the run ends at 12 s, before the drain limit of 4 s.
        report = self.run_case(messages=500, extra=["--run-timeout-seconds", "12"])
        self.assertEqual(report["workloadDeadline"]["phase"], "run")
        self.assertGreater(report["workloadDeadline"]["unfinished"], 0)

    def test_unavailable_broker(self):
        report = self.run_case(unavailable=True)
        self.assertEqual(report["incompleteReason"], "error")
        self.assertIn("BrokerUnreachable", report["errorType"])
        self.assertIsNone(report.get("workloadDeadline"))


if __name__ == "__main__":
    unittest.main()
