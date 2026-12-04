# Code review, round 2: findings waiting for a decision

**Date:** 2 December 2026. **Status:** P2, P9, P10, P15, B1, B2, B5, B6, B8 and C5 are done (3 December). Nothing else has been applied yet.

**Update, 3 December 2026 (P15):** measured. `wal_compression` has no effect on the load. For a freeze after a checkpoint it cuts WAL by 8% (lz4) or 25% (zstd). Freezing before a checkpoint cuts it by 97–98%, so D7 should run straight after the load. Details: [spike-report.md](spike-report.md#wal-compression-p15).

**Update, 3 December 2026:** tiles now store float32 values exactly, with no 16-bit encoding (see [tile-storage-explained.md](tile-storage-explained.md)). That makes B3 and B4 obsolete, and the codec items under performance no longer apply. The other findings still stand.

Five reviewers read the code after the round-1 fixes: performance, simplification, correctness, Postgres/data, and a NuGet package scout. They only read code; nothing was built, run or edited.

★ = recommended to apply. Effort is S, M or L.

**Next step:** get the answers to [junior-code-questions.md](junior-code-questions.md), then decide which items to apply. Some decisions depend on those answers (see *Depends on the first import's answers* at the end).

State of the code when reviewed:
* The full MissionLand day (1,259 files, 32.6 GB, 53 parameters) loads in a median of about 14 s.
* Peak memory is about 1.5 GB, and 626 MB is stored (1,008 MB for the partition with float32 tiles since 3 December).
* `verify` passes on 60 random files, and all 22 tests pass (19 since 3 December: the codec tests went with the codec; 24 after B1 and B2).
* Local PostgreSQL is the bottleneck.

## Bugs (correctness)

| ID | Finding | Failure scenario | Fix | Effort |
|---|---|---|---|---|
| ~~★B1~~ | **Done, 3 Dec.** Before changing anything, the ingester now checks every block it would rebuild. If the block has loaded files that aren't in the input, it stops with a message naming the blocks and an example file, and nothing is changed. Reading the missing files from their original location isn't possible, because only file names are stored. `Ingester.PartlyLoadedBlocks`, 4 unit tests. On the real run, a folder with only T+5 of `temperature_at_screen_level` is refused with 70,470 tiles and the run unchanged (`data/b1-topup-refused.log`). *Was:* **Topping up a run deletes tiles that were already loaded.** A block is skipped only if *all of its input files* are already loaded. A partly loaded block is rebuilt from whatever files are in the current input. (`Ingester.cs:103`, the DELETE in `ProcessBlockAsync`) | Ingesting a folder with only `PT0005H` of a parameter rebuilds block 0 from T+5 alone and deletes T+0 to T+4. Their files stay `ok`, the run is marked `complete`, and `verify` on that folder passes. | Group the loaded file names by (parameter, block). If a partly loaded block has loaded files that are missing from the input, fail it with a clear message, or read those files from the original location. | S |
| ~~★B2~~ | **Done, 3 Dec.** Migration `TilePartitionLock`: `ensure_tile_partition` takes `pg_advisory_xact_lock(hashtext('tile_partition'))` and checks again before `CREATE TABLE IF NOT EXISTS`. The second check reads `pg_class` with a query: `to_regclass` uses the session's catalog cache, which an advisory lock doesn't refresh, so the first version of the fix still failed with 42P07. Parameters go in with `INSERT … ON CONFLICT DO NOTHING` and their ids are read back. `PartitionTests` (needs the database; skipped without a connection string) failed before the migration and passes after it. A MissionLand ingest and a World ingest started together on a dropped partition both registered their runs and loaded without a clash. Not covered: two ingests of the *same* run and coverage still race on `model_run` (C7). *Was:* **Regression from round 1:** two ingests on the same UTC day can collide when creating the day's partition. `ensure_tile_partition` checks `to_regclass` and then runs a plain `CREATE TABLE`; the Initial version used `IF NOT EXISTS`. Parameter registration has the same check-then-insert race on its unique index. (`TileFormatV2.cs:44-54`, `Ingester.RegisterParametersAsync`) | MissionLand and World for the same run, or the 00Z and 06Z runs, started together: the second fails with 42P07 "already exists". The ingest aborts and the run stays `loading`. | Start the function with `pg_advisory_xact_lock(hashtext('tile_partition'))` and use `CREATE TABLE IF NOT EXISTS`. Register parameters with `INSERT … ON CONFLICT DO NOTHING`, then select again. | S |
| ~~B3~~ | **Obsolete (float32 tiles, 3 Dec): no scale any more.** *Was:* the scale used to encode isn't the scale stored. Codes are computed with the double scale, but `(float)scale` is stored and used to decode. That adds up to about 0.8% of a half-step. (`TileCodec.cs:44-56`) | The Met Office values are pre-rounded, so they pass (worst ratio 1.00007). On random full-precision data, 160 of 2,000 tiles fail `verify` (worst 1.004). | Round the scale to float first, nudged up if needed, and compute the codes with that same value. | S |
| ~~B4~~ | **Obsolete (float32 tiles, 3 Dec): `verify` now requires every value to be identical.** *Was:* `verify` can't see errors in constant tiles. A constant tile gets scale 1.0, so the allowed error is ±0.5 units. (`TileCodec.cs:44`, `Verifier.cs:81`) | An all-zero precipitation tile (in metres, max about 0.05) or cloud fraction tile in the wrong place or lead still passes. | When every code in a tile is −32767, use a tolerance of about 1e-6 × \|expected\|. | S |
| ~~★B5~~ | **Done, 3 Dec.** `Ingester.FindDuplicates` groups filtered files by `(ReferenceTime, ParameterCode, LeadMinutes)` and refuses the run before touching the database with a message listing the conflicting paths; `Verifier` checks the same and fails cleanly. Covered by unit tests. *Was:* **Duplicate files break the run.** The input folder is searched recursively. (`Ingester.cs:42`, the dictionaries in `BuildWorkItems`) | A second copy in a subfolder (for example `retry/`): `ToDictionary` throws for wind and the whole run aborts. Other parameters get a repeated lead, which doubles the tile size. | Skip duplicates by file name with a warning, or fail early with a clear message. | S |
| ~~★B6~~ | **Done, 3 Dec.** `Ingester.FilterFiles` (using exact `LeadMinutes <= MaxLeadHours * 60` and `Parameters`) and `Ingester.WindSourceCodes` are now shared by `Ingester` and `Verifier`, and `verify` also accepts `--max-lead` and `--params` on the CLI. Covered by unit tests. *Was:* **`verify` ignores configured `Ingest:MaxLeadHours` and `Ingest:Parameters`.** (`Verifier.cs:31-36`) | Those settings make ingest skip files, but verify still samples them and reports false MISSING TILES or UNKNOWN. | Apply the same filters in verify. | S |
| ★B7 | **The junior replica isn't the exact MissionLand box.** It uses the area rounded out to whole tiles: 288×240 cells, 1,728,000 rows. The box itself is 278×227, 1,577,650 rows, so the replica loads 9.5% more. (`JuniorReplica.cs:25`) | The per-row scaling in the spike report and the questions document is off by about 10%. It doesn't change any conclusion. | Use `grid.RangeFor(BoundingBox.MissionLand)` without alignment, re-run, and update both documents. | S |
| ~~★B8~~ | **Done, 3 Dec.** `WeatherConfiguration.WithDefaultCommandTimeout` sets `CommandTimeout = 300` on the shared `NpgsqlDataSource` unless the connection string already specifies `Command Timeout` / `CommandTimeout`, covering SQL commands, binary `COPY` and commit. `Ingester` also logs each failed block's database time. Covered by unit tests. *Was:* *Found while testing B2, 3 Dec.* **A slow database fails blocks.** Writer connections use Npgsql's default 30 s command timeout. With the machine short of memory (7 GB of swap in use, other programs running), the pressure-level wind blocks took 33–35 s in the database, and two of them timed out. The run was marked `failed`. A re-run would have loaded only the two missing blocks. | The full-day load in `data/b2-concurrent-missionland.log` (46 s, 2 failed blocks) | Give the writer's COPY and commit a longer timeout (for example `Command Timeout=300` on the writer's connection, or set it per command). Log the block's database time when it fails. | S |
| ~~★C5~~ | **Done, 3 Dec.** `BuildWorkItems` now reports every individual unpaired wind file (whether the partner parameter is missing or a single lead is missing), `IngestRunAsync` logs and upserts each unpaired file in `ingested_file` as `failed`, tracks `UnpairedWindFiles` in `IngestSummary`, and checks that zero blocks failed, zero wind files were unpaired, and zero `ingested_file` rows remain non-`ok` before marking the run `complete`. Also fixed no-op re-runs so an already-complete run is not transiently flipped back to `loading`. Covered by unit tests. *Was:* *Round 1, now raised.* **Runs are marked complete when data is missing.** Wind lead times that have only a speed file or only a direction file are dropped without a log line or an `ingested_file` row, and the run is still `complete`. B1 is the destructive form of the same gap. | Half-downloaded wind leads go missing without any warning. | Log unpaired leads, record what each parameter was expected to load against what it did load, and don't mark the run complete when the lead sets differ. | S–M |

## Performance

Measured evidence from `data/ingest-full-v2*.log`:
* The 30 pressure-level blocks take 55–57 s of the summed database time (out of about 77 s).
* With 10 writers at once, total COPY throughput is about 90 MB/s. A single stream did about 230 MB/s in the insert benchmark.

| ID | Finding | Change | Expected effect | Effort |
|---|---|---|---|---|
| ★P8 | **Too many writers at once.** All 10 blocks read together and then COPY together, and ordering by size puts the heaviest COPYs in flight at the same time. | Readers and encoders feed a bounded queue (`Channel<EncodedBlock>`, capacity about 2× writers) that 2–4 writers drain, still one transaction per block. A separate `Writers` option. Reads run on dedicated threads instead of the thread pool. | 14 s → plausibly 8–10 s, floor about 5–6 s. Peak memory is capped by the queue size. **Try 1, 2, 3 and 4 writers.** | M |
| ~~★P9~~ | **Done, 3 Dec.** `Ingester.ReadAndEncodeBlockAsync` isolates reading and encoding from `ProcessBlockAsync` and disposes all pooled `FieldSlab`s in `finally` before opening the database connection; `Wind.ToComponentsInPlace` converts speed/direction in place without allocating u/v arrays (with aliasing-safe partial-overlap handling and `u.Overlaps(v)` rejection in `Wind.ToComponents`). `WindEncodeBenchmarks` (real `[0, 360°]` inputs reset before each invocation): median 46.3 ms → **40.6 ms** (−12%, mean 53.4 → 46.7 ms), 117.1 MB → **0 B** allocated. `memory-profile` (8 pressure-wind blocks, concurrency 4, 200 ms simulated DB write): peak RSS 1,325 MB → **1,040 MB** (−21.5%), allocated 6.35 GB → **4.55 GB** (−28.3%), Gen2 69 → **4** (−94.2%). Full-day MissionLand ingest (still at concurrency 10 before P8): wall 13.7–16.3 s → **12.4–12.8 s**, peak RSS 1.24–1.66 GB. Covered by unit tests. *Was:* **Floats stay alive during the COPY.** `slabs`, the u/v arrays and `rows` are used on both sides of an `await`, so they're held until the method returns. For a pressure-level wind block that is about 300 MB. | Read and encode in their own method that returns only the tiles; write u and v back into the speed and direction arrays. | Peak memory about 1.5 GB → about 0.8 GB | S |
| ~~★P10~~ | **Done, 3 Dec.** `NetCdfFieldReader.ReadSlab` now uses a per-level 4 MB `SimpleReadingChunkCache` (251 slots; keeps a 64 MB / 4,099-slot shared cache if chunks span levels) and reads levels into a single pooled `ArrayPool<float>.Shared` buffer (`FieldSlab : IDisposable`). `DecodeBenchmarks` (`PureHdf_ReadMissionLand_37LevelFile`): 76.8 ms → **75.5 ms**, 43.5 MB → **33.7 MB**, Gen2/1k **857 → 429** (chunk cache alone) → **0** (with pooled `FieldSlab`). `PureHdf_ReadWholeWorld_SingleLevelFile`: 49.8 ms → **49.0 ms**, 43.5 MB → **24.7 MB**, Gen2/1k 727 → **455**. | One cache per level, or about 4 MB. Re-run the decode benchmark. | Fewer Gen2 collections and less client CPU competing with PostgreSQL (about 0.5–1.5 s) | S |
| ★P11 | **Server settings for bulk loads; noisy timings.** | `wal_buffers=128MB`, `max_wal_size=32–64GB`, `maintenance_work_mem=1GB`. Run `CHECKPOINT` before every timed run. While a partition loads, turn off autovacuum on it and its TOAST table, and turn it back on after D7. | Stable A/B comparisons; plausibly 5–10%. The 11.6–15.2 s spread is checkpoint noise. | S |
| ~~★P15~~ | **Done, 3 Dec:** load unaffected (1,068 MB WAL and about 15–16 s for all four; under 200 FPIs). Freeze after a checkpoint: off 1,033 MB, pglz 987 MB (6× the CPU), lz4 953 MB, zstd 775 MB (3× the CPU). Freeze straight after load: 18–20 MB. Recommend lz4, or zstd where WAL bytes are costly; never pglz. The local server was restarted so `docker-compose.yml` applies. `WalCompressionBenchmarks`, `data/bench-walcompression.log`. *Was:* **Compare WAL compression settings.** `docker-compose.yml` sets `wal_compression=lz4`, but the running server reports `off`. The container was started at 17:50 on 2 December and the file was changed at 18:57, so every load and benchmark so far ran without WAL compression (`checkpoint_timeout=15min` didn't take effect either). | Measure `wal_compression` = `off`, `pglz`, `lz4` and `zstd` on the full-day load. Record load time, WAL bytes and full-page images from `pg_stat_wal` (reset before each run), and server CPU. It can be set per session (`SET wal_compression = ...`, superuser), so a BenchmarkDotNet `[Params]` can cover all four without restarting the server. Restart the local server so `docker-compose.yml` actually applies, or remove the setting from it. | Unknown; measure. Mostly affects WAL volume (the full-page images written after each checkpoint), which matters more at world scale (about 45 GB per day). | S |
| P12 | Too many round trips per block | Set `synchronous_commit=off` in a writer data source's connection options. Send the DELETE plus a single `unnest` upsert of `ingested_file` as one `NpgsqlBatch`. | About 1,760 round trips → about 251; ≤0.5 s | S |
| P13 | A 540-tile wind block is the longest single unit of work | Write u and v as two transactions; mark files ok in the second. | Only helps after P8 | S |
| P14 | Thread-pool starvation could inflate the database timings | A/B with `System.Threading.ThreadPool.MinThreads=32`. P8's dedicated reader threads would also fix it. | Unknown; measure | S |

Round-1 performance items, re-ranked:
* ~~**P2 (pooled buffers):**~~ **Done, 3 Dec.** `TileBuilder.Build` rents pooled 64 MiB-capped slabs from `ArrayPool<byte>.Shared` (`TileBatch : IDisposable`, fitting MissionLand in 1 slab while keeping World pressure blocks up to 4.1 GiB safe from `int`/`Array.MaxLength` overflow) with `BuiltTile` as a `readonly record struct` slicing `ReadOnlyMemory<byte>`, and `TileCopyWriter.CopyAsync` streams `TileBatch` directly without allocating `Tile` row wrappers (also covering S4). `DecodeBenchmarks` (`TileBuilder_PressureBlock_270Tiles`): 58.6 MB → **10.6 KB** (−99.98%), Gen2/1k **797 → 0**; 6.37 ms → **2.65 ms** (2.41× faster) on the same repeated-slab setup, or **6.69 ms** (6.58 ms median) after updating the benchmark to 6 distinct lead slabs (61.4 MB DRAM input). Covered by unit and PostgreSQL round-trip tests. Server GC remains deferred until after P8/full-day re-timing.
* **P6 (SIMD codec):** obsolete; there is no codec any more.
* **P3 (one read per file):** low.
* **P4 (faster deflate):** low for MissionLand. Its package (ISA-L) has no Apple Silicon build anyway.
* **P7 (128-row banding):** still the first thing to do before the whole world.

## Postgres / data

| ID | Finding | Change | Effort |
|---|---|---|---|
| ★D7 | *Round 1, now raised.* **Freeze and analyse after load.** Without it, a later anti-wraparound vacuum rewrites every partition and writes WAL for it (about 70 GB per day at world scale with float32). | `VACUUM (FREEZE, ANALYZE) tile_YYYYMMDD` once a day's runs are loaded. Report its time separately from the load. **P15 measured it:** straight after the load it writes 18–20 MB of WAL in 0.6–1.6 s. After a checkpoint it writes 1,033 MB (every page becomes a page image). So run it immediately after the load, before a checkpoint. | S |
| ★D10 | **Primary-key order.** Inside a daily partition, `run_id` already determines `reference_time`. | `PRIMARY KEY (run_id, parameter_id, block, tile_y, tile_x, reference_time)`. The DELETE keeps its prefix, and lookups by run can use the index in every partition. Readers still pass `reference_time` so partitions are pruned. Keep auto-prepare off, or set `plan_cache_mode=force_custom_plan`: in PostgreSQL 17 a generic plan locks every partition. Cheap now (fold into S11), costly later. | S |
| D11 | **Creating a partition during a load locks the whole table** (ACCESS EXCLUSIVE on `tile`). It queues behind every reader. | A maintenance step creates partitions N days ahead: `CREATE TABLE … (LIKE tile INCLUDING ALL)`, a CHECK constraint for the day's bounds, then `ATTACH PARTITION` (SHARE UPDATE EXCLUSIVE), under an advisory lock with `lock_timeout`. B2 is enough for the spike; this is for production. | M |
| D12 | **Retention leaves orphans.** Dropping a partition leaves its runs `complete` and its files `ok`, so re-ingesting that day loads nothing and reports success. Deleting tiles by `run_id` without `reference_time` can't skip partitions. | A `retire <day>` command: mark the runs retired, `DETACH PARTITION … CONCURRENTLY`, drop it, delete the run and file rows. Add a check for complete runs whose partition is gone. | S–M |
| D13 | **Several datasets share the daily partitions.** `tile` has no `dataset_id`, so retention is shared across datasets. `CoverageLayout` fails if a grid gets a second tile scheme. | Add `dataset_id`; partition by LIST(dataset_id), then by day (`tile_<ds>_YYYYMMDD`). Goes with D3. | M |
| D14 | **Possible TOAST-index contention.** Each 37-level pressure tile becomes about 55 TOAST chunks (about 110 KB after lz4 with float32), and all writers append to the same end of the TOAST index. | Sample `pg_stat_activity` wait events during a load. If extension locks (`Lock:extend`) or index-page locks (`LWLock:BufferContent`) dominate, that supports P8's writer cap. | S |

Round-1 data items, re-ranked:
* **D4** (`block = ANY` in readers, SQL decode function): raised. Without it, a point series over 28 blocks reads about 537k index entries per run instead of 28 lookups.
* **D3** (key runs by dataset and reference time): needed before D13.
* **C7** (lock against concurrent ingests): B2 is fixed on its own (different runs or coverages on the same day). C7 is still needed for two ingests of the *same* run and coverage, which race on the `model_run` row.
* **D9** (COPY straight into the partition): low.

## Simplification

| ID | Finding | Effect | Effort |
|---|---|---|---|
| ★S11 | **Squash the migrations into one Initial** (four at review time; six now, with TileFloat32 and TilePartitionLock). The `tile` DDL is written several times (Initial with foreign keys, TileFormatV2 Up and Down, TileFloat32), `ensure_tile_partition` several times, and a seed column is added and later dropped. Fold in D10, and S8 if wanted. Development databases must be recreated, which costs nothing now because TileFormatV2 already deleted every run. | About 2,200 fewer lines, one schema history | S |
| ★S12 | **Drop the per-file `read_ms`:** the `ConcurrentDictionary`, the inner stopwatch, the column, the entity property and the upsert parameter. Block read time is still logged and summed. | About 12 lines, one column | S |
| ★S13 | **Delete `FieldSlab`.** `Info` and `Range` are never read, so `ReadSlab` can return `float[][]`. Keep `FieldInfo.Nx`/`Ny` for C6. | One type fewer | S |
| ★S14 | **Register the ingest services in one place** with `AddWeatherIngest(IConfiguration)` (options, validation, `Ingester`, `Verifier`). Program and benchmarks stop duplicating it, and the benchmarks gain option validation. Also build the benchmarks' shared connection with `Command Timeout=0`, removing `CreateLongRunningDataSource`, and remove `ForTools`' unused `appSettingsAssembly` parameter. | Less duplication | S |
| ★S15 | **One whole-world point reader** in the benchmarks (`JuniorReplica` and `PointData` are the same loop; one hardcodes the grid size). **One wind table** (`Verifier` copies `Ingester.WindPairs`) and one file finder `MetOfficeFileName.FindAll(dir)` instead of three `EnumerateFiles`/`TryParse` chains. | About 40 lines | S |
| ★S16 | **Clean up the test project.** Remove `Microsoft.NET.Test.Sdk`, `xunit.runner.visualstudio` and `coverlet.collector`: `global.json` already selects Microsoft.Testing.Platform, so these only add the unused VSTest path. Drop the Core/Data references that come in through Weather.Ingest, and merge the two small test classes into their neighbours. Confirm with one `dotnet test`. | 3 packages fewer | S |
| S17 | **Stop cloning `BenchTile` and `BenchPoint` rows** in the EF Core benchmarks; they have no generated values. Keep the clone for `BenchValue`. | About 22 lines. The EF Core numbers improve slightly, so the long benchmarks need re-running. | S |

Round-1 simplification items, re-ranked:
* **S6 (`PostConfigure`):** drop. Same size as today and loses nothing.
* **S2 (complex types):** drop, unless done inside S11.
* **S8 (`LevelType` as an enum):** only inside S11.
* **S4 (COPY the built tiles directly, now `BuiltTile`):** low.

## NuGet packages

**No new package for production code.** The hand-written code is about 410 lines and domain-specific. Each candidate removes less than it adds:

| Package | Why not |
|---|---|
| EFCore.BulkExtensions.PostgreSql | Not open source for commercial use (free only under USD 1M revenue). Would replace only the 20-line COPY writer and hide the column-type control we rely on. |
| linq2db.EntityFrameworkCore | Adds a second ORM to save about 15 lines |
| PureHDF.Filters.Deflate.ISA-L | Native code with no Apple Silicon build. .NET 9+ already uses zlib-ng for deflate. |
| PureHDF 3.0.0-beta | A pre-release, with no feature we need |
| HDF.PInvoke, netCDF native wrappers, Microsoft SDS | Native code or abandoned (SDS isn't on nuget.org) |
| NetTopologySuite, ProjNET | `GlobalGrid` is 45 lines of affine maths; no geometry or projection needed. ProjNET is LGPL. |
| K4os LZ4, ZstdSharp | Compressing in C# conflicts with keeping tiles decodable in SQL |
| FsCheck, Verify.XunitV3, CLI/config helpers, BenchmarkDotNet add-ons | Duplicate what we have, or don't fit |

**Optional, test-only:** CsCheck 5.0.2 (Apache-2.0, no native dependencies, works with any test framework). It was suggested for generated-input round-trip tests of `TileCodec`. With float32 tiles there is no codec, so the value is now small: `TileBuilder` copies values and one test already covers NaN and ±Infinity.

## Depends on the first import's answers

* **What consumers query** (point series, areas, time windows): decides the priority of D4, D10 and a reader SQL function.
* **Whether the lat/lon lookup tables are needed by a consumer:** any redesign must keep that ability.
* **Whether levels and parameters need to be in one wide row:** affects how a reader API reshapes tiles.
* **How they measured 30 GB and 5 GB:** decides whether the junior replica needs extending, for example 37-level whole-variable reads, wide tables, or per-row lookups.
* **What the filename branches did** (unit conversions, skipped parameters): check that our generic reader covers the same parameters with the same units.

## If the ★ set is approved: order of work

1. **S11 + D10:** squash the migrations with the new key, then recreate the development database.
2. **Bugs:** B5, B6, B8 and C5, with a test for each. B1 and B2 are done; B3 and B4 are obsolete.
3. **Code clean-up:** S12–S16.
4. **Memory:** P9 and P10, then re-run the decode benchmark.
5. **Writer pipeline:** P11 settings and `CHECKPOINT`, then P8, testing 1 to 4 writers. P15 is done. Keep D7 out of the load time and report it separately, but run it straight after the load (see D7).
6. **Replica:** B7, re-run on the exact MissionLand box.
7. **Report:** reload the full day, run verify, and update `spike-report.md` and `junior-code-questions.md`.
