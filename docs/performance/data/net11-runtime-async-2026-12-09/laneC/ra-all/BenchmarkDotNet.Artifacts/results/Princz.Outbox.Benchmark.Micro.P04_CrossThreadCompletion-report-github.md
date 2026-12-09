```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method            | InFlight | Round | Mean     | Error   | StdDev  | Gen0   | Gen1   | Allocated |
|------------------ |--------- |------ |---------:|--------:|--------:|-------:|-------:|----------:|
| **ControlGeneric**    | **1**        | **1**     | **375.2 ns** | **7.45 ns** | **7.31 ns** | **0.0205** |      **-** |     **344 B** |
| SharedPoolGeneric | 1        | 1     | 394.2 ns | 2.55 ns | 5.59 ns | 0.0205 |      - |     344 B |
| **ControlGeneric**    | **16**       | **1**     | **110.2 ns** | **0.37 ns** | **0.31 ns** | **0.0205** | **0.0002** |     **344 B** |
| SharedPoolGeneric | 16       | 1     | 109.3 ns | 0.45 ns | 0.40 ns | 0.0205 | 0.0002 |     344 B |
