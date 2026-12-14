using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Weather.Core;
using Weather.Data;

namespace Weather.Ingest;

/// <summary>
/// Checks stored tiles (both dynamic <c>tile</c> and <c>static_tile</c>) against the original NetCDF files:
/// streams bands so World verification stays bounded in memory and compares every cell and level bit-for-bit
/// (NaN stays NaN). Recognises dynamic slots superseded by a newer model run (<c>tile.reference_time &gt; file.ReferenceTime</c>).
/// Fails if nothing could be checked, if a file's run is missing or not complete, or if a field has missing tiles.
/// </summary>
public sealed partial class Verifier(IDbContextFactory<WeatherDbContext> dbFactory, IOptions<IngestOptions> options, ILogger<Verifier> logger)
{
    public async Task<bool> RunAsync(string inputDir, int sampleFiles, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var layout = await CoverageLayout.LoadAsync(db, options.Value.Coverage, ct);
        var scheme = layout.Scheme;
        var parameters = await db.Parameters.AsNoTracking()
            .Where(p => p.DatasetId == layout.Dataset.Id)
            .ToDictionaryAsync(p => p.Code, ct);
        var runs = await db.ModelRuns.AsNoTracking()
            .Where(r => r.DatasetId == layout.Dataset.Id && r.CoverageId == layout.Coverage.Id)
            .ToDictionaryAsync(r => r.ReferenceTime, ct);

        var matching = Ingester.DiscoverFiles(inputDir, options.Value);
        var duplicates = Ingester.FindDuplicates(matching);
        if (duplicates.Count > 0)
        {
            LogDuplicateFiles(Ingester.DescribeDuplicates(duplicates));
            return false;
        }

        var files = matching
            .Shuffle()
            .Take(sampleFiles)
            .ToList();
        if (files.Count == 0)
        {
            LogNothingToCheck(inputDir);
            return false;
        }

        var allOk = true;
        foreach (var f in files)
        {
            var name = Path.GetFileName(f.Path);
            if (!runs.TryGetValue(f.ReferenceTime, out var run) || run.Status != "complete")
            {
                LogRunNotLoaded(name, layout.Coverage.Name, run?.Status ?? "missing");
                allOk = false;
                continue;
            }

            if (!parameters.TryGetValue(f.ParameterCode, out var p))
            {
                LogUnknownParameter(name, f.ParameterCode);
                allOk = false;
                continue;
            }

            var isStatic = Ingester.IsStaticParameter(f.ParameterCode);
            var ok = await VerifyFileAsync(db, layout, scheme, f, p, isStatic, ct);
            allOk &= ok;
        }

        if (allOk)
        {
            LogAllMatch(files.Count);
        }

        return allOk;
    }

