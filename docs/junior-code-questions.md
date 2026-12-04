# Questions for the first import's code

**Update, 4 December 2026:** [`JuniorSchema.sql`](../JuniorSchema.sql) has since been reviewed and answers the schema-structure questions below (Q6, Q8, Q9, Q11–Q13). See **[junior-import-findings.md](junior-import-findings.md)** for the consolidated findings and the shorter list of remaining consumer questions.

**Update, 3 December 2026:** our tiles now store exact float32 values (1,008 MB per MissionLand day, was 676 MB with 16-bit codes). That doesn't change these questions or the replica numbers below. Where the work stands: [handoff.md](handoff.md).

These are for going through the earlier import code. Answers in words are enough; no code needs to be pasted.

**Already known:** the main table has a 4-column composite primary key using the actual latitude and longitude values as `real`, not lookup ids. Other values are stored as `real` too.

## What we can already explain, and what we can't

We replayed that pipeline on 1,728,000 rows (the area rounded out to whole tiles; the exact MissionLand box is 1,577,650 rows): MissionLand, 10 m wind speed and direction, T+0 to T+24. It used a similar table layout (latitude and longitude lookup tables, key latitude+longitude+time as smallint ids, foreign keys) and read every file as a whole-world variable.

| | Measured here | Reported |
|---|---|---|
| EF Core, one DbContext | 52 s, **3.0 GB peak**, 152 MB in PostgreSQL | 11 min, **~30 GB**, 330 MB |
| Binary COPY + staging tables | 14 s, **0.25 GB peak** | **~5 GB** |

330 MB is about 2.2× our row volume. EF Core memory grows with rows, so that predicts about 6–7 GB peak, not 30 GB, and about 2 minutes, not 11. The binary path at 5 GB is 20× ours.

So something else is using memory and time. The questions are ranked by how likely they are to find it.

## Top 10

1. **What exactly was loaded for the 330 MB / 11 minutes?** Which parameters, levels and lead times, how big an area, and how many rows ended up in each table?
   *This lets us compare per row instead of guessing at scale.*
2. **How was "30 GB" and "5 GB" measured?** In Task Manager, dotnet-counters, docker stats or something else? Was it the .NET process alone, or the whole machine with PostgreSQL included?
   *PostgreSQL sorting, staging and WAL can easily account for gigabytes that are not the app's.*
3. **Which netCDF-C read call do the bindings use: `nc_get_var_float` (the whole variable) or `nc_get_vara_float` (with start and count)?** If it's `vara`, what start and count do they pass?
   *A 37-level variable is 730 MB as float32 when read whole, and 2× that as double.*
4. **What happens to the arrays after a read?** Are all files read into a list first and inserted afterwards, or processed one at a time? Is native memory freed? Look for `Marshal.AllocHGlobal` without a matching free, and pinned `GCHandle`s that are never released.
   *A native memory leak would show as RAM growth that GC counters don't explain.*
5. **In the EF Core path, where is `SaveChanges` called, and how many DbContexts are created?** Once at the end, per file, or per row? Is `AutoDetectChangesEnabled` changed? Is there a `ChangeTracker.Clear()` or a new context per batch?
   *One context for everything keeps every entity tracked, and calling SaveChanges per row multiplies round trips.*
6. **What is the 4th key column, and what are the latitude and longitude tables for if the key holds the real values?** Are they joined on the `real` values? Are rows looked up per row, e.g. `context.Latitudes.First(l => l.Value == lat)`? Do entities have navigation properties to Latitude/Longitude objects?
   *A per-row query or millions of tracked related objects would explain the 11 minutes and much of the memory.*
   - **Float equality is fragile.** Where does a lat/lon value used in a query or join come from: the file's float32 coordinate, computed in C# as a double (e.g. `lat0 + i * dlat`), or typed by a user?
   - `real` 43.1 is stored as 43.09999847…. Compared with a C# `double` 43.1 parameter, PostgreSQL promotes the column to double, and the row does **not** match.
   - Values computed a different way may also differ in the last bit.
   - *Silent "no data" or duplicate rows are both possible.*
7. **Does the binary path build every row in memory before COPY?** For example a `List<T>` of all rows, a `DataTable`, or a big string or `StringBuilder` for CSV.
   *COPY can stream. Building everything first would explain 5 GB.*
8. **What are the staging tables, and how is data moved into the final table?** Their column types (text, numeric, double?), how many there are, and how they're joined. One `INSERT … SELECT`, one per file, `ON CONFLICT` upserts, `MERGE`, or row-by-row?
9. **What constraints, indexes and triggers are on the final tables, and are any on the staging tables?** Unique constraints, check constraints, extra indexes on lat/lon/time, triggers.
   *Each one is checked per row, and indexes on staging tables are pure overhead.*
10. **What does the filename `if`/`switch` cover?** Which branches exist, and what differs between them: variable name, dimensions, unit conversions, wind pairing, accumulations? What happens to a file that matches no branch?
    *Silent skips mean data is missing without any error. Branches that each read differently can also hide the memory problem in one of them.*

## Next most useful

11. **Data types in the final table:** `double precision` or `numeric` for values, and `timestamp` or `timestamptz` for time.
    *`numeric` is several times larger and slower than `real`.*
12. **How are pressure and height levels stored?** As a column in the key, one table per level type, or one column per level?
13. **Is the main table wide or tall?** That is, one column per parameter, or one row per parameter? With wide tables, a later parameter means `UPDATE`s on existing rows. Those updates cause table bloat, which would add to the 330 MB.
14. **Is the whole import one transaction?** One huge transaction keeps every row's locks and WAL until commit.
15. **Are lead and valid times taken from the filename or from the file's own variables** (`time`, `forecast_period`, `forecast_reference_time`)? For accumulations, which end of the period is used?
16. **Are there EF Core extensions or settings involved?** For example EFCore.BulkExtensions, `UseQueryTrackingBehavior`, batch size, or logging at Information level (writing every SQL command to the console slows EF Core noticeably).
17. **Which .NET, EF Core and Npgsql versions are used, and which build was measured: Debug or Release?**
18. **Why latitude and longitude lookup tables?** Did a consumer, such as the simulation or a GIS tool, need them? If so, that requirement must survive any redesign.
19. **What queries do consumers run against the data?** A point at a time, a time series at a point, or an area at a time?
    *The storage layout should fit the read pattern.*
20. **How is NaN or missing data handled,** for example cloud fields with `_FillValue = NaN`? Is it skipped, stored as NULL, or stored as NaN?
