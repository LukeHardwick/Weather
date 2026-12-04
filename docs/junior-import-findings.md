# First Import (Junior Schema & Pipeline): Summary of Findings

**Date:** 4 December 2026 · **Schema reference:** [`JuniorSchema.sql`](../JuniorSchema.sql)

This document consolidates every finding from benchmarking the row-per-point layout, replaying the first import pipeline, and analysing [`JuniorSchema.sql`](../JuniorSchema.sql). The experimental replica and point-layout benchmark code (`JuniorReplica`, `PointLayoutBenchmarks`, `bench_latitude`, `bench_longitude`, `bench_point`) have been removed from the codebase now that the architectural conclusions are settled; [`JuniorSchema.sql`](../JuniorSchema.sql) is kept as the reference record.

---

## Executive Summary

1. **The bottleneck was the row-per-point schema, not EF Core alone.** Even with Npgsql binary `COPY`, a row-per-point layout with composite primary keys and foreign keys is **3.4× slower** than a plain table and **144× slower / 25× larger** than tiled storage for the whole-world 10 m wind workload.
2. **EF Core is genuinely unsuitable for millions of individual grid rows** (~15–17× slower than binary `COPY` and ~10 KB allocated per tracked row), which matches the team's experience — though EF Core works well for the small metadata/lookup tables alongside `COPY` for tiled weather values.
3. **[`JuniorSchema.sql`](../JuniorSchema.sql) amplifies the cost further through wide-table staging upserts and `real` primary/foreign keys.** Six separate pressure-level parameters are staged into per-parameter tables and merged into a wide `staging_atmospheric_profiles` table with a 4-column `UNIQUE` constraint (`"time", latitude, longitude, pressure_level`), forcing repeated `ON CONFLICT DO UPDATE` rewrites, dead-tuple bloat, and B-tree index maintenance before a final `INSERT … SELECT` into `atmospheric_profiles` with a 4-column PK and 4 foreign keys.
4. **The reported 30 GB (EF Core) / 5 GB (binary) memory spikes cannot be explained by EF Core or `COPY` alone** and point to reading whole-world 3D NetCDF variables (`nc_get_var_*` instead of hyperslab `nc_get_vara_*`), holding full row collections in memory, per-row lookups/navigation tracking, or counting PostgreSQL server memory alongside the .NET process.

---

## 1. Benchmark & Replay Evidence (2 December 2026)

Measured on a 10-core Apple Silicon laptop with local PostgreSQL 17, .NET 10.0.5, EF Core 10, Npgsql 10, PureHDF 2.2 (full methodology in [spike-report.md](spike-report.md)):

### Per-Row Cost: EF Core vs Binary `COPY`

| Workload | EF Core `AddRange` + `SaveChanges` | Npgsql binary `COPY` |
|---|---|---|
| Plain table, one row per value (100k rows) | 2,449 ms, 961 MB alloc | **168 ms**, 3 KB alloc |
| Plain table, one row per value (1M rows) | 25,984 ms, 9.3 GB alloc | **1,605 ms**, 12 KB alloc |
| Point layout with lat/lon lookup FKs & composite PK (100k) | 2,954 ms, 967 MB alloc | **558 ms**, 3 KB alloc |
| Point layout with lat/lon lookup FKs & composite PK (1M) | 27,358 ms, 9.4 GB alloc | **5,411 ms**, 7 KB alloc |

* Adding the composite PK and two lookup foreign keys made binary `COPY` **3.4× slower** (5.4 s vs 1.6 s per 1M rows).
* Row-per-value storage overhead in PostgreSQL (24-byte heap header + 4-byte line pointer + key columns + padding + B-tree PK entry) was measured at **83.8 B/value** with integer IDs and **92.8 B/value** with `real` lat/lon keys — roughly **21–23×** the 4-byte float itself.

### Whole-World 10 m Wind Case (T+0 to T+24, 50 files, 281 MB NetCDF)

| Approach | Rows | Wall time | Size in PostgreSQL |
|---|---|---|---|
| Point layout + binary `COPY` | 122,880,000 | **17.8 min** | **11 GB** (89.5 B/row) |
| Point layout + EF Core *(extrapolated)* | 122,880,000 | ~56 min | 11 GB |
| Tile ingester (first version, 16-bit) | 192,000 tiles | **7.4 s** | **447 MB** |

