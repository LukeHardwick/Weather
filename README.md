# Weather ingest spike

Loads Met Office **Global Deterministic 10km** NetCDF files (downloaded by hand) into PostgreSQL 17,
cropped to a coverage area (default: NATO MissionLand, 17–43°N, 64–32°W), and benchmarks the storage
and insert options. No product API in this spike; `tools/` holds a read harness used only to measure storage options.

Results and recommendations: [docs/spike-report.md](docs/spike-report.md).

## Layout

| Path | What |
|---|---|
| `src/Weather.Core` | Grid maths, PureHDF NetCDF reader, tile builder. No database code. |
| `src/Weather.Data` | EF Core context, entities, `IEntityTypeConfiguration` classes, migrations, binary COPY writer. |
| `src/Weather.Ingest` | Command-line ingester and verifier. |
| `benchmarks/Weather.Benchmarks` | BenchmarkDotNet: EF Core vs COPY, decode/encode costs, `bytea` vs `real[]` tiles, WAL compression, block memory profiling. |
| `tools/Weather.ReadHarness` | Measuring tool, not the product API: ASP.NET Core minimal API serving point/profile/area reads from pluggable storage backends (`IReadBackend`). See [docs/research-rethink.md](docs/research-rethink.md#7-read-harness-tools). |
| `tools/Weather.ReadHarness.Load` | Closed-loop HTTP load generator for the harness (req/s, p50/p95/p99 per backend × pattern × concurrency). |
| `tests/Weather.Tests` | Unit tests, plus four database tests (`PartitionTests`) that are skipped without a connection string. |
| `scripts/download-run.sh` | Downloads a run from the public AWS bucket, on a machine that has internet access. |
| `scripts/timed-ingest.sh` | Times full-day ingests from empty tables, with `CHECKPOINT` before each run. **Deletes all loaded runs.** |
| `docker-compose.yml` | Optional: a local PostgreSQL 17 for development. Any PostgreSQL 17 server works. |

## Configuration

Settings come from `src/Weather.Ingest/appsettings.json`, then user secrets (Development only), then environment
variables, then the command line. The only required setting is the connection string `ConnectionStrings:Weather`:

```bash
dotnet user-secrets set ConnectionStrings:Weather "Host=...;Database=weather;Username=...;Password=..." --project src/Weather.Data
# or
export ConnectionStrings__Weather="Host=...;Database=weather;Username=...;Password=..."
```

The ingester, the EF Core tools and the benchmarks all read the same setting (user secrets are shared through
`UserSecretsId` in `Directory.Build.props`). The `Ingest` section sets defaults for the ingest options below.

## Run it

```bash
dotnet tool restore
dotnet tool run dotnet-ef database update --project src/Weather.Data

# Put the .nc files in a folder (any structure). File names must be the Met Office originals,
# e.g. 20261202T0600Z-PT0006H00M-temperature_on_pressure_levels.nc
dotnet run -c Release --project src/Weather.Ingest -- ingest data/raw/20261202T0000Z
dotnet run -c Release --project src/Weather.Ingest -- verify data/raw/20261202T0000Z --files 40

dotnet test   # PartitionTests needs ConnectionStrings:Weather (a migrated database); skipped without it
dotnet run -c Release --project benchmarks/Weather.Benchmarks -- --filter '*'
dotnet run -c Release --project benchmarks/Weather.Benchmarks -- memory-profile current   # or legacy: block peak memory profile
dotnet run -c Release --project benchmarks/Weather.Benchmarks -- --filter '*TileFormat*'   # bytea vs real[] for tile data
dotnet run -c Release --project benchmarks/Weather.Benchmarks -- --filter '*WalCompression*'   # wal_compression off/pglz/lz4/zstd: load and freeze (superuser; deletes loaded runs; creates pg_walinspect)
scripts/timed-ingest.sh <label> <runs>   # empties the tile tables, CHECKPOINT, times full-day ingests (local server)
```

`ingest` options: `--coverage MissionLand|World`, `--concurrency N` (default: one per processor),
`--db-writers N` (default: `min(4, concurrency)`),
`--max-lead 24`, `--params a b c` (default: all), `--freeze true|false` (default: `true`, runs `VACUUM (FREEZE, ANALYZE)`
on the day's partition right after a completed load and reports `FreezeMs` separately from `WallSeconds`). Each run writes
`ingest-summary-<time>.json` into the input folder.
Re-running is safe: files already loaded for a run are skipped, and a block of files is replaced atomically.
A block is rebuilt whole from the input, so if a block already has loaded files that aren't in the input, `ingest` stops
before changing anything and lists those blocks; ingest a folder that holds every file of the block. Duplicate files for
the same run, parameter and lead time (for example a second copy in a subfolder) are also refused before changing anything.
`verify` (options `--coverage`, `--files`, `--max-lead`, `--params`) reads stored tiles and compares every value with the original file,
applying the same `Ingest:MaxLeadHours` and `Ingest:Parameters` filters as `ingest`.
Exit code 3 if any value is not identical (NaN must stay NaN), a field has missing tiles, or a file's run is not
loaded and complete. Benchmarks find the .nc files through `Benchmarks:SamplesDir` and
`Benchmarks:RawDir` (default `data/samples` and `data/raw`).

## Code rules

Warnings are errors (`AnalysisLevel` latest-recommended, code style enforced in build), with central package
versions in `Directory.Packages.props`. Style lives in `.editorconfig`: file-scoped namespaces,
`_camelCase` private fields, braces always. Tests run on xunit v3 through Microsoft.Testing.Platform (`global.json`).

## How data is stored

* **Lookup tables (EF Core):** `dataset`, `grid`, `tile_scheme`, `coverage`, `parameter`, `model_run`,
  `ingested_file`. Parameters register themselves from file metadata the first time they are seen (safe when two
  ingests see a new parameter at once).
* **Values (`tile`, binary COPY):** one row per parameter × run × 16×16-cell tile × time block, holding every level.
  A block is a fixed 6-hour window of lead time; `lead_minutes` lists the leads present. `data` holds the float32
  values exactly as read (little-endian, 4 bytes each, in `bytea`), NaN and ±Infinity included, in
  `[lead][level][y][x]` order. Read them with `TileScheme.ValueIndex` and `TileData.Values` in C#, or with the SQL
  functions `tile_value(data, index)` and `tile_values(data)`. See
  [docs/tile-storage-explained.md](docs/tile-storage-explained.md). One partition per day of
  `reference_time` (drop a partition to delete old data), each with lz4 compression on `data`, created on first use
  under an advisory lock so several ingests can start on the same day. No foreign keys:
  the ingester owns the ids, so delete a run's tiles explicitly.
* **Wind** is stored directly as the source `wind_speed_*` and `wind_direction_*` fields (exact float32, no
  ingest-time u/v derivation; u/v conversion is a read-time concern when interpolating).
* A run is marked `complete` only when every block loaded; readers should ignore other runs.

## Known limitations

* The pressure-level `flag` variable (point below the model surface) is not stored; values there are the model's extrapolations.
* `bench_*` tables exist only for the benchmarks.
* Don't run two ingests of the same run and coverage at once: both try to create the `model_run` row (review item C7).
