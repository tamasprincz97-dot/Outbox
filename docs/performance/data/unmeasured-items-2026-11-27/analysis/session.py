"""R4 dispatcher session: base (6c89de5) against head (8d50e90), per round and summary."""
import json, re, statistics as st
from math import comb
from pathlib import Path
import pandas as pd

F = Path(r"C:\Users\tamas\source\repos\Outbox-wt\review-round3\results\session\results\Outbox.Gates.DispatchBenchmarks-report-full.json")
OUT = Path(__file__).resolve().parent.parent  # the data folder above this one
rows = []
for order, b in enumerate(json.loads(F.read_text(encoding="utf-8"))["Benchmarks"]):
    job = re.search(r": (\w+)\(", b["DisplayInfo"]).group(1)
    p = dict(x.split("=") for x in b["Parameters"].split("&"))
    res = [m["Nanoseconds"] / m["Operations"] for m in b["Measurements"] if m["IterationMode"] == "Workload" and m["IterationStage"] == "Result"]
    mem = b["Memory"]
    rows.append(dict(method=b["Method"], job=job, payload=int(p["PayloadBytes"]), round=int(p["Round"]), order=order, n=len(res),
                     median_ns=st.median(res), mean_ns=st.mean(res), stdev_ns=st.stdev(res), cv=st.stdev(res) / st.mean(res),
                     bytes_per_op=mem["BytesAllocatedPerOperation"], gen0=mem["Gen0Collections"], gen1=mem["Gen1Collections"]))
r = pd.DataFrame(rows)
w = r.pivot_table(index=["method", "payload", "round"], columns="job", values=["median_ns", "cv", "bytes_per_op", "order", "gen0"])
w.columns = [f"{a}_{b}" for a, b in w.columns]
w = w.reset_index()
w["ratio_head_base"] = w.median_ns_head / w.median_ns_base
w["first_job"] = (w.order_base < w.order_head).map({True: "base", False: "head"})
w["alloc_delta_bytes"] = w.bytes_per_op_head - w.bytes_per_op_base
summ = []
for (m, pl), g in w.groupby(["method", "payload"]):
    k = int((g.ratio_head_base < 1).sum()); n = len(g)
    p2 = min(1.0, 2 * sum(comb(n, i) for i in range(max(k, n - k), n + 1)) / 2 ** n)
    med = g.ratio_head_base.median()
    summ.append(dict(method=m, payload=pl, round="summary", median_ns_base=g.median_ns_base.median(), median_ns_head=g.median_ns_head.median(),
                     base_min=g.median_ns_base.min(), base_max=g.median_ns_base.max(), head_min=g.median_ns_head.min(), head_max=g.median_ns_head.max(),
                     ratio_head_base=med, ratio_min=g.ratio_head_base.min(), ratio_max=g.ratio_head_base.max(), rounds_head_ahead=k,
                     sign_p_two_sided=p2, base_round_spread=g.median_ns_base.max() / g.median_ns_base.min(),
                     head_round_spread=g.median_ns_head.max() / g.median_ns_head.min(),
                     cv_base_max=g.cv_base.max(), cv_head_max=g.cv_head.max(),
                     bytes_per_op_base=f"{g.bytes_per_op_base.min():.0f}-{g.bytes_per_op_base.max():.0f}",
                     bytes_per_op_head=f"{g.bytes_per_op_head.min():.0f}-{g.bytes_per_op_head.max():.0f}",
                     ratio_when_base_first=g[g.first_job == "base"].ratio_head_base.median(),
                     ratio_when_head_first=g[g.first_job == "head"].ratio_head_base.median(),
                     label="faster shown" if k >= 9 and med <= 0.95 else "slower shown" if n - k >= 9 and med >= 1.05 else "no difference shown on this host"))
out = pd.concat([w.drop(columns=["order_base", "order_head"]), pd.DataFrame(summ)], ignore_index=True)
out.to_csv(OUT / "session-dispatch.csv", index=False, float_format="%.4f")
pd.set_option("display.width", 250, "display.max_columns", 40)
print(w.to_string()); print(pd.DataFrame(summ).T.to_string())
