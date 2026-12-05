# Handoff: Met Office NetCDF → PostgreSQL ingest spike

**Date:** 4 December 2026. **Read this first**, then [spike-report.md](spike-report.md) for the full results.

> **5 December 2026:** the baseline is tagged `v0.1.0`. A research round on redesign options, new requirements (whole globe, 3D real-time reads for up to 50 aircraft, simplicity as a hard gate) and a read harness under `tools/` are written up in [research-rethink.md](research-rethink.md). Read that next.

## Where things stand

The spike loads Met Office Global Deterministic 10km NetCDF files (downloaded by hand) into PostgreSQL 17, cropped to the NATO MissionLand area.

* **Loading:** a full day (1,259 files, 32.6 GB, 53 parameters) loads in **12.4–12.8 s** (2 runs via `scripts/timed-ingest.sh memgc 2` on 3 Dec with `wal_compression=lz4`, `checkpoint_timeout=15min`, peak RSS 1.24–1.66 GB at concurrency 10; was 13.7–16.3 s before P2/P9/P10).
* **Storage:** 1,007–1,011 MB in PostgreSQL as 70,470 tile rows.
* **Accuracy:** `verify` on 60 random files finds every value bit-for-bit identical to the source.
* **Tests:** all 47 tests (43 unit tests + 4 database tests in `DatabaseTests.cs`, skipped without a connection string) pass, and the build has no warnings.

On 3 December the tile format changed from 16-bit codes (lossy, 676 MB) to **exact float32 values in a `bytea` column** (1,008 MB), with two SQL functions for reading values.

**From the round-2 review, P2, P9, P10, P15, B1, B2, B5, B6, B8, C5, S11, D10, S12 and D7 are done** (B3, B4, P6, S13 and B7 are obsolete/retired). Remaining ★ items: **P8, P11, S14–S16**; see [What to do next](#what-to-do-next).

The folder is now a git repository (`main` has the initial snapshot; `.gitignore` keeps out `data/`, `bin/`, `obj/`, `TestResults/`, `BenchmarkDotNet.Artifacts/` and `.DS_Store`).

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
* **Loaded data:** the 2026-12-02 00Z MissionLand run as float32 `bytea`, status `complete`, partition `tile_20261202` (1,011 MB; it was dropped and recreated while testing B2). Last loaded at 10:29 on 3 December by `scripts/timed-ingest.sh` and checked with `verify` on 60 files. No World run is loaded.
* **Migrations:** squashed on 4 December into a single `20261204123955_Initial` migration (S11 + D10 + S12 + junior bench tables removed). Recreate the local `weather` database (`DROP SCHEMA public CASCADE; CREATE SCHEMA public;` or recreate the volume) before running `dotnet ef database update`. (Done on this machine: as of 5 December the only applied migration is `20261204123955_Initial` and the day is reloaded.)
* **Source files:** `data/raw/20261202T0000Z` (1,259 files, 32.6 GB) and `data/samples`.
* **Stack:** .NET 10.0.5 (Arm64), EF Core 10, Npgsql 10, PureHDF 2.2, BenchmarkDotNet 0.15.8, xunit v3 on Microsoft.Testing.Platform.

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

## What to do next

### 1. Decide which round-2 items to apply

[review-round-2.md](review-round-2.md) lists the ★ items and an order of work. After the float32 change:

* **Done (3–4 Dec):** P2 (pooled `TileBatch` + direct COPY), P9 (`ReadAndEncodeBlockAsync` scope + `Wind.ToComponentsInPlace`), P10 (per-level 4 MB chunk cache + pooled `FieldSlab`), P15 (WAL compression), B1, B2, B5 (duplicate files), B6 (`verify` filters), B8 (300 s default command timeout + failure DB timing), C5 (unpaired wind leads and remaining failed files block `complete`), plus no-op re-run fix; **S11 + D10** (single squashed `Initial` migration with `(run_id, parameter_id, block, tile_y, tile_x, reference_time)` PK), **S12** (dropped `ingested_file.read_ms`), **D7** (post-load `VACUUM (FREEZE, ANALYZE)` with separate `FreezeMs` reporting), and removal of all junior replica/point-layout code (findings consolidated in [junior-import-findings.md](junior-import-findings.md), keeping [`JuniorSchema.sql`](../JuniorSchema.sql)).
* **Still open:**
  * Clean-up: S14, S15 (file finder), S16
  * Writer pipeline & DB tuning: P11, P8
* **Obsolete / retired:** B3 and B4 (no codec), P6 (no codec), S13 (superseded by P10's pooled `FieldSlab : IDisposable`), and B7 (junior replica removed).
* **Partly done:** D4. The SQL decode functions now exist; `block = ANY` in readers does not.

### 2. Remaining consumer questions

Schema questions are now answered by [`JuniorSchema.sql`](../JuniorSchema.sql) and summarised in [junior-import-findings.md](junior-import-findings.md). Remaining open consumer questions (read patterns, cell-boundary tables, `cloud_layers`/`precipitation_type` derivation, `NaN` expectations, unit conversions) are listed at the end of that document.

### 3. Re-measure

**On a quiet machine,** time the full day again with `scripts/timed-ingest.sh` (several runs). This checks the current code (B1/B2) and server settings (`wal_compression=lz4`, `checkpoint_timeout=15min`) against the 13.7–16.3 s from the morning of 3 December.

These were not re-run after the switch to float32:
* the junior's world 10 m wind case (7.4 s, 447 MB with 16-bit tiles)
* the EF Core vs COPY tile benchmarks (`InsertTilesBenchmarks`)

(`DecodeBenchmarks` and `WindEncodeBenchmarks` were re-run on 3 December after P2/P9/P10; see [spike-report.md](spike-report.md#reading-and-encoding).)

The whole-world size estimate is now about 70 GB per day; it is scaled from MissionLand, not measured.

## Working agreements

These are the user's preferences for this repository:

* **No API and no S3 code.** Files are downloaded by hand; the target environment has no public S3 access.
* **No mention of containers in code or comments.** We connect to PostgreSQL, wherever it runs. `docker-compose.yml` is an optional local file mentioned only in the README.
* **Configuration** comes from `appsettings.json`, user secrets and environment variables (`ConnectionStrings:Weather`) through the Generic Host. No ad-hoc environment variables.
* **Benchmarks use BenchmarkDotNet.** Measure everything and report numbers honestly, including what got worse.
* **Reviews:** role-based reviewers that only report; present a merged ★ list; apply only what the user approves.
* **Deliverables stay as files in `docs/`.** Don't publish pages or artifacts.
