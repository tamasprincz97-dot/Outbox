"""Tidy samples, per-cell statistics, A/A, head-vs-base, R3 and R8 tables for the 2026-11-27 workstation runs.
Analysis only. Writes CSVs to OUT and a JSON of summary numbers to the scratchpad for the notes."""
import json, os, re, statistics as st, itertools, math
from datetime import datetime, timezone
import numpy as np, pandas as pd
from scipy.stats import mannwhitneyu

RES = r"C:\Users\tamas\results"
OUT = str(__import__("pathlib").Path(__file__).resolve().parent.parent)  # the data folder above this one
SCR = os.path.dirname(os.path.abspath(__file__))
LOG = os.path.join(OUT, "reports", "all-without-warnings.log")
LANES = ["producer", "read", "complete", "process", "publishers", "endtoend", "inbox-first", "inbox-duplicate"]
RUNS = {  # run -> (side, kind)
    "r1-a": "aa-a", "r1-b": "aa-b", "r2-base": "base", "r2-head": "head", "r2-base2": "base", "r2-head2": "head",
    "r3-base-1327": "base", "r3-head-1336": "head", "r3-base-1355": "base", "r3-head-1406": "head", "r8-inbox": "head",
}
KEY = ["lane", "row", "payload_bytes", "batch_size"]


def lane_files(run):
    if run.startswith("r3-"):
        yield "publishers", os.path.join(RES, run)
        return
    for lane in LANES:
        d = os.path.join(RES, run, lane)
        if os.path.isfile(os.path.join(d, "samples.json")):
            yield lane, d


# ---------- 1. tidy samples ----------
recs, env = [], []
for run, side in RUNS.items():
    for lane, d in lane_files(run):
        for x in json.load(open(os.path.join(d, "samples.json"), encoding="utf-8")):
            lat = x.get("SortedLatencyMilliseconds")
            recs.append(dict(run=run, side=side, lane=lane, row=x["Library"], payload_bytes=x["PayloadBytes"], batch_size=x["BatchSize"],
                             sample=x["SampleNumber"], iterations=x["Iterations"], msgs_per_s=x["MessagesPerSecond"],
                             mean_ms=x["MeanMilliseconds"], p50_ms=float(np.median(lat)) if lat else np.nan,
                             p95_ms=x["P95Milliseconds"], max_ms=max(lat) if lat else np.nan,
                             alloc_bytes_per_op=x["AllocatedBytesPerOperation"], boundary=x["Boundary"],
                             elapsed_s=x.get("ElapsedSeconds", np.nan)))
        e = os.path.join(d, "environment.json")
        env.append(dict(run=run, lane=lane, completed_utc=json.load(open(e, encoding="utf-8"))["completedAtUtc"] if os.path.isfile(e) else None,
                        samples_mtime_utc=datetime.fromtimestamp(os.path.getmtime(os.path.join(d, "samples.json")), timezone.utc).isoformat()))
S = pd.DataFrame(recs)
S.drop(columns=["boundary"]).to_csv(os.path.join(OUT, "lanes-samples.csv"), index=False, float_format="%.6g")

# boundary consistency per cell across runs (a changed boundary means a changed measurement)
bnd = S.groupby(KEY)["boundary"].nunique()
boundary_changed = bnd[bnd > 1].reset_index()

# ---------- 2. cells ----------
def cellstats(g):
    a = g["alloc_bytes_per_op"]; r = g["msgs_per_s"]
    s0 = g[g["sample"] == 0]["alloc_bytes_per_op"]; rest = g[g["sample"] != 0]["alloc_bytes_per_op"]
    p50 = g["p50_ms"].dropna()
    return pd.Series(dict(
        n=len(g), msgs_median=r.median(), msgs_min=r.min(), msgs_max=r.max(), msgs_spread_ratio=r.max() / r.min(),
        alloc_median=a.median(), alloc_min=a.min(), alloc_max=a.max(), alloc_range_bytes=a.max() - a.min(),
        alloc_range_pct=100 * (a.max() - a.min()) / a.median() if a.median() else np.nan,
        alloc_sample0_minus_rest_bytes=(s0.median() - rest.median()) if len(s0) and len(rest) else np.nan,
        mean_ms_median=g["mean_ms"].median(), p95_ms_median=g["p95_ms"].median(),
        p50_ms_median=p50.median() if len(p50) else np.nan,
        p50_spread_ratio=(p50.max() / p50.min()) if len(p50) else np.nan,
        max_over_p50=(g["max_ms"] / g["p50_ms"]).max() if len(p50) else np.nan,
        timed_s=(g["iterations"] * g["mean_ms"]).sum() / 1000))
