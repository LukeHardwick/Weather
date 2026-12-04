# How the weather data is stored: tiles, TileBuilder and reading values back

**Date:** 3 December 2026. **Audience:** developers working on the ingester or on code that reads the data.

This explains why the weather values are stored as tiles, what a tile row looks like, how `TileBuilder` produces it, how to read values back in C# and in SQL, and what the alternatives cost. All numbers come from the local PostgreSQL 17 database holding the 2026-12-02 00Z MissionLand day. See [spike-report.md](spike-report.md) for the wider context and [handoff.md](handoff.md) for where the work stands.

**Change on 3 December 2026:** tiles used to hold 16-bit codes with a per-tile scale and offset (lossy, at most half a step of error). They now hold the **float32 values exactly as read**, as little-endian bytes in a `bytea` column. The [comparison](#why-float32-and-why-bytea) below explains why.

## The short version

* A **tile** is one database row that holds every value for a 16×16 square of grid cells, for one parameter, all its levels, and up to 6 hourly lead times.
* Nothing is averaged or merged. Each cell keeps its own value; the tile only **groups** 256 neighbouring cells into one row.
* Each value is stored as the original 4-byte float32, so reading it back gives exactly what was in the NetCDF file: same bits, and NaN, ±Infinity and −0 kept.
* The full MissionLand day fits in **1,008 MB** as 70,470 tile rows. One row per value would take about **42–46 GB** in about 499 million rows.

## Grouping, not averaging

A common first reading of "16×16 tile" is that 256 cells get squashed into one number. That is not what happens.

Think of a tile as a box with numbered slots. A 37-level pressure tile has 16 × 16 cells × 37 levels × 6 lead times = **56,832 slots**, and each slot holds one cell's value at one level and one lead time. To read cell (y=3, x=11) at level 5 and T+2, you go straight to its slot.

The stored tiles hold **546,670,080 values**. That is every cell of the 288×240 area, times every level and lead time, across all 53 parameters.

The resolution is unchanged: every 10 km cell, every level and every hourly lead time is kept.

The only processing is lz4 compression, which PostgreSQL applies on write and undoes on read. It is lossless: you get back exactly the same bytes.

## The table

```text
tile (partitioned by day of reference_time)
 reference_time  timestamptz   ┐
 run_id          integer       │ which model run
 parameter_id    smallint      │ which parameter
 block           smallint      │ which 6-hour window of lead time (0 = T+0..T+5h, 1 = T+6..T+11h, ...)
 tile_y          smallint      │ which 16×16 square of the world grid
 tile_x          smallint      ┘   PK: (run_id, parameter_id, block, tile_y, tile_x, reference_time)
 lead_minutes    integer[]     the lead times in this row, e.g. {0,60,120,180,240,300}
 level_count     smallint      1 for single-level parameters; 27, 33 or 37 for pressure levels; 33 for height levels
 data            bytea         every value: 4 bytes each (little-endian float32), in [lead][level][y][x] order
```

The key point is the `data` column. `bytea` is a byte array, so it holds thousands of float32 values back to back. A single-level tile is 1,536 values (6,144 bytes); a 37-level pressure tile is 56,832 values (227,328 bytes, about 110 KB after lz4).

`tile_y` and `tile_x` are tile numbers in the **world** grid (2560×1920 cells, so 160×120 tiles). The same square of the earth has the same tile number whether it was loaded as part of MissionLand or the whole world.

## Finding one value in a tile

The values are laid out `[lead][level][y][x]`, so x changes fastest:

```text
index       = ((lead_index × level_count + level) × 16 + y) × 16 + x        (0-based)
byte offset = 4 × index
```

`lead_index` is the position in `lead_minutes` (0 for the first), not the lead time itself.

Example: a 37-level pressure tile, cell y=3, x=11, level 5, third lead time (index 2):

```text
index = ((2 × 37 + 5) × 16 + 3) × 16 + 11 = 20,283   →  bytes 81,132 to 81,135
```

In C#, `TileScheme.ValueIndex(leadIndex, levelCount, level, y, x)` computes the index.

## Reading values in C#

`TileData.Values(data)` reinterprets the bytes as a `ReadOnlySpan<float>` without copying:

```csharp
var values = TileData.Values(tile.Data);                       // ReadOnlySpan<float>
var t = values[TileScheme.Default.ValueIndex(2, tile.LevelCount, 5, 3, 11)];
```

This is the fast path for anything that reads many values. It assumes a little-endian machine (x64 and Arm64 both are) and throws `PlatformNotSupportedException` otherwise.

## Reading values in SQL

The `Initial` migration creates two functions:

| Function | Returns | Use it for | Measured |
|---|---|---|---|
| `tile_value(data bytea, i integer)` | `real` | one value; `i` is the 0-based index above | about 4 ms per query for one value |
| `tile_values(data bytea)` | `real[]` | a whole tile; array subscript = index + 1 | about 16–33 ms per 37-level pressure tile |

Both are exact: every value of 12 real tiles (436,224 values across single, height and pressure levels) decoded bit-for-bit identical, as did NaN, ±Infinity, −0, the largest float32 and subnormals.

**One value:**

```sql
SELECT tile_value(t.data, ((2 * t.level_count + 5) * 16 + 3) * 16 + 11) AS temperature_k
FROM tile t JOIN parameter p ON p.id = t.parameter_id
WHERE t.reference_time = '2026-12-02T00:00Z' AND t.run_id = 1      -- pick the run
  AND p.code = 'temperature_on_pressure_levels' AND t.block = 0 AND t.tile_y = 75 AND t.tile_x = 60;
```

**A time series at one point** (every lead time, across blocks). `WITH ORDINALITY` numbers are `bigint`, so cast the index to `int`:

```sql
SELECT l.lead_minutes,
       tile_value(t.data, ((((l.idx - 1) * t.level_count + 0) * 16 + 3) * 16 + 11)::int) AS value
FROM tile t JOIN parameter p ON p.id = t.parameter_id
CROSS JOIN LATERAL unnest(t.lead_minutes) WITH ORDINALITY l(lead_minutes, idx)
WHERE p.code = 'temperature_at_screen_level' AND t.tile_y = 75 AND t.tile_x = 60
ORDER BY 1;          -- 25 rows in about 6 ms
```

**A whole tile:**

```sql
SELECT tile_values(t.data) FROM tile t WHERE ...;     -- real[] of 56,832 values for a pressure tile
```

**To find the tile for a latitude and longitude:** row `i = round((lat − Lat0) / DLat)` and column `j = round((lon − Lon0) / DLon)` from the `grid` table (`GlobalGrid.Fractional` in C#), then `tile_y = i / 16`, `y = i % 16`, `tile_x = j / 16`, `x = j % 16`.

**Always pass `reference_time`** in the `WHERE` clause, as well as `run_id`, so PostgreSQL only looks in that day's partition.

### How tile_value works

An IEEE 754 float32 is 1 sign bit, 8 exponent bits and 23 mantissa bits. `tile_value`:

1. Takes the 4 bytes at `4 × i` with `substring`. On a stored tile, `substring` decompresses only as far as it needs.
2. Joins them into a 32-bit number, least significant byte first: `b0 | b1 << 8 | b2 << 16 | b3 << 24`. **In PostgreSQL `|` and `<<` have the same precedence**, so each shift needs its own brackets. A first version without them returned 0.03125 for 0.1.
3. Splits it into sign `s`, exponent `e` and mantissa `m`, and rebuilds the value in `float8`:
   * `e = 255`: NaN if `m ≠ 0`, otherwise ±Infinity
   * `e = 0, m = 0`: ±0
   * `e = 0`: a subnormal, `±m × 2^−149`
   * otherwise `±(2^23 + m) × 2^(e − 150)`

   Every float32 is exactly representable in `float8`, so the final `::real` cast is exact.

### The trap: re-decompressing on every read

PostgreSQL stores large `bytea` values compressed, in a side table. When a query reads the same stored value many times, for example `get_byte(data, n)` once per value in a loop or subquery, **PostgreSQL may fetch and decompress the whole tile again on every call**.

Measured: decoding one 33-level pressure tile byte by byte took **5.2 s**. Decompressing it once first took **19 ms**. A first SQL-language version of `tile_values` hit the same trap and ran for over 5 minutes on one tile.

The fix is to make an uncompressed copy once and read from that:
* in a query, `data || ''::bytea` in a `MATERIALIZED` CTE
* in PL/pgSQL, assign it to a variable: `d bytea := data || ''::bytea;`

`tile_values` is written in PL/pgSQL for this reason. Any new SQL that reads many values from one tile should do the same.

## TileBuilder: cutting fields into tiles

Source: [TileBuilder.cs](../src/Weather.Core/TileBuilder.cs). It runs once per **block**, that is one parameter and one 6-hour window.

**Input:**
* `range`: the crop, already widened to whole tiles by `TileScheme.AlignToTiles`.
* `leadMinutes`: the lead time of each field.
* `leads`: one entry per lead time, each `float[level][row * cols + col]`, covering the crop.

**What it does:**
1. Loops over the tiles in the crop by world tile number (`range.I0 / 16` is the first tile row, and so on). `r0` and `c0` are where that tile's corner sits inside the crop.
2. Rents pooled 64 MiB-capped byte slabs from `ArrayPool<byte>.Shared` (4 bytes per value) and views each tile's slice as `Span<float>` with `MemoryMarshal.Cast`, so the floats are written straight into the bytes that COPY sends. There is no separate encoding step and no extra copy.
3. For each lead time, each level and each of the 16 rows, copies 16 contiguous floats. This produces the `[lead][level][y][x]` order.
4. Records a `BuiltTile`: tile numbers, lead minutes, level count and the bytes.

**Things to know:**
* **The crop must be aligned to whole tiles.** If it weren't, the copies would read past the edge of the crop. The world grid divides exactly by 16 in both directions.
* **Alignment stores a little extra.** The MissionLand box is 278×227 cells; widened to whole tiles it is 288×240, so about 9% of the stored values are just outside the box.
* **Tile buffers are pooled (P2).** `TileBuilder.Build` rents 64 MiB-capped slabs from `ArrayPool<byte>.Shared` (`TileBatch : IDisposable`) and slices each tile as `ReadOnlyMemory<byte>`, avoiding 227 KB large-object-heap allocations per pressure tile (~2.1 GB per full-day run).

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
* **Reading one point** fetches part or all of a tile. `tile_value` decompresses only up to the value it needs, but a value near the end of a pressure tile still means decompressing most of about 110 KB.
* **SQL can't filter on values** (for example "where wind speed > 20") without decoding tiles first.
* **Changing a value** means rewriting its whole tile. The ingester always replaces whole blocks anyway.

## Why float32, and why bytea

### Full MissionLand day: every layout measured

| Layout | Rows | Size | Exact? |
|---|---|---|---|
| One row per value, integer ids (2M-row sample, scaled) | about 499 million | about 42 GB | yes |
| One row per value, lat/lon keys (2M-row sample, scaled) | about 499 million | about 46 GB | yes |
| **Tiles, float32 in `bytea` (current)** | 70,470 | **1,008 MB** (937 MB of tile data) | **yes** |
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

`real[]`'s only advantage was plain SQL (`data[i]`, `unnest`). The `tile_value` and `tile_values` functions cover that, so `bytea` was chosen.

**Caveats:**
* The SQL single-value benchmark reads index 1000, near the start of the tile. For a value near the end of a pressure tile, `bytea` loses part of its advantage.
* The whole-tile read benchmark makes an extra copy for `bytea` (`ToArray`), so `bytea` reads in C# can be faster still.

## How the numbers were measured

* **Sizes:** queried from the `tile` table. `octet_length` gives the raw bytes, `pg_column_size` the stored bytes, and `pg_total_relation_size` the partition including its index.
* **Row-per-value cost:** 2 million synthetic rows inserted into temporary tables with the layouts above, then a primary key added. Row size doesn't depend on the values, so synthetic data gives the same result. Scaled to the day: 546,670,080 stored values × (278×227) / (288×240) ≈ 499 million values for the exact box.
* **Exactness:** `verify` on 60 random files reported every value identical. `tile_value` was checked bit for bit against 436,224 real values and the special cases listed above.
* **Server:** PostgreSQL 17.12 running locally (`shared_buffers=1GB`, `max_wal_size=4GB`, `default_toast_compression=lz4`). **`wal_compression` was off** for every measurement in this document, even though `docker-compose.yml` asks for lz4. Review item P15 later showed it makes no difference to loading, and the local server has used lz4 since 3 December, 10:16.
