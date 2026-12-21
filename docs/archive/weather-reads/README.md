# Reading weather tiles · 21 December 2026



**Recommendation: trial a separate UInt16 block per level inside the existing 32×32 tile.** It keeps the row keys, day partitions, one-row profile access and LZ4 compression. It reduced storage by 44.2% and made it possible to fetch a single level with one contiguous slice. Keep both signed zeros and the observed NaN exactly. The original whole-tile packing is a good profile format but makes 850 hPa point series and map slices slower. I would skip float byte shuffling as a standalone change.

This is an isolated benchmark project. The server, ingester, migrations and API are unchanged. The [earlier storage review](../weather-storage-review.md) describes the first prototype. This experiment replaces the per-parameter trial step with a measured binary step per tile or level, reserves two special codes, and tests the cost of actually reading data. Previous ingest timings do not establish the cost of creating the new blocks.

## Database reads

Each cell below gives **requests per second / p95 latency in milliseconds**, with eight clients, a warm database and no application cache. Higher throughput and lower latency are better. Each request includes the SQL round trip, reading binary values, extracting the requested results and, for maps, assembling the grid. No HTTP or serialisation is included.

| Requested result | Current float32 | Shuffled float32 | Packed tile | Packed by level |
|---|---:|---:|---:|---:|
| One cell at 850 hPa | 72,609 / 0.156 | 54,553 / 0.207 | 59,841 / 0.190 | **77,009 / 0.146** |
| Same cell over 25 hours | 11,723 / 0.970 | 6,197 / 1.753 | 8,480 / 1.261 | **15,766 / 0.718** |
| 37-level profile at one time | 15,210 / 0.622 | 15,608 / 0.595 | **27,043 / 0.359** | **27,001 / 0.359** |
| 850 hPa map, 80 tiles | 4,093 / 2.589 | 1,951 / 5.170 | 3,001 / 3.337 | **6,807 / 1.510** |
| Screen temperature map, 80 tiles¹ | 8,228 / 1.312 | 8,437 / 1.244 | **14,261 / 0.757** | Same encoding¹ |

¹ The screen variable has one level. Its numbers come from the [three-format series](reads.csv). The pressure rows come from the [interleaved 850 hPa series](levels.csv). The two packed profile results are effectively tied. The smaller changes in single-point reads are less compelling than the map and profile results.

**With one client**, median throughput at 850 hPa was as follows. These trials help separate individual query cost from concurrency.

| Result | Current | Shuffle | Packed tile | Packed by level |
|---|---:|---:|---:|---:|
| Point | 14,892 | 11,053 | 12,148 | 15,731 |
| 25-hour series | 2,196 | 1,102 | 1,522 | 2,986 |
| Profile | 4,229 | 4,588 | 7,067 | 7,206 |
| Map | 859 | 362 | 547 | 1,627 |

### Why the layout changes the result

- **Current** stores consecutive four-byte floats. PostgreSQL can return a single cell or a contiguous level with one substring. The 37-level profile needs the 151,552-byte tile with this read strategy.
- **Shuffle** groups the four byte positions across the entire tile. A slice needs bytes from four regions. Profiles still transfer 151,552 bytes. Materialising the tile once before slicing helped. For example, one-client 850 hPa maps rose from 231 to 359 requests/s compared with four direct substring calls.
- **Packed tile** has one eight-byte minimum/step header, all low bytes, then all high bytes. A profile transfers 75,784 bytes. Point and map queries have to gather three regions. Reading a whole packed tile per map tile to simplify the SQL made the one-client map fall from 542 to 177 requests/s in the three-format series.
- **Packed by level** repeats the same encoding per 1,024 cells, concatenating the 37 blocks in one bytea. Level k starts at SQL byte 1 + k × 2,056. A profile is 76,072 bytes. The 288 additional bytes before compression bought much cheaper slicing. Both packed layouts transfer 164,480 bytes per pressure map compared with 327,680 for float32.

### Point traffic depends on where PostgreSQL runs

The fast local block path returns **2,056 bytes per point** versus four raw bytes. The optional Compact query takes the same level slice and extracts the eight-byte header and two code bytes in PostgreSQL. Both queries read the same physical table.

| 850 hPa query, eight clients | Bytes of tile data returned | Requests/s | p95 |
|---|---:|---:|---:|
| Current, one point | 4 | 72,609 | 0.156 ms |
| Level block, one point | 2,056 | 77,009 | 0.146 ms |
| Compact, one point | 10 | 62,068 | 0.181 ms |
| Current, 25 hours | 100 | 11,723 | 0.970 ms |
| Level blocks, 25 hours | 51,400 | 15,766 | 0.718 ms |
| Compact, 25 hours | 250 | 16,082 | 0.729 ms |

