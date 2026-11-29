"""Markdown tables for analysis-lanes.md. Reads the CSVs lanes.py wrote; fills {{name}} markers in narrative.md."""
import json, os, re
import numpy as np, pandas as pd
from datetime import datetime, timedelta

SCR = os.path.dirname(os.path.abspath(__file__))
OUT = str(__import__("pathlib").Path(__file__).resolve().parent.parent)  # the data folder above this one
C = pd.read_csv(os.path.join(OUT, "lanes-cells.csv"))
AAall = pd.read_csv(os.path.join(OUT, "r1-aa.csv")); AA = AAall[AAall.summary.isna()]; AAS = AAall[AAall.summary.notna()]
R2 = pd.read_csv(os.path.join(OUT, "r2-head-vs-base.csv"))
R3 = pd.read_csv(os.path.join(OUT, "r3-publishers.csv"))
R8 = pd.read_csv(os.path.join(OUT, "r8-inbox.csv"))
FAM = pd.read_csv(os.path.join(SCR, "r2-families.csv"))
D = pd.read_csv(os.path.join(SCR, "drift-cells.csv"))
CAPS = pd.read_csv(os.path.join(SCR, "warmup-caps.csv"))
ENV = pd.read_csv(os.path.join(SCR, "timeline-raw.csv"))
TIMED = pd.read_csv(os.path.join(SCR, "timed-per-row.csv"))
SUM = json.load(open(os.path.join(SCR, "summary.json")))


def fmt(v):
    if isinstance(v, (bool, np.bool_)): return "yes" if v else "no"
    if isinstance(v, float):
        if np.isnan(v): return ""
        a = abs(v)
        if v.is_integer() and a >= 10: return f"{v:,.0f}"
        return f"{v:,.0f}" if a >= 1000 else f"{v:.1f}" if a >= 100 else f"{v:.3f}" if a < 10 else f"{v:.2f}"
    return str(v)


def md(df, cols=None, rename=None):
    df = df[cols] if cols else df
    head = [rename.get(c, c) if rename else c for c in df.columns]
    lines = ["| " + " | ".join(head) + " |", "|" + "|".join("---" for _ in head) + "|"]
    for _, r in df.iterrows():
        lines.append("| " + " | ".join(fmt(r[c]) for c in df.columns) + " |")
    return "\n".join(lines)


def pct(x): return x * 100
T = {}
# ---------- R1 ----------
s = AAS.copy()
for c in ["msgs_absdev_median", "msgs_absdev_p90", "msgs_absdev_max", "alloc_absdev_median", "alloc_absdev_p90", "alloc_absdev_max", "alloc_min_absdev_p90"]:
    s[c] = s[c] * 100
T["r1_lane"] = md(s, ["lane", "cells", "msgs_absdev_median", "msgs_absdev_p90", "msgs_absdev_max", "msgs_nonoverlap_cells", "alloc_absdev_median", "alloc_absdev_p90", "alloc_absdev_max", "alloc_min_absdev_p90", "alloc_nonoverlap_cells"],
                  dict(msgs_absdev_median="msg/s abs dev median %", msgs_absdev_p90="msg/s p90 %", msgs_absdev_max="msg/s max %", msgs_nonoverlap_cells="msg/s ranges apart",
                       alloc_absdev_median="B/op abs dev median %", alloc_absdev_p90="B/op p90 %", alloc_absdev_max="B/op max %", alloc_min_absdev_p90="lowest-sample B/op p90 %", alloc_nonoverlap_cells="B/op ranges apart"))
cols = ["lane", "row", "payload_bytes", "batch_size", "a_msgs_median", "b_msgs_median", "msgs_ratio_b_over_a", "msgs_ranges_overlap"]
T["r1_worst_msgs"] = md(AA.sort_values("msgs_abs_dev", ascending=False).head(15), cols)
acols = ["lane", "row", "payload_bytes", "batch_size", "a_alloc_median", "b_alloc_median", "alloc_delta_bytes", "alloc_ratio_b_over_a", "alloc_min_ratio_b_over_a", "alloc_ranges_overlap"]
T["r1_worst_alloc"] = md(AA.sort_values("alloc_abs_dev", ascending=False).head(15), acols)
T["r1_full"] = md(AA.sort_values(["lane", "row", "payload_bytes", "batch_size"]),
                  ["lane", "row", "payload_bytes", "batch_size", "a_msgs_median", "b_msgs_median", "msgs_ratio_b_over_a", "msgs_ranges_overlap", "a_alloc_median", "b_alloc_median", "alloc_delta_bytes", "alloc_ranges_overlap"])
