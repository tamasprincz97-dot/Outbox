"""Charts of the comparison lanes (R1 A/A, R2 head against base, R3 publishers, R8 inbox) and the run timeline.

Run from this folder: python make_lane_charts.py   (needs matplotlib and pandas)
Reads the CSV files one folder up and writes PNG files beside this script.
"""
from pathlib import Path

import matplotlib.pyplot as plt
import numpy as np
import pandas as pd
from matplotlib.lines import Line2D

import style as s

HERE = Path(__file__).parent
DATA = HERE.parent
HOST = "Windows 11 workstation, Ryzen 9 9900X, Docker Desktop, 2026-11-27."
LANES = ["producer", "read", "complete", "process", "publishers", "endtoend", "inbox-first", "inbox-duplicate"]


def is_ours(row):
    return row.startswith("Princz") or row.startswith("RabbitMQ.") or row.startswith("Confluent.") \
        or row.startswith("Dekaf") or row.startswith("NATS.")


def aa_noise_chart():
    a = pd.read_csv(DATA / "r1-aa.csv")
    a = a[a["row"].notna()]
    lanes = [lane for lane in LANES if lane in set(a.lane)]
    fig, axes = plt.subplots(1, 2, figsize=(10.5, 3.6), sharey=True)
    for ax, col, title in zip(axes, ["msgs_abs_dev", "alloc_abs_dev"],
                              ["Throughput (msg/s)", "Allocation (B/op)"]):
        for y, lane in enumerate(lanes[::-1]):
            v = a[a.lane == lane][col].dropna() * 100
            ax.scatter(np.clip(v, 0.05, None), np.full(len(v), y) + np.random.default_rng(1).uniform(-0.22, 0.22, len(v)),
                       s=12, color=s.GRAY, alpha=0.7, linewidth=0)
            med, p90 = v.median(), v.quantile(0.9)
            ax.plot([max(med, 0.05)] * 2, [y - 0.32, y + 0.32], color=s.BLUE, linewidth=2.5)
            ax.plot([max(p90, 0.05)] * 2, [y - 0.32, y + 0.32], color=s.ORANGE, linewidth=2.5)
            ax.annotate(f"p90 {p90:.1f}%", (max(v.max(), p90, 0.05), y), xytext=(8, 0), textcoords="offset points",
                        fontsize=8, color=s.INK2, va="center")
        ax.set_xscale("log")
        ax.set_xlim(0.04, 3000)
        ax.set_xticks([0.1, 1, 5, 10, 100, 1000])
        ax.set_xticklabels(["0.1%", "1%", "5%", "10%", "100%", "1000%"])
        ax.minorticks_off()
        ax.axvline(5, color=s.INK2, linewidth=1, linestyle=(0, (3, 3)))
        ax.set_yticks(range(len(lanes)))
        ax.set_yticklabels(lanes[::-1])
        ax.grid(axis="y", visible=False)
        ax.set_title(title, fontsize=10)
        ax.set_xlabel("|run B / run A - 1| per cell, same build (log scale)")
    handles = [Line2D([0], [0], color=s.BLUE, linewidth=2.5, label="median cell"),
               Line2D([0], [0], color=s.ORANGE, linewidth=2.5, label="90th percentile (the noise floor used)"),
               Line2D([0], [0], color=s.GRAY, marker="o", linewidth=0, markersize=4, label="one cell"),
               Line2D([0], [0], color=s.INK2, linewidth=1, linestyle=(0, (3, 3)), label="5% threshold")]
    fig.suptitle("R1: how far two runs of the same build lie apart (A/A noise)", x=0.01, ha="left", fontsize=12,
                 fontweight="bold")
    fig.tight_layout()
    fig.legend(handles=handles, loc="upper left", bbox_to_anchor=(0.01, 0.0), ncol=4, fontsize=8)
    s.finish(fig, HERE / "r1-aa-noise.png",
             "289 cells measured in both runs (3 samples each). Values below 0.05% are drawn at 0.05%. "
             "endtoend and inbox are missing: run A crashed before them. " + HOST, note_inches_below=0.42)


