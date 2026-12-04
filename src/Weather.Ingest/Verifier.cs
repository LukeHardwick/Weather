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
/// number of tiles. Wind speed/direction files are not checked here (they are stored as derived u/v).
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

        var matching = Ingester.FilterFiles(
                Directory.EnumerateFiles(inputDir, "*.nc", SearchOption.AllDirectories)
                    .Select(MetOfficeFileName.TryParse)
                    .OfType<MetOfficeFileName>(),
                options.Value)
            .Where(f => !Ingester.WindSourceCodes.Contains(f.ParameterCode))
            .ToList();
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

            var block = (short)scheme.BlockOf(f.LeadMinutes);
            var tiles = await db.Tiles.AsNoTracking()
                .Where(t => t.ReferenceTime == run.ReferenceTime && t.RunId == run.Id && t.ParameterId == p.Id && t.Block == block
                            && t.LeadMinutes.Contains(f.LeadMinutes))
                .ToListAsync(ct);
            if (tiles.Count != layout.TilesPerField)
            {
                LogWrongTileCount(name, tiles.Count, layout.TilesPerField);
                allOk = false;
                continue;
            }

            var range = layout.Range;
            using var original = NetCdfFieldReader.ReadSlab(f.Path, range);
            long compared = 0, mismatches = 0;
            double maxErr = 0;
            foreach (var t in tiles)
            {
                var l = Array.IndexOf(t.LeadMinutes, f.LeadMinutes);
                var values = TileData.Values(t.Data);
                for (var k = 0; k < t.LevelCount; k++)
                {
                    var expectedLevel = original.LevelSpan(k);
                    for (var y = 0; y < scheme.TileNy; y++)
                    {
                        for (var x = 0; x < scheme.TileNx; x++)
                        {
                            var stored = values[scheme.ValueIndex(l, t.LevelCount, k, y, x)];
                            var row = t.TileY * scheme.TileNy + y - range.I0;
                            var col = t.TileX * scheme.TileNx + x - range.J0;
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

            var ok = mismatches == 0;
            allOk &= ok;
            if (ok)
            {
                LogMatch(name, compared);
            }
            else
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Nothing to check: no Met Office .nc files (other than wind speed/direction) match the configured filters in {Folder}")]
    private partial void LogNothingToCheck(string folder);

    [LoggerMessage(Level = LogLevel.Error, Message = "NOT LOADED {File}: run for coverage {Coverage} is {Status}")]
    private partial void LogRunNotLoaded(string file, string coverage, string status);

    [LoggerMessage(Level = LogLevel.Error, Message = "UNKNOWN {File}: parameter {Parameter} was never loaded")]
    private partial void LogUnknownParameter(string file, string parameter);

    [LoggerMessage(Level = LogLevel.Error, Message = "MISSING TILES {File}: {Found} tiles, expected {Expected}")]
    private partial void LogWrongTileCount(string file, int found, int expected);

    [LoggerMessage(Level = LogLevel.Information, Message = "OK {File}: {Values:N0} values, all identical")]
    private partial void LogMatch(string file, long values);

    [LoggerMessage(Level = LogLevel.Error, Message = "MISMATCH {File}: {Mismatches:N0} of {Values:N0} values differ, max abs error {MaxError:G3} {Units}")]
    private partial void LogMismatch(string file, long values, long mismatches, double maxError, string units);

    [LoggerMessage(Level = LogLevel.Information, Message = "All {Files} sampled files match exactly")]
    private partial void LogAllMatch(int files);
}
