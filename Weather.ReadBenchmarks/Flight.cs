using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Weather.Core;
using Weather.Data;

namespace Weather.ReadBenchmarks;

internal static class Flight
{
    private const int RefreshSeconds = 30;
    private const int FlightMinutes = 90;
    private const int Requests = FlightMinutes * 60 / RefreshSeconds;
    private static readonly string[] Codes = ["temperature_on_pressure_levels", "relative_humidity_on_pressure_levels",
        "wind_speed_on_pressure_levels", "wind_direction_on_pressure_levels"];
    private static readonly float[] PressuresPa = [25000, 30000];
    private readonly record struct Key(short Parameter, DateTime Time, int Y, int X);
    private sealed record Chunk(string Digest, float[][] Values);
    private sealed record Frame(CellRange Area, DateTime Hour);

    public static async Task RunAsync(NpgsqlDataSource source)
    {
        await using var db = Fixture.Open(source);
        var layout = await CoverageLayout.LoadAsync(db, "MissionLand", CancellationToken.None);
        var fields = await db.Parameters.Where(p => p.DatasetId == layout.Dataset.Id && Codes.Contains(p.Code))
            .ToDictionaryAsync(p => p.Id);
        if (fields.Count != Codes.Length)
        {
            throw new InvalidDataException("Missing flight parameters.");
        }

        var frames = Enumerable.Range(0, Requests).Select(refreshIndex => Route(refreshIndex)).ToArray();
        var expected = ReadSource(fields.Values, frames);
        await using var connection = await source.OpenConnectionAsync();
        foreach (var reuse in new[] { false, true })
        {
            await MeasureAsync(connection, layout, fields, frames, expected, reuse);
        }
    }

    private static Frame Route(int refreshIndex)
    {
        const double Latitude = 30;
        const double StartLongitude = -57;
        const double HalfBoxKm = 100d / 2;
        const double CruiseKnots = 450;
        const double KmPerNauticalMile = 1.852;
        const double KmPerDegree = 111.195; // Spherical approximation at the equator.
        var kmPerDegreeLongitude = KmPerDegree * Math.Cos(Latitude * Math.PI / 180);
        var elapsed = TimeSpan.FromSeconds(refreshIndex * RefreshSeconds);
        var distanceKm = elapsed.TotalHours * CruiseKnots * KmPerNauticalMile;
        var longitude = StartLongitude + distanceKm / kmPerDegreeLongitude;
        var box = new BoundingBox(Latitude - HalfBoxKm / KmPerDegree, Latitude + HalfBoxKm / KmPerDegree,
            longitude - HalfBoxKm / kmPerDegreeLongitude, longitude + HalfBoxKm / kmPerDegreeLongitude);
        // Start at 05:15 UTC so the flight crosses the 06Z forecast boundary.
        var timeOfDay = new TimeSpan(5, 15, 0) + elapsed;
        var firstForecastHour = Fixture.Start.AddHours(Math.Floor(timeOfDay.TotalHours));
        return new(GlobalGrid.RangeFor(box), firstForecastHour);
    }

    // Read a strip once per parameter and hour. Only source comparison uses this oracle.
    private static Dictionary<(short, DateTime, int), float[]> ReadSource(IEnumerable<Parameter> fields, Frame[] frames)
    {
        var strip = frames[0].Area with { J1 = frames[^1].Area.J1 };
        var result = new Dictionary<(short, DateTime, int), float[]>();
        foreach (var field in fields)
        {
            // The two bracketing hours change from 05Z/06Z to 06Z/07Z during the flight.
            for (var hour = 5; hour <= 7; hour++)
            {
                var validTime = Fixture.Start.AddHours(hour);
                // The 06Z field is the last lead of the 00Z run. The 07Z field starts the next run.
                var leadHours = (hour - 1) % 6 + 1;
                var cycle = MetOfficeFileName.FormatTime(validTime.AddHours(-leadHours));
                var name = $"{MetOfficeFileName.FormatTime(validTime)}-PT{leadHours:0000}H00M-{field.Code}.nc";
                using var slab = NetCdfFieldReader.ReadSlab(Path.Combine("data", "raw", cycle, name), strip);
                if (!field.Levels.SequenceEqual(slab.Info.Levels))
                {
                    throw new InvalidDataException($"Wrong levels for {field.Code}");
                }

                for (var pressureIndex = 0; pressureIndex < PressuresPa.Length; pressureIndex++)
                {
                    result.Add((field.Id, validTime, pressureIndex), slab.LevelSpan(Array.IndexOf(field.Levels, PressuresPa[pressureIndex])).ToArray());
                }
            }
        }

        return result;
    }

