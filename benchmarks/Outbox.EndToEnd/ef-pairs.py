"""Run EF inbox pairs in fresh processes against disposable PostgreSQL and RabbitMQ."""
import argparse
import json
import os
from pathlib import Path
import subprocess


DLL = Path(__file__).resolve().parent / "bin/Release/net10.0/Outbox.EndToEnd.dll"
HANDLERS = {"tracked": "", "raw": "-raw", "empty": "-empty"}
# Retain the counters behind each result, not the per-message timeline or connection details.
FIELDS = """
    runtime processorCount serverGc broker rabbitQueue codec encodedBodyBytes warmup consumers
    producers producerBatch producerBusinessMode outboxWriter concurrentBatches publishParallelism
    prefetch inbox inboxBatch includedInboxBusinessWrite postgresFsync postgresSynchronousCommit
    dispatchSynchronousCommit inboxMeanGroup postgresDisk gc stallFlag offeredMessagesPerSecond offeredMessages admittedMessages droppedBeforeCommit
    businessCommitted handlerAttempts duplicateDeliveriesObservedThroughLastAck payloadValidation
    measuredFirstHalf measuredSecondHalf committedToEntryBacklogAtWindowEnd scheduledToBusinessCommitMs
    scheduledToSettlementMs durableScreenBudgetMs durableScreenStatus durableScreen durableScreenReasons
    measurementScope cpu
""".split()


def run(args, number, rate, mode):
    name = f"r{number}-{rate}-{mode}"
    output = args.output / (name + ".json")
    command = ["dotnet", str(DLL), "--broker", "rabbitmq", "--inbox", mode,
               "--messages", str(args.seconds * rate), "--offered-rate", str(rate),
               "--warmup", "2000", "--consumers", "8", "--producers", str(args.producers), "--bytes", "8192", "--codec", "json",
               "--producer-batch", str(args.producer_batch), "--inbox-batch", str(args.inbox_batch),
               "--inbox-linger-ms", str(args.inbox_linger_ms),
               "--durable-p99-budget-ms", "100", "--run-timeout-seconds", "400",
               "--drain-timeout-seconds", "120", "--output", str(output)]
    with output.with_suffix(".log").open("w") as log:
        subprocess.run(command, stdout=log, stderr=subprocess.STDOUT, check=True)
    report = json.loads(output.read_bytes())["report"]
    if (report["durableScreenStatus"] != "evaluated" or report["measurementScope"] != "load+drain"
            or report["postgresSynchronousCommit"] != "on" or report["dispatchSynchronousCommit"] != "on"
            or report["inbox"] != mode or report["includedInboxBusinessWrite"] == mode.endswith("-empty")):
        raise RuntimeError(f"{name}: expected durable load + drain measurement for {mode}")
    # An empty handler has no business key to reject a second execution, so check the count for every mode.
    if report["handlerAttempts"] != report["admittedMessages"]:
        raise RuntimeError(f"{name}: expected one handler attempt per admitted message")
    print(name, report["cpu"]["allocatedBytesPerMessage"], report["durableScreenReasons"], flush=True)
    return {"round": number, **{key: report[key] for key in FIELDS}}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--rounds", type=int, default=6)
    parser.add_argument("--seconds", type=int, default=70)
    parser.add_argument("--producer-batch", type=int, default=100)
    parser.add_argument("--producers", type=int, default=1)
    parser.add_argument("--inbox-batch", type=int, default=1)
    parser.add_argument("--inbox-linger-ms", type=int, default=0)
    parser.add_argument("--rates", type=int, nargs="+", default=[500, 2000])
    parser.add_argument("--handlers", nargs="+", choices=HANDLERS, default=list(HANDLERS))
    args = parser.parse_args()
    if not all(os.getenv(key) for key in ("OUTBOX_COMPARISON_CONNECTION", "OUTBOX_COMPARISON_AMQP")):
        parser.error("Explicitly select disposable PostgreSQL and RabbitMQ services")
    if len(set(args.rates)) != len(args.rates) or len(set(args.handlers)) != len(args.handlers) or args.producer_batch < 1:
        parser.error("Use distinct rates and handlers and a positive producer batch size")
    if args.rounds < 2 or args.rounds % 2 or args.seconds < 1 or min(args.rates) < 1:
        parser.error("Use an even number of rounds >= 2 and positive durations and rates")
    if args.seconds * max(args.rates) > 1_000_000:
        parser.error("The harness accepts at most 1,000,000 messages per run")
    args.output.mkdir(parents=True)
    with (args.output / "pairs.jsonl").open("x") as evidence:
        for number in range(1, args.rounds + 1):
            for rate in args.rates:
                for handler in (HANDLERS[name] for name in args.handlers):
                    pair = ("ef" + handler, "ef-pooled" + handler)
                    for mode in (pair if number % 2 else reversed(pair)):
                        # Keep failed screens, too. Never discard half of a pair.
                        row = run(args, number, rate, mode)
                        print(json.dumps(row, separators=(",", ":")), file=evidence, flush=True)


if __name__ == "__main__":
    main()
