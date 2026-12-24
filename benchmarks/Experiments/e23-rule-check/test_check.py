"""python3 -m unittest test_check   (in this folder)"""
import csv, json, os, pathlib, tempfile, unittest
from unittest import mock

import check

# (scheduledAtMs, producerCommitAtMs, producerTransactionMs, scheduledToProducerCommitMs, producerCommitToFirstHandlerMs)
# Eight seconds with commits, so the lower quartile by nearest rank is the second smallest per-second p99, not the minimum.
ROWS = [
    (90, 100, 1, 10, 1),
    # One transaction of 120 events in second 1: its p99 (3) is neither its maximum (50) nor its p75 or median (2).
    *[(1090, 1100, 4, 10, e) for e in [2] * 118 + [3, 50]],
    (2090, 2100, 6, 25, 4),  # exactly on the default budget of 25: not slow
    (3950, 4050, 8, 100, 5),  # scheduled in second 3, committed in second 4: slow by its schedule second
    (4090, 4100, 7, 30, 6),  # slow at the default budget of 25, not at a budget of 40
    (-500, 4060, 9, 100, 1),  # scheduled before the start: never counted as a slow second
    (5090, 5100, 3, 10, 7), (6090, 6100, 3, 10, 8), (7090, 7100, 3, 10, 9), (8090, 8100, 3, 10, 10),
]
# Per-second commit-to-entry p99: 1, 3, 4, 6, 7, 8, 9, 10.
TIMELINE = [(0, 10, 1), (1, 10, 3), (2, 25, 4), (3, 100, None), (4, 30, 6), (5, 10, 7), (6, 10, 8), (7, 10, 9), (8, 10, 10),
            (9, None, None)]


def report(rows, **extra):
    results = [{"messageId": str(i), "producerOperationId": None, "scheduledAtMs": s, "offeredAtMs": s,
                "producerCommitAtMs": c, "brokerReceivedAtMs": c, "firstHandlerAtMs": c + e,
                "producerTransactionMs": t, "scheduledToProducerCommitMs": d, "producerCommitToFirstHandlerMs": e}
               for i, (s, c, t, d, e) in enumerate(rows)]
    body = {"report": {"droppedBeforeCommit": 7, "producerCommitToFirstHandlerMs": {"p99": 20.0, "samples": len(rows)}, **extra},
            "results": results}
    return json.dumps(body, separators=(",", ":"))


def stall(budget):
    return {"stallP99BudgetMs": budget, "timeline": [
        {"second": s, "scheduledToProducerCommitP99Ms": d, "producerCommitToFirstHandlerP99Ms": p} for s, d, p in TIMELINE]}


class Figures(unittest.TestCase):
    def read(self, text):
        with tempfile.TemporaryDirectory() as d:
            path = pathlib.Path(d) / "r1-control.json"
            path.write_text(text)
            return check.figures(str(path))

    def test_figures_from_the_rows_of_an_old_report(self):
        f = self.read(report(ROWS, producerCommitToFirstHandlerMs={"p99": 20.0}) + "\n")
        self.assertAlmostEqual(f["producerTransactionMeanMs"], 523 / 129)  # per event, as E23 recorded it
        self.assertEqual(f["producerTransactionP50Ms"], 3)  # per transaction: 1, 3, 3, 3, 3, 4, 6, 7, 8, 9
        self.assertEqual(f["secondP99LowerQuartileMs"], 3)
        self.assertEqual(f["firstHandlerP99Ms"], 20.0)
        self.assertEqual(f["slowSeconds"], 2)  # schedule seconds 3 and 4 at the default budget of 25
        self.assertEqual(f["dropped"], 7)

    def test_rows_agree_with_the_summaries_of_a_new_report(self):
        f = self.read(report(ROWS, producerTransactionMs={"p50": 3}, stall=stall(40)))
        self.assertEqual((f["producerTransactionP50Ms"], f["secondP99LowerQuartileMs"], f["slowSeconds"]), (3, 3, 1))
        with self.assertRaises(AssertionError):
            self.read(report(ROWS, producerTransactionMs={"p50": 4}, stall=stall(40)))
        wrong = stall(40)
        wrong["timeline"][1]["producerCommitToFirstHandlerP99Ms"] = 21
        with self.assertRaises(AssertionError):
            self.read(report(ROWS, producerTransactionMs={"p50": 3}, stall=wrong))