    private static async Task MeasureAsync(NpgsqlConnection connection, CoverageLayout layout,
        Dictionary<short, Parameter> fields, Frame[] frames,
        Dictionary<(short, DateTime, int), float[]> expected, bool reuse)
    {
        var latenciesMs = new List<double>();
        long payloadBytes = 0;
        var fetched = 0;
        var reused = 0;
        var cache = new Dictionary<Key, Chunk>();
        // One statement per refresh. Recheck the publication even when the whole box is cached.
        await using var command = new NpgsqlCommand("""
            SELECT t.parameter_id, t.valid_time, t.tile_y, t.tile_x, t.level_count, a.source_sha256,
                   CASE WHEN t.tile_y BETWEEN $9 AND $10 AND t.tile_x BETWEEN $11 AND $12
                             AND a.source_sha256 = ANY($13) THEN NULL ELSE t.data END
            FROM field_availability a JOIN tile t USING (coverage_id, parameter_id, valid_time, reference_time)
            WHERE t.coverage_id = $1 AND t.parameter_id = ANY($2) AND t.valid_time BETWEEN $3 AND $4
              AND t.tile_y BETWEEN $5 AND $6 AND t.tile_x BETWEEN $7 AND $8
            """, connection);
        var parameterIds = fields.Keys.ToArray();
        var previousBounds = (Y0: 0, Y1: -1, X0: 0, X1: -1);
        for (var refreshIndex = -1; refreshIndex < frames.Length; refreshIndex++)
        {
            var (area, firstForecastHour) = frames[Math.Max(refreshIndex, 0)];
            var start = Stopwatch.GetTimestamp();
            var bounds = TileScheme.TileRange(area);
            command.Parameters.Clear();
            foreach (var value in new object[] { layout.Coverage.Id, parameterIds, firstForecastHour, firstForecastHour.AddHours(1),
                bounds.Y0, bounds.Y1, bounds.X0, bounds.X1, previousBounds.Y0, previousBounds.Y1, previousBounds.X0, previousBounds.X1,
                cache.Values.Select(v => v.Digest).Distinct().ToArray() })
            {
                command.Parameters.AddWithValue(value);
            }

            var nextCache = new Dictionary<Key, Chunk>();
            var output = new Dictionary<(short, DateTime, int), float[]>();
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    var key = new Key(reader.GetInt16(0), reader.GetDateTime(1), reader.GetInt16(2), reader.GetInt16(3));
                    var digest = reader.GetString(5);
                    Chunk chunk;
                    if (reader.IsDBNull(6))
                    {
                        chunk = cache[key];
                        if (chunk.Digest != digest)
                        {
                            throw new InvalidDataException("Cached revision mismatch.");
                        }

                        reused++;
                    }
                    else
                    {
                        var payload = reader.GetFieldValue<byte[]>(6);
                        var codec = new TileCodec(reader.GetInt16(4), payload);
                        var values = new float[PressuresPa.Length][];
                        for (var pressureIndex = 0; pressureIndex < values.Length; pressureIndex++)
                        {
                            values[pressureIndex] = new float[TileScheme.TileHeight * TileScheme.TileWidth];
                            codec.DecodeLevel(Array.IndexOf(fields[key.Parameter].Levels, PressuresPa[pressureIndex]), values[pressureIndex]);
                        }

                        chunk = new(digest, values);
                        if (refreshIndex >= 0)
                        {
                            payloadBytes += payload.Length;
                            fetched++;
                        }
                    }

                    nextCache.Add(key, chunk);
                    for (var pressureIndex = 0; pressureIndex < PressuresPa.Length; pressureIndex++)
                    {
                        var layer = (key.Parameter, key.Time, pressureIndex);
                        if (!output.TryGetValue(layer, out var cells))
                        {
                            cells = new float[area.Rows * area.Cols];
                            output.Add(layer, cells);
                        }

                        TileScheme.CopyLevelIntoArea(key.Y, key.X, chunk.Values[pressureIndex], area, cells);
                    }
                }
            }

            if (refreshIndex >= 0)
            {
                if (reuse)
                {
                    previousBounds = bounds;
                    cache = nextCache;
                }

                latenciesMs.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }

            var expectedTileCount = (bounds.Y1 - bounds.Y0 + 1) * (bounds.X1 - bounds.X0 + 1) * fields.Count * 2;
            if (nextCache.Count != expectedTileCount)
            {
                throw new InvalidDataException("Incomplete flight box.");
            }

            var stripWidth = frames[^1].Area.J1 - frames[0].Area.J0 + 1;
            foreach (var (layer, cells) in output)
            {
                var source = expected[layer];
                for (var cellIndex = 0; cellIndex < cells.Length; cellIndex++)
                {
                    var value = source[cellIndex / area.Cols * stripWidth + area.J0 - frames[0].Area.J0 + cellIndex % area.Cols];
                    if (BitConverter.SingleToInt32Bits(cells[cellIndex]) != BitConverter.SingleToInt32Bits(value == 0 ? 0f : value))
                    {
                        throw new InvalidDataException($"Source mismatch at refresh {refreshIndex}, layer {layer}.");
                    }
                }
            }
        }

        latenciesMs.Sort();
        double Percentile(double percentile) => latenciesMs[(int)Math.Ceiling(latenciesMs.Count * percentile) - 1];
        Console.WriteLine($"reuse={reuse} requests={latenciesMs.Count} p50={Percentile(0.50):F3}ms p95={Percentile(0.95):F3}ms " +
            $"p99={Percentile(0.99):F3}ms fetched={fetched} reused={reused} payload={payloadBytes} bytes");
    }
}
