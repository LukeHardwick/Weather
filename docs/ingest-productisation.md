# Weather ingest · Plan for the first product release

Phases 0–4.5 complete · Release build and publish, 64 tests including 12 on PG17, process recovery, superseded World checks, full-day verification and zero-write replay passed. Continue with Phase 5. See the [handoff](handoff.md).

**Release decision.** The spike has never shipped. Retire it outright. No parity target, upgrade path, dual writes, legacy CLI aliases, raw-only writer, SQL compatibility functions or reader for an old database. Build a new database from source. Existing source data and databases stay intact during development. Replacing a schema in version control does not authorise dropping a live database.

**Proposed first release.** A .NET 10 CLI that a scheduler can invoke on a local directory of Met Office Global Deterministic 10 km NetCDF files. It ingests, validates, reports availability and prunes expired forecasts in PostgreSQL 17. Keep manual/offline file delivery, MissionLand and the existing banded World path. Defer an HTTP API, caches, hosted polling, S3 integration, new providers and a general workflow framework. These are proposed scope choices, not additional user requirements.

## Evidence and starting point

The [Phase 4.5 benchmark](operational-day/README.md) measured median MissionLand ingest of **21.831 s** and **432.86 MiB** of tile relations across three four-start days. The earlier 7.410 s storage experiment predates full input hashing and validation. Use the current figures when assessing changes to the CLI. See the [time model](time-and-lead-window.md) and [storage layout](tile-storage-explained.md).

- The Git baseline for the [source comparison](source-size.md) is `450d254`. The product solution is `Weather.slnx`. The [archive](archive/README.md) preserves the retired experiments.
- Local input is `data/raw/20261202T{00,06,12,18}00Z`. The 00Z folder also contains longer leads. Use the operational filters. Keep these ignored files. The full four-drop subset is 31.42 GB. Use a new disposable PG17 instance for tests. Never assume a local connection string points at a test database.
- At the start of Phase 0 the Release build passed and the suite had 41 passing tests including eight PostgreSQL tests. Test count can change. The new release contract below determines success.

## Design to keep

| Owner | Responsibility |
|---|---|
| Weather.Core | Grid and crop math, NetCDF metadata and band reads, pooled slabs, tile builder and codec. No hosting or database dependencies. |
| Weather.Data | EF Core schema, metadata, transactions, locks, binary COPY, winner selection, partition management and availability queries. |
| Weather.Ingest | CLI, configuration, discovery, expected file planning, scheduling work, verification and structured results. Keep one executable. |

Preserve 32×32 row-major tiles, all levels per row, daily UTC partitions by valid time, first successful terrain write per coverage, newer reference time wins, LZ4 and bounded banded ingest. Use one codec. Finite levels pack only when reconstruction is exact. One failing level switches the whole tile to float32. Both paths write +0 for either zero and preserve other bits, including distinct NaNs and infinities. **The raw branch is a current data requirement.** Forty-eight real tiles required it. The proposed v1 layout still uses exact payload length to distinguish formats. Reject unknown lengths and unsupported persisted schemes. Validate the new writer's +0 on readback. Retire the special acceptance of old negative-zero rows.

## Implementation sequence

Each phase should leave a buildable tree. Update the progress line at the top of this plan with completed checks, any blocked checks and the next phase. Keep phases reviewable separately.

### 0 · Capture the working baseline

- Inspect `git status --short --untracked-files=all` and the diff. Separate intended changes from `.local/`, `Library/`, binaries, secrets and data. Preserve untracked work before removing anything. Do not reset, broadly stage or commit unrelated work.
- Inventory references from the solution, project files, friend assemblies, launch settings, scripts and docs. Record which inputs, keys, dimensions, time bounds and parameter metadata are actually present across all four drops. Use those observations to author a reviewed, versioned expected file list. Never derive completeness from the directory currently being ingested.
- Build Release and run the unit and disposable PG17 tests. Record current failures for diagnosis. No old build or comparative benchmark is needed as a release gate.

**Exit** — Source fixtures and working changes are accounted for, and the keep/remove list is explicit.

### 1 · Remove the spike and narrow the benchmark surface

