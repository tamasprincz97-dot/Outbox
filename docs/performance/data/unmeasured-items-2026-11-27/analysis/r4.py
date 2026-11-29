"""R4 micro rounds: per-round stats, per-arm stats, cross-check against micro.py and its report. Read-only on the raw data."""
import json, re, sys, statistics as st
from math import comb
from pathlib import Path
import pandas as pd

sys.dont_write_bytecode = True
HEAD = Path(r"C:\Users\tamas\source\repos\Outbox-wt\review-round3")
RAW = HEAD / "results" / "micro" / "results"
REPORT = Path(r"C:\Users\tamas\results\r4-micro-report.md")
OUT = Path(__file__).resolve().parent.parent  # the data folder above this one
sys.path.insert(0, str(HEAD / "benchmarks" / "Outbox.Micro"))
import micro  # read-only: ITEMS, REFINEMENTS, launch_modes, judge

THRESHOLD = 0.05


def params(text):
    rest, rnd = [], 1
    for part in filter(None, (p.strip() for p in re.split("[&,]", text or ""))):
        k, _, v = part.partition("=")
        if k == "Round":
            rnd = int(v)
        else:
            rest.append(part)
    return ", ".join(rest) or "one case", rnd


rows = []
for f in sorted(RAW.glob("*-report-full.json")):
    for b in json.loads(f.read_text(encoding="utf-8"))["Benchmarks"]:
        item = re.match(r"[IMNP]\d+", b["Type"]).group(0)
        case, rnd = params(b.get("Parameters"))
        res = [m["Nanoseconds"] / m["Operations"] for m in b["Measurements"] if m["IterationMode"] == "Workload" and m["IterationStage"] == "Result"]
        s, mem = b.get("Statistics") or {}, b.get("Memory") or {}
        rows.append(dict(item=item, cls=b["Type"], arm=b["Method"], case=case, round=rnd, n=len(res),
                         median_ns=st.median(res) if res else None, mean_ns=st.mean(res) if res else None,
                         stdev_ns=st.stdev(res) if len(res) > 1 else None,
                         min_ns=min(res) if res else None, max_ns=max(res) if res else None,
                         bdn_median_ns=s.get("Median"), bdn_mean_ns=s.get("Mean"), bdn_stdev_ns=s.get("StandardDeviation"),
                         bytes_per_op=mem.get("BytesAllocatedPerOperation"), gen0=mem.get("Gen0Collections"),
                         gen1=mem.get("Gen1Collections"), gen2=mem.get("Gen2Collections"), total_ops=mem.get("TotalOperations")))
r = pd.DataFrame(rows)
r["cv"] = r.stdev_ns / r.mean_ns
r["bdn_cv"] = r.bdn_stdev_ns / r.bdn_mean_ns
r = r.sort_values(["item", "case", "arm", "round"])
r.to_csv(OUT / "micro-rounds.csv", index=False, float_format="%.4f")
print("rounds rows", len(r), "classes", r.cls.nunique(), "max |median - bdn median| rel",
      ((r.median_ns - r.bdn_median_ns).abs() / r.bdn_median_ns).max())

# ---- parse the report's "Every arm" table
rep = {}
text = REPORT.read_text(encoding="utf-8")
section = text.split("## Every arm")[1].split("## Launch modes")[0]
for line in section.splitlines():
    c = [x.strip() for x in line.strip().strip("|").split("|")]
    if len(c) == 8 and re.match(r"[IMNP]\d+$", c[0]):
        m = re.search(r"\*\*(.+?)\*\*: (.*)", c[6])
        g = re.search(r"by ([\d.]+)% \(median of the rounds, ([+-][\d.]+)% to ([+-][\d.]+)%\), ahead in (\d+) of (\d+)", c[6])
        sign = -1 if " worse by " in c[6] else 1
        rep[(c[0], c[1], c[2])] = dict(report_verdict=m.group(1) if m else c[6], report_text=c[6], report_recommendation=c[7],
                                       report_allocated=c[5],
                                       report_gain=sign * float(g.group(1)) / 100 if g else None,
                                       report_gain_min=float(g.group(2)) / 100 if g else None,
                                       report_gain_max=float(g.group(3)) / 100 if g else None,
                                       report_ahead=int(g.group(4)) if g else None)
print("report arms", len(rep))
# item summary table (audit column)
audit_item = {}
for line in text.split("## Every arm")[0].splitlines():
    c = [x.strip() for x in line.strip().strip("|").split("|")]
    if len(c) == 5 and re.match(r"[IMNP]\d+$", c[0]):
        audit_item[c[0]] = (c[2], c[4].strip("*"))


def sign_p(k, n):
    """Exact sign test: one-sided P(X>=k) and two-sided min(1, 2*min tail) under p=0.5."""
    up = sum(comb(n, i) for i in range(k, n + 1)) / 2 ** n
    lo = sum(comb(n, i) for i in range(0, k + 1)) / 2 ** n
    return up, min(1.0, 2 * min(up, lo))


