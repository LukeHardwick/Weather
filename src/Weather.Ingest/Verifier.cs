using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Weather.Core;
using Weather.Data;

namespace Weather.Ingest;

/// <summary>
/// Checks stored tiles (both dynamic <c>tile</c> and <c>static_tile</c>) against the original NetCDF files:
/// streams bands so World verification stays bounded in memory and compares every cell and level bit-for-bit
/// after signed-zero normalisation (including NaN payload bits). Recognises dynamic slots superseded by a newer model run (<c>tile.reference_time &gt; file.ReferenceTime</c>).
/// Fails if nothing could be checked, if a file's run is missing or not complete, or if a field has missing tiles.
/// </summary>
public sealed partial class Verifier(IDbContextFactory<WeatherDbContext> dbFactory, IOptions<IngestOptions> options, ILogger<Verifier> logger)
{
    // Only the source is normalised. A persisted negative zero is a writer defect.
    internal static bool MatchesSource(float stored, float source) =>
        BitConverter.SingleToInt32Bits(stored) == BitConverter.SingleToInt32Bits(source == 0 ? 0f : source);

    internal async Task<bool> RunAsync(InputPlan plan, bool subset, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var layout = await CoverageLayout.LoadAsync(db, options.Value.Coverage, ct);
        var parameters = await db.Parameters.AsNoTracking()
            .Where(parameter => parameter.DatasetId == layout.Dataset.Id)
            .ToDictionaryAsync(parameter => parameter.Code, ct);
        var references = plan.Runs.Select(run => run.Plan.ReferenceTime).ToArray();
        var runs = await db.ModelRuns.AsNoTracking()
            .Where(run => run.DatasetId == layout.Dataset.Id && run.CoverageId == layout.Coverage.Id && references.Contains(run.ReferenceTime))
            .ToDictionaryAsync(run => run.ReferenceTime, ct);

        var files = plan.Runs.SelectMany(run => run.Files).ToList();
        if (files.Count == 0)
        {
            return false;
        }

        var allFilesMatch = true;
        foreach (var (file, field, revision, fieldInfo, _) in files)
        {
            var name = Path.GetFileName(file.Path);
            if (!runs.TryGetValue(file.ReferenceTime, out var run) || (run.Status != RunStatus.Complete && !(subset && run.Status == RunStatus.Partial)))
            {
                LogRunNotLoaded(name, layout.Coverage.Name, run?.Status ?? "missing");
                allFilesMatch = false;
                continue;
            }

            // One consistent snapshot for the outcome, publication and all World bands of this field.
            await using var snapshot = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
            revision.Stamp.Check(file.Path);
            if (!await db.IngestedFiles.AnyAsync(outcome => outcome.RunId == run.Id && outcome.FileName == name &&
                outcome.SourceSha256 == revision.Sha256 && (outcome.Status == FileOutcome.Ok || outcome.Status == FileOutcome.Superseded), ct))
            {
                LogRunNotLoaded(name, layout.Coverage.Name, "missing or changed source revision");
                allFilesMatch = false;
                continue;
            }

            if (!parameters.TryGetValue(file.ParameterCode, out var parameter))
            {
                LogUnknownParameter(name, file.ParameterCode);
                allFilesMatch = false;
                continue;
            }

            PublishedField? published = field.IsStatic
                ? await db.StaticAvailability.AsNoTracking().SingleOrDefaultAsync(availability =>
                    availability.CoverageId == layout.Coverage.Id && availability.ParameterId == parameter.Id, ct)
                : await db.FieldAvailability.AsNoTracking().SingleOrDefaultAsync(availability =>
                    availability.CoverageId == layout.Coverage.Id && availability.ParameterId == parameter.Id && availability.ValidTime == file.ValidTime, ct);
            if (published is null || !parameter.Matches(fieldInfo) ||
                !ValidPublication(published, file, field, revision, layout, fieldInfo.LevelCount))
            {
                LogRunNotLoaded(name, layout.Coverage.Name, "missing or inconsistent field availability");
                allFilesMatch = false;
                continue;
            }

            var fileMatches = await VerifyFileAsync(db, layout, file, parameter, published, ct);
            await snapshot.CommitAsync(ct);
            allFilesMatch &= fileMatches;
        }

        if (allFilesMatch)
        {
            LogVerified(files.Count);
        }

        return allFilesMatch;
    }

