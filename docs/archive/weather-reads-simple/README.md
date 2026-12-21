# Simplified per-level UInt16 read benchmark · 21 December 2026



**I'd choose per-level UInt16 for storage and cache decoded levels for frequently requested maps.** The new layout delivered higher database throughput for series, profiles and maps in every eight-client round. A single point at 850 hPa was effectively tied. On fully cached maps the result reversed because the packed reader expanded 81,920 values on each hit.

This repeats the [earlier read comparison](../weather-reads/README.md) with the simplified ingest policy. It supersedes the earlier recommendation to reserve codes for signed zero and NaN. No application code, migrations or existing data were changed.

The two fresh loads used **845.02 MiB for float32 and 449.82 MiB for the candidate**, a 46.8% reduction across the tile partitions and static tiles, including indexes and TOAST. Of 100,720 tiles, 100,670 packed and 50 stayed float32. All 400 NaNs survived. The fallback rules worked on this dataset without reserving either 65,534 or 65,535.

## Warm database reads

Throughput is requests per second. The two p95 columns give milliseconds with eight clients. A series returns 25 hourly values at one cell, a profile returns one cell at all levels and a map assembles 80 tiles. The block query for points and series retrieves a whole level per row. Temperature at 850 hPa is level index 5. The 40 Pa level at index 36 tests access at the far end of the same compressed tiles.

| Request | Float32 | UInt16 | Change | Float32 p95 | UInt16 p95 | UInt16 wins |
|---|---:|---:|---:|---:|---:|---:|
| Point at 850 hPa | 77,408 | 76,891 | -0.7% | 0.145 | 0.148 | 5/12 |
| 25 hours at 850 hPa | 11,458 | 15,367 | +34.1% | 0.996 | 0.732 | 12/12 |
| 37-level temperature profile | 14,942 | 26,865 | +79.8% | 0.633 | 0.361 | 12/12 |
| 33-level vertical wind profile | 16,506 | 29,473 | +78.6% | 0.568 | 0.328 | 12/12 |
| 850 hPa map | 4,028 | 6,739 | +67.3% | 2.596 | 1.582 | 12/12 |
| Screen temperature map | 8,142 | 14,402 | +76.9% | 1.212 | 0.750 | 12/12 |
| Cloud map with NaNs | 8,561 | 14,446 | +68.7% | 1.143 | 0.749 | 12/12 |
| Point at 40 Pa | 53,170 | 67,022 | +26.1% | 0.209 | 0.166 | 11/12 |
| 25 hours at 40 Pa | 4,398 | 9,509 | +116.2% | 2.299 | 1.112 | 12/12 |
| 40 Pa map | 1,362 | 3,421 | +151.2% | 7.151 | 3.028 | 12/12 |

### Single client

| Request | Float32 | UInt16 | Change |
|---|---:|---:|---:|
| Point at 850 hPa | 15,431 | 15,583 | +1.0% |
| 25 hours at 850 hPa | 2,259 | 2,962 | +31.1% |
| 37-level temperature profile | 4,237 | 7,200 | +69.9% |
| 33-level vertical wind profile | 4,528 | 7,635 | +68.6% |
| 850 hPa map | 824 | 1,546 | +87.6% |
| Screen temperature map | 2,471 | 4,623 | +87.1% |
| Cloud map with NaNs | 2,675 | 4,584 | +71.4% |
| Point at 40 Pa | 9,472 | 12,405 | +31.0% |
| 25 hours at 40 Pa | 753 | 1,711 | +127.4% |
| 40 Pa map | 246 | 663 | +169.1% |

### Bytes returned by PostgreSQL

The simple block query is attractive locally. A single packed point moves 514 times the float32 payload, which can matter on a network. The optional Compact query extracts the header and two code bytes inside PostgreSQL. It reduces series traffic by 99.5% relative to whole blocks with similar local series throughput. It cost about 21% versus float32 on a single 850 hPa point. Both queries read the same packed table.

| Request | Float32 bytes | Block bytes | Compact bytes | Float32 req/s | Block req/s | Compact req/s |
|---|---:|---:|---:|---:|---:|---:|
| Point at 850 hPa | 4 | 2,056 | 10 | 77,408 | 76,891 | 61,206 |
| 25 hours at 850 hPa | 100 | 51,400 | 250 | 11,458 | 15,367 | 15,454 |
| Point at 40 Pa | 4 | 2,056 | 10 | 53,170 | 67,022 | 54,922 |
| 25 hours at 40 Pa | 100 | 51,400 | 250 | 4,398 | 9,509 | 9,671 |

