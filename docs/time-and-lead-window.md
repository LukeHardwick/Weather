# Forecast times and the six-hour lead window

A **reference time** identifies the model run. A **lead** is the elapsed time from that run to the forecast’s **valid time**. For example, the 06Z run at T+1 and the 00Z run at T+7 both forecast 07Z. The 06Z run wins because its reference time is newer.

## What one day covers

The CLI selects four reference cycles for `--day yyyyMMdd`. Each contributes leads T+1 through T+6.

| Reference time UTC | Valid hours UTC |
|---|---|
| 00Z | 01Z through 06Z |
| 06Z | 07Z through 12Z |
| 12Z | 13Z through 18Z |
| 18Z | 19Z through 00Z the following day |

The selected 24 hours cross a UTC partition boundary. A calendar day from 00Z through 23Z also needs the preceding day’s 18Z run for its first hour. A fresh database loaded from a single reference day therefore starts at 01Z. See the [hourly SQL check](operational-day/audit.sql) for the 2 December 2026 fixture.

## Why start at T+1?

An interval forecast describes the preceding hour or three hours. At T+0 the new run has no preceding forecast interval. Selecting T+0 through T+5 would lose the hourly accumulations at cycle boundaries and every T+6 three-hour gust. Starting at T+1 also keeps analysis fields out of the operational forecast series.

The [v1 manifest](../src/Weather.Ingest/DatasetDefinition.cs) defines 53 parameters.

| Schedule | Parameters | Operational leads | Files per run |
|---|---:|---|---:|
| Instantaneous hourly | 41 | 1 through 6 | 246 |
| Instantaneous UV flux | 1 | 3 and 6 | 2 |
| One-hour intervals | 9 | 1 through 6 | 54 |
| Three-hour maximum gust | 1 | 3 and 6 | 2 |
| Static terrain | 1 | 0 | 1 |
| **Total** | **53** | | **305** |

Each run supplies 50 forecasts at every hour and two additional forecasts at T+3 and T+6. Four complete deliveries contain 1,216 forecasts and four copies of terrain. The first successful terrain write owns the field for that coverage. Other runs record a superseded outcome. An explicit correction can replace the owner’s revision.

## How readers cross cycles

Dynamic tiles use the key `(coverage_id, parameter_id, valid_time, tile_y, tile_x)`. Readers can select a time range across cycles directly. The stored reference time identifies which forecast won. For interval fields, `field_availability` includes both bounds and the valid time is the interval end.

Each `tile_YYYYMMDD` partition holds one UTC day of valid times across coverages. Dropping a partition directly would leave stale availability and processing records. Coordinated pruning is planned for [Phase 5](ingest-productisation.md#5--verification-retention-and-operations).

Terrain lives in the unpartitioned `static_tile` table. Its key omits valid time. Only `height_of_orography` has the sole lead T+0 in the manifest. Height-dependent forecasts such as cloud amount remain dynamic.

## Testing other lead windows

Use `--subset` with custom lead or parameter filters. For example, to load leads 7 through 12 from the 00Z delivery after a Release build, run

```sh
Ingest__MinLeadHours=7 Ingest__MaxLeadHours=12 \
  dotnet src/Weather.Ingest/bin/Release/net10.0/Weather.Ingest.dll ingest data/raw/20261202T0000Z --subset
```

Terrain bypasses the lead filter unless the selected parameter list excludes it. Backfills still obey the field cadence and ownership rules. Additional leads cannot replace missing operational keys for run completion. See the [input contract](../README.md#input-contract).