### Pipeline Replay with Peak Memory (`junior-replica`, MissionLand 10 m wind T+0–T+24)

Replayed with whole-world NetCDF reads cropped in memory into 1,728,000 rows *(note: this used the tile-aligned `288×240` MissionLand box rather than the exact `278×227` box of 1,577,650 rows — about 9.5% more rows; review item B7, does not affect any conclusion)*:

| Mode | Wall time | Peak working set | Allocated | PostgreSQL size |
|---|---|---|---|---|
| EF Core (one `DbContext`, one `SaveChanges`) | 52.3 s | **3.0 GB** | 19.8 GB | 152 MB |
| Binary `COPY` → 2 staging tables → `INSERT … SELECT` join | 13.9 s | **0.25 GB** | 2.35 GB | 152 MB |
| **Reported from original import** | **11 min** | **~30 GB (EF) / ~5 GB (binary)** | — | **330 MB** |

Scaling linearly from 152 MB to 330 MB (~2.2× row volume) predicts **~6–7 GB / ~2 min** for EF Core and **< 1 GB** for streaming binary `COPY` — far below the reported 30 GB / 11 min and 5 GB.

---

## 2. Analysis of [`JuniorSchema.sql`](../JuniorSchema.sql)

Inspecting the actual schema explains major architectural and performance characteristics that went beyond the simplified 10 m wind point layout:

### Architecture
* **Reference / lookup tables:**
  * `latitudes(centre real PK, lower_boundary real, upper_boundary real)`
  * `longitudes(centre real PK, lower_boundary real, upper_boundary real)`
  * `time_steps("time" timestamptz PK)`
  * `pressure_levels(pressure_level integer PK)` *(in Pascals)*
  * `cloud_types(type cloud_type PK, density real)` *(with custom PostgreSQL enums `precipitation_type` and `cloud_type`)*
* **Final wide fact tables:**
  * `surface_conditions`: PK `("time", latitude, longitude)`, 3 FKs, 3 CHECK constraints, 4 value columns (`precipitation_rate`, `precipitation_type`, `fog_fraction`, `visibility`).
  * `atmospheric_profiles`: PK `("time", latitude, longitude, pressure_level)`, 4 FKs, 6 value columns (`air_temperature`, `relative_humidity`, `geopotential_height`, `wind_direction`, `wind_speed`, `wind_vertical_speed`).
  * `cloud_layers`: PK `("time", latitude, longitude, cloud_base, cloud_top)`, 4 FKs, 2 CHECK constraints.
* **Two-tier `UNLOGGED` staging pipeline:**
  * Tier 1 (per-parameter `UNLOGGED` tables, no indexes): `staging_latitudes`, `staging_longitudes`, `staging_pressure_levels`, `staging_fog_fractions`, `staging_visibilities`, `staging_air_temperatures`, `staging_relative_humidities`, `staging_geopotential_heights`, `staging_wind_direction`, `staging_wind_speeds`, `staging_wind_vertical_speeds`, `staging_cloud_coverages`.
  * Tier 2 (wide `UNLOGGED` tables **with `UNIQUE` constraints**): `staging_surface_conditions` (`UNIQUE ("time", latitude, longitude)`), `staging_atmospheric_profiles` (`UNIQUE ("time", latitude, longitude, pressure_level)`), plus `staging_cloud_layers`.

### Structural & Performance Issues Identified

1. **Wide-table `ON CONFLICT DO UPDATE` amplification in staging:**
   * Met Office provides one NetCDF file per parameter. Loading 6 pressure parameters into wide `staging_atmospheric_profiles` requires 1 full `INSERT` followed by **5 full-table `UPDATE`s** across millions of rows (each creating a new tuple version in PostgreSQL MVCC, bloating both the heap and the 4-column `UNIQUE` B-tree index), followed by another full copy into `atmospheric_profiles` with its own 4-column PK and 4 FK checks per row.
   * For MissionLand alone (63,106 cells × 37 levels = **2.33M rows per lead time**, **58.4M rows per 25-step day**), this multiplies write amplification and PostgreSQL memory/temp-file usage enormously.
