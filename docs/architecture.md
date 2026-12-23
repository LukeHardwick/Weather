# Weather ingest for contributors

Start with the [CLI guide](../README.md) for setup. To trace a write, open `Ingester.RunAsync` in `Ingester.cs`. For a read, start with `Verifier.cs`. Both files are in `src/Weather.Ingest`.

## Follow one forecast

The 18Z run on 2 December produces a pressure temperature file at T+6. Its **reference time** is when the model run started. Its **lead** is six hours. Its **valid time** is 00Z on 3 December, so the tiles belong to `tile_20261203`. For interval fields the valid time marks the end of the measurement window.

Each run supplies T+1 through T+6. Four runs at 00Z, 06Z, 12Z and 18Z therefore supply 01Z through the following midnight. For a calendar day starting at 00Z, include the previous 18Z run. See [time and lead windows](time-and-lead-window.md).

```mermaid
flowchart TD
    A[Local NetCDF files] --> P[InputPlanner]
    M[C# schedule] --> P
    P -->|validated plan| I[Ingester]
    I -->|pending files| F[FileProcessor]
    F --> R[NetCdfFieldReader]
    R -->|one slab| B[TileBuilder]
    B -->|encoded batch| T[TileStore]
    T -->|one transaction per field| D[(PostgreSQL)]
    P -->|verify selection| V[Verifier]
    A --> V
    D --> V
```

1. **Inspect the delivery.** The filename identifies the parameter, lead and valid time. The planner derives reference time and checks the expected filenames, NetCDF metadata and file stability. It hashes every selected file, including on replay. Deliver completed files atomically. The offline `audit-input` command stops here.
2. **Decide what to write.** A transaction-scoped advisory lock on a dedicated connection serialises ingests for the dataset and coverage. Reconcile interrupted runs, then check all selected revisions before starting new runs. Skip matching successful or superseded files. A changed digest needs explicit `--correct`. Register missing parameters from the validated NetCDF headers. Resolve parameter IDs by dataset and code because arrival order can change IDs.
3. **Prepare each field.** One file contains one field, including every vertical level. Small forecasts decode before acquiring a writer slot. Large World fields stream one horizontal band at a time to bound memory. Terrain waits for an ownership check before decoding. Await each batch write before disposing the input slab and encoded batch. Returning the slab early [increased World memory usage](handoff.md#world-buffer-lifetime).
4. **Publish atomically.** Under a field lock, check the owner, replace prior tiles if needed, COPY all bands, publish availability and record the file outcome. Commit these together. A newer forecast wins for the same coverage, parameter and valid time. Terrain has no valid-time key and keeps its first owner. Either owner can correct its own revision. A losing input records only a superseded outcome.
5. **Reconcile the run.** Each run has 305 expected filenames, even for subset loads. A failed durable outcome makes a run failed. Otherwise, successful and superseded outcomes must cover every expected key to complete it. Extra backfill keys cannot fill gaps. Maintenance happens after publication.

## What readers can trust

Use `field_availability` or `static_availability` to find the published owner. A complete run may have lost some fields to a newer forecast. A failed correction can leave an earlier successful field and a complete run intact. Check the CLI exit code and report for the outcome of the latest attempt.

Read availability and tiles together in a single statement or a repeatable-read transaction. The verifier selects the sample after filename planning and before opening NetCDF files. Use `--all` to inspect everything. It takes one snapshot per inspected field. It checks every expected band for tile count, owner, levels and payload length. When a forecast has been superseded, verify the newer source separately for a bitwise comparison. Repeated terrain is still compared against the stored values.

Each 32 × 32 tile contains all levels so a single row supplies a vertical profile. Each level stores a Float32 minimum, a power-of-two step and UInt16 offsets in low and high byte planes. If any level cannot reconstruct the source exactly, the whole tile uses Float32. Both paths normalise signed zero and preserve other bits, including NaN payloads. See the [storage guide](tile-storage-explained.md).

## If a worker stops

Replay the same immutable input. A field transaction either commits in full or rolls back. A lost commit acknowledgement requires a check under the field lock before repeating the transaction. A database error ends scheduling and exits 5. The caller replays the same immutable files. An uncertain commit remains unfinished in the report until that replay checks the durable digest. The next coverage writer reconciles interrupted runs from durable outcomes. See [recovery and exit codes](../README.md#recovery-and-exit-codes).

## Where to change behaviour

Source files live under `src/Weather.Core`, `src/Weather.Data` and `src/Weather.Ingest`. Test files live under `tests/Weather.Tests`.

| Change | Start here | Check |
|---|---|---|
| Parameter schedule or metadata | [Manifest](../src/Weather.Ingest/DatasetDefinition.cs), `DatasetDefinition.cs` | `InputContractTests.cs` and stored manifest compatibility |
| Subset leads or static fields | `NetCdfContract.cs`, `InputPlanner.cs` | `IngestPlanningTests.cs` |
| Coverage or tile dimensions | `CoverageConfiguration.cs`, `TileScheme.cs` | Review migration constraints and packed layout before changing dimensions |
| Encoding | `TileBuilder.cs`, `TileCodec.cs` | `TileCodecTests.cs` and real source verification |
| Concurrency and memory | `IngestSummary.cs`, `FileProcessor.cs` | Four-start benchmark and World smoke test |
| Schema and field ownership | `Weather.Data/Configurations/`, `TileStore.cs` | `DatabaseTests.cs`, `scripts/test-recovery.py` |
| Commands and reporting | `Program.cs`, `ExitCode.cs` | Exit precedence and replay reports |
| Source verification | `Verifier.cs` | Full fixture and superseded World last-band tests |