# symmetric fold version for reference
AA2 = AA.assign(fold=np.maximum(AA.msgs_ratio_b_over_a, 1 / AA.msgs_ratio_b_over_a))
T["r1_fold"] = md(AA2.groupby("lane").fold.describe(percentiles=[.5, .9])[["count", "50%", "90%", "max"]].reset_index().rename(columns={"50%": "median fold", "90%": "p90 fold", "max": "max fold"}))

# ---------- drift ----------
dl = D.groupby(["pair", "lane"]).agg(cells=("msgs_abs_dev", "size"), msgs_med=("msgs_abs_dev", "median"), msgs_p90=("msgs_abs_dev", lambda x: x.quantile(.9)),
                                     msgs_max=("msgs_abs_dev", "max"), alloc_med=("alloc_abs_dev", "median"), alloc_p90=("alloc_abs_dev", lambda x: x.quantile(.9)),
                                     alloc_max=("alloc_abs_dev", "max")).reset_index()
for c in ["msgs_med", "msgs_p90", "msgs_max", "alloc_med", "alloc_p90", "alloc_max"]: dl[c] *= 100
T["drift"] = md(dl, None, dict(msgs_med="msg/s abs dev median %", msgs_p90="msg/s p90 %", msgs_max="msg/s max %", alloc_med="B/op median %", alloc_p90="B/op p90 %", alloc_max="B/op max %"))

# ---------- R2 ----------
g = []
for lane, x in R2.groupby("lane"):
    g.append(dict(lane=lane, cells=len(x), pairings=int(x[["msgs_ratio_head_over_base", "msgs_ratio_head2_over_base2", "msgs_ratio_head_over_base2", "msgs_ratio_head2_over_base"]].notna().sum(axis=1).max()),
                  noise=x.noise_source.iloc[0], aa_p90_pct=x.aa_msgs_p90.iloc[0] * 100,
                  ratio_median=x.msgs_ratio_pooled.median(), ratio_p10=x.msgs_ratio_pooled.quantile(.1), ratio_p90=x.msgs_ratio_pooled.quantile(.9),
                  all_pairs_higher=int((x.msgs_direction == "head higher").sum()), all_pairs_lower=int((x.msgs_direction == "head lower").sum()),
                  shown_higher=int((x.msgs_label == "shown: head higher").sum()), shown_lower=int((x.msgs_label == "shown: head lower").sum()),
                  aa_alloc_p90_pct=x.aa_alloc_p90.iloc[0] * 100, alloc_delta_median_pct=x.alloc_delta_pct.median(),
                  alloc_all_lower=int((x.alloc_direction == "head lower").sum()), alloc_all_higher=int((x.alloc_direction == "head higher").sum()),
                  alloc_shown_lower=int((x.alloc_label == "shown: head lower").sum()), alloc_shown_higher=int((x.alloc_label == "shown: head higher").sum())))
T["r2_lane"] = md(pd.DataFrame(g))
mc = ["lane", "row", "payload_bytes", "batch_size", "base_msgs_median", "base_msgs_min", "base_msgs_max", "head_msgs_median", "head_msgs_min", "head_msgs_max", "msgs_ratio_pooled",
      "msgs_ratio_head_over_base", "msgs_ratio_head2_over_base2", "msgs_ratio_head_over_base2", "msgs_ratio_head2_over_base", "msgs_ranges_overlap", "msgs_mwu_p_pooled", "msgs_label"]
ren = dict(msgs_ratio_head_over_base="h/b", msgs_ratio_head2_over_base2="h2/b2", msgs_ratio_head_over_base2="h/b2", msgs_ratio_head2_over_base="h2/b", msgs_ratio_pooled="pooled ratio",
           msgs_ranges_overlap="overlap", msgs_mwu_p_pooled="MWU p")