def r2_throughput_chart():
    r2 = pd.read_csv(DATA / "r2-head-vs-base.csv")
    aa = pd.read_csv(DATA / "r1-aa.csv")
    lanes = [lane for lane in LANES if lane in set(r2.lane)]
    fig, ax = plt.subplots(figsize=(10.5, 4.6))
    rng = np.random.default_rng(7)
    for x, lane in enumerate(lanes):
        part = r2[r2.lane == lane]
        floor = part.aa_msgs_p90.iloc[0]
        ax.fill_between([x - 0.42, x + 0.42], max(1 - floor, 0.085), min(1 + floor, 4.6), color=s.GRID, alpha=0.7, linewidth=0)
        ours = part["row"].map(is_ours)
        shown = part.msgs_label.str.startswith("shown")
        jitter = rng.uniform(-0.34, 0.34, len(part))
        for mask, color, size, z in [(~ours & ~shown, s.GRAY, 12, 2), (ours & ~shown, s.BLUE, 12, 3)]:
            ax.scatter(x + jitter[mask.values], part.msgs_ratio_pooled[mask], s=size, color=color, alpha=0.55,
                       linewidth=0, zorder=z)
        for mask, color in [(~ours & shown, s.INK2), (ours & shown, s.BLUE)]:
            ax.scatter(x + jitter[mask.values], part.msgs_ratio_pooled[mask], s=46, facecolor=color,
                       edgecolor=s.INK, linewidth=1.1, zorder=4, marker="D")
    ax.axhline(1, color=s.INK2, linewidth=1)
    ax.set_yscale("log")
    ax.set_ylim(0.085, 4.6)
    ax.set_yticks([0.1, 0.25, 0.5, 1, 2, 4])
    ax.set_yticklabels(["0.1x", "0.25x", "0.5x", "1x", "2x", "4x"])
    ax.minorticks_off()
    ax.set_xticks(range(len(lanes)))
    ax.set_xticklabels(lanes)
    ax.grid(axis="x", visible=False)
    ax.set_ylabel("msg/s of head / msg/s of base (log scale)")
    ax.set_title("R2: throughput of head 8d50e90 against base 6c89de5, one point per cell")
    handles = [Line2D([0], [0], color=s.BLUE, marker="o", linewidth=0, markersize=5, label="this library's rows"),
               Line2D([0], [0], color=s.GRAY, marker="o", linewidth=0, markersize=5,
                      label="other libraries' rows (their code did not change: a control)"),
               Line2D([0], [0], markerfacecolor=s.SURFACE, markeredgecolor=s.INK, marker="D", linewidth=0,
                      markersize=7, label="labelled shown (every pairing agrees, beyond 5% and the noise floor)"),
               Line2D([0], [0], color=s.GRID, linewidth=8, label="the lane's noise floor (A/A 90th percentile)")]
    fig.legend(handles=handles, loc="upper left", bbox_to_anchor=(0.01, 0.0), ncol=2, fontsize=8)
    s.finish(fig, HERE / "r2-throughput-ratio.png",
             "418 cells; ratio of pooled medians (2 base runs, up to 2 head runs, 3 samples each). Above 1x = head "
             "faster. Head warms up by time, base by 50 operations,\nso producer, publishers and endtoend mix a "
             "harness change into the ratio. " + HOST, note_inches_below=0.62)


def r2_alloc_chart():
    r2 = pd.read_csv(DATA / "r2-head-vs-base.csv")
    shown = r2[r2.alloc_label.str.startswith("shown")].copy()
    shown["name"] = shown.apply(lambda r: f"{r['lane']}  {r['row']}  {int(r.payload_bytes):,} B x {int(r.batch_size)}",
                                axis=1)
    shown = shown.sort_values("alloc_delta_pct", ascending=False).reset_index(drop=True)
    fig, ax = plt.subplots(figsize=(10, 1.2 + 0.27 * len(shown)))
    colors = [s.GOOD if v < 0 else s.CRITICAL for v in shown.alloc_delta_pct]
    ax.barh(range(len(shown)), shown.alloc_delta_pct, color=colors, height=0.62)
    for y, r in shown.iterrows():
        text = f"{r.alloc_delta_bytes:+,.0f} B ({r.alloc_delta_pct:+.1f}%)"
        if r.alloc_ranges_overlap:
            text += "  ranges overlap"
        ax.annotate(text, (r.alloc_delta_pct, y), xytext=(-5 if r.alloc_delta_pct < 0 else 5, 0),
                    textcoords="offset points", ha="right" if r.alloc_delta_pct < 0 else "left", va="center",
                    fontsize=7.5, color=s.INK2)
    ax.axvline(0, color=s.INK2, linewidth=1)
    ax.set_yticks(range(len(shown)))
    ax.set_yticklabels(shown["name"], fontsize=7.5)
    ax.set_xlim(shown.alloc_delta_pct.min() * 1.55, max(shown.alloc_delta_pct.max(), 1) * 3.2)
    ax.grid(axis="y", visible=False)
    ax.set_xlabel("change of allocated bytes per operation, head against base (median of pooled samples)")
    ax.set_title("R2: the cells where allocation moved in every pairing")
    handles = [Line2D([0], [0], color=s.GOOD, linewidth=7, label="head allocates less"),
               Line2D([0], [0], color=s.CRITICAL, linewidth=7, label="head allocates more")]
    fig.legend(handles=handles, loc="upper left", bbox_to_anchor=(0.01, 0.0), ncol=2, fontsize=8)
    s.finish(fig, HERE / "r2-allocation-shown.png",
             "26 of 418 cells. An operation is one unit of work (producer), one batch (publishers, endtoend, read). "
             "Allocation is process-wide, so it includes the client and the consumer. " + HOST,
             note_inches_below=0.42)


