# UInt16 storage on PostgreSQL 17

> Historical comparison. Use the [current benchmark](../../README.md#benchmarks) for new measurements.

21 December 2026 · Met Office Global Deterministic 10 km · 2 December 00Z run

The integrated writer reduced median MissionLand tile storage by **46.8%**. End-to-end elapsed time fell **14.3%** for the full run and **10.4%** for the operational six-hour window. The full run used 31 MiB more median peak application memory. [All 24 timed loads](ingest.csv) include the slower runs.

## Ingest medians

| Workload | Float32 disk | Packed disk | Float32 elapsed | Packed elapsed | Float32 peak RSS | Packed peak RSS |
|---|---:|---:|---:|---:|---:|---:|
| T+1–6 and terrain, 305 files | 201.85 MiB | 107.19 MiB | 2.120 s | 1.900 s | 693 MiB | 520 MiB |
| T+0–24, 1,259 files | 845.43 MiB | 449.37 MiB | 5.655 s | 4.845 s | 711 MiB | 742 MiB |
| World, one T+1 temperature field | 234.34 MiB | 133.14 MiB | 4.995 s | 3.950 s | 386 MiB | 363 MiB |

Four fresh schemas per format and workload, alternating which format ran first, with CHECKPOINT before each load. The raw baseline was built from the working tree before integrating the codec. The packed build used the production writer and migration. Both used Release .NET 10, ten decoder slots, four database writers, LZ4, a private PostgreSQL 17.12 server on Apple silicon, a Unix socket, 1 GiB shared buffers and 8 GiB max WAL size. The source was a filesystem clone. OS caches were left in place.

Elapsed time includes CLI startup, file discovery, ingest, final freeze and shutdown. The internal timer excludes freeze. Disk includes dynamic partitions, static tiles, TOAST and indexes, excluding metadata, WAL and source files. RSS measures the CLI process. Results are local and timing varied. For example, the full packed loads ranged from 4.46 to 6.98 seconds and the float32 loads from 5.24 to 8.28 seconds. Each format used the same input files. The full run represents one model run spanning two UTC dates. The World check exercises band streaming on a single 37-level field.

## Correctness

The production verifier compared every value to NetCDF after treating both signed zeros as equal. All **647,905,280** values matched in each full MissionLand schema checked, including the legacy raw baseline. All **181,862,400** values matched for the packed World field. The 100,720 MissionLand tiles included 80 static tiles. Exactly 100,670 packed. The 50 raw exceptions were all cloud amount below 1,000 ft. The read checks found all 400 NaNs in the cloud maps. See [counts by parameter](fallback.csv).

## Read performance

Warm database throughput with eight clients, in requests per second. Each entry is the median of 12 rounds with rotated ordering. The p95 columns show median per-round latency in milliseconds. Each variant checked 25 requests against the original whole raw tiles before timing. The encoded database used the integrated codec. A point or series fetches a 2,056-byte packed level per row versus four bytes from the raw baseline. Network latency and throughput could change that result on a remote host.

| Request | Raw | Packed | Change | Raw p95 | Packed p95 |
|---|---:|---:|---:|---:|---:|
| 850 hPa point | 59,849 | 58,835 | −1.7% | 0.201 | 0.212 |
| 850 hPa 25-hour series | 8,892 | 11,820 | +32.9% | 1.290 | 1.078 |
| 37-level temperature profile | 12,737 | 23,418 | +83.9% | 0.778 | 0.454 |
| 33-level vertical wind profile | 11,125 | 19,304 | +73.5% | 1.062 | 0.599 |
| 850 hPa map | 2,403 | 4,252 | +76.9% | 4.965 | 2.601 |
| Screen temperature map | 4,943 | 9,443 | +91.0% | 2.622 | 1.307 |
| Cloud map with raw exceptions | 5,322 | 8,530 | +60.3% | 2.215 | 1.418 |
| 40 Pa point | 28,435 | 36,498 | +28.4% | 0.524 | 0.364 |
| 40 Pa 25-hour series | 3,821 | 8,161 | +113.6% | 2.424 | 1.305 |
| 40 Pa map | 929 | 2,462 | +165.0% | 11.336 | 4.629 |

With all 80 tiles already in memory, a single worker assembled an 850 hPa map in 29.5 µs median from raw bytes versus 74.5 µs from packed bytes. For a future hot map cache, keep decoded levels. No cache was added to the ingest pipeline.

[All 696 measurements](reads.csv) and [medians](read-summary.csv) include single-worker results, the alternative Compact SQL projection of just the header and two code bytes, and six rounds of cache hits. Project means a database read. Blocks is the packed schema with raw fallback. The benchmarks exclude HTTP and serialisation.
