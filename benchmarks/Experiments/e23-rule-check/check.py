"""E23: can the decision rule for disk runs tell a real gain from noise?

Uses the control rounds at 3,000/s recorded on 2026-12-07 on the disk host.
  python3 check.py                 reads rounds.csv beside this file (a few seconds)
  python3 check.py <results dir>   first rebuilds rounds.csv from the run files (5 GB, about a minute)
"""
import csv, glob, mmap, pathlib, random, re, sys
from concurrent.futures import ProcessPoolExecutor

DATA = pathlib.Path(__file__).with_name("rounds.csv")
BASE = "cb4-cap4-events5-single-array-mark-processed"
TIME = re.compile(rb'"producerTransactionMs":([0-9.]+)')
DROPPED = re.compile(rb'"droppedBeforeCommit":([0-9]+)')
# These two tuning controls use a dispatcher data source of their own, so they are not the control topology.
OTHER_TOPOLOGY = ("no-reset-on-close", "async-dispatch-commit")


def read(path):
    with open(path, "rb") as f, mmap.mmap(f.fileno(), 0, access=mmap.ACCESS_READ) as m:
        total = count = 0
        for match in TIME.finditer(m):
            total += float(match[1])
            count += 1
        return path, total / count, int(DROPPED.search(m)[1])


def rebuild(root):
    rows = {}
    for phase in ("producer", "diskproof"):
        for f in glob.glob(f"{root}/{phase}/r?-control.json"):
            rows[f] = (phase, "", "control")
    for phase in ("ladder", "dispatch", "topology"):
        for f in glob.glob(f"{root}/{phase}/*/*-rate3000-*{BASE}.json"):
            rows[f] = (phase, "", "control")
    for side in ("control", "candidate"):
        for f in glob.glob(f"{root}/tuning/*/*-{BASE}-{side}.json"):
            rows[f] = ("tuning", re.match(r"(.+)-r\d+-rate", pathlib.Path(f).name)[1], side)
    with ProcessPoolExecutor(6) as pool, open(DATA, "w", newline="") as out:
        w = csv.writer(out, lineterminator="\n")
        w.writerow(["phase", "option", "side", "round", "producerTransactionMeanMs", "dropped"])
        for f, mean, dropped in pool.map(read, sorted(rows)):
            w.writerow([*rows[f], re.search(r"(?:^|-)r(\d+)-", pathlib.Path(f).name)[1], f"{mean:.4f}", dropped])


def sd(v):
    m = sum(v) / len(v)
    return (sum((x - m) ** 2 for x in v) / (len(v) - 1)) ** 0.5


def main():
    if len(sys.argv) > 1:
        rebuild(sys.argv[1])
    with open(DATA) as f:
        rows = list(csv.DictReader(f))
    pool = [(float(r["producerTransactionMeanMs"]), int(r["dropped"])) for r in rows
            if r["side"] == "control" and r["option"] not in OTHER_TOPOLOGY]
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


if __name__ == "__main__":
    main()
