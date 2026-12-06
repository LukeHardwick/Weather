# Research: rethinking storage, ingest and reads

**Date:** 5 December 2026 · **Baseline:** tag `v0.1.0` (commit `0d79cdb`) · **Status:** research only. No product code changed. A read harness was added under `tools/`.

This document records everything from the 5 December session that isn't written down elsewhere:

- what the database holds compared with the junior schema
- the requirements and constraints stated during the session
- the findings of seven research agents
- the list of ideas, with their status
- the read harness and its first numbers
- open questions and recommended next steps

**M** means measured and **E** means estimated. All measurements are on the 10-core Apple Silicon laptop, with PostgreSQL 17 in Colima, against the 2026-12-02 00Z MissionLand run. Most were taken while other agents were using the same machine, so treat absolute timings as indicative and compare options only within one table.

---

## 1. Decisions and requirements stated in this session

Earlier documents don't contain these. They change how every idea below should be judged.

| # | Requirement / decision | Effect |
|---|---|---|
| R1 | **Simplicity is a hard gate.** Any redesign must be as simple as v0.1.0 or simpler, and maintainable by an ordinary .NET/PostgreSQL team after the author leaves. No bit hacks or "only two people understand it" code. | Rules out custom bit filters, 16-bit code schemes, hand-written HDF5 parsers, native extensions, `wal_level=minimal` tricks, dual synced layouts and custom file formats. |
| R2 | **Readers come before writers.** Writing can happen overnight, but readers need real-time answers. | Ingest speed matters less than read latency and ease of use. |
| R3 | **The database will hold the whole globe**, not just MissionLand. | Layouts must scale to 2560×1920 cells per field. Every whole-world number in this document is **scaled, not measured**. |
| R4 | **Reads are 3D and real time.** Aircraft (6DOF) move through the data and cross tile boundaries. | The weather lookup is 4D: lat, lon, altitude and time. Orientation is applied afterwards in the aircraft model. |
| R5 | **Up to 50 aircraft at once.** | That sets the concurrency target for the read path. |
| R6 | **Exact float32 values stay fixed** (bit for bit, including −0). **No S3 and no internet** in the target environment. | Unchanged from before. |
| R7 | **A minimal ASP.NET read harness is allowed**, under `tools/`, as a measuring tool only. It must never become the product API. | An exception to the earlier "no API" agreement. |

---

## 2. What the database holds today, and how it compares with the junior schema

### 2.1 Contents, checked live on 5 December

| Table | Contents |
|---|---|
| `grid`, `dataset`, `tile_scheme`, `coverage` | Seed data from the migration: the Met Office 10 km grid (2560×1920), 16×16 tiles with 6-hour blocks, and two coverages, MissionLand and World. |
| `parameter` | 53 rows: 43 single-level, 5 pressure-level, 1 height-level (cloud amount at 33 heights, 5–6000 m), and 4 derived u/v wind components (10 m and pressure levels). The four raw wind speed/direction source fields are **not stored**; they are converted to u/v at ingest. |
| `model_run` | 1 row: 2026-12-02 00Z, `complete`, max lead 24 h. |
| `ingested_file` | 1,259 rows, all `ok`. |
| `tile_20261202` | 70,470 tiles, 1,007 MB (982.7 MB of it in the `data` column). |
| `bench_tile`, `bench_value` | Empty. |

Level counts differ between parameters. Temperature, geopotential height and the u/v winds have 37 pressure levels (1000–0.4 hPa). Relative humidity and vertical velocity have **33**, and wet-bulb potential temperature has 27.

**The handoff is out of date on one point.** [handoff.md](handoff.md) says the local database must be recreated after the S11 migration squash. That has already been done: the only applied migration is `20261204123955_Initial`, and the day was reloaded on 4 December.

### 2.2 Junior schema columns, and where they are in ours