C = S.groupby(["run", "side"] + KEY).apply(cellstats, include_groups=False).reset_index()
C["flag_speed_modes"] = C["msgs_spread_ratio"] > 2
C["flag_p50_bimodal"] = C["p50_spread_ratio"] > 2
C["flag_outlier_10x"] = C["max_over_p50"] > 10
C.to_csv(os.path.join(OUT, "lanes-cells.csv"), index=False, float_format="%.6g")
cell = {tuple(r[["run"] + KEY]): r for _, r in C.iterrows()}
samples = {k: g for k, g in S.groupby(["run"] + KEY)}


def vals(run, k, col):
    g = samples.get((run,) + tuple(k))
    return list(g[col]) if g is not None else []


def overlap(a, b):
    return bool(a and b and min(a) <= max(b) and min(b) <= max(a))


def mwu(a, b):
    if len(a) < 3 or len(b) < 3: return np.nan
    try: return mannwhitneyu(a, b, alternative="two-sided", method="exact").pvalue
    except ValueError: return np.nan


def med(v): return float(np.median(v)) if len(v) else np.nan


def dist(x):
    x = pd.Series(x).dropna()
    return dict(n=len(x), median=x.median(), p90=x.quantile(0.9), max=x.max()) if len(x) else dict(n=0, median=np.nan, p90=np.nan, max=np.nan)


# ---------- 3. R1 A/A ----------
keys_a = set(k[1:] for k in cell if k[0] == "r1-a"); keys_b = set(k[1:] for k in cell if k[0] == "r1-b")
aa = []
for k in sorted(keys_a & keys_b):
    A, B = cell[("r1-a",) + k], cell[("r1-b",) + k]
    aa.append(dict(zip(KEY, k), a_msgs_median=A.msgs_median, b_msgs_median=B.msgs_median, msgs_ratio_b_over_a=B.msgs_median / A.msgs_median,
                   msgs_ranges_overlap=overlap(vals("r1-a", k, "msgs_per_s"), vals("r1-b", k, "msgs_per_s")),
                   a_alloc_median=A.alloc_median, b_alloc_median=B.alloc_median,
                   alloc_ratio_b_over_a=B.alloc_median / A.alloc_median if A.alloc_median else np.nan,
                   alloc_delta_bytes=B.alloc_median - A.alloc_median, alloc_min_ratio_b_over_a=B.alloc_min / A.alloc_min if A.alloc_min else np.nan,
                   alloc_ranges_overlap=overlap(vals("r1-a", k, "alloc_bytes_per_op"), vals("r1-b", k, "alloc_bytes_per_op"))))
AA = pd.DataFrame(aa)
AA["msgs_abs_dev"] = (AA.msgs_ratio_b_over_a - 1).abs(); AA["alloc_abs_dev"] = (AA.alloc_ratio_b_over_a - 1).abs()
AA["alloc_min_abs_dev"] = (AA.alloc_min_ratio_b_over_a - 1).abs()
aa_lane = {}
for lane, g in AA.groupby("lane"):
    aa_lane[lane] = dict(cells=len(g), msgs=dist(g.msgs_abs_dev), alloc=dist(g.alloc_abs_dev), alloc_min=dist(g.alloc_min_abs_dev),
                         msgs_nonoverlap=int((~g.msgs_ranges_overlap).sum()), alloc_nonoverlap=int((~g.alloc_ranges_overlap).sum()))
