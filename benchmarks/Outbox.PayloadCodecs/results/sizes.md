# Payload sizes

Generated 2026-11-10 09:58 +01:00 by `dotnet run -c Release -- --sizes`. Runtime 10.0.10, Microsoft Windows 10.0.26200, 24 logical CPUs; GC: Workstation, latency mode Interactive (concurrent=default(true)), default settings.

2,000 distinct messages per set (indexes 0..1999); every message round-tripped through each serializer and compressor. Stored bytes = what would go into the `content` column (including the 4-byte length prefix for raw LZ4 blocks and LZMA). ">2032" = share of messages above PostgreSQL's TOAST_TUPLE_THRESHOLD (2,032 bytes), i.e. rows PostgreSQL would try to compress or move out of line. Compressors were applied to S1, S2, S3 and S8 only. Sorted by mean within each set.

Zstd dictionaries (ZstdSharp DictBuilder, 1,000 training messages from indexes 100000..100999, capacity = clamp(sample bytes / 20, 4 KB, 110 KB)):

| Serializer | Set | Dictionary bytes |
|---|---|---:|
| S1-STJ | Small | 13,384 |
| S2-MP-Std | Small | 6,692 |
| S3-MP-Native | Small | 4,692 |
| S8-MemPack-Utf8 | Small | 6,092 |
| S1-STJ | Medium | 103,406 |
| S2-MP-Std | Medium | 60,847 |
| S3-MP-Native | Medium | 61,767 |
| S8-MemPack-Utf8 | Medium | 76,351 |
| S1-STJ | Large | 112,640 |
| S2-MP-Std | Large | 112,640 |
| S3-MP-Native | Large | 112,640 |
| S8-MemPack-Utf8 | Large | 112,640 |
| S1-STJ | Mix | 67,233 |
| S2-MP-Std | Mix | 40,082 |
| S3-MP-Native | Mix | 39,770 |
| S8-MemPack-Utf8 | Mix | 48,687 |

## Small