| Junior column | Ours | Notes |
|---|---|---|
| `surface_conditions.precipitation_rate` | `precipitation_rate` | m s⁻¹, raw Met Office units. We don't know whether the junior converted units. |
| `surface_conditions.precipitation_type` | none | Not a Met Office field. It would have to be derived from rainfall and snowfall rates. Nothing in the source distinguishes freezing rain or hail. |
| `surface_conditions.fog_fraction` | `fog_fraction_at_screen_level` | |
| `surface_conditions.visibility` | `visibility_at_screen_level` | |
| `atmospheric_profiles.air_temperature` | `temperature_on_pressure_levels` | 37 levels, K |
| `.relative_humidity` | `relative_humidity_on_pressure_levels` | **33 levels**, so a wide junior row has NULLs on 4 levels |
| `.geopotential_height` | `geopotential_height_on_pressure_levels` | 37 levels |
| `.wind_speed`, `.wind_direction` | `eastward_/northward_wind_*` (u/v) | Speed and direction can be computed back from u/v. See idea 1 for storing the source values instead. |
| `.wind_vertical_speed` | `wind_vertical_velocity_on_pressure_levels` | **33 levels** |
| `cloud_layers` (base, top, type, coverage) | none directly | The ingredients exist: cloud amount on 33 height levels, low/medium/high/total/convective amounts, and cloud below 1000 ft. Layers would have to be derived. |
| `staging_cloud_coverages` | `cloud_amount_of_{total,high,medium,low}_cloud` | Exact match |
| `cloud_types.density` | none | Constants, not forecast data |

The junior schema stores about 11 values across 3 fact tables. We store 53 parameters. **Structural differences:**
- **Grain:** one row per value, against one row per tile.
- **Keys:** real-valued lat/lon keys, against integer tile indices with coordinates computed from `grid`.
- **Time:** valid time only, against run time plus lead, so overlapping runs don't collide.
- **Tracking:** no run tracking, against `model_run`/`ingested_file`.
- **Retention:** DELETE+VACUUM, against dropping a partition.
- **Missing values:** NULL, against NaN as the file stores it.

---

## 3. How the research was done

Five researchers worked in parallel, each scoring every idea on all four goals: read, storage, ingest and simplicity.

1. Storage format
2. Ingest pipeline
3. Read side, measuring live queries
4. Overall architecture
5. Wildcard / zero-copy, measuring every chunk of all 1,259 source files

A **critic** then checked the key claims with its own measurements and ranked the ideas with simplicity (R1) as a gate. A separate **HDF5 agent** answered "is HDF5 a limitation?"

None of them edited the repository or wrote to the database. One read-side query created a session-scoped temporary table, which disappeared at disconnect.

Their scratch scripts and outputs are in `/private/tmp/claude-501/s/137452740562/scratchpad/`. That folder **can be cleared by a reboot**, so every number that matters is copied into this document.

---

## 4. Measured facts about the data

These are the facts every idea depends on.

### 4.1 Source files
- **Chunking:** every main variable is chunked **128×128 per level**, compressed with **deflate level 1**, with no shuffle, scale/offset or checksum. A day holds 2,372,700 chunks: 32.09 GB compressed, 155 GB as raw float32 (M).
- **The MissionLand crop** touches 12 chunks per level, a 384×512-cell area, **3.1× the cells needed**. Over a day that is 94,908 chunks: 1,390 MB compressed, inflating to 6.2 GB, of which 2.19 GB is kept (M).
- **Values sit on fixed precision steps.** In every one of the 53 parameters, every value is exactly **n × 2^q**, with one q per parameter and n fitting in 16 bits or fewer. The wildcard agent checked all 499 M crop values plus 8 whole-world fields, and the critic re-checked 8 parameters (M). Examples:

  | Parameter | Step |
  |---|---|
  | Temperature | 1/64 K |
  | Relative humidity | 1/1024 |
  | Wind speed | 1/16 m/s |
  | Wind direction | whole degrees |
  | MSLP | 1 Pa |
  | Cloud amount | 1/64 |

  Geopotential height spans 54,723–57,636 steps, close to the 65,535 limit. This matches a Met Office "precision changes" notice from January 2026.
- **Special values:** no NaN or ±Infinity. About **4.3–4.5 million negative zeros**, mostly in vertical velocity and the CIN fields, and they must be kept (M).
- **Little repetition over time:** only 0.7–13% of values equal the previous hour (precipitation 60%, because of its zeros). Deltas against the previous lead compress *worse* than plain encoding. Identical chunks within a day save only 0.5% (M).

