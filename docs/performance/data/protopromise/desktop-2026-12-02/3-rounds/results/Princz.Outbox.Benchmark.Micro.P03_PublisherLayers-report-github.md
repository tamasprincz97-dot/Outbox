```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-HSDUAE : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  Affinity=000000010100000000000000  IterationCount=16  
IterationTime=200ms  LaunchCount=1  WarmupCount=8  

```
| Method                | LockPending | Round | Mean      | Error    | StdDev   | Ratio | Gen0   | Allocated | Alloc Ratio |
|---------------------- |------------ |------ |----------:|---------:|---------:|------:|-------:|----------:|------------:|
| **Control**               | **False**       | **1**     |  **92.52 ns** | **0.292 ns** | **0.287 ns** |  **1.00** | **0.0165** |     **280 B** |        **1.00** |
| ControlAgain          | False       | 1     | 103.27 ns | 0.296 ns | 0.277 ns |  1.12 | 0.0166 |     280 B |        1.00 |
| PromiseLayers         | False       | 1     | 104.62 ns | 0.251 ns | 0.247 ns |  1.13 |      - |         - |        0.00 |
| PromiseFlowingContext | False       | 1     | 113.33 ns | 0.307 ns | 0.272 ns |  1.23 |      - |         - |        0.00 |
| PromiseInnerLayer     | False       | 1     |  97.29 ns | 0.395 ns | 0.369 ns |  1.05 | 0.0121 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |        |           |             |
| **PromiseInnerLayer**     | **False**       | **2**     |  **95.98 ns** | **0.307 ns** | **0.287 ns** |  **1.04** | **0.0124** |     **210 B** |        **0.75** |
| PromiseFlowingContext | False       | 2     | 112.05 ns | 0.172 ns | 0.161 ns |  1.22 |      - |         - |        0.00 |
| PromiseLayers         | False       | 2     | 106.23 ns | 0.118 ns | 0.104 ns |  1.16 |      - |         - |        0.00 |
| ControlAgain          | False       | 2     |  93.59 ns | 0.412 ns | 0.386 ns |  1.02 | 0.0164 |     280 B |        1.00 |
| Control               | False       | 2     |  91.90 ns | 0.276 ns | 0.245 ns |  1.00 | 0.0165 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |        |           |             |
| **Control**               | **False**       | **3**     |  **94.44 ns** | **0.359 ns** | **0.353 ns** |  **1.00** | **0.0164** |     **280 B** |        **1.00** |
| ControlAgain          | False       | 3     |  92.78 ns | 0.435 ns | 0.428 ns |  0.98 | 0.0165 |     280 B |        1.00 |
| PromiseLayers         | False       | 3     | 104.87 ns | 0.165 ns | 0.155 ns |  1.11 |      - |         - |        0.00 |
| PromiseFlowingContext | False       | 3     | 113.03 ns | 0.199 ns | 0.176 ns |  1.20 |      - |         - |        0.00 |
| PromiseInnerLayer     | False       | 3     |  98.36 ns | 0.350 ns | 0.311 ns |  1.04 | 0.0122 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |        |           |             |
| **PromiseInnerLayer**     | **False**       | **4**     |  **98.82 ns** | **0.385 ns** | **0.378 ns** |  **1.05** | **0.0122** |     **210 B** |        **0.75** |
| PromiseFlowingContext | False       | 4     | 111.44 ns | 0.213 ns | 0.199 ns |  1.19 |      - |         - |        0.00 |
| PromiseLayers         | False       | 4     | 109.26 ns | 0.313 ns | 0.293 ns |  1.16 |      - |         - |        0.00 |
| ControlAgain          | False       | 4     |  95.02 ns | 0.372 ns | 0.348 ns |  1.01 | 0.0166 |     280 B |        1.00 |
| Control               | False       | 4     |  93.83 ns | 0.460 ns | 0.408 ns |  1.00 | 0.0164 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |        |           |             |
| **Control**               | **False**       | **5**     |  **95.50 ns** | **0.423 ns** | **0.395 ns** |  **1.00** | **0.0166** |     **280 B** |        **1.00** |
| ControlAgain          | False       | 5     |  95.85 ns | 0.359 ns | 0.336 ns |  1.00 | 0.0167 |     280 B |        1.00 |
| PromiseLayers         | False       | 5     | 114.09 ns | 0.154 ns | 0.137 ns |  1.19 |      - |         - |        0.00 |
| PromiseFlowingContext | False       | 5     | 110.61 ns | 0.158 ns | 0.148 ns |  1.16 |      - |         - |        0.00 |
| PromiseInnerLayer     | False       | 5     | 100.33 ns | 0.293 ns | 0.260 ns |  1.05 | 0.0124 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |        |           |             |
| **PromiseInnerLayer**     | **False**       | **6**     |  **96.82 ns** | **0.439 ns** | **0.410 ns** |  **1.03** | **0.0122** |     **210 B** |        **0.75** |
| PromiseFlowingContext | False       | 6     | 113.08 ns | 0.391 ns | 0.384 ns |  1.21 |      - |         - |        0.00 |
| PromiseLayers         | False       | 6     | 106.56 ns | 0.164 ns | 0.154 ns |  1.14 |      - |         - |        0.00 |
| ControlAgain          | False       | 6     |  95.71 ns | 0.402 ns | 0.394 ns |  1.02 | 0.0166 |     280 B |        1.00 |
| Control               | False       | 6     |  93.82 ns | 0.496 ns | 0.464 ns |  1.00 | 0.0163 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |        |           |             |
| **Control**               | **False**       | **7**     |  **97.27 ns** | **0.462 ns** | **0.453 ns** |  **1.00** | **0.0165** |     **280 B** |        **1.00** |
| ControlAgain          | False       | 7     |  93.07 ns | 0.491 ns | 0.459 ns |  0.96 | 0.0166 |     280 B |        1.00 |
| PromiseLayers         | False       | 7     | 104.85 ns | 0.130 ns | 0.115 ns |  1.08 |      - |         - |        0.00 |
| PromiseFlowingContext | False       | 7     | 112.75 ns | 0.205 ns | 0.192 ns |  1.16 |      - |         - |        0.00 |
| PromiseInnerLayer     | False       | 7     |  99.29 ns | 0.734 ns | 0.613 ns |  1.02 | 0.0123 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |        |           |             |
| **PromiseInnerLayer**     | **False**       | **8**     |  **96.53 ns** | **0.448 ns** | **0.419 ns** |  **1.00** | **0.0125** |     **210 B** |        **0.75** |
| PromiseFlowingContext | False       | 8     | 113.17 ns | 0.186 ns | 0.165 ns |  1.18 |      - |         - |        0.00 |
| PromiseLayers         | False       | 8     | 108.08 ns | 0.129 ns | 0.114 ns |  1.12 |      - |         - |        0.00 |
| ControlAgain          | False       | 8     |  98.70 ns | 0.371 ns | 0.347 ns |  1.03 | 0.0166 |     280 B |        1.00 |
| Control               | False       | 8     |  96.24 ns | 0.480 ns | 0.426 ns |  1.00 | 0.0167 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |        |           |             |
| **Control**               | **False**       | **9**     |  **92.82 ns** | **0.413 ns** | **0.366 ns** |  **1.00** | **0.0165** |     **280 B** |        **1.00** |
| ControlAgain          | False       | 9     |  94.74 ns | 0.447 ns | 0.439 ns |  1.02 | 0.0164 |     280 B |        1.00 |
| PromiseLayers         | False       | 9     | 104.55 ns | 0.206 ns | 0.193 ns |  1.13 |      - |         - |        0.00 |
| PromiseFlowingContext | False       | 9     | 126.06 ns | 0.480 ns | 0.449 ns |  1.36 |      - |         - |        0.00 |
| PromiseInnerLayer     | False       | 9     |  95.86 ns | 0.432 ns | 0.405 ns |  1.03 | 0.0123 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |        |           |             |
| **PromiseInnerLayer**     | **False**       | **10**    |  **98.00 ns** | **0.350 ns** | **0.293 ns** |  **1.03** | **0.0122** |     **210 B** |        **0.75** |
| PromiseFlowingContext | False       | 10    | 112.36 ns | 0.306 ns | 0.300 ns |  1.18 |      - |         - |        0.00 |
| PromiseLayers         | False       | 10    | 104.59 ns | 0.202 ns | 0.189 ns |  1.10 |      - |         - |        0.00 |
| ControlAgain          | False       | 10    |  94.49 ns | 0.271 ns | 0.240 ns |  0.99 | 0.0164 |     280 B |        1.00 |
| Control               | False       | 10    |  95.47 ns | 0.458 ns | 0.406 ns |  1.00 | 0.0167 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |        |           |             |
| **Control**               | **True**        | **1**     | **116.21 ns** | **0.466 ns** | **0.413 ns** |  **1.00** | **0.0167** |     **280 B** |        **1.00** |
| ControlAgain          | True        | 1     | 119.72 ns | 0.540 ns | 0.530 ns |  1.03 | 0.0166 |     280 B |        1.00 |
| PromiseLayers         | True        | 1     | 119.37 ns | 0.240 ns | 0.236 ns |  1.03 |      - |         - |        0.00 |
| PromiseFlowingContext | True        | 1     | 142.85 ns | 0.258 ns | 0.253 ns |  1.23 |      - |         - |        0.00 |
| PromiseInnerLayer     | True        | 1     | 113.34 ns | 0.243 ns | 0.215 ns |  0.98 | 0.0123 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |        |           |             |
| **PromiseInnerLayer**     | **True**        | **2**     | **120.10 ns** | **0.447 ns** | **0.418 ns** |  **0.98** | **0.0120** |     **210 B** |        **0.75** |
| PromiseFlowingContext | True        | 2     | 129.76 ns | 0.330 ns | 0.309 ns |  1.06 |      - |         - |        0.00 |
| PromiseLayers         | True        | 2     | 121.26 ns | 0.172 ns | 0.160 ns |  0.99 |      - |         - |        0.00 |
| ControlAgain          | True        | 2     | 115.81 ns | 0.365 ns | 0.342 ns |  0.94 | 0.0167 |     280 B |        1.00 |
| Control               | True        | 2     | 122.78 ns | 0.644 ns | 0.633 ns |  1.00 | 0.0165 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |        |           |             |
| **Control**               | **True**        | **3**     | **121.83 ns** | **0.420 ns** | **0.393 ns** |  **1.00** | **0.0163** |     **280 B** |        **1.00** |
| ControlAgain          | True        | 3     | 117.91 ns | 0.847 ns | 0.832 ns |  0.97 | 0.0164 |     280 B |        1.00 |
| PromiseLayers         | True        | 3     | 119.79 ns | 0.296 ns | 0.291 ns |  0.98 |      - |         - |        0.00 |
| PromiseFlowingContext | True        | 3     | 133.32 ns | 0.334 ns | 0.328 ns |  1.09 |      - |         - |        0.00 |
| PromiseInnerLayer     | True        | 3     | 115.09 ns | 0.284 ns | 0.266 ns |  0.94 | 0.0121 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |        |           |             |
| **PromiseInnerLayer**     | **True**        | **4**     | **128.30 ns** | **0.380 ns** | **0.355 ns** |  **1.04** | **0.0121** |     **210 B** |        **0.75** |
| PromiseFlowingContext | True        | 4     | 134.96 ns | 0.386 ns | 0.361 ns |  1.09 |      - |         - |        0.00 |
| PromiseLayers         | True        | 4     | 121.88 ns | 0.175 ns | 0.146 ns |  0.99 |      - |         - |        0.00 |
| ControlAgain          | True        | 4     | 115.59 ns | 0.545 ns | 0.510 ns |  0.94 | 0.0167 |     280 B |        1.00 |
| Control               | True        | 4     | 123.29 ns | 0.375 ns | 0.351 ns |  1.00 | 0.0165 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |        |           |             |
| **Control**               | **True**        | **5**     | **119.47 ns** | **0.458 ns** | **0.450 ns** |  **1.00** | **0.0166** |     **280 B** |        **1.00** |
| ControlAgain          | True        | 5     | 118.71 ns | 0.420 ns | 0.372 ns |  0.99 | 0.0166 |     280 B |        1.00 |
| PromiseLayers         | True        | 5     | 120.60 ns | 0.384 ns | 0.341 ns |  1.01 |      - |         - |        0.00 |
| PromiseFlowingContext | True        | 5     | 155.78 ns | 0.316 ns | 0.311 ns |  1.30 |      - |         - |        0.00 |
| PromiseInnerLayer     | True        | 5     | 116.66 ns | 0.167 ns | 0.164 ns |  0.98 | 0.0121 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |        |           |             |
| **PromiseInnerLayer**     | **True**        | **6**     | **115.13 ns** | **0.566 ns** | **0.529 ns** |  **0.96** | **0.0121** |     **210 B** |        **0.75** |
| PromiseFlowingContext | True        | 6     | 134.08 ns | 0.414 ns | 0.387 ns |  1.12 |      - |         - |        0.00 |
| PromiseLayers         | True        | 6     | 119.46 ns | 0.266 ns | 0.249 ns |  0.99 |      - |         - |        0.00 |
| ControlAgain          | True        | 6     | 118.90 ns | 0.430 ns | 0.403 ns |  0.99 | 0.0166 |     280 B |        1.00 |
| Control               | True        | 6     | 120.08 ns | 0.433 ns | 0.425 ns |  1.00 | 0.0166 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |        |           |             |
| **Control**               | **True**        | **7**     | **114.66 ns** | **0.517 ns** | **0.483 ns** |  **1.00** | **0.0164** |     **280 B** |        **1.00** |
| ControlAgain          | True        | 7     | 119.85 ns | 0.642 ns | 0.630 ns |  1.05 | 0.0166 |     280 B |        1.00 |
| PromiseLayers         | True        | 7     | 122.18 ns | 0.264 ns | 0.234 ns |  1.07 |      - |         - |        0.00 |
| PromiseFlowingContext | True        | 7     | 144.16 ns | 0.323 ns | 0.302 ns |  1.26 |      - |         - |        0.00 |
| PromiseInnerLayer     | True        | 7     | 112.52 ns | 0.461 ns | 0.453 ns |  0.98 | 0.0124 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |        |           |             |
| **PromiseInnerLayer**     | **True**        | **8**     | **111.75 ns** | **0.496 ns** | **0.487 ns** |  **0.92** | **0.0122** |     **210 B** |        **0.75** |
| PromiseFlowingContext | True        | 8     | 138.40 ns | 0.299 ns | 0.293 ns |  1.14 |      - |         - |        0.00 |
| PromiseLayers         | True        | 8     | 121.13 ns | 0.223 ns | 0.209 ns |  1.00 |      - |         - |        0.00 |
| ControlAgain          | True        | 8     | 116.78 ns | 0.766 ns | 0.679 ns |  0.96 | 0.0163 |     280 B |        1.00 |
| Control               | True        | 8     | 121.39 ns | 0.487 ns | 0.478 ns |  1.00 | 0.0163 |     280 B |        1.00 |
|                       |             |       |           |          |          |       |        |           |             |
| **Control**               | **True**        | **9**     | **118.89 ns** | **0.494 ns** | **0.462 ns** |  **1.00** | **0.0166** |     **280 B** |        **1.00** |
| ControlAgain          | True        | 9     | 124.03 ns | 0.426 ns | 0.418 ns |  1.04 | 0.0166 |     280 B |        1.00 |
| PromiseLayers         | True        | 9     | 121.28 ns | 0.237 ns | 0.222 ns |  1.02 |      - |         - |        0.00 |
| PromiseFlowingContext | True        | 9     | 132.74 ns | 0.231 ns | 0.204 ns |  1.12 |      - |         - |        0.00 |
| PromiseInnerLayer     | True        | 9     | 112.97 ns | 0.357 ns | 0.316 ns |  0.95 | 0.0123 |     210 B |        0.75 |
|                       |             |       |           |          |          |       |        |           |             |
| **PromiseInnerLayer**     | **True**        | **10**    | **134.42 ns** | **0.296 ns** | **0.291 ns** |  **1.15** | **0.0121** |     **210 B** |        **0.75** |
| PromiseFlowingContext | True        | 10    | 134.01 ns | 0.302 ns | 0.283 ns |  1.14 |      - |         - |        0.00 |
| PromiseLayers         | True        | 10    | 126.04 ns | 0.220 ns | 0.206 ns |  1.07 |      - |         - |        0.00 |
| ControlAgain          | True        | 10    | 119.04 ns | 0.630 ns | 0.589 ns |  1.02 | 0.0166 |     280 B |        1.00 |
| Control               | True        | 10    | 117.26 ns | 0.471 ns | 0.441 ns |  1.00 | 0.0164 |     280 B |        1.00 |
