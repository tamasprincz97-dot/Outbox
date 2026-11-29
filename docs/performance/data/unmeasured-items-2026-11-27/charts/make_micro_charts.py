"""Charts of the micro rounds (R4), the dispatcher session, E16 (R6) and R5.

Run from this folder: python make_micro_charts.py   (needs matplotlib and pandas)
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

LABEL_STYLE = {
    "faster shown": (s.GOOD, "o", "faster shown (ahead in 9 of 10 rounds or more, median beyond 5%)"),
    "slower shown": (s.CRITICAL, "^", "slower shown (behind in 9 of 10 rounds or more, median beyond 5%)"),
    "no difference shown on this host": (s.GRAY, "s", "no difference shown on this host"),
}


def forest(rows, path, title, note, height_per_row=0.19):
    rows = rows.iloc[::-1].reset_index(drop=True)
    fig, ax = plt.subplots(figsize=(9.5, max(3.0, 1.2 + height_per_row * len(rows))))
    for y, r in rows.iterrows():
        color, marker, _ = LABEL_STYLE[r["label"]]
        ax.plot([r.ratio_min, r.ratio_max], [y, y], color=color, linewidth=1.6, solid_capstyle="round")
        ax.plot(r.ratio_median, y, marker=marker, color=color, markersize=5.5, markeredgecolor=s.SURFACE,
                markeredgewidth=0.8)
    ax.axvline(1.0, color=s.INK2, linewidth=1)
    ax.axvspan(0.95, 1.05, color=s.GRID, alpha=0.6, linewidth=0)
    ax.set_xscale("log")
    ticks = [0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 4, 8]
    lo, hi = rows.ratio_min.min(), rows.ratio_max.max()
    ticks = [t for t in ticks if lo * 0.8 <= t <= hi * 1.25]
    ax.set_xticks(ticks)
    ax.set_xticklabels([f"{t:g}x" for t in ticks])
    ax.minorticks_off()
    ax.set_yticks(range(len(rows)))
    ax.set_yticklabels([("* " if m else "") + n for n, m in zip(rows["name"], rows["modes"])], fontsize=7.5)
    ax.set_ylim(-0.7, len(rows) - 0.3)
    ax.grid(axis="y", visible=False)
    ax.set_xlabel("time of the candidate / time of its control, per round (log scale; left of 1x = candidate faster)")
    ax.set_title(title)
    handles = [Line2D([0], [0], color=c, marker=m, linewidth=1.6, markersize=5.5, label=text)
               for c, m, text in LABEL_STYLE.values()]
    handles.append(Line2D([0], [0], color=s.GRID, linewidth=7, label="the 5% band of host class shared"))
    fig.legend(handles=handles, loc="upper left", bbox_to_anchor=(0.01, 0.0), ncol=2, fontsize=8)
    s.finish(fig, path, note, note_inches_below=0.62)


def micro_charts():
    items = pd.read_csv(DATA / "micro-items.csv")
    items = items[items.arm != "ControlAgain"].copy()
    items["name"] = items.apply(
        lambda r: f"{r['item']} {r['arm']}" + ("" if r["case"] == "one case" else f" [{r['case']}]"), axis=1)
    items["modes"] = items.micro_launch_modes_control.astype(bool) | items.micro_launch_modes_arm.astype(bool)
    note = ("Marker: median of ten per-round ratios. Line: lowest to highest round. * = micro.py found launch modes "
            "(processes of one arm landed in different speed modes).\nWindows 11 workstation, Ryzen 9 9900X, "
            "2026-11-27, 10 rounds, one process per arm and round. Times are leads.")

    lib = items[items["item"].str.match(r"^[MN]\d")]
    applied = lib[lib.audit_status == "applied"]
    forest(applied, HERE / "r4-micro-applied.png",
           "Micro items already in the library (audit status: applied)", note)
    new = lib[lib.audit_status == "new"]
    forest(new, HERE / "r4-micro-new.png",
           "Micro items N02 to N25 (audit status: new; most are in the library since 2026-11-16)", note)
    other = lib[~lib.audit_status.isin(["applied", "new"])]
    forest(other, HERE / "r4-micro-followup-leftout.png",
           "Micro items with status follow-up, left out or informational", note)
    interop = items[items["item"].str.match(r"^I\d")]
    forest(interop, HERE / "r4-micro-interop.png",
           "Interop wire formats I01 to I06: the cost of the feature against the plain path", note,
           height_per_row=0.3)
    proto = items[items["item"].str.match(r"^P\d")]
    forest(proto, HERE / "r4-micro-protopromise.png",
           "ProtoPromise items P01 to P06 against Task and ValueTask", note)


def speed_modes_chart():
    rounds = pd.read_csv(DATA / "micro-rounds.csv")
    picks = [
        ("M12", "one case", "M12 (steady): CappedAndTracked against Control"),
        ("M10", "one case", "M10 (launch modes): FetchOnce against Control"),
        ("P01", "InFlight=1, Pending=False", "P01 InFlight=1, not pending (two modes; A/A arm moves as much)"),
    ]
    fig, axes = plt.subplots(1, 3, figsize=(11, 3.6))
    for ax, (item, case, title) in zip(axes, picks):
        part = rounds[(rounds["item"] == item) & (rounds["case"] == case)]
        arms = ["Control"] + [a for a in part.arm.unique() if a not in ("Control", "ControlAgain")][:1]
        if "ControlAgain" in part.arm.unique():
            arms.append("ControlAgain")
        colors = {arms[0]: s.ORANGE, arms[1]: s.BLUE}
        if len(arms) > 2:
            colors[arms[2]] = s.AQUA
        for arm in arms:
            a = part[part.arm == arm].sort_values("round")
            ax.plot(a["round"], a.median_ns, marker="o", markersize=5, linewidth=1.2, color=colors[arm],
                    markeredgecolor=s.SURFACE, markeredgewidth=0.8)
            ax.annotate(arm, (a["round"].iloc[-1], a.median_ns.iloc[-1]), xytext=(6, 0),
                        textcoords="offset points", fontsize=8, color=s.INK2, va="center")
        ax.set_title(title, fontsize=9)
        ax.set_xticks(range(1, 11))
        ax.set_ylim(0, part[part.arm.isin(arms)].median_ns.max() * 1.15)
        ax.set_xlim(0.5, 13.2)
        ax.set_xlabel("round (one process per point)")
    axes[0].set_ylabel("median ns per operation")
    fig.suptitle("Why some micro items cannot be judged here: the noise is between processes, not inside them",
                 x=0.01, ha="left", fontsize=12, fontweight="bold")
    fig.tight_layout()
    s.finish(fig, HERE / "r4-speed-modes.png",
             "Each point is the median of 12 iterations of 250 ms in its own process (CV inside a process: 0.2% to "
             "0.5%). Windows 11 workstation, 2026-11-27.")


def session_chart():
    d = pd.read_csv(DATA / "session-dispatch.csv")
    d = d[d["round"].notna() & d.median_ns_base.notna()]
    d = d[d["round"].astype(str).str.fullmatch(r"\d+(\.0)?")]
    d["round"] = d["round"].astype(float).astype(int)
    fig, axes = plt.subplots(1, 2, figsize=(10, 3.6))
    for ax, method in zip(axes, ["SynchronousPublish", "AsynchronousPublish"]):
        part = d[d.method == method].sort_values("round")
        for _, r in part.iterrows():
            ax.plot([r["round"], r["round"]], [r.median_ns_base / 1000, r.median_ns_head / 1000], color=s.AXIS,
                    linewidth=1.2, zorder=1)
        ax.scatter(part["round"], part.median_ns_base / 1000, color=s.ORANGE, s=34, zorder=2,
                   edgecolor=s.SURFACE, linewidth=0.8, label="base 6c89de5")
        ax.scatter(part["round"], part.median_ns_head / 1000, color=s.BLUE, s=34, zorder=2,
                   edgecolor=s.SURFACE, linewidth=0.8, label="head 8d50e90")
        ratio = (part.median_ns_head / part.median_ns_base).median()
        ax.set_title(f"{method}: head takes {ratio:.3f}x the base's time", fontsize=10)
        ax.set_ylim(0, part[["median_ns_base", "median_ns_head"]].max().max() / 1000 * 1.15)
        ax.set_xticks(range(1, 11))
        ax.set_xlabel("round")
    axes[0].set_ylabel("microseconds per batch of 100 messages")
    axes[0].legend(loc="lower left", fontsize=8)
    fig.suptitle("Dispatcher session: one in-memory batch through OutboxDispatcher, base against head",
                 x=0.01, ha="left", fontsize=12, fontweight="bold")
    fig.tight_layout()
    s.finish(fig, HERE / "r4-session-dispatch.png",
             "Outbox.Gates.DispatchBenchmarks, 10 paired rounds, payload 512 B, in-memory store and publisher. "
             "Windows 11 workstation, 2026-11-27. Times are leads.")


def e16_chart():
    raw = pd.read_csv(DATA / "e16-samples" / "samples.csv")
    size_c, arm_c, round_c, rate_c = "size_bytes", "arm", "round", "messages_per_second"
    sizes = sorted(raw[size_c].unique())
    fig, ax = plt.subplots(figsize=(8, 3.8))
    for i, size in enumerate(sizes):
        part = raw[raw[size_c] == size]
        a = part[part[arm_c].str.startswith("A")].set_index(round_c)[rate_c]
        b = part[part[arm_c].str.startswith("B")].set_index(round_c)[rate_c]
        ratio = (b / a).dropna()
        ax.scatter(np.full(len(ratio), i) + np.linspace(-0.16, 0.16, len(ratio)), ratio, color=s.BLUE, s=26,
                   alpha=0.75, edgecolor=s.SURFACE, linewidth=0.6)
        med = ratio.median()
        ax.plot([i - 0.28, i + 0.28], [med, med], color=s.INK, linewidth=2)
        ax.annotate(f"{med:.3f}x", (i + 0.3, med), fontsize=9, color=s.INK, va="center")
    ax.axhline(1.0, color=s.INK2, linewidth=1)
    ax.axhspan(0.95, 1.05, color=s.GRID, alpha=0.6, linewidth=0)
    ax.set_xticks(range(len(sizes)))
    ax.set_xticklabels([f"{int(x):,} B" for x in sizes])
    ax.set_xlim(-0.6, len(sizes) - 0.3)
    ax.set_ylabel("msg/s with bodyOwner / msg/s with the copy")
    ax.set_xlabel("payload size")
    ax.set_title("E16: RabbitMQ.Client bodyOwner publish against the copying publish, per round")
    s.finish(fig, HERE / "r6-e16-ratio.png",
             "Dots: 10 interleaved rounds of 4,000 messages, 16 in flight. Bar: median. Grey band: 5%. Above 1 = the "
             "zero-copy publish is faster. Client level, not the library. Windows 11 workstation, 2026-11-27.")


if __name__ == "__main__":
    micro_charts()
    speed_modes_chart()
    session_chart()
    e16_chart()
    print("done")
