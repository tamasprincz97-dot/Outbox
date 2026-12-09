```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method            | InFlight | Round | Mean      | Error    | StdDev    | Gen0   | Allocated |
|------------------ |--------- |------ |----------:|---------:|----------:|-------:|----------:|
| **ControlGeneric**    | **1**        | **1**     | **297.91 ns** | **5.947 ns** |  **8.529 ns** |      **-** |         **-** |
| SharedPoolGeneric | 1        | 1     | 325.86 ns | 6.465 ns | 18.755 ns |      - |         - |
| **ControlGeneric**    | **16**       | **1**     |  **86.15 ns** | **1.720 ns** |  **1.609 ns** | **0.0083** |     **140 B** |
| SharedPoolGeneric | 16       | 1     |  96.77 ns | 0.379 ns |  0.355 ns |      - |         - |
