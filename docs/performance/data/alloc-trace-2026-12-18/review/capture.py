"""Compress the size-aware stack tables, retain follow-up harness summaries and verify original samples.
Usage: python capture.py path-to-analyzer-tsvs path-to-followup-runs
"""
import collections, gzip, hashlib, json, re, sys
from pathlib import Path
if not __debug__:
    raise SystemExit("Run without -O so the accounting checks are active.")

here = Path(__file__).resolve().parent
src, runs = map(Path, sys.argv[1:])
archived = here.parent / "e2e"
dest = here / "evidence"
def aggregate(path, size_column):
    totals = collections.Counter()
    for row in path.read_text(encoding="utf-8-sig").splitlines()[1:]:
        fields = row.split("\t")
        key = (fields[2], *fields[3+size_column:])
        totals[key, "bytes"] += int(fields[0])
        totals[key, "ticks"] += int(fields[1])
    return totals
def save(p, data):
    p.write_bytes(gzip.compress(data, mtime=0))
hashes = {}
stacks = []
for path in sorted(src.glob("*.raw.tsv")):
    name = path.name.split(".")[0]
    if name == "amqp10-check":  # interrupted before the harness finished
        continue
    base = archived / "stacks" / (name + ".stacks.tsv")
    if base.exists():
        assert aggregate(path, 1) == aggregate(base, 0), name
    elif not (runs / (name + ".json")).exists() and name != "kafka-ord":
        continue
    trace = src / (name + ".nettrace")
    if not trace.is_file() or trace.stat().st_size == 0:
        raise SystemExit(f"Missing or empty trace for {path.name}: {trace}")
    hashes[trace.name] = hashlib.sha256(trace.read_bytes()).hexdigest()
    stacks.append((name, path))
commands = []
for cmd in sorted(runs.glob("*.cmd")):
    exit_status = re.search(r"^exit (\d+)[ \t]*$", cmd.read_text(encoding="utf-8-sig"), re.M)
    if exit_status is None or (int(exit_status[1]) != 0 and cmd.stem != "kafka-ord"):
        continue
    log = cmd.with_suffix(".log")
    data = log.read_bytes()
    if int(exit_status[1]) == 0:
        assert json.loads(data[data.index(b"{"):])["measurementScope"] == "load+drain"
    commands.append((cmd, data))
# *.log is ignored in the original worktree. Preserve the inputs for a clean checkout.
# A replay from a clean archive can reuse the compressed copies already shipped with it.
original_logs = [cmd.with_suffix(".log") for cmd in sorted((archived / "runs").glob("*.cmd"))]
original_logs += [archived / "runs/rabbit-pilot.trace.log", here.parent / "micro/tests.log"]
dest.mkdir(exist_ok=True)
for path in original_logs:
    target = dest / (path.name + ".gz")
    if path.is_file():
        save(target, path.read_bytes())
    elif not target.is_file():
        raise SystemExit(f"Missing original log and archive for {path.name}")
for name, path in stacks:
    save(dest / (name + ".tsv.gz"), path.read_bytes())
for cmd, data in commands:
    save(dest / (cmd.stem + ".log.gz"), data)
    lines = cmd.read_text(encoding="utf-8-sig").splitlines()
    normalized = "".join(line.rstrip() + "\n" for line in lines)
    (dest / (cmd.stem + ".cmd.txt")).write_text(normalized, encoding="utf-8", newline="\n")
(here / "traces.sha256").write_text("".join(f"{h}  {n}\n" for n,h in hashes.items()), encoding="utf-8")
print("Checked all fields of the original stack groups after folding object sizes. Traces:", len(hashes))
