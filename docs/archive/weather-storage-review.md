# Weather server review · 21 December 2026

**Keep 32×32 tiles, binary COPY, daily valid-time partitions and float32 as the public value type.** For the current load, storage is the best performance target. The strongest experiment reduced PostgreSQL tile storage by 43.5% and the median load time by 12%. It adds a small, reversible encoding at the storage boundary. If the existing four-byte SQL reads and the simplicity of the on-disk format are firm requirements, keep the current encoding.

**Before adding the API, decide what readers may see during a partial load.** This matters more than another fraction of a second on a six-hour refresh. Today's per-file replacement can make the previous forecast disappear before its replacement run has succeeded.

## What I measured

I built the working tree in a temporary copy and used a private PostgreSQL 16.13 instance on the same Mac, a Unix socket, UTF-8, 512 MiB shared buffers, 4 GiB max WAL and LZ4 WAL compression. The existing migrations applied successfully and all 32 tests passed with PostgreSQL enabled. No product code, migrations or existing database were changed. The [PG17 measurements](../handoff.md) used a different server and transport. Compare variants within a series below.

The main test uses the 2 December 2026 00Z run, MissionLand, T+1 through T+6 plus terrain, 305 files, 53 parameters, 24,400 tiles, 155,729,920 float32 values, 594.06 MiB uncompressed. Each trial ran a new Release process with 10 workers, four writers, registered parameters, an existing partition, empty tile and run tables and a checkpoint before load. Runs were interleaved, without flushing the OS cache. Times use `IngestSummary.WallSeconds`, excluding discovery, initial layout and lock acquisition, freeze and CLI startup. Disk is `pg_total_relation_size` summed over the leaf partitions and static table, including indexes and TOAST. It excludes WAL, source files and metadata.

| MissionLand, same 32×32 tiles | Trials | Median load | Disk | Median peak process RSS |
|---|---:|---:|---:|---:|
| Current float32 + LZ4 | 5 | 1.342 s | 202.09 MiB | 689 MiB |
| Float32, grouped by byte position + LZ4 | 5 | 1.308 s | 137.11 MiB | 878 MiB |
| Exact UInt16, low bytes then high bytes + LZ4 | 5 | **1.180 s** | **114.25 MiB** | 757 MiB |
| Current format, 160 KiB Npgsql write buffer | 5 | 1.345 s | 202.16 MiB | 703 MiB |

The packed variant also cut median whole-process elapsed time from **1.95 to 1.78 s**. Freeze fell from 31 to 24 ms. There is a cost. The prototype allocated new encoded arrays, increased peak memory and spent more CPU time encoding. Summed worker encode time rose from 84 to 1,176 ms while summed database time fell from 3,802 to 2,375 ms. These intervals overlap. The smaller transfer more than paid for encoding on this machine. Five local runs show direction, not a production latency guarantee.

- **Wider check** — For all 1,259 files from the same run (T+0 through T+24), storage fell from **844.92 to 482.16 MiB**. All **647,905,280** decoded values matched their source bits. The 25 valid hours span two UTC partitions. This is one run, not four operational drops. I excluded these timings because the first pass warmed the files for the second and symlinks changed size-based scheduling.
- **World check** — For one entire 37-level T+1 temperature field, three trials each gave **3.989 to 3.203 s** and **234.34 to 144.44 MiB**. All 181,862,400 values matched. This tests band streaming, not a complete World run.
- **Other candidates** — Single exploratory loads gave 155.36 MiB for ordinary interleaved UInt16, 144.41 MiB for differenced UInt16 with separate byte planes, and 118.25 MiB in 1.509 s for ZstdSharp.Port 0.8.1 level 1 on raw floats with PostgreSQL storage set to EXTERNAL. All round-tripped. Plain byte shuffling is the simplest substantial saving if integer packing feels too specialised. It still changes SQL reads.
- **Where space goes** — Seven pressure-level parameters account for 81.1% of the dynamic stored payload by `sum(pg_column_size(data))`. The dynamic primary index was about 1.37 MiB on the first six-hour load. All seven metadata tables together, including indexes, were 768 KiB even on the 1,259-file load. If the application must also retain the global source files, those 7.84 GB per six-hour drop dominate total storage. Define source retention separately.

