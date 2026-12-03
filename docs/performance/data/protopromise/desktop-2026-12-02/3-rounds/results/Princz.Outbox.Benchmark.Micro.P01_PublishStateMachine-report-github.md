```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-HSDUAE : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

EvaluateOverhead=False  Affinity=000000010100000000000000  IterationCount=16  
IterationTime=200ms  LaunchCount=1  WarmupCount=8  

```
| Method                | InFlight | Pending | Round | Mean     | Error    | StdDev   | Ratio | RatioSD | Gen0   | Gen1   | Allocated | Alloc Ratio |
|---------------------- |--------- |-------- |------ |---------:|---------:|---------:|------:|--------:|-------:|-------:|----------:|------------:|
| **Control**               | **1**        | **False**   | **1**     | **19.88 ns** | **0.027 ns** | **0.025 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | False   | 1     | 24.24 ns | 0.216 ns | 0.191 ns |  1.22 |    0.01 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 1     | 32.14 ns | 0.121 ns | 0.101 ns |  1.62 |    0.01 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 1     | 15.53 ns | 0.174 ns | 0.154 ns |  0.78 |    0.01 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 1     | 18.68 ns | 0.199 ns | 0.166 ns |  0.94 |    0.01 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | False   | 1     | 20.69 ns | 0.982 ns | 0.964 ns |  1.04 |    0.05 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | False   | 1     | 20.28 ns | 1.265 ns | 1.243 ns |  1.02 |    0.06 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **False**   | **2**     | **18.20 ns** | **0.302 ns** | **0.252 ns** |  **0.93** |    **0.01** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | False   | 2     | 19.67 ns | 0.030 ns | 0.026 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 2     | 17.73 ns | 0.047 ns | 0.044 ns |  0.90 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 2     | 25.66 ns | 0.034 ns | 0.028 ns |  1.31 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 2     | 18.24 ns | 0.099 ns | 0.092 ns |  0.93 |    0.01 |      - |      - |         - |          NA |
| ControlAgain          | 1        | False   | 2     | 19.71 ns | 0.044 ns | 0.037 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | False   | 2     | 19.65 ns | 0.059 ns | 0.055 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **False**   | **3**     | **19.70 ns** | **0.048 ns** | **0.047 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | False   | 3     | 19.80 ns | 0.039 ns | 0.038 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 3     | 19.16 ns | 0.082 ns | 0.077 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 3     | 15.57 ns | 0.033 ns | 0.030 ns |  0.79 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 3     | 17.76 ns | 0.050 ns | 0.050 ns |  0.90 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | False   | 3     | 20.02 ns | 0.037 ns | 0.037 ns |  1.02 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | False   | 3     | 19.29 ns | 0.071 ns | 0.063 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **False**   | **4**     | **17.78 ns** | **0.045 ns** | **0.040 ns** |  **0.90** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | False   | 4     | 19.48 ns | 0.024 ns | 0.022 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 4     | 18.59 ns | 0.066 ns | 0.059 ns |  0.94 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 4     | 15.81 ns | 0.056 ns | 0.052 ns |  0.80 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 4     | 18.94 ns | 0.037 ns | 0.037 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 1        | False   | 4     | 19.83 ns | 0.039 ns | 0.038 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | False   | 4     | 19.80 ns | 0.093 ns | 0.083 ns |  1.00 |    0.01 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **False**   | **5**     | **19.64 ns** | **0.046 ns** | **0.038 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | False   | 5     | 19.77 ns | 0.058 ns | 0.054 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 5     | 19.08 ns | 0.031 ns | 0.031 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 5     | 15.55 ns | 0.095 ns | 0.084 ns |  0.79 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 5     | 25.17 ns | 0.034 ns | 0.030 ns |  1.28 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | False   | 5     | 19.81 ns | 0.057 ns | 0.056 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | False   | 5     | 27.80 ns | 0.211 ns | 0.197 ns |  1.42 |    0.01 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **False**   | **6**     | **18.79 ns** | **0.026 ns** | **0.023 ns** |  **0.96** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | False   | 6     | 20.04 ns | 0.056 ns | 0.050 ns |  1.02 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 6     | 18.79 ns | 0.051 ns | 0.048 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 6     | 15.66 ns | 0.068 ns | 0.067 ns |  0.80 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 6     | 19.25 ns | 0.071 ns | 0.070 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 1        | False   | 6     | 19.86 ns | 0.080 ns | 0.071 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | False   | 6     | 19.66 ns | 0.038 ns | 0.038 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **False**   | **7**     | **20.22 ns** | **0.126 ns** | **0.124 ns** |  **1.00** |    **0.01** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | False   | 7     | 20.02 ns | 0.089 ns | 0.083 ns |  0.99 |    0.01 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 7     | 18.12 ns | 0.053 ns | 0.047 ns |  0.90 |    0.01 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 7     | 15.83 ns | 0.060 ns | 0.050 ns |  0.78 |    0.01 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 7     | 17.95 ns | 0.058 ns | 0.057 ns |  0.89 |    0.01 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | False   | 7     | 19.81 ns | 0.052 ns | 0.051 ns |  0.98 |    0.01 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | False   | 7     | 18.17 ns | 0.037 ns | 0.036 ns |  0.90 |    0.01 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **False**   | **8**     | **17.75 ns** | **0.031 ns** | **0.030 ns** |  **0.89** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | False   | 8     | 19.80 ns | 0.034 ns | 0.034 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 8     | 18.77 ns | 0.042 ns | 0.039 ns |  0.95 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 8     | 15.49 ns | 0.082 ns | 0.080 ns |  0.78 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 8     | 19.08 ns | 0.024 ns | 0.023 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 1        | False   | 8     | 19.72 ns | 0.046 ns | 0.043 ns |  0.99 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | False   | 8     | 19.86 ns | 0.026 ns | 0.023 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **False**   | **9**     | **19.65 ns** | **0.034 ns** | **0.033 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | False   | 9     | 19.65 ns | 0.028 ns | 0.025 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 9     | 19.01 ns | 0.052 ns | 0.049 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 9     | 15.51 ns | 0.060 ns | 0.054 ns |  0.79 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 9     | 17.97 ns | 0.035 ns | 0.034 ns |  0.91 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | False   | 9     | 20.03 ns | 0.046 ns | 0.043 ns |  1.02 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | False   | 9     | 25.55 ns | 0.059 ns | 0.057 ns |  1.30 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **False**   | **10**    | **18.15 ns** | **0.044 ns** | **0.039 ns** |  **0.92** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | False   | 10    | 19.94 ns | 0.056 ns | 0.053 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | False   | 10    | 19.12 ns | 0.028 ns | 0.026 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | False   | 10    | 15.52 ns | 0.055 ns | 0.049 ns |  0.78 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | False   | 10    | 19.00 ns | 0.029 ns | 0.027 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 1        | False   | 10    | 19.13 ns | 0.039 ns | 0.038 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | False   | 10    | 19.80 ns | 0.061 ns | 0.051 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **True**    | **1**     | **44.74 ns** | **0.092 ns** | **0.081 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | True    | 1     | 44.86 ns | 0.223 ns | 0.209 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | True    | 1     | 55.76 ns | 0.179 ns | 0.167 ns |  1.25 |    0.00 | 0.0089 |      - |     152 B |          NA |
| PlainTask             | 1        | True    | 1     | 53.59 ns | 0.173 ns | 0.161 ns |  1.20 |    0.00 | 0.0091 |      - |     152 B |          NA |
| AsyncPromise          | 1        | True    | 1     | 46.25 ns | 0.050 ns | 0.047 ns |  1.03 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | True    | 1     | 52.73 ns | 0.078 ns | 0.069 ns |  1.18 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | True    | 1     | 62.61 ns | 0.269 ns | 0.251 ns |  1.40 |    0.01 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **True**    | **2**     | **62.61 ns** | **0.091 ns** | **0.081 ns** |  **1.41** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | True    | 2     | 54.97 ns | 0.131 ns | 0.129 ns |  1.24 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | True    | 2     | 49.67 ns | 0.111 ns | 0.104 ns |  1.12 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | True    | 2     | 53.36 ns | 0.273 ns | 0.242 ns |  1.20 |    0.01 | 0.0090 |      - |     152 B |          NA |
| DefaultValueTask      | 1        | True    | 2     | 51.78 ns | 0.625 ns | 0.585 ns |  1.16 |    0.01 | 0.0088 |      - |     152 B |          NA |
| ControlAgain          | 1        | True    | 2     | 44.88 ns | 0.078 ns | 0.073 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | True    | 2     | 44.47 ns | 0.053 ns | 0.047 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **True**    | **3**     | **50.11 ns** | **0.141 ns** | **0.118 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | True    | 3     | 44.82 ns | 0.082 ns | 0.072 ns |  0.89 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | True    | 3     | 58.22 ns | 0.200 ns | 0.167 ns |  1.16 |    0.00 | 0.0090 |      - |     152 B |          NA |
| PlainTask             | 1        | True    | 3     | 53.22 ns | 0.199 ns | 0.196 ns |  1.06 |    0.00 | 0.0090 |      - |     152 B |          NA |
| AsyncPromise          | 1        | True    | 3     | 46.22 ns | 0.057 ns | 0.054 ns |  0.92 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | True    | 3     | 52.35 ns | 0.098 ns | 0.087 ns |  1.04 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | True    | 3     | 64.39 ns | 0.099 ns | 0.093 ns |  1.28 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **True**    | **4**     | **65.14 ns** | **0.134 ns** | **0.119 ns** |  **1.32** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | True    | 4     | 54.93 ns | 0.126 ns | 0.118 ns |  1.11 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | True    | 4     | 58.87 ns | 0.152 ns | 0.142 ns |  1.19 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | True    | 4     | 55.33 ns | 0.271 ns | 0.240 ns |  1.12 |    0.00 | 0.0091 |      - |     152 B |          NA |
| DefaultValueTask      | 1        | True    | 4     | 52.53 ns | 0.296 ns | 0.277 ns |  1.06 |    0.01 | 0.0089 |      - |     152 B |          NA |
| ControlAgain          | 1        | True    | 4     | 44.88 ns | 0.261 ns | 0.231 ns |  0.91 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | True    | 4     | 49.47 ns | 0.077 ns | 0.076 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **True**    | **5**     | **44.71 ns** | **0.059 ns** | **0.052 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | True    | 5     | 46.66 ns | 0.074 ns | 0.066 ns |  1.04 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | True    | 5     | 63.05 ns | 0.288 ns | 0.269 ns |  1.41 |    0.01 | 0.0091 |      - |     152 B |          NA |
| PlainTask             | 1        | True    | 5     | 53.56 ns | 0.125 ns | 0.117 ns |  1.20 |    0.00 | 0.0091 |      - |     152 B |          NA |
| AsyncPromise          | 1        | True    | 5     | 46.92 ns | 0.104 ns | 0.103 ns |  1.05 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | True    | 5     | 51.95 ns | 0.090 ns | 0.089 ns |  1.16 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | True    | 5     | 64.35 ns | 0.145 ns | 0.129 ns |  1.44 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **True**    | **6**     | **62.44 ns** | **0.110 ns** | **0.098 ns** |  **1.38** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | True    | 6     | 50.50 ns | 0.113 ns | 0.100 ns |  1.12 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | True    | 6     | 50.47 ns | 0.157 ns | 0.147 ns |  1.12 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | True    | 6     | 60.47 ns | 0.104 ns | 0.097 ns |  1.34 |    0.00 | 0.0091 |      - |     152 B |          NA |
| DefaultValueTask      | 1        | True    | 6     | 52.22 ns | 0.142 ns | 0.126 ns |  1.16 |    0.00 | 0.0089 |      - |     152 B |          NA |
| ControlAgain          | 1        | True    | 6     | 47.69 ns | 0.084 ns | 0.078 ns |  1.06 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | True    | 6     | 45.20 ns | 0.139 ns | 0.116 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **True**    | **7**     | **44.63 ns** | **0.105 ns** | **0.098 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | True    | 7     | 44.94 ns | 0.102 ns | 0.095 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | True    | 7     | 51.87 ns | 0.485 ns | 0.430 ns |  1.16 |    0.01 | 0.0089 |      - |     152 B |          NA |
| PlainTask             | 1        | True    | 7     | 60.96 ns | 0.237 ns | 0.221 ns |  1.37 |    0.01 | 0.0088 |      - |     152 B |          NA |
| AsyncPromise          | 1        | True    | 7     | 46.41 ns | 0.066 ns | 0.055 ns |  1.04 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | True    | 7     | 50.62 ns | 0.086 ns | 0.084 ns |  1.13 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | True    | 7     | 62.01 ns | 0.077 ns | 0.076 ns |  1.39 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **True**    | **8**     | **64.49 ns** | **0.154 ns** | **0.151 ns** |  **1.43** |    **0.01** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | True    | 8     | 53.17 ns | 0.182 ns | 0.178 ns |  1.18 |    0.01 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | True    | 8     | 46.85 ns | 0.127 ns | 0.119 ns |  1.04 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 1        | True    | 8     | 53.60 ns | 0.106 ns | 0.105 ns |  1.19 |    0.00 | 0.0091 |      - |     152 B |          NA |
| DefaultValueTask      | 1        | True    | 8     | 51.93 ns | 0.365 ns | 0.342 ns |  1.15 |    0.01 | 0.0089 |      - |     152 B |          NA |
| ControlAgain          | 1        | True    | 8     | 44.96 ns | 0.091 ns | 0.076 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | True    | 8     | 44.97 ns | 0.137 ns | 0.128 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **1**        | **True**    | **9**     | **46.86 ns** | **0.092 ns** | **0.091 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 1        | True    | 9     | 47.62 ns | 0.280 ns | 0.262 ns |  1.02 |    0.01 |      - |      - |         - |          NA |
| DefaultValueTask      | 1        | True    | 9     | 53.47 ns | 0.207 ns | 0.193 ns |  1.14 |    0.00 | 0.0091 |      - |     152 B |          NA |
| PlainTask             | 1        | True    | 9     | 52.78 ns | 0.157 ns | 0.147 ns |  1.13 |    0.00 | 0.0089 |      - |     152 B |          NA |
| AsyncPromise          | 1        | True    | 9     | 46.74 ns | 0.078 ns | 0.076 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 1        | True    | 9     | 54.71 ns | 0.149 ns | 0.146 ns |  1.17 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 1        | True    | 9     | 62.39 ns | 0.113 ns | 0.100 ns |  1.33 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **1**        | **True**    | **10**    | **62.47 ns** | **0.192 ns** | **0.180 ns** |  **1.34** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 1        | True    | 10    | 63.25 ns | 0.146 ns | 0.130 ns |  1.36 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 1        | True    | 10    | 58.20 ns | 0.350 ns | 0.310 ns |  1.25 |    0.01 |      - |      - |         - |          NA |
| PlainTask             | 1        | True    | 10    | 53.72 ns | 0.099 ns | 0.092 ns |  1.15 |    0.00 | 0.0089 |      - |     152 B |          NA |
| DefaultValueTask      | 1        | True    | 10    | 52.47 ns | 0.087 ns | 0.077 ns |  1.12 |    0.00 | 0.0089 |      - |     152 B |          NA |
| ControlAgain          | 1        | True    | 10    | 46.79 ns | 0.104 ns | 0.092 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| Control               | 1        | True    | 10    | 46.65 ns | 0.114 ns | 0.101 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **False**   | **1**     | **14.56 ns** | **0.048 ns** | **0.045 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 16       | False   | 1     | 14.48 ns | 0.015 ns | 0.013 ns |  0.99 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 1     | 14.53 ns | 0.032 ns | 0.031 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 1     | 16.30 ns | 0.038 ns | 0.034 ns |  1.12 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 1     | 13.91 ns | 0.017 ns | 0.015 ns |  0.95 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 16       | False   | 1     | 14.19 ns | 0.019 ns | 0.016 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 16       | False   | 1     | 14.00 ns | 0.020 ns | 0.020 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **False**   | **2**     | **14.01 ns** | **0.033 ns** | **0.032 ns** |  **0.97** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 16       | False   | 2     | 15.03 ns | 0.029 ns | 0.025 ns |  1.04 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 2     | 24.46 ns | 0.315 ns | 0.295 ns |  1.69 |    0.02 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 2     | 16.11 ns | 0.035 ns | 0.034 ns |  1.11 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 2     | 18.45 ns | 0.036 ns | 0.035 ns |  1.27 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 16       | False   | 2     | 19.03 ns | 0.081 ns | 0.072 ns |  1.31 |    0.01 |      - |      - |         - |          NA |
| Control               | 16       | False   | 2     | 14.47 ns | 0.017 ns | 0.016 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **False**   | **3**     | **16.53 ns** | **0.036 ns** | **0.036 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 16       | False   | 3     | 15.88 ns | 0.061 ns | 0.060 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 3     | 14.57 ns | 0.036 ns | 0.035 ns |  0.88 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 3     | 15.51 ns | 0.034 ns | 0.030 ns |  0.94 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 3     | 13.97 ns | 0.026 ns | 0.025 ns |  0.85 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 16       | False   | 3     | 14.17 ns | 0.029 ns | 0.029 ns |  0.86 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 16       | False   | 3     | 13.96 ns | 0.017 ns | 0.015 ns |  0.84 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **False**   | **4**     | **13.94 ns** | **0.015 ns** | **0.014 ns** |  **0.95** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 16       | False   | 4     | 14.18 ns | 0.029 ns | 0.026 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 4     | 14.14 ns | 0.019 ns | 0.019 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 4     | 16.29 ns | 0.029 ns | 0.029 ns |  1.11 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 4     | 14.55 ns | 0.035 ns | 0.031 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 16       | False   | 4     | 14.60 ns | 0.019 ns | 0.017 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| Control               | 16       | False   | 4     | 14.62 ns | 0.016 ns | 0.016 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **False**   | **5**     | **14.48 ns** | **0.039 ns** | **0.038 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 16       | False   | 5     | 22.46 ns | 0.045 ns | 0.042 ns |  1.55 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 5     | 14.61 ns | 0.034 ns | 0.031 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 5     | 16.31 ns | 0.050 ns | 0.049 ns |  1.13 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 5     | 13.97 ns | 0.021 ns | 0.019 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 16       | False   | 5     | 14.21 ns | 0.037 ns | 0.033 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 16       | False   | 5     | 13.94 ns | 0.024 ns | 0.021 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **False**   | **6**     | **13.96 ns** | **0.028 ns** | **0.027 ns** |  **0.77** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 16       | False   | 6     | 26.21 ns | 0.092 ns | 0.086 ns |  1.45 |    0.01 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 6     | 17.38 ns | 0.030 ns | 0.027 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 6     | 20.87 ns | 0.050 ns | 0.042 ns |  1.16 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 6     | 14.55 ns | 0.017 ns | 0.015 ns |  0.81 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 16       | False   | 6     | 15.90 ns | 0.195 ns | 0.183 ns |  0.88 |    0.01 |      - |      - |         - |          NA |
| Control               | 16       | False   | 6     | 18.05 ns | 0.053 ns | 0.052 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **False**   | **7**     | **19.84 ns** | **0.058 ns** | **0.052 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 16       | False   | 7     | 14.61 ns | 0.023 ns | 0.022 ns |  0.74 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 7     | 14.61 ns | 0.026 ns | 0.022 ns |  0.74 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 7     | 16.28 ns | 0.033 ns | 0.031 ns |  0.82 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 7     | 13.74 ns | 0.034 ns | 0.031 ns |  0.69 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 16       | False   | 7     | 13.95 ns | 0.033 ns | 0.032 ns |  0.70 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 16       | False   | 7     | 13.95 ns | 0.024 ns | 0.023 ns |  0.70 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **False**   | **8**     | **13.97 ns** | **0.030 ns** | **0.028 ns** |  **0.96** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 16       | False   | 8     | 14.15 ns | 0.041 ns | 0.040 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 8     | 13.99 ns | 0.041 ns | 0.040 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 8     | 16.28 ns | 0.034 ns | 0.033 ns |  1.11 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 8     | 15.75 ns | 0.038 ns | 0.035 ns |  1.08 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 16       | False   | 8     | 14.61 ns | 0.039 ns | 0.033 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| Control               | 16       | False   | 8     | 14.60 ns | 0.041 ns | 0.040 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **False**   | **9**     | **15.78 ns** | **0.033 ns** | **0.031 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 16       | False   | 9     | 14.55 ns | 0.039 ns | 0.035 ns |  0.92 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 9     | 14.53 ns | 0.029 ns | 0.029 ns |  0.92 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 9     | 16.58 ns | 0.051 ns | 0.046 ns |  1.05 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 9     | 18.99 ns | 0.047 ns | 0.042 ns |  1.20 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 16       | False   | 9     | 13.95 ns | 0.032 ns | 0.030 ns |  0.88 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 16       | False   | 9     | 13.95 ns | 0.031 ns | 0.031 ns |  0.88 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **False**   | **10**    | **13.98 ns** | **0.022 ns** | **0.019 ns** |  **0.96** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 16       | False   | 10    | 13.99 ns | 0.044 ns | 0.041 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 16       | False   | 10    | 14.28 ns | 0.029 ns | 0.029 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 16       | False   | 10    | 26.03 ns | 0.086 ns | 0.080 ns |  1.79 |    0.01 |      - |      - |         - |          NA |
| DefaultValueTask      | 16       | False   | 10    | 14.42 ns | 0.028 ns | 0.023 ns |  0.99 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 16       | False   | 10    | 14.49 ns | 0.074 ns | 0.066 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| Control               | 16       | False   | 10    | 14.54 ns | 0.027 ns | 0.026 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **True**    | **1**     | **54.22 ns** | **0.291 ns** | **0.286 ns** |  **1.00** |    **0.01** | **0.0078** |      **-** |     **133 B** |        **1.00** |
| ControlAgain          | 16       | True    | 1     | 54.02 ns | 0.265 ns | 0.248 ns |  1.00 |    0.01 | 0.0078 |      - |     133 B |        1.00 |
| DefaultValueTask      | 16       | True    | 1     | 53.00 ns | 0.161 ns | 0.135 ns |  0.98 |    0.01 | 0.0088 |      - |     152 B |        1.14 |
| PlainTask             | 16       | True    | 1     | 60.45 ns | 0.171 ns | 0.168 ns |  1.11 |    0.01 | 0.0088 |      - |     152 B |        1.14 |
| AsyncPromise          | 16       | True    | 1     | 48.99 ns | 0.105 ns | 0.103 ns |  0.90 |    0.00 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 16       | True    | 1     | 50.61 ns | 0.149 ns | 0.139 ns |  0.93 |    0.01 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 16       | True    | 1     | 62.02 ns | 0.253 ns | 0.225 ns |  1.14 |    0.01 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **True**    | **2**     | **62.26 ns** | **0.124 ns** | **0.116 ns** |  **1.14** |    **0.00** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 16       | True    | 2     | 50.96 ns | 0.134 ns | 0.131 ns |  0.93 |    0.00 |      - |      - |         - |        0.00 |
| AsyncPromise          | 16       | True    | 2     | 48.01 ns | 0.046 ns | 0.040 ns |  0.88 |    0.00 |      - |      - |         - |        0.00 |
| PlainTask             | 16       | True    | 2     | 51.72 ns | 0.287 ns | 0.240 ns |  0.94 |    0.01 | 0.0088 |      - |     152 B |        1.14 |
| DefaultValueTask      | 16       | True    | 2     | 53.31 ns | 0.222 ns | 0.185 ns |  0.97 |    0.00 | 0.0091 |      - |     152 B |        1.14 |
| ControlAgain          | 16       | True    | 2     | 53.65 ns | 0.230 ns | 0.226 ns |  0.98 |    0.00 | 0.0078 |      - |     133 B |        1.00 |
| Control               | 16       | True    | 2     | 54.79 ns | 0.184 ns | 0.172 ns |  1.00 |    0.00 | 0.0079 |      - |     133 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **True**    | **3**     | **58.02 ns** | **0.168 ns** | **0.157 ns** |  **1.00** |    **0.00** | **0.0078** |      **-** |     **133 B** |        **1.00** |
| ControlAgain          | 16       | True    | 3     | 54.14 ns | 0.376 ns | 0.351 ns |  0.93 |    0.01 | 0.0078 |      - |     133 B |        1.00 |
| DefaultValueTask      | 16       | True    | 3     | 54.18 ns | 0.220 ns | 0.195 ns |  0.93 |    0.00 | 0.0090 |      - |     152 B |        1.14 |
| PlainTask             | 16       | True    | 3     | 54.03 ns | 0.233 ns | 0.218 ns |  0.93 |    0.00 | 0.0090 |      - |     152 B |        1.14 |
| AsyncPromise          | 16       | True    | 3     | 48.82 ns | 0.106 ns | 0.104 ns |  0.84 |    0.00 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 16       | True    | 3     | 54.43 ns | 0.094 ns | 0.083 ns |  0.94 |    0.00 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 16       | True    | 3     | 62.56 ns | 0.138 ns | 0.129 ns |  1.08 |    0.00 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **True**    | **4**     | **67.72 ns** | **0.371 ns** | **0.329 ns** |  **1.25** |    **0.01** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 16       | True    | 4     | 50.71 ns | 0.086 ns | 0.085 ns |  0.94 |    0.01 |      - |      - |         - |        0.00 |
| AsyncPromise          | 16       | True    | 4     | 48.09 ns | 0.082 ns | 0.077 ns |  0.89 |    0.01 |      - |      - |         - |        0.00 |
| PlainTask             | 16       | True    | 4     | 51.59 ns | 0.415 ns | 0.389 ns |  0.95 |    0.01 | 0.0090 |      - |     152 B |        1.14 |
| DefaultValueTask      | 16       | True    | 4     | 53.79 ns | 0.291 ns | 0.258 ns |  1.00 |    0.01 | 0.0088 |      - |     152 B |        1.14 |
| ControlAgain          | 16       | True    | 4     | 56.55 ns | 0.215 ns | 0.201 ns |  1.05 |    0.01 | 0.0079 |      - |     133 B |        1.00 |
| Control               | 16       | True    | 4     | 54.05 ns | 0.339 ns | 0.333 ns |  1.00 |    0.01 | 0.0078 |      - |     133 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **True**    | **5**     | **57.95 ns** | **0.284 ns** | **0.252 ns** |  **1.00** |    **0.01** | **0.0078** |      **-** |     **133 B** |        **1.00** |
| ControlAgain          | 16       | True    | 5     | 53.54 ns | 0.512 ns | 0.479 ns |  0.92 |    0.01 | 0.0077 |      - |     133 B |        1.00 |
| DefaultValueTask      | 16       | True    | 5     | 54.29 ns | 0.164 ns | 0.161 ns |  0.94 |    0.00 | 0.0090 |      - |     152 B |        1.14 |
| PlainTask             | 16       | True    | 5     | 51.90 ns | 0.158 ns | 0.132 ns |  0.90 |    0.00 | 0.0089 |      - |     152 B |        1.14 |
| AsyncPromise          | 16       | True    | 5     | 59.84 ns | 0.062 ns | 0.052 ns |  1.03 |    0.00 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 16       | True    | 5     | 50.17 ns | 0.118 ns | 0.104 ns |  0.87 |    0.00 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 16       | True    | 5     | 62.89 ns | 0.148 ns | 0.124 ns |  1.09 |    0.00 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **True**    | **6**     | **62.29 ns** | **0.088 ns** | **0.086 ns** |  **1.15** |    **0.01** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 16       | True    | 6     | 50.58 ns | 0.142 ns | 0.139 ns |  0.93 |    0.01 |      - |      - |         - |        0.00 |
| AsyncPromise          | 16       | True    | 6     | 48.74 ns | 0.068 ns | 0.060 ns |  0.90 |    0.01 |      - |      - |         - |        0.00 |
| PlainTask             | 16       | True    | 6     | 54.27 ns | 1.261 ns | 1.239 ns |  1.00 |    0.02 | 0.0089 |      - |     152 B |        1.14 |
| DefaultValueTask      | 16       | True    | 6     | 53.77 ns | 0.233 ns | 0.206 ns |  0.99 |    0.01 | 0.0088 |      - |     152 B |        1.14 |
| ControlAgain          | 16       | True    | 6     | 53.53 ns | 0.164 ns | 0.161 ns |  0.99 |    0.01 | 0.0077 |      - |     133 B |        1.00 |
| Control               | 16       | True    | 6     | 54.33 ns | 0.335 ns | 0.313 ns |  1.00 |    0.01 | 0.0078 |      - |     133 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **True**    | **7**     | **53.21 ns** | **0.282 ns** | **0.250 ns** |  **1.00** |    **0.01** | **0.0078** |      **-** |     **133 B** |        **1.00** |
| ControlAgain          | 16       | True    | 7     | 53.53 ns | 0.204 ns | 0.171 ns |  1.01 |    0.01 | 0.0077 |      - |     133 B |        1.00 |
| DefaultValueTask      | 16       | True    | 7     | 56.84 ns | 0.226 ns | 0.222 ns |  1.07 |    0.01 | 0.0090 |      - |     152 B |        1.14 |
| PlainTask             | 16       | True    | 7     | 55.83 ns | 0.271 ns | 0.240 ns |  1.05 |    0.01 | 0.0089 |      - |     152 B |        1.14 |
| AsyncPromise          | 16       | True    | 7     | 48.93 ns | 0.109 ns | 0.102 ns |  0.92 |    0.00 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 16       | True    | 7     | 54.69 ns | 0.093 ns | 0.083 ns |  1.03 |    0.00 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 16       | True    | 7     | 63.18 ns | 0.101 ns | 0.090 ns |  1.19 |    0.01 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **True**    | **8**     | **61.98 ns** | **0.085 ns** | **0.080 ns** |  **1.14** |    **0.00** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 16       | True    | 8     | 50.29 ns | 0.154 ns | 0.144 ns |  0.92 |    0.00 |      - |      - |         - |        0.00 |
| AsyncPromise          | 16       | True    | 8     | 48.87 ns | 0.071 ns | 0.063 ns |  0.90 |    0.00 |      - |      - |         - |        0.00 |
| PlainTask             | 16       | True    | 8     | 63.28 ns | 0.239 ns | 0.212 ns |  1.16 |    0.01 | 0.0090 |      - |     152 B |        1.14 |
| DefaultValueTask      | 16       | True    | 8     | 53.85 ns | 0.240 ns | 0.236 ns |  0.99 |    0.01 | 0.0089 |      - |     152 B |        1.14 |
| ControlAgain          | 16       | True    | 8     | 54.42 ns | 0.358 ns | 0.335 ns |  1.00 |    0.01 | 0.0078 |      - |     133 B |        1.00 |
| Control               | 16       | True    | 8     | 54.38 ns | 0.235 ns | 0.208 ns |  1.00 |    0.01 | 0.0079 |      - |     133 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **16**       | **True**    | **9**     | **54.66 ns** | **0.421 ns** | **0.374 ns** |  **1.00** |    **0.01** | **0.0079** |      **-** |     **133 B** |        **1.00** |
| ControlAgain          | 16       | True    | 9     | 54.37 ns | 0.272 ns | 0.242 ns |  0.99 |    0.01 | 0.0079 |      - |     133 B |        1.00 |
| DefaultValueTask      | 16       | True    | 9     | 53.84 ns | 0.220 ns | 0.216 ns |  0.99 |    0.01 | 0.0088 |      - |     152 B |        1.14 |
| PlainTask             | 16       | True    | 9     | 55.33 ns | 0.135 ns | 0.120 ns |  1.01 |    0.01 | 0.0091 |      - |     152 B |        1.14 |
| AsyncPromise          | 16       | True    | 9     | 48.96 ns | 0.247 ns | 0.231 ns |  0.90 |    0.01 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 16       | True    | 9     | 55.07 ns | 0.081 ns | 0.068 ns |  1.01 |    0.01 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 16       | True    | 9     | 61.99 ns | 0.109 ns | 0.102 ns |  1.13 |    0.01 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **16**       | **True**    | **10**    | **62.61 ns** | **0.105 ns** | **0.103 ns** |  **1.16** |    **0.01** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 16       | True    | 10    | 50.73 ns | 0.155 ns | 0.145 ns |  0.94 |    0.01 |      - |      - |         - |        0.00 |
| AsyncPromise          | 16       | True    | 10    | 48.20 ns | 0.072 ns | 0.060 ns |  0.90 |    0.00 |      - |      - |         - |        0.00 |
| PlainTask             | 16       | True    | 10    | 53.76 ns | 0.237 ns | 0.233 ns |  1.00 |    0.01 | 0.0088 |      - |     152 B |        1.14 |
| DefaultValueTask      | 16       | True    | 10    | 54.79 ns | 0.196 ns | 0.192 ns |  1.02 |    0.01 | 0.0090 |      - |     152 B |        1.14 |
| ControlAgain          | 16       | True    | 10    | 53.68 ns | 0.357 ns | 0.351 ns |  1.00 |    0.01 | 0.0078 |      - |     133 B |        1.00 |
| Control               | 16       | True    | 10    | 53.74 ns | 0.300 ns | 0.294 ns |  1.00 |    0.01 | 0.0078 |      - |     133 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **False**   | **1**     | **14.73 ns** | **0.029 ns** | **0.026 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 64       | False   | 1     | 14.71 ns | 0.026 ns | 0.024 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 1     | 14.91 ns | 0.027 ns | 0.027 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 1     | 16.40 ns | 0.043 ns | 0.039 ns |  1.11 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 1     | 14.28 ns | 0.023 ns | 0.021 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 64       | False   | 1     | 22.01 ns | 0.029 ns | 0.026 ns |  1.49 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 64       | False   | 1     | 14.57 ns | 0.026 ns | 0.025 ns |  0.99 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **False**   | **2**     | **14.25 ns** | **0.030 ns** | **0.028 ns** |  **0.97** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 64       | False   | 2     | 14.03 ns | 0.028 ns | 0.024 ns |  0.95 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 2     | 14.19 ns | 0.026 ns | 0.026 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 2     | 23.19 ns | 0.052 ns | 0.049 ns |  1.57 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 2     | 14.72 ns | 0.027 ns | 0.024 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 64       | False   | 2     | 14.58 ns | 0.035 ns | 0.031 ns |  0.99 |    0.00 |      - |      - |         - |          NA |
| Control               | 64       | False   | 2     | 14.74 ns | 0.029 ns | 0.029 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **False**   | **3**     | **14.80 ns** | **0.030 ns** | **0.030 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 64       | False   | 3     | 16.20 ns | 0.050 ns | 0.046 ns |  1.09 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 3     | 14.73 ns | 0.022 ns | 0.018 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 3     | 18.15 ns | 0.047 ns | 0.039 ns |  1.23 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 3     | 19.00 ns | 0.030 ns | 0.026 ns |  1.28 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 64       | False   | 3     | 14.40 ns | 0.025 ns | 0.023 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 64       | False   | 3     | 14.27 ns | 0.050 ns | 0.047 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **False**   | **4**     | **14.24 ns** | **0.037 ns** | **0.033 ns** |  **0.97** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 64       | False   | 4     | 14.36 ns | 0.028 ns | 0.025 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 4     | 14.18 ns | 0.021 ns | 0.021 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 4     | 16.60 ns | 0.027 ns | 0.023 ns |  1.13 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 4     | 14.71 ns | 0.038 ns | 0.036 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 64       | False   | 4     | 14.72 ns | 0.043 ns | 0.038 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| Control               | 64       | False   | 4     | 14.74 ns | 0.032 ns | 0.030 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **False**   | **5**     | **14.74 ns** | **0.021 ns** | **0.019 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 64       | False   | 5     | 14.74 ns | 0.050 ns | 0.044 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 5     | 14.92 ns | 0.032 ns | 0.030 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 5     | 16.57 ns | 0.047 ns | 0.042 ns |  1.12 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 5     | 14.23 ns | 0.035 ns | 0.034 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 64       | False   | 5     | 14.02 ns | 0.025 ns | 0.022 ns |  0.95 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 64       | False   | 5     | 14.21 ns | 0.016 ns | 0.013 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **False**   | **6**     | **14.24 ns** | **0.032 ns** | **0.032 ns** |  **0.59** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 64       | False   | 6     | 14.33 ns | 0.037 ns | 0.035 ns |  0.59 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 6     | 14.26 ns | 0.028 ns | 0.026 ns |  0.59 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 6     | 16.43 ns | 0.018 ns | 0.016 ns |  0.68 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 6     | 14.69 ns | 0.022 ns | 0.019 ns |  0.61 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 64       | False   | 6     | 16.09 ns | 0.061 ns | 0.060 ns |  0.66 |    0.00 |      - |      - |         - |          NA |
| Control               | 64       | False   | 6     | 24.22 ns | 0.048 ns | 0.042 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **False**   | **7**     | **14.61 ns** | **0.024 ns** | **0.021 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 64       | False   | 7     | 16.12 ns | 0.050 ns | 0.049 ns |  1.10 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 7     | 14.72 ns | 0.032 ns | 0.031 ns |  1.01 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 7     | 16.40 ns | 0.051 ns | 0.045 ns |  1.12 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 7     | 14.01 ns | 0.017 ns | 0.016 ns |  0.96 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 64       | False   | 7     | 14.30 ns | 0.030 ns | 0.028 ns |  0.98 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 64       | False   | 7     | 18.32 ns | 0.052 ns | 0.048 ns |  1.25 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **False**   | **8**     | **14.23 ns** | **0.035 ns** | **0.032 ns** |  **0.96** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 64       | False   | 8     | 14.05 ns | 0.031 ns | 0.027 ns |  0.95 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 8     | 13.98 ns | 0.022 ns | 0.021 ns |  0.95 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 8     | 17.69 ns | 0.036 ns | 0.035 ns |  1.20 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 8     | 22.37 ns | 0.134 ns | 0.132 ns |  1.52 |    0.01 |      - |      - |         - |          NA |
| ControlAgain          | 64       | False   | 8     | 14.70 ns | 0.028 ns | 0.025 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
| Control               | 64       | False   | 8     | 14.76 ns | 0.052 ns | 0.049 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **False**   | **9**     | **16.11 ns** | **0.009 ns** | **0.008 ns** |  **1.00** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| ControlAgain          | 64       | False   | 9     | 14.73 ns | 0.026 ns | 0.024 ns |  0.91 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 9     | 14.74 ns | 0.040 ns | 0.037 ns |  0.91 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 9     | 17.63 ns | 0.038 ns | 0.037 ns |  1.09 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 9     | 14.18 ns | 0.018 ns | 0.017 ns |  0.88 |    0.00 |      - |      - |         - |          NA |
| PromiseFlowingContext | 64       | False   | 9     | 14.87 ns | 0.038 ns | 0.034 ns |  0.92 |    0.00 |      - |      - |         - |          NA |
| PromiseAsValueTask    | 64       | False   | 9     | 14.26 ns | 0.033 ns | 0.031 ns |  0.88 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **False**   | **10**    | **14.26 ns** | **0.024 ns** | **0.022 ns** |  **0.98** |    **0.00** |      **-** |      **-** |         **-** |          **NA** |
| PromiseFlowingContext | 64       | False   | 10    | 27.19 ns | 0.042 ns | 0.039 ns |  1.87 |    0.00 |      - |      - |         - |          NA |
| AsyncPromise          | 64       | False   | 10    | 14.09 ns | 0.022 ns | 0.019 ns |  0.97 |    0.00 |      - |      - |         - |          NA |
| PlainTask             | 64       | False   | 10    | 15.95 ns | 0.031 ns | 0.027 ns |  1.10 |    0.00 |      - |      - |         - |          NA |
| DefaultValueTask      | 64       | False   | 10    | 21.91 ns | 0.039 ns | 0.038 ns |  1.51 |    0.00 |      - |      - |         - |          NA |
| ControlAgain          | 64       | False   | 10    | 15.96 ns | 0.152 ns | 0.150 ns |  1.10 |    0.01 |      - |      - |         - |          NA |
| Control               | 64       | False   | 10    | 14.56 ns | 0.023 ns | 0.022 ns |  1.00 |    0.00 |      - |      - |         - |          NA |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **True**    | **1**     | **57.06 ns** | **0.231 ns** | **0.204 ns** |  **1.00** |    **0.00** | **0.0086** | **0.0003** |     **147 B** |        **1.00** |
| ControlAgain          | 64       | True    | 1     | 53.43 ns | 0.331 ns | 0.293 ns |  0.94 |    0.01 | 0.0086 | 0.0003 |     147 B |        1.00 |
| DefaultValueTask      | 64       | True    | 1     | 54.08 ns | 0.280 ns | 0.275 ns |  0.95 |    0.01 | 0.0090 | 0.0003 |     152 B |        1.03 |
| PlainTask             | 64       | True    | 1     | 52.54 ns | 0.186 ns | 0.165 ns |  0.92 |    0.00 | 0.0091 | 0.0003 |     152 B |        1.03 |
| AsyncPromise          | 64       | True    | 1     | 60.32 ns | 0.117 ns | 0.115 ns |  1.06 |    0.00 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 64       | True    | 1     | 57.52 ns | 0.115 ns | 0.108 ns |  1.01 |    0.00 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 64       | True    | 1     | 62.89 ns | 0.105 ns | 0.088 ns |  1.10 |    0.00 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **True**    | **2**     | **62.30 ns** | **0.164 ns** | **0.161 ns** |  **1.15** |    **0.00** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 64       | True    | 2     | 50.16 ns | 0.077 ns | 0.075 ns |  0.93 |    0.00 |      - |      - |         - |        0.00 |
| AsyncPromise          | 64       | True    | 2     | 60.26 ns | 0.109 ns | 0.102 ns |  1.11 |    0.00 |      - |      - |         - |        0.00 |
| PlainTask             | 64       | True    | 2     | 56.27 ns | 0.227 ns | 0.212 ns |  1.04 |    0.00 | 0.0090 | 0.0003 |     152 B |        1.03 |
| DefaultValueTask      | 64       | True    | 2     | 53.55 ns | 0.323 ns | 0.286 ns |  0.99 |    0.01 | 0.0088 | 0.0003 |     152 B |        1.03 |
| ControlAgain          | 64       | True    | 2     | 54.10 ns | 0.215 ns | 0.191 ns |  1.00 |    0.00 | 0.0086 | 0.0003 |     147 B |        1.00 |
| Control               | 64       | True    | 2     | 54.08 ns | 0.174 ns | 0.163 ns |  1.00 |    0.00 | 0.0086 | 0.0003 |     147 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **True**    | **3**     | **53.49 ns** | **0.248 ns** | **0.220 ns** |  **1.00** |    **0.01** | **0.0088** | **0.0003** |     **147 B** |        **1.00** |
| ControlAgain          | 64       | True    | 3     | 54.44 ns | 0.226 ns | 0.222 ns |  1.02 |    0.01 | 0.0086 | 0.0003 |     147 B |        1.00 |
| DefaultValueTask      | 64       | True    | 3     | 54.18 ns | 0.301 ns | 0.296 ns |  1.01 |    0.01 | 0.0089 | 0.0003 |     152 B |        1.03 |
| PlainTask             | 64       | True    | 3     | 53.91 ns | 0.162 ns | 0.151 ns |  1.01 |    0.00 | 0.0088 | 0.0003 |     152 B |        1.03 |
| AsyncPromise          | 64       | True    | 3     | 48.98 ns | 0.109 ns | 0.102 ns |  0.92 |    0.00 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 64       | True    | 3     | 50.31 ns | 0.094 ns | 0.083 ns |  0.94 |    0.00 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 64       | True    | 3     | 62.28 ns | 0.175 ns | 0.171 ns |  1.16 |    0.01 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **True**    | **4**     | **62.91 ns** | **0.129 ns** | **0.127 ns** |  **1.18** |    **0.00** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 64       | True    | 4     | 61.40 ns | 0.125 ns | 0.123 ns |  1.15 |    0.00 |      - |      - |         - |        0.00 |
| AsyncPromise          | 64       | True    | 4     | 48.92 ns | 0.076 ns | 0.071 ns |  0.92 |    0.00 |      - |      - |         - |        0.00 |
| PlainTask             | 64       | True    | 4     | 54.66 ns | 0.276 ns | 0.245 ns |  1.03 |    0.01 | 0.0090 | 0.0003 |     152 B |        1.03 |
| DefaultValueTask      | 64       | True    | 4     | 63.61 ns | 0.236 ns | 0.232 ns |  1.19 |    0.01 | 0.0089 | 0.0003 |     152 B |        1.03 |
| ControlAgain          | 64       | True    | 4     | 54.23 ns | 0.167 ns | 0.164 ns |  1.02 |    0.00 | 0.0087 | 0.0003 |     147 B |        1.00 |
| Control               | 64       | True    | 4     | 53.29 ns | 0.199 ns | 0.196 ns |  1.00 |    0.01 | 0.0086 | 0.0003 |     147 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **True**    | **5**     | **54.48 ns** | **0.230 ns** | **0.204 ns** |  **1.00** |    **0.01** | **0.0086** | **0.0003** |     **147 B** |        **1.00** |
| ControlAgain          | 64       | True    | 5     | 53.87 ns | 0.212 ns | 0.199 ns |  0.99 |    0.01 | 0.0086 | 0.0003 |     147 B |        1.00 |
| DefaultValueTask      | 64       | True    | 5     | 54.19 ns | 0.187 ns | 0.175 ns |  0.99 |    0.00 | 0.0089 | 0.0003 |     152 B |        1.03 |
| PlainTask             | 64       | True    | 5     | 52.13 ns | 0.222 ns | 0.207 ns |  0.96 |    0.01 | 0.0088 | 0.0003 |     152 B |        1.03 |
| AsyncPromise          | 64       | True    | 5     | 48.91 ns | 0.121 ns | 0.119 ns |  0.90 |    0.00 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 64       | True    | 5     | 50.26 ns | 0.100 ns | 0.093 ns |  0.92 |    0.00 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 64       | True    | 5     | 61.79 ns | 0.124 ns | 0.116 ns |  1.13 |    0.00 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **True**    | **6**     | **63.52 ns** | **0.097 ns** | **0.095 ns** |  **1.17** |    **0.00** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 64       | True    | 6     | 50.68 ns | 0.078 ns | 0.076 ns |  0.94 |    0.00 |      - |      - |         - |        0.00 |
| AsyncPromise          | 64       | True    | 6     | 48.94 ns | 0.100 ns | 0.098 ns |  0.90 |    0.00 |      - |      - |         - |        0.00 |
| PlainTask             | 64       | True    | 6     | 53.04 ns | 0.314 ns | 0.279 ns |  0.98 |    0.01 | 0.0089 | 0.0003 |     152 B |        1.03 |
| DefaultValueTask      | 64       | True    | 6     | 54.35 ns | 0.221 ns | 0.196 ns |  1.00 |    0.00 | 0.0090 | 0.0003 |     152 B |        1.03 |
| ControlAgain          | 64       | True    | 6     | 53.63 ns | 0.150 ns | 0.147 ns |  0.99 |    0.00 | 0.0086 | 0.0003 |     147 B |        1.00 |
| Control               | 64       | True    | 6     | 54.16 ns | 0.170 ns | 0.159 ns |  1.00 |    0.00 | 0.0086 | 0.0003 |     147 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **True**    | **7**     | **53.56 ns** | **0.166 ns** | **0.163 ns** |  **1.00** |    **0.00** | **0.0088** | **0.0003** |     **147 B** |        **1.00** |
| ControlAgain          | 64       | True    | 7     | 60.54 ns | 0.234 ns | 0.219 ns |  1.13 |    0.01 | 0.0088 | 0.0003 |     147 B |        1.00 |
| DefaultValueTask      | 64       | True    | 7     | 58.22 ns | 0.238 ns | 0.222 ns |  1.09 |    0.01 | 0.0090 | 0.0003 |     152 B |        1.03 |
| PlainTask             | 64       | True    | 7     | 52.08 ns | 0.128 ns | 0.126 ns |  0.97 |    0.00 | 0.0088 | 0.0003 |     152 B |        1.03 |
| AsyncPromise          | 64       | True    | 7     | 52.06 ns | 0.056 ns | 0.055 ns |  0.97 |    0.00 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 64       | True    | 7     | 50.72 ns | 0.100 ns | 0.093 ns |  0.95 |    0.00 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 64       | True    | 7     | 62.85 ns | 0.137 ns | 0.128 ns |  1.17 |    0.00 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **True**    | **8**     | **62.40 ns** | **0.155 ns** | **0.145 ns** |  **1.16** |    **0.00** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 64       | True    | 8     | 50.77 ns | 0.090 ns | 0.089 ns |  0.95 |    0.00 |      - |      - |         - |        0.00 |
| AsyncPromise          | 64       | True    | 8     | 56.40 ns | 0.145 ns | 0.143 ns |  1.05 |    0.00 |      - |      - |         - |        0.00 |
| PlainTask             | 64       | True    | 8     | 60.98 ns | 0.236 ns | 0.209 ns |  1.14 |    0.01 | 0.0088 | 0.0003 |     152 B |        1.03 |
| DefaultValueTask      | 64       | True    | 8     | 54.14 ns | 0.185 ns | 0.173 ns |  1.01 |    0.00 | 0.0089 | 0.0003 |     152 B |        1.03 |
| ControlAgain          | 64       | True    | 8     | 55.11 ns | 0.211 ns | 0.176 ns |  1.03 |    0.00 | 0.0088 | 0.0003 |     147 B |        1.00 |
| Control               | 64       | True    | 8     | 53.61 ns | 0.198 ns | 0.195 ns |  1.00 |    0.00 | 0.0088 | 0.0003 |     147 B |        1.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **Control**               | **64**       | **True**    | **9**     | **53.71 ns** | **0.159 ns** | **0.156 ns** |  **1.00** |    **0.00** | **0.0086** | **0.0003** |     **147 B** |        **1.00** |
| ControlAgain          | 64       | True    | 9     | 54.36 ns | 0.181 ns | 0.160 ns |  1.01 |    0.00 | 0.0087 | 0.0003 |     147 B |        1.00 |
| DefaultValueTask      | 64       | True    | 9     | 52.47 ns | 0.232 ns | 0.217 ns |  0.98 |    0.00 | 0.0089 | 0.0003 |     152 B |        1.03 |
| PlainTask             | 64       | True    | 9     | 53.43 ns | 0.169 ns | 0.149 ns |  0.99 |    0.00 | 0.0089 | 0.0003 |     152 B |        1.03 |
| AsyncPromise          | 64       | True    | 9     | 48.02 ns | 0.086 ns | 0.077 ns |  0.89 |    0.00 |      - |      - |         - |        0.00 |
| PromiseFlowingContext | 64       | True    | 9     | 50.70 ns | 0.139 ns | 0.136 ns |  0.94 |    0.00 |      - |      - |         - |        0.00 |
| PromiseAsValueTask    | 64       | True    | 9     | 63.26 ns | 0.111 ns | 0.098 ns |  1.18 |    0.00 |      - |      - |         - |        0.00 |
|                       |          |         |       |          |          |          |       |         |        |        |           |             |
| **PromiseAsValueTask**    | **64**       | **True**    | **10**    | **63.02 ns** | **0.103 ns** | **0.101 ns** |  **1.16** |    **0.00** |      **-** |      **-** |         **-** |        **0.00** |
| PromiseFlowingContext | 64       | True    | 10    | 50.28 ns | 0.081 ns | 0.079 ns |  0.93 |    0.00 |      - |      - |         - |        0.00 |
| AsyncPromise          | 64       | True    | 10    | 48.37 ns | 0.049 ns | 0.048 ns |  0.89 |    0.00 |      - |      - |         - |        0.00 |
| PlainTask             | 64       | True    | 10    | 52.24 ns | 0.255 ns | 0.226 ns |  0.96 |    0.00 | 0.0089 | 0.0003 |     152 B |        1.03 |
| DefaultValueTask      | 64       | True    | 10    | 54.05 ns | 0.258 ns | 0.229 ns |  1.00 |    0.00 | 0.0089 | 0.0003 |     152 B |        1.03 |
| ControlAgain          | 64       | True    | 10    | 54.06 ns | 0.169 ns | 0.158 ns |  1.00 |    0.00 | 0.0087 | 0.0003 |     147 B |        1.00 |
| Control               | 64       | True    | 10    | 54.22 ns | 0.147 ns | 0.138 ns |  1.00 |    0.00 | 0.0087 | 0.0003 |     147 B |        1.00 |
