"""R6 E16 body owner: per size x arm summary, per-round ratio B/A."""
from math import comb
from pathlib import Path
import pandas as pd

OUT = Path(__file__).resolve().parent.parent  # the data folder above this one
s = pd.read_csv(OUT / "e16-samples" / "samples.csv")
rows = []
for (size, arm), g in s.groupby(["size_bytes", "arm"]):
    d = dict(size_bytes=size, arm=arm, rounds=len(g))
    for col, short in [("messages_per_second", "msgps"), ("cpu_micros_per_message", "cpu_us"), ("allocated_bytes_per_message", "bytes")]:
        d[f"{short}_median"], d[f"{short}_min"], d[f"{short}_max"] = g[col].median(), g[col].min(), g[col].max()
    d["msgps_spread"] = g.messages_per_second.max() / g.messages_per_second.min()
    d["gen0_total"], d["gen2_total"] = g.gen0.sum(), g.gen2.sum()
    rows.append(d)
a = pd.DataFrame(rows)
cmp = []
for size, g in s.groupby("size_bytes"):
    w = g.pivot(index="round", columns="arm")
    for col, short, higher in [("messages_per_second", "msgps", True), ("cpu_micros_per_message", "cpu_us", False), ("allocated_bytes_per_message", "bytes", False)]:
        rat = w[col]["B-owner"] / w[col]["A-copy"]
        ahead = int((rat > 1).sum() if higher else (rat < 1).sum())
        ties = int((rat == 1).sum())
        n = len(rat)
        k = max(ahead, n - ahead - ties)
        p2 = min(1.0, 2 * sum(comb(n, i) for i in range(k, n + 1)) / 2 ** n)
        A, B = w[col]["A-copy"], w[col]["B-owner"]
        overlap = not (B.min() > A.max() or B.max() < A.min())
        med = rat.median()
        good = med - 1 if higher else 1 - med
        label = "B better shown" if ahead >= 9 and good >= 0.05 else "B worse shown" if (n - ahead - ties) >= 9 and good <= -0.05 else "no difference shown on this host"
        cmp.append(dict(size_bytes=size, arm="ratio B-owner/A-copy", metric=short, ratio_median=med, ratio_min=rat.min(), ratio_max=rat.max(),
                        rounds_B_ahead=ahead, ties=ties, sign_p_two_sided=p2, ranges_overlap=overlap, label=label,
                        B_first_ratio_median=rat[w.index % 2 == 1].median(), A_first_ratio_median=rat[w.index % 2 == 0].median()))
c = pd.DataFrame(cmp)
out = pd.concat([a, c], ignore_index=True)
out.to_csv(OUT / "r6-e16.csv", index=False, float_format="%.4f")
pd.set_option("display.width", 250, "display.max_columns", 40)
print(a.to_string()); print(c.to_string())
print(sorted(s.cpu_micros_per_message.unique())[:12])
print(s[s.size_bytes == 512].sort_values(["round", "arm"]).to_string())