[Trial data](weather-trials.csv) records each timed comparison. `base` is the current path, `direct` skips the inner Task.Run, `int` stores interleaved codes, `split` separates their bytes, `delta` differences successive codes before separation, `shuffle` separates float bytes and `buf` enlarges the write buffer. `screen` denotes single exploratory trials. Worker times are sums of whole milliseconds. Each shape is width × height.

## How much precision do the files need?

The data is already quantised. The table gives the spacing observed in this crop and window, not forecast accuracy or a supplier guarantee. Float32 around 290 K has a spacing of 1/32,768 K. Screen temperatures in this sample move in increments 512 times larger. Different fields using kelvin have different resolutions.

| Field | Observed range | Exact step used | Bits for observed span¹ |
|---|---:|---:|---:|
| Screen temperature | 269.609375–302.28125 K | 1/64 K | 12 |
| Pressure-level temperature | 192.0625–300.875 K | 1/16 K | 11 |
| Surface temperature | 269.875–303 K | 1/8 K | 9 |
| Pressure-level relative humidity | 0–1.0068359375 | 1/1024 | 11 |
| Pressure-level wind speed | 0–139.875 m/s | 1/16 m/s | 12 |
| Pressure-level wind direction | 0–360° | 1° | 9 |
| Mean sea-level pressure | 99,751–102,331 Pa | 1 Pa | 12 |
| Pressure-level geopotential height | −21–54,725 m | 1 m | 16 |
| Hourly precipitation accumulation | 0–0.0244140625 m | 1/131,072 m | 12 |

¹ Unsigned codes after subtracting a minimum, excluding special values. The [profile of all 53 parameters](met-office-precision.csv) includes minimum positive gap between distinct finite values and the largest power-of-two step dividing every finite value. The two can differ. For all-zero fields the trial used 1 as a placeholder and reported a zero gap. The CSV prints short round-trippable float32 values.

A conversion to binary16 changed **33,920,474** values. Rounding to two decimal places in source units and converting back to float32 changed **72,049,943**. A cast to Int32 still occupies four bytes and loses fractions. Even a straightforward signed Int16 cannot cover the observed geopotential heights or absolute sea-level pressure.

### The tested encoding

For each tile use a float32 minimum and a candidate power-of-two step from the parameter profile. Store both as an eight-byte little-endian header. Keep the existing logical level, row and column order. For N values write N low bytes followed by N high bytes. Nearby codes tend to have repeated high bytes, which gives LZ4 longer matches. Keep each tile independent so any forecast hour remains readable on its own.

```text
if any value is non-finite, use the entire original float32 tile
for each v
    if its bits are negative zero, emit 65535 and continue
    q = truncate((v - minimum) / step)
    if q is outside 0..65534, use the entire original tile
    if float32_bits(minimum + q * step) != float32_bits(v), use the entire original tile
    emit q
```

Treat the step as a hint. The prototype checked the reconstruction and then verified every decoded value independently after a database round trip. The six-hour sample contained **1,373,810 negative zeros and 96 NaNs**. Only 12 tiles fell back to raw. On the wider test **2,078 of 100,720** did, including 1,913 shortwave and UV tiles. All three radiation fields had been zero in the six-hour sample. This is a concrete reason to keep the fallback. Unknown parameters should start raw.

**Cost of adoption** — A new layout breaks `TileData.Values`, `tile_value`, `tile_values` and direct SQL byte slicing unless they understand it. The prototype used known lengths to distinguish formats. For a release, give the format an explicit version, keep one reader/writer in Weather.Core, use checked lengths and pooled scratch space, and test invalid headers. Keep float32 at the reader and API boundaries. Update `TileBatch.TotalDataBytes`, which multiplies the first tile's length by the count and misreports mixed sizes. Use actual lengths for capacity and copy metrics. The disk numbers above come directly from PostgreSQL.

**Decision rule** — Compare the present format and packed format on PG17 for uncached points, profiles, single-level areas, concurrent reads during ingest and cache hits. For 37 levels a full float tile is 148 KiB. Fetching a whole packed tile for one cell can cost far more network traffic than a four-byte SQL slice. Measure p95, bytes transferred and allocations. Keep the existing format if the read cost or maintaining two SQL decoders outweighs storage savings. No read-speed improvement is assumed here.

