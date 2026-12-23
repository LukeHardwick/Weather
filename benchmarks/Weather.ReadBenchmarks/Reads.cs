using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Weather.Core;
using Weather.Data;

namespace Weather.ReadBenchmarks;

internal static class Reads
{
    // A full operational day at one MissionLand point. Source I/O and metadata lookup are untimed.
    public static async Task RunAsync(NpgsqlDataSource source)
    {
        await using var db = Fixture.Open(source);
        var layout = await CoverageLayout.LoadAsync(db, "MissionLand", CancellationToken.None);
        var gridRow = layout.Range.I0 + layout.Range.Rows / 2;
        var gridColumn = layout.Range.J0 + layout.Range.Cols / 2;
        var (tileY, tileX, tileRow, tileColumn) = TileScheme.Locate(gridRow, gridColumn);
        var cellIndex = TileScheme.ValueIndex(0, tileRow, tileColumn);
        foreach (var code in new[] { "temperature_on_pressure_levels", "cloud_amount_below_1000ft_ASL" })
        {
            var parameter = await db.Parameters.SingleAsync(p => p.DatasetId == layout.Dataset.Id && p.Code == code);
            var levelIndex = parameter.Levels.Length == 0 ? 0 : Array.IndexOf(parameter.Levels, 85000f);
            var expected = new int[24];
            for (var hour = 1; hour <= expected.Length; hour++)
            {
                var leadHours = (hour - 1) % 6 + 1;
                var run = MetOfficeFileName.FormatTime(Fixture.Start.AddHours(hour - leadHours));
                var valid = MetOfficeFileName.FormatTime(Fixture.Start.AddHours(hour));
                var file = $"data/raw/{run}/{valid}-PT{leadHours:0000}H00M-{code}.nc";
                using var slab = NetCdfFieldReader.ReadSlab(file, new CellRange(gridRow, gridRow, gridColumn, gridColumn));
                if (levelIndex < 0 || !slab.Info.Levels.SequenceEqual(parameter.Levels))
                {
                    throw new InvalidDataException($"Unexpected levels for {code}");
                }

                var value = slab.LevelSpan(levelIndex)[0];
                expected[hour - 1] = BitConverter.SingleToInt32Bits(value == 0 ? 0f : value);
            }

            await using var command = source.CreateCommand("""
                SELECT valid_time, reference_time, level_count, data FROM tile
                WHERE coverage_id = $1 AND parameter_id = $2 AND tile_y = $3 AND tile_x = $4
                  AND valid_time > $5 AND valid_time <= $6 ORDER BY valid_time
                """);
            foreach (var key in new[] { layout.Coverage.Id, parameter.Id, tileY, tileX })
            {
                command.Parameters.AddWithValue(key);
            }

            command.Parameters.AddWithValue(Fixture.Start);
            command.Parameters.AddWithValue(Fixture.Start.AddDays(1));

            async Task ReadSeriesAsync()
            {
                await using var reader = await command.ExecuteReaderAsync();
                for (var hourIndex = 0; hourIndex < expected.Length; hourIndex++)
                {
                    if (!await reader.ReadAsync()
                        || reader.GetDateTime(0) != Fixture.Start.AddHours(hourIndex + 1)
                        || reader.GetDateTime(1) != Fixture.Start.AddHours(hourIndex / 6 * 6)
                        || reader.GetInt16(2) != Math.Max(1, parameter.Levels.Length))
                    {
                        throw new InvalidDataException($"Missing or unexpected {code} row at hour {hourIndex + 1}");
                    }

                    var data = reader.GetFieldValue<byte[]>(3);
                    var actual = new TileCodec(reader.GetInt16(2), data).ReadCell(levelIndex, cellIndex);
                    if (BitConverter.SingleToInt32Bits(actual) != expected[hourIndex])
                    {
                        throw new InvalidDataException($"Source mismatch for {code} at hour {hourIndex + 1}");
                    }
                }

                if (await reader.ReadAsync())
                {
                    throw new InvalidDataException($"Extra rows for {code}");
                }
            }

            await ReadSeriesAsync();
            const int Iterations = 100;
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < Iterations; i++)
            {
                await ReadSeriesAsync();
            }

            Console.WriteLine($"{code} 24 hours verified, {Iterations / watch.Elapsed.TotalSeconds:F1} series/s");
        }
    }
}
