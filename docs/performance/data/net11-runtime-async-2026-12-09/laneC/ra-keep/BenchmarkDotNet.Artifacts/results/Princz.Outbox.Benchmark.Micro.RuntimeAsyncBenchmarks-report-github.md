```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method      | Round | Mean         | Error     | StdDev    | Gen0   | Allocated |
|------------ |------ |-------------:|----------:|----------:|-------:|----------:|
| M1_Bcl      | 1     |     3.904 ns | 0.0120 ns | 0.0094 ns |      - |         - |
| M1_Shared   | 1     |     3.520 ns | 0.0116 ns | 0.0108 ns | 0.0000 |         - |
| M1_Plain    | 1     |     1.530 ns | 0.0057 ns | 0.0051 ns | 0.0000 |         - |
| M2_Bcl      | 1     |   148.872 ns | 2.8660 ns | 2.6809 ns |      - |       1 B |
| M2_Shared   | 1     |   144.915 ns | 2.2594 ns | 2.1135 ns |      - |         - |
| M2_Plain    | 1     |    84.372 ns | 0.4702 ns | 0.4168 ns | 0.0038 |      64 B |
| M3x2_Bcl    | 1     |   251.214 ns | 0.8723 ns | 0.7733 ns |      - |       1 B |
| M3x2_Shared | 1     |   251.134 ns | 3.3194 ns | 3.1050 ns |      - |         - |
| M3x2_Plain  | 1     |   120.313 ns | 0.7904 ns | 0.7393 ns | 0.0115 |     192 B |
| M3x4_Bcl    | 1     |   384.548 ns | 2.9545 ns | 2.6190 ns | 0.0142 |     241 B |
| M3x4_Shared | 1     |   405.626 ns | 3.9106 ns | 3.4666 ns |      - |         - |
| M3x4_Plain  | 1     |   157.636 ns | 0.6852 ns | 0.6074 ns | 0.0190 |     320 B |
| M4_Bcl      | 1     |   116.302 ns | 0.5584 ns | 0.9483 ns | 0.0062 |     105 B |
| M4_Shared   | 1     |   109.894 ns | 0.9747 ns | 0.9117 ns |      - |         - |
| M4_Plain    | 1     |   171.101 ns | 0.9191 ns | 0.7176 ns | 0.0154 |     260 B |
| M5_Bcl      | 1     | 3,036.254 ns | 9.7317 ns | 9.1030 ns | 0.0469 |     841 B |
| M5_Shared   | 1     | 3,039.312 ns | 5.5425 ns | 4.9133 ns | 0.0469 |     840 B |
| M5_Plain    | 1     | 1,835.313 ns | 6.0906 ns | 5.6971 ns | 0.0254 |     456 B |
| M6_Bcl      | 1     |   190.036 ns | 2.5956 ns | 2.3009 ns | 0.0110 |     185 B |
| M6_Shared   | 1     |   203.255 ns | 1.5801 ns | 1.4008 ns | 0.0110 |     185 B |
| M6_Plain    | 1     |   130.607 ns | 1.2657 ns | 1.1839 ns | 0.0146 |     249 B |
