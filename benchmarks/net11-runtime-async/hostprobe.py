#!/usr/bin/env python3
"""Host sampler for the .NET 11 runtime-async benchmark (review backlog B22, docs/performance/net11-runtime-async-review-2026-12-09.md).

Once per second it appends one row to a CSV: /proc/pressure/io, Dirty and Writeback from /proc/meminfo, a few /proc/vmstat
and /proc/stat counters, flush counts from /proc/diskstats, iowait and steal shares, and the p50 and maximum of an
independent fsync probe (a 4 KB write plus fdatasync every 250 ms, in its own thread, so a stalled fsync shows up as
`fsync_pending_ms` in the rows written while it hangs). It separates host stalls from guest-induced ones: the probe does not
touch Postgres. Standard library only; Linux only (it reads /proc).

  python3 hostprobe.py --out RUN.host.csv [--probe-dir DIR] [--duration SECONDS]   sample until SIGTERM/SIGINT or the duration
  python3 hostprobe.py --summarize RUN.host.csv                                    print the per-run maxima as JSON

matrix.py starts one sampler per lane B run and copies the maxima into the run's summary (key "host").
"""
import argparse, csv, json, os, signal, statistics, threading, time
from pathlib import Path

COLUMNS = ["time", "elapsed_s",
           "io_some_avg10", "io_full_avg10", "io_some_delta_us", "io_full_delta_us",
           "dirty_kb", "writeback_kb", "pgpgout_delta", "nr_dirty", "nr_writeback",
           "procs_running", "procs_blocked", "iowait_pct", "steal_pct",
           "disk_writes_delta", "disk_flushes_delta", "disk_flush_ms_delta",
           "fsync_n", "fsync_p50_ms", "fsync_max_ms", "fsync_pending_ms"]


# ---------- parsers (pure; the unit tests feed them text) ----------
def parse_pressure(text):
    """/proc/pressure/io -> {"some": {"avg10": .., "total": ..}, "full": {...}}."""
    out = {}
    for line in text.splitlines():
        parts = line.split()
        if not parts: continue
        out[parts[0]] = {k: float(v) for k, v in (p.split("=", 1) for p in parts[1:])}
    return out


def parse_meminfo(text):
    """/proc/meminfo -> {name: kB}."""
    out = {}
    for line in text.splitlines():
        name, _, rest = line.partition(":")
        if rest.split(): out[name.strip()] = int(rest.split()[0])
    return out


def parse_vmstat(text):
    return {k: int(v) for k, v in (line.split() for line in text.splitlines() if len(line.split()) == 2)}


def parse_stat(text):
    """/proc/stat -> {"cpu": [user, nice, system, idle, iowait, irq, softirq, steal, ...], "procs_running": n, ...}."""
    out = {}
    for line in text.splitlines():
        parts = line.split()
        if not parts: continue
        if parts[0] == "cpu": out["cpu"] = [int(x) for x in parts[1:]]
        elif parts[0] in ("procs_running", "procs_blocked"): out[parts[0]] = int(parts[1])
    return out


def parse_diskstats(text, whole=None):
    """/proc/diskstats -> {device: {"writes": completed writes, "flushes": completed flushes, "flush_ms": ms flushing}}.
    Flush fields exist from Linux 5.5 (fields 16 and 17 after the device name); older kernels report 0. Loop, ram and zram devices are
    skipped; when `whole` (the names under /sys/block) is given, partitions are skipped too."""
    out = {}
    for line in text.splitlines():
        p = line.split()
        if len(p) < 14: continue
        name = p[2]
        if name.startswith(("loop", "ram", "zram")) or (whole is not None and name not in whole): continue
        flushes = int(p[18]) if len(p) >= 19 else 0
        flush_ms = int(p[19]) if len(p) >= 20 else 0
        out[name] = {"writes": int(p[7]), "flushes": flushes, "flush_ms": flush_ms}
    return out


def cpu_shares(before, after):
    """iowait and steal as a percentage of all CPU time between two /proc/stat cpu lines."""
    d = [b - a for a, b in zip(before, after)]
    total = sum(d[:8]) if len(d) >= 8 else sum(d)
    if total <= 0: return 0.0, 0.0
    iowait = d[4] if len(d) > 4 else 0
    steal = d[7] if len(d) > 7 else 0
    return 100.0 * iowait / total, 100.0 * steal / total


