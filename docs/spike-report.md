# Spike report: Met Office NetCDF → PostgreSQL

**Date:** 2 December 2026 · **Run:** Met Office Global Deterministic 10km, 2026-12-02T00:00Z, T+0 to T+24 ·
**Area:** NATO MissionLand (17–43°N, 64–32°W) · **Stack:** .NET 10, PostgreSQL 17, PureHDF 2.2, Npgsql 10, EF Core 10 ·
**Machine:** a 10-core Apple Silicon laptop with PostgreSQL running locally.

**Update, 3 December 2026:** tiles now store the **float32 values exactly**, in a `bytea` column, instead of 16-bit codes. A full day takes **1,008 MB** (was 676 MB) and loads in about the same time (13.7–16.3 s). `verify` now requires every value to be identical, and SQL functions `tile_value` and `tile_values` read values in SQL. Where this report quotes 16-bit results, they are marked. Details: [tile-storage-explained.md](tile-storage-explained.md). Where the work stands: [handoff.md](handoff.md).

**Update, 3 December 2026 (P15):** `wal_compression` makes no difference to the load. It matters only when every page is rewritten after a checkpoint, such as a freeze: there zstd writes 25% less WAL than off, lz4 8% less. Freezing straight after the load, before a checkpoint, writes 97–98% less WAL than any setting. See [WAL compression](#wal-compression-p15).

## Answer

* **Use EF Core and binary COPY together.** EF Core suits the lookup tables (dataset, run, parameter, file log). The weather values go in with Npgsql binary COPY. The junior was right that EF Core is too slow for one row per value: it is **16× slower and allocates about 10 KB per row**. But the bigger problem was the table layout, not EF Core.
* **Store tiles, not points.** One row holds a 16×16-cell tile for every level and up to 6 hourly lead times, as the original float32 values (exact).
  * **A full MissionLand day** (all 53 parameters, every level) loads in **about 14 seconds** and takes **about 1,008 MB** (676 MB with the earlier 16-bit encoding). The junior's import took 11 minutes for a small subset, which came to 330 MB.
  * **The junior's own case** (the world's 10 m wind) loads in **7.4 s and 447 MB** as 16-bit tiles (not re-measured with float32). In their layout it takes **17.8 minutes and 11 GB**, even with binary COPY.
* **Read only the area you need.** The memory spike in the earlier attempt came from reading whole-world variables. HDF5 and netCDF can read just a rectangle: in netCDF-C, `nc_get_vara_float` with start and count does this. The ingester reads only the MissionLand crop and peaks at **about 1.5 GB RSS** while processing 32.6 GB of files.

## Full-day ingest (MissionLand, all parameters)

| | First version (16-bit) | After the review fixes (16-bit) | **Float32 tiles (3 Dec)** |
|---|---|---|---|
| Input | 1,259 files, 32.6 GB of whole-world NetCDF | same | same |
| Wall time | 18.0 s (one run) | 11.6–15.2 s, median about 14.3 s (4 runs) | **13.7–16.3 s, median 14.4 s** (5 runs, `CHECKPOINT` before each) |
| Parallelism | one block of 6 files at a time | up to 10 blocks at once, with 10 file reads in flight | same |
| Peak memory | 1.06 GB | 1.45–1.54 GB | 1.39–1.58 GB |
| Tiles | 66,150 | 70,470. Blocks are now fixed 6-hour windows, so series starting at T+1 get one more block. | 70,470 |
| Stored data | 1,043 MB as int16 → 625 MB after lz4 | 1,043 MB → 626 MB | 2,085 MB as float32 → **937 MB** after lz4 |
| `tile` partition, including index | 675 MB | 676 MB | **1,008 MB** |
| Accuracy | 40 random files within half a quantisation step | 60 random files, with the stricter checks below | **60 random files, every value identical** |

