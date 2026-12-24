"""E23: can the decision rule for disk runs tell a real gain from noise?

Uses the control rounds at 3,000/s recorded on 2026-12-07 on the disk host, and the 12 equal rounds at 1,500/s of the
Readiness phase of 2026-12-09, which only confirm the two steadier figures chosen on the first session.
  python3 check.py                     reads rounds.csv beside this file (a few seconds)
  python3 check.py <...quiet-20261207T033124Z/results> <...quiet-20261209T023033Z/results>
                                       first rebuilds rounds.csv from the run files of both sessions (6 GB, under a minute)
"""
import csv, io, json, math, mmap, pathlib, random, re, sys, tempfile
from collections import Counter
from concurrent.futures import ProcessPoolExecutor

DATA = pathlib.Path(__file__).with_name("rounds.csv")
BASE = "cb4-cap4-events5-single-array-mark-processed"
SESSIONS = {"quiet-20261207T033124Z": "2026-12-07", "quiet-20261209T023033Z": "2026-12-09"}
FIRST_SESSION_ROUNDS = {"producer": 5, "diskproof": 5, "ladder": 5, "dispatch": 5, "topology": 3}
TUNING_OPTIONS = ("async-dispatch-commit", "batch-publish", "claim-with-save", "commit-with-insert", "dispatch-source",
                  "no-reset-on-close", "publish-parallelism", "publisher-connection")
TUNING_SIDES = ("control", "candidate")
RUNS = (
    *((phase, "control", "r*-control.json") for phase in ("producer", "diskproof")),
    *((phase, "control", f"*/*-rate3000-*{BASE}.json") for phase in ("ladder", "dispatch", "topology")),
    *(("tuning", side, f"*/*-rate3000-*{BASE}-{side}.json") for side in TUNING_SIDES),
    ("readiness", "control", f"*/*-rate1500-*{BASE}.json"),
)
RUN_NAME = re.compile(r"(?:(.+)-)?r([1-9]\d*)-")
ROW = re.compile(rb'"scheduledAtMs":([^,]+),.*?"producerCommitAtMs":([^,]+),.*?"producerTransactionMs":([^,]+),'
                 rb'"scheduledToProducerCommitMs":([^,]+),"producerCommitToFirstHandlerMs":([^,}]+)')
# These two tuning controls use a dispatcher data source of their own, so they are not the control topology.
OTHER_TOPOLOGY = ("no-reset-on-close", "async-dispatch-commit")


def pct(sorted_values, q):
    # The harness's nearest rank (Program.Percentile), so a figure from the rows equals the report's own.
    return sorted_values[math.ceil(len(sorted_values) * q) - 1]


