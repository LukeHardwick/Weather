# Per-level UInt16 ingest benchmark · 21 December 2026



**Recommendation** — Keep the 32×32 geometry and the per-level layout from the [read comparison](../weather-reads/README.md). Normalise both signed zeros to +0. Give all 65,536 codes to finite values. If a level contains NaN, infinity or a value that cannot be reconstructed exactly, keep the entire tile in float32. On this run that cost 334 compressed payload bytes relative to reserving a NaN code. No production code, database or migration was changed.

## End-to-end results

These medians include the fresh CLI process, startup, discovery, metadata lookup, decoding, encoding, binary COPY, per-file transactions, final VACUUM (FREEZE, ANALYZE), summary output and shutdown. The baseline used the current float32 ingest. Both builds had identical post-load GC counters. The packed candidate is called **simple** in the data. This is a different write path from repacking already stored tiles.

| MissionLand measurement | 305 files, current | 305 files, packed | 1,259 files, current | 1,259 files, packed |
|---|---:|---:|---:|---:|
| End-to-end elapsed | 1.915 s | **1.720 s** | 5.38 s | **4.81 s** |
| Internal load timer | 1.304 s | 1.117 s | 4.687 s | 4.050 s |
| Final freeze | 31 ms | 24 ms | 113 ms | 77 ms |
| .NET process CPU, user + system | 7.37 s | 7.10 s | 26.23 s | 25.95 s |
| PostgreSQL CPU, sampled estimate | 2.19 s | 0.97 s | 9.31 s | 4.10 s |
| Combined CPU estimate¹ | 9.53 s | 8.07 s | 35.43 s | 29.84 s |
| .NET peak RSS | 683 MiB | 627 MiB | 733 MiB | **779 MiB** |
| .NET managed bytes allocated over run | 2,211 MiB | 2,089 MiB | 8,212 MiB | 8,056 MiB |
| Tile data sent via COPY² | 594 MiB | 298 MiB | 2,472 MiB | 1,241 MiB |
| Tile relations on disk | 202.08 MiB | 107.29 MiB | 846.22 MiB | 449.75 MiB |
| Write-ahead log generated | 208.92 MiB | 110.86 MiB | 874.52 MiB | 464.79 MiB |

¹ Median of each run's summed CPU, so individual column medians need not add exactly. CPU seconds accumulate across cores. Database CPU is an estimate from sampling the private PostgreSQL process tree every ~15 ms. Short-lived workers and final fractions of CPU time can be missed. Memory here is for the ingester. PostgreSQL shared memory was configured separately at 1 GiB.

² Sum of bytea payload lengths, excluding protocol and row metadata. The scratch implementation fixes the byte counter for mixed-length tiles. Disk sums pg_total_relation_size over the two leaf partitions and static_tile, including indexes and TOAST. The WAL measurement is the insert-LSN change in the isolated instance. Neither disk figure includes source archives.

**The gain was consistent on the operational load.** The packed version won all six paired T+1…T+6 runs with terrain included. Its elapsed range was 1.67–1.75 s versus 1.90–1.96 s. It won four of five T+0…T+24 runs, with ranges of 4.69–5.60 s and 5.21–5.44 s respectively. The latter contains 25 valid hours from a single run.

**The processor cost moved.** In the wider load, median .NET user CPU rose from 21.32 to 23.08 s while system CPU fell from 4.83 to 2.87 s. The new encoder does more arithmetic. It also moves about half as many payload bytes and leaves PostgreSQL less work. The database accounted for most of the estimated combined CPU reduction.

**Do not lower the memory budget yet.** The encoder reuses a 4 KiB stack buffer across levels and writes straight into pooled output. Managed allocation fell modestly, but maximum resident memory was variable. On the wider run, packed peak RSS ranged from 500 to 872 MiB versus 668 to 807 MiB for raw. Peaks depend on simultaneous buffers, GC timing and mapped file residency. A lower allocation total does not guarantee a smaller peak.

## The compilation setting mattered

The first mixed-policy prototype took 2.315 s for the operational load with raw fallback, versus 1.930 s for current float32. I isolated two changes in a four-round follow-up. Each trial was a fresh Release process.

| Six-hour compiler comparison | Elapsed | Client CPU | Tile storage |
|---|---:|---:|---:|
| Simple encoder, default tiering | 2.075 s | 9.77 s | 107.24 MiB |
| Same method with AggressiveOptimization | **1.715 s** | **6.97 s** | 107.23 MiB |
| Optimised policy encoder, normalise zero and reserve NaN | 1.755 s | 7.21 s | 107.33 MiB |
| Optimised policy encoder, preserve signed zero and reserve NaN | 1.750 s | 7.31 s | 111.77 MiB |