| Serializer | Compressor | Mean B | % of S1 | p50 | p95 | Max | >2032 |
|---|---|---:|---:|---:|---:|---:|---:|
| S8-MemPack-Utf8 | Zstd3-Dict | 68 | 26% | 68 | 74 | 80 | 0.0% |
| S3-MP-Native | Zstd3-Dict | 69 | 26% | 68 | 73 | 78 | 0.0% |
| S2-MP-Std | Zstd3-Dict | 75 | 28% | 75 | 80 | 87 | 0.0% |
| S1-STJ | Zstd3-Dict | 83 | 31% | 83 | 89 | 95 | 0.0% |
| S3-MP-Native | none | 94 | 35% | 81 | 120 | 122 | 0.0% |
| S3-MP-Native | Snappy | 97 | 36% | 84 | 123 | 125 | 0.0% |
| S3-MP-Native | Brotli11 | 97 | 36% | 85 | 124 | 126 | 0.0% |
| S3-MP-Native | Brotli1 | 98 | 37% | 85 | 124 | 126 | 0.0% |
| S3-MP-Native | Brotli4 | 98 | 37% | 85 | 124 | 126 | 0.0% |
| S3-MP-Native | LZ4-K4os-Fast | 100 | 37% | 87 | 126 | 128 | 0.0% |
| S3-MP-Native | LZ4-K4os-HC9 | 100 | 37% | 87 | 126 | 128 | 0.0% |
| S3-MP-Native | LZ4-Native-Block | 100 | 37% | 87 | 126 | 128 | 0.0% |
| S3-MP-Native | Zstd1 | 103 | 38% | 90 | 129 | 131 | 0.0% |
| S3-MP-Native | Zstd3 | 103 | 38% | 90 | 129 | 131 | 0.0% |
| S3-MP-Native | Zstd19 | 103 | 38% | 90 | 129 | 131 | 0.0% |
| S3-MP-Native | Zstd3-Native | 103 | 38% | 90 | 129 | 131 | 0.0% |
| S4-MP-Unsafe | none | 104 | 39% | 91 | 130 | 132 | 0.0% |
| S3-MP-Native | ZLib6 | 104 | 39% | 92 | 131 | 133 | 0.0% |
| S3-MP-Native | ZLib1 | 104 | 39% | 92 | 132 | 134 | 0.0% |
| S3-MP-Native | LZMA | 105 | 39% | 94 | 131 | 135 | 0.0% |
| S8-MemPack-Utf8 | LZMA | 116 | 43% | 105 | 143 | 147 | 0.0% |
| S8-MemPack-Utf8 | Snappy | 118 | 44% | 105 | 149 | 151 | 0.0% |
| S8-MemPack-Utf8 | LZ4-K4os-HC9 | 121 | 45% | 108 | 150 | 152 | 0.0% |
| S8-MemPack-Utf8 | none | 122 | 46% | 108 | 150 | 152 | 0.0% |
| S8-MemPack-Utf8 | LZ4-K4os-Fast | 122 | 46% | 109 | 151 | 154 | 0.0% |
| S8-MemPack-Utf8 | LZ4-Native-Block | 122 | 46% | 109 | 151 | 154 | 0.0% |
| S8-MemPack-Utf8 | Brotli4 | 123 | 46% | 112 | 150 | 155 | 0.0% |
| S10-MemPack-Brotli4 | none | 123 | 46% | 112 | 150 | 155 | 0.0% |
| S8-MemPack-Utf8 | Brotli11 | 123 | 46% | 112 | 154 | 156 | 0.0% |
| S8-MemPack-Utf8 | ZLib6 | 124 | 46% | 111 | 153 | 157 | 0.0% |
| S8-MemPack-Utf8 | ZLib1 | 124 | 46% | 111 | 153 | 157 | 0.0% |
| S8-MemPack-Utf8 | Zstd19 | 124 | 46% | 111 | 154 | 157 | 0.0% |
| S2-MP-Std | Brotli11 | 125 | 47% | 122 | 144 | 159 | 0.0% |
| S2-MP-Std | Brotli4 | 125 | 47% | 116 | 148 | 154 | 0.0% |
| S8-MemPack-Utf8 | Brotli1 | 126 | 47% | 112 | 154 | 156 | 0.0% |
| S10-MemPack-Brotli1 | none | 126 | 47% | 112 | 154 | 156 | 0.0% |
| S8-MemPack-Utf8 | Zstd3 | 128 | 48% | 117 | 159 | 161 | 0.0% |
| S8-MemPack-Utf8 | Zstd3-Native | 128 | 48% | 117 | 159 | 161 | 0.0% |
| S8-MemPack-Utf8 | Zstd1 | 128 | 48% | 117 | 159 | 161 | 0.0% |
| S2-MP-Std | Zstd19 | 133 | 50% | 122 | 157 | 162 | 0.0% |
| S2-MP-Std | none | 134 | 50% | 121 | 160 | 162 | 0.0% |
| S2-MP-Std | LZMA | 134 | 50% | 124 | 158 | 163 | 0.0% |
| S2-MP-Std | ZLib6 | 136 | 51% | 127 | 159 | 165 | 0.0% |
| S2-MP-Std | Snappy | 137 | 51% | 124 | 164 | 166 | 0.0% |
| S2-MP-Std | Zstd1 | 137 | 51% | 126 | 163 | 171 | 0.0% |
| S2-MP-Std | Zstd3 | 137 | 51% | 126 | 163 | 171 | 0.0% |
| S2-MP-Std | Zstd3-Native | 137 | 51% | 126 | 163 | 171 | 0.0% |
| S2-MP-Std | Brotli1 | 138 | 52% | 125 | 164 | 166 | 0.0% |
| S2-MP-Std | LZ4-K4os-HC9 | 140 | 52% | 127 | 166 | 168 | 0.0% |
| S2-MP-Std | LZ4-K4os-Fast | 140 | 52% | 127 | 166 | 168 | 0.0% |
| S2-MP-Std | LZ4-Native-Block | 140 | 52% | 127 | 166 | 168 | 0.0% |
| S2-MP-Std | ZLib1 | 142 | 53% | 130 | 169 | 172 | 0.0% |
| S6-MP-Lz4Block | none | 144 | 54% | 131 | 170 | 172 | 0.0% |
| S7-MP-Lz4BlockArray | none | 145 | 54% | 132 | 172 | 174 | 0.0% |
| S9-MemPack-Utf16 | none | 156 | 58% | 131 | 207 | 209 | 0.0% |
| S3-MP-Native | BZip2 | 163 | 61% | 154 | 196 | 202 | 0.0% |
| S2-MP-Std | BZip2 | 173 | 65% | 164 | 197 | 209 | 0.0% |
| S8-MemPack-Utf8 | BZip2 | 176 | 66% | 166 | 206 | 213 | 0.0% |
| S1-STJ | Brotli11 | 187 | 70% | 185 | 201 | 214 | 0.0% |
| S1-STJ | Brotli4 | 201 | 75% | 195 | 220 | 228 | 0.0% |
| S1-STJ | ZLib6 | 209 | 78% | 202 | 230 | 236 | 0.0% |
| S1-STJ | Zstd19 | 212 | 79% | 203 | 234 | 241 | 0.0% |
| S1-STJ | Zstd3 | 214 | 80% | 205 | 242 | 250 | 0.0% |
| S1-STJ | Zstd3-Native | 214 | 80% | 205 | 242 | 250 | 0.0% |
| S1-STJ | Zstd1 | 216 | 81% | 206 | 243 | 251 | 0.0% |
| S5-MP-Contractless | none | 220 | 82% | 207 | 246 | 248 | 0.0% |
| S1-STJ | LZMA | 220 | 82% | 213 | 242 | 248 | 0.0% |
| S1-STJ | Brotli1 | 226 | 84% | 218 | 248 | 256 | 0.0% |
| S1-STJ | ZLib1 | 251 | 94% | 240 | 277 | 284 | 0.0% |
| S1-STJ | BZip2 | 255 | 95% | 249 | 279 | 293 | 0.0% |
| S1-STJ | LZ4-K4os-HC9 | 260 | 97% | 248 | 286 | 292 | 0.0% |
| S1-STJ | LZ4-K4os-Fast | 260 | 97% | 249 | 287 | 294 | 0.0% |
| S1-STJ | LZ4-Native-Block | 260 | 97% | 249 | 287 | 294 | 0.0% |
| S1-STJ | Snappy | 260 | 97% | 249 | 288 | 296 | 0.0% |
| S1-STJ | none | 268 | 100% | 255 | 294 | 301 | 0.0% |

