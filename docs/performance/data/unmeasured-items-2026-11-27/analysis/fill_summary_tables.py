"""Fills the generated tables of ../../../unmeasured-items-results-2026-11-27.md from the CSV files.

Run from docs/performance: python data/unmeasured-items-2026-11-27/analysis/fill_summary_tables.py
It replaces the {{...}} markers, so it works once on a file that still has them.
"""
from pathlib import Path

import pandas as pd

DATA = Path(__file__).parent.parent
DOC = DATA.parent.parent / "unmeasured-items-results-2026-11-27.md"


def n(v, digits=0):
    return f"{v:,.{digits}f}"


def micro_table():
    m = pd.read_csv(DATA / "micro-items.csv")
    m = m[(m.arm != "ControlAgain") & m["item"].str.match(r"^[MN]\d")]
    lines = ["| Item | Arm | Case | Audit | Control ns | Arm ns | Ratio (lowest to highest round) | Ahead | Control B | Arm B | Label | Launch modes |",
             "|---|---|---|---|---:|---:|---|---:|---:|---:|---|---|"]
    for _, r in m.iterrows():
        d = 1 if r.control_median_ns < 1000 else 0
        modes = "yes" if (r.micro_launch_modes_control or r.micro_launch_modes_arm) else ""
        case = "" if r.case == "one case" else r.case
        label = r.label.replace(" on this host", "")
        lines.append(f"| {r['item']} | {r.arm} | {case} | {r.audit_status} | {n(r.control_median_ns, d)} | "
                     f"{n(r.arm_median_ns, d)} | {r.ratio_median:.3f}x ({r.ratio_min:.3f} to {r.ratio_max:.3f}) | "
                     f"{int(r.rounds_ahead)}/10 | {n(r.control_bytes)} | {n(r.arm_bytes)} | {label} | {modes} |")
    new = m[m.audit_status == "new"]
    print("new arms", len(new), "faster 10/10:", ((new.label == "faster shown") & (new.rounds_ahead == 10)).sum(),
          "faster shown:", (new.label == "faster shown").sum())
    ap = m[m.audit_status == "applied"]
    print("applied items faster:", sorted(ap[ap.label == "faster shown"]["item"].unique()),
          "no diff only:", sorted(set(ap["item"]) - set(ap[ap.label == "faster shown"]["item"])))
    return "\n".join(lines)


def r2_alloc_table():
    r = pd.read_csv(DATA / "r2-head-vs-base.csv")
    r = r[r.alloc_label.str.startswith("shown")].sort_values("alloc_delta_pct")
    lines = ["| Lane | Row | Payload x batch | Base B/op (range) | Head B/op (range) | Change | Lowest sample moved | Ranges |",
             "|---|---|---|---|---|---:|---:|---|"]
    for _, x in r.iterrows():
        lines.append(f"| {x.lane} | `{x['row']}` | {n(x.payload_bytes)} B x {int(x.batch_size)} | "
                     f"{n(x.base_alloc_median)} ({n(x.base_alloc_min)} to {n(x.base_alloc_max)}) | "
                     f"{n(x.head_alloc_median)} ({n(x.head_alloc_min)} to {n(x.head_alloc_max)}) | "
                     f"{x.alloc_delta_bytes:+,.0f} B ({x.alloc_delta_pct:+.1f}%) | {x.alloc_min_delta_bytes:+,.0f} B | "
                     f"{'overlap' if x.alloc_ranges_overlap else 'apart'} |")
    return "\n".join(lines)


def session_rows():
    s = pd.read_csv(DATA / "session-dispatch.csv")
    s["round"] = pd.to_numeric(s["round"], errors="coerce")
    per_round = s[s["round"].notna()].copy()
    for c in ["median_ns_base", "median_ns_head", "bytes_per_op_base", "bytes_per_op_head"]:
        per_round[c] = pd.to_numeric(per_round[c], errors="coerce")
    out = {}
    for method in ["SynchronousPublish", "AsynchronousPublish"]:
        p = per_round[per_round.method == method]
        ratio = p.median_ns_head / p.median_ns_base
        out[method] = (f"{n(p.median_ns_base.median())} ({n(p.median_ns_base.min())} to {n(p.median_ns_base.max())}) | "
                       f"{n(p.median_ns_head.median())} ({n(p.median_ns_head.min())} to {n(p.median_ns_head.max())}) | "
                       f"{ratio.median():.3f}x ({ratio.min():.3f} to {ratio.max():.3f}) | "
                       f"{int((ratio < 1).sum())} of {len(p)} | {n(p.bytes_per_op_base.median())} | "
                       f"{n(p.bytes_per_op_head.min())} to {n(p.bytes_per_op_head.max())}")
    return out


def r8_table():
    r = pd.read_csv(DATA / "r8-inbox.csv")
    r = r[r.run == "r8-inbox"]
    lines = ["| Delivery | Row | msg/s median (range) | ms per delivery | B per delivery (range) |", "|---|---|---|---:|---|"]
    for _, x in r.sort_values(["lane", "alloc_median"], ascending=[False, True]).iterrows():
        lines.append(f"| {'first' if x.lane == 'inbox-first' else 'duplicate'} | `{x['row']}` | "
                     f"{n(x.msgs_median)} ({n(x.msgs_min)} to {n(x.msgs_max)}) | {x.ms_per_op_median:.3f} | "
                     f"{n(x.alloc_median)} ({n(x.alloc_min)} to {n(x.alloc_max)}) |")
    return "\n".join(lines)


text = DOC.read_text(encoding="utf-8")
sess = session_rows()
for marker, value in [("{{MICRO_TABLE}}", micro_table()), ("{{R2_ALLOC_TABLE}}", r2_alloc_table()),
                      ("{{S_SYNC}}", sess["SynchronousPublish"]), ("{{S_ASYNC}}", sess["AsynchronousPublish"]),
                      ("{{R8_TABLE}}", r8_table())]:
    assert marker in text, marker
    text = text.replace(marker, value)
DOC.write_text(text, encoding="utf-8", newline="\n")
print(sess)