### 4.2 Why PostgreSQL stores about 1 GB
- **The derived wind takes nearly half.** The 4 derived u/v parameters take **455.1 MB of the 982.7 MB data column**: pressure u 224.1, pressure v 219.7, 10 m u 5.6, 10 m v 5.7 (M). sin/cos produces full-precision mantissas, so these rows barely compress (224 MB stored out of 256 MB raw). The source speed and direction are coarse (361 directions, about 2,246 speeds).
- **lz4 can't take advantage of the zero low-order bits.** It has no entropy coding. zlib or zstd on the same tiles does much better (see idea 3).
- **TensorPrimitives sin/cos** may not give bit-identical results on x64 and arm64, so stored u/v may not be strictly reproducible (unverified).

### 4.3 Where today's 12.4 s ingest goes
From `data/ingest-memgc-run2.log` plus probes (M):
- **Reading takes about 60% of wall time.** Measured alone at 10 threads it is 8.1–9.6 s, overlapping the database writes.
- **The database phase:** 78.5 s summed across blocks. Writers under 10-way contention ran at 10–23 MB/s each, against about 265 MB/s for a single writer in BenchmarkDotNet. **Writer contention is real (P8).**
- **Wall time** ≈ max(read, DB) + contention. Freeze adds 0.6–1.6 s, reported separately.

### 4.4 Is HDF5 a limitation? (HDF5 agent, M)
- **The format isn't the limit; the way we open files is.** `H5File.OpenRead(path)` makes PureHDF issue **11.6 million reads a day, averaging 127 bytes each**. That costs 25–36 s of kernel CPU at 10 threads.
- **PureHDF 2.2 already has `H5File.Open(MemoryMappedViewAccessor)`.** Opening files memory-mapped gives:
  - read phase **8.1–9.6 s → 3.7–3.9 s**
  - kernel CPU **25–36 s → 1.0–1.5 s**
  - **bit-identical output**, checked by SHA-256 on all 1,259 files
  - a faster read with a cold cache too: 10.0 → 7.7 s
- **Other options gave nothing:** larger FileStream buffers, SequentialScan/RandomAccess flags, BufferedStream (small gain), reading the whole crop in one call, and chunk-cache tuning. The official HDF5 C library wasn't installed, so it wasn't measured. It would decompress the same chunks with slower stock zlib.
- **What's left after the mmap change:** about 80% deflate decompression, which any reader pays because the source chunks are whole 128×128 deflate blocks, and about 20% PureHDF parsing and copying.
- **A custom HDF5 library is not worth building:**
  - **Size:** 2,500–4,000 lines and 4–8 weeks. It would need superblocks v0/2/3, object headers v1/v2, fractal heaps, B-tree v1/v2, layout v3/v4 chunk indexes, filters and NetCDF-4 conventions.
  - **Gain:** at best about 1.5 s more read time, which saves **about 0 s of ingest** because the database phase becomes the bottleneck.
  - **Risk:** it breaks silently if the Met Office changes their HDF5 version or filters.
  - **Simplicity:** it fails R1.
- **Whole-world ingest:** about 25× the decompression of MissionLand (≈310 s CPU, 30–40 s wall on 10 cores) for any reader, and database writes at 79× the volume would dominate. Fine for overnight loading (R2).

### 4.5 Read costs today (read-side agent and harness, M, warm cache)

**SQL route:**

| Pattern | SQL as documented | Better SQL, same schema |
|---|---|---|
| One value | 2.2 ms | – |
| Point time series, single-level parameter (25 leads) | 3–6 ms | – |
| Point time series, one pressure level | 22–27 ms | ~2 ms (decompress once) |
| Vertical profile, 37 levels, lead index 0 / index 5 | 13 / **62 ms** | 1.2–2 ms (`substring` the range first) |
| 2D field, one pressure level, via `tile_value` per cell | **16.7 s** | **22–50 ms** (substring 1 KB per tile, then `tile_values`) |
| Decompressing the whole day (lz4) | 1.2 s (≈1.8 GB/s) | – |

The cost is **decoding floats in SQL** (≈28 µs per value through `tile_value`), not storage or I/O. `substring` on lz4 decompresses from the start of the tile, so values deep in a tile cost more.

**C# route (harness `tiles` backend, whole tiles decoded in C#):**
- area 263–334 ms
- profile 6–19 ms
- series 9–16 ms

See §7.4 for numbers under load.

---

## 5. Ideas, with status

### 5.1 Pass the simplicity gate