## Medium

| Serializer | Compressor | Mean B | % of S1 | p50 | p95 | Max | >2032 |
|---|---|---:|---:|---:|---:|---:|---:|
| S3-MP-Native | Zstd3-Dict | 350 | 17% | 349 | 371 | 392 | 0.0% |
| S2-MP-Std | Zstd3-Dict | 377 | 18% | 375 | 401 | 421 | 0.0% |
| S8-MemPack-Utf8 | Zstd3-Dict | 381 | 18% | 379 | 406 | 442 | 0.0% |
| S1-STJ | Zstd3-Dict | 408 | 20% | 406 | 434 | 464 | 0.0% |
| S3-MP-Native | Brotli11 | 754 | 36% | 758 | 799 | 840 | 0.0% |
| S2-MP-Std | Brotli11 | 764 | 37% | 766 | 812 | 846 | 0.0% |
| S3-MP-Native | LZMA | 811 | 39% | 822 | 871 | 918 | 0.0% |
| S8-MemPack-Utf8 | Brotli11 | 841 | 41% | 845 | 894 | 948 | 0.0% |
| S3-MP-Native | Brotli4 | 858 | 42% | 862 | 931 | 989 | 0.0% |
| S3-MP-Native | Zstd19 | 865 | 42% | 875 | 926 | 968 | 0.0% |
| S3-MP-Native | Zstd3 | 869 | 42% | 877 | 931 | 973 | 0.0% |
| S3-MP-Native | Zstd3-Native | 869 | 42% | 877 | 931 | 973 | 0.0% |
| S3-MP-Native | ZLib6 | 870 | 42% | 878 | 928 | 968 | 0.0% |
| S2-MP-Std | ZLib6 | 875 | 42% | 883 | 935 | 986 | 0.0% |
| S2-MP-Std | LZMA | 880 | 43% | 888 | 943 | 996 | 0.0% |
| S3-MP-Native | Zstd1 | 885 | 43% | 893 | 945 | 994 | 0.0% |
| S2-MP-Std | Brotli4 | 886 | 43% | 891 | 957 | 1,011 | 0.0% |
| S2-MP-Std | Zstd19 | 886 | 43% | 894 | 947 | 997 | 0.0% |
| S2-MP-Std | Zstd3 | 886 | 43% | 894 | 949 | 1,001 | 0.0% |
| S2-MP-Std | Zstd3-Native | 886 | 43% | 894 | 949 | 1,001 | 0.0% |
| S2-MP-Std | Zstd1 | 889 | 43% | 897 | 952 | 1,004 | 0.0% |
| S8-MemPack-Utf8 | LZMA | 894 | 43% | 903 | 957 | 1,014 | 0.0% |
| S2-MP-Std | Brotli1 | 929 | 45% | 938 | 995 | 1,051 | 0.0% |
| S8-MemPack-Utf8 | Brotli4 | 942 | 46% | 948 | 1,011 | 1,079 | 0.0% |
| S10-MemPack-Brotli4 | none | 942 | 46% | 948 | 1,011 | 1,079 | 0.0% |
| S3-MP-Native | Brotli1 | 946 | 46% | 953 | 1,009 | 1,050 | 0.0% |
| S8-MemPack-Utf8 | Zstd19 | 956 | 46% | 965 | 1,019 | 1,069 | 0.0% |
| S3-MP-Native | ZLib1 | 963 | 47% | 977 | 1,043 | 1,104 | 0.0% |
| S3-MP-Native | LZ4-K4os-HC9 | 970 | 47% | 985 | 1,053 | 1,107 | 0.0% |
| S1-STJ | Brotli11 | 974 | 47% | 976 | 1,021 | 1,057 | 0.0% |
| S8-MemPack-Utf8 | ZLib6 | 978 | 47% | 987 | 1,042 | 1,091 | 0.0% |
| S2-MP-Std | BZip2 | 986 | 48% | 987 | 1,058 | 1,093 | 0.0% |
| S8-MemPack-Utf8 | Zstd1 | 991 | 48% | 998 | 1,058 | 1,114 | 0.0% |
| S8-MemPack-Utf8 | Zstd3 | 991 | 48% | 1,001 | 1,059 | 1,106 | 0.0% |
| S8-MemPack-Utf8 | Zstd3-Native | 991 | 48% | 1,001 | 1,059 | 1,106 | 0.0% |
| S3-MP-Native | BZip2 | 1,008 | 49% | 1,015 | 1,071 | 1,118 | 0.0% |
| S3-MP-Native | LZ4-K4os-Fast | 1,012 | 49% | 1,026 | 1,095 | 1,145 | 0.0% |
| S3-MP-Native | LZ4-Native-Block | 1,012 | 49% | 1,026 | 1,095 | 1,145 | 0.0% |
| S3-MP-Native | Snappy | 1,054 | 51% | 1,058 | 1,171 | 1,323 | 0.0% |
| S8-MemPack-Utf8 | Brotli1 | 1,057 | 51% | 1,065 | 1,127 | 1,188 | 0.0% |
| S10-MemPack-Brotli1 | none | 1,057 | 51% | 1,065 | 1,127 | 1,188 | 0.0% |
| S8-MemPack-Utf8 | BZip2 | 1,080 | 52% | 1,079 | 1,170 | 1,210 | 0.0% |
| S2-MP-Std | ZLib1 | 1,087 | 53% | 1,098 | 1,172 | 1,242 | 0.0% |
| S2-MP-Std | LZ4-K4os-HC9 | 1,106 | 53% | 1,119 | 1,193 | 1,260 | 0.0% |
| S8-MemPack-Utf8 | ZLib1 | 1,114 | 54% | 1,127 | 1,202 | 1,266 | 0.0% |
| S2-MP-Std | LZ4-K4os-Fast | 1,121 | 54% | 1,132 | 1,210 | 1,285 | 0.0% |
| S2-MP-Std | LZ4-Native-Block | 1,121 | 54% | 1,132 | 1,210 | 1,285 | 0.0% |
| S6-MP-Lz4Block | none | 1,127 | 55% | 1,138 | 1,219 | 1,299 | 0.0% |
| S1-STJ | Brotli4 | 1,128 | 55% | 1,135 | 1,187 | 1,230 | 0.0% |
| S7-MP-Lz4BlockArray | none | 1,130 | 55% | 1,141 | 1,222 | 1,302 | 0.0% |
| S8-MemPack-Utf8 | LZ4-K4os-HC9 | 1,136 | 55% | 1,150 | 1,225 | 1,294 | 0.0% |
| S1-STJ | ZLib6 | 1,150 | 56% | 1,158 | 1,208 | 1,247 | 0.0% |
| S1-STJ | Zstd19 | 1,160 | 56% | 1,168 | 1,218 | 1,256 | 0.0% |
| S1-STJ | LZMA | 1,172 | 57% | 1,180 | 1,232 | 1,276 | 0.0% |
| S8-MemPack-Utf8 | LZ4-K4os-Fast | 1,176 | 57% | 1,189 | 1,268 | 1,341 | 0.0% |
| S8-MemPack-Utf8 | LZ4-Native-Block | 1,176 | 57% | 1,189 | 1,268 | 1,341 | 0.0% |
| S8-MemPack-Utf8 | Snappy | 1,178 | 57% | 1,190 | 1,275 | 1,476 | 0.0% |
| S1-STJ | Zstd1 | 1,187 | 57% | 1,194 | 1,248 | 1,305 | 0.0% |
| S1-STJ | Zstd3 | 1,189 | 58% | 1,197 | 1,247 | 1,289 | 0.0% |
| S1-STJ | Zstd3-Native | 1,189 | 58% | 1,197 | 1,247 | 1,289 | 0.0% |
| S2-MP-Std | Snappy | 1,195 | 58% | 1,209 | 1,291 | 1,362 | 0.0% |
| S2-MP-Std | none | 1,216 | 59% | 1,237 | 1,297 | 1,357 | 0.0% |
| S1-STJ | Brotli1 | 1,230 | 60% | 1,237 | 1,292 | 1,334 | 0.0% |
| S3-MP-Native | none | 1,234 | 60% | 1,259 | 1,306 | 1,361 | 0.0% |
| S1-STJ | BZip2 | 1,246 | 60% | 1,255 | 1,298 | 1,324 | 0.0% |
| S4-MP-Unsafe | none | 1,249 | 60% | 1,271 | 1,331 | 1,391 | 0.0% |
| S1-STJ | ZLib1 | 1,522 | 74% | 1,533 | 1,607 | 1,673 | 0.0% |
| S8-MemPack-Utf8 | none | 1,526 | 74% | 1,549 | 1,604 | 1,656 | 0.0% |
| S1-STJ | LZ4-K4os-HC9 | 1,582 | 77% | 1,595 | 1,670 | 1,730 | 0.0% |
| S1-STJ | LZ4-K4os-Fast | 1,615 | 78% | 1,626 | 1,705 | 1,772 | 0.0% |
| S1-STJ | LZ4-Native-Block | 1,615 | 78% | 1,626 | 1,705 | 1,772 | 0.0% |
| S1-STJ | Snappy | 1,627 | 79% | 1,636 | 1,718 | 1,780 | 0.0% |
| S5-MP-Contractless | none | 1,777 | 86% | 1,798 | 1,858 | 1,918 | 0.0% |
| S1-STJ | none | 2,067 | 100% | 2,085 | 2,149 | 2,203 | 68.8% |
| S9-MemPack-Utf16 | none | 2,146 | 104% | 2,197 | 2,285 | 2,379 | 70.2% |

