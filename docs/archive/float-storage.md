# Historical storage measurements

## Why tiles: the cost of one row per value

Measured with 2 million rows in temporary tables:

| Layout | Table | Primary-key index | **Total per value** |
|---|---|---|---|
| One row per value, integer ids: `(run, parameter, level, lead, cell_i, cell_j) → real` | 52.2 B | 31.6 B | **83.8 B** |
| One row per value, junior-style: `(parameter, level, valid_time, lat real, lon real) → real` | 52.2 B | 40.6 B | **92.8 B** |

The value itself is 4 bytes. The rest is PostgreSQL's cost for every row: a 24-byte row header, a 4-byte slot pointer, the key columns plus padding, and an index entry. So each value costs about 21× its own size. This matches the junior's case: 11 GB for 122.88 million rows is 89.5 bytes per row.

**Where the saving comes from:**
1. **The per-row cost is paid once per tile, not once per value.** A tile holds 1,536 to 56,832 values.
2. **Compression only works on large values.** PostgreSQL compresses a value only once it is over about 2 KB. A single `real` never qualifies; every tile does.
3. **Fewer rows load faster.** COPY and index upkeep cost per row: 70k tile rows load in about 14 s, while COPY of the junior's 123 million rows took 17.8 minutes.
4. **Rows match how the data is read.** The simulation reads neighbouring cells, levels and lead times together, and one tile row returns all of them.

**What tiles cost:**
* **Reading one point** fetches part or all of a tile. The former raw reader decompressed only up to the value it needs, but a value near the end of a pressure tile still means decompressing most of about 110 KB.
* **SQL can't filter on values** (for example "where wind speed > 20") without decoding tiles first.
* **Changing a value** means rewriting its whole tile. The ingester always replaces whole blocks anyway.

## Why float32, and why bytea

### Full MissionLand day: every layout measured

| Layout | Rows | Size | Exact? |
|---|---|---|---|
| One row per value, integer ids (2M-row sample, scaled) | about 499 million | about 42 GB | yes |
| One row per value, lat/lon keys (2M-row sample, scaled) | about 499 million | about 46 GB | yes |
| **Tiles, float32 in `bytea` (raw baseline)** | 70,470 | **1,008 MB** (937 MB of tile data) | **yes** |
| Tiles, float32 in `real[]` | 70,470 | 1,006–1,008 MB (938 MB of tile data) | yes |
| Tiles, 16-bit codes (until 3 Dec) | 70,470 | 676 MB (626 MB of tile data) | no: up to half a step, e.g. ±0.0008 K |

Tiling gives about 42× (42 GB → 1 GB). The 16-bit encoding gave another 1.5×, at the cost of exactness and a decode step. The decision on 3 December was to keep the values exact.

Float32 tile data by level type (raw size includes the cells added by aligning to whole tiles):

| Level type | Tiles | float32 raw | After lz4 | lz4 ratio |
|---|---|---|---|---|
| Single level | 59,670 | 279 MB | 119 MB | 2.35× |
| Height levels | 1,350 | 218 MB | 19 MB | 11.35× |
| Pressure levels | 9,450 | 1,589 MB | 799 MB | 1.99× |
| **All** | **70,470** | **2,085 MB** | **937 MB** | **2.23×** |

An earlier estimate built float32 tiles from the stored 16-bit codes and gave 977 MB. The real values compress better (937 MB): the Met Office values are already rounded (screen temperatures here are multiples of 1/64 K), while values rebuilt from 16-bit codes aren't.

### bytea against real[] (BenchmarkDotNet)

`TileFormatBenchmarks` copies the same real tiles (every block of one parameter: 1,350 tiles) into an unpartitioned table with lz4. Results are in `data/bench-tileformat.log` and `data/bench-artifacts/results/Weather.Benchmarks.TileFormat*`.

**Loading (COPY into an empty table, `CHECKPOINT` before each of 10 iterations, 2 warm-up):**

| Tiles | `bytea` | `real[]` | `real[]` slower by |
|---|---|---|---|
| Pressure (37 levels) | **1,159 ms** ± 52 | 2,114 ms ± 56 | 1.82× |
| Single level | **44.3 ms** ± 1.1 | 64.6 ms ± 1.5 | 1.46× |

**Reading (BenchmarkDotNet default job):**

| Read | Tiles | `bytea` | `real[]` | `real[]` slower by |
|---|---|---|---|---|
| Every tile of one block into `float[]` in C# (270 tiles) | Pressure | **142.8 ms** | 596.3 ms | 4.2× |
| | Single level | **5.6 ms** | 20.3 ms | 3.6× |
| One value from each tile of one block in SQL (index 1000) | Pressure | **2.6 ms** | 20.2 ms | 7.8× |
| | Single level | **1.3 ms** | 1.6 ms | 1.2× |

**Size:** identical (89 MB for the pressure parameter's tiles, 4.6–4.7 MB for single level).

**Full-day ingest** (wall time, separate timed runs with `scripts/timed-ingest.sh`):
* `bytea`: 16.3, 14.4, 14.2, 14.5 and 13.7 s
* `real[]`: 19.0, 19.5, 20.7, 22.1 and 22.8 s
* 16-bit codes (2 December, without `CHECKPOINT` between runs): median about 14.3 s

**Why `real[]` is slower:**
* COPY sends each array element with its own 4-byte length, and the server parses elements one at a time (about 77 million for one pressure parameter).
* Reading `data[i]` decompresses the whole array, while `substring` on a `bytea` decompresses only as far as it needs.
* Reading whole tiles in C# converts every element on the way back.

`real[]`'s only advantage was plain SQL (`data[i]`, `unnest`). The old SQL helpers supported that use case until the packed migration.

**Caveats:**
* The SQL single-value benchmark reads index 1000, near the start of the tile. For a value near the end of a pressure tile, `bytea` loses part of its advantage.
* The whole-tile read benchmark makes an extra copy for `bytea` (`ToArray`), so `bytea` reads in C# can be faster still.