Space by level type (float32): pressure levels 799 MB (85%), single level 119 MB, height levels 19 MB.
16-bit, for comparison: pressure levels 536 MB, single level 75 MB, height levels 16 MB.
`wal_compression` was off for all of these runs. It makes no measurable difference to the load (see [WAL compression](#wal-compression-p15)).

After the fixes, local PostgreSQL is the bottleneck: its time summed across concurrent blocks is about 76 s. The variation between runs comes from the database (checkpoints and write-ahead log), not the reading.

## How the values are stored

Each tile holds the float32 values exactly as read, 4 bytes each, little-endian, in a `bytea` column. PostgreSQL compresses it with lz4 (lossless): 2,085 MB → 937 MB for the day, 2.23× overall (height levels 11.4×, single level 2.4×, pressure levels 2.0×).

**Until 3 December** the values were packed into 16-bit codes with one scale and offset per tile (lossy, at most half a step, for example 0.0008 K), which gave 626 MB. The decision was to keep the values exact at about 1.5× the storage.

**Formats compared:**
* Float32 in `real[]` was the same size, but loads 1.5–1.8× slower and reads 3.6–7.8× slower (BenchmarkDotNet, `TileFormatBenchmarks`).
* A byte-planar 16-bit layout compressed 2% worse.
* One row per value would take about 42–46 GB.

Full numbers: [tile-storage-explained.md](tile-storage-explained.md).

PostgreSQL 17 can only compress stored values with pglz or lz4 (zstd exists only for WAL; see [WAL compression](#wal-compression-p15)). Getting more compression (zstd, delta coding) means compressing in C# before COPY, and then values can no longer be decoded in SQL.

## Benchmarks (BenchmarkDotNet 0.15.8, .NET 10.0.5 Arm64, Concurrent Workstation GC)

The same real data was inserted into an empty table each iteration. Full results are in `data/bench-*.log` and `data/bench-artifacts`.
"Allocated" counts memory allocated during one operation, not peak memory.

### EF Core vs binary COPY

| Workload | EF Core `AddRange` + `SaveChanges` | Npgsql binary COPY |
|---|---|---|
| One row per value, 100k rows | 2,449 ms, 961 MB allocated, 5,000 Gen2 per 1k ops | **168 ms**, 3 KB |
| One row per value, 1M rows | 25,984 ms, 9.3 GB allocated, 8,000 Gen2 per 1k ops | **1,605 ms**, 12 KB |
| Junior's layout (lat/lon tables, PK lat+lon+time, foreign keys), 100k | 2,954 ms, 967 MB | **558 ms**, 3 KB |
| Junior's layout, 1M | 27,358 ms, 9.4 GB | **5,411 ms**, 7 KB |
| Single-level 16-bit tiles (3 KB each), 1,350 rows | 119 ms, 22 MB | **29 ms**, 108 KB |
| Pressure-level 16-bit tiles (113 KB each), 1,350 rows | 531 ms, 21 MB | 662 ms, 235 KB |

* **EF Core's cost is per row.** With millions of small rows, COPY is 15× or more faster and allocates almost nothing. With about 1,000 large rows, the two are within noise, because compression and storage cost more than the insert.
* **The table layout matters even with COPY.** The junior's composite PK and foreign keys make COPY 3.4× slower than a plain table (5.4 s vs 1.6 s per 1M rows).

### The junior's case, rebuilt

The junior's case covered the whole-world 10 m wind speed and direction for T+0 to T+24: 50 files, 281 MB of NetCDF.

| Approach | Rows | Time | Size in PostgreSQL |
|---|---|---|---|
| Junior's layout with binary COPY | 122,880,000 | **17.8 min** | **11 GB** |
| Junior's layout with EF Core | 122,880,000 | about 56 min (extrapolated from 27.4 s per 1M; not run) | 11 GB |
| Tile ingester (first version, 16-bit) | 192,000 tiles | **7.4 s** | **447 MB** |

The tile ingester is 144× faster than COPY into the junior's layout and stores 25× less.

### The junior's pipeline, replayed with peak memory

`junior-replica` (removed on 4 December; findings consolidated in [junior-import-findings.md](junior-import-findings.md)) replayed the whole pipeline in its own process:
* **Data:** MissionLand, 10 m wind speed and direction, T+0 to T+24, giving 1,728,000 rows. This uses the area rounded out to whole tiles (288×240 cells). The exact box is 278×227 cells, 1,577,650 rows, so per-row scaling below is about 10% generous (round 2, B7).
* **Reading:** every file is read as a whole-world variable and cropped in memory.
* **Destination:** the point layout.
* **Peak memory:** sampled in-process and checked with `/usr/bin/time -l`; the two agree.

| Mode | Wall time | Peak memory | Allocated | GC gen0 / gen1 / gen2 | In PostgreSQL |
|---|---|---|---|---|---|
| EF Core: one DbContext, `AddRange` everything, one `SaveChanges` | 52.3 s | **3.0 GB** | 19.8 GB | 1,933 / 537 / 19 | 152 MB |
| Binary COPY into 2 staging tables, then `INSERT … SELECT` join | 13.9 s | **0.25 GB** | 2.35 GB | 189 / 105 / 39 | 152 MB |

Reported for the original: about 30 GB with EF Core and about 5 GB with binary import, for 330 MB in 11 minutes.

* **Scaling to their size does not explain the gap.** 330 MB is about 2.2× our row volume. That predicts about 6–7 GB and about 2 minutes for EF Core, not 30 GB and 11 minutes. For the binary path, it predicts well under 1 GB, not 5 GB.
* **So the gap is in their code rather than in EF Core or COPY.** The likely candidates:
  * a query per row to look up latitude and longitude
  * tracked related objects
  * whole 37-level variables (730 MB each as float32) held in memory together
  * every row built in memory before COPY
  * memory counted for the whole machine, PostgreSQL included
* **Their key holds the latitude and longitude values as `real`, not ids.** This costs a few bytes per row, but matching by float equality is fragile: `real` 43.1 is not equal to a C# `double` 43.1 parameter.
* Full consolidated findings (including analysis of [`JuniorSchema.sql`](../JuniorSchema.sql)): [junior-import-findings.md](junior-import-findings.md). The replica and point-layout benchmark code was removed on 4 December once the conclusions were documented.

### Reading and encoding

Updated 3 December after float32 tiles and memory/GC fixes (**P10** per-level 4 MB chunk cache + pooled `FieldSlab`, **P2** multi-slab pooled `TileBatch`, **P9** in-place wind + slab disposal before DB I/O):

| Operation | Before (float32 baseline) | After (P2/P9/P10) | Gen2 / 1k ops (before → after) |
|---|---|---|---|
| PureHDF: MissionLand crop, single-level file | 2.44 ms, 1.23 MB | **2.42 ms, 0.96 MB** | 7.8 → **0** |
| PureHDF: MissionLand crop, 37-level file | 76.8 ms, 43.5 MB | **75.5 ms, 33.7 MB** | 857 → **0** *(429 with chunk cache alone)* |
| PureHDF: whole-world single-level file | 49.8 ms, 43.5 MB | **49.0 ms, 24.7 MB** | 727 → **455** |
| Build 270 tiles of a single-level block (6 distinct leads) | — | **71.6 µs, 10.6 KB** | **0** |
| Build 270 tiles of a pressure-level block | 6.37 ms, 58.6 MB *(1 slab × 6)* | **2.65 ms** *(1 slab × 6)* / **6.69 ms** *(6 distinct slabs)*, **10.6 KB** | 797 → **0** |
| Wind u/v for a pressure block (6 leads × 37 levels, scalar `Wind.ToComponents` loop: `Math.Sin` + `Math.Cos` in `double`) | — | **79.6 ms median (79.7 ms mean), 0 B** | — |
| Wind u/v for a pressure block (6 leads × 37 levels, `TensorPrimitives.SinCos` in `float`, real angles reset per call) | 46.3–49.9 ms median (53.4–58.0 ms mean), 117.1 MB *(SIMD out-of-place)* | **40.6 ms median (47.2 ms mean, 1.96× vs scalar), 0 B** *(SIMD in-place)* | — |
| Encode full pressure wind block (in-place wind + 540 tiles from 6 distinct leads) | — | **52.8 ms median (57.0 ms mean), 21.3 KB** | — |

`memory-profile` (8 concurrent pressure-wind blocks, concurrency 4, simulated 200 ms DB write): peak RSS **1,325 MB → 1,040 MB** (−21.5%), allocated **6.35 GB → 4.55 GB** (−28.3%), Gen2 **69 → 4** (−94.2%), wall **3.39 s → 2.93 s**.

Full-day MissionLand ingest (`scripts/timed-ingest.sh memgc 2`, concurrency 10, `wal_compression=lz4`, `checkpoint_timeout=15min`): **12.81 s** (1.66 GB RSS) and **12.44 s** (1.24 GB RSS) vs 13.66–16.25 s before; `verify --files 60` bit-for-bit identical. At concurrency 10 (before P8), up to 10 pressure blocks still overlap their read phases simultaneously, which accounts for the 1.24–1.66 GB RSS range.

PureHDF's default chunk cache (about 1 MB) thrashes on large reads. Using a per-level 4 MB `SimpleReadingChunkCache` (when chunks do not span levels; 64 MB shared cache if chunks span levels) avoids thrashing on global reads without retaining every level's chunks into Gen2; pooling `FieldSlab` and `TileBatch` (64 MiB-capped slabs) via `ArrayPool<T>.Shared` removes the 85 KB+ LOH allocations.

### WAL compression (P15)

`WalCompressionBenchmarks`: the full MissionLand day, and D7's `VACUUM (FREEZE, ANALYZE)` of its partition, with `wal_compression` set per session through the connection string (`Options=-c wal_compression=...`). Autovacuum was off for the partition during the runs. WAL bytes come from the LSN difference, full-page images (FPIs) from `pg_stat_wal`, FPI bytes from `pg_walinspect`, and server CPU from the database server's cgroup `cpu.stat`. Server: `checkpoint_timeout=5min`, `max_wal_size=4GB` (before the restart). Log: `data/bench-walcompression.log`.

`wal_compression` compresses only FPIs: the copy of a whole page written the first time the page changes after a checkpoint.

**Full-day load** (empty tables, `CHECKPOINT` first; mean of 5 runs):

| Setting | Load time (± std dev) | WAL | FPIs | Server CPU |
|---|---|---|---|---|
| off | 15.8 s ± 1.1 | 1,068 MB | 71 (0.2 MB) | 20.6 s |
| pglz | 15.7 s ± 0.9 | 1,068 MB | 82 (0.2 MB) | 19.1 s |
| lz4 | 15.9 s ± 1.3 | 1,068 MB | 63 (0.1 MB) | 20.4 s |
| zstd | 15.0 s ± 2.2 | 1,068 MB | 44 (0.1 MB) | 19.0 s |

No difference. A load writes almost no FPIs: COPY fills new pages, and a new page is logged as its contents, not as a page image. Its WAL (1,068 MB) is mostly the tile data, already lz4-compressed by TOAST, which `wal_compression` doesn't touch. The load-time spread is the usual run-to-run noise.

**Freeze after a checkpoint** (load, `CHECKPOINT`, then `VACUUM (FREEZE, ANALYZE) tile_20261202`; mean of 3 runs):

| Setting | Freeze time | WAL | FPIs | Server CPU |
|---|---|---|---|---|
| off | 3.7 s | 1,033 MB | 126,622 (1,013 MB) | 2.3 s |
| pglz | 14.5 s | 987 MB (−4%) | 126,590 (968 MB) | 13.7 s |
| lz4 | 2.9 s | 953 MB (−8%) | 126,672 (935 MB) | 2.6 s |
| zstd | 8.0 s | 775 MB (−25%) | 126,652 (757 MB) | 7.8 s |

Every page of the partition becomes an FPI, so the freeze writes about the partition's size again. The pages hold lz4-compressed data, so there is little left to compress. zstd saves the most, at about 3× the CPU. lz4 writes 8% less and finished faster than off (2.9 s against 3.7 s) for 0.3 s more CPU. pglz is the worst choice: slow, and it saves little.

**Freeze straight after the load** (no checkpoint in between, `wal_compression=off`; 2 runs, `data/freeze-no-checkpoint.log`): **18–20 MB of WAL, 9–59 FPIs, 0.6–1.6 s**. Pages changed since the last checkpoint need no page image, so the freeze costs almost nothing. This matters more than the compression setting: run D7 as part of the load, before a checkpoint can happen.

**At world scale** (scaled, not measured):
* A day's load writes about 75 GB of WAL whatever the setting.
* A freeze after a checkpoint would write about 72 GB (off) or 54 GB (zstd).
* A world load writes far more than `max_wal_size`, so checkpoints happen during it. Pages loaded before the last of them would still need page images when frozen. A larger `max_wal_size` (P11) shrinks that share.

**Recommendation:**
* `wal_compression = lz4` as the default: less WAL than off, and no measurable cost here.
* zstd where WAL bytes cost money or time, for example WAL archiving or a replica over a slow link. It also suits anything that rewrites old pages, such as a late freeze, an anti-wraparound vacuum or re-loading blocks (B1's DELETE).
* Never pglz.
* The local `docker-compose.yml` already sets lz4. The local server was restarted on 3 December so the setting now applies (with `checkpoint_timeout=15min`).

## Whole world: estimate

Not measured for every parameter:

* **Time:** about 8–12 minutes for one full day of all parameters with the first version. Roughly 3–5 minutes with the review fixes and several COPY connections. The limit is how fast PostgreSQL can compress and write about 70 GB (float32) plus its write-ahead log; the first version wrote about 108 MB/s.
* **Size:** about 70 GB per day with float32 tiles, roughly 71× MissionLand and about 2% of the source files (about 45 GB with the earlier 16-bit tiles). This is scaled from MissionLand, not measured.
* **Blocker:** one world pressure-level block would hold about 4.4 GB of floats (8.7 GB for wind). Processing a block in 128-row bands (review item P7) has to come first.

## Storage design

* **Lookup tables (EF Core):** `dataset`, `grid`, `tile_scheme`, `coverage`, `parameter`, `model_run`, `ingested_file`. Parameters are registered from file metadata before a run's blocks start, with `INSERT … ON CONFLICT DO NOTHING`, so two ingests can register the same parameter at once.
* **`tile` (COPY):** one row per run × parameter × 16×16 tile × time block.
  * **Time blocks:** a block is a fixed window of 6 hours of lead time (T+0–5h, T+6–11h, and so on), so a resume can never shift data between blocks.
  * **Lead times:** stored in minutes (`lead_minutes int[]`), so models with sub-hourly steps fit.
  * **Values:** float32 exactly as read, little-endian, in `bytea`, ordered `[lead][level][y][x]`. Read them with `TileData.Values` in C#, or `tile_value` / `tile_values` in SQL.
  * **Partitions:** one per day of reference time, each with lz4 set explicitly. Old data is removed by dropping a partition. `ensure_tile_partition` creates a day's partition under an advisory lock, so several ingests can start on the same day.
  * **No foreign keys on `tile`:** deleting a run would otherwise scan every partition, and every row paid two key checks. The ingester owns these ids, so to remove a run, delete its tiles or drop its partition.
  * **Loading:** each block is replaced in one transaction with `synchronous_commit = off`. A block lost in a crash isn't marked loaded, so the next run redoes it. Because a block is rebuilt whole from the input, `ingest` refuses, before changing anything, a block that already has loaded files missing from the input.
* **Wind** is stored as u and v components, converted with `TensorPrimitives` (SIMD), so it can be interpolated.
* **"No weather"** for the simulation is u = v = 0, no cloud and no precipitation. It needs no rows.
* **`verify`** fails if nothing was checked, if a run is missing or not complete, if a field has the wrong number of tiles, or if any value is not identical to the source (NaN must stay NaN).

## Code review

Four reviewers (performance, simplification, correctness, Postgres/data) read the code.

**Applied:**

| ID | Change | Effect |
|---|---|---|
| C1 | Blocks are fixed lead-time windows | Fixes lost or duplicated leads when resuming. Covered by tests. |
| C2 | `verify` fails when nothing could be checked | Checked: an empty folder and an unloaded coverage now exit with code 3 |
| C3 | Verify and the benchmarks filter by coverage | No crash when MissionLand and World share a run |
| C4 | NaN-aware comparison | |
| C8 | ±Infinity stored as missing | |
| P1 | Blocks run in parallel | 18.0 s → about 14 s |
| P5 | Vectorised wind conversion | |
| D1 | No foreign keys on `tile` | |
| D2 | Daily partitions with lz4 set explicitly | |
| D5 | `synchronous_commit = off` for loads; `wal_compression` | `wal_compression=lz4` didn't take effect until the local server was restarted on 3 December. Measured in P15: no effect on the load, 8% less WAL for a freeze after a checkpoint. See [WAL compression](#wal-compression-p15). |
| D6 | Byte-planar codes | **Measured 2% worse, so reverted** |
| D8 | Lead minutes | |
| S1 | Parameters registered up front | Removed the semaphore and `IDisposable` |
| S3 | Single projection in the benchmark tile loader | |
| S5 | Dead code removed | |
| S7 | Benchmark folders come from configuration | |
| S10 | Verify samples with `Shuffle()` | |

**Round 2:** five reviewers (the four above plus a NuGet package scout) found 7 bugs, including a regression from round 1, plus performance, data and simplification items. An eighth bug (B8, a 30 s command timeout that fails blocks when the database is slow) turned up while testing B2. Most ★ items (P2, P9, P10, P15, B1, B2, B5, B6, B8, C5, S11, D10, S12 and D7) are now done. See [review-round-2.md](review-round-2.md).

**Open from round 1:**
* **Correctness:** C6 (check grid shape), C7 (lock against concurrent ingests of the same run; different runs on the same day are fixed by B2).
* **Performance:** P2 Server GC (pooled buffers are done), P3 (one read per file), P4 (faster decompression), and **P7 (banding, needed for the whole world)**.
* **Postgres/data:** D3 (key runs by dataset and reference time, not coverage), D4 (`block = ANY`; SQL decode functions are done), D9 (COPY straight into the partition).
* **Simplification:** S2 (grid and scheme as EF complex types), S6 (`PostConfigure` for command-line options), S8 (store LevelType as an enum).

## Not covered, or known gaps

* **`flag` variable not stored:** it marks pressure-level points below the surface, so values there are the model's extrapolations.
* **Wind not checked by verify:** the u/v values are derived from speed and direction, and verify skips them.
* **No API:** out of scope for this spike.
* **No S3 access:** the target environment has none. Files are downloaded by hand, and `scripts/download-run.sh` exists only for machines with internet access. If S3 or HTTP range reads become possible later, reading only the MissionLand chunks would cut the bytes fetched by about 7× (21 MB instead of 156 MB per pressure file).
