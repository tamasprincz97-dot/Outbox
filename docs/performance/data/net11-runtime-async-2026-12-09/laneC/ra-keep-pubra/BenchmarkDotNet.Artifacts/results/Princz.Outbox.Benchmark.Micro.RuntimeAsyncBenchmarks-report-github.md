```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method      | Round | Mean         | Error     | StdDev    | Gen0   | Allocated |
|------------ |------ |-------------:|----------:|----------:|-------:|----------:|
| M1_Bcl      | 1     |     1.525 ns | 0.0050 ns | 0.0042 ns | 0.0000 |         - |
| M1_Shared   | 1     |     1.520 ns | 0.0037 ns | 0.0031 ns | 0.0000 |         - |
| M1_Plain    | 1     |     1.517 ns | 0.0061 ns | 0.0051 ns | 0.0000 |         - |
| M2_Bcl      | 1     |    81.533 ns | 0.3934 ns | 0.3487 ns | 0.0038 |      64 B |
| M2_Shared   | 1     |    82.461 ns | 0.1959 ns | 0.1530 ns | 0.0038 |      64 B |
| M2_Plain    | 1     |    82.683 ns | 0.7346 ns | 0.6512 ns | 0.0038 |      64 B |
| M3x2_Bcl    | 1     |   117.255 ns | 1.1491 ns | 1.0749 ns | 0.0115 |     192 B |
| M3x2_Shared | 1     |   116.517 ns | 0.7310 ns | 0.6104 ns | 0.0115 |     192 B |
| M3x2_Plain  | 1     |   117.388 ns | 0.8889 ns | 0.7880 ns | 0.0115 |     192 B |
| M3x4_Bcl    | 1     |   151.532 ns | 0.8927 ns | 0.7913 ns | 0.0190 |     320 B |
| M3x4_Shared | 1     |   152.069 ns | 1.5309 ns | 1.4320 ns | 0.0190 |     320 B |
| M3x4_Plain  | 1     |   152.409 ns | 0.8964 ns | 0.8385 ns | 0.0190 |     320 B |
| M4_Bcl      | 1     |   168.839 ns | 0.8941 ns | 0.7926 ns | 0.0154 |     260 B |
| M4_Shared   | 1     |   168.971 ns | 1.0961 ns | 0.9717 ns | 0.0154 |     260 B |
| M4_Plain    | 1     |   167.154 ns | 0.4711 ns | 0.3933 ns | 0.0154 |     260 B |
| M5_Bcl      | 1     | 1,794.449 ns | 4.5261 ns | 4.2337 ns | 0.0254 |     456 B |
| M5_Shared   | 1     | 1,801.712 ns | 4.8718 ns | 4.5571 ns | 0.0254 |     456 B |
| M5_Plain    | 1     | 1,794.515 ns | 5.0787 ns | 4.7506 ns | 0.0254 |     456 B |
| M6_Bcl      | 1     |   126.285 ns | 0.7539 ns | 0.6683 ns | 0.0146 |     249 B |
| M6_Shared   | 1     |   126.677 ns | 0.2581 ns | 0.2155 ns | 0.0146 |     249 B |
| M6_Plain    | 1     |   125.252 ns | 0.4354 ns | 0.3860 ns | 0.0146 |     249 B |
