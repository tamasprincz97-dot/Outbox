"""Reproduce the allocation review from the archived, compressed evidence. Python 3.10+."""
import collections, csv, gzip, json, math, re, sys
from pathlib import Path
from datetime import datetime
if not __debug__:
    raise SystemExit("Run without -O so the accounting checks are active.")

root = Path(__file__).resolve().parent
data, ev = root.parent, root / "evidence"
sys.dont_write_bytecode = True
sys.path.insert(0, str(data / "e2e/scripts"))
import analyze as legacy

def emit(name, records):
    with (root/name).open("w", encoding="utf-8", newline="") as out:
        writer = csv.DictWriter(out, list(records[0]), lineterminator="\n")
        writer.writeheader()
        writer.writerows(records)

original_arms = (
    "amqp10", "amqp10-rerun", "dekaf", "jetstream", "kafka", "rabbit", "rabbit-b512",
    "rabbit-copy", "rabbit-ef", "rabbit-msgpack", "rabbit-pilot",
)
followup_arms = (
    "amqp-small", "ef-plain", "ef-pool", "kafka-ord", "kafka-par", "low-ord",
    "low-par", "rabbit-check", "rabbit-control", "rabbit-match",
)
required = [
    path
    for name in original_arms
    for path in (
        data / f"e2e/stacks/{name}.stacks.tsv",
        data / f"e2e/runs/{name}.cmd",
        data / f"e2e/runs/{name}.log",
        ev / f"{name}.tsv.gz",
    )
]
required += [
    ev / f"{name}.{suffix}"
    for name in followup_arms
    for suffix in ("cmd.txt", "log.gz", "tsv.gz")
    if name != "rabbit-control" or suffix != "tsv.gz"
]
missing = [str(path.relative_to(data)) for path in required if not path.is_file()]
if missing:
    raise SystemExit("Missing required replay evidence:\n" + "\n".join(missing))


def inputs(name):
    cmd = ev / (name+".cmd.txt")
    if cmd.exists():
        text = cmd.read_text(encoding="utf-8-sig")
        log = gzip.decompress((ev / (name+".log.gz")).read_bytes())
    else:
        folder = data / "e2e/runs"
        text = (folder/(name+".cmd")).read_text(encoding="utf-8-sig")
        log = (folder/(name+".log")).read_bytes()
    exit_status = re.search(r"^exit (\d+)[ \t]*$", text, re.M)
    if exit_status is None:
        raise ValueError(f"{name}: missing harness exit status")
    code = int(exit_status[1])
    summary = json.loads(log[log.index(b"{"):]) if code == 0 else None
    counts = re.findall(r"^counts-(?:before|at-\d+s|after) (\S+) (\d+) (\d+) (\d+) (\d+) (\d+)", text, re.M)
    return code, summary, counts

def read(file, size_aware):
    tokens = next(file)[1:].strip().split("\t")
    meta = {k:int(v) for k,v in zip(tokens[::2],tokens[1::2])}
    rows = []
    for line in file:
        weight,n,typ,*stack = line.rstrip("\r\n").split("\t")
        size = int(stack.pop(0)) if size_aware else None
        rows.append((int(weight),int(n),typ,size,stack))
    return meta, rows


def fold_sizes(rows):
    totals = collections.Counter()
    for weight, ticks, typ, _, frames in rows:
        key = (typ, *frames)
        totals[key, "bytes"] += weight
        totals[key, "ticks"] += ticks
    return totals


def metrics(name, summary):
    s = summary
    b = s["cpu"]["allocatedBytes"]
    m = s["admittedMessages"]
    assert s["offeredMessages"] == m + s["droppedBeforeCommit"]
    assert s["firstBusinessHandlerEntries"] == m
    assert s["measurementScope"] == "load+drain" and m == s["dispatchBatchSizes"]["rows"]
    assert b == sum(s["processScopes"][k]["allocatedBytes"] for k in ["load","drain"])
    assert math.isclose(b/m, s["cpu"]["allocatedBytesPerMessage"])
    validate = calibration["Validate %s %d" % (s["codec"],s["encodedBodyBytes"])]
    return dict(arm=name, codec=s["codec"], body=s["encodedBodyBytes"], writer=s["outboxWriter"],
        inbox=s["inbox"], ordered=s["kafkaOrdered"], offered=s["offeredMessages"], admitted=m,
        dropped=s["droppedBeforeCommit"], duplicates=s["duplicateDeliveriesObservedThroughLastAck"],
        backlog=s["committedToEntryBacklogAtWindowEnd"], durable_screen=s["durableScreen"],
        batch=s["dispatchBatchSizes"]["meanRows"], allocated=b, process_B=round(b/m,2),
        validate_probe_B=validate, model_remaining_B=round(b/m-validate,2), model_validate_pct=round(100*validate*m/b,2))

calibration = {}
for row in (root/"calibration.txt").read_text(encoding="utf-8-sig").split("case | final 5 rounds B/op\n")[1].splitlines():
    key, vals = row.split(" | ")
    samples = list(map(float, vals.split(", ")))
    assert len(samples)==5 and min(samples)==max(samples)
    calibration[key]=int(samples[-1])

