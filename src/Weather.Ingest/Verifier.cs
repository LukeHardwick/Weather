using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Weather.Core;
using Weather.Data;

namespace Weather.Ingest;

/// <summary>
/// Checks stored tiles against the original files: reads the tiles from PostgreSQL and compares every
/// cell, level and lead time with the values PureHDF reads from the .nc file.
/// Values are stored as float32 exactly as read, so every value must be identical (NaN stays NaN).
/// Fails if nothing could be checked, if a file's run is missing or not complete, or if a field has the wrong
/// number of tiles.
/// </summary>
public sealed partial class Verifier(IDbContextFactory<WeatherDbContext> dbFactory, IOptions<IngestOptions> options, ILogger<Verifier> logger)
{
    public async Task<bool> RunAsync(string inputDir, int sampleFiles, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var layout = await CoverageLayout.LoadAsync(db, options.Value.Coverage, ct);
        var scheme = layout.Scheme;
        var parameters = await db.Parameters.Where(p => p.DatasetId == layout.Dataset.Id).ToDictionaryAsync(p => p.Code, ct);
        var runs = await db.ModelRuns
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

            var leadMinutes = checked((short)f.LeadMinutes);
            var tiles = await db.Tiles.AsNoTracking()
                .Where(t => t.ReferenceTime == run.ReferenceTime && t.RunId == run.Id && t.ParameterId == p.Id && t.LeadMinutes == leadMinutes)
                .ToListAsync(ct);
            if (tiles.Count != layout.TilesPerField)
            {
                LogWrongTileCount(name, tiles.Count, layout.TilesPerField);
                allOk = false;
                continue;
            }

            var range = layout.Range;
            using var original = NetCdfFieldReader.ReadSlab(f.Path, range);
            var expectedTileBytes = original.LevelCount * scheme.TileHeight * scheme.TileWidth * sizeof(float);
            long compared = 0, mismatches = 0;
            double maxErr = 0;
            var shapeValid = true;
            foreach (var t in tiles)
            {
                if (t.LevelCount != original.LevelCount || t.Data.Length != expectedTileBytes)
                {
                    LogWrongTileShape(name, t.TileY, t.TileX, t.LevelCount, original.LevelCount, t.Data.Length, expectedTileBytes);
                    shapeValid = false;
                    break;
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
                            var row = t.TileY * scheme.TileHeight + y - range.I0;
                            var col = t.TileX * scheme.TileWidth + x - range.J0;
                            var expected = expectedLevel[row * range.Cols + col];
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

            var ok = shapeValid && mismatches == 0;
            allOk &= ok;
            if (ok)
            {
                LogMatch(name, compared);
            }
            else if (shapeValid)
            {
                LogMismatch(name, compared, mismatches, maxErr, p.Units);
            }
        }

        if (allOk)
        {
            LogAllMatch(files.Count);
        }

        return allOk;
    }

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

    [LoggerMessage(Level = LogLevel.Information, Message = "OK {File}: {Values:N0} values, all identical")]
    private partial void LogMatch(string file, long values);

    [LoggerMessage(Level = LogLevel.Error, Message = "MISMATCH {File}: {Mismatches:N0} of {Values:N0} values differ, max abs error {MaxError:G3} {Units}")]
    private partial void LogMismatch(string file, long values, long mismatches, double maxError, string units);

    [LoggerMessage(Level = LogLevel.Information, Message = "All {Files} sampled files match exactly")]
    private partial void LogAllMatch(int files);
}