summ = pd.DataFrame([dict(lane=l, summary="lane", cells=v["cells"], msgs_absdev_median=v["msgs"]["median"], msgs_absdev_p90=v["msgs"]["p90"],
                          msgs_absdev_max=v["msgs"]["max"], alloc_absdev_median=v["alloc"]["median"], alloc_absdev_p90=v["alloc"]["p90"],
                          alloc_absdev_max=v["alloc"]["max"], alloc_min_absdev_p90=v["alloc_min"]["p90"],
                          msgs_nonoverlap_cells=v["msgs_nonoverlap"], alloc_nonoverlap_cells=v["alloc_nonoverlap"]) for l, v in aa_lane.items()])
pd.concat([AA, summ], ignore_index=True).to_csv(os.path.join(OUT, "r1-aa.csv"), index=False, float_format="%.6g")

# ---------- drift (same build, different time) ----------
def drift(r1, r2, prefix):
    rows = []
    for k in sorted(set(x[1:] for x in cell if x[0] == r1) & set(x[1:] for x in cell if x[0] == r2)):
        A, B = cell[(r1,) + k], cell[(r2,) + k]
        rows.append(dict(zip(KEY, k), pair=prefix, msgs_ratio=B.msgs_median / A.msgs_median,
                         alloc_ratio=B.alloc_median / A.alloc_median if A.alloc_median else np.nan))
    return rows
D = pd.DataFrame(drift("r2-base", "r2-base2", "base2/base") + drift("r2-head", "r2-head2", "head2/head")
                 + drift("r3-base-1327", "r3-base-1355", "r3 base1355/base1327") + drift("r3-head-1336", "r3-head-1406", "r3 head1406/head1336"))
D["msgs_abs_dev"] = (D.msgs_ratio - 1).abs(); D["alloc_abs_dev"] = (D.alloc_ratio - 1).abs()
drift_lane = {(p, l): dict(cells=len(g), msgs=dist(g.msgs_abs_dev), alloc=dist(g.alloc_abs_dev)) for (p, l), g in D.groupby(["pair", "lane"])}


def noise(lane, kind):
    """A/A p90 and max of |ratio-1| for the lane; where R1 has no A/A for it, base2/base drift, and the source."""
    if lane in aa_lane and aa_lane[lane]["cells"] >= 10:
        return aa_lane[lane][kind]["p90"], aa_lane[lane][kind]["max"], "r1 A/A"
    d = drift_lane.get(("base2/base", lane))
    return (d[kind]["p90"], d[kind]["max"], "r2 base2/base drift") if d else (np.nan, np.nan, "none")


# ---------- 4. R2 head vs base ----------
BASES, HEADS = ["r2-base", "r2-base2"], ["r2-head", "r2-head2"]
PAIRS = [("r2-head", "r2-base"), ("r2-head2", "r2-base2"), ("r2-head", "r2-base2"), ("r2-head2", "r2-base")]
allk = sorted(set(k[1:] for k in cell if k[0] in BASES + HEADS))


def label(pair_ratios, pooled, thr_noise, higher_is="ahead"):
    pr = [r for r in pair_ratios if not np.isnan(r)]
    if not pr or np.isnan(pooled): return "n/a", ""
    up, down = all(r > 1 for r in pr), all(r < 1 for r in pr)
    direction = "head higher" if up else "head lower" if down else "mixed"
    eff = abs(pooled - 1)
    shown = (up or down) and eff > 0.05 and (np.isnan(thr_noise) or eff > thr_noise)
    return ("shown: " + direction) if shown else "no difference shown on this host", direction


