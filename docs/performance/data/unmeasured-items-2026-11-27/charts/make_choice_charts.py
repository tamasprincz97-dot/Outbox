"""Charts for the guide's "Choosing how to publish to MassTransit consumers": the MassTransit bus publisher against the
direct RabbitMQ publisher in the publishers lane.

Run from this folder: python make_choice_charts.py [--png DIR]   (needs matplotlib and pandas)
Reads lanes-samples.csv one folder up and writes SVG files beside this script; --png also writes PNG copies to DIR.

Rows: MassTransit-confirmed-envelope-p4 (MassTransitOutboxPublisher on a MassTransit bus, read by a MassTransit consumer
in the same process) and RabbitMQ.Client-confirmed-raw-p4 (RabbitMqOutboxPublisher sending the stored bytes, read by a
plain RabbitMQ.Client consumer that builds no message). Both publish with at most 4 unconfirmed messages. The lane has no
row for the direct publisher with the MassTransit envelope and a MassTransit consumer.
Runs: R2 (r2-base, r2-base2, r2-head, r2-head2), 3 samples of 20 operations each, 12 samples per cell.
"""
import argparse
from pathlib import Path

import matplotlib
import matplotlib.pyplot as plt
import numpy as np
import pandas as pd
from matplotlib.lines import Line2D

import style as s

HERE = Path(__file__).parent
DATA = HERE.parent
HOST = "Windows 11 workstation, Ryzen 9 9900X, Docker Desktop, 2026-11-27"
RUNS = ["r2-base", "r2-base2", "r2-head", "r2-head2"]
BUS = "MassTransit-confirmed-envelope-p4"
RAW = "RabbitMQ.Client-confirmed-raw-p4"
LABELS = {BUS: "MassTransit bus publisher (MassTransit consumer)",
          RAW: "Direct RabbitMQ publisher, raw bytes (plain consumer)"}
COLORS = {BUS: s.ORANGE, RAW: s.BLUE}
PAYLOADS = [512, 8192, 51200]
PAYLOAD_NAMES = {512: "512 B", 8192: "8 KiB", 51200: "50 KiB\n(51,200 B)"}

matplotlib.rcParams["svg.hashsalt"] = "make_choice_charts"


def samples():
    s_ = pd.read_csv(DATA / "lanes-samples.csv")
    s_ = s_[(s_.lane == "publishers") & s_.run.isin(RUNS) & s_["row"].isin([BUS, RAW])].copy()
    s_["alloc_per_msg"] = s_.alloc_bytes_per_op / s_.batch_size
    return s_


def save(fig, name, note, png_dir, note_inches_below):
    y = -note_inches_below / fig.get_figheight()
    fig.text(0.01, y, note, fontsize=8, color=s.INK2, ha="left", va="top")
    fig.savefig(HERE / f"{name}.svg", bbox_inches="tight", metadata={"Date": None})
    if png_dir:
        fig.savefig(Path(png_dir) / f"{name}.png", dpi=150, bbox_inches="tight")
    plt.close(fig)


def allocation_chart(d, png_dir):
    d = d[d.batch_size == 1]
    fig, ax = plt.subplots(figsize=(8.4, 4.4))
    offsets = {BUS: -0.14, RAW: 0.14}
    for row in [BUS, RAW]:
        for x, payload in enumerate(PAYLOADS):
            v = d[(d["row"] == row) & (d.payload_bytes == payload)].alloc_per_msg
            assert len(v) == 12, (row, payload, len(v))
            xx = x + offsets[row]
            ax.plot([xx, xx], [v.min(), v.max()], color=COLORS[row], linewidth=2, solid_capstyle="round", zorder=2)
            ax.scatter([xx], [v.median()], s=36, color=COLORS[row], edgecolor=s.SURFACE, linewidth=2, zorder=3)
            ax.annotate(f"{v.median():,.0f} B", (xx, v.median()), xytext=(9 if row == RAW else -9, 0),
                        textcoords="offset points", ha="left" if row == RAW else "right", va="center", fontsize=9,
                        color=s.INK)
        ratio = [d[(d["row"] == BUS) & (d.payload_bytes == p)].alloc_per_msg.median()
                 / d[(d["row"] == RAW) & (d.payload_bytes == p)].alloc_per_msg.median() for p in PAYLOADS]
    for x, r in enumerate(ratio):
        ax.annotate(f"bus / direct: {r:,.0f}x", (x, 2_000_000), ha="center", va="center", fontsize=9, color=s.INK2)
    ax.set_yscale("log")
    ax.set_ylim(400, 4_000_000)
    ax.set_yticks([1e3, 1e4, 1e5, 1e6])
    ax.set_yticklabels(["1 KB", "10 KB", "100 KB", "1 MB"])
    ax.minorticks_off()
    ax.set_xticks(range(len(PAYLOADS)))
    ax.set_xticklabels([PAYLOAD_NAMES[p] for p in PAYLOADS])
    ax.set_xlim(-0.6, len(PAYLOADS) - 0.4)
    ax.grid(axis="x", visible=False)
    ax.set_xlabel("Payload size, one message per batch")
    ax.set_ylabel("Bytes allocated per message (log scale)")
    ax.set_title("Allocation per message: MassTransit bus publisher against the direct publisher")
    handles = [Line2D([0], [0], color=COLORS[r], marker="o", markersize=7, linewidth=2, label=LABELS[r]) for r in [BUS, RAW]]
    fig.tight_layout()
    fig.legend(handles=handles, loc="upper left", bbox_to_anchor=(0.01, 0.0), ncol=2, fontsize=8.5)
    save(fig, "choice-allocation", "Dot: median of 12 samples (4 runs x 3, 20 operations each); line: lowest to highest sample. "
         "Process-wide allocation, so each row includes its consumer;\nthe MassTransit consumer builds the message in the "
         "same process, so the bus row is an upper bound for the publisher alone. Publishers lane, R2 runs. " + HOST + ".",
         png_dir, note_inches_below=0.38)


