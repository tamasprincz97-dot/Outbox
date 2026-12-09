```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method      | Round | Mean         | Error     | StdDev    | Gen0   | Allocated |
|------------ |------ |-------------:|----------:|----------:|-------:|----------:|
| M1_Bcl      | 1     |     1.539 ns | 0.0060 ns | 0.0053 ns | 0.0000 |         - |
| M1_Shared   | 1     |     1.529 ns | 0.0052 ns | 0.0046 ns | 0.0000 |         - |
| M1_Plain    | 1     |     1.534 ns | 0.0274 ns | 0.0229 ns | 0.0000 |         - |
| M2_Bcl      | 1     |    83.060 ns | 0.1806 ns | 0.1508 ns | 0.0038 |      64 B |
| M2_Shared   | 1     |    82.985 ns | 0.3430 ns | 0.2864 ns | 0.0038 |      64 B |
| M2_Plain    | 1     |    81.981 ns | 0.3553 ns | 0.3324 ns | 0.0038 |      64 B |
| M3x2_Bcl    | 1     |   116.731 ns | 0.3411 ns | 0.2663 ns | 0.0115 |     192 B |
| M3x2_Shared | 1     |   116.847 ns | 0.3841 ns | 0.2999 ns | 0.0115 |     192 B |
| M3x2_Plain  | 1     |   117.547 ns | 0.3468 ns | 0.2896 ns | 0.0115 |     192 B |
| M3x4_Bcl    | 1     |   152.519 ns | 1.9756 ns | 1.8480 ns | 0.0190 |     320 B |
| M3x4_Shared | 1     |   151.455 ns | 0.4727 ns | 0.4190 ns | 0.0190 |     320 B |
| M3x4_Plain  | 1     |   151.759 ns | 0.4039 ns | 0.3373 ns | 0.0190 |     320 B |
| M4_Bcl      | 1     |   164.107 ns | 0.7824 ns | 0.6108 ns | 0.0154 |     260 B |
| M4_Shared   | 1     |   165.020 ns | 0.7881 ns | 0.6986 ns | 0.0154 |     260 B |
| M4_Plain    | 1     |   166.191 ns | 0.7727 ns | 0.6453 ns | 0.0154 |     260 B |
| M5_Bcl      | 1     | 1,824.236 ns | 4.4125 ns | 3.6846 ns | 0.0254 |     456 B |
| M5_Shared   | 1     | 1,834.103 ns | 3.4973 ns | 3.2714 ns | 0.0254 |     456 B |
| M5_Plain    | 1     | 1,835.165 ns | 2.6911 ns | 2.3856 ns | 0.0254 |     456 B |
| M6_Bcl      | 1     |   128.516 ns | 0.5066 ns | 0.4491 ns | 0.0146 |     249 B |
| M6_Shared   | 1     |   127.702 ns | 0.7103 ns | 0.6644 ns | 0.0146 |     249 B |
| M6_Plain    | 1     |   129.053 ns | 0.5150 ns | 0.4565 ns | 0.0146 |     249 B |