def per_second_p99(pairs):
    seconds = {}
    for at, value in pairs:
        if at >= 0:
            seconds.setdefault(int(at // 1000), []).append(value)
    return {s: pct(sorted(v), .99) for s, v in seconds.items()}


def figures(path):
    """The figures of one run from its rows; old reports have no producerTransactionMs summary and no stall timeline."""
    with open(path, "rb") as f, mmap.mmap(f.fileno(), 0, access=mmap.ACCESS_READ) as m:
        cut = m.find(b'"results":[')
        if cut < 0 or not m[-256:].rstrip().endswith(b"}"):
            raise ValueError(f"{path}: incomplete report")
        report = json.loads(m[:cut].rstrip(b", ") + b"}")["report"]
        rows = [(None if r[1] == b"null" else float(r[1]), float(r[2]), float(r[3]), None if r[4] == b"null" else float(r[4]),
                 float(r[5])) for r in ROW.finditer(m, cut)]
    handler = report["producerCommitToFirstHandlerMs"]
    expected_samples = handler.get("samples")
    if not rows:
        raise ValueError(f"{path}: no result rows")
    if expected_samples is not None and len(rows) != expected_samples:
        raise ValueError(f"{path}: read {len(rows)} results, expected {expected_samples}")
    # One sample per transaction, as the harness groups them: its events share the start and the commit time.
    transactions = sorted({(commit, took) for _, commit, took, _, _ in rows}, key=lambda t: t[1])
    p50 = pct([took for _, took in transactions], .5)
    entry = per_second_p99((commit, e) for _, commit, _, _, e in rows)
    lower_quartile = pct(sorted(entry.values()), .25)
    stall = report.get("stall") or {}
    budget = stall.get("stallP99BudgetMs", 25)  # old reports have no budget: today's default of --stall-p99-ms
    schedule = per_second_p99((s, d) for s, commit, _, d, _ in rows if s is not None)
    slow = sum(v > budget for v in schedule.values())
    if isinstance(report.get("producerTransactionMs"), dict):
        assert abs(report["producerTransactionMs"]["p50"] - p50) < 1e-3, (path, p50)
    if stall:
        timeline = {t["second"]: t["producerCommitToFirstHandlerP99Ms"] for t in stall["timeline"]
                    if t["producerCommitToFirstHandlerP99Ms"] is not None}
        assert timeline.keys() == entry.keys() and all(abs(timeline[s] - entry[s]) < 1e-3 for s in entry), path
    return {"producerTransactionMeanMs": sum(r[2] for r in rows) / len(rows), "producerTransactionP50Ms": p50,
            "secondP99LowerQuartileMs": lower_quartile, "firstHandlerP99Ms": handler["p99"],
            "slowSeconds": slow, "dropped": report["droppedBeforeCommit"]}


def rebuild(roots):
    roots = [pathlib.Path(r).resolve() for r in roots]
    if (len(roots) != len(SESSIONS) or {r.parent.name for r in roots} != SESSIONS.keys()
            or any(r.name != "results" or not r.is_dir() for r in roots)):
        sys.exit("give the existing results folders of both sessions: quiet-20261207T033124Z/results and quiet-20261209T023033Z/results")

    rows = {}
    for root in roots:
        session = SESSIONS[root.parent.name]
        for phase, side, pattern in RUNS:
            for path in (root / phase).glob(pattern):
                match = RUN_NAME.match(path.name)
                if not match or not path.is_file():
                    sys.exit(f"invalid run file: {path}")
                rows[path] = (session, phase, match[1] if phase == "tuning" else "", side, int(match[2]))

    expected = Counter([
        *(("2026-12-07", phase, "", "control", n)
          for phase, count in FIRST_SESSION_ROUNDS.items() for n in range(1, count + 1)),
        *(("2026-12-07", "tuning", option, side, n)
          for option in TUNING_OPTIONS for side in TUNING_SIDES for n in range(1, 4)),
        *(("2026-12-09", "readiness", "", "control", n) for n in range(1, 13)),
    ])
    actual = Counter(rows.values())
    if actual != expected:
        sys.exit(f"expected all {expected.total()} runs once; missing: {sorted((expected - actual).elements())}; "
                 f"unexpected or duplicate: {sorted((actual - expected).elements())}")

    columns = ["producerTransactionMeanMs", "producerTransactionP50Ms", "secondP99LowerQuartileMs", "firstHandlerP99Ms",
               "slowSeconds", "dropped"]
    paths = sorted(rows, key=lambda p: (rows[p][0], p))
    with io.StringIO(newline="") as buffer:
        w = csv.writer(buffer, lineterminator="\n")
        w.writerow(["session", "phase", "option", "side", "round", *columns])
        # Three processes: the files are 100 MB each and the host is shared.
        with ProcessPoolExecutor(3) as pool:
            for path, v in zip(paths, pool.map(figures, paths), strict=True):
                w.writerow([*rows[path], *(v[c] if isinstance(v[c], int) else f"{v[c]:.4f}" for c in columns)])
        content = buffer.getvalue()

    temporary = None
    try:
        with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", newline="", dir=DATA.parent,
                                         prefix=f".{DATA.name}.", delete=False) as out:
            temporary = pathlib.Path(out.name)
            out.write(content)
        temporary.chmod(0o644)  # NamedTemporaryFile creates 0600; keep the tracked file readable
        temporary.replace(DATA)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


def sd(v):
    m = sum(v) / len(v)
    return (sum((x - m) ** 2 for x in v) / (len(v) - 1)) ** 0.5


def lower(picks, values, gain):
    # E23's rule: the faster arm (the first five rounds of a draw, less the gain) is lower in at least 4 of 5 rounds.
    return sum(sum(values[i] - gain < values[j] for i, j in zip(p[:5], p[5:])) >= 4 for p in picks) / len(picks)


def wins(picks, quartile, p99, slow, dropped, gain):
    """The README's whole rule for the lower quartile: also median p99 and slow seconds not higher, no more drops in total.
    A true gain lowers both commit-to-entry figures; slow seconds and drops stay as recorded."""
    def median(v):
        return sorted(v)[2]

    def won(p):
        a, b = p[:5], p[5:]
        return (lower([p], quartile, gain) == 1 and median([p99[i] - gain for i in a]) <= median([p99[j] for j in b])
                and median([slow[i] for i in a]) <= median([slow[j] for j in b])
                and sum(dropped[i] for i in a) <= sum(dropped[j] for j in b))
    return sum(map(won, picks)) / len(picks)


def main():
    if len(sys.argv) > 1:
        rebuild(sys.argv[1:])
    with open(DATA) as f:
        rows = list(csv.DictReader(f))
    pool = [(float(r["producerTransactionMeanMs"]), int(r["dropped"])) for r in rows
            if r["session"] == "2026-12-07" and r["side"] == "control" and r["option"] not in OTHER_TOPOLOGY]
    assert len(pool) == 41, len(pool)
    means = sorted(x for x, _ in pool)
    print(f"{len(pool)} equal rounds: mean transaction {means[0]:.2f} to {means[-1]:.2f} ms, median {means[20]:.2f}, sd {sd(means):.2f}")

    random.seed(1)
    draws = 100_000
    for gain in (0, 0.2, 0.5, 1.0):
        time_only = whole_step = 0
        for _ in range(draws):
            s = random.sample(pool, 10)
            a, b = s[:5], s[5:]
            faster = sum(x[0] - gain < y[0] for x, y in zip(a, b)) >= 4
            time_only += faster
            whole_step += faster and sum(x[1] for x in a) <= sum(y[1] for y in b)
        print(f"arm {gain:.1f} ms faster: lower in 4 of 5 rounds {time_only / draws:.0%}, and no more drops {whole_step / draws:.0%}")

    # Rounds that ran back to back, with the mean effect of each option removed.
    side = {(r["option"], r["round"], r["side"]): float(r["producerTransactionMeanMs"]) for r in rows if r["option"]}
    diffs = {}
    for (option, n, which), value in side.items():
        if which == "control":
            diffs.setdefault(option, []).append(side[option, n, "candidate"] - value)
    rest = [d - sum(v) / len(v) for v in diffs.values() for d in v]
    noise = (sum(x * x for x in rest) / (len(rest) - len(diffs))) ** 0.5
    pairs = ((1.645 + 0.842) * noise / 0.2) ** 2
    print(f"back-to-back pairs: sd of the difference {noise:.2f} ms, against {sd(means) * 2 ** 0.5:.2f} for independent rounds")
    print(f"pairs needed to find 0.2 ms (one-sided 5%, power 80%): about {pairs:.0f}")

    # Two steadier figures, chosen after seeing 2026-12-07, so that session fixes the method and 2026-12-09 confirms it.
    # Rules fixed before measuring, in both sessions: (1) the median producer transaction has a standard deviation of at
    # most 0.10 ms between equal rounds; (2) five rounds against five find a 5 ms gain in the lower quartile of the
    # per-second p99 in at least 65% of draws, with false alarms no more frequent than for the p99 over all messages.
    # The gains are a constant taken off recorded rounds of one arm, not two real arms.
    met = {1: True, 2: True}
    for session in ("2026-12-07", "2026-12-09"):
        equal = [r for r in rows if r["session"] == session and r["side"] == "control" and r["option"] not in OTHER_TOPOLOGY]
        print(f"\n{session}: {len(equal)} equal rounds")
        if len(equal) < 10:
            print("  too few for a draw of five rounds against five")
            met = {1: None, 2: None}
            break
        figure = {k: [float(r[k]) for r in equal] for k in ("producerTransactionP50Ms", "secondP99LowerQuartileMs", "firstHandlerP99Ms")}
        p50 = figure["producerTransactionP50Ms"]
        met[1] &= sd(p50) <= 0.10
        slow = sorted(int(r["slowSeconds"]) for r in equal)
        print(f"  median producer transaction: mean {sum(p50) / len(p50):.3f} ms, sd {sd(p50):.3f} ms (mean of a round: sd "
              f"{sd([float(r['producerTransactionMeanMs']) for r in equal]):.3f} ms); slow seconds per round {slow[0]} to {slow[-1]}")
        rng = random.Random(1)
        picks = [rng.sample(range(len(equal)), 10) for _ in range(20_000)]
        for key, gains in (("producerTransactionP50Ms", (0, 0.1, 0.2)), ("secondP99LowerQuartileMs", (0, 3, 5, 10)),
                           ("firstHandlerP99Ms", (0, 3, 5, 10))):
            print(f"  {key} lower in 4 of 5 rounds: " + ", ".join(f"{g} ms {lower(picks, figure[key], g):.1%}" for g in gains))
        whole = [figure["secondP99LowerQuartileMs"], figure["firstHandlerP99Ms"], [int(r["slowSeconds"]) for r in equal],
                 [int(r["dropped"]) for r in equal]]
        print("  secondP99LowerQuartileMs, whole README rule: " + ", ".join(f"{g} ms {wins(picks, *whole, g):.1%}" for g in (0, 3, 5, 10)))
        # Without ties every figure gives 6 of 32 orderings at no gain; the margin is the noise of 20,000 draws.
        met[2] &= (lower(picks, figure["secondP99LowerQuartileMs"], 5) >= 0.65
                   and lower(picks, figure["secondP99LowerQuartileMs"], 0) <= lower(picks, figure["firstHandlerP99Ms"], 0) + 0.01)
    for rule in (1, 2):
        print(f"rule {rule}: {'not checked' if met[rule] is None else 'met' if met[rule] else 'missed'}")


if __name__ == "__main__":
    main()
