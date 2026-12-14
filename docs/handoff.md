# Handoff: Met Office NetCDF → PostgreSQL ingest

**Date:** 14 December 2026. **Read this first**, then [time-and-lead-window.md](time-and-lead-window.md) and [tile-storage-explained.md](tile-storage-explained.md).

## Scope & Core Product

* **Core product:** The **ingestion pipeline** (`Weather.Core`, `Weather.Data`, `Weather.Ingest`).
* **Read harness (`tools/Weather.ReadHarness`, `tools/Weather.ReadHarness.Load`):** Measuring/verification aid only, not the product API; `Weather.Ingest verify` already verifies every stored value bit-for-bit against source `.nc` files.
* **Operational cadence:** All **4 Met Office Global Deterministic 10km runs per day** (`00Z`, `06Z`, `12Z`, `18Z`), ingesting **`T+1..T+6`** for dynamic parameters plus an automatic **`T+0` carveout for static `height_of_orography`**. See [time-and-lead-window.md](time-and-lead-window.md) for why ingest starts at `T+1`.

---

## Where Things Stand (14 December 2026)

* **Stable tags:**
  * `v0.1.0` — 16×16 × 6h float32 baseline
  * `v0.2.0` (`f9b11c1`) — 32×32 × 1-lead `run_id`-keyed baseline with `TileStore`, mmap reads, 128-row band streaming, and 4-writer cap
  * `main` (`c383c88`+) — **`valid_time`-keyed `tile` + `static_tile` + `T+1..T+6` operational default**
