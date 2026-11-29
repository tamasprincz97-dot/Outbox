```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.9974/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 24 logical and 12 physical cores
.NET SDK 11.0.100
  [Host]     : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4
  Job-OEWQXS : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

LaunchCount=3  

```
| Method           | TypeId | Mean      | Error     | StdDev    | Median    | Ratio | RatioSD | Gen0   | Allocated | Alloc Ratio |
|----------------- |------- |----------:|----------:|----------:|----------:|------:|--------:|-------:|----------:|------------:|
| **StringPerMessage** | **1**      | **0.7863 ns** | **0.2073 ns** | **0.6904 ns** | **0.3870 ns** |     **?** |       **?** |      **-** |         **-** |           **?** |
| CachedPerTypeId  | 1      | 1.8533 ns | 0.2265 ns | 0.9882 ns | 1.8576 ns |     ? |       ? |      - |         - |           ? |
|                  |        |           |           |           |           |       |         |        |           |             |
| **StringPerMessage** | **9102**   | **2.6950 ns** | **0.0199 ns** | **0.0348 ns** | **2.6874 ns** |  **1.00** |    **0.02** | **0.0019** |      **32 B** |        **1.00** |
| CachedPerTypeId  | 9102   | 1.2253 ns | 0.0044 ns | 0.0076 ns | 1.2250 ns |  0.45 |    0.01 |      - |         - |        0.00 |