| # | Idea | Read | Storage | Ingest | Simplicity | Status |
|---|---|---|---|---|---|---|
| 1 | **Store Met Office wind speed and direction as delivered, not derived u/v.** Compute u/v at read time where needed (<1 ms per field). | Same | **−250 to −285 MB/day** with lz4 (E, calibrated); about −25% | Better: no sin/cos, no wind pairing barrier (C5 rule) | **Better:** about −100 to −200 lines; values become exact source values | Recommended. Interpolate u/v, never direction across 0/360. Existing u/v consumers would need a view. |
| 9 | **Open source files memory-mapped** (2 call sites in `NetCdfFieldReader.cs`, lines 99 and 139) | – | – | Read phase about 2× faster (M); full day 12.4 → about 8–9 s (E) | ~6 lines, standard .NET API | Recommended. Caveats: a zero-length file throws `ArgumentException`; a file truncated mid-read can crash rather than throw. Confirm with `timed-ingest.sh` and `verify`. |
| 4 | **Cap concurrent DB writers (review item P8)** | – | – | 12.4 → 8–10 s (E) | +~15 lines (bounded channel or semaphore, set in appsettings) | Recommended. Sweep 1/2/4/8 writers. |
| 10 | **Shared C# reader library** with a single call like `GetValue(parameter, lat, lon, altitude, time)`, an LRU tile cache and interpolation | Microsecond lookups after the first fetch | – | – | One well-tested class instead of tile maths in every consumer | Recommended direction for "easy for readers" (R2). Not built yet. |
| 7 | **Document the slice-first SQL pattern** for tiles (`tile_values(substring(data …))`), and warn against `tile_value` in loops | SQL maps 16.7 s → 40 ms, profile 62 → 1.2 ms (M) | – | – | Documentation only | Easy win for anyone using SQL directly |
| 5 | **Store less:** only the parameters and levels consumers use, plus a retention policy | Same | Multi-level parameters are **87% of bytes** (M); savings scale linearly | Better | Better | Needs consumer answers. Retention becomes the main storage lever at global scale (≈70 GB/day E). |
| 3 | **Off-the-shelf zstd** (one ZstdSharp call, no custom filter) in a `bytea STORAGE EXTERNAL` column | C# decodes every read; CPU under load unmeasured | Tiles: plain zstd-3 ≈ 22% of raw ≈ **430 MB**; byte-shuffle + zstd-3 ≈ 366 MB (M, critic) | About the same | **Worse:** SQL can't read values; adds a NuGet package | Optional, if storage matters more than SQL access |
| 8 | **Model the read contract on OGC EDR query types** (position, area, trajectory) | Neutral | – | – | Better for consumers | Prior art: DWD EDR on Zarr, NWS EDR. The Met Office was central to EDR (recollection, not verified). |

### 5.2 Considered and rejected for the global 3D aircraft use case

| Idea | Why |
|---|---|
| **One row per field** (parameter × level × lead × whole area, as `real[]`) | This was the leading simple design for MissionLand: about −500 to −700 lines, plain SQL `data[i]`, and maps ~300 ms → a few ms. **It doesn't survive R3/R4.** A global field is about **20 MB per row**, and reading any value decompresses the whole row: a 3D lookup across 2 levels and 2 leads decompresses about 80 MB, and an altitude-to-pressure lookup (all 37 levels) about 740 MB. Even for MissionLand, point and profile reads decompress 6–40× more data than tiles. Also, Npgsql binary COPY of `float[]` sends 8 bytes per value. |
| **Tiles with one lead per row (`32×32 × 1 lead`)** | **Adopted (6 Dec 2026).** While `16×16 × 1 lead` drops single-level tiles below PostgreSQL's 2 KB TOAST threshold (1 KB), **`32×32 × 1 lead`** makes every single-level tile **4 KB** (100% TOAST LZ4 compressed) and every 37-level tile **148 KiB** (33% smaller than `16×16 × 6h`). Dropped 6-hour blocks, removed ~400 net lines, cut ingest peak RSS by ~40–50% (`0.53–0.72 GB`), shrank storage ~5% per cell, and—with SQL `substring()` slicing—accelerated `position` 3–12×, `profile` 1.3–1.4×, and `area` 53–104×. |

### 5.3 Fail the simplicity gate (recorded, not recommended)

