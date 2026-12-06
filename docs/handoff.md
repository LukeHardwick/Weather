# Handoff: Met Office NetCDF → PostgreSQL ingest spike

**Date:** 6 December 2026 (updated from 4 December). **Read this first**, then [research-rethink.md](research-rethink.md) and [tile-storage-explained.md](tile-storage-explained.md) for the current design and benchmarks.

## Where things stand

The spike loads Met Office Global Deterministic 10km NetCDF files (downloaded by hand) into PostgreSQL 17, cropped to the NATO MissionLand area (default), using **32×32 × 1-lead exact float32 `bytea` tiles** with raw source wind fields, memory-mapped NetCDF reads, 128-row band streaming for World-scale memory bounding, and a 4-writer PostgreSQL cap.

* **Loading:** a full day (1,259 files, 32.6 GB, 53 parameters) loads in **9.75–10.13 s** (`scripts/timed-ingest.sh` on 6 Dec, AC power; client CPU **23.8–24.1 s** (`18.3u / 5.5s`), DB sum **31.5–32.8 s**, peak RSS **0.51–0.66 GB** — down from 12.3–13.6 s wall, 41 s CPU, 75–91 s DB sum, and 1.2–1.3 GB RSS before the 6 Dec improvements).
* **Storage:** **844 MB** total (`787 MB` tile data) as 100,720 tile rows covering `320×256` aligned cells (~5% smaller per cell than `16×16 × 6h`, 100% TOAST LZ4 compressed). Scales 60× to **~50–55 GB / day** for a full `World` (`2560×1920`) run (~10–20 min estimated wall time, < 1–2 GB client RAM with 128-row band streaming).
* **Reads (`Weather.ReadHarness`, binary, 850 hPa temp, 8 clients):**
  * `tiles` (uncached SQL `substring()` + `lead_minutes = ANY(...)`): `position` **5,913 req/s** (p50 1.30 ms), `profile` **2,510 req/s** (p50 3.15 ms), whole MissionLand `area` **898 req/s** (p50 8.76 ms, 294 MB/s).
  * `tiles-cached` (`Microsoft.Extensions.Caching.Hybrid` 10.11.1, 256 MB L1 cap): `profile` **63,898 req/s** (p50 0.09 ms, up to **83,726 req/s** at 32c), `area` **1,893 req/s** (p50 3.24 ms, 620 MB/s).
* **Schema, reliability & tests:** entities split into `src/Weather.Data/Entities/`, `IEntityTypeConfiguration<T>` per model in `src/Weather.Data/Configurations/`, descriptive column names, FKs on all metadata tables, pooled `DbContextFactory`, two clean migrations (`Initial` + `AddTilePartitioning`), benchmark tables isolated in `BenchDbContext` (`benchmarks/Weather.Benchmarks/Migrations/`), session advisory lock on `model_run` ingest, and all 11 audit bugs fixed.
* **Accuracy & Tests:** `verify` on 60 random files matches bit-for-bit (including tile shape/level-count checks and raw wind); all **26 tests** (22 unit + 4 PostgreSQL `PartitionTests`) pass with 0 build warnings.

## Documents

| File | What it is |
|---|---|
| [spike-report.md](spike-report.md) | Results, benchmarks, storage design, round-1 review (updated for float32) |
| [tile-storage-explained.md](tile-storage-explained.md) | How a tile stores values, how to read them in C# and SQL, and why float32 in `bytea` |
| [review-round-2.md](review-round-2.md) | Round-2 findings (B/P/D/S items) with a suggested order of work. Most ★ items are done; P8, P11 and S14–S16 remain open. |
| [junior-import-findings.md](junior-import-findings.md) | Consolidated findings from the first-import benchmarks, replay, and [`JuniorSchema.sql`](../JuniorSchema.sql) |
| [research-rethink.md](research-rethink.md) | 5 Dec research: DB vs junior schema, new requirements, all redesign ideas with status, HDF5/PureHDF evaluation, read harness and first load numbers, open questions |
| [junior-code-questions.md](junior-code-questions.md) | Original questions for the earlier import; schema questions now answered by [`JuniorSchema.sql`](../JuniorSchema.sql) |
| `README.md` | How to configure, run, test and benchmark |

## What changed on 3 December