A pressure map fell from 327,680 to 164,480 bytes. A mixed cloud map was 168,560 bytes. Profiles of temperature fell from 151,552 to 76,072 bytes. The existing SQL helpers that assume four-byte offsets would need updating before a rollout.

## In-process cache hits

Times are microseconds per request with one worker. Treat sub-microsecond differences cautiously. This is a comparison at a 100% hit rate. A fixed memory budget can hold about twice as many packed tiles, so an actual cache could have different hit rates.

| Request | Float32 p50 | UInt16 p50 | Float32 p95 | UInt16 p95 |
|---|---:|---:|---:|---:|
| Point at 850 hPa | 0.125 | 0.125 | 0.250 | 0.208 |
| 25 hours at 850 hPa | 1.146 | 1.062 | 1.792 | 1.520 |
| 37-level temperature profile | 0.292 | 0.458 | 0.417 | 0.709 |
| 33-level vertical wind profile | 0.291 | 0.416 | 0.375 | 0.625 |
| 850 hPa map | 13.917 | 68.541 | 28.228 | 80.604 |
| Screen temperature map | 12.417 | 67.812 | 15.208 | 72.084 |
| Cloud map with NaNs | 12.250 | 65.916 | 14.312 | 69.980 |
| Point at 40 Pa | 0.083 | 0.042 | 0.167 | 0.105 |
| 25 hours at 40 Pa | 1.167 | 1.000 | 1.792 | 1.376 |
| 40 Pa map | 13.771 | 68.271 | 25.604 | 86.562 |

The packed 850 hPa map added about 55 µs per median cache hit. Reusing decoded float32 levels would avoid that repeated expansion at the cost of approximately twice the cache space per level. I would base that choice on the actual request mix. The decoded-cache policy itself was not benchmarked.

## What the readings include

I used two fresh schemas on the same private PostgreSQL 16.13 instance with 1 GiB shared buffers, LZ4 TOAST and a local Unix socket on Apple silicon. The project targets PG17, which was unavailable locally. Both used the existing migrations, partitions, keys and 32×32 tiles. Both were populated from the same 1,259 NetCDF files with the Release .NET 10 ingester using the [ingest experiment](../weather-ingest/README.md) builds. The 2 December 2026 00Z run covers MissionLand from T+0 through T+24. Each schema had 100,640 forecast tiles and 80 static tiles. Timed reads used forecast tiles only.

- Direct database trials include Npgsql, SQL, returned byte arrays, extraction and grid assembly in reused float buffers. They exclude API transport, serialisation, concurrent ingestion and cold starts. Database and OS caches were warm. Each worker issues one request at a time. Each workload ran alone.
- For every workload and concurrency, I warmed up each reader and rotated query order over 12 rounds. Each variant received the same random requests within a round. Cache trials ran six rounds on one worker with all encoded tiles for the four parameters already in .NET MemoryCache. No database access, evictions or misses occur during timed hits.
- Tables report medians of per-round throughput and percentiles. Changes compare median throughput. Wins count paired rounds by throughput. [All rounds](timings.csv) and [summary](summary.csv) include latency in microseconds, returned tile bytes per request excluding protocol and keys, and approximate process-wide managed allocations per request excluding preallocated output. A level of 0 in the CSV is a placeholder for full profiles and single-level maps.
- A packed block stores a float32 minimum and step, then low and high byte planes. All 65,536 codes are finite offsets. An unrepresentable value, NaN or infinity keeps the entire tile in float32. Row length selects the decoder. Both candidate paths normalise signed zero to +0 on ingest. The baseline preserves the original float32 bits.
- The full source verifier compared 647,905,280 decoded values bitwise after that single zero adjustment. Before timing each reader, 25 requests were checked against whole raw tiles. This covered all 25 cloud maps including the 400 NaN bit patterns and 66 negative zeros in sampled wind profiles. Each cloud map included 78 packed tiles and two float32 tiles. The observed fallback added 4,080 payload bytes per map over an entirely packed map. No multi-level tile in this run needed fallback, so the mixed result only tests single-level fallback.