class Rule(unittest.TestCase):
    # Rounds 0 to 4 are the faster arm, 5 to 9 the control.
    PICK = [list(range(10))]
    QUARTILE = [5, 5, 5, 5, 9, 6, 6, 6, 6, 6]
    P99 = [50] * 10
    SLOW = [3] * 10
    DROPPED = [0] * 10

    def wins(self, gain=0, **change):
        values = {"quartile": self.QUARTILE, "p99": self.P99, "slow": self.SLOW, "dropped": self.DROPPED}
        values.update(change)
        return check.wins(self.PICK, values["quartile"], values["p99"], values["slow"], values["dropped"], gain)

    def test_the_whole_rule_needs_every_part(self):
        self.assertEqual(self.wins(), 1)
        self.assertEqual(self.wins(quartile=[5, 5, 5, 9, 9, 6, 6, 6, 6, 6]), 0)  # lower in only 3 of 5 rounds
        self.assertEqual(self.wins(quartile=[9, 9, 9, 9, 9, 6, 6, 6, 6, 6], gain=4), 1)  # the gain is taken off the faster arm
        self.assertEqual(self.wins(p99=[51, 51, 51, 0, 0, 50, 50, 50, 50, 50]), 0)  # median p99 higher
        self.assertEqual(self.wins(p99=[52, 52, 52, 0, 0, 50, 50, 50, 50, 50], gain=2), 1)  # the gain lowers the p99 too
        self.assertEqual(self.wins(slow=[4, 4, 4, 0, 0, 3, 3, 3, 3, 3]), 0)  # median slow seconds higher
        self.assertEqual(self.wins(dropped=[1, 0, 0, 0, 0, 0, 0, 0, 0, 0]), 0)  # more offers dropped in total


class Rebuild(unittest.TestCase):
    def setUp(self):
        scratch = pathlib.Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.roots = {date: scratch / folder / "results" for folder, date in (
            ("quiet-20261207T033124Z", "2026-12-07"), ("quiet-20261209T023033Z", "2026-12-09"))}
        with check.DATA.open(newline="") as tracked:
            self.expected = list(csv.DictReader(tracked))
        self.data = scratch / "rounds.csv"
        self.data.write_bytes(b"keep the old CSV\n")
        self.enterContext(mock.patch.object(check, "DATA", self.data))

    def populate(self):
        paths = []
        for row in self.expected:
            phase, option, side, n = (row[k] for k in ("phase", "option", "side", "round"))
            folder = self.roots[row["session"]] / phase
            if phase in ("producer", "diskproof"):
                name = f"r{n}-control.json"
            else:
                folder = folder / "matrix"
                rate = 1500 if phase == "readiness" else 3000
                label = option or "rabbit-batching"
                suffix = f"-{side}" if option else ""
                name = f"{label}-r{n}-rate{rate}-rabbit-npgsql-cb4-cap4-events5-single-array-mark-processed{suffix}.json"
            folder.mkdir(parents=True, exist_ok=True)
            path = folder / name
            path.write_text(report(ROWS), encoding="utf-8")
            paths.append(path)
        return paths

    def assert_preserved(self):
        self.assertEqual(self.data.read_bytes(), b"keep the old CSV\n")
        self.assertEqual(list(self.data.parent.glob(".rounds.csv.*")), [])

    def test_both_exact_session_folders_are_required(self):
        first, second = self.roots.values()
        first.mkdir(parents=True)
        other = second.parent.with_name("quiet-20261209T040000Z") / "results"
        other.mkdir(parents=True)
        nested = second / "backup"
        nested.mkdir(parents=True)
        for roots in ((first,), (first, other), (first, nested), (first, first)):
            with self.subTest(roots=roots), self.assertRaisesRegex(SystemExit, "existing results folders"):
                check.rebuild(roots)
        self.assert_preserved()

    def test_a_missing_run_does_not_replace_the_csv(self):
        self.populate()[-1].unlink()
        with self.assertRaisesRegex(SystemExit, "expected all 83 runs once"):
            check.rebuild(self.roots.values())
        self.assert_preserved()

    def test_a_duplicate_cannot_stand_in_for_a_missing_run(self):
        paths = self.populate()
        paths[-1].unlink()
        duplicate = paths[-2].parent.with_name("retry") / paths[-2].name
        duplicate.parent.mkdir()
        duplicate.write_bytes(paths[-2].read_bytes())
        with self.assertRaisesRegex(SystemExit, "unexpected or duplicate"):
            check.rebuild(self.roots.values())
        self.assert_preserved()

    def test_an_incomplete_report_does_not_replace_the_csv(self):
        with self.populate()[-1].open("w", encoding="utf-8") as out:
            out.write(report(ROWS, producerCommitToFirstHandlerMs={"p99": 20.0, "samples": len(ROWS) + 1}))
        with self.assertRaisesRegex(ValueError, "read 129 results, expected 130"):
            check.rebuild(self.roots.values())
        self.assert_preserved()

    def test_complete_rebuild_replaces_the_csv(self):
        self.populate()
        check.rebuild(reversed(list(self.roots.values())))
        with self.data.open(newline="") as rebuilt:
            actual = list(csv.DictReader(rebuilt))
        key = ("session", "phase", "option", "side", "round")
        self.assertEqual(len(actual), 83)
        self.assertEqual([tuple(r[k] for k in key) for r in actual], [tuple(r[k] for k in key) for r in self.expected])
        self.assertTrue(all(r["producerTransactionP50Ms"] == "3.0000" for r in actual))
        self.assertEqual(list(self.data.parent.glob(".rounds.csv.*")), [])
        if os.name == "posix":
            self.assertEqual(self.data.stat().st_mode & 0o777, 0o644)


if __name__ == "__main__":
    unittest.main()