    private static bool ValidPublication(PublishedField published, MetOfficeFileName file, FieldDefinition field,
        SourceRevision revision, CoverageLayout layout, int levels)
    {
        if (published.TileCount != layout.TilesPerField || published.LevelCount != levels)
        {
            return false;
        }

        if (published.ReferenceTime == file.ReferenceTime && published.SourceSha256 != revision.Sha256)
        {
            return false;
        }

        if (published is FieldAvailability forecast)
        {
            var interval = field.IntervalSeconds;
            return forecast.ReferenceTime >= file.ReferenceTime &&
                forecast.IntervalStart == (interval is int seconds ? file.ValidTime.AddSeconds(-seconds) : null) &&
                forecast.IntervalEnd == (interval.HasValue ? file.ValidTime : null);
        }

        return field.IsStatic;
    }

    private async Task<bool> VerifyFileAsync(WeatherDbContext db, CoverageLayout layout, MetOfficeFileName file,
        Parameter parameter, PublishedField published, CancellationToken ct)
    {
        var name = Path.GetFileName(file.Path);
        var superseded = published is FieldAvailability && published.ReferenceTime > file.ReferenceTime;
        using var sourceFile = superseded ? null : NetCdfFieldReader.Open(file.Path);
        var comparison = new Comparison();

        foreach (var band in TileScheme.SplitBands(layout.Range, published.LevelCount))
        {
            var tiles = await LoadBandAsync(db, layout, published, band, ct);
            if (!ValidateTiles(name, layout, band, published, tiles))
            {
                return false;
            }

            // A newer forecast has no comparable source here. Still validate every band of the winner.
            if (sourceFile is not null)
            {
                using var original = sourceFile.ReadSlab(band);
                CompareValues(original, tiles, comparison);
            }
        }

        if (superseded)
        {
            LogSuperseded(name, published.ReferenceTime);
            return true;
        }

        if (comparison.Mismatches == 0)
        {
            LogMatch(name, comparison.Compared);
            return true;
        }

        LogMismatch(name, comparison.Compared, comparison.Mismatches, comparison.MaxError, parameter.Units);
        return false;
    }

    private static Task<List<StoredTile>> LoadBandAsync(WeatherDbContext db, CoverageLayout layout,
        PublishedField published, CellRange band, CancellationToken ct)
    {
        var (firstTileY, lastTileY, firstTileX, lastTileX) = TileScheme.TileRange(band);
        var coverageId = published.CoverageId;
        var parameterId = published.ParameterId;
        return published is FieldAvailability forecast
            ? db.Tiles.AsNoTracking()
                .Where(tile => tile.CoverageId == coverageId && tile.ParameterId == parameterId && tile.ValidTime == forecast.ValidTime
                    && tile.TileY >= firstTileY && tile.TileY <= lastTileY && tile.TileX >= firstTileX && tile.TileX <= lastTileX)
                .Select(tile => new StoredTile(tile.TileY, tile.TileX, tile.LevelCount, tile.ReferenceTime, tile.Data))
                .ToListAsync(ct)
            : db.StaticTiles.AsNoTracking()
                .Where(tile => tile.CoverageId == coverageId && tile.ParameterId == parameterId
                    && tile.TileY >= firstTileY && tile.TileY <= lastTileY && tile.TileX >= firstTileX && tile.TileX <= lastTileX)
                .Select(tile => new StoredTile(tile.TileY, tile.TileX, tile.LevelCount, tile.ReferenceTime, tile.Data))
                .ToListAsync(ct);
    }