r2 = []
for k in allk:
    lane = k[0]
    b_s = {r: vals(r, k, "msgs_per_s") for r in BASES}; h_s = {r: vals(r, k, "msgs_per_s") for r in HEADS}
    b_a = {r: vals(r, k, "alloc_bytes_per_op") for r in BASES}; h_a = {r: vals(r, k, "alloc_bytes_per_op") for r in HEADS}
    bpool = sum(b_s.values(), []); hpool = sum(h_s.values(), []); bapool = sum(b_a.values(), []); hapool = sum(h_a.values(), [])
    row = dict(zip(KEY, k))
    row["status"] = "both" if bpool and hpool else "new in head" if hpool else "base only"
    for r in BASES + HEADS:
        row[f"{r}_msgs_median"] = med(b_s.get(r, h_s.get(r, [])) or [])
    row.update(base_msgs_median=med(bpool), base_msgs_min=min(bpool) if bpool else np.nan, base_msgs_max=max(bpool) if bpool else np.nan,
               head_msgs_median=med(hpool), head_msgs_min=min(hpool) if hpool else np.nan, head_msgs_max=max(hpool) if hpool else np.nan,
               n_base=len(bpool), n_head=len(hpool))
    row["msgs_ratio_pooled"] = row["head_msgs_median"] / row["base_msgs_median"] if bpool and hpool else np.nan
    pr = []
    for h, b in PAIRS:
        v = med(h_s[h]) / med(b_s[b]) if h_s[h] and b_s[b] else np.nan
        row[f"msgs_ratio_{h[3:]}_over_{b[3:]}"] = v; pr.append(v)
    p90, mx, src = noise(lane, "msgs")
    row.update(aa_msgs_p90=p90, aa_msgs_max=mx, noise_source=src,
               msgs_exceeds_aa_p90=abs(row["msgs_ratio_pooled"] - 1) > p90 if bpool and hpool else np.nan,
               msgs_exceeds_aa_max=abs(row["msgs_ratio_pooled"] - 1) > mx if bpool and hpool else np.nan,
               msgs_ranges_overlap=overlap(bpool, hpool) if bpool and hpool else np.nan,
               msgs_mwu_p_pooled=mwu(hpool, bpool))
    row["msgs_label"], row["msgs_direction"] = label(pr, row["msgs_ratio_pooled"], p90)
    # allocation
    for r in BASES + HEADS:
        row[f"{r}_alloc_median"] = med(b_a.get(r, h_a.get(r, [])) or [])
    row.update(base_alloc_median=med(bapool), base_alloc_min=min(bapool) if bapool else np.nan, base_alloc_max=max(bapool) if bapool else np.nan,
               head_alloc_median=med(hapool), head_alloc_min=min(hapool) if hapool else np.nan, head_alloc_max=max(hapool) if hapool else np.nan)
    row["alloc_delta_bytes"] = row["head_alloc_median"] - row["base_alloc_median"]
    row["alloc_delta_pct"] = 100 * row["alloc_delta_bytes"] / row["base_alloc_median"] if bapool and row["base_alloc_median"] else np.nan
    row["alloc_min_delta_bytes"] = row["head_alloc_min"] - row["base_alloc_min"]
    apr = []
    for h, b in PAIRS:
        v = med(h_a[h]) / med(b_a[b]) if h_a[h] and b_a[b] and med(b_a[b]) else np.nan
        row[f"alloc_ratio_{h[3:]}_over_{b[3:]}"] = v; apr.append(v)
    ap90, amx, _ = noise(lane, "alloc")
    aratio = row["head_alloc_median"] / row["base_alloc_median"] if bapool and hapool and row["base_alloc_median"] else np.nan
    row.update(alloc_ratio_pooled=aratio, aa_alloc_p90=ap90, aa_alloc_max=amx,
               alloc_exceeds_aa_p90=abs(aratio - 1) > ap90 if not np.isnan(aratio) else np.nan,
               alloc_exceeds_aa_max=abs(aratio - 1) > amx if not np.isnan(aratio) else np.nan,
               alloc_ranges_overlap=overlap(bapool, hapool) if bapool and hapool else np.nan)
    row["alloc_label"], row["alloc_direction"] = label(apr, aratio, ap90)
    r2.append(row)
