```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 11.0.0 (11.0.0, 11.0.26.53018), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method      | Round | Mean         | Error      | StdDev    | Gen0   | Allocated |
|------------ |------ |-------------:|-----------:|----------:|-------:|----------:|
| M1_Bcl      | 1     |     4.372 ns |  0.0208 ns | 0.0195 ns |      - |         - |
| M1_Shared   | 1     |     4.126 ns |  0.0127 ns | 0.0113 ns |      - |         - |
| M1_Plain    | 1     |     4.338 ns |  0.0104 ns | 0.0092 ns |      - |         - |
| M2_Bcl      | 1     |   109.309 ns |  1.2760 ns | 1.1311 ns |      - |         - |
| M2_Shared   | 1     |   137.977 ns |  2.6399 ns | 2.5927 ns |      - |         - |
| M2_Plain    | 1     |   113.129 ns |  1.8475 ns | 1.5428 ns | 0.0071 |     120 B |
| M3x2_Bcl    | 1     |   200.494 ns |  3.6770 ns | 3.4395 ns |      - |       1 B |
| M3x2_Shared | 1     |   214.182 ns |  1.4916 ns | 1.3223 ns |      - |         - |
| M3x2_Plain  | 1     |   300.033 ns |  3.2338 ns | 2.8667 ns | 0.0215 |     360 B |
| M3x4_Bcl    | 1     |   339.799 ns |  1.3256 ns | 1.0350 ns | 0.0142 |     241 B |
| M3x4_Shared | 1     |   382.881 ns |  1.6442 ns | 1.3730 ns |      - |         - |
| M3x4_Plain  | 1     |   509.096 ns |  4.8933 ns | 4.3377 ns | 0.0352 |     600 B |
| M4_Bcl      | 1     |   115.896 ns |  0.5114 ns | 0.4533 ns | 0.0062 |     105 B |
| M4_Shared   | 1     |   112.667 ns |  1.9696 ns | 1.8423 ns |      - |         - |
| M4_Plain    | 1     |   143.955 ns |  1.4952 ns | 1.3986 ns | 0.0071 |     120 B |
| M5_Bcl      | 1     | 2,021.890 ns | 10.4560 ns | 9.7805 ns | 0.0469 |     816 B |
| M5_Shared   | 1     | 2,037.885 ns |  5.9936 ns | 5.6064 ns | 0.0469 |     816 B |
| M5_Plain    | 1     | 2,090.616 ns |  8.5980 ns | 8.0426 ns | 0.0664 |    1128 B |
| M6_Bcl      | 1     |   147.834 ns |  0.7625 ns | 0.6367 ns | 0.0110 |     184 B |
| M6_Shared   | 1     |   156.102 ns |  1.1622 ns | 0.9073 ns | 0.0110 |     184 B |
| M6_Plain    | 1     |   157.874 ns |  0.9364 ns | 0.7819 ns | 0.0181 |     304 B |