| Change | Why | Evidence |
|---|---|---|
| Tiles store float32 exactly; `TileCodec` (16-bit codes, scale/offset) removed | The user chose exact values over 1.5× less storage | 1,008 MB vs 676 MB per day; `verify` identical on 60 files |
| `data` is `bytea` (little-endian float32), not `real[]` | Same size; `bytea` loads 1.5–1.8× faster and reads 3.6–7.8× faster | `TileFormatBenchmarks` (BenchmarkDotNet), `data/bench-tileformat.log` |
| SQL functions `tile_value(data, i)` and `tile_values(data)` | Plain SQL can't read float32 from bytes | Checked bit for bit on 436,224 real values plus NaN, ±Infinity, −0, subnormals and the largest float32 |
| `verify` requires identical values | There is no rounding any more | `data/verify-float32.log` |
| `TileScheme.ValueIndex`, `TileData.Values` | One place for the index formula and the byte → float view | Unit tests |
| Migration `20261203091914_TileFloat32` | Recreates `tile` (dropping its data), drops `scale`/`offset`, creates the SQL functions | Applied to the local database |
| `TileFormatBenchmarks` | Measures `bytea` against `real[]` | |
| `scripts/timed-ingest.sh` | Repeatable full-day timings from empty tables, `CHECKPOINT` before each run | `data/ingest-float32-*.log` |
| **P15 done:** `WalCompressionBenchmarks` (load and freeze × off/pglz/lz4/zstd) | `wal_compression` makes no difference to the load (under 200 FPIs; 1,068 MB WAL for every setting). For a freeze after a checkpoint, zstd writes 25% less WAL and lz4 8% less. Freezing straight after the load writes 97–98% less than any setting. | `data/bench-walcompression.log`, `data/freeze-no-checkpoint.log`, [spike-report.md](spike-report.md#wal-compression-p15) |
| Local server restarted from `docker-compose.yml` | P15: make the file's settings apply | Now `wal_compression=lz4`, `checkpoint_timeout=15min`; data kept; `verify` on 60 files identical (`data/verify-walcompression.log`) |
| Extension `pg_walinspect` created in the `weather` database | The WAL benchmark reads full-page-image bytes with it | Created by the benchmark, outside the migrations |
| **B2 done:** migration `20261203102425_TilePartitionLock`; parameters registered with `ON CONFLICT DO NOTHING` | Two ingests on the same day could both try to create the day's partition; the second failed with 42P07 | `PartitionTests` failed before the migration and passes after it. MissionLand and World started together on a dropped partition: no clash. |
| **B1 done:** `Ingester.PartlyLoadedBlocks` | Loading a folder with only some of a block's files deleted the other files' tiles. `ingest` now stops before changing anything (an unhandled `InvalidOperationException`, exit code 1). | 4 unit tests; a T+5-only top-up is refused and nothing changes (`data/b1-topup-refused.log`) |
| `BenchServices.ConnectionString` and a connection-string override in `BenchServices.Build` | The WAL benchmark sets `wal_compression` through the connection string | |
| New finding **B8** | Under memory pressure two blocks passed Npgsql's 30 s command timeout and the run was marked `failed` | `data/b2-concurrent-missionland.log` |
| Day reloaded at 10:29 with the new code | `scripts/timed-ingest.sh b1b2 2` (22.4 s and 31.0 s while the machine was short of memory) | `data/ingest-b1b2-run*.log`; `verify` on 60 files identical (`data/verify-b1b2.log`) |
| Docs | Report, review, README and explainer updated for float32, P15, B2 and B1; this handoff | |

## Things that will catch you out

1. **Server settings changed at 10:16 on 3 December.** Until then the local server ran with `wal_compression=off` and `checkpoint_timeout=5min`, because it was started before those lines were added to `docker-compose.yml`. Every measurement before 3 December 10:16 used those settings. It has since been restarted from the file: `wal_compression=lz4`, `checkpoint_timeout=15min`.
   * P15 showed `wal_compression` doesn't change load times. The longer checkpoint timeout may make full-day timings a little steadier. Earlier and later timings should be comparable, but say which settings a number was measured with. No full-day load has been timed on a quiet machine since the restart (see item 11).
2. **Migrations were squashed on 4 December (S11).** Any database created under the earlier six-migration history (`Initial` … `TilePartitionLock`) must be recreated (`DROP SCHEMA public CASCADE; CREATE SCHEMA public;` then `dotnet ef database update`).
3. **The decompression trap in SQL.** Reading a stored `bytea` value many times (`get_byte` in a loop or subquery) can decompress the whole tile on every read: 5.2 s for one tile instead of 19 ms. Copy it once first (`data || ''::bytea`, in a `MATERIALIZED` CTE or a PL/pgSQL variable). This is why `tile_values` is PL/pgSQL; a SQL-language version ran for over 5 minutes on one tile.
4. **Operator precedence in PostgreSQL:** `|` and `<<` have the same precedence, so `a | b << 8` is `(a | b) << 8`. Put brackets around every shift.
5. **`WITH ORDINALITY` returns `bigint`;** cast the index to `int` before calling `tile_value`.
6. **`ingest` now refuses partly loaded blocks (B1).** If a block already has loaded files that aren't in the input, for example after a re-run with a smaller `--max-lead` or a folder holding only a late lead, it stops before changing anything and lists the blocks. Pass the same `--max-lead` and `--params`, and a folder with every file of those blocks.
7. **`scripts/timed-ingest.sh` deletes every loaded run** (it truncates `tile` and empties `model_run` and `ingested_file`) before each timed run.
8. **The connection string isn't in user secrets on this machine.** Commands in this session set `ConnectionStrings__Weather` as an environment variable, using the local development defaults from `docker-compose.yml`.
9. **`to_regclass` can be stale inside a function.** It uses the session's catalog cache, and taking an advisory lock doesn't refresh that cache. After waiting for a lock, look a table up in `pg_class` with a query instead. This is why B2's first fix still failed.
10. **The `TilePartitionLock` migration was edited after it was first applied here.** This machine's database was rolled back to `TileFloat32` and updated again. The first version never left this machine.
11. **This machine was short of memory from 10:26 on 3 December.** Two `pirates_recomp` processes (about 4 GB each) and a long-running PowerShell process at about 90% CPU were running, with 7 GB of swap in use. Full-day loads took 22–46 s instead of 14–16 s. Don't compare timings from that period.
12. **Hand-timed full-day runs are noisy:** `real[]` ran at 19.0–22.8 s across 5 runs. Compare formats and settings with BenchmarkDotNet, or with several `timed-ingest.sh` runs, before drawing conclusions.

## Local environment

* **PostgreSQL:** 17.12 in the `weather-postgres` container on `localhost:5432`, database and user `weather`. Docker runs in **Colima** (6 CPUs, 8 GB) on this Mac.
  * **Stopped at 10:35 on 3 December** (PostgreSQL first, then `colima stop`) to free memory. Start it again with `colima start`, then `docker-compose up -d` in the repository folder. The data is kept in the `testing_pgdata` volume.
  * Effective settings (since 3 Dec, 10:16): `shared_buffers=1GB`, `max_wal_size=4GB`, `default_toast_compression=lz4`, `wal_compression=lz4`, `checkpoint_timeout=15min`. The `weather` database also has the `pg_walinspect` extension.
* **Loaded data:** the 2026-12-02 00Z MissionLand run (`run_id = 9`) as `32×32 × 1-lead` float32 `bytea` tiles, status `complete`, partition `tile_20261202` (**844 MB**, `100,720` tiles, verified bit-for-bit on 60 files). No World run is loaded.
* **Migrations:** two clean migrations in `src/Weather.Data/Migrations/` (`20261206103336_Initial` pure EF-generated + `20261206103356_AddTilePartitioning` SQL-only), plus an isolated `BenchDbContext` migration in `benchmarks/Weather.Benchmarks/Migrations/` using `__EFBenchMigrationsHistory`.
* **Source files:** `data/raw/20261202T0000Z` (1,259 files, 32.6 GB) and `data/samples`.
* **Stack:** .NET 10.0.5 (Arm64), EF Core 10, Npgsql 10, `Microsoft.Extensions.Caching.Hybrid` 10.11.1 (in `Weather.ReadHarness`), PureHDF 2.2, BenchmarkDotNet 0.15.8, xunit v3 on Microsoft.Testing.Platform.

**Reproduce the current state:**

```bash
export ConnectionStrings__Weather="Host=localhost;Database=weather;Username=weather;Password=<local password>"
```

```bash
dotnet tool run dotnet-ef database update --project src/Weather.Data
```

```bash
dotnet run -c Release --project src/Weather.Ingest -- ingest data/raw/20261202T0000Z
```

```bash
dotnet run -c Release --project src/Weather.Ingest -- verify data/raw/20261202T0000Z --files 60
```

```bash
dotnet test -c Release
```

```bash
dotnet run -c Release --project benchmarks/Weather.Benchmarks -- --filter '*TileFormat*'
```

```bash
dotnet run -c Release --project benchmarks/Weather.Benchmarks -- --filter '*WalCompression*'
```

## Key numbers (full MissionLand day)

| Layout | Size | Load time | Exact? |
|---|---|---|---|
| **Float32 tiles in `bytea` (current)** | **1,008 MB** | **13.7–16.3 s** (5 runs, 3 Dec morning); 15.0–15.9 s means in the P15 benchmark | **yes** |
| Float32 tiles in `real[]` | 1,006–1,008 MB | 19.0–22.8 s (5 runs) | yes |
| 16-bit tiles (until 3 Dec) | 676 MB | about 14.3 s median (4 runs) | no (half a step) |
| One row per value | about 42–46 GB (scaled from a 2M-row sample) | 17.8 min for the junior's 123M-row subset with COPY | yes |

**BenchmarkDotNet, `bytea` against `real[]`** (1,350 tiles of one parameter):

| Operation | Pressure tiles | Single-level tiles |
|---|---|---|
| COPY | 1,159 ms vs 2,114 ms (1.82×) | 44.3 ms vs 64.6 ms (1.46×) |
| Read all tiles of one block into C# | 142.8 ms vs 596.3 ms (4.2×) | 5.6 ms vs 20.3 ms (3.6×) |
| Read one value per tile in SQL | 2.6 ms vs 20.2 ms (7.8×) | 1.3 ms vs 1.6 ms (1.2×) |

**SQL reads on the real table:**
* one value with `tile_value`: about 4 ms
* a 25-step time series at one point: about 6 ms
* one pressure tile with `tile_values`: 16–33 ms
* all 270 tiles of a pressure block: 4.3 s

## What to do next (start here in the next session)

### 1. Build the 50-aircraft 3D trajectory benchmark (`Weather.ReadHarness` + `Weather.ReadHarness.Load`)
This is the next highest-value step (validates R2/R4/R5 directly against the real 6DOF flight-simulation workload):
* Add a 4D point lookup endpoint (e.g. `/{backend}/runs/{id}/aircraft` or `/point3d`) taking `(lat, lon, altitudeM, validTime)` and returning interpolated temperature, wind speed/direction (converted to u/v before interpolating), relative humidity, and vertical velocity:
  * `2×2` horizontal stencil × `2` bracketing forecast leads × altitude→pressure via `geopotential_height_on_pressure_levels` (with hinted monotonic level bracketing + cross-parameter level map for 37- vs 33-level parameters).
* Add a `trajectory` pattern to `Weather.ReadHarness.Load` simulating **50, 200, and 500 aircraft** flying continuous 3D paths (~250 m/s, 1 Hz ticks, crossing `32×32` seams and an hourly lead rollover `:59:55 → :00:05`).
* Benchmark `tiles` (uncached) vs `tiles-cached` (`HybridCache`), reporting steady-state p50/p95/p99/max latency, cold-miss/rollover spikes, and working-set RAM.

### 2. High-leverage novel experiments (optional, after #1)
* **Troposphere-first level ordering + `fillfactor = 100` on daily partition PKs:** check if Met Office pressure levels are stored top-down (`0.4 hPa` first); reversing to surface-first speeds up tropospheric LZ4 `substring()` reads 1.5–3×.
* **PG17 batched multi-parameter fetch (`= ANY` / `UNNEST`)** for cold aircraft misses (1 round-trip instead of 10–12).
* **Look-ahead edge prefetch + hourly lead-rollover trickle** on top of `HybridCache` to eliminate p99/max seam and `:00:00` rollover spikes.
* **Double-buffered band pipelining** in `Ingester.cs` for ~25–40% faster `World` multi-level ingest.

### 3. Overnight `World` load & consumer questions
* Run an overnight `World` (`--coverage World`) load to replace the scaled **~50–55 GB / day** (~10–20 min) estimate with measured numbers.
* Resolve the consumer product questions in [research-rethink.md §8](research-rethink.md#8-open-questions) (required parameters/levels, retention window, units, NaN vs NULL, derived outputs).

*(Earlier round-2 items from [review-round-2.md](review-round-2.md) are largely complete: B1/B2/B5/B6/B8, C5, D7, D10, P2/P8/P9/P10/P15, S11/S12/S15 are all done; B3/B4/B7/P6/S13 are retired.)*

## Working agreements

These are the user's preferences for this repository:

* **No API and no S3 code.** Files are downloaded by hand; the target environment has no public S3 access.
* **No mention of containers in code or comments.** We connect to PostgreSQL, wherever it runs. `docker-compose.yml` is an optional local file mentioned only in the README.
* **Configuration** comes from `appsettings.json`, user secrets and environment variables (`ConnectionStrings:Weather`) through the Generic Host. No ad-hoc environment variables.
* **Benchmarks use BenchmarkDotNet.** Measure everything and report numbers honestly, including what got worse.
* **Reviews:** role-based reviewers that only report; present a merged ★ list; apply only what the user approves.
* **Deliverables stay as files in `docs/`.** Don't publish pages or artifacts.