R2 = pd.DataFrame(r2)
R2.to_csv(os.path.join(OUT, "r2-head-vs-base.csv"), index=False, float_format="%.6g")

# row families (lane x row): geometric mean of the cells' ratios per pairing
fam = []
for (lane, rowname), g in R2[R2.status == "both"].groupby(["lane", "row"]):
    gm = lambda s: float(np.exp(np.log(s.dropna()).mean())) if s.dropna().size else np.nan
    pr = [gm(g[f"msgs_ratio_{h[3:]}_over_{b[3:]}"]) for h, b in PAIRS]
    pooled = gm(g.msgs_ratio_pooled); p90 = g.aa_msgs_p90.iloc[0]
    apr = [gm(g[f"alloc_ratio_{h[3:]}_over_{b[3:]}"]) for h, b in PAIRS]
    apooled = gm(g.alloc_ratio_pooled); ap90 = g.aa_alloc_p90.iloc[0]
    fam.append(dict(lane=lane, row=rowname, cells=len(g), msgs_geomean_ratio=pooled, msgs_pair_geomeans=" ".join(f"{x:.3f}" for x in pr),
                    msgs_family_label=label(pr, pooled, p90)[0], msgs_cells_shown=int(g.msgs_label.str.startswith("shown").sum()),
                    alloc_geomean_ratio=apooled, alloc_pair_geomeans=" ".join(f"{x:.3f}" for x in apr),
                    alloc_family_label=label(apr, apooled, ap90)[0], alloc_cells_shown=int(g.alloc_label.str.startswith("shown").sum()),
                    alloc_delta_bytes_median=g.alloc_delta_bytes.median()))
FAM = pd.DataFrame(fam)

# ---------- 5. R3 ----------
R3B, R3H = ["r3-base-1327", "r3-base-1355"], ["r3-head-1336", "r3-head-1406"]
R3P = [("r3-head-1336", "r3-base-1327"), ("r3-head-1336", "r3-base-1355"), ("r3-head-1406", "r3-base-1355"), ("r3-head-1406", "r3-base-1327")]
r3noise = {}
for kind in ("msgs", "alloc"):
    dd = [drift_lane.get((p, "publishers"), {}).get(kind, {}).get("p90", np.nan) for p in ("r3 base1355/base1327", "r3 head1406/head1336")]
    r3noise[kind] = max([aa_lane["publishers"][kind]["p90"]] + dd)