    private async Task<bool> VerifyFileAsync(
        WeatherDbContext db,
        CoverageLayout layout,
        TileScheme scheme,
        MetOfficeFileName file,
        Parameter param,
        bool isStatic,
        CancellationToken ct)
    {
        var name = Path.GetFileName(file.Path);
        var coverageId = layout.Coverage.Id;
        var levelCount = Math.Max(1, param.Levels.Length);
        var bands = Ingester.SplitBands(layout.Range, scheme, levelCount);

        using var nc = NetCdfFieldReader.Open(file.Path);
        long compared = 0, mismatches = 0;
        double maxErr = 0;

        foreach (var band in bands)
        {
            var (ty0, ty1, tx0, tx1) = scheme.TileRange(band);
            var expectedBandTiles = (ty1 - ty0 + 1) * (tx1 - tx0 + 1);
            var tiles = isStatic
                ? await db.StaticTiles.AsNoTracking()
                    .Where(t => t.CoverageId == coverageId && t.ParameterId == param.Id
                        && t.TileY >= ty0 && t.TileY <= ty1 && t.TileX >= tx0 && t.TileX <= tx1)
                    .Select(t => new StoredTile(t.TileY, t.TileX, t.LevelCount, t.ReferenceTime, t.Data))
                    .ToListAsync(ct)
                : await db.Tiles.AsNoTracking()
                    .Where(t => t.CoverageId == coverageId && t.ParameterId == param.Id && t.ValidTime == file.ValidTime
                        && t.TileY >= ty0 && t.TileY <= ty1 && t.TileX >= tx0 && t.TileX <= tx1)
                    .Select(t => new StoredTile(t.TileY, t.TileX, t.LevelCount, t.ReferenceTime, t.Data))
                    .ToListAsync(ct);

            if (tiles.Count != expectedBandTiles)
            {
                LogWrongTileCount(name, tiles.Count, expectedBandTiles);
                return false;
            }

            if (!isStatic && tiles.Any(t => t.ReferenceTime > file.ReferenceTime))
            {
                var newerRef = tiles.Max(t => t.ReferenceTime);
                LogSuperseded(name, newerRef);
                return true;
            }

            using var original = nc.ReadSlab(band);
            var expectedTileBytes = original.LevelCount * scheme.TileHeight * scheme.TileWidth * sizeof(float);
            foreach (var t in tiles)
            {
                if (t.LevelCount != original.LevelCount || t.Data.Length != expectedTileBytes)
                {
                    LogWrongTileShape(name, t.TileY, t.TileX, t.LevelCount, original.LevelCount, t.Data.Length, expectedTileBytes);
                    return false;
                }

                var values = TileData.Values(t.Data);
                for (var k = 0; k < t.LevelCount; k++)
                {
                    var expectedLevel = original.LevelSpan(k);
                    for (var y = 0; y < scheme.TileHeight; y++)
                    {
                        for (var x = 0; x < scheme.TileWidth; x++)
                        {
                            var stored = values[scheme.ValueIndex(k, y, x)];
                            var row = t.TileY * scheme.TileHeight + y - band.I0;
                            var col = t.TileX * scheme.TileWidth + x - band.J0;
                            var expected = expectedLevel[row * band.Cols + col];
                            compared++;

                            // Values are stored exactly: NaN must stay NaN and everything else must be equal.
                            if (stored.Equals(expected))
                            {
                                continue;
                            }

                            mismatches++;
                            if (float.IsFinite(stored) && float.IsFinite(expected))
                            {
                                maxErr = Math.Max(maxErr, Math.Abs(stored - expected));
                            }
                        }
                    }
                }
            }
        }

        if (mismatches == 0)
        {
            LogMatch(name, compared);
            return true;
        }

        LogMismatch(name, compared, mismatches, maxErr, param.Units);
        return false;
    }

    private sealed record StoredTile(short TileY, short TileX, short LevelCount, DateTime ReferenceTime, byte[] Data);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Message}")]
    private partial void LogDuplicateFiles(string message);

    [LoggerMessage(Level = LogLevel.Error, Message = "Nothing to check: no Met Office .nc files match the configured filters in {Folder}")]
    private partial void LogNothingToCheck(string folder);

    [LoggerMessage(Level = LogLevel.Error, Message = "NOT LOADED {File}: run for coverage {Coverage} is {Status}")]
    private partial void LogRunNotLoaded(string file, string coverage, string status);

    [LoggerMessage(Level = LogLevel.Error, Message = "UNKNOWN {File}: parameter {Parameter} was never loaded")]
    private partial void LogUnknownParameter(string file, string parameter);

    [LoggerMessage(Level = LogLevel.Error, Message = "MISSING TILES {File}: {Found} tiles, expected {Expected}")]
    private partial void LogWrongTileCount(string file, int found, int expected);

    [LoggerMessage(Level = LogLevel.Error, Message = "BAD TILE SHAPE {File} ({TileY},{TileX}): {Levels} levels ({Bytes} B), expected {ExpectedLevels} ({ExpectedBytes} B)")]
    private partial void LogWrongTileShape(string file, short tileY, short tileX, short levels, int expectedLevels, int bytes, int expectedBytes);

    [LoggerMessage(Level = LogLevel.Information, Message = "SUPERSEDED {File}: slot now owned by newer run {NewerRun:yyyyMMdd'T'HHmm'Z'}")]
    private partial void LogSuperseded(string file, DateTime newerRun);

    [LoggerMessage(Level = LogLevel.Information, Message = "OK {File}: {Values:N0} values, all identical")]
    private partial void LogMatch(string file, long values);

    [LoggerMessage(Level = LogLevel.Error, Message = "MISMATCH {File}: {Mismatches:N0} of {Values:N0} values differ, max abs error {MaxError:G3} {Units}")]
    private partial void LogMismatch(string file, long values, long mismatches, double maxError, string units);

    [LoggerMessage(Level = LogLevel.Information, Message = "All {Files} sampled files match exactly")]
    private partial void LogAllMatch(int files);
}