def r3_transport_chart():
    cells = pd.read_csv(DATA / "lanes-cells.csv")
    head = cells[cells.run.isin(["r3-head-1336", "r3-head-1406"]) & (cells.batch_size == 100)]
    rows = [("RabbitMQ.Client-confirmed-raw-p16", "RabbitMQ 0.9.1 (p16)"),
            ("RabbitMQ.Client-confirmed-raw-zerocopy-p16", "RabbitMQ 0.9.1 zero-copy (p16)"),
            ("RabbitMQ.AMQP.Client-confirmed-raw-p16", "RabbitMQ AMQP 1.0 (p16)"),
            ("Confluent.Kafka-confirmed-raw-linger0-p16", "Kafka, Confluent, linger 0 (p16)"),
            ("Dekaf-confirmed-raw-p16", "Kafka, Dekaf, linger 0 (p16)"),
            ("NATS.JetStream-confirmed-raw-p4", "NATS JetStream (p4)")]
    rows = [(r, n) for r, n in rows if r in set(head["row"])]
    payloads = [512, 8192, 51200]
    fig, axes = plt.subplots(2, 3, figsize=(11, 5.6), sharey="row")
    for col, payload in enumerate(payloads):
        for line, (metric, lo, hi, unit) in enumerate([("msgs_median", "msgs_min", "msgs_max", "msg/s"),
                                                       ("alloc_median", "alloc_min", "alloc_max", "KB per message")]):
            ax = axes[line][col]
            for y, (row, name) in enumerate(rows[::-1]):
                part = head[(head["row"] == row) & (head.payload_bytes == payload)]
                if part.empty:
                    continue
                scale = 1 if line == 0 else 1 / 1024 / 100
                med = part[metric].median() * scale
                ax.barh(y, med, color=s.BLUE, height=0.55)
                ax.plot([part[lo].min() * scale, part[hi].max() * scale], [y, y], color=s.INK, linewidth=1.2)
                ax.annotate(f"{med:,.0f}" if med >= 100 else f"{med:,.1f}", (part[hi].max() * scale, y),
                            xytext=(5, 0), textcoords="offset points", fontsize=7.5, color=s.INK2, va="center")
            ax.set_yticks(range(len(rows)))
            ax.set_yticklabels([n for _, n in rows[::-1]], fontsize=8)
            ax.grid(axis="y", visible=False)
            ax.set_xlim(0, ax.get_xlim()[1] * 1.22)
            ax.set_title(f"{payload:,} B payload: {unit}", fontsize=9.5)
    fig.suptitle("R3: publishing a batch of 100 through each transport (head, two runs of 5 samples)", x=0.01,
                 ha="left", fontsize=12, fontweight="bold")
    fig.tight_layout()
    s.finish(fig, HERE / "r3-transports.png",
             "Bar: median of the two head runs' medians. Black line: lowest to highest sample. Timed from dispatch to "
             "every broker confirmation and consumer arrival; in-memory store.\nAllocation is the whole process "
             "(publisher, client, consumer) divided by 100 messages. Throughput is a lead. " + HOST)


