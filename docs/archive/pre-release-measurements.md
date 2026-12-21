# Earlier ingest and read measurements

## Historical float32 results before (`v0.2.0`) vs. After (`valid_time` + `static_tile`) Benchmarks

Measured on Apple M4, .NET 10.0.5, PostgreSQL 17.12 (`weather-postgres` in Colima: `shared_buffers=1GB`, `max_wal_size=4GB`, `default_toast_compression=lz4`, `wal_compression=lz4`, `checkpoint_timeout=15min`), MissionLand (`320×256`, 80 tiles/field), `CHECKPOINT` before every timed run.

### Ingest & Storage

| Workload | `v0.2.0` (`run_id + lead_minutes`) | Current (`valid_time` + `static_tile`) |
|---|---|---|
| **Full day (`T+0..T+24`, 1,259 files)** | Median **9.20 s** (`9.18 / 9.20 / 9.84 s`)<br>CPU `23.7–24.8 s` · RSS `0.61–0.74 GB` · Freeze `580–806 ms`<br>Total **845 MB** (`6,056 kB` PK indexes) | Median **9.09 s** (`9.09 / 9.05 / 9.26 s`)<br>CPU `24.4–25.0 s` · RSS `0.51–0.77 GB` · Freeze `575–844 ms`<br>Total **845 MB** (`tile_20261202` 811 MB + `tile_20261203` 34 MB + `static_tile` 80 kB; **`5,936 kB`** tile PK indexes) |
| **Operational 6h drop (`T+1..T+6` + `orography`, 305 files)** | *(Baseline `T+0..T+6`, 347 files: median **2.87 s**, `234 MB`)* | Median **2.38 s** (`2.67 / 2.38 / 2.29 s`)<br>CPU `7.0–8.2 s` · RSS `0.71–0.72 GB` · Freeze `48–137 ms`<br>`24,320` tiles (**202 MB**) + `80` `static_tile` (**80 kB**) |
| **Bit-for-bit `verify`** | `--files 60`: **2.21 s**, 60/60 identical | `T+1..T+6`: **305 / 305** identical (incl. `height_of_orography`)<br>Full day `--files 60`: **2.74 s**, **60 / 60** identical |

### Non-DB Decode & Memory (`v0.2.0`, unchanged core)

* **`memory-profile current`** (48 pressure files, concurrency 4): **1.56 s** wall, **250 MB** peak RSS, **220 MB** peak heap, **1.93 GB** allocated, Gen2 `3`.
* **`DecodeBenchmarks`:** Single-level MissionLand **1.73 ms** · 37-level MissionLand **59.82 ms** · Single-level World **46.45 ms** · `TileBuilder` 80 tiles: **9.39 µs** (single) / **413 µs** (37-level).

### Historical `ReadHarness` benchmark (`Format=bin`, 850 hPa temp, 25 valid times, 0 errors — captured before `tools/` was removed)

| Backend · Pattern | `v0.2.0` @ 8c / 32c | Current (`valid_time`) @ 8c / 32c |
|---|---|---|
| **`tiles` · `position`** | 5,789 / 6,442 req/s (p50 1.32 / 4.65 ms) | **5,614 / 6,158 req/s** (p50 1.36 / 4.92 ms) |
| **`tiles` · `profile`** | 2,712 / 2,790 req/s (p50 2.95 / 11.49 ms) | **2,685 / 2,583 req/s** (p50 2.96 / 12.25 ms) |
| **`tiles` · `area`** | 924 / 1,029 req/s (303 / 337 MB/s) | **925 / 1,071 req/s** (303 / 351 MB/s) |
| **`tiles-cached` · `profile`** | 62,657 / 74,554 req/s (p50 0.10 / 0.35 ms) | **62,461 / 70,951 req/s** (p50 0.10 / 0.36 ms) |
| **`tiles-cached` · `area`** | 1,614 / 2,055 req/s (529 / 673 MB/s) | **1,549 / 2,160 req/s** (508 / 708 MB/s) |