    private bool ValidateTiles(string name, CoverageLayout layout, CellRange band,
        PublishedField published, List<StoredTile> tiles)
    {
        var expectedBandTiles = band.Rows / TileScheme.TileHeight * (band.Cols / TileScheme.TileWidth);
        if (tiles.Count != expectedBandTiles)
        {
            LogWrongTileCount(name, tiles.Count, expectedBandTiles);
            return false;
        }

        if (tiles.Any(tile => tile.ReferenceTime != published.ReferenceTime))
        {
            LogRunNotLoaded(name, layout.Coverage.Name, "tile provenance differs from availability");
            return false;
        }

        foreach (var tile in tiles)
        {
            if (tile.LevelCount != published.LevelCount || !TileCodec.IsValidLength(tile.LevelCount, tile.Data.Length))
            {
                LogWrongTileShape(name, tile.TileY, tile.TileX, tile.LevelCount, published.LevelCount, tile.Data.Length);
                return false;
            }
        }

        return true;
    }

    private sealed class Comparison
    {
        public long Compared { get; set; }
        public long Mismatches { get; set; }
        public double MaxError { get; set; }
    }

    private static void CompareValues(FieldSlab original, List<StoredTile> tiles, Comparison result)
    {
        var band = original.Range;
        var values = new float[TileScheme.TileHeight * TileScheme.TileWidth];
        foreach (var tile in tiles)
        {
            var codec = new TileCodec(tile.LevelCount, tile.Data);
            for (var levelIndex = 0; levelIndex < tile.LevelCount; levelIndex++)
            {
                codec.DecodeLevel(levelIndex, values);
                var expectedLevel = original.LevelSpan(levelIndex);
                for (var tileRow = 0; tileRow < TileScheme.TileHeight; tileRow++)
                {
                    for (var tileColumn = 0; tileColumn < TileScheme.TileWidth; tileColumn++)
                    {
                        var stored = values[tileRow * TileScheme.TileWidth + tileColumn];
                        var bandRow = tile.TileY * TileScheme.TileHeight + tileRow - band.I0;
                        var bandColumn = tile.TileX * TileScheme.TileWidth + tileColumn - band.J0;
                        var expected = expectedLevel[bandRow * band.Cols + bandColumn];
                        result.Compared++;

                        if (MatchesSource(stored, expected))
                        {
                            continue;
                        }

                        result.Mismatches++;
                        if (float.IsFinite(stored) && float.IsFinite(expected))
                        {
                            result.MaxError = Math.Max(result.MaxError, Math.Abs(stored - expected));
                        }
                    }
                }
            }
        }
    }

    private sealed record StoredTile(short TileY, short TileX, short LevelCount, DateTime ReferenceTime, byte[] Data);

    [LoggerMessage(Level = LogLevel.Error, Message = "NOT LOADED {File}: run for coverage {Coverage} is {Status}")]
    private partial void LogRunNotLoaded(string file, string coverage, string status);

    [LoggerMessage(Level = LogLevel.Error, Message = "UNKNOWN {File}: parameter {Parameter} was never loaded")]
    private partial void LogUnknownParameter(string file, string parameter);

    [LoggerMessage(Level = LogLevel.Error, Message = "MISSING TILES {File}: {Found} tiles, expected {Expected}")]
    private partial void LogWrongTileCount(string file, int found, int expected);

    [LoggerMessage(Level = LogLevel.Error, Message = "BAD TILE SHAPE {File} ({TileY},{TileX}): {Levels} levels ({Bytes} B), expected {ExpectedLevels}")]
    private partial void LogWrongTileShape(string file, short tileY, short tileX, short levels, int expectedLevels, int bytes);

    [LoggerMessage(Level = LogLevel.Information, Message = "SUPERSEDED {File}: slot now owned by newer run {NewerRun:yyyyMMdd'T'HHmm'Z'}")]
    private partial void LogSuperseded(string file, DateTime newerRun);

    [LoggerMessage(Level = LogLevel.Information, Message = "OK {File}: {Values:N0} values, all identical")]
    private partial void LogMatch(string file, long values);

    [LoggerMessage(Level = LogLevel.Error, Message = "MISMATCH {File}: {Mismatches:N0} of {Values:N0} values differ, max abs error {MaxError:G3} {Units}")]
    private partial void LogMismatch(string file, long values, long mismatches, double maxError, string units);

    [LoggerMessage(Level = LogLevel.Information, Message = "Verification passed for {Files} sampled files")]
    private partial void LogVerified(int files);
}
