# MissionLand · Four six-hour forecasts on PostgreSQL 17

## Current ingest benchmark

The Phase 4.5 CLI loaded 1,220 files from 2 December 2026 in four separate processes per trial. Each day stored 97,360 tiles including 48 raw fallbacks. The two 24-hour point series matched the NetCDF sources in every trial.

| Median of three days | Phase 4 (`before`) | Phase 4.5 (`final`) |
|---|---:|---:|
| Elapsed across four starts | 21.497 s | 21.831 s |
| Tile relations | 432.84 MiB | 432.86 MiB |
| Highest process RSS | 706.91 MiB | 512.02 MiB |

The `after` rows refer to an intermediate build. The [World trials](phase4.5-world.csv) exposed a buffer lifetime issue corrected in `final`. The small sample and variable RSS limit conclusions about performance. Read the [method and caveats](../handoff.md#benchmark-method) before comparing builds.

[Reproduction steps](../../README.md#benchmarks) · [Individual starts](phase4.5.csv) · [Day totals and reads](phase4.5-days.csv) · [Hourly SQL check](audit.sql)

## Historical Float32 and UInt16 comparison

The remaining measurements predate full SHA-256 and metadata preflight. They document the storage decision. The earlier benchmark harness has been retired.

Measured 21 December 2026 with the actual 00Z, 06Z, 12Z and 18Z Met Office Global Deterministic 10 km runs from 2 December. In that experiment, the four separate UInt16 imports used **433.15 MiB** of tile storage and **7.41 seconds** of total CLI time. That is 46.8% less disk and 19.2% less elapsed time than float32. The original 429 MiB projection was about 1% low.

## Four arrivals compared with one batch

| Daily median | Float32 | UInt16 |
|---|---:|---:|
| Four starts, total elapsed | 9.175 s | 7.410 s |
| Four starts, internal load time | 6.271 s | 4.847 s |
| Four starts, tile storage | 813.93 MiB | 433.15 MiB |
| Four starts, WAL generated | 847.82 MiB | 452.74 MiB |
| Four starts, highest process RSS | 732 MiB | 650 MiB |
| One batch, elapsed | 5.945 s | 4.875 s |
| One batch, tile storage | 814.15 MiB | 433.07 MiB |
| One batch, WAL generated | 843.24 MiB | 448.04 MiB |
| One batch, peak process RSS | 794 MiB | 693 MiB |

Each number is the median of four complete days replayed from the same inputs. Each trial started with a fresh schema. The sequential trial started a new process at each arrival and retained the previous imports in the same schema. The batch trial processed the same four runs in chronological order in one process, with one final freeze stage. Batch timing is useful for backfills. The sequential timing represents daily work as forecasts arrive.

[Per-process measurements](ingest.csv) · [Daily totals](days.csv) · [Hourly coverage](hours.csv)

| Run UTC | Valid hours UTC | Float32 elapsed | UInt16 elapsed | Cumulative float32 | Cumulative UInt16 |
|---|---|---:|---:|---:|---:|
| 00Z | 01–06 | 2.165 s | 1.935 s | 201.80 MiB | 107.29 MiB |
| 06Z | 07–12 | 2.290 s | 1.830 s | 405.47 MiB | 215.59 MiB |
| 12Z | 13–18 | 2.295 s | 1.840 s | 611.36 MiB | 325.46 MiB |
| 18Z | 19–00 next day | 2.530 s | 1.850 s | 813.93 MiB | 433.15 MiB |

Per-run medians need not sum to the median daily total. Packing won three of the four sequential pairs. The first packed day took 9.62 seconds versus 8.52 seconds raw. That first load was also the first full pass over the data. All four pairs are included. These are local timings with no six-hour waits, download time, verification or concurrent serving traffic.

## What was stored

- Each run supplied 304 dynamic files at T+1 through T+6 and one T+0 terrain file. The three new downloads totalled 23,577,861,902 bytes. All 915 files matched the listed object sizes and single-part ETags. All four operational inputs together totalled 31,422,783,726 bytes. Keeping global NetCDF sources uses substantially more space than retaining the MissionLand tiles.
- All 24 expected valid hours were present. Each hour had 50 dynamic parameters, plus two more every third hour. All 1,216 fields had 80 tiles each. The [SQL audit](audit.sql) checks expected reference times, missing or extra hours, partitions, field counts, tile counts and payload lengths.
- The forecast day starts at 01Z. Its 93,120 dynamic tiles through 23Z were in `tile_20261202`. The final 4,160 tiles at 00Z were in `tile_20261203`. To serve the calendar day starting at 00Z on 2 December, the previous evening's 18Z run would supply that first hour.
- Terrain was stored once as 80 static tiles. The next three terrain files were marked superseded. The database held 97,360 tiles with 622,673,920 values. Of those tiles, 97,312 packed. The 48 float32 exceptions were all cloud amount below 1,000 ft.

## Verification and replay

The production verifier compared every file in the final sequential raw and packed schemas to the source NetCDF data, allowing signed-zero normalisation. All 622,919,680 comparisons per schema matched. That count includes terrain four times. The 245,760 extra comparisons above the stored value count are the three repeated 81,920-cell terrain fields.

The combined packed load and four sequential packed loads had byte-identical tiles with matching reference times. Rerunning all 1,220 files took 0.66 s and wrote zero tiles. Reversing the arrival order produced the same payloads with the same dynamic reference times. Terrain retained the reference time of the first arrival, 18Z. Nine of the 53 database-local parameter IDs changed when registration began with 18Z. Comparing by parameter code, coverage, valid time and tile coordinates eliminated all apparent differences.

The four short lead windows do not overlap. To test an actual collision, a further 304 older 00Z files at T+7 through T+12 arrived after the 06Z forecasts for the same valid times. Every late file was recorded as superseded. Zero tiles were written and the stored data still matched the chronological load.

## Method

Local Apple silicon, Release .NET 10, PostgreSQL 17.12 on a private Unix socket, 1 GiB shared buffers, 8 GiB max WAL size, LZ4, ten decoder slots and four database writers. Each trial started from an empty migrated schema. Writer order alternated across four rounds. Sequential trials used four distinct CLI invocations against one growing schema. Batch trials used one invocation over the parent directory. CHECKPOINT preceded every timed invocation and was excluded from elapsed time. OS caches stayed in place. The first two runs also received an untimed smoke check before the full dataset was available.

Disk includes indexes and TOAST on the dynamic leaf partitions and static table. It excludes metadata, source files, WAL and free space outside those relations. The measured WAL is the change in the isolated server's insert position across each CLI invocation. It measures traffic, not retained WAL. RSS is the maximum resident size reported by macOS `/usr/bin/time -l` for the CLI. A daily peak is the largest of that day's individual process peaks.

## Reads across all four runs

Median requests per second with eight clients against a warm database. The historical read benchmark used 12 rotating rounds per database variant. Every series returned 24 consecutive hours crossing the three run boundaries and the midnight partition boundary. The comparison checked returned timestamps and compared values against whole raw tiles after signed-zero normalisation. Maps covered all 80 MissionLand tiles. The 24 cloud maps included 384 NaNs.

| Request | Float32 | UInt16 | Throughput change |
|---|---:|---:|---:|
| 850 hPa point | 74,302 | 77,091 | +3.8% |
| 850 hPa series | 10,365 | 15,156 | +46.2% |
| Temperature profile | 14,341 | 26,250 | +83.0% |
| Vertical wind profile | 15,488 | 27,862 | +79.9% |
| 850 hPa map | 3,254 | 6,121 | +88.1% |
| Screen temperature map | 7,240 | 13,888 | +91.8% |
| Cloud map | 8,306 | 13,703 | +65.0% |
| 40 Pa point | 47,999 | 63,705 | +32.7% |
| 40 Pa series | 3,949 | 8,753 | +121.6% |
| 40 Pa map | 1,228 | 3,027 | +146.5% |

The 850 hPa series p95 fell from 1.114 ms to 0.760 ms. The packed point and series queries fetch a level per row versus one float for the raw query, so remote network performance may differ. With every map tile cached in memory, unpacking on every request reduced 850 hPa map throughput by 58.4%. Cache decoded levels if repeated map requests dominate.

[All 696 measurements](reads.csv) and [medians](read-summary.csv) also cover one client and six rounds of in-memory hits. Project denotes database reads, Blocks uses the production codec, and Compact tests a separate SQL projection of one packed cell plus its header.