* **Storage layout:**
  * `tile` (partitioned by UTC day of `valid_time`, `tile_YYYYMMDD`): `PRIMARY KEY (coverage_id, parameter_id, valid_time, tile_y, tile_x)`, `reference_time` kept as provenance, exact little-endian float32 `bytea` with LZ4 TOAST compression. On overlap, **newer `reference_time` wins** (older runs record `superseded` in `ingested_file`).
  * `static_tile` (EF Core table with LZ4 compression): `PRIMARY KEY (coverage_id, parameter_id, tile_y, tile_x)` storing static terrain (`height_of_orography`) once per coverage so it never expires when daily partitions drop and is never duplicated 4×/day.
  * `CoverageLayout` moved from `Weather.Ingest` → `Weather.Data` (removing `ReadHarness`'s project dependency on the CLI ingester).
* **Migrations (all EF Core generated):**
  * `src/Weather.Data/Migrations/`: `20261206103336_Initial` → `20261206103356_AddTilePartitioning` → `20261214083246_SwitchToValidTimeAndStaticTiles` (pure EF-generated `static_tile`) → `20261214083324_RepartitionTileByValidTime` (PG-only `PARTITION BY RANGE (valid_time)` + LZ4 + `ensure_tile_partition`).
  * `benchmarks/Weather.Benchmarks/Migrations/`: `20261206103751_InitialBenchmarks` → `20261214083840_BenchTileValidTime` (`__EFBenchMigrationsHistory`).
* **Ingester & Verifier improvements:**
  * `Ingest:MinLeadHours = 1`, `Ingest:MaxLeadHours = 6` default in `src/Weather.Ingest/appsettings.json` (override via `Ingest__*` env vars).
  * Batched parameter registration (`NpgsqlBatch` `ON CONFLICT DO NOTHING`), coverage-level namespaced advisory lock (`pg_advisory_lock(1, hashtext(...))`), deferred `VACUUM (FREEZE, ANALYZE)` once per unique touched partition at end of `RunAsync`, and preserved `"complete"` status during incremental top-ups.
  * `Verifier` streams bands (`SplitBands`) for World-safe memory, verifies both `tile` and `static_tile` bit-for-bit, and recognises tiles superseded by a newer run.
* **Tests & build:** **31 / 31 tests** pass (`dotnet test -c Release`: 25 unit + 6 PostgreSQL `PartitionTests`), 0 warnings. Stale `.claude/worktrees/` folders removed.

---

## Before (`v0.2.0`) vs. After (`valid_time` + `static_tile`) Benchmarks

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

### `ReadHarness` (`Format=bin`, 850 hPa temp, 25 valid times, 0 errors)

| Backend · Pattern | `v0.2.0` @ 8c / 32c | Current (`valid_time`) @ 8c / 32c |
|---|---|---|
| **`tiles` · `position`** | 5,789 / 6,442 req/s (p50 1.32 / 4.65 ms) | **5,614 / 6,158 req/s** (p50 1.36 / 4.92 ms) |
| **`tiles` · `profile`** | 2,712 / 2,790 req/s (p50 2.95 / 11.49 ms) | **2,685 / 2,583 req/s** (p50 2.96 / 12.25 ms) |
| **`tiles` · `area`** | 924 / 1,029 req/s (303 / 337 MB/s) | **925 / 1,071 req/s** (303 / 351 MB/s) |
| **`tiles-cached` · `profile`** | 62,657 / 74,554 req/s (p50 0.10 / 0.35 ms) | **62,461 / 70,951 req/s** (p50 0.10 / 0.36 ms) |
| **`tiles-cached` · `area`** | 1,614 / 2,055 req/s (529 / 673 MB/s) | **1,549 / 2,160 req/s** (508 / 708 MB/s) |

---

## Documents

| File | What it is |
|---|---|
| [time-and-lead-window.md](time-and-lead-window.md) | **Current time model:** why `valid_time`, why `T+1..T+6` instead of `T+0..T+5`, `height_of_orography` carveout, day-boundary note |
| [tile-storage-explained.md](tile-storage-explained.md) | How `tile` and `static_tile` store float32 `bytea` values, C# and SQL reads, and `bytea` vs `real[]` rationale |
| [spike-report.md](spike-report.md) | Original spike results, EF Core vs COPY benchmarks, WAL compression (historical baseline) |
| [research-rethink.md](research-rethink.md) | 5–6 Dec architecture research, HDF5/PureHDF mmap evaluation, rejected alternatives, open consumer questions |
| [review-round-2.md](review-round-2.md) | Round-2 audit findings (historical; completed items tracked there) |
| [junior-import-findings.md](junior-import-findings.md) | Findings from earlier import vs [`JuniorSchema.sql`](../JuniorSchema.sql) |
| [README.md](../README.md) | Configuration, commands, storage overview |

---

## Local Environment

* **PostgreSQL:** 17.12 in `weather-postgres` (Colima) on `localhost:5432`, database/user `weather`, password `weather_dev`.
  * Homebrew `postgresql@16` was stopped on 14 Dec to free port `5432` for `weather-postgres` (another session will restart PG 16 later if needed).
  * Effective PG 17 settings: `shared_buffers=1GB`, `max_wal_size=4GB`, `default_toast_compression=lz4`, `wal_compression=lz4`, `checkpoint_timeout=15min`.
* **Loaded data:** 2026-12-02 00Z full day (`T+0..T+24`) loaded in `tile_20261202` (811 MB), `tile_20261203` (34 MB), and `static_tile` (80 kB).
* **Source files:** `data/raw/20261202T0000Z` (1,259 files, 32.6 GB) and `data/samples`.
* **Untracked local directories:** `Library/` and `.local/` exist in the repo root from earlier sandboxed tool runs; leave uncommitted or delete locally.
* **Connection string:** Not stored in user secrets on this machine; pass via `ConnectionStrings__Weather="Host=localhost;Database=weather;Username=weather;Password=weather_dev"`.

---

## Things That Will Catch You Out

1. **Default `appsettings.json` is `MinLeadHours = 1, MaxLeadHours = 6`:** For full-day `T+0..T+24` tests against `data/raw/20261202T0000Z`, pass `Ingest__MinLeadHours=0 Ingest__MaxLeadHours=24`.
2. **`scripts/timed-ingest.sh` deletes every loaded run** (`TRUNCATE tile, static_tile; DELETE FROM ingested_file; DELETE FROM model_run;`).
3. **Cold-start day boundary under `T+1..T+6`:** `00:00Z` of day *D* comes from day *D−1*'s `18:00Z` run (`T+6`), and day *D*'s `18:00Z` run (`T+6`) writes into `tile_{D+1}`.
4. **The decompression trap in SQL:** Reading a stored `bytea` repeatedly in SQL (`get_byte` in a loop) re-decompresses the TOAST blob on every call; use `tile_values(substring(data ...))` or copy once (`data || ''::bytea`).
5. **Operator precedence in PostgreSQL:** `|` and `<<` share precedence; bracket every shift.
6. **`to_regclass` can be stale inside PL/pgSQL:** After waiting on `pg_advisory_xact_lock`, query `pg_class` directly (already done in `ensure_tile_partition`).

---

## Suggested Next Steps

1. **Test a real 4-run day (`00Z`, `06Z`, `12Z`, `18Z` at `T+1..T+6`):** Download all 4 runs for one date (up to `MAX_LEAD=6`), ingest them in one pass and sequentially, verify `tile_YYYYMMDD` has all 24 hours gap-free, verify `height_of_orography` is written once in `static_tile` and marked `superseded` on runs 2–4, and test out-of-order re-ingest (`00Z` after `06Z`) to confirm newer-`reference_time`-wins end to end.
2. **Retention / partition pruning command:** Add a `prune` command (or retention policy) to `Weather.Ingest` that drops `tile_YYYYMMDD` partitions older than *N* days and cleans up corresponding `model_run` / `ingested_file` rows (leaving `static_tile` untouched).
3. **Overnight `World` ingest & `verify`:** Run `Ingest__Coverage=World` to measure actual World disk size (~48–52 GB/day estimated for 4×6h), wall time, peak RSS, and band-streaming `Verifier` memory.
4. **Optional tag `v0.3.0`** once the 4-run end-to-end check passes.

---

## Working Agreements

* **Core product is ingestion; no product API and no S3 code.** Files are downloaded by hand; target environment has no public S3 access.
* **Use EF Core for migrations** (`dotnet ef migrations add`) rather than hand-writing SQL; restrict `migrationBuilder.Sql` strictly to PostgreSQL features EF Core cannot express declaratively (`PARTITION BY RANGE`, `SET COMPRESSION lz4`, PL/pgSQL functions).
* **No mention of containers in code or comments.** `docker-compose.yml` is an optional local file mentioned only in `README.md`.
* **Configuration** comes from `appsettings.json`, user secrets, and environment variables through the Generic Host.
* **Benchmarks use BenchmarkDotNet** (or `scripts/timed-ingest.sh` with `CHECKPOINT`); report numbers honestly.
* **Deliverables stay as files in `docs/`.**
