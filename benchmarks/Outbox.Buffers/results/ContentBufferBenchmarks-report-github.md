```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9711/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 10.0.302
  [Host]     : .NET 10.0.10 (10.0.10, 10.0.1026.32716), X64 RyuJIT x86-64-v4
  Job-BZNPUE : .NET 10.0.10 (10.0.10, 10.0.1026.32716), X64 RyuJIT x86-64-v4

IterationCount=5  IterationTime=200ms  LaunchCount=1
WarmupCount=3

```
| Method                   | Size  | Mean      | Error     | StdDev    | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------------------- |------ |----------:|----------:|----------:|------:|--------:|-------:|----------:|------------:|
| **ArrayPoolUncleared**       | **4608**  |  **26.95 ns** |  **0.667 ns** |  **0.173 ns** |  **1.00** |    **0.01** |      **-** |         **-** |          **NA** |
| ArrayPoolCleared         | 4608  |  56.76 ns |  0.501 ns |  0.130 ns |  2.11 |    0.01 |      - |         - |          NA |
| NewManagedArray          | 4608  |  79.36 ns | 23.232 ns |  6.033 ns |  2.94 |    0.21 | 0.2768 |    4632 B |          NA |
| ReusedManagedOwner       | 4608  |  24.52 ns |  0.112 ns |  0.029 ns |  0.91 |    0.01 |      - |         - |          NA |
| ReusedInlineOwner        | 4608  |  24.87 ns |  0.441 ns |  0.115 ns |  0.92 |    0.01 |      - |         - |          NA |
| MemoryPoolShared         | 4608  |  23.45 ns |  1.002 ns |  0.155 ns |  0.87 |    0.01 | 0.0014 |      24 B |          NA |
| BoundedStackalloc        | 4608  |  25.27 ns |  0.315 ns |  0.082 ns |  0.94 |    0.01 |      - |         - |          NA |
| InlineLocalUninitialized | 4608  |  28.45 ns |  0.552 ns |  0.143 ns |  1.06 |    0.01 |      - |         - |          NA |
| ReusedNativeOwner        | 4608  |  29.65 ns |  0.463 ns |  0.120 ns |  1.10 |    0.01 |      - |         - |          NA |
| NativeAllocateFree       | 4608  |  41.29 ns |  1.308 ns |  0.340 ns |  1.53 |    0.01 |      - |         - |          NA |
|                          |       |           |           |           |       |         |        |           |             |
| **ArrayPoolUncleared**       | **17408** |  **97.95 ns** |  **3.205 ns** |  **0.832 ns** |  **1.00** |    **0.01** |      **-** |         **-** |          **NA** |
| ArrayPoolCleared         | 17408 | 194.96 ns |  2.059 ns |  0.319 ns |  1.99 |    0.02 |      - |         - |          NA |
| NewManagedArray          | 17408 | 273.58 ns | 84.340 ns | 13.052 ns |  2.79 |    0.12 | 1.0392 |   17432 B |          NA |
| ReusedManagedOwner       | 17408 |  62.26 ns |  7.865 ns |  2.043 ns |  0.64 |    0.02 |      - |         - |          NA |
| ReusedInlineOwner        | 17408 |  92.52 ns |  1.268 ns |  0.196 ns |  0.94 |    0.01 |      - |         - |          NA |
| MemoryPoolShared         | 17408 |  99.48 ns |  1.939 ns |  0.504 ns |  1.02 |    0.01 | 0.0010 |      24 B |          NA |
| BoundedStackalloc        | 17408 |  92.60 ns |  1.527 ns |  0.236 ns |  0.95 |    0.01 |      - |         - |          NA |
| InlineLocalUninitialized | 17408 |  91.01 ns |  2.897 ns |  0.448 ns |  0.93 |    0.01 |      - |         - |          NA |
| ReusedNativeOwner        | 17408 |  93.42 ns |  4.203 ns |  1.092 ns |  0.95 |    0.01 |      - |         - |          NA |
| NativeAllocateFree       | 17408 | 143.42 ns | 11.904 ns |  3.091 ns |  1.46 |    0.03 |      - |         - |          NA |
|                          |       |           |           |           |       |         |        |           |             |
| **ArrayPoolUncleared**       | **51200** | **276.46 ns** |  **3.079 ns** |  **0.800 ns** |  **1.00** |    **0.00** |      **-** |         **-** |          **NA** |
| ArrayPoolCleared         | 51200 | 501.94 ns | 21.975 ns |  3.401 ns |  1.82 |    0.01 |      - |         - |          NA |
| NewManagedArray          | 51200 | 674.84 ns | 14.516 ns |  3.770 ns |  2.44 |    0.01 | 3.0459 |   51224 B |          NA |
| ReusedManagedOwner       | 51200 | 265.05 ns |  2.131 ns |  0.553 ns |  0.96 |    0.00 |      - |         - |          NA |
| ReusedInlineOwner        | 51200 | 271.11 ns |  5.075 ns |  1.318 ns |  0.98 |    0.01 |      - |         - |          NA |
| MemoryPoolShared         | 51200 | 283.37 ns | 10.990 ns |  2.854 ns |  1.02 |    0.01 | 0.0014 |      24 B |          NA |
| BoundedStackalloc        | 51200 | 269.41 ns |  2.685 ns |  0.697 ns |  0.97 |    0.00 |      - |         - |          NA |
| InlineLocalUninitialized | 51200 | 268.84 ns |  5.651 ns |  1.468 ns |  0.97 |    0.01 |      - |         - |          NA |
| ReusedNativeOwner        | 51200 | 164.00 ns |  2.510 ns |  0.652 ns |  0.59 |    0.00 |      - |         - |          NA |
| NativeAllocateFree       | 51200 | 330.28 ns |  6.337 ns |  1.646 ns |  1.19 |    0.01 |      - |         - |          NA |