| Area | Action |
|---|---|
| `tools/Weather.ReadHarness*` | Finish the existing removal. Clean remaining references, launch profiles, obsolete package pins and stale commands. |
| `benchmarks/Weather.Benchmarks` | Remove legacy memory implementation, EF vs COPY insert comparisons, float32 vs real[] experiments, benchmark-only migrations/context and obsolete WAL experiments. Keep useful NetCDF, codec and allocation measurements against production code. Remove unused friend access. |
| `benchmarks/Weather.ReadBenchmarks` | Replace paired raw/simple schemas, Compact projections, historical cache comparisons and 25-hour assumptions with a single-schema smoke/performance runner using the production codec. Resolve dataset, coverage and parameter codes in that database. Compare sampled results with source-derived values. |
| `scripts/timed-ingest.sh` | Replace the destructive truncate workflow with a runner restricted to new disposable schemas, using the four local drops. Record elapsed time, RSS, bytes, fallback counts and per-run results. Keep download tooling separate from the product. |
| Solution and docs | Rename `WeatherSpike.slnx` to `Weather.slnx` and remove spike branding. Keep the three project names. Retain measured results as historical evidence. Archive superseded reports and remove scratch encoder patches, old reproduction instructions, junior SQL and research artifacts from the active workflow after checking ownership and references. |

**Exit** — Build from a clean source copy. Routine tests and benchmarks use only the current writer. No build requires historical Git objects, old schemas, cache packages solely used for comparisons or an application database reset.

### 2 · Define input identity and completeness

- Introduce an immutable plan per dataset, coverage and UTC reference time. The versioned Met Office definition specifies allowed cycles, per-parameter leads, static fields, units and level metadata. For the current fixture expect 50 fields hourly, two more at T+3 and T+6, and T+0 terrain. Match parameter codes, not just totals. Nine database IDs changed with arrival order.
- Make operational ingest strict by default. Provide an explicit subset/backfill mode for lead and parameter filters. A subset may succeed without completing the operational run. Report missing, duplicate, unexpected, unreadable and still-arriving files separately. Never advertise completeness for a missing cycle. Require an explicit requested window when auditing an entire day.
- Validate filename times against NetCDF reference, valid time, forecast period and interval bounds where present. Validate coordinate orientation, grid geometry, variable selection, dimensions, units, level type, ordered levels and missing-value conventions before publication. Reject incompatible metadata drift. Record unsupported or absent metadata explicitly.
- Replace filename-only skip decisions with logical field identity and a source revision. Prefer a trusted supplied checksum or calculate a content digest. Benchmark the extra I/O. Refuse ambiguous changed bytes at equal reference time until explicitly requested as a correction. Ignore temporary files, require stable completed inputs and preserve originals as read-only.

**Exit** — Deterministic plan tests cover a missing field hidden by a duplicate, missing cycle, wrong grid or units, reversed levels, truncated input, partial rerun, correction and a legitimate subset. The four real drops produce the expected 1,220 entries.

### 3 · Create one clean production schema

- **Decision for v1 — atomic publication per field.** A reader may see fields from different cycles and can inspect their provenance. If consumers require all fields to switch simultaneously, decide here and use immutable staged versions plus a publication pointer. A run status flag cannot make overwritten rows atomic as a group.
- Keep dataset, grid, coverage, tile scheme, parameter, model run, file bookkeeping, dynamic tiles and static tiles. Separate the expected run manifest and processing outcome from what is currently available. Add one availability row per dynamic field keyed by coverage, parameter and valid time, carrying winning reference, source revision, interval bounds, level count and tile count. Represent static availability separately without a fake valid time. Use dataset-consistent keys and checks on metadata. Keep costly per-tile relationships out of COPY unless measurements justify them.
- Replace the six pre-release migrations, designers and snapshot with one EF-generated initial migration and matching snapshot. Preserve the final seed data, key order and supporting indexes. `TileConfiguration` excludes the dynamic table from EF migrations. Explicitly create the final partitioned table, concurrency-safe partition function and LZ4 settings using migration SQL. Retain static table compression. Validate positive counts, supported tile sizes and exact payload lengths in both tables.
- No intermediate layouts, old float functions, destructive conversion SQL or data backfill. Deploy migrations separately. The CLI should fail clearly on an unknown, old or pending schema before writes. Product connections must never silently recreate a database.

**Exit** — A blank PG17 database migrates once and a second apply is a no-op. Check the EF model, actual PostgreSQL keys, seed rows, compression, concurrent partition creation and malformed row rejection. Confirm a spike database is refused without mutation.

### 4 · Make ingestion recoverable and observable

- Separate planning, run coordination and file processing inside Weather.Ingest. Keep EF for metadata and Npgsql for COPY. Preserve a single transaction across all bands of a field, winner selection, replacement, availability and file outcome. Keep the existing coverage lock or demonstrate equivalent cross-process safety. Static terrain remains first-write-once. A stale file cannot update availability.
- Distinguish run progress from published data. Finalise by reconciling expected fields with durable successful or superseded outcomes. Reconcile interrupted runs after acquiring the lock. Report failures and cancellation accurately. Retry only bounded transient failures at transaction boundaries. Recheck the winner after uncertain commits.
- Review `SET LOCAL synchronous_commit = off` in TileStore. Default to durable acknowledgements for v1. Measure the cost and document the recovery contract. Avoid silent loss after returning success. Test process termination during COPY, after commit and before run finalisation.
- Keep parallel decoding and bounded writers. Budget memory for input slabs, encoded batches, raw exceptions and database connections. Treat World as a separate memory workload. Make post-load maintenance failure visible without misreporting committed data.
- Emit structured per-run results and actionable exit codes for incomplete input, validation errors, database failure and cancellation. Count discovered, expected, skipped, superseded, written, failed, packed and fallback items separately. Record elapsed time, bytes and latest available times. Write reports outside the input directory. Keep connection strings out of logs.

