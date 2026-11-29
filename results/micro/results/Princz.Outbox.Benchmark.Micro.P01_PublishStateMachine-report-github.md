```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-AOWPTP : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  IterationCount=12  IterationTime=250ms  
LaunchCount=1  WarmupCount=6  

```
| Method                | InFlight | Pending | Round | Mean     | Error    | StdDev   | Ratio | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|---------------------- |--------- |-------- |------ |---------:|---------:|---------:|------:|--------:|-------:|-------:|----------:|------------:|
| **Control**               | **1**        | **False**   | **1**     | **22.69 ns** | **0.053 ns** | **0.041 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | False   | 1     | 19.04 ns | 0.046 ns | 0.036 ns |  0.84 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 1     | 19.07 ns | 0.025 ns | 0.018 ns |  0.84 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 1     | 25.24 ns | 0.087 ns | 0.058 ns |  1.11 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 1     | 18.10 ns | 0.054 ns | 0.042 ns |  0.80 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | False   | 1     | 18.68 ns | 0.050 ns | 0.033 ns |  0.82 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | False   | 1     | 18.25 ns | 0.050 ns | 0.033 ns |  0.80 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **False**   | **2**     | **17.17 ns** | **0.038 ns** | **0.030 ns** |  **0.67** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | False   | 2     | 18.73 ns | 0.034 ns | 0.025 ns |  0.73 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 2     | 18.42 ns | 0.044 ns | 0.035 ns |  0.72 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 2     | 15.00 ns | 0.059 ns | 0.046 ns |  0.59 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 2     | 19.19 ns | 0.030 ns | 0.023 ns |  0.75 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 1        | False   | 2     | 19.10 ns | 0.066 ns | 0.051 ns |  0.75 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | False   | 2     | 25.52 ns | 0.052 ns | 0.037 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **False**   | **3**     | **19.01 ns** | **0.048 ns** | **0.038 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | False   | 3     | 19.38 ns | 0.069 ns | 0.054 ns |  1.02 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 3     | 19.07 ns | 0.045 ns | 0.035 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 3     | 15.14 ns | 0.061 ns | 0.044 ns |  0.80 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 3     | 18.44 ns | 0.037 ns | 0.029 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | False   | 3     | 19.07 ns | 0.046 ns | 0.036 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | False   | 3     | 17.60 ns | 0.046 ns | 0.036 ns |  0.93 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **False**   | **4**     | **17.56 ns** | **0.041 ns** | **0.032 ns** |  **0.90** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | False   | 4     | 19.14 ns | 0.046 ns | 0.036 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 4     | 25.20 ns | 0.182 ns | 0.142 ns |  1.30 |    0.01 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 4     | 16.27 ns | 0.055 ns | 0.043 ns |  0.84 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 4     | 18.98 ns | 0.035 ns | 0.028 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 1        | False   | 4     | 18.97 ns | 0.050 ns | 0.036 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | False   | 4     | 19.45 ns | 0.108 ns | 0.084 ns |  1.00 |    0.01 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **False**   | **5**     | **18.99 ns** | **0.038 ns** | **0.029 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | False   | 5     | 19.16 ns | 0.061 ns | 0.044 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 5     | 19.16 ns | 0.046 ns | 0.036 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 5     | 16.21 ns | 0.145 ns | 0.114 ns |  0.85 |    0.01 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 5     | 18.40 ns | 0.033 ns | 0.024 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | False   | 5     | 19.05 ns | 0.048 ns | 0.038 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | False   | 5     | 17.68 ns | 0.173 ns | 0.135 ns |  0.93 |    0.01 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **False**   | **6**     | **18.43 ns** | **0.036 ns** | **0.028 ns** |  **0.63** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | False   | 6     | 18.92 ns | 0.038 ns | 0.030 ns |  0.64 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 6     | 18.41 ns | 0.053 ns | 0.042 ns |  0.63 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 6     | 15.69 ns | 0.075 ns | 0.058 ns |  0.53 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 6     | 18.98 ns | 0.030 ns | 0.024 ns |  0.65 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 1        | False   | 6     | 19.05 ns | 0.028 ns | 0.020 ns |  0.65 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | False   | 6     | 29.34 ns | 0.094 ns | 0.074 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **False**   | **7**     | **19.13 ns** | **0.038 ns** | **0.027 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | False   | 7     | 19.00 ns | 0.022 ns | 0.016 ns |  0.99 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 7     | 19.16 ns | 0.043 ns | 0.031 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 7     | 16.19 ns | 0.048 ns | 0.037 ns |  0.85 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 7     | 27.16 ns | 0.084 ns | 0.055 ns |  1.42 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | False   | 7     | 18.74 ns | 0.030 ns | 0.024 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | False   | 7     | 18.24 ns | 0.106 ns | 0.083 ns |  0.95 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **False**   | **8**     | **17.46 ns** | **0.033 ns** | **0.022 ns** |  **0.92** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | False   | 8     | 18.97 ns | 0.031 ns | 0.024 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 8     | 28.94 ns | 0.426 ns | 0.332 ns |  1.52 |    0.02 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 8     | 14.99 ns | 0.062 ns | 0.048 ns |  0.79 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 8     | 22.15 ns | 0.062 ns | 0.048 ns |  1.17 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 1        | False   | 8     | 18.96 ns | 0.046 ns | 0.036 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | False   | 8     | 19.00 ns | 0.035 ns | 0.026 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **False**   | **9**     | **19.02 ns** | **0.073 ns** | **0.057 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | False   | 9     | 19.08 ns | 0.030 ns | 0.022 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 9     | 19.02 ns | 0.054 ns | 0.039 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 9     | 15.12 ns | 0.051 ns | 0.040 ns |  0.79 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 9     | 28.04 ns | 0.128 ns | 0.100 ns |  1.47 |    0.01 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | False   | 9     | 18.92 ns | 0.023 ns | 0.018 ns |  0.99 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | False   | 9     | 18.39 ns | 0.026 ns | 0.021 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **False**   | **10**    | **17.49 ns** | **0.043 ns** | **0.034 ns** |  **0.90** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | False   | 10    | 18.84 ns | 0.053 ns | 0.041 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 10    | 24.71 ns | 0.076 ns | 0.059 ns |  1.28 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 10    | 27.06 ns | 0.054 ns | 0.039 ns |  1.40 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 10    | 18.40 ns | 0.044 ns | 0.035 ns |  0.95 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 1        | False   | 10    | 27.93 ns | 0.103 ns | 0.080 ns |  1.44 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | False   | 10    | 19.38 ns | 0.043 ns | 0.033 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **True**    | **1**     | **44.37 ns** | **0.160 ns** | **0.116 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | True    | 1     | 49.73 ns | 0.141 ns | 0.110 ns |  1.12 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | True    | 1     | 50.57 ns | 0.319 ns | 0.249 ns |  1.14 |    0.01 | 0.0089 |      - |     152 B |          NA |
| PlainTask             | 1        | True    | 1     | 50.73 ns | 0.188 ns | 0.146 ns |  1.14 |    0.00 | 0.0090 |      - |     152 B |          NA |
| AsyncPromise          | 1        | True    | 1     | 44.72 ns | 0.174 ns | 0.136 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | True    | 1     | 48.99 ns | 0.074 ns | 0.058 ns |  1.10 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | True    | 1     | 60.06 ns | 0.151 ns | 0.118 ns |  1.35 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **True**    | **2**     | **60.05 ns** | **0.192 ns** | **0.150 ns** |  **1.33** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | True    | 2     | 58.22 ns | 0.149 ns | 0.117 ns |  1.29 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | True    | 2     | 44.57 ns | 0.029 ns | 0.019 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | True    | 2     | 52.27 ns | 0.316 ns | 0.247 ns |  1.15 |    0.01 | 0.0090 |      - |     152 B |          NA |
| DefaultValueTask      | 1        | True    | 2     | 51.00 ns | 0.294 ns | 0.213 ns |  1.13 |    0.00 | 0.0089 |      - |     152 B |          NA |
| ControlAgain          | 1        | True    | 2     | 44.46 ns | 0.078 ns | 0.051 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | True    | 2     | 45.29 ns | 0.125 ns | 0.090 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **True**    | **3**     | **43.57 ns** | **0.118 ns** | **0.086 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | True    | 3     | 54.19 ns | 0.128 ns | 0.085 ns |  1.24 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | True    | 3     | 50.95 ns | 0.253 ns | 0.167 ns |  1.17 |    0.00 | 0.0090 |      - |     152 B |          NA |
| PlainTask             | 1        | True    | 3     | 50.54 ns | 0.130 ns | 0.094 ns |  1.16 |    0.00 | 0.0091 |      - |     152 B |          NA |
| AsyncPromise          | 1        | True    | 3     | 45.67 ns | 0.154 ns | 0.120 ns |  1.05 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | True    | 3     | 61.94 ns | 0.217 ns | 0.170 ns |  1.42 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | True    | 3     | 59.86 ns | 0.146 ns | 0.114 ns |  1.37 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **True**    | **4**     | **61.38 ns** | **0.107 ns** | **0.083 ns** |  **1.33** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | True    | 4     | 51.08 ns | 0.081 ns | 0.059 ns |  1.11 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | True    | 4     | 44.53 ns | 0.100 ns | 0.072 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | True    | 4     | 51.88 ns | 0.495 ns | 0.358 ns |  1.12 |    0.01 | 0.0090 |      - |     152 B |          NA |
| DefaultValueTask      | 1        | True    | 4     | 50.39 ns | 0.281 ns | 0.220 ns |  1.09 |    0.01 | 0.0090 |      - |     152 B |          NA |
| ControlAgain          | 1        | True    | 4     | 44.33 ns | 0.176 ns | 0.138 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | True    | 4     | 46.19 ns | 0.162 ns | 0.117 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **True**    | **5**     | **44.69 ns** | **0.231 ns** | **0.181 ns** |  **1.00** |    **0.01** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | True    | 5     | 44.70 ns | 0.059 ns | 0.043 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | True    | 5     | 50.76 ns | 0.218 ns | 0.170 ns |  1.14 |    0.01 | 0.0089 |      - |     152 B |          NA |
| PlainTask             | 1        | True    | 5     | 56.60 ns | 0.221 ns | 0.160 ns |  1.27 |    0.01 | 0.0090 |      - |     152 B |          NA |
| AsyncPromise          | 1        | True    | 5     | 49.17 ns | 0.076 ns | 0.055 ns |  1.10 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | True    | 5     | 50.88 ns | 0.072 ns | 0.048 ns |  1.14 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | True    | 5     | 59.91 ns | 0.149 ns | 0.117 ns |  1.34 |    0.01 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **True**    | **6**     | **70.36 ns** | **0.202 ns** | **0.146 ns** |  **1.62** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | True    | 6     | 53.46 ns | 0.144 ns | 0.104 ns |  1.23 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | True    | 6     | 44.65 ns | 0.075 ns | 0.049 ns |  1.03 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | True    | 6     | 58.63 ns | 0.384 ns | 0.277 ns |  1.35 |    0.01 | 0.0090 |      - |     152 B |          NA |
| DefaultValueTask      | 1        | True    | 6     | 51.33 ns | 0.502 ns | 0.392 ns |  1.18 |    0.01 | 0.0090 |      - |     152 B |          NA |
| ControlAgain          | 1        | True    | 6     | 44.51 ns | 0.094 ns | 0.074 ns |  1.03 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | True    | 6     | 43.32 ns | 0.114 ns | 0.075 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **True**    | **7**     | **43.44 ns** | **0.194 ns** | **0.152 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | True    | 7     | 47.05 ns | 0.129 ns | 0.093 ns |  1.08 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | True    | 7     | 51.05 ns | 0.290 ns | 0.192 ns |  1.18 |    0.01 | 0.0090 |      - |     152 B |          NA |
| PlainTask             | 1        | True    | 7     | 50.66 ns | 0.257 ns | 0.200 ns |  1.17 |    0.01 | 0.0091 |      - |     152 B |          NA |
| AsyncPromise          | 1        | True    | 7     | 44.54 ns | 0.084 ns | 0.061 ns |  1.03 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | True    | 7     | 48.78 ns | 0.091 ns | 0.071 ns |  1.12 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | True    | 7     | 61.36 ns | 0.131 ns | 0.095 ns |  1.41 |    0.01 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **True**    | **8**     | **62.77 ns** | **0.170 ns** | **0.133 ns** |  **1.42** |    **0.01** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | True    | 8     | 49.38 ns | 0.226 ns | 0.176 ns |  1.11 |    0.01 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | True    | 8     | 46.00 ns | 0.106 ns | 0.070 ns |  1.04 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | True    | 8     | 51.79 ns | 0.161 ns | 0.126 ns |  1.17 |    0.00 | 0.0089 |      - |     152 B |          NA |
| DefaultValueTask      | 1        | True    | 8     | 51.15 ns | 0.206 ns | 0.149 ns |  1.15 |    0.00 | 0.0089 |      - |     152 B |          NA |
| ControlAgain          | 1        | True    | 8     | 43.55 ns | 0.175 ns | 0.137 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | True    | 8     | 44.29 ns | 0.175 ns | 0.136 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **True**    | **9**     | **45.24 ns** | **0.170 ns** | **0.132 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | True    | 9     | 44.44 ns | 0.276 ns | 0.216 ns |  0.98 |    0.01 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | True    | 9     | 51.18 ns | 0.271 ns | 0.211 ns |  1.13 |    0.01 | 0.0090 |      - |     152 B |          NA |
| PlainTask             | 1        | True    | 9     | 56.74 ns | 0.247 ns | 0.179 ns |  1.25 |    0.01 | 0.0091 |      - |     152 B |          NA |
| AsyncPromise          | 1        | True    | 9     | 44.88 ns | 0.097 ns | 0.076 ns |  0.99 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | True    | 9     | 50.55 ns | 0.122 ns | 0.088 ns |  1.12 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | True    | 9     | 61.67 ns | 0.157 ns | 0.113 ns |  1.36 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **True**    | **10**    | **61.90 ns** | **0.119 ns** | **0.093 ns** |  **1.39** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | True    | 10    | 51.17 ns | 0.110 ns | 0.086 ns |  1.15 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | True    | 10    | 45.59 ns | 0.289 ns | 0.226 ns |  1.02 |    0.01 |      - |      - |         - |          NA |
| PlainTask             | 1        | True    | 10    | 52.33 ns | 0.891 ns | 0.645 ns |  1.18 |    0.01 | 0.0091 |      - |     152 B |          NA |
| DefaultValueTask      | 1        | True    | 10    | 55.97 ns | 0.354 ns | 0.234 ns |  1.26 |    0.01 | 0.0089 |      - |     152 B |          NA |
| ControlAgain          | 1        | True    | 10    | 43.34 ns | 0.173 ns | 0.135 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | True    | 10    | 44.51 ns | 0.150 ns | 0.117 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **False**   | **1**     | **22.65 ns** | **0.038 ns** | **0.030 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 16       | False   | 1     | 15.25 ns | 0.043 ns | 0.034 ns |  0.67 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 1     | 13.92 ns | 0.043 ns | 0.031 ns |  0.61 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 1     | 15.19 ns | 0.037 ns | 0.024 ns |  0.67 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 1     | 13.47 ns | 0.036 ns | 0.026 ns |  0.59 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 16       | False   | 1     | 13.44 ns | 0.025 ns | 0.018 ns |  0.59 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 16       | False   | 1     | 13.51 ns | 0.051 ns | 0.040 ns |  0.60 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **False**   | **2**     | **13.47 ns** | **0.034 ns** | **0.026 ns** |  **0.67** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 16       | False   | 2     | 13.68 ns | 0.030 ns | 0.024 ns |  0.68 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 2     | 13.54 ns | 0.014 ns | 0.009 ns |  0.67 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 2     | 16.66 ns | 0.066 ns | 0.052 ns |  0.83 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 2     | 13.98 ns | 0.059 ns | 0.046 ns |  0.70 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 16       | False   | 2     | 13.98 ns | 0.039 ns | 0.030 ns |  0.70 |    0.00 |      - |      - |         - |          NA |
| Control               | 16       | False   | 2     | 20.09 ns | 0.049 ns | 0.038 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **False**   | **3**     | **14.09 ns** | **0.017 ns** | **0.011 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 16       | False   | 3     | 14.11 ns | 0.032 ns | 0.021 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 3     | 18.39 ns | 0.050 ns | 0.039 ns |  1.31 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 3     | 15.79 ns | 0.045 ns | 0.035 ns |  1.12 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 3     | 13.70 ns | 0.035 ns | 0.025 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 16       | False   | 3     | 13.67 ns | 0.032 ns | 0.023 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 16       | False   | 3     | 13.51 ns | 0.034 ns | 0.024 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **False**   | **4**     | **13.49 ns** | **0.038 ns** | **0.029 ns** |  **0.97** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 16       | False   | 4     | 13.70 ns | 0.040 ns | 0.031 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 4     | 13.50 ns | 0.034 ns | 0.026 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 4     | 15.10 ns | 0.069 ns | 0.054 ns |  1.09 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 4     | 14.13 ns | 0.034 ns | 0.026 ns |  1.02 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 16       | False   | 4     | 14.08 ns | 0.044 ns | 0.034 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| Control               | 16       | False   | 4     | 13.92 ns | 0.029 ns | 0.021 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **False**   | **5**     | **14.81 ns** | **0.046 ns** | **0.033 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 16       | False   | 5     | 15.03 ns | 0.076 ns | 0.060 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 5     | 14.05 ns | 0.031 ns | 0.024 ns |  0.95 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 5     | 16.68 ns | 0.031 ns | 0.022 ns |  1.13 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 5     | 24.70 ns | 0.025 ns | 0.019 ns |  1.67 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 16       | False   | 5     | 13.43 ns | 0.027 ns | 0.021 ns |  0.91 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 16       | False   | 5     | 21.24 ns | 0.051 ns | 0.034 ns |  1.43 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **False**   | **6**     | **13.47 ns** | **0.027 ns** | **0.019 ns** |  **0.94** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 16       | False   | 6     | 14.39 ns | 0.021 ns | 0.015 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 6     | 16.96 ns | 0.048 ns | 0.037 ns |  1.19 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 6     | 15.80 ns | 0.046 ns | 0.036 ns |  1.11 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 6     | 13.97 ns | 0.045 ns | 0.035 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 16       | False   | 6     | 14.08 ns | 0.042 ns | 0.030 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| Control               | 16       | False   | 6     | 14.30 ns | 0.016 ns | 0.011 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **False**   | **7**     | **15.16 ns** | **0.071 ns** | **0.056 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 16       | False   | 7     | 14.09 ns | 0.038 ns | 0.030 ns |  0.93 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 7     | 21.25 ns | 0.028 ns | 0.020 ns |  1.40 |    0.01 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 7     | 15.64 ns | 0.041 ns | 0.029 ns |  1.03 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 7     | 13.71 ns | 0.031 ns | 0.022 ns |  0.90 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 16       | False   | 7     | 14.55 ns | 0.059 ns | 0.046 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 16       | False   | 7     | 13.83 ns | 0.034 ns | 0.027 ns |  0.91 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **False**   | **8**     | **20.90 ns** | **0.038 ns** | **0.028 ns** |  **1.20** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 16       | False   | 8     | 13.68 ns | 0.037 ns | 0.029 ns |  0.79 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 8     | 13.32 ns | 0.018 ns | 0.013 ns |  0.77 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 8     | 16.78 ns | 0.051 ns | 0.040 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 8     | 14.09 ns | 0.024 ns | 0.016 ns |  0.81 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 16       | False   | 8     | 15.35 ns | 0.055 ns | 0.043 ns |  0.88 |    0.00 |      - |      - |         - |          NA |
| Control               | 16       | False   | 8     | 17.39 ns | 0.029 ns | 0.022 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **False**   | **9**     | **14.08 ns** | **0.035 ns** | **0.028 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 16       | False   | 9     | 15.49 ns | 0.048 ns | 0.038 ns |  1.10 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 9     | 13.97 ns | 0.045 ns | 0.035 ns |  0.99 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 9     | 15.25 ns | 0.058 ns | 0.045 ns |  1.08 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 9     | 13.31 ns | 0.029 ns | 0.022 ns |  0.95 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 16       | False   | 9     | 13.49 ns | 0.046 ns | 0.036 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 16       | False   | 9     | 13.47 ns | 0.021 ns | 0.017 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **False**   | **10**    | **13.47 ns** | **0.030 ns** | **0.023 ns** |  **0.87** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 16       | False   | 10    | 13.68 ns | 0.035 ns | 0.025 ns |  0.89 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 10    | 13.48 ns | 0.024 ns | 0.018 ns |  0.88 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 10    | 15.05 ns | 0.026 ns | 0.017 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 10    | 14.10 ns | 0.034 ns | 0.025 ns |  0.91 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 16       | False   | 10    | 15.34 ns | 0.070 ns | 0.055 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| Control               | 16       | False   | 10    | 15.41 ns | 0.036 ns | 0.028 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **True**    | **1**     | **52.82 ns** | **0.583 ns** | **0.455 ns** |  **1.00** |    **0.01** | **0.0078** |      **-** |     **133 B** |        **1.00** |
| ControlAgain          | 16       | True    | 1     | 70.12 ns | 0.338 ns | 0.244 ns |  1.33 |    0.01 | 0.0078 |      - |     133 B |        1.00 |
| DefaultValueTask      | 16       | True    | 1     | 52.21 ns | 0.297 ns | 0.197 ns |  0.99 |    0.01 | 0.0090 |      - |     152 B |        1.14 |
| PlainTask             | 16       | True    | 1     | 51.98 ns | 0.315 ns | 0.228 ns |  0.98 |    0.01 | 0.0089 |      - |     152 B |        1.14 |
| AsyncPromise          | 16       | True    | 1     | 47.08 ns | 0.080 ns | 0.062 ns |  0.89 |    0.01 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 16       | True    | 1     | 47.90 ns | 0.158 ns | 0.123 ns |  0.91 |    0.01 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 16       | True    | 1     | 61.21 ns | 0.168 ns | 0.131 ns |  1.16 |    0.01 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **True**    | **2**     | **60.02 ns** | **0.191 ns** | **0.149 ns** |  **1.04** |    **0.01** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 16       | True    | 2     | 48.90 ns | 0.124 ns | 0.089 ns |  0.85 |    0.01 |      - |      - |         - |        0.00 |
| AsyncPromise          | 16       | True    | 2     | 47.02 ns | 0.149 ns | 0.116 ns |  0.81 |    0.01 |      - |      - |         - |        0.00 |
| PlainTask             | 16       | True    | 2     | 51.77 ns | 0.292 ns | 0.228 ns |  0.90 |    0.01 | 0.0089 |      - |     152 B |        1.14 |
| DefaultValueTask      | 16       | True    | 2     | 52.90 ns | 0.437 ns | 0.316 ns |  0.92 |    0.01 | 0.0090 |      - |     152 B |        1.14 |
| ControlAgain          | 16       | True    | 2     | 58.75 ns | 0.331 ns | 0.258 ns |  1.02 |    0.01 | 0.0079 |      - |     133 B |        1.00 |
| Control               | 16       | True    | 2     | 57.69 ns | 0.521 ns | 0.407 ns |  1.00 |    0.01 | 0.0079 |      - |     133 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **True**    | **3**     | **53.19 ns** | **0.372 ns** | **0.269 ns** |  **1.00** |    **0.01** | **0.0078** |      **-** |     **133 B** |        **1.00** |
| ControlAgain          | 16       | True    | 3     | 57.94 ns | 0.707 ns | 0.552 ns |  1.09 |    0.01 | 0.0078 |      - |     133 B |        1.00 |
| DefaultValueTask      | 16       | True    | 3     | 52.58 ns | 0.450 ns | 0.325 ns |  0.99 |    0.01 | 0.0090 |      - |     152 B |        1.14 |
| PlainTask             | 16       | True    | 3     | 52.36 ns | 1.796 ns | 1.299 ns |  0.98 |    0.02 | 0.0090 |      - |     152 B |        1.14 |
| AsyncPromise          | 16       | True    | 3     | 47.08 ns | 0.073 ns | 0.057 ns |  0.89 |    0.00 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 16       | True    | 3     | 48.84 ns | 0.142 ns | 0.103 ns |  0.92 |    0.00 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 16       | True    | 3     | 60.86 ns | 0.177 ns | 0.139 ns |  1.14 |    0.01 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **True**    | **4**     | **68.01 ns** | **0.105 ns** | **0.076 ns** |  **1.27** |    **0.01** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 16       | True    | 4     | 48.51 ns | 0.152 ns | 0.110 ns |  0.91 |    0.01 |      - |      - |         - |        0.00 |
| AsyncPromise          | 16       | True    | 4     | 47.19 ns | 0.105 ns | 0.082 ns |  0.88 |    0.01 |      - |      - |         - |        0.00 |
| PlainTask             | 16       | True    | 4     | 53.80 ns | 0.397 ns | 0.310 ns |  1.01 |    0.01 | 0.0089 |      - |     152 B |        1.14 |
| DefaultValueTask      | 16       | True    | 4     | 51.58 ns | 0.393 ns | 0.284 ns |  0.97 |    0.01 | 0.0090 |      - |     152 B |        1.14 |
| ControlAgain          | 16       | True    | 4     | 52.89 ns | 0.725 ns | 0.566 ns |  0.99 |    0.01 | 0.0079 |      - |     133 B |        1.00 |
| Control               | 16       | True    | 4     | 53.37 ns | 0.387 ns | 0.302 ns |  1.00 |    0.01 | 0.0078 |      - |     133 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **True**    | **5**     | **53.34 ns** | **0.302 ns** | **0.236 ns** |  **1.00** |    **0.01** | **0.0079** |      **-** |     **133 B** |        **1.00** |
| ControlAgain          | 16       | True    | 5     | 53.82 ns | 0.387 ns | 0.302 ns |  1.01 |    0.01 | 0.0077 |      - |     133 B |        1.00 |
| DefaultValueTask      | 16       | True    | 5     | 51.47 ns | 0.259 ns | 0.171 ns |  0.96 |    0.01 | 0.0090 |      - |     152 B |        1.14 |
| PlainTask             | 16       | True    | 5     | 52.12 ns | 0.290 ns | 0.209 ns |  0.98 |    0.01 | 0.0089 |      - |     152 B |        1.14 |
| AsyncPromise          | 16       | True    | 5     | 46.95 ns | 0.105 ns | 0.082 ns |  0.88 |    0.00 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 16       | True    | 5     | 49.33 ns | 0.097 ns | 0.076 ns |  0.92 |    0.00 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 16       | True    | 5     | 59.82 ns | 0.181 ns | 0.141 ns |  1.12 |    0.01 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **True**    | **6**     | **60.31 ns** | **0.187 ns** | **0.146 ns** |  **1.15** |    **0.00** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 16       | True    | 6     | 48.84 ns | 0.161 ns | 0.126 ns |  0.93 |    0.00 |      - |      - |         - |        0.00 |
| AsyncPromise          | 16       | True    | 6     | 47.04 ns | 0.111 ns | 0.080 ns |  0.90 |    0.00 |      - |      - |         - |        0.00 |
| PlainTask             | 16       | True    | 6     | 52.77 ns | 1.433 ns | 1.119 ns |  1.01 |    0.02 | 0.0090 |      - |     152 B |        1.14 |
| DefaultValueTask      | 16       | True    | 6     | 52.35 ns | 0.289 ns | 0.209 ns |  1.00 |    0.00 | 0.0090 |      - |     152 B |        1.14 |
| ControlAgain          | 16       | True    | 6     | 52.53 ns | 0.466 ns | 0.364 ns |  1.00 |    0.01 | 0.0079 |      - |     133 B |        1.00 |
| Control               | 16       | True    | 6     | 52.47 ns | 0.216 ns | 0.156 ns |  1.00 |    0.00 | 0.0078 |      - |     133 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **True**    | **7**     | **51.51 ns** | **0.474 ns** | **0.343 ns** |  **1.00** |    **0.01** | **0.0079** |      **-** |     **133 B** |        **1.00** |
| ControlAgain          | 16       | True    | 7     | 52.83 ns | 0.294 ns | 0.229 ns |  1.03 |    0.01 | 0.0079 |      - |     133 B |        1.00 |
| DefaultValueTask      | 16       | True    | 7     | 55.01 ns | 0.634 ns | 0.420 ns |  1.07 |    0.01 | 0.0089 |      - |     152 B |        1.14 |
| PlainTask             | 16       | True    | 7     | 51.98 ns | 1.360 ns | 1.062 ns |  1.01 |    0.02 | 0.0089 |      - |     152 B |        1.14 |
| AsyncPromise          | 16       | True    | 7     | 47.12 ns | 0.082 ns | 0.064 ns |  0.91 |    0.01 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 16       | True    | 7     | 52.62 ns | 0.261 ns | 0.204 ns |  1.02 |    0.01 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 16       | True    | 7     | 59.38 ns | 0.216 ns | 0.156 ns |  1.15 |    0.01 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **True**    | **8**     | **72.32 ns** | **0.208 ns** | **0.162 ns** |  **1.39** |    **0.01** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 16       | True    | 8     | 56.00 ns | 0.169 ns | 0.132 ns |  1.07 |    0.01 |      - |      - |         - |        0.00 |
| AsyncPromise          | 16       | True    | 8     | 58.22 ns | 0.075 ns | 0.058 ns |  1.12 |    0.01 |      - |      - |         - |        0.00 |
| PlainTask             | 16       | True    | 8     | 57.33 ns | 0.841 ns | 0.657 ns |  1.10 |    0.01 | 0.0089 |      - |     152 B |        1.14 |
| DefaultValueTask      | 16       | True    | 8     | 51.62 ns | 0.384 ns | 0.299 ns |  0.99 |    0.01 | 0.0090 |      - |     152 B |        1.14 |
| ControlAgain          | 16       | True    | 8     | 52.41 ns | 0.269 ns | 0.195 ns |  1.00 |    0.01 | 0.0079 |      - |     133 B |        1.00 |
| Control               | 16       | True    | 8     | 52.20 ns | 0.328 ns | 0.256 ns |  1.00 |    0.01 | 0.0078 |      - |     133 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **True**    | **9**     | **53.40 ns** | **0.382 ns** | **0.299 ns** |  **1.00** |    **0.01** | **0.0078** |      **-** |     **133 B** |        **1.00** |
| ControlAgain          | 16       | True    | 9     | 52.53 ns | 0.340 ns | 0.265 ns |  0.98 |    0.01 | 0.0079 |      - |     133 B |        1.00 |
| DefaultValueTask      | 16       | True    | 9     | 52.51 ns | 0.428 ns | 0.283 ns |  0.98 |    0.01 | 0.0090 |      - |     152 B |        1.14 |
| PlainTask             | 16       | True    | 9     | 53.57 ns | 0.489 ns | 0.382 ns |  1.00 |    0.01 | 0.0089 |      - |     152 B |        1.14 |
| AsyncPromise          | 16       | True    | 9     | 47.12 ns | 0.079 ns | 0.062 ns |  0.88 |    0.00 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 16       | True    | 9     | 48.81 ns | 0.146 ns | 0.114 ns |  0.91 |    0.01 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 16       | True    | 9     | 59.69 ns | 0.139 ns | 0.100 ns |  1.12 |    0.01 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **True**    | **10**    | **60.03 ns** | **0.198 ns** | **0.155 ns** |  **1.10** |    **0.01** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 16       | True    | 10    | 49.22 ns | 0.153 ns | 0.120 ns |  0.90 |    0.00 |      - |      - |         - |        0.00 |
| AsyncPromise          | 16       | True    | 10    | 49.98 ns | 0.144 ns | 0.113 ns |  0.92 |    0.00 |      - |      - |         - |        0.00 |
| PlainTask             | 16       | True    | 10    | 55.53 ns | 0.375 ns | 0.271 ns |  1.02 |    0.01 | 0.0091 |      - |     152 B |        1.14 |
| DefaultValueTask      | 16       | True    | 10    | 52.57 ns | 0.870 ns | 0.680 ns |  0.96 |    0.01 | 0.0090 |      - |     152 B |        1.14 |
| ControlAgain          | 16       | True    | 10    | 52.34 ns | 0.412 ns | 0.273 ns |  0.96 |    0.01 | 0.0079 |      - |     133 B |        1.00 |
| Control               | 16       | True    | 10    | 54.63 ns | 0.330 ns | 0.258 ns |  1.00 |    0.01 | 0.0078 |      - |     133 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **False**   | **1**     | **15.42 ns** | **0.019 ns** | **0.013 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 64       | False   | 1     | 14.25 ns | 0.034 ns | 0.026 ns |  0.92 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 1     | 15.60 ns | 0.051 ns | 0.039 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 1     | 23.77 ns | 0.085 ns | 0.067 ns |  1.54 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 1     | 13.79 ns | 0.040 ns | 0.029 ns |  0.89 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 64       | False   | 1     | 14.28 ns | 0.042 ns | 0.033 ns |  0.93 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 64       | False   | 1     | 18.65 ns | 0.024 ns | 0.017 ns |  1.21 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **False**   | **2**     | **13.81 ns** | **0.050 ns** | **0.039 ns** |  **0.97** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 64       | False   | 2     | 13.89 ns | 0.031 ns | 0.025 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 2     | 13.67 ns | 0.024 ns | 0.019 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 2     | 15.87 ns | 0.042 ns | 0.031 ns |  1.12 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 2     | 15.23 ns | 0.088 ns | 0.068 ns |  1.07 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 64       | False   | 2     | 19.93 ns | 0.037 ns | 0.026 ns |  1.40 |    0.00 |      - |      - |         - |          NA |
| Control               | 64       | False   | 2     | 14.23 ns | 0.030 ns | 0.021 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **False**   | **3**     | **14.23 ns** | **0.036 ns** | **0.028 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 64       | False   | 3     | 14.21 ns | 0.027 ns | 0.019 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 3     | 15.65 ns | 0.066 ns | 0.052 ns |  1.10 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 3     | 17.03 ns | 0.035 ns | 0.026 ns |  1.20 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 3     | 13.68 ns | 0.017 ns | 0.011 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 64       | False   | 3     | 13.86 ns | 0.031 ns | 0.024 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 64       | False   | 3     | 13.75 ns | 0.027 ns | 0.021 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **False**   | **4**     | **13.71 ns** | **0.022 ns** | **0.016 ns** |  **0.96** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 64       | False   | 4     | 13.81 ns | 0.027 ns | 0.021 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 4     | 13.50 ns | 0.035 ns | 0.028 ns |  0.95 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 4     | 17.00 ns | 0.033 ns | 0.024 ns |  1.19 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 4     | 14.22 ns | 0.044 ns | 0.034 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 64       | False   | 4     | 15.57 ns | 0.032 ns | 0.025 ns |  1.09 |    0.00 |      - |      - |         - |          NA |
| Control               | 64       | False   | 4     | 14.24 ns | 0.028 ns | 0.018 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **False**   | **5**     | **14.06 ns** | **0.021 ns** | **0.015 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 64       | False   | 5     | 14.24 ns | 0.035 ns | 0.025 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 5     | 14.09 ns | 0.033 ns | 0.026 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 5     | 15.28 ns | 0.047 ns | 0.037 ns |  1.09 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 5     | 21.09 ns | 0.026 ns | 0.017 ns |  1.50 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 64       | False   | 5     | 13.85 ns | 0.031 ns | 0.024 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 64       | False   | 5     | 13.70 ns | 0.024 ns | 0.017 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **False**   | **6**     | **13.71 ns** | **0.022 ns** | **0.017 ns** |  **0.97** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 64       | False   | 6     | 13.82 ns | 0.029 ns | 0.023 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 6     | 13.54 ns | 0.029 ns | 0.021 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 6     | 15.25 ns | 0.046 ns | 0.036 ns |  1.08 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 6     | 15.66 ns | 0.053 ns | 0.041 ns |  1.11 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 64       | False   | 6     | 14.22 ns | 0.033 ns | 0.024 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| Control               | 64       | False   | 6     | 14.08 ns | 0.022 ns | 0.017 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **False**   | **7**     | **14.20 ns** | **0.021 ns** | **0.015 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 64       | False   | 7     | 14.06 ns | 0.035 ns | 0.025 ns |  0.99 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 7     | 15.57 ns | 0.036 ns | 0.026 ns |  1.10 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 7     | 17.16 ns | 0.042 ns | 0.030 ns |  1.21 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 7     | 13.80 ns | 0.031 ns | 0.022 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 64       | False   | 7     | 14.45 ns | 0.029 ns | 0.021 ns |  1.02 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 64       | False   | 7     | 13.76 ns | 0.047 ns | 0.037 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **False**   | **8**     | **13.72 ns** | **0.018 ns** | **0.013 ns** |  **0.97** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 64       | False   | 8     | 13.85 ns | 0.043 ns | 0.034 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 8     | 13.87 ns | 0.041 ns | 0.032 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 8     | 15.27 ns | 0.034 ns | 0.024 ns |  1.08 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 8     | 14.00 ns | 0.031 ns | 0.023 ns |  0.99 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 64       | False   | 8     | 15.65 ns | 0.029 ns | 0.021 ns |  1.11 |    0.00 |      - |      - |         - |          NA |
| Control               | 64       | False   | 8     | 14.11 ns | 0.024 ns | 0.016 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **False**   | **9**     | **14.25 ns** | **0.044 ns** | **0.035 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 64       | False   | 9     | 15.56 ns | 0.032 ns | 0.025 ns |  1.09 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 9     | 14.19 ns | 0.030 ns | 0.023 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 9     | 17.14 ns | 0.029 ns | 0.021 ns |  1.20 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 9     | 13.76 ns | 0.029 ns | 0.022 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 64       | False   | 9     | 13.86 ns | 0.031 ns | 0.024 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 64       | False   | 9     | 13.76 ns | 0.034 ns | 0.024 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **False**   | **10**    | **14.04 ns** | **0.029 ns** | **0.023 ns** |  **0.56** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 64       | False   | 10    | 25.71 ns | 0.051 ns | 0.040 ns |  1.03 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 10    | 13.55 ns | 0.039 ns | 0.030 ns |  0.54 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 10    | 15.28 ns | 0.035 ns | 0.027 ns |  0.61 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 10    | 14.22 ns | 0.032 ns | 0.025 ns |  0.57 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 64       | False   | 10    | 14.23 ns | 0.051 ns | 0.040 ns |  0.57 |    0.00 |      - |      - |         - |          NA |
| Control               | 64       | False   | 10    | 24.97 ns | 0.057 ns | 0.045 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **True**    | **1**     | **52.58 ns** | **0.317 ns** | **0.247 ns** |  **1.00** |    **0.01** | **0.0086** | **0.0002** |     **147 B** |        **1.00** |
| ControlAgain          | 64       | True    | 1     | 52.99 ns | 0.508 ns | 0.336 ns |  1.01 |    0.01 | 0.0086 | 0.0002 |     147 B |        1.00 |
| DefaultValueTask      | 64       | True    | 1     | 52.89 ns | 0.273 ns | 0.197 ns |  1.01 |    0.01 | 0.0091 | 0.0002 |     152 B |        1.03 |
| PlainTask             | 64       | True    | 1     | 53.32 ns | 0.419 ns | 0.277 ns |  1.01 |    0.01 | 0.0091 | 0.0002 |     152 B |        1.03 |
| AsyncPromise          | 64       | True    | 1     | 47.10 ns | 0.085 ns | 0.067 ns |  0.90 |    0.00 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 64       | True    | 1     | 47.94 ns | 0.148 ns | 0.116 ns |  0.91 |    0.00 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 64       | True    | 1     | 72.71 ns | 0.178 ns | 0.139 ns |  1.38 |    0.01 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **True**    | **2**     | **59.66 ns** | **0.137 ns** | **0.107 ns** |  **1.13** |    **0.00** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 64       | True    | 2     | 48.78 ns | 0.090 ns | 0.065 ns |  0.92 |    0.00 |      - |      - |         - |        0.00 |
| AsyncPromise          | 64       | True    | 2     | 46.35 ns | 0.066 ns | 0.051 ns |  0.88 |    0.00 |      - |      - |         - |        0.00 |
| PlainTask             | 64       | True    | 2     | 57.49 ns | 1.081 ns | 0.844 ns |  1.09 |    0.02 | 0.0089 | 0.0002 |     152 B |        1.03 |
| DefaultValueTask      | 64       | True    | 2     | 52.47 ns | 0.414 ns | 0.323 ns |  0.99 |    0.01 | 0.0090 | 0.0002 |     152 B |        1.03 |
| ControlAgain          | 64       | True    | 2     | 56.90 ns | 0.533 ns | 0.386 ns |  1.07 |    0.01 | 0.0086 | 0.0002 |     147 B |        1.00 |
| Control               | 64       | True    | 2     | 52.97 ns | 0.258 ns | 0.202 ns |  1.00 |    0.01 | 0.0086 | 0.0002 |     147 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **True**    | **3**     | **52.66 ns** | **0.624 ns** | **0.371 ns** |  **1.00** |    **0.01** | **0.0086** | **0.0002** |     **147 B** |        **1.00** |
| ControlAgain          | 64       | True    | 3     | 52.33 ns | 0.307 ns | 0.222 ns |  0.99 |    0.01 | 0.0088 | 0.0002 |     147 B |        1.00 |
| DefaultValueTask      | 64       | True    | 3     | 51.96 ns | 0.286 ns | 0.189 ns |  0.99 |    0.01 | 0.0090 | 0.0002 |     152 B |        1.03 |
| PlainTask             | 64       | True    | 3     | 53.61 ns | 0.313 ns | 0.227 ns |  1.02 |    0.01 | 0.0090 | 0.0002 |     152 B |        1.03 |
| AsyncPromise          | 64       | True    | 3     | 47.11 ns | 0.084 ns | 0.061 ns |  0.89 |    0.01 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 64       | True    | 3     | 48.77 ns | 0.123 ns | 0.096 ns |  0.93 |    0.01 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 64       | True    | 3     | 60.92 ns | 0.159 ns | 0.124 ns |  1.16 |    0.01 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **True**    | **4**     | **59.82 ns** | **0.235 ns** | **0.183 ns** |  **1.13** |    **0.01** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 64       | True    | 4     | 48.53 ns | 0.094 ns | 0.074 ns |  0.91 |    0.00 |      - |      - |         - |        0.00 |
| AsyncPromise          | 64       | True    | 4     | 46.93 ns | 0.076 ns | 0.055 ns |  0.88 |    0.00 |      - |      - |         - |        0.00 |
| PlainTask             | 64       | True    | 4     | 60.55 ns | 0.459 ns | 0.332 ns |  1.14 |    0.01 | 0.0089 | 0.0002 |     152 B |        1.03 |
| DefaultValueTask      | 64       | True    | 4     | 52.55 ns | 0.360 ns | 0.238 ns |  0.99 |    0.01 | 0.0090 | 0.0002 |     152 B |        1.03 |
| ControlAgain          | 64       | True    | 4     | 60.26 ns | 0.650 ns | 0.470 ns |  1.13 |    0.01 | 0.0086 | 0.0002 |     147 B |        1.00 |
| Control               | 64       | True    | 4     | 53.11 ns | 0.316 ns | 0.247 ns |  1.00 |    0.01 | 0.0086 | 0.0002 |     147 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **True**    | **5**     | **53.17 ns** | **0.410 ns** | **0.296 ns** |  **1.00** |    **0.01** | **0.0086** | **0.0002** |     **147 B** |        **1.00** |
| ControlAgain          | 64       | True    | 5     | 56.30 ns | 0.504 ns | 0.393 ns |  1.06 |    0.01 | 0.0086 | 0.0002 |     147 B |        1.00 |
| DefaultValueTask      | 64       | True    | 5     | 51.77 ns | 0.347 ns | 0.271 ns |  0.97 |    0.01 | 0.0090 | 0.0002 |     152 B |        1.03 |
| PlainTask             | 64       | True    | 5     | 51.97 ns | 0.363 ns | 0.240 ns |  0.98 |    0.01 | 0.0090 | 0.0002 |     152 B |        1.03 |
| AsyncPromise          | 64       | True    | 5     | 46.84 ns | 0.109 ns | 0.079 ns |  0.88 |    0.00 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 64       | True    | 5     | 48.89 ns | 0.069 ns | 0.054 ns |  0.92 |    0.01 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 64       | True    | 5     | 60.01 ns | 0.129 ns | 0.100 ns |  1.13 |    0.01 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **True**    | **6**     | **72.56 ns** | **0.102 ns** | **0.074 ns** |  **1.37** |    **0.01** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 64       | True    | 6     | 48.76 ns | 0.149 ns | 0.108 ns |  0.92 |    0.00 |      - |      - |         - |        0.00 |
| AsyncPromise          | 64       | True    | 6     | 47.09 ns | 0.146 ns | 0.105 ns |  0.89 |    0.00 |      - |      - |         - |        0.00 |
| PlainTask             | 64       | True    | 6     | 50.83 ns | 1.069 ns | 0.773 ns |  0.96 |    0.01 | 0.0090 | 0.0002 |     152 B |        1.03 |
| DefaultValueTask      | 64       | True    | 6     | 52.15 ns | 0.623 ns | 0.487 ns |  0.99 |    0.01 | 0.0090 | 0.0002 |     152 B |        1.03 |
| ControlAgain          | 64       | True    | 6     | 52.86 ns | 0.305 ns | 0.238 ns |  1.00 |    0.01 | 0.0087 | 0.0002 |     147 B |        1.00 |
| Control               | 64       | True    | 6     | 52.84 ns | 0.297 ns | 0.215 ns |  1.00 |    0.01 | 0.0088 | 0.0002 |     147 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **True**    | **7**     | **52.80 ns** | **0.725 ns** | **0.566 ns** |  **1.00** |    **0.01** | **0.0088** | **0.0002** |     **147 B** |        **1.00** |
| ControlAgain          | 64       | True    | 7     | 53.14 ns | 0.682 ns | 0.451 ns |  1.01 |    0.01 | 0.0087 | 0.0002 |     147 B |        1.00 |
| DefaultValueTask      | 64       | True    | 7     | 51.69 ns | 0.252 ns | 0.182 ns |  0.98 |    0.01 | 0.0089 | 0.0002 |     152 B |        1.03 |
| PlainTask             | 64       | True    | 7     | 52.54 ns | 0.483 ns | 0.319 ns |  1.00 |    0.01 | 0.0091 | 0.0002 |     152 B |        1.03 |
| AsyncPromise          | 64       | True    | 7     | 47.09 ns | 0.117 ns | 0.091 ns |  0.89 |    0.01 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 64       | True    | 7     | 48.58 ns | 0.147 ns | 0.115 ns |  0.92 |    0.01 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 64       | True    | 7     | 60.46 ns | 0.150 ns | 0.117 ns |  1.15 |    0.01 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **True**    | **8**     | **65.27 ns** | **0.133 ns** | **0.096 ns** |  **1.12** |    **0.01** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 64       | True    | 8     | 48.88 ns | 0.091 ns | 0.066 ns |  0.84 |    0.01 |      - |      - |         - |        0.00 |
| AsyncPromise          | 64       | True    | 8     | 46.88 ns | 0.084 ns | 0.065 ns |  0.80 |    0.01 |      - |      - |         - |        0.00 |
| PlainTask             | 64       | True    | 8     | 52.04 ns | 0.494 ns | 0.357 ns |  0.89 |    0.01 | 0.0089 | 0.0002 |     152 B |        1.03 |
| DefaultValueTask      | 64       | True    | 8     | 52.54 ns | 0.379 ns | 0.296 ns |  0.90 |    0.01 | 0.0090 | 0.0002 |     152 B |        1.03 |
| ControlAgain          | 64       | True    | 8     | 53.00 ns | 0.499 ns | 0.389 ns |  0.91 |    0.01 | 0.0086 | 0.0002 |     147 B |        1.00 |
| Control               | 64       | True    | 8     | 58.32 ns | 0.810 ns | 0.585 ns |  1.00 |    0.01 | 0.0088 | 0.0002 |     147 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **True**    | **9**     | **53.07 ns** | **0.378 ns** | **0.295 ns** |  **1.00** |    **0.01** | **0.0087** | **0.0002** |     **147 B** |        **1.00** |
| ControlAgain          | 64       | True    | 9     | 52.97 ns | 0.391 ns | 0.305 ns |  1.00 |    0.01 | 0.0086 | 0.0002 |     147 B |        1.00 |
| DefaultValueTask      | 64       | True    | 9     | 51.32 ns | 0.562 ns | 0.407 ns |  0.97 |    0.01 | 0.0090 | 0.0002 |     152 B |        1.03 |
| PlainTask             | 64       | True    | 9     | 52.14 ns | 0.827 ns | 0.598 ns |  0.98 |    0.01 | 0.0090 | 0.0002 |     152 B |        1.03 |
| AsyncPromise          | 64       | True    | 9     | 46.52 ns | 0.094 ns | 0.073 ns |  0.88 |    0.00 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 64       | True    | 9     | 47.94 ns | 0.104 ns | 0.069 ns |  0.90 |    0.00 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 64       | True    | 9     | 60.91 ns | 0.140 ns | 0.110 ns |  1.15 |    0.01 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **True**    | **10**    | **59.70 ns** | **0.200 ns** | **0.156 ns** |  **0.98** |    **0.01** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 64       | True    | 10    | 48.94 ns | 0.098 ns | 0.071 ns |  0.80 |    0.01 |      - |      - |         - |        0.00 |
| AsyncPromise          | 64       | True    | 10    | 47.14 ns | 0.086 ns | 0.067 ns |  0.77 |    0.01 |      - |      - |         - |        0.00 |
| PlainTask             | 64       | True    | 10    | 50.47 ns | 0.226 ns | 0.135 ns |  0.83 |    0.01 | 0.0090 | 0.0002 |     152 B |        1.03 |
| DefaultValueTask      | 64       | True    | 10    | 52.99 ns | 0.319 ns | 0.249 ns |  0.87 |    0.01 | 0.0089 | 0.0002 |     152 B |        1.03 |
| ControlAgain          | 64       | True    | 10    | 52.68 ns | 0.487 ns | 0.352 ns |  0.86 |    0.01 | 0.0086 | 0.0002 |     147 B |        1.00 |
| Control               | 64       | True    | 10    | 61.05 ns | 0.672 ns | 0.525 ns |  1.00 |    0.01 | 0.0088 | 0.0002 |     147 B |        1.00 |