The main paired comparison uses the second row's encoder. The first two rows differ only in the method attribute. This explains why the results should not be attributed to eliminating NaN codes. The difference between the last two times is too small to base a decision on. [Microsoft's MethodImplOptions documentation](https://learn.microsoft.com/en-us/dotnet/api/system.runtime.compilerservices.methodimploptions?view=net-10.0) describes how this bypasses the first compilation tier and can forgo dynamic profile-guided optimisation. Keep the setting local to this hot method and remeasure if moving to a long-lived worker.

## Keeping NaNs and the whole UInt16 range

A stored code is an offset. For a packed level, value = minimum + code × step. A source value of 65,534 can have code zero if it is the minimum. A reserved code would reduce the available **span** of a level. A correct encoder must check the range and fall back on collision. Downstream C# and C++ consumers can continue receiving floats.

| Full run, same 50 tiles | Raw fallback | One NaN code |
|---|---:|---:|
| Original NaNs retained | 400 | 400 |
| Bytes sent as tile data | 204,800 | 102,800 |
| Stored column bytes after LZ4 | 3,081 | 2,747 |
| Codes available for ordinary finite values | 65,536 | 65,535 |

Only 50 out of 100,720 tiles needed raw storage (0.050%). All were single-level cloud_amount_below_1000ft_ASL. For six hours it was 12 of 24,400 tiles with 96 NaNs, costing just 88 extra stored column bytes. The [per-tile comparison](nan-tiles.csv) isolates the real payload difference from page allocation and index variation. The full-run difference of 334 bytes does not imply sub-page savings in physical file size.

The fallback preserves NaN bit patterns and keeps missing data distinct from clear skies. A future multi-level dataset with sparse NaNs in many tiles might pay considerably more because one exceptional level makes the whole tile raw. Track fallback frequency and bytes per parameter. Consider a per-level mask or separate missing-value bitmap only if that distribution materialises.

Each packed level has an eight-byte minimum/step header and 1,024 low bytes followed by 1,024 high bytes. A packed tile therefore has 2,056 × levels bytes and a raw tile has 4,096 × levels. The test reader detects the two lengths. In production, version the storage format, validate lengths and ensure SQL helpers and caches know the version. The previous read benchmark's two reserved codes must no longer be treated as special in this format. Do not mix old and new interpretations under one version.

## Verification and World check

The independent verifier compared the stored and decoded values to each original NetCDF field using float bit comparisons. All **647,905,280** values in the full run matched after replacing expected signed zeros with +0. This intentionally changes the sign of [5,841,093 negative zeros](../weather-reads/special.csv). The alternative one-code and two-code variants also passed full-run verification under their own policies. No NaN was removed or converted to zero. Additional boundary checks exercised both top codes, negative zero, subnormal numbers, an oversized span, infinity and two NaN patterns.

One global T+1 temperature_on_pressure_levels field (37 levels, 181,862,400 values) exercised the streamed band path. All values matched. Medians of three trials per build were as follows.

| World, one field | Current | Simple |
|---|---:|---:|
| End-to-end elapsed | 4.78 s | 3.71 s |
| .NET CPU | 5.06 s | 4.12 s |
| Sampled database CPU | 1.77 s | 0.71 s |
| Peak .NET RSS | 386 MiB | 362 MiB |
| Tile storage | 234.36 MiB | 133.16 MiB |

This is one parameter at one valid time. No whole-World daily extrapolation is assumed.

## Measurement record

- [Every trial](trials.csv) and [group medians](medians.csv). Use the paired rows for the main comparison. The policy group screens the first general-purpose implementations. The compiler group isolates JIT behaviour. Warm-ups and verification-only runs are excluded from medians.
- Apple silicon, .NET 10 Release, PostgreSQL 16.13 on a private local socket. The project's PG17 server was unavailable. PostgreSQL used 1 GiB shared buffers, LZ4 TOAST on both tile columns, LZ4 WAL compression, max_wal_size 4 GiB and checkpoint_timeout 15 min. The results are local, warmed measurements. File-system caches were not dropped.
- Source was a local APFS clone of the 2 December 2026 00Z Met Office run. The operational filter selects the normal six hours and terrain. The wider window includes all T+0…T+24 files. File discovery used the same 1,259-file directory in both regional workloads. World used just the single file in its own directory.
- A private copy of the current working tree ran the existing migrations and one registration load first. Parameters and partitions already existed. Each trial began with empty run, file and tile tables in that isolated database and a checkpoint outside the timer. Timed loads used 10 workers, the existing four-writer limit, existing logging and freeze enabled. No downloads, build, schema setup or verification are included. Trial order is recorded in the CSV.
- /usr/bin/time -l measured elapsed, user CPU, system CPU, maximum RSS and peak footprint per CLI process. The internal load timer excludes process startup and freeze. Worker millisecond totals overlap. GC.GetTotalAllocatedBytes measures cumulative managed allocations. PostgreSQL CPU was estimated from psutil process CPU deltas while the CLI ran.


The storage and write results support the simpler per-level candidate. For release, remeasure on the target PG17 host and rerun reads with the final zero and fallback rules, especially if consumers mix packed and raw fields. These trials did not exercise mixed production traffic or sustained concurrent API load.