T["r2_top_up"] = md(R2.sort_values("msgs_ratio_pooled", ascending=False).head(15), mc, ren)
T["r2_top_down"] = md(R2.sort_values("msgs_ratio_pooled").head(15), mc, ren)
T["r2_shown_msgs"] = md(R2[R2.msgs_label.str.startswith("shown")], mc, ren)
ac = ["lane", "row", "payload_bytes", "batch_size", "base_alloc_median", "base_alloc_min", "base_alloc_max", "head_alloc_median", "head_alloc_min", "head_alloc_max", "alloc_delta_bytes", "alloc_delta_pct",
      "alloc_min_delta_bytes", "alloc_ratio_head_over_base", "alloc_ratio_head2_over_base2", "alloc_ratio_head_over_base2", "alloc_ratio_head2_over_base", "alloc_ranges_overlap", "alloc_label"]
aren = dict(alloc_ratio_head_over_base="h/b", alloc_ratio_head2_over_base2="h2/b2", alloc_ratio_head_over_base2="h/b2", alloc_ratio_head2_over_base="h2/b", alloc_delta_pct="delta %",
            alloc_delta_bytes="delta B", alloc_min_delta_bytes="lowest-sample delta B", alloc_ranges_overlap="overlap")
T["r2_alloc_down"] = md(R2.sort_values("alloc_delta_pct").head(15), ac, aren)
T["r2_alloc_up"] = md(R2.sort_values("alloc_delta_pct", ascending=False).head(15), ac, aren)
T["r2_shown_alloc"] = md(R2[R2.alloc_label.str.startswith("shown")], ac, aren)
T["r2_alloc_bytes_down"] = md(R2.sort_values("alloc_delta_bytes").head(10), ac, aren)
T["r2_alloc_bytes_up"] = md(R2.sort_values("alloc_delta_bytes", ascending=False).head(10), ac, aren)
T["r2_fam"] = md(FAM[(FAM.msgs_family_label.str.startswith("shown")) | (FAM.alloc_family_label.str.startswith("shown"))])
T["r2_fam_all"] = md(FAM)
pr = R2[R2.row.str.startswith("Princz")]
T["r2_princz_alloc"] = md(pr.sort_values(["lane", "row", "payload_bytes", "batch_size"]), ["lane", "row", "payload_bytes", "batch_size", "base_alloc_median", "head_alloc_median", "alloc_delta_bytes", "alloc_delta_pct", "alloc_min_delta_bytes", "alloc_ranges_overlap", "alloc_label", "msgs_ratio_pooled", "msgs_label"], aren | ren)

# ---------- distribution flags ----------
f = C.groupby(["run", "lane"]).agg(cells=("n", "size"), speed_modes=("flag_speed_modes", "sum"), p50_bimodal=("flag_p50_bimodal", "sum"), outlier_10x=("flag_outlier_10x", "sum"),
                                   alloc_range_pct_median=("alloc_range_pct", "median"), alloc_range_pct_max=("alloc_range_pct", "max")).reset_index()
T["flags"] = md(f)
fl = C[(C.flag_p50_bimodal == True) | (C.flag_outlier_10x == True)]
T["flags_lat"] = md(fl.sort_values(["lane", "row", "payload_bytes", "batch_size", "run"]), ["run", "lane", "row", "payload_bytes", "batch_size", "p50_ms_median", "p50_spread_ratio", "max_over_p50", "msgs_spread_ratio"])
sm = C[C.flag_speed_modes == True]
T["flags_speed"] = md(sm.sort_values(["lane", "row", "payload_bytes", "batch_size", "run"]), ["run", "lane", "row", "payload_bytes", "batch_size", "msgs_min", "msgs_median", "msgs_max", "msgs_spread_ratio"])
j = C.sort_values("alloc_range_pct", ascending=False).head(20)
T["alloc_jitter"] = md(j, ["run", "lane", "row", "payload_bytes", "batch_size", "alloc_min", "alloc_median", "alloc_max", "alloc_range_bytes", "alloc_range_pct", "alloc_sample0_minus_rest_bytes"])
s0 = C.dropna(subset=["alloc_sample0_minus_rest_bytes"])
s0 = s0.assign(s0pct=100 * s0.alloc_sample0_minus_rest_bytes / s0.alloc_median)
T["alloc_s0"] = md(s0.groupby("lane").agg(cells=("s0pct", "size"), sample0_higher=("s0pct", lambda x: int((x > 0.5).sum())), sample0_lower=("s0pct", lambda x: int((x < -0.5).sum())),
                                          median_pct=("s0pct", "median"), p90_pct=("s0pct", lambda x: x.quantile(.9)), max_pct=("s0pct", "max")).reset_index())

