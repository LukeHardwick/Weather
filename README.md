# Weather ingest

Loads Met Office **Global Deterministic 10km** NetCDF files (downloaded by hand) into PostgreSQL 17,
cropped to a coverage area (default: NATO MissionLand, 17–43°N, 64–32°W; also supports `World`), and
verifies stored tiles bit-for-bit after signed-zero normalisation against the source files. The core product is the ingestion pipeline.

* Time model & why ingest starts at `T+1` (`T+1..T+6` + `height_of_orography` carveout): [docs/time-and-lead-window.md](docs/time-and-lead-window.md).
* [Current four-run benchmark](docs/operational-day/README.md) and [per-day measurements](docs/operational-day/phase4.5-days.csv).
* [Productionisation plan](docs/ingest-productisation.md), [handoff](docs/handoff.md) and [source-size comparison](docs/source-size.md).
* Storage layout & benchmarks: [docs/tile-storage-explained.md](docs/tile-storage-explained.md).

New contributors can [follow one forecast through the codebase](docs/architecture.md) and find the files and tests for common changes.

## Layout

Open `Weather.slnx` in Visual Studio. Each project has its own folder beside the solution file.

| Path | What |
|---|---|
| `Weather.Core` | Grid maths, PureHDF NetCDF reader, tile builder. No database code. |
| `Weather.Data` | EF Core context, entities, `IEntityTypeConfiguration` classes, `CoverageLayout`, migrations, `TileStore`, binary COPY writer. |
| `Weather.Ingest` | Command-line ingester and band-streaming verifier. |
| `Weather.Api` | [Flight forecast example](#flight-forecast-api) using EF Core and Microsoft HybridCache. |
| `Weather.Tests` | Unit tests, plus PostgreSQL `PartitionTests` (skipped without a connection string). |
| `Weather.Benchmarks` | NetCDF, tile encoding and allocation measurements. |
| `Weather.ReadBenchmarks` | Four-run fixture and source-checked reads. |
| `scripts/download-run.sh` | Downloads a run from the public AWS bucket, on a machine that has internet access. |
| `scripts/timed-ingest.sh` | Measures four starts in a new disposable schema. |
| `docker-compose.yml` | Optional local PostgreSQL 17 server for development. |

## Set up PostgreSQL 17

Install the .NET 10 SDK. Choose **one** database setup below, then continue with [Configuration](#configuration). Both options use `localhost:5432` by default. Run the PowerShell commands from the folder containing `Weather.slnx`.

### Windows with pgAdmin 4

1. Run the [PostgreSQL 17 Windows installer](https://www.postgresql.org/download/windows/). Include **PostgreSQL Server** and **pgAdmin 4**. Set a password for the `postgres` administrator and keep port `5432` if available.
2. Open pgAdmin, expand **Servers** and connect to **PostgreSQL 17** as `postgres` using that password. If the server is missing, right-click **Servers → Register → Server**. Give it a name and enter `localhost`, your port, maintenance database `postgres` and username `postgres` on the [Connection tab](https://www.pgadmin.org/docs/pgadmin4/latest/server_dialog.html).
3. Under the server, right-click **Login/Group Roles → Create → Login/Group Role**. Set **General → Name** to `weather`, choose a separate password under **Definition**, then set **Privileges → Can login?** to **Yes**. Leave the other privileges off and save the [role](https://www.pgadmin.org/docs/pgadmin4/latest/role_dialog.html).
4. Right-click **Databases → Create → Database**. On **General**, set **Database** to `weather` and **Owner** to `weather`, then [save the database](https://www.pgadmin.org/docs/pgadmin4/latest/database_dialog.html). This lets Weather create its tables and daily partitions without superuser privileges.

Use the `weather` password in [Configuration](#configuration). If you chose a different port, change it in the connection string too.

#### Optional PostgreSQL tuning

To match the [Docker Compose settings](docker-compose.yml) on a dedicated Windows development server, follow the steps below. Weather also runs with the standard PostgreSQL settings. [`ALTER SYSTEM`](https://www.postgresql.org/docs/17/sql-altersystem.html) affects **every database on the instance**. Check that you have room for a 1 GB shared buffer pool and extra WAL files before applying these values.

In pgAdmin, connect as `postgres`, right-click the **postgres** database and open **Query Tool**. Run this query and save the current values so you can restore them later.

```sql
SELECT name, current_setting(name) AS active_value, pending_restart
FROM pg_settings
WHERE name IN ('shared_buffers', 'max_wal_size', 'default_toast_compression',
               'wal_compression', 'checkpoint_timeout')
ORDER BY name;
```

Enable **Auto commit** in the [Query Tool toolbar](https://www.pgadmin.org/docs/pgadmin4/latest/query_tool_toolbar.html). Paste the following SQL, then highlight and execute **one statement at a time**. PostgreSQL rejects `ALTER SYSTEM` inside a transaction.

```sql
ALTER SYSTEM SET shared_buffers = '1GB';
ALTER SYSTEM SET max_wal_size = '4GB';
ALTER SYSTEM SET default_toast_compression = 'lz4';
ALTER SYSTEM SET wal_compression = 'lz4';
ALTER SYSTEM SET checkpoint_timeout = '15min';
```

Changing `shared_buffers` requires a server restart, which disconnects all clients. When it is safe to interrupt the instance, press **Win+R**, enter `services.msc` and press **Enter**. Right-click the PostgreSQL 17 service for this instance and choose **Restart**.

Reconnect in pgAdmin and rerun the query above. All five active values should match the SQL settings and every `pending_restart` should be `false`. Continue with [Configuration](#configuration).

### Optional alternative with Docker Compose

With Docker running and host port `5432` free, start the [development server](docker-compose.yml).

```powershell
docker compose up -d postgres
```

On first start Compose creates the `weather` login and database. The local development password defaults to `weather_dev`. To choose your own, set `POSTGRES_PASSWORD` before the first start. The `pgdata` volume retains the database and original password across restarts. Use `docker compose stop postgres` to stop the server.

## Configuration

In PowerShell, enter the password for `weather` when prompted. Keep this window open for the build, migration and ingest commands. The connection string lasts for this session.

```powershell
$credential = Get-Credential -UserName weather -Message 'Weather database password'
$connection = [System.Data.Common.DbConnectionStringBuilder]::new()
$connection.set_ConnectionString('Host=localhost;Port=5432;Database=weather;Username=weather')
$connection['Password'] = $credential.GetNetworkCredential().Password
$env:ConnectionStrings__Weather = $connection.ToString()
```

For Bash, use `export ConnectionStrings__Weather='Host=localhost;Port=5432;Database=weather;Username=weather;Password=REPLACE_ME'` with your password.

For repeated local use, the EF Core tools and the ingester's Development profile share the `weather-ingest` user-secrets store. To save the setting from PowerShell, run

```powershell
dotnet user-secrets set ConnectionStrings:Weather "$env:ConnectionStrings__Weather" --project Weather.Data
```

Environment variables take precedence over user secrets and `Weather.Ingest/appsettings.json`. Keep passwords out of Git. Override these settings with `Ingest__*` environment variables.

* `Ingest:Coverage` — coverage name (`MissionLand` or `World`, default `MissionLand`)
* `Ingest:Concurrency` — parallel file decoders (`0` = one per processor)
* `Ingest:MinLeadHours` / `Ingest:MaxLeadHours` — dynamic lead window (default **`1`..`6`** for the four daily 6-hourly runs; static `height_of_orography` is automatically carved out from `T+0`)
* `Ingest:Parameters` — optional list of parameter codes (empty = all)
* `Ingest:FreezeAfterLoad` — run `VACUUM (FREEZE, ANALYZE)` once per touched `valid_time` partition at the end of a batch (default `true`)

## Build and run

Build the solution and apply the [EF Core migrations](Weather.Data/Migrations) to the empty `weather` database. The handwritten partition SQL requires [LZ4 support](https://www.postgresql.org/docs/17/runtime-config-client.html#GUC-DEFAULT-TOAST-COMPRESSION) in PostgreSQL. You can complete this step before downloading any forecast files.

```powershell
dotnet tool restore
dotnet build Weather.slnx -c Release
dotnet tool run dotnet-ef database update --project Weather.Data --configuration Release --no-build
```

On a fresh database, EF may log a failed lookup of `__EFMigrationsHistory` before creating that table. Check that the command finishes with `Done.` In pgAdmin, right-click the **weather** database, open **Query Tool** and run this check. It should return two rows, `MissionLand` and `World`.

```sql
SELECT name FROM coverage ORDER BY name;
```

### Download the four forecast runs

From the repository root in Git Bash or Bash, set `https_proxy` if your network requires it. Use the same terminal for the download.

```bash
# export https_proxy="http://proxy.company.com:8080"
for hour in 00 06 12 18; do
  bash scripts/download-run.sh "20261202T${hour}00Z" 6 8 || break
done
```

The arguments select leads through six hours and up to eight parallel downloads per run. The script reports each AWS listing page, then shows the percentage of selected files processed, including skipped and failed files. The loop stops on an incomplete run. Rerun it to retry missing files. Existing non-empty files are skipped without checking their contents.

### Ingest and verify

Once you have a complete 00Z delivery under `data/raw/20261202T0000Z`, run the following in PowerShell. Raw NetCDF files are excluded from Git.

```powershell
dotnet run --no-build -c Release --project Weather.Ingest -- ingest data/raw/20261202T0000Z
dotnet run --no-build -c Release --project Weather.Ingest -- verify data/raw/20261202T0000Z --files 40
```

### Schema and publication

Run `database update` to apply both migrations in order.

1. [`InitialProduction`](Weather.Data/Migrations/20261221132455_InitialProduction.cs) contains the EF-generated tables, indexes and seed data, including `static_tile`.
2. [`AddTilePartitioning`](Weather.Data/Migrations/20261223093936_AddTilePartitioning.cs) contains the handwritten SQL for LZ4 compression, the partitioned `tile` table and `ensure_tile_partition`. Ingest calls this function to create daily partitions.

If you already applied the combined `InitialProduction`, run the same update. EF records the second migration and keeps your existing partitions and data. **Rolling back to `InitialProduction` drops the forecast tiles.** The retired six-migration spike still requires a separate fresh database.

Both `ingest` and `verify` check the deployed migration history and required relations before input inspection. An incompatible or pending schema returns exit code 4. Neither command applies migrations. `audit-input` remains offline.

Publication is atomic per field. Read `field_availability` by coverage, parameter and valid time for the current reference time, SHA-256, optional interval bounds and tile and level counts. Read `static_availability` by coverage and parameter for terrain. The first terrain run retains ownership. An explicit correction can replace that owner's revision. Newer reference times win forecast overlaps. A query can see fields from different cycles. Join availability to tiles in one statement or use a repeatable-read transaction across multiple statements.

Each run records its full operational manifest in `expected_file`, including when started with a subset. The canonical filename identifies the parameter and lead within that run. `ingested_file` records processing outcomes, including backfills. Run completion does not imply that the run still owns every field.

### Input contract

The CLI searches recursively for canonical Met Office filenames. Operational mode checks each discovered reference cycle against the [v1 schedule](Weather.Ingest/DatasetDefinition.cs). A complete drop has 305 exact keys. The raw directory can also hold dynamic analyses and longer forecasts outside leads 1–6. Without a requested day the CLI makes no claim about cycles absent from the directory.

```sh
cli=Weather.Ingest/bin/Release/net10.0/Weather.Ingest.dll
# Check the 00Z, 06Z, 12Z and 18Z reference cycles without a database
dotnet "$cli" audit-input data/raw --day 20261202
# Ingest all four, optionally saving a new report outside the input directory
dotnet "$cli" ingest data/raw --day 20261202 --report data/day-20261202.json
dotnet "$cli" verify data/raw --day 20261202 --all
# Load only a selected parameter from the 00Z run
Ingest__Parameters__0=temperature_at_screen_level dotnet "$cli" ingest data/raw/20261202T0000Z --subset
# Backfill longer leads from the 00Z run
Ingest__MinLeadHours=7 Ingest__MaxLeadHours=12 dotnet "$cli" ingest data/raw/20261202T0000Z --subset
```

Use `--day yyyyMMdd` for an entire UTC reference day. The 24 valid hours end at the following midnight. The audit checks inputs only. Operational mode refuses missing, duplicate or unexpected keys before publication. Use `--subset` on ingest or verify for a partial directory or custom filters. A successful subset can leave the run `partial`. Only committed successful or superseded revisions covering all 305 expected keys can complete it. A changed file at the same key requires explicit `--correct` on ingest. This applies to all changed inputs in scope, so isolate reviewed corrections with `--subset`. A correction still respects newer forecasts and terrain ownership.

Finish deliveries under a temporary extension and rename them atomically to `.nc`. Keep published files immutable while commands run. Hidden filenames and temporary suffixes such as `.nc.part` are ignored. The reader checks file size and timestamps around validation, hashing and encoding. These checks cannot prevent a producer changing bytes in place while restoring timestamps. Symbolic link inputs are unsupported. Input issues are categorised on stderr. See the exit codes below.

Every command checks directory and filename completeness for its scope first. Verification samples
up to 40 selected files by default. A positive `--files N` changes the sample size. Only sampled
files get content, digest and database checks, so unsampled corruption can pass. Preflight counts,
bytes and timings describe the inspected files. Use `verify --all` for every selected file in
reference-cycle and ordinal path order. It cannot be combined with `--files`. Ingest and offline
audit always inspect their full selection.

For the files inspected, each command checks NetCDF headers, time bounds, coordinates, levels and missing values and computes SHA-256 over each selected source file. The digest is committed with its field outcome. Identical successful or superseded revisions skip decoding and writes. Verification checks stored values in the sampled files against NetCDF with source zeros normalised to +0. Ingest prints a JSON array of started runs. Use `--report` to also write it to a new file outside the input tree.

### What the metadata checks guarantee

The schedule defines the expected codes, leads and interval durations. Each selected file
must have an intact supported HDF5 envelope, the declared UTC times and bounds, an
unscaled float32 grid in the expected orientation and supported vertical coordinates.
Only NaN missing markers are accepted. A selection must agree on descriptive metadata,
scalar height, missing markers and ordered levels for each code.

The first valid delivery establishes variable name, standard name (or long name), units,
cell methods, level type and ordered levels for a parameter. Review the provider and first
delivery carefully. A consistent but semantically wrong name or unit can pass registration.
Later ingest and verification compare those registered columns, including on corrections.
The existing schema does not persist scalar heights, secondary names or missing markers.
Offline audit checks only the selected delivery and cannot compare against registration.
Neither metadata inspection nor hashing proves that every compressed chunk decodes.

### Recovery and exit codes

Run the same selection again after an interruption, using a new report path. Provide the original immutable files. Only use `--correct` for reviewed revisions. The next writer for the coverage reconciles interrupted runs with their stored manifests before beginning work. Transactions cover one entire field, including all World bands. Successful acknowledgements request PostgreSQL `synchronous_commit=on`. Use a server with fsync enabled and reliable durable storage. A lost acknowledgement leaves the result uncertain until checked. Each field transaction gets one attempt. On database failure the CLI stops admitting
work and starting cycles, lets active transactions settle and exits 5. Check
`UncertainCommits` for filenames with an unknown result. They remain unfinished in
the invocation report and never get a definitive failure record. The retries counter
has been removed. Rerun the same immutable selection with the original correction
approval if needed. The next invocation checks the digest again after acquiring the
field lock in case a previous commit was still finishing. Successful revisions skip
and the remaining files load. Maintenance failure remains independently recoverable.

| Exit | Meaning |
|---|---|
| 0 | Successful operation, including a valid partial subset |
| 2 | Invalid input, filter or unapproved correction |
| 3 | Verification mismatch |
| 4 | Missing or incompatible schema |
| 5 | Database failure. Check connectivity and replay |
| 6 | Incomplete required input. Deliver the missing files |
| 7 | Processing, configuration or report failure |
| 8 | Committed data retained. Check and rerun maintenance on the listed partitions |
| 130 | Cancelled. Replay to reconcile progress |

`DiscoveredFiles` includes recognised files outside the selection. `Files` counts selected files. Skipped, written, superseded, failed and unfinished counts describe this invocation. `Status` describes the persisted manifest, so a failed correction may leave a previously complete run intact. Check the exit code and `Error` as well. Read current publication times from `field_availability`. The report omits
`LatestValidTime`, `LatestReferenceTime` and per-file timing totals
(`ReadMsTotal`, `EncodeMsTotal`, `DbMsTotal`). Enable
`Logging__LogLevel__Weather=Debug` for per-file progress. Preflight times print separately. `WallSeconds` covers run processing, with shared partition maintenance charged once to the last run touching each partition in `FreezeMs`. An abrupt kill may produce no report.

The decoder limit uses a 512 MiB budget for live pixel buffers based on the largest selected level count and band, including pooled slab and packed buffer rounding plus all-raw exceptions. Libraries, pool retention and runtime overhead add to RSS. Writers are capped at four and leave one connection for the coverage lock. Configure at least two pool connections. World uses aligned bands and can run fewer workers.

Run `ConnectionStrings__Weather='' dotnet test -c Release` for unit tests. Use `dotnet test -c Release` with a migrated **disposable** database for the integration suite. Those tests create and remove test rows and partitions.

With a Release build, Python 3, psql and the real 2 December drops, run `python3 scripts/test-recovery.py`. Point both psql and `ConnectionStrings__Weather` at the same disposable PG17 database with schema creation privileges. Set `PGHOST` to the disposable local PostgreSQL Unix socket directory. The test suppresses the server COMMIT reply after COPY, checks durable tuple versions and replays the interrupted selection. The script creates a unique schema, interrupts only its own CLI workers and removes the schema on exit. It also tests superseded World forecasts using the 00Z T+7 and 06Z T+1 pressure temperature files. It deliberately changes and removes a last-band tile inside its disposable schema.

The Release test runner can also be invoked directly with `dotnet Weather.Tests/bin/Release/net10.0/Weather.Tests.dll`. Check the skipped count when running database tests.

## Flight forecast API

After loading MissionLand, use the same `ConnectionStrings__Weather` setting and start the local example.

```sh
dotnet run -c Release --project Weather.Api -- --urls http://127.0.0.1:5187
```

In another terminal, request the grid cell containing the aircraft. Supply a timestamp with a UTC offset or `Z`.

```sh
curl 'http://127.0.0.1:5187/forecast?latitude=30&longitude=-57&at=2026-12-02T05:15:00Z'
```

The [GET endpoint](Weather.Api/Program.cs) returns the cell centre in `cellLatitude` and
`cellLongitude` and 16 scalar `readings`. For this example the centre is 30.046875° N,
57.0234375° W. The response covers 05Z and 06Z, with temperature, relative humidity,
wind speed and wind direction at 25,000 and 30,000 Pa. Each reading carries the parameter
code, source units, pressure, value, valid time and winning reference time.

* The position must be within MissionLand, including its edges. On an internal grid line
  the cell immediately north or east wins. Coordinates outside the coverage return 400.
* The two times are the containing UTC hour and the next hour. Values are returned as
  published without interpolation. Missing or incomplete forecasts return 404.

To follow the example, start in [Program.cs](Weather.Api/Program.cs), then open
[FlightForecasts.ReadAsync](Weather.Api/FlightForecasts.cs). It locates the cell in a
32 × 32 tile. [FlightStore](Weather.Api/FlightStore.cs) queries EF Core navigation
properties for the current publications in one round trip. On a miss, it fetches all
four parameters for a tile and hour together. The reader checks that the tile still
matches the publication and retries once if the publication changed.

Microsoft HybridCache shares the decoded tile within one process for two minutes.
Nearby positions can reuse it. Reference times and source digests in the key let a
new forecast or correction take effect on the next lookup. No database migration or
external cache service is required for the example.

## Benchmarks

[Phase 4.5 trials](docs/operational-day/phase4.5.csv) compare three four-start days per build on the same disposable cluster. Use `before` for Phase 4 and `final` for Phase 4.5. The intermediate `after` build exposed a [World buffer lifetime issue](docs/handoff.md#world-buffer-lifetime). See the [handoff](docs/handoff.md#phase-45-implementation) for results.

[Phase 4 trials](docs/operational-day/phase4.csv) compare the Phase 3 writer, the same writer with synchronous commits enabled and the final Phase 4 build. See the [handoff](docs/handoff.md) for methodology and results.

Build Release first. The CPU and allocation benchmarks use `data/samples` or an absolute `Benchmarks__SamplesDir` containing pressure temperature and screen temperature files. Measure peak RSS with the real four-start benchmark below. The simulated memory-profile command has been retired.

```sh
dotnet run --no-build -c Release --project Weather.Benchmarks -- --filter '*'
```

For the full MissionLand fixture use macOS and a **disposable PG17 database** with schema creation privileges. Export `ConnectionStrings__Weather` explicitly. Place the four 2 December 2026 drops in `data/raw/20261202T{00,06,12,18}00Z`. Run `scripts/timed-ingest.sh` from the checkout. It creates a unique schema, applies the application migrations, starts four separate CLI processes and checks two 24-hour series against NetCDF. It drops only its generated schema on normal exit or handled failure. A hard kill can leave that schema behind.

The runner reads the four original directories in place and cross-checks the selected byte totals against the measured fixture totals. Logs, summaries and per-start metrics go under `data/bench-artifacts/weather_bench_*/`. Elapsed time includes CLI startup, metadata validation, SHA-256 and freeze. Peak RSS comes from macOS time. Disk bytes include indexes and TOAST for dynamic leaves and static terrain. Payload bytes and fallback counts are cumulative. The runner issues no server-wide checkpoint.

The [Phase 2 measurements](docs/operational-day/phase2.csv) include separate metadata and digest timings. The [Phase 1 smoke trial](docs/operational-day/phase1.csv) took 10.10 s across four starts and used 433.04 MiB on PG17.12. This single trial has different preparation and instrumentation from the [historical medians](docs/operational-day/README.md).

For reads alone, point the environment variable at a populated schema for the same day and run `dotnet run --no-build -c Release --project Weather.ReadBenchmarks`. It resolves MissionLand and parameter IDs from the database and checks temperature at 850 hPa and cloud amount below 1,000 ft at the crop centre. Each measurement uses one warmup and 100 serial queries, with source reads outside the timer.

## Code rules

Warnings are errors (`AnalysisLevel` latest-recommended, code style enforced in build), with central package
versions in `Directory.Packages.props`. Style lives in `.editorconfig`: file-scoped namespaces,
`_camelCase` private fields, braces always. Tests run on NUnit 5 through Microsoft.Testing.Platform (`global.json`).

## How data is stored

* **Lookup & bookkeeping tables (EF Core):** `dataset`, `grid`, `tile_scheme`, `coverage`, `parameter`, `model_run`,
  `expected_file`, `ingested_file`, `field_availability` and `static_availability`. Missing parameters register from the validated NetCDF headers (batched with
  `ON CONFLICT DO NOTHING`).
* **Geometry** is fixed to the Met Office global 10 km grid and 32 × 32 tiles. Readers and writers reject incompatible stored geometry. Coverage bounds remain configurable.
* **Dynamic values (`tile`, binary COPY, partitioned by `valid_time`):** one row per `(coverage_id, parameter_id, valid_time, tile_y, tile_x)`,
  holding every level of a 32×32-cell tile, with `reference_time` stored as provenance. On overlap, **newer `reference_time` wins**
  (older runs record `superseded` in `ingested_file` and never clobber fresher forecasts). `data` stores 32×32 levels as UInt16 offsets with a float32 minimum and step.
  If any level cannot round-trip exactly after signed-zero normalisation, the entire tile stays float32.
  Both layouts use little-endian `bytea` with LZ4 TOAST compression. One partition per UTC day of `valid_time` (`tile_YYYYMMDD`), created on first use under a namespaced
  advisory lock. Dropping a partition alone leaves stale availability and file outcomes. Coordinated retention is planned for Phase 5.
* **Static terrain (`static_tile`, EF Core table + binary COPY):** `height_of_orography` (emitted only at `T+0`) is carved out from
  `MinLeadHours` and stored once per `(coverage_id, parameter_id, tile_y, tile_x)` with LZ4 compression so it never expires when daily
  partitions drop and is never duplicated across 6-hourly runs.
* **Operational lead window (`T+1..T+6`):** avoids the 6-hourly gap on the 10 Met Office interval/accumulated parameters (`-PT01H`/`-PT03H`,
  which do not exist at `T+0`) and avoids `T+0` model spin-up. See [docs/time-and-lead-window.md](docs/time-and-lead-window.md).
* **Wind** is stored directly as the source `wind_speed_*` and `wind_direction_*` fields (exact float32; u/v conversion is a read-time concern).
* Concurrent ingests for the same `(dataset, coverage)` are serialised via a transaction-scoped PostgreSQL advisory lock on a dedicated connection.
* Large multi-level fields (e.g. `World`, > 64 MiB raw) automatically stream in horizontal bands aligned where possible to 128-row NetCDF chunks in both `FileProcessor` and `Verifier` so client peak RSS stays bounded regardless of core count.

## Known limitations

* Verification selects a random sample by default. For superseded forecasts it checks the winning field’s expected bands, ownership and shape. Verify the winner’s source to compare the actual values. Detecting extra coordinates outside the coverage belongs to the planned Phase 5 audit.

* The pressure-level `flag` variable (point below the model surface) is not stored; values there are the model's extrapolations.

### Moving aircraft benchmark

Run `dotnet run -c Release --no-build --project Weather.ReadBenchmarks -- --flight`
against the populated four-run schema with the original files in `data/raw`. One aircraft
travels east at 450 kt from 30°N, 57°W. The benchmark replays 180 requests at 30-second
simulated intervals from 05:15 UTC. Each request covers a 100 × 100 km box using a
local spherical approximation and grid cell centres. It fetches the two surrounding
hours of temperature, relative humidity, wind speed and wind direction at 250 and
300 hPa. This crosses tile and forecast boundaries.

The two original raw SQL modes issue one query per refresh. The second retains only the last box's
decoded tiles. It rechecks publication ownership and source digests on every query.
A changed source or new tile requires the entire encoded column. The benchmark
counts tile payload bytes only. Latencies include the database, decoding and box
assembly on an open connection. They exclude connection setup, HTTP, interpolation,
one warmup and the independent bitwise comparison of every returned value to NetCDF.

### Single-cell benchmark

With the same four-run fixture and original NetCDF files, run the API read path on
the aircraft route above.

```sh
dotnet run -c Release --no-build --project Weather.ReadBenchmarks -- --cell
```

Each mode issues 180 serial queries. The first disables local caching, the second
starts with an empty HybridCache and the third immediately replays the route. They
share the same EF Core queries. The timer includes locating the cell, acquiring pooled
contexts and connections, checking publication metadata and building the response.
It excludes one initial warmup, HTTP and the bitwise comparison of all 16 values per
request against NetCDF.

| Median of five Release runs | p50 (ms) | p95 (ms) | p99 (ms) | Tile and hour combinations loaded per flight |
|---|---:|---:|---:|---:|
| Local cache disabled | 1.788 | 2.123 | 3.667 | 360 |
| HybridCache | 0.364 | 0.455 | 2.170 | 9 |
| HybridCache replay | 0.365 | 0.421 | 0.466 | 0 |

These runs used warm local PostgreSQL 17.12 on macOS arm64 with no concurrent
writes. Each column reports the median of the five per-run percentiles. Even on
replay the API checks publications once per request.
