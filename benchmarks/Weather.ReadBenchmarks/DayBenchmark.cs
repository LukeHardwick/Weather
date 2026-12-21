using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Weather.Core;

namespace Weather.ReadBenchmarks;

internal static class DayBenchmark
{
    public static async Task RunAsync(string connection)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("RSS measurement uses macOS /usr/bin/time -l.");
        }

        var schema = $"weather_bench_{Guid.NewGuid():N}";
        var output = Directory.CreateDirectory(Path.Combine("data", "bench-artifacts", schema));
        Console.WriteLine($"Benchmark output and disposable schema name: {output.FullName}");
        var settings = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema };
        await using var source = NpgsqlDataSource.Create(settings.ConnectionString);
        await using var admin = await source.OpenConnectionAsync();
        await using var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", admin);
        await create.ExecuteNonQueryAsync();
        try
        {
            await using var check = new NpgsqlCommand("SELECT current_schema()", admin);
            if ((string?)await check.ExecuteScalarAsync() != schema)
            {
                throw new InvalidOperationException("Unexpected search path.");
            }

            await using var db = Fixture.Open(source);
            await db.Database.MigrateAsync();
            using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync("docs/global-deterministic-10km.v1.json"));
            var parameters = manifest.RootElement.GetProperty("parameters");
            for (var hour = 0; hour < 24; hour += 6)
            {
                var reference = Fixture.Start.AddHours(hour);
                var run = MetOfficeFileName.FormatTime(reference);
                var dir = output.CreateSubdirectory(run);
                long sourceBytes = 0;
                foreach (var parameter in parameters.EnumerateObject())
                {
                    foreach (var lead in parameter.Value.GetProperty("leadHours").EnumerateArray())
                    {
                        var hours = lead.GetInt32();
                        var valid = MetOfficeFileName.FormatTime(reference.AddHours(hours));
                        var name = $"{valid}-PT{hours:0000}H00M-{parameter.Name}.nc";
                        var path = Path.GetFullPath(Path.Combine("data", "raw", run, name));
                        if (!File.Exists(path))
                        {
                            throw new FileNotFoundException("Missing benchmark input.", path);
                        }

                        sourceBytes += new FileInfo(path).Length;
                    }
                }

                await MeasureAsync(settings.ConnectionString, dir, source, hour / 6 + 1, sourceBytes);
            }

            await Reads.RunAsync(source);
        }
        finally
        {
            // Created above, never supplied by the caller. No cleanup on CREATE failure.
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task MeasureAsync(string connection, DirectoryInfo dir, NpgsqlDataSource source, int cycle, long sourceBytes)
    {
        var start = new ProcessStartInfo("/usr/bin/time")
        {
            ArgumentList = { "-l", "dotnet", "src/Weather.Ingest/bin/Release/net10.0/Weather.Ingest.dll", "ingest",
                Path.Combine("data", "raw", dir.Name), "--report", Path.Combine(dir.FullName, "ingest-summary-run.json") },
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            Environment =
            {
                ["ConnectionStrings__Weather"] = connection,
                ["Ingest__Coverage"] = "MissionLand",
                ["Ingest__MinLeadHours"] = "1",
                ["Ingest__MaxLeadHours"] = "6",
            }
        };
        var watch = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        watch.Stop();
        var log = Path.Combine(dir.FullName, "process.log");
        await File.WriteAllTextAsync(log, await stdout + await stderr);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"CLI failed. See {log}");
        }

        var report = dir.GetFiles("ingest-summary-*.json").Single();
        using var summary = JsonDocument.Parse(await File.ReadAllTextAsync(report.FullName));
        var run = summary.RootElement.EnumerateArray().Single();
        if (run.GetProperty("Run").GetString() != dir.Name || run.GetProperty("Files").GetInt32() != 305
            || run.GetProperty("SourceBytes").GetInt64() != sourceBytes || run.GetProperty("Status").GetString() != "complete")
        {
            throw new InvalidDataException($"Unexpected CLI summary in {report.FullName}");
        }

        var rss = (await stderr).Split('\n').Single(l => l.Contains("maximum resident set size", StringComparison.Ordinal))
            .TrimStart().Split(' ')[0];
        await using var stats = source.CreateCommand("""
            WITH tiles AS (
                SELECT level_count, data FROM tile UNION ALL SELECT level_count, data FROM static_tile
            )
            SELECT count(*), count(*) FILTER (WHERE octet_length(data) = level_count * 4096),
                   sum(octet_length(data)), (SELECT sum(pg_total_relation_size(relid))::bigint
                   FROM pg_partition_tree('tile') WHERE isleaf) + pg_total_relation_size('static_tile')
            FROM tiles
            """);
        await using var rows = await stats.ExecuteReaderAsync();
        await rows.ReadAsync();
        if (rows.GetInt64(0) != cycle * 24320 + 80)
        {
            throw new InvalidDataException($"Unexpected tile count after {dir.Name}");
        }

        var result = JsonSerializer.Serialize(new
        {
            run = dir.Name,
            sourceBytes,
            elapsedSeconds = watch.Elapsed.TotalSeconds,
            peakRssBytes = long.Parse(rss, System.Globalization.CultureInfo.InvariantCulture),
            cumulativeTiles = rows.GetInt64(0),
            cumulativeFallback = rows.GetInt64(1),
            cumulativePayloadBytes = rows.GetInt64(2),
            cumulativeDiskBytes = rows.GetInt64(3)
        });
        await File.WriteAllTextAsync(Path.Combine(dir.FullName, "metrics.json"), result);
        Console.WriteLine(result);
    }
}