def row_of(prev, cur, fsync, now, started):
    """One CSV row from two raw snapshots (see snapshot()) and the fsync probe's latencies since the last row."""
    p_io, c_io = prev["pressure"], cur["pressure"]
    iowait, steal = cpu_shares(prev["stat"].get("cpu", []), cur["stat"].get("cpu", []))
    disk = lambda snap, f: sum(d[f] for d in snap["disk"].values())
    done, pending = fsync
    return {"time": round(now, 3), "elapsed_s": round(now - started, 3),
            "io_some_avg10": c_io.get("some", {}).get("avg10", ""), "io_full_avg10": c_io.get("full", {}).get("avg10", ""),
            "io_some_delta_us": _delta(p_io, c_io, "some"), "io_full_delta_us": _delta(p_io, c_io, "full"),
            "dirty_kb": cur["mem"].get("Dirty", ""), "writeback_kb": cur["mem"].get("Writeback", ""),
            "pgpgout_delta": cur["vm"].get("pgpgout", 0) - prev["vm"].get("pgpgout", 0),
            "nr_dirty": cur["vm"].get("nr_dirty", ""), "nr_writeback": cur["vm"].get("nr_writeback", ""),
            "procs_running": cur["stat"].get("procs_running", ""), "procs_blocked": cur["stat"].get("procs_blocked", ""),
            "iowait_pct": round(iowait, 2), "steal_pct": round(steal, 2),
            "disk_writes_delta": disk(cur, "writes") - disk(prev, "writes"),
            "disk_flushes_delta": disk(cur, "flushes") - disk(prev, "flushes"),
            "disk_flush_ms_delta": disk(cur, "flush_ms") - disk(prev, "flush_ms"),
            "fsync_n": len(done), "fsync_p50_ms": round(statistics.median(done), 3) if done else "",
            "fsync_max_ms": round(max(done), 3) if done else "", "fsync_pending_ms": round(pending, 3) if pending else 0}


def _delta(prev, cur, kind):
    if kind not in cur or kind not in prev: return ""
    return int(cur[kind].get("total", 0) - prev[kind].get("total", 0))


def summarize(path):
    """Per-run maxima of a host CSV (the values matrix.py puts into the summary). None when the file has no rows."""
    with open(path, newline="") as f:
        rows = list(csv.DictReader(f))
    if not rows: return None

    def col(name):
        return [float(r[name]) for r in rows if r.get(name) not in (None, "")]

    def mx(name):
        v = col(name)
        return max(v) if v else None

    p50s = col("fsync_p50_ms")
    fsync_max = max([x for x in (mx("fsync_max_ms"), mx("fsync_pending_ms")) if x is not None], default=None)
    return {"rows": len(rows), "seconds": round(float(rows[-1]["elapsed_s"]), 1),
            "ioSomeAvg10Max": mx("io_some_avg10"), "ioFullAvg10Max": mx("io_full_avg10"),
            "ioSomeDeltaMaxUs": mx("io_some_delta_us"), "ioFullDeltaMaxUs": mx("io_full_delta_us"),
            "dirtyMaxKb": mx("dirty_kb"), "writebackMaxKb": mx("writeback_kb"), "blockedMax": mx("procs_blocked"),
            "iowaitMaxPct": mx("iowait_pct"), "stealMaxPct": mx("steal_pct"), "diskFlushMsMax": mx("disk_flush_ms_delta"),
            "fsyncMaxMs": fsync_max, "fsyncP50MedianMs": round(statistics.median(p50s), 3) if p50s else None,
            "fsyncCount": int(sum(col("fsync_n")))}


# ---------- sampling ----------
def _read(path):
    try:
        return Path(path).read_text()
    except OSError:
        return ""


def snapshot(whole):
    return {"pressure": parse_pressure(_read("/proc/pressure/io")), "mem": parse_meminfo(_read("/proc/meminfo")),
            "vm": parse_vmstat(_read("/proc/vmstat")), "stat": parse_stat(_read("/proc/stat")),
            "disk": parse_diskstats(_read("/proc/diskstats"), whole)}


