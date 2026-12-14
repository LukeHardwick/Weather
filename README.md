# Weather ingest

Loads Met Office **Global Deterministic 10km** NetCDF files (downloaded by hand) into PostgreSQL 17,
cropped to a coverage area (default: NATO MissionLand, 17–43°N, 64–32°W; also supports `World`), and
verifies stored tiles bit-for-bit against the source files. The core product is the ingestion pipeline;
`tools/` holds a minimal read harness used only for storage verification and benchmarking.

* Time model & why ingest starts at `T+1` (`T+1..T+6` + `height_of_orography` carveout): [docs/time-and-lead-window.md](docs/time-and-lead-window.md).
* Storage layout & benchmarks: [docs/tile-storage-explained.md](docs/tile-storage-explained.md) and [docs/spike-report.md](docs/spike-report.md).

## Layout

| Path | What |
|---|---|
| `src/Weather.Core` | Grid maths, PureHDF NetCDF reader, tile builder. No database code. |
| `src/Weather.Data` | EF Core context, entities, `IEntityTypeConfiguration` classes, `CoverageLayout`, migrations, `TileStore`, binary COPY writer. |
| `src/Weather.Ingest` | Command-line ingester and band-streaming verifier. |
| `benchmarks/Weather.Benchmarks` | BenchmarkDotNet: EF Core vs COPY, decode/encode costs, `bytea` vs `real[]` tiles, WAL compression, block memory profiling. |
| `tools/Weather.ReadHarness` | Measuring/verification tool, not the product API: ASP.NET Core minimal API serving `position`/`profile`/`area` reads by `validTime` (`tiles` and `HybridCache`-backed `tiles-cached`). |
| `tools/Weather.ReadHarness.Load` | Closed-loop HTTP load generator for the harness. |
| `tests/Weather.Tests` | Unit tests, plus PostgreSQL `PartitionTests` (skipped without a connection string). |
| `scripts/download-run.sh` | Downloads a run from the public AWS bucket, on a machine that has internet access. |
| `scripts/timed-ingest.sh` | Times ingests from empty tables, with `CHECKPOINT` before each run. **Deletes all loaded runs.** |
| `docker-compose.yml` | Optional: a local PostgreSQL 17 for development. Any PostgreSQL 17 server works. |

## Configuration

Settings come from `src/Weather.Ingest/appsettings.json`, then user secrets (Development only), then environment
variables (`Ingest__*`, `ConnectionStrings__Weather`). The only required setting is `ConnectionStrings:Weather`:

```bash
dotnet user-secrets set ConnectionStrings:Weather "Host=...;Database=weather;Username=...;Password=..." --project src/Weather.Data
# or
export ConnectionStrings__Weather="Host=...;Database=weather;Username=...;Password=..."
```

The ingester, EF Core tools, benchmarks, and read harness all share the same setting (`UserSecretsId` in
`Directory.Build.props`). `Ingest` settings in `appsettings.json` (overridable via `Ingest__*` env vars):

* `Ingest:Coverage` — coverage name (`MissionLand` or `World`, default `MissionLand`)
* `Ingest:Concurrency` — parallel file decoders (`0` = one per processor)
* `Ingest:MinLeadHours` / `Ingest:MaxLeadHours` — dynamic lead window (default **`1`..`6`** for the four daily 6-hourly runs; static `height_of_orography` is automatically carved out from `T+0`)
* `Ingest:Parameters` — optional list of parameter codes (empty = all)
* `Ingest:FreezeAfterLoad` — run `VACUUM (FREEZE, ANALYZE)` once per touched `valid_time` partition at the end of a batch (default `true`)

## Run it