# ---------- R3 ----------
h = R3[R3.comparison == "head vs base"]
r3c = ["row", "payload_bytes", "batch_size", "base_msgs_median", "base_msgs_min", "base_msgs_max", "head_msgs_median", "head_msgs_min", "head_msgs_max", "msgs_ratio_pooled",
       "msgs_ratio_head-1336_over_base-1327", "msgs_ratio_head-1336_over_base-1355", "msgs_ratio_head-1406_over_base-1355", "msgs_ratio_head-1406_over_base-1327", "msgs_ranges_overlap",
       "msgs_mwu_p_pooled", "msgs_mwu_p_1406_vs_1355", "msgs_label"]
r3r = {"msgs_ratio_head-1336_over_base-1327": "h1336/b1327", "msgs_ratio_head-1336_over_base-1355": "h1336/b1355", "msgs_ratio_head-1406_over_base-1355": "h1406/b1355",
       "msgs_ratio_head-1406_over_base-1327": "h1406/b1327", "msgs_ratio_pooled": "pooled ratio", "msgs_ranges_overlap": "overlap", "msgs_mwu_p_pooled": "MWU p pooled", "msgs_mwu_p_1406_vs_1355": "MWU p 1406 vs 1355"}
r3a = ["row", "payload_bytes", "batch_size", "base_alloc_median", "base_alloc_min", "base_alloc_max", "head_alloc_median", "head_alloc_min", "head_alloc_max", "alloc_delta_bytes", "alloc_delta_pct",
       "alloc_ranges_overlap", "alloc_mwu_p_pooled", "alloc_label"]
amqp = h[h.row.str.startswith("RabbitMQ.AMQP")]
T["r3_amqp_msgs"] = md(amqp, r3c, r3r)
T["r3_amqp_alloc"] = md(amqp, r3a, dict(alloc_ranges_overlap="overlap", alloc_mwu_p_pooled="MWU p"))
T["r3_full_msgs"] = md(h.sort_values(["row", "payload_bytes", "batch_size"]), r3c, r3r)
T["r3_full_alloc"] = md(h.sort_values(["row", "payload_bytes", "batch_size"]), r3a, dict(alloc_ranges_overlap="overlap", alloc_mwu_p_pooled="MWU p"))
T["r3_shown"] = md(h[h.msgs_label.str.startswith("shown") | h.alloc_label.str.startswith("shown")], ["row", "payload_bytes", "batch_size", "msgs_ratio_pooled", "msgs_label", "alloc_delta_bytes", "alloc_delta_pct", "alloc_label"])
wc = ["row", "payload_bytes", "batch_size", "a_msgs_median", "a_msgs_min", "a_msgs_max", "b_msgs_median", "b_msgs_min", "b_msgs_max", "msgs_ratio_pooled", "r3-head-1336_msgs_ratio", "r3-head-1406_msgs_ratio",
      "msgs_ranges_overlap", "msgs_mwu_p_pooled", "msgs_label", "a_alloc_median", "b_alloc_median", "alloc_delta_bytes", "alloc_delta_pct", "alloc_label"]
wr = {"row": "first row vs control", "r3-head-1336_msgs_ratio": "ratio 1336", "r3-head-1406_msgs_ratio": "ratio 1406", "msgs_ratio_pooled": "pooled ratio", "msgs_ranges_overlap": "overlap", "msgs_mwu_p_pooled": "MWU p",
      "a_alloc_median": "first B/op", "b_alloc_median": "control B/op"}
w = R3[R3.comparison == "within head runs"]
T["r3_within_zc"] = md(w[w.row.str.contains("zerocopy")], wc, wr)
T["r3_within_dekaf"] = md(w[w.row.str.startswith("Dekaf")], wc, wr)
T["r3_within_amqp"] = md(w[w.row.str.startswith("RabbitMQ.AMQP")], wc, wr)
wb = R3[R3.comparison == "within base runs"]
wbc = ["row", "payload_bytes", "batch_size", "a_msgs_median", "b_msgs_median", "msgs_ratio_pooled", "r3-base-1327_msgs_ratio", "r3-base-1355_msgs_ratio", "msgs_label", "alloc_delta_bytes", "alloc_delta_pct", "alloc_label"]
T["r3_within_base_zc"] = md(wb[wb.row.str.contains("zerocopy")], wbc, wr | {"r3-base-1327_msgs_ratio": "ratio 1327", "r3-base-1355_msgs_ratio": "ratio 1355"})
T["r3_within_base_dekaf"] = md(wb[wb.row.str.startswith("Dekaf")], wbc, wr | {"r3-base-1327_msgs_ratio": "ratio 1327", "r3-base-1355_msgs_ratio": "ratio 1355"})

