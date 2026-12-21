# Weather ingest handoff

**Phases 0–4.5 complete.** New contributors should start with the [architecture guide](architecture.md). Continue with [Phase 5](ingest-productisation.md) for verification, retention and operations. See the [CLI guide](../README.md#input-contract) for operational, subset, correction and audit commands.

## Baseline and ownership

Check `git status --short --untracked-files=all` before editing. Preserve local work and the four ignored NetCDF deliveries. Keep local tool state in `.local/` and `Library/` out of Git. The Phase 4.5 implementation uses six projects in `Weather.slnx` and one Development CLI profile. Both read harnesses, the separate benchmark schema and migrations, comparison implementations and junior SQL are retired. See the [historical reports](archive/README.md).

Keep manual local file delivery, the Core/Data/Ingest boundaries, one writer and banded World reads. The CLI uses Generic Host configuration. Use EF Core migrations and reserve custom SQL for PostgreSQL features such as partitioning, LZ4 and partition creation. Deploy the single `InitialProduction` migration separately to an empty database. Use fresh disposable databases for development and testing. Never reset an existing database. Keep measurements in this directory.

## Four-drop inventory

Inspected NetCDF headers from 2 December 2026. The 00Z directory contains 1,259 files, including 954 outside this selection. The other three contain 305 each. All four have the same 305 distinct operational keys and identical per-code metadata. The selection totals 31,422,783,726 bytes. The manifest fixes the schedule independently of future input directories.

- Each filename is `{valid UTC}-PT{lead hours:0000}H00M-{code}.nc` under the reference UTC directory. Both timestamps use `yyyyMMddTHHmmZ`. Each reference hour 00, 06, 12 and 18 contributes 50 dynamic fields hourly for leads 1–6. UV downward flux and three-hour maximum 10 m gust add two at leads 3 and 6. Terrain appears at lead 0. See the [time model](time-and-lead-window.md).
- All 1,220 reference and valid times matched filename-derived Unix seconds. Forecast periods matched lead seconds. Both time and period bounds were absent on 996 files. They ended at the stated valid time and lead on 216 one-hour and eight three-hour intervals.
- All main variables are float32 with trailing dimensions 1,920 × 2,560. The manifest records exact shapes, names, units, cell methods, scalar coordinates and ordered vertical arrays. Only cloud amount below 1,000 ft declared a NaN fill value. The CLI validates these against the embedded manifest and checks the latitude and longitude centres against the Core grid.
- The 24 hours cover 01Z through the following midnight. Identify parameters by dataset and code. Database IDs can vary with arrival order. Keep the whole-tile fallback and verify stored +0 against either sign of source zero.

## Phase 1 verification

The pre-cleanup Release baseline passed 41 tests after migration. A clean source copy passed the Release build and 42 tests including eight on temporary PostgreSQL 17.12. The [four-start smoke run](operational-day/phase1.csv) loaded 97,280 dynamic and 80 static tiles including 48 fallbacks. Two 24-hour point series matched NetCDF. See the [README](../README.md) for commands and the [historical day](operational-day/README.md) for prior full verification and replay results.

## Phase 2 implementation

`InputPlanner` produces immutable expected and selected keys for each dataset, coverage and reference time. It checks key membership before opening files. `NetCdfContract` checks the observed HDF5 superblock profile, declared length, variable, grid, vertical coordinates, units, missing values and time metadata. The CLI reports unsupported or absent metadata and refuses validation failures. Each file is hashed in full, including on retries. Use completed immutable deliveries. Stable size and timestamps help detect changes. Producers must still deliver completed files atomically.

Within a run, a validated canonical filename encodes the parameter and lead. The coverage lock protects comparisons against committed SHA-256 revisions before writes. Matching outcomes skip, changed or unknown digests require `--correct`, and failed replacements retain the earlier successful outcome. Both `ok` and `superseded` are durable outcomes for completeness. Backfill keys cannot substitute for missing expected keys. `partial` is a successful subset with incomplete operational coverage. Run status still describes processing. See Phase 3 for publication rules.

A clean source build and publish passed. All 48 tests passed, including eight on disposable PG17.12. A same-length edit to a scratch NetCDF file was rejected until explicitly accepted. One-file retries stayed partial and wrote nothing. Loading all four real drops then replaying produced four complete runs and zero replay writes. All 1,220 outcomes had digests, including three superseded terrain files. All 24 hourly checks passed. Full verification matched 622,919,680 source values including repeated terrain.

[Two four-start trials](operational-day/phase2.csv) measured 20.90 s and 23.50 s from the original source directories. Metadata validation took 3.30 s and 3.32 s. SHA-256 over 31.42 GB took 9.05 s and 9.27 s, including file reads and stability checks. Tile relations used 432.77 MiB and 433.09 MiB. Both trials stored 97,360 tiles with 48 fallbacks. These are local runs with warm filesystem caches and no forced checkpoints. The earlier Phase 1 trial used staged clones and omitted the new preflight. Treat these as observations rather than a controlled comparison.

## Phase 3 implementation

The [production schema](../README.md#schema-and-publication) publishes one field per transaction. The coverage lock protects winner selection. COPY, availability and the successful outcome commit together. Superseded inputs only update processing outcomes. A run and its 305 expected filenames are created together. A retry checks the stored set against the embedded definition before writes. The verifier reads a repeatable snapshot per field across all bands.

Release build and publish passed. All 52 tests passed including 12 against disposable PostgreSQL 17.12. EF reported no pending model changes. A blank database applied `20261221132455_InitialProduction` once and a second update applied nothing. The CLI refused a blank database and an isolated recreation of the six-migration spike with exit 4. Spike dumps matched before and after ignoring random dump delimiters. Tests cover unknown history, seed rows, key order, dataset ownership, concurrent partition creation, LZ4, invalid payloads and rollback on invalid publication metadata.

A one-file subset recorded 305 expectations, one outcome and one publication. The four real runs completed with 1,220 matched expectations and outcomes. The 1,216 forecast fields included 992 instantaneous, 216 one-hour and eight three-hour intervals. One static field retained ownership. All 24 hourly checks passed with 97,280 dynamic tiles, 80 static tiles and 48 raw fallbacks. Full verification matched 622,919,680 source values including repeated terrain. Replay wrote zero files.

## Phase 4 implementation

See the [recovery contract](../README.md#recovery-and-exit-codes) and process tests in `scripts/test-recovery.py`. InputPlanner plans immutable inputs. Ingester owns coverage coordination and run reconciliation. FileProcessor handles single-band and streamed fields. TileStore serialises field attempts, retries transient transaction failures and checks ownership and durable outcomes after an uncertain commit. The CLI requests synchronous commits for metadata and field writes. Reconcile from durable outcomes after acquiring the coverage lock. Preserve the published field on failed corrections. The attempt error is independent of run status.

Release build and publish passed. All 54 tests passed including 12 on PG17.12. The recovery suite used real subset files. It killed CLI workers during COPY, after the first commit while the next COPY was blocked, and before finalisation committed. The database barrier aborts the blocked statement if the backend survives the client. Replay skipped both committed fields. SIGTERM returned 130 with no failed files. Competing CLI processes wrote the same field once, a serialization failure retried once, and a late older run was superseded. A deliberately rejected correction retained the old digest and tiles. A subsequent approved correction succeeded. A separate forced partition rename caused maintenance exit 8 with the successful field still reported. Missing input and database failure returned 6 and 5. A sentinel password was absent from the failure log.

[Four-start measurements](operational-day/phase4.csv) used disposable schemas, the four real MissionLand drops, warm local caches and no forced checkpoints. The Phase 3 build took 21.697 s. Changing only synchronous_commit from off to on took 22.485 s (+0.789 s). The final Phase 4 build took 21.849 s and used 432.76 MiB for tile relations. Peak process RSS across those four starts was 592.22 MiB. Each variant ran once. These observations do not establish a stable performance difference. All three stored 97,360 tiles with 48 fallbacks and passed two 24-hour point reads.

A separate combined ingest resumed one previously committed subset file. All 24 hourly checks passed. Verification matched 622,919,680 source values in 1,220 files. One World pressure temperature field at 07Z from 06Z used 4,800 tiles, matched 181,862,400 values and peaked at 368.48 MiB RSS. This is a banded smoke test, not a World day benchmark. The process tests do not simulate server power loss or a lost network acknowledgement during COMMIT.

See the [source size comparison](source-size.md) for the pre-refactor baselines.

## Phase 4.5 implementation

Follow [one forecast](architecture.md) for the code path and change locations. FieldDefinition owns static classification, level count and supported leads. Register missing parameters directly from the validated manifest. Keep `RunStatus`, `FileOutcome` and `ExitCode` aligned with persisted strings and CLI behaviour. An attempted correction can fail while the durable run remains complete.

Ingester checks all revisions under the coverage lock before starting runs. Each pending file carries a validated revision. Small forecasts decode before the writer limit. Terrain and streamed World fields decode on demand inside the field transaction. `StreamBatchesAsync` must support a fresh iteration on retry. TileStore checks the same owner rule after a lost commit acknowledgement and before a new write.

The verifier checks the publication and every expected band in a repeatable-read snapshot. Superseded forecasts get shape, ownership and completeness checks across all bands. Compare values against the winning forecast by selecting its source. The process suite exercises two World forecasts valid at 07Z, then changes ownership and removes a tile at (59, 79) in the last band. Both cases must return 3. These checks run only inside the generated test schema.

Release build and publish succeeded. The 64 tests passed including 12 against disposable PG17.12. EF reported no pending model changes. Process termination, cancellation, retry, concurrent writers, late forecasts, correction rollback and last-band corruption tests passed. All 1,220 files matched 622,919,680 source values including repeated terrain. All 24 hourly SQL checks passed. Replay skipped all 1,220 files with zero writes. The separate World 06Z T+1 pressure temperature smoke test verified 181,862,400 values in 4,800 tiles. The [source count](source-size.md#phase-45) increased by 108 production lines. The extracted methods and named rules add declarations while keeping the coordination path shorter. No new packages, schema or tile format changes.

### Benchmark method

A freshly built Phase 4 CLI was saved before editing. All three builds used the same Release benchmark harness, source directories, machine and disposable PG17.12 cluster. Each trial loaded a fresh schema with four separate processes, then checked two 24-hour point series against NetCDF. The first six trials compared the saved Phase 4 build (`before`) and the initial refactor (`after`) in the order `before1`, `after1`, `after2`, `before2`, `before3`, `after3`. After measuring World memory use, we restored the slab lifetime and repeated three MissionLand trials with that final build (`final`). Compare `before` with `final`. The initial refactor is included for reproducibility. The source files had been read during full-day verification and replay. No forced checkpoints or cache flushes were used. See [per-start data](operational-day/phase4.5.csv) and [day totals](operational-day/phase4.5-days.csv). Elapsed time sums the four CLI starts. Peak RSS takes their maximum. Disk includes the dynamic tile partitions and static tile relation with indexes and TOAST.

| MissionLand median over three days per build | Phase 4 | Phase 4.5 |
|---|---:|---:|
| Four CLI starts, seconds | 21.497 | 21.831 |
| Day peak RSS, MiB | 706.91 | 512.02 |
| Tile relations, MiB | 432.84 | 432.86 |
| Temperature at 850 hPa, 24-hour series/s | 440.0 | 463.1 |
| Cloud below 1,000 ft, 24-hour series/s | 6,920.7 | 6,436.6 |

Each trial used the same 31,422,783,726 source bytes and produced 97,360 tiles, 48 Float32 fallbacks and 1,250,310,400 payload bytes. All point series matched source. The final median was 0.335 s higher (+1.6%) than the fresh Phase 4 baseline and close to the original single 21.849 s observation. Elapsed times ranged from 21.180 to 21.893 s before and 21.829 to 22.052 s on the final build. The small sample and trial order limit conclusions. Peak RSS varied from 527 to 753 MiB before and 477 to 700 MiB on the final build. The live buffer budget excludes pool retention and runtime overhead. These trials support similar performance and do not establish a memory improvement.

### World buffer lifetime

The [single-field trials](operational-day/phase4.5-world.csv) used fresh schemas and the real 06Z T+1 pressure temperature file. Returning the pooled input slab before awaiting the band write raised median peak RSS from 369.08 to 509.00 MiB. Keep both the slab and encoded batch alive through the awaited COPY so the continuation can reuse the buffers. Three final trials had a median of 369.16 MiB and 4.07 s against 369.08 MiB and 4.20 s for Phase 4. All nine runs wrote 4,800 tiles with identical payload sizes. One final run was verified bit-for-bit. These results cover one field, leaving full World capacity planning open.

### Optional .NET follow-ups

An isolated .NET 10 check loaded the real manifest using a copy of `JsonSerializerOptions.Strict` with camel-case names and case-insensitive matching (the missing-value entry uses `Name`). This rejected unknown and duplicate properties accepted by the current Web deserializer. The product still uses Web options. If adopting strict mode, add permanent negative tests and keep the existing dataset version and grid checks. The planned explicit UTC cutoff needs no clock abstraction. Consider `TimeProvider` if the CLI starts calculating a cutoff from the current time.

### Next work

Continue at Phase 5. Keep the last-band regression, add explicit deterministic full verification and an audit for unexpected coordinates outside the coverage. Design UTC retention across all coverages with preview, writer coordination and explicit restore. Keep input files immutable and separate from database retention. No prune command exists yet.
