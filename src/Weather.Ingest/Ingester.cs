using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Weather.Core;
using Weather.Data;

namespace Weather.Ingest;

/// <summary>One time block (fixed lead-time window) of one parameter.</summary>
internal sealed record WorkItem(string ParameterCode, int Block, List<MetOfficeFileName> Leads);

public sealed record IngestSummary(
    string Run, int Concurrency, int Files, int Blocks, int FailedBlocks, long SourceBytes, double WallSeconds,
    long ReadMsTotal, long EncodeMsTotal, long DbMsTotal, long FreezeMs, int Tiles, long TileBytes, string Status);

/// <summary>Loads local Met Office NetCDF files into the tile table, one run (reference time) at a time.</summary>
public sealed partial class Ingester(
    IDbContextFactory<WeatherDbContext> dbFactory,
    NpgsqlDataSource dataSource,
    IOptions<IngestOptions> options,
    ILogger<Ingester> logger)
{
    private const int MaxDbWriters = 4;
    private readonly IngestOptions _options = options.Value;

    public async Task<List<IngestSummary>> RunAsync(string inputDir, CancellationToken ct = default)
    {
        var files = FilterFiles(
            Directory.EnumerateFiles(inputDir, "*.nc", SearchOption.AllDirectories)
                .Select(MetOfficeFileName.TryParse)
                .OfType<MetOfficeFileName>(),
            _options).ToList();
        if (files.Count == 0)
        {
            throw new InvalidOperationException($"No Met Office .nc files found in {inputDir}");
        }

        // Recursive scan: duplicate copies of the same run/parameter/lead (e.g. in a retry/ subfolder)
        // would double tile sizes (review item B5). Refuse before changing anything.
        var duplicates = FindDuplicates(files);
        if (duplicates.Count > 0)
        {
            throw new InvalidOperationException(DescribeDuplicates(duplicates));
        }

        var summaries = new List<IngestSummary>();
        foreach (var run in files.GroupBy(f => f.ReferenceTime).OrderBy(g => g.Key))
        {
            summaries.Add(await IngestRunAsync(run.Key, [.. run], ct));
        }

        return summaries;
    }

    /// <summary>Applies the configured MaxLeadHours and Parameters filters (shared by ingest and verify; review item B6).</summary>
    internal static IEnumerable<MetOfficeFileName> FilterFiles(IEnumerable<MetOfficeFileName> files, IngestOptions options)
    {
        var requested = options.Parameters.Count > 0 ? options.Parameters : null;
        var maxLeadMinutes = options.MaxLeadHours * 60;
        return files
            .Where(f => maxLeadMinutes is null || f.LeadMinutes <= maxLeadMinutes)
            .Where(f => requested is null || requested.Contains(f.ParameterCode));
    }

    /// <summary>Groups of files that represent the same run, parameter and lead time (review item B5).</summary>
    internal static List<List<MetOfficeFileName>> FindDuplicates(IEnumerable<MetOfficeFileName> files) =>
    [
        .. files
            .GroupBy(f => (f.ReferenceTime, f.ParameterCode, f.LeadMinutes))
            .Where(g => g.Count() > 1)
            .OrderBy(g => g.Key.ReferenceTime)
            .ThenBy(g => g.Key.ParameterCode, StringComparer.Ordinal)
            .ThenBy(g => g.Key.LeadMinutes)
            .Select(g => g.OrderBy(f => f.Path, StringComparer.Ordinal).ToList())
    ];

    internal static string DescribeDuplicates(List<List<MetOfficeFileName>> duplicates)
    {
        const int Shown = 10;
        var lines = duplicates.Take(Shown).Select(g =>
            $"  {Path.GetFileName(g[0].Path)} ({g.Count} copies): {string.Join(", ", g.Select(f => f.Path))}");
        var more = duplicates.Count > Shown ? $"{Environment.NewLine}  ... and {duplicates.Count - Shown} more duplicate(s)" : "";
        return $"Found {duplicates.Count} duplicate file(s) in the input folder. Nothing was changed. " +
            $"Remove the duplicate copies before ingesting:{Environment.NewLine}" +
            string.Join(Environment.NewLine, lines) + more;
    }

    private async Task<IngestSummary> IngestRunAsync(DateTime referenceTime, List<MetOfficeFileName> files, CancellationToken ct)
    {
        var wall = Stopwatch.StartNew();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var layout = await CoverageLayout.LoadAsync(db, _options.Coverage, ct);
        var (dataset, coverage, scheme, range) = (layout.Dataset, layout.Coverage, layout.Scheme, layout.Range);
        var sizes = files.ToDictionary(f => f.Path, f => new FileInfo(f.Path).Length);
        var runName = MetOfficeFileName.FormatTime(referenceTime);
        var sourceBytes = sizes.Values.Sum();
        LogRunStart(runName, coverage.Name, range.Rows, range.Cols, layout.TilesPerField, files.Count, sourceBytes / 1e9);

        // Files already loaded for this run are skipped, so a re-run or resume only does what is missing.
        // Blocks are fixed lead-time windows, and a block is rebuilt whole from this input, so a block that is only
        // partly in this input would lose its other files' tiles (review item B1). Refuse before changing anything.
        var run = await db.ModelRuns.SingleOrDefaultAsync(r => r.DatasetId == dataset.Id && r.ReferenceTime == referenceTime && r.CoverageId == coverage.Id, ct);
        var done = run is null
            ? []
            : (await db.IngestedFiles.Where(f => f.RunId == run.Id && f.Status == "ok").Select(f => f.FileName).ToListAsync(ct)).ToHashSet();
        var allWork = BuildWorkItems(files, scheme);

        var partlyLoaded = PartlyLoadedBlocks(allWork, done, scheme);
        if (partlyLoaded.Count > 0)
        {
            throw new InvalidOperationException(DescribePartlyLoaded(runName, partlyLoaded));
        }

        var work = allWork
            .Where(w => !w.Leads.All(f => done.Contains(Path.GetFileName(f.Path))))
            .OrderByDescending(w => w.Leads.Sum(f => sizes[f.Path])) // big multi-level blocks first
            .ToList();

        var concurrency = _options.EffectiveConcurrency;

        // If every file in this input is already loaded, do not flip a complete run back to
        // "loading" or overwrite CompletedAt.
        if (run is not null && work.Count == 0)
        {
            if (run.Status != "complete")
            {
                var remainingFailed = await db.IngestedFiles.AnyAsync(f => f.RunId == run.Id && f.Status != "ok", ct);
                var status = DetermineRunStatus(0, remainingFailed);
                if (run.Status != status)
                {
                    run.Status = status;
                    if (status == "complete")
                    {
                        run.CompletedAt = DateTime.UtcNow;
                    }

                    await db.SaveChangesAsync(ct);
                }
            }

            LogBlocksPlanned(0, done.Count);
            var noop = new IngestSummary(
                runName, concurrency, files.Count, 0, 0, sourceBytes, wall.Elapsed.TotalSeconds,
                0, 0, 0, 0, 0, 0, run.Status);
            LogRunDone(noop);
            return noop;
        }

        // Register (or reuse) the run and make sure its partition exists.
        var maxLead = files.Max(f => f.LeadHours);
        if (run is null)
        {
            run = new ModelRun { DatasetId = dataset.Id, ReferenceTime = referenceTime, CoverageId = coverage.Id, Status = "loading", MaxLeadHours = maxLead, StartedAt = DateTime.UtcNow };
            db.ModelRuns.Add(run);
        }
        else
        {
            run.Status = "loading";
            run.MaxLeadHours = Math.Max(run.MaxLeadHours, maxLead);
        }

        await db.SaveChangesAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT ensure_tile_partition({referenceTime})", ct);

        LogBlocksPlanned(work.Count, done.Count);
        var parameterIds = await RegisterParametersAsync(db, dataset.Id, work, ct);

        // Up to `concurrency` blocks at once; file reads across all blocks are capped at `concurrency` too,
        // and database writes are capped at `MaxDbWriters` (review item P8) to avoid PostgreSQL writer contention.
        using var reads = new SemaphoreSlim(concurrency);
        using var dbWriters = new SemaphoreSlim(Math.Min(MaxDbWriters, concurrency));
        var metrics = new ConcurrentBag<BlockMetric>();
        var completed = 0;
        var failures = 0;
        await Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct }, async (item, token) =>
        {
            var dbTime = new Stopwatch();
            try
            {
                var m = await ProcessBlockAsync(item, run, parameterIds, range, scheme, sizes, reads, dbWriters, dbTime, token);
                metrics.Add(m);
                var blockDone = Interlocked.Increment(ref completed);
                LogBlockDone(blockDone, work.Count, item.ParameterCode, item.Block, m.Files, m.ReadMs, m.EncodeMs, m.DbMs, m.Tiles);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                dbTime.Stop();
                Interlocked.Increment(ref failures);
                LogBlockFailed(ex, item.ParameterCode, item.Block, dbTime.ElapsedMilliseconds);
                await RecordFailureAsync(run.Id, item, sizes, ex.Message);
            }
        });

        // Only a fully loaded run with no remaining failed files is marked complete (review item C5).
        var hasRemainingFailed = failures > 0
            || await db.IngestedFiles.AnyAsync(f => f.RunId == run.Id && f.Status != "ok", ct);
        run.Status = DetermineRunStatus(failures, hasRemainingFailed);
        run.CompletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        wall.Stop();

        // Freeze and analyse straight after load, before a checkpoint can turn pages into full-page images (review item D7).
        // Reported separately in FreezeMs so WallSeconds measures load time only.
        long freezeMs = 0;
        if (_options.FreezeAfterLoad && work.Count > 0 && run.Status == "complete")
        {
            freezeMs = await FreezePartitionAsync(referenceTime, ct);
        }

        var summary = new IngestSummary(
            runName, concurrency, files.Count, work.Count, failures, sourceBytes, wall.Elapsed.TotalSeconds,
            metrics.Sum(b => (long)b.ReadMs), metrics.Sum(b => (long)b.EncodeMs), metrics.Sum(b => (long)b.DbMs),
            freezeMs, metrics.Sum(b => b.Tiles), metrics.Sum(b => b.TileBytes), run.Status);
        LogRunDone(summary);
        return summary;
    }

    internal static string PartitionNameFor(DateTime referenceTime)
    {
        var utc = referenceTime.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(referenceTime, DateTimeKind.Utc)
            : referenceTime.ToUniversalTime();
        return string.Create(CultureInfo.InvariantCulture, $"tile_{utc:yyyyMMdd}");
    }

    internal async Task<long> FreezePartitionAsync(DateTime referenceTime, CancellationToken ct)
    {
        var partition = PartitionNameFor(referenceTime);
        var sw = Stopwatch.StartNew();
        try
        {
            await using var conn = await dataSource.OpenConnectionAsync(ct);
            await using var cmd = new NpgsqlCommand($"VACUUM (FREEZE, ANALYZE) {partition}", conn)
            {
                CommandTimeout = 0, // large partitions (e.g. World) can exceed the 300 s default timeout
            };
            await cmd.ExecuteNonQueryAsync(ct);
            sw.Stop();
            LogPartitionFrozen(partition, sw.ElapsedMilliseconds);
            return sw.ElapsedMilliseconds;
        }
        catch (NpgsqlException ex)
        {
            // The run is already committed and marked complete; don't abort summary output or remaining runs.
            LogPartitionFreezeFailed(ex, partition);
            return 0;
        }
    }

    internal static string DetermineRunStatus(int failedBlocks, bool hasRemainingFailedFiles) =>
        failedBlocks == 0 && !hasRemainingFailedFiles ? "complete" : "failed";

    /// <summary>
    /// Groups files into work items: one per parameter per time block, where the block is a fixed lead-time window
    /// (<see cref="TileScheme.BlockOf"/>).
    /// </summary>
    internal static List<WorkItem> BuildWorkItems(IEnumerable<MetOfficeFileName> files, TileScheme scheme) =>
    [
        .. files
            .GroupBy(k => k.ParameterCode)
            .SelectMany(g => g
                .OrderBy(k => k.LeadMinutes)
                .GroupBy(k => scheme.BlockOf(k.LeadMinutes))
                .Select(b => new WorkItem(g.Key, b.Key, [.. b])))
    ];

    /// <summary>
    /// Work items whose block already has loaded files (<paramref name="loaded"/>, file names) that this input
    /// doesn't include, with those file names. Loading such a block would replace its tiles with this input's
    /// files only, and delete the others' data while their files stay marked as loaded.
    /// </summary>
    internal static List<(WorkItem Item, List<string> MissingFiles)> PartlyLoadedBlocks(
        IEnumerable<WorkItem> work, IReadOnlySet<string> loaded, TileScheme scheme)
    {
        var loadedByBlock = loaded
            .Select(MetOfficeFileName.TryParse).OfType<MetOfficeFileName>()
            .ToLookup(f => (f.ParameterCode, Block: scheme.BlockOf(f.LeadMinutes)), f => f.Path);
        var result = new List<(WorkItem, List<string>)>();
        foreach (var item in work)
        {
            var inInput = item.Leads.Select(f => Path.GetFileName(f.Path)).ToHashSet();
            var missing = loadedByBlock[(item.ParameterCode, item.Block)]
                .Where(name => !inInput.Contains(name))
                .Order(StringComparer.Ordinal)
                .ToList();
            if (missing.Count > 0)
            {
                result.Add((item, missing));
            }
        }

        return result;
    }

    private static string DescribePartlyLoaded(string runName, List<(WorkItem Item, List<string> MissingFiles)> blocks)
    {
        const int Shown = 10;
        var lines = blocks.Take(Shown).Select(b =>
            $"  {b.Item.ParameterCode} block {b.Item.Block}: {b.MissingFiles.Count} loaded file(s) not in this input, e.g. {b.MissingFiles[0]}");
        var more = blocks.Count > Shown ? $"{Environment.NewLine}  ... and {blocks.Count - Shown} more block(s)" : "";
        return $"Run {runName}: {blocks.Count} block(s) are already partly loaded from files that are not in this input. " +
            "A block is rebuilt whole from the input, so loading it would delete those files' data. Nothing was changed. " +
            $"Ingest a folder that holds every file of these blocks (with the same --max-lead and --params):{Environment.NewLine}" +
            string.Join(Environment.NewLine, lines) + more;
    }

    /// <summary>
    /// Adds a parameter row for every parameter code that has none yet, from the metadata of one of its files,
    /// before any block runs; blocks then only read the returned map. Another ingest may add the same code at the
    /// same time (review item B2), so rows go in with ON CONFLICT DO NOTHING and the ids are read back afterwards.
    /// </summary>
    private static async Task<Dictionary<string, short>> RegisterParametersAsync(WeatherDbContext db, short datasetId, List<WorkItem> work, CancellationToken ct)
    {
        var known = await LoadParameterIdsAsync(db, datasetId, ct);
        var missing = false;
        foreach (var item in work.DistinctBy(w => w.ParameterCode).Where(w => !known.ContainsKey(w.ParameterCode)))
        {
            var info = NetCdfFieldReader.ReadInfo(item.Leads[0].Path);
            var (standardName, levelType, levels) = (info.StandardName ?? info.LongName, info.LevelType.ToDbName(), info.Levels);
            missing = true;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO parameter (dataset_id, code, variable_name, standard_name, units, cell_methods, level_type, levels)
                VALUES ({datasetId}, {item.ParameterCode}, {info.VariableName}, {standardName}, {info.Units}, {info.CellMethods}, {levelType}, {levels})
                ON CONFLICT (dataset_id, code) DO NOTHING
                """, ct);
        }

        // Read back even when every insert was skipped: then another ingest added the rows, with its own ids.
        return missing ? await LoadParameterIdsAsync(db, datasetId, ct) : known;
    }

    private static Task<Dictionary<string, short>> LoadParameterIdsAsync(WeatherDbContext db, short datasetId, CancellationToken ct) =>
        db.Parameters.Where(p => p.DatasetId == datasetId).ToDictionaryAsync(p => p.Code, p => p.Id, ct);

    /// <summary>
    /// Encoded tiles for one block, holding only pooled byte buffers so raw NetCDF float slabs can be returned
    /// to <see cref="System.Buffers.ArrayPool{T}.Shared"/> before any database I/O starts (review items P2 and P9).
    /// </summary>
    internal sealed record EncodedBlock(
        short ParameterId,
        TileBatch Batch,
        int ReadElapsedMs,
        int EncodeElapsedMs) : IDisposable
    {
        public int TileCount => Batch.Count;
        public long TileBytes => Batch.TotalDataBytes;

        public void Dispose() => Batch.Dispose();
    }

    private async Task<BlockMetric> ProcessBlockAsync(WorkItem item, ModelRun run, Dictionary<string, short> parameterIds,
        CellRange range, TileScheme scheme, Dictionary<string, long> sizes, SemaphoreSlim reads, SemaphoreSlim dbWriters, Stopwatch dbTime, CancellationToken ct)
    {
        // Keep reading and encoding in their own method so raw float slabs cannot stay rooted on this async
        // state machine across the database awaits (review item P9).
        using var encoded = await ReadAndEncodeBlockAsync(item, parameterIds, range, scheme, reads, ct);
        var tileCount = encoded.TileCount;
        var tileBytes = encoded.TileBytes;

        // Replace this block's tiles and record its files in one transaction, bounded by the DB writer cap.
        await dbWriters.WaitAsync(ct);
        try
        {
            dbTime.Start();
            await using (var conn = await dataSource.OpenConnectionAsync(ct))
            {
                await using var tx = await conn.BeginTransactionAsync(ct);

                // Safe to skip the WAL flush at commit: a block lost in a crash is not marked "ok", so the next run redoes it.
                await using (var noSync = new NpgsqlCommand("SET LOCAL synchronous_commit = off", conn, tx))
                {
                    await noSync.ExecuteNonQueryAsync(ct);
                }

                await using (var del = new NpgsqlCommand(
                    "DELETE FROM tile WHERE reference_time = $1 AND run_id = $2 AND block = $3 AND parameter_id = $4", conn, tx))
                {
                    del.Parameters.AddWithValue(run.ReferenceTime);
                    del.Parameters.AddWithValue(run.Id);
                    del.Parameters.AddWithValue((short)item.Block);
                    del.Parameters.AddWithValue(encoded.ParameterId);
                    await del.ExecuteNonQueryAsync(ct);
                }

                await TileCopyWriter.CopyAsync(conn, "tile", run.ReferenceTime, run.Id, (short)item.Block, [(encoded.ParameterId, encoded.Batch)], ct);
                foreach (var f in item.Leads)
                {
                    await UpsertFileAsync(conn, tx, run.Id, Path.GetFileName(f.Path), sizes[f.Path], "ok", null, ct);
                }

                await tx.CommitAsync(ct);
            }

            dbTime.Stop();
        }
        finally
        {
            dbWriters.Release();
        }

        return new BlockMetric(item.Leads.Count, encoded.ReadElapsedMs, encoded.EncodeElapsedMs,
            (int)dbTime.ElapsedMilliseconds, tileCount, tileBytes);
    }

    internal static async Task<EncodedBlock> ReadAndEncodeBlockAsync(
        WorkItem item,
        IReadOnlyDictionary<string, short> parameterIds,
        CellRange range,
        TileScheme scheme,
        SemaphoreSlim reads,
        CancellationToken ct)
    {
        // Decode every file of the block (all lead times) in parallel, within the global read cap.
        var read = Stopwatch.StartNew();
        var slabs = new FieldSlab?[item.Leads.Count];
        try
        {
            await Task.WhenAll(item.Leads.Select(async (f, leadIdx) =>
            {
                await reads.WaitAsync(ct);
                try
                {
                    slabs[leadIdx] = await Task.Run(() => NetCdfFieldReader.ReadSlab(f.Path, range), ct);
                }
                finally
                {
                    reads.Release();
                }
            }));
            read.Stop();

            var encode = Stopwatch.StartNew();
            var batch = EncodeSlabs(item, slabs!, range, scheme);
            encode.Stop();

            return new EncodedBlock(
                parameterIds[item.ParameterCode],
                batch,
                (int)read.ElapsedMilliseconds,
                (int)encode.ElapsedMilliseconds);
        }
        finally
        {
            foreach (var slab in slabs)
            {
                slab?.Dispose();
            }
        }
    }

    /// <summary>Encodes one block's slabs into a pooled <see cref="TileBatch"/>.</summary>
    internal static TileBatch EncodeSlabs(
        WorkItem item,
        FieldSlab[] slabs,
        CellRange range,
        TileScheme scheme)
    {
        var leadMinutes = item.Leads.Select(l => l.LeadMinutes).ToArray();
        return TileBuilder.Build(scheme, range, leadMinutes, slabs);
    }

    private async Task RecordFailureAsync(int runId, WorkItem item, Dictionary<string, long> sizes, string error)
    {
        try
        {
            await using var conn = await dataSource.OpenConnectionAsync();
            foreach (var f in item.Leads)
            {
                await UpsertFileAsync(conn, null, runId, Path.GetFileName(f.Path), sizes[f.Path], "failed", error, CancellationToken.None);
            }
        }
        catch (NpgsqlException ex)
        {
            LogFailureNotRecorded(ex);
        }
    }

    private static async Task UpsertFileAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, int runId, string fileName, long size,
        string status, string? error, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO ingested_file (run_id, file_name, size_bytes, status, error, processed_at)
            VALUES ($1, $2, $3, $4, $5, now())
            ON CONFLICT (run_id, file_name) DO UPDATE SET size_bytes = EXCLUDED.size_bytes,
                status = EXCLUDED.status, error = EXCLUDED.error, processed_at = now()
            """, conn, tx);
        cmd.Parameters.AddWithValue(runId);
        cmd.Parameters.AddWithValue(fileName);
        cmd.Parameters.AddWithValue(size);
        cmd.Parameters.AddWithValue(status);
        cmd.Parameters.AddWithValue((object?)error ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private sealed record BlockMetric(int Files, int ReadMs, int EncodeMs, int DbMs, int Tiles, long TileBytes);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {Run}, coverage {Coverage}: {Rows}x{Cols} cells, {TilesPerField} tiles per field; {Files} files, {Gigabytes:F1} GB on disk")]
    private partial void LogRunStart(string run, string coverage, int rows, int cols, int tilesPerField, int files, double gigabytes);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Blocks} blocks to load ({AlreadyLoaded} files already loaded earlier)")]
    private partial void LogBlocksPlanned(int blocks, int alreadyLoaded);

    [LoggerMessage(Level = LogLevel.Information, Message = "[{Done}/{Total}] {Parameter} block {Block}: {Files} files, read {ReadMs} ms, encode {EncodeMs} ms, db {DbMs} ms, {Tiles} tiles")]
    private partial void LogBlockDone(int done, int total, string parameter, int block, int files, int readMs, int encodeMs, int dbMs, int tiles);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed {Parameter} block {Block} (db {DbMs} ms)")]
    private partial void LogBlockFailed(Exception ex, string parameter, int block, long dbMs);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not record a failed block in ingested_file")]
    private partial void LogFailureNotRecorded(Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Frozen and analysed partition {Partition} in {FreezeMs} ms")]
    private partial void LogPartitionFrozen(string partition, long freezeMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Post-load VACUUM (FREEZE, ANALYZE) failed on partition {Partition}; data load already succeeded")]
    private partial void LogPartitionFreezeFailed(Exception ex, string partition);

    [LoggerMessage(Level = LogLevel.Information, Message = "Finished: {Summary}")]
    private partial void LogRunDone(IngestSummary summary);
}
