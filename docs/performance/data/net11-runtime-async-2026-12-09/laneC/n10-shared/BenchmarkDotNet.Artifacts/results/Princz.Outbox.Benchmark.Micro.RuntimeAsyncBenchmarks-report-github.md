```

BenchmarkDotNet v0.15.8, Linux Ubuntu 24.04.5 LTS (Noble Numbat)
AMD Ryzen 9 9900X 4.40GHz, 1 CPU, 20 logical and 10 physical cores
.NET SDK 11.0.100
  [Host] : .NET 10.0.15 (10.0.15, 10.0.1526.53008), X64 RyuJIT x86-64-v4

Toolchain=InProcessEmitToolchain  

```
| Method      | Round | Mean         | Error     | StdDev    | Gen0   | Allocated |
|------------ |------ |-------------:|----------:|----------:|-------:|----------:|
| M1_Bcl      | 1     |     4.582 ns | 0.0188 ns | 0.0176 ns |      - |         - |
| M1_Shared   | 1     |     4.286 ns | 0.0105 ns | 0.0098 ns |      - |         - |
| M1_Plain    | 1     |     4.527 ns | 0.0177 ns | 0.0165 ns |      - |         - |
| M2_Bcl      | 1     |   134.292 ns | 1.8239 ns | 1.7061 ns |      - |         - |
| M2_Shared   | 1     |   141.459 ns | 2.3042 ns | 2.1553 ns |      - |         - |
| M2_Plain    | 1     |   128.675 ns | 1.3523 ns | 1.1292 ns | 0.0071 |     120 B |
| M3x2_Bcl    | 1     |   226.188 ns | 1.9925 ns | 1.8637 ns |      - |       1 B |
| M3x2_Shared | 1     |   231.245 ns | 3.6239 ns | 3.3898 ns |      - |         - |
| M3x2_Plain  | 1     |   313.344 ns | 2.7762 ns | 2.4610 ns | 0.0215 |     360 B |
| M3x4_Bcl    | 1     |   354.289 ns | 1.9037 ns | 1.7807 ns | 0.0142 |     241 B |
| M3x4_Shared | 1     |   370.683 ns | 2.1040 ns | 1.8651 ns |      - |         - |
| M3x4_Plain  | 1     |   531.534 ns | 5.6226 ns | 4.9843 ns | 0.0352 |     600 B |
| M4_Bcl      | 1     |   115.982 ns | 0.8584 ns | 0.8030 ns | 0.0062 |     105 B |
| M4_Shared   | 1     |   101.461 ns | 1.7367 ns | 1.6245 ns |      - |         - |
| M4_Plain    | 1     |   153.357 ns | 0.5445 ns | 0.4251 ns | 0.0071 |     120 B |
| M5_Bcl      | 1     | 2,422.573 ns | 7.5709 ns | 7.0818 ns | 0.0469 |     816 B |
| M5_Shared   | 1     | 2,447.768 ns | 7.8939 ns | 6.9977 ns | 0.0469 |     816 B |
| M5_Plain    | 1     | 2,494.238 ns | 7.3041 ns | 6.8323 ns | 0.0664 |    1128 B |
| M6_Bcl      | 1     |   165.541 ns | 2.1361 ns | 1.8936 ns | 0.0110 |     184 B |
| M6_Shared   | 1     |   172.837 ns | 2.8606 ns | 2.9376 ns | 0.0110 |     184 B |
| M6_Plain    | 1     |   172.081 ns | 0.6423 ns | 0.5363 ns | 0.0181 |     304 B |
