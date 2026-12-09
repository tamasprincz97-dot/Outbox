```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method      | Round | Mean         | Error     | StdDev    | Gen0   | Allocated |
|------------ |------ |-------------:|----------:|----------:|-------:|----------:|
| M1_Bcl      | 1     |     4.510 ns | 0.0262 ns | 0.0245 ns |      - |         - |
| M1_Shared   | 1     |     4.203 ns | 0.0122 ns | 0.0108 ns |      - |         - |
| M1_Plain    | 1     |     4.445 ns | 0.0172 ns | 0.0161 ns |      - |         - |
| M2_Bcl      | 1     |   132.107 ns | 2.5880 ns | 3.1782 ns |      - |         - |
| M2_Shared   | 1     |   137.617 ns | 1.4282 ns | 1.1927 ns |      - |         - |
| M2_Plain    | 1     |   128.433 ns | 1.6647 ns | 1.2997 ns | 0.0071 |     120 B |
| M3x2_Bcl    | 1     |   225.229 ns | 2.1766 ns | 2.0360 ns |      - |       1 B |
| M3x2_Shared | 1     |   231.820 ns | 3.1287 ns | 2.9266 ns |      - |         - |
| M3x2_Plain  | 1     |   312.709 ns | 4.6668 ns | 4.3653 ns | 0.0215 |     360 B |
| M3x4_Bcl    | 1     |   344.718 ns | 3.9874 ns | 3.7298 ns | 0.0142 |     241 B |
| M3x4_Shared | 1     |   365.878 ns | 1.5681 ns | 1.3901 ns |      - |         - |
| M3x4_Plain  | 1     |   512.463 ns | 5.1646 ns | 4.5783 ns | 0.0352 |     600 B |
| M4_Bcl      | 1     |   109.785 ns | 2.0710 ns | 1.6169 ns | 0.0062 |     105 B |
| M4_Shared   | 1     |   105.710 ns | 2.0876 ns | 4.1691 ns |      - |         - |
| M4_Plain    | 1     |   151.946 ns | 0.5046 ns | 0.4213 ns | 0.0071 |     120 B |
| M5_Bcl      | 1     | 2,418.269 ns | 5.5858 ns | 4.6644 ns | 0.0469 |     816 B |
| M5_Shared   | 1     | 2,440.257 ns | 8.4625 ns | 7.9158 ns | 0.0469 |     816 B |
| M5_Plain    | 1     | 2,492.724 ns | 8.8652 ns | 7.8587 ns | 0.0664 |    1128 B |
| M6_Bcl      | 1     |   159.082 ns | 1.4574 ns | 1.2170 ns | 0.0110 |     184 B |
| M6_Shared   | 1     |   161.598 ns | 0.9864 ns | 0.8237 ns | 0.0110 |     184 B |
| M6_Plain    | 1     |   168.096 ns | 0.6151 ns | 0.5136 ns | 0.0181 |     304 B |