| Idea | Best number | Why it's out |
|---|---|---|
| Custom bit-shuffle, delta or zigzag filters (+zstd) | 211–265 MB/day claimed; the critic found these about **25–50% optimistic** | Few people would understand them, and the gain over plain zstd is small |
| Exact 16-bit codes using the n×2^q steps, with an escape path | 233–242 MB/day | Headroom is thin for geopotential height. The Met Office has changed precision once. Needs an escape path and a reserved code for −0. |
| Copy Met Office deflate chunks as they are, or index the source files without ingesting (kerchunk/VirtualiZarr style) | World ≈32 GB/day vs ≈70 GB (E); MissionLand **1.39 GB, worse** | Needs a hand-written HDF5 chunk-index parser, and depends on the Met Office's file layout |
| PostgreSQL as catalogue only, with data in files (Zarr v3, or SQLite per run), plus an EDR service | Storage ≈4× smaller (from compression, not the architecture) | Two stores to back up, keep atomic and accredit; .NET Zarr libraries are immature; needs a custom service |
| Separate time-series ("pencil") layout alongside the map layout (Open-Meteo style) | Series reads ~100× faster (E) | Two layouts to keep in sync; about 2× storage |
| `wal_level=minimal` + `COPY FREEZE` into per-writer tables + ATTACH | DB phase −30–50% (E) | Breaks streaming replication and point-in-time recovery |
| Native helpers: libdeflate, C extension for decoding, Rust/Pcodec | Small gains | Foreign code to maintain |
| Custom HDF5 reader library | ~1.5 s more read time, 0 s ingest | See §4.4 |

### 5.4 Rejected on evidence

- **Deltas between leads or runs:** worse than plain encoding (M).
- **Deduplication:** saves 0.5% (M).
- **GPU or SIMD decoding:** decompressing a chunk takes 0.1 ms, so it isn't the bottleneck.
- **io_uring:** not available on macOS, and reading in fewer, larger calls fixes the same problem anyway.
- **TimescaleDB, ClickHouse, DuckDB/Parquet, PostGIS raster, TileDB, rasdaman, SciDB, MinIO, ECMWF FDB/Polytope:**
  - wrong data shape (row/column engines push back towards one row per point)
  - extra services to run
  - niche skills
  - not installed (only `pg_stat_statements` is available in the container)
- **Back to one row per value:** 25× larger (from earlier work).
- **zstd TOAST compression inside PostgreSQL:** still an uncommitted patch.

---

## 6. Layout decision for the global 3D aircraft use case

**What an aircraft needs.** A smooth value needs 16 values per parameter:
- **4 surrounding cells**, for horizontal interpolation
- **2 pressure levels** either side of the aircraft
- **2 lead times** either side of now

Altitude also has to be converted to pressure using the **geopotential height profile at that cell**, which means every level of one parameter.

**Why tiles fit:**
- **A tile already holds all levels of a 16×16 patch** (about 150 km), so one row answers the altitude lookup and the vertical interpolation together.
- **Crossing tiles is rare.** At 800 km/h an aircraft crosses a tile about every 11 minutes. Horizontal interpolation near a corner needs up to 4 tiles, and time interpolation across a 6-hour block boundary needs 2 rows.

| 50 aircraft × 5 parameters × 1 update/s | One row per field (global) | Tiles |
|---|---|---|
| Rows per parameter per lookup | 4 (~80 MB decompressed) | 1–2 (≤227 KB each) |
| Altitude → pressure | 37 rows (~740 MB) | 1 row |
| No cache | ≈10+ GB/s of decompression: **not possible** | ≈250–500 rows/s, ≈50–100 MB/s: comfortable (E) |
| With a cache | ≈7 GB of RAM (all levels, 5 parameters, 2 leads) | ≈**200 MB** (50 aircraft × ~4 tiles × 5 parameters) |

**Conclusion:** keep 16×16 tiles with all levels in each row. Make reading easy with a shared reader library and a tile cache (idea 10), not with a different table layout. The harness smoke test (§7.4) shows tiles already serving about 1,200 profile reads a second with no cache. That is the same kind of read an altitude lookup needs, against a target of about 250 a second.

**Still to measure:**
- 6-lead blocks against one lead per row
- whether 16×16 is the best tile size at global scale (for example 32×32, which keeps single-level tiles above the compression threshold)
- the real size and load time of a World run, instead of the scaled ≈70 GB/day

---

## 7. Read harness (`tools/`)

### 7.1 What it is
A **measuring tool, not the product API** (R7). It serves the same read patterns from each storage option so they can be load-tested side by side. It has no authentication, caching or anything else.