names = sorted(original_arms + followup_arms)
process, windows, groups = [], [], []
for name in names:
    code, summary, counts = inputs(name)
    if summary:
        process.append(metrics(name,summary))
    file = ev/(name+".tsv.gz")
    if not file.exists():  # no-trace control
        continue
    with gzip.open(file, "rt", encoding="utf-8-sig") as stream:
        meta, rows = read(stream, size_aware=True)
    if name in original_arms:
        with (data / f"e2e/stacks/{name}.stacks.tsv").open(encoding="utf-8-sig") as stream:
            original_meta, original_rows = read(stream, size_aware=False)
        if (any(meta.get(k) != v for k, v in original_meta.items())
                or fold_sizes(rows) != fold_sizes(original_rows)):
            raise ValueError(f"{name}: archive differs from the original stack groups")
    if meta["events_lost"] != 0:
        raise ValueError(f"{name}: trace reports lost events")
    if name == "rabbit-pilot":  # pilot without stage counts
        continue
    if len(counts) < 2:
        raise ValueError(f"{name}: missing stage-count endpoints")
    start, end = counts[:2]
    elapsed = (datetime.fromisoformat(end[0].replace('Z','+00:00')) -
               datetime.fromisoformat(start[0].replace('Z','+00:00'))).total_seconds()
    p, outbox, disp, cons, business = [int(y)-int(x) for x,y in zip(start[1:],end[1:])]
    assert p == outbox and cons == business and min(p,disp,cons)>0
    counter = meta["counter_alloc_bytes"]
    total = sum(r[0] for r in rows)
    # JetStream's counts span 69.754 seconds while its allocation counter covers 60 intervals.
    window_status = "invalid" if name == "jetstream" else "diagnostic" if code else "usable"
    windows.append(dict(arm=name,exit=code,window_status=window_status,counts_s=elapsed,tick_span_ms=meta["window_ms"],
        intervals=meta["counter_intervals"],lost=meta["events_lost"],ticks=sum(r[1] for r in rows),
        weights=total,counter=counter,produced=p,dispatched=disp,consumed=cons,
        per_produced=None if window_status == "invalid" else round(counter/p,1),
        per_consumed=None if window_status == "invalid" else round(counter/cons,1)))
    # These are overlapping diagnostics. Each row has only one denominator.
    agg = collections.defaultdict(collections.Counter)
    for weight,n,typ,size,frames in rows:
        owner,site = legacy.classify(frames)
        path = legacy.path(frames)
        first = next((f for f in frames if f.startswith("Princz.")), "")
        def add(key, stage="inbox"):
            agg[key,stage][size,"ticks"] += n
            agg[key,stage][size,"weight"] += weight
        if owner.startswith("harness:"):
            add("legacy-validation")
        if owner == "library" and path in ("inbox", "dispatch"):
            add("legacy-library-" + path, path)
        if owner in ("library","3rd-party<-library"):
            if path == "dispatch": add("legacy-linked-dispatch","dispatch")
            if path == "write": add("legacy-linked-write","write")
            if "EFCoreInbox" in first and "CommitAsync" in first:
                add("EF-commit")
                if path == "write": add("EF-commit-originally-write")
            if "EFCoreInbox" in first and "ExecuteProcessingAsync" in first:
                add("EF-execute")
        if "NpgsqlOutboxStore" in first and "ReadBatchAsync" in first and (
            "NpgsqlDataReader+<NextResult>" in typ or "NpgsqlConnector+<ReadMessageLong>" in typ):
            add("ST05-execute" if any("NpgsqlCommand+<ExecuteReader>" in f for f in frames) else "ST05-other","dispatch")
        if typ.startswith("StateMachineBox") and "Princz.Outbox" in typ:
            for method in ["AttemptAsync","BeginProcessingAsync","TryInsertAsync"]:
                if "<"+method+">" in typ:
                    add(method)
                    add("three-boxes")
        if "PublishCoreAsync" in first and "Amqp10" in first and typ == "System.Byte[]":
            add("amqp-"+("map" if "WriteSymbol" in site else "property" if "Properties.WriteField" in site
                         else "publisher" if "AmqpPublisher.PublishAsync" in site else "other"), "dispatch")
        if "PoolingArrayBufferWriter" in site and typ == "System.Byte[]":
            add("resize","write")
            add("resize-"+owner,"write")
            if any("AddOutboxMessage" in f for f in frames): add("resize-in-add","write")
    for (group,stage),v in sorted(agg.items()):
        denom = dict(inbox=cons,dispatch=disp,write=p)[stage]
        sizes = sorted({s for s,_ in v})
        ticks = sum(v[s,"ticks"] for s in sizes)
        weight = sum(v[s,"weight"] for s in sizes)
        groups.append(dict(arm=name,window_status=window_status,group=group,stage=stage,count=denom,ticks=ticks,weight=weight,
            weighted_B=None if window_status == "invalid" else round(counter*weight/total/denom,2),
            object_B_by_ticks=" ".join(f"{s}x{v[s,'ticks']}" for s in sizes)))
emit("process.csv",process)
emit("windows.csv",windows)
emit("diagnostics.csv",groups)
print(f"Verified {len(original_arms)} original stack tables.")
print(len(process),"verified harness results,",len(windows),"counted trace windows,",len(groups),"overlapping diagnostic groups")