2. **Floating-point (`real`) primary and foreign keys:**
   * `latitude` and `longitude` are stored as `real` (IEEE 754 float32) in the PK and joined via FKs to `latitudes(centre)` and `longitudes(centre)`.
   * Float equality is fragile: e.g. `43.1` stored as `real` is `43.09999847…`, which does **not** equal a C# `double` `43.1` parameter (PostgreSQL promotes `real` to `double precision`), causing silent query misses, FK violations, or duplicate rows if coordinates are ever computed differently from the file's `float32` array.
3. **Wind stored as speed + direction instead of u/v components:**
   * `atmospheric_profiles` stores `wind_direction` and `wind_speed`. Direction is circular (0°/360° wrap) and cannot be linearly interpolated between grid cells or time steps without first converting to eastward (`u`) and northward (`v`) components.
4. **No partitioning or retention strategy:**
   * Removing old forecast runs requires `DELETE` + `VACUUM` over multi-gigabyte tables and wide composite B-tree indexes instead of instant `DROP TABLE` on daily partitions.
5. **No model-run / forecast-reference-time tracking:**
   * Keying solely on valid `"time"` overwrites or conflicts when overlapping forecast runs (e.g., 00Z T+6 and 06Z T+0) cover the same valid timestamp.
6. **Whole-variable NetCDF reads (37 levels):**
   * A single global 37-level Met Office file (`37 × 1920 × 2560`) is **727 MB as `float32`** (or **1.45 GB as `double`**). Reading whole variables (`nc_get_var_*`) instead of hyperslab subsets (`nc_get_vara_*`) — especially if multiple files or intermediate lists are held simultaneously — readily explains gigabytes of RAM pressure.

### DDL Typos / Bugs Observed in [`JuniorSchema.sql`](../JuniorSchema.sql)

For completeness (note: [`JuniorSchema.sql`](../JuniorSchema.sql) is a manually transcribed/captured schema file):

* **Column mismatch:** `staging_air_temperatures` defines `relative_humidity real` instead of `air_temperature real` (line 182).
* **Duplicate constraint names:** `latitudes` and `longitudes` both declare `*_upper_boundary_check` twice (lines 32–33 and 47–48) instead of `*_lower_boundary_check` and `*_upper_boundary_check`.
* **Missing enum value / typo in seed data:** `cloud_types` inserts `'cirrostratus'` (missing from `cloud_type` enum, lines 10–24 & 76) and `'statocumulus'` (missing `r`, line 81).
* **Syntax / identifier typos:** missing `CHECK` keyword on `latitudes_centre_check` and `longitudes_centre_check` (lines 31, 46), `lower_boudary` (lines 34, 38, 49, 53), missing closing `)` on `latitudes_boundary_check` and `longitudes_boundary_check` (lines 34, 49), `NOT NUL` on `surface_conditions.longitude` (line 98), `visiblity` in constraint/staging column (lines 109, 242), and `uq_staging_atmosperic_profiles` (line 257).

---

## 3. Remaining Open Questions (for Consumer & Migration Alignment)

While [`JuniorSchema.sql`](../JuniorSchema.sql) answered the schema-structure questions from [junior-code-questions.md](junior-code-questions.md) (Q6, Q8, Q9, Q11–Q13), a few product/consumer questions remain worth confirming before building a reader API:

1. **Consumer query patterns:** Do downstream consumers query a single point, a vertical profile at a point, a time series, or a 2D area? *(Sets priority for reader SQL helpers and `block = ANY` optimisations — review item D4.)*
2. **Cell boundaries (`latitudes` / `longitudes` tables):** Does any consumer depend on querying cell `lower_boundary` / `upper_boundary` tables, or can grid coordinates be derived directly from our `grid` metadata (`Lat0 + i * DLat`, `Lon0 + j * DLon`)?
3. **Derived / domain tables (`cloud_layers`, `cloud_types`, `precipitation_type`):** Are `cloud_layers` and `precipitation_type` derived from Met Office fields during ingest, or computed by a consumer?
4. **Missing values (`NaN` / `_FillValue`):** Should consumers receive `NaN` as stored in our exact float32 tiles, or expect `NULL`/omitted values?
5. **Filename branching & unit conversions:** Did the original import convert any Met Office units (e.g., Kelvin → Celsius, Pa → hPa) or skip specific parameters?