- **`tools/Weather.ReadHarness`** is an ASP.NET Core minimal API on `http://localhost:5080`.
  - [`IReadBackend.cs`](../tools/Weather.ReadHarness/IReadBackend.cs) defines `ReadSeriesAsync` (one cell, one level, every lead), `ReadProfileAsync` (one cell, one lead, every level) and `ReadAreaAsync` (a box of cells, one level, one lead). Answers must be exact float32.
  - [`Catalogue.cs`](../tools/Weather.ReadHarness/Catalogue.cs) loads the coverage layout, parameters and complete runs from PostgreSQL once at startup. It maps lat/lon to the nearest cell and level values to indices.
  - [`Backends/PostgresTileBackend.cs`](../tools/Weather.ReadHarness/Backends/PostgresTileBackend.cs) (`tiles`) reads today's v0.1.0 tiles the way an API author naturally would: fetch whole tiles with plain Npgsql, then slice in C#.
  - [`Endpoints.cs`](../tools/Weather.ReadHarness/Endpoints.cs) is shaped like EDR:
    - `GET /{backend}/runs/{id}/position?parameter&lat&lon[&level]` (time series)
    - `/profile?parameter&lat&lon&leadMinutes`
    - `/area?parameter&leadMinutes[&level][&bbox=minLon,minLat,maxLon,maxLat]`

    Plus `/coverage`, `/runs`, `/parameters` and `/backends`. Each pattern returns JSON (NaN and ±Infinity allowed) or raw little-endian float32 with `format=bin`, so serialisation cost can be measured separately.
  - New backends are registered in `Program.cs` (`AddSingleton<IReadBackend, …>()`).
- **`tools/Weather.ReadHarness.Load`** is a closed-loop load generator that runs as a separate process.
  - For each backend × pattern × concurrency level, N workers send back-to-back requests at random positions inside the coverage, after a warm-up.
  - It reports requests per second, p50/p95/p99, maximum latency, errors and MB/s, and writes the results to JSON.
  - Patterns: `position`, `position-single`, `profile`, `area`, `area-single`.
  - Settings come from its `appsettings.json` `Load` section or the command line.

### 7.2 Running it
```bash
export ConnectionStrings__Weather="Host=localhost;Database=weather;Username=weather;Password=..."
dotnet run -c Release --project tools/Weather.ReadHarness
```
```bash
dotnet run -c Release --project tools/Weather.ReadHarness.Load -- --Load:DurationSeconds=20 --Load:Format=bin
```

### 7.3 Correctness checks done
- **Time series:** 850 hPa temperature at cell (1280, 924), all 25 leads, matched SQL `tile_value` value for value.
- **Area:** one sampled cell of a binary MissionLand area matched SQL.
- **Errors:** a missing level, unknown parameter or missing lead return clear 400/404 responses.

### 7.4 Read-harness numbers (`Format=bin`, 850 hPa temperature, AC power, 0 errors)

| Pattern | Conc | `16×16 × 6h` (v0.1.0) | `tiles` (`32×32 × 1` + SQL `substring()`) | `tiles-cached` (`HybridCache`, 256 MB L1) |
|---|---:|---|---|---|
| **Point time series (`position`, 25 leads)** | 1 | 428 req/s (p50 2.12 ms) | **1,303 req/s (p50 0.76 ms)** | 380 req/s (p50 0.27 ms, p95 17 ms)* |
| | 8 | 474 req/s (p50 16.69 ms) | **5,913 req/s (p50 1.30 ms)** | 957 req/s (p50 0.60 ms, p95 60 ms)* |
| | 32 | — | **6,491 req/s (p50 4.60 ms)** | 1,529 req/s (p50 1.17 ms, p95 133 ms)* |
| **Vertical profile (`profile`, 37 levels)** | 1 | 1,083 req/s (p50 0.88 ms) | 1,350 req/s (p50 0.73 ms) | **15,223 req/s (p50 0.06 ms)** |
| | 8 | 1,908 req/s (p50 4.12 ms) | 2,510 req/s (p50 3.15 ms) | **63,898 req/s (p50 0.09 ms)** |
| | 32 | — | 2,555 req/s (p50 12.49 ms) | **83,726 req/s (p50 0.28 ms)** |
| **Whole MissionLand area (`area`, 1 level)** | 1 | 8.5 req/s (p50 118.4 ms) | 441 req/s (p50 2.17 ms) | **877 req/s (p50 1.00 ms, 288 MB/s)** |
| | 8 | 9.3 req/s (p50 947.6 ms) | 898 req/s (p50 8.76 ms) | **1,893 req/s (p50 3.24 ms, 620 MB/s)** |
| | 32 | — | 1,044 req/s (p50 29.65 ms) | **2,019 req/s (p50 13.11 ms, 661 MB/s)** |

