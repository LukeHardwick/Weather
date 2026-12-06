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

public sealed record IngestSummary(
    string Run, int Concurrency, int Files, int LoadedFiles, int FailedFiles, long SourceBytes, double WallSeconds,
    long ReadMsTotal, long EncodeMsTotal, long DbMsTotal, long FreezeMs, int Tiles, long TileBytes, string Status);

/// <summary>Loads local Met Office NetCDF files into the tile table, one run (reference time) at a time.</summary>
public sealed partial class Ingester(
    IDbContextFactory<WeatherDbContext> dbFactory,
    NpgsqlDataSource dataSource,
    IOptions<IngestOptions> options,
    ILogger<Ingester> logger)
{
    private const int MaxDbWriters = 4;
    private const string UpsertFileSql = """
        INSERT INTO ingested_file (run_id, file_name, size_bytes, status, error, processed_at)
        VALUES ($1, $2, $3, $4, $5, now())
        ON CONFLICT (run_id, file_name) DO UPDATE SET size_bytes = EXCLUDED.size_bytes,
            status = EXCLUDED.status, error = EXCLUDED.error, processed_at = now()
        """;
    private readonly IngestOptions _options = options.Value;

    public async Task<List<IngestSummary>> RunAsync(string inputDir, CancellationToken ct = default)
    {
        var files = DiscoverFiles(inputDir, _options);
        if (files.Count == 0)
        {
            throw new InvalidOperationException($"No Met Office .nc files found in {inputDir}");
        }

        // Recursive scan: duplicate copies of the same run/parameter/lead (e.g. in a retry/ subfolder)
        // would race on the same tile rows (review item B5). Refuse before changing anything.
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

    internal static List<MetOfficeFileName> DiscoverFiles(string inputDir, IngestOptions options) =>
        FilterFiles(
            Directory.EnumerateFiles(inputDir, "*.nc", SearchOption.AllDirectories)
                .Select(MetOfficeFileName.TryParse)
                .OfType<MetOfficeFileName>(),
            options).ToList();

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

        // Serialise concurrent ingests targeting the same (dataset, coverage, reference_time) so they cannot race
        // on model_run creation or flip a partially loaded run to "complete".
        await using var runLockConn = await dataSource.OpenConnectionAsync(ct);
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_lock(hashtext($1))", runLockConn))
        {
            lockCmd.Parameters.AddWithValue($"weather_run:{dataset.Id}:{coverage.Id}:{referenceTime:O}");
            await lockCmd.ExecuteNonQueryAsync(ct);
        }

        // Files already loaded for this run are skipped, so a re-run or incremental load only processes new files.
        var run = await db.ModelRuns.SingleOrDefaultAsync(r => r.DatasetId == dataset.Id && r.ReferenceTime == referenceTime && r.CoverageId == coverage.Id, ct);
        var done = run is null
            ? []
            : (await db.IngestedFiles.Where(f => f.RunId == run.Id && f.Status == "ok").Select(f => f.FileName).ToListAsync(ct)).ToHashSet();

        var pending = files
            .Where(f => !done.Contains(Path.GetFileName(f.Path)))
            .OrderByDescending(f => sizes[f.Path]) // big multi-level files first
            .ToList();

        var concurrency = _options.EffectiveConcurrency;
        var isFiltered = _options.Parameters.Count > 0 || _options.MaxLeadHours is not null;

        // If every file in this input is already loaded, do not flip a complete run back to
        // "loading" or overwrite CompletedAt; and never mark a "loading" run complete from a filtered no-op.
        if (run is not null && pending.Count == 0)
        {
            if (run.Status != "complete" && !isFiltered)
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

            LogFilesPlanned(0, done.Count);
            var noop = new IngestSummary(
                runName, concurrency, files.Count, 0, 0, sourceBytes, wall.Elapsed.TotalSeconds,
                0, 0, 0, 0, 0, 0, run.Status);
            LogRunDone(noop);
            return noop;
        }

        // Register (or reuse) the run and make sure its partition exists.
        var isNewRun = run is null;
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

        LogFilesPlanned(pending.Count, done.Count);
        var parameters = await RegisterParametersAsync(db, dataset.Id, pending, ct);

        // Up to `concurrency` files decoded/encoded in parallel; database writes are capped at `MaxDbWriters`
        // (review item P8) to avoid PostgreSQL writer contention.
        using var dbWriters = new SemaphoreSlim(Math.Min(MaxDbWriters, concurrency));
        var metrics = new ConcurrentBag<FileMetric>();
        var completed = 0;
        var failures = 0;
        await Parallel.ForEachAsync(pending, new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct }, async (file, token) =>
        {
            var dbTime = new Stopwatch();
            try
            {
                var m = await ProcessFileAsync(file, run, isNewRun, parameters, range, scheme, sizes[file.Path], dbWriters, dbTime, token);
                metrics.Add(m);
                var fileDone = Interlocked.Increment(ref completed);
                LogFileDone(fileDone, pending.Count, file.ParameterCode, file.LeadMinutes, m.ReadMs, m.EncodeMs, m.DbMs, m.Tiles);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                dbTime.Stop();
                Interlocked.Increment(ref failures);
                LogFileFailed(ex, file.ParameterCode, file.LeadMinutes, dbTime.ElapsedMilliseconds);
                await RecordFailureAsync(run.Id, file, sizes[file.Path], ex.Message);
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
        if (_options.FreezeAfterLoad && pending.Count > 0 && run.Status == "complete")
        {
            freezeMs = await FreezePartitionAsync(referenceTime, ct);
        }

        var summary = new IngestSummary(
            runName, concurrency, files.Count, completed, failures, sourceBytes, wall.Elapsed.TotalSeconds,
            metrics.Sum(m => (long)m.ReadMs), metrics.Sum(m => (long)m.EncodeMs), metrics.Sum(m => (long)m.DbMs),
            freezeMs, metrics.Sum(m => m.Tiles), metrics.Sum(m => m.TileBytes), run.Status);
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

    internal static string DetermineRunStatus(int failedFiles, bool hasRemainingFailedFiles) =>
        failedFiles == 0 && !hasRemainingFailedFiles ? "complete" : "failed";

    /// <summary>
    /// Adds a parameter row for every parameter code that has none yet, from the metadata of one of its files,
    /// before any file runs; workers then only read the returned map. Another ingest may add the same code at the
    /// same time (review item B2), so rows go in with ON CONFLICT DO NOTHING and the ids are read back afterwards.
    /// </summary>
    private static async Task<Dictionary<string, (short Id, int LevelCount)>> RegisterParametersAsync(WeatherDbContext db, short datasetId, List<MetOfficeFileName> files, CancellationToken ct)
    {
        var known = await LoadParametersAsync(db, datasetId, ct);
        var missing = false;
        foreach (var group in files.Where(f => !known.ContainsKey(f.ParameterCode)).GroupBy(f => f.ParameterCode))
        {
            FieldInfo? info = null;
            foreach (var file in group)
            {
                try
                {
                    info = NetCdfFieldReader.ReadInfo(file.Path);
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Try the next file for this parameter; corrupt files are recorded individually in ProcessFileAsync.
                }
            }

            if (info is null)
            {
                continue;
            }

            var (standardName, levelType, levels) = (info.StandardName ?? info.LongName, info.LevelType.ToDbName(), info.Levels);
            missing = true;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO parameter (dataset_id, code, variable_name, standard_name, units, cell_methods, level_type, levels)
                VALUES ({datasetId}, {group.Key}, {info.VariableName}, {standardName}, {info.Units}, {info.CellMethods}, {levelType}, {levels})
                ON CONFLICT (dataset_id, code) DO NOTHING
                """, ct);
        }

        // Read back even when every insert was skipped: then another ingest added the rows, with its own ids.
        return missing ? await LoadParametersAsync(db, datasetId, ct) : known;
    }

    private static Task<Dictionary<string, (short Id, int LevelCount)>> LoadParametersAsync(WeatherDbContext db, short datasetId, CancellationToken ct) =>
        db.Parameters
            .Where(p => p.DatasetId == datasetId)
            .ToDictionaryAsync(p => p.Code, p => (p.Id, Math.Max(1, p.Levels.Length)), ct);

    /// <summary>
    /// Splits a coverage range into horizontal bands so no single slab/batch exceeds <paramref name="maxBandBytes"/>
    /// (default 64 MiB), aligned to 128-row Met Office HDF5 chunks (4 x 32-row tile rows) when possible.
    /// Small coverages (e.g. MissionLand) and single-level World fields fit in one band; multi-level World fields
    /// stream in 128-row (~46 MiB) bands so client RSS stays bounded regardless of core count.
    /// </summary>
    internal static IReadOnlyList<CellRange> SplitBands(CellRange range, TileScheme scheme, int levelCount, long maxBandBytes = 64L * 1024 * 1024)
    {
        var bytesPerTileRow = (long)Math.Max(1, levelCount) * scheme.TileHeight * range.Cols * sizeof(float);
        var tileRowsPerBand = (int)Math.Max(1, maxBandBytes / bytesPerTileRow);
        if (scheme.TileHeight <= 128 && tileRowsPerBand * scheme.TileHeight >= 128)
        {
            var chunkTileRows = 128 / scheme.TileHeight;
            tileRowsPerBand = tileRowsPerBand / chunkTileRows * chunkTileRows;
        }

        var bandRows = tileRowsPerBand * scheme.TileHeight;
        if (bandRows >= range.Rows)
        {
            return [range];
        }

        var bands = new List<CellRange>((range.Rows + bandRows - 1) / bandRows);
        for (var i0 = range.I0; i0 <= range.I1; i0 += bandRows)
        {
            bands.Add(new CellRange(i0, Math.Min(range.I1, i0 + bandRows - 1), range.J0, range.J1));
        }

        return bands;
    }

    private async Task<FileMetric> ProcessFileAsync(MetOfficeFileName file, ModelRun run, bool isNewRun,
        Dictionary<string, (short Id, int LevelCount)> parameters,
        CellRange range, TileScheme scheme, long sizeBytes, SemaphoreSlim dbWriters, Stopwatch dbTime, CancellationToken ct)
    {
        if (!parameters.TryGetValue(file.ParameterCode, out var param))
        {
            throw new InvalidDataException($"Parameter '{file.ParameterCode}' could not be registered from any readable file.");
        }

        var (parameterId, levelCount) = param;
        var leadMinutes = checked((short)file.LeadMinutes);
        var bands = SplitBands(range, scheme, levelCount);

        if (bands.Count == 1)
        {
            // Small enough for one slab (MissionLand and single-level World): read/encode outside dbWriters for full read parallelism.
            var (batch, readElapsedMs, encodeElapsedMs) = await Task.Run(() => ReadAndEncodeFile(file.Path, range, scheme), ct);
            using (batch)
            {
                await dbWriters.WaitAsync(ct);
                try
                {
                    dbTime.Start();
                    await using var conn = await dataSource.OpenConnectionAsync(ct);
                    await using var tx = await conn.BeginTransactionAsync(ct);
                    if (!isNewRun)
                    {
                        await DeleteExistingTilesAsync(conn, tx, run.ReferenceTime, run.Id, parameterId, leadMinutes, ct);
                    }

                    await TileCopyWriter.CopyAsync(conn, "tile", run.ReferenceTime, run.Id, parameterId, leadMinutes, batch, ct);
                    await CompleteFileTxAsync(conn, tx, run.Id, Path.GetFileName(file.Path), sizeBytes, ct);
                    dbTime.Stop();
                }
                finally
                {
                    dbWriters.Release();
                }

                return new FileMetric(readElapsedMs, encodeElapsedMs,
                    (int)dbTime.ElapsedMilliseconds, batch.Count, batch.TotalDataBytes);
            }
        }

        // Large multi-level field (e.g. World): stream 128-row bands straight into one COPY so peak RAM stays ~50 MiB/writer.
        var readMs = 0L;
        var encodeMs = 0L;
        var tileCount = 0;
        var tileBytes = 0L;
        await dbWriters.WaitAsync(ct);
        try
        {
            await using var conn = await dataSource.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            if (!isNewRun)
            {
                dbTime.Start();
                await DeleteExistingTilesAsync(conn, tx, run.ReferenceTime, run.Id, parameterId, leadMinutes, ct);
                dbTime.Stop();
            }

            using var nc = NetCdfFieldReader.Open(file.Path);
            await using (var importer = await TileCopyWriter.BeginCopyAsync(conn, "tile", ct))
            {
                var sw = new Stopwatch();
                foreach (var band in bands)
                {
                    sw.Restart();
                    using var slab = nc.ReadSlab(band);
                    readMs += sw.ElapsedMilliseconds;

                    sw.Restart();
                    using var batch = TileBuilder.Build(scheme, band, slab);
                    encodeMs += sw.ElapsedMilliseconds;

                    tileCount += batch.Count;
                    tileBytes += batch.TotalDataBytes;

                    dbTime.Start();
                    await TileCopyWriter.WriteBatchAsync(importer, run.ReferenceTime, run.Id, parameterId, leadMinutes, batch, ct);
                    dbTime.Stop();
                }

                dbTime.Start();
                await importer.CompleteAsync(ct);
                dbTime.Stop();
            }

            dbTime.Start();
            await CompleteFileTxAsync(conn, tx, run.Id, Path.GetFileName(file.Path), sizeBytes, ct);
            dbTime.Stop();
        }
        finally
        {
            dbWriters.Release();
        }

        return new FileMetric((int)readMs, (int)encodeMs, (int)dbTime.ElapsedMilliseconds, tileCount, tileBytes);
    }

    private static async Task DeleteExistingTilesAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, DateTime referenceTime, int runId, short parameterId, short leadMinutes, CancellationToken ct)
    {
        await using var del = new NpgsqlCommand(
            "DELETE FROM tile WHERE reference_time = $1 AND run_id = $2 AND parameter_id = $3 AND lead_minutes = $4", conn, tx);
        del.Parameters.AddWithValue(referenceTime);
        del.Parameters.AddWithValue(runId);
        del.Parameters.AddWithValue(parameterId);
        del.Parameters.AddWithValue(leadMinutes);
        await del.ExecuteNonQueryAsync(ct);
    }

    private static async Task CompleteFileTxAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, int runId, string fileName, long sizeBytes, CancellationToken ct)
    {
        // Batch synchronous_commit=off with the ingested_file upsert to save a round-trip.
        // Safe to skip WAL flush at commit: a file lost in a crash is not marked "ok", so the next run redoes it.
        await using (var batch = new NpgsqlBatch(conn, tx))
        {
            batch.BatchCommands.Add(new NpgsqlBatchCommand("SET LOCAL synchronous_commit = off"));
            var upsert = new NpgsqlBatchCommand(UpsertFileSql);
            upsert.Parameters.AddWithValue(runId);
            upsert.Parameters.AddWithValue(fileName);
            upsert.Parameters.AddWithValue(sizeBytes);
            upsert.Parameters.AddWithValue("ok");
            upsert.Parameters.AddWithValue(DBNull.Value);
            batch.BatchCommands.Add(upsert);
            await batch.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    internal static (TileBatch Batch, int ReadElapsedMs, int EncodeElapsedMs) ReadAndEncodeFile(
        string path,
        CellRange range,
        TileScheme scheme)
    {
        var read = Stopwatch.StartNew();
        using var slab = NetCdfFieldReader.ReadSlab(path, range);
        read.Stop();

        var encode = Stopwatch.StartNew();
        var batch = TileBuilder.Build(scheme, range, slab);
        encode.Stop();

        return (batch, (int)read.ElapsedMilliseconds, (int)encode.ElapsedMilliseconds);
    }

    private async Task RecordFailureAsync(int runId, MetOfficeFileName file, long sizeBytes, string error)
    {
        try
        {
            await using var conn = await dataSource.OpenConnectionAsync();
            await using var cmd = new NpgsqlCommand(UpsertFileSql, conn);
            cmd.Parameters.AddWithValue(runId);
            cmd.Parameters.AddWithValue(Path.GetFileName(file.Path));
            cmd.Parameters.AddWithValue(sizeBytes);
            cmd.Parameters.AddWithValue("failed");
            cmd.Parameters.AddWithValue(error);
            await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (NpgsqlException ex)
        {
            LogFailureNotRecorded(ex);
        }
    }

    private sealed record FileMetric(int ReadMs, int EncodeMs, int DbMs, int Tiles, long TileBytes);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {Run}, coverage {Coverage}: {Rows}x{Cols} cells, {TilesPerField} tiles per field; {Files} files, {Gigabytes:F1} GB on disk")]
    private partial void LogRunStart(string run, string coverage, int rows, int cols, int tilesPerField, int files, double gigabytes);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Files} files to load ({AlreadyLoaded} files already loaded earlier)")]
    private partial void LogFilesPlanned(int files, int alreadyLoaded);

    [LoggerMessage(Level = LogLevel.Information, Message = "[{Done}/{Total}] {Parameter} T+{LeadMinutes}m: read {ReadMs} ms, encode {EncodeMs} ms, db {DbMs} ms, {Tiles} tiles")]
    private partial void LogFileDone(int done, int total, string parameter, int leadMinutes, int readMs, int encodeMs, int dbMs, int tiles);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed {Parameter} T+{LeadMinutes}m (db {DbMs} ms)")]
    private partial void LogFileFailed(Exception ex, string parameter, int leadMinutes, long dbMs);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not record a failed file in ingested_file")]
    private partial void LogFailureNotRecorded(Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Frozen and analysed partition {Partition} in {FreezeMs} ms")]
    private partial void LogPartitionFrozen(string partition, long freezeMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Post-load VACUUM (FREEZE, ANALYZE) failed on partition {Partition}; data load already succeeded")]
    private partial void LogPartitionFreezeFailed(Exception ex, string partition);

    [LoggerMessage(Level = LogLevel.Information, Message = "Finished: {Summary}")]
    private partial void LogRunDone(IngestSummary summary);
}
