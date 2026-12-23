using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Weather.Core;
using Weather.Data;

namespace Weather.Ingest;

/// <summary>
/// Loads local Met Office NetCDF files into the valid-time-keyed <c>tile</c> table and <c>static_tile</c>,
/// one run (reference time) at a time in chronological order. Newer forecasts win on overlap. Terrain keeps its first owner.
/// </summary>
internal sealed partial class Ingester(
    IDbContextFactory<WeatherDbContext> dbFactory,
    TileStore store,
    IOptions<IngestOptions> options,
    ILogger<Ingester> logger)
{
    private readonly FileProcessor _processor = new(store);
    internal List<IngestSummary> Summaries { get; } = [];
    private readonly IngestOptions _options = options.Value;

    internal async Task<List<IngestSummary>> RunAsync(InputPlan plan, InputScope scope, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var layout = await CoverageLayout.LoadAsync(db, _options.Coverage, ct);

        if (layout.Grid != GlobalGrid.MetOfficeGlobal10km || layout.Scheme != TileScheme.Default)
        {
            throw new InvalidDataException("Unsupported stored grid or tile scheme.");
        }

        var writerLimit = store.WriterLimit;
        await using var coverageLock = await store.AcquireCoverageLockAsync(layout, ct);
        await ReconcileInterruptedRunsAsync(db, layout, ct);
        var pending = await ResolvePendingFilesAsync(db, layout, plan, scope, ct);
        var parameters = await RegisterParametersAsync(db, layout.Dataset.Id, plan, ct);

        foreach (var run in plan.Runs)
        {
            var levels = run.Files.Max(f => DatasetDefinition.Current.Parameters[f.ParameterCode].LevelCount);
            var budget = WorkerBudget.For(layout, levels, _options.EffectiveConcurrency, writerLimit);
            var summary = new IngestSummary(run, run.Files.Sum(f => plan.Revisions[f.Path].Stamp.Length),
                budget.Decoders, budget.Writers);
            Summaries.Add(summary);
            await IngestRunAsync(db, layout, run, pending[run.ReferenceTime], parameters, summary, ct);
            if (summary.Error == "database")
            {
                break;
            }
        }

        if (_options.FreezeAfterLoad)
        {
            await MaintainPartitionsAsync(ct);
        }

        return Summaries;
    }

    private static async Task ReconcileInterruptedRunsAsync(WeatherDbContext db, CoverageLayout layout, CancellationToken ct)
    {
        var interrupted = await db.ModelRuns.Where(r => r.DatasetId == layout.Dataset.Id &&
            r.CoverageId == layout.Coverage.Id && r.Status == RunStatus.Loading).ToListAsync(ct);
        foreach (var previous in interrupted)
        {
            await ReconcileAsync(db, previous, ct);
        }
    }

    private static async Task<Dictionary<DateTime, List<PendingFile>>> ResolvePendingFilesAsync(
        WeatherDbContext db, CoverageLayout layout, InputPlan plan, InputScope scope, CancellationToken ct)
    {
        // Resolve every revision under the coverage lock before starting new work.
        var pending = new Dictionary<DateTime, List<PendingFile>>();
        foreach (var run in plan.Runs)
        {
            var files = new List<PendingFile>();
            pending.Add(run.ReferenceTime, files);
            var stored = await db.ModelRuns.AsNoTracking()
                .Where(r => r.DatasetId == layout.Dataset.Id && r.CoverageId == layout.Coverage.Id
                    && r.ReferenceTime == run.ReferenceTime)
                .Select(r => r.ExpectedFiles.Select(f => f.FileName).ToList()).SingleOrDefaultAsync(ct);
            if (stored is not null && !run.Expected.SetEquals(stored))
            {
                throw new InvalidDataException($"Stored run manifest differs for {run.ReferenceTime:O}.");
            }

            var outcomes = await (from f in db.IngestedFiles
                                  join r in db.ModelRuns on f.RunId equals r.Id
                                  where r.DatasetId == layout.Dataset.Id && r.CoverageId == layout.Coverage.Id
                                      && r.ReferenceTime == run.ReferenceTime && (f.Status == FileOutcome.Ok || f.Status == FileOutcome.Superseded)
                                  select new { f.FileName, f.SourceSha256 }).ToDictionaryAsync(f => f.FileName, ct);
            foreach (var file in run.Files)
            {
                var revision = plan.Revisions[file.Path];
                revision.Stamp.Check(file.Path);
                if (!outcomes.TryGetValue(Path.GetFileName(file.Path), out var previous)
                    || revision.ShouldWrite(previous.SourceSha256, scope.Correct, file.Path))
                {
                    files.Add(new PendingFile(file, revision, scope.Correct));
                }
            }
        }

        return pending;
    }

    private async Task MaintainPartitionsAsync(CancellationToken ct)
    {
        foreach (var partition in Summaries.SelectMany(s => s.Partitions.Keys).Distinct().Order(StringComparer.Ordinal))
        {
            var owner = Summaries.Last(s => s.Partitions.ContainsKey(partition));
            var sw = Stopwatch.StartNew();
            try
            {
                await store.FreezePartitionAsync(partition, ct);
                LogPartitionFrozen(partition, sw.ElapsedMilliseconds);
            }
            catch (Npgsql.NpgsqlException) when (!ct.IsCancellationRequested)
            {
                LogPartitionFreezeFailed(partition);
                owner.MaintenanceFailures.Add(partition);
            }
            finally
            {
                owner.FreezeMs += sw.ElapsedMilliseconds;
            }
        }
    }

    private async Task IngestRunAsync(
        WeatherDbContext db, CoverageLayout layout, RunPlan runPlan, List<PendingFile> pending,
        Dictionary<string, short> parameters, IngestSummary summary, CancellationToken ct)
    {
        var wall = Stopwatch.StartNew();
        var (coverage, range) = (layout.Coverage, layout.Range);
        LogRunStart(summary.Run, coverage.Name, range.Rows, range.Cols, layout.TilesPerField, summary.Files, summary.SourceBytes / 1e9);
        summary.SkippedFiles = summary.Files - pending.Count;
        try
        {
            var run = await StartRunAsync(db, layout, runPlan, pending.Count > 0, ct);
            try
            {
                await ProcessPendingAsync(run, layout, pending, parameters, summary, ct);
            }
            finally
            {
                await FinaliseRunAsync(db, run, summary);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            summary.Error = "cancelled";
            throw new OperationCanceledException(ct);
        }
        catch (Exception ex)
        {
            summary.Error = ex is Npgsql.NpgsqlException or DbUpdateException or TimeoutException ? "database" : "processing";
            throw;
        }
        finally
        {
            summary.WallSeconds = wall.Elapsed.TotalSeconds;
        }
    }

    private static async Task<ModelRun> StartRunAsync(WeatherDbContext db, CoverageLayout layout, RunPlan runPlan,
        bool hasPending, CancellationToken ct)
    {
        var referenceTime = runPlan.ReferenceTime;
        var (dataset, coverage) = (layout.Dataset, layout.Coverage);
        var run = await db.ModelRuns.SingleOrDefaultAsync(
            r => r.DatasetId == dataset.Id && r.ReferenceTime == referenceTime && r.CoverageId == coverage.Id, ct);
        var maxLead = runPlan.Files.Max(f => f.LeadHours);
        if (run is null)
        {
            run = new ModelRun
            {
                DatasetId = dataset.Id,
                ReferenceTime = referenceTime,
                CoverageId = coverage.Id,
                Status = RunStatus.Loading,
                MaxLeadHours = maxLead,
                StartedAt = DateTime.UtcNow
            };
            run.ExpectedFiles.AddRange(runPlan.Expected.Select(name => new ExpectedFile { FileName = name }));
            db.ModelRuns.Add(run);
        }
        else
        {
            if (hasPending && run.Status != RunStatus.Complete)
            {
                run.Status = RunStatus.Loading;
            }

            run.MaxLeadHours = Math.Max(run.MaxLeadHours, maxLead);
        }

        await db.SaveChangesAsync(ct);

        return run;
    }

    private static async Task FinaliseRunAsync(WeatherDbContext db, ModelRun run, IngestSummary summary)
    {
        // Cancellation stops new work. Give the durable state a bounded chance to settle.
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await ReconcileAsync(db, run, cleanup.Token);
            summary.Status = run.Status;
            var latest = await db.FieldAvailability.Where(f => f.CoverageId == run.CoverageId)
                .GroupBy(f => f.CoverageId)
                .Select(g => new { Valid = g.Max(f => f.ValidTime), Reference = g.Max(f => f.ReferenceTime) })
                .SingleOrDefaultAsync(cleanup.Token);
            summary.LatestValidTime = latest?.Valid;
            summary.LatestReferenceTime = latest?.Reference;
        }
        catch (OperationCanceledException) when (cleanup.IsCancellationRequested)
        {
            summary.Error = "database";
        }
    }

    private async Task ProcessPendingAsync(ModelRun run, CoverageLayout layout, List<PendingFile> pending,
        Dictionary<string, short> parameters, IngestSummary summary, CancellationToken ct)
    {
        // Ensure a daily partition exists for every UTC day of valid_time touched by pending dynamic files
        // (e.g. 18Z T+6 writes valid_time = next-day 00:00Z).
        var validDays = pending
            .Where(f => !f.Definition.IsStatic)
            .Select(f => f.File.ValidTime.Date)
            .Distinct()
            .OrderBy(d => d);
        foreach (var day in validDays)
        {
            await store.EnsureTilePartitionAsync(day, ct);
        }

        LogFilesPlanned(pending.Count, summary.SkippedFiles);
        var largestFirst = pending.OrderByDescending(item => item.Revision.Stamp.Length);

        using var dbWriters = new SemaphoreSlim(summary.Writers);
        // Stop admitting new work on database failure. Only caller cancellation interrupts active transactions.
        using var scheduling = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var options = new ParallelOptions { MaxDegreeOfParallelism = summary.Concurrency, CancellationToken = scheduling.Token };
        try
        {
            await Parallel.ForEachAsync(largestFirst, options, ProcessAsync);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (scheduling.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // A worker has recorded the database error. Finalise from durable outcomes.
        }

        async ValueTask ProcessAsync(PendingFile item, CancellationToken token)
        {
            var file = item.File;
            var dbTime = new Stopwatch();
            try
            {
                var m = await _processor.ProcessFileAsync(item, run, layout, parameters[file.ParameterCode], dbWriters, dbTime, token, ct);
                if (m.Result.Written && !item.Definition.IsStatic)
                {
                    summary.Partitions.TryAdd(TileStore.PartitionNameFor(file.ValidTime), 0);
                }

                var fileDone = summary.Record(m);
                LogFileDone(fileDone, pending.Count, file.ParameterCode, file.LeadMinutes, m.ReadMs, m.EncodeMs, m.DbMs, m.Result.Tiles);
            }
            catch (UncertainCommitException)
            {
                summary.Uncertain(Path.GetFileName(file.Path));
                LogUncertain(Path.GetFileName(file.Path));
                await scheduling.CancelAsync();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                dbTime.Stop();
                ct.ThrowIfCancellationRequested();
                var database = ex is Npgsql.NpgsqlException or TimeoutException;
                summary.Fail(database);
                if (database)
                {
                    await scheduling.CancelAsync();
                }

                LogFileFailed(ex.GetType().Name, file.ParameterCode, file.LeadMinutes, dbTime.ElapsedMilliseconds);
                await RecordFailureAsync(run.Id, file, item.Revision.Stamp.Length, ex.GetType().Name);
            }
        }
    }

    private static async Task ReconcileAsync(WeatherDbContext db, ModelRun run, CancellationToken ct)
    {
        var expected = await db.ExpectedFiles.Where(e => e.RunId == run.Id).Select(e => e.FileName).ToListAsync(ct);
        if (expected.Count == 0)
        {
            throw new InvalidDataException("Missing run manifest.");
        }

        var outcomes = await db.IngestedFiles.Where(f => f.RunId == run.Id)
            .Select(f => new { f.FileName, f.Status }).ToListAsync(ct);
        var succeeded = outcomes.Where(f => f.Status is FileOutcome.Ok or FileOutcome.Superseded).Select(f => f.FileName);
        var status = DetermineRunStatus(expected, succeeded, outcomes.Count(f => f.Status == FileOutcome.Failed));
        if (status != run.Status)
        {
            run.Status = status;
            run.CompletedAt = status == RunStatus.Complete ? DateTime.UtcNow : null;
            await db.SaveChangesAsync(ct);
        }
    }

    internal static string DetermineRunStatus(RunPlan plan, IEnumerable<string> succeeded, int failures) =>
        DetermineRunStatus(plan.Expected, succeeded, failures);

    private static string DetermineRunStatus(IEnumerable<string> expected, IEnumerable<string> succeeded, int failures)
    {
        if (failures > 0)
        {
            return RunStatus.Failed;
        }

        return expected.Except(succeeded).Any() ? RunStatus.Partial : RunStatus.Complete;
    }

    private async Task<Dictionary<string, short>> RegisterParametersAsync(
        WeatherDbContext db, short datasetId, InputPlan plan, CancellationToken ct)
    {
        var definitions = DatasetDefinition.Current.Parameters;
        var codes = plan.Runs.SelectMany(r => r.Files).Select(f => f.ParameterCode).Distinct().ToArray();
        var known = await db.Parameters.AsNoTracking().Where(p => p.DatasetId == datasetId).ToDictionaryAsync(p => p.Code, ct);
        var missing = codes.Where(code => !known.ContainsKey(code)).Select(code => (code, definitions[code])).ToList();
        if (missing.Count > 0)
        {
            await store.InsertParametersIfMissingAsync(datasetId, missing, ct);
            known = await db.Parameters.AsNoTracking().Where(p => p.DatasetId == datasetId).ToDictionaryAsync(p => p.Code, ct);
        }

        foreach (var code in codes)
        {
            var p = known[code];
            var d = definitions[code];
            if (p.VariableName != d.VariableName || p.StandardName != (d.StandardName ?? d.LongName) ||
                p.Units != d.Units || p.CellMethods != d.CellMethods || p.LevelType != d.LevelType || !p.Levels.SequenceEqual(d.Levels))
            {
                throw new InvalidDataException($"Stored metadata differs for {code}.");
            }
        }

        return known.ToDictionary(p => p.Key, p => p.Value.Id);
    }

    private async Task RecordFailureAsync(int runId, MetOfficeFileName file, long sizeBytes, string error)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await store.RecordFileFailureAsync(runId, Path.GetFileName(file.Path), sizeBytes, error, timeout.Token);
        }
        catch (Exception ex) when (ex is Npgsql.NpgsqlException or OperationCanceledException)
        {
            LogFailureNotRecorded();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Run {Run}, coverage {Coverage}: {Rows}x{Cols} cells, {TilesPerField} tiles per field; {Files} files, {Gigabytes:F1} GB on disk")]
    private partial void LogRunStart(string run, string coverage, int rows, int cols, int tilesPerField, int files, double gigabytes);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Files} files to load ({AlreadyLoaded} files already loaded earlier)")]
    private partial void LogFilesPlanned(int files, int alreadyLoaded);

    [LoggerMessage(Level = LogLevel.Information, Message = "[{Done}/{Total}] {Parameter} T+{LeadMinutes}m: read {ReadMs} ms, encode {EncodeMs} ms, db {DbMs} ms, {Tiles} tiles")]
    private partial void LogFileDone(int done, int total, string parameter, int leadMinutes, int readMs, int encodeMs, int dbMs, int tiles);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Reason} failed {Parameter} T+{LeadMinutes}m (db {DbMs} ms)")]
    private partial void LogFileFailed(string reason, string parameter, int leadMinutes, long dbMs);

    [LoggerMessage(Level = LogLevel.Error, Message = "Commit uncertain for {File}. Replay the unchanged selection.")]
    private partial void LogUncertain(string file);

    [LoggerMessage(Level = LogLevel.Error, Message = "Could not record a failed file in ingested_file")]
    private partial void LogFailureNotRecorded();

    [LoggerMessage(Level = LogLevel.Information, Message = "Frozen and analysed partition {Partition} in {FreezeMs} ms")]
    private partial void LogPartitionFrozen(string partition, long freezeMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Post-load VACUUM (FREEZE, ANALYZE) failed on partition {Partition}; data load already succeeded")]
    private partial void LogPartitionFreezeFailed(string partition);
}