r3 = []
for k in sorted(set(x[1:] for x in cell if x[0] in R3B + R3H)):
    bs = {r: vals(r, k, "msgs_per_s") for r in R3B}; hs = {r: vals(r, k, "msgs_per_s") for r in R3H}
    ba = {r: vals(r, k, "alloc_bytes_per_op") for r in R3B}; ha = {r: vals(r, k, "alloc_bytes_per_op") for r in R3H}
    bp, hp, bap, hap = sum(bs.values(), []), sum(hs.values(), []), sum(ba.values(), []), sum(ha.values(), [])
    row = dict(comparison="head vs base", **dict(zip(KEY, k)), status="both" if bp and hp else "new in head" if hp else "base only")
    for r in R3B + R3H: row[f"{r}_msgs_median"] = med((bs | hs)[r]); row[f"{r}_n"] = len((bs | hs)[r])
    row.update(base_msgs_median=med(bp), base_msgs_min=min(bp) if bp else np.nan, base_msgs_max=max(bp) if bp else np.nan,
               head_msgs_median=med(hp), head_msgs_min=min(hp) if hp else np.nan, head_msgs_max=max(hp) if hp else np.nan)
    row["msgs_ratio_pooled"] = row["head_msgs_median"] / row["base_msgs_median"] if bp and hp else np.nan
    pr = []
    for h, b in R3P:
        v = med(hs[h]) / med(bs[b]) if hs[h] and bs[b] else np.nan
        row[f"msgs_ratio_{h[3:]}_over_{b[3:]}"] = v; pr.append(v)
    row["msgs_ranges_overlap"] = overlap(bp, hp) if bp and hp else np.nan
    row["msgs_mwu_p_pooled"] = mwu(hp, bp); row["msgs_mwu_p_1406_vs_1355"] = mwu(hs["r3-head-1406"], bs["r3-base-1355"])
    row["noise_p90_used"] = r3noise["msgs"]
    row["msgs_label"] = label(pr, row["msgs_ratio_pooled"], r3noise["msgs"])[0]
    for r in R3B + R3H: row[f"{r}_alloc_median"] = med((ba | ha)[r])
    row.update(base_alloc_median=med(bap), base_alloc_min=min(bap) if bap else np.nan, base_alloc_max=max(bap) if bap else np.nan,
               head_alloc_median=med(hap), head_alloc_min=min(hap) if hap else np.nan, head_alloc_max=max(hap) if hap else np.nan)
    row["alloc_delta_bytes"] = row["head_alloc_median"] - row["base_alloc_median"]
    row["alloc_delta_pct"] = 100 * row["alloc_delta_bytes"] / row["base_alloc_median"] if bap and row["base_alloc_median"] else np.nan
    apr = [med(ha[h]) / med(ba[b]) if ha[h] and ba[b] else np.nan for h, b in R3P]
    row["alloc_ranges_overlap"] = overlap(bap, hap) if bap and hap else np.nan
    row["alloc_mwu_p_pooled"] = mwu(hap, bap)
    aratio = row["head_alloc_median"] / row["base_alloc_median"] if bap and hap else np.nan
    row["alloc_label"] = label(apr, aratio, r3noise["alloc"])[0]
    r3.append(row)


def within(run_list, a_row, b_row, comp):
    """a_row against b_row (control) in the same run, per payload and batch, for each run and pooled."""
    out = []
    for p in (512, 8192, 51200):
        for bt in (1, 100):
            ka, kb = ("publishers", a_row, p, bt), ("publishers", b_row, p, bt)
            per = {}
            row = dict(comparison=comp, lane="publishers", row=f"{a_row} vs {b_row}", payload_bytes=p, batch_size=bt)
            ok = False
            for r in run_list:
                A, B = vals(r, ka, "msgs_per_s"), vals(r, kb, "msgs_per_s")
                Aa, Ba = vals(r, ka, "alloc_bytes_per_op"), vals(r, kb, "alloc_bytes_per_op")
                if A and B:
                    ok = True
                    per[r] = med(A) / med(B)
                    row[f"{r}_msgs_ratio"] = per[r]; row[f"{r}_msgs_mwu_p"] = mwu(A, B); row[f"{r}_msgs_overlap"] = overlap(A, B)
                    row[f"{r}_alloc_delta_bytes"] = med(Aa) - med(Ba); row[f"{r}_alloc_ratio"] = med(Aa) / med(Ba)
            if not ok: continue
            Ap = sum((vals(r, ka, "msgs_per_s") for r in run_list), []); Bp = sum((vals(r, kb, "msgs_per_s") for r in run_list), [])
            Aap = sum((vals(r, ka, "alloc_bytes_per_op") for r in run_list), []); Bap = sum((vals(r, kb, "alloc_bytes_per_op") for r in run_list), [])
            row.update(a_msgs_median=med(Ap), a_msgs_min=min(Ap), a_msgs_max=max(Ap), b_msgs_median=med(Bp), b_msgs_min=min(Bp), b_msgs_max=max(Bp),
                       msgs_ratio_pooled=med(Ap) / med(Bp), msgs_ranges_overlap=overlap(Ap, Bp), msgs_mwu_p_pooled=mwu(Ap, Bp),
                       a_alloc_median=med(Aap), b_alloc_median=med(Bap), alloc_delta_bytes=med(Aap) - med(Bap),
                       alloc_delta_pct=100 * (med(Aap) - med(Bap)) / med(Bap), alloc_ranges_overlap=overlap(Aap, Bap), noise_p90_used=r3noise["msgs"])
            row["msgs_label"] = label(list(per.values()), row["msgs_ratio_pooled"], r3noise["msgs"])[0].replace("head ", "first row ")
            apr = [med(vals(r, ka, "alloc_bytes_per_op")) / med(vals(r, kb, "alloc_bytes_per_op")) for r in per]
            row["alloc_label"] = label(apr, med(Aap) / med(Bap), r3noise["alloc"])[0].replace("head ", "first row ")
            out.append(row)
    return out