## Large

| Serializer | Compressor | Mean B | % of S1 | p50 | p95 | Max | >2032 |
|---|---|---:|---:|---:|---:|---:|---:|
| S3-MP-Native | Zstd3-Dict | 953 | 17% | 952 | 979 | 1,009 | 0.0% |
| S8-MemPack-Utf8 | Zstd3-Dict | 1,023 | 18% | 1,022 | 1,053 | 1,081 | 0.0% |
| S2-MP-Std | Zstd3-Dict | 1,051 | 19% | 1,050 | 1,084 | 1,110 | 0.0% |
| S1-STJ | Zstd3-Dict | 1,092 | 19% | 1,091 | 1,121 | 1,150 | 0.0% |
| S3-MP-Native | Brotli11 | 1,500 | 27% | 1,503 | 1,550 | 1,586 | 0.0% |
| S2-MP-Std | Brotli11 | 1,582 | 28% | 1,585 | 1,630 | 1,676 | 0.0% |
| S8-MemPack-Utf8 | Brotli11 | 1,614 | 29% | 1,616 | 1,664 | 1,715 | 0.0% |
| S3-MP-Native | LZMA | 1,615 | 29% | 1,624 | 1,674 | 1,710 | 0.0% |
| S3-MP-Native | Brotli4 | 1,703 | 30% | 1,703 | 1,792 | 1,877 | 0.0% |
| S3-MP-Native | Zstd19 | 1,704 | 30% | 1,712 | 1,762 | 1,805 | 0.0% |
| S8-MemPack-Utf8 | LZMA | 1,723 | 30% | 1,730 | 1,785 | 1,817 | 0.0% |
| S3-MP-Native | ZLib6 | 1,729 | 31% | 1,738 | 1,787 | 1,827 | 0.0% |
| S3-MP-Native | Zstd3 | 1,733 | 31% | 1,743 | 1,795 | 1,832 | 0.0% |
| S3-MP-Native | Zstd3-Native | 1,733 | 31% | 1,743 | 1,795 | 1,832 | 0.0% |
| S3-MP-Native | Zstd1 | 1,754 | 31% | 1,764 | 1,818 | 1,861 | 0.0% |
| S2-MP-Std | LZMA | 1,783 | 32% | 1,791 | 1,845 | 1,885 | 0.0% |
| S1-STJ | Brotli11 | 1,788 | 32% | 1,790 | 1,839 | 1,884 | 0.0% |
| S2-MP-Std | ZLib6 | 1,799 | 32% | 1,807 | 1,859 | 1,893 | 0.0% |
| S2-MP-Std | Zstd19 | 1,809 | 32% | 1,817 | 1,868 | 1,907 | 0.0% |
| S8-MemPack-Utf8 | Zstd19 | 1,811 | 32% | 1,819 | 1,875 | 1,912 | 0.0% |
| S8-MemPack-Utf8 | Brotli4 | 1,831 | 32% | 1,836 | 1,902 | 1,966 | 0.0% |
| S10-MemPack-Brotli4 | none | 1,831 | 32% | 1,836 | 1,902 | 1,966 | 0.0% |
| S2-MP-Std | Zstd3 | 1,846 | 33% | 1,856 | 1,908 | 1,948 | 0.0% |
| S2-MP-Std | Zstd3-Native | 1,846 | 33% | 1,856 | 1,908 | 1,948 | 0.0% |
| S2-MP-Std | Zstd1 | 1,860 | 33% | 1,868 | 1,923 | 1,960 | 0.0% |
| S2-MP-Std | Brotli4 | 1,860 | 33% | 1,860 | 1,956 | 2,041 | 0.1% |
| S3-MP-Native | Brotli1 | 1,879 | 33% | 1,887 | 1,949 | 2,006 | 0.0% |
| S8-MemPack-Utf8 | ZLib6 | 1,884 | 33% | 1,891 | 1,950 | 1,984 | 0.0% |
| S8-MemPack-Utf8 | Zstd3 | 1,904 | 34% | 1,912 | 1,974 | 2,021 | 0.0% |
| S8-MemPack-Utf8 | Zstd3-Native | 1,904 | 34% | 1,912 | 1,974 | 2,021 | 0.0% |
| S2-MP-Std | Brotli1 | 1,924 | 34% | 1,931 | 2,000 | 2,071 | 1.1% |
| S8-MemPack-Utf8 | Zstd1 | 1,926 | 34% | 1,933 | 1,997 | 2,038 | 0.2% |
| S3-MP-Native | LZ4-K4os-HC9 | 1,944 | 34% | 1,959 | 2,022 | 2,066 | 2.2% |
| S3-MP-Native | ZLib1 | 1,960 | 35% | 1,972 | 2,040 | 2,083 | 7.2% |
| S2-MP-Std | BZip2 | 1,968 | 35% | 1,975 | 2,029 | 2,070 | 3.5% |
| S3-MP-Native | BZip2 | 2,016 | 36% | 2,029 | 2,105 | 2,156 | 48.3% |
| S1-STJ | Brotli4 | 2,037 | 36% | 2,042 | 2,099 | 2,142 | 58.5% |
| S1-STJ | LZMA | 2,050 | 36% | 2,057 | 2,109 | 2,146 | 67.1% |
| S8-MemPack-Utf8 | Brotli1 | 2,052 | 36% | 2,057 | 2,126 | 2,170 | 67.0% |
| S10-MemPack-Brotli1 | none | 2,052 | 36% | 2,057 | 2,126 | 2,170 | 67.0% |
| S1-STJ | Zstd19 | 2,061 | 36% | 2,068 | 2,120 | 2,162 | 73.0% |
| S1-STJ | ZLib6 | 2,079 | 37% | 2,086 | 2,137 | 2,175 | 81.8% |
| S3-MP-Native | LZ4-K4os-Fast | 2,117 | 37% | 2,130 | 2,202 | 2,253 | 88.4% |
| S3-MP-Native | LZ4-Native-Block | 2,117 | 37% | 2,130 | 2,202 | 2,253 | 88.4% |
| S8-MemPack-Utf8 | BZip2 | 2,134 | 38% | 2,139 | 2,205 | 2,261 | 98.7% |
| S1-STJ | Zstd3 | 2,140 | 38% | 2,147 | 2,203 | 2,248 | 99.5% |
| S1-STJ | Zstd3-Native | 2,140 | 38% | 2,147 | 2,203 | 2,248 | 99.5% |
| S1-STJ | Zstd1 | 2,150 | 38% | 2,159 | 2,214 | 2,263 | 99.7% |
| S3-MP-Native | Snappy | 2,165 | 38% | 2,159 | 2,327 | 2,865 | 92.5% |
| S8-MemPack-Utf8 | LZ4-K4os-HC9 | 2,170 | 38% | 2,183 | 2,256 | 2,295 | 99.0% |
| S8-MemPack-Utf8 | ZLib1 | 2,191 | 39% | 2,202 | 2,276 | 2,328 | 99.8% |
| S1-STJ | BZip2 | 2,234 | 40% | 2,242 | 2,291 | 2,325 | 100.0% |
| S1-STJ | Brotli1 | 2,264 | 40% | 2,271 | 2,331 | 2,390 | 100.0% |
| S8-MemPack-Utf8 | Snappy | 2,319 | 41% | 2,329 | 2,414 | 2,535 | 100.0% |
| S8-MemPack-Utf8 | LZ4-K4os-Fast | 2,345 | 41% | 2,357 | 2,434 | 2,481 | 100.0% |
| S8-MemPack-Utf8 | LZ4-Native-Block | 2,345 | 41% | 2,357 | 2,434 | 2,481 | 100.0% |
| S2-MP-Std | ZLib1 | 2,362 | 42% | 2,374 | 2,444 | 2,497 | 100.0% |
| S2-MP-Std | LZ4-K4os-HC9 | 2,426 | 43% | 2,439 | 2,511 | 2,565 | 100.0% |
| S2-MP-Std | LZ4-K4os-Fast | 2,484 | 44% | 2,495 | 2,575 | 2,710 | 100.0% |
| S2-MP-Std | LZ4-Native-Block | 2,484 | 44% | 2,495 | 2,575 | 2,710 | 100.0% |
| S6-MP-Lz4Block | none | 2,503 | 44% | 2,514 | 2,597 | 2,674 | 100.0% |
| S7-MP-Lz4BlockArray | none | 2,506 | 44% | 2,517 | 2,600 | 2,677 | 100.0% |
| S2-MP-Std | Snappy | 2,860 | 51% | 2,747 | 3,585 | 3,703 | 100.0% |
| S1-STJ | ZLib1 | 2,863 | 51% | 2,874 | 2,948 | 3,005 | 100.0% |
| S1-STJ | LZ4-K4os-HC9 | 2,918 | 52% | 2,930 | 3,002 | 3,055 | 100.0% |
| S1-STJ | Snappy | 3,074 | 54% | 3,085 | 3,173 | 3,291 | 100.0% |
| S1-STJ | LZ4-K4os-Fast | 3,078 | 54% | 3,088 | 3,167 | 3,231 | 100.0% |
| S1-STJ | LZ4-Native-Block | 3,078 | 54% | 3,088 | 3,167 | 3,231 | 100.0% |
| S2-MP-Std | none | 3,576 | 63% | 3,590 | 3,670 | 3,742 | 100.0% |
| S3-MP-Native | none | 3,696 | 65% | 3,712 | 3,785 | 3,849 | 100.0% |
| S4-MP-Unsafe | none | 3,711 | 66% | 3,724 | 3,805 | 3,879 | 100.0% |
| S8-MemPack-Utf8 | none | 4,435 | 78% | 4,450 | 4,526 | 4,597 | 100.0% |
| S5-MP-Contractless | none | 5,009 | 89% | 5,023 | 5,103 | 5,175 | 100.0% |
| S1-STJ | none | 5,650 | 100% | 5,662 | 5,746 | 5,828 | 100.0% |
| S9-MemPack-Utf16 | none | 6,259 | 111% | 6,291 | 6,431 | 6,555 | 100.0% |

