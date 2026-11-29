"""R5: per-launch numbers of Amqp10MessageBenchmark and AmqpTypeNameBenchmark from the BenchmarkDotNet log."""
import re, statistics as st
from pathlib import Path
import pandas as pd

LOG = next(Path(r"C:\Users\tamas\results\r5").glob("BenchmarkRun-*.log"))
OUT = Path(__file__).resolve().parent.parent  # the data folder above this one
cur, launch, data = None, None, {}
for line in LOG.read_text(encoding="utf-8", errors="replace").splitlines():
    m = re.match(r"// Benchmark: (\w+)\.(\w+): \S+ \[(.*)\]", line)
    if m:
        cur = (m.group(1), m.group(2), m.group(3)); continue
    m = re.match(r"// Launch: (\d+) / \d+", line)
    if m:
        launch = int(m.group(1)); continue
    m = re.match(r"(WorkloadActual|WorkloadResult)\s+\d+: (\d+) op, ([\d.]+) ns, ", line)
    if m and cur:
        data.setdefault((cur, launch), {"WorkloadActual": [], "WorkloadResult": []})[m.group(1)].append(float(m.group(3)) / int(m.group(2)))
    m = re.match(r"// GC:\s+(\d+) (\d+) (\d+) (\d+) (\d+)", line)
    if m and cur:
        g0, g1, g2, b, ops = map(int, m.groups())
        data.setdefault((cur, launch), {"WorkloadActual": [], "WorkloadResult": []})["gc"] = (g0, g1, g2, b / ops)
rows = []
for ((cls, meth, par), launch), d in sorted(data.items()):
    res, act = d["WorkloadResult"], d["WorkloadActual"]
    if not res:
        continue
    g0, g1, g2, bpo = d.get("gc", (None,) * 4)
    rows.append(dict(cls=cls, method=meth, params=par, launch=launch, n_result=len(res), n_actual=len(act),
                     median_ns=st.median(res), mean_ns=st.mean(res), stdev_ns=st.stdev(res), cv=st.stdev(res) / st.mean(res) if st.mean(res) else None,
                     min_ns=min(res), max_ns=max(res), actual_median_ns=st.median(act), actual_max_ns=max(act),
                     outliers_removed=len(act) - len(res), gen0=g0, gen1=g1, gen2=g2, bytes_per_op=bpo))
r = pd.DataFrame(rows)
# per method x params summary: all launches pooled, and the spread of launch medians
summ = []
for (cls, meth, par), g in r.groupby(["cls", "method", "params"], sort=False):
    pooled = [v for (k, l), d in data.items() if k == (cls, meth, par) for v in d["WorkloadResult"]]
    summ.append(dict(cls=cls, method=meth, params=par, launch="all", median_ns=st.median(pooled), mean_ns=st.mean(pooled),
                     stdev_ns=st.stdev(pooled), cv=st.stdev(pooled) / st.mean(pooled) if st.mean(pooled) else None, min_ns=min(pooled), max_ns=max(pooled),
                     launch_median_min=g.median_ns.min(), launch_median_max=g.median_ns.max(),
                     launch_spread=g.median_ns.max() / g.median_ns.min(), within_launch_cv_max=g.cv.max(),
                     bytes_per_op=g.bytes_per_op.iloc[0], below_resolution=st.median(pooled) < 3.0))
s = pd.DataFrame(summ)
# ratio of candidate to baseline per launch index (launches are not paired in time: BDN runs all launches of one method first)
base = {"Amqp10MessageBenchmark": "Build", "AmqpTypeNameBenchmark": "StringPerMessage"}
rat = []
for (cls, par), g in r.groupby(["cls", "params"], sort=False):
    b = g[g.method == base[cls]].set_index("launch").median_ns
    for meth, h in g[g.method != base[cls]].groupby("method"):
        h = h.set_index("launch").median_ns
        rs = (h / b).dropna()
        rat.append(dict(cls=cls, method=meth, params=par, launch="ratio vs " + base[cls], ratio_median=rs.median(), ratio_min=rs.min(), ratio_max=rs.max()))
out = pd.concat([r, s, pd.DataFrame(rat)], ignore_index=True)
out.to_csv(OUT / "r5-bdn.csv", index=False, float_format="%.4f")
pd.set_option("display.width", 250, "display.max_columns", 40)
print(r.to_string()); print(s.to_string()); print(pd.DataFrame(rat).to_string())
for key, d in data.items():
    if key[0][1] == "BuildAndEncode" and "65536" in key[0][2]:
        print(key, [round(x) for x in d["WorkloadActual"]])