W = []
for side, runs in (("head", R3H), ("base", R3B)):
    for a, b in [("RabbitMQ.Client-confirmed-raw-zerocopy-p16", "RabbitMQ.Client-confirmed-raw-p16"),
                 ("RabbitMQ.Client-confirmed-raw-zerocopy-batch-p16", "RabbitMQ.Client-confirmed-raw-batch-p16"),
                 ("Dekaf-confirmed-raw-p16", "Confluent.Kafka-confirmed-raw-linger0-p16"),
                 ("Dekaf-confirmed-raw-batch-p16", "Confluent.Kafka-confirmed-raw-linger0-batch-p16"),
                 ("Dekaf-confirmed-raw-p64", "Confluent.Kafka-confirmed-raw-p64"),
                 ("Dekaf-confirmed-raw-linger5-p16", "Confluent.Kafka-confirmed-raw-p16"),
                 ("Dekaf-confirmed-raw-linger5-batch-p16", "Confluent.Kafka-confirmed-raw-batch-p16"),
                 ("Dekaf-confirmed-raw-linger5-fsync-batch-p16", "Confluent.Kafka-confirmed-raw-fsync-batch-p16"),
                 ("RabbitMQ.AMQP.Client-confirmed-raw-p16", "RabbitMQ.Client-confirmed-raw-p16"),
                 ("RabbitMQ.AMQP.Client-confirmed-raw-p64", "RabbitMQ.Client-confirmed-raw-p64")]:
        W += within(runs, a, b, f"within {side} runs")
R3 = pd.DataFrame(r3 + W)
R3.to_csv(os.path.join(OUT, "r3-publishers.csv"), index=False, float_format="%.6g")
rows_by_run = {r: sorted(S[S.run == r].row.unique()) for r in R3B + R3H}

# ---------- 6. R8 inbox ----------
r8 = []
INBOX_RUNS = [("r8-inbox", "head", "R8 5x40"), ("r1-b", "head", "run-ci 3x20"), ("r2-head2", "head", "run-ci 3x20"),
              ("r2-base", "base", "run-ci 3x20"), ("r2-base2", "base", "run-ci 3x20")]
for lane in ("inbox-first", "inbox-duplicate"):
    for rowname in ("Princz-repository", "Princz-consumer-inmemory", "MassTransit-consumer-inmemory"):
        k = (lane, rowname, 512, 1)
        ks = [x for x in cell if x[0] == "r8-inbox" and x[1] == lane and x[2] == rowname]
        if ks: k = ks[0][1:]
        for run, side, what in INBOX_RUNS:
            c = cell.get((run,) + k)
            if c is None: continue
            r8.append(dict(lane=lane, row=rowname, payload_bytes=k[2], batch_size=k[3], run=run, side=side, settings=what, n=c.n,
                           msgs_median=c.msgs_median, msgs_min=c.msgs_min, msgs_max=c.msgs_max, ms_per_op_median=c.mean_ms_median,
                           alloc_median=c.alloc_median, alloc_min=c.alloc_min, alloc_max=c.alloc_max))
        hb = {s: sum((vals(r, k, "alloc_bytes_per_op") for r, sd, w in INBOX_RUNS if sd == s and w.startswith("run-ci")), []) for s in ("head", "base")}
        hm = {s: sum((vals(r, k, "msgs_per_s") for r, sd, w in INBOX_RUNS if sd == s and w.startswith("run-ci")), []) for s in ("head", "base")}
        if hb["head"] and hb["base"]:
            r8.append(dict(lane=lane, row=rowname, payload_bytes=k[2], batch_size=k[3], run="run-ci head (r1-b+r2-head2) vs base (r2-base+r2-base2)",
                           side="head vs base", settings="run-ci 3x20 pooled", n=len(hb["head"]),
                           alloc_median=med(hb["head"]), alloc_base_median=med(hb["base"]), alloc_delta_bytes=med(hb["head"]) - med(hb["base"]),
                           alloc_delta_pct=100 * (med(hb["head"]) - med(hb["base"])) / med(hb["base"]), alloc_ranges_overlap=overlap(hb["head"], hb["base"]),
                           alloc_mwu_p=mwu(hb["head"], hb["base"]), msgs_median=med(hm["head"]), msgs_base_median=med(hm["base"]),
                           msgs_ratio=med(hm["head"]) / med(hm["base"]), msgs_ranges_overlap=overlap(hm["head"], hm["base"]), msgs_mwu_p=mwu(hm["head"], hm["base"])))
