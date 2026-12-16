"""Adds the speed-modes flag to micro-items.csv, writes micro-u-items.csv and r9-stall.csv, and markdown fragments for analysis-micro.md."""
import json
from pathlib import Path
import pandas as pd

HERE = Path(__file__).parent
OUT = Path(__file__).resolve().parent.parent  # the data folder above this one
it = pd.read_pickle(HERE / "items.pkl")


def modes(cv_max, spread, cv_med):
    # steady within each process (CV < 2%) but round medians apart by > 5% and by more than 5x the typical within-round CV
    return cv_max < 0.02 and spread > 1.05 and (spread - 1) > 5 * cv_med


it["speed_modes_control"] = [modes(a, b, c) for a, b, c in zip(it.control_cv_max, it.control_round_spread, it.control_cv_median)]
it["speed_modes_arm"] = [modes(a, b, c) for a, b, c in zip(it.arm_cv_max, it.arm_round_spread, it.arm_cv_median)]
it.to_csv(OUT / "micro-items.csv", index=False, float_format="%.4f")


def ns(x):
    return f"{x:,.1f}" if x < 1000 else f"{x:,.0f}"


def headline(g):
    parts = []
    for r in g.itertuples():
        b = f"{r.control_bytes:,.0f} B" if r.alloc_delta_bytes == 0 else f"{r.control_bytes:,.0f} -> {r.arm_bytes:,.0f} B"
        case = "" if r.case == "one case" else f" [{r.case}]"
        parts.append(f"{r.arm}{case}: x{r.ratio_median:.3f} ({r.ratio_min:.3f}-{r.ratio_max:.3f}), ahead {r.rounds_ahead}/10, {b}, {r.label}; micro.py {r.report_verdict} / {r.report_recommendation}")
    return " | ".join(parts)


cand = it[it.arm != "ControlAgain"]
groups = {
    "U2": cand[cand.audit_item_status.eq("applied") & cand.item.str.match(r"M(0\d|1\d|2[01])$|N01$|N24$")],
    "U3": cand[cand.item.isin(["N23", "N24"])],
    "U10": cand[cand.item.str.match(r"N(0[2-9]|1\d|2[0-3]|25|26)$")],
    "U11": cand[cand.item.str.match(r"I0[1-6]$")],
    "P (ProtoPromise, no U-item)": cand[cand.item.str.match(r"P0[1-6]$")],
    "none (follow-up or left out M items)": cand[cand.item.str.match(r"M\d+$") & ~cand.audit_item_status.eq("applied")],
}
rows = []
for u, g in groups.items():
    for item, gi in g.groupby("item"):
        rows.append(dict(u_item=u, item=item, audit=gi.audit_item_status.iloc[0], micro_item_verdict=gi.item_verdict.iloc[0],
                         arms=len(gi), arms_faster_shown=int((gi.label == "faster shown").sum()),
                         arms_slower_shown=int((gi.label == "slower shown").sum()),
                         arms_alloc_changed=int((gi.alloc_delta_bytes != 0).sum()), headline=headline(gi)))
n24 = cand[cand.item == "N24"]
for case, g in n24.groupby("case"):
    rows.append(dict(u_item="U4", item="N24", audit="applied", micro_item_verdict=g.item_verdict.iloc[0], arms=len(g),
                     arms_faster_shown=int((g.label == "faster shown").sum()), arms_slower_shown=int((g.label == "slower shown").sum()),
                     arms_alloc_changed=int((g.alloc_delta_bytes != 0).sum()), headline=headline(g)))
u = pd.DataFrame(rows)
u.to_csv(OUT / "micro-u-items.csv", index=False)


def flat(d, prefix=""):
    out = {}
    for k, v in d.items():
        if isinstance(v, dict):
            out.update(flat(v, f"{prefix}{k}."))
        elif isinstance(v, list):
            for i, x in enumerate(v):
                out[f"{prefix}{k}[{i}]"] = x
        else:
            out[f"{prefix}{k}"] = v
    return out


