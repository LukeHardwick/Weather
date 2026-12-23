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
            .Where(p => p.DatasetId == layout.Dataset.Id)
            .ToDictionaryAsync(p => p.Code, ct);
        var references = plan.Runs.Select(r => r.ReferenceTime).ToArray();
        var runs = await db.ModelRuns.AsNoTracking()
            .Where(r => r.DatasetId == layout.Dataset.Id && r.CoverageId == layout.Coverage.Id && references.Contains(r.ReferenceTime))
            .ToDictionaryAsync(r => r.ReferenceTime, ct);

        var files = plan.Runs.SelectMany(r => r.Files).ToList();
        if (files.Count == 0)
        {
            return false;
        }

        var allOk = true;
        foreach (var f in files)
        {
            var name = Path.GetFileName(f.Path);
            if (!runs.TryGetValue(f.ReferenceTime, out var run) || (run.Status != RunStatus.Complete && !(subset && run.Status == RunStatus.Partial)))
            {
                LogRunNotLoaded(name, layout.Coverage.Name, run?.Status ?? "missing");
                allOk = false;
                continue;
            }

            // One consistent snapshot for the outcome, publication and all World bands of this field.
            await using var snapshot = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
            var revision = plan.Revisions[f.Path];
            revision.Stamp.Check(f.Path);
            if (!await db.IngestedFiles.AnyAsync(i => i.RunId == run.Id && i.FileName == name &&
                i.SourceSha256 == revision.Sha256 && (i.Status == FileOutcome.Ok || i.Status == FileOutcome.Superseded), ct))
            {
                LogRunNotLoaded(name, layout.Coverage.Name, "missing or changed source revision");
                allOk = false;
                continue;
            }

            if (!parameters.TryGetValue(f.ParameterCode, out var p))
            {
                LogUnknownParameter(name, f.ParameterCode);
                allOk = false;
                continue;
            }

            var field = DatasetDefinition.Current.Parameters[f.ParameterCode];
            PublishedField? published = field.IsStatic
                ? await db.StaticAvailability.AsNoTracking().SingleOrDefaultAsync(a =>
                    a.CoverageId == layout.Coverage.Id && a.ParameterId == p.Id, ct)
                : await db.FieldAvailability.AsNoTracking().SingleOrDefaultAsync(a =>
                    a.CoverageId == layout.Coverage.Id && a.ParameterId == p.Id && a.ValidTime == f.ValidTime, ct);
            if (published is null || !ValidPublication(published, f, field, revision, layout, p))
            {
                LogRunNotLoaded(name, layout.Coverage.Name, "missing or inconsistent field availability");
                allOk = false;
                continue;
            }

            var ok = await VerifyFileAsync(db, layout, f, p, published, ct);
            await snapshot.CommitAsync(ct);
            allOk &= ok;
        }

        if (allOk)
        {
            LogVerified(files.Count);
        }

        return allOk;
    }

    private static bool ValidPublication(PublishedField published, MetOfficeFileName file, FieldDefinition field,
        SourceRevision revision, CoverageLayout layout, Parameter parameter)
    {
        if (published.TileCount != layout.TilesPerField || published.LevelCount != field.LevelCount ||
            !parameter.Levels.SequenceEqual(field.Levels))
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
        Parameter param, PublishedField published, CancellationToken ct)
    {
        var name = Path.GetFileName(file.Path);
        var scheme = layout.Scheme;
        var superseded = published is FieldAvailability && published.ReferenceTime > file.ReferenceTime;
        using var nc = superseded ? null : NetCdfFieldReader.Open(file.Path);
        var comparison = new Comparison();

        foreach (var band in scheme.SplitBands(layout.Range, published.LevelCount))
        {
            var tiles = await LoadBandAsync(db, layout, published, band, ct);
            if (!ValidateTiles(name, layout, band, published, tiles))
            {
                return false;
            }

            // A newer forecast has no comparable source here. Still validate every band of the winner.
            if (nc is not null)
            {
                using var original = nc.ReadSlab(band);
                CompareValues(scheme, original, tiles, comparison);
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

        LogMismatch(name, comparison.Compared, comparison.Mismatches, comparison.MaxError, param.Units);
        return false;
    }

    private static Task<List<StoredTile>> LoadBandAsync(WeatherDbContext db, CoverageLayout layout,
        PublishedField published, CellRange band, CancellationToken ct)
    {
        var (ty0, ty1, tx0, tx1) = layout.Scheme.TileRange(band);
        var coverageId = published.CoverageId;
        var parameterId = published.ParameterId;
        return published is FieldAvailability forecast
            ? db.Tiles.AsNoTracking()
                .Where(t => t.CoverageId == coverageId && t.ParameterId == parameterId && t.ValidTime == forecast.ValidTime
                    && t.TileY >= ty0 && t.TileY <= ty1 && t.TileX >= tx0 && t.TileX <= tx1)
                .Select(t => new StoredTile(t.TileY, t.TileX, t.LevelCount, t.ReferenceTime, t.Data))
                .ToListAsync(ct)
            : db.StaticTiles.AsNoTracking()
                .Where(t => t.CoverageId == coverageId && t.ParameterId == parameterId
                    && t.TileY >= ty0 && t.TileY <= ty1 && t.TileX >= tx0 && t.TileX <= tx1)
                .Select(t => new StoredTile(t.TileY, t.TileX, t.LevelCount, t.ReferenceTime, t.Data))
                .ToListAsync(ct);
    }

    private bool ValidateTiles(string name, CoverageLayout layout, CellRange band,
        PublishedField published, List<StoredTile> tiles)
    {
        var scheme = layout.Scheme;
        var expectedBandTiles = band.Rows / scheme.TileHeight * (band.Cols / scheme.TileWidth);
        if (tiles.Count != expectedBandTiles)
        {
            LogWrongTileCount(name, tiles.Count, expectedBandTiles);
            return false;
        }

        if (tiles.Any(t => t.ReferenceTime != published.ReferenceTime))
        {
            LogRunNotLoaded(name, layout.Coverage.Name, "tile provenance differs from availability");
            return false;
        }

        foreach (var tile in tiles)
        {
            if (tile.LevelCount != published.LevelCount || !TileCodec.IsValidLength(scheme, tile.LevelCount, tile.Data.Length))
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

    private static void CompareValues(TileScheme scheme, FieldSlab original, List<StoredTile> tiles, Comparison result)
    {
        var band = original.Range;
        var values = new float[scheme.TileHeight * scheme.TileWidth];
        foreach (var t in tiles)
        {
            var codec = new TileCodec(scheme, t.LevelCount, t.Data);
            for (var k = 0; k < t.LevelCount; k++)
            {
                codec.DecodeLevel(k, values);
                var expectedLevel = original.LevelSpan(k);
                for (var y = 0; y < scheme.TileHeight; y++)
                {
                    for (var x = 0; x < scheme.TileWidth; x++)
                    {
                        var stored = values[y * scheme.TileWidth + x];
                        var row = t.TileY * scheme.TileHeight + y - band.I0;
                        var col = t.TileX * scheme.TileWidth + x - band.J0;
                        var expected = expectedLevel[row * band.Cols + col];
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
