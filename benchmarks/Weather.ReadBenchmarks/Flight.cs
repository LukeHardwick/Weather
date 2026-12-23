using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Weather.Core;
using Weather.Data;

namespace Weather.ReadBenchmarks;

internal static class Flight
{
    private const int Requests = 180;
    private static readonly string[] Codes = ["temperature_on_pressure_levels", "relative_humidity_on_pressure_levels",
        "wind_speed_on_pressure_levels", "wind_direction_on_pressure_levels"];
    private static readonly float[] Pressures = [25000, 30000];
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

        var frames = Enumerable.Range(0, Requests).Select(i => Route(layout, i)).ToArray();
        var expected = ReadSource(fields.Values, frames);
        await using var connection = await source.OpenConnectionAsync();
        foreach (var reuse in new[] { false, true })
        {
            await MeasureAsync(connection, layout, fields, frames, expected, reuse);
        }
    }

    private static Frame Route(CoverageLayout layout, int index)
    {
        const double Latitude = 30;
        const double KmPerDegree = 111.195;
        var kmPerLongitude = KmPerDegree * Math.Cos(Latitude * Math.PI / 180);
        var distance = index * 30d / 3600 * 450 * 1.852;
        var longitude = -57 + distance / kmPerLongitude;
        var box = new BoundingBox(Latitude - 50 / KmPerDegree, Latitude + 50 / KmPerDegree,
            longitude - 50 / kmPerLongitude, longitude + 50 / kmPerLongitude);
        var hour = Fixture.Start.AddHours(5 + (15 + index / 2) / 60);
        return new(layout.Grid.RangeFor(box), hour);
    }

    // Read a strip once per parameter and hour. Only source comparison uses this oracle.
    private static Dictionary<(short, DateTime, int), float[]> ReadSource(IEnumerable<Parameter> fields, Frame[] frames)
    {
        var strip = frames[0].Area with { J1 = frames[^1].Area.J1 };
        var result = new Dictionary<(short, DateTime, int), float[]>();
        foreach (var field in fields)
        {
            for (var hour = 5; hour <= 7; hour++)
            {
                var valid = Fixture.Start.AddHours(hour);
                var lead = (hour - 1) % 6 + 1;
                var cycle = MetOfficeFileName.FormatTime(valid.AddHours(-lead));
                var name = $"{MetOfficeFileName.FormatTime(valid)}-PT{lead:0000}H00M-{field.Code}.nc";
                using var slab = NetCdfFieldReader.ReadSlab(Path.Combine("data", "raw", cycle, name), strip);
                if (!field.Levels.SequenceEqual(slab.Info.Levels))
                {
                    throw new InvalidDataException($"Wrong levels for {field.Code}");
                }

                for (var i = 0; i < Pressures.Length; i++)
                {
                    result.Add((field.Id, valid, i), slab.LevelSpan(Array.IndexOf(field.Levels, Pressures[i])).ToArray());
                }
            }
        }

        return result;
    }

    private static async Task MeasureAsync(NpgsqlConnection connection, CoverageLayout layout,
        Dictionary<short, Parameter> fields, Frame[] frames,
        Dictionary<(short, DateTime, int), float[]> expected, bool reuse)
    {
        var scheme = layout.Scheme;
        var times = new List<double>();
        long bytes = 0;
        var fetched = 0;
        var reused = 0;
        var cache = new Dictionary<Key, Chunk>();
        // One statement per refresh. Recheck the publication even when the whole box is cached.
        await using var cmd = new NpgsqlCommand("""
            SELECT t.parameter_id, t.valid_time, t.tile_y, t.tile_x, t.level_count, a.source_sha256,
                   CASE WHEN t.tile_y BETWEEN $9 AND $10 AND t.tile_x BETWEEN $11 AND $12
                             AND a.source_sha256 = ANY($13) THEN NULL ELSE t.data END
            FROM field_availability a JOIN tile t USING (coverage_id, parameter_id, valid_time, reference_time)
            WHERE t.coverage_id = $1 AND t.parameter_id = ANY($2) AND t.valid_time BETWEEN $3 AND $4
              AND t.tile_y BETWEEN $5 AND $6 AND t.tile_x BETWEEN $7 AND $8
            """, connection);
        var ids = fields.Keys.ToArray();
        var previous = (Y0: 0, Y1: -1, X0: 0, X1: -1);
        for (var i = -1; i < frames.Length; i++)
        {
            var (area, hour) = frames[Math.Max(i, 0)];
            var start = Stopwatch.GetTimestamp();
            var bounds = scheme.TileRange(area);
            cmd.Parameters.Clear();
            foreach (var value in new object[] { layout.Coverage.Id, ids, hour, hour.AddHours(1),
                bounds.Y0, bounds.Y1, bounds.X0, bounds.X1, previous.Y0, previous.Y1, previous.X0, previous.X1,
                cache.Values.Select(v => v.Digest).Distinct().ToArray() })
            {
                cmd.Parameters.AddWithValue(value);
            }

            var next = new Dictionary<Key, Chunk>();
            var output = new Dictionary<(short, DateTime, int), float[]>();
            await using (var reader = await cmd.ExecuteReaderAsync())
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
                        var codec = new TileCodec(scheme, reader.GetInt16(4), payload);
                        var values = new float[Pressures.Length][];
                        for (var k = 0; k < values.Length; k++)
                        {
                            values[k] = new float[scheme.TileHeight * scheme.TileWidth];
                            codec.DecodeLevel(Array.IndexOf(fields[key.Parameter].Levels, Pressures[k]), values[k]);
                        }

                        chunk = new(digest, values);
                        if (i >= 0)
                        {
                            bytes += payload.Length;
                            fetched++;
                        }
                    }

                    next.Add(key, chunk);
                    for (var k = 0; k < Pressures.Length; k++)
                    {
                        var layer = (key.Parameter, key.Time, k);
                        if (!output.TryGetValue(layer, out var cells))
                        {
                            cells = new float[area.Rows * area.Cols];
                            output.Add(layer, cells);
                        }

                        scheme.CopyLevelIntoArea(key.Y, key.X, chunk.Values[k], area, cells);
                    }
                }
            }

            if (i >= 0)
            {
                if (reuse)
                {
                    previous = bounds;
                    cache = next;
                }

                times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }

            var count = (bounds.Y1 - bounds.Y0 + 1) * (bounds.X1 - bounds.X0 + 1) * fields.Count * 2;
            if (next.Count != count)
            {
                throw new InvalidDataException("Incomplete flight box.");
            }

            var width = frames[^1].Area.J1 - frames[0].Area.J0 + 1;
            foreach (var (layer, cells) in output)
            {
                var source = expected[layer];
                for (var n = 0; n < cells.Length; n++)
                {
                    var value = source[n / area.Cols * width + area.J0 - frames[0].Area.J0 + n % area.Cols];
                    if (BitConverter.SingleToInt32Bits(cells[n]) != BitConverter.SingleToInt32Bits(value == 0 ? 0f : value))
                    {
                        throw new InvalidDataException($"Source mismatch at refresh {i}, layer {layer}.");
                    }
                }
            }
        }

        times.Sort();
        double Percentile(double p) => times[(int)Math.Ceiling(times.Count * p) - 1];
        Console.WriteLine($"reuse={reuse} requests={times.Count} p50={Percentile(0.50):F3}ms p95={Percentile(0.95):F3}ms " +
            $"p99={Percentile(0.99):F3}ms fetched={fetched} reused={reused} payload={bytes} bytes");
    }
}
