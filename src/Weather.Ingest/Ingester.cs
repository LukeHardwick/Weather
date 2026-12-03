using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Weather.Core;
using Weather.Data;

namespace Weather.Ingest;

/// <summary>One time block (fixed lead-time window) of one source parameter, or of a speed+direction pair for wind.</summary>
internal sealed record WorkItem(string[] SourceCodes, string[] OutputCodes, int Block, List<MetOfficeFileName[]> Leads)
{
    public IEnumerable<MetOfficeFileName> AllFiles => Leads.SelectMany(k => k);
    public bool IsWind => SourceCodes.Length == 2;
}

public sealed record IngestSummary(
    string Run, int Concurrency, int Files, int Blocks, int FailedBlocks, long SourceBytes, double WallSeconds,
    long ReadMsTotal, long EncodeMsTotal, long DbMsTotal, int Tiles, long TileBytes, string Status);

/// <summary>Loads local Met Office NetCDF files into the tile table, one run (reference time) at a time.</summary>
public sealed partial class Ingester(
    IDbContextFactory<WeatherDbContext> dbFactory,
    NpgsqlDataSource dataSource,
    IOptions<IngestOptions> options,
    ILogger<Ingester> logger)
{
    // Wind is stored as u/v components derived from the speed and direction files.
    private static readonly (string Speed, string Dir, string U, string V)[] WindPairs =
    [
        ("wind_speed_on_pressure_levels", "wind_direction_on_pressure_levels", "eastward_wind_on_pressure_levels", "northward_wind_on_pressure_levels"),
        ("wind_speed_at_10m", "wind_direction_at_10m", "eastward_wind_at_10m", "northward_wind_at_10m"),
    ];

    private readonly IngestOptions _options = options.Value;

    public async Task<List<IngestSummary>> RunAsync(string inputDir, CancellationToken ct = default)
    {
        var requested = _options.Parameters.Count > 0 ? _options.Parameters : null;
        var files = Directory.EnumerateFiles(inputDir, "*.nc", SearchOption.AllDirectories)
            .Select(MetOfficeFileName.TryParse)
            .OfType<MetOfficeFileName>()
            .Where(f => _options.MaxLeadHours is null || f.LeadHours <= _options.MaxLeadHours)
            .Where(f => requested is null || requested.Contains(f.ParameterCode) || IsWindPartOf(f.ParameterCode, requested))
            .ToList();
        if (files.Count == 0)
        {
            throw new InvalidOperationException($"No Met Office .nc files found in {inputDir}");
        }

        var summaries = new List<IngestSummary>();
        foreach (var run in files.GroupBy(f => f.ReferenceTime).OrderBy(g => g.Key))
        {
            summaries.Add(await IngestRunAsync(run.Key, [.. run], ct));
        }

        return summaries;
    }

    private static bool IsWindPartOf(string code, IList<string> requested) =>
        WindPairs.Any(w => (code == w.Speed || code == w.Dir) && (requested.Contains(w.U) || requested.Contains(w.V)));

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
        var (allWork, unpaired) = BuildWorkItems(files, scheme);
        foreach (var (file, speed, dir) in unpaired)
        {
            LogUnpairedWind(file, speed, dir);
        }

        var partlyLoaded = PartlyLoadedBlocks(allWork, done, scheme);
        if (partlyLoaded.Count > 0)
        {
            throw new InvalidOperationException(DescribePartlyLoaded(runName, partlyLoaded));
        }

        var work = allWork
            .Where(w => !w.AllFiles.All(f => done.Contains(Path.GetFileName(f.Path))))
            .OrderByDescending(w => w.AllFiles.Sum(f => sizes[f.Path])) // big multi-level blocks first
            .ToList();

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
        // so one block's encode and COPY overlap other blocks' reads.
        var concurrency = _options.EffectiveConcurrency;
        using var reads = new SemaphoreSlim(concurrency);
        var metrics = new ConcurrentBag<BlockMetric>();
        var completed = 0;
        var failures = 0;
        await Parallel.ForEachAsync(work, new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct }, async (item, token) =>
        {
            try
            {
                var m = await ProcessBlockAsync(item, run, parameterIds, range, scheme, sizes, reads, token);
                metrics.Add(m);
                var done = Interlocked.Increment(ref completed);
                var outputs = string.Join("+", item.OutputCodes);
                LogBlockDone(done, work.Count, outputs, item.Block, m.Files, m.ReadMs, m.EncodeMs, m.DbMs, m.Tiles);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.Increment(ref failures);
                var sources = string.Join("+", item.SourceCodes);
                LogBlockFailed(ex, sources, item.Block);
                await RecordFailureAsync(run.Id, item, sizes, ex.Message);
            }
        });

        // Only a fully loaded run is marked complete; readers should ignore any other status.
        run.Status = failures == 0 ? "complete" : "failed";
        run.CompletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        var summary = new IngestSummary(
            runName, concurrency, files.Count, work.Count, failures, sourceBytes, wall.Elapsed.TotalSeconds,
            metrics.Sum(b => (long)b.ReadMs), metrics.Sum(b => (long)b.EncodeMs), metrics.Sum(b => (long)b.DbMs),
            metrics.Sum(b => b.Tiles), metrics.Sum(b => b.TileBytes), run.Status);
        LogRunDone(summary);
        return summary;
    }

    /// <summary>
    /// Groups files into work items: one per parameter per time block, where the block is a fixed lead-time window
    /// (<see cref="TileScheme.BlockOf"/>). Wind speed and direction become one item per block, for matching leads.
    /// </summary>
    internal static (List<WorkItem> Items, List<(string File, string Speed, string Direction)> Unpaired) BuildWorkItems(
        IEnumerable<MetOfficeFileName> files, TileScheme scheme)
    {
        var byParam = files.GroupBy(k => k.ParameterCode).ToDictionary(g => g.Key, g => g.OrderBy(k => k.LeadMinutes).ToList());
        var items = new List<WorkItem>();
        var unpaired = new List<(string, string, string)>();

        foreach (var (speed, dir, u, v) in WindPairs)
        {
            var hasSpeed = byParam.Remove(speed, out var s);
            var hasDir = byParam.Remove(dir, out var d);
            if (hasSpeed != hasDir)
            {
                unpaired.Add((hasSpeed ? speed : dir, speed, dir));
            }

            if (!hasSpeed || !hasDir)
            {
                continue;
            }

            var dirByLead = d!.ToDictionary(k => k.LeadMinutes);
            var pairs = s!.Where(k => dirByLead.ContainsKey(k.LeadMinutes)).Select(k => new[] { k, dirByLead[k.LeadMinutes] });
            items.AddRange(pairs.GroupBy(p => scheme.BlockOf(p[0].LeadMinutes))
                .Select(b => new WorkItem([speed, dir], [u, v], b.Key, [.. b])));
        }

        foreach (var (code, list) in byParam)
        {
            items.AddRange(list.GroupBy(k => scheme.BlockOf(k.LeadMinutes))
                .Select(b => new WorkItem([code], [code], b.Key, [.. b.Select(k => new[] { k })])));
        }

        return (items, unpaired);
    }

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
            var inInput = item.AllFiles.Select(f => Path.GetFileName(f.Path)).ToHashSet();
            var missing = item.SourceCodes
                .SelectMany(code => loadedByBlock[(code, item.Block)])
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
            $"  {string.Join("+", b.Item.SourceCodes)} block {b.Item.Block}: {b.MissingFiles.Count} loaded file(s) not in this input, e.g. {b.MissingFiles[0]}");
        var more = blocks.Count > Shown ? $"{Environment.NewLine}  ... and {blocks.Count - Shown} more block(s)" : "";
        return $"Run {runName}: {blocks.Count} block(s) are already partly loaded from files that are not in this input. " +
            "A block is rebuilt whole from the input, so loading it would delete those files' data. Nothing was changed. " +
            $"Ingest a folder that holds every file of these blocks (with the same --max-lead and --params):{Environment.NewLine}" +
            string.Join(Environment.NewLine, lines) + more;
    }

    /// <summary>
    /// Adds a parameter row for every output code that has none yet, from the metadata of one of its files,
    /// before any block runs; blocks then only read the returned map. Another ingest may add the same code at the
    /// same time (review item B2), so rows go in with ON CONFLICT DO NOTHING and the ids are read back afterwards.
    /// </summary>
    private static async Task<Dictionary<string, short>> RegisterParametersAsync(WeatherDbContext db, short datasetId, List<WorkItem> work, CancellationToken ct)
    {
        var known = await LoadParameterIdsAsync(db, datasetId, ct);
        var missing = false;
        foreach (var item in work.DistinctBy(w => w.OutputCodes[0]).Where(w => w.OutputCodes.Any(c => !known.ContainsKey(c))))
        {
            var info = NetCdfFieldReader.ReadInfo(item.Leads[0][0].Path);
            for (var i = 0; i < item.OutputCodes.Length; i++)
            {
                var code = item.OutputCodes[i];
                if (known.ContainsKey(code))
                {
                    continue;
                }

                var output = OutputInfo(item, i, info);
                var (standardName, levelType, levels, isDerived) = (output.StandardName ?? output.LongName, output.LevelType.ToDbName(), output.Levels, item.IsWind);
                missing = true;
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO parameter (dataset_id, code, variable_name, standard_name, units, cell_methods, level_type, levels, is_derived)
                    VALUES ({datasetId}, {code}, {output.VariableName}, {standardName}, {output.Units}, {output.CellMethods}, {levelType}, {levels}, {isDerived})
                    ON CONFLICT (dataset_id, code) DO NOTHING
                    """, ct);
            }
        }

        // Read back even when every insert was skipped: then another ingest added the rows, with its own ids.
        return missing ? await LoadParameterIdsAsync(db, datasetId, ct) : known;
    }

    private static Task<Dictionary<string, short>> LoadParameterIdsAsync(WeatherDbContext db, short datasetId, CancellationToken ct) =>
        db.Parameters.Where(p => p.DatasetId == datasetId).ToDictionaryAsync(p => p.Code, p => p.Id, ct);

    /// <summary>Metadata of output <paramref name="index"/> of a work item: the file's own, or u/v for wind.</summary>
    private static FieldInfo OutputInfo(WorkItem item, int index, FieldInfo source) => !item.IsWind
        ? source
        : index == 0
            ? source with { VariableName = "eastward_wind", StandardName = "eastward_wind", Units = "m s-1" }
            : source with { VariableName = "northward_wind", StandardName = "northward_wind", Units = "m s-1" };

    private async Task<BlockMetric> ProcessBlockAsync(WorkItem item, ModelRun run, Dictionary<string, short> parameterIds,
        CellRange range, TileScheme scheme, Dictionary<string, long> sizes, SemaphoreSlim reads, CancellationToken ct)
    {
        // Decode every file of the block (all lead times, and both wind files) in parallel, within the global read cap.
        var readMs = new ConcurrentDictionary<string, int>();
        var read = Stopwatch.StartNew();
        var slabs = await Task.WhenAll(item.Leads.Select(lead =>
            Task.WhenAll(lead.Select(async f =>
            {
                await reads.WaitAsync(ct);
                try
                {
                    return await Task.Run(() =>
                    {
                        var sw = Stopwatch.StartNew();
                        var slab = NetCdfFieldReader.ReadSlab(f.Path, range);
                        readMs[f.Path] = (int)sw.ElapsedMilliseconds;
                        return slab;
                    }, ct);
                }
                finally
                {
                    reads.Release();
                }
            }))));
        read.Stop();

        var encode = Stopwatch.StartNew();
        var leadMinutes = item.Leads.Select(l => l[0].LeadMinutes).ToArray();
        var outputs = new List<(string Code, List<float[][]> Leads)>();
        if (item.IsWind)
        {
            var uLeads = new List<float[][]>();
            var vLeads = new List<float[][]>();
            foreach (var lead in slabs)
            {
                var (u, v) = ToComponents(lead[0].Values, lead[1].Values);
                uLeads.Add(u);
                vLeads.Add(v);
            }

            outputs.Add((item.OutputCodes[0], uLeads));
            outputs.Add((item.OutputCodes[1], vLeads));
        }
        else
        {
            outputs.Add((item.OutputCodes[0], [.. slabs.Select(l => l[0].Values)]));
        }

        var rows = new List<Tile>();
        foreach (var (code, leads) in outputs)
        {
            var parameterId = parameterIds[code];
            foreach (var t in TileBuilder.Build(scheme, range, leadMinutes, leads))
            {
                rows.Add(new Tile
                {
                    ReferenceTime = run.ReferenceTime, RunId = run.Id, ParameterId = parameterId, Block = (short)item.Block,
                    TileY = (short)t.TileY, TileX = (short)t.TileX, LeadMinutes = t.LeadMinutes, LevelCount = (short)t.LevelCount,
                    Data = t.Data
                });
            }
        }

        encode.Stop();

        // Replace this block's tiles and record its files in one transaction.
        var dbTime = Stopwatch.StartNew();
        await using (var conn = await dataSource.OpenConnectionAsync(ct))
        {
            await using var tx = await conn.BeginTransactionAsync(ct);

            // Safe to skip the WAL flush at commit: a block lost in a crash is not marked "ok", so the next run redoes it.
            await using (var noSync = new NpgsqlCommand("SET LOCAL synchronous_commit = off", conn, tx))
            {
                await noSync.ExecuteNonQueryAsync(ct);
            }

            await using (var del = new NpgsqlCommand(
                "DELETE FROM tile WHERE reference_time = $1 AND run_id = $2 AND block = $3 AND parameter_id = ANY($4)", conn, tx))
            {
                del.Parameters.AddWithValue(run.ReferenceTime);
                del.Parameters.AddWithValue(run.Id);
                del.Parameters.AddWithValue((short)item.Block);
                del.Parameters.AddWithValue(rows.Select(r => r.ParameterId).Distinct().ToArray());
                await del.ExecuteNonQueryAsync(ct);
            }

            await TileCopyWriter.CopyAsync(conn, "tile", rows, ct);
            foreach (var f in item.AllFiles)
            {
                await UpsertFileAsync(conn, tx, run.Id, Path.GetFileName(f.Path), sizes[f.Path], "ok", null, readMs[f.Path], ct);
            }

            await tx.CommitAsync(ct);
        }

        dbTime.Stop();

        return new BlockMetric(item.AllFiles.Count(), (int)read.ElapsedMilliseconds, (int)encode.ElapsedMilliseconds,
            (int)dbTime.ElapsedMilliseconds, rows.Count, rows.Sum(r => (long)r.Data.Length));
    }

    private static (float[][] U, float[][] V) ToComponents(float[][] speed, float[][] direction)
    {
        if (speed.Length != direction.Length)
        {
            throw new InvalidDataException($"Wind speed has {speed.Length} levels but direction has {direction.Length}.");
        }

        var u = new float[speed.Length][];
        var v = new float[speed.Length][];
        for (var k = 0; k < speed.Length; k++)
        {
            u[k] = new float[speed[k].Length];
            v[k] = new float[speed[k].Length];
            Wind.ToComponents(speed[k], direction[k], u[k], v[k]);
        }

        return (u, v);
    }

    private async Task RecordFailureAsync(int runId, WorkItem item, Dictionary<string, long> sizes, string error)
    {
        try
        {
            await using var conn = await dataSource.OpenConnectionAsync();
            foreach (var f in item.AllFiles)
            {
                await UpsertFileAsync(conn, null, runId, Path.GetFileName(f.Path), sizes[f.Path], "failed", error, 0, CancellationToken.None);
            }
        }
        catch (NpgsqlException ex)
        {
            LogFailureNotRecorded(ex);
        }
    }

    private static async Task UpsertFileAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, int runId, string fileName, long size,
        string status, string? error, int readMs, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO ingested_file (run_id, file_name, size_bytes, status, error, read_ms, processed_at)
            VALUES ($1, $2, $3, $4, $5, $6, now())
            ON CONFLICT (run_id, file_name) DO UPDATE SET size_bytes = EXCLUDED.size_bytes,
                status = EXCLUDED.status, error = EXCLUDED.error, read_ms = EXCLUDED.read_ms, processed_at = now()
            """, conn, tx);
        cmd.Parameters.AddWithValue(runId);
        cmd.Parameters.AddWithValue(fileName);
        cmd.Parameters.AddWithValue(size);
        cmd.Parameters.AddWithValue(status);
        cmd.Parameters.AddWithValue((object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue(readMs);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private sealed record BlockMetric(int Files, int ReadMs, int EncodeMs, int DbMs, int Tiles, long TileBytes);

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {Run}, coverage {Coverage}: {Rows}x{Cols} cells, {TilesPerField} tiles per field; {Files} files, {Gigabytes:F1} GB on disk")]
    private partial void LogRunStart(string run, string coverage, int rows, int cols, int tilesPerField, int files, double gigabytes);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Blocks} blocks to load ({AlreadyLoaded} files already loaded earlier)")]
    private partial void LogBlocksPlanned(int blocks, int alreadyLoaded);

    [LoggerMessage(Level = LogLevel.Information, Message = "[{Done}/{Total}] {Parameter} block {Block}: {Files} files, read {ReadMs} ms, encode {EncodeMs} ms, db {DbMs} ms, {Tiles} tiles")]
    private partial void LogBlockDone(int done, int total, string parameter, int block, int files, int readMs, int encodeMs, int dbMs, int tiles);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed {Parameter} block {Block}")]
    private partial void LogBlockFailed(Exception ex, string parameter, int block);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipping {File}: wind needs both {Speed} and {Direction} to derive u/v")]
    private partial void LogUnpairedWind(string file, string speed, string direction);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not record a failed block in ingested_file")]
    private partial void LogFailureNotRecorded(Exception ex);

    [LoggerMessage(Level = LogLevel.Information, Message = "Finished: {Summary}")]
    private partial void LogRunDone(IngestSummary summary);
}