## Mix

| Serializer | Compressor | Mean B | % of S1 | p50 | p95 | Max | >2032 |
|---|---|---:|---:|---:|---:|---:|---:|
| S3-MP-Native | Zstd3-Dict | 247 | 18% | 73 | 973 | 1,010 | 0.0% |
| S8-MemPack-Utf8 | Zstd3-Dict | 264 | 20% | 79 | 1,043 | 1,087 | 0.0% |
| S2-MP-Std | Zstd3-Dict | 269 | 20% | 79 | 1,080 | 1,127 | 0.0% |
| S1-STJ | Zstd3-Dict | 285 | 21% | 90 | 1,104 | 1,151 | 0.0% |
| S3-MP-Native | Brotli11 | 435 | 32% | 122 | 1,508 | 1,572 | 0.0% |
| S2-MP-Std | Brotli11 | 463 | 34% | 135 | 1,589 | 1,648 | 0.0% |
| S3-MP-Native | LZMA | 469 | 35% | 128 | 1,627 | 1,709 | 0.0% |
| S3-MP-Native | Brotli4 | 488 | 36% | 124 | 1,710 | 1,822 | 0.0% |
| S8-MemPack-Utf8 | Brotli11 | 489 | 36% | 151 | 1,620 | 1,688 | 0.0% |
| S3-MP-Native | Zstd19 | 493 | 37% | 129 | 1,718 | 1,789 | 0.0% |
| S3-MP-Native | Zstd3 | 497 | 37% | 129 | 1,748 | 1,816 | 0.0% |
| S3-MP-Native | Zstd3-Native | 497 | 37% | 129 | 1,748 | 1,816 | 0.0% |
| S3-MP-Native | ZLib6 | 497 | 37% | 128 | 1,742 | 1,813 | 0.0% |
| S3-MP-Native | Zstd1 | 504 | 37% | 129 | 1,768 | 1,837 | 0.0% |
| S8-MemPack-Utf8 | LZMA | 514 | 38% | 143 | 1,740 | 1,815 | 0.0% |
| S2-MP-Std | LZMA | 524 | 39% | 156 | 1,797 | 1,861 | 0.0% |
| S2-MP-Std | ZLib6 | 525 | 39% | 156 | 1,811 | 1,877 | 0.0% |
| S2-MP-Std | Zstd19 | 527 | 39% | 155 | 1,819 | 1,888 | 0.0% |
| S2-MP-Std | Brotli4 | 528 | 39% | 146 | 1,863 | 2,019 | 0.0% |
| S3-MP-Native | Brotli1 | 532 | 39% | 124 | 1,895 | 2,005 | 0.0% |
| S2-MP-Std | Zstd3 | 534 | 40% | 161 | 1,861 | 1,927 | 0.0% |
| S2-MP-Std | Zstd3-Native | 534 | 40% | 161 | 1,861 | 1,927 | 0.0% |
| S2-MP-Std | Zstd1 | 536 | 40% | 161 | 1,875 | 1,946 | 0.0% |
| S8-MemPack-Utf8 | Zstd19 | 546 | 41% | 155 | 1,829 | 1,900 | 0.0% |
| S3-MP-Native | LZ4-K4os-HC9 | 547 | 41% | 124 | 1,965 | 2,057 | 0.2% |
| S3-MP-Native | ZLib1 | 549 | 41% | 128 | 1,981 | 2,063 | 0.7% |
| S8-MemPack-Utf8 | Brotli4 | 552 | 41% | 149 | 1,872 | 2,010 | 0.0% |
| S10-MemPack-Brotli4 | none | 553 | 41% | 149 | 1,872 | 2,010 | 0.0% |
| S2-MP-Std | Brotli1 | 555 | 41% | 164 | 1,933 | 2,029 | 0.0% |
| S8-MemPack-Utf8 | ZLib6 | 561 | 42% | 155 | 1,902 | 1,979 | 0.0% |
| S8-MemPack-Utf8 | Zstd3 | 567 | 42% | 159 | 1,920 | 2,002 | 0.0% |
| S8-MemPack-Utf8 | Zstd3-Native | 567 | 42% | 159 | 1,920 | 2,002 | 0.0% |
| S8-MemPack-Utf8 | Zstd1 | 571 | 42% | 159 | 1,949 | 2,029 | 0.0% |
| S3-MP-Native | LZ4-K4os-Fast | 576 | 43% | 124 | 2,135 | 2,231 | 9.2% |
| S3-MP-Native | LZ4-Native-Block | 576 | 43% | 124 | 2,135 | 2,231 | 9.2% |
| S1-STJ | Brotli11 | 584 | 43% | 196 | 1,794 | 1,857 | 0.0% |
| S3-MP-Native | Snappy | 592 | 44% | 122 | 2,171 | 2,511 | 9.4% |
| S2-MP-Std | BZip2 | 598 | 44% | 193 | 1,982 | 2,046 | 0.3% |
| S8-MemPack-Utf8 | Brotli1 | 600 | 45% | 154 | 2,067 | 2,160 | 7.3% |
| S10-MemPack-Brotli1 | none | 600 | 45% | 154 | 2,067 | 2,160 | 7.3% |
| S3-MP-Native | BZip2 | 603 | 45% | 192 | 2,039 | 2,152 | 5.4% |
| S8-MemPack-Utf8 | ZLib1 | 633 | 47% | 155 | 2,215 | 2,319 | 9.9% |
| S8-MemPack-Utf8 | LZ4-K4os-HC9 | 635 | 47% | 152 | 2,195 | 2,284 | 9.9% |
| S2-MP-Std | ZLib1 | 649 | 48% | 165 | 2,382 | 2,476 | 10.0% |
| S8-MemPack-Utf8 | BZip2 | 650 | 48% | 207 | 2,148 | 2,242 | 9.8% |
| S2-MP-Std | LZ4-K4os-HC9 | 660 | 49% | 164 | 2,449 | 2,535 | 10.0% |
| S1-STJ | Brotli4 | 664 | 49% | 215 | 2,047 | 2,129 | 6.5% |
| S8-MemPack-Utf8 | LZ4-K4os-Fast | 666 | 49% | 153 | 2,371 | 2,482 | 10.0% |
| S8-MemPack-Utf8 | LZ4-Native-Block | 666 | 49% | 153 | 2,371 | 2,482 | 10.0% |
| S2-MP-Std | LZ4-K4os-Fast | 670 | 50% | 166 | 2,502 | 2,632 | 10.0% |
| S2-MP-Std | LZ4-Native-Block | 670 | 50% | 166 | 2,502 | 2,632 | 10.0% |
| S6-MP-Lz4Block | none | 676 | 50% | 170 | 2,517 | 2,647 | 10.0% |
| S7-MP-Lz4BlockArray | none | 678 | 50% | 172 | 2,520 | 2,650 | 10.0% |
| S1-STJ | ZLib6 | 680 | 50% | 227 | 2,091 | 2,163 | 8.5% |
| S1-STJ | Zstd19 | 682 | 51% | 230 | 2,073 | 2,144 | 7.8% |
| S8-MemPack-Utf8 | Snappy | 685 | 51% | 150 | 2,391 | 2,682 | 10.0% |
| S1-STJ | LZMA | 690 | 51% | 236 | 2,062 | 2,129 | 7.3% |
| S1-STJ | Zstd3 | 700 | 52% | 232 | 2,152 | 2,224 | 9.9% |
| S1-STJ | Zstd3-Native | 700 | 52% | 232 | 2,152 | 2,224 | 9.9% |
| S1-STJ | Zstd1 | 702 | 52% | 238 | 2,164 | 2,241 | 9.9% |
| S2-MP-Std | Snappy | 729 | 54% | 162 | 2,788 | 3,703 | 10.0% |
| S1-STJ | Brotli1 | 732 | 54% | 244 | 2,276 | 2,385 | 10.0% |
| S1-STJ | BZip2 | 751 | 56% | 273 | 2,246 | 2,330 | 10.0% |
| S3-MP-Native | none | 797 | 59% | 120 | 3,719 | 3,833 | 10.0% |
| S2-MP-Std | none | 804 | 60% | 160 | 3,595 | 3,731 | 10.0% |
| S4-MP-Unsafe | none | 809 | 60% | 130 | 3,731 | 3,863 | 10.0% |
| S1-STJ | ZLib1 | 895 | 66% | 272 | 2,886 | 2,984 | 10.0% |
| S1-STJ | LZ4-K4os-HC9 | 924 | 69% | 281 | 2,936 | 3,023 | 10.0% |
| S1-STJ | LZ4-K4os-Fast | 950 | 71% | 282 | 3,102 | 3,198 | 10.0% |
| S1-STJ | LZ4-Native-Block | 950 | 71% | 282 | 3,102 | 3,198 | 10.0% |
| S1-STJ | Snappy | 953 | 71% | 281 | 3,095 | 3,216 | 10.0% |
| S8-MemPack-Utf8 | none | 975 | 72% | 150 | 4,456 | 4,567 | 10.0% |
| S5-MP-Contractless | none | 1,167 | 87% | 246 | 5,028 | 5,164 | 10.0% |
| S1-STJ | none | 1,347 | 100% | 291 | 5,667 | 5,809 | 30.9% |
| S9-MemPack-Utf16 | none | 1,365 | 101% | 207 | 6,301 | 6,503 | 31.3% |