def r8_inbox_chart():
    r8 = pd.read_csv(DATA / "r8-inbox.csv")
    r8 = r8[r8.run == "r8-inbox"]
    rows = ["Princz-repository", "Princz-consumer-inmemory", "MassTransit-consumer-inmemory"]
    fig, axes = plt.subplots(1, 2, figsize=(10.5, 3.0), sharey=True)
    for ax, lane, title in zip(axes, ["inbox-first", "inbox-duplicate"],
                               ["First delivery (marker committed)", "Duplicate delivery (rejected)"]):
        for y, row in enumerate(rows[::-1]):
            r = r8[(r8.lane == lane) & (r8["row"] == row)].iloc[0]
            ax.barh(y, r.alloc_median, color=s.BLUE if row.startswith("Princz") else s.GRAY, height=0.55)
            ax.annotate(f"{r.alloc_median:,.0f} B   {r.msgs_median:,.0f} msg/s", (r.alloc_median, y),
                        xytext=(5, 0), textcoords="offset points", fontsize=8.5, color=s.INK2, va="center")
        ax.set_yticks(range(len(rows)))
        ax.set_yticklabels(rows[::-1])
        ax.grid(axis="y", visible=False)
        ax.set_xlim(0, 480000)
        ax.set_xticks([0, 100000, 200000, 300000])
        ax.set_xticklabels(["0", "100 KB", "200 KB", "300 KB"])
        ax.set_title(title, fontsize=10)
        ax.set_xlabel("allocated bytes per delivery")
    fig.suptitle("R8: inbox, allocation per delivery (head, 5 samples of 40 deliveries)", x=0.01, ha="left",
                 fontsize=12, fontweight="bold")
    fig.tight_layout()
    s.finish(fig, HERE / "r8-inbox.png",
             "Blue: this library. Grey: MassTransit's own inbox consumer. Payload 468 B. The consumer rows include "
             "MassTransit's in-memory transport. " + HOST)


def timeline_chart():
    steps = [("R5 BenchmarkDotNet classes", "12:45:41", "13:12:32", "ok"),
             ("R8 inbox lane", "13:12:32", "13:12:43", "ok"),
             ("R6 E16 body owner", "13:12:43", "13:14:25", "ok"),
             ("R7 E17 Kafka clients", "13:14:25", "13:27:36", "failed"),
             ("R3 publishers, base/head x 2", "13:27:36", "14:24:39", "partial"),
             ("R1 A/A lanes x 2", "14:24:39", "15:23:30", "partial"),
             ("R2 lanes, base/head x 2", "15:23:30", "18:18:05", "partial"),
             ("R4 micro rounds + session", "18:18:05", "23:03:53", "ok")]
    colors = {"ok": s.BLUE, "partial": s.WARNING, "failed": s.CRITICAL}
    text = {"ok": "complete", "partial": "one of its runs crashed", "failed": "no result"}

    def hours(t):
        h, m, sec = (int(x) for x in t.split(":"))
        return h + m / 60 + sec / 3600

    fig, ax = plt.subplots(figsize=(10.5, 3.3))
    for y, (name, start, end, state) in enumerate(steps[::-1]):
        a, b = hours(start), hours(end)
        ax.barh(y, max(b - a, 0.03), left=a, color=colors[state], height=0.55)
        minutes = (b - a) * 60
        length = f"{minutes:.0f} min" if minutes >= 1 else f"{minutes * 60:.0f} s"
        ax.annotate(f"{length}, {text[state]}", (max(b, a + 0.03), y), xytext=(5, 0),
                    textcoords="offset points", fontsize=8, color=s.INK2, va="center")
    ax.set_yticks(range(len(steps)))
    ax.set_yticklabels([n for n, *_ in steps[::-1]], fontsize=8.5)
    ax.set_xlim(12.5, 25.2)
    ax.set_xticks(range(13, 24))
    ax.set_xticklabels([f"{h}:00" for h in range(13, 24)])
    ax.grid(axis="y", visible=False)
    ax.set_xlabel("local time, 2026-11-27")
    ax.set_title("The runs in the order they ran")
    s.finish(fig, HERE / "timeline.png",
             "R9 (stall arm smoke check, 2 minutes) ran by hand before these. Crashes: R7 Kafka timeouts; R3 first "
             "base run (Kafka broker down); R1 run A and R2 first head run (NATS ack timeout).")


if __name__ == "__main__":
    aa_noise_chart()
    r2_throughput_chart()
    r2_alloc_chart()
    r3_transport_chart()
    r8_inbox_chart()
    timeline_chart()
    print("done")