def throughput_chart(d, png_dir):
    d = d[d.payload_bytes == 512]
    fig, axes = plt.subplots(1, 2, figsize=(8.4, 3.8))
    for ax, batch in zip(axes, [1, 100]):
        part = d[d.batch_size == batch]
        for x, row in enumerate([BUS, RAW]):
            v = part[part["row"] == row]
            assert len(v) == 12, (row, batch, len(v))
            med = v.msgs_per_s.median()
            ax.bar([x], [med], width=0.55, color=COLORS[row], alpha=0.28, linewidth=0, zorder=1)
            per_run = v.groupby("run").msgs_per_s.median().reindex(RUNS)
            xs = x + np.linspace(-0.16, 0.16, len(RUNS))
            ax.scatter(xs, per_run.values, s=40, color=COLORS[row], edgecolor=s.SURFACE, linewidth=1.5, zorder=3)
            ax.annotate(f"median {med:,.0f}", (x, max(med, per_run.max())), xytext=(0, 7), textcoords="offset points", ha="center", va="bottom",
                        fontsize=9, color=s.INK)
        bus = part[part["row"] == BUS].groupby("run").msgs_per_s.median().reindex(RUNS)
        raw = part[part["row"] == RAW].groupby("run").msgs_per_s.median().reindex(RUNS)
        ratios = bus / raw
        ax.set_title(f"512 B, batch {batch}: {ratios.min():.2f}x to {ratios.max():.2f}x per run", fontsize=10)
        ax.set_xticks([0, 1])
        ax.set_xticklabels(["MassTransit bus\npublisher", "Direct RabbitMQ,\nraw bytes"])
        ax.set_xlim(-0.6, 1.6)
        ax.set_ylim(0, max(part.msgs_per_s.max(), 1) * 1.18)
        ax.yaxis.set_major_formatter(matplotlib.ticker.FuncFormatter(lambda v, _: f"{v:,.0f}"))
        ax.grid(axis="x", visible=False)
        ax.set_ylabel("Messages per second")
    fig.suptitle("Throughput at 512 B, a lead only: this host's throughput is not a result", x=0.01, ha="left",
                 fontsize=12, fontweight="bold")
    fig.tight_layout()
    handles = [Line2D([0], [0], color=s.INK2, marker="o", linewidth=0, markersize=6, label="one run (median of its 3 samples)"),
               plt.Rectangle((0, 0), 1, 1, color=s.GRAY, alpha=0.5, linewidth=0, label="bar: median of all 12 samples")]
    fig.legend(handles=handles, loc="upper left", bbox_to_anchor=(0.01, 0.0), ncol=2, fontsize=8.5)
    save(fig, "choice-throughput", "Confirmed publish and consumer arrival, at most 4 unconfirmed. Runs left to right: "
         "r2-base, r2-base2, r2-head, r2-head2. In this lane one cell in ten moved\nby more than 37% between two runs of "
         "the same build (R1), so read this as a direction, not a size. " + HOST + ".",
         png_dir, note_inches_below=0.38)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--png", help="also write PNG copies to this folder")
    args = parser.parse_args()
    d = samples()
    allocation_chart(d, args.png)
    throughput_chart(d, args.png)
    # The numbers the guide quotes, so a reader can check them against the charts.
    for (row, payload, batch), v in d.groupby(["row", "payload_bytes", "batch_size"]):
        print(f"{row:36} {payload:6} x {batch:3}: {v.alloc_per_msg.median():10,.0f} B/msg "
              f"({v.alloc_per_msg.min():,.0f} to {v.alloc_per_msg.max():,.0f}), {v.msgs_per_s.median():8,.0f} msg/s, n={len(v)}")


if __name__ == "__main__":
    main()
