```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method            | InFlight | Round | Mean      | Error    | StdDev    | Median    | Gen0   | Allocated |
|------------------ |--------- |------ |----------:|---------:|----------:|----------:|-------:|----------:|
| **ControlGeneric**    | **1**        | **1**     | **327.75 ns** | **7.812 ns** | **23.034 ns** | **334.81 ns** |      **-** |         **-** |
| SharedPoolGeneric | 1        | 1     | 328.84 ns | 8.269 ns | 24.382 ns | 323.13 ns |      - |         - |
| **ControlGeneric**    | **16**       | **1**     | **108.40 ns** | **4.217 ns** | **12.434 ns** | **106.28 ns** | **0.0083** |     **140 B** |
| SharedPoolGeneric | 16       | 1     |  94.45 ns | 0.181 ns |  0.151 ns |  94.48 ns |      - |         - |