For a remote database, favour Compact for series. At 10,000 series/s that is 2.5 MB/s of value bytes instead of 514 MB/s. Timestamps, row framing and protocol overhead are extra. For local point-heavy service, test the actual link before choosing. The compact query's added CPU cost shows up on isolated 850 hPa points.

### Does the requested pressure matter?

Yes. The [last-level run](last.csv) used pressure index 36 (40 Pa), compared with index 5 (85,000 Pa) above. At eight clients, raw float32 dropped from 4,093 to 1,375 maps/s. The packed blocks dropped from 6,807 to 3,578. The raw 25-hour series dropped from 11,723 to 4,419 requests/s, while Compact managed 9,706 at the last level. Even the original whole-tile packing beat the raw format there. A four-byte result says little about the work needed to read that slice from a compressed column. See [PostgreSQL TOAST storage](https://www.postgresql.org/docs/17/storage-toast.html).

### Application cache hits

The three-format test preloaded encoded byte arrays into a dedicated .NET MemoryCache. It extracted only requested values and reused output buffers. Single-worker p50, in microseconds, includes cache key lookup and assembly.

| Result | Raw | Shuffle | Packed tile |
|---|---:|---:|---:|
| Point | 0.21 | 0.17 | 0.17 |
| 25-hour series | 1.00 | 1.12 | 0.92 |
| Profile | 0.33 | 0.71 | 0.42 |
| 850 hPa map | 13.71 | 114.50 | 76.96 |
| Screen map | 12.17 | 114.29 | 76.04 |

Treat sub-microsecond differences as indicative only. A cache full of packed bytes holds roughly twice as many tiles as one full of uncompressed floats, but expanding 81,920 cells on every map hit costs CPU. Cache decoded levels for repeatedly requested maps if memory permits. These are pure hits. They do not predict hit rate, eviction behaviour or cold storage latency. The extra per-level layout was measured against the database only.

## Signed zero, NaNs and exactness

The [source scan](special.csv) includes all 1,259 MissionLand files, with 647,905,280 values in 100,720 tiles. Each shuffled and packed tile was decoded and checked against its input bytes before COPY. The level experiment repeated the bit checks on each new block from the raw PostgreSQL rows. The read tests also compared representative returned arrays across every access strategy with the PostgreSQL raw whole-tile reader.

| Layout | Disk including indexes and TOAST | Reduction from raw |
|---|---:|---:|
| Raw float32 + LZ4 | 843.45 MiB | — |
| Shuffled float32 + LZ4 | 572.44 MiB | 32.1% |
| Packed tile, both signs of zero | 477.32 MiB | 43.4% |
| Packed tile, all zeros positive | 460.02 MiB | 45.5% |
| Packed by level, both signs of zero | 470.52 MiB | 44.2% |

**Keep signed zero in storage.** There were 5,841,093 negative zeros. Of these, 5,565,335 occurred in vertical wind velocity. The remainder were in convective inhibition and geopotential height. Zero normally compares equal regardless of sign. An API may format either as 0 for ordinary display. [C# distinguishes the signs in some operations](https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/language-specification/types#floating-point-types), including reciprocals. The files alone cannot tell us whether a sign reflects meaningful direction before rounding. Do not infer a nonzero wind from it. Normalising saved **17.30 MiB, or 3.63% of the packed tile size**, and removes the ability to recover the source bits. That comparison used one header per tile. The normalised layout was measured for size only.

**Reserve a NaN code.** All 400 NaNs were in cloud_amount_below_1000ft_ASL and matched the same float32 bit pattern, 0x7fc00000. Zero cloud and missing cloud must remain distinguishable. Encode 65,535 as negative zero, 65,534 as that specific NaN and 0 through 65,533 as finite offsets. Positive zero uses the ordinary offset equation. A bare float.NaN constant is not a promise to recover those precise bits.

**No observed tile needed a fallback.** The first prototype used a step profiled from one six-hour window. A special NaN code alone would not have fixed the daytime radiation failures. The updated codec derives the largest power-of-two step dividing all nonzero finite values from their binary exponents and significands. It then subtracts the minimum, divides by the step and checks every reconstructed float's bits. The largest ordinary whole-tile code seen was 54,599. The two reserved codes were never needed for finite data. All-zero and all-missing blocks use step 1.

Keep an explicit format/version and a raw path in a product accepting arbitrary datasets. Other NaN payloads, infinities, or a finite range too wide for its precision might not fit. If a provider contract guarantees the encoding, rejecting incompatible input with a clear error is a viable alternative. Never silently round, clamp, or replace missing values with zero. The benchmark detects a raw tile by its length, which is unambiguous for these fixed shapes. Its edge checks cover signed zeros, subnormals, missing-only data, the highest ordinary code, overflow, infinity and a different NaN payload.