## PostgreSQL TOAST (uncompressed payloads, Mix)

Server 17.11. Each table: `(id int, content bytea COMPRESSION <method>)`, 2,000 Mix rows inserted with binary COPY. `pg_column_size` is the on-disk datum size (compressed size if TOAST compressed it, plus the varlena header); "Compressed" = share of rows where `pg_column_compression` is not null. PostgreSQL only tries to compress when the row exceeds ~2 KB, and keeps the compressed form only if it saves at least 25%.

| Serializer | Column compression | Avg octet_length | Avg pg_column_size | Compressed | Heap bytes | TOAST bytes |
|---|---|---:|---:|---:|---:|---:|
| S1-STJ | pglz | 1,347 | 1,084 | 10.2% | 704,512 | 1,802,240 |
| S1-STJ | lz4 | 1,347 | 988 | 33.2% | 2,097,152 | 819,200 |
| S2-MP-Std | pglz | 804 | 704 | 10.0% | 1,572,864 | 548,864 |
| S2-MP-Std | lz4 | 804 | 697 | 10.0% | 1,572,864 | 548,864 |
| S8-MemPack-Utf8 | pglz | 975 | 758 | 10.0% | 1,572,864 | 548,864 |
| S8-MemPack-Utf8 | lz4 | 975 | 770 | 10.0% | 1,572,864 | 548,864 |