# ---------- R8 ----------
r8a = R8[~R8.side.eq("head vs base")]
T["r8"] = md(r8a, ["lane", "row", "run", "side", "settings", "n", "msgs_median", "msgs_min", "msgs_max", "ms_per_op_median", "alloc_median", "alloc_min", "alloc_max"])
T["r8_hb"] = md(R8[R8.side.eq("head vs base")], ["lane", "row", "alloc_base_median", "alloc_median", "alloc_delta_bytes", "alloc_delta_pct", "alloc_ranges_overlap", "alloc_mwu_p", "msgs_base_median", "msgs_median", "msgs_ratio", "msgs_ranges_overlap", "msgs_mwu_p"],
                dict(alloc_median="head B/op", alloc_base_median="base B/op", msgs_median="head msg/s", msgs_base_median="base msg/s"))

# ---------- timeline ----------
starts = {"r3-base-1327": "2026-11-27T12:27:36+00:00", "r1-a": "2026-11-27T13:24:39+00:00", "r2-base": "2026-11-27T14:23:30+00:00"}
ENV["t"] = pd.to_datetime(ENV.completed_utc.fillna(ENV.samples_mtime_utc), utc=True, format="ISO8601")
ENV["finished"] = np.where(ENV.completed_utc.isna(), "crashed (last samples.json write)", "environment.json")
order = ["r3-base-1327", "r3-head-1336", "r3-base-1355", "r3-head-1406", "r1-a", "r1-b", "r2-base", "r2-head", "r2-base2", "r2-head2"]
rows, prev = [], None
for run in order:
    x = ENV[ENV.run == run].sort_values("t")
    start = pd.Timestamp(starts[run]) if run in starts else prev
    last = start
    for _, r in x.iterrows():
        if r.lane == "complete" or r.lane == "inbox-duplicate":
            rows.append(dict(run=run, lane=r.lane + " (same command as previous)", end_utc=r.t.strftime("%H:%M:%S"), end_local=(r.t + timedelta(hours=1)).strftime("%H:%M:%S"), minutes=0.0, end_from=r.finished)); continue
        rows.append(dict(run=run, lane=r.lane, end_utc=r.t.strftime("%H:%M:%S"), end_local=(r.t + timedelta(hours=1)).strftime("%H:%M:%S"), minutes=(r.t - last).total_seconds() / 60, end_from=r.finished))
        last = r.t
    prev = last
    rows.append(dict(run=run, lane="TOTAL", end_utc="", end_local="", minutes=(last - start).total_seconds() / 60, end_from="from run start (marker or previous run end, incl. build)"))
T["timeline"] = md(pd.DataFrame(rows))
tp = TIMED[TIMED.run.isin(["r1-b", "r2-base", "r2-base2", "r2-head2", "r2-head", "r1-a"]) & TIMED.lane.isin(["publishers", "endtoend"])]
tt = tp.groupby(["run", "lane"]).timed_s.sum().unstack().reset_index()
T["timed"] = md(tt)
# ---------- caps ----------
cc = CAPS.groupby(["run", "lane"]).size().unstack(fill_value=0).reset_index()
T["caps_count"] = md(cc)
T["caps_full"] = md(CAPS, ["run", "lane", "row", "payload_bytes", "batch_size", "last_second", "second_before", "log_line"])
caprep = CAPS.groupby(["lane", "row", "payload_bytes", "batch_size"]).run.apply(lambda s: ", ".join(sorted(set(s)))).reset_index().rename(columns={"run": "runs that hit the cap"})
T["caps_cells"] = md(caprep)

txt = open(os.path.join(SCR, "narrative.md"), encoding="utf-8").read()
missing = set(re.findall(r"\{\{(\w+)\}\}", txt)) - set(T)
assert not missing, missing
txt = re.sub(r"\{\{(\w+)\}\}", lambda m: T[m[1]], txt)
open(os.path.join(SCR, "analysis-lanes.md"), "w", encoding="utf-8").write(txt)
if os.environ.get("DUMP"):
    for k in os.environ["DUMP"].split(","): print(f"=== {k}\n{T[k]}\n")
