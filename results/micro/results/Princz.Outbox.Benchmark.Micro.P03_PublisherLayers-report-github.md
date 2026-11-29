```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method                | LockPending | Round | Mean      | Error    | StdDev   | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|---------------------- |------------ |------ |----------:|---------:|---------:|------:|--------:|-------:|----------:|------------:|
| **Control**               | **False**       | **1**     |  **94.70 ns** | **0.550 ns** | **0.430 ns** |  **1.00** |    **0.01** | **0.0167** |     **280 B** |        **1.00** |
| ControlAgain          | False       | 1     |  92.22 ns | 0.473 ns | 0.313 ns |  0.97 |    0.01 | 0.0164 |     280 B |        1.00 |
| PromiseLayers         | False       | 1     | 103.22 ns | 0.413 ns | 0.322 ns |  1.09 |    0.01 |      - |         - |        0.00 |
| PromiseFlowingContext | False       | 1     | 109.80 ns | 0.345 ns | 0.269 ns |  1.16 |    0.01 |      - |         - |        0.00 |
| PromiseInnerLayer     | False       | 1     |  96.59 ns | 0.610 ns | 0.404 ns |  1.02 |    0.01 | 0.0123 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **PromiseInnerLayer**     | **False**       | **2**     |  **93.99 ns** | **0.762 ns** | **0.595 ns** |  **1.01** |    **0.01** | **0.0124** |     **210 B** |        **0.75** |
| PromiseFlowingContext | False       | 2     | 108.06 ns | 0.289 ns | 0.209 ns |  1.16 |    0.01 |      - |         - |        0.00 |
| PromiseLayers         | False       | 2     | 101.46 ns | 0.204 ns | 0.148 ns |  1.09 |    0.01 |      - |         - |        0.00 |
| ControlAgain          | False       | 2     |  96.78 ns | 0.647 ns | 0.468 ns |  1.04 |    0.01 | 0.0166 |     280 B |        1.00 |
| Control               | False       | 2     |  93.41 ns | 0.856 ns | 0.668 ns |  1.00 |    0.01 | 0.0164 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **Control**               | **False**       | **3**     |  **93.27 ns** | **0.613 ns** | **0.479 ns** |  **1.00** |    **0.01** | **0.0165** |     **280 B** |        **1.00** |
| ControlAgain          | False       | 3     |  90.63 ns | 0.601 ns | 0.469 ns |  0.97 |    0.01 | 0.0165 |     280 B |        1.00 |
| PromiseLayers         | False       | 3     | 100.09 ns | 0.228 ns | 0.178 ns |  1.07 |    0.01 |      - |         - |        0.00 |
| PromiseFlowingContext | False       | 3     | 111.02 ns | 0.397 ns | 0.310 ns |  1.19 |    0.01 |      - |         - |        0.00 |
| PromiseInnerLayer     | False       | 3     | 103.53 ns | 0.824 ns | 0.545 ns |  1.11 |    0.01 | 0.0124 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **PromiseInnerLayer**     | **False**       | **4**     |  **95.62 ns** | **0.609 ns** | **0.440 ns** |  **1.05** |    **0.01** | **0.0122** |     **210 B** |        **0.75** |
| PromiseFlowingContext | False       | 4     | 117.13 ns | 0.245 ns | 0.177 ns |  1.28 |    0.01 |      - |         - |        0.00 |
| PromiseLayers         | False       | 4     | 103.76 ns | 0.267 ns | 0.209 ns |  1.14 |    0.01 |      - |         - |        0.00 |
| ControlAgain          | False       | 4     |  91.89 ns | 0.455 ns | 0.355 ns |  1.01 |    0.01 | 0.0164 |     280 B |        1.00 |
| Control               | False       | 4     |  91.35 ns | 0.817 ns | 0.591 ns |  1.00 |    0.01 | 0.0166 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **Control**               | **False**       | **5**     | **103.91 ns** | **1.064 ns** | **0.831 ns** |  **1.00** |    **0.01** | **0.0165** |     **280 B** |        **1.00** |
| ControlAgain          | False       | 5     |  90.60 ns | 0.827 ns | 0.646 ns |  0.87 |    0.01 | 0.0165 |     280 B |        1.00 |
| PromiseLayers         | False       | 5     | 114.19 ns | 0.172 ns | 0.114 ns |  1.10 |    0.01 |      - |         - |        0.00 |
| PromiseFlowingContext | False       | 5     | 117.04 ns | 4.684 ns | 3.387 ns |  1.13 |    0.03 |      - |         - |        0.00 |
| PromiseInnerLayer     | False       | 5     |  99.02 ns | 1.073 ns | 0.776 ns |  0.95 |    0.01 | 0.0123 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **PromiseInnerLayer**     | **False**       | **6**     | **100.16 ns** | **0.314 ns** | **0.245 ns** |  **1.11** |    **0.01** | **0.0124** |     **210 B** |        **0.75** |
| PromiseFlowingContext | False       | 6     | 107.86 ns | 0.223 ns | 0.174 ns |  1.19 |    0.01 |      - |         - |        0.00 |
| PromiseLayers         | False       | 6     | 100.37 ns | 0.185 ns | 0.144 ns |  1.11 |    0.01 |      - |         - |        0.00 |
| ControlAgain          | False       | 6     |  91.74 ns | 0.871 ns | 0.680 ns |  1.02 |    0.01 | 0.0164 |     280 B |        1.00 |
| Control               | False       | 6     |  90.37 ns | 0.793 ns | 0.573 ns |  1.00 |    0.01 | 0.0164 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **Control**               | **False**       | **7**     |  **93.79 ns** | **0.557 ns** | **0.435 ns** |  **1.00** |    **0.01** | **0.0164** |     **280 B** |        **1.00** |
| ControlAgain          | False       | 7     |  92.91 ns | 0.606 ns | 0.438 ns |  0.99 |    0.01 | 0.0166 |     280 B |        1.00 |
| PromiseLayers         | False       | 7     | 101.51 ns | 0.208 ns | 0.162 ns |  1.08 |    0.01 |      - |         - |        0.00 |
| PromiseFlowingContext | False       | 7     | 111.76 ns | 0.259 ns | 0.202 ns |  1.19 |    0.01 |      - |         - |        0.00 |
| PromiseInnerLayer     | False       | 7     | 102.45 ns | 0.783 ns | 0.518 ns |  1.09 |    0.01 | 0.0123 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **PromiseInnerLayer**     | **False**       | **8**     | **100.56 ns** | **0.405 ns** | **0.316 ns** |  **1.01** |    **0.01** | **0.0124** |     **210 B** |        **0.75** |
| PromiseFlowingContext | False       | 8     | 109.04 ns | 0.360 ns | 0.281 ns |  1.10 |    0.01 |      - |         - |        0.00 |
| PromiseLayers         | False       | 8     | 101.98 ns | 0.187 ns | 0.146 ns |  1.03 |    0.01 |      - |         - |        0.00 |
| ControlAgain          | False       | 8     |  94.30 ns | 0.788 ns | 0.615 ns |  0.95 |    0.01 | 0.0164 |     280 B |        1.00 |
| Control               | False       | 8     |  99.27 ns | 1.078 ns | 0.842 ns |  1.00 |    0.01 | 0.0165 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **Control**               | **False**       | **9**     |  **94.41 ns** | **0.331 ns** | **0.219 ns** |  **1.00** |    **0.00** | **0.0166** |     **280 B** |        **1.00** |
| ControlAgain          | False       | 9     |  90.55 ns | 0.925 ns | 0.722 ns |  0.96 |    0.01 | 0.0166 |     280 B |        1.00 |
| PromiseLayers         | False       | 9     | 105.42 ns | 0.470 ns | 0.367 ns |  1.12 |    0.00 |      - |         - |        0.00 |
| PromiseFlowingContext | False       | 9     | 118.13 ns | 0.286 ns | 0.223 ns |  1.25 |    0.00 |      - |         - |        0.00 |
| PromiseInnerLayer     | False       | 9     |  99.37 ns | 0.443 ns | 0.346 ns |  1.05 |    0.00 | 0.0122 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **PromiseInnerLayer**     | **False**       | **10**    |  **95.96 ns** | **0.653 ns** | **0.432 ns** |  **0.95** |    **0.01** | **0.0125** |     **210 B** |        **0.75** |
| PromiseFlowingContext | False       | 10    | 107.80 ns | 0.314 ns | 0.227 ns |  1.07 |    0.01 |      - |         - |        0.00 |
| PromiseLayers         | False       | 10    | 101.74 ns | 0.220 ns | 0.145 ns |  1.01 |    0.01 |      - |         - |        0.00 |
| ControlAgain          | False       | 10    |  92.04 ns | 0.877 ns | 0.685 ns |  0.91 |    0.01 | 0.0167 |     280 B |        1.00 |
| Control               | False       | 10    | 101.02 ns | 0.817 ns | 0.638 ns |  1.00 |    0.01 | 0.0165 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **Control**               | **True**        | **1**     | **112.33 ns** | **1.968 ns** | **1.302 ns** |  **1.00** |    **0.02** | **0.0164** |     **280 B** |        **1.00** |
| ControlAgain          | True        | 1     | 111.43 ns | 0.806 ns | 0.583 ns |  0.99 |    0.01 | 0.0166 |     280 B |        1.00 |
| PromiseLayers         | True        | 1     | 133.62 ns | 0.209 ns | 0.163 ns |  1.19 |    0.01 |      - |         - |        0.00 |
| PromiseFlowingContext | True        | 1     | 125.14 ns | 0.406 ns | 0.317 ns |  1.11 |    0.01 |      - |         - |        0.00 |
| PromiseInnerLayer     | True        | 1     | 113.08 ns | 1.310 ns | 1.023 ns |  1.01 |    0.01 | 0.0121 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **PromiseInnerLayer**     | **True**        | **2**     | **112.13 ns** | **1.158 ns** | **0.766 ns** |  **0.99** |    **0.01** | **0.0125** |     **210 B** |        **0.75** |
| PromiseFlowingContext | True        | 2     | 140.89 ns | 0.432 ns | 0.338 ns |  1.24 |    0.01 |      - |         - |        0.00 |
| PromiseLayers         | True        | 2     | 120.29 ns | 0.260 ns | 0.203 ns |  1.06 |    0.01 |      - |         - |        0.00 |
| ControlAgain          | True        | 2     | 113.85 ns | 0.948 ns | 0.685 ns |  1.00 |    0.01 | 0.0166 |     280 B |        1.00 |
| Control               | True        | 2     | 113.63 ns | 0.916 ns | 0.662 ns |  1.00 |    0.01 | 0.0166 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **Control**               | **True**        | **3**     | **117.48 ns** | **0.888 ns** | **0.693 ns** |  **1.00** |    **0.01** | **0.0164** |     **280 B** |        **1.00** |
| ControlAgain          | True        | 3     | 118.82 ns | 0.629 ns | 0.491 ns |  1.01 |    0.01 | 0.0167 |     280 B |        1.00 |
| PromiseLayers         | True        | 3     | 117.40 ns | 0.370 ns | 0.289 ns |  1.00 |    0.01 |      - |         - |        0.00 |
| PromiseFlowingContext | True        | 3     | 129.09 ns | 0.463 ns | 0.361 ns |  1.10 |    0.01 |      - |         - |        0.00 |
| PromiseInnerLayer     | True        | 3     | 109.83 ns | 0.462 ns | 0.305 ns |  0.93 |    0.01 | 0.0122 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **PromiseInnerLayer**     | **True**        | **4**     | **108.53 ns** | **0.469 ns** | **0.366 ns** |  **0.95** |    **0.01** | **0.0125** |     **210 B** |        **0.75** |
| PromiseFlowingContext | True        | 4     | 134.88 ns | 0.837 ns | 0.654 ns |  1.18 |    0.01 |      - |         - |        0.00 |
| PromiseLayers         | True        | 4     | 123.52 ns | 0.148 ns | 0.098 ns |  1.08 |    0.01 |      - |         - |        0.00 |
| ControlAgain          | True        | 4     | 115.03 ns | 0.636 ns | 0.379 ns |  1.01 |    0.01 | 0.0164 |     280 B |        1.00 |
| Control               | True        | 4     | 114.17 ns | 1.554 ns | 1.213 ns |  1.00 |    0.01 | 0.0166 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **Control**               | **True**        | **5**     | **116.94 ns** | **1.439 ns** | **1.124 ns** |  **1.00** |    **0.01** | **0.0166** |     **280 B** |        **1.00** |
| ControlAgain          | True        | 5     | 114.15 ns | 0.885 ns | 0.640 ns |  0.98 |    0.01 | 0.0165 |     280 B |        1.00 |
| PromiseLayers         | True        | 5     | 115.55 ns | 0.665 ns | 0.519 ns |  0.99 |    0.01 |      - |         - |        0.00 |
| PromiseFlowingContext | True        | 5     | 129.42 ns | 0.446 ns | 0.348 ns |  1.11 |    0.01 |      - |         - |        0.00 |
| PromiseInnerLayer     | True        | 5     | 112.04 ns | 0.403 ns | 0.314 ns |  0.96 |    0.01 | 0.0125 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **PromiseInnerLayer**     | **True**        | **6**     | **109.25 ns** | **0.261 ns** | **0.189 ns** |  **0.95** |    **0.01** | **0.0122** |     **210 B** |        **0.75** |
| PromiseFlowingContext | True        | 6     | 132.07 ns | 0.263 ns | 0.190 ns |  1.15 |    0.01 |      - |         - |        0.00 |
| PromiseLayers         | True        | 6     | 118.97 ns | 0.319 ns | 0.249 ns |  1.03 |    0.01 |      - |         - |        0.00 |
| ControlAgain          | True        | 6     | 118.97 ns | 1.445 ns | 1.045 ns |  1.03 |    0.01 | 0.0164 |     280 B |        1.00 |
| Control               | True        | 6     | 114.99 ns | 0.918 ns | 0.717 ns |  1.00 |    0.01 | 0.0165 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **Control**               | **True**        | **7**     | **119.53 ns** | **2.118 ns** | **1.531 ns** |  **1.00** |    **0.02** | **0.0164** |     **280 B** |        **1.00** |
| ControlAgain          | True        | 7     | 115.32 ns | 1.436 ns | 1.121 ns |  0.96 |    0.01 | 0.0164 |     280 B |        1.00 |
| PromiseLayers         | True        | 7     | 130.71 ns | 0.371 ns | 0.290 ns |  1.09 |    0.01 |      - |         - |        0.00 |
| PromiseFlowingContext | True        | 7     | 129.70 ns | 0.520 ns | 0.406 ns |  1.09 |    0.01 |      - |         - |        0.00 |
| PromiseInnerLayer     | True        | 7     | 110.30 ns | 0.559 ns | 0.437 ns |  0.92 |    0.01 | 0.0124 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **PromiseInnerLayer**     | **True**        | **8**     | **108.73 ns** | **0.471 ns** | **0.368 ns** |  **0.95** |    **0.00** | **0.0122** |     **210 B** |        **0.75** |
| PromiseFlowingContext | True        | 8     | 129.30 ns | 0.432 ns | 0.337 ns |  1.13 |    0.00 |      - |         - |        0.00 |
| PromiseLayers         | True        | 8     | 130.78 ns | 0.322 ns | 0.251 ns |  1.15 |    0.00 |      - |         - |        0.00 |
| ControlAgain          | True        | 8     | 114.09 ns | 1.055 ns | 0.698 ns |  1.00 |    0.01 | 0.0164 |     280 B |        1.00 |
| Control               | True        | 8     | 114.07 ns | 0.495 ns | 0.358 ns |  1.00 |    0.00 | 0.0164 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **Control**               | **True**        | **9**     | **114.79 ns** | **1.158 ns** | **0.838 ns** |  **1.00** |    **0.01** | **0.0164** |     **280 B** |        **1.00** |
| ControlAgain          | True        | 9     | 113.78 ns | 0.947 ns | 0.739 ns |  0.99 |    0.01 | 0.0167 |     280 B |        1.00 |
| PromiseLayers         | True        | 9     | 117.59 ns | 0.341 ns | 0.267 ns |  1.02 |    0.01 |      - |         - |        0.00 |
| PromiseFlowingContext | True        | 9     | 127.97 ns | 0.316 ns | 0.246 ns |  1.11 |    0.01 |      - |         - |        0.00 |
| PromiseInnerLayer     | True        | 9     | 110.90 ns | 0.505 ns | 0.394 ns |  0.97 |    0.01 | 0.0121 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |         |        |           |             |
| **PromiseInnerLayer**     | **True**        | **10**    | **113.62 ns** | **1.258 ns** | **0.909 ns** |  **1.01** |    **0.01** | **0.0121** |     **210 B** |        **0.75** |
| PromiseFlowingContext | True        | 10    | 130.73 ns | 0.464 ns | 0.362 ns |  1.16 |    0.00 |      - |         - |        0.00 |
| PromiseLayers         | True        | 10    | 117.01 ns | 0.190 ns | 0.137 ns |  1.04 |    0.00 |      - |         - |        0.00 |
| ControlAgain          | True        | 10    | 115.70 ns | 1.591 ns | 1.242 ns |  1.03 |    0.01 | 0.0166 |     280 B |        1.00 |
| Control               | True        | 10    | 112.50 ns | 0.489 ns | 0.382 ns |  1.00 |    0.00 | 0.0165 |     280 B |        1.00 |