# ---- per arm
cells, _ = micro.load(RAW)
items = []
for (item, case), g in r.groupby(["item", "case"]):
    ctrl = g[g.arm == "Control"].set_index("round")
    for arm, a in g[g.arm != "Control"].groupby("arm"):
        a = a.set_index("round")
        common = sorted(set(a.index) & set(ctrl.index))
        ratios = [a.median_ns[x] / ctrl.median_ns[x] for x in common]
        ahead = sum(x < 1 for x in ratios)
        behind = sum(x > 1 for x in ratios)
        med = st.median(ratios)
        n = len(ratios)
        p1, p2 = sign_p(max(ahead, behind), n)
        if ahead >= 9 and med <= 1 - THRESHOLD:
            label = "faster shown"
        elif behind >= 9 and med >= 1 + THRESHOLD:
            label = "slower shown"
        else:
            label = "no difference shown on this host"
        ca, aa = ctrl.bytes_per_op.min(), a.bytes_per_op.min()
        cm, am = ctrl.median_ns, a.median_ns
        # micro.py's own flags
        key = micro.Arm(item, "" if case == "one case" else case, arm)
        ctl_key = key._replace(method="Control")
        gains = [1 - r_ for r_ in ratios]
        reaches = len(gains) > 1 and any(min(gains) < line <= max(gains) for line in (THRESHOLD, -THRESHOLD))
        mode_ctrl = bool(reaches and micro.launch_modes(cells[ctl_key], THRESHOLD))
        mode_arm = bool(reaches and micro.launch_modes(cells[key], THRESHOLD))
        decision = "follow-up" if (item, arm) in micro.REFINEMENTS else micro.ITEMS.get(item, ("", "new"))[1]
        if arm == "ControlAgain":
            decision = "A/A calibration"
        rp = rep.get((item, case, arm), {})
        d = dict(item=item, case=case, arm=arm, audit_status=decision, audit_item_status=audit_item.get(item, ("", ""))[0],
                 item_verdict=audit_item.get(item, ("", ""))[1],
                 rounds=n, control_median_ns=st.median(cm), arm_median_ns=st.median(am),
                 ratio_median=med, ratio_min=min(ratios), ratio_max=max(ratios), rounds_ahead=ahead, rounds_behind=behind,
                 sign_p_one_sided=p1, sign_p_two_sided=p2, label=label,
                 control_bytes=ca, arm_bytes=aa, alloc_delta_bytes=aa - ca,
                 control_bytes_vary=ctrl.bytes_per_op.max() - ctrl.bytes_per_op.min(),
                 arm_bytes_vary=a.bytes_per_op.max() - a.bytes_per_op.min(),
                 control_cv_median=ctrl.cv.median(), control_cv_max=ctrl.cv.max(),
                 arm_cv_median=a.cv.median(), arm_cv_max=a.cv.max(),
                 control_round_spread=cm.max() / cm.min(), arm_round_spread=am.max() / am.min(),
                 nano_zone=bool(min(st.median(cm), st.median(am)) < 3.0),
                 micro_launch_modes_control=mode_ctrl, micro_launch_modes_arm=mode_arm,
                 **{k: v for k, v in rp.items() if k != "report_text"})
        # disagreement with the report (gain = 1 - ratio, rounded to 0.1%)
        if rp.get("report_gain") is not None:
            d["gain_recomputed"] = 1 - med
            d["gain_disagrees"] = abs((1 - med) - rp["report_gain"]) > 0.0006 or rp["report_ahead"] != ahead
        items.append(d)
it = pd.DataFrame(items)
# Holm-Bonferroni over candidate arms (not A/A), two-sided sign test
cand = it[it.arm != "ControlAgain"].sort_values("sign_p_two_sided")
m = len(cand)
surv = 0
for i, p in enumerate(cand.sign_p_two_sided):
    if p <= 0.01 / (m - i):
        surv += 1
    else:
        break
print("candidate arms", m, "Holm survivors at 0.01 (two-sided):", surv, "min p", cand.sign_p_two_sided.min(),
      "needed for first:", 0.01 / m)
surv1 = 0
for i, p in enumerate(cand.sort_values("sign_p_one_sided").sign_p_one_sided):
    if p <= 0.01 / (m - i):
        surv1 += 1
    else:
        break
print("one-sided survivors", surv1)
# Holm at 0.05 for reference
s5 = 0
for i, p in enumerate(cand.sign_p_two_sided):
    if p <= 0.05 / (m - i):
        s5 += 1
    else:
        break
print("two-sided survivors at 0.05", s5)
it.to_csv(OUT / "micro-items.csv", index=False, float_format="%.4f")
print("arms", len(it), "missing in report:", [tuple(x) for x in it[it.report_verdict.isna()][["item", "case", "arm"]].values])
print("disagree:\n", it[it.gain_disagrees == True][["item", "case", "arm", "gain_recomputed", "report_gain", "rounds_ahead", "report_ahead"]])
print("report arms not in data", set(rep) - set(zip(it.item, it.case, it.arm)))
pd.set_option("display.width", 250, "display.max_rows", 300, "display.max_columns", 40)
print(it[["item", "case", "arm", "control_median_ns", "arm_median_ns", "ratio_median", "ratio_min", "ratio_max", "rounds_ahead",
          "label", "report_verdict", "control_bytes", "arm_bytes", "control_cv_max", "arm_cv_max", "control_round_spread",
          "arm_round_spread", "micro_launch_modes_control", "micro_launch_modes_arm"]].to_string())
it.to_pickle(Path(__file__).parent / "items.pkl")