r9 = []
for name in ("capacity", "every", "first"):
    d = json.loads(Path(rf"C:\Users\tamas\results\r9\{name}.json").read_text(encoding="utf-8"))
    r9 += [dict(run=name, field=k, value=v) for k, v in flat(d).items()]
pd.DataFrame(r9).to_csv(OUT / "r9-stall.csv", index=False)


def md_row(r):
    m = "".join(["C" if r.micro_launch_modes_control else "", "A" if r.micro_launch_modes_arm else ""]) or "-"
    s = "".join(["C" if r.speed_modes_control else "", "A" if r.speed_modes_arm else ""]) or "-"
    b = f"{r.control_bytes:,.0f}" if r.alloc_delta_bytes == 0 else f"{r.control_bytes:,.0f} -> {r.arm_bytes:,.0f} ({r.alloc_delta_bytes:+,.0f})"
    verdict = r.report_verdict if isinstance(r.report_verdict, str) else "(A/A)"
    rec = r.report_recommendation if isinstance(r.report_recommendation, str) else ""
    return (f"| {r.item} | {r.case} | {r.arm} | {r.audit_status} | {ns(r.control_median_ns)} | {ns(r.arm_median_ns)} | {r.ratio_median:.3f} | "
            f"{r.ratio_min:.3f}-{r.ratio_max:.3f} | {r.rounds_ahead} | {r.sign_p_two_sided:.4f} | {r.label} | {verdict} | {rec} | {b} | "
            f"{r.control_cv_max:.1%} / {r.arm_cv_max:.1%} | {r.control_round_spread:.3f} / {r.arm_round_spread:.3f} | {m} | {s} |")


head = ("| Item | Case | Arm | Audit | Control ns | Arm ns | Ratio (median) | Ratio range | Ahead /10 | Sign p (2-sided) | Label (9/10 and 5%) | micro.py | micro.py advice | B/op control -> arm | CV max C / A | Round spread C / A | micro.py modes | Spread flag |\n"
        "|---|---|---|---|---:|---:|---:|---|---:|---:|---|---|---|---|---|---|---|---|")
(HERE / "frag-r4-all.md").write_text(head + "\n" + "\n".join(md_row(r) for r in it.itertuples()) + "\n", encoding="utf-8")
attn = it[(it.report_verdict == "slower") | it.report_recommendation.fillna("").str.contains("launch modes|owner decides|measure again|oversubscribed")]
(HERE / "frag-r4-attention.md").write_text(head + "\n" + "\n".join(md_row(r) for r in attn.itertuples()) + "\n", encoding="utf-8")
alloc = it[it.alloc_delta_bytes != 0]
(HERE / "frag-r4-alloc.md").write_text(
    "| Item | Case | Arm | Control B/op | Arm B/op | Delta B/op | Varies across rounds (C / A, B) |\n|---|---|---|---:|---:|---:|---|\n" +
    "\n".join(f"| {r.item} | {r.case} | {r.arm} | {r.control_bytes:,.0f} | {r.arm_bytes:,.0f} | {r.alloc_delta_bytes:+,.0f} | {r.control_bytes_vary:,.0f} / {r.arm_bytes_vary:,.0f} |" for r in alloc.itertuples()) + "\n", encoding="utf-8")
(HERE / "frag-u.md").write_text("| U | Item | Audit | micro.py item verdict | Arms | Faster shown | Slower shown | Alloc changed | Headline |\n|---|---|---|---|---:|---:|---:|---:|---|\n" +
    "\n".join(f"| {r.u_item} | {r.item} | {r.audit} | {r.micro_item_verdict} | {r.arms} | {r.arms_faster_shown} | {r.arms_slower_shown} | {r.arms_alloc_changed} | {r.headline} |" for r in u.itertuples()) + "\n", encoding="utf-8")
print("rows: items", len(it), "u", len(u), "attention", len(attn), "alloc", len(alloc), "r9", len(r9))