```bash
dotnet tool restore
dotnet tool run dotnet-ef database update --project src/Weather.Data

# Put the .nc files in a folder (any structure). File names must be the Met Office originals,
# e.g. 20261202T0600Z-PT0006H00M-temperature_on_pressure_levels.nc
# Default appsettings.json ingests T+1..T+6 (+ T+0 height_of_orography):
dotnet run -c Release --project src/Weather.Ingest -- ingest data/raw/20261202T0000Z
dotnet run -c Release --project src/Weather.Ingest -- verify data/raw/20261202T0000Z --files 40

# Override lead window or coverage via environment variables (e.g. full T+0..T+24 day):
Ingest__MinLeadHours=0 Ingest__MaxLeadHours=24 dotnet run -c Release --project src/Weather.Ingest -- ingest data/raw/20261202T0000Z

dotnet test   # PartitionTests needs ConnectionStrings:Weather (a migrated database); skipped without it
dotnet run -c Release --project benchmarks/Weather.Benchmarks -- --filter '*'
dotnet run -c Release --project benchmarks/Weather.Benchmarks -- memory-profile current
scripts/timed-ingest.sh <label> <runs>   # empties tile/static_tile/run tables, CHECKPOINT, times ingests
```

Each `ingest` run writes `ingest-summary-<time>.json` into the input folder.
Re-running is safe: files already loaded or superseded for a run are skipped, and each file's tiles are replaced
atomically. Duplicate files for the same run, parameter and lead time are refused before changing anything.
`verify` (`--files N`, default 40) streams bands from PostgreSQL (`tile` and `static_tile`) and compares every value
bit-for-bit against the original NetCDF file (NaN stays NaN), applying the same `Ingest:*` filters as `ingest`.
Exit code 3 if any value differs, tiles are missing, or a file's run is not complete.

## Code rules

Warnings are errors (`AnalysisLevel` latest-recommended, code style enforced in build), with central package
versions in `Directory.Packages.props`. Style lives in `.editorconfig`: file-scoped namespaces,
`_camelCase` private fields, braces always. Tests run on xunit v3 through Microsoft.Testing.Platform (`global.json`).

## How data is stored

* **Lookup & bookkeeping tables (EF Core):** `dataset`, `grid`, `tile_scheme`, `coverage`, `parameter`, `model_run`,
  `ingested_file`. Parameters register themselves from file metadata the first time they are seen (batched with
  `ON CONFLICT DO NOTHING`).
* **Dynamic values (`tile`, binary COPY, partitioned by `valid_time`):** one row per `(coverage_id, parameter_id, valid_time, tile_y, tile_x)`,
  holding every level of a 32×32-cell tile, with `reference_time` stored as provenance. On overlap, **newer `reference_time` wins**
  (older runs record `superseded` in `ingested_file` and never clobber fresher forecasts). `data` holds exact little-endian float32
  values in `bytea` with LZ4 TOAST compression, in `[level][y][x]` order (`TileScheme.ValueIndex`, `TileData.Values`, and SQL
  `tile_value`/`tile_values`). One partition per UTC day of `valid_time` (`tile_YYYYMMDD`), created on first use under a namespaced
  advisory lock. Drop a partition to delete an exact calendar day.
* **Static terrain (`static_tile`, EF Core table + binary COPY):** `height_of_orography` (emitted only at `T+0`) is carved out from
  `MinLeadHours` and stored once per `(coverage_id, parameter_id, tile_y, tile_x)` with LZ4 compression so it never expires when daily
  partitions drop and is never duplicated across 6-hourly runs.
* **Operational lead window (`T+1..T+6`):** avoids the 6-hourly gap on the 10 Met Office interval/accumulated parameters (`-PT01H`/`-PT03H`,
  which do not exist at `T+0`) and avoids `T+0` model spin-up. See [docs/time-and-lead-window.md](docs/time-and-lead-window.md).
* **Wind** is stored directly as the source `wind_speed_*` and `wind_direction_*` fields (exact float32; u/v conversion is a read-time concern).
* Concurrent ingests for the same `(dataset, coverage)` are serialised via a namespaced PostgreSQL session advisory lock.
* Large multi-level fields (e.g. `World`, > 64 MiB raw) automatically stream in 128-row horizontal bands (matching Met Office 128×128 NetCDF chunks) in both `Ingester` and `Verifier` so client peak RSS stays bounded regardless of core count.

## Known limitations

* The pressure-level `flag` variable (point below the model surface) is not stored; values there are the model's extrapolations.
