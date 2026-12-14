# Time Model and Lead Window (`valid_time` + `T+1..T+6`)

This document explains why the database is keyed by **`valid_time`**, why operational ingest uses **`T+1..T+6`** rather than **`T+0..T+5`**, and why **`height_of_orography`** is carved out from `T+0` into `static_tile`.

---

## 1. Operational Cadence: 4 Met Office Runs per Day × Short Leads

The Met Office Global Deterministic 10km model publishes **4 runs per day** (`00Z`, `06Z`, `12Z`, `18Z`). Rather than keeping long, overlapping multi-day forecasts from every run, this pipeline ingests the **short leads (6 hourly steps)** from each of the 4 daily runs to build a single, continuous, freshest-available timeline:

| Run (`reference_time`) | Dynamic Leads Ingested | `valid_time` Coverage |
|---|---|---|
| `00:00Z` | `T+1 .. T+6` | `01:00Z .. 06:00Z` |
| `06:00Z` | `T+1 .. T+6` | `07:00Z .. 12:00Z` |
| `12:00Z` | `T+1 .. T+6` | `13:00Z .. 18:00Z` |
| `18:00Z` | `T+1 .. T+6` | `19:00Z .. 00:00Z` *(next UTC day)* |

---

## 2. Why `valid_time`-Keyed (Instead of `run_id` + `lead_minutes`)

Because the 4 daily runs contribute non-overlapping hours, every `(coverage, parameter, valid_time)` slot has **one** authoritative forecast:

```sql
PRIMARY KEY (coverage_id, parameter_id, valid_time, tile_y, tile_x)
PARTITION BY RANGE (valid_time)
```

* **No 6-hour seam stitching for readers:** Interpolating across `06:00Z`–`07:00Z` (between the `00Z` and `06Z` runs) is a single `valid_time` query with no `model_run` join or run-selection logic.
* **Exact calendar-day partitions:** `tile_YYYYMMDD` holds `00:00Z .. 23:00Z` of that UTC day. Dropping a partition enforces exact day-based retention.
* **Smaller primary key:** 5 columns (16 bytes) instead of 6 columns (20 bytes) per tile row.
* **Provenance and overlap safety:** Each tile row still stores `reference_time`. On ingest, **newer `reference_time` wins**—if an older run is backfilled or re-ingested out of order, it will not overwrite a fresher forecast (its `ingested_file` row is recorded as `superseded`).

---

## 3. Why We Start at `T+1` Instead of `T+0`

This is the question most reviewers ask first. Every one of the 53 Met Office Global 10km parameters falls into one of four schedules (verified on `20261202T0000Z`):

| Schedule | Count | Leads Emitted per Run | Parameters |
|---|---:|---|---|
| **Instantaneous hourly** | 41 | `T+0, T+1, T+2, …` | All 3D pressure/height fields (including `geopotential_height_on_pressure_levels` and `cloud_amount_on_height_levels`), screen temp, 10 m wind, visibility, fog, MSLP, precip rate, clouds, CAPE/CIN |
| **Instantaneous 3-hourly** | 1 | `T+0, T+3, T+6, …` | `radiation_flux_in_uv_downward_at_surface` |
| **Interval / accumulated (`-PT01H`, `-PT03H`)** | 10 | `PT01H` (9): `T+1, T+2, …`<br>`PT03H` (1): `T+3, T+6, …` | `precipitation_accumulation-PT01H`, `rainfall_accumulation-PT01H`, `wind_gust_at_10m_max-PT01H`, `wind_gust_at_10m_max-PT03H`, `temperature_at_screen_level_{min,max}-PT01H`, `latent_heat_flux_at_surface_mean-PT01H`, convective rain/snow max/mean |
| **Static terrain** | 1 | `T+0` only | `height_of_orography` |

Starting at **`T+1` through `T+6`** solves two problems at once:

1. **Eliminates 6-hourly data gaps on all 10 interval/accumulated parameters:** Period aggregates cover the *preceding* 1-hour (`[t−1h, t]`) or 3-hour (`[t−3h, t]`) window. At `T+0` the forecast model has not stepped forward yet, so those 10 files do not exist at `T+0`. Taking `T+0..T+5` from each 6-hourly run would leave a 1-hour hole at `00Z`, `06Z`, `12Z`, and `18Z` (and miss every `T+6` 3-hour gust). With `T+1..T+6`, every hour has all 50 hourly parameters and every 3rd hour has all 52.
2. **Avoids `T+0` model spin-up artefacts:** At `T+0`, a numerical weather model holds the raw data-assimilation analysis before clouds, precipitation, and vertical fluxes settle into dynamical balance with the model physics. `T+1..T+6` are all forward-integrated steps from the same physics (matching standard operational/reanalysis short-forecast stitching such as ERA5).
3. **One uniform rule, zero overlap:** Every dynamic file uses the exact same `MinLeadHours = 1, MaxLeadHours = 6` window, writing strictly disjoint `valid_time`s with zero wasted `T+6` overwrites.

---

## 4. The `T+0` Carveout: `height_of_orography` → `static_tile`

* **`height_of_orography`** is the **only** parameter emitted solely at `T+0`, and it represents static surface terrain elevation.
* Note that dynamic height fields (`geopotential_height_on_pressure_levels` and `cloud_amount_on_height_levels`) are emitted at every hour `T+1..T+6` and do **not** require a carveout.
* `Ingester.FilterFiles` automatically carves out `height_of_orography` at `T+0` even when `MinLeadHours > 0` (unless `Ingest:Parameters` explicitly restricts the run to other parameters).
* Rather than duplicating static terrain 4 times a day into daily partitions (where it would only exist at 6-hourly timestamps and disappear on partition drops), `height_of_orography` is stored **once per coverage** in the unpartitioned `static_tile` table (`PRIMARY KEY (coverage_id, parameter_id, tile_y, tile_x)` with LZ4 compression). Subsequent runs see it is already loaded and record the file as `superseded` without rewriting.

---

## 5. Cold-Start Day-Boundary Note

Under `T+1..T+6`, the `00:00Z` valid hour of calendar day *D* comes from day *D−1*'s `18:00Z` run (`T+6`), and day *D*'s `18:00Z` run (`T+6`) writes `00:00Z` into `tile_{D+1}`.

* **Steady state:** Every calendar day `00:00Z .. 23:00Z` is 100% complete.
* **Cold start:** If you start ingesting for the very first time at day *D* `00Z` without day *D−1* `18Z`, day *D* will start at `01:00Z` (`00:00Z` absent); from day *D+1* onward all 24 hours are present.
* **Overrides:** For single-run testing or benchmarks (e.g., loading a full `T+0..T+24` day from one `00Z` run), set `Ingest__MinLeadHours=0` and `Ingest__MaxLeadHours=24`.