class FsyncProbe(threading.Thread):
    """Writes 4 KB at offset 0 of a private file and fdatasyncs it every `every` seconds; keeps the latencies."""

    def __init__(self, directory, every):
        super().__init__(daemon=True)
        self.path = Path(directory) / f"hostprobe-{os.getpid()}.dat"
        self.every, self.lock, self.done, self.started_at, self.stop = every, threading.Lock(), [], None, threading.Event()

    def run(self):
        fd = os.open(self.path, os.O_WRONLY | os.O_CREAT, 0o600)
        block = os.urandom(4096)
        try:
            nxt = time.monotonic()
            while not self.stop.is_set():
                with self.lock: self.started_at = time.monotonic()
                os.pwrite(fd, block, 0); os.fdatasync(fd)
                took = (time.monotonic() - self.started_at) * 1000.0
                with self.lock: self.done.append(took); self.started_at = None
                nxt += self.every
                self.stop.wait(max(0.0, nxt - time.monotonic()))
        finally:
            os.close(fd)
            try: self.path.unlink()
            except OSError: pass

    def take(self):
        """(latencies since the last take, age in ms of an fsync still in flight or 0)."""
        with self.lock:
            done, self.done = self.done, []
            pending = (time.monotonic() - self.started_at) * 1000.0 if self.started_at is not None else 0.0
        return done, pending


class Shutdown:
    """Signal-safe stop request. The handler only sets a plain attribute (and, on a second signal, leaves at once): a
    threading.Event.set() inside a signal handler can deadlock when the signal lands while the main thread holds the
    Event's lock (in its own wait() or set()). The sampling loop polls `requested` between short sleeps instead.
    On the first signal a SIGALRM watchdog is armed (default action: terminate), so the process ends within
    `grace` seconds even when a write or a /proc read hangs."""

    def __init__(self, grace=5):
        self.requested, self.grace, self.previous = False, grace, {}

    def handler(self, signum, frame):
        if self.requested: os._exit(128 + signum)  # a second signal: leave now (async-signal-safe)
        self.requested = True
        if hasattr(signal, "alarm") and self.grace: signal.alarm(self.grace)

    def install(self):
        if threading.current_thread() is not threading.main_thread(): return self
        for sig in (signal.SIGTERM, signal.SIGINT):
            self.previous[sig] = signal.signal(sig, self.handler)
        if hasattr(signal, "SIGALRM"): self.previous[signal.SIGALRM] = signal.signal(signal.SIGALRM, signal.SIG_DFL)
        return self

    def restore(self):
        if hasattr(signal, "alarm") and self.previous: signal.alarm(0)
        for sig, handler in self.previous.items(): signal.signal(sig, handler)
        self.previous = {}

    def sleep_until(self, deadline, step=0.05):
        """Sleeps until the monotonic deadline in slices of at most `step` seconds; returns early on a stop request."""
        while not self.requested:
            left = deadline - time.monotonic()
            if left <= 0: return
            time.sleep(min(step, left))


def sample(out, probe_dir, interval=1.0, every=0.25, duration=None, shutdown=None):
    shutdown = (shutdown or Shutdown()).install()
    probe = None
    try:
        whole = set(os.listdir("/sys/block")) if os.path.isdir("/sys/block") else None
        Path(probe_dir).mkdir(parents=True, exist_ok=True)
        probe = FsyncProbe(probe_dir, every); probe.start()
        started = time.time()
        prev = snapshot(whole)
        with open(out, "w", newline="") as f:
            w = csv.DictWriter(f, fieldnames=COLUMNS); w.writeheader(); f.flush()
            nxt = time.monotonic() + interval
            while not shutdown.requested:
                shutdown.sleep_until(nxt)
                nxt += interval
                cur = snapshot(whole)
                w.writerow(row_of(prev, cur, probe.take(), time.time(), started)); f.flush()
                prev = cur
                if duration is not None and time.time() - started >= duration: break
    finally:
        if probe is not None:
            probe.stop.set(); probe.join(timeout=2)  # a daemon thread: a hung fdatasync does not hold the exit
        shutdown.restore()


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--out", help="CSV to write")
    p.add_argument("--probe-dir", default=".", help="directory of the fsync probe file (put it on the disk Postgres uses)")
    p.add_argument("--interval", type=float, default=1.0)
    p.add_argument("--fsync-every", type=float, default=0.25)
    p.add_argument("--duration", type=float)
    p.add_argument("--summarize", metavar="CSV")
    a = p.parse_args()
    if a.summarize:
        print(json.dumps(summarize(a.summarize), indent=2)); return
    if not a.out: p.error("--out or --summarize is required")
    sample(a.out, a.probe_dir, a.interval, a.fsync_every, a.duration)


if __name__ == "__main__":
    main()
