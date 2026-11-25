```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
Intel Xeon Processor 2.10GHz, 1 CPU, 4 logical and 4 physical cores
.NET SDK 10.0.404
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method                | InFlight | Pending | Round | Mean      | Error     | StdDev    | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|---------------------- |--------- |-------- |------ |----------:|----------:|----------:|------:|--------:|-------:|----------:|------------:|
| **Control**               | **1**        | **False**   | **1**     |  **40.72 ns** |  **5.868 ns** |  **4.582 ns** |  **1.01** |    **0.16** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | False   | 1     |  41.83 ns |  6.684 ns |  5.219 ns |  1.04 |    0.17 |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 1     |  46.71 ns |  8.098 ns |  6.323 ns |  1.16 |    0.20 |      - |         - |          NA |
| PlainTask             | 1        | False   | 1     |  33.73 ns |  4.888 ns |  3.816 ns |  0.84 |    0.13 |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 1     |  38.19 ns |  3.728 ns |  2.910 ns |  0.95 |    0.13 |      - |         - |          NA |
| PromiseFlowingContext | 1        | False   | 1     |  39.24 ns |  5.947 ns |  4.643 ns |  0.98 |    0.16 |      - |         - |          NA |
| PromiseAsValueTask    | 1        | False   | 1     |  35.22 ns |  3.754 ns |  2.715 ns |  0.88 |    0.12 |      - |         - |          NA |
|                       |          |         |       |           |           |           |       |         |        |           |             |
| **PromiseAsValueTask**    | **1**        | **False**   | **2**     |  **37.98 ns** |  **6.289 ns** |  **4.910 ns** |  **0.99** |    **0.22** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | False   | 2     |  38.85 ns |  6.645 ns |  5.188 ns |  1.01 |    0.23 |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 2     |  34.08 ns |  1.812 ns |  1.310 ns |  0.89 |    0.16 |      - |         - |          NA |
| PlainTask             | 1        | False   | 2     |  40.95 ns |  6.687 ns |  5.221 ns |  1.06 |    0.23 |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 2     |  44.48 ns | 11.511 ns |  8.987 ns |  1.16 |    0.31 |      - |         - |          NA |
| ControlAgain          | 1        | False   | 2     |  36.31 ns |  3.891 ns |  3.038 ns |  0.94 |    0.19 |      - |         - |          NA |
| Control               | 1        | False   | 2     |  40.18 ns | 13.949 ns | 10.086 ns |  1.04 |    0.32 |      - |         - |          NA |
|                       |          |         |       |           |           |           |       |         |        |           |             |
| **Control**               | **1**        | **False**   | **3**     |  **36.04 ns** |  **3.355 ns** |  **2.219 ns** |  **1.00** |    **0.08** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | False   | 3     |  38.12 ns |  5.274 ns |  4.118 ns |  1.06 |    0.13 |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 3     |  38.31 ns |  4.888 ns |  3.233 ns |  1.07 |    0.11 |      - |         - |          NA |
| PlainTask             | 1        | False   | 3     |  32.37 ns |  8.553 ns |  6.677 ns |  0.90 |    0.19 |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 3     |  35.60 ns |  1.108 ns |  0.865 ns |  0.99 |    0.06 |      - |         - |          NA |
| PromiseFlowingContext | 1        | False   | 3     |  35.63 ns |  5.018 ns |  3.628 ns |  0.99 |    0.11 |      - |         - |          NA |
| PromiseAsValueTask    | 1        | False   | 3     |  36.40 ns |  4.000 ns |  3.123 ns |  1.01 |    0.10 |      - |         - |          NA |
|                       |          |         |       |           |           |           |       |         |        |           |             |
| **Control**               | **1**        | **True**    | **1**     |  **89.82 ns** |  **9.018 ns** |  **5.965 ns** |  **1.00** |    **0.09** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | True    | 1     |  93.15 ns | 11.202 ns |  8.100 ns |  1.04 |    0.11 |      - |         - |          NA |
| DefaultValueTask      | 1        | True    | 1     | 126.16 ns | 10.564 ns |  7.638 ns |  1.41 |    0.12 | 0.0010 |     152 B |          NA |
| PlainTask             | 1        | True    | 1     | 157.00 ns | 23.292 ns | 18.185 ns |  1.75 |    0.22 | 0.0006 |     152 B |          NA |
| AsyncPromise          | 1        | True    | 1     | 123.89 ns | 19.159 ns | 14.958 ns |  1.38 |    0.18 |      - |         - |          NA |
| PromiseFlowingContext | 1        | True    | 1     | 106.08 ns | 16.589 ns | 12.951 ns |  1.19 |    0.16 |      - |         - |          NA |
| PromiseAsValueTask    | 1        | True    | 1     | 119.09 ns | 12.610 ns |  9.118 ns |  1.33 |    0.13 |      - |         - |          NA |
|                       |          |         |       |           |           |           |       |         |        |           |             |
| **PromiseAsValueTask**    | **1**        | **True**    | **2**     | **114.88 ns** |  **2.198 ns** |  **1.716 ns** |  **1.01** |    **0.14** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | True    | 2     | 103.37 ns |  9.982 ns |  7.218 ns |  0.91 |    0.14 |      - |         - |          NA |
| AsyncPromise          | 1        | True    | 2     |  97.80 ns | 13.275 ns | 10.364 ns |  0.86 |    0.15 |      - |         - |          NA |
| PlainTask             | 1        | True    | 2     | 124.91 ns | 29.472 ns | 21.310 ns |  1.10 |    0.24 | 0.0010 |     152 B |          NA |
| DefaultValueTask      | 1        | True    | 2     | 129.02 ns |  9.595 ns |  6.346 ns |  1.13 |    0.17 | 0.0010 |     152 B |          NA |
| ControlAgain          | 1        | True    | 2     | 101.83 ns | 30.232 ns | 23.603 ns |  0.89 |    0.24 |      - |         - |          NA |
| Control               | 1        | True    | 2     | 116.31 ns | 21.483 ns | 16.772 ns |  1.02 |    0.20 |      - |         - |          NA |
|                       |          |         |       |           |           |           |       |         |        |           |             |
| **Control**               | **1**        | **True**    | **3**     |  **92.96 ns** |  **7.471 ns** |  **5.402 ns** |  **1.00** |    **0.08** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | True    | 3     | 118.10 ns |  0.739 ns |  0.489 ns |  1.27 |    0.07 |      - |         - |          NA |
| DefaultValueTask      | 1        | True    | 3     | 136.50 ns | 14.096 ns | 11.005 ns |  1.47 |    0.14 | 0.0006 |     152 B |          NA |
| PlainTask             | 1        | True    | 3     | 137.86 ns | 16.491 ns | 12.875 ns |  1.49 |    0.16 | 0.0010 |     152 B |          NA |
| AsyncPromise          | 1        | True    | 3     |  87.82 ns | 12.230 ns |  9.548 ns |  0.95 |    0.11 |      - |         - |          NA |
| PromiseFlowingContext | 1        | True    | 3     | 124.21 ns | 19.357 ns | 15.112 ns |  1.34 |    0.17 |      - |         - |          NA |
| PromiseAsValueTask    | 1        | True    | 3     | 134.06 ns | 26.607 ns | 20.773 ns |  1.45 |    0.23 |      - |         - |          NA |
|                       |          |         |       |           |           |           |       |         |        |           |             |
| **Control**               | **16**       | **False**   | **1**     |  **32.57 ns** |  **4.127 ns** |  **3.222 ns** |  **1.01** |    **0.15** |      **-** |         **-** |          **NA** |
| ControlAgain          | 16       | False   | 1     |  32.03 ns |  5.820 ns |  4.544 ns |  0.99 |    0.18 |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 1     |  38.02 ns |  3.792 ns |  2.508 ns |  1.18 |    0.16 |      - |         - |          NA |
| PlainTask             | 16       | False   | 1     |  35.72 ns |  9.227 ns |  7.204 ns |  1.11 |    0.25 |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 1     |  27.76 ns |  2.737 ns |  1.810 ns |  0.86 |    0.11 |      - |         - |          NA |
| PromiseFlowingContext | 16       | False   | 1     |  38.71 ns |  7.029 ns |  5.488 ns |  1.20 |    0.22 |      - |         - |          NA |
| PromiseAsValueTask    | 16       | False   | 1     |  30.82 ns |  4.564 ns |  3.564 ns |  0.96 |    0.15 |      - |         - |          NA |
|                       |          |         |       |           |           |           |       |         |        |           |             |
| **PromiseAsValueTask**    | **16**       | **False**   | **2**     |  **26.38 ns** |  **1.902 ns** |  **1.376 ns** |  **0.68** |    **0.06** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 16       | False   | 2     |  32.89 ns |  4.582 ns |  3.577 ns |  0.85 |    0.11 |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 2     |  31.61 ns |  5.364 ns |  4.188 ns |  0.82 |    0.12 |      - |         - |          NA |
| PlainTask             | 16       | False   | 2     |  37.28 ns |  9.721 ns |  7.589 ns |  0.96 |    0.20 |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 2     |  33.61 ns |  5.555 ns |  4.337 ns |  0.87 |    0.12 |      - |         - |          NA |
| ControlAgain          | 16       | False   | 2     |  33.32 ns |  6.019 ns |  4.699 ns |  0.86 |    0.13 |      - |         - |          NA |
| Control               | 16       | False   | 2     |  38.82 ns |  3.603 ns |  2.813 ns |  1.00 |    0.10 |      - |         - |          NA |
|                       |          |         |       |           |           |           |       |         |        |           |             |
| **Control**               | **16**       | **False**   | **3**     |  **30.81 ns** |  **3.782 ns** |  **2.952 ns** |  **1.01** |    **0.14** |      **-** |         **-** |          **NA** |
| ControlAgain          | 16       | False   | 3     |  29.48 ns |  2.425 ns |  1.754 ns |  0.97 |    0.11 |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 3     |  36.97 ns |  4.745 ns |  3.704 ns |  1.21 |    0.17 |      - |         - |          NA |
| PlainTask             | 16       | False   | 3     |  43.03 ns |  9.002 ns |  7.028 ns |  1.41 |    0.26 |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 3     |  32.04 ns |  4.926 ns |  3.846 ns |  1.05 |    0.16 |      - |         - |          NA |
| PromiseFlowingContext | 16       | False   | 3     |  30.55 ns |  3.638 ns |  2.840 ns |  1.00 |    0.14 |      - |         - |          NA |
| PromiseAsValueTask    | 16       | False   | 3     |  27.18 ns |  0.938 ns |  0.678 ns |  0.89 |    0.09 |      - |         - |          NA |
|                       |          |         |       |           |           |           |       |         |        |           |             |
| **Control**               | **16**       | **True**    | **1**     | **155.53 ns** | **32.742 ns** | **25.563 ns** |  **1.03** |    **0.24** | **0.0007** |     **133 B** |        **1.00** |
| ControlAgain          | 16       | True    | 1     | 141.76 ns | 27.674 ns | 21.606 ns |  0.94 |    0.21 | 0.0007 |     133 B |        1.00 |
| DefaultValueTask      | 16       | True    | 1     | 153.76 ns | 26.371 ns | 20.588 ns |  1.01 |    0.21 | 0.0010 |     152 B |        1.14 |
| PlainTask             | 16       | True    | 1     | 135.13 ns | 29.534 ns | 23.058 ns |  0.89 |    0.21 | 0.0006 |     152 B |        1.14 |
| AsyncPromise          | 16       | True    | 1     | 101.53 ns | 17.698 ns | 13.817 ns |  0.67 |    0.14 |      - |         - |        0.00 |
| PromiseFlowingContext | 16       | True    | 1     | 133.14 ns | 19.793 ns | 15.453 ns |  0.88 |    0.18 |      - |         - |        0.00 |
| PromiseAsValueTask    | 16       | True    | 1     | 119.47 ns | 15.139 ns | 11.820 ns |  0.79 |    0.15 |      - |         - |        0.00 |
|                       |          |         |       |           |           |           |       |         |        |           |             |
| **PromiseAsValueTask**    | **16**       | **True**    | **2**     | **120.16 ns** | **20.914 ns** | **16.328 ns** |  **0.94** |    **0.19** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 16       | True    | 2     | 128.58 ns | 16.417 ns | 12.818 ns |  1.01 |    0.18 |      - |         - |        0.00 |
| AsyncPromise          | 16       | True    | 2     | 102.19 ns | 11.304 ns |  8.826 ns |  0.80 |    0.14 |      - |         - |        0.00 |
| PlainTask             | 16       | True    | 2     | 156.59 ns | 16.548 ns | 12.919 ns |  1.23 |    0.22 | 0.0007 |     152 B |        1.14 |
| DefaultValueTask      | 16       | True    | 2     | 143.79 ns | 24.862 ns | 19.411 ns |  1.13 |    0.23 | 0.0010 |     152 B |        1.14 |
| ControlAgain          | 16       | True    | 2     | 146.94 ns | 24.602 ns | 19.208 ns |  1.15 |    0.23 | 0.0005 |     133 B |        1.00 |
| Control               | 16       | True    | 2     | 130.42 ns | 25.779 ns | 20.127 ns |  1.02 |    0.22 | 0.0005 |     133 B |        1.00 |
|                       |          |         |       |           |           |           |       |         |        |           |             |
| **Control**               | **16**       | **True**    | **3**     | **126.96 ns** | **11.133 ns** |  **8.050 ns** |  **1.00** |    **0.08** | **0.0010** |     **133 B** |        **1.00** |
| ControlAgain          | 16       | True    | 3     | 141.96 ns | 13.024 ns | 10.168 ns |  1.12 |    0.10 | 0.0006 |     133 B |        1.00 |
| DefaultValueTask      | 16       | True    | 3     | 147.80 ns | 17.341 ns | 13.539 ns |  1.17 |    0.12 | 0.0010 |     152 B |        1.14 |
| PlainTask             | 16       | True    | 3     | 132.05 ns | 12.746 ns |  9.216 ns |  1.04 |    0.09 |      - |     152 B |        1.14 |
| AsyncPromise          | 16       | True    | 3     | 100.31 ns | 13.808 ns | 10.780 ns |  0.79 |    0.09 |      - |         - |        0.00 |
| PromiseFlowingContext | 16       | True    | 3     |  93.82 ns |  9.439 ns |  6.825 ns |  0.74 |    0.07 |      - |         - |        0.00 |
| PromiseAsValueTask    | 16       | True    | 3     | 157.55 ns | 14.534 ns | 11.347 ns |  1.25 |    0.11 |      - |         - |        0.00 |
|                       |          |         |       |           |           |           |       |         |        |           |             |
| **Control**               | **64**       | **False**   | **1**     |  **34.72 ns** |  **4.405 ns** |  **3.439 ns** |  **1.01** |    **0.14** |      **-** |         **-** |          **NA** |
| ControlAgain          | 64       | False   | 1     |  35.95 ns |  7.114 ns |  5.554 ns |  1.05 |    0.19 |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 1     |  35.92 ns |  5.119 ns |  3.996 ns |  1.05 |    0.16 |      - |         - |          NA |
| PlainTask             | 64       | False   | 1     |  32.45 ns |  6.193 ns |  4.478 ns |  0.94 |    0.16 |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 1     |  31.31 ns |  4.138 ns |  3.230 ns |  0.91 |    0.13 |      - |         - |          NA |
| PromiseFlowingContext | 64       | False   | 1     |  33.85 ns |  4.298 ns |  3.355 ns |  0.98 |    0.14 |      - |         - |          NA |
| PromiseAsValueTask    | 64       | False   | 1     |  31.70 ns |  3.203 ns |  2.501 ns |  0.92 |    0.12 |      - |         - |          NA |
|                       |          |         |       |           |           |           |       |         |        |           |             |
| **PromiseAsValueTask**    | **64**       | **False**   | **2**     |  **45.91 ns** |  **4.279 ns** |  **3.341 ns** |  **1.50** |    **0.16** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 64       | False   | 2     |  40.08 ns |  2.128 ns |  1.661 ns |  1.31 |    0.12 |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 2     |  28.89 ns |  2.748 ns |  2.145 ns |  0.94 |    0.10 |      - |         - |          NA |
| PlainTask             | 64       | False   | 2     |  42.28 ns |  6.518 ns |  5.089 ns |  1.38 |    0.19 |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 2     |  36.38 ns |  5.838 ns |  4.558 ns |  1.19 |    0.17 |      - |         - |          NA |
| ControlAgain          | 64       | False   | 2     |  31.77 ns |  3.542 ns |  2.765 ns |  1.04 |    0.12 |      - |         - |          NA |
| Control               | 64       | False   | 2     |  30.87 ns |  3.310 ns |  2.585 ns |  1.01 |    0.11 |      - |         - |          NA |
|                       |          |         |       |           |           |           |       |         |        |           |             |
| **Control**               | **64**       | **False**   | **3**     |  **34.88 ns** |  **4.198 ns** |  **3.277 ns** |  **1.01** |    **0.14** |      **-** |         **-** |          **NA** |
| ControlAgain          | 64       | False   | 3     |  28.63 ns |  1.092 ns |  0.790 ns |  0.83 |    0.09 |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 3     |  31.31 ns |  5.379 ns |  4.200 ns |  0.91 |    0.15 |      - |         - |          NA |
| PlainTask             | 64       | False   | 3     |  37.73 ns |  7.284 ns |  5.687 ns |  1.09 |    0.19 |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 3     |  33.35 ns |  4.608 ns |  3.597 ns |  0.96 |    0.14 |      - |         - |          NA |
| PromiseFlowingContext | 64       | False   | 3     |  30.45 ns |  6.249 ns |  4.879 ns |  0.88 |    0.16 |      - |         - |          NA |
| PromiseAsValueTask    | 64       | False   | 3     |  30.23 ns |  4.629 ns |  3.614 ns |  0.87 |    0.13 |      - |         - |          NA |
|                       |          |         |       |           |           |           |       |         |        |           |             |
| **Control**               | **64**       | **True**    | **1**     | **151.76 ns** | **19.494 ns** | **15.220 ns** |  **1.01** |    **0.14** | **0.0009** |     **147 B** |        **1.00** |
| ControlAgain          | 64       | True    | 1     | 137.94 ns | 20.380 ns | 15.912 ns |  0.92 |    0.14 | 0.0010 |     147 B |        1.00 |
| DefaultValueTask      | 64       | True    | 1     | 127.70 ns | 12.583 ns |  8.323 ns |  0.85 |    0.10 | 0.0006 |     152 B |        1.03 |
| PlainTask             | 64       | True    | 1     | 126.94 ns |  1.931 ns |  1.277 ns |  0.84 |    0.09 | 0.0007 |     152 B |        1.03 |
| AsyncPromise          | 64       | True    | 1     | 104.07 ns | 18.881 ns | 14.741 ns |  0.69 |    0.12 |      - |         - |        0.00 |
| PromiseFlowingContext | 64       | True    | 1     | 118.99 ns | 20.909 ns | 16.324 ns |  0.79 |    0.13 |      - |         - |        0.00 |
| PromiseAsValueTask    | 64       | True    | 1     | 153.56 ns | 45.266 ns | 35.341 ns |  1.02 |    0.25 |      - |         - |        0.00 |
|                       |          |         |       |           |           |           |       |         |        |           |             |
| **PromiseAsValueTask**    | **64**       | **True**    | **2**     | **114.78 ns** |  **6.142 ns** |  **3.655 ns** |  **0.95** |    **0.05** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 64       | True    | 2     | 114.87 ns | 20.636 ns | 16.111 ns |  0.95 |    0.13 |      - |         - |        0.00 |
| AsyncPromise          | 64       | True    | 2     | 101.31 ns | 15.756 ns | 12.301 ns |  0.84 |    0.10 |      - |         - |        0.00 |
| PlainTask             | 64       | True    | 2     | 156.44 ns | 37.530 ns | 29.301 ns |  1.30 |    0.24 |      - |     152 B |        1.03 |
| DefaultValueTask      | 64       | True    | 2     | 139.49 ns | 17.665 ns | 13.792 ns |  1.16 |    0.12 | 0.0009 |     152 B |        1.03 |
| ControlAgain          | 64       | True    | 2     | 142.37 ns | 20.575 ns | 16.064 ns |  1.18 |    0.14 | 0.0007 |     147 B |        1.00 |
| Control               | 64       | True    | 2     | 120.89 ns |  7.939 ns |  5.251 ns |  1.00 |    0.06 | 0.0006 |     147 B |        1.00 |
|                       |          |         |       |           |           |           |       |         |        |           |             |
| **Control**               | **64**       | **True**    | **3**     | **127.42 ns** |  **7.765 ns** |  **5.136 ns** |  **1.00** |    **0.05** | **0.0011** |     **147 B** |        **1.00** |
| ControlAgain          | 64       | True    | 3     | 166.19 ns | 35.292 ns | 27.553 ns |  1.31 |    0.21 | 0.0007 |     147 B |        1.00 |
| DefaultValueTask      | 64       | True    | 3     | 131.98 ns | 12.396 ns |  8.199 ns |  1.04 |    0.07 | 0.0010 |     152 B |        1.03 |
| PlainTask             | 64       | True    | 3     | 135.48 ns | 23.454 ns | 16.959 ns |  1.06 |    0.13 | 0.0007 |     152 B |        1.03 |
| AsyncPromise          | 64       | True    | 3     | 103.97 ns | 14.971 ns | 11.688 ns |  0.82 |    0.09 |      - |         - |        0.00 |
| PromiseFlowingContext | 64       | True    | 3     |  92.41 ns |  8.364 ns |  6.530 ns |  0.73 |    0.06 |      - |         - |        0.00 |
| PromiseAsValueTask    | 64       | True    | 3     | 142.54 ns | 25.105 ns | 19.600 ns |  1.12 |    0.15 |      - |         - |        0.00 |
