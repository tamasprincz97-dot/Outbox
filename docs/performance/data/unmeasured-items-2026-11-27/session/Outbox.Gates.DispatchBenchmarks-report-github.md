```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host] : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  base   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  head   : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

LaunchCount=1  

```
| Method              | Job  | PayloadBytes | Round | Mean      | Error     | StdDev    | Ratio | MannWhitney(3%) | RatioSD | Gen0   | Allocated | Alloc Ratio |
|-------------------- |----- |------------- |------ |----------:|----------:|----------:|------:|---------------- |--------:|-------:|----------:|------------:|
| **SynchronousPublish**  | **base** | **512**          | **1**     |  **6.578 μs** | **0.0113 μs** | **0.0101 μs** |  **1.00** | **Baseline**        |    **0.00** |      **-** |      **88 B** |        **1.00** |
| SynchronousPublish  | head | 512          | 1     |  3.459 μs | 0.0050 μs | 0.0047 μs |  0.53 | Faster          |    0.00 | 0.0038 |      88 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| AsynchronousPublish | base | 512          | 1     | 52.551 μs | 0.9825 μs | 1.0090 μs |  1.00 | Baseline        |    0.03 | 0.8545 |   15448 B |        1.00 |
| AsynchronousPublish | head | 512          | 1     | 50.809 μs | 0.3731 μs | 0.3308 μs |  0.97 | Same            |    0.02 | 0.8545 |   15459 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| **SynchronousPublish**  | **head** | **512**          | **2**     |  **3.539 μs** | **0.0088 μs** | **0.0082 μs** |  **0.56** | **Faster**          |    **0.00** | **0.0038** |      **88 B** |        **1.00** |
| SynchronousPublish  | base | 512          | 2     |  6.376 μs | 0.0132 μs | 0.0124 μs |  1.00 | Baseline        |    0.00 |      - |      88 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| AsynchronousPublish | head | 512          | 2     | 50.219 μs | 0.5860 μs | 0.5482 μs |  0.95 | Faster          |    0.01 | 0.8545 |   15461 B |        1.00 |
| AsynchronousPublish | base | 512          | 2     | 53.004 μs | 0.4283 μs | 0.3797 μs |  1.00 | Baseline        |    0.01 | 0.9155 |   15448 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| **SynchronousPublish**  | **base** | **512**          | **3**     |  **5.820 μs** | **0.0094 μs** | **0.0088 μs** |  **1.00** | **Baseline**        |    **0.00** |      **-** |      **88 B** |        **1.00** |
| SynchronousPublish  | head | 512          | 3     |  3.437 μs | 0.0059 μs | 0.0053 μs |  0.59 | Faster          |    0.00 | 0.0038 |      88 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| AsynchronousPublish | base | 512          | 3     | 53.586 μs | 0.3216 μs | 0.2851 μs |  1.00 | Baseline        |    0.01 | 0.9155 |   15444 B |        1.00 |
| AsynchronousPublish | head | 512          | 3     | 51.946 μs | 0.3847 μs | 0.3212 μs |  0.97 | Same            |    0.01 | 0.8545 |   15493 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| **SynchronousPublish**  | **head** | **512**          | **4**     |  **3.474 μs** | **0.0042 μs** | **0.0037 μs** |  **0.60** | **Faster**          |    **0.00** | **0.0038** |      **88 B** |        **1.00** |
| SynchronousPublish  | base | 512          | 4     |  5.804 μs | 0.0066 μs | 0.0058 μs |  1.00 | Baseline        |    0.00 |      - |      88 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| AsynchronousPublish | head | 512          | 4     | 49.560 μs | 0.3245 μs | 0.2710 μs |  0.95 | Faster          |    0.01 | 0.9155 |   15457 B |        1.00 |
| AsynchronousPublish | base | 512          | 4     | 52.051 μs | 0.4579 μs | 0.3824 μs |  1.00 | Baseline        |    0.01 | 0.8545 |   15443 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| **SynchronousPublish**  | **base** | **512**          | **5**     |  **5.824 μs** | **0.0085 μs** | **0.0075 μs** |  **1.00** | **Baseline**        |    **0.00** |      **-** |      **88 B** |        **1.00** |
| SynchronousPublish  | head | 512          | 5     |  3.492 μs | 0.0055 μs | 0.0052 μs |  0.60 | Faster          |    0.00 | 0.0038 |      88 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| AsynchronousPublish | base | 512          | 5     | 51.960 μs | 0.4224 μs | 0.3744 μs |  1.00 | Baseline        |    0.01 | 0.8545 |   15446 B |        1.00 |
| AsynchronousPublish | head | 512          | 5     | 50.128 μs | 0.4213 μs | 0.3735 μs |  0.96 | Same            |    0.01 | 0.8545 |   15457 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| **SynchronousPublish**  | **head** | **512**          | **6**     |  **3.465 μs** | **0.0075 μs** | **0.0070 μs** |  **0.60** | **Faster**          |    **0.00** | **0.0038** |      **88 B** |        **1.00** |
| SynchronousPublish  | base | 512          | 6     |  5.806 μs | 0.0050 μs | 0.0047 μs |  1.00 | Baseline        |    0.00 |      - |      88 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| AsynchronousPublish | head | 512          | 6     | 50.667 μs | 0.4636 μs | 0.4336 μs |  0.97 | Same            |    0.01 | 0.8545 |   15463 B |        1.00 |
| AsynchronousPublish | base | 512          | 6     | 52.079 μs | 0.5600 μs | 0.5238 μs |  1.00 | Baseline        |    0.01 | 0.9155 |   15447 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| **SynchronousPublish**  | **base** | **512**          | **7**     |  **6.598 μs** | **0.0090 μs** | **0.0080 μs** |  **1.00** | **Baseline**        |    **0.00** |      **-** |      **88 B** |        **1.00** |
| SynchronousPublish  | head | 512          | 7     |  3.510 μs | 0.0046 μs | 0.0043 μs |  0.53 | Faster          |    0.00 | 0.0038 |      88 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| AsynchronousPublish | base | 512          | 7     | 52.135 μs | 0.9587 μs | 0.8498 μs |  1.00 | Baseline        |    0.02 | 0.8545 |   15449 B |        1.00 |
| AsynchronousPublish | head | 512          | 7     | 48.753 μs | 0.2550 μs | 0.2260 μs |  0.94 | Same            |    0.02 | 0.9155 |   15454 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| **SynchronousPublish**  | **head** | **512**          | **8**     |  **3.462 μs** | **0.0052 μs** | **0.0046 μs** |  **0.55** | **Faster**          |    **0.00** | **0.0038** |      **88 B** |        **1.00** |
| SynchronousPublish  | base | 512          | 8     |  6.315 μs | 0.0072 μs | 0.0068 μs |  1.00 | Baseline        |    0.00 |      - |      88 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| AsynchronousPublish | head | 512          | 8     | 50.383 μs | 0.2583 μs | 0.2416 μs |  0.96 | Faster          |    0.01 | 0.9155 |   15458 B |        1.00 |
| AsynchronousPublish | base | 512          | 8     | 52.676 μs | 0.3838 μs | 0.3205 μs |  1.00 | Baseline        |    0.01 | 0.8545 |   15450 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| **SynchronousPublish**  | **base** | **512**          | **9**     |  **6.306 μs** | **0.0070 μs** | **0.0066 μs** |  **1.00** | **Baseline**        |    **0.00** |      **-** |      **88 B** |        **1.00** |
| SynchronousPublish  | head | 512          | 9     |  3.517 μs | 0.0060 μs | 0.0056 μs |  0.56 | Faster          |    0.00 | 0.0038 |      88 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| AsynchronousPublish | base | 512          | 9     | 52.548 μs | 0.6852 μs | 0.6074 μs |  1.00 | Baseline        |    0.02 | 0.9155 |   15445 B |        1.00 |
| AsynchronousPublish | head | 512          | 9     | 49.760 μs | 0.6032 μs | 0.5642 μs |  0.95 | Same            |    0.02 | 0.8545 |   15461 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| **SynchronousPublish**  | **head** | **512**          | **10**    |  **3.520 μs** | **0.0050 μs** | **0.0044 μs** |  **0.53** | **Faster**          |    **0.00** | **0.0038** |      **88 B** |        **1.00** |
| SynchronousPublish  | base | 512          | 10    |  6.672 μs | 0.0100 μs | 0.0088 μs |  1.00 | Baseline        |    0.00 |      - |      88 B |        1.00 |
|                     |      |              |       |           |           |           |       |                 |         |        |           |             |
| AsynchronousPublish | head | 512          | 10    | 50.489 μs | 0.4972 μs | 0.4407 μs |  0.95 | Faster          |    0.01 | 0.8545 |   15465 B |        1.00 |
| AsynchronousPublish | base | 512          | 10    | 53.123 μs | 0.6011 μs | 0.5329 μs |  1.00 | Baseline        |    0.01 | 0.9155 |   15450 B |        1.00 |