## Can configuration alone help?

| Shape | MissionLand load | MissionLand disk | World, one pressure field | World disk |
|---|---:|---:|---:|---:|
| 32×32 | 1.319 s | 202.05 MiB | 4.183 s | 234.34 MiB |
| 32×16 | 1.244 s | 193.09 MiB | 3.984 s | 245.60 MiB |
| 32×20 | 1.216 s | 180.75 MiB | 5.348 s | 241.13 MiB |

Three trials per cell, original float32 path. MissionLand contains 278×227 centres. Tile alignment expands that to 320×256 at 32×32, and 280×256 at 32×20. Less padding explains most of the saving. On World the crop saving disappears. For 20-row tiles, `SplitBands` rounds a band to 120 rows, crossing 128-row HDF5 chunks. Median read time rose from 1,696 to 2,998 ms. A one-off 16×16 MissionLand load grew to 280.53 MiB. Its 1 KiB single-level tiles generally fall below the usual [PostgreSQL TOAST threshold](https://www.postgresql.org/docs/17/storage-toast.html).

Keep 32×32 as the shared default. For a permanently regional installation, 32×20 offers a measurable saving with the existing code. A scheme change requires a reload or a new immutable layout. Editing the scheme in place would reinterpret stored coordinates and offsets. The current lookup permits only one scheme per grid.

Removing the inner `Task.Run` in Ingester produced 1.335 s versus 1.320 s over five warmed runs. Simplify it only for readability. On out-of-order backfills, prefetch already superseded slots once under the existing coverage lock to avoid unnecessary single-band decoding. Keep the transactional ownership check. This adds little for the disjoint normal T+1 through T+6 schedule. Retain the current COPY path, bounded writers and deferred freeze.

## Multiple datasets and time

The existing design already separates identically named parameters and coverages through globally unique IDs and dataset-scoped names. Two providers can both have a temperature for 06:00Z. The current key retains one winning forecast per coverage, parameter, valid time and tile. It cannot answer “what did the 00Z run predict?” after a newer run replaces that slot. Keeping model_run records alone cannot recover values.

1. **Make the dataset selectable.** Pass a dataset code from ingest options and the API to CoverageLayout.LoadAsync. It currently fixes the Met Office dataset. Keep a stable, provider-qualified dataset code for each product/grid revision. A change in grid, level ordering, units, or static terrain needs validation and, where incompatible, a new revision. Share a grid where appropriate. Enforce a unique tile_scheme.grid_id if keeping the current SingleAsync lookup.
2. **Keep provider-specific rules outside storage.** Let a source reader supply dataset, parameter, grid, ordered vertical coordinates with units, time bounds, reference time, static status and slabs. The filename parser, T+0 terrain exception and lead window belong to the Met Office reader. The current NetCDF path assumes regular coordinates and float32. Check actual axes, dimension order, fill values, scaling and file time metadata before accepting another source. A grid whose edges are not multiples of tile size currently gets clipped by AlignToTiles and rejected by TileBuilder. Define edge padding or reject it explicitly.
3. **Validate the metadata on every file.** The existing registration reads one file per unknown code and reuses only ID and level count thereafter. A reversed pressure axis with the same count could silently change every profile. Persist vertical units. On this source 850 hPa is 85,000 Pa. Retain interval start/end and statistic so a three-hour maximum and an instantaneous value never merge. Preserve the below-surface flag if consumers need it. It is currently discarded. Source bit checks cover the main field only.
4. **Represent the product people need.** For a freshest-available timeline, retain the current key and apply newer-reference-wins only within a dataset. If consumers need run comparison, add reference time to the dynamic identity or use an immutable field version per run and a current-version pointer. Preserve valid time for partitioning. Add an ensemble/member dimension only when required. For mixed products, specify source priority, time and spatial alignment, units, and missing-value policy explicitly. Return provenance for each field. Never compare unrelated providers solely on run recency.

### What can a reader trust?

TileStore.WriteFileCoreAsync replaces and commits one file at a time. If a replacement succeeds for temperature but fails for wind, the old temperature is already gone. Filtering on complete runs can hide the new temperature without restoring the old one. Incremental top-ups deliberately keep an existing run marked complete. A missing file that was never discovered also need not cause a failure. Consequently `complete` is not an availability catalogue.

**Smallest useful model** — Publish per field when that freshness policy is acceptable. Maintain one small availability row per (coverage, parameter, valid time), with winning reference, interval bounds, source revision, publication revision and expected tile count. Update it in the same transaction as COPY and file bookkeeping. A static field has no valid time. Resolve coverage and parameter under the same dataset and enforce their agreement at this boundary, for example with composite foreign keys to dataset-scoped unique pairs. Likewise tie model_run to the matching dataset and coverage. Avoid repeating dataset IDs and extra indexes across every tile unless required. Readers can then distinguish mixed runs, missing fields and actual availability cheaply.

If a whole forecast must switch together, write immutable versions first, check the expected file manifest, then switch the publication pointer in one transaction. Retain the previous versions until readers finish. A status flag on overwritten rows cannot provide this guarantee.

Two fixes are independent of that choice.

- Verifier uses `stored.Equals(expected)`. To promise bit fidelity compare `BitConverter.SingleToInt32Bits` for both values, including NaN payloads and signed zero. Check uniform ownership across all tiles of a field. Currently one newer tile lets the verifier skip the whole band.
- The skip list uses run and filename. A corrected file with the same name is skipped even if the contents changed. Use a provider revision, digest supplied by the source, or an explicit replace operation. Coordinate retention with the availability rows and skip records so dropping a day does not prevent reloading it. Global daily partitions also imply shared retention across datasets if deletion uses partition drops alone.

## A small ASP.NET Core read API

Use a separate Weather.Api host referencing Weather.Data and Weather.Core. Reuse AddWeatherData, the shared NpgsqlDataSource, pooled context factory and grid maths. Add a read-only query service and wrap its tile fetches in a cache. Keep HTTP request parsing and response formatting out of the ingester. EF projections suit the catalogue. Batch the hot tile queries by coverage, parameter and bounded valid time, including tile coordinates and the resolved version. Avoid a database call per cell. These proposed routes borrow from [OGC Environmental Data Retrieval](https://docs.ogc.org/is/19-086r9/19-086r9.html) without claiming compliance.

| Route under /v1 | Consumer and behaviour |
|---|---|
| GET /datasets and /datasets/{dataset} | Discover providers, attribution, coverages, extent, axes, parameters, units, levels, static fields and interval definitions. |
| GET /datasets/{dataset}/{coverage}/availability | Filter by parameters and UTC window. List actual valid times, gaps, reference times and publication revisions. |
| GET …/position | One lat/lon, one or more parameters, one time or a time range, optional vertical coordinate. Supports point time series. |
| GET …/profile | One position and time, all or selected levels in physical units. |
| GET …/area | Bounding box, time, parameters and level selection. Stream a raster or bounded cube with explicit axes and order. |
| POST …/samples | Ordered positions with individual times and optional heights or pressures. Group repeated tile reads for routes and aircraft. |

Return JSON for small requests, CSV for series and a documented binary representation for large arrays. Include units, coordinates, valid and reference times, sampling method, interval and missing-value semantics. Default to nearest cell and exact time. Make interpolation explicit, use vector components for wind, and avoid linear interpolation of categories or accumulations. Treat terrain as static. Use the requested extent rather than the tile padding, impose a cell × level × time × parameter budget, propagate cancellation and support ETags tied to resolved revisions. A run-history endpoint is useful only if history is retained.

### Does .NET have LRU?

ASP.NET Core provides [IMemoryCache and MemoryCache](https://learn.microsoft.com/en-us/aspnet/core/performance/caching/memory?view=aspnetcore-10.0). Compaction considers expiry, priority and recency. It does not guarantee strict least-recently-used eviction on each insertion. The size limit is optional, and the application supplies both units and entry sizes. Give weather tiles a dedicated cache with a byte budget, charge the owned decoded array length, and allow headroom for object overhead. Never retain a view into a disposed pooled TileBatch.

[HybridCache](https://learn.microsoft.com/en-us/aspnet/core/performance/caching/hybrid?view=aspnetcore-10.0) is an optional Microsoft package. Concurrent misses on one key share one load per cache instance. Use this if repeated profiles create a burst of identical work. Its optional distributed tier can wait. A per-item payload cap alone does not bound total resident memory.

Key entries by dataset/layout revision, coverage, parameter, static marker or valid time, publication revision and tile coordinates. Resolve the revision before looking up a cached value. On a miss read that version or retry if publication changed. This prevents a commit between version lookup and tile read from populating the wrong key. Refresh availability across processes and use expiry to clear old entries. A reference timestamp alone misses same-run corrections.

The [previous read harness](../handoff.md) saw roughly 2,583 to 70,951 requests/s for cached profiles at 32 clients, versus 1,071 to 2,160 for areas. These are historical results on the existing layout. [Random positions](research-rethink.md) could exhaust the cache. Start with whole tiles for repeated profiles and local trajectories, bypass cache admission on large scans and retain a direct point path where supported.

## EF Core and configuration

**Use two product migrations before release** if development databases can be recreated. The current four include two with custom SQL. One generated baseline plus one PostgreSQL migration gives each a clear owner. The two benchmark migrations use a different context and history. Squash those separately if desired.

1. Scaffold `Initial` from the current EF model, including static_tile, seeds and ordinary indexes. Keep dynamic tile excluded from generated DDL via TileConfiguration.
2. Scaffold an empty `PostgresTiles` migration. Use the final valid-time table, compression and partition helper from RepartitionTileByValidTime. Preserve **both** SQL readers from AddTilePartitioning if keeping the original format. Drop the historical deletes, table replacement and obsolete run-keyed DDL. Reverse owned objects in Down. Test from empty, rollback and reapply, check generated SQL, compression, concurrent creation, helper results and a real ingest.
3. [Microsoft's migration guidance](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/managing) explicitly supports generating an empty migration and filling it with raw SQL for objects outside the model. Keep it in source control with the other migrations, designer and snapshot. Inline C# raw strings in `migrationBuilder.Sql` are fine. For longer functions I would embed immutable migration-specific .sql resources in Weather.Data and load them from that assembly. This is an organisation preference. Avoid a mutable shared SQL file or a runtime working-directory dependency.
4. Preserve custom SQL before resetting anything. For a database whose contents must survive, back up and compare its actual schema with the new baseline, reconcile migration history only for equivalent changes and test the upgrade on a copy. Do not apply a fresh initial migration over an existing database. The current repartition migration deletes bookkeeping and drops the table. Squashing simplifies setup and has no steady-state ingest benefit.

**Provider checks** — I generated migrations in a disposable project copy with the pinned Npgsql EF provider 10.0.4. [UseCompressionMethod](https://www.npgsql.org/efcore/api/Microsoft.EntityFrameworkCore.NpgsqlPropertyBuilderExtensions.html) works for the EF-managed static table. Adding `builder.Property(x => x.Data).UseCompressionMethod("lz4")` produced `data bytea COMPRESSION lz4 NOT NULL` in a fresh baseline, verified in PostgreSQL. Dynamic partitioning still needs custom SQL. In a separate incremental test, the generated ALTER script omitted the terminator before the history INSERT and psql rejected it. This applies to that generated script, not the existing migration chain. Test the actual deployment script and use an explicitly terminated migration SQL statement if needed.

**Keep Unicode.** The test with `IsUnicode(false)` on Dataset.Code still produced `text` with no relevant ALTER. [EF Core](https://learn.microsoft.com/en-us/ef/core/modeling/entity-properties#unicode) explains the provider distinction. [Npgsql](https://www.npgsql.org/efcore/mapping/general.html) maps strings to text and [PostgreSQL](https://www.postgresql.org/docs/17/datatype-character.html) gives no speed advantage to a varchar limit. Use lengths for real business constraints, keep international names and unit symbols, and add checks for positive tile dimensions, valid bounds, level counts and allowed statuses. Keep the composite key beginning with coverage, parameter and valid time. Include valid-time bounds for partition pruning. Add an index only when measured query plans justify it. Keep API timeouts and response budgets independent of the 300-second ingest command timeout.
