# Simplified per-level UInt16 storage plan

Implemented on 21 December 2026. See the [PG17 results and deployment notes](../uint16-pg17/README.md). Cache choices remain future work.

**Keep one row per tile and one codec in Weather.Core.** Change how `data` is written and read for both `tile` and `static_tile`. Keep the existing keys, dataset and coverage relationships, valid-time replacement rules, partitions, LZ4, binary COPY and banded ingest. No API, cache dependency or provider-specific settings in this change.

The [ingest trial](weather-ingest/README.md) and [read trial](weather-reads-simple/README.md) support this choice. The second load used 46.8% less disk. Series, profiles and maps read faster from PostgreSQL. A single 850 hPa point was effectively tied.

## 1. Define the format and reader first

Replace the public raw cast in `TileData.Values` with a small `TileCodec` that validates the scheme, level count and exact payload length before reading a cell or decoding a level into a caller's buffer. Keep the float cast private to the raw path. Preserve little-endian order and the existing row-major cell order.

| 32×32 tile | Bytes per level | Contents in level order |
|---|---:|---|
| Packed | 2,056 | Float32 minimum, float32 step, 1,024 low bytes, 1,024 high bytes |
| Raw | 4,096 | 1,024 float32 values |

Use the **whole tile length** divided by the known level count only after checking for an exact match. Reject malformed lengths. Pack only 32×32 tiles initially. Other schemes stay raw using their actual dimensions. This also avoids an ambiguity for the existing 2×2 tests, where both formulas give 16 bytes. Existing raw rows remain readable without a format column or backfill.

Update `Verifier` to decode one level at a time and compare float bits against NetCDF after normalising signed zero. Accept legacy raw −0 as zero on read. Test the new writer separately to require +0 in both formats. Preserve NaN payloads and infinities exactly.

## 2. Change the writer and retire unsafe assumptions

- In `TileBuilder.Build`, reuse one 1,024-float scratch buffer. Use the tested encoder with its method-local optimisation. Normalise both zeros to +0. Derive a power-of-two step independently per level. Accept a code only if it fits 0–65,535 and `minimum + step × code` reconstructs the original float exactly.
- If **any** level fails, including NaN, infinity or excessive range, discard partial blocks and write the **whole tile** as float32 from the source. Keep the pooled packed batch and allocate raw storage only for exceptions. Sum actual payload lengths in `TileBatch.TotalDataBytes`. Keep float32 band sizing because the input slab still contains floats.
- Before the first packed write, retire SQL `tile_value(bytea, integer)` and `tile_values(bytea)` in a small EF migration. They silently misread packed data. Keep partition creation intact. If the pre-release migrations are consolidated first, omit the helpers from the new baseline. No table rebuild is needed for the codec.
- Retire the benchmark-only shuffled, whole-tile and reserved-code encoders from the active comparison. Keep the reports and a raw reference fixture independent of `TileBuilder`. Update or retire raw casts in `Weather.ReadBenchmarks` and `Weather.Benchmarks` (`InsertBenchmarks`, `TileFormatBenchmarks`). Update entity comments, README, handoff and SQL examples in `tile-storage-explained.md`.

## 3. Verify before switching

1. Test constants, both zeros, codes 65,534 and 65,535, subnormals, out-of-range values, distinct NaNs, infinities, corrupt lengths and a failure on the **last** level. Check mixed batch byte counts and disposal.
2. Round-trip mixed rows through dynamic and static COPY. Test legacy reads, banded World ingest and replacement by a newer forecast. Verify all 1,259 MissionLand files. The reference run had 647,905,280 matching values after zero normalisation, 50 raw tiles and 400 preserved NaNs.
3. Repeat Release ingest and read comparisons on the target PG17 host, including peak memory, fallback counts by parameter, maps, points, series and profiles. The trials used PG16. Use a fresh database for the comparison because rerunning ingest skips completed files. Keep the old database for rollback. A float-only reader cannot safely use a database containing packed rows.

## Future API cache decision

**Start with a dedicated, size-limited MemoryCache for decoded levels if repeated maps justify caching.** One 32×32 level costs 4 KiB of float payload. Charge entries by payload bytes and allow headroom for overhead. Keep cached buffers read-only and independent of pooled ingest memory. Fetch missing tiles for a map in one database query. An 80-tile map should never require 80 separate database calls.

| Option | When to use it |
|---|---|
| [MemoryCache](https://learn.microsoft.com/en-us/aspnet/core/performance/caching/memory?view=aspnetcore-10.0) | Straightforward byte accounting and batched misses. Concurrent misses can duplicate work. |
| [HybridCache](https://learn.microsoft.com/en-us/aspnet/core/performance/caching/hybrid?view=aspnetcore-10.0) | Prefer it if simultaneous misses repeatedly load the same key. It shares a single load per key within one instance, even without Redis. Its per-entry payload limit is separate from a total memory budget. |

Key by dataset, coverage, parameter, valid time or static marker, winning reference time, tile coordinates and level. Resolve the current reference time before using a cached forecast so a replacement cannot return stale data. Use expiry to reclaim old versions.

The [cache trial](weather-reads-simple/README.md#in-process-cache-hits) measured 13.9 µs for a cached float32 map versus 68.5 µs when unpacking on every hit. That tests representation, not cache libraries. Before choosing HybridCache, compare both with the same decoded levels, memory budget and concurrent cold requests. Measure database calls, p95 and memory. Defer distributed caching until there is a measured need.
