using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Weather.Core;
using Weather.Data;
using Weather.Ingest;

namespace Weather.Tests;

public sealed class ScheduleUpgradeTests
{
    [Fact]
    public void UnknownVersionsAndSameCountDriftAreRejected()
    {
        var reference = MetOfficeFileName.ParseTime("20261202T1800Z");
        Assert.Throws<InvalidDataException>(() => RunSchedule.Expected(2, reference));
        var names = RunSchedule.Expected(1, reference);
        Assert.Throws<InvalidDataException>(() =>
            RunSchedule.ValidateKeys(names.Remove(names.First()).Add(DatasetDefinition.FileName(reference, 1, "other"))));
    }

    [Theory]
    [InlineData("intact")]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("changed")]
    [InlineData("wrong-time")]
    public async Task UpgradeRequiresExactStoredExpectations(string scenario)
    {
        var cs = WeatherConfiguration.ForTools().GetConnectionString(WeatherConfiguration.ConnectionStringName);
        Assert.SkipWhen(string.IsNullOrEmpty(cs), "ConnectionStrings:Weather is not configured.");
        var ct = TestContext.Current.CancellationToken;
        var schema = $"schedule_{Guid.NewGuid():N}";
        var settings = new NpgsqlConnectionStringBuilder(cs) { SearchPath = schema };
        await using var source = NpgsqlDataSource.Create(settings.ConnectionString);
        await using var create = source.CreateCommand($"CREATE SCHEMA {schema}");
        await create.ExecuteNonQueryAsync(ct);
        try
        {
            var options = new DbContextOptionsBuilder<WeatherDbContext>();
            WeatherDbContext.Configure(options, source);
            await using var db = new WeatherDbContext(options.Options);
            await db.GetService<IMigrator>().MigrateAsync("20261221132455_InitialProduction", ct);
            var reference = MetOfficeFileName.ParseTime("20261202T1800Z");
            var keys = RunSchedule.Expected(1, reference).ToList();
            switch (scenario)
            {
                case "missing": keys.RemoveAt(0); break;
                case "extra": keys.Add(DatasetDefinition.FileName(reference, 1, "other")); break;
                case "changed": keys[0] = DatasetDefinition.FileName(reference, 1, "other"); break;
                case "wrong-time": keys[0] = "20000101T0000Z" + keys[0][14..]; break;
            }

            await using var seed = source.CreateCommand("""
                WITH added AS (
                    INSERT INTO model_run (dataset_id, reference_time, status, coverage_id, max_lead_hours, started_at)
                    VALUES (1, $1, 'loading', 1, 6, now()) RETURNING id
                )
                INSERT INTO expected_file (run_id, file_name) SELECT id, unnest($2) FROM added
                """);
            seed.Parameters.AddWithValue(reference);
            seed.Parameters.AddWithValue(keys.ToArray());
            await seed.ExecuteNonQueryAsync(ct);
            if (scenario == "intact")
            {
                await db.Database.MigrateAsync(ct);
                Assert.Equal(1, (await db.ModelRuns.SingleAsync(ct)).ScheduleVersion);
                Assert.True(await db.HasCurrentSchemaAsync(ct));
            }
            else
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.MigrateAsync(ct));
                Assert.Equal("P0001", error.SqlState);
                await using var count = source.CreateCommand("SELECT count(*)::int FROM expected_file");
                Assert.Equal(keys.Count, (int)(await count.ExecuteScalarAsync(ct))!);
                Assert.Single(await db.Database.GetAppliedMigrationsAsync(ct));
            }
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