R8 = pd.DataFrame(r8)
R8.to_csv(os.path.join(OUT, "r8-inbox.csv"), index=False, float_format="%.6g")

# ---------- warm-up cap hits from the log ----------
SEG = [("r3-base-1327", 5133, 5509), ("r3-head-1336", 5510, 6218), ("r3-base-1355", 6219, 6908), ("r3-head-1406", 6909, 7612),
       ("r1-a", 7613, 8591), ("r1-b", 8592, 9920), ("r2-base", 9921, 11275), ("r2-head", 11276, 12197), ("r2-base2", 12198, 13507), ("r2-head2", 13508, 14829)]
lines = open(LOG, encoding="utf-8", errors="replace").read().splitlines()
cap_re = re.compile(r"Warm-up of (.+) (\d+) B x (\d+) reached its 10 s cap: (\d+) operations in the last second, (\d+) in the one before")
caps = []
for run, a, b in SEG:
    lane = "publishers" if run.startswith("r3") else "producer"
    for i in range(a - 1, b):
        ln = lines[i]
        if not run.startswith("r3"):
            if ln.startswith("MassTransit-confirmed-envelope-p4 512B batch=1 sample=0"): lane = "publishers"
            if ln.startswith("Initializing broker"): lane = "endtoend"
        m = cap_re.search(ln)
        if m: caps.append(dict(run=run, lane=lane, row=m[1], payload_bytes=int(m[2]), batch_size=int(m[3]), last_second=int(m[4]), second_before=int(m[5]), log_line=i + 1))
CAPS = pd.DataFrame(caps)
CAPS.to_csv(os.path.join(SCR, "warmup-caps.csv"), index=False)

# ---------- timeline ----------
ENV = pd.DataFrame(env)
ENV.to_csv(os.path.join(SCR, "timeline-raw.csv"), index=False)
timed = C.groupby(["run", "lane", "row"])["timed_s"].sum().reset_index()
timed.to_csv(os.path.join(SCR, "timed-per-row.csv"), index=False, float_format="%.4g")

# ---------- summary json for the notes ----------
def top(df, col, n=15, asc=True):
    return df.dropna(subset=[col]).sort_values(col, ascending=asc).head(n)

json.dump(dict(aa_lane=aa_lane, drift_lane={f"{p}|{l}": v for (p, l), v in drift_lane.items()}, r3noise=r3noise,
               rows_by_run=rows_by_run, boundary_changed=boundary_changed.to_dict("records")),
          open(os.path.join(SCR, "summary.json"), "w"), indent=1, default=float)
FAM.to_csv(os.path.join(SCR, "r2-families.csv"), index=False, float_format="%.4g")
D.to_csv(os.path.join(SCR, "drift-cells.csv"), index=False, float_format="%.4g")
print("samples", len(S), "cells", len(C), "aa cells", len(AA), "r2 cells", len(R2), R2.status.value_counts().to_dict(), "r3", len(R3), "r8", len(R8), "caps", len(CAPS))