**Exit** — A killed worker can restart safely. Concurrent, reversed, repeated and corrected inputs yield the intended winners. Failed replacements expose no partial field. Run state, availability and tile contents agree.

### 4.5 · Maintainability and simplification

- Centralise lead selection, terrain classification and level count on the field definition. Register validated NetCDF headers metadata directly. Name run states, file outcomes, exit codes and batch delegates without changing persisted values.
- Keep coverage coordination visible in Ingester. Separate revision resolution, run lifecycle, bounded parallel work and maintenance. Share band encoding and writer limits. Apply one ownership rule to writes and uncertain commit checks.
- Separate CLI reporting and exit precedence. Split verification into publication checks, band loading, tile validation and source comparison. Bring the superseded multi-band fix forward from Phase 5. Check every expected band before reporting a newer owner.
- Publish a [contributor guide](architecture.md) with the time model, transaction boundaries and change locations. Keep the schema, tile layout, recovery contract and dependencies unchanged.

**Exit** — Build and publish Release, run the unit, PG17 and process suites, reject missing and mixed-owner last-band tiles, verify all four drops and replay with zero writes. Compare the [Phase 4 and 4.5 builds](operational-day/phase4.5.csv) using separate starts per cycle. Keep World sizing separate.

### 5 · Verification, retention and operations

- Keep sampled verification for quick checks. Add deterministic full verification and an audit for a requested UTC window. Verify the expected manifest, coordinates, per-field tile count, provenance, payload length and float bits against NetCDF. Report missing, expired and superseded data separately. Keep the Phase 4.5 multi-band checks and detect unexpected tiles outside the coverage as well.
- Add an explicit UTC cutoff and dry-run preview for pruning. Drop only complete expired days. Partitions are shared across coverages and datasets, so a scoped policy must never drop another coverage's retained rows. Use a global cutoff for partition drops. Coordinate with writers and partition creation. Remove corresponding availability and reconcile bookkeeping so expired files neither block legitimate restoration nor recreate expired data automatically. Preserve static terrain and any run still serving retained hours.
- Keep source retention separate. Never delete NetCDF files as a side effect of database pruning. Document privileges, configuration, scheduling four starts per day, alerts for missing runs, retries, corrections, recovery from source, migration deployment and disk headroom. Set retention duration operationally rather than assuming a number of days.

**Exit** — Test a cutoff through the 18Z run, concurrent ingest and prune, two coverages, repeated prune, missing input, partial failure and intentional restore. A preview changes nothing.

### 6 · Release rehearsal

1. Build and publish the CLI from a clean checkout. Run fast tests and a separate required PG17 integration job on an isolated database. Keep small deterministic fixtures in CI and the full local NetCDF dataset outside Git.
2. In fresh databases, replay the four arrivals separately and in one invocation. Verify the real dataset against source and the [hourly audit](operational-day/audit.sql). Expect 1,216 dynamic fields, 97,280 dynamic tiles, 80 static tiles, three superseded terrain files and 622,673,920 stored values for this specific fixture. Investigate unexpected changes to the 48 raw exceptions.
3. Check 01Z–23Z in the first partition and the following 00Z in the second. A calendar day starting at midnight requires the prior day's 18Z run. Re-run unchanged inputs, reverse arrival order and submit 00Z T+7–12 after 06Z. All 304 overlapping older fields must lose. Compare by logical keys and source values, independent of generated IDs.
4. Repeat the single-field World band test. Require a full World load and recovery exercise before claiming World production sizing. Record daily storage, WAL, process RSS, processing latency and cross-run read latency with the release durability and digest settings. Explain trade-offs against [measured results](operational-day/days.csv).
5. Rehearse restore into an empty database, publish a runbook, replace stale handoff instructions and document the supported v1 schema. No automatic cutover, tag or production deployment.

**Exit** — A new operator can provision, ingest, inspect, verify, recover and prune using the release documentation without running spike code.

## Resume after compaction

Start with Phase 5. Read the [architecture](architecture.md), [handoff](handoff.md), [expected keys](../src/Weather.Ingest/DatasetDefinition.cs) and working tree status. Preserve the four input directories. Test verification, UTC audits, retention and restoration only in disposable databases.