*With `32×32 × 1 lead`, `tiles` slices the requested 4-byte cell (`position`, using `lead_minutes = ANY($4)` across all 6 PK columns) or 4,096-byte level (`area`) in SQL via `substring(data FROM offset FOR len)`, and pools the 148 KB `profile` buffer via `ArrayPool<byte>` to avoid LOH churn. `tiles-cached` caches whole tiles in `HybridCache` (zero-serialization L1 `byte[]` fast path + built-in single-flight): it accelerates `profile` 11–33× and `area` ~2×, while uniform-random 25-lead `position` queries (296 MB total > 256 MB cap) thrash the cache and are better served by uncached SQL `substring()`.*

### 7.5 Bugs fixed while building it
- **NaN in the results file:** results JSON failed when a run had no successful requests (latencies NaN). Fixed by allowing named floating-point literals.
- **Duplicated settings:** the .NET configuration binder **appends** to array properties that already have defaults instead of replacing them, so each concurrency level ran twice. Fixed by defaulting the arrays to empty.

### 7.6 Proposed next harness work (not started; waiting on a decision)
1. **An aircraft trajectory pattern:** 50 aircraft flying 3D paths at about 250 m/s, each updating once a second with interpolated lookups (2×2 cells × 2 levels × 2 leads, altitude to pressure via geopotential height). Report latency and throughput as the number of aircraft grows.
2. **A tile-cache variant** of the `tiles` backend (LRU), as the prototype of idea 10.
3. Possibly a **one-lead-per-row tiles** backend and a **32×32 tiles** backend, to settle §6's open points.
4. An **overnight World load** to replace the ≈70 GB/day estimate. This writes to the database and takes significant disk, so it needs the user's go-ahead.

---

## 8. Open questions

**For consumers** (these change most of the numbers):
1. Which parameters and levels are used? (idea 5)
2. How many past runs must be kept? This is the main storage lever at global scale.
3. u/v or speed/direction? (idea 1)
4. Interpolated values or nearest cell? What update rate and latency target per aircraft?
5. Do the derived junior outputs matter: `precipitation_type`, `cloud_layers`, `cloud_types.density`?
6. Were units converted in the original import (K→°C, Pa→hPa)?
7. NaN, or NULL/omitted, for missing values?
8. Do accreditors require the original files to be kept? If so, the source archive is a cost already paid.

**For us to measure:**
1. World run: real size, load time, and read latency at global scale.
2. Tile size (16×16 vs 32×32) and lead grouping (6-lead blocks vs one lead per row) under the aircraft pattern.
3. P8 writer sweep, and full-day ingest with the mmap change, on a quiet machine.
4. Whether `TensorPrimitives.SinCos` is bit-identical on x64 and arm64. This only matters if u/v stays stored.

---

## 9. Recommended next steps (in order)

