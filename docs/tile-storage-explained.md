# Weather tile storage and reads

See the [current four-run measurements](operational-day/README.md), [historical codec comparison](uint16-pg17/README.md) and [time model](time-and-lead-window.md).

Each row covers one parameter and all its vertical levels for a 32×32 patch of the global grid. Each cell retains its own value. Dynamic forecasts use one row per valid time, with newer forecasts winning on overlap. Static terrain is written once per coverage. Both tables use the same codec.

## The tables

EF generates `static_tile` in `InitialProduction`. The handwritten `AddTilePartitioning` migration creates the partitioned `tile` table and sets LZ4 compression on both tables. A field transaction updates the tiles, the matching `field_availability` or `static_availability` record and the file outcome together. Read the owner and tiles in one statement or one repeatable-read snapshot. See [publication and recovery](architecture.md#what-readers-can-trust).

```text
tile (partitioned by UTC day of valid_time)
 valid_time      timestamptz   ┐ forecast valid timestamp (partition key)
 reference_time  timestamptz   │ provenance: which Met Office run produced this tile
 coverage_id     smallint      │ which coverage (e.g. MissionLand or World)
 parameter_id    smallint      │ which parameter
 tile_y          smallint      │ which 32×32 square of the world grid
 tile_x          smallint      ┘   PK: (coverage_id, parameter_id, valid_time, tile_y, tile_x)
 level_count     smallint      1 for single-level parameters; 27, 33 or 37 for pressure levels; 33 for height levels
 data            bytea         packed or raw levels, LZ4 compressed

static_tile (unpartitioned EF Core table)
 coverage_id     smallint      ┐
 parameter_id    smallint      │ static terrain fields (height_of_orography), stored once per coverage
 tile_y          smallint      │
 tile_x          smallint      ┘   PK: (coverage_id, parameter_id, tile_y, tile_x)
 level_count     smallint      1
 reference_time  timestamptz   provenance: run that populated this static field
 data            bytea         packed or raw levels, LZ4 compressed
```

## Payload layout

The entire row uses one format. Compare the byte length against the known positive level count and dimensions before computing offsets. A 32×32 level has 1,024 cells with local index `y * 32 + x`.

| Format | Bytes per level | Little-endian layout |
|---|---:|---|
| Packed | 2,056 | float32 minimum and step, 1,024 low bytes, 1,024 high bytes |
| Raw | 4,096 | 1,024 float32 values |

For a packed cell at index `i`, combine bytes at offsets `8 + i` and `1032 + i` within the level. Its value is `minimum + step * code`. Every UInt16 code is available. The production writer accepts only the default 32×32 tile scheme. The level count and scheme come from metadata. Never infer them from the payload.

`Weather.Core/TileBuilder.cs` processes one file or band at a time. It reuses a 1,024-float scratch buffer and a pooled byte slab. `Weather.Core/TileCodec.cs` computes a power-of-two step per level and checks each reconstruction. A non-finite value, oversized code or failed reconstruction causes a fresh raw copy of every level in that tile. This preserves NaN payloads and infinities. Both formats normalise signed zeros to +0. Verification rejects stored −0. Band sizing uses the original float32 input.

## Reading a point or level

```csharp
var codec = new TileCodec(TileScheme.Default, tile.LevelCount, tile.Data);
float point = codec.ReadCell(5, 3 * 32 + 11);
Span<float> level = stackalloc float[1024];
codec.DecodeLevel(5, level);
```

Keep the payload alive while using the codec. Dispose the owning batch after COPY. The logical index from `TileScheme.ValueIndex` is a float offset only for raw storage.

For a time series fetch the rows for one tile, then use the codec for each point.

```sql
SELECT valid_time, level_count, data
FROM tile
WHERE coverage_id = $1 AND parameter_id = $2 AND tile_y = $3 AND tile_x = $4
  AND valid_time >= $5 AND valid_time < $6
ORDER BY valid_time;
```

For a map at zero-based level 5, PostgreSQL can return one level per tile in a single query. This example assumes 32×32 tiles and a parameter with at least six levels. Reject a NULL block as invalid and pass each valid block to the codec with level count 1 and level index 0.

```sql
SELECT tile_y, tile_x,
       CASE WHEN level_count > 5 AND octet_length(data) = 2056 * level_count
            THEN substring(data FROM 1 + 5 * 2056 FOR 2056)
            WHEN level_count > 5 AND octet_length(data) = 4096 * level_count
            THEN substring(data FROM 1 + 5 * 4096 FOR 4096)
       END AS block
FROM tile
WHERE coverage_id = $1 AND parameter_id = $2 AND valid_time = $3;
```

Avoid repeated byte extraction in SQL because TOAST may decompress the same payload repeatedly.
