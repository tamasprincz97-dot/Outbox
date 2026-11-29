```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method           | Order        | Round | Mean        | Error     | StdDev    | Ratio | RatioSD | Allocated | Alloc Ratio |
|----------------- |------------- |------ |------------:|----------:|----------:|------:|--------:|----------:|------------:|
| **Control**          | **InBatchOrder** | **1**     | **1,719.62 ns** | **85.665 ns** | **66.881 ns** |  **1.00** |    **0.05** |         **-** |          **NA** |
| MergeWalk        | InBatchOrder | 1     |    60.77 ns |  0.403 ns |  0.315 ns |  0.04 |    0.00 |         - |          NA |
| GuardedMergeWalk | InBatchOrder | 1     |    70.02 ns |  3.034 ns |  2.369 ns |  0.04 |    0.00 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **GuardedMergeWalk** | **InBatchOrder** | **2**     |    **68.73 ns** |  **2.489 ns** |  **1.647 ns** |  **0.04** |    **0.00** |         **-** |          **NA** |
| MergeWalk        | InBatchOrder | 2     |    60.90 ns |  0.397 ns |  0.310 ns |  0.04 |    0.00 |         - |          NA |
| Control          | InBatchOrder | 2     | 1,728.44 ns | 71.787 ns | 56.047 ns |  1.00 |    0.04 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **Control**          | **InBatchOrder** | **3**     | **1,728.06 ns** | **57.089 ns** | **44.571 ns** |  **1.00** |    **0.04** |         **-** |          **NA** |
| MergeWalk        | InBatchOrder | 3     |    61.13 ns |  0.266 ns |  0.208 ns |  0.04 |    0.00 |         - |          NA |
| GuardedMergeWalk | InBatchOrder | 3     |    68.31 ns |  0.784 ns |  0.567 ns |  0.04 |    0.00 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **GuardedMergeWalk** | **InBatchOrder** | **4**     |    **68.01 ns** |  **0.509 ns** |  **0.397 ns** |  **0.04** |    **0.00** |         **-** |          **NA** |
| MergeWalk        | InBatchOrder | 4     |    61.13 ns |  0.229 ns |  0.179 ns |  0.04 |    0.00 |         - |          NA |
| Control          | InBatchOrder | 4     | 1,720.92 ns | 95.478 ns | 74.543 ns |  1.00 |    0.06 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **Control**          | **InBatchOrder** | **5**     | **1,715.31 ns** | **43.586 ns** | **34.029 ns** |  **1.00** |    **0.03** |         **-** |          **NA** |
| MergeWalk        | InBatchOrder | 5     |    61.16 ns |  0.229 ns |  0.165 ns |  0.04 |    0.00 |         - |          NA |
| GuardedMergeWalk | InBatchOrder | 5     |    68.02 ns |  0.834 ns |  0.651 ns |  0.04 |    0.00 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **GuardedMergeWalk** | **InBatchOrder** | **6**     |    **68.15 ns** |  **0.815 ns** |  **0.636 ns** |  **0.04** |    **0.00** |         **-** |          **NA** |
| MergeWalk        | InBatchOrder | 6     |    61.31 ns |  0.294 ns |  0.213 ns |  0.04 |    0.00 |         - |          NA |
| Control          | InBatchOrder | 6     | 1,704.39 ns | 54.152 ns | 42.278 ns |  1.00 |    0.03 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **Control**          | **InBatchOrder** | **7**     | **1,700.49 ns** | **66.912 ns** | **52.241 ns** |  **1.00** |    **0.04** |         **-** |          **NA** |
| MergeWalk        | InBatchOrder | 7     |    61.19 ns |  0.196 ns |  0.129 ns |  0.04 |    0.00 |         - |          NA |
| GuardedMergeWalk | InBatchOrder | 7     |    68.43 ns |  0.989 ns |  0.654 ns |  0.04 |    0.00 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **GuardedMergeWalk** | **InBatchOrder** | **8**     |    **69.57 ns** |  **1.842 ns** |  **1.438 ns** |  **0.04** |    **0.00** |         **-** |          **NA** |
| MergeWalk        | InBatchOrder | 8     |    61.27 ns |  0.296 ns |  0.231 ns |  0.04 |    0.00 |         - |          NA |
| Control          | InBatchOrder | 8     | 1,739.60 ns | 74.598 ns | 58.241 ns |  1.00 |    0.05 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **Control**          | **InBatchOrder** | **9**     | **1,721.76 ns** | **83.143 ns** | **64.912 ns** |  **1.00** |    **0.05** |         **-** |          **NA** |
| MergeWalk        | InBatchOrder | 9     |    61.46 ns |  0.470 ns |  0.367 ns |  0.04 |    0.00 |         - |          NA |
| GuardedMergeWalk | InBatchOrder | 9     |    69.35 ns |  2.194 ns |  1.713 ns |  0.04 |    0.00 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **GuardedMergeWalk** | **InBatchOrder** | **10**    |    **68.49 ns** |  **1.410 ns** |  **1.020 ns** |  **0.04** |    **0.00** |         **-** |          **NA** |
| MergeWalk        | InBatchOrder | 10    |    61.39 ns |  0.486 ns |  0.379 ns |  0.04 |    0.00 |         - |          NA |
| Control          | InBatchOrder | 10    | 1,684.93 ns | 53.056 ns | 38.363 ns |  1.00 |    0.03 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **Control**          | **Shuffled**     | **1**     | **1,896.04 ns** | **63.646 ns** | **49.690 ns** |  **1.00** |    **0.04** |         **-** |          **NA** |
| MergeWalk        | Shuffled     | 1     | 1,907.26 ns | 58.301 ns | 45.518 ns |  1.01 |    0.03 |         - |          NA |
| GuardedMergeWalk | Shuffled     | 1     | 1,858.52 ns | 69.082 ns | 53.935 ns |  0.98 |    0.04 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **GuardedMergeWalk** | **Shuffled**     | **2**     | **1,827.00 ns** | **71.997 ns** | **56.211 ns** |  **0.99** |    **0.04** |         **-** |          **NA** |
| MergeWalk        | Shuffled     | 2     | 1,932.75 ns | 51.196 ns | 39.971 ns |  1.05 |    0.04 |         - |          NA |
| Control          | Shuffled     | 2     | 1,842.87 ns | 78.228 ns | 61.075 ns |  1.00 |    0.05 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **Control**          | **Shuffled**     | **3**     | **1,892.33 ns** | **64.475 ns** | **50.338 ns** |  **1.00** |    **0.04** |         **-** |          **NA** |
| MergeWalk        | Shuffled     | 3     | 1,913.80 ns | 84.244 ns | 65.772 ns |  1.01 |    0.04 |         - |          NA |
| GuardedMergeWalk | Shuffled     | 3     | 1,845.17 ns | 70.981 ns | 55.417 ns |  0.98 |    0.04 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **GuardedMergeWalk** | **Shuffled**     | **4**     | **1,844.14 ns** | **59.452 ns** | **46.417 ns** |  **1.00** |    **0.04** |         **-** |          **NA** |
| MergeWalk        | Shuffled     | 4     | 1,898.67 ns | 73.221 ns | 57.166 ns |  1.03 |    0.05 |         - |          NA |
| Control          | Shuffled     | 4     | 1,850.36 ns | 81.036 ns | 63.267 ns |  1.00 |    0.05 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **Control**          | **Shuffled**     | **5**     | **1,838.68 ns** | **89.814 ns** | **70.121 ns** |  **1.00** |    **0.05** |         **-** |          **NA** |
| MergeWalk        | Shuffled     | 5     | 1,903.26 ns | 51.948 ns | 40.557 ns |  1.04 |    0.04 |         - |          NA |
| GuardedMergeWalk | Shuffled     | 5     | 1,849.82 ns | 71.209 ns | 55.595 ns |  1.01 |    0.05 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **GuardedMergeWalk** | **Shuffled**     | **6**     | **1,852.40 ns** | **59.072 ns** | **46.120 ns** |  **0.99** |    **0.03** |         **-** |          **NA** |
| MergeWalk        | Shuffled     | 6     | 1,940.43 ns | 74.228 ns | 57.952 ns |  1.03 |    0.04 |         - |          NA |
| Control          | Shuffled     | 6     | 1,881.02 ns | 61.263 ns | 47.830 ns |  1.00 |    0.03 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **Control**          | **Shuffled**     | **7**     | **1,880.03 ns** | **62.102 ns** | **48.485 ns** |  **1.00** |    **0.04** |         **-** |          **NA** |
| MergeWalk        | Shuffled     | 7     | 1,897.17 ns | 41.129 ns | 29.739 ns |  1.01 |    0.03 |         - |          NA |
| GuardedMergeWalk | Shuffled     | 7     | 1,817.93 ns | 61.984 ns | 48.393 ns |  0.97 |    0.04 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **GuardedMergeWalk** | **Shuffled**     | **8**     | **1,859.05 ns** | **43.315 ns** | **31.320 ns** |  **1.00** |    **0.03** |         **-** |          **NA** |
| MergeWalk        | Shuffled     | 8     | 1,905.22 ns | 59.342 ns | 46.331 ns |  1.02 |    0.03 |         - |          NA |
| Control          | Shuffled     | 8     | 1,868.01 ns | 52.505 ns | 40.993 ns |  1.00 |    0.03 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **Control**          | **Shuffled**     | **9**     | **1,846.84 ns** | **62.610 ns** | **45.271 ns** |  **1.00** |    **0.03** |         **-** |          **NA** |
| MergeWalk        | Shuffled     | 9     | 1,951.15 ns | 66.878 ns | 48.357 ns |  1.06 |    0.04 |         - |          NA |
| GuardedMergeWalk | Shuffled     | 9     | 1,797.20 ns | 37.450 ns | 29.239 ns |  0.97 |    0.03 |         - |          NA |
|                  |              |       |             |           |           |       |         |           |             |
| **GuardedMergeWalk** | **Shuffled**     | **10**    | **1,864.24 ns** | **74.376 ns** | **58.068 ns** |  **1.01** |    **0.04** |         **-** |          **NA** |
| MergeWalk        | Shuffled     | 10    | 1,927.74 ns | 73.468 ns | 57.359 ns |  1.04 |    0.04 |         - |          NA |
| Control          | Shuffled     | 10    | 1,853.10 ns | 70.559 ns | 55.088 ns |  1.00 |    0.04 |         - |          NA |