1. **Mmap file reads (idea 9):** **Done (6 Dec).** Switched `NetCdfFieldReader` to `MemoryMappedFile` + `H5File.Open(MemoryMappedViewAccessor)`. Client `sys` CPU dropped **−70%** (20.4 s → 6.1 s), total client CPU dropped **−37%** (41.0 s → 26.0 s), peak RSS stayed flat, and `verify` matched 60/60 files bit-for-bit.
2. **Store source wind speed and direction (idea 1):** **Done (6 Dec).** Removed `Wind.ToComponents`, `System.Numerics.Tensors`, and `parameter.is_derived`; wind storage dropped **−57.6%** (455 MB → 193 MB), `VACUUM (FREEZE, ANALYZE)` dropped 25–37%, and `verify` matched 60/60 files bit-for-bit including wind. u/v helper remains a read-time concern.
3. **Writer cap (idea 4):** **Done (6 Dec).** Swept 1 / 2 / 4 / 8 writers (with mmap): `writers=4` hit **9.87–10.08 s** wall time (db sum 32–33 s vs 72–89 s at 10 writers). Capped at `MaxDbWriters = 4` in `Ingester`.
4. **32×32 × 1-lead tiles + SQL `substring()` slicing + band streaming + bug-audit fixes (settled §6/§8 + idea 7):** **Done (6 Dec).** Dropped 6-hour blocks (`lead_minutes smallint` in PK), added `lead_minutes = ANY(...)` full-PK index lookups, pooled `ReadProfileAsync` LOH buffers, skipped redundant per-file `DELETE` on fresh runs, added 128-row band streaming for World-scale RAM bounding (bringing MissionLand ingest down to **9.75–10.13 s** wall, **0.51–0.66 GB** peak RSS, `844 MB` total; scaled World estimate now **~50–55 GB/day**), collapsed multi-slab `TileBatch`, and fixed all 11 audit bugs (including session advisory lock on `model_run` ingest).
5. **`HybridCache`-backed `tiles-cached` backend (prototype of idea 10):** **Done (6 Dec).** Added `Microsoft.Extensions.Caching.Hybrid` (`10.11.1`) and `CachedPostgresTileBackend` (`profile` up to **83,726 req/s**, p50 **0.06–0.09 ms**; `area` up to **2,019 req/s**, **661 MB/s**).
6. **Next session — 50-aircraft 3D trajectory benchmark (§7.6):** add the 4D interpolated aircraft endpoint (altitude→pressure via geopotential height, hinted monotonic bracketing, u/v wind interpolation) and continuous 3D flight trajectory load pattern to compare `tiles` vs `tiles-cached` at 50/200/500 aircraft.
7. **Ask consumers the questions in §8** before deciding ideas 3 and 5.
8. **Overnight World load** to replace the scaled ~50–55 GB/day estimate.

Each step is small and keeps the code as simple as it is now, or simpler.

---

## 10. Sources cited by the researchers
- Open-Meteo: [How to store weather forecast data for fast time-series APIs](https://openmeteo.substack.com/p/how-to-store-weather-forecast-data), [OM file format](https://github.com/open-meteo/om-file-format)
- [VirtualiZarr](https://virtualizarr.readthedocs.io/), [Icechunk virtual references](https://icechunk.io/en/latest/guides/virtual/), [kerchunk intro](https://guide.cloudnativegeo.org/kerchunk/intro.html)
- [Zarr v3 sharding spec](https://zarr-specs.readthedocs.io/en/latest/v3/codecs/sharding-indexed/), [ZarrNET (NuGet)](https://www.nuget.org/packages/ZarrNET)
- [Pcodec paper](https://arxiv.org/abs/2502.06112), [FCBench](https://arxiv.org/pdf/2312.10301)
- [ECMWF Polytope](https://www.ecmwf.int/en/about/media-centre/focus/2026/polytope-making-access-weather-and-climate-data), [MeteoSwiss FDB/Polytope (EGU26)](https://meetingorganizer.copernicus.org/EGU26/EGU26-21909.html), [DWD EDR + Zarr (EMS2026)](https://meetingorganizer.copernicus.org/EMS2026/EMS2026-637.html), [pygeoapi EDR](https://docs.pygeoapi.io/en/latest/publishing/ogcapi-edr.html)
- [HRRR-Zarr (NOAA)](https://repository.library.noaa.gov/view/noaa/60380), [dynamical.org on AWS](https://aws.amazon.com/blogs/publicsector/what-if-swapping-your-weather-model-was-boring-how-dynamical-org-is-making-ai-weather-forecasting-accessible-on-aws/)
- [Met Office Global Deterministic on the AWS registry](https://registry.opendata.aws/met-office-global-deterministic/), [Met Office external data channels](https://www.metoffice.gov.uk/services/data/external-data-channels)
- PostgreSQL: [skip WAL under wal_level=minimal](https://www.postgresql.org/message-id/E1jKpat-0005iE-QM@gemulon.postgresql.org), [COPY FREEZE disallowed on partitioned tables](https://www.postgresql.org/message-id/E1gayVV-0000Sj-Pv%40gemulon.postgresql.org), [zstd TOAST patch thread](https://www.postgresql.org/message-id/CAFAfj_GGY4W81XjtYLvYOhqPtvfZbBNj=YRS6Mq_0SA9AqEwoQ@mail.gmail.com), [pg_duckdb](https://github.com/duckdb/pg_duckdb)
