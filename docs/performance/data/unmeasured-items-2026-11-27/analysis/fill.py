"""Fills notes-template.md with the generated tables and writes analysis-micro.md."""
from pathlib import Path
import pandas as pd

HERE = Path(__file__).parent
OUT = Path(__file__).resolve().parent.parent  # the data folder above this one
t = (HERE / "notes-template.md").read_text(encoding="utf-8")
for key, name in [("R4_ALLOC", "frag-r4-alloc.md"), ("R4_ATTN", "frag-r4-attention.md"), ("U", "frag-u.md"), ("R4_ALL", "frag-r4-all.md")]:
    t = t.replace("{{" + key + "}}", (HERE / name).read_text(encoding="utf-8").rstrip())

s = pd.read_csv(OUT / "session-dispatch.csv")
rounds = s[s["round"] != "summary"].copy()
rounds["round"] = rounds["round"].astype(int)
rounds = rounds.sort_values(["method", "round"])
t = t.replace("{{SESSION_ROUNDS}}", "\n".join(
    f"| {r.method} | {r.round} | {r.first_job} | {r.median_ns_base:,.0f} | {r.median_ns_head:,.0f} | {r.ratio_head_base:.3f} | "
    f"{r.bytes_per_op_base} | {r.bytes_per_op_head} | {float(r.cv_base):.2%} / {float(r.cv_head):.2%} |" for r in rounds.itertuples()))

e = pd.read_csv(OUT / "r6-e16.csv")
arms = e[e.arm != "ratio B-owner/A-copy"]
t = t.replace("{{R6_ARMS}}", "\n".join(
    f"| {int(r.size_bytes):,} | {r.arm} | {r.msgps_median:,.0f} ({r.msgps_min:,.0f} to {r.msgps_max:,.0f}) | {r.cpu_us_median:,.1f} ({r.cpu_us_min:,.1f} to {r.cpu_us_max:,.1f}) | "
    f"{r.bytes_median:,.1f} ({r.bytes_min:,.1f} to {r.bytes_max:,.1f}) | {r.msgps_spread:.3f} |" for r in arms.itertuples()))
rat = e[e.arm == "ratio B-owner/A-copy"]
t = t.replace("{{R6_RATIOS}}", "\n".join(
    f"| {int(r.size_bytes):,} | {r.metric} | {r.ratio_median:.3f} ({r.ratio_min:.3f} to {r.ratio_max:.3f}) | {int(r.rounds_B_ahead)} | {int(r.ties)} | "
    f"{r.sign_p_two_sided:.4f} | {r.ranges_overlap} | {r.label} | {r.B_first_ratio_median:.3f} / {r.A_first_ratio_median:.3f} |" for r in rat.itertuples()))
assert "{{" not in t, [line for line in t.splitlines() if "{{" in line]
(HERE / "analysis-micro.md").write_text(t, encoding="utf-8")
print(len(t.splitlines()), "lines")
