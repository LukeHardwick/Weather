using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Weather.Core;
using Weather.Data;

namespace Weather.Ingest;

public sealed record IngestSummary(
    string Run, int Concurrency, int Files, int LoadedFiles, int FailedFiles, long SourceBytes, double WallSeconds,
    long ReadMsTotal, long EncodeMsTotal, long DbMsTotal, long FreezeMs, int Tiles, long TileBytes, string Status);

/// <summary>
/// Loads local Met Office NetCDF files into the valid-time-keyed <c>tile</c> table and <c>static_tile</c>,
/// one run (reference time) at a time in chronological order. Newer <c>reference_time</c> always wins on overlap.
/// </summary>
public sealed partial class Ingester(
    IDbContextFactory<WeatherDbContext> dbFactory,
    TileStore store,
    IOptions<IngestOptions> options,
    ILogger<Ingester> logger)
{
    private const int MaxDbWriters = 4;

    /// <summary>
    /// Time-invariant terrain parameters emitted only at T+0. Carved out from <see cref="IngestOptions.MinLeadHours"/>
    /// and stored once per coverage in <c>static_tile</c> rather than duplicated across 6-hourly runs.
    /// </summary>
    private static readonly HashSet<string> StaticParameterCodes = new(StringComparer.Ordinal)
    {
        "height_of_orography",
    };

    private readonly IngestOptions _options = options.Value;

    public static bool IsStaticParameter(string parameterCode) => StaticParameterCodes.Contains(parameterCode);

    public async Task<List<IngestSummary>> RunAsync(string inputDir, CancellationToken ct = default)
    {
        var files = DiscoverFiles(inputDir, _options);
        if (files.Count == 0)
        {
            throw new InvalidOperationException($"No Met Office .nc files found in {inputDir}");
        }

        // Recursive scan: duplicate copies of the same run/parameter/lead (e.g. in a retry/ subfolder)
        // would race on the same tile rows. Refuse before changing anything.
        var duplicates = FindDuplicates(files);
        if (duplicates.Count > 0)
        {
            throw new InvalidOperationException(DescribeDuplicates(duplicates));
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var layout = await CoverageLayout.LoadAsync(db, _options.Coverage, ct);

        // Serialise concurrent ingests targeting the same (dataset, coverage) so overlapping runs
        // cannot race on valid_time overwrites, static_tile inserts, or model_run status transitions.
        await using var coverageLockConn = await store.AcquireRunLockAsync(
            $"weather_coverage:{layout.Dataset.Id}:{layout.Coverage.Id}", ct);

        var summaries = new List<IngestSummary>();
        var touchedPartitions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var run in files.GroupBy(f => f.ReferenceTime).OrderBy(g => g.Key))
        {
            var summary = await IngestRunAsync(db, layout, run.Key, [.. run], touchedPartitions, ct);
            summaries.Add(summary);
        }

        // Freeze and analyse each touched valid_time partition once after the batch completes, before a checkpoint
        // can turn pages into full-page images. Reported separately in FreezeMs so WallSeconds measures load time only.
        if (_options.FreezeAfterLoad && touchedPartitions.Count > 0 && summaries.Any(s => s.LoadedFiles > 0 && s.Status == "complete"))
        {
            long totalFreezeMs = 0;
            foreach (var partition in touchedPartitions.Order(StringComparer.Ordinal))
            {
                totalFreezeMs += await FreezePartitionAsync(partition, ct);
            }

            if (totalFreezeMs > 0)
            {
                summaries[^1] = summaries[^1] with { FreezeMs = totalFreezeMs };
            }
        }

        foreach (var summary in summaries)
        {
            LogRunDone(summary);
        }

        return summaries;
    }

    internal static List<MetOfficeFileName> DiscoverFiles(string inputDir, IngestOptions options) =>
        FilterFiles(
            Directory.EnumerateFiles(inputDir, "*.nc", SearchOption.AllDirectories)
                .Select(MetOfficeFileName.TryParse)
                .OfType<MetOfficeFileName>(),
            options).ToList();

    /// <summary>
    /// Applies the configured MinLeadHours, MaxLeadHours, and Parameters filters (shared by ingest and verify).
    /// Static parameters (such as <c>height_of_orography</c>, emitted only at T+0) bypass <see cref="IngestOptions.MinLeadHours"/>
    /// so the operational T+1..T+6 window still captures terrain height.
    /// </summary>
    internal static IEnumerable<MetOfficeFileName> FilterFiles(IEnumerable<MetOfficeFileName> files, IngestOptions options)
    {
        var requested = options.Parameters.Count > 0 ? options.Parameters : null;
        var minLeadMinutes = options.MinLeadHours * 60;
        var maxLeadMinutes = options.MaxLeadHours * 60;
        return files
            .Where(f => requested is null || requested.Contains(f.ParameterCode))
            .Where(f => IsStaticParameter(f.ParameterCode)
                ? f.LeadMinutes == 0
                : (minLeadMinutes is null || f.LeadMinutes >= minLeadMinutes)
                    && (maxLeadMinutes is null || f.LeadMinutes <= maxLeadMinutes));
    }

    /// <summary>Groups of files that represent the same run, parameter and lead time.</summary>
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

    private async Task<IngestSummary> IngestRunAsync(
        WeatherDbContext db,
        CoverageLayout layout,
        DateTime referenceTime,
        List<MetOfficeFileName> files,
        HashSet<string> touchedPartitions,
        CancellationToken ct)
    {
        var wall = Stopwatch.StartNew();
        var (dataset, coverage, scheme, range) = (layout.Dataset, layout.Coverage, layout.Scheme, layout.Range);
        var sizes = files.ToDictionary(f => f.Path, f => new FileInfo(f.Path).Length);
        var runName = MetOfficeFileName.FormatTime(referenceTime);
        var sourceBytes = sizes.Values.Sum();
        LogRunStart(runName, coverage.Name, range.Rows, range.Cols, layout.TilesPerField, files.Count, sourceBytes / 1e9);

        // Files already loaded (or superseded by a newer run) are skipped so re-runs only process new/failed files.
        var run = await db.ModelRuns.SingleOrDefaultAsync(r => r.DatasetId == dataset.Id && r.ReferenceTime == referenceTime && r.CoverageId == coverage.Id, ct);
        var done = run is null
            ? []
            : (await db.IngestedFiles.AsNoTracking()
                .Where(f => f.RunId == run.Id && (f.Status == "ok" || f.Status == "superseded"))
                .Select(f => f.FileName)
                .ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);

        var pending = files
            .Where(f => !done.Contains(Path.GetFileName(f.Path)))
            .OrderByDescending(f => sizes[f.Path]) // big multi-level files first
            .ToList();

        var concurrency = _options.EffectiveConcurrency;

        // If every matching file is already loaded, keep a complete run untouched or heal a previously failed run
        // whose failed files have since been resolved.
        if (run is not null && pending.Count == 0)
        {
            if (run.Status != "complete")
            {
                var remainingFailed = await db.IngestedFiles.AsNoTracking()
                    .AnyAsync(f => f.RunId == run.Id && f.Status == "failed", ct);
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
            return new IngestSummary(
                runName, concurrency, files.Count, 0, 0, sourceBytes, wall.Elapsed.TotalSeconds,
                0, 0, 0, 0, 0, 0, run.Status);
        }

        // Register (or reuse) the run. Keep an already-complete run visible as "complete" during incremental top-ups.
        var maxLead = files.Max(f => f.LeadHours);
        if (run is null)
        {
            run = new ModelRun { DatasetId = dataset.Id, ReferenceTime = referenceTime, CoverageId = coverage.Id, Status = "loading", MaxLeadHours = maxLead, StartedAt = DateTime.UtcNow };
            db.ModelRuns.Add(run);
        }
        else
        {
            if (run.Status != "complete")
            {
                run.Status = "loading";
            }

            run.MaxLeadHours = Math.Max(run.MaxLeadHours, maxLead);
        }

        await db.SaveChangesAsync(ct);

        // Ensure a daily partition exists for every UTC day of valid_time touched by pending dynamic files
        // (e.g. 18Z T+6 writes valid_time = next-day 00:00Z).
        var validDays = pending
            .Where(f => !IsStaticParameter(f.ParameterCode))
            .Select(f => DateTime.SpecifyKind(f.ValidTime.ToUniversalTime().Date, DateTimeKind.Utc))
            .Distinct()
            .OrderBy(d => d)
            .ToList();
        foreach (var day in validDays)
        {
            await store.EnsureTilePartitionAsync(day, ct);
        }

        LogFilesPlanned(pending.Count, done.Count);
        var parameters = await RegisterParametersAsync(db, store, dataset.Id, pending, ct);

        // Up to `concurrency` files decoded/encoded in parallel; database writes are capped at `MaxDbWriters`
        // to avoid PostgreSQL writer contention.
        using var dbWriters = new SemaphoreSlim(Math.Min(MaxDbWriters, concurrency));
        var metrics = new ConcurrentBag<FileMetric>();
        var runPartitions = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var completed = 0;
        var failures = 0;
        await Parallel.ForEachAsync(pending, new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct }, async (file, token) =>
        {
            var dbTime = new Stopwatch();
            try
            {
                var m = await ProcessFileAsync(file, run, coverage.Id, parameters, range, scheme, sizes[file.Path], dbWriters, dbTime, runPartitions, token);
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

        foreach (var partition in runPartitions.Keys)
        {
            touchedPartitions.Add(partition);
        }

        // Only a run with no remaining failed files is marked complete.
        var hasRemainingFailed = failures > 0
            || await db.IngestedFiles.AsNoTracking().AnyAsync(f => f.RunId == run.Id && f.Status == "failed", ct);
        run.Status = DetermineRunStatus(failures, hasRemainingFailed);
        run.CompletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        wall.Stop();

        return new IngestSummary(
            runName, concurrency, files.Count, completed, failures, sourceBytes, wall.Elapsed.TotalSeconds,
            metrics.Sum(m => (long)m.ReadMs), metrics.Sum(m => (long)m.EncodeMs), metrics.Sum(m => (long)m.DbMs),
            0, metrics.Sum(m => m.Tiles), metrics.Sum(m => m.TileBytes), run.Status);
    }

    internal static string PartitionNameFor(DateTime timestamp)
    {
        var utc = timestamp.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)
            : timestamp.ToUniversalTime();
        return string.Create(CultureInfo.InvariantCulture, $"tile_{utc:yyyyMMdd}");
    }

    internal async Task<long> FreezePartitionAsync(string partition, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await store.FreezePartitionAsync(partition, ct);
            sw.Stop();
            LogPartitionFrozen(partition, sw.ElapsedMilliseconds);
            return sw.ElapsedMilliseconds;
        }
        catch (Exception ex) when (ex is Npgsql.NpgsqlException)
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
    /// before any file runs; workers then only read the returned map. Missing parameters are inserted in one batch
    /// with ON CONFLICT DO NOTHING and read back afterwards.
    /// </summary>
    private static async Task<Dictionary<string, (short Id, int LevelCount)>> RegisterParametersAsync(
        WeatherDbContext db, TileStore store, short datasetId, List<MetOfficeFileName> files, CancellationToken ct)
    {
        var known = await LoadParametersAsync(db, datasetId, ct);
        var toInsert = new List<(string Code, FieldInfo Info)>();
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

            if (info is not null)
            {
                toInsert.Add((group.Key, info));
            }
        }

        if (toInsert.Count == 0)
        {
            return known;
        }

        await store.InsertParametersIfMissingAsync(datasetId, toInsert, ct);

        // Read back even when every insert was skipped: another ingest may have added the rows with its own ids.
        return await LoadParametersAsync(db, datasetId, ct);
    }

    private static Task<Dictionary<string, (short Id, int LevelCount)>> LoadParametersAsync(WeatherDbContext db, short datasetId, CancellationToken ct) =>
        db.Parameters.AsNoTracking()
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

    private async Task<FileMetric> ProcessFileAsync(
        MetOfficeFileName file,
        ModelRun run,
        short coverageId,
        Dictionary<string, (short Id, int LevelCount)> parameters,
        CellRange range,
        TileScheme scheme,
        long sizeBytes,
        SemaphoreSlim dbWriters,
        Stopwatch dbTime,
        ConcurrentDictionary<string, byte> runPartitions,
        CancellationToken ct)
    {
        if (!parameters.TryGetValue(file.ParameterCode, out var param))
        {
            throw new InvalidDataException($"Parameter '{file.ParameterCode}' could not be registered from any readable file.");
        }

        var (parameterId, levelCount) = param;
        var fileName = Path.GetFileName(file.Path);

        if (IsStaticParameter(file.ParameterCode))
        {
            return await ProcessStaticFileAsync(file, fileName, run, coverageId, parameterId, range, scheme, sizeBytes, dbWriters, dbTime, ct);
        }

        var bands = SplitBands(range, scheme, levelCount);
        if (bands.Count == 1)
        {
            // Small enough for one slab (MissionLand and single-level World): read/encode outside dbWriters for full read parallelism.
            var (batch, readElapsedMs, encodeElapsedMs) = await Task.Run(() => ReadAndEncodeFile(file.Path, range, scheme), ct);
            using (batch)
            {
                var writtenTiles = 0;
                long writtenBytes = 0;
                await dbWriters.WaitAsync(ct);
                try
                {
                    dbTime.Start();
                    await using var conn = await store.OpenConnectionAsync(ct);
                    await using var tx = await conn.BeginTransactionAsync(ct);
                    var existingRef = await TileStore.GetTileReferenceTimeAsync(conn, tx, coverageId, parameterId, file.ValidTime, ct);
                    if (existingRef > run.ReferenceTime)
                    {
                        await TileStore.CompleteFileTxAsync(conn, tx, run.Id, fileName, sizeBytes, status: "superseded", ct);
                    }
                    else
                    {
                        if (existingRef is not null)
                        {
                            await TileStore.DeleteTilesAsync(conn, tx, coverageId, parameterId, file.ValidTime, ct);
                        }

                        await TileCopyWriter.CopyAsync(conn, "tile", file.ValidTime, run.ReferenceTime, coverageId, parameterId, batch, ct);
                        await TileStore.CompleteFileTxAsync(conn, tx, run.Id, fileName, sizeBytes, status: "ok", ct);
                        runPartitions.TryAdd(PartitionNameFor(file.ValidTime), 0);
                        writtenTiles = batch.Count;
                        writtenBytes = batch.TotalDataBytes;
                    }

                    dbTime.Stop();
                }
                finally
                {
                    dbWriters.Release();
                }

                return new FileMetric(readElapsedMs, encodeElapsedMs,
                    (int)dbTime.ElapsedMilliseconds, writtenTiles, writtenBytes);
            }
        }

        // Large multi-level field (e.g. World): stream 128-row bands straight into one COPY transaction so peak RAM
        // stays ~50 MiB/writer rather than materialising the whole ~730 MiB field before writing.
        var readMs = 0L;
        var encodeMs = 0L;
        var tileCount = 0;
        var tileBytes = 0L;
        await dbWriters.WaitAsync(ct);
        try
        {
            await using var conn = await store.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            dbTime.Start();
            var existingRef = await TileStore.GetTileReferenceTimeAsync(conn, tx, coverageId, parameterId, file.ValidTime, ct);
            if (existingRef > run.ReferenceTime)
            {
                await TileStore.CompleteFileTxAsync(conn, tx, run.Id, fileName, sizeBytes, status: "superseded", ct);
                dbTime.Stop();
                return new FileMetric(0, 0, (int)dbTime.ElapsedMilliseconds, 0, 0);
            }

            if (existingRef is not null)
            {
                await TileStore.DeleteTilesAsync(conn, tx, coverageId, parameterId, file.ValidTime, ct);
            }

            dbTime.Stop();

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
                    await TileCopyWriter.WriteBatchAsync(importer, file.ValidTime, run.ReferenceTime, coverageId, parameterId, batch, ct);
                    dbTime.Stop();
                }

                dbTime.Start();
                await importer.CompleteAsync(ct);
                dbTime.Stop();
            }

            dbTime.Start();
            await TileStore.CompleteFileTxAsync(conn, tx, run.Id, fileName, sizeBytes, status: "ok", ct);
            runPartitions.TryAdd(PartitionNameFor(file.ValidTime), 0);
            dbTime.Stop();
        }
        finally
        {
            dbWriters.Release();
        }

        return new FileMetric((int)readMs, (int)encodeMs, (int)dbTime.ElapsedMilliseconds, tileCount, tileBytes);
    }

    private async Task<FileMetric> ProcessStaticFileAsync(
        MetOfficeFileName file,
        string fileName,
        ModelRun run,
        short coverageId,
        short parameterId,
        CellRange range,
        TileScheme scheme,
        long sizeBytes,
        SemaphoreSlim dbWriters,
        Stopwatch dbTime,
        CancellationToken ct)
    {
        var (batch, readElapsedMs, encodeElapsedMs) = await Task.Run(() => ReadAndEncodeFile(file.Path, range, scheme), ct);
        using (batch)
        {
            var writtenTiles = 0;
            long writtenBytes = 0;
            await dbWriters.WaitAsync(ct);
            try
            {
                dbTime.Start();
                await using var conn = await store.OpenConnectionAsync(ct);
                await using var tx = await conn.BeginTransactionAsync(ct);
                var existingRef = await TileStore.GetStaticTileReferenceTimeAsync(conn, tx, coverageId, parameterId, ct);
                if (existingRef is not null && existingRef != run.ReferenceTime)
                {
                    // Static terrain is already populated for this coverage; don't duplicate or rewrite on every 6h run.
                    await TileStore.CompleteFileTxAsync(conn, tx, run.Id, fileName, sizeBytes, status: "superseded", ct);
                }
                else
                {
                    if (existingRef is not null)
                    {
                        await TileStore.DeleteStaticTilesAsync(conn, tx, coverageId, parameterId, ct);
                    }

                    await TileCopyWriter.CopyStaticAsync(conn, coverageId, parameterId, run.ReferenceTime, batch, ct);
                    await TileStore.CompleteFileTxAsync(conn, tx, run.Id, fileName, sizeBytes, status: "ok", ct);
                    writtenTiles = batch.Count;
                    writtenBytes = batch.TotalDataBytes;
                }

                dbTime.Stop();
            }
            finally
            {
                dbWriters.Release();
            }

            return new FileMetric(readElapsedMs, encodeElapsedMs, (int)dbTime.ElapsedMilliseconds, writtenTiles, writtenBytes);
        }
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
            await store.RecordFileFailureAsync(runId, Path.GetFileName(file.Path), sizeBytes, error);
        }
        catch (Npgsql.NpgsqlException ex)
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
